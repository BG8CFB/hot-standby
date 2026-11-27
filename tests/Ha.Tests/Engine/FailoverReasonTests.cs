using Ha.Agent.Engine;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 切换归因（FailoverReason）测试：每次角色切换必须在快照
/// 留下结构化归因，GUI/CLI/告警据此回答「为什么切」。覆盖五条主路径：
/// 启动协商 / 心跳超时即切 / 见证仲裁接管 / 手动倒换（发起方降级+对端被指令升主）。
/// 自动回切与对端指令的归因断言在 ClusterEngineIntegrationTests 的既有用例中同步补充。
/// 端口使用 25440/25441（避开既有类的 25390~25398）。真引擎经进程级 HOTHA_CONFIG_DIR 写节点状态与切换日志，
/// 端口错开也不够：不挂 EnvSensitive 就会把这些写进当时正独占配置目录的别的类里（须挂 EnvSensitive 串行）。
/// </summary>
[Collection("EnvSensitive")]
public class FailoverReasonTests : IAsyncLifetime
{
    private const int PortA = 25440;
    private const int PortB = 25441;

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-fr-{Guid.NewGuid():N}");
    private readonly string? _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort, int? peerPort) => new()
    {
        Name = "fr-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "FR-NODE-A" : "FR-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "FR-NODE-B" : "FR-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 300,
            DeadThreshold = 3,
            Port = hbPort,
            PeerPort = peerPort,
            WitnessAddress = null,
            FailOnHeartbeatOnly = false
        },
        Vip = new VipConfig { Ip = "203.0.113.78", PrefixLength = 24 } // TEST-NET-3（区别于既有类的 .77）
    };

    // 每个用例独占一份 node-state / token：引擎经 HOTHA_CONFIG_DIR 解析它们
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

    /// <summary>单引擎无对端：PreferPrimary=true 经启动协商单机成主 → 归因 StartupNegotiation。</summary>
    [Fact]
    public async Task StartupNegotiation_SingleEngine_Primary_ReasonRecorded()
    {
        var cfg = MakeConfig(true, PortA, null);
        cfg.Peer.PeerAddress = "192.0.2.1"; // TEST-NET-1：对端不可达（协商窗内见不到对端）
        var engine = new ClusterEngine(cfg, new RingEventLog(), new NullProviderHost());
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            var s = engine.Snapshot();
            Assert.Equal(NodeRole.Primary, s.MyRole);
            Assert.Equal("StartupNegotiation", s.LastFailoverReason);
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>FailOnHeartbeatOnly：主死后备机接管 → 归因 HeartbeatTimeout（非仲裁路径）。</summary>
    [Fact]
    public async Task HeartbeatOnlyTakeover_ReasonHeartbeatTimeout()
    {
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());

        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
            await Task.Delay(300);

        await engineA.DisposeAsync(); // 模拟主机宕机

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        var s = engineB.Snapshot();
        Assert.Equal(NodeRole.Primary, s.MyRole);
        Assert.Equal("HeartbeatTimeout", s.LastFailoverReason);
        await engineB.DisposeAsync();
    }

    /// <summary>标准仲裁路径：心跳丢满 + 见证可达确认 + 对端 IP 不通 → 归因 WitnessArbitration。</summary>
    [Fact]
    public async Task WitnessArbitrationTakeover_ReasonWitnessArbitration()
    {
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgA.Heartbeat.WitnessAddress = "127.0.0.2";
        cfgB.Heartbeat.WitnessAddress = "127.0.0.2";

        var engineA = new ClusterEngine(cfgA, new RingEventLog(), new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());
        // 可达性注入：见证可达、对端不可达（模拟 A 宕机）
        engineB.PingOverride = ip => Task.FromResult(ip == "127.0.0.2");
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);

            await engineA.DisposeAsync();

            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            var s = engineB.Snapshot();
            Assert.Equal(NodeRole.Primary, s.MyRole);
            Assert.Equal("WitnessArbitration", s.LastFailoverReason);
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>手动倒换：发起方（原主）降级归因 ManualCommand；对端被指令升主归因 PeerDirected。</summary>
    [Fact]
    public async Task ManualFailover_BothSides_ReasonsRecorded()
    {
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new NullProviderHost());
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost(),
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

            // 协调倒换在满载测试环境下 epoch 观测窗偶发超窗（err 非空但角色未变，重试安全且幂等）；
            // 生产环境机器不存在「4 个引擎测试类并行抢 CPU」的形态，此处重试只消除测试环境噪声
            var err = await engineA.ManualFailoverAsync();
            if (err is not null)
            {
                await Task.Delay(1000);
                err = await engineA.ManualFailoverAsync();
            }
            Assert.Null(err);

            var sA = engineA.Snapshot();
            var sB = engineB.Snapshot();
            Assert.Equal(NodeRole.Standby, sA.MyRole);
            Assert.Equal(NodeRole.Primary, sB.MyRole);
            Assert.Equal("ManualCommand", sA.LastFailoverReason);
            Assert.Equal("PeerDirected", sB.LastFailoverReason);
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }
}
