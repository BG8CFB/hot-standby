using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 按钮三态底色（规格 2/2 §7.1 / §8.1）：样式给按钮挂上这四个附加属性，共用的一套按钮模板
/// （Styles.xaml 的 BtnBase）据此画悬停、按下、禁用三种外观。做成附加属性而不是子类，
/// 是为了让旧对话框里普通的 &lt;Button Style="BtnPrimary"&gt; 与新界面的按钮共用同一个模板。
/// </summary>
public static class ButtonLook
{
    public static readonly DependencyProperty HoverBackgroundProperty = DependencyProperty.RegisterAttached(
        "HoverBackground", typeof(Brush), typeof(ButtonLook));

    public static readonly DependencyProperty PressedBackgroundProperty = DependencyProperty.RegisterAttached(
        "PressedBackground", typeof(Brush), typeof(ButtonLook));

    public static readonly DependencyProperty DisabledBackgroundProperty = DependencyProperty.RegisterAttached(
        "DisabledBackground", typeof(Brush), typeof(ButtonLook));

    public static readonly DependencyProperty DisabledForegroundProperty = DependencyProperty.RegisterAttached(
        "DisabledForeground", typeof(Brush), typeof(ButtonLook));

    public static Brush? GetHoverBackground(DependencyObject o) => (Brush?)o.GetValue(HoverBackgroundProperty);
    public static void SetHoverBackground(DependencyObject o, Brush? v) => o.SetValue(HoverBackgroundProperty, v);

    public static Brush? GetPressedBackground(DependencyObject o) => (Brush?)o.GetValue(PressedBackgroundProperty);
    public static void SetPressedBackground(DependencyObject o, Brush? v) => o.SetValue(PressedBackgroundProperty, v);

    public static Brush? GetDisabledBackground(DependencyObject o) => (Brush?)o.GetValue(DisabledBackgroundProperty);
    public static void SetDisabledBackground(DependencyObject o, Brush? v) => o.SetValue(DisabledBackgroundProperty, v);

    public static Brush? GetDisabledForeground(DependencyObject o) => (Brush?)o.GetValue(DisabledForegroundProperty);
    public static void SetDisabledForeground(DependencyObject o, Brush? v) => o.SetValue(DisabledForegroundProperty, v);
}

/// <summary>
/// 带「不可用原因」提示的按钮。样式 BtnPrimary / BtnSecondary / BtnGhost / BtnDanger / BtnDangerSolid / BtnIcon
/// 都能套（它们的目标类型是 Button）。不可用的按钮不隐藏而是置灰，并在工具提示里写出原因（规格 2/2 §10）：
/// 置灰且设了 DisabledReason 时工具提示显示原因，否则显示 Hint。
/// </summary>
public class CommandButton : Button
{
    public static readonly DependencyProperty DisabledReasonProperty = DependencyProperty.Register(
        nameof(DisabledReason), typeof(string), typeof(CommandButton),
        new FrameworkPropertyMetadata("", OnTipChanged));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(CommandButton), new FrameworkPropertyMetadata("", OnTipChanged));

    public CommandButton()
    {
        ToolTipService.SetShowOnDisabled(this, true);
        IsEnabledChanged += (_, _) => UpdateTip();
    }

    /// <summary>当前为什么不可用（写给使用者看的一句话，如「当前为备节点且对端在线时可以接管」）。</summary>
    public string DisabledReason { get => (string)GetValue(DisabledReasonProperty); set => SetValue(DisabledReasonProperty, value); }

    /// <summary>可用时的工具提示（快捷键、补充说明）。</summary>
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }

    private static void OnTipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((CommandButton)d).UpdateTip();

    private void UpdateTip()
    {
        var text = !IsEnabled && !string.IsNullOrEmpty(DisabledReason) ? DisabledReason : Hint;
        if (string.IsNullOrEmpty(text))
        {
            ClearValue(ToolTipProperty);
            return;
        }
        var tip = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
        SetCurrentValue(ToolTipProperty, tip);
    }
}

/// <summary>
/// 下拉按钮：点击弹出 Menu（上下文菜单）于按钮正下方，菜单关闭后按钮弹起。
/// 用于命令栏「更多」与「切换 ▾」的箭头部分、任务页「添加任务 ▾」。菜单项由调用方填好
/// （Command 与其它入口共用同一个命令对象，走同一段代码、同一套确认）。
/// </summary>
public class DropDownButton : ToggleButton
{
    public static readonly DependencyProperty MenuProperty = DependencyProperty.Register(
        nameof(Menu), typeof(ContextMenu), typeof(DropDownButton));

    private ContextMenu? _attached;

    public DropDownButton()
    {
        ToolTipService.SetShowOnDisabled(this, true);
    }

    /// <summary>点击时弹出的菜单。</summary>
    public ContextMenu? Menu { get => (ContextMenu?)GetValue(MenuProperty); set => SetValue(MenuProperty, value); }

    protected override void OnClick()
    {
        base.OnClick();
        if (IsChecked == true) OpenMenu();
        else CloseMenu();
    }

    private void OpenMenu()
    {
        var menu = Menu;
        if (menu is null || menu.Items.Count == 0)
        {
            // 没有可弹的菜单：按钮不滞留在按下态
            SetCurrentValue(IsCheckedProperty, false);
            return;
        }
        if (!ReferenceEquals(_attached, menu))
        {
            if (_attached is not null) _attached.Closed -= OnMenuClosed;
            _attached = menu;
            menu.Closed += OnMenuClosed;
        }
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 2;
        menu.IsOpen = true;
    }

    private void CloseMenu()
    {
        if (_attached is { IsOpen: true }) _attached.IsOpen = false;
    }

    private void OnMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_attached, sender) && IsChecked == true) SetCurrentValue(IsCheckedProperty, false);
    }
}

/// <summary>
/// 长操作提示条：命令栏下方一整条，说明「正在做什么、大约多久、不要重复操作」，右侧不确定进度条。
/// 由 OperationRunner 在长操作（切换 / 接管 / 完全重新同步 / 以本机数据为准）开始与结束时驱动。
/// 这些操作有副作用、不能中途取消，所以不提供取消按钮，只写明请稍候（规格 2/2 §7.4）。
/// </summary>
public sealed class BusyBar : Border
{
    private readonly TextBlock _text = new()
    {
        FontSize = Services.Tokens.FontBody,
        Foreground = Services.StaticBrushes.Text,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public BusyBar()
    {
        Background = StaticBrushes.PrimaryLight;
        BorderBrush = StaticBrushes.Line;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(16, 8, 16, 8);
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new StatusIcon { Tone = StatusTone.Primary, Glyph = StatusGlyph.Spin, Diameter = 16, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);
        _text.Margin = new Thickness(8, 0, 16, 0);
        Grid.SetColumn(_text, 1);
        grid.Children.Add(_text);
        var bar = new ProgressBar
        {
            IsIndeterminate = true,
            Width = 120,
            Height = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = StaticBrushes.Primary,
        };
        Grid.SetColumn(bar, 2);
        grid.Children.Add(bar);
        Child = grid;
    }

    /// <summary>显示提示条并写明正在做什么、大约多久。</summary>
    public void Show(string text)
    {
        _text.Text = text;
        Visibility = Visibility.Visible;
    }

    public void Hide() => Visibility = Visibility.Collapsed;
}
