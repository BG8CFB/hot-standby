using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 活动网卡故障检测与双备收敛：
/// ① 网卡 down 在 NicErrorDelayMs 防抖窗口内恢复 → 不让位（驱动重置/网卡重启不误切）；
/// ② 持续 down 超防抖 → 让位（停服务/释放 VIP/降备，归因 NicError）；
/// ③ 让位后对端（心跳仍在线，走不到判死接管）凭双备收敛接管——修复前双备死锁无人服务。
/// 网卡状态经 NicErrorProbeOverride 注入（单测无法真实弄 down 网卡；迁移备用网卡的成功路径
/// 涉及真实 netsh 网卡操作，留 e2e 层验证）。
/// 端口 25475/25476（避开既有类；引擎驱动 + 固定端口须挂 EnvSensitive 串行）。
/// </summary>
[Collection("EnvSensitive")]
public class NicErrorFailoverTests : IAsyncLifetime
{
    private const int PortA = 25475;
    private const int PortB = 25476;

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-ne-{Guid.NewGuid():N}");
    private readonly string? _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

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

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort, int? peerPort) => new()
    {
        Name = "ne-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "NE-NODE-A" : "NE-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "NE-NODE-B" : "NE-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort, PeerPort = peerPort },
        Vip = new VipConfig { Ip = "203.0.113.83", PrefixLength = 24 } // TEST-NET-3：netsh 绑定失败由注入豁免绕开
    };

    /// <summary>防抖窗口内恢复：down 3s（NicErrorDelayMs=6s）后网卡恢复 → 不让位、日志留痕恢复。</summary>
    [Fact]
    public async Task 网卡瞬时故障_防抖窗口内恢复_不让位()
    {
        var cfg = MakeConfig(true, PortA, null); // 单机形态无需对端
        cfg.Peer.PeerAddress = "192.0.2.1";      // 对端不可达 → 单机协商成主
        cfg.Vip.NicErrorDelayMs = 6000;
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        var down = false;
        engine.NicErrorProbeOverride = () => down ? "网卡 以太网 状态 Down" : null;
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitRoleAsync(engine, NodeRole.Primary, 20);
            // down 3s（< 防抖 6s）→ 恢复 → 再观察 10s（防抖窗口若误判会在此期间让位）
            down = true;
            await Task.Delay(TimeSpan.FromSeconds(3));
            down = false;
            await Task.Delay(TimeSpan.FromSeconds(10));
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("让位"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("活动网卡已恢复"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>持续 down 超防抖（3s）→ 让位：Standby + 归因 NicError。</summary>
    [Fact]
    public async Task 网卡持续故障_超防抖_让位切换()
    {
        var cfg = MakeConfig(true, PortA, null);
        cfg.Peer.PeerAddress = "192.0.2.1";
        cfg.Vip.NicErrorDelayMs = 3000;
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        engine.NicErrorProbeOverride = () => "网卡 以太网 状态 Down";
        await engine.StartAsync(CancellationToken.None);
        try
        {
            await WaitRoleAsync(engine, NodeRole.Primary, 20);
            // 检测周期 2s + 防抖 3s + 让位动作（停服务/解绑）→ 15s 内完成
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal("NicError", engine.Snapshot().LastFailoverReason);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("释放 VIP 并让位"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>双备收敛：A（主）网卡故障让位后，心跳仍在线的 B（判死接管不适用）
    /// 观测双备持续 20s → 接管（PeerDirected）；A 在 30s 抑制窗内不反抢。</summary>
    [Fact]
    public async Task 让位后对端凭双备收敛接管_双备死锁解除()
    {
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgA.Vip.NicErrorDelayMs = 0; // 立即让位
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        engineA.NicErrorProbeOverride = () => "网卡 以太网 状态 Down";
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 协商收敛：A 主 B 备（互发心跳）
            await WaitRoleAsync(engineA, NodeRole.Primary, 25);
            await WaitRoleAsync(engineB, NodeRole.Standby, 25);

            // A 让位（down 检测 ~2s）→ B 双备观测累计 20s → B 接管。预算 60s。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Equal("PeerDirected", engineB.Snapshot().LastFailoverReason);
            // A 保持备（30s 抑制窗 + 心跳观测到 B 已主）
            Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole);
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("释放 VIP 并让位"));
            Assert.Contains(logB.Snapshot(), e => e.Message.Contains("双备收敛"));
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    private static async Task WaitRoleAsync(ClusterEngine engine, NodeRole role, int timeoutSec)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != role)
            await Task.Delay(300);
        Assert.Equal(role, engine.Snapshot().MyRole);
    }
}
