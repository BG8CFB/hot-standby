using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>VIP 管理纯函数测试：前缀→掩码换算（绑定命令的核心参数）。</summary>
public class VipManagerTests
{
    [Theory]
    [InlineData(0, "0.0.0.0")]
    [InlineData(8, "255.0.0.0")]
    [InlineData(16, "255.255.0.0")]
    [InlineData(20, "255.255.240.0")]
    [InlineData(24, "255.255.255.0")]
    [InlineData(28, "255.255.255.240")]
    [InlineData(31, "255.255.255.254")]
    [InlineData(32, "255.255.255.255")]
    public void PrefixToMask_Canonical(int prefix, string expected)
    {
        Assert.Equal(expected, VipManager.PrefixToMask(prefix));
    }

    [Fact]
    public void PrefixToMask_ClampsOutOfRange()
    {
        Assert.Equal("0.0.0.0", VipManager.PrefixToMask(-5));
        Assert.Equal("255.255.255.255", VipManager.PrefixToMask(99));
    }

    [Fact]
    public void IsHeld_NotBound_ReturnsFalse()
    {
        // TEST-NET-3 保留段 IP，本机必然未绑定
        var mgr = new VipManager("203.0.113.200", 24, null, _ => { });
        Assert.False(mgr.IsHeld());
    }
}
