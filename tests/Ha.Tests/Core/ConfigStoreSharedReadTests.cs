using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// TryLoadShared（无锁共享读取，GUI 一次性展示用）：与 TryLoad 读到同一份内容；
/// 并发保存期间读到的一直是某一刻的完整快照（原子替换保证旧句柄读旧内容、新句柄读新内容），
/// 绝不出现半截或 null——这是「不取写锁也能安全读」的成立条件。
/// 挂 EnvSensitive：读写 HOTHA_CONFIG_DIR。
/// </summary>
[Collection("EnvSensitive")]
public class ConfigStoreSharedReadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-cfgshared-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;

    public ConfigStoreSharedReadTests()
    {
        Directory.CreateDirectory(_dir);
        _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    private string CfgPath => Path.Combine(_dir, "cluster.json");

    [Fact]
    public void 与持锁读取结果一致_文件缺失返回null()
    {
        Assert.Null(ConfigStore.TryLoadShared()); // 没有配置：与 TryLoad 同一形态
        ConfigStore.Save(new ClusterConfig { Name = "shared-parity", Self = new NodeInfo { Name = "A" } }, CfgPath);
        var shared = ConfigStore.TryLoadShared(CfgPath);
        Assert.NotNull(shared);
        Assert.Equal(ConfigStore.TryLoad(CfgPath)!.Name, shared!.Name);
    }

    [Fact]
    public async Task 并发保存期间_始终读到完整快照_不阻塞写者()
    {
        ConfigStore.Save(new ClusterConfig { Name = "n-0", Self = new NodeInfo { Name = "A" } }, CfgPath);
        var badReads = new List<string>();

        var writer = Task.Run(() =>
        {
            for (var i = 1; i <= 60; i++)
                ConfigStore.Save(new ClusterConfig { Name = $"n-{i}", Self = new NodeInfo { Name = "A" } }, CfgPath);
            return true;
        });

        // 读者循环：不等锁、不挡写者；每次要么读到某个完整 n-K。循环以「写者任务完成（成功或故障）」为
        // 终止条件并设硬预算——写者中途抛错（如跨进程写锁偶发竞争）时读者不得空转挂死，真实原因由
        // await writer 透出
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!writer.IsCompleted && DateTime.UtcNow < deadline)
        {
            var cfg = ConfigStore.TryLoadShared(CfgPath);
            if (cfg is null || !cfg.Name.StartsWith("n-")) badReads.Add(cfg?.Name ?? "<null>");
        }

        Assert.True(writer.IsCompleted, "写者未在 60s 预算内完成——读者可能持共享句柄挡住了原子替换");
        await writer; // 故障在此抛出真实原因
        Assert.Empty(badReads);
        Assert.Equal("n-60", ConfigStore.TryLoadShared(CfgPath)!.Name);
        Assert.Equal("n-60", ConfigStore.TryLoad(CfgPath)!.Name);
    }
}
