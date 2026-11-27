using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// TCP 探活与附加见证修复的回归测试（防脑裂 + 禁 ICMP 环境适配）：
/// ① WitnessProbeMode=Tcp 时对端探测必须用对端传输端口（PeerTransferPort ?? TransferPort）
///    且 isWitness=false——修复前两处接管决策漏传 isWitness，对端被探到 WitnessTcpPort（探的是
///    见证端口语义而非对端 Agent 存活语义）；
/// ② 仅配置附加见证（WitnessAddresses）而无主见证时，备机走见证仲裁而非弱仲裁——修复前
///    witnessConfigured 只认 WitnessAddress，附加见证的仲裁价值被整体跳过。
/// 端口 25470/25471（避开既有类；引擎驱动 + 固定端口须挂 EnvSensitive 串行）。
/// </summary>
[Collection("EnvSensitive")]
public class TcpWitnessProbeTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-twp-{Guid.NewGuid():N}");

    public Task InitializeAsync() { Directory.CreateDirectory(_cfgDir); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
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

    private static ClusterConfig MakeStandbyConfig(int hbPort) => new()
    {
        Name = "twp-cluster",
        PreferPrimary = false, // 备机视角：对端（真主）死亡后由本机接管
        Self = new NodeInfo { Name = "TWP-NODE-B", PeerAddress = "192.0.2.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = "TWP-NODE-A", PeerAddress = "192.0.2.1" }, // TEST-NET-1：单机形态恒不可达
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort },
        Vip = new VipConfig { Ip = "203.0.113.81", PrefixLength = 24 }
    };

    /// <summary>TCP 模式（无 PeerTransferPort）：对端探测用本集群 TransferPort、isWitness=false。
    /// 修复前形态＝断言 (192.0.2.1, 9999, true) 出现——探错端口且语义错位。</summary>
    [Fact]
    public async Task Tcp探活_对端默认用传输端口_不用见证端口()
    {
        var cfg = MakeStandbyConfig(25470);
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";   // 主见证（ProbeOverride 判可达）
        cfg.Heartbeat.WitnessProbeMode = "Tcp";
        cfg.Heartbeat.WitnessTcpPort = 9999;          // 与传输端口拉开差距，断言才有区分度
        cfg.TransferPort = 25471;
        cfg.PeerTransferPort = null;
        await RunTakeoverProbeTestAsync(cfg, expectPeerPort: 25471);
    }

    /// <summary>TCP 模式（显式 PeerTransferPort）：对端探测用对端专属端口（单机双进程异端口拓扑）。</summary>
    [Fact]
    public async Task Tcp探活_配置对端端口_对端探测用PeerTransferPort()
    {
        var cfg = MakeStandbyConfig(25470);
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.WitnessProbeMode = "Tcp";
        cfg.Heartbeat.WitnessTcpPort = 9999;
        cfg.TransferPort = 25471;
        cfg.PeerTransferPort = 25472;
        await RunTakeoverProbeTestAsync(cfg, expectPeerPort: 25472);
    }

    /// <summary>仅附加见证（无主见证）：备机按见证路径接管（WitnessArbitration），
    /// 而非修复前的弱仲裁（WeakArbitration，对端 ping 不通即接管、跳过见证确认）。</summary>
    [Fact]
    public async Task 仅附加见证_无主见证_仍走见证仲裁接管()
    {
        var cfg = MakeStandbyConfig(25471);
        cfg.Heartbeat.WitnessAddress = null;                                  // 无主见证
        cfg.Heartbeat.WitnessAddresses = new List<string> { "127.0.0.5" };    // 仅附加见证（可达）
        var engine = new ClusterEngine(cfg, new RingEventLog(), new NullProviderHost());
        engine.PingOverride = ip => Task.FromResult(ip == "127.0.0.5");       // 附加见证可达，对端不可达
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 12s 协商宽限 + 判死 ~1s + 见证确认 3 次 × 2s + 探测/接管 → 60s 预算
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            var s = engine.Snapshot();
            Assert.Equal(NodeRole.Primary, s.MyRole);
            Assert.Equal("WitnessArbitration", s.LastFailoverReason); // 修复前＝WeakArbitration
            Assert.True(s.WitnessReachable ?? false, "附加见证可达应聚合上报为有仲裁");
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>共用驱动：备机 → 对端死亡 + 见证可达 → 接管；断言探针记录的端口与 isWitness。</summary>
    private static async Task RunTakeoverProbeTestAsync(ClusterConfig cfg, int expectPeerPort)
    {
        var engine = new ClusterEngine(cfg, new RingEventLog(), new NullProviderHost());
        var probes = new List<(string Ip, int Port, bool IsWitness)>();
        var gate = new object();
        engine.ProbeOverride = (ip, port, isWitness) =>
        {
            lock (gate) probes.Add((ip, port, isWitness));
            return Task.FromResult(ip == cfg.Heartbeat.WitnessAddress); // 见证可达、对端不可达
        };
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            var s = engine.Snapshot();
            Assert.Equal(NodeRole.Primary, s.MyRole);
            Assert.Equal("WitnessArbitration", s.LastFailoverReason);

            lock (gate)
            {
                // 对端探测：端口=传输端口语义（对端 Agent 监听口），且明确 isWitness=false
                Assert.Contains(probes, p => p.Ip == "192.0.2.1" && p.Port == expectPeerPort && !p.IsWitness);
                // 回归哨兵：对端地址绝不能以见证身份被探测（修复前形态＝WitnessTcpPort + isWitness=true）
                Assert.DoesNotContain(probes, p => p.Ip == "192.0.2.1" && p.IsWitness);
                // 见证探测本身仍走 WitnessTcpPort（正例，防端口选择修过头）
                Assert.Contains(probes, p => p.Ip == cfg.Heartbeat.WitnessAddress && p.Port == 9999 && p.IsWitness);
            }
        }
        finally { await engine.DisposeAsync(); }
    }
}
