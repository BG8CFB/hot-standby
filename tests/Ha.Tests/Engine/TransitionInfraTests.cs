using Ha.Agent.Engine;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>串行执行器：互斥、取消、步骤进度、切换日志的写与清。不碰端口与环境变量。</summary>
public class TransitionExecutorTests
{
    private static TransitionExecutor New(Func<TransitionContext, Task<string?>> handler,
        TransitionJournal journal, CancellationToken stop = default, Action<TransitionCompletedEventArgs>? onCompleted = null) =>
        new(handler, journal, onCompleted ?? (_ => { }), _ => { }, stop);

    private static TransitionRequest Promote(string reason = "测试") => new()
    {
        Kind = TransitionKind.Promote, Reason = reason, FromRole = NodeRole.Standby,
    };

    private static TransitionExecutor Stop(TransitionExecutor executor)
    {
        executor.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        executor.Dispose();
        return executor;
    }

    [Fact]
    public async Task 忙时后到的变更被明确拒绝_前一个照常完成()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransitionExecutor executor = null!;
        executor = New(async ctx =>
        {
            running.TrySetResult(true);
            await gate.Task;
            return null;
        }, journal);
        try
        {
            var rejected = executor.Submit(Promote("先到"), out var first);
            Assert.Null(rejected);
            await TestWait.Within(running.Task, TimeSpan.FromSeconds(5), "先到的变更开始执行");
            Assert.True(executor.IsBusy);
            Assert.Contains("升主中", executor.CurrentDescription);

            var second = executor.Submit(Promote("后到"), out var secondResult);
            Assert.NotNull(second);
            Assert.Contains("进行中", second);
            Assert.Contains("请稍后", second);
            Assert.Null(secondResult); // 后到的没有结果任务：未受理

            gate.SetResult(true);
            Assert.Null(await TestWait.Within(first!, TimeSpan.FromSeconds(5), "先到的变更完成"));
            Assert.False(executor.IsBusy);
            Assert.Null(journal.Read().Entry);

            // 被拒之后执行器照常可用
            var third = executor.Submit(Promote("再来"), out var thirdResult);
            Assert.Null(third);
            Assert.Null(await TestWait.Within(thirdResult!, TimeSpan.FromSeconds(5), "第三个变更完成"));
        }
        finally
        {
            Stop(executor);
        }
    }

    [Fact]
    public async Task 停止_取消在途变更_结果带取消原因_之后不再受理()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopSource = new CancellationTokenSource();
        var executor = New(async ctx =>
        {
            started.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ctx.Token);
            return null;
        }, journal, stopSource.Token);
        var submitted = executor.Submit(Promote(), out var result);
        Assert.Null(submitted);
        await TestWait.Within(started.Task, TimeSpan.FromSeconds(5), "变更开始");
        Assert.Equal("Begin", journal.Read().Entry?.Step);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await executor.StopAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 3000, $"停止应随取消及时返回，实际 {sw.ElapsedMilliseconds}ms");
        Assert.Contains("取消", await TestWait.Within(result!, TimeSpan.FromSeconds(5), "被取消的变更给出结果"));
        Assert.False(executor.IsBusy);
        Assert.Null(journal.Read().Entry); // 已中止的变更不留未完成日志
        Assert.Contains("已停止", executor.Submit(Promote(), out _));
        await executor.StopAsync(TimeSpan.FromSeconds(1)); // 重复停止安全
        Assert.False(executor.Faulted); // 正常停止不算故障
        executor.Dispose();
    }

    [Fact]
    public async Task 步骤进度_写进切换日志并更新快照描述()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        TransitionJournalEntry? midEntry = null;
        string? midDescription = null;
        TransitionExecutor executor = null!;
        executor = New(ctx =>
        {
            ctx.DeclareSteps("冻结写入", "停止受控服务", "解绑虚拟 IP");
            ctx.Advance(2, epoch: 7);
            midEntry = journal.Read().Entry;
            midDescription = executor.CurrentDescription;
            ctx.Note("Rollback", "计划内切换：正在恢复本机服务");
            midDescription += " | " + executor.CurrentDescription;
            return Task.FromResult<string?>(null);
        }, journal);
        var run = executor.Submit(new TransitionRequest
        {
            Kind = TransitionKind.SwitchoverOut, Reason = "进度", FromRole = NodeRole.Primary, SessionId = "sess-1",
        }, out var result);
        Assert.Null(run);
        Assert.Null(await TestWait.Within(result!, TimeSpan.FromSeconds(5), "变更完成"));

        Assert.Equal("停止受控服务", midEntry?.Step);
        Assert.Equal(7, midEntry?.Epoch);
        Assert.Equal("sess-1", midEntry?.Id);
        Assert.Equal("SwitchoverOut", midEntry?.Kind);
        Assert.Equal("计划内切换中：第 2/3 步 停止受控服务 | 计划内切换：正在恢复本机服务", midDescription);
        Assert.Null(executor.CurrentDescription); // 结束后清空
        Stop(executor);
    }

    [Fact]
    public async Task 切换日志_成功与已处理的失败后删除_未预期异常保留()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var errors = new List<string?>();
        var unexpected = new List<bool>();
        TransitionExecutor NewExecutor(Func<TransitionContext, Task<string?>> handler) =>
            new(handler, journal, args =>
            {
                errors.Add(args.Error);
                unexpected.Add(args.Unexpected);
            }, _ => { }, CancellationToken.None);

        var ok = NewExecutor(_ => Task.FromResult<string?>(null));
        Assert.Null(ok.Submit(Promote(), out var r1));
        Assert.Null(await TestWait.Within(r1!, TimeSpan.FromSeconds(5), "成功的变更"));
        Assert.Null(journal.Read().Entry);
        Stop(ok);

        var handled = NewExecutor(_ => Task.FromResult<string?>("守卫阻断"));
        Assert.Null(handled.Submit(Promote(), out var r2));
        Assert.Equal("守卫阻断", await TestWait.Within(r2!, TimeSpan.FromSeconds(5), "被阻断的变更"));
        Assert.Null(journal.Read().Entry); // 未产生副作用：不留未完成日志
        Assert.False(unexpected[1]);
        Stop(handled);

        var broken = NewExecutor(_ => throw new InvalidOperationException("半途崩溃"));
        Assert.Null(broken.Submit(Promote("崩溃"), out var r3));
        var err = await TestWait.Within(r3!, TimeSpan.FromSeconds(5), "崩溃的变更");
        Assert.Contains("半途崩溃", err);
        Assert.True(unexpected[2]);
        var (entry, corrupt) = journal.Read();
        Assert.False(corrupt);
        Assert.Equal("Promote", entry?.Kind); // 未预期异常：日志保留，重启时按未完成变更收敛
        Assert.Equal("Standby", entry?.FromRole);
        Assert.Equal("Primary", entry?.ToRole);
        Stop(broken);

        Assert.Equal(new[] { (string?)null, "守卫阻断" }, errors.Take(2));
    }

    // ============================ 第二轮：安全动作打断 / 遗弃 / 看门狗 ============================

    [Fact]
    public async Task ENG209_安全动作打断在途的可中断变更_被打断的配置应用在其后重跑()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var order = new List<string>();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransitionExecutor executor = null!;
        executor = new(async ctx =>
        {
            lock (order) order.Add($"{ctx.Request.Kind}{(ctx.Request.Resumed ? "(重跑)" : "")}");
            if (ctx.Request.Kind == TransitionKind.ApplyConfig && !ctx.Request.Resumed)
            {
                started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ctx.Token); // 大库种子：可中断的等待
                return null;
            }
            if (ctx.Request.Kind == TransitionKind.ApplyConfig) Assert.True(ctx.Preempted == false);
            return null;
        }, journal, _ => { }, _ => { }, CancellationToken.None);
        try
        {
            Assert.Null(executor.Submit(new TransitionRequest { Kind = TransitionKind.ApplyConfig, Reason = "配置" }, out var first));
            await TestWait.Within(started.Task, TimeSpan.FromSeconds(5), "配置应用开始");
            var isolate = new TransitionRequest { Kind = TransitionKind.Isolate, Reason = "隔离", Automatic = true };
            Assert.Null(executor.Preempt(isolate, out var safety));
            var firstResult = await TestWait.Within(first!, TimeSpan.FromSeconds(5), "被打断的配置应用给出结果");
            Assert.Contains("打断", firstResult);
            Assert.Null(await TestWait.Within(safety!, TimeSpan.FromSeconds(5), "安全动作在它收尾之后执行"));
            // 被打断的配置应用在安全动作之后自动重跑
            await TestWait.Within(Task.Run(async () => { while (order.Count < 3) await Task.Delay(20); }), TimeSpan.FromSeconds(5), "重跑完成");
            Assert.Equal(new[] { "ApplyConfig", "Isolate", "ApplyConfig(重跑)" }, order);
            Assert.Null(journal.Read().Entry);
        }
        finally { Stop(executor); }
    }

    [Fact]
    public async Task ENG209_不可打断的在途变更_安全动作不被受理_按普通提交处理()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransitionExecutor executor = new(async ctx =>
        {
            started.TrySetResult(true);
            await gate.Task;
            return null;
        }, journal, _ => { }, _ => { }, CancellationToken.None);
        try
        {
            Assert.Null(executor.Submit(new TransitionRequest { Kind = TransitionKind.SwitchoverOut, Reason = "让出" }, out var first));
            await TestWait.Within(started.Task, TimeSpan.FromSeconds(5), "让出开始");
            var rejected = executor.Preempt(new TransitionRequest { Kind = TransitionKind.Isolate, Reason = "隔离" }, out var result);
            Assert.NotNull(rejected);
            Assert.Contains("不可打断", rejected);
            Assert.Null(result);
            Assert.True(executor.IsBusy);
            gate.SetResult(true);
            await TestWait.Within(first!, TimeSpan.FromSeconds(5), "让出照常完成");
        }
        finally { Stop(executor); }
    }

    [Fact]
    public async Task ENG216_停止宽限超时后遗弃在途变更_迟到的续体不再写日志也不再往下走()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterAbandon = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonedSeen = -1;
        var hostCalls = 0;
        TransitionExecutor executor = new(async ctx =>
        {
            ctx.DeclareSteps("冻结写入", "停止受控服务", "解绑虚拟 IP");
            ctx.Advance(1);
            started.TrySetResult(true);
            await gate.Task; // 无视取消的在途等待（对端指令挂死）
            try
            {
                ctx.Advance(2);
                Interlocked.Increment(ref hostCalls); // 这一步代表一次宿主 / VIP 操作：不得再发生
            }
            finally
            {
                Volatile.Write(ref abandonedSeen, ctx.Abandoned ? 1 : 0);
                afterAbandon.TrySetResult(true);
            }
            return null;
        }, journal, _ => { }, _ => { }, CancellationToken.None);
        try
        {
            Assert.Null(executor.Submit(new TransitionRequest { Kind = TransitionKind.SwitchoverOut, Reason = "让出" }, out var first));
            await TestWait.Within(started.Task, TimeSpan.FromSeconds(5), "变更开始");
            await executor.StopAsync(TimeSpan.FromSeconds(1)); // 宽限超时：变更被遗弃
            Assert.Equal("冻结写入", journal.Read().Entry?.Step);
            gate.SetResult(true);
            await TestWait.Within(afterAbandon.Task, TimeSpan.FromSeconds(5), "迟到的续体到达下一步");
            Assert.Equal(1, Volatile.Read(ref abandonedSeen));
            Assert.Equal(0, Volatile.Read(ref hostCalls));
            Assert.Equal("冻结写入", journal.Read().Entry?.Step); // 旧变更既不推进、也不清除日志
            Assert.Contains("取消", await TestWait.Within(first!, TimeSpan.FromSeconds(5), "在途变更的结果"));
        }
        finally { Stop(executor); }
    }

    [Fact]
    public async Task ENG222_变更超过看门狗预算_告警并通知引擎_但不强行中断()
    {
        using var dir = new TempDir();
        var journal = new TransitionJournal(System.IO.Path.Combine(dir.Path, "transition.json"));
        var errors = new List<string>();
        var stalled = 0;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransitionExecutor executor = new(async ctx =>
        {
            started.TrySetResult(true);
            await gate.Task;
            return "做完";
        }, journal, _ => { }, errors.Add, CancellationToken.None)
        { WatchdogBudgetOverrideForTest = _ => TimeSpan.FromMilliseconds(500) };
        executor.OnStalled = () => Interlocked.Increment(ref stalled);
        try
        {
            Assert.Null(executor.Submit(new TransitionRequest { Kind = TransitionKind.Promote, Reason = "升主" }, out var result));
            await TestWait.Within(started.Task, TimeSpan.FromSeconds(5), "变更开始");
            Assert.True(await TestWait.UntilAsync(() => Volatile.Read(ref stalled) == 1 && errors.Count == 1, TimeSpan.FromSeconds(5)));
            Assert.Contains("仍未结束", errors[0]);
            Assert.False(executor.Faulted);
            gate.SetResult(true);
            Assert.Equal("做完", await TestWait.Within(result!, TimeSpan.FromSeconds(5), "变更照常做完"));
        }
        finally { Stop(executor); }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hotha-tj-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch { /* 尽力而为 */ }
        }
    }
}

/// <summary>持久化切换日志与节点状态的新增字段（挂 EnvSensitive：读写 HOTHA_CONFIG_DIR）。</summary>
[Collection("EnvSensitive")]
public class TransitionJournalTests : IDisposable
{
    private readonly string _cfgDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hotha-jr-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");

    public TransitionJournalTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力而为 */ }
    }

    [Fact]
    public void 日志_缺省落在配置目录_开始_推进_结束删除()
    {
        var journal = new TransitionJournal();
        Assert.Equal(System.IO.Path.Combine(_cfgDir, "transition.json"), journal.FilePath);
        Assert.Equal((null, false), journal.Read());

        journal.Begin(new TransitionJournalEntry { Id = "s1", Kind = "SwitchoverOut", FromRole = "Primary", ToRole = "Standby" });
        var (entry, corrupt) = journal.Read();
        Assert.False(corrupt);
        Assert.Equal("Begin", entry?.Step);
        Assert.Equal("s1", entry?.Id);

        journal.Update("解绑虚拟 IP", 12);
        (entry, corrupt) = journal.Read();
        Assert.Equal("解绑虚拟 IP", entry?.Step);
        Assert.Equal(12, entry?.Epoch);
        Assert.Equal("s1", entry?.Id);

        journal.Clear();
        Assert.Equal((null, false), journal.Read());
        Assert.False(File.Exists(journal.FilePath));
        journal.Clear(); // 重复删除安全
    }

    [Fact]
    public void 日志损坏或半截_按存在未完成变更处理()
    {
        var journal = new TransitionJournal();
        File.WriteAllText(journal.FilePath, "{ \"Id\": \"x\", \"Kind\": \"Promo"); // 断电半截
        var (entry, corrupt) = journal.Read();
        Assert.Null(entry);
        Assert.True(corrupt);

        File.WriteAllText(journal.FilePath, "{}");
        Assert.True(journal.Read().Corrupt);
    }

    [Fact]
    public void 日志路径被目录占住_不抛出_错误只留痕一次()
    {
        var errors = new List<string>();
        // 同名位置是一个目录：写临时文件能成，替换正式文件必然失败
        var blocked = System.IO.Path.Combine(_cfgDir, "blocked", "transition.json");
        Directory.CreateDirectory(blocked);
        var journal = new TransitionJournal(blocked, errors.Add);
        journal.Begin(new TransitionJournalEntry { Id = "x", Kind = "Isolate" });
        journal.Update("解绑虚拟 IP");
        journal.Clear();
        Assert.Single(errors);
        Assert.Contains("transition.json", errors[0]);
    }

    [Fact]
    public void 人工重种子请求_只记原因_不污染角色字段()
    {
        NodeStateStore.SetLastRole("Standby", 9);
        NodeStateStore.SetInitialSyncDone("job-1", true, "Primary");

        NodeStateStore.RequestReseed("job-1", "选择数据源（人工裁决本机为权威端）");

        var state = NodeStateStore.Load();
        var record = state.Jobs["job-1"];
        Assert.False(record.InitialSyncDone);
        Assert.Equal("选择数据源（人工裁决本机为权威端）", record.ReseedReason);
        Assert.NotNull(record.ReseedRequestedUtc);
        Assert.Equal("Primary", record.LastRole);          // 任务级角色字段原样
        Assert.Equal("Standby", state.LastRole);           // 节点级角色字段原样
        Assert.Equal(9, state.LastEpoch);

        NodeStateStore.SetInitialSyncDone("job-1", true, "Primary"); // 重种子完成：原因了结
        Assert.Null(NodeStateStore.Load().Jobs["job-1"].ReseedReason);
    }

    [Fact]
    public void 节点状态读取_区分全新节点_完好_损坏_仅有残缺临时文件()
    {
        Assert.False(NodeStateStore.LoadDetailed().Corrupt); // 目录里还没有状态文件：全新节点

        NodeStateStore.SetLastRole("Primary", 42);
        var (good, corrupt) = NodeStateStore.LoadDetailed();
        Assert.False(corrupt);
        Assert.Equal(42, good.LastEpoch);

        File.WriteAllText(System.IO.Path.Combine(_cfgDir, "node-state.json"), "{ not json");
        Assert.True(NodeStateStore.LoadDetailed().Corrupt);

        File.Delete(System.IO.Path.Combine(_cfgDir, "node-state.json"));
        File.WriteAllText(System.IO.Path.Combine(_cfgDir, "node-state.json.1234.abcd.tmp"), "{ half");
        Assert.True(NodeStateStore.LoadDetailed().Corrupt); // 正式文件缺失且临时文件不完整：上一份状态已丢
    }

    [Fact]
    public void 维护模式到期时刻_跨引擎实例保持()
    {
        NodeStateStore.SetMaintenance(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), NodeStateStore.Load().MaintenanceUntilUtc);
        NodeStateStore.SetMaintenance(null);
        Assert.Null(NodeStateStore.Load().MaintenanceUntilUtc);
    }
}
