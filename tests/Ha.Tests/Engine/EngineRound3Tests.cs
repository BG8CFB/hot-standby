using System.Net;
using System.Net.Sockets;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 第三轮引擎审核缺陷（R3E-xx，E3 第二轮修复）的回归：收回主角色的接管仲裁（R3E-01）、忙类拒绝的互锁
/// （R3E-02）、交接会话豁免上限与守卫探测硬超时（R3E-03）、大心跳间隔下的让出确认预算（R3E-05）等。
/// 固定端口 25740 段，改写 HOTHA_CONFIG_DIR——必须与其它引擎类串行。
/// </summary>
[Collection("EnvSensitive")]
public class EngineRound3Tests : IDisposable
{
    private const int P = 25740;
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-r3-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
    private volatile bool _peerSending;

    public EngineRound3Tests()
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

    private static ClusterConfig Cfg(string self, string peer, int port, bool prefer) => new()
    {
        Name = "r3-cluster",
        PreferPrimary = prefer,
        Self = new NodeInfo { Name = self, PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = peer, PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = port },
        Vip = new VipConfig { Ip = "203.0.113.201", PrefixLength = 24 },
    };

    private static ClusterEngine NewEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost host,
        EngineDoubles.FakeVip? vip = null, EngineDoubles.FakeServices? services = null,
        Func<string, int, Task<string?>>? peerDemote = null,
        Func<string, string, int, Task<string?>>? peerPromote = null)
    {
        var engine = new ClusterEngine(cfg, log, host, null, null, null, peerDemote, null, null, peerPromote);
        if (vip is not null) engine.VipController = vip;
        if (services is not null) engine.ServiceController = services;
        return engine;
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan budget, string what)
    {
        Assert.True(await TestWait.UntilAsync(condition, budget), $"等待超时（{budget.TotalSeconds:0}s）：{what}");
    }

    private static async Task<ClusterEngine> StartSinglePrimaryAsync(ClusterConfig cfg, RingEventLog log,
        ISyncProviderHost host, EngineDoubles.FakeVip vip, EngineDoubles.FakeServices? services = null)
    {
        var engine = NewEngine(cfg, log, host, vip, services);
        await engine.StartAsync(CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20)),
            $"20s 内未协商成主（{engine.Snapshot().MyRole}）");
        await Task.Delay(600);
        return engine;
    }

    /// <summary>容错版伪造循环：引擎尚未绑定端口的窗口里，UDP 对端回的 ICMP 端口不可达会让下一包 SendAsync
    /// 抛 SocketException（10054）——吞掉重试，不让伪造循环静默死亡（flaky 源）。</summary>
    private Task ForgerLoopAsync(EngineDoubles.HeartbeatForger forger, int port, Func<HeartbeatMessage> build)
    {
        _peerSending = true;
        return Task.Run(async () =>
        {
            while (_peerSending)
            {
                try { await forger.SendAsync(port, build()); }
                catch (SocketException) { /* 引擎端口尚未就绪：重试 */ }
                catch (ObjectDisposedException) { break; }
                await Task.Delay(150);
            }
        });
    }

    private static string Token() => NodeStateStore.GetOrCreateToken().Token;

    private static string Dump(EngineDoubles.Timeline timeline, RingEventLog log) =>
        $"{timeline}\n" + string.Join("\n", log.Snapshot().Select(e => $"[{e.Level}] {e.Message}"));

    // ============================ R3E-01：收回主角色必须过接管仲裁 ============================

    [Fact]
    public async Task R3E01_交接逾期对端判死但IP仍可达_不收回主角色_不强绑VIP()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("R3-A", "R3-PEER", P, true), log, host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // T2 = 15s
        // 对端心跳单向丢失，但其主机仍可达（Agent 挂死 / 仅心跳链路断）：收回 = 强绑 VIP = 脑裂面，必须被仲裁拒绝
        a.PingOverride = _ => Task.FromResult(true);
        a.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            // 先让对端以备机身份在线，让「对端发起的切换」可以走到让出
            var peerUp = true;
            peerTask = ForgerLoopAsync(forger, P, () => peerUp
                ? forger.Build("R3-PEER", NodeRole.Standby, 7)
                : forger.Build("R3-PEER", NodeRole.Standby, 7));
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-r1", 0));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            // 让出完成后对端「掉线」（心跳停发）：本机记下交接等待，对端未在 T2 内升主
            _peerSending = false;
            await peerTask;
            peerUp = false;
            await Task.Delay(TimeSpan.FromSeconds(22)); // T2=15s 过去
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
            Assert.False(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("仍 ping 通"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E01_交接逾期对端判死且主机不可达_仲裁成立后收回()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("R3-A", "R3-PEER", P + 1, true), log, host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // T2 = 15s
        // 对端主机连续不可达 + Agent 端口不通：无见证弱仲裁成立，收回是安全的
        a.PingOverride = _ => Task.FromResult(false);
        a.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            peerTask = ForgerLoopAsync(forger, P + 1, () => forger.Build("R3-PEER", NodeRole.Standby, 7));
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-r2", 0));
            _peerSending = false;
            await peerTask;
            // 判死 ~1.5s + 弱仲裁连续 3 个探测窗（每窗 2s）→ 仲裁先于 T2（15s）成立：本机或经 R2 接管、或经
            // 逾期收回回到主角色——两条路径都恢复了主角色服务，绑定的 force 态随路径而异，不作区分
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(30), "仲裁成立后应收回主角色");
            Assert.True(timeline.IndexOf("A.Vip.Bind") >= 0, timeline.ToString());
            Assert.True(vip.Held);
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public void R3E01_判定器_交接逾期对端判死仲裁不成立_不产生收回决策()
    {
        // 对端心跳丢失但其 IP 仍 ping 通：判定器不得给出 Reclaim（执行侧还有第二道仲裁，见前两条用例）
        Assert.Null(RolePlanner.Plan(R3View(peerHostReachable: true)));

        // 仲裁成立（对端主机不可达的连续确认已满）→ 照常收回
        var decision = RolePlanner.Plan(R3View(peerHostReachable: false));
        Assert.NotNull(decision);
        Assert.Equal(TransitionKind.Reclaim, decision!.Kind);
    }

    /// <summary>纯函数用例的观测：无见证、对端判死 30s（T2=15s 已逾期）、交接无会话心跳。</summary>
    private static ObservationView R3View(bool peerHostReachable) => new()
    {
        NowUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
        Role = NodeRole.Standby,
        Epoch = 5,
        PeerAlive = false,
        PeerDead = true,
        PeerStateSeen = true,
        PeerRole = NodeRole.Standby,
        PeerLastSeenUtc = new DateTime(2026, 11, 29, 11, 59, 0, DateTimeKind.Utc),
        Handoff = new SwitchoverHandoff { SessionId = "s", StartedUtc = new DateTime(2026, 11, 29, 11, 59, 30, DateTimeKind.Utc) },
        WitnessConfigured = false,
        PeerProbeDone = true,
        PeerHostReachable = peerHostReachable,
        PeerAgentAlive = false,
        PeerDownStreak = 3,
        PeerConfirmCount = RolePlanner.DefaultPeerConfirmCount,
        HeartbeatIntervalMs = 1000,
        CatchUpBudget = TimeSpan.FromSeconds(1),
        SelfName = "SELF",
        PeerName = "PEER",
        RelinquishUntilUtc = DateTime.MinValue,
        NextTakeoverAttemptUtc = DateTime.MinValue,
        PromoteExemptUntilUtc = DateTime.MinValue,
    };

    // ============================ R3E-02：忙类拒绝不得当作明确拒绝立即强绑 ============================

    [Fact]
    public async Task R3E02_对端升主指令被忙拒_不立即强绑_等对端升主完成()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var promoteAsked = 0;
        var engine = NewEngine(Cfg("R3-A", "R3-PEER", P + 2, true), log, host, vip,
            peerPromote: (_, _, _) =>
            {
                // 对端执行器忙：指令未被受理（对端状态未知——它可能正在升主）。
                // 忙类应答必须带共用标记，发起侧按「未得到答复」等待，而不是立即收回
                Interlocked.Exchange(ref promoteAsked, 1);
                return Task.FromResult<string?>(PeerCommandResult.BusySentinel + "已有角色变更进行中（升主中：第 5/6 步 角色生效），本次操作未执行，请稍后重试");
            });
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        var peerPhase = 0; // 0=备心跳（倒换前）；1=收到忙拒后的窗口；2=以主节点身份出现（升主完成）
        Task? peerTask = null;
        try
        {
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "单机协商成主");
            peerTask = ForgerLoopAsync(forger, P + 2, () => Volatile.Read(ref peerPhase) switch
            {
                2 => forger.Build("R3-PEER", NodeRole.Primary, 9),
                _ => forger.Build("R3-PEER", NodeRole.Standby, 7),
            });
            await WaitFor(() => engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            var failover = engine.ManualFailoverAsync();
            await WaitFor(() => Volatile.Read(ref promoteAsked) == 1, TimeSpan.FromSeconds(15), "对端升主指令已发出");
            await Task.Delay(TimeSpan.FromSeconds(1));
            peerPhase = 2; // 忙拒之后对端完成升主：本机必须按「观测到对端升主」收尾，而不是收回
            Assert.Null(await failover);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
            Assert.False(vip.Held);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("对端已升主并确认"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E02_对端明确拒绝但在任意升主会话内_内联回收不强绑改等()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var promoteAsked = 0;
        var peerPhase = 0; // 0=备心跳；1=对端正处在一个 SwitchoverIn 会话里；2=以主节点身份出现
        var engine = NewEngine(Cfg("R3-A", "R3-PEER", P + 3, true), log, host, vip,
            peerPromote: async (_, _, _) =>
            {
                // 对端先进入「正在别的会话里升主」的状态、下一包心跳带上会话标识，然后才明确拒绝本次指令：
                // 300ms 的延迟让会话心跳先于拒绝到达本机——强绑前的互锁复核据此看得到对端在会话内
                Volatile.Write(ref peerPhase, 1);
                await Task.Delay(300);
                Interlocked.Exchange(ref promoteAsked, 1);
                return "数据副本未就绪——[db] 本侧副本未构建";
            });
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "单机协商成主");
            peerTask = ForgerLoopAsync(forger, P + 3, () => Volatile.Read(ref peerPhase) switch
            {
                1 => forger.Build("R3-PEER", NodeRole.Standby, 7, new EngineDoubles.ForgedExtension { Transition = "SwitchoverIn:another-session" }),
                2 => forger.Build("R3-PEER", NodeRole.Primary, 9),
                _ => forger.Build("R3-PEER", NodeRole.Standby, 7),
            });
            await WaitFor(() => engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            var failover = engine.ManualFailoverAsync();
            await WaitFor(() => Volatile.Read(ref promoteAsked) == 1, TimeSpan.FromSeconds(15), "对端升主指令已发出");
            await Task.Delay(TimeSpan.FromSeconds(2));
            // 对端明确拒绝了本次会话，但它正在另一个会话里升主：此刻强绑即双主
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
            Volatile.Write(ref peerPhase, 2); // 对端升主完成：按切换完成收尾
            Assert.Null(await failover);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(0, timeline.Count("A.Vip.Bind(force=True)"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ R3E-03：交接会话豁免上限 + 守卫探测硬超时 ============================

    [Fact]
    public async Task R3E03_对端在升主会话内超过绝对上限_视同逾期_收回主角色()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var a = await StartSinglePrimaryAsync(Cfg("R3-A", "R3-PEER", P + 4, true), log, host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // T2 = 15s → 豁免上限 = 15 + 45 + 30 = 90s
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            peerTask = ForgerLoopAsync(forger, P + 4, () => forger.Build("R3-PEER", NodeRole.Standby, 7,
                new EngineDoubles.ForgedExtension { Transition = "SwitchoverIn:sess-cap" }));
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-cap", 0));
            // 对端的会话心跳持续 95s（超过 90s 上限）：豁免到此为止——再等下去，对端升主挂死时集群永远无主
            await Task.Delay(TimeSpan.FromSeconds(95));
            Assert.True(a.Snapshot().MyRole == NodeRole.Primary, Dump(timeline, log));
            Assert.True(vip.Held);
            Assert.Equal(1, timeline.Count("A.Vip.Bind(force=True)"));
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E03_接管守卫的滞后探测挂死_按预算硬超时阻断_不挂住升主()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var host = new EngineDoubles.HookHost(timeline, "R", "db")
        {
            Built = true,
            LagProbeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), // 永不放行：探测挂死
        };
        var log = new RingEventLog();
        var cfg = Cfg("R3-R", "R3-PEER", P + 5, false);
        // 不改对端地址：心跳接收侧按来源地址校验（防伪造），改成非本机地址会让 forger 的环回包被拒收。
        // 单机拓扑下主机存活探测本就按「不可达」计（exempt 路径），弱仲裁天然可成立
        cfg.Heartbeat.MaxReplicaLagSec = 30; // 启用滞后门控（缺省 0 会整段跳过，探测挂死无从发生）
        var engine = NewEngine(cfg, log, host, vip);
        engine.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1); // 守卫探测的硬超时预算随之压到 1s
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            // 先让本机以备机在线（对端是主），再停心跳触发判死 → 弱仲裁 → R2 升主进入守卫
            peerTask = ForgerLoopAsync(forger, P + 5, () => forger.Build("R3-PEER", NodeRole.Primary, 5));
            await engine.StartAsync(CancellationToken.None);
            if (!await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Standby && engine.Snapshot().PeerAlive,
                    TimeSpan.FromSeconds(25)))
                Assert.True(false, $"备机未就位：角色={engine.Snapshot().MyRole} alive={engine.Snapshot().PeerAlive}\n{Dump(timeline, log)}");
            _peerSending = false;
            await peerTask;
            // 判死 ~1.5s + 弱仲裁 3 窗（~6s）→ R2 升主 → 守卫里的滞后探测挂死：1s 预算内必须给出「阻断」而不是挂住变更
            await WaitFor(() => log.Snapshot().Any(e =>
                (e.Level == "ERROR" || e.Level == "WARN") && e.Message.Contains("滞后检测")),
                TimeSpan.FromSeconds(20), "滞后探测超时的阻断留痕");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal(-1, timeline.IndexOf("R.Vip.Bind")); // 前缀匹配（-1=从未绑定）
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null && !peerTask.IsCompleted) await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ R3E-05：大心跳间隔下协调式接管的让出确认预算 ============================

    [Fact]
    public async Task R3E05_心跳间隔45s_让出后备心跳按45s节拍到达_升主完成而不是取消()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var host = new EngineDoubles.HookHost(timeline, "R", "db");
        var log = new RingEventLog();
        var cfg = Cfg("R3-R", "R3-PEER", P + 6, false);
        cfg.Heartbeat.IntervalMs = 45_000; // 合法配置（校验上限 60000）：可信样本最早出现在让出确认后 45s
        var released = 0;
        var engine = NewEngine(cfg, log, host, vip,
            peerDemote: (_, _) => { Interlocked.Exchange(ref released, 1); return Task.FromResult<string?>(null); });
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        _peerSending = true;
        // 对端按真实节拍发包：确认让出后第一包立即到（落点不可信），第二包 +35s（仍不可信），第三包 +80s（可信）
        var peerTask = Task.Run(async () =>
        {
            try
            {
                while (_peerSending && Volatile.Read(ref released) == 0)
                {
                    await forger.SendAsync(P + 6, forger.Build("R3-PEER", NodeRole.Primary, 5));
                    await Task.Delay(150);
                }
                await forger.SendAsync(P + 6, forger.Build("R3-PEER", NodeRole.Standby, 6)); // 让出确认时刻 +0s
                await Task.Delay(TimeSpan.FromSeconds(35));
                if (!_peerSending) return;
                await forger.SendAsync(P + 6, forger.Build("R3-PEER", NodeRole.Standby, 6)); // +35s：早于信任窗
                await Task.Delay(TimeSpan.FromSeconds(45));
                if (!_peerSending) return;
                await forger.SendAsync(P + 6, forger.Build("R3-PEER", NodeRole.Standby, 6)); // +80s：可信样本
                while (_peerSending) { await Task.Delay(2000); if (!_peerSending) break; }
            }
            catch (SocketException) { /* 引擎端口尚未就绪 */ }
            catch (ObjectDisposedException) { }
        });
        try
        {
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby && engine.Snapshot().PeerAlive,
                TimeSpan.FromSeconds(25), "备机看到对端主在线");
            var err = await engine.ManualTakeoverAsync();
            Assert.Null(err);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.Equal(1, timeline.Count("R.Vip.Bind(force=False)"));
            Assert.True(vip.Held);
        }
        finally
        {
            _peerSending = false;
            await peerTask;
            await engine.DisposeAsync();
        }
    }

    // ============================ R3E-04：隔离态让出后的 Isolated 残留 ============================

    /// <summary>见证可达性的共享开关（构造隔离态的 helper 与用例 body 各自翻转）。</summary>
    private sealed class ProbeSwitch { public bool Up; }

    /// <summary>把单机引擎构造进隔离自停态（对端判死 + 见证连续 3 窗不可达）。</summary>
    private static async Task<ClusterEngine> StartIsolatedAsync(ClusterConfig cfg, EngineDoubles.FakeVip vip,
        EngineDoubles.HookHost host, RingEventLog log, ProbeSwitch witness)
    {
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = true;
        var engine = NewEngine(cfg, log, host, vip);
        witness.Up = true;
        engine.PingOverride = ip => Task.FromResult(witness.Up && ip == "127.0.0.2");
        engine.PeerAgentProbeOverride = (_, _) => Task.FromResult(false);
        await engine.StartAsync(CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20)),
            "启动期见证可达：单机协商成主");
        witness.Up = false;
        Assert.True(await TestWait.UntilAsync(() => engine.Snapshot().Isolated, TimeSpan.FromSeconds(35)),
            "判死宽限 + 见证连续 3 窗不可达后应隔离自停");
        return engine;
    }

    [Fact]
    public async Task R3E04_隔离态让出主角色后_Isolated清除_不在备机上残留()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var witness = new ProbeSwitch();
        var a = await StartIsolatedAsync(Cfg("R3-A", "R3-PEER", P + 10, true), vip, host, log, witness);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            // 对端心跳恢复（保持在线，让出不被「请求方掉线」中止），并立即发起切换——隔离残留应随降备清除
            witness.Up = true;
            peerTask = ForgerLoopAsync(forger, P + 10, () => forger.Build("R3-PEER", NodeRole.Standby, 7));
            await WaitFor(() => a.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端心跳恢复");
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-iso", 0));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.False(a.Snapshot().Isolated);
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E04_隔离残留把备机带进恢复_角色须对齐为Primary()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var witness = new ProbeSwitch();
        var a = await StartIsolatedAsync(Cfg("R3-A", "R3-PEER", P + 11, true), vip, host, log, witness);
        try
        {
            // 构造「修复后才可能出现的残留」：隔离态下角色被外因带偏到备机（防御性对齐的靶场景）。
            // 反射只改角色字段，服务状态（已停、无 VIP）保持隔离态原样
            var roleField = typeof(ClusterEngine).GetField("_role", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(roleField);
            roleField!.SetValue(a, NodeRole.Standby);
            Assert.Null(await a.AcceptPeerDirectedTakeoverAsync("sess-rr"));
            // 服务以主口径恢复（可写、持 VIP），角色与代次必须同步——「持 VIP 却自称备机」是 R5 失明态
            Assert.Equal(NodeRole.Primary, a.Snapshot().MyRole);
            Assert.True(vip.Held);
            Assert.False(a.Snapshot().Isolated);
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ R3E-06：受控服务名笔误与停服未妥标记 ============================

    [Fact]
    public async Task R3E06_不存在的服务名_按无此服务可停处理_不阻断计划内切换()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var log = new RingEventLog();
        var services = new EngineDoubles.FakeServices(timeline, "A")
        {
            // 配置笔误（SCM 1060）：错误文本由 ServiceGuard 的固定标记开头，引擎据此与「停不下来」区别对待
            StopFailures = new[] { ("TypoSvc", ServiceGuard.NotFoundMarker + "服务 TypoSvc 不存在（请检查 GuardedServices 配置）") },
        };
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var cfg = Cfg("R3-A", "R3-PEER", P + 12, true);
        cfg.GuardedServices = new List<string> { "SvcA", "TypoSvc" };
        var a = await StartSinglePrimaryAsync(cfg, log, host, vip, services);
        try
        {
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-typo", 0));
            Assert.Equal(NodeRole.Standby, a.Snapshot().MyRole);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("不存在：按无此服务可停处理"));
        }
        finally { await a.DisposeAsync(); }
    }

    [Fact]
    public async Task R3E06_停服未妥后升主_服务全部拉起_标记与TransitionError清除()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "R");
        var log = new RingEventLog();
        var services = new EngineDoubles.FakeServices(timeline, "R")
        {
            StopFailures = new[] { ("SvcX", "服务 SvcX 不允许停止（CanStop=false），未强杀") },
        };
        var host = new EngineDoubles.HookHost(timeline, "R", "db");
        var cfg = Cfg("R3-R", "R3-PEER", P + 13, true);
        cfg.GuardedServices = new List<string> { "SvcX" };
        var a = await StartSinglePrimaryAsync(cfg, log, host, vip, services);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            // 双主收敛（安全动作）触发 Demote：SvcX 停不下来 → 降备照常完成，但停服未妥标记置位（Degraded + TransitionError）。
            // 备机窗口期（接管之前）周期重试仍拿不到「停妥」——StopFailures 保持到升主之后，确保清除断言
            // 验证的是「升主把服务全部拉起」这条路径，而不是备机侧重试恰好先停妥
            peerTask = ForgerLoopAsync(forger, P + 13, () => forger.Build("R3-PEER", NodeRole.Primary, 99));
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(20), "对端更高代次：双主收敛让位");
            Assert.Contains("没能停下来", a.Snapshot().TransitionError ?? "");
            // 对端掉线（判死）+ 单机拓扑弱仲裁天然成立：R2 自动接管 → StartGuardedServices 全部成功 → 标记解除
            _peerSending = false;
            await peerTask;
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(30), "弱仲裁成立后自动接管");
            await WaitFor(() => a.Snapshot().TransitionError is null, TimeSpan.FromSeconds(15), "停服未妥的 TransitionError 应随服务拉起清除");
            await Task.Delay(TimeSpan.FromSeconds(4)); // 健康评估每 3s 一轮
            Assert.NotEqual(NodeHealth.Degraded, a.Snapshot().MyHealth);
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null && !peerTask.IsCompleted) await peerTask;
            await a.DisposeAsync();
        }
    }

    // ============================ R3E-07 / R3E-09 / R3E-13：内联回收的失败上报、交接等待提前记录、预算下传 ============================

    [Fact]
    public async Task R3E07_内联回收时数据升主失败_进快照不被成功文案掩盖()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var log = new RingEventLog();
        var host = new EngineDoubles.HookHost(timeline, "A", "db") { PromoteFailed = { "db" } };
        var engine = NewEngine(Cfg("R3-A", "R3-PEER", P + 14, true), log, host, vip,
            peerPromote: (_, _, _) => Task.FromResult<string?>("数据副本未就绪——[db] 本侧副本未构建"));
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "单机协商成主");
            peerTask = ForgerLoopAsync(forger, P + 14, () => forger.Build("R3-PEER", NodeRole.Standby, 7));
            await WaitFor(() => engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            var err = await engine.ManualFailoverAsync();
            // 对端明确拒绝且不在会话内：本机收回主角色（服务恢复），但收回途中「db 数据升主失败」必须如实进快照
            Assert.NotNull(err);
            Assert.Contains("收回主角色", err);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.Contains("数据升主失败", engine.Snapshot().TransitionError ?? "");
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E09_让出后收尾挂死_交接等待已记录()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db")
        {
            DemoteGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), // 收尾挂死
        };
        var a = await StartSinglePrimaryAsync(Cfg("R3-A", "R3-PEER", P + 15, true), new RingEventLog(), host, vip);
        a.CatchUpBudgetOverrideForTest = TimeSpan.FromSeconds(1);
        try
        {
            var sw = a.AcceptPeerSwitchoverAsync("sess-jrnl", 0);
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(10), "让出完成（角色已翻转）");
            Assert.Null(await sw); // 不可逆点即应答；收尾在后台
            // 收尾（数据降级）停在闸门上：交接等待必须已随角色翻转写入——否则对端死亡后判定器无从起算收回时限
            var obsField = typeof(ClusterEngine).GetField("_obs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(obsField);
            var handoffField = obsField!.FieldType.GetField("Handoff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(handoffField);
            var handoff = handoffField.GetValue(obsField.GetValue(a)) as SwitchoverHandoff;
            Assert.NotNull(handoff);
            Assert.Equal("sess-jrnl", handoff!.SessionId);
        }
        finally
        {
            host.DemoteGate.TrySetResult(true);
            await WaitFor(() => a.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "挂死的收尾放行后完成");
            await a.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E13_对端发起的切换_budgetMs下传为终排空预算()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var a = await StartSinglePrimaryAsync(Cfg("R3-A", "R3-PEER", P + 16, true), new RingEventLog(), host, vip);
        try
        {
            // 请求方给出 9s 终排空预算（budgetMs > 0 分支）：宿主收到的 Drain 预算就是它；
            // 预排空预算来自配置模型缺省（30s）——两条一起证明「预算分别来自下传与配置」
            Assert.Null(await a.AcceptPeerSwitchoverAsync("sess-budget", 9_000));
            Assert.Equal(TimeSpan.FromSeconds(9), Assert.Single(host.DrainBudgets));
            Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(host.PreDrainBudgets));
        }
        finally { await a.DisposeAsync(); }
    }

    // ============================ R3E-08 / R3E-14：热应用可打断、网卡故障计时只认引擎时钟 ============================

    [Fact]
    public async Task R3E08_热应用对齐受控服务可被安全动作打断_不被45s拖延()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var services = new EngineDoubles.FakeServices(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var log = new RingEventLog();
        var cfg = Cfg("R3-A", "R3-PEER", P + 17, true);
        cfg.GuardedServices = new List<string> { "SvcA" };
        var engine = NewEngine(cfg, log, host, vip, services);
        using var forger = new EngineDoubles.HeartbeatForger(Token());
        Task? peerTask = null;
        try
        {
            await engine.StartAsync(CancellationToken.None);
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(20), "单机协商成主");
            peerTask = ForgerLoopAsync(forger, P + 17, () => forger.Build("R3-PEER", NodeRole.Standby, 7));
            await WaitFor(() => engine.Snapshot().PeerAlive, TimeSpan.FromSeconds(10), "对端在线");
            // 显式前置：协商升主的收尾（启动受控服务等）完成后执行器才空闲，此刻提交热应用才不会被拒
            await WaitFor(() => engine.Snapshot().Transition is null, TimeSpan.FromSeconds(10), "协商升主收尾完毕（执行器空闲）");
            // 集群级热应用（受控服务名单变化）：第 3 步逐个拉起服务，替身让它挂 30s（协商期不受影响——
            // StartDelay 若从启动就生效，协商升主自己的收尾也会被拖 30s）
            services.StartDelay = TimeSpan.FromSeconds(30);
            var cfg2 = Cfg("R3-A", "R3-PEER", P + 17, true);
            cfg2.GuardedServices = new List<string> { "SvcA", "SvcB" };
            var applyTask = engine.ApplyConfigAsync(cfg2);
            if (!await TestWait.UntilAsync(() => timeline.IndexOf("A.Svc.Start") >= 0, TimeSpan.FromSeconds(10)))
                Assert.True(false, $"热应用未进入受控服务对齐\n{Dump(timeline, log)}");
            // 对端以更高代次升主：双主收敛（安全动作）打断热应用——服务启动必须随取消令牌立即让路
            var preemptedAt = DateTime.UtcNow;
            _peerSending = false;
            await peerTask;
            peerTask = ForgerLoopAsync(forger, P + 17, () => forger.Build("R3-PEER", NodeRole.Primary, 99));
            await WaitFor(() => engine.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(15),
                "安全动作应在服务启动的取消令牌生效后很快完成");
            Assert.True((DateTime.UtcNow - preemptedAt).TotalSeconds < 20, "对齐受控服务不得把安全动作拖满 30s 的启动延迟");
            await applyTask; // 被打断的应用以失败收尾（结果本身不断言：打断语义已由角色变化证明）
        }
        finally
        {
            _peerSending = false;
            if (peerTask is not null) await peerTask;
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task R3E14_网卡故障计时只认引擎单调时钟_冻结期如实累计()
    {
        var timeline = new EngineDoubles.Timeline();
        var vip = new EngineDoubles.FakeVip(timeline, "A");
        var host = new EngineDoubles.HookHost(timeline, "A", "db");
        var cfg = Cfg("R3-A", "R3-PEER", P + 18, true);
        cfg.Vip.NicErrorDelayMs = 8_000;
        var a = await StartSinglePrimaryAsync(cfg, new RingEventLog(), host, vip);
        try
        {
            // 冻结引擎时钟（探测调度与门控都读它，冻结期探测不会自然发生）后第 5s 出现网卡故障，
            // 反射直调探测把起点写入（模拟「故障出现在时钟停走期间」），再过 5s 解冻：
            //   起点记引擎钟 → = 冻结值，解冻后门控读差 = 整 10s ≥ 8s，立即让位；
            //   起点记墙钟（与门控不同源）→ = 冻结值+5s，解冻后差只有 5s，还要再等 3s。
            // 4s 的等待预算把这两种起点区分开
            var frozen = DateTime.UtcNow;
            a.ClockOverrideForTest = () => frozen;
            await Task.Delay(TimeSpan.FromSeconds(5));
            a.NicErrorProbeOverride = () => "网卡 Ethernet0 状态 Down";
            var probe = typeof(ClusterEngine).GetMethod("NicProbeAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(probe);
            await (Task)probe!.Invoke(a, new object[] { true, CancellationToken.None })!;
            await Task.Delay(TimeSpan.FromSeconds(5));
            a.ClockOverrideForTest = null;
            await WaitFor(() => a.Snapshot().MyRole == NodeRole.Standby, TimeSpan.FromSeconds(4), "解冻后应立即让位（引擎时钟已累计满 8s）");
            Assert.False(vip.Held);
        }
        finally { a.NicErrorProbeOverride = null; await a.DisposeAsync(); }
    }
}
