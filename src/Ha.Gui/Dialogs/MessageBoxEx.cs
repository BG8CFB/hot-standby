using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 旧档位，给尚未重整的对话框保持源码兼容。新界面用 MsgBoxTone 四档：
/// Query 按警告确认呈现，Sorry 并入错误档（规格 2/2 §5.10：图标只有信息 / 成功 / 警告 / 错误四种）。
/// </summary>
public enum MsgBoxKind
{
    /// <summary>一般提示。</summary>
    Info,
    /// <summary>操作失败且需要使用者知道原因与办法。</summary>
    Error,
    /// <summary>有后果但可继续。</summary>
    Warn,
    /// <summary>旧档：严重失败 / 不可逆操作被拒。现按错误档呈现。</summary>
    Sorry,
    /// <summary>是 / 否询问。现按警告确认呈现，初始焦点在「否」。</summary>
    Query,
}

/// <summary>消息框的四种档位。</summary>
public enum MsgBoxTone
{
    /// <summary>信息（蓝 i）：结果告知、需要知道的后果很小的提示。</summary>
    Info,
    /// <summary>成功（绿 ✓）。</summary>
    Success,
    /// <summary>警告（橙 !）：有后果但可继续、可撤销或影响有限。</summary>
    Warning,
    /// <summary>错误（红 ✕）：操作失败、输入有问题且需要模态提示。</summary>
    Error,
}

/// <summary>按钮样式。</summary>
public enum MsgBoxButtonStyle
{
    /// <summary>主色实心——每个窗口最多一个。</summary>
    Primary,
    /// <summary>白底描边。</summary>
    Secondary,
    /// <summary>红色实心——危险确认的肯定按钮。</summary>
    DangerSolid,
}

/// <summary>一个按钮。Affirm=true 表示点了它代表「继续 / 肯定」。</summary>
public sealed class MsgBoxButton
{
    public MsgBoxButton(string text, bool affirm, MsgBoxButtonStyle style)
    {
        Text = text;
        Affirm = affirm;
        Style = style;
    }

    public string Text { get; }
    public bool Affirm { get; }
    public MsgBoxButtonStyle Style { get; }

    /// <summary>按 Esc 等同于点它（取消 / 关闭）。</summary>
    public bool IsCancel { get; init; }
}

/// <summary>
/// 消息框内容（规格 2/2 §5.10、§7.1、§7.2）。主指令是一句 14px 粗体，补充说明写原因 / 后果 / 办法；
/// 窗口宽度随内容在 360–560 自适应，文字必须折行。按钮右下角单行，顺序「取消 | 肯定」；
/// 警告与危险确认的初始焦点在「取消」。确认文案只写使用者能理解的内容，异常原文放 Detail（「详细信息」折叠区）。
/// </summary>
public sealed class MsgBoxOptions
{
    public MsgBoxOptions(string title, string instruction)
    {
        Title = title;
        Instruction = instruction;
    }

    /// <summary>标题 = 触发它的菜单或按钮名，不带省略号。</summary>
    public string Title { get; }

    /// <summary>主指令：一句，14px 粗体。</summary>
    public string Instruction { get; }

    /// <summary>补充：原因 / 后果 / 办法，13px；可空。</summary>
    public string? Supplement { get; init; }

    /// <summary>「详细信息」折叠区：异常原文、路径等内部信息；可空（空则不显示折叠区）。</summary>
    public string? Detail { get; init; }

    public MsgBoxTone Tone { get; init; } = MsgBoxTone.Info;

    /// <summary>按钮（左 → 右）。null = 单个「知道了」。</summary>
    public IReadOnlyList<MsgBoxButton>? Buttons { get; init; }

    // ---- 常用组合 ----

    /// <summary>结果告知：单个「知道了」，Enter / Esc 关闭。</summary>
    public static MsgBoxOptions Notice(string title, string instruction, string? supplement = null, string? detail = null,
        MsgBoxTone tone = MsgBoxTone.Info, string okText = "知道了") => new(title, instruction)
    {
        Supplement = supplement,
        Detail = detail,
        Tone = tone,
        Buttons = new[] { new MsgBoxButton(okText, true, tone == MsgBoxTone.Error ? MsgBoxButtonStyle.Secondary : MsgBoxButtonStyle.Primary) { IsCancel = true } },
    };

    /// <summary>操作失败：单个「关闭」，可附加「重试」按钮（返回是否点了重试）。</summary>
    public static MsgBoxOptions Failure(string title, string instruction, string? supplement = null, string? detail = null, bool offerRetry = false)
    {
        IReadOnlyList<MsgBoxButton> buttons = offerRetry
            ? new[] { new MsgBoxButton("关闭", false, MsgBoxButtonStyle.Secondary) { IsCancel = true }, new MsgBoxButton("重试", true, MsgBoxButtonStyle.Primary) }
            : new[] { new MsgBoxButton("关闭", false, MsgBoxButtonStyle.Secondary) { IsCancel = true } };
        return new(title, instruction) { Supplement = supplement, Detail = detail, Tone = MsgBoxTone.Error, Buttons = buttons };
    }

    /// <summary>
    /// 警告确认：「取消 | {动词短语}」，初始焦点在取消。用于有后果但可继续 / 可撤销 / 影响有限的操作。
    /// </summary>
    public static MsgBoxOptions Warning(string title, string instruction, string? supplement, string affirmText) => new(title, instruction)
    {
        Supplement = supplement,
        Tone = MsgBoxTone.Warning,
        Buttons = new[]
        {
            new MsgBoxButton("取消", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
            new MsgBoxButton(affirmText, true, MsgBoxButtonStyle.Primary),
        },
    };
}

/// <summary>
/// 危险确认（规格 2/2 §7.2 的固定结构）：主指令 →「会发生什么」2–4 条 →「无法撤销 / 数据会丢失」红字
/// → 勾选「我已了解上述后果」→ 键入指定词语 → 「取消 | 仍要{动词}」（红色实心，两个门槛没满足时不可点，
/// 原因直接显示在按钮左侧）。确认词：强制接管「强制接管」、完全重新同步「重新同步」、以本机数据为准「覆盖」、
/// 清除配置「清除」、恢复配置「恢复」、被阻断后仍然切换「仍然切换」。
/// </summary>
public sealed class DangerConfirm
{
    public DangerConfirm(string title, string instruction, string confirmWord, string confirmButtonText)
    {
        Title = title;
        Instruction = instruction;
        ConfirmWord = confirmWord;
        ConfirmButtonText = confirmButtonText;
    }

    public string Title { get; }
    public string Instruction { get; }
    public IReadOnlyList<string> Consequences { get; init; } = Array.Empty<string>();
    /// <summary>红字加粗的一句：「无法撤销 / 数据会丢失」。</summary>
    public string Irreversible { get; init; } = "此操作无法撤销。";
    public string AcknowledgeText { get; init; } = "我已了解上述后果";
    public string ConfirmWord { get; }
    public string ConfirmButtonText { get; init; }
    /// <summary>补充在「会发生什么」之前的一句说明（如对端最后一次心跳的时间）。</summary>
    public string? Supplement { get; init; }
    public string? Detail { get; init; }
}

/// <summary>
/// 消息框。旧入口（Show / Ask / Confirm + MsgBoxKind）保持给未重整的对话框使用；
/// 新界面用 Show(owner, MsgBoxOptions) 与 ConfirmDanger(owner, DangerConfirm)。
/// 纯代码构建，不依赖应用资源字典：测试宿主与截图工具里同样可用。
/// </summary>
public static class MessageBoxEx
{
    /// <summary>单按钮提示。Error / Sorry 档按钮为「关闭」，其余为「知道了」。</summary>
    public static void Show(Window? owner, string message, string title, MsgBoxKind kind)
    {
        var (tone, lines) = Split(kind, message);
        Show(owner, MsgBoxOptions.Notice(title, lines.Instruction, lines.Supplement, null, tone,
            kind is MsgBoxKind.Error or MsgBoxKind.Sorry ? "关闭" : "知道了"));
    }

    /// <summary>「是 / 否」按钮，返回是否点了「是」；初始焦点在「否」（破坏性确认不把回车交给肯定一侧）。</summary>
    public static bool Ask(Window? owner, string message, string title, MsgBoxKind kind = MsgBoxKind.Query)
    {
        var (tone, lines) = Split(kind, message);
        return Show(owner, new MsgBoxOptions(title, lines.Instruction)
        {
            Supplement = lines.Supplement,
            Tone = tone,
            Buttons = new[]
            {
                new MsgBoxButton("否", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                new MsgBoxButton("是", true, MsgBoxButtonStyle.Primary),
            },
        });
    }

    /// <summary>「取消 / 确定」按钮，返回是否点了「确定」；初始焦点在「取消」。</summary>
    public static bool Confirm(Window? owner, string message, string title, MsgBoxKind kind = MsgBoxKind.Warn)
    {
        var (tone, lines) = Split(kind, message);
        return Show(owner, new MsgBoxOptions(title, lines.Instruction)
        {
            Supplement = lines.Supplement,
            Tone = tone,
            Buttons = new[]
            {
                new MsgBoxButton("取消", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                new MsgBoxButton("确定", true, MsgBoxButtonStyle.Primary),
            },
        });
    }

    /// <summary>测试钩子：不弹窗直接给出回答（测试里避免模态框阻塞）。</summary>
    internal static Func<MsgBoxOptions, bool?>? AutoAnswer;

    /// <summary>测试钩子：危险确认不弹窗直接给出回答。</summary>
    internal static Func<DangerConfirm, bool?>? AutoAnswerDanger;

    /// <summary>按内容弹消息框；返回 true = 用户点了肯定按钮。</summary>
    public static bool Show(Window? owner, MsgBoxOptions options)
    {
        if (AutoAnswer?.Invoke(options) is { } answered) return answered;
        var win = new MessageBoxExWindow(options);
        return Run(owner, win) == true;
    }

    /// <summary>信息告知。</summary>
    public static void Info(Window? owner, string title, string instruction, string? supplement = null, string? detail = null) =>
        Show(owner, MsgBoxOptions.Notice(title, instruction, supplement, detail, MsgBoxTone.Info));

    /// <summary>成功告知。</summary>
    public static void Success(Window? owner, string title, string instruction, string? supplement = null) =>
        Show(owner, MsgBoxOptions.Notice(title, instruction, supplement, null, MsgBoxTone.Success));

    /// <summary>操作失败告知（三段式：主指令 + 原因与办法；原文进「详细信息」）。</summary>
    public static void Error(Window? owner, string title, string instruction, string? supplement = null, string? detail = null) =>
        Show(owner, MsgBoxOptions.Failure(title, instruction, supplement, detail));

    /// <summary>警告确认，返回是否点了肯定按钮。</summary>
    public static bool ConfirmWarning(Window? owner, string title, string instruction, string? supplement, string affirmText) =>
        Show(owner, MsgBoxOptions.Warning(title, instruction, supplement, affirmText));

    /// <summary>危险确认（勾选 + 键入确认词），返回是否点了「仍要…」。</summary>
    public static bool ConfirmDanger(Window? owner, DangerConfirm danger)
    {
        if (AutoAnswerDanger?.Invoke(danger) is { } answered) return answered;
        var win = new MessageBoxExWindow(danger);
        return Run(owner, win) == true;
    }

    private static bool? Run(Window? owner, MessageBoxExWindow win)
    {
        try
        {
            // 属主必须是已经显示过的窗口；测试宿主 / 截图工具里可能没有，届时退回无属主的居中显示
            win.Owner = owner;
            win.ShowDialog();
        }
        catch (InvalidOperationException)
        {
            win.Owner = null;
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            win.ShowDialog();
        }
        return win.Result;
    }

    /// <summary>旧调用方的多行消息：第一段作主指令，其余作补充说明。</summary>
    private static (MsgBoxTone Tone, (string Instruction, string? Supplement) Lines) Split(MsgBoxKind kind, string message)
    {
        var tone = kind switch
        {
            MsgBoxKind.Error or MsgBoxKind.Sorry => MsgBoxTone.Error,
            MsgBoxKind.Warn or MsgBoxKind.Query => MsgBoxTone.Warning,
            _ => MsgBoxTone.Info,
        };
        var parts = message.Split(new[] { "\r\n\r\n", "\n\n" }, 2, StringSplitOptions.RemoveEmptyEntries);
        var instruction = parts[0].Replace("\r\n", " ").Replace('\n', ' ').Trim();
        string? supplement = parts.Length > 1 ? parts[1].Trim() : null;
        return (tone, (instruction, supplement));
    }
}

/// <summary>
/// 消息框窗口。由 MessageBoxEx 创建；测试与截图工具可直接构造后 Show() 检查布局、焦点与主色按钮数量。
/// </summary>
internal sealed class MessageBoxExWindow : Window
{
    internal bool? Result { get; private set; }

    /// <summary>打开时应获得焦点的按钮（警告 / 危险确认 = 取消）。</summary>
    internal Button? InitialFocus { get; private set; }

    /// <summary>肯定按钮（危险确认里受两个门槛控制）。</summary>
    internal Button? AffirmButton { get; private set; }

    /// <summary>主指令文字块。</summary>
    internal TextBlock? InstructionText { get; private set; }

    /// <summary>危险确认的两个门槛控件。</summary>
    internal CheckBox? AcknowledgeBox { get; private set; }
    internal TextBox? ConfirmWordBox { get; private set; }

    internal MsgBoxTone Tone { get; }

    private const double TextMaxWidth = 464;   // 560（窗口上限）− 48（内边距）− 32（图标）− 16（间距）

    internal MessageBoxExWindow(MsgBoxOptions options)
    {
        Tone = options.Tone;
        InitWindow(options.Title);
        var root = BuildRoot();
        BuildBody(root, options.Tone, options.Instruction, options.Supplement);

        var buttons = options.Buttons ?? new[] { new MsgBoxButton("知道了", true, MsgBoxButtonStyle.Primary) { IsCancel = true } };
        if (!string.IsNullOrWhiteSpace(options.Detail)) BuildDetail(root, options.Detail!);
        BuildButtonRow(root, buttons, null);
        Finish(buttons);
    }

    internal MessageBoxExWindow(DangerConfirm danger)
    {
        Tone = MsgBoxTone.Warning;
        InitWindow(danger.Title);
        var root = BuildRoot();
        BuildBody(root, MsgBoxTone.Warning, danger.Instruction, danger.Supplement);

        // 「会发生什么」2–4 条
        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var line in danger.Consequences)
        {
            list.Children.Add(new TextBlock
            {
                Text = "• " + line,
                FontSize = Services.Tokens.FontBody,
                Foreground = StaticBrushes.Text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = TextMaxWidth,
                Margin = new Thickness(0, 2, 0, 2),
            });
        }
        list.Children.Add(new TextBlock
        {
            Text = danger.Irreversible,
            FontSize = Services.Tokens.FontBody,
            FontWeight = FontWeights.SemiBold,
            Foreground = StaticBrushes.DangerText,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = TextMaxWidth,
            Margin = new Thickness(0, 6, 0, 0),
        });
        Grid.SetColumnSpan(list, 2);
        Grid.SetColumn(list, 0);
        root.Children.Add(list);
        Grid.SetRow(list, 1);

        // 两个门槛：勾选 + 键入确认词
        var gates = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        gates.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        gates.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AcknowledgeBox = new CheckBox
        {
            Content = danger.AcknowledgeText,
            FontSize = Services.Tokens.FontBody,
            Foreground = StaticBrushes.Text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
        };
        gates.Children.Add(AcknowledgeBox);
        var wordPanel = new StackPanel { Orientation = Orientation.Horizontal };
        wordPanel.Children.Add(new TextBlock
        {
            Text = $"请输入“{danger.ConfirmWord}”以继续",
            FontSize = Services.Tokens.FontBody,
            Foreground = StaticBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        ConfirmWordBox = new TextBox
        {
            Width = 160,
            Height = Services.Tokens.ControlHeight,
            FontSize = Services.Tokens.FontBody,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
            MaxLength = 32,
        };
        wordPanel.Children.Add(ConfirmWordBox);
        Grid.SetColumn(wordPanel, 1);
        gates.Children.Add(wordPanel);
        Grid.SetColumnSpan(gates, 2);
        root.Children.Add(gates);
        Grid.SetRow(gates, 2);

        if (!string.IsNullOrWhiteSpace(danger.Detail)) BuildDetail(root, danger.Detail!);
        var buttons = new[]
        {
            new MsgBoxButton("取消", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
            new MsgBoxButton(danger.ConfirmButtonText, true, MsgBoxButtonStyle.DangerSolid),
        };
        var reason = BuildButtonRow(root, buttons, isDanger: true);
        // 门槛未满足：肯定按钮不可点，原因写在按钮左侧；满足后立即恢复
        void RefreshGate()
        {
            var wordOk = string.Equals(ConfirmWordBox!.Text.Trim(), danger.ConfirmWord, StringComparison.Ordinal);
            AffirmButton!.IsEnabled = AcknowledgeBox!.IsChecked == true && wordOk;
            reason.Text = AcknowledgeBox.IsChecked != true ? "请先勾选确认"
                : !wordOk ? $"请输入“{danger.ConfirmWord}”" : "";
        }
        AcknowledgeBox.Checked += (_, _) => RefreshGate();
        AcknowledgeBox.Unchecked += (_, _) => RefreshGate();
        ConfirmWordBox.TextChanged += (_, _) => RefreshGate();
        // 在确认词输入框里按回车 = 点肯定按钮（仅当两个门槛都已满足）
        ConfirmWordBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (AffirmButton is { IsEnabled: true } b) b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        Loaded += (_, _) => { RefreshGate(); InitialFocus?.Focus(); };
        RefreshGate();
        Finish(buttons);
    }

    private void InitWindow(string title)
    {
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        MinWidth = 360;
        MaxWidth = 560;
        ShowInTaskbar = false;
        Background = StaticBrushes.Card;
        FontFamily = new FontFamily(Services.Tokens.FontFamily);
        FontSize = Services.Tokens.FontBody;
        // Esc 等同取消 / 关闭
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Result = false;
            Close();
        };
    }

    private Grid BuildRoot()
    {
        var root = new Grid { Margin = new Thickness(24, 20, 24, 18) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = root;
        return root;
    }

    private void BuildBody(Grid root, MsgBoxTone tone, string instruction, string? supplement)
    {
        var icon = new StatusIcon
        {
            Tone = tone switch
            {
                MsgBoxTone.Success => StatusTone.Success,
                MsgBoxTone.Warning => StatusTone.Warning,
                MsgBoxTone.Error => StatusTone.Danger,
                _ => StatusTone.Primary,
            },
            Glyph = tone switch
            {
                MsgBoxTone.Success => StatusGlyph.Check,
                MsgBoxTone.Warning => StatusGlyph.Alert,
                MsgBoxTone.Error => StatusGlyph.Close,
                _ => StatusGlyph.Info,
            },
            Diameter = 32,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 16, 0),
        };
        root.Children.Add(icon);

        InstructionText = new TextBlock
        {
            Text = instruction,
            FontSize = Services.Tokens.FontEmphasis,
            FontWeight = FontWeights.Bold,
            Foreground = StaticBrushes.Text,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = TextMaxWidth,
        };
        var textPanel = new StackPanel();
        textPanel.Children.Add(InstructionText);
        if (!string.IsNullOrWhiteSpace(supplement))
        {
            textPanel.Children.Add(new TextBlock
            {
                Text = supplement,
                FontSize = Services.Tokens.FontBody,
                Foreground = StaticBrushes.TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = TextMaxWidth,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
        // 内容很多时窗口高度封顶，正文自身纵向滚动，不出现横向滚动条
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 360,
            Content = textPanel,
        };
        Grid.SetColumn(scroll, 1);
        root.Children.Add(scroll);
    }

    private void BuildDetail(Grid root, string detail)
    {
        var expander = new Expander
        {
            Header = "详细信息",
            FontSize = Services.Tokens.FontBody,
            Foreground = StaticBrushes.TextSecondary,
            Margin = new Thickness(0, 12, 0, 0),
            IsExpanded = false,
        };
        var box = new TextBox
        {
            Text = detail,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily(Services.Tokens.MonoFamily),
            FontSize = Services.Tokens.FontCaption,
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(8, 6, 8, 6),
        };
        expander.Content = box;
        Grid.SetColumnSpan(expander, 2);
        Grid.SetColumn(expander, 0);
        root.Children.Add(expander);
        Grid.SetRow(expander, 3);
    }

    /// <summary>右下角按钮行（左 → 右：取消 | 肯定）。返回「不可点原因」文字块（非危险确认时为空）。</summary>
    private TextBlock BuildButtonRow(Grid root, IReadOnlyList<MsgBoxButton> buttons, bool? isDanger)
    {
        var row = new Grid { Margin = new Thickness(0, 20, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var reason = new TextBlock
        {
            FontSize = Services.Tokens.FontBody,
            Foreground = StaticBrushes.DangerText,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0),
        };
        row.Children.Add(reason);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var spec in buttons)
        {
            var b = new Button
            {
                Content = spec.Text,
                MinWidth = 80,
                Height = Services.Tokens.ControlHeight,
                Padding = new Thickness(16, 0, 16, 0),
                FontSize = Services.Tokens.FontEmphasis,
                Cursor = Cursors.Hand,
                Margin = new Thickness(8, 0, 0, 0),
                SnapsToDevicePixels = true,
            };
            switch (spec.Style)
            {
                case MsgBoxButtonStyle.Primary:
                    b.Background = StaticBrushes.Primary;
                    b.Foreground = Brushes.White;
                    b.BorderBrush = StaticBrushes.Primary;
                    break;
                case MsgBoxButtonStyle.DangerSolid:
                    b.Background = StaticBrushes.Danger;
                    b.Foreground = Brushes.White;
                    b.BorderBrush = StaticBrushes.Danger;
                    break;
                default:
                    b.Background = StaticBrushes.Card;
                    b.Foreground = StaticBrushes.Text;
                    b.BorderBrush = StaticBrushes.LineStrong;
                    b.BorderThickness = new Thickness(1);
                    break;
            }
            // 圆角模板：按钮高度固定 32，圆角 6
            b.Template = RoundButtonTemplate;
            var affirm = spec.Affirm;
            b.Click += (_, _) =>
            {
                Result = affirm;
                Close();
            };
            if (spec.Affirm) AffirmButton = b;
            panel.Children.Add(b);
            if (spec.IsCancel) InitialFocus = b;
        }
        Grid.SetColumn(panel, 1);
        row.Children.Add(panel);
        Grid.SetColumnSpan(row, 2);
        root.Children.Add(row);
        Grid.SetRow(row, 4);
        return reason;
    }

    private void Finish(IReadOnlyList<MsgBoxButton> buttons)
    {
        // 初始焦点在安全一侧：有取消按钮就给取消，否则给唯一的按钮
        InitialFocus ??= AffirmButton;
        Loaded += (_, _) => InitialFocus?.Focus();
        // 单按钮提示：Enter = 该按钮（IsDefault）；有取消按钮时不设默认按钮，回车只作用于当前焦点
        if (buttons.Count == 1 && AffirmButton is { } only) only.IsDefault = true;
    }

    private static ControlTemplate? _roundTemplate;

    /// <summary>共用圆角按钮模板（背景 / 边框取按钮自身的属性，三种样式都套它）。</summary>
    private static ControlTemplate RoundButtonTemplate
    {
        get
        {
            if (_roundTemplate is not null) return _roundTemplate;
            var template = (ControlTemplate)XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
                  <Border x:Name="bd" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                          BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="6"
                          Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                      <Setter TargetName="bd" Property="Opacity" Value="0.9" />
                    </Trigger>
                    <Trigger Property="IsPressed" Value="True">
                      <Setter TargetName="bd" Property="Opacity" Value="0.78" />
                    </Trigger>
                    <Trigger Property="IsEnabled" Value="False">
                      <Setter TargetName="bd" Property="Opacity" Value="0.45" />
                    </Trigger>
                    <Trigger Property="IsKeyboardFocused" Value="True">
                      <Setter TargetName="bd" Property="BorderBrush" Value="#0A6CFF" />
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
                """);
            template.Seal();
            _roundTemplate = template;
            return template;
        }
    }
}
