using Ha.Core.Models;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>磁盘空间双阈值检查（预警与紧急两级）。纯逻辑测试：阈值=0 禁用、
/// 极端阈值触发 Stop/Warn、desc 恒可读。真实空间百分比依赖宿主机盘况，用阈值极值保证确定性。</summary>
public class DiskSpaceGuardTests
{
    [Fact]
    public void 阈值禁用_恒Ok()
    {
        var lv = DiskSpaceGuard.Check(Path.GetTempPath(), 0, 0, out _);
        Assert.Equal(DiskSpaceGuard.Level.Ok, lv);
    }

    [Fact]
    public void 断开阈值1_必然Stop且描述可读()
    {
        // 任何真实磁盘已用百分比都 ≥1：stop=1 必触发 Stop
        var lv = DiskSpaceGuard.Check(Path.GetTempPath(), 50, 1, out var desc);
        Assert.Equal(DiskSpaceGuard.Level.Stop, lv);
        Assert.Contains("已用", desc);
        Assert.Contains("%", desc);
    }

    [Fact]
    public void 警告阈值1_至少Warn()
    {
        // warn=1 且 stop=100（已用不可能达 100）：至少 Warn（文件系统保留通常 <100%）
        var lv = DiskSpaceGuard.Check(Path.GetTempPath(), 1, 100, out var desc);
        Assert.True(lv == DiskSpaceGuard.Level.Warn || lv == DiskSpaceGuard.Level.Stop, $"实际 {lv}，{desc}");
        Assert.NotEqual("", desc);
    }

    [Fact]
    public void 不存在的路径_检查异常按Ok不阻断()
    {
        var lv = DiskSpaceGuard.Check(@"Z:\肯定不存在的卷\x", 90, 95, out _);
        Assert.Equal(DiskSpaceGuard.Level.Ok, lv); // 阈值保护不得成为新的故障源
    }

    /// <summary>键注释写明「0=禁用」：填 0 必须保持为关闭，不能被折回默认值 90 / 95 而照样告警；
    /// 越界值在保存前就被拒绝。</summary>
    [Fact]
    public void 任务设置里阈值填0_保持为关闭_越界值被校验拒绝()
    {
        // 源目录是必填项，且不允许是系统目录（产品的防误同步保护）——给一个普通的临时路径即可
        var src = Path.Combine(Path.GetTempPath(), "hotha-disk-" + Guid.NewGuid().ToString("N"));
        var cfg = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Settings = new()
            {
                [FileSyncSettings.KeySourceDir] = src,
                [FileSyncSettings.KeyDiskWarnPercent] = "0", [FileSyncSettings.KeyDiskStopPercent] = "0",
            },
        });
        Assert.Equal(0, cfg.DiskWarnPercent);
        Assert.Equal(0, cfg.DiskStopPercent);
        Assert.Equal(DiskSpaceGuard.Level.Ok, DiskSpaceGuard.Check(Path.GetTempPath(), cfg.DiskWarnPercent, cfg.DiskStopPercent, out _));

        var unset = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Settings = new() { [FileSyncSettings.KeySourceDir] = src },
        });
        Assert.Equal(90, unset.DiskWarnPercent);   // 留空取默认
        Assert.Equal(95, unset.DiskStopPercent);

        // 结构校验同样要求源目录在场；这里只看磁盘阈值那一项的结论
        Dictionary<string, string> With(string key, string value) => new() { [FileSyncSettings.KeySourceDir] = src, [key] = value };

        Assert.Null(FileSyncSettings.Validate(With(FileSyncSettings.KeyDiskWarnPercent, "0")));
        Assert.Contains("0~100", FileSyncSettings.Validate(With(FileSyncSettings.KeyDiskWarnPercent, "101")));
        Assert.Contains("0~100", FileSyncSettings.Validate(With(FileSyncSettings.KeyDiskStopPercent, "-1")));
        Assert.Contains("0~100", FileSyncSettings.Validate(With(FileSyncSettings.KeyDiskStopPercent, "95%")));
    }
}
