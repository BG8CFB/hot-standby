using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 指标卡（规格 1/2 §3.2：白底、1px 边框、圆角 8、高 88，四等分之一）。
/// 三行：标题（12px 次要色 + 16px 图标）/ 指标值（20px 半粗）/ 副文（12px 次要色）。
/// 副文排在指标值后面自动折行——宽度不够时落到第二行（§3.3 断点规则），不需要两套布局。
/// Compact=true 压成单行（高度 ≤700 时只留数值）。
/// 用法：&lt;ctl:MetricCard Title="心跳" Value="正常" Sub="丢包 0.0%" Icon="{StaticResource GeoHeartbeat}" /&gt;。
/// </summary>
public sealed class MetricCard : Border
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(MetricCard), new FrameworkPropertyMetadata("", OnChanged));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(MetricCard), new FrameworkPropertyMetadata("", OnChanged));

    public static readonly DependencyProperty SubProperty = DependencyProperty.Register(
        nameof(Sub), typeof(string), typeof(MetricCard), new FrameworkPropertyMetadata("", OnChanged));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(MetricCard), new FrameworkPropertyMetadata(null, OnChanged));

    /// <summary>数值色调：Danger / Warning 时数值与图标换成对应语义色，其余用正文色。</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StatusTone), typeof(MetricCard), new FrameworkPropertyMetadata(StatusTone.Primary, OnChanged));

    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(
        nameof(Compact), typeof(bool), typeof(MetricCard),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure, OnChanged));

    private readonly Icon _icon = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = new() { FontSize = Tokens.FontCaption, VerticalAlignment = VerticalAlignment.Center };
    // 数值与副文各是一个 TextBlock，放在自动换行的面板里：宽度不够时副文落到第二行（§3.3 断点规则）
    private readonly TextBlock _value = new() { FontSize = Tokens.FontMetricValue, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _sub = new() { FontSize = Tokens.FontCaption, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 2) };
    private readonly WrapPanel _valueLine = new();
    private readonly StackPanel _header = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _body = new();

    public MetricCard()
    {
        Background = StaticBrushes.Card;
        BorderBrush = StaticBrushes.Line;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(16, 12, 16, 12);
        SnapsToDevicePixels = true;

        _header.Children.Add(_icon);
        _header.Children.Add(_title);
        _valueLine.Children.Add(_value);
        _valueLine.Children.Add(_sub);
        _body.Children.Add(_header);
        _body.Children.Add(_valueLine);
        Child = _body;
        Apply();
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string Sub { get => (string)GetValue(SubProperty); set => SetValue(SubProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    /// <summary>单行形态：只留标题与数值（高度 ≤700 的断点规则）。</summary>
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((MetricCard)d).Apply();

    private void Apply()
    {
        _title.Text = Title;
        _value.Text = Value;
        _sub.Text = Sub ?? "";
        _sub.Visibility = string.IsNullOrEmpty(Sub) || Compact ? Visibility.Collapsed : Visibility.Visible;
        _icon.Data = Icon;

        var ink = Tone switch
        {
            StatusTone.Danger => StaticBrushes.DangerText,
            StatusTone.Warning => StaticBrushes.WarningText,
            _ => StaticBrushes.Text,
        };
        _value.Foreground = ink;
        _icon.Stroke = Tone switch
        {
            StatusTone.Danger => StaticBrushes.Danger,
            StatusTone.Warning => StaticBrushes.Warn,
            _ => StaticBrushes.TextSecondary,
        };
        _sub.Foreground = StaticBrushes.TextSecondary;

        _header.Margin = new Thickness(0, 0, 0, Compact ? 0 : 2);
        _title.Margin = new Thickness(Icon is null ? 0 : 6, 0, Compact ? 12 : 8, 0);
        _body.Orientation = Compact ? Orientation.Horizontal : Orientation.Vertical;
        _header.VerticalAlignment = Compact ? VerticalAlignment.Center : VerticalAlignment.Top;
        _valueLine.VerticalAlignment = VerticalAlignment.Center;
        MinHeight = Compact ? 52 : 88;
    }
}
