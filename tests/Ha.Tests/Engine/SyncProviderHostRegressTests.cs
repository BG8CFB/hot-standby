using System.Collections.Concurrent;
using Ha.Agent.Composition;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// Provider 宿主的回归：reconcile 自愈与重种子（TST-07）、种子失败不被当成已追平（AGT-12）、按代次的构建信号（AGT-21）、
/// 无运行时即未就绪（ENG-29）、并行追平的共享预算（ENG-30）、暂停态（ENG-12/41）、计划内切换钩子、
/// 任务原地热重载，以及文件 Provider 三项能力（完全镜像 / 双向校验 / 跨任务校验）经组合根的桥接。
/// 挂 EnvSensitive：NodeStateStore 读写 HOTHA_CONFIG_DIR。
/// </summary>
[Collection("EnvSensitive")]
public class SyncProviderHostRegressTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-host-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
    private readonly List<string> _logs = new();

    public SyncProviderHostRegressTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力而为 */ }
    }

    private sealed class Prog : ISyncProvider, IPeerReplicaProbe, IReplicaLagProbe, IPlannedSwitchoverHook, IStandbySafeState
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public string Name = "job";
        public Func<string?>? Validate = () => null;
        public string? InitialSyncError;
        /// <summary>非 null：InitialSync 返回它但状态是 Syncing（已排期 / 进行中），不是失败。</summary>
        public string? InitialSyncPendingNote;
        public Func<CancellationToken, Task<string?>>? InitialSync;
        public bool PeerHasReplica = true;
        public bool ProbeThrows;
        public TimeSpan CatchUpDelay;
        public TimeSpan LagDelay;
        public TimeSpan? Lag;
        public string? BlockReason;
        public string JobState = "CaughtUp";
        public bool InitialDone = true;
        public string? FreezeError;
        public bool LagThrows;

        public string Id => "prog-" + Name;
        public string DisplayName => "可编程替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };

        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
        {
            Calls.Enqueue("Validate");
            return Validate!();
        }

        public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
        {
            Calls.Enqueue("InitialSync");
            if (InitialSync is not null) return await InitialSync(ct);
            await Task.CompletedTask;
            return InitialSyncPendingNote ?? InitialSyncError;
        }

        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
        {
            Calls.Enqueue("Start:" + role);
            return Task.CompletedTask;
        }

        public Task StopAsync(SyncJobDefinition job)
        {
            Calls.Enqueue("Stop");
            return Task.CompletedTask;
        }

        public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
        {
            Calls.Enqueue("CatchUp");
            if (CatchUpDelay > TimeSpan.Zero) await Task.Delay(CatchUpDelay, ct);
            return true;
        }

        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new() { JobId = jobId, State = JobState, InitialSyncDone = InitialDone };

        public Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct)
        {
            Calls.Enqueue("PeerHasReplica");
            if (ProbeThrows) throw new InvalidOperationException("探测链路故障");
            return Task.FromResult(PeerHasReplica);
        }

        public async Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
        {
            if (LagDelay > TimeSpan.Zero) await Task.Delay(LagDelay, ct);
            if (LagThrows) throw new InvalidOperationException("滞后探针崩溃");
            return (Lag, BlockReason);
        }

        public Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
        {
            Calls.Enqueue("Freeze");
            return Task.FromResult(FreezeError);
        }

        public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
        {
            Calls.Enqueue("Drain");
            await Task.CompletedTask;
            return null;
        }

        public Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
        {
            Calls.Enqueue("Unfreeze");
            return Task.FromResult<string?>(null);
        }

        public Task EnterStandbySafeStateAsync(SyncJobDefinition job, CancellationToken ct)
        {
            Calls.Enqueue("EnterStandbySafeState");
            return Task.CompletedTask;
        }
    }

    private sealed class Plain : ISyncProvider
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public string Id => "plain";
        public string DisplayName => "无钩子替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(SyncJobDefinition job) => Task.CompletedTask;
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new() { JobId = jobId, State = "CaughtUp", InitialSyncDone = true };
    }

    private sealed class MapFactory : ISyncProviderFactory
    {
        private readonly Dictionary<SyncKind, ISyncProvider> _map;
        public MapFactory(params (SyncKind Kind, ISyncProvider Provider)[] entries) => _map = entries.ToDictionary(e => e.Kind, e => e.Provider);
        public ISyncProvider? Resolve(SyncKind kind) => _map.TryGetValue(kind, out var p) ? p : null;
        public ISyncProvider? ResolveById(string providerId) => _map.Values.FirstOrDefault(p => p.Id == providerId);
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    private static SyncJobDefinition Job(string id, string name, SyncKind kind = SyncKind.MySql, bool waitCatchUp = false,
        string? setting = null) => new()
    {
        Id = id, Name = name, Kind = kind, Enabled = true, WaitForCatchUpOnFailover = waitCatchUp,
        Settings = setting is null ? new() : new Dictionary<string, string> { ["v"] = setting },
    };

    private SyncProviderHost Host(params (SyncKind, ISyncProvider)[] entries) =>
        new(new MapFactory(entries), _logs.Add);

    private void LogContains(string text) => Assert.Contains(_logs, l => l.Contains(text));
    private void LogLacks(string text) => Assert.DoesNotContain(_logs, l => l.Contains(text));

    // ---------------- TST-07：reconcile 自愈 / 重种子 ----------------

    [Fact]
    public async Task TST07_标记为真且对端有副本_不重种子()
    {
        NodeStateStore.SetInitialSyncDone("j1", true);
        var p = new Prog { Name = "db1" };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        await host.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: true, CancellationToken.None);
        Assert.Equal(1, p.Calls.Count(c => c == "PeerHasReplica"));
        Assert.DoesNotContain(p.Calls, c => c == "InitialSync");
    }

    [Fact]
    public async Task TST07_标记为真但对端无副本_重新种子并启动()
    {
        NodeStateStore.SetInitialSyncDone("j1", true);
        var p = new Prog { Name = "db1", PeerHasReplica = false };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        p.Calls.Clear();
        await host.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: true, CancellationToken.None);
        Assert.Equal(new[] { "PeerHasReplica", "Validate", "InitialSync", "Start:Primary" }, p.Calls.ToArray());
        LogContains("对端无副本挂载，重新推送种子");
    }

    [Fact]
    public async Task TST07_对端探测抛异常_本轮跳过种子复核()
    {
        NodeStateStore.SetInitialSyncDone("j1", true);
        var p = new Prog { Name = "db1", ProbeThrows = true };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        p.Calls.Clear();
        await host.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: true, CancellationToken.None);
        Assert.DoesNotContain(p.Calls, c => c == "InitialSync"); // 探测异常≠无副本：宁可不重种子
        LogContains("探测异常");
    }

    [Fact]
    public async Task TST07_构建期校验失败的任务_备角色由自愈启动()
    {
        var reject = true;
        var p = new Prog { Name = "db1", Validate = () => reject ? "主机名解析失败" : null };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        Assert.DoesNotContain(p.Calls, c => c.StartsWith("Start:"));
        reject = false;
        p.Calls.Clear();
        await host.ReconcileAsync(cfg, NodeRole.Standby, peerOnline: false, CancellationToken.None);
        Assert.Contains(p.Calls, c => c == "Start:Standby");
        LogContains("自愈启动成功");
    }

    // ---------------- AGT-12：种子失败的任务不被当成已追平 ----------------

    [Fact]
    public async Task AGT12_主角色下种子失败的任务_自愈分支不以主角色启动()
    {
        var p = new Prog { Name = "db1", InitialSyncError = "导出失败" };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        p.Calls.Clear();
        await host.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: false, CancellationToken.None);
        Assert.DoesNotContain(p.Calls, c => c.StartsWith("Start:")); // 一份副本都没推过，不能以「已追平」示人
    }

    // ---------------- AGT-21：按代次的构建信号 ----------------

    [Fact]
    public async Task AGT21_第二次重建尚未完成_等待构建返回假_完成后为真()
    {
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var p = new Prog
        {
            Name = "db1",
            InitialDone = false, // 每次重建都要做种子
            InitialSync = ct => Interlocked.Increment(ref calls) == 1
                ? Task.FromResult<string?>(null)
                : gate.Task, // 第二次种子卡住
        };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        Assert.True(await host.WaitBuiltAsync(TimeSpan.FromSeconds(1)));

        var second = host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        // 第二次构建未完成时等待不得立即返回真（此前的完成信号只认第一次构建）
        Assert.False(await host.WaitBuiltAsync(TimeSpan.FromMilliseconds(400)));
        gate.SetResult(null);
        await second;
        Assert.True(await host.WaitBuiltAsync(TimeSpan.FromSeconds(1)));
    }

    // ---------------- ENG-29：没有运行时就是未就绪 ----------------

    [Fact]
    public async Task ENG29_启用任务无可用Provider_或运行时未构建_接管守卫按未就绪上报()
    {
        var host = Host(); // 工厂解析不出任何 Provider
        var unready0 = host.ReplicaUnready();
        Assert.Contains(unready0, u => u.Reason.Contains("从未构建")); // 从未触发构建与「构建中」是两种结论（ENG2-03）

        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "oracle") } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        var unready = host.ReplicaUnready();
        Assert.Contains(unready, u => u.JobName == "oracle" && u.Reason.Contains("无可用 Provider"));
    }

    // ---------------- ENG-30：追平预算对多任务不叠加 ----------------

    [Fact]
    public async Task ENG30_三个各需两秒的任务_共享一份预算并行追平()
    {
        var a = new Prog { Name = "a", CatchUpDelay = TimeSpan.FromSeconds(2) };
        var b = new Prog { Name = "b", CatchUpDelay = TimeSpan.FromSeconds(2) };
        var c = new Prog { Name = "c", CatchUpDelay = TimeSpan.FromSeconds(2) };
        var host = Host((SyncKind.MySql, a), (SyncKind.SqlServer, b), (SyncKind.PostgreSql, c));
        var cfg = new ClusterConfig
        {
            SyncJobs = { Job("ja", "a", SyncKind.MySql, waitCatchUp: true), Job("jb", "b", SyncKind.SqlServer, waitCatchUp: true), Job("jc", "c", SyncKind.PostgreSql, waitCatchUp: true) },
        };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var notCaughtUp = await host.CatchUpAllAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(notCaughtUp);
        Assert.True(sw.ElapsedMilliseconds < 2800, $"三任务并行应在 2s 出头返回，实际 {sw.ElapsedMilliseconds}ms（逐个叠加是 6s，且会超出预算）");
    }

    [Fact]
    public async Task 追平_只等要求追平的任务_计划内切换对全部任务都等()
    {
        var flagged = new Prog { Name = "f" };
        var plain = new Prog { Name = "p" };
        var host = Host((SyncKind.MySql, flagged), (SyncKind.Files, plain));
        var cfg = new ClusterConfig { SyncJobs = { Job("jf", "f", SyncKind.MySql, waitCatchUp: true), Job("jp", "p", SyncKind.Files) } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        flagged.Calls.Clear();
        plain.Calls.Clear();
        await host.CatchUpAllAsync(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(plain.Calls, x => x == "CatchUp"); // 故障接管：未要求追平的任务不等
        await host.CatchUpAllForSwitchoverAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Contains(plain.Calls, x => x == "CatchUp");    // 计划内切换：全部任务都等
    }

    // ---------------- ENG-12 / ENG-41：暂停态 ----------------

    [Fact]
    public async Task ENG41_恢复未暂停的任务被拒_暂停态可查询且跨重建保持_全部恢复后清除()
    {
        var p = new Prog { Name = "db1" };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        p.Calls.Clear();
        Assert.Contains("未处于暂停状态", await host.ResumeJobAsync("j1", NodeRole.Standby)); // 不对运行中的任务二次 Start
        Assert.DoesNotContain(p.Calls, c => c.StartsWith("Start:"));

        Assert.Null(await host.PauseJobAsync("j1"));
        Assert.Equal(new[] { "j1" }, host.PausedJobIds());
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None); // 热重载重建
        Assert.Equal(new[] { "j1" }, host.PausedJobIds());

        await host.ResumeAllAsync(NodeRole.Standby);
        Assert.Empty(host.PausedJobIds());
        Assert.Null(await host.PauseJobAsync("j1"));
        Assert.Null(await host.ResumeJobAsync("j1", NodeRole.Standby)); // 暂停过的任务可以恢复
        Assert.Contains("未处于暂停状态", await host.ResumeJobAsync("j1", NodeRole.Standby)); // 再恢复：拒绝二次启动
    }

    /// <summary>R3E-16：ResumeAllAsync 对未暂停的任务不得再次 StartAsync——「PauseAll → ResumeJob(X) → ResumeAll」
    /// 序列里 X 已被单独恢复，全量恢复再对它 Start 会给它起第二个监控循环（StartAsync 不要求可重入，
    /// 与 ResumeJobAsync 的「未暂停不重复启动」同一防护）。</summary>
    [Fact]
    public async Task R3E16_恢复全部_跳过已被单独恢复的任务_不二次启动()
    {
        var p = new Prog { Name = "db1" };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1"), Job("j2", "db2") } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        await host.PauseAllAsync();
        Assert.Null(await host.ResumeJobAsync("j1", NodeRole.Standby)); // j1 先被单独恢复
        p.Calls.Clear();
        await host.ResumeAllAsync(NodeRole.Standby);
        Assert.Single(p.Calls.Where(c => c.StartsWith("Start:"))); // 全量恢复只应补启动 j2：j1 不得被再次 Start
    }

    // ---------------- 计划内切换钩子 ----------------

    [Fact]
    public async Task 排空钩子_逐任务调用_未实现的Provider按无需静默_失败的任务名回传()
    {
        var hooked = new Prog { Name = "hooked" };
        var plain = new Plain();
        var failing = new Prog { Name = "failing", FreezeError = "数据库不支持只读" };
        var host = Host((SyncKind.MySql, hooked), (SyncKind.Files, plain), (SyncKind.SqlServer, failing));
        var cfg = new ClusterConfig
        {
            SyncJobs = { Job("jh", "hooked", SyncKind.MySql), Job("jp", "plain", SyncKind.Files), Job("jf", "failing", SyncKind.SqlServer) },
        };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        Assert.Equal(new[] { "failing" }, await host.FreezeAllAsync(CancellationToken.None));
        Assert.Empty(await host.DrainAllAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Empty(await host.UnfreezeAllAsync(CancellationToken.None));
        Assert.Contains(hooked.Calls, c => c == "Freeze");
        Assert.Contains(hooked.Calls, c => c == "Drain");
        Assert.Contains(hooked.Calls, c => c == "Unfreeze");
        Assert.Empty(plain.Calls);
        LogContains("不支持排空");
    }

    // ---------------- 初始同步「已排期」不算失败 ----------------

    [Fact]
    public async Task 初始同步已排期_不算失败_照常启动_不刷失败日志()
    {
        var p = new Prog { Name = "files", InitialDone = false, InitialSyncPendingNote = "初始全量同步尚未执行：当前不在业务低峰窗口内" };
        var host = Host((SyncKind.Files, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "文件", SyncKind.Files) } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        Assert.Contains(p.Calls, c => c == "Start:Primary");
        Assert.True(host.IsBuilt);
        LogContains("已排期或进行中");
        LogLacks("初始同步失败");
        var scheduledBefore = _logs.Count(l => l.Contains("已排期或进行中"));
        for (var i = 0; i < 3; i++) await host.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: true, CancellationToken.None);
        Assert.True(_logs.Count(l => l.Contains("已排期或进行中")) - scheduledBefore <= 1, "同一句「已排期」不应每轮 reconcile 重复记录");
        LogLacks("reconcile 初始同步失败");
    }

    // ---------------- ENG-39：滞后聚合异步且保序 ----------------

    [Fact]
    public async Task ENG39_滞后聚合_异步取值_保持任务顺序_异常按阻断()
    {
        var a = new Prog { Name = "a", LagDelay = TimeSpan.FromMilliseconds(200), Lag = TimeSpan.FromSeconds(3) };
        var b = new Prog { Name = "b", BlockReason = "复制线程异常停止" };
        var c = new Prog { Name = "c", LagThrows = true };
        var plain = new Plain();
        var host = Host((SyncKind.MySql, a), (SyncKind.SqlServer, b), (SyncKind.PostgreSql, c), (SyncKind.Files, plain));
        var cfg = new ClusterConfig { SyncJobs = { Job("ja", "a", SyncKind.MySql), Job("jb", "b", SyncKind.SqlServer), Job("jc", "c", SyncKind.PostgreSql), Job("jp", "plain", SyncKind.Files) } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        var lags = await host.GetReplicaLagsAsync(CancellationToken.None);
        Assert.Equal(new[] { "a", "b", "c", "plain" }, lags.Select(l => l.JobName).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(3), lags[0].Lag);
        Assert.Equal("复制线程异常停止", lags[1].BlockReason);
        Assert.Contains("滞后检测异常", lags[2].BlockReason);
        Assert.False(lags[3].Implemented);
        Assert.Equal(lags.Select(l => l.JobName), host.GetReplicaLags().Select(l => l.JobName)); // 旧入口语义不变
    }

    // ---------------- DBM-11：备角色校验失败时的安全收敛 ----------------

    [Fact]
    public async Task DBM11_备角色校验失败_调用安全收敛入口_主角色不调()
    {
        var p = new Prog { Name = "db1", Validate = () => "连接失败" };
        var host = Host((SyncKind.MySql, p));
        var cfg = new ClusterConfig { SyncJobs = { Job("j1", "db1") } };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        Assert.Contains(p.Calls, c => c == "EnterStandbySafeState");
        p.Calls.Clear();
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        Assert.DoesNotContain(p.Calls, c => c == "EnterStandbySafeState");
    }

    // ---------------- 任务原地热重载 ----------------

    [Fact]
    public async Task 原地重载_定义未变的任务不打断_变了的重建_删掉的停掉_新增的启动()
    {
        var keep = new Prog { Name = "keep" };
        var changed = new Prog { Name = "changed" };
        var added = new Prog { Name = "added" };
        var factory = new MapFactory((SyncKind.MySql, keep), (SyncKind.SqlServer, changed), (SyncKind.PostgreSql, added));
        var host = new SyncProviderHost(factory, _logs.Add);
        var before = new ClusterConfig { SyncJobs = { Job("jk", "keep", SyncKind.MySql), Job("jc", "changed", SyncKind.SqlServer) } };
        await host.RebuildAsync(before, NodeRole.Primary, CancellationToken.None);
        keep.Calls.Clear();
        changed.Calls.Clear();
        added.Calls.Clear();

        var after = new ClusterConfig
        {
            SyncJobs = { Job("jk", "keep", SyncKind.MySql), Job("jc", "changed", SyncKind.SqlServer, setting: "v2"), Job("ja", "added", SyncKind.PostgreSql) },
        };
        await host.ReloadJobsAsync(after, NodeRole.Primary, CancellationToken.None);
        Assert.DoesNotContain(keep.Calls, c => c is "Stop" || c.StartsWith("Start:")); // 原样保留，运行时不被打断
        Assert.Contains(changed.Calls, c => c == "Stop");
        Assert.Contains(changed.Calls, c => c == "Start:Primary");
        Assert.Contains(added.Calls, c => c == "Start:Primary");

        var removed = new ClusterConfig { SyncJobs = { Job("jk", "keep", SyncKind.MySql) } };
        await host.ReloadJobsAsync(removed, NodeRole.Primary, CancellationToken.None);
        Assert.Contains(changed.Calls, c => c == "Stop");
        Assert.Contains(added.Calls, c => c == "Stop");
        Assert.Single(host.GetAllStatuses());
    }

    // ---------------- 文件 Provider 的三项能力经组合根桥接 ----------------

    private sealed class TempDirs : IDisposable
    {
        public TempDirs()
        {
            Root = Path.Combine(Path.GetTempPath(), "hotha-cap-" + Guid.NewGuid().ToString("N"));
            Source = Path.Combine(Root, "src");
            Dest = Path.Combine(Root, "dst");
            State = Path.Combine(Root, "state");
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(Dest);
        }

        public string Root { get; }
        public string Source { get; }
        public string Dest { get; }
        public string State { get; }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { /* 尽力而为 */ }
        }
    }

    private static SyncJobDefinition FilesJob(string id, string name, string source, string dest) => new()
    {
        Id = id, Name = name, Kind = SyncKind.Files, Enabled = true,
        Settings = new Dictionary<string, string> { ["SourceDir"] = source, ["DestDir"] = dest },
    };

    /// <summary>声明了能力契约接口的 Provider：优先走接口，而不是按具体类型桥接。</summary>
    private sealed class Declaring : ISyncProvider, IManualResync, IVerifyDifferences, IJobSetValidator
    {
        public string Id => "declaring";
        public string DisplayName => "声明接口的替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(SyncJobDefinition job) => Task.CompletedTask;
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new();
        public Task<string?> FullMirrorAsync(SyncJobDefinition job, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>?> GetVerifyDifferencesAsync(SyncJobDefinition job, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(Array.Empty<string>());
        public IReadOnlyList<string> ValidateJobSet(IEnumerable<SyncJobDefinition> jobs) => Array.Empty<string>();
    }

    [Fact]
    public void 能力桥接_文件Provider被识别为支持完全镜像_双向校验_跨任务校验()
    {
        // 文件 Provider 尚未声明契约接口，但方法已具备：按具体类型桥接
        var files = new Ha.Sync.Files.FileSyncProvider(Path.Combine(Path.GetTempPath(), "hotha-cap-bridge-" + Guid.NewGuid().ToString("N")));
        Assert.NotNull(ProviderCapabilities.FullMirror(files));
        Assert.NotNull(ProviderCapabilities.VerifyDifferences(files));
        Assert.NotNull(ProviderCapabilities.JobSetValidator(files));
        // 声明了契约接口的 Provider 优先走接口
        var declaring = new Declaring();
        Assert.Same(declaring, ((Delegate)ProviderCapabilities.FullMirror(declaring)!).Target);
        // 三项能力都没有的 Provider 为 null：宿主回退到通用路径
        Assert.Null(ProviderCapabilities.FullMirror(new Prog()));
        Assert.Null(ProviderCapabilities.FullMirror(new Plain()));
        Assert.Null(ProviderCapabilities.VerifyDifferences(new Plain()));
    }

    [Fact]
    public async Task 人工校验_声明了双向差异能力的Provider走新路径()
    {
        var host = Host((SyncKind.Files, new Declaring()));
        await host.RebuildAsync(new ClusterConfig { SyncJobs = { Job("j1", "声明", SyncKind.Files) } }, NodeRole.Primary, CancellationToken.None);
        var result = await host.VerifyJobAsync("j1", CancellationToken.None);
        Assert.Null(result.Error);
        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("两侧无差异"));
    }

    [Fact]
    public async Task 完全镜像_经宿主转到文件Provider_完全镜像能力未被宿主自己的回退路径吞掉()
    {
        using var dirs = new TempDirs();
        var files = new Ha.Sync.Files.FileSyncProvider(dirs.State);
        var host = new SyncProviderHost(new MapFactory((SyncKind.Files, files)), _logs.Add);
        var cfg = new ClusterConfig { SyncJobs = { FilesJob("jf", "站点", dirs.Source, dirs.Dest) } };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        var (handled, error) = await host.FullMirrorAsync("jf", CancellationToken.None);
        Assert.True(handled); // 交给了文件 Provider 的完全镜像（没有传输通道时它如实返回原因）
        Assert.NotNull(error);
        Assert.Contains("传输", error);
        Assert.Equal((false, (string?)null), await host.FullMirrorAsync("no-such", CancellationToken.None)); // 无运行时：回退到通用路径
    }

    [Fact]
    public async Task 跨任务校验_目标目录重叠而源目录不同_被拒绝()
    {
        using var dirs = new TempDirs();
        var files = new Ha.Sync.Files.FileSyncProvider(dirs.State);
        var host = new SyncProviderHost(new MapFactory((SyncKind.Files, files)), _logs.Add);
        var other = Path.Combine(dirs.Root, "other-src");
        Directory.CreateDirectory(other);
        var cfg = new ClusterConfig
        {
            SyncJobs = { FilesJob("j1", "甲", dirs.Source, dirs.Dest), FilesJob("j2", "乙", other, dirs.Dest) },
        };
        var conflicts = host.ValidateJobSet(cfg);
        Assert.NotEmpty(conflicts); // 两个任务会互相删掉对方推送的文件：单任务校验看不出来
        cfg.SyncJobs[1].Settings["DestDir"] = Path.Combine(dirs.Root, "dst2");
        Assert.Empty(host.ValidateJobSet(cfg));
    }
}
