using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 配置跨节点同步的回归：对端配置合并节点本地字段并过统一校验（ENG-14）、并发决胜对大小写不同的节点名也能收敛（ENG-15）、
/// 推送不被丢（ENG-16）、推送侧日志如实（ENG-48）、Dispose 后可重启（ENG-47）、清除配置后不被拉回集群（AGT-15）、
/// 乐观并发（AGT-16），以及配置变更的分级结论（DESIGN §10.1）。
/// </summary>
[Collection("EnvSensitive")]
public class ConfigSyncRegressTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-csr-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
    private readonly RingEventLog _log = new(500);
    private int _reloads;
    private readonly List<ClusterConfig> _applied = new();

    public ConfigSyncRegressTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        SyncRuntime.Configure(null, null, null);
        ConfigSyncService.ClearClearedMark();
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力而为 */ }
    }

    private static ClusterConfig Node(string self, string peer, bool prefer, int rev, params string[] jobNames) => new()
    {
        Name = "csr", ConfigRevision = rev, PreferPrimary = prefer,
        Self = new NodeInfo { Name = self, LocalAddress = "127.0.0.1", PeerAddress = "10.0.0.2" },
        Peer = new NodeInfo { Name = peer, LocalAddress = "127.0.0.2", PeerAddress = "10.0.0.1" },
        Vip = new VipConfig { Ip = "10.0.0.100", PrefixLength = 24 },
        SyncJobs = jobNames.Select(n => new SyncJobDefinition { Id = "j-" + n, Kind = SyncKind.Files, Name = n }).ToList(),
    };

    private ConfigSyncService New(Func<ClusterConfig, IReadOnlyList<string>>? jobValidator = null) =>
        new(_log,
            () => { _reloads++; return Task.CompletedTask; },
            cfg => { _applied.Add(cfg); return Task.FromResult<ConfigSaveResultDto?>(null); },
            jobValidator);

    private static ConfigSyncPayload From(string sender, ClusterConfig cfg) =>
        new() { Revision = cfg.ConfigRevision, Sender = sender, Config = cfg };

    // ---------------- ENG-14：对端配置先校验再落盘 ----------------

    [Theory]
    [InlineData("虚拟IP为空")]
    [InlineData("前缀越界")]
    [InlineData("心跳端口越界")]
    [InlineData("任务Id重复")]
    [InlineData("虚拟IP是IPv6")]
    public async Task ENG14_对端推送非法配置_拒收并说明_本机配置不变_不重载(string what)
    {
        ConfigStore.Save(Node("HA-B", "HA-A", false, 2, "old"));
        var incoming = Node("HA-A", "HA-B", true, 3, "evil");
        switch (what)
        {
            case "虚拟IP为空": incoming.Vip.Ip = ""; break;
            case "前缀越界": incoming.Vip.PrefixLength = 99; break;
            case "心跳端口越界": incoming.Heartbeat.Port = 70000; break;
            case "任务Id重复": incoming.SyncJobs.Add(new SyncJobDefinition { Id = "j-evil", Kind = SyncKind.Files, Name = "dup" }); break;
            case "虚拟IP是IPv6": incoming.Vip.Ip = "fe80::1"; break;
        }
        var before = ConfigStore.TryLoad()!;
        var result = await New().HandleIncomingAsync(From("HA-A", incoming), "10.0.0.1");
        Assert.False(result.Accepted);
        Assert.Contains("未通过校验", result.Reason);
        Assert.Equal(2, result.LocalRevision);
        var after = ConfigStore.TryLoad()!;
        Assert.Equal(2, after.ConfigRevision);
        Assert.Equal("old", Assert.Single(after.SyncJobs).Name);
        Assert.Equal(0, _reloads);
        Assert.Empty(_applied);
        Assert.Contains(_log.Snapshot(), e => e.Level == "ERROR" && e.Message.Contains("已拒收对端"));
    }

    [Fact]
    public async Task 采纳对端配置_集群级取对端_节点本地字段保留本机_经分级应用而不是整份重载()
    {
        var local = Node("HA-B", "HA-A", false, 2, "old");
        local.Heartbeat.ExtraLinks.Add(new HeartbeatLink { LocalAddress = "127.0.0.3", PeerAddress = "10.0.0.22", Port = 25390 });
        local.TransferAddresses.Add("10.0.1.22");
        local.Vip.AdapterName = "以太网 2";
        ConfigStore.Save(local);
        var incoming = Node("HA-A", "HA-B", true, 3, "db-job");
        incoming.Heartbeat.WitnessAddress = "10.0.0.254";
        incoming.Vip.AdapterName = "以太网";

        var result = await New().HandleIncomingAsync(From("HA-A", incoming), null);

        Assert.True(result.Accepted);
        Assert.Equal(3, result.LocalRevision);
        var disk = ConfigStore.TryLoad()!;
        Assert.Equal("HA-B", disk.Self.Name);             // 视角互换：落盘的是本机视角
        Assert.Equal("HA-A", disk.Peer.Name);
        Assert.False(disk.PreferPrimary);                  // 本机的初始角色不被对端覆盖
        Assert.Equal("db-job", Assert.Single(disk.SyncJobs).Name);
        Assert.Equal("10.0.0.254", disk.Heartbeat.WitnessAddress); // 集群级字段以对端为准
        Assert.Single(disk.Heartbeat.ExtraLinks);         // 本机各链路的地址保留
        Assert.Equal("10.0.1.22", Assert.Single(disk.TransferAddresses));
        Assert.Equal("以太网 2", disk.Vip.AdapterName);    // 网卡名两台机器不同：保留本机
        Assert.Null(disk.PairingToken);
        Assert.Equal(0, _reloads);                         // 走分级应用，不整份重载
        Assert.Single(_applied);
    }

    // ---------------- ENG-15：并发决胜对大小写不同的节点名也能收敛 ----------------

    [Fact]
    public async Task ENG15_同号并发编辑_双方按同一规则收敛到同一胜者_不会互相拒收也不会假收敛()
    {
        // 本机 NodeB、对端 NodeA 同号：对端名字小 → 本机是败方，采纳
        ConfigStore.Save(Node("NodeB", "NodeA", true, 7, "b-edit"));
        var loser = await New().HandleIncomingAsync(From("NodeA", Node("NodeA", "NodeB", false, 7, "a-edit")), null);
        Assert.True(loser.Accepted);
        Assert.Equal("a-edit", ConfigStore.TryLoad()!.SyncJobs.Single().Name);

        // 反向：本机 NodeA、对端 NodeB 同号 → 本机是胜方，拒收并保住自己的编辑
        ConfigStore.Save(Node("NodeA", "NodeB", false, 7, "a-edit"));
        var winner = await New().HandleIncomingAsync(From("NodeB", Node("NodeB", "NodeA", true, 7, "b-edit")), null);
        Assert.False(winner.Accepted);
        Assert.Equal("a-edit", ConfigStore.TryLoad()!.SyncJobs.Single().Name);

        // 仅大小写不同的两个节点名是非法配置（两节点不能同名）：采纳规则直接拒绝，双方都不会「互相把对方判成败方」
        // ——那只会让双方都丢弃编辑却各自以为收敛
        ConfigStore.Save(Node("NodeA", "NODEA", true, 7, "mine"));
        var invalid = await New().HandleIncomingAsync(From("NODEA", Node("NODEA", "NodeA", false, 7, "theirs")), null);
        Assert.False(invalid.Accepted);
        Assert.Equal("自回声", invalid.Reason); // 与本机名不区分大小写地相同：按自回声丢弃
        Assert.Equal("mine", ConfigStore.TryLoad()!.SyncJobs.Single().Name);
    }

    [Fact]
    public async Task NET11_两节点同名的配置过不了采纳规则_NET18_地址与VIP只接受IPv4()
    {
        // 采纳时本机的 Self 会被本地配置替换，所以同名规则在「合并后的配置」上判定；这里直接验证规则本身
        var sameName = Node("HA-B", "ha-b", false, 2); // 仅大小写不同：心跳、日志与仲裁都区分不了
        Assert.Contains(ConfigSyncService.ExtraRuleErrors(sameName), e => e.Contains("不能同名"));

        var ipv6Peer = Node("HA-B", "HA-A", false, 2);
        ipv6Peer.Peer.PeerAddress = "fe80::2";
        Assert.Contains(ConfigSyncService.ExtraRuleErrors(ipv6Peer), e => e.Contains("不支持 IPv6"));

        Assert.Empty(ConfigSyncService.ExtraRuleErrors(Node("HA-B", "HA-A", false, 2))); // 正常配置没有额外错误

        // 同名的一侧以「自回声」被挡在采纳之前（发送方名与本机名不区分大小写地相同）
        ConfigStore.Save(Node("HA-B", "HA-A", false, 2));
        var echo = await New().HandleIncomingAsync(From("ha-b", Node("ha-b", "HA-B", true, 9)), null);
        Assert.False(echo.Accepted);
        Assert.Equal(2, ConfigStore.TryLoad()!.ConfigRevision);
    }

    // ---------------- AGT-15：清除配置后不被对端同步拉回集群 ----------------

    [Fact]
    public async Task AGT15_本机已清除配置_拒收对端推送_直到本机重新有了配置()
    {
        ConfigSyncService.MarkCleared();
        try
        {
            // 清除配置后本机没有 cluster.json：对端的任何推送都不采纳（不被自动拉回集群），哪怕修订号更高
            var rejected = await New().HandleIncomingAsync(From("HA-A", Node("HA-A", "HA-B", true, 9)), null);
            Assert.False(rejected.Accepted);
            Assert.Contains("退出集群", rejected.Reason);
            Assert.Null(ConfigStore.TryLoad());

            // 本机重新有了配置（向导 / 导入 / 保存）之后：标记即过期并自动撤下，同步恢复
            ConfigStore.Save(Node("HA-B", "HA-A", false, 2));
            var accepted = await New().HandleIncomingAsync(From("HA-A", Node("HA-A", "HA-B", true, 9)), null);
            Assert.True(accepted.Accepted);
            Assert.Equal(9, ConfigStore.TryLoad()!.ConfigRevision);
        }
        finally { ConfigSyncService.ClearClearedMark(); }
        Assert.False(ConfigSyncService.IsClearedLocally());
    }

    // ---------------- ENG-47 / ENG-16 ----------------

    [Fact]
    public void ENG47_Dispose之后再Start_不抛()
    {
        var svc = New();
        svc.Start();
        svc.Dispose();
        svc.Start();
        svc.Dispose();
    }

    [Fact]
    public async Task ENG16_推送进行中又保存了一次_当前推送结束后立即补推_不等周期()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        TransferServer server = null!;
        var port = 0;
        for (var attempt = 0; ; attempt++)
        {
            port = FreeTcpPort();
            var candidate = new TransferServer(port, "csr-token", onConfigSync: (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    return release.Task.ContinueWith(_ => new ConfigSyncResult { Accepted = true, LocalRevision = 3 });
                return Task.FromResult(new ConfigSyncResult { Accepted = true, LocalRevision = 4 });
            });
            try { candidate.Start(); server = candidate; break; }
            catch (InvalidOperationException) when (attempt < 3) { /* 端口被抢 */ }
        }
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, "csr-token");
        SyncRuntime.Configure(client, "127.0.0.1", "HA-A");
        ConfigStore.Save(Node("HA-A", "HA-B", true, 3, "first"));
        var svc = New();
        try
        {
            svc.NotifyLocalSaved();                                   // 第一轮：卡在对端处理上
            await TestWait.UntilAsync(() => Volatile.Read(ref calls) >= 1, TimeSpan.FromSeconds(5));
            ConfigStore.Save(Node("HA-A", "HA-B", true, 4, "second")); // 期间又保存了一次
            svc.NotifyLocalSaved();                                   // 推送进行中：不能丢
            release.SetResult(true);
            Assert.True(await TestWait.UntilAsync(() => Volatile.Read(ref calls) >= 2, TimeSpan.FromSeconds(5)),
                "第一轮结束后应立即补推，而不是等下一个 30s 周期");
        }
        finally
        {
            svc.Dispose();
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ---------------- ENG-48：推送侧如实记录拒收原因 ----------------

    [Theory]
    [InlineData("过期修订（本机 9 > 对端 3）", "落后于对端", 9)]
    [InlineData("并发冲突按节点名决胜：对端为败方", "对端为胜方", 3)]
    [InlineData("对端配置未通过校验，已拒收（本机配置未变）：虚拟 IP 格式无效", "被对端拒绝", 0)]
    public async Task ENG48_对端拒收时_日志如实说明_而不是报已收敛(string reason, string expected, int localRevision)
    {
        TransferServer server = null!;
        var port = 0;
        for (var attempt = 0; ; attempt++)
        {
            port = FreeTcpPort();
            var candidate = new TransferServer(port, "csr-token", onConfigSync: (_, _) =>
                Task.FromResult(new ConfigSyncResult { Accepted = false, Reason = reason, LocalRevision = localRevision }));
            try { candidate.Start(); server = candidate; break; }
            catch (InvalidOperationException) when (attempt < 3) { /* 端口被抢 */ }
        }
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, "csr-token");
        SyncRuntime.Configure(client, "127.0.0.1", "HA-A");
        ConfigStore.Save(Node("HA-A", "HA-B", true, 3));
        var svc = New();
        svc.NotifyLocalSaved();
        try
        {
            Assert.True(await TestWait.UntilAsync(() => _log.Snapshot().Any(e => e.Message.Contains(expected)), TimeSpan.FromSeconds(5)),
                $"应记录「{expected}」，实际日志：{string.Join(" | ", _log.Snapshot().Select(e => e.Message))}");
            Assert.DoesNotContain(_log.Snapshot(), e => e.Message.Contains("已收敛"));
        }
        finally
        {
            svc.Dispose();
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ---------------- AGT-16：乐观并发 ----------------

    [Fact]
    public void AGT16_客户端基线修订号与磁盘不一致_拒绝保存()
    {
        Assert.Null(ConfigSyncService.CheckBaseRevision(new ClusterConfig { ConfigRevision = 5 }, 5));
        Assert.Null(ConfigSyncService.CheckBaseRevision(new ClusterConfig { ConfigRevision = 5 }, null)); // 旧版客户端不提供
        var reason = ConfigSyncService.CheckBaseRevision(new ClusterConfig { ConfigRevision = 5 }, 4);
        Assert.NotNull(reason);
        Assert.Contains("重新打开", reason);
    }

    // ---------------- 配置变更的分级结论 ----------------

    [Fact]
    public void 配置变更分级_只改任务原地重载_集群级热应用_地址与VIP重启引擎_传输端口重启服务()
    {
        var current = Node("HA-A", "HA-B", true, 1, "db");
        current.Heartbeat.WitnessAddress = "10.0.0.254";
        current.GuardedServices.Add("MSSQLSERVER");

        var onlyJobs = Clone(current); onlyJobs.SyncJobs.Add(new SyncJobDefinition { Id = "j2", Name = "files", Kind = SyncKind.Files });
        Assert.Equal(ConfigReloadTier.JobsOnly, ClusterEngine.PlanConfigReload(current, onlyJobs).Tier);

        var onlyJobsRemoved = Clone(current); onlyJobsRemoved.SyncJobs.Clear();
        Assert.Equal(ConfigReloadTier.JobsOnly, ClusterEngine.PlanConfigReload(current, onlyJobsRemoved).Tier);

        var formatting = Clone(current); formatting.Name = " csr "; formatting.ConfigRevision = 99; formatting.PairingToken = "x";
        Assert.Equal(ConfigReloadTier.None, ClusterEngine.PlanConfigReload(current, formatting).Tier); // 归一后无行为变化

        var hot = Clone(current); hot.Failback.Policy = "Auto"; hot.GuardedServices.Add("MyBizApp"); hot.DiskWarnPercent = 80;
        var hotPlan = ClusterEngine.PlanConfigReload(current, hot);
        Assert.Equal(ConfigReloadTier.HotApply, hotPlan.Tier);
        Assert.Contains("回切策略", hotPlan.Reasons);
        Assert.False(hotPlan.NeedsEngineRestart);

        foreach (var mutate in new Action<ClusterConfig>[] { c => c.Heartbeat.Port++, c => c.Vip.Ip = "10.0.0.101", c => c.Name = "renamed", c => c.Peer.PeerAddress = "10.0.0.9" })
        {
            var changed = Clone(current); mutate(changed);
            var plan = ClusterEngine.PlanConfigReload(current, changed);
            Assert.Equal(ConfigReloadTier.EngineRestart, plan.Tier);
            Assert.True(plan.NeedsEngineRestart);
        }
        // ENG2-21：心跳间隔归入需重启引擎的字段——发送节拍由心跳通道的专属线程按启动时间隔运行，热应用只改判定侧会让判死来回抖
        var interval = Clone(current); interval.Heartbeat.IntervalMs = 10_000;
        var intervalPlan = ClusterEngine.PlanConfigReload(current, interval);
        Assert.Equal(ConfigReloadTier.EngineRestart, intervalPlan.Tier);
        Assert.Contains(intervalPlan.Reasons, r => r.Contains("心跳间隔"));
        // 判死阈值仍是热应用（只影响判定侧）
        var threshold = Clone(current); threshold.Heartbeat.DeadThreshold = 9;
        Assert.Equal(ConfigReloadTier.HotApply, ClusterEngine.PlanConfigReload(current, threshold).Tier);
        // 计划内切换排空预算：集群级字段，热应用
        var drain = Clone(current); drain.Switchover.DrainBudgetSec = 90;
        var drainPlan = ClusterEngine.PlanConfigReload(current, drain);
        Assert.Equal(ConfigReloadTier.HotApply, drainPlan.Tier);
        Assert.Contains(drainPlan.Reasons, r => r.Contains("排空预算"));
        var port = Clone(current); port.TransferPort = 5392;
        var portPlan = ClusterEngine.PlanConfigReload(current, port);
        Assert.Equal(ConfigReloadTier.ServiceRestart, portPlan.Tier);
        Assert.True(portPlan.NeedsEngineRestart);
    }

    private static ClusterConfig Clone(ClusterConfig cfg) =>
        System.Text.Json.JsonSerializer.Deserialize<ClusterConfig>(System.Text.Json.JsonSerializer.Serialize(cfg))!;

    private static int FreeTcpPort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        try { return ((System.Net.IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }
}
