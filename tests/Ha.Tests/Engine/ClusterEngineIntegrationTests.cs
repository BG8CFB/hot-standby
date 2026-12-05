using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 集群引擎单机集成测试：一台机器上两个引擎实例（不同心跳端口）模拟双节点。
/// 覆盖：引擎启动协商（一主一备）、手动倒换（epoch 对齐 + 降级前确认门）、故障接管
/// （心跳超时即切 / 见证确认节奏 / 见证不可达拒绝）、双主 Epoch+名字序仲裁、
/// 自动回切门控（数据未追平阻塞 → 追平后放行）。
/// VIP 实际绑定需要管理员权限，引擎对 netsh 失败有容错（记日志不崩），断言只验证角色逻辑。
/// </summary>
[Collection("EnvSensitive")] // 改写 HOTHA_CONFIG_DIR / HOTHA_TOKEN（进程级环境变量）+ 固定端口，与同类用例必须串行
public class ClusterEngineIntegrationTests : IAsyncLifetime
{
    private const int PortA = 25390;
    private const int PortB = 25391;

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-it-{Guid.NewGuid():N}");
    private readonly string? _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort, int? peerPort) => new()
    {
        Name = "it-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "IT-NODE-A" : "IT-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "IT-NODE-B" : "IT-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 300,          // 加速测试
            DeadThreshold = 3,
            Port = hbPort,
            PeerPort = peerPort,
            WitnessAddress = null,     // 无见证（避免测试依赖网关 ICMP）
            FailOnHeartbeatOnly = false
        },
        Vip = new VipConfig { Ip = "203.0.113.77", PrefixLength = 24 } // TEST-NET-3 保留段，netsh 绑定会失败但引擎容错
    };

    // 每个用例独占一份 node-state / token：引擎经 HOTHA_CONFIG_DIR 解析它们，LastEpoch 从 0 起、不与其它类共享
    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldCfgDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 临时目录清理尽力而为 */ }
        await Task.CompletedTask;
    }

    private sealed class NullProviderHost : ISyncProviderHost
    {
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() => new();
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Array.Empty<(string, string)>();
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>>(Array.Empty<(string, List<string>?)>());
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    /// <summary>可记录调用序列的假 Host：验证 P0 断链修复后的生命周期接线（Rebuild 被调、切换时 Promote/Demote 触发、停止时 StopAll）。</summary>
    private sealed class RecordingProviderHost : ISyncProviderHost
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();
        public volatile bool Built;

        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct)
        {
            Calls.Enqueue($"Rebuild:{currentRole}");
            Built = true;
            return Task.CompletedTask;
        }
        public Task PromoteAllAsync() { Calls.Enqueue("PromoteAll"); return Task.CompletedTask; }
        public Task DemoteAllAsync(string newPrimaryAddress) { Calls.Enqueue("DemoteAll"); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) { Calls.Enqueue("CatchUpAll"); return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()); }
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() { Calls.Enqueue("PauseAll"); return Task.CompletedTask; }
        public Task ResumeAllAsync(NodeRole role) { Calls.Enqueue($"ResumeAll:{role}"); return Task.CompletedTask; }
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) { Calls.Enqueue($"Reconcile:{role}"); return Task.CompletedTask; }
        public bool IsBuilt => Built;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(Built);
        public Task StopAllAsync() { Calls.Enqueue("StopAll"); return Task.CompletedTask; }
        public List<SyncJobStatus> GetAllStatuses() => new();
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Array.Empty<(string, string)>();
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>>(Array.Empty<(string, List<string>?)>());
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    /// <summary>同步任务状态可控的假 Host：驱动自动回切门控的「数据是否追平」输入（回切门控时序测试用）。
    /// 无任务时 AllJobsCaughtUp 视为已追平，故必须恒返回一个任务并以 JobState 表达追平进度。</summary>
    private sealed class JobStateProviderHost : ISyncProviderHost
    {
        public volatile string JobState = "Syncing";
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() =>
            new() { new SyncJobStatus { JobId = "gate-job", State = JobState } };
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Array.Empty<(string, string)>();
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>>(Array.Empty<(string, List<string>?)>());
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    /// <summary>副本就绪状态可控的假 Host（接管守卫测试用）：ReplicaUnready 按开关返回，
    /// 模拟「备机从未收到种子/重种子进行中」的数据面（bench run10/11 实测缺陷场景）。</summary>
    private sealed class ReplicaGateProviderHost : ISyncProviderHost
    {
        public volatile bool ReplicaReady = true;
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() =>
            new() { new SyncJobStatus { JobId = "gate-job", State = "Syncing" } };
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() =>
            ReplicaReady ? Array.Empty<(string, string)>()
                : new[] { ("gate-job", "测试注入：副本未就绪（种子未完成）") };
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>>(Array.Empty<(string, List<string>?)>());
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    /// <summary>P0 断链①回归测试：引擎成为主/备后必须触发 RebuildAsync（修复前该调用全仓为零）。
    /// 协商成备的一侧同样要构建（ENG2-03）：备机零运行时就不接收复制，接管守卫也会因「从未构建」永久阻断。</summary>
    [Fact]
    public async Task Engine_BecomeRole_TriggersProviderRebuild()
    {
        var host = new RecordingProviderHost();
        var engine = new ClusterEngine(MakeConfig(true, PortB, PortA), new RingEventLog(), host);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 协商期 10s（无对端 → 单机成主）+ Rebuild 后台触发，15s 余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && host.Calls.IsEmpty)
                await Task.Delay(300);
            Assert.Contains("Rebuild:Primary", host.Calls);
        }
        finally
        {
            await engine.DisposeAsync();
            Assert.Contains("StopAll", host.Calls); // P1：停止必须停 Provider
        }

        // 备机侧：PreferPrimary=false、无对端 → 协商落定为备，同样触发构建
        var hostB = new RecordingProviderHost();
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), hostB);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && hostB.Calls.IsEmpty)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            Assert.Contains("Rebuild:Standby", hostB.Calls);
            Assert.True(hostB.Built, "备机的任务运行时应构建完成（否则接管守卫永久阻断、副本永不同步）");
        }
        finally
        {
            await engineB.DisposeAsync();
            Assert.Contains("StopAll", hostB.Calls);
        }
    }

    [Fact]
    public async Task TwoEngines_Negotiate_PrimaryAndStandby()
    {
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost());
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), logB, new NullProviderHost());

        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        try
        {
            // 协商窗口 10s + 余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            NodeRole roleA = NodeRole.Unknown, roleB = NodeRole.Unknown;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                roleA = engineA.Snapshot().MyRole;
                roleB = engineB.Snapshot().MyRole;
                if (roleA == NodeRole.Primary && roleB == NodeRole.Standby) break;
            }

            Assert.Equal(NodeRole.Primary, roleA);   // PreferPrimary=true 的做主
            Assert.Equal(NodeRole.Standby, roleB);
            Assert.True(engineA.Snapshot().PeerAlive, "A 应看到 B 在线");
            Assert.True(engineB.Snapshot().PeerAlive, "B 应看到 A 在线");
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    [Fact]
    public async Task StandbyEngine_RejectsManualFailover()
    {
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new NullProviderHost());
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 等协商完成（B 在无对端时按 PreferPrimary=false 待命）
            await Task.Delay(2000);
            var err = await engineB.ManualFailoverAsync();
            Assert.NotNull(err); // 备节点必须拒绝手动倒换
            Assert.Contains("不是主节点", err);
        }
        finally { await engineB.DisposeAsync(); }
    }

    [Fact]
    public async Task FailOnHeartbeatOnly_StandbyTakesOver_WhenPeerDies()
    {
        // B 配置心跳超时即切换，A 起来后杀掉 → B 应在 DeadThreshold×Interval 内接管
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());

        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        // 等双方协商到位
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
            await Task.Delay(300);

        // 杀 A（模拟主节点宕机）
        await engineA.DisposeAsync();

        // B 应接管（0.3s×3=0.9s 判死 + 处理，留 10s 余量）
        var deadline2 = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline2 && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);

        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        await engineB.DisposeAsync();
    }

    /// <summary>
    /// 自动回切断链回归（blocker 缺陷修复）：原实现门控满足后调 ManualFailoverAsync——该方法要求
    /// 调用方是 Primary，备机调用必被拒、门控空转死循环。修复后语义：备侧发起协调倒换——
    /// 请求现任主机让出（/peer/switchover，直连回调等价于 TransferClient.PeerSwitchoverAsync），
    /// 现任主机解绑 VIP 并降备之后本机才升主（ENG2-01：此前备机在现任主仍是主时就升主绑 VIP）。
    /// 行为变化说明：断言依据新语义编写——修复前本场景永远停在「A'=Standby / B=Primary」。
    /// </summary>
    [Fact]
    public async Task AutoFailback_StandbyWithPrimaryPeer_CoordinatedSwitchback()
    {
        // 阶段一：A(prefer) 主、B 备；杀 A → B 接管（FailOnHeartbeatOnly 模式，模拟原主故障）
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var timeline = new EngineDoubles.Timeline();
        var vipB = new EngineDoubles.FakeVip(timeline, "B");
        var hostB = new EngineDoubles.HookHost(timeline, "B", "db");
        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, hostB);
        engineB.VipController = vipB;
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline
               && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

        await engineA.DisposeAsync(); // 原主宕机

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        Assert.True(vipB.Held, "前置：B 接管后持有 VIP");

        // 阶段二：原主复活（Auto 回切、门控时长压到 1s）→ 期望 A' 请求 B 让出、B 先解绑 VIP 降备、A' 再升主
        var cfgA2 = MakeConfig(true, PortA, PortB);
        cfgA2.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        var vipA2 = new EngineDoubles.FakeVip(timeline, "A2");
        var hostA2 = new EngineDoubles.HookHost(timeline, "A2", "db");
        var engineA2 = new ClusterEngine(cfgA2, new RingEventLog(), hostA2, peerSwitchover: (_, sid, _, _) => engineB.AcceptPeerSwitchoverAsync(sid));
        engineA2.VipController = vipA2;
        await engineA2.StartAsync(CancellationToken.None);
        try
        {
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            while (DateTime.UtcNow < deadline
                   && !(engineA2.Snapshot().MyRole == NodeRole.Primary && engineB.Snapshot().MyRole == NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA2.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            // 归因断言：A' 经协调倒换回主 = AutoFailback（发起方，确定性）；
            // B 是被 A' 请求让出的 = PeerDirected——不再是「对端指令或双主仲裁让位皆可」：
            // 双主仲裁让位意味着 A' 升主时 B 还是主（双主窗口），ENG2-01 之后不允许出现
            Assert.Equal("AutoFailback", engineA2.Snapshot().LastFailoverReason);
            Assert.Equal("PeerDirected", engineB.Snapshot().LastFailoverReason);
            Assert.DoesNotContain(logB.Snapshot(), e => e.Message.Contains("双主冲突"));
            // 先让出、后升主：B 解绑 VIP 在 A' 数据升主与绑定之前；全程不存在两台都持 VIP
            Assert.True(timeline.IndexOf("B.Vip.Unbind(held=True)") < timeline.IndexOf("A2.Host.PromoteAll"), timeline.ToString());
            Assert.True(timeline.IndexOf("B.Vip.Unbind(held=True)") < timeline.IndexOf("A2.Vip.Bind(force=False)"), timeline.ToString());
            Assert.False(vipB.Held);
            Assert.True(vipA2.Held);
        }
        finally
        {
            await engineA2.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>协商期心跳回归（缺陷修复）：双引擎零间隔同时启动，必须在协商死线（10s）之前完成
    /// 角色协商。修复前：协商窗内双方都不发心跳，互相看不见、各自盲等满 10s 死线按缺省角色定夺
    /// （e2e 场景③实测失败根因）。判据：7s 内（死线-3s 余量）角色稳定为一主一备且互相在线。</summary>
    [Fact]
    public async Task SimultaneousStart_NegotiatesBeforeDeadline_BeatsFlowDuringNegotiation()
    {
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(7); // 必须早于 10s 协商死线
            while (DateTime.UtcNow < deadline
                   && !(engineA.Snapshot().MyRole == NodeRole.Primary && engineB.Snapshot().MyRole == NodeRole.Standby))
                await Task.Delay(200);

            Assert.True(engineA.Snapshot().MyRole == NodeRole.Primary
                && engineB.Snapshot().MyRole == NodeRole.Standby,
                $"7s 内未完成协商（A={engineA.Snapshot().MyRole} B={engineB.Snapshot().MyRole}）——协商期心跳未生效");
            Assert.True(engineA.Snapshot().PeerAlive, "A 应在协商期看到 B");
            Assert.True(engineB.Snapshot().PeerAlive, "B 应在协商期看到 A");
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>从未见过对端的判死回归（缺陷修复）：对端先死、备机后启动（FailOnHeartbeatOnly 模式）。
    /// 修复前 _peerMissedBeats 只在 _peerAlive=true 后累计 → peerDead 恒 false → 永不接管。</summary>
    [Fact]
    public async Task StandbyTakesOver_WhenPeerDiedBeforeEverSeen()
    {
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 12s 从未见过宽限（含协商窗）+ 3×300ms 判死 + 处理余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>审计附加修测项（心跳判死边界）：DeadThreshold=N 时必须恰在第 N 个丢失周期判死接管，
    /// N-1 个丢失周期内不得提前切换（过早=无谓业务中断；过晚=延长停机窗口）。FailOnHeartbeatOnly=true
    /// 直切路径（见证节奏已由 C9 用例覆盖）：先以可控 HeartbeatChannel 冒充对端建立在线，再停发观测切换时刻。</summary>
    [Fact]
    public async Task HeartbeatDeathBoundary_SurvivesNMinus1Misses_TakesOverAtNthMiss()
    {
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", "it-c2-boundary-token");
        try
        {
            var cfgB = MakeConfig(false, PortB, PortA);
            cfgB.Heartbeat.IntervalMs = 300;
            cfgB.Heartbeat.DeadThreshold = 3;
            cfgB.Heartbeat.FailOnHeartbeatOnly = true;
            var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());
            await engineB.StartAsync(CancellationToken.None);
            try
            {
                // 冒充对端 A（Primary）：B 协商让位成备并观测到对端在线——判死语义只在「见过对端」后适用
                await using var fakeA = new Ha.Net.HeartbeatChannel("IT-NODE-A", "127.0.0.1", 25398, "it-c2-boundary-token");
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < deadline
                       && !(engineB.Snapshot().MyRole == NodeRole.Standby && engineB.Snapshot().PeerAlive))
                {
                    await fakeA.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: 1, sendPort: PortB);
                    await Task.Delay(150);
                }
                Assert.True(engineB.Snapshot().MyRole == NodeRole.Standby && engineB.Snapshot().PeerAlive,
                    $"前置失败：未观测到「备机+对端在线」状态（角色={engineB.Snapshot().MyRole}）");

                // 停发心跳。第 3 次丢拍最早发生在 t0+900ms（300ms 节流 × 3），750ms 检查点必然仍处
                // N-1（≤2 次丢拍）窗口——角色必须仍是备、对端仍判活，否则为提前判死。
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Task.Delay(750);
                var snapNMinus1 = engineB.Snapshot();
                Assert.True(NodeRole.Standby == snapNMinus1.MyRole && snapNMinus1.PeerAlive,
                    $"N-1 边界失败：仅 2 个丢失周期内即判死（角色={snapNMinus1.MyRole}，对端判活={snapNMinus1.PeerAlive}）");

                // 第 3 次丢拍后必须完成接管；下界 ≥850ms（判死最早 t0+900ms 留时钟容差），
                // 上界 8s（含 TakeoverAsync 全流程余量）
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
                while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                    await Task.Delay(100);
                Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
                Assert.True(sw.ElapsedMilliseconds >= 850,
                    $"接管过早（{sw.ElapsedMilliseconds}ms < 850ms）：未满 DeadThreshold 个丢失周期即判死");
            }
            finally { await engineB.DisposeAsync(); }
        }
        finally { Environment.SetEnvironmentVariable("HOTHA_TOKEN", null); }
    }

    /// <summary>审计缺陷 C7 回归：被对端命令升主（手动倒换的升主侧）时 epoch 必须对齐到
    /// 「不低于对端最后观测值」再 +1。修复前本机 epoch 只按自身历史递增——本机曾让位后
    /// epoch 落后于接管过多次的对端，升主后双主仲裁会立刻把自己打回备机，而命令方已在
    /// 确认后降级 → 双备死锁。同时覆盖 C10 双主仲裁路径：对端 epoch 高 → 在任主让位。</summary>
    [Fact]
    public async Task PeerDirectedTakeover_EpochAlignedToPeer_SurvivesTransitionWindow()
    {
        // 独立 token（env 优先级最高，绕开 NodeStateStore 磁盘解析），测试后恢复
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", "it-c7-token");
        try
        {
            var logA = new RingEventLog();
            var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost());
            await engineA.StartAsync(CancellationToken.None);
            try
            {
                // A 单机成主（协商窗 10s + 余量）
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Primary)
                    await Task.Delay(300);
                Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);

                // 模拟对端 B（长期接管、epoch 极高的在任主）持续发心跳——用真实 HeartbeatChannel
                // 生成合法 HMAC 报文；epoch 高于 A → 双主仲裁让 A 归位为备（C10：epoch 高者胜）。
                // peerEpoch 必须动态取 A 的实际 epoch 再加裕量：A 的 epoch 起点取自 node-state 的 LastEpoch
                // （重启恢复语义），写死的大数不保证高于它，会让让位断言悬空
                var peerEpoch = LastLoggedEpoch(logA) + 1_000_000;
                await using var fakeB = new Ha.Net.HeartbeatChannel("IT-NODE-B", "127.0.0.1", 25395, "it-c7-token");
                await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Standby)
                {
                    await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                    await Task.Delay(300);
                }
                Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole); // C10：对端 epoch 高 → 让位

                // B 命令 A 升主（手动倒换的升主侧）。修复后 A 的 epoch 对齐为 peerEpoch+1
                Assert.Null(await engineA.AcceptPeerDirectedTakeoverAsync());

                // 过渡窗口：B 仍在广播自己的 Primary 心跳（降级尚未完成）——
                // 修复后 A（epoch=peerEpoch+1）不得被打回，否则双备死锁
                for (var i = 0; i < 15; i++)
                {
                    await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                    await Task.Delay(300);
                }
                Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            }
            finally { await engineA.DisposeAsync(); }
        }
        finally { Environment.SetEnvironmentVariable("HOTHA_TOKEN", null); }
    }

    /// <summary>审计缺陷 C9 回归：见证可达 + 心跳丢失 → 备机经「见证确认」路径接管成主。
    /// 此前自动化只覆盖了「见证不可达拒绝接管」（e2e 场景①）与「无见证弱仲裁不接管」（场景②），
    /// 主力接管分支（见证可达确认）零验证。见证用 127.0.0.1（本机永远可达）。</summary>
    [Fact]
    public async Task WitnessReachable_StandbyTakesOver_AfterPeerDeath()
    {
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgA.Heartbeat.WitnessAddress = "127.0.0.2"; // 见证（环回段另一地址，仅作区分标识）
        cfgB.Heartbeat.WitnessAddress = "127.0.0.2";

        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        // 可达性注入（同机双进程拓扑 127.0.0.1 恒 ping 通，无法复现「对端主机死」）：
        // 见证 127.0.0.2 → 可达；其余（对端 PeerAddress）→ 不可达 = 模拟 A 主机宕机
        engineB.PingOverride = ip => Task.FromResult(ip == "127.0.0.2");
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline &&
                   (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

            await engineA.DisposeAsync(); // 模拟主机 A 宕机（心跳消失）

            // B：判死（3×300ms）+ 见证确认 → 接管。修复前该分支无任何自动化验证
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Contains(logB.Snapshot(), e => e.Message.Contains("见证") && e.Message.Contains("可达"));
        }
        finally
        {
            await engineB.DisposeAsync();
        }
    }

    /// <summary>审计缺陷 C9 补充（单引擎形态）：对端不可达（TEST-NET-1）+ 见证可达（本机环回）+
    /// FailOnHeartbeatOnly=false——必须按「2s×WitnessConfirmCount」节奏确认见证后才经
    /// 『见证可达确认』分支接管，接管理由日志含「见证…可达已确认」。
    /// 节奏下界断言（≥16.2s）捕获退化为「判死即接管」的回归（那会在 ~13s 完成）。</summary>
    [Fact]
    public async Task WitnessReachable_SingleEngine_TakesOverAtWitnessConfirmCountPace()
    {
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Peer.PeerAddress = "192.0.2.1"; // TEST-NET-1：对端不可达（单机无双引擎）
        cfgB.Heartbeat.WitnessAddress = "127.0.0.1";
        cfgB.Heartbeat.WitnessConfirmCount = 3;
        cfgB.Heartbeat.FailOnHeartbeatOnly = false;
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        // 可达性注入（确定性）：见证可达、对端不可达——不依赖真实 ICMP，排除测试机路由/防火墙差异抖动
        engineB.PingOverride = ip => Task.FromResult(ip == "127.0.0.1");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(35);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(200);
            sw.Stop();
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            // 节奏下界：从未见过宽限 12s + 判死 3×300ms + 见证确认 3 次（首查后每 2s 一次）≈ 16.6s 起
            Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(16.2),
                $"接管过早（{sw.Elapsed.TotalSeconds:0.0}s）——未按 WitnessConfirmCount=3 × 2s 节奏确认见证");
            Assert.Contains(logB.Snapshot(),
                e => e.Message.Contains("见证") && e.Message.Contains("可达已确认"));
            Assert.True(engineB.Snapshot().WitnessReachable ?? false, "接管后快照应报告见证可达");
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>审计缺陷 C9 补充：见证不可达（TEST-NET-3）时拒绝接管——无仲裁不动作（防脑裂），
    /// 日志如实告警「见证不可达——无仲裁，拒绝接管」。此前该分支只有 e2e 佐证、无自动化验证。</summary>
    [Fact]
    public async Task WitnessUnreachable_StandbyRefusesTakeover_NoQuorum()
    {
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Peer.PeerAddress = "192.0.2.1";
        cfgB.Heartbeat.WitnessAddress = "203.0.113.1"; // TEST-NET-3：见证不可达
        cfgB.Heartbeat.FailOnHeartbeatOnly = false;
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        engineB.PingOverride = _ => Task.FromResult(false); // 见证与对端均不可达（确定性注入）
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 判死 ~12.9s 后首个判死周期即输出拒绝接管日志（30s 限频、lastStatusLog 起点为 MinValue）
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
            var sawRefusal = false;
            while (DateTime.UtcNow < deadline && !sawRefusal)
            {
                await Task.Delay(300);
                sawRefusal = logB.Snapshot()
                    .Any(e => e.Message.Contains("见证不可达") && e.Message.Contains("拒绝接管"));
            }
            Assert.True(sawRefusal, "未见「见证不可达——无仲裁，拒绝接管」日志");

            // 再观察 5s（远超「判死即接管」的完成点 ~13s）：必须仍为备机
            await Task.Delay(5000);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            Assert.False(engineB.Snapshot().WitnessReachable ?? true, "快照应如实报告见证不可达");
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>审计缺陷 C7 双引擎集成回归：A 经多次角色变更把 epoch 拉高后发起 ManualFailoverAsync。
    /// 修复前 B（自身 epoch 落后于 A）被命令升主后，双主仲裁会立刻把它打回备机，而 A 已按确认降级
    /// → 双备死锁。修复后：B 升主前对齐 epoch（严格高于 A），A 降级前观测到 B 的更高 epoch 主心跳
    /// 才让位——终态必须恰好一方 Primary 且稳定。</summary>
    [Fact]
    public async Task ManualFailover_AfterRepeatedRoleChanges_EndsWithExactlyOnePrimary()
    {
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), logB, new NullProviderHost());
        // 手动倒换对端命令通道：直连回调等价于生产链路（TransferClient.PeerTakeoverAsync →
        // TransferServer POST /peer/takeover → AcceptPeerDirectedTakeoverAsync，见 Program.cs 接线）
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost(),
            peerTakeover: (peer, timeoutMs) => engineB.AcceptPeerDirectedTakeoverAsync());
        await engineB.StartAsync(CancellationToken.None);
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

            // A 多次角色变更（降级↔升主）拉高 epoch（每次 +1）；B 全程 Standby、epoch 不变
            for (var i = 0; i < 3; i++)
            {
                Assert.Null(await engineA.AcceptPeerDirectedDemoteAsync());
                Assert.Null(await engineA.AcceptPeerDirectedTakeoverAsync());
            }
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);

            // 静置 1.5s（≈5 个心跳周期）：让 B 的对齐样本 _lastPeerEpoch 追上 A 的最终 epoch——
            // 排除「样本天然滞后」干扰后，修复前 B 的自身 epoch 仍远低于 A（这正是缺陷场景）
            await Task.Delay(1500);

            Assert.Null(await engineA.ManualFailoverAsync());

            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole); // 刚升主的新主留住
            Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole); // 旧主让位——无双备死锁
            // 确认门：旧主先让出、再等对端升主的确认；确认到了才以备节点收尾（对端没升起来则收回主角色）
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("对端已升主并确认"));

            // 终态稳定性：3s 内恰好一方 Primary，无仲裁反复横跳
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500);
                Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
                Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole);
            }
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>审计缺陷 C10 双引擎全链路：协商 A主/B备 → A 宕机 B 接管 → A 复活在任者优先让位 →
    /// 构造双 Primary（直接调 A2 的受令升主 = 模拟陈旧/误发的协调升主指令，B 未配合降级）→
    /// OnPeerHeartbeat 的双主 Epoch 仲裁必须让 epoch 较高的 A2 留任、B 让位，终态一主一备且稳定。</summary>
    [Fact]
    public async Task PeerDeath_Takeover_ReviveYield_DualPrimaryEpochArbitration()
    {
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true; // 快速接管（见证节奏已由上方 C9 用例单独覆盖）
        var logB = new RingEventLog();
        var engineA = new ClusterEngine(cfgA, new RingEventLog(), new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline
               && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole); // 阶段①：协商 A主/B备
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

        await engineA.DisposeAsync(); // 阶段②：A 宕机
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole); // B 接管成新主

        var engineA2 = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        await engineA2.StartAsync(CancellationToken.None); // 阶段③：A 复活（prefer=true、Manual 回切）
        try
        {
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineA2.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engineA2.Snapshot().MyRole); // 在任者优先：复活旧主让位
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);

            // 阶段④：构造双 Primary——升主前 A2 的 epoch 已对齐到 B 的观测值再 +1（严格更高）
            Assert.Null(await engineA2.AcceptPeerDirectedTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engineA2.Snapshot().MyRole);

            // 双主 Epoch 仲裁（OnPeerHeartbeat → DemoteSelfAsync）：A2 epoch 更高 → B 让位
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            Assert.Contains(logB.Snapshot(), e => e.Message.Contains("双主冲突")); // 走的是仲裁路径

            // 终态恰好一主一备且稳定（无反复横跳）
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500);
                Assert.Equal(NodeRole.Primary, engineA2.Snapshot().MyRole);
                Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            }
        }
        finally
        {
            await engineA2.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>审计缺陷 C10 同 Epoch 平局裁决：双主且 epoch 相等时按节点名字典序小者胜。
    /// 用真实 HeartbeatChannel（与引擎同源 Token，HMAC 合法）构造对端主心跳，epoch 取自引擎日志。
    /// 两侧断言：对端名字更小 → 本机让位；对端名字更大 → 本机留任（不因平局误降级）。</summary>
    [Fact]
    public async Task DualPrimary_SameEpoch_NameOrderTieBreak()
    {
        var logA = new RingEventLog();
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            // 角色翻转与「epoch=」日志非同刻可见：升主内部先置角色、再落盘 node-state（同步文件 IO，
            // 套件并行下可被拖慢）、最后才写日志——两条件都等到再断言，消除负载下的取样竞态
            var epoch = -1L;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (engineA.Snapshot().MyRole == NodeRole.Primary && TryLastLoggedEpoch(logA, out epoch))
                    break;
                await Task.Delay(300);
            }
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.True(epoch >= 0, "日志中未找到任何 epoch= 记录");

            var token = Ha.Core.Support.NodeStateStore.GetOrCreateToken().Token;

            // 同 epoch + 对端名字更小（"AAA-TIE-PEER" 字典序在 "IT-NODE-A" 之前）→ 对端胜，本机让位
            await using var smallerPeer = new Ha.Net.HeartbeatChannel("AAA-TIE-PEER", "127.0.0.1", 25396, token);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Standby)
            {
                await smallerPeer.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch, PortA);
                await Task.Delay(300);
            }
            Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole);
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("双主冲突")); // 走的是仲裁降级路径

            // 本机重新升主（epoch 再 +1）：同 epoch + 对端名字更大 → 本机留任。
            // 角色翻到备节点先于让位收尾结束，收尾完成前请求升主会被按「忙」拒绝（指令未受理、没有副作用），所以只在忙的时候
            // 等一等再请求；其它失败照旧直接让用例失败
            string? promoteError;
            var promoteDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            do
            {
                promoteError = await engineA.AcceptPeerDirectedTakeoverAsync();
                if (PeerCommandResult.IsBusy(promoteError)) await Task.Delay(200);
            } while (PeerCommandResult.IsBusy(promoteError) && DateTime.UtcNow < promoteDeadline);
            Assert.Null(promoteError);
            var epoch2 = LastLoggedEpoch(logA);
            Assert.True(epoch2 > epoch, $"重新升主后 epoch 必须更高（{epoch} → {epoch2}）");
            await using var biggerPeer = new Ha.Net.HeartbeatChannel("ZZZ-TIE-PEER", "127.0.0.1", 25397, token);
            for (var i = 0; i < 10; i++)
            {
                await biggerPeer.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch2, PortA);
                await Task.Delay(300);
                Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole); // 平局时大名字对端不构成让位理由
            }
        }
        finally { await engineA.DisposeAsync(); }
    }

    /// <summary>自动回切门控时序（附加修测项）：数据未追平时，即使时间门（PeerStable/ResyncGate 均 1s）
    /// 早已满足也不得回切（保持当前主继续服务、门控原因日志可见）；数据追平后门控放行、协调回切完成。</summary>
    [Fact]
    public async Task AutoFailback_BlockedUntilDataCaughtUp_ThenCoordinatedSwitchback()
    {
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineA = new ClusterEngine(cfgA, new RingEventLog(), new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline
               && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

        await engineA.DisposeAsync(); // 原主宕机
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole); // B 接管

        var hostA2 = new JobStateProviderHost { JobState = "Syncing" }; // 复活后数据一直未追平
        var cfgA2 = MakeConfig(true, PortA, PortB);
        cfgA2.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        var logA2 = new RingEventLog();
        var engineA2 = new ClusterEngine(cfgA2, logA2, hostA2,
            peerDemote: (peer, timeoutMs) => engineB.AcceptPeerDirectedDemoteAsync());
        await engineA2.StartAsync(CancellationToken.None);
        try
        {
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineA2.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engineA2.Snapshot().MyRole); // 复活旧主先让位（在任者优先）

            // 门控保持：时间门 1s+1s 早已满足，但数据未追平 → 再等 6s（3 倍时间门）仍不得回切
            await Task.Delay(6000);
            Assert.Equal(NodeRole.Standby, engineA2.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Contains(logA2.Snapshot(), e => e.Message.Contains("自动回切等待中")); // 门控原因如实可见

            hostA2.JobState = "CaughtUp"; // 数据追平 → 门控放行
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline
                   && !(engineA2.Snapshot().MyRole == NodeRole.Primary && engineB.Snapshot().MyRole == NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA2.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
        }
        finally
        {
            await engineA2.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>从引擎日志解析最近一次角色变更后的 epoch（「◆/◇ 成为…节点（…）epoch=N」尾部数字）。
    /// 用于同 epoch 平局裁决等需要精确知道引擎当前 epoch 的断言。</summary>
    private static long LastLoggedEpoch(RingEventLog log)
    {
        Assert.True(TryLastLoggedEpoch(log, out var last), "日志中未找到任何 epoch= 记录");
        return last;
    }

    /// <summary>非断言版 epoch 提取（等待循环用；升主日志可能滞后于角色翻转一拍）。</summary>
    private static bool TryLastLoggedEpoch(RingEventLog log, out long last)
    {
        last = 0;
        var found = false;
        foreach (var e in log.Snapshot())
        {
            var idx = e.Message.LastIndexOf("epoch=", StringComparison.Ordinal);
            if (idx >= 0 && long.TryParse(e.Message[(idx + "epoch=".Length)..].TrimEnd(), out var v))
            {
                last = v;
                found = true;
            }
        }
        return found;
    }

    /// <summary>接管守卫回归（bench run10/11 实测缺陷：饿死假切换 + 空库升主）：备机数据副本未就绪时，
    /// 对端死亡不得自动接管（保持备节点），快照/日志如实披露阻断原因；副本就绪后（30s 重试节流窗口）
    /// 自动接管完成。修复前：从未收到种子的空库备机会照常升主，服务切到空数据库（数据丢失级风险）。</summary>
    [Fact]
    public async Task Takeover_BlockedWhileReplicaUnready_ProceedsWhenReady()
    {
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var hostB = new ReplicaGateProviderHost { ReplicaReady = false }; // B 从未收到种子
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, hostB);
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline
               && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

        await engineA.DisposeAsync(); // A 宕机

        // 判死（3×300ms）后首个接管尝试即被守卫阻断；再观察 5s（远超无守卫时的完成点）
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline
               && !logB.Snapshot().Any(e => e.Message.Contains("接管被阻断")))
            await Task.Delay(200);
        await Task.Delay(5000);
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole); // 未就绪 → 不升主
        Assert.Contains("接管被阻断", engineB.Snapshot().LastFailoverInfo ?? "");
        Assert.Contains(logB.Snapshot(), e => e.Message.Contains("强制接管")); // 指引文案可见

        // 副本就绪（种子完成）：30s 重试节流窗口过后自动接管
        hostB.ReplicaReady = true;
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);

        await engineB.DisposeAsync();
    }

    /// <summary>强制接管越过数据副本守卫（人工兜底语义）：操作者明示承担风险时升主放行，
    /// 但未就绪任务必须逐条告警留痕（操作者可见他要接管的到底是什么）。</summary>
    [Fact]
    public async Task ForceTakeover_BypassesReplicaGuard_WithAuditableWarning()
    {
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Peer.PeerAddress = "192.0.2.1"; // 对端不可达（单机形态，无 A）
        var hostB = new ReplicaGateProviderHost { ReplicaReady = false };
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, hostB);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole); // 无对端 → 待命

            Assert.Null(await engineB.ForceTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole); // 强制接管放行
            Assert.Contains(logB.Snapshot(),
                e => e.Message.Contains("强制接管越过数据副本守卫")); // 风险告警留痕
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>手动倒换（协调式）的升主侧同样受守卫约束：对端副本未就绪时命令失败回传，
    /// 命令方（在任主）取消降级保持服务连续——手动切到空库与自动切到空库是同一种数据丢失。</summary>
    [Fact]
    public async Task ManualFailover_AbortedWhenPeerReplicaUnready_PrimaryKeepsServing()
    {
        var hostB = new ReplicaGateProviderHost { ReplicaReady = false };
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), hostB);
        var logA = new RingEventLog();
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost(),
            peerTakeover: (peer, timeoutMs) => engineB.AcceptPeerDirectedTakeoverAsync());
        await engineB.StartAsync(CancellationToken.None);
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);

            var err = await engineA.ManualFailoverAsync();
            Assert.NotNull(err);
            Assert.Contains("数据副本未就绪", err); // 守卫原因回传命令方
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole); // 在任主保持服务连续
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole); // 对端未升主
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("取消本机降级"));
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }
}
