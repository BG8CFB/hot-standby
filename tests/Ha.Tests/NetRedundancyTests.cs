using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 网络冗余与仲裁增强测试：
/// ① N1 心跳双链路：主链路断、附加链路（独立回环别名+独立端口）活 → 协商与判活正常（不误判）；
///    双链路全断才判死切换；
/// ② N3 见证可达但对端 IP 也可达 → 三条件缺一 → 不接管（备机侧网络部分故障的防脑裂语义，
///    对应「备机报告网卡坏、应用仍在主机」的场景）；
/// ③ 传输多地址换路：首选地址 DNS 失败 → 轮转备选成功 + 轮转后地址粘性（真实 TransferServer）；
/// ④ 心跳报文集群名校验：不匹配集群名拒收、匹配放行（配线错接防护）。
/// 端口 25470 系 / 26830（避开既有类）。
/// </summary>
[Collection("EnvSensitive")] // 引擎类测试：改写 HOTHA_CONFIG_DIR + 固定端口，与既有引擎类串行
public class NetRedundancyTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-nr-{Guid.NewGuid():N}");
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

    /// <summary>N1：A 的主链路对端端口指向死端口（主链路单向全丢），附加链路
    /// （127.0.0.2 ↔ 127.0.0.3 : 25472）仍通——协商与心跳经链路②正常完成；
    /// 随后 A 宕机（双链路全断）B 才判死接管。</summary>
    [Fact]
    public async Task 双链路_主链路断附加链路通_不误判_全断才切换()
    {
        const int aMain = 25470, bMain = 25471, linkPort = 25472;
        var cfgA = new ClusterConfig
        {
            Name = "nr-cluster",
            PreferPrimary = true,
            Self = new NodeInfo { Name = "NR-A", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = "NR-B", PeerAddress = "127.0.0.1" },
            Heartbeat = new HeartbeatConfig
            {
                IntervalMs = 300, DeadThreshold = 3,
                Port = aMain, PeerPort = 59999, // 主链路：A→B 发往死端口（等价心跳网断）
                ExtraLinks = new List<HeartbeatLink>
                {
                    new() { LocalAddress = "127.0.0.2", PeerAddress = "127.0.0.3", Port = linkPort }
                }
            },
            Vip = new VipConfig { Ip = "203.0.113.81", PrefixLength = 24 }
        };
        var cfgB = new ClusterConfig
        {
            Name = "nr-cluster",
            PreferPrimary = false,
            Self = new NodeInfo { Name = "NR-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = "NR-A", PeerAddress = "127.0.0.1" },
            Heartbeat = new HeartbeatConfig
            {
                IntervalMs = 300, DeadThreshold = 3,
                Port = bMain, PeerPort = aMain, // 主链路正常指向 A
                FailOnHeartbeatOnly = true,     // 双链路全断后的接管模式（本测试第二段）
                ExtraLinks = new List<HeartbeatLink>
                {
                    new() { LocalAddress = "127.0.0.3", PeerAddress = "127.0.0.2", Port = linkPort }
                }
            },
            Vip = new VipConfig { Ip = "203.0.113.81", PrefixLength = 24 }
        };

        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        var logA = new RingEventLog();
        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        await engineB.StartAsync(CancellationToken.None);
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            // 协商成功（经附加链路互相可见）：A=主 B=备——「主链路断不误判」的直接证据
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
            Assert.True(engineB.Snapshot().PeerAlive, "主链路断但附加链路通：对端必须在线");
            Assert.Contains(logA.Snapshot(), e => e.Message.Contains("附加心跳链路已启动"));

            // 双链路全断（A 宕机）→ B 才判死接管
            await engineA.DisposeAsync();
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Equal("HeartbeatTimeout", engineB.Snapshot().LastFailoverReason);
        }
        finally
        {
            await engineB.DisposeAsync();
        }
    }

    /// <summary>N3：心跳全丢但「对端 IP 仍可达」——三条件缺「对端 IP 不通」→ 拒绝接管。</summary>
    [Fact]
    public async Task 见证可达且对端IP可达_心跳全丢_不接管()
    {
        var cfg = new ClusterConfig
        {
            Name = "nr-cluster",
            PreferPrimary = false,
            Self = new NodeInfo { Name = "NR-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = "NR-A", PeerAddress = "192.0.2.1" }, // 对端心跳不可达
            Heartbeat = new HeartbeatConfig
            {
                IntervalMs = 300, DeadThreshold = 3, Port = 25474,
                WitnessAddress = "127.0.0.2", FailOnHeartbeatOnly = false
            },
            Vip = new VipConfig { Ip = "203.0.113.82", PrefixLength = 24 }
        };
        var log = new RingEventLog();
        var engine = new ClusterEngine(cfg, log, new NullProviderHost());
        // 注入：见证可达 + 对端 IP 也可达（三条件缺一——「对端 IP 不通」不满足）
        engine.PingOverride = ip => Task.FromResult(true);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 协商窗 + 判死宽限 + 仲裁确认窗（≈12s + 3×2s）后再观察 8s：必须仍未接管
            await Task.Delay(TimeSpan.FromSeconds(26));
            Assert.Equal(NodeRole.Standby, engine.Snapshot().MyRole);
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("故障切换完成"));
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>③ 传输多地址换路：首选地址 DNS 解析失败（连接层异常）→ 自动轮转备选地址成功，
    /// 且轮转后粘住备选（地址粘性）。用真实 TransferServer（回环降级监听）验证。</summary>
    [Fact]
    public async Task 传输客户端_首选地址失败_轮转备选成功并粘住()
    {
        const int port = 26830;
        var server = new TransferServer(port, "nr-e2e-token");
        server.Start();
        // 首选 = 不存在的域名（DNS 快速失败，确定性无真实外网依赖）；备选 = 本机回环（真实服务端）
        var client = new TransferClient(new[] { "hotha-no-such-host.invalid", "127.0.0.1" }, port, "nr-e2e-token");
        try
        {
            var list = await client.ListOnPeerAsync(Path.GetTempPath(), CancellationToken.None);
            Assert.NotNull(list); // 到达真实服务端——DNS 失败被换路吸收
            Assert.True(client.AddressRotations >= 1, $"应发生至少 1 次地址轮转，实际 {client.AddressRotations}");

            // 地址粘性：再次调用不再新增轮转（修复前为自比较恒真断言）
            var rotationsAfterFirst = client.AddressRotations;
            _ = await client.ListOnPeerAsync(Path.GetTempPath(), CancellationToken.None);
            Assert.Equal(rotationsAfterFirst, client.AddressRotations);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>④ 心跳报文集群名校验（配线错接防护）：期望集群名与报文携带值不符 → 拒收；
    /// 集群名一致 → 正常接收（对照组，隔离测试环境干扰）。</summary>
    [Fact]
    public async Task 心跳集群名不符拒收_一致放行()
    {
        var a = new HeartbeatChannel("NR-A", "127.0.0.1", 25476, "nr-token", null, "127.0.0.1", "cluster-X");
        var b = new HeartbeatChannel("NR-B", "127.0.0.1", 25477, "nr-token", null, "127.0.0.1", "cluster-Y");
        var received = 0;
        b.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        try
        {
            await a.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 25477); // 集群名不符 → 拒收
            await Task.Delay(600);
            Assert.Equal(0, Volatile.Read(ref received));
            Assert.True(b.ClusterRejectCount >= 1, $"集群名不符应被拒收计数，实际 {b.ClusterRejectCount}");

            var c = new HeartbeatChannel("NR-A2", "127.0.0.1", 25478, "nr-token", null, "127.0.0.1", "cluster-Y");
            try
            {
                await c.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 25477); // 集群名一致 → 接收
                await Task.Delay(600);
                Assert.Equal(1, Volatile.Read(ref received));
            }
            finally { await c.DisposeAsync(); }
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }
}
