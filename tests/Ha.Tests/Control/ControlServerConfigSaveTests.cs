using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ha.Agent.Control;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// config.save 管道的接线回归（R3C-07①②③ / AGT-16 / AGT-04 / AGT-05 / AGT-09 / GUIS-08）：
/// ① BaseRevision 过 CheckBaseRevision（基线过期拒绝，磁盘不变）；② 校验换统一入口
/// （NormalizeAndValidate + ExtraRuleErrors，端口口径 1~65535 与 ConfigValidator 一致）；③ 分级生效
/// （HotApply 字段变更不重启引擎——以引擎实例同一性断言）；engine.start 首次失败立即应答、重试转后台
/// 可被 engine.stop 取消；pair.current 只读回显当前配对码。
/// 挂 EnvSensitive：改写 HOTHA_CONFIG_DIR + 占用全局唯一管道名 + 引擎固定端口（25480~25482 独立段）。
/// </summary>
[Collection("EnvSensitive")]
public class ControlServerConfigSaveTests : IDisposable
{
    private const int PortDualA = 25480;
    private const int PortDualB = 25481;
    private const int PortOccupied = 25482;

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-cfgsave-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");

    public ControlServerConfigSaveTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
    }

    /// <summary>待配对形态的合法配置（对端地址空）：引擎进入 PendingPair，不绑心跳端口、不绑 VIP。</summary>
    private static ClusterConfig PendingConfig(int hbPort, string name = "CS-A") => new()
    {
        Name = "cfgsave-test",
        PreferPrimary = true,
        Self = new NodeInfo { Name = name, LocalAddress = "127.0.0.1", PeerAddress = "" },
        Peer = new NodeInfo { Name = "", PeerAddress = "" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort },
        Vip = new VipConfig { Ip = "203.0.113.90", PrefixLength = 24 }, // TEST-NET-3：不绑（PendingPair 不走主循环）
    };

    private static ClusterEngineHolder NewHolder(RingEventLog log) =>
        new(log, () => new ClusterEngine(ConfigStore.TryLoad()!, log, new NullHost()));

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

    // ---------------- ① 基线修订号（AGT-16 / R3C-07①） ----------------

    [Fact]
    public async Task config_save_基线修订号过期_拒绝保存_磁盘不变()
    {
        var log = new RingEventLog();
        var holder = NewHolder(log);
        var server = new ControlServer(holder, log);
        server.Start();
        try
        {
            var first = await ControlClient.CallAsync(new ControlRequest { Op = "config.save", Config = PendingConfig(25483) }, 30000);
            Assert.True(first.Ok, first.Error);
            var onDisk = ConfigStore.TryLoad();
            Assert.NotNull(onDisk);
            var revAfterFirst = onDisk!.ConfigRevision;

            // 打开界面时的基线是 0（旧值），磁盘已到 revAfterFirst：整份回写会删掉别处刚做的修改，必须拒绝
            var stale = await ControlClient.CallAsync(new ControlRequest
            {
                Op = "config.save", Config = PendingConfig(25483), BaseRevision = revAfterFirst - 1,
            }, 30000);
            Assert.False(stale.Ok, "基线过期的保存必须被拒绝");
            Assert.Contains("重新打开", stale.Error);
            Assert.NotNull(stale.ConfigSave);
            Assert.NotEmpty(stale.ConfigSave!.Errors);

            var after = ConfigStore.TryLoad()!;
            Assert.Equal(revAfterFirst, after.ConfigRevision);       // 磁盘未被旧副本覆盖
            Assert.Equal("CS-A", after.Self.Name);

            // 基线对齐后同一份配置可以保存（修订号 +1）
            var aligned = await ControlClient.CallAsync(new ControlRequest
            {
                Op = "config.save", Config = PendingConfig(25483), BaseRevision = revAfterFirst,
            }, 30000);
            Assert.True(aligned.Ok, aligned.Error);
            Assert.Equal(revAfterFirst + 1, ConfigStore.TryLoad()!.ConfigRevision);
        }
        finally
        {
            await server.DisposeAsync();
            await holder.StopEngineAsync();
        }
    }

    // ---------------- ② 统一校验（AGT-04 / R3C-07②） ----------------

    [Fact]
    public async Task config_save_统一校验_旧校验器看不见的非法字段_字段级拒绝()
    {
        var log = new RingEventLog();
        var holder = NewHolder(log);
        var server = new ControlServer(holder, log);
        server.Start();
        try
        {
            var cfg = PendingConfig(25484);
            cfg.Failback.Policy = "Weekly"; // 旧 9 项校验不查回切策略；未知取值会被引擎当 Manual 静默生效

            var resp = await ControlClient.CallAsync(new ControlRequest { Op = "config.save", Config = cfg }, 30000);

            Assert.False(resp.Ok, "未过统一校验的配置必须被拒绝");
            Assert.Contains("回切", resp.Error);
            Assert.NotNull(resp.ConfigSave);
            Assert.Contains(resp.ConfigSave!.Errors, e => e.Message.Contains("回切策略"));
            Assert.Null(ConfigStore.TryLoad()); // 未落盘
        }
        finally
        {
            await server.DisposeAsync();
            await holder.StopEngineAsync();
        }
    }

    [Fact]
    public async Task config_save_端口下界与统一校验同口径_1024以下放行()
    {
        var log = new RingEventLog();
        var holder = NewHolder(log);
        var server = new ControlServer(holder, log);
        server.Start();
        try
        {
            var cfg = PendingConfig(25485);
            cfg.Heartbeat.Port = 80;     // 旧服务端校验「须在 1024~65535」会拒；统一口径为 1~65535
            cfg.TransferPort = 81;

            var resp = await ControlClient.CallAsync(new ControlRequest { Op = "config.save", Config = cfg }, 30000);

            Assert.True(resp.Ok, $"端口 80/81 应按统一口径放行: {resp.Error}");
            Assert.NotNull(ConfigStore.TryLoad());
            Assert.Equal(80, ConfigStore.TryLoad()!.Heartbeat.Port);
        }
        finally
        {
            await server.DisposeAsync();
            await holder.StopEngineAsync();
        }
    }

    // ---------------- ③ 分级生效：HotApply 不重启引擎（AGT-09 / R3C-07③） ----------------

    [Fact]
    public async Task config_save_集群级字段热应用_引擎实例不变_不重启()
    {
        var log = new RingEventLog();
        var holder = NewHolder(log);
        // 对端引擎 B：独立实例，与 holder 里的 A 在回环上协商（A 优先主）
        var cfgB = new ClusterConfig
        {
            Name = "cfgsave-test",
            PreferPrimary = false,
            Self = new NodeInfo { Name = "CS-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
            Peer = new NodeInfo { Name = "CS-A", PeerAddress = "127.0.0.1" },
            Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = PortDualB, PeerPort = PortDualA },
            Vip = new VipConfig { Ip = "203.0.113.91", PrefixLength = 24 }, // TEST-NET-3，netsh 失败引擎容错
        };
        var engineB = new ClusterEngine(cfgB, log, new NullHost());
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var server = new ControlServer(holder, log);
            server.Start();
            try
            {
                var cfgA = new ClusterConfig
                {
                    Name = "cfgsave-test",
                    PreferPrimary = true,
                    Self = new NodeInfo { Name = "CS-A", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
                    Peer = new NodeInfo { Name = "CS-B", PeerAddress = "127.0.0.1" },
                    Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = PortDualA, PeerPort = PortDualB },
                    Vip = new VipConfig { Ip = "203.0.113.91", PrefixLength = 24 },
                };
                var first = await ControlClient.CallAsync(new ControlRequest { Op = "config.save", Config = cfgA }, 40000);
                Assert.True(first.Ok, first.Error);

                // 等协商落定（A 为主），HotApply 的前提是「运行中、非待配对、角色已知」
                Assert.True(await TestWait.UntilAsync(() => holder.Engine is { } e && e.IsRunning
                    && e.Snapshot().MyRole == NodeRole.Primary, TimeSpan.FromSeconds(30)),
                    "前置：A 引擎应协商为主（实际 " + (holder.Engine?.Snapshot().EngineState ?? "无引擎") + "）");
                var engineBefore = holder.Engine;
                Assert.NotNull(engineBefore);

                // 只改 HotApply 级字段（判死阈值，属「心跳与仲裁参数」）：不得重启引擎
                cfgA.Heartbeat.DeadThreshold = 4;
                cfgA.ConfigRevision = ConfigStore.TryLoad()!.ConfigRevision; // 客户端以磁盘为基线（GUI 语义）
                var second = await ControlClient.CallAsync(new ControlRequest
                {
                    Op = "config.save", Config = cfgA, BaseRevision = cfgA.ConfigRevision,
                }, 40000);

                Assert.True(second.Ok, second.Error);
                Assert.NotNull(second.ConfigSave);
                Assert.False(second.ConfigSave!.EngineReloaded, "HotApply 级变更不应重启引擎");
                Assert.False(second.ConfigSave.ProvidersReloadedOnly);
                Assert.Empty(second.ConfigSave.Errors);
                Assert.Same(engineBefore, holder.Engine); // 引擎实例同一：没有走停旧起新
                Assert.Equal(NodeRole.Primary, engineBefore.Snapshot().MyRole); // 角色未经历重新协商
                Assert.Equal(4, ConfigStore.TryLoad()!.Heartbeat.DeadThreshold);
            }
            finally
            {
                await server.DisposeAsync();
            }
        }
        finally
        {
            await holder.StopEngineAsync();
            await engineB.StopAsync();
            await engineB.DisposeAsync();
        }
    }

    // ---------------- engine.start 首次失败即应答，重试转后台（AGT-05 / R3C-07④） ----------------

    [Fact]
    public async Task engine_start_首次失败_立即失败应答_重试转后台可被stop取消()
    {
        // 心跳端口被独占占用 → 引擎 StartAsync 绑定失败（瞬态失败的典型形态：老进程套接字残留）。
        // 对端地址必须非空：待配对形态不绑心跳端口，端口占用不会造成启动失败
        using var occupied = new UdpClient(new IPEndPoint(IPAddress.Loopback, PortOccupied));
        var log = new RingEventLog();
        var holder = NewHolder(log);
        var cfg = PendingConfig(PortOccupied, "CS-FAIL");
        cfg.Peer.PeerAddress = "127.0.0.1";
        cfg.Peer.Name = "CS-PEER";
        ConfigStore.Save(cfg);

        var server = new ControlServer(holder, log);
        server.Start();
        try
        {
            var sw = Stopwatch.StartNew();
            // 旧缺陷：请求路径里 10s×30 重试，CLI 30s 预算内必然超时；现在首次失败立即应答
            var resp = await ControlClient.CallAsync(new ControlRequest { Op = "engine.start" }, 20000);
            sw.Stop();

            Assert.False(resp.Ok, "首次启动失败不得应答成功");
            Assert.Contains("重试", resp.Error);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15),
                $"engine.start 应立即返回失败（实际 {sw.Elapsed.TotalSeconds:0.0}s）——不得在请求路径里等重试循环");

            // engine.stop 取消后台重试：不得等下一个 10s 节拍才停
            var stopSw = Stopwatch.StartNew();
            await holder.StopEngineAsync();
            stopSw.Stop();
            Assert.True(stopSw.Elapsed < TimeSpan.FromSeconds(15),
                $"engine.stop 应取消后台重试并快速返回（实际 {stopSw.Elapsed.TotalSeconds:0.0}s）");
            Assert.Null(holder.Engine);
        }
        finally
        {
            await server.DisposeAsync();
            await holder.StopEngineAsync();
        }
    }

    // ---------------- pair.current：当前配对码的只读暴露（GUIS-08） ----------------

    [Fact]
    public async Task pair_current_只读回显当前配对码_不签发不作废_消费后置空()
    {
        var log = new RingEventLog();
        var pairing = new PairingService();
        var holder = new ClusterEngineHolder(log, () => null!);
        var server = new ControlServer(holder, log, pairing);
        server.Start();
        try
        {
            var none = await ControlClient.CallAsync(new ControlRequest { Op = "pair.current" }, 8000);
            Assert.True(none.Ok, none.Error);
            Assert.Null(none.Pairing); // 从未签发：没有可回显的码

            var code = pairing.IssueCode();
            var peek = await ControlClient.CallAsync(new ControlRequest { Op = "pair.current" }, 8000);
            Assert.True(peek.Ok, peek.Error);
            Assert.NotNull(peek.Pairing);
            Assert.Equal(code, peek.Pairing!.Code);
            Assert.Equal(5, peek.Pairing.RemainingAttempts);
            Assert.True(peek.Pairing.ExpiresUtc > DateTime.UtcNow.AddMinutes(29));

            // 只读查询不破坏一次性语义：码仍可正常消费
            Assert.True(pairing.TryConsume(code));
            var consumed = await ControlClient.CallAsync(new ControlRequest { Op = "pair.current" }, 8000);
            Assert.True(consumed.Ok, consumed.Error);
            Assert.Null(consumed.Pairing); // 已用：不再回显
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
