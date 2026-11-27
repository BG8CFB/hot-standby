using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 接管数据新鲜度门控（patroni maximum_lag_on_failover 对标）：
/// 滞后超阈值/确定陈旧/检测异常 → 阻断接管；检测不可用 → 放行（可用性优先）+告警留痕；
/// 门控关闭（MaxReplicaLagSec=0）保持既有行为。
/// 附：协调倒换追平再切与角色迁移合法性表。
/// 端口 25490 段（避开 25440/25450/25460；引擎驱动 + 固定端口须挂 EnvSensitive 串行——真引擎经进程级 HOTHA_CONFIG_DIR 写节点状态）。
/// </summary>
[Collection("EnvSensitive")]
public class ReplicaLagGateTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-rlg-{Guid.NewGuid():N}");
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

    /// <summary>可注入滞后/追平结果的假 Host：Lags 驱动门控判定，NotCaughtUp 驱动追平再切。</summary>
    private sealed class LagGateHost : ISyncProviderHost
    {
        public List<ReplicaLagState> Lags = new();
        public List<string> NotCaughtUp = new();
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Lags;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget)
            => Task.FromResult<IReadOnlyList<string>>(NotCaughtUp.ToList());
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() => new();
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Array.Empty<(string, string)>();
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string JobName, List<string>?)>>(Array.Empty<(string, List<string>?)>());
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    private static ClusterConfig MakeConfig(int hbPort, int maxLagSec = 30) => new()
    {
        Name = "rlg-cluster",
        PreferPrimary = false, // 单机待命 → Standby，为接管测试准备
        Self = new NodeInfo { Name = "RLG-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = "RLG-NODE-A", PeerAddress = "192.0.2.1" }, // 对端不在线
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort, MaxReplicaLagSec = maxLagSec },
        Vip = new VipConfig { Ip = "203.0.113.81", PrefixLength = 24 }
    };

    /// <summary>启动引擎并等待其成为 Standby（单机待命，协商窗 ~10s）。</summary>
    private static async Task<ClusterEngine> StartStandbyAsync(ClusterConfig cfg, RingEventLog log, LagGateHost host)
    {
        var engine = new ClusterEngine(cfg, log, host);
        await engine.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && engine.Snapshot().MyRole != NodeRole.Standby)
            await Task.Delay(200);
        Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
        return engine;
    }

    [Fact]
    public async Task 滞后超阈值_接管被阻断()
    {
        var cfg = MakeConfig(25490);
        var log = new RingEventLog();
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: TimeSpan.FromHours(2), BlockReason: null) }
        };
        var engine = await StartStandbyAsync(cfg, log, host);
        try
        {
            var err = await engine.ManualTakeoverAsync();
            Assert.NotNull(err);
            Assert.Contains("滞后超限", err);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("接管被阻断：数据副本滞后超限"));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 确定陈旧_无量化值也阻断()
    {
        var cfg = MakeConfig(25491);
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: null, BlockReason: "复制线程异常停止: xxx") }
        };
        var engine = await StartStandbyAsync(cfg, new RingEventLog(), host);
        try
        {
            var err = await engine.ManualTakeoverAsync();
            Assert.NotNull(err);
            Assert.Contains("复制线程异常停止", err);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 检测不可用_放行并告警留痕()
    {
        var cfg = MakeConfig(25492);
        var log = new RingEventLog();
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: null, BlockReason: null) }
        };
        var engine = await StartStandbyAsync(cfg, log, host);
        try
        {
            var err = await engine.ManualTakeoverAsync();
            Assert.Null(err); // 可用性优先放行
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("滞后不可检测"));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 滞后在阈值内_放行()
    {
        var cfg = MakeConfig(25493);
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: TimeSpan.FromSeconds(3), BlockReason: null) }
        };
        var engine = await StartStandbyAsync(cfg, new RingEventLog(), host);
        try
        {
            Assert.Null(await engine.ManualTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 门控关闭_巨大滞后也放行()
    {
        var cfg = MakeConfig(25494, maxLagSec: 0); // 0=关闭（默认既有行为）
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: TimeSpan.FromDays(3), BlockReason: null) }
        };
        var engine = await StartStandbyAsync(cfg, new RingEventLog(), host);
        try
        {
            Assert.Null(await engine.ManualTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 协调倒换追平失败_取消升主()
    {
        var cfg = MakeConfig(25495);
        var log = new RingEventLog();
        var host = new LagGateHost { NotCaughtUp = { "db1" } };
        var engine = await StartStandbyAsync(cfg, log, host);
        try
        {
            var err = await engine.AcceptPeerDirectedTakeoverAsync();
            Assert.NotNull(err);
            Assert.Contains("取消升主", err);
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole); // 未升主
            Assert.Contains(log.Snapshot(), e => e.Message.Contains("RPO=0"));
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 强制接管越过滞留门控()
    {
        var cfg = MakeConfig(25496);
        var host = new LagGateHost
        {
            Lags = { new ReplicaLagState("db1", Implemented: true, Lag: TimeSpan.FromHours(5), BlockReason: null) }
        };
        var engine = await StartStandbyAsync(cfg, new RingEventLog(), host);
        try
        {
            Assert.Null(await engine.ForceTakeoverAsync());
            Assert.Equal(NodeRole.Primary, engine.Snapshot().MyRole);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ---- Host 聚合语义（真实现）：未实现接口跳过、Provider 抛异常按阻断 ----

    private sealed class ThrowingLagProvider : ISyncProvider, IReplicaLagProbe
    {
        public string Id => "throw";
        public string DisplayName => "抛异常探针";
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
        public Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
            => throw new InvalidOperationException("探针崩溃");
    }

    private sealed class PlainProvider : ISyncProvider
    {
        public string Id => "plain";
        public string DisplayName => "无探针";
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
    }

    private sealed class DictFactory : ISyncProviderFactory
    {
        private readonly Dictionary<SyncKind, ISyncProvider> _map;
        public DictFactory(Dictionary<SyncKind, ISyncProvider> map) => _map = map;
        public ISyncProvider? Resolve(SyncKind kind) => _map.TryGetValue(kind, out var p) ? p : null;
        public ISyncProvider? ResolveById(string providerId) => _map.Values.FirstOrDefault(p => p.Id == providerId);
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    private static SyncJobDefinition JobOf(SyncKind kind, string name) => new() { Kind = kind, Name = name, Enabled = true };

    [Fact]
    public async Task Host聚合_未实现接口跳过_异常按阻断()
    {
        var host = new SyncProviderHost(new DictFactory(new Dictionary<SyncKind, ISyncProvider>
        {
            [SyncKind.MySql] = new ThrowingLagProvider(),
            [SyncKind.Files] = new PlainProvider()
        }), _ => { });
        var cfg = new ClusterConfig
        {
            SyncJobs = { JobOf(SyncKind.MySql, "db1"), JobOf(SyncKind.Files, "dir1") }
        };
        await host.RebuildAsync(cfg, NodeRole.Standby, CancellationToken.None);
        var lags = host.GetReplicaLags();
        Assert.Equal(2, lags.Count);
        var db = lags.Single(l => l.JobName == "db1");
        Assert.True(db.Implemented);
        Assert.Null(db.Lag);
        Assert.NotNull(db.BlockReason);
        Assert.Contains("探针崩溃", db.BlockReason); // 异常语义=确定阻断
        var dir = lags.Single(l => l.JobName == "dir1");
        Assert.False(dir.Implemented); // 无能力=引擎跳过
        Assert.Null(dir.Lag);
        Assert.Null(dir.BlockReason);
    }

    // ---- 角色迁移合法性表（pacemaker controld_matrix 对标）----

    [Fact]
    public void 角色迁移表_全组合()
    {
        // 合法迁移
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Unknown, NodeRole.Primary), "协商当选");
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Unknown, NodeRole.Standby), "协商落备");
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Primary, NodeRole.Standby), "倒换/让位/双主败者");
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Standby, NodeRole.Primary), "接管/被指令升主");
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Primary, NodeRole.Primary), "幂等重入");
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Standby, NodeRole.Standby), "幂等重入");
        // 非法迁移：角色只会在 Primary/Standby 间流转，迁往 Unknown 无任何既有路径
        Assert.False(ClusterEngine.IsValidRoleTransition(NodeRole.Primary, NodeRole.Unknown));
        Assert.False(ClusterEngine.IsValidRoleTransition(NodeRole.Standby, NodeRole.Unknown));
        Assert.True(ClusterEngine.IsValidRoleTransition(NodeRole.Unknown, NodeRole.Unknown), "未决保持");
    }
}
