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
}
