using Ha.Cli;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// WindowsServiceController 的存在性判定（2026-11-29 VM 实测缺陷的回归）：
/// Refresh/Status 对不存在的服务抛 InvalidOperationException，此时用注入的 sc.exe 退出码判定——
/// 1060=NotInstalled、0=仍按失败上报、其它退出码=「查不了」如实抛出，不得当成未安装。
/// 服务名用不存在的随机名：GetState 必然走到异常路径，sc 结果全由注入控制。
/// </summary>
public class ServiceControllerTests
{
    private const string Ghost = "hotha-test-no-such-service";

    [Fact]
    public void 服务不存在_sc返回1060_GetState报NotInstalled()
    {
        var ctl = new WindowsServiceController(Ghost, _ => (1060, ""));
        Assert.Equal(SvcState.NotInstalled, ctl.GetState());
        // 第二次不再碰 sc（已确认未安装）
        Assert.Equal(SvcState.NotInstalled, ctl.GetState());
    }

    [Fact]
    public void sc能查到但Refresh抛异常_按状态读取失败上抛()
    {
        var ctl = new WindowsServiceController(Ghost, _ => (0, "SERVICE_NAME: " + Ghost));
        var ex = Assert.Throws<InvalidOperationException>(() => ctl.GetState());
        Assert.Contains("读取服务", ex.Message);
    }

    [Fact]
    public void sc返回其它退出码_如实抛出不当作未安装()
    {
        var ctl = new WindowsServiceController(Ghost, _ => (5, "Access is denied."));
        var ex = Assert.Throws<InvalidOperationException>(() => ctl.GetState());
        Assert.Contains("无法判定服务是否安装", ex.Message);
    }

    [Fact]
    public void WaitFor对不存在的服务_不抛且返回false()
    {
        var ctl = new WindowsServiceController(Ghost, _ => (1060, ""));
        Assert.False(ctl.WaitFor(SvcState.Stopped, TimeSpan.FromSeconds(2)));
    }
}
