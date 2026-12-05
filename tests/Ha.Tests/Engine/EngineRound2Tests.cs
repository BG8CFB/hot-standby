using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 第二轮引擎审核缺陷（ENG2-xx）的引擎级回归。用替身把 VIP / 受控服务 / 宿主钩子的每次调用记到共享时间线上，
/// 用伪造对端心跳构造「对端仍是主 / 对端在升主会话里 / 对端掉线」等时序。
/// 固定端口 25700 段，改写 HOTHA_CONFIG_DIR——必须与其它引擎类串行。
/// </summary>
[Collection("EnvSensitive")]
public class EngineRound2Tests : IDisposable
{
    private const int P = 25700;
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-r2-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
    private volatile bool _peerSending;

    public EngineRound2Tests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        _peerSending = false;
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力而为 */ }
    }

    private static ClusterConfig Cfg(string self, string peer, int port, int? peerPort, bool prefer, string peerAddress = "127.0.0.1") => new()
    {
        Name = "r2-cluster",
        PreferPrimary = prefer,
        Self = new NodeInfo { Name = self, PeerAddress = peerAddress, LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = peer, PeerAddress = peerAddress },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = port, PeerPort = peerPort },
        Vip = new VipConfig { Ip = "203.0.113.200", PrefixLength = 24 },
    };

    private static ClusterEngine NewEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost host,
        EngineDoubles.FakeVip? vip = null, EngineDoubles.FakeServices? services = null,
        Func<string, int, Task<string?>>? peerDemote = null,
        Func<string, string, int, Task<string?>>? peerPromote = null,
        Func<string, string, int, int, Task<string?>>? peerSwitchover = null)
    {
        var engine = new ClusterEngine(cfg, log, host, null, null, null, peerDemote, null, peerSwitchover, peerPromote);
        if (vip is not null) engine.VipController = vip;
        if (services is not null) engine.ServiceController = services;
        return engine;
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan budget, string what)
    {
        Assert.True(await TestWait.UntilAsync(condition, budget), $"等待超时（{budget.TotalSeconds:0}s）：{what}");
    }

    private static string Dump(EngineDoubles.Timeline timeline, RingEventLog log) =>
        $"{timeline}\n" + string.Join("\n", log.Snapshot().Select(e => $"[{e.Level}] {e.Message}"));

    /// <summary>起一个单机引擎并等它协商成主（对端不在线，协商窗 10s）。</summary>
    private static async Task<ClusterEngine> StartSinglePrimaryAsync(ClusterConfig cfg, RingEventLog log, ISyncProviderHost host,
        EngineDoubles.FakeVip vip, EngineDoubles.FakeServices? services = null,
        Func<string, int, Task<string?>>? peerDemote = null, Func<string, string, int, Task<string?>>? peerPromote = null)
    {
        var engine = NewEngine(cfg, log, host, vip, services, peerDemote, peerPromote);
        await engine.StartAsync(CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20)),
            $"20s 内未协商成主（{engine.Snapshot().MyRole}）");
        await Task.Delay(600);
        return engine;
    }

    private Task ForgerLoopAsync(EngineDoubles.HeartbeatForger forger, int port, Func<HeartbeatMessage> build)
    {
        _peerSending = true;
        return Task.Run(async () =>
        {
            while (_peerSending)
            {
                // 引擎尚未绑定端口的窗口里，UDP 对端回的 ICMP 端口不可达会让下一包 SendAsync 抛
                // SocketException(10054)——吞掉重试，不让伪造循环静默死亡（flaky 源，乙篇 R3 测试核查指出）
                try { await forger.SendAsync(port, build()); }
                catch (SocketException) { /* 引擎端口尚未就绪：重试 */ }
                catch (ObjectDisposedException) { break; }
                await Task.Delay(150);
            }
        });
    }

    private static string Token() => NodeStateStore.GetOrCreateToken().Token;

    // ============================ ENG2-01：自动回切 / 手动接管不得在现任主仍是主时升主 ============================

    [Fact]
    public async Task ENG201_自动回切_现任主机未让出_备机不升主不绑VIP_快照说明原因()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var host = new EngineDoubles.HookHost(timeline, "R", "mysql-prod");
        var log = new RingEventLog();
        var cfg = Cfg("CO-R", "CO-PEER", P, null, true);
        cfg.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        // 让出通道谎称成功：现任主机其实还在以主节点身份发心跳。升主前必须复核出来，不能照单升主
        var engine = NewEngine(cfg, log, host, vip, peerDemote: (_, _) => Task.FromResult<string?>(null));
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P, () => forger.Build("CO-PEER", NodeRole.Primary, 500));
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "对端是主：本机以备回归");
            // 门控（稳定 1s + 追平保持 1s）很快满足 → 自动回切发起 → 让出请求「成功」→ 升主前复核：对端仍是主 → 取消
            await WaitFor(() => log.Snapshot().Any(e => e.Message.Contains("仍以主节点身份运行")), TimeSpan.FromSeconds(15), "升主前应复核出对端仍是主");
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("R.Vip.Bind"));
            Assert.NotEqual("AutoFailback", engine.Snapshot().LastFailoverReason);
            // 「仍以主节点身份运行」的日志先于回切失败原因进入快照，等快照里读得到再断言
            await WaitFor(() => engine.Snapshot().FailbackGate?.Contains("上次回切未完成") == true, TimeSpan.FromSeconds(5),
                "快照的回切门控应说明上次回切未完成");

            // 再给足一次防抖重试（30s）的时间：结果一样，永远不升主、不绑 VIP
            await Task.Delay(TimeSpan.FromSeconds(33));
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("R.Vip.Bind"));
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("成为主节点"));
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG201_手动接管_对端谎称已让出_仍发主节点心跳_取消升主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var host = new EngineDoubles.HookHost(timeline, "R", "db");
        var log = new RingEventLog();
        var engine = NewEngine(Cfg("CO-R", "CO-PEER", P + 1, null, false), log, host, vip,
            peerDemote: (_, _) => Task.FromResult<string?>(null));
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 1, () => forger.Build("CO-PEER", NodeRole.Primary, 500));
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby && engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(15), "备机看到对端在线");
            var err = await engine.ManualTakeoverAsync();
            Assert.NotNull(err);
            Assert.Contains("仍以主节点身份运行", err);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("R.Vip.Bind"));
            Assert.False(vip.Held);
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG201_手动接管_对端确认让出并改发备节点心跳_升主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var host = new EngineDoubles.HookHost(timeline, "R", "db");
        var log = new RingEventLog();
        var released = 0;
        var engine = NewEngine(Cfg("CO-R", "CO-PEER", P + 2, null, false), log, host, vip,
            peerDemote: (_, _) => { Interlocked.Exchange(ref released, 1); return Task.FromResult<string?>(null); });
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 2, () => Volatile.Read(ref released) == 0
            ? forger.Build("CO-PEER", NodeRole.Primary, 5)
            : forger.Build("CO-PEER", NodeRole.Standby, 6));
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby && engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(15), "备机看到对端在线");
            Assert.Null(await engine.ManualTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.Equal(1, timeline.Count("R.Vip.Bind(force=False)"));
            Assert.True(vip.Held);
            Assert.Equal("ManualCommand", engine.Snapshot().LastFailoverReason);
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ ENG2-02：交接回收与升主之间的互锁 ============================

    [Fact]
    public async Task ENG202_交接后对端持续在升主会话内_主机不收回_会话结束后逾期才收回()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 3, null, true), log, host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // T2 = 下限 15s
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-in", 0));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            await WaitFor(() => a.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "让出后的收尾执行完毕");

            // 对端在升主会话里持续 22s（远超 T2=15s）：主机不得收回（收回即双主）
            var inSession = true;
            peerTask = ForgerLoopAsync(forger, P + 3, () => inSession
                ? forger.Build("CO-PEER", NodeRole.Standby, 7, new EngineDoubles.ForgedExtension { Transition = "SwitchoverIn:sess-in" })
                : forger.Build("CO-PEER", NodeRole.Standby, 7));
            await Task.Delay(TimeSpan.FromSeconds(22));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
            Assert.False(vip.Held);

            // 对端离开会话却不升主（放弃 / 被守卫阻断）：逾期后主机收回
            inSession = false;
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(25), "对端离开会话后逾期应收回主角色");
            Assert.True(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("收回主角色"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG202_收回或恢复前复核_对端以主身份或在升主会话内即视为占主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 4, null, true), new RingEventLog(), host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        try
        {
            async Task Send(Func<HeartbeatMessage> build) { for (var i = 0; i < 3; i++) { await forger.SendAsync(P + 4, build()); await Task.Delay(60); } }
            await Send(() => forger.Build("CO-PEER", NodeRole.Standby, 7));
            Assert.Null(a.PeerOccupiesPrimary(TransitionKind.SwitchoverIn));
            await Send(() => forger.Build("CO-PEER", NodeRole.Standby, 7, new EngineDoubles.ForgedExtension { Transition = "SwitchoverIn:s9" }));
            Assert.NotNull(a.PeerOccupiesPrimary(TransitionKind.SwitchoverIn));
            Assert.Null(a.PeerOccupiesPrimary(TransitionKind.SwitchoverIn, "other"));
            await Send(() => forger.Build("CO-PEER", NodeRole.Primary, 7));
            Assert.NotNull(a.PeerOccupiesPrimary(TransitionKind.SwitchoverIn));
            // 对端掉线后样本不再新鲜：不算占主（不可达），可以收回
            await Task.Delay(4000);
            Assert.Null(a.PeerOccupiesPrimary(TransitionKind.SwitchoverIn));
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG223_交接计时不读墙钟_时长门控只认单调时钟()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 5, null, true), new RingEventLog(), host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // T2 = 15s
        try
        {
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-clock", 0));
            // 门控时钟被冻结在交接后不久：墙钟走过远超 T2 的 20s，判定器看到的时长几乎没变——不得逾期收回
            var frozen = DateTime.UtcNow;
            a.ClockOverrideForTest = () => frozen;
            await Task.Delay(TimeSpan.FromSeconds(20));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            // 解除冻结：单调时钟恢复流动，剩余的时限走完即收回
            a.ClockOverrideForTest = null;
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(25), "时钟恢复流动后逾期收回");
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ ENG2-03：协商成备机的引擎也构建运行时 ============================

    private sealed class RecordingFactory : ISyncProviderFactory
    {
        public RecordingProvider Provider { get; } = new();
        public ISyncProvider? Resolve(SyncKind kind) => Provider;
        public ISyncProvider? ResolveById(string providerId) => Provider;
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    private sealed class RecordingProvider : ISyncProvider
    {
        public List<NodeRole> StartRoles { get; } = new();
        public string Id => "rec";
        public string DisplayName => "记录替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) { lock (StartRoles) StartRoles.Add(role); return Task.CompletedTask; }
        public Task StopAsync(SyncJobDefinition job) => Task.CompletedTask;
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new() { JobId = jobId, State = "CaughtUp" };
    }

    [Fact]
    public async Task ENG203_协商成备的引擎_任务运行时以备角色构建_重启后再次构建()
    {
        var cfg = Cfg("CO-S", "CO-PEER", P + 6, null, false, "192.0.2.1");
        cfg.SyncJobs.Add(new SyncJobDefinition { Id = "job-pay", Name = "支付库", Kind = SyncKind.Files, Enabled = true });
        var factory = new RecordingFactory();
        var host = new SyncProviderHost(factory, _ => { });
        var vip = new EngineDoubles.FakeVip(new EngineDoubles.Timeline(), "S");
        var engine = NewEngine(cfg, new RingEventLog(), host, vip);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "无对端待命");
            await WaitFor(() => host.IsBuilt && factory.Provider.StartRoles.Count == 1, TimeSpan.FromSeconds(10), "备机也应构建任务运行时");
            Assert.Equal(NodeRole.Standby, factory.Provider.StartRoles[0]);
            Assert.Empty(host.ReplicaUnready()); // 构建完成后守卫不会因「从未构建」永久阻断

            await engine.StopAsync();           // 模拟服务重启 / 热重载：同一配置再起一个引擎实例
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby && factory.Provider.StartRoles.Count == 2, TimeSpan.FromSeconds(20),
                "重启后再次以备角色构建");
            Assert.Equal(NodeRole.Standby, factory.Provider.StartRoles[1]);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG203_从未构建与构建中的未就绪原因不同()
    {
        var factory = new RecordingFactory();
        var host = new SyncProviderHost(factory, _ => { });
        var cfg = new ClusterConfig { SyncJobs = { new SyncJobDefinition { Id = "j", Name = "业务库", Kind = SyncKind.Files, Enabled = true } } };
        Assert.Contains(host.ReplicaUnready(), u => u.Reason.Contains("从未构建"));
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        Assert.Empty(host.ReplicaUnready());
    }

    // ============================ ENG2-04：对端指令的超时 ============================

    [Fact]
    public async Task ENG204_对端指令_永不应答时硬超时抛出_正常应答原样透传()
    {
        // 对端 TCP 连上却不回应（进程卡死、半开连接）：此前取消令牌在 lambda 返回时就被释放，超时永不触发
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => Ha.Agent.HaAgentService.PeerCommandAsync(_ => never.Task, 1000));
        sw.Stop();
        Assert.Contains("未返回", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"应在硬超时（预算 + 5s）内抛出，实际 {sw.Elapsed.TotalSeconds:0.#}s");

        var ok = await Ha.Agent.HaAgentService.PeerCommandAsync(ct => Task.FromResult<string?>(null), 5000);
        Assert.Null(ok);
        var failed = await Ha.Agent.HaAgentService.PeerCommandAsync(ct => Task.FromResult<string?>("对端拒绝"), 5000);
        Assert.Equal("对端拒绝", failed);
        // 对端明确拒绝是「应答」不是超时：抛出的异常原样透出
        var broken = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Ha.Agent.HaAgentService.PeerCommandAsync(_ => throw new InvalidOperationException("连接被拒"), 5000));
        Assert.Equal("连接被拒", broken.Message);
    }

    // ============================ ENG2-05：维护模式跨引擎重启保持 ============================

    [Fact]
    public async Task ENG205_维护模式_跨引擎重启恢复_期内对端死亡不接管_到期后接管()
    {
        var timeline = new EngineDoubles.Timeline();
        var vipA = new EngineDoubles.FakeVip(timeline, "A");
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 7, P + 8, true), new RingEventLog(), hostA, vipA);
        var cfgB = Cfg("CO-B", "CO-A", P + 8, P + 7, false);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var logB = new RingEventLog();
        var b = NewEngine(cfgB, logB, hostB, vipB);
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        ClusterEngine? b2 = null;
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary && b.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "A 主 B 备");
            Assert.Null(b.TryEnterMaintenance(TimeSpan.FromSeconds(16)));

            // 服务重启 / 热重载：新引擎实例必须从节点状态里读回仍在有效期内的维护窗
            await b.StopAsync();
            await b.DisposeAsync();
            var logB2 = new RingEventLog();
            b2 = NewEngine(cfgB, logB2, hostB, vipB);
            await b2.StartAsync(CancellationToken.None);
            Assert.True(b2.InMaintenance, "维护窗仍在有效期内，新引擎实例应恢复它");
            Assert.NotNull(b2.Snapshot().InMaintenanceUntilLocal);
            Assert.Contains(logB2.Snapshot(), e => e.Message.Contains("维护模式仍然有效"));
            await WaitFor(() => b2.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "重启后对端仍是主：本机以备回归");

            await a.DisposeAsync(); // 对端死亡
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.Equal(NodeRole.Standby, b2.Snapshot().MyRole);
            Assert.True(b2.InMaintenance);

            await WaitFor(() => b2.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "维护到期后应接管");
            Assert.False(b2.InMaintenance);
            Assert.Null(NodeStateStore.Load().MaintenanceUntilUtc); // 到期后节点状态里的维护窗清掉
        }
        finally
        {
            if (b2 is not null) await b2.DisposeAsync();
        }
    }

    // ============================ ENG2-06 / ENG2-27 / ENG2-13：隔离自停与恢复 ============================

    private static ClusterConfig IsolationCfg(int port)
    {
        var cfg = Cfg("CO-A", "CO-PEER", port, null, true, "192.0.2.1");
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = true;
        cfg.GuardedServices = new List<string> { "SvcA" };
        return cfg;
    }

    /// <summary>起一个带见证的单机主并让它进入隔离自停：启动时见证可达（启动单机升主须有仲裁），成主后对端与见证全部不可达。</summary>
    private static async Task<(ClusterEngine, EngineDoubles.FakeVip, EngineDoubles.FakeServices, Func<bool, bool> setWitness, RingEventLog)>
        StartIsolatedAsync(int port, EngineDoubles.Timeline timeline, EngineDoubles.HookHost? host = null,
            Func<string, bool, Task<bool>>? peerPing = null)
    {
        host ??= new EngineDoubles.HookHost(timeline, "A", "db");
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var log = new RingEventLog();
        var witnessUp = true;
        var engine = NewEngine(IsolationCfg(port), log, host, vip, services);
        engine.PingOverride = ip => ip == "127.0.0.2" ? Task.FromResult(witnessUp) : peerPing?.Invoke(ip, witnessUp) ?? Task.FromResult(false);
        await engine.StartAsync(CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20)), "见证可达：单机成主");
        witnessUp = false;
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().Isolated, TimeSpan.FromSeconds(40)),
            $"双不可达（见证连续 3 窗）应进入隔离自停：{string.Join("\n", log.Snapshot().Select(e => e.Message))}");
        return (engine, vip, services, up => witnessUp = up, log);
    }

    [Fact]
    public async Task ENG206_隔离后强制接管_恢复服务回绑VIP_解除隔离()
    {
        var timeline = new EngineDoubles.Timeline();
        var (engine, vip, services, _, log) = await StartIsolatedAsync(P + 9, timeline);
        try
        {
            Assert.False(vip.Held);
            var startsBefore = timeline.Count("A.Svc.Start[SvcA]");
            Assert.Null(await engine.ForceTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.False(engine.Snapshot().Isolated);
            Assert.True(vip.Held, "强制接管应回绑 VIP");
            Assert.True(timeline.Count("A.Svc.Start[SvcA]") > startsBefore, "强制接管应重启受控服务");
            Assert.True(services.IsRunning("SvcA"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("恢复受控服务"));
            Assert.Equal("ForceCommand", engine.Snapshot().LastFailoverReason);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG206_隔离态收到对端升主请求_先恢复服务再应答()
    {
        var timeline = new EngineDoubles.Timeline();
        var (engine, vip, _, _, _) = await StartIsolatedAsync(P + 10, timeline);
        try
        {
            Assert.Null(await engine.AcceptPeerDirectedTakeoverAsync("sess-iso"));
            Assert.False(engine.Snapshot().Isolated);
            Assert.True(vip.Held, "恢复服务应回绑 VIP");
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG227_隔离恢复_见证可达但对端主机可达时不回绑_对端确不可达才恢复()
    {
        var timeline = new EngineDoubles.Timeline();
        var peerHostReachable = false;
        var (engine, vip, _, setWitness, log) = await StartIsolatedAsync(P + 11, timeline,
            peerPing: (ip, _) => Task.FromResult(ip == "192.0.2.1" && peerHostReachable));
        engine.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        try
        {
            // 见证恢复、但对端主机 ping 得通：对端可能已凭同一见证接管而心跳链路尚未恢复——不得回绑 VIP
            var bindsBefore = timeline.Count("A.Vip.Bind");
            setWitness(true);
            peerHostReachable = true;
            await Task.Delay(TimeSpan.FromSeconds(12));
            var snap = engine.Snapshot();
            Assert.True(snap.Isolated, $"对端主机可达时不得恢复服务（与接管仲裁同一口径）；见证可达={snap.WitnessReachable} 角色={snap.MyRole} 归因={snap.LastFailoverReason}\n"
                + Dump(timeline, log));
            Assert.False(vip.Held);
            Assert.Equal(bindsBefore, timeline.Count("A.Vip.Bind")); // 既不回绑，也没有「丢失自愈」把它绑回来
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("隔离恢复暂缓"));

            // 对端主机确不可达：仲裁成立（见证确认满 + 对端连续不可达）→ 恢复服务并回绑
            peerHostReachable = false;
            await WaitFor(() => !engine.Snapshot().Isolated, TimeSpan.FromSeconds(20), "对端确不可达时应恢复服务");
            // 隔离标志在恢复变更的前段就翻转，VIP 回绑是其后的步骤（升数据层、回绑网卡）：只等标志会抢在回绑前断言
            await WaitFor(() => vip.Held, TimeSpan.FromSeconds(10), "隔离解除后 VIP 回绑完成");
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("隔离解除"));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG206_隔离判定_见证单窗丢包不隔离()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var log = new RingEventLog();
        var calls = 0;
        var started = false;
        var engine = NewEngine(IsolationCfg(P + 12), log, new EngineDoubles.HookHost(timeline, "A", "db"), vip);
        // 成主后见证「每三次通一次」：连续不可达的计数永远凑不满三窗
        engine.PingOverride = ip =>
        {
            if (ip != "127.0.0.2") return Task.FromResult(false);
            if (!started) return Task.FromResult(true);
            var n = Interlocked.Increment(ref calls);
            return Task.FromResult(n % 3 == 0);
        };
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "见证可达：单机成主");
            started = true;
            await Task.Delay(TimeSpan.FromSeconds(20));
            Assert.False(engine.Snapshot().Isolated, "见证抖动（未连续满确认数窗不可达）不得隔离");
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.True(vip.Held);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG213_隔离后健康评估不被改回Online_保持Degraded()
    {
        var timeline = new EngineDoubles.Timeline();
        var (engine, _, _, _, _) = await StartIsolatedAsync(P + 13, timeline);
        try
        {
            // 周期健康评估每 3s 一次：此前隔离置的 Degraded 随即被它改回 Online
            await Task.Delay(TimeSpan.FromSeconds(6));
            Assert.Equal(NodeHealth.Degraded, engine.Snapshot().MyHealth);
            Assert.True(engine.Snapshot().Isolated);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG225_隔离态下的排空失败回滚_不恢复服务不解冻()
    {
        var timeline = new EngineDoubles.Timeline();
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { NotDrained = { "db" } };
        var (engine, vip, services, _, _) = await StartIsolatedAsync(P + 14, timeline, host);
        try
        {
            var startsBefore = timeline.Count("A.Svc.Start[SvcA]");
            var err = await engine.AcceptPeerSwitchoverAsync("sess-iso-drain", 0);
            Assert.NotNull(err);
            Assert.Contains("未能排空", err);
            Assert.True(engine.Snapshot().Isolated, "隔离态不因一次回滚而解除");
            Assert.False(vip.Held);
            Assert.Equal(startsBefore, timeline.Count("A.Svc.Start[SvcA]")); // 不借回滚把服务拉起来
            Assert.False(services.IsRunning("SvcA"));
            Assert.Equal(0, timeline.Count("A.Host.Unfreeze"));              // 不解冻
        }
        finally { await engine.DisposeAsync(); }
    }

    // ============================ ENG2-07：受控服务停不下来 ============================

    [Fact]
    public async Task ENG207_计划内切换_受控服务停不下来_不越过不可逆点_恢复服务_不叫对端升主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var services = new EngineDoubles.FakeServices(timeline, "A") { StopFailures = new[] { ("SvcA", "不允许停止（CanStop=false）") } };
        var cfg = Cfg("CO-A", "CO-PEER", P + 15, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var promoteCalled = false;
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip, services,
            peerPromote: (_, _, _) => { promoteCalled = true; return Task.FromResult<string?>(null); });
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 15, () => forger.Build("CO-PEER", NodeRole.Standby, 3)); // 对端在线：人工倒换的前置
        try
        {
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(5), "对端在线");
            var err = await a.AcceptPeerSwitchoverAsync("sess-stopfail", 0);
            Assert.NotNull(err);
            Assert.Contains("没能停下来", err);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held);
            Assert.Equal(0, timeline.Count("A.Vip.Unbind(held=True)"));
            var stopAt = timeline.LastIndexOf("A.Svc.Stop[SvcA]");
            Assert.True(stopAt > 0 && timeline.LastIndexOf("A.Svc.Start[SvcA]") > stopAt, $"回滚应重新拉起受控服务：{timeline}");
            Assert.False(promoteCalled, "服务没停下来就不能叫对端升主");
            // 人工倒换同样不越过不可逆点
            var manual = await a.ManualFailoverAsync();
            Assert.Contains("没能停下来", manual);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.False(promoteCalled);
            Assert.Equal(0, timeline.Count("A.Vip.Unbind(held=True)"));
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG207_降备_受控服务停不下来_置Degraded并周期重试_停妥后恢复Online()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var services = new EngineDoubles.FakeServices(timeline, "A") { StopFailures = new[] { ("SvcA", "强杀失败") } };
        var cfg = Cfg("CO-A", "CO-PEER", P + 16, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(cfg, log, host, vip, services);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 16, () => forger.Build("CO-PEER", NodeRole.Primary, 1_000_000));
        try
        {
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(10), "让位于代次更高的对端");
            Assert.Equal(NodeHealth.Degraded, a.Snapshot().MyHealth);
            Assert.Contains("没能停下来", a.Snapshot().TransitionError ?? "");
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("没能停下来") && e.Message.Contains("Degraded"));

            // 服务后来能停了：备机周期重试（30s）停妥，健康评估随之恢复
            services.StopFailures = null;
            Assert.True(await TestWait.UntilAsync(() => a.Snapshot().MyHealth == NodeHealth.Online, TimeSpan.FromSeconds(45)),
                $"停妥后健康应恢复 Online：{string.Join("\n", log.Snapshot().Select(e => e.Message))}");
            Assert.False(services.IsRunning("SvcA"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("此前没能停下的受控服务已全部停止"));
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await a.DisposeAsync();
        }
    }

    // ============================ ENG2-09：安全动作打断在途变更 ============================

    [Fact]
    public async Task ENG209_配置应用卡在种子时出现双主_数秒内让位()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { ReloadGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 17, null, true), new RingEventLog(), host, vip);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        try
        {
            var withJob = JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(a.CurrentConfig))!;
            withJob.SyncJobs.Add(new SyncJobDefinition { Id = "job-big", Name = "大库", Kind = SyncKind.MySql, Enabled = true });
            var apply = a.ApplyConfigAsync(withJob);
            await WaitFor(() => timeline.Count("A.Host.ReloadJobs") == 1, TimeSpan.FromSeconds(10), "配置应用进入（卡住的）种子");

            // 大库种子在途时对端以更高的代次成为主：双主收敛是安全动作，必须打断它
            var peerTask = ForgerLoopAsync(forger, P + 17, () => forger.Build("CO-PEER", NodeRole.Primary, 1_000_000));
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await WaitFor(() => timeline.Count("A.Host.DemoteAll") == 1, TimeSpan.FromSeconds(10), "应打断配置应用并让位");
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"让位应在数秒内发生，实际 {sw.Elapsed.TotalSeconds:0.#}s");
                Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
                var result = await apply;
                Assert.Contains(result.Errors, e => e.Message.Contains("打断"));
            }
            finally
            {
                _peerSending = false;
                await peerTask;
            }
        }
        finally
        {
            host.ReloadGate.TrySetResult(true);
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task ENG219_同步任务暂停恢复_经执行器串行_变更进行中被明确拒绝不并发()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { ReloadGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 18, null, true), new RingEventLog(), host, vip);
        try
        {
            var withJob = JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(a.CurrentConfig))!;
            withJob.SyncJobs.Add(new SyncJobDefinition { Id = "job-x", Name = "任务", Kind = SyncKind.Files, Enabled = true });
            var apply = a.ApplyConfigAsync(withJob);
            await WaitFor(() => timeline.Count("A.Host.ReloadJobs") == 1, TimeSpan.FromSeconds(10), "配置应用进入在途重载");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var paused = await a.PauseSyncAsync();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), "忙时立即返回原因，不挂在长变更上");
            Assert.Contains("进行中", paused);
            host.ReloadGate.SetResult(true);
            await apply;
            Assert.Null(await a.PauseSyncAsync());
            Assert.Null(await a.ResumeSyncAsync());
        }
        finally
        {
            host.ReloadGate.TrySetResult(true);
            await a.DisposeAsync();
        }
    }

    // ============================ ENG2-11：启动单机升主须有仲裁 ============================

    [Fact]
    public async Task ENG211_启动协商_对端不在线且见证不可达_不升主_见证恢复后由接管仲裁升主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "S");
        var host = new EngineDoubles.HookHost(timeline, "S", "db");
        var log = new RingEventLog();
        var cfg = Cfg("CO-S", "CO-PEER", P + 19, null, true, "192.0.2.1");
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        var engine = NewEngine(cfg, log, host, vip);
        var witnessUp = false;
        engine.PingOverride = ip => Task.FromResult(ip == "127.0.0.2" && witnessUp);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "无仲裁：不以可能陈旧的数据升主");
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.False(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("见证不可达") && e.Message.Contains("无仲裁"));

            // 见证恢复且对端主机确不可达：接管仲裁成立 → 升主
            witnessUp = true;
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(25), "见证恢复后应经接管仲裁升主");
            Assert.Equal("WitnessArbitration", engine.Snapshot().LastFailoverReason);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG211_启动协商_无见证配置_单机升主行为不变()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "S");
        var cfg = Cfg("CO-S", "CO-PEER", P + 20, null, true, "192.0.2.1");
        cfg.Heartbeat.FailOnHeartbeatOnly = true;
        var engine = NewEngine(cfg, new RingEventLog(), new EngineDoubles.HookHost(timeline, "S", "db"), vip);
        engine.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(15), "心跳超时即切换模式：单机升主不设见证门");
        }
        finally { await engine.DisposeAsync(); }
    }

    // ============================ ENG2-15：双备收敛被阻断的重试节流 ============================

    [Fact]
    public async Task ENG215_双备收敛被守卫阻断_30秒内只尝试一次()
    {
        var timeline = new EngineDoubles.Timeline();
        var hostA = new EngineDoubles.HookHost(timeline, "A", "db") { Unready = { ("db", "测试注入：副本未就绪") } };
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db") { Unready = { ("db", "测试注入：副本未就绪") } };
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        // 双 false 的异常配置：按名字序错开 30s / 35s 后双备收敛先后尝试升主
        var a = NewEngine(Cfg("CO-A", "CO-B", P + 21, P + 22, false), logA, hostA, new EngineDoubles.FakeVip(timeline, "A"));
        var b = NewEngine(Cfg("CO-B", "CO-A", P + 22, P + 21, false), logB, hostB, new EngineDoubles.FakeVip(timeline, "B"));
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => logA.Snapshot().Any(e => e.Message.Contains("接管被阻断")) && logB.Snapshot().Any(e => e.Message.Contains("接管被阻断")),
                TimeSpan.FromSeconds(50), "双备收敛的升主尝试被守卫阻断");
            var blockedA = logA.Snapshot().Count(e => e.Message.Contains("接管被阻断"));
            var blockedB = logB.Snapshot().Count(e => e.Message.Contains("接管被阻断"));
            await Task.Delay(TimeSpan.FromSeconds(10));
            // 此前下一拍即重提：每秒数条阻断告警。现在 30s 节流：10s 内不得再出现新的阻断
            Assert.Equal(blockedA, logA.Snapshot().Count(e => e.Message.Contains("接管被阻断")));
            Assert.Equal(blockedB, logB.Snapshot().Count(e => e.Message.Contains("接管被阻断")));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, b.Snapshot().MyRole);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    // ============================ ENG2-17：重启时对端在升主会话内 → 让位 ============================

    [Fact]
    public async Task ENG217_重启时对端正在升主的会话内_本机让位不与之撞成双主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var log = new RingEventLog();
        var engine = NewEngine(Cfg("CO-A", "CO-PEER", P + 23, null, true), log, new EngineDoubles.HookHost(timeline, "A", "db"), vip);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 23, () => forger.Build("CO-PEER", NodeRole.Standby, 7,
            new EngineDoubles.ForgedExtension { Transition = "SwitchoverIn:s1" }));
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15), "对端在升主会话内：本机以备回归");
            Assert.False(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("正在升主的切换会话内"));
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ ENG2-18：数据升主失败进快照与健康 ============================

    private sealed class PromoteFailHost : EngineDoubles.HookHost
    {
        public PromoteFailHost(EngineDoubles.Timeline timeline, string node) : base(timeline, node, "db") { }
        /// <summary>数据升主时宿主抛出未预期异常。</summary>
        public bool Throw { get; set; }
        /// <summary>数据升主时某任务报错（返回失败清单）。</summary>
        public bool FailOnPromote { get; set; }
        public override Task<IReadOnlyList<string>> PromoteAllReportingFailuresAsync()
        {
            Timeline.Mark($"{Node}.Host.PromoteAll");
            if (Throw) throw new InvalidOperationException("模拟升主时宿主崩溃");
            return Task.FromResult<IReadOnlyList<string>>(FailOnPromote ? new[] { "db" } : Array.Empty<string>());
        }
    }

    [Fact]
    public async Task ENG218_数据升主失败_进快照与健康评估_完成日志按变更种类措辞()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new PromoteFailHost(timeline, "A") { FailOnPromote = true };
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 24, null, true), log, host, vip);
        try
        {
            Assert.Contains("数据升主失败", a.Snapshot().TransitionError);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("数据升主失败"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("启动协商当选完成")); // 不再一律写「故障切换完成」
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("故障切换完成"));
            await WaitFor(() => a.Snapshot().MyHealth == NodeHealth.Degraded, TimeSpan.FromSeconds(8), "升主失败的任务应使节点保持 Degraded");
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task ENG213_变更以未预期异常结束_节点Degraded并透出原因()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new PromoteFailHost(timeline, "A");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 25, null, true), log, host, vip);
        try
        {
            Assert.Equal(NodeHealth.Online, a.Snapshot().MyHealth);
            // 降备再受令升主：升主的宿主调用抛出未预期异常（变更体没把系统带回确定状态）
            Assert.Null(await a.AcceptPeerDirectedDemoteAsync());
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            host.Throw = true;
            var err = await a.AcceptPeerDirectedTakeoverAsync();
            Assert.Contains("执行异常", err ?? "");
            Assert.Contains("模拟升主时宿主崩溃", a.Snapshot().TransitionError ?? "");
            Assert.Equal(NodeHealth.Degraded, a.Snapshot().MyHealth); // 立即置 Degraded，不等周期评估
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("节点置 Degraded"));
            // 健康评估不会把它冲回 Online：直到下一次成功的变更
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Equal(NodeHealth.Degraded, a.Snapshot().MyHealth);
            host.Throw = false;
            Assert.Null(await a.AcceptPeerDirectedTakeoverAsync());
            await WaitFor(() => a.Snapshot().MyHealth == NodeHealth.Online, TimeSpan.FromSeconds(8), "成功变更后健康恢复");
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ ENG2-20：协商窗内的配置应用等协商落定 ============================

    [Fact]
    public async Task ENG220_协商窗内到达的配置应用_等协商落定后以真实角色重载()
    {
        var cfg = Cfg("CO-S", "CO-PEER", P + 26, null, false, "192.0.2.1");
        cfg.SyncJobs.Add(new SyncJobDefinition { Id = "job-1", Name = "业务库", Kind = SyncKind.Files, Enabled = true });
        var factory = new RecordingFactory();
        var host = new SyncProviderHost(factory, _ => { });
        var vip = new EngineDoubles.FakeVip(new EngineDoubles.Timeline(), "S");
        var engine = NewEngine(cfg, new RingEventLog(), host, vip);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(NodeRole.Unknown, engine.Snapshot().MyRole); // 协商窗（10s）刚开始
            var withJob = JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(cfg))!;
            withJob.SyncJobs.Add(new SyncJobDefinition { Id = "job-2", Name = "新任务", Kind = SyncKind.Files, Enabled = true });
            var result = await engine.ApplyConfigAsync(withJob);
            Assert.Empty(result.Errors);
            Assert.True(result.ProvidersReloadedOnly);
            Assert.NotEqual(NodeRole.Unknown, engine.Snapshot().MyRole);
            await WaitFor(() => host.IsBuilt, TimeSpan.FromSeconds(15), "任务运行时构建完成");
            Assert.DoesNotContain(NodeRole.Unknown, factory.Provider.StartRoles); // 任何任务都不以「未决」角色启动
            Assert.Equal(2, engine.CurrentConfig.SyncJobs.Count);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ============================ ENG2-24：停 Provider 有界 ============================

    private sealed class StuckStopProvider : ISyncProvider
    {
        public string Id => "stuck";
        public string DisplayName => "停止卡死的替身";
        public IReadOnlyList<string> SupportedVersions { get; } = new[] { "1" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(SyncJobDefinition job) => new TaskCompletionSource<bool>().Task; // 永不返回
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) => new() { JobId = jobId, State = "CaughtUp" };
    }

    private sealed class SingleFactory : ISyncProviderFactory
    {
        private readonly ISyncProvider _provider;
        public SingleFactory(ISyncProvider provider) => _provider = provider;
        public ISyncProvider? Resolve(SyncKind kind) => _provider;
        public ISyncProvider? ResolveById(string providerId) => _provider;
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    [Fact]
    public async Task ENG224_StopAllAsync_卡住的Provider不拖住停止()
    {
        var lines = new List<string>();
        var host = new SyncProviderHost(new SingleFactory(new StuckStopProvider()), lines.Add);
        await host.RebuildAsync(new ClusterConfig { SyncJobs = { new SyncJobDefinition { Id = "j", Name = "卡死", Kind = SyncKind.Files, Enabled = true } } },
            NodeRole.Standby, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await host.StopAllAsync();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"停止应被总预算封顶，实际 {sw.Elapsed.TotalSeconds:0.#}s");
        Assert.Contains(lines, l => l.Contains("仍未返回"));
    }

    // ============================ ENG2-26：请求方掉线即中止 ============================

    [Fact]
    public async Task ENG226_对端发起的切换_请求方掉线_冻结后中止并恢复服务()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { DrainGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var cfg = Cfg("CO-A", "CO-PEER", P + 27, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip, services);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerTask = ForgerLoopAsync(forger, P + 27, () => forger.Build("CO-PEER", NodeRole.Standby, 3));
        try
        {
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(5), "请求方在线");
            var sw = a.AcceptPeerSwitchoverAsync("sess-gone", 0);
            await WaitFor(() => timeline.Count("A.Host.Drain") == 1, TimeSpan.FromSeconds(10), "进入终排空（请求方仍在线）");
            _peerSending = false; // 请求方进程崩溃：心跳停止
            await peerTask;
            var err = await TestWait.Within(sw, TimeSpan.FromSeconds(30), "请求方掉线后切换应中止");
            Assert.NotNull(err);
            Assert.Contains("请求方已离线", err);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held);
            var stopAt = timeline.LastIndexOf("A.Svc.Stop[SvcA]");
            Assert.True(stopAt > 0 && timeline.LastIndexOf("A.Svc.Start[SvcA]") > stopAt, $"中止后应恢复受控服务：{timeline}");
            Assert.Equal(0, timeline.Count("A.Vip.Unbind(held=True)"));
        }
        finally
        {
            _peerSending = false;
            host.DrainGate.TrySetResult(true);
            await peerTask;
            await a.DisposeAsync();
        }
    }

    // ============================ ENG2-29：代次下限只在落盘成功时抬高 ============================

    [Fact]
    public async Task ENG229_代次落盘失败_告警且节点状态里的代次不前进()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("CO-A", "CO-PEER", P + 28, null, true), log, new EngineDoubles.HookHost(timeline, "A", "db"), vip);
        try
        {
            var epochBefore = NodeStateStore.Load().LastEpoch;
            // 独占节点状态文件：随后的角色翻转落盘必然失败
            using (File.Open(Path.Combine(_cfgDir, "node-state.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var err = await a.AcceptPeerDirectedDemoteAsync();
                Assert.True(err is null, $"降备本身照常完成（落盘失败不阻断角色变更）：{err}");
                await WaitFor(() => log.Snapshot().Any(e => e.Message.Contains("未能写入节点状态文件")), TimeSpan.FromSeconds(5), "落盘失败必须告警");
            }
            Assert.Equal(epochBefore, NodeStateStore.Load().LastEpoch); // 没写进去的代次不会出现在状态文件里
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ ENG2-30：对端离线不开始计划内切换 ============================

    [Fact]
    public async Task ENG230_手动倒换_对端离线_直接拒绝不停服()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var cfg = Cfg("CO-A", "CO-PEER", P + 29, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var promoteReached = false;
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), new EngineDoubles.HookHost(timeline, "A", "db"), vip, services,
            peerPromote: (_, _, _) => { promoteReached = true; return Task.FromResult<string?>(null); });
        try
        {
            var err = await a.ManualFailoverAsync();
            Assert.NotNull(err);
            Assert.Contains("对端不在线", err);
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held);
            Assert.Equal(0, timeline.Count("A.Svc.Stop[SvcA]")); // 白付一次停服再收回：不允许发生
            Assert.False(promoteReached);
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ §10.5：两段排空 ============================

    [Fact]
    public async Task 两段排空_预排空在冻结前业务不停_终排空在停服务后_预算来自配置()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var observed = new List<string>();
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { PreDrainLagging = { "db" } }; // 预排空没追平：只是信息，不回滚
        host.OnPreDrain = () => observed.Add($"frozen={host.Frozen} svcRunning={services.IsRunning("SvcA")}");
        var cfg = Cfg("CO-A", "CO-PEER", P + 30, null, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        cfg.Switchover.PreDrainBudgetSec = 7;
        cfg.Switchover.DrainBudgetSec = 23;
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip, services);
        try
        {
            var sw = a.AcceptPeerSwitchoverAsync("sess-2phase", 0);
            await WaitFor(() => timeline.Count("A.Host.Drain") == 1, TimeSpan.FromSeconds(10), "进入终排空");
            // 次序：预排空 → 冻结 → 停受控服务 → 终排空；预排空时业务未停（未冻结、服务仍在运行）
            var order = new[] { "A.Host.PreDrain", "A.Host.Freeze", "A.Svc.Stop[SvcA]", "A.Host.Drain" };
            var indices = order.Select(timeline.IndexOf).ToList();
            Assert.DoesNotContain(-1, indices);
            Assert.True(indices.SequenceEqual(indices.OrderBy(i => i)), timeline.ToString());
            Assert.Equal("frozen=False svcRunning=True", Assert.Single(observed));
            Assert.Contains(a.Snapshot().Transition ?? "", "终排空数据（业务已停止）");
            Assert.Null(await sw);
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            // 预算必须来自配置：宿主收到的两段预算就是 Switchover 节写的值（取错成常量或缺省值时这两条会红）
            Assert.Equal(TimeSpan.FromSeconds(7), Assert.Single(host.PreDrainBudgets));
            Assert.Equal(TimeSpan.FromSeconds(23), Assert.Single(host.DrainBudgets));

            // 预排空预算 0：跳过预排空，直接冻结
            var timeline2 = new EngineDoubles.Timeline();
            var host2 = new EngineDoubles.HookHost(timeline2, "B", "db");
            var cfg2 = Cfg("CO-B", "CO-PEER", P + 31, null, true);
            cfg2.Switchover.PreDrainBudgetSec = 0;
            var b = await StartSinglePrimaryAsync(cfg2, new RingEventLog(), host2, new EngineDoubles.FakeVip(timeline2, "B"));
            try
            {
                Assert.Null(await b.AcceptPeerSwitchoverAsync("sess-nopredrain", 0));
                Assert.Equal(0, timeline2.Count("B.Host.PreDrain"));
                Assert.Equal(1, timeline2.Count("B.Host.Drain"));
            }
            finally { await b.DisposeAsync(); }
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ ENG2-08：排空预算共享 ============================

    private sealed class SlowDrainProvider : ISyncProvider, IPlannedSwitchoverHook
    {
        public static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(12);
        public string Id => "slow";
        public string DisplayName => "慢排空替身";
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
        public Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct) => Task.FromResult<string?>(null);
        public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
        {
            var wait = DrainTime < budget ? DrainTime : budget;
            await Task.Delay(wait, ct);
            return wait < DrainTime ? "预算内未排空" : null;
        }
    }

    [Fact]
    public async Task ENG208_排空_两个各需12秒的任务_共享预算_总耗时不叠加()
    {
        var host = new SyncProviderHost(new SingleFactory(new SlowDrainProvider()), _ => { });
        var cfg = new ClusterConfig
        {
            SyncJobs =
            {
                new SyncJobDefinition { Id = "a", Name = "任务A", Kind = SyncKind.Files, Enabled = true },
                new SyncJobDefinition { Id = "b", Name = "任务B", Kind = SyncKind.Files, Enabled = true },
            },
        };
        await host.RebuildAsync(cfg, NodeRole.Primary, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var notDrained = await host.DrainAllAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
        sw.Stop();
        Assert.Empty(notDrained);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(17), $"两个任务应共享同一截止时刻，实际 {sw.Elapsed.TotalSeconds:0.#}s（串行叠加会是 24s）");
        // 预算比单个任务所需还短：两个任务同时超预算返回，总耗时仍以预算封顶
        sw.Restart();
        notDrained = await host.DrainAllAsync(TimeSpan.FromSeconds(3), CancellationToken.None);
        sw.Stop();
        Assert.Equal(2, notDrained.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), $"总耗时应以预算封顶，实际 {sw.Elapsed.TotalSeconds:0.#}s");
    }
}
