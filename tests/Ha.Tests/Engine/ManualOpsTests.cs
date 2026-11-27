using Ha.Agent.Control;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 手动操作回归（菜单项的真后端）：job.resync / job.verify / takeover.guarded /
/// config.clear / stats / pause+resume 的 per-JobId 定向。
/// 挂 EnvSensitive：改写 HOTHA_CONFIG_DIR（config.clear 落盘断言）+ 双引擎心跳端口（25470/25471 独立段），
/// 与改环境变量/绑端口的类并行会互相污染。
/// </summary>
[Collection("EnvSensitive")]
public class ManualOpsTests : IDisposable
{
    private const int PortA = 25470;
    private const int PortB = 25471;
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-manual-ops-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public ManualOpsTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        Directory.CreateDirectory(_cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 清理尽力而为 */ }
    }

    // ---------- stats op ----------

    [Fact]
    public async Task StatsOp_返回当前值与历史点()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        var resp = await ControlClient.CallAsync(new ControlRequest { Op = "stats" }, 8000);
        Assert.True(resp.Ok, resp.Error);
        Assert.NotNull(resp.Stats);
        Assert.InRange(resp.Stats.CpuPercent, 0, 100);
        Assert.InRange(resp.Stats.MemPercent, 0, 100);
        Assert.True(resp.Stats.DiskTotalGb > 0, "系统盘容量应大于 0");
        Assert.True(resp.Stats.AgentMemMb > 0, "Agent 进程工作集应大于 0");
        Assert.NotEmpty(resp.Stats.Points); // 构造即采首样，首个 stats 应答即有历史点
    }

    // ---------- 引擎未运行的统一拒绝 ----------

    [Theory]
    [InlineData("job.resync")]
    [InlineData("job.verify")]
    [InlineData("takeover.guarded")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task 新Op_引擎未运行_统一拒绝(string op)
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        var resp = await ControlClient.CallAsync(new ControlRequest { Op = op, JobId = "any-job" }, 8000);
        Assert.False(resp.Ok);
        Assert.Contains("引擎未运行", resp.Error);
    }

    // ---------- config.clear ----------

    [Fact]
    public async Task ConfigClear_删除配置与节点状态_保留Token()
    {
        NodeStateStore.GetOrCreateToken(); // 落盘 token.txt
        ConfigStore.Save(new ClusterConfig { Version = ClusterConfig.CurrentVersion, Name = "ha-cluster", PreferPrimary = true });
        NodeStateStore.SetLastRole("Primary", 3); // 落盘 node-state.json
        var tokenPath = Path.Combine(_cfgDir, "token.txt");
        Assert.True(File.Exists(tokenPath), "前置：Token 已生成");

        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        var resp = await ControlClient.CallAsync(new ControlRequest { Op = "config.clear" }, 15000);
        Assert.True(resp.Ok, resp.Error);
        Assert.Null(ConfigStore.TryLoad());
        Assert.False(File.Exists(Path.Combine(_cfgDir, "node-state.json")));
        Assert.True(File.Exists(tokenPath), "清配置必须保留 token.txt（否则 GUI 管道鉴权立即失联）");
    }

    // ---------- per-Job pause/resume 与 verify（真实 SyncProviderHost + 假 Provider） ----------

    private sealed class RecordingProbeProvider : ISyncProvider, ISwitchDivergenceProbe
    {
        public List<string>? Divergent; // null=探测不可用
        public List<string> Calls { get; } = new();
        public SyncJobStatus StatusToReport { get; set; } = new() { State = "CaughtUp", InitialSyncDone = true };

        public string Id => "fake";
        public string DisplayName => "假 Provider（记录调用）";
        public IReadOnlyList<string> SupportedVersions => new[] { "1.0" };
        public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) => null;
        public Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct) { Calls.Add($"Start:{role}"); return Task.CompletedTask; }
        public Task StopAsync(SyncJobDefinition job) { Calls.Add("Stop"); return Task.CompletedTask; }
        public Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);
        public string? ReplicaReady(SyncJobDefinition job) => null;
        public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress) => Task.FromResult<string?>(null);
        public SyncJobStatus GetStatus(string jobId) { var s = StatusToReport; s.JobId = jobId; return s; }
        public Task<List<string>?> GetSwitchDivergentFilesAsync(SyncJobDefinition job, CancellationToken ct) => Task.FromResult(Divergent);
    }

    private sealed class FakeFactory : ISyncProviderFactory
    {
        private readonly ISyncProvider _p;
        public FakeFactory(ISyncProvider p) => _p = p;
        public ISyncProvider? Resolve(SyncKind kind) => _p;
        public ISyncProvider? ResolveById(string providerId) => _p;
        public IReadOnlyList<EngineDescriptor> DescribeAll() => Array.Empty<EngineDescriptor>();
    }

    private static ClusterConfig OneJobConfig() => new()
    {
        Name = "manual-ops",
        PreferPrimary = true,
        Self = new NodeInfo { Name = "OPS-A", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = "OPS-B", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = PortA },
        Vip = new VipConfig { Ip = "203.0.113.90", PrefixLength = 24 },
        SyncJobs = new List<SyncJobDefinition> { new() { Id = "job-1", Name = "任务一", Kind = SyncKind.Files } }
    };

    private static async Task<SyncProviderHost> BuildHostAsync(RecordingProbeProvider provider)
    {
        var host = new SyncProviderHost(new FakeFactory(provider), _ => { });
        await host.RebuildAsync(OneJobConfig(), NodeRole.Primary, CancellationToken.None);
        return host;
    }

    [Fact]
    public async Task PauseResumeJob_定向停启_任务不存在报错()
    {
        var provider = new RecordingProbeProvider();
        var host = await BuildHostAsync(provider);

        var perr = await host.PauseJobAsync("job-1");
        Assert.Null(perr);
        Assert.Contains("Stop", provider.Calls);

        var rerr = await host.ResumeJobAsync("job-1", NodeRole.Standby);
        Assert.Null(rerr);
        Assert.Contains("Start:Standby", provider.Calls);

        var missing = await host.PauseJobAsync("no-such-job");
        Assert.NotNull(missing);
        Assert.Contains("任务不存在", missing);
    }

    [Fact]
    public async Task VerifyJob_文件任务_差异清单进报告()
    {
        var provider = new RecordingProbeProvider
        {
            Divergent = new List<string> { @"D:\data\a.txt", @"D:\data\b.txt" }
        };
        var host = await BuildHostAsync(provider);

        var r = await host.VerifyJobAsync("job-1", CancellationToken.None);
        Assert.Null(r.Error);
        Assert.False(r.Ok);
        Assert.Contains(r.Lines, l => l.Contains("2 个差异文件"));
        Assert.Contains(r.Lines, l => l.Contains("a.txt"));
    }

    [Fact]
    public async Task VerifyJob_探测不可用_报告无结论_任务不存在报错()
    {
        var provider = new RecordingProbeProvider { Divergent = null };
        var host = await BuildHostAsync(provider);

        var r = await host.VerifyJobAsync("job-1", CancellationToken.None);
        Assert.Null(r.Error);
        Assert.False(r.Ok);
        Assert.Contains(r.Lines, l => l.Contains("不可用"));

        var missing = await host.VerifyJobAsync("no-such-job", CancellationToken.None);
        Assert.NotNull(missing.Error);
        Assert.Contains("任务不存在", missing.Error);
    }

    // ---------- 引擎级：ResyncJob 角色门控与标记翻转 ----------

    private sealed class RecordingProviderHost : ISyncProviderHost
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) { Calls.Enqueue($"Rebuild:{currentRole}"); return Task.CompletedTask; }
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) { Calls.Enqueue($"Reconcile:{role}"); return Task.CompletedTask; }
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

    private static ClusterConfig EngineConfig(bool preferPrimary, int hbPort, int? peerPort, string jobId)
    {
        var cfg = new ClusterConfig
        {
            Name = "ops-cluster",
            PreferPrimary = preferPrimary,
            Self = new NodeInfo { Name = preferPrimary ? "OPS-A" : "OPS-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = preferPrimary ? "OPS-B" : "OPS-A", PeerAddress = "127.0.0.1" },
            Heartbeat = new HeartbeatConfig
            {
                IntervalMs = 300, DeadThreshold = 3, Port = hbPort, PeerPort = peerPort,
                WitnessAddress = null, FailOnHeartbeatOnly = false
            },
            Vip = new VipConfig { Ip = "203.0.113.91", PrefixLength = 24 } // TEST-NET-3：netsh 绑定失败引擎容错
        };
        if (jobId is not null)
            cfg.SyncJobs.Add(new SyncJobDefinition { Id = jobId, Name = "重推任务", Kind = SyncKind.Files });
        return cfg;
    }

    [Fact]
    public async Task ResyncJob_备机拒绝_主机翻转标记并立即重推()
    {
        NodeStateStore.SetInitialSyncDone("resync-job", true, "seeded"); // 前置：模拟已种子完成
        var hostA = new RecordingProviderHost();
        var engineA = new ClusterEngine(EngineConfig(true, PortA, PortB, "resync-job"), new RingEventLog(), hostA);
        var engineB = new ClusterEngine(EngineConfig(false, PortB, PortA, "resync-job"), new RingEventLog(), new RecordingProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);

            // 备机拒绝（数据面保护：备机种子=以陈旧数据覆盖权威端）
            var bErr = await engineB.ResyncJobAsync("resync-job");
            Assert.NotNull(bErr);
            Assert.Contains("主节点", bErr);

            // 主机执行：标记翻回 false + 立即 Reconcile（不等 60s 周期）
            var aErr = await engineA.ResyncJobAsync("resync-job");
            Assert.Null(aErr);
            Assert.False(NodeStateStore.GetInitialSyncDone("resync-job"));
            Assert.Contains("Reconcile:Primary", hostA.Calls);

            // 不存在的任务
            var missErr = await engineA.ResyncJobAsync("no-such");
            Assert.NotNull(missErr);
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    // ---------- 引擎级：ManualTakeover（备机侧协调接管） ----------

    [Fact]
    public async Task ManualTakeover_备机协调接管_对端降级后升主()
    {
        var engineA = new ClusterEngine(EngineConfig(true, PortA, PortB, null), new RingEventLog(), new RecordingProviderHost());
        var engineB = new ClusterEngine(EngineConfig(false, PortB, PortA, null), new RingEventLog(), new RecordingProviderHost(),
            peerDemote: (peer, timeoutMs) => engineA.AcceptPeerDirectedDemoteAsync()); // 直连回调模拟 TransferClient.PeerDemoteAsync
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.True(engineB.Snapshot().PeerAlive, "前置：B 应看到 A 在线（协调式前提）");

            var err = await engineB.ManualTakeoverAsync();
            Assert.Null(err);

            var deadline2 = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline2 && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole);
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    [Fact]
    public async Task ManualTakeover_主机调用拒绝_对端拒降级时取消接管()
    {
        var engineA = new ClusterEngine(EngineConfig(true, PortA, PortB, null), new RingEventLog(), new RecordingProviderHost());
        var engineB = new ClusterEngine(EngineConfig(false, PortB, PortA, null), new RingEventLog(), new RecordingProviderHost(),
            peerDemote: (peer, timeoutMs) => Task.FromResult<string?>("connection refused")); // 对端降级指令失败且对端实际未降级
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);

            // 主机侧：幂等拒绝
            var aErr = await engineA.ManualTakeoverAsync();
            Assert.NotNull(aErr);
            Assert.Contains("已是主节点", aErr);

            // 备机侧：对端仍发 Primary 心跳 → 观测窗超时后取消（不脑裂抢主）
            var bErr = await engineB.ManualTakeoverAsync();
            Assert.NotNull(bErr);
            Assert.Contains("未观测到对端降级完成", bErr);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }
}
