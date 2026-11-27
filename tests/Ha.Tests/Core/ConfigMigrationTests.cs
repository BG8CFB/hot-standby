using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>配置版本迁移器测试：
/// v0→v1 的 PreventAutoFallback→Policy 归一、未来版本不降级、迁移幂等、TryLoad 全链路生效。</summary>
public class ConfigMigrationTests
{
    [Fact]
    public void v0无版本字段_归一为Manual策略()
    {
        var cfg = new ClusterConfig { Version = 0 }; // 无 Version 的最早形态（PreventAutoFallback 默认 true）
        var m = ConfigMigrator.Migrate(cfg);
        Assert.Equal(1, m.Version);
        Assert.Equal("Manual", m.Failback.Policy);
    }

    [Fact]
    public void v0关闭回切禁止_归一为Auto策略()
    {
        var cfg = new ClusterConfig { Version = 0, Vip = new VipConfig { PreventAutoFallback = false } };
        var m = ConfigMigrator.Migrate(cfg);
        Assert.Equal(1, m.Version);
        Assert.Equal("Auto", m.Failback.Policy);
    }

    [Fact]
    public void 未来版本_不降级不改动()
    {
        var cfg = new ClusterConfig { Version = 99 };
        var m = ConfigMigrator.Migrate(cfg);
        Assert.Equal(99, m.Version); // 只升不降：新版配置交由新版程序处理
    }

    [Fact]
    public void 迁移幂等_重复调用无副作用()
    {
        var cfg = new ClusterConfig { Version = 0, Vip = new VipConfig { PreventAutoFallback = false } };
        var once = ConfigMigrator.Migrate(cfg);
        var twice = ConfigMigrator.Migrate(once);
        Assert.Equal(once.Version, twice.Version);
        Assert.Equal(once.Failback.Policy, twice.Failback.Policy);
    }

    [Fact]
    public void TryLoad全链路_v0落盘文件读取即迁移()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-cfgmig-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cluster.json");
        // v0 形态：无 Version、无 Failback（PreventAutoFallback 默认 true → Manual）
        File.WriteAllText(path,
            """
            {
              "Name": "mig-test",
              "PreferPrimary": true,
              "Self": { "Name": "A", "PeerAddress": "10.0.0.2" },
              "Peer": { "Name": "B", "PeerAddress": "10.0.0.2" }
            }
            """);
        try
        {
            var cfg = ConfigStore.TryLoad(path);
            Assert.NotNull(cfg);
            Assert.Equal(1, cfg!.Version);
            Assert.Equal("Manual", cfg.Failback.Policy);
            Assert.Equal("mig-test", cfg.Name);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 尽力清理 */ }
        }
    }
}
