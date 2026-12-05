using System.Net;
using System.Net.Sockets;
using Ha.Agent;
using Ha.Agent.Control;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 待配对形态与「对端地址以加入来源为准」自愈回归（向导对端 IP 可留空的重构）：
///  ① AdoptJoinSourceAddress（GrantJoin 的核心写回，internal 经 InternalsVisibleTo 可测）：
///    待配对空地址→按加入来源回写三地址+影子名、占位/写错地址→替换为来源、地址已一致→幂等 false、
///    非法来源（空/IPv6/非 IP 串）→拒绝且配置不动、已命名对端→真实名字保留不被 IP 覆盖；
///  ② TransferServer /pair 回调透出加入来源地址（RemoteEndPoint）——A 无需预知 B 的地址；
///  ③ ClusterEngine 对端地址为空→PendingPair 态（运行中、不绑心跳端口、不协商，停止干净）；
///  ④ config.save 管道 op 接受空对端地址（ValidateConfig 放行）并热重载进 PendingPair。
/// 管道用例挂 EnvSensitive：改 HOTHA_CONFIG_DIR + 同名管道，须本机 HotHA Agent 服务停止时运行。
/// </summary>
public sealed class PendingPairAdoptionUnitTests
{
    private static ClusterConfig MakePendingConfig() => new()
    {
        Name = "adoption-test",
        PreferPrimary = true,
        Self = new NodeInfo { Name = "NODE-A", LocalAddress = "192.0.2.10", PeerAddress = "" },
        Peer = new NodeInfo { Name = "", PeerAddress = "" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 1000, DeadThreshold = 5, Port = 25390 },
        Vip = new VipConfig { Ip = "192.0.2.50", PrefixLength = 24 }
    };

    [Fact]
    public void 加入来源回写_待配对空地址_三地址与影子名全部对齐()
    {
        var cfg = MakePendingConfig();
        Assert.True(HaAgentService.AdoptJoinSourceAddress(cfg, "192.0.2.20"));
        Assert.Equal("192.0.2.20", cfg.Peer.PeerAddress);   // 心跳目标（engine 直接读）
        Assert.Equal("192.0.2.20", cfg.Peer.LocalAddress);  // BuildPeer 镜像用的对端侧地址
        Assert.Equal("192.0.2.20", cfg.Peer.Name);          // 影子名约定：Name 沿用地址（A 不知 B 机器名）
        Assert.Equal("192.0.2.20", cfg.Self.PeerAddress);   // Self 视角冗余副本同步对齐（向导回填/BuildPeer 读取）
    }

    [Fact]
    public void 加入来源回写_占位或写错地址_被来源替换()
    {
        var cfg = MakePendingConfig();
        cfg.Peer.PeerAddress = "192.0.2.99";
        cfg.Peer.LocalAddress = "192.0.2.99";
        cfg.Peer.Name = "192.0.2.99";
        cfg.Self.PeerAddress = "192.0.2.99";

        Assert.True(HaAgentService.AdoptJoinSourceAddress(cfg, "192.0.2.20"));
        Assert.Equal("192.0.2.20", cfg.Peer.PeerAddress);
        Assert.Equal("192.0.2.20", cfg.Self.PeerAddress);
        Assert.Equal("192.0.2.20", cfg.Peer.Name); // 影子名跟着换，不留旧地址残影
    }

    [Fact]
    public void 加入来源回写_地址已一致_幂等返回false()
    {
        var cfg = MakePendingConfig();
        cfg.Peer.PeerAddress = "192.0.2.20";
        cfg.Peer.LocalAddress = "192.0.2.20";
        cfg.Peer.Name = "NODE-B"; // 已被真实名字覆盖的形态
        cfg.Self.PeerAddress = "192.0.2.20";

        Assert.False(HaAgentService.AdoptJoinSourceAddress(cfg, "192.0.2.20"));
        Assert.Equal("NODE-B", cfg.Peer.Name); // 幂等路径不得动任何字段
    }

    [Theory]
    [InlineData(null)]            // HTTP 无来源（理论上不会出现）
    [InlineData("")]              // 空串
    [InlineData("   ")]           // 空白串
    [InlineData("::1")]           // IPv6：当前产品仅 IPv4（VIP/心跳白名单均 IPv4），拒绝防写出心跳白名单匹配不了的地址
    [InlineData("not-an-ip")]     // 非 IP 串
    public void 加入来源回写_非法来源_拒绝且配置原样(string? sourceIp)
    {
        var cfg = MakePendingConfig();
        cfg.Peer.PeerAddress = "192.0.2.99";

        Assert.False(HaAgentService.AdoptJoinSourceAddress(cfg, sourceIp));
        Assert.Equal("192.0.2.99", cfg.Peer.PeerAddress); // 配置原样，不被垃圾来源污染
    }

    [Fact]
    public void 加入来源回写_对端已有真实名字_名字保留()
    {
        var cfg = MakePendingConfig();
        cfg.Peer.PeerAddress = "192.0.2.99";
        cfg.Peer.LocalAddress = "192.0.2.99";
        cfg.Peer.Name = "NODE-B";

        Assert.True(HaAgentService.AdoptJoinSourceAddress(cfg, "192.0.2.20"));
        Assert.Equal("192.0.2.20", cfg.Peer.PeerAddress);
        Assert.Equal("NODE-B", cfg.Peer.Name); // 真实名字不被 IP 影子覆盖（换地址≠换机器）
    }
}

/// <summary>TransferServer /pair 来源地址透出（独立端口，不依赖 EnvSensitive 串行集合）。</summary>
public sealed class PairSourceIpTests
{
    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    [Fact]
    public async Task 配对端点_回调收到加入来源地址_而非仅配对码()
    {
        var grant = new ClusterConfig
        {
            Name = "src-ip-test", PreferPrimary = false,
            Self = new NodeInfo { Name = "NODE-B", PeerAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = "NODE-A", PeerAddress = "127.0.0.1" },
            Vip = new VipConfig { Ip = "203.0.113.50", PrefixLength = 24 }
        };
        string? capturedSource = null;
        TransferServer server = null!;
        var port = 0;
        for (var attempt = 0; ; attempt++)
        {
            port = GetFreeTcpPort();
            var candidate = new TransferServer(port, "src-ip-token",
                onPair: (_, src) => { capturedSource = src; return grant; });
            try { candidate.Start(); server = candidate; break; }
            catch (InvalidOperationException) when (attempt < 2) { /* 端口被抢：换口重试 */ }
        }
        await using (server)
        {
            var (ok, cfg, err) = await TransferClient.JoinClusterAsync("127.0.0.1", port, "TESTCODE");
            Assert.True(ok, $"加入应成功: {err}");
            Assert.NotNull(cfg);
            // 来源地址=本侧实际看到的 RemoteEndPoint：这就是 A 侧「以加入时刻事实为准」的地址来源
            Assert.Equal("127.0.0.1", capturedSource);
        }
    }
}

/// <summary>引擎待配对态与 config.save 放行空对端地址（EnvSensitive：HOTHA_CONFIG_DIR + 同名管道）。</summary>
[Collection("EnvSensitive")]
public sealed class PendingPairEngineTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-pending-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public PendingPairEngineTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        Directory.CreateDirectory(_cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
    }

    /// <summary>空 ProviderHost：PendingPair 分支不触 Provider，仅占位满足构造器契约。</summary>
    private sealed class NullHost : ISyncProviderHost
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

    private static ClusterConfig MakePendingConfig(int hbPort) => new()
    {
        Name = "pending-test",
        PreferPrimary = true,
        Self = new NodeInfo { Name = "NODE-A", LocalAddress = "127.0.0.1", PeerAddress = "" },
        Peer = new NodeInfo { Name = "", PeerAddress = "" }, // 待配对形态：对端地址与配对码都还没有
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort },
        Vip = new VipConfig { Ip = "203.0.113.77", PrefixLength = 24 } // TEST-NET-3：不绑（PendingPair 不走主循环）
    };

    [Fact]
    public async Task 引擎_对端地址为空进入PendingPair_不绑心跳端口_停止干净()
    {
        // 待配对引擎不绑端口，但故意占用「配置心跳端口」验证该形态真的不会去绑（否则 StartAsync 应失败/状态不对）
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var hbPort = ((IPEndPoint)l.LocalEndpoint).Port;

        var engine = new ClusterEngine(MakePendingConfig(hbPort), new RingEventLog(), new NullHost());
        await engine.StartAsync(CancellationToken.None);
        try
        {
            var snap = engine.Snapshot();
            Assert.True(snap.EngineRunning, "待配对仍是运行中（服务在线、可签配对码）");
            Assert.Equal("PendingPair", snap.EngineState);
            Assert.Equal(NodeRole.Unknown, snap.MyRole); // 未协商：无对端无从谈主备
        }
        finally
        {
            l.Stop();                       // 释放占用：让停止路径若真绑端口也不被本测试的占用干扰
            await engine.StopAsync();       // PendingPair 态停止不得抛（_hb/_loop 均为 null 路径）
            await engine.DisposeAsync();
        }
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task 管道config_save_空对端地址放行_热重载进PendingPair()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log,
            () => new ClusterEngine(ConfigStore.TryLoad()!, log, new NullHost()));
        await using var server = new ControlServer(holder, log);
        server.Start();
        try
        {
            var save = await ControlClient.CallAsync(new ControlRequest
            {
                Op = "config.save",
                Config = MakePendingConfig(25391) // 对端地址为空：旧版 ValidateConfig 会拒，本重构必须放行
            }, 8000);
            Assert.True(save.Ok, $"空对端地址的 config.save 被拒: {save.Error}");
            Assert.NotNull(ConfigStore.TryLoad()); // 已落盘（引擎工厂按需重读）

            var status = await ControlClient.CallAsync(new ControlRequest { Op = "status" }, 8000);
            Assert.True(status.Ok, status.Error);
            Assert.NotNull(status.Status);
            Assert.True(status.Status!.EngineRunning);
            Assert.Equal("PendingPair", status.Status.EngineState); // 保存即热重载进待配对（无需重启服务）
        }
        finally
        {
            await holder.StopEngineAsync();
        }
    }

    /// <summary>待配对态（对端地址空）构建传输客户端必须返回 null 而非抛出——
    /// 2026-10-20 实测产品级缺陷回归：全新装机未配对时 TransferClient 构造抛 ArgumentException，
    /// 服务陷入启动即崩循环（本机崩溃 805 次根因）；修复后待配对以 null 客户端 + PendingPair 待命。</summary>
    [Fact]
    public void 待配对空地址_构建传输客户端返回null不抛()
    {
        var cfg = new Ha.Core.Models.ClusterConfig(); // Peer.PeerAddress 默认空
        Assert.Empty(Ha.Agent.HaAgentService.BuildTransferAddresses(cfg));
        Assert.Null(Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, "tok"));
        cfg.Peer.PeerAddress = "192.0.2.9";
        Assert.NotNull(Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, "tok"));
        // 配置文件不存在（未跑向导）同样安全
        Assert.Null(Ha.Agent.HaAgentService.BuildTransferClientOrNull(null, "tok"));
    }
}
