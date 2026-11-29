using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 见证与隔离测试（多探测点仲裁 / 宁停不脑裂）：
/// ① 多见证列表任一可达即有仲裁（主见证故障不阻断接管）；
/// ② 主机隔离检测——对端+见证双不可达时 StopAppsWhenIsolated=true 停服务释放 VIP（Degraded），
///    见证恢复后自动恢复（Online）。
/// 端口 25460（避开既有类；引擎驱动 + 固定端口须挂 EnvSensitive 串行——真引擎经进程级 HOTHA_CONFIG_DIR 写节点状态）。
/// </summary>
[Collection("EnvSensitive")]
public class WitnessIsolationTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-wi-{Guid.NewGuid():N}");
    private readonly string? _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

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

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort) => new()
    {
        Name = "wi-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "WI-NODE-A" : "WI-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "WI-NODE-B" : "WI-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort },
        Vip = new VipConfig { Ip = "203.0.113.80", PrefixLength = 24 }
    };

    /// <summary>主见证不可达 + 附加见证可达 → 仍有仲裁，按见证路径接管（归因 WitnessArbitration）。</summary>
    [Fact]
    public async Task 多见证_主见证故障_附加见证可达仍可接管()
    {
        var cfg = MakeConfig(false, 25460);
        cfg.Peer.PeerAddress = "192.0.2.1";          // 对端不可达（单机形态）
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";   // 主见证：不可达
        cfg.Heartbeat.WitnessAddresses = new List<string> { "127.0.0.3", "127.0.0.4" }; // 附加：.3 可达
        cfg.Heartbeat.FailOnHeartbeatOnly = false;
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        // 注入：仅附加见证 127.0.0.3 可达，其余（主见证/对端）不可达
        engine.PingOverride = ip => Task.FromResult(ip == "127.0.0.3");
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(200);
            var s = engine.Snapshot();
            Assert.Equal(NodeRole.Primary, s.MyRole);
            Assert.Equal("WitnessArbitration", s.LastFailoverReason);
            Assert.True(s.WitnessReachable ?? false, "附加见证可达应聚合上报为有仲裁");
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>隔离检测全周期：双不可达 → 停止+Degraded；见证恢复 → 自动恢复+Online。</summary>
    [Fact]
    public async Task 隔离检测_双不可达停服务降级_见证恢复自动还原()
    {
        var cfg = MakeConfig(true, 25461);
        cfg.Peer.PeerAddress = "192.0.2.1";
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = true;
        cfg.GuardedServices = new List<string> { "HothaNoSuchServiceX" }; // 不存在的服务：验证不崩、有留痕
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        // 阶段零：启动时见证可达（启动单机升主须有仲裁）→ 协商成主；阶段一：全部不可达（对端+见证）
        var witnessUp = true;
        engine.PingOverride = ip => Task.FromResult(witnessUp && ip == "127.0.0.2");
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var primaryDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < primaryDeadline && engine.Snapshot().MyRole != NodeRole.Primary) await Task.Delay(200);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            witnessUp = false;
            // 判死宽限 ~12s + 见证连续 3 窗不可达（每窗 2s）→ ~20s 内出现隔离停止
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            var sawIsolation = false;
            while (DateTime.UtcNow < deadline && !sawIsolation)
            {
                await Task.Delay(300);
                sawIsolation = log.Snapshot().Any(e => e.Message.Contains("隔离检测"));
            }
            Assert.True(sawIsolation, "未见「隔离检测」停止日志");
            // 健康断言环境相关（非提权下 VIP netsh 绑定失败同样会 Degraded），以日志与角色为准：
            // 停止动作有留痕（受控服务停止尝试）、角色保持 Primary（隔离停止≠让位）
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("受控服务"));
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);

            // 阶段二：见证恢复（网络回來）→ 自动恢复服务 + 回 Online
            witnessUp = true;
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
            var sawRecover = false;
            while (DateTime.UtcNow < deadline && !sawRecover)
            {
                await Task.Delay(300);
                sawRecover = log.Snapshot().Any(e => e.Message.Contains("隔离解除"));
            }
            Assert.True(sawRecover, "未见「隔离解除」恢复日志");
            // 恢复动作有留痕（受控服务重新拉起尝试）；健康由周期评估重建，不在此断言（环境相关）
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("恢复受控服务"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>恢复防抖（proxysql shun 恢复三条件对标）：见证闪断（恢复 1 窗即断）不得触发
    /// 隔离解除——须连续 3 个检查窗（2s/窗）确认才恢复；确认期满后正常解除。</summary>
    [Fact]
    public async Task 隔离恢复_见证闪断不解除_连续确认才解除()
    {
        var cfg = MakeConfig(true, 25463);
        cfg.Peer.PeerAddress = "192.0.2.1";
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = true;
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        // 可变探测序列：阶段一全断 → 阶段二闪断（1 窗通 1 窗断循环）→ 阶段三持续通。
        // 隔离期间主机也探测对端主机（恢复服务须过与接管相同的仲裁），交替计数只针对见证地址
        var phase = 0;
        var probeCount = 0;
        engine.PingOverride = ip =>
        {
            if (ip != "127.0.0.2") return Task.FromResult(false); // 对端主机：始终不可达
            if (phase == 0) return Task.FromResult(true);          // 启动期：见证可达，单机成主
            if (phase == 1) return Task.FromResult(false);
            if (phase == 2) { probeCount++; return Task.FromResult(probeCount % 2 == 1); } // 交替通断
            return Task.FromResult(true);
        };
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var primaryDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < primaryDeadline && engine.Snapshot().MyRole != NodeRole.Primary) await Task.Delay(200);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);

            // 阶段一：进入隔离停止
            phase = 1;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            while (DateTime.UtcNow < deadline && !log.Snapshot().Any(e => e.Message.Contains("隔离检测"))) await Task.Delay(300);
            Assert.True(log.Snapshot().Any(e => e.Message.Contains("隔离检测")), "未见隔离停止");

            // 阶段二：见证闪断 8s（超过单窗 2s、不足连续 3 窗确认）——不得出现「隔离解除」
            phase = 2;
            await Task.Delay(TimeSpan.FromSeconds(8));
            Assert.True(!log.Snapshot().Any(e => e.Message.Contains("隔离解除")), "闪断期间不应解除隔离");

            // 阶段三：持续可达 → 防抖确认后解除
            phase = 3;
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
            while (DateTime.UtcNow < deadline && !log.Snapshot().Any(e => e.Message.Contains("隔离解除"))) await Task.Delay(300);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("隔离解除"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>未开启 StopAppsWhenIsolated（默认）：双不可达时不停服务、不降级（旧行为保持）。</summary>
    [Fact]
    public async Task 隔离检测_默认关闭_不停止不降级()
    {
        var cfg = MakeConfig(true, 25462);
        cfg.Peer.PeerAddress = "192.0.2.1";
        cfg.Heartbeat.WitnessAddress = "127.0.0.2";
        cfg.Heartbeat.StopAppsWhenIsolated = false;
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        var witnessUp = true;
        engine.PingOverride = ip => Task.FromResult(witnessUp && ip == "127.0.0.2"); // 启动时见证可达：单机成主
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var primaryDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < primaryDeadline && engine.Snapshot().MyRole != NodeRole.Primary) await Task.Delay(200);
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            witnessUp = false;
            // 等过判死+见证确认窗口
            await Task.Delay(TimeSpan.FromSeconds(20));
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("隔离检测"));
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }
}
