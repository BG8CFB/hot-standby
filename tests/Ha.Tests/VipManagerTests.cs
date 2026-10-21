using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>VIP 管理纯函数测试（绑定/解绑走 netsh 属 e2e 范畴）。</summary>
public class VipManagerTests
{
    [Fact]
    public void IsHeld_NotBound_ReturnsFalse()
    {
        // TEST-NET-3 保留段 IP，本机必然未绑定
        var mgr = new VipManager("203.0.113.200", 24, null, _ => { });
        Assert.False(mgr.IsHeld());
    }
}
