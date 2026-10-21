using System.Windows.Media;

namespace Ha.Gui.Services;

/// <summary>
/// 代码侧调色板（与 Themes/Styles.xaml 的 Brush* 保持同一组值）：code-only 构建视觉元素
/// （向导步骤栏圆点、角色卡描边、预检结论着色等）取色用。全部 Freeze 后复用（线程安全 + 渲染性能）。
/// 注意与 XAML 侧改动保持同步——改主题色时两处一起改。
/// </summary>
public static class StaticBrushes
{
    public static readonly Brush Primary = Freeze("#0A6CFF");
    public static readonly Brush PrimaryLight = Freeze("#E8F1FF");
    public static readonly Brush Success = Freeze("#10B981");
    public static readonly Brush Warn = Freeze("#F59E0B");
    public static readonly Brush Danger = Freeze("#EF4444");
    public static readonly Brush Muted = Freeze("#6B7280");
    public static readonly Brush GrayBadgeBg = Freeze("#E5E7EB");

    private static Brush Freeze(string hex)
    {
        var b = (Brush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}
