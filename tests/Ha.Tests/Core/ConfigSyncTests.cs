using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>配置跨节点同步（P1#8）纯逻辑测试：接纳/拒收策略、视角互换落盘、修订号推进。
/// 只测 ConfigSyncService 的决策与落盘（HOTHA_CONFIG_DIR 临时目录隔离），
/// HTTP 传输层由双机 e2e 覆盖。挂 EnvSensitive（读写全局环境变量，须互斥）。</summary>
[Collection("EnvSensitive")]
public class ConfigSyncTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-cfgsync-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;
    private int _reloadCalls;
    private readonly ConfigSyncService _svc;
    private readonly RingEventLog _log = new(200);

    public ConfigSyncTests()
    {
        _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        _svc = new ConfigSyncService(_log, () => { _reloadCalls++; return Task.CompletedTask; });
    }

    private static ClusterConfig NodeA(int rev, params string[] jobNames) => new()
    {
        Name = "c", ConfigRevision = rev,
        Self = new NodeInfo { Name = "HA-A", LocalAddress = "127.0.0.1", PeerAddress = "10.0.0.2" },
        Peer = new NodeInfo { Name = "HA-B", LocalAddress = "10.0.0.2", PeerAddress = "10.0.0.1" },
        Vip = new VipConfig { Ip = "10.0.0.100", PrefixLength = 24 },
        PreferPrimary = true,
        SyncJobs = jobNames.Select(n => new SyncJobDefinition { Id = "j-" + n, Kind = SyncKind.Files, Name = n }).ToList(),
    };

    /// <summary>本机（HA-B 视角）的既有配置。</summary>
    private static ClusterConfig NodeB(int rev, params string[] jobNames) => new()
    {
        Name = "c", ConfigRevision = rev,
        Self = new NodeInfo { Name = "HA-B", LocalAddress = "127.0.0.2", PeerAddress = "10.0.0.1" },
        Peer = new NodeInfo { Name = "HA-A", LocalAddress = "10.0.0.1", PeerAddress = "10.0.0.2" },
        Vip = new VipConfig { Ip = "10.0.0.100", PrefixLength = 24 },
        PreferPrimary = false,
        SyncJobs = jobNames.Select(n => new SyncJobDefinition { Id = "j-" + n, Kind = SyncKind.Files, Name = n }).ToList(),
    };

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
        _svc.Dispose();
    }

    [Fact]
    public async Task 高修订号_接纳并视角互换落盘()
    {
        ConfigStore.Save(NodeB(2, "old-job"));
        var r = await _svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 3, Sender = "HA-A", Config = NodeA(3, "db-job") }, "10.0.0.1");
        Assert.True(r.Accepted);
        Assert.Equal(3, r.LocalRevision);
        Assert.True(r.Reloaded);
        Assert.Equal(1, _reloadCalls);                       // 采纳即热加载
        var disk = ConfigStore.TryLoad()!;
        Assert.Equal(3, disk.ConfigRevision);                // 采纳不递增
        Assert.Equal("db-job", Assert.Single(disk.SyncJobs).Name);
        Assert.Equal("HA-B", disk.Self.Name);                // 视角互换：落盘的是本机视角
        Assert.Equal("HA-A", disk.Peer.Name);
        Assert.Null(disk.PairingToken);                      // Token 永不随配置扩散
    }

    [Fact]
    public async Task 旧修订号_拒收防回滚()
    {
        ConfigStore.Save(NodeB(5));
        var r = await _svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 3, Sender = "HA-A", Config = NodeA(3, "evil") }, null);
        Assert.False(r.Accepted);
        Assert.Equal(5, r.LocalRevision);
        Assert.Equal(0, _reloadCalls);
        Assert.Empty(ConfigStore.TryLoad()!.SyncJobs);       // 落盘未被篡改
    }

    [Fact]
    public async Task 自回声_忽略()
    {
        ConfigStore.Save(NodeB(2));
        var r = await _svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 9, Sender = "ha-b", Config = NodeA(9) }, null);
        Assert.False(r.Accepted);
        Assert.Equal(0, _reloadCalls);
    }

    [Fact]
    public async Task 同号并发_节点名字典序决胜_双方收敛同一胜者()
    {
        // 本机 HA-B，对端 HA-A 同号推送：HA-A 字典序小 → 本机（败方）应采纳
        ConfigStore.Save(NodeB(7, "b-edit"));
        var adopt = await _svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 7, Sender = "HA-A", Config = NodeA(7, "a-edit") }, null);
        Assert.True(adopt.Accepted);
        Assert.Equal("a-edit", ConfigStore.TryLoad()!.SyncJobs.Single().Name);

        // 反向视角：本机若叫 HA-A，对端 HA-B 同号推送 → 本机（胜方）拒收，保住自己的编辑
        ConfigStore.Save(NodeA(7, "a-edit"));
        var reject = await _svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 7, Sender = "HA-B", Config = NodeB(7, "b-edit") }, null);
        Assert.False(reject.Accepted);
        Assert.Equal("a-edit", ConfigStore.TryLoad()!.SyncJobs.Single().Name);
    }

    [Fact]
    public async Task ENG210_应用失败不应答成功_不推进已确认修订号_同号重推时重新应用()
    {
        // 执行器忙 / 应用被拒：磁盘上已是新配置，运行中的引擎还是旧的——此前照旧应答「已采纳并生效」
        var applyCalls = 0;
        var failNext = true;
        var svc = new ConfigSyncService(_log, () => { _reloadCalls++; return Task.CompletedTask; },
            applyConfig: _ =>
            {
                applyCalls++;
                var r = new ConfigSaveResultDto();
                if (failNext) r.Errors.Add(new FieldErrorDto("", "已有角色变更进行中（升主中），本次操作未执行"));
                return Task.FromResult<ConfigSaveResultDto?>(r);
            });
        try
        {
            ConfigStore.Save(NodeB(2, "old-job"));
            var first = await svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 3, Sender = "HA-A", Config = NodeA(3, "db-job") }, null);
            Assert.False(first.Accepted);
            Assert.False(first.Reloaded);
            Assert.Contains("未能应用", first.Reason);
            Assert.Equal(3, ConfigStore.TryLoad()!.ConfigRevision); // 落盘了
            Assert.Contains(_log.Snapshot(), e => e.Message.Contains("未生效"));
            Assert.DoesNotContain(_log.Snapshot(), e => e.Message.Contains("并生效；任务清单已与对端一致"));

            // 推送方重推同一个修订号（它没收到确认）：本机识别出「同号且内容相同」是重推而非并发撞号，重新应用
            failNext = false;
            var again = await svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 3, Sender = "HA-A", Config = NodeA(3, "db-job") }, null);
            Assert.True(again.Accepted);
            Assert.True(again.Reloaded);
            Assert.Equal(2, applyCalls);
            Assert.Contains(_log.Snapshot(), e => e.Message.Contains("并生效；任务清单已与对端一致"));
            // 同号但内容不同仍是并发撞号：按名字序决胜（HA-A 胜）
            var clash = await svc.HandleIncomingAsync(new ConfigSyncPayload { Revision = 3, Sender = "HA-A", Config = NodeA(3, "a-edit") }, null);
            Assert.True(clash.Accepted);
            Assert.Equal("a-edit", ConfigStore.TryLoad()!.SyncJobs.Single().Name);
        }
        finally { svc.Dispose(); }
    }

    [Fact]
    public void ENG210_对端已落盘未生效的拒收_推送方据此继续重推()
    {
        Assert.True(ConfigSyncService.IsAppliedLater("对端配置已落盘但未能应用（引擎稍后重试或由推送方重推）：…"));
        Assert.False(ConfigSyncService.IsAppliedLater("并发冲突按节点名决胜：对端为败方"));
        Assert.False(ConfigSyncService.IsAppliedLater(null));
        Assert.True(ConfigSyncService.SameClusterConfig(NodeB(3, "x"), NodeB(3, "x")));
        Assert.False(ConfigSyncService.SameClusterConfig(NodeB(3, "x"), NodeB(3, "y")));
    }

    [Fact]
    public void 修订号推进_以本机落盘为权威_单调递增()
    {
        Assert.Equal(1, ConfigSyncService.NextRevision(null, 0));                    // 首次保存
        Assert.Equal(1, ConfigSyncService.NextRevision(null, 99));                   // 来值再大也不信
        Assert.Equal(5, ConfigSyncService.NextRevision(new ClusterConfig { ConfigRevision = 4 }, 1));
        Assert.Equal(5, ConfigSyncService.NextRevision(new ClusterConfig { ConfigRevision = 4 }, 5)); // 恒等于本地+1
    }

    [Fact]
    public void 存量配置基线化为修订号1_全新配置保持0()
    {
        var legacy = new ClusterConfig
        {
            Self = new NodeInfo { Name = "x", PeerAddress = "10.0.0.2" },
        };
        Assert.Equal(1, ConfigMigrator.Migrate(legacy).ConfigRevision);

        var withJobs = new ClusterConfig { SyncJobs = new List<SyncJobDefinition> { new() { Name = "j" } } };
        Assert.Equal(1, ConfigMigrator.Migrate(withJobs).ConfigRevision);

        var fresh = new ClusterConfig(); // 向导未完成形态
        Assert.Equal(0, ConfigMigrator.Migrate(fresh).ConfigRevision);
    }
}
