using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 空状态：图标 + 一句标题 + 一句说明，居中显示。列表 / 表格 / 面板没有内容时用，
/// 把「为什么是空的、下一步做什么」写出来，而不是留白（规格 1/2 §1 原则 1）。
/// 用法：&lt;ctl:EmptyState Icon="{StaticResource GeoPlug}" Title="HotHA 服务没有运行" Hint="启动服务后这里会显示同步任务" /&gt;。
/// </summary>
public sealed class EmptyState : Border
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(EmptyState), new FrameworkPropertyMetadata("", OnChanged));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(EmptyState), new FrameworkPropertyMetadata("", OnChanged));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(EmptyState), new FrameworkPropertyMetadata(null, OnChanged));

    private readonly Icon _icon = new() { Width = 32, Height = 32, Stroke = StaticBrushes.Muted, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _title = new()
    {
        FontSize = Tokens.FontEmphasis,
        FontWeight = FontWeights.SemiBold,
        Foreground = StaticBrushes.Text,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        MaxWidth = 480,
    };
    private readonly TextBlock _hint = new()
    {
        FontSize = Tokens.FontCaption,
        Foreground = StaticBrushes.TextSecondary,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        MaxWidth = 480,
    };
    private readonly StackPanel _panel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(24),
    };

    public EmptyState()
    {
        Background = Brushes.Transparent;
        _panel.Children.Add(_icon);
        _panel.Children.Add(_title);
        _panel.Children.Add(_hint);
        Child = _panel;
        Apply();
    }

    /// <summary>一句标题：发生了什么（如「HotHA 服务没有运行」）。</summary>
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>一句说明：为什么是空的 / 下一步做什么；空则不占位。</summary>
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }

    /// <summary>32px 线条图标；null 不画。</summary>
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((EmptyState)d).Apply();

    private void Apply()
    {
        _icon.Data = Icon;
        _icon.Visibility = Icon is null ? Visibility.Collapsed : Visibility.Visible;
        _title.Text = Title;
        _title.Visibility = string.IsNullOrEmpty(Title) ? Visibility.Collapsed : Visibility.Visible;
        _hint.Text = Hint;
        _hint.Visibility = string.IsNullOrEmpty(Hint) ? Visibility.Collapsed : Visibility.Visible;
        _title.Margin = new Thickness(0, Icon is null ? 0 : 12, 0, string.IsNullOrEmpty(Hint) ? 0 : 6);
    }
}
