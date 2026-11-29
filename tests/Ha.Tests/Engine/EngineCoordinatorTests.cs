using System.Text.Json;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 角色协调器的引擎级回归（DESIGN §8）：心跳回调只写观测、变更经串行执行器、切换日志、计划内切换的时序。
/// 用替身把 VIP / 受控服务 / 宿主钩子的每次调用记到共享时间线上，断言次数与先后次序。
/// 固定端口 25600 段，改写 HOTHA_CONFIG_DIR——必须与其它引擎类串行。
/// </summary>
[Collection("EnvSensitive")]
public class EngineCoordinatorTests : IDisposable
{
    private const int P = 25600;
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-co-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
    // 跨线程标志：xunit 每个用例新建一个实例，各自独立
    private volatile bool _peerSending;
    private volatile bool _stopWriter;
    private int _pingCalls;

    public EngineCoordinatorTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        _peerSending = false;
        _stopWriter = true;
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力而为 */ }
    }

    private static ClusterConfig Cfg(string self, string peer, int port, int? peerPort, bool prefer, string peerAddress = "127.0.0.1") => new()
    {
        Name = "co-cluster",
        PreferPrimary = prefer,
        Self = new NodeInfo { Name = self, PeerAddress = peerAddress, LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = peer, PeerAddress = peerAddress },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = port, PeerPort = peerPort },
        Vip = new VipConfig { Ip = "203.0.113.200", PrefixLength = 24 },
    };

    private static ClusterConfig Clone(ClusterConfig cfg) =>
        JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(cfg))!;

    private static ClusterEngine NewEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost host,
        EngineDoubles.FakeVip? vip = null, EngineDoubles.FakeServices? services = null,
        Func<string, Task>? onPrimary = null, Func<string, Task>? onStandby = null,
        Func<string, int, Task<string?>>? peerTakeover = null, EventHookRunner? hooks = null)
    {
        var engine = new ClusterEngine(cfg, log, host, onPrimary, onStandby, peerTakeover, null, hooks);
        if (vip is not null) engine.VipController = vip;
        if (services is not null) engine.ServiceController = services;
        return engine;
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan budget, string what)
    {
        Assert.True(await TestWait.UntilAsync(condition, budget), $"等待超时（{budget.TotalSeconds:0}s）：{what}");
    }

    /// <summary>起一个单机引擎并等它协商成主（对端不在线，协商窗 10s），再让开「刚升主」的豁免期。</summary>
    private static async Task<ClusterEngine> StartSinglePrimaryAsync(ClusterConfig cfg, RingEventLog log,
        ISyncProviderHost host, EngineDoubles.FakeVip vip, string peerAddress = "127.0.0.1",
        EngineDoubles.FakeServices? services = null, Func<string, Task>? onStandby = null)
    {
        cfg.Peer.PeerAddress = peerAddress;
        cfg.Self.PeerAddress = peerAddress;
        var engine = NewEngine(cfg, log, host, vip, services, onStandby: onStandby);
        await engine.StartAsync(CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20)),
            $"20s 内未协商成主（{engine.Snapshot().MyRole}）");
        await Task.Delay(800);
        return engine;
    }

    /// <summary>等到各引擎角色落定且没有变更在执行：角色翻转发生在变更末尾，之后的收尾仍在执行器上进行，
    /// 此刻发起的人工操作会被「已有角色变更进行中」拒绝。</summary>
    private static Task WaitForIdle(params ClusterEngine[] engines) =>
        WaitFor(() => engines.All(e => e.Snapshot().Transition is null && e.Snapshot().MyRole != NodeRole.Unknown),
            TimeSpan.FromSeconds(15), "变更执行完毕（执行器空闲）");

    private static long LoggedEpoch(RingEventLog log) =>
        long.Parse(log.Snapshot().Last(e => e.Message.Contains("epoch=")).Message
            .Substring(eIndexOf(log) + "epoch=".Length).TrimEnd());

    private static int eIndexOf(RingEventLog log) =>
        log.Snapshot().Last(e => e.Message.Contains("epoch=")).Message.LastIndexOf("epoch=", StringComparison.Ordinal);

    /// <summary>后台持续发送伪造的对端心跳，直到 <see cref="_peerSending"/> 清零。</summary>
    private Task ForgerLoopAsync(EngineDoubles.HeartbeatForger forger, int port, string node, NodeRole role, long epoch,
        EngineDoubles.ForgedExtension? extension = null)
    {
        _peerSending = true;
        return Task.Run(async () =>
        {
            while (_peerSending)
            {
                await forger.SendAsync(port, forger.Build(node, role, epoch, extension));
                await Task.Delay(150);
            }
        });
    }

    // ============================ ENG-03：心跳回调只写观测 ============================

    [Fact]
    public async Task ENG03_连续五个对端主心跳_降备只执行一次_钩子落盘解绑各一次()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        long standbyHooks = 0;
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P, null, true), log, host, vip,
            onStandby: _ => { Interlocked.Increment(ref standbyHooks); return Task.CompletedTask; });
        try
        {
            Assert.True(vip.Held);
            var peerEpoch = LoggedEpoch(log) + 1000;
            using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
            for (var i = 0; i < 5; i++)
            {
                await forger.SendAsync(P, forger.Build("CO-PEER", NodeRole.Primary, peerEpoch));
                await Task.Delay(40);
            }
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(8), "让位于代次更高的对端");
            await Task.Delay(1200); // 再给后续心跳到达的时间

            string Dump() => $"{timeline}\n" + string.Join("\n", log.Snapshot().Select(e => $"[{e.Level}] {e.Message}"));
            Assert.True(Interlocked.Read(ref standbyHooks) == 1, $"降备钩子应只调用一次：{Dump()}");
            Assert.True(timeline.Count("A.Host.DemoteAll") == 1, $"数据降级应只执行一次：{Dump()}");
            Assert.True(timeline.Count("A.Vip.Unbind(held=True)") == 1, $"解绑应只执行一次：{Dump()}");
            Assert.True(log.Snapshot().Count(e => e.Message.Contains("成为备节点")) == 1, $"状态落盘应只一次：{Dump()}");
            // 「双主冲突」四个字会出现在同一次降备的判定日志与角色日志里；只数仲裁告警本身
            Assert.True(log.Snapshot().Count(e => e.Message.StartsWith("双主冲突仲裁")) == 1, $"仲裁告警应只有一条：{Dump()}");
            Assert.True(a.Snapshot().LastFailoverReason == "DualPrimaryResolution", $"归因：{a.Snapshot().LastFailoverReason}｜{Dump()}");
            Assert.True(!vip.Held, $"降备后 VIP 不应仍在本机：{Dump()}");
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ ENG-01/05：切换会话 ============================

    [Fact]
    public async Task ENG01_05_切换会话期间对端发来更高代次主心跳_本机不自行降级_归因手动倒换()
    {
        var timeline = new EngineDoubles.Timeline();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var b = NewEngine(Cfg("CO-B", "CO-A", P + 1, P, false), logB, hostB, vipB);
        var a = NewEngine(Cfg("CO-A", "CO-B", P, P + 1, true), logA, hostA, vipA, peerTakeover: (_, _) => b.AcceptPeerDirectedTakeoverAsync());
        // 排空期间（本机仍是主、已冻结）对端发来代次高得多的「主节点」心跳：正是旧流程里被仲裁打回备机的时点
        hostA.OnDrain = () =>
        {
            using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
            for (var i = 0; i < 3; i++)
            {
                forger.SendAsync(P, forger.Build("CO-B", NodeRole.Primary, LoggedEpoch(logA) + 100_000)).GetAwaiter().GetResult();
                Thread.Sleep(60);
            }
        };
        await b.StartAsync(CancellationToken.None);
        await a.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            await WaitForIdle(a, b);
            Assert.Null(await a.ManualFailoverAsync());

            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, b.Snapshot().MyRole);
            Assert.Equal("ManualCommand", a.Snapshot().LastFailoverReason);
            Assert.Equal("PeerDirected", b.Snapshot().LastFailoverReason);
            Assert.DoesNotContain(logA.Snapshot(), e => e.Message.Contains("双主冲突"));
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("对端已升主并确认"));
            Assert.Equal(1, timeline.Count("A.Host.DemoteAll"));
            Assert.Equal(1, timeline.Count("B.Host.PromoteAll"));
            // 先让出、后对端升主：全程不存在双主
            Assert.True(timeline.IndexOf("A.Vip.Unbind(held=True)") < timeline.IndexOf("B.Host.PromoteAll"), timeline.ToString());
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    /// <summary>
    /// 主控在重构前的全量回归里实测到的偶发失败：手动倒换后期望归因 <c>ManualCommand</c>，
    /// 高负载下却得到 <c>DualPrimaryResolution</c>——对端升主后立刻发来代次更高的主心跳，本机在确认窗口里
    /// 被双主仲裁抢先让位。这里把那个时序做成确定性的：对端升主成功的那一刻，在回调里同步再灌一批
    /// 「Primary、代次高得多」的报文，然后才让本机的切换流程继续。结论不依赖报文何时被处理——
    /// 无论它们在本机收尾期间还是之后到达，本机此刻都已经是备节点（先让出、后对端升主），不存在被仲裁
    /// 改写归因的路径；用例里没有任何为时序服务的 sleep。
    /// </summary>
    [Fact]
    public async Task ENG05_对端升主后立刻发来更高代次的主心跳_本机归因仍是手动倒换()
    {
        var timeline = new EngineDoubles.Timeline();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var b = NewEngine(Cfg("CO-B", "CO-A", P + 27, P + 28, false), logB, hostB, vipB);
        long injected = 0;
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 28, P + 27, true), logA, hostA, vipA,
            peerTakeover: (_, _) =>
            {
                // 对端升主成功的那一刻起，它的心跳就是「Primary 且代次更高」；再人为叠一批同样含义的报文，
                // 让「对端的主节点心跳」与「本机的收尾」确定地重叠
                var promoted = b.AcceptPeerDirectedTakeoverAsync().GetAwaiter().GetResult();
                if (promoted is null)
                {
                    using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
                    for (var i = 0; i < 5; i++)
                    {
                        forger.SendAsync(P + 28, forger.Build("CO-B", NodeRole.Primary, LoggedEpoch(logA) + 100_000))
                            .GetAwaiter().GetResult();
                    }
                    Interlocked.Add(ref injected, 5);
                }
                return Task.FromResult(promoted);
            });
        await b.StartAsync(CancellationToken.None);
        await a.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            await WaitForIdle(a, b);
            Assert.Null(await a.ManualFailoverAsync());

            Assert.Equal(5, Interlocked.Read(ref injected));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, b.Snapshot().MyRole);
            Assert.Equal("ManualCommand", a.Snapshot().LastFailoverReason); // 不是 DualPrimaryResolution
            Assert.Equal("PeerDirected", b.Snapshot().LastFailoverReason);
            Assert.DoesNotContain(logA.Snapshot(), e => e.Message.Contains("双主冲突"));
            Assert.Equal(1, timeline.Count("A.Host.DemoteAll"));
            Assert.Equal(1, timeline.Count("B.Host.PromoteAll"));
            // 本机先解绑让出，对端才升主，之后本机才做数据降级
            Assert.True(timeline.IndexOf("A.Vip.Unbind(held=True)") < timeline.IndexOf("B.Host.PromoteAll"), timeline.ToString());
            Assert.True(timeline.IndexOf("B.Host.PromoteAll") < timeline.IndexOf("A.Host.DemoteAll"), timeline.ToString());
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    // ============================ ENG-04：切换中途崩溃 ============================

    [Fact]
    public async Task ENG04_升主途中崩溃_重启后残留VIP被清理_对端保持主_本机为备()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "X");
        var cfg = Cfg("CO-X", "CO-P", P + 2, null, true);
        cfg.Heartbeat.FailOnHeartbeatOnly = true;
        var host = new EngineDoubles.HookHost(timeline, "X", "db");
        var log = new RingEventLog();
        var crashHere = false;
        var crashed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ClusterEngine x = null!;
        vip.OnBound = () =>
        {
            if (!crashHere) return;
            crashHere = false;
            // 绑定 VIP 之后进程「崩溃」：不走停止流程，VIP 与切换日志原样留下
            x.AbandonForTestAsync().GetAwaiter().GetResult();
            crashed.TrySetResult(true);
            throw new InvalidOperationException("模拟进程崩溃");
        };
        x = NewEngine(cfg, log, host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        var peerTask = ForgerLoopAsync(forger, P + 2, "CO-P", NodeRole.Primary, 5000);
        await x.StartAsync(CancellationToken.None);
        ClusterEngine? x2 = null;
        try
        {
            await WaitFor(() => x.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(10), "在任者优先：对端是主，本机以备回归");
            _peerSending = false;
            await peerTask;
            // 对端判死 → 本机接管 → 绑定 VIP 之后崩溃
            crashHere = true;
            await TestWait.Within(crashed.Task, TimeSpan.FromSeconds(15), "接管流程走到绑定 VIP 并崩溃");
            Assert.False(x.IsRunning);
            Assert.True(vip.Held, "崩溃后 VIP 应残留（没有走停止流程）");
            var journal = new TransitionJournal();
            var (entry, _) = journal.Read();
            Assert.Equal("Promote", entry?.Kind);
            Assert.Equal("绑定虚拟 IP", entry?.Step);

            // 重启：同一份配置、同一块「网卡」（VIP 仍残留）、对端仍是主
            peerTask = ForgerLoopAsync(forger, P + 2, "CO-P", NodeRole.Primary, 5000);
            var log2 = new RingEventLog();
            x2 = NewEngine(cfg, log2, new EngineDoubles.HookHost(timeline, "X2", "db"), vip);
            await x2.StartAsync(CancellationToken.None);
            // 启动流程返回之前就解绑——不论即将成为什么角色；不能等到协商之后的降备或备机周期复核去清
            Assert.False(vip.Held, "StartAsync 返回时残留 VIP 就应已被解绑");
            Assert.Contains(log2.Snapshot(), e => e.Message.Contains("启动时发现本机残留 VIP，已解绑"));
            await WaitFor(() => x2.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "重启后对端仍是主：本机应为备");
            Assert.False(vip.Held, "重启后残留 VIP 必须被清理");
            Assert.Contains(log2.Snapshot(), e => e.Message.Contains("上次角色变更未完成"));
            Assert.Contains(log2.Snapshot(), e => e.Message.Contains("残留 VIP"));
            // 角色在降备变更的第 4 步就已翻成备节点，切换日志要到第 5 步（数据降级）走完才清：等日志清了再断言，
            // 否则角色刚翻转那一刻读到的是仍在进行的变更
            await WaitFor(() => journal.Read().Entry is null, TimeSpan.FromSeconds(15), "协商进入备节点：未完成的变更就此了结（切换日志清空）");
            Assert.Equal((null, false), journal.Read());
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            if (x2 is not null) await x2.DisposeAsync();
            await x.DisposeAsync();
        }
    }

    // ============================ ENG-06 / ENG-07：接管仲裁的确认 ============================

    [Fact]
    public async Task ENG06_心跳超时即切换_对端Agent端口被拒即主机活着_不切_恢复不应答后才切()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "S");
        var host = new EngineDoubles.HookHost(timeline, "S", "db");
        var log = new RingEventLog();
        var cfg = Cfg("CO-S", "CO-P", P + 3, null, false);
        cfg.Heartbeat.FailOnHeartbeatOnly = true;
        var engine = NewEngine(cfg, log, host, vip);
        var agentAlive = true;
        engine.PeerAgentProbeOverride = (_, _) => Task.FromResult(agentAlive);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        var peerTask = ForgerLoopAsync(forger, P + 3, "CO-P", NodeRole.Primary, 1);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby && engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(15), "备机先看到对端在线");
            _peerSending = false;
            await peerTask;
            await Task.Delay(6000);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole); // 对端 Agent 端口仍应答（RST=主机活着）：不切
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("传输端口仍应答"));

            agentAlive = false;
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(10), "对端端口不再应答后应接管");
            Assert.Equal("HeartbeatTimeout", engine.Snapshot().LastFailoverReason);
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG07_无见证_对端ping前两窗不通第三窗通_不切_连续不通才切()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "S");
        var host = new EngineDoubles.HookHost(timeline, "S", "db");
        var log = new RingEventLog();
        var cfg = Cfg("CO-S", "CO-P", P + 4, null, false, "192.0.2.1"); // 非本机地址：探测不被豁免
        cfg.Heartbeat.FailOnHeartbeatOnly = false;
        var engine = NewEngine(cfg, log, host, vip);
        var flap = true;
        engine.PingOverride = _ =>
        {
            var n = Interlocked.Increment(ref _pingCalls);
            // 抖动：每三次通一次——连续不通的计数永远凑不满三窗
            return Task.FromResult(flap && n % 3 == 0);
        };
        engine.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(20), "无对端时按配置待命");
            await Task.Delay(TimeSpan.FromSeconds(13)); // 判死宽限 12s 之后再观察：确认计数一直在被「通」清零
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("仍 ping 通"));

            flap = false;
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(12), "连续三窗不通后应弱仲裁接管");
            Assert.Equal("WeakArbitration", engine.Snapshot().LastFailoverReason);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ============================ ENG-08：隔离恢复先看对端 ============================

    [Fact]
    public async Task ENG08_隔离期间对端升主_恢复连通后走降备而不是回绑VIP()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var cfg = Cfg("CO-A", "CO-PEER", P + 5, null, true);
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = true;
        cfg.GuardedServices = new List<string> { "HothaNoSuchServiceX" };
        var engine = NewEngine(cfg, log, host, vip);
        // 启动时见证可达（启动单机升主须有仲裁）；成主之后对端与见证全部不可达
        var witnessUp = true;
        engine.PingOverride = ip => Task.FromResult(witnessUp && ip == "127.0.0.2");
        await engine.StartAsync(CancellationToken.None);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        Task? peerTask = null;
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "见证可达：单机成主");
            witnessUp = false;
            await WaitFor(() => engine.Snapshot().Isolated, TimeSpan.FromSeconds(30), "双不可达应进入隔离自停");
            Assert.False(vip.Held);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole); // 隔离停止不是让位
            var bindsBefore = timeline.Count("A.Vip.Bind(force=False)");

            // 恢复期：对端已升主，见证重新可达
            peerTask = ForgerLoopAsync(forger, P + 5, "CO-PEER", NodeRole.Primary, 9000);
            engine.PingOverride = ip => Task.FromResult(ip == "127.0.0.2");
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "对端是主：本机应降备");
            Assert.False(engine.Snapshot().Isolated);
            Assert.False(vip.Held);
            Assert.Equal(bindsBefore, timeline.Count("A.Vip.Bind(force=False)")); // 没有回绑
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("隔离期间对端已升主"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ ENG-09：协商做备期间对端判死 ============================

    [Fact]
    public async Task ENG09_协商做备时停服务耗时3秒_期间对端判死_不出现升降交错()
    {
        var timeline = new EngineDoubles.Timeline();
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var svcB = new EngineDoubles.FakeServices(timeline, "B") { StopDelay = TimeSpan.FromSeconds(3) };
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 6, P + 7, true), new RingEventLog(), hostA, vipA);
        var cfgB = Cfg("CO-B", "CO-A", P + 7, P + 6, false);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        cfgB.GuardedServices = new List<string> { "SvcB" };
        var b = NewEngine(cfgB, new RingEventLog(), hostB, vipB, svcB);
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        try
        {
            await TestWait.Within(svcB.StopStarted.Task, TimeSpan.FromSeconds(15), "B 协商做备、开始停受控服务");
            await a.DisposeAsync(); // 停服务的 3s 里对端死了

            await WaitFor(() => b.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(15), "B 最终应接管");
            await Task.Delay(500);
            Assert.Equal(1, timeline.Count("B.Host.DemoteAll"));   // 协商的降备做完了一次
            Assert.Equal(1, timeline.Count("B.Host.PromoteAll"));   // 之后才接管一次
            // 停服务 → 数据降级先做完，才有绑 VIP / 数据升主：没有交错的半截状态
            Assert.True(timeline.IndexOf("B.Host.DemoteAll") < timeline.IndexOf("B.Vip.Bind"), timeline.ToString());
            Assert.True(timeline.IndexOf("B.Host.DemoteAll") < timeline.IndexOf("B.Host.PromoteAll"), timeline.ToString());
        }
        finally { await b.DisposeAsync(); }
    }

    // ============================ ENG-22：人工操作互斥 ============================

    [Fact]
    public async Task ENG22_两个人工操作同时到达_后到的被明确拒绝_只升主一次()
    {
        var timeline = new EngineDoubles.Timeline();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db") { DrainGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var b = NewEngine(Cfg("CO-B", "CO-A", P + 8, P + 9, false), new RingEventLog(), hostB, vipB);
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 9, P + 8, true), new RingEventLog(), hostA, vipA, peerTakeover: (_, _) => b.AcceptPeerDirectedTakeoverAsync());
        await b.StartAsync(CancellationToken.None);
        await a.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            await WaitForIdle(a, b);
            var first = a.ManualFailoverAsync(); // 走到排空就停在闸门上：变更确定在途
            await WaitFor(() => timeline.Count("A.Host.Drain") == 1, TimeSpan.FromSeconds(10), "第一次倒换进入排空");
            Assert.Equal("计划内切换中：第 4/8 步 终排空数据（业务已停止）", a.Snapshot().Transition);

            var second = await a.ManualFailoverAsync(); // 后到的：执行器忙
            Assert.Contains("进行中", second);
            Assert.Contains("未执行", second);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);

            hostA.DrainGate.SetResult(true);
            Assert.Null(await first);
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, b.Snapshot().MyRole);
            Assert.Equal(1, timeline.Count("B.Host.PromoteAll"));
            Assert.Equal(1, timeline.Count("A.Host.DemoteAll"));
        }
        finally
        {
            hostA.DrainGate.TrySetResult(true);
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    // ============================ 计划内切换的时序（FIL-01 / DBS-02 / DBM-04） ============================

    /// <summary>共享的「数据」：主机持续接受写入；副本只有在对端排空 / 本机追平时才追上。</summary>
    private sealed class DataStore
    {
        public readonly object Gate = new();
        public readonly List<string> PrimaryLog = new();
        public readonly List<string> Replica = new();
        public int Accepted;
        public bool WritePathFrozen; // 旧主冻结（数据库只读）之后不再接受写入

        public void CopyToReplica()
        {
            lock (Gate)
            {
                Replica.Clear();
                Replica.AddRange(PrimaryLog);
            }
        }
    }

    private sealed class DataHost : EngineDoubles.HookHost
    {
        private readonly DataStore _store;

        public DataHost(EngineDoubles.Timeline timeline, string node, DataStore store) : base(timeline, node, "db")
        {
            _store = store;
        }

        public override Task<IReadOnlyList<string>> FreezeAllAsync(CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Freeze");
            _store.WritePathFrozen = true; // 数据库置只读：应用此后的写入被拒绝
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public override Task<IReadOnlyList<string>> DrainAllAsync(TimeSpan totalBudget, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Drain");
            _store.CopyToReplica(); // 把截至当前的变更全部送达对端并确认
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public override Task<IReadOnlyList<string>> CatchUpAllForSwitchoverAsync(TimeSpan budget, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.CatchUp");
            _store.CopyToReplica(); // 备机拉平
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public override Task PromoteAllAsync()
        {
            // 新主数据升主的那一刻：旧主必须已经只读
            Timeline.Mark($"{Node}.PromoteSeen(oldPrimaryFrozen={_store.WritePathFrozen})");
            return base.PromoteAllAsync();
        }
    }

    [Fact]
    public async Task FIL01_计划内切换_窗口内最后一笔写入出现在新主上_且旧主先只读先解绑VIP()
    {
        var timeline = new EngineDoubles.Timeline();
        var store = new DataStore();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new DataHost(timeline, "A", store);
        var hostB = new DataHost(timeline, "B", store);
        var b = NewEngine(Cfg("CO-B", "CO-A", P + 10, P + 11, false), new RingEventLog(), hostB, vipB);
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 11, P + 10, true), new RingEventLog(), hostA, vipA, peerTakeover: (_, _) => b.AcceptPeerDirectedTakeoverAsync());
        await b.StartAsync(CancellationToken.None);
        await a.StartAsync(CancellationToken.None);
        _stopWriter = false;
        var writer = Task.Run(() =>
        {
            var n = 0;
            while (!_stopWriter)
            {
                Thread.Sleep(5); // 模拟业务持续写入
                lock (store.Gate)
                {
                    if (store.WritePathFrozen) continue; // 只读后写入被拒绝：不算「已接受」
                    store.PrimaryLog.Add("w" + (++n));
                    store.Accepted++;
                }
            }
        });
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            await WaitForIdle(a, b);
            Assert.Null(await a.ManualFailoverAsync());
            await Task.Delay(200);

            // RPO=0：旧主在切换窗口内接受的每一笔写入都在新主上
            lock (store.Gate)
            {
                Assert.Equal(store.PrimaryLog.Count, store.Accepted);
                Assert.True(store.PrimaryLog.Count > 100, $"写入量太小不足以覆盖切换窗口（{store.PrimaryLog.Count}）");
                Assert.True(store.Replica.SequenceEqual(store.PrimaryLog),
                    $"新主缺 {store.PrimaryLog.Count - store.Replica.Count} 笔窗口内的写入");
            }
            // 次序：冻结 → 排空 → 旧主解绑 VIP → 新主追平 → 新主数据升主 → 新主绑 VIP；
            // 新主数据升主时旧主已只读、已解绑（全程不存在两台都持 VIP 或都可写）
            var order = new[] { "A.Host.Freeze", "A.Host.Drain", "A.Vip.Unbind(held=True)", "B.Host.CatchUp", "B.PromoteSeen(oldPrimaryFrozen=True)", "B.Vip.Bind(force=False)" };
            var indices = order.Select(timeline.IndexOf).ToList();
            Assert.DoesNotContain(-1, indices);
            Assert.True(indices.SequenceEqual(indices.OrderBy(i => i)), timeline.ToString());
            Assert.False(vipA.Held);
            Assert.True(vipB.Held);
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, b.Snapshot().MyRole);
        }
        finally
        {
            _stopWriter = true;
            await writer;
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task 计划内切换_排空不成则取消降级并恢复服务_VIP不动()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { NotDrained = { "db" } };
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var cfg = Cfg("CO-A", "CO-PEER", P + 12, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var log = new RingEventLog();
        var promoteReached = false;
        var a = NewEngine(cfg, log, host, vip, services, peerTakeover: (_, _) => { promoteReached = true; return Task.FromResult<string?>("不应到达"); });
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        Task? peerTask = null;
        await a.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "协商成主");
            // 显式前置：协商当选的升主还有启动受控服务等收尾步骤，此刻提交切换会撞上「执行器忙」的拒绝
            // （对端指令类提交不等自动变更收尾）——等到执行器真正空闲，用例的因果链才确定
            await WaitFor(() => a.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "协商升主收尾完毕（执行器空闲）");
            var err = await a.AcceptPeerSwitchoverAsync("sess-drain-fail", 0);
            Assert.NotNull(err);
            Assert.Contains("未能排空", err);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held); // 不可逆点之前回滚：VIP 从未解绑
            Assert.Equal(0, timeline.Count("A.Vip.Unbind(held=True)"));
            var stopAt = timeline.LastIndexOf("A.Svc.Stop[SvcA]");
            Assert.True(stopAt > 0 && timeline.LastIndexOf("A.Svc.Start[SvcA]") > stopAt,
                $"回滚应在停服务之后重新拉起受控服务：{timeline}");
            Assert.Equal(1, timeline.Count("A.Host.Unfreeze"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("取消本机降级"));

            // 人工倒换同样坚持排空（对端须在线：对端离线时倒换直接拒绝，不停服）
            peerTask = ForgerLoopAsync(forger, P + 12, "CO-PEER", NodeRole.Standby, 3);
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(5), "对端在线");
            var manual = await a.ManualFailoverAsync();
            Assert.Contains("未能排空", manual);
            Assert.False(promoteReached);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Unbind(held=True)"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task 交接后对端未在期限内升主_主机收回主角色()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 13, null, true), log, host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        Task? peerTask = null;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-reclaim", 0));
            Assert.True(sw.ElapsedMilliseconds < 5000, "到达不可逆点即应答，不等收尾");
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.False(vip.Held);
            await WaitFor(() => a.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "让出后的收尾执行完毕");
            Assert.Equal((null, false), new TransitionJournal().Read());

            // 请求方还活着、却迟迟不以主节点身份出现（双备，也不在升主会话里）：交接时限 T2（随追平预算伸缩，缺省 38s）后本机收回，
            // 而不是等 20s 的双备收敛抢先升主——所以收回应发生在 T2 之后
            peerTask = ForgerLoopAsync(forger, P + 13, "CO-PEER", NodeRole.Standby, 1);
            var swReclaim = System.Diagnostics.Stopwatch.StartNew();
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(55), "逾期应收回主角色");
            Assert.True(swReclaim.Elapsed >= TimeSpan.FromSeconds(30), $"收回过早（{swReclaim.Elapsed.TotalSeconds:0}s）：双备收敛抢在交接时限之前升了主");
            // 角色翻转发生在变更执行中，切换日志要等整条变更走完才在收尾里清掉：直接读会撞上 Kind=Reclaim 残留
            // （满载时收尾被拉长，六波回归实测）——与上面「让出后」的等待同构，先等执行器空闲再断言
            await WaitFor(() => a.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "收回主角色的变更收尾完毕");
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("双备收敛"));
            Assert.True(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("收回主角色"));
            Assert.Equal((null, false), new TransitionJournal().Read());
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    // ============================ 协议版本 ============================

    [Fact]
    public async Task 协议版本_对端版本不同_计划内切换被拒并说明()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 14, null, true), new RingEventLog(), host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        var peerTask = ForgerLoopAsync(forger, P + 14, "CO-PEER", NodeRole.Standby, 1, new EngineDoubles.ForgedExtension { ProtocolVersion = 99 });
        try
        {
            await WaitFor(() => a.Snapshot().ProtocolCompatible == false, TimeSpan.FromSeconds(5), "应从对端心跳得知协议版本不同");
            var err = await a.ManualFailoverAsync();
            Assert.NotNull(err);
            Assert.Contains("版本不一致", err);
            Assert.Contains("完成两节点升级", err);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held);
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await a.DisposeAsync();
        }
    }

    // ============================ 维护 / 暂停 / 人工操作 ============================

    [Fact]
    public async Task 维护模式_期内对端死亡不自动接管_到期后接管_时长校验_跨实例保持()
    {
        var timeline = new EngineDoubles.Timeline();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var logB = new RingEventLog();
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 15, P + 16, true), new RingEventLog(), hostA, vipA);
        var cfgB = Cfg("CO-B", "CO-A", P + 16, P + 15, false);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var b = NewEngine(cfgB, logB, hostB, vipB);
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            Assert.NotNull(b.TryEnterMaintenance(TimeSpan.FromDays(400)));  // 超上限
            Assert.NotNull(b.TryEnterMaintenance(TimeSpan.FromSeconds(-5))); // 负值
            Assert.False(b.InMaintenance);
            Assert.Null(b.TryEnterMaintenance(TimeSpan.FromSeconds(8)));
            Assert.True(b.InMaintenance);
            Assert.NotNull(NodeStateStore.Load().MaintenanceUntilUtc); // 记在节点状态里，不是只放在引擎字段
            Assert.NotNull(b.Snapshot().InMaintenanceUntilLocal);

            await a.DisposeAsync(); // 对端死亡
            await Task.Delay(4000);
            Assert.Equal(NodeRole.Standby, b.Snapshot().MyRole);

            await WaitFor(() => b.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(15), "维护到期后应接管");
            Assert.Contains(logB.Snapshot(), e => e.Message.Contains("维护模式已到期"));
        }
        finally { await b.DisposeAsync(); }
    }

    [Fact]
    public async Task 暂停同步_快照标出暂停任务_恢复后清除()
    {
        var cfg = Cfg("CO-A", "CO-PEER", P + 17, null, true);
        cfg.SyncJobs.Add(new SyncJobDefinition { Id = "job-pay", Name = "支付库", Kind = SyncKind.Files, Enabled = true });
        var host = new SyncProviderHost(new SingleFactory(new ProgProvider()), _ => { });
        var vip = new EngineDoubles.FakeVip(new EngineDoubles.Timeline(), "A");
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip);
        try
        {
            await WaitFor(() => host.IsBuilt, TimeSpan.FromSeconds(10), "任务运行时应构建完成");
            await a.PauseSyncAsync();
            Assert.Equal(new[] { "job-pay" }, a.Snapshot().PausedJobs);
            await a.ResumeSyncAsync();
            Assert.Empty(a.Snapshot().PausedJobs);
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG23_选择数据源与完全镜像_不把原因写进角色字段()
    {
        var cfg = Cfg("CO-B", "CO-A", P + 18, null, false, "192.0.2.1");
        cfg.SyncJobs.Add(new SyncJobDefinition { Id = "job-1", Name = "业务库", Kind = SyncKind.Files, Enabled = true });
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "B");
        var engine = NewEngine(cfg, new RingEventLog(), new EngineDoubles.HookHost(timeline, "B", "db"), vip);
        engine.PingOverride = _ => Task.FromResult(false);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(20), "无对端待命");
            Assert.Null(await engine.ElectSourceAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            var record = NodeStateStore.Load().Jobs["job-1"];
            Assert.False(record.InitialSyncDone);
            Assert.Contains("选择数据源", record.ReseedReason);
            Assert.NotEqual("elect-source", record.LastRole);

            Assert.Null(await engine.ResyncJobAsync("job-1"));
            record = NodeStateStore.Load().Jobs["job-1"];
            Assert.Equal("完全镜像（人工）", record.ReseedReason);
            Assert.NotEqual("manual-resync", record.LastRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG25_待配对态_角色变更类操作一律拒绝()
    {
        var cfg = Cfg("CO-A", "", P + 19, null, true, "");
        cfg.Peer.Name = "";
        var vip = new EngineDoubles.FakeVip(new EngineDoubles.Timeline(), "A");
        var engine = NewEngine(cfg, new RingEventLog(), new EngineDoubles.HookHost(new EngineDoubles.Timeline(), "A"), vip);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal("PendingPair", engine.Snapshot().EngineState);
            Assert.Contains("待配对", await engine.ForceTakeoverAsync());
            Assert.Contains("待配对", await engine.ManualTakeoverAsync());
            Assert.Contains("待配对", await engine.ElectSourceAsync());
            Assert.Contains("待配对", await engine.AcceptPeerDirectedTakeoverAsync());
            Assert.Equal(NodeRole.Unknown, engine.Snapshot().MyRole);
            Assert.False(vip.Held);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ============================ 停止 ============================

    [Fact]
    public async Task 停止_先解绑VIP_再冻结写入_再停任务_卡死的reconcile不拖住停止()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { ReconcileBlocks = true };
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 20, null, true), new RingEventLog(), host, vip);
        try
        {
            await WaitFor(() => timeline.Count("A.Host.Reconcile:Primary") >= 1, TimeSpan.FromSeconds(5), "reconcile 应已起跑并卡死");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await a.StopAsync();
            Assert.True(sw.ElapsedMilliseconds < 6000, $"停止应在数秒内返回，实际 {sw.ElapsedMilliseconds}ms");
            Assert.False(vip.Held);
            Assert.True(timeline.IndexOf("A.Vip.Unbind(held=True)") < timeline.IndexOf("A.Host.Freeze"), timeline.ToString());
            Assert.True(timeline.IndexOf("A.Host.Freeze") < timeline.IndexOf("A.Host.StopAll"), timeline.ToString());
            Assert.False(a.IsRunning);
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task 停止_计划内切换排空途中_到安全点即停_不做回滚副作用()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { DrainGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var cfg = Cfg("CO-A", "CO-PEER", P + 21, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip, services: services);
        try
        {
            var sw = a.AcceptPeerSwitchoverAsync("sess-stop", 0);
            await WaitFor(() => timeline.Count("A.Host.Drain") == 1, TimeSpan.FromSeconds(10), "进入排空");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await a.StopAsync();
            Assert.True(watch.ElapsedMilliseconds < 8000, $"停止应随取消返回，实际 {watch.ElapsedMilliseconds}ms");
            Assert.NotNull(await sw); // 未到不可逆点：请求方拿到的是失败
            // 不可逆点之前被取消：不做「回滚到原角色」的副作用——停服务之后没有再拉起受控服务、没有重新绑定
            var drainAt = timeline.IndexOf("A.Host.Drain");
            Assert.True(drainAt > 0 && timeline.LastIndexOf("A.Svc.Start[SvcA]") < drainAt,
                $"排空之后不得重新拉起受控服务：{timeline}");
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
            Assert.False(vip.Held); // 停止流程自己解绑
            Assert.False(a.Snapshot().EngineRunning);
        }
        finally
        {
            host.DrainGate.TrySetResult(true);
            await a.DisposeAsync();
        }
    }

    // ============================ 其它 ============================

    [Fact]
    public async Task ENG33_心跳抖动_恢复日志限频()
    {
        var timeline = new EngineDoubles.Timeline();
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 22, null, true), log, new EngineDoubles.HookHost(timeline, "A"), new EngineDoubles.FakeVip(timeline, "A"));
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await forger.SendAsync(P + 22, forger.Build("CO-PEER", NodeRole.Standby, 1));
                await Task.Delay(250);
                await WaitFor(() => !a.Snapshot().PeerAlive, TimeSpan.FromSeconds(5), "单包后应重新判死");
            }
            Assert.True(log.Snapshot().Count(e => e.Message.Contains("心跳恢复")) <= 1);
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG61_协商当选主节点也触发Takeover钩子()
    {
        var cfg = Cfg("CO-A", "CO-PEER", P + 23, null, true);
        cfg.EventHooks.Add(new EventHookConfig { Trigger = "Takeover", Command = "cmd /c exit 0", TimeoutSec = 10 });
        var timeline = new EngineDoubles.Timeline();
        var log = new RingEventLog();
        var a = NewEngine(cfg, log, new EngineDoubles.HookHost(timeline, "A"), new EngineDoubles.FakeVip(timeline, "A"), hooks: new EventHookRunner(log));
        await a.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => log.Snapshot().Any(e => e.Message.Contains("事件钩子 [Takeover] 已执行")), TimeSpan.FromSeconds(25), "协商当选也应触发 Takeover 钩子");
            Assert.Equal("StartupNegotiation", a.Snapshot().LastFailoverReason);
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task 配置热应用_只改任务不重启引擎_不动VIP_改VIP才需要重启()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 24, null, true), new RingEventLog(), host, vip);
        try
        {
            var jobsOnly = Clone(a.CurrentConfig);
            jobsOnly.SyncJobs.Add(new SyncJobDefinition { Id = "job-new", Name = "新任务", Kind = SyncKind.Files, Enabled = true });
            jobsOnly.ConfigRevision = a.CurrentConfig.ConfigRevision + 1;
            var r1 = await a.ApplyConfigAsync(jobsOnly);
            Assert.Empty(r1.Errors);
            Assert.True(r1.ProvidersReloadedOnly);
            Assert.False(r1.EngineReloaded);
            Assert.Equal(1, timeline.Count("A.Host.ReloadJobs"));
            Assert.Equal(1, timeline.Count("A.Vip.Bind(force=False)")); // VIP 没有被解绑再回绑
            Assert.Equal(jobsOnly.SyncJobs.Count, a.CurrentConfig.SyncJobs.Count);
            Assert.Equal("job-new", Assert.Single(a.CurrentConfig.SyncJobs).Id);
            Assert.True(a.IsRunning);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);

            var hot = Clone(a.CurrentConfig);
            hot.Heartbeat.WitnessAddress = "127.0.0.2";
            hot.ConfigRevision++;
            var r2 = await a.ApplyConfigAsync(hot);
            Assert.Empty(r2.Errors);
            Assert.False(r2.ProvidersReloadedOnly);
            Assert.False(r2.EngineReloaded);
            Assert.Equal("127.0.0.2", a.CurrentConfig.Heartbeat.WitnessAddress);
            Assert.Equal(1, timeline.Count("A.Vip.Bind(force=False)"));

            var vipChange = Clone(a.CurrentConfig);
            vipChange.Vip.Ip = "203.0.113.201";
            vipChange.ConfigRevision++;
            Assert.Equal(ConfigReloadTier.EngineRestart, ClusterEngine.PlanConfigReload(a.CurrentConfig, vipChange).Tier);
            var r3 = await a.ApplyConfigAsync(vipChange);
            Assert.Contains(r3.Errors, e => e.Message.Contains("需要重启引擎"));
            Assert.Equal("203.0.113.200", a.CurrentConfig.Vip.Ip); // 未应用
            Assert.Same(r3, a.LastConfigApply);
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG02_升主代次取对端已持久化的下限_不因心跳样本落后一个间隔而不够高()
    {
        // 对端刚刚又发生过一次角色变更：心跳里的 Epoch 还是旧值，EpochFloor 已是新值
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "S");
        var host = new EngineDoubles.HookHost(timeline, "S", "db");
        var log = new RingEventLog();
        var engine = NewEngine(Cfg("CO-S", "CO-PEER", P + 25, null, false), log, host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(NodeStateStore.GetOrCreateToken().Token);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(20), "无对端待命");
            for (var i = 0; i < 3; i++)
            {
                await forger.SendAsync(P + 25, forger.Build("CO-PEER", NodeRole.Standby, 5,
                    new EngineDoubles.ForgedExtension { EpochFloor = 777 }));
                await Task.Delay(150);
            }
            await WaitFor(() => engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(3), "收到带代次下限的对端心跳");
            Assert.Null(await engine.AcceptPeerDirectedTakeoverAsync());
            // 只按样本抬升是 6（=5+1），对端此刻的真实代次是 777：升主后必须严格高于它
            Assert.Equal(778, LoggedEpoch(log));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG24_自动回切卡在数据未追平时_快照说明卡在哪_追平后先让出再升主()
    {
        // 真实双引擎：现任主机 P 先单机成主，R 以备回归；R 的自动回切须经「请求 P 让出 → P 解绑 VIP 降备 → R 升主」，
        // 不能像此前那样对端仍是主就直接升主（ENG2-01）
        var timeline = new EngineDoubles.Timeline();
        var vipR = new EngineDoubles.FakeVip(timeline, "R");
        var vipP = new EngineDoubles.FakeVip(timeline, "P");
        var hostR = new EngineDoubles.HookHost(timeline, "R", "mysql-prod") { JobState = "Syncing", JobLagSeconds = "12" };
        var hostP = new EngineDoubles.HookHost(timeline, "P", "mysql-prod");
        var logP = new RingEventLog();
        var cfgP = Cfg("CO-P", "CO-R", P + 27, P + 26, false);
        var p = NewEngine(cfgP, logP, hostP, vipP);
        var cfgR = Cfg("CO-R", "CO-P", P + 26, P + 27, true);
        cfgR.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        var r = new ClusterEngine(cfgR, new RingEventLog(), hostR, peerSwitchover: (_, sid, _, _) => p.AcceptPeerSwitchoverAsync(sid));
        r.VipController = vipR;
        await p.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => p.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "P 单机成主");
            await r.StartAsync(CancellationToken.None);
            await WaitFor(() => r.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "对端是主：本机以备回归");
            // 时间门（稳定 1s）早已满足，卡的是数据：快照必须说出来，而不是只能翻日志
            await WaitFor(() => r.Snapshot().FailbackGate?.Contains("等待数据追平") == true, TimeSpan.FromSeconds(8), "快照应说明卡在数据追平");
            Assert.Contains("mysql-prod", r.Snapshot().FailbackGate);
            Assert.Contains("滞后 12", r.Snapshot().FailbackGate);
            Assert.Equal(NodeRole.Standby, r.Snapshot().MyRole); // 没有被自动回切
            Assert.Equal(0, timeline.Count("R.Vip.Bind"));

            hostR.JobState = "CaughtUp";
            hostR.JobLagSeconds = null;
            await WaitFor(() => r.Snapshot().MyRole == NodeRole.Primary && p.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(20),
                "追平并保持 1s 后应自动回切");
            Assert.Equal("AutoFailback", r.Snapshot().LastFailoverReason);
            Assert.Equal("PeerDirected", p.Snapshot().LastFailoverReason); // 对端是被叫让出的，不是被双主仲裁打回备机的
            // 先让出、后升主：现任主机解绑 VIP 在本机数据升主与绑定之前，全程不存在双主 / 双 VIP
            Assert.True(timeline.IndexOf("P.Vip.Unbind(held=True)") < timeline.IndexOf("R.Host.PromoteAll"), timeline.ToString());
            Assert.True(timeline.IndexOf("P.Vip.Unbind(held=True)") < timeline.IndexOf("R.Vip.Bind(force=False)"), timeline.ToString());
            Assert.DoesNotContain(logP.Snapshot(), e => e.Message.Contains("双主冲突"));
            Assert.False(vipP.Held);
            Assert.True(vipR.Held);
        }
        finally
        {
            await r.DisposeAsync();
            await p.DisposeAsync();
        }
    }

    // ---------------- 测试用的最小 Provider 与工厂 ----------------

    private sealed class SingleFactory : ISyncProviderFactory
    {
        private readonly ISyncProvider _provider;
        public SingleFactory(ISyncProvider provider) => _provider = provider;
        public ISyncProvider? Resolve(SyncKind kind) => _provider;
        public ISyncProvider? ResolveById(string providerId) => _provider;
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    private sealed class ProgProvider : ISyncProvider
    {
        public string Id => "prog";
        public string DisplayName => "可编程替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(SyncJobDefinition job) => Task.CompletedTask;
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new() { JobId = jobId, State = "CaughtUp" };
    }
}
