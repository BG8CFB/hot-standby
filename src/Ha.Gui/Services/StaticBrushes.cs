using System.Windows.Media;

namespace Ha.Gui.Services;

/// <summary>
/// 设计令牌的唯一事实源（重设计规格 2/2 第 8 节：语义色、中性色、字号、间距、控件尺寸）。
/// Themes/Styles.xaml 经 x:Static 引用这里的颜色，代码侧经 StaticBrushes 取冻结画刷——
/// XAML 与代码不会各写一份色值而漂移。改主题色只改这里，两处同时生效。
/// </summary>
public static class Tokens
{
    // ---- 语义色（8.1）：每个语义色同时有图标或文字，颜色只是辅助 ----
    /// <summary>主色：主按钮、链接、当前导航、选中行、进行中徽标。</summary>
    public static readonly Color Primary = C(0x0A, 0x6C, 0xFF);
    public static readonly Color PrimaryHover = C(0x08, 0x54, 0xC8);
    public static readonly Color PrimaryLight = C(0xE8, 0xF1, 0xFF);

    /// <summary>正常：保护中、已同步、通过。绿色只表示「正常 / 通过 / 已同步」。</summary>
    public static readonly Color Success = C(0x1E, 0x9E, 0x5A);
    public static readonly Color SuccessLight = C(0xE7, 0xF8, 0xF1);
    public static readonly Color SuccessText = C(0x0F, 0x7A, 0x41);

    /// <summary>注意：需要注意、延迟告警、降级、等待对端加入。橙色只表示「需要注意」。</summary>
    public static readonly Color Warning = C(0xF5, 0x9E, 0x0B);
    public static readonly Color WarningLight = C(0xFE, 0xF5, 0xE7);
    public static readonly Color WarningText = C(0x8A, 0x5A, 0x00);
    /// <summary>橙色底上的文字色（13px 粗体用白色对比度不足 4.5:1）。</summary>
    public static readonly Color OnWarning = C(0x4A, 0x2E, 0x00);

    /// <summary>错误：未保护、同步中断、失联、危险确认、校验错误。红色只表示「错误 / 危险」。</summary>
    public static readonly Color Danger = C(0xDC, 0x26, 0x26);
    public static readonly Color DangerLight = C(0xFD, 0xEC, 0xEC);
    public static readonly Color DangerText = C(0xB4, 0x23, 0x18);

    /// <summary>维护模式（中性深色）。</summary>
    public static readonly Color Maintenance = C(0x47, 0x55, 0x69);
    public static readonly Color MaintenanceLight = C(0xEE, 0xF2, 0xF7);
    public static readonly Color MaintenanceText = C(0x33, 0x41, 0x55);

    /// <summary>未知：读不到状态、已暂停、等待对端、禁用。</summary>
    public static readonly Color Muted = C(0x9C, 0xA3, 0xAF);
    public static readonly Color MutedLight = C(0xF3, 0xF4, 0xF6);
    /// <summary>「未配置」徽标底色。</summary>
    public static readonly Color Unconfigured = C(0x6B, 0x72, 0x80);

    // ---- 中性色（8.2） ----
    public static readonly Color TextPrimary = C(0x1F, 0x29, 0x37);
    public static readonly Color TextSecondary = C(0x5F, 0x6B, 0x7A);
    public static readonly Color TextDisabled = C(0x9C, 0xA3, 0xAF);
    public static readonly Color Border = C(0xE5, 0xE7, 0xEB);
    public static readonly Color BorderStrong = C(0xD1, 0xD9, 0xE2);
    public static readonly Color WindowBackground = C(0xF5, 0xF7, 0xFA);
    public static readonly Color Card = C(0xFF, 0xFF, 0xFF);
    public static readonly Color RowHover = C(0xF0, 0xF4, 0xFA);
    public static readonly Color RowSelected = C(0xE8, 0xF1, 0xFF);
    public static readonly Color Track = C(0xE6, 0xEC, 0xF2);
    public static readonly Color OverlayScrim = C(0x1F, 0x29, 0x37);

    // ---- 曲线色：不借用语义色 ----
    public static readonly Color ChartCpu = C(0x0A, 0x6C, 0xFF);
    public static readonly Color ChartMemory = C(0x7C, 0x3A, 0xED);
    public static readonly Color ChartDisk = C(0x0A, 0x9E, 0xA5);
    public static readonly Color ChartNetwork = C(0xDB, 0x27, 0x77);
    public static readonly Color ChartDiskIo = C(0x65, 0xA3, 0x0D);

    // ---- 字号层级（8.3：5 档 + 2 特例，单位 DIP） ----
    /// <summary>向导与对话框的页面标题。</summary>
    public const double FontTitle = 24;
    /// <summary>主窗口各页标题、对话框分区标题、节点卡标题。</summary>
    public const double FontPageTitle = 16;
    /// <summary>主指令、按钮、状态徽标、一句话状态。</summary>
    public const double FontEmphasis = 14;
    /// <summary>输入框、表格、列表、普通说明。</summary>
    public const double FontBody = 13;
    /// <summary>标签、字段说明、状态栏、次要提示（最小字号）。</summary>
    public const double FontCaption = 12;
    /// <summary>特例：指标数值。</summary>
    public const double FontMetricValue = 20;
    /// <summary>特例：配对码。</summary>
    public const double FontPairCode = 32;

    // ---- 间距（8.4：4 / 8 网格） ----
    public const double Sp4 = 4;
    public const double Sp8 = 8;
    public const double Sp12 = 12;
    public const double Sp16 = 16;
    public const double Sp24 = 24;
    public const double Sp32 = 32;

    // ---- 控件尺寸 ----
    /// <summary>按钮 / 输入框 / 下拉框高度。</summary>
    public const double ControlHeight = 32;
    /// <summary>徽标高度：表格与节点卡 22，命令栏 28。</summary>
    public const double BadgeHeight = 22;
    public const double BadgeHeightLarge = 28;
    /// <summary>列表行高 / 表格行高。</summary>
    public const double ListRowHeight = 28;
    public const double TableRowHeight = 36;
    /// <summary>命令栏 / 告警条 / 状态栏高度。</summary>
    public const double CommandBarHeight = 56;
    public const double AlertBarHeight = 48;
    public const double StatusBarHeight = 28;
    /// <summary>左侧导航：展开宽 / 图标栏宽 / 收成图标栏的窗口宽度断点。</summary>
    public const double NavWidth = 160;
    public const double NavRailWidth = 48;
    public const double NavRailBreakpoint = 1100;

    /// <summary>全局界面字体：Microsoft YaHei 自 Win7 起随系统提供；缺失时回退 Segoe UI（不使用 Win8 才有的 Microsoft YaHei UI）。</summary>
    public const string FontFamily = "Microsoft YaHei, Segoe UI";
    /// <summary>代码、ID、配对码用等宽字体。</summary>
    public const string MonoFamily = "Consolas";

    public static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    /// <summary>十六进制色值（诊断与测试断言用，如 "#0A6CFF"）。</summary>
    public static string Hex(Color c) => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
}

/// <summary>
/// 代码侧调色板：code-only 构建的视觉元素（状态徽标、指标卡、图标）从这里取冻结画刷
/// （线程安全 + 渲染性能），色值一律来自 Tokens，不在这里另写。
/// </summary>
public static class StaticBrushes
{
    public static readonly Brush Primary = Freeze(Tokens.Primary);
    public static readonly Brush PrimaryHover = Freeze(Tokens.PrimaryHover);
    public static readonly Brush PrimaryLight = Freeze(Tokens.PrimaryLight);

    public static readonly Brush Success = Freeze(Tokens.Success);
    public static readonly Brush SuccessLight = Freeze(Tokens.SuccessLight);
    public static readonly Brush SuccessText = Freeze(Tokens.SuccessText);

    public static readonly Brush Warn = Freeze(Tokens.Warning);
    public static readonly Brush WarnLight = Freeze(Tokens.WarningLight);
    public static readonly Brush WarningText = Freeze(Tokens.WarningText);
    public static readonly Brush OnWarning = Freeze(Tokens.OnWarning);

    public static readonly Brush Danger = Freeze(Tokens.Danger);
    public static readonly Brush DangerLight = Freeze(Tokens.DangerLight);
    public static readonly Brush DangerText = Freeze(Tokens.DangerText);

    public static readonly Brush Maintenance = Freeze(Tokens.Maintenance);
    public static readonly Brush MaintenanceLight = Freeze(Tokens.MaintenanceLight);
    public static readonly Brush MaintenanceText = Freeze(Tokens.MaintenanceText);

    public static readonly Brush Muted = Freeze(Tokens.Muted);
    public static readonly Brush MutedLight = Freeze(Tokens.MutedLight);
    public static readonly Brush Unconfigured = Freeze(Tokens.Unconfigured);

    public static readonly Brush Text = Freeze(Tokens.TextPrimary);
    public static readonly Brush TextSecondary = Freeze(Tokens.TextSecondary);
    public static readonly Brush TextDisabled = Freeze(Tokens.TextDisabled);
    public static readonly Brush Line = Freeze(Tokens.Border);
    public static readonly Brush LineStrong = Freeze(Tokens.BorderStrong);
    public static readonly Brush Bg = Freeze(Tokens.WindowBackground);
    public static readonly Brush Card = Freeze(Tokens.Card);
    public static readonly Brush RowHover = Freeze(Tokens.RowHover);
    public static readonly Brush RowSelected = Freeze(Tokens.RowSelected);
    public static readonly Brush Track = Freeze(Tokens.Track);

    /// <summary>未选中的类型卡片描边（任务编辑器 / 向导角色卡共用）。</summary>
    public static readonly Brush GrayBadgeBg = Freeze(Tokens.Border);

    public static readonly Brush ChartCpu = Freeze(Tokens.ChartCpu);
    public static readonly Brush ChartMemory = Freeze(Tokens.ChartMemory);
    public static readonly Brush ChartDisk = Freeze(Tokens.ChartDisk);
    public static readonly Brush ChartNetwork = Freeze(Tokens.ChartNetwork);
    public static readonly Brush ChartDiskIo = Freeze(Tokens.ChartDiskIo);

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
