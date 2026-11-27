using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 受控服务健康巡检与 VIP 持有期自愈：
/// ① AppMonitor 滑窗内拉起超限 → 让位切换（归因 AppFailure）——应用反复崩溃本机重启无效时
///    交给对端，不再干等下一次角色切换；
/// ② 未超限 → 不切换（重启潮汐与故障的分界）；
/// ③ 持有期 VIP 丢失（非提权环境绑定必然失败=天然复现）→ 自愈路径触发，失败退避 30s 且健康置 Degraded。
/// 端口 25477（避开既有类；引擎驱动 + 固定端口须挂 EnvSensitive 串行）。
/// </summary>
[Collection("EnvSensitive")]
public class AppFailureVipHealTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-af-{Guid.NewGuid():N}");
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

    private static ClusterConfig MakePrimaryConfig(int hbPort) => new()
    {
        Name = "af-cluster",
        PreferPrimary = true,
        Self = new NodeInfo { Name = "AF-NODE-A", PeerAddress = "192.0.2.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = "AF-NODE-B", PeerAddress = "192.0.2.1" }, // 单机形态
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort },
        Vip = new VipConfig { Ip = "203.0.113.84", PrefixLength = 24 },
        GuardedServices = new List<string> { "HothaNoSuchServiceX" } // 不存在：巡检确定性发现「未运行」
    };

    /// <summary>滑窗内拉起 3 次（RestartLimit=2）→ 让位切换（AppFailure）。
    /// 拉起尝试成功失败都计数——「拉起秒崩/根本不存在」同样是本机重启无效的信号。</summary>
    [Fact]
    public async Task 应用反复故障_滑窗超限_让位切换()
    {
        var cfg = MakePrimaryConfig(25477);
        cfg.AppMonitor = new AppMonitorConfig { Enabled = true, IntervalSec = 5, RestartLimit = 2, WindowSec = 600 };
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 协商成主 ~12s + 3 次巡检 × 5s + 让位动作 → 60s 预算
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Standby)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Equal("AppFailure", engine.Snapshot().LastFailoverReason);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("本机重启无效"));
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("巡检自动拉起"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>巡检拉起但未超限（2 次 < RestartLimit=5）→ 保持服务不切换。</summary>
    [Fact]
    public async Task 应用故障未超限_保持服务不切换()
    {
        var cfg = MakePrimaryConfig(25477);
        cfg.AppMonitor = new AppMonitorConfig { Enabled = true, IntervalSec = 5, RestartLimit = 5, WindowSec = 600 };
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 成主 ~12s + 2 次巡检窗口 ≈ 25s：有巡检拉起日志但未达切换条件
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < deadline
                   && !log.Snapshot().Any(e => e.Message.Contains("巡检自动拉起")))
                await Task.Delay(300);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("巡检自动拉起"));
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("本机重启无效"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>VIP 持有期丢失自愈：非提权环境 netsh 绑定必然失败（天然复现「持有期丢失」）→
    /// 自愈回绑尝试触发，失败退避且健康降 Degraded（与升主绑定失败同口径）。</summary>
    [Fact]
    public async Task VIP持有期丢失_自愈回绑失败退避并降级()
    {
        var cfg = MakePrimaryConfig(25477); // AppMonitor 关闭（默认），隔离本用例变量
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 成主 ~12s（绑定失败）→ 7c 首检（10s 节流）→ 回绑失败留痕 → 40s 预算
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            while (DateTime.UtcNow < deadline
                   && !log.Snapshot().Any(e => e.Message.Contains("VIP 持有期丢失，回绑失败")))
                await Task.Delay(300);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("VIP 持有期丢失，回绑失败（30s 后重试）"));
            Assert.Equal(NodeHealth.Degraded, engine.Snapshot().MyHealth);
        }
        finally { await engine.DisposeAsync(); }
    }
}
