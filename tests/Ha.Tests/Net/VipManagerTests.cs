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

    /// <summary>免费 ARP 一个都没发出时（这里用 TEST-NET-3 地址：源地址不是本机接口地址，SendARP 直接返回 1168、不发任何报文）
    /// 不得记成功日志——旧实现把「瞬间返回 1168」当成「已广播无应答」，日志恒为「已广播 N 次免费 ARP」。</summary>
    [Fact]
    public void NET02_免费ARP发不出时_不得记成功日志()
    {
        var lines = new List<string>();
        var mgr = new VipManager("203.0.113.200", 24, null, lines.Add);

        mgr.BroadcastGratuitousArp(2);

        Assert.DoesNotContain(lines, l => l.Contains("已广播"));
        Assert.Contains(lines, l => l.Contains("未发出") && l.Contains("1168"));
    }

    /// <summary>IPv6 字面量作 VIP：明确提示当前版本仅支持 IPv4，而不是含糊的「找不到同网段网卡」。</summary>
    [Fact]
    public async Task NET18_IPv6地址作VIP_明确提示仅支持IPv4()
    {
        var mgr = new VipManager("fe80::1", 64, null, _ => { });
        var err = await mgr.BindAsync();
        Assert.NotNull(err);
        Assert.Contains("IPv6", err!);
        Assert.Contains("仅支持 IPv4", err!);
    }
}
