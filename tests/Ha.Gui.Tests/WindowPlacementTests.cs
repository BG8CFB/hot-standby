using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>主窗口尺寸与位置规则（规格 1/2 §3.3）。</summary>
public class WindowPlacementTests
{
    private static WindowPlacement.WindowRect Work(double w, double h) => new(0, 0, w, h);
    private static WindowPlacement.WindowRect Virt(double w, double h) => new(0, 0, w, h);

    [Theory]
    [InlineData(1920, 1040, 1440, 784)]   // 1920×1080 扣任务栏：75% = 1440×780 → 取整到 8 的倍数 = 1440×784
    [InlineData(1366, 728, 1024, 640)]    // 75% = 1024×546：宽度取整后 1024，高度不足最小尺寸、工作区放得下 → 抬到 640
    [InlineData(2560, 1400, 1600, 960)]   // 上限 1600×960
    public void 首次启动取工作区的四分之三_取整到八的倍数_不超过上限(double w, double h, double expectW, double expectH)
    {
        var rect = WindowPlacement.FirstLaunch(Work(w, h));
        Assert.Equal(expectW, rect.Width);
        Assert.Equal(expectH, rect.Height);
        Assert.Equal(0, rect.Width % 8);
        Assert.Equal(0, rect.Height % 8);
        Assert.Equal((w - rect.Width) / 2, rect.Left);   // 居中
        Assert.Equal((h - rect.Height) / 2, rect.Top);
    }

    [Fact]
    public void 工作区比最小尺寸还小时最小尺寸随之下调()
    {
        var rect = WindowPlacement.FirstLaunch(Work(1000, 600));
        Assert.Equal(1000, rect.Width);
        Assert.Equal(600, rect.Height);
        Assert.Equal((1000.0, 600.0), WindowPlacement.EffectiveMinimum(Work(1000, 600)));
        Assert.Equal((WindowPlacement.MinWidth, WindowPlacement.MinHeight), WindowPlacement.EffectiveMinimum(Work(1920, 1040)));
    }

    [Fact]
    public void 小屏上首次启动不小于最小尺寸且不超出工作区()
    {
        // 1024×768 的屏幕：75% 只有 768×546，比最小尺寸还小——取最小尺寸但不超出工作区
        var rect = WindowPlacement.FirstLaunch(Work(1024, 728));
        Assert.Equal(1024, rect.Width);
        Assert.Equal(640, rect.Height);
        Assert.True(rect.Top + rect.Height <= 728);
    }

    [Fact]
    public void 恢复上次的尺寸与位置且不超过当前工作区()
    {
        // 位置够得着、尺寸放得下：尺寸原样恢复；右 / 下沿不出工作区（本例窗口几乎与屏幕同宽，被推回界内）
        var kept = WindowPlacement.Restore(new WindowPlacement.WindowRect(200, 150, 1280, 700), Work(1366, 728), Virt(1366, 768));
        Assert.Equal(new WindowPlacement.WindowRect(86, 28, 1280, 700), kept);
        var roomy = WindowPlacement.Restore(new WindowPlacement.WindowRect(200, 150, 1100, 660), Work(1366, 728), Virt(1366, 768));
        Assert.Equal(new WindowPlacement.WindowRect(200, 68, 1100, 660), roomy);   // 四周都留有余量时位置原样保留
        // 尺寸超出工作区：压缩到工作区，右 / 下沿不出界
        var rect = WindowPlacement.Restore(new WindowPlacement.WindowRect(200, 150, 1400, 900), Work(1366, 728), Virt(1366, 768));
        Assert.Equal(1366, rect.Width);
        Assert.Equal(728, rect.Height);
        Assert.True(rect.Left + rect.Width <= 1366);
        Assert.True(rect.Top + rect.Height <= 728);
    }

    [Fact]
    public void 上次的位置落在现有显示器之外时回到居中的首次启动尺寸()
    {
        // 换了显示器 / 改了分辨率：保存的坐标够不着，窗口回到当前工作区中间
        var rect = WindowPlacement.Restore(new WindowPlacement.WindowRect(5000, -800, 1280, 760), Work(1366, 728), Virt(1366, 768));
        var first = WindowPlacement.FirstLaunch(Work(1366, 728));
        Assert.Equal(first, rect);
    }

    [Fact]
    public void 保存的尺寸比当前工作区大时压缩到工作区()
    {
        var rect = WindowPlacement.Restore(new WindowPlacement.WindowRect(3000, 900, 2000, 1200), Work(1920, 1040), Virt(3840, 2080));
        Assert.Equal(1920, rect.Width);
        Assert.Equal(1040, rect.Height);
    }

    [Fact]
    public void 没有有效记录时按首次启动处理()
    {
        Assert.Equal(WindowPlacement.FirstLaunch(Work(1366, 728)), WindowPlacement.Restore(null, Work(1366, 728), Virt(1366, 728)));
        Assert.Equal(WindowPlacement.FirstLaunch(Work(1366, 728)), WindowPlacement.Restore(new WindowPlacement.WindowRect(10, 10, 0, 0), Work(1366, 728), Virt(1366, 728)));
    }

    [Fact]
    public void 偏好里的窗口记录残缺时视为没有记录()
    {
        var settings = new GuiSettings { WindowLeft = 10, WindowTop = 20, WindowWidth = 1280 };
        Assert.Null(settings.SavedWindow());
        settings.WindowHeight = 700;
        var rect = settings.SavedWindow();
        Assert.NotNull(rect);
        Assert.Equal((10.0, 20.0, 1280.0, 700.0), (rect!.Left, rect.Top, rect.Width, rect.Height));
        settings.WindowWidth = double.NaN;
        Assert.Null(settings.SavedWindow());
    }

    [Fact]
    public void 对话框与向导的最小尺寸压进工作区_低逻辑分辨率下底部按钮可达()   // R3G-09
    {
        // 1366×768@150% 的逻辑工作区约 911×480：向导 MinHeight=560 会压过 FitToWorkArea 的 MaxHeight
        //（WPF 里 Min 优先），底部按钮被挤出屏幕。Fit 之后 Min ≤ Max，窗口缩得进工作区、按钮行留在窗内
        var (minW, minH, maxW, maxH) = DialogSizing.Fit(800, 560, 911, 480);
        Assert.Equal(895, maxW);
        Assert.Equal(440, maxH);
        Assert.Equal(800, minW);
        Assert.Equal(440, minH);

        // 宽敞的工作区：XAML 里声明的最小值原样保留
        var (keepW, keepH, _, _) = DialogSizing.Fit(800, 560, 1856, 1040);
        Assert.Equal((800, 560), (keepW, keepH));

        // 极端小的工作区：保底 480×360，同样不出现 Min > Max
        var (tinyW, tinyH, tinyMaxW, tinyMaxH) = DialogSizing.Fit(800, 560, 500, 300);
        Assert.True(tinyW <= tinyMaxW && tinyH <= tinyMaxH);
    }
}
