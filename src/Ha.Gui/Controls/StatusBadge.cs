using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 状态徽标：实心语义色底 + 状态图标 + 文字，圆角取高度的一半（全圆角）。
/// 两档高度：Large=true 为命令栏总状态（28），false 为表格 / 节点卡（22）。
/// 用法：&lt;ctl:StatusBadge Tone="Success" Glyph="Check" Text="已同步" /&gt;。
/// 文字必须与图标一起出现——调用方不得只给颜色。
/// </summary>
public sealed class StatusBadge : Border
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusBadge),
        new FrameworkPropertyMetadata("", OnVisualChanged));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StatusTone), typeof(StatusBadge),
        new FrameworkPropertyMetadata(StatusTone.Primary, OnVisualChanged));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(StatusGlyph), typeof(StatusBadge),
        new FrameworkPropertyMetadata(StatusGlyph.None, OnVisualChanged));

    public static readonly DependencyProperty LargeProperty = DependencyProperty.Register(
        nameof(Large), typeof(bool), typeof(StatusBadge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure, OnVisualChanged));

    private readonly StatusIcon _icon = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _text = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = Services.Tokens.FontBody,
        FontWeight = FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly StackPanel _panel = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    public StatusBadge()
    {
        IsHitTestVisible = false;
        _panel.Children.Add(_icon);
        _panel.Children.Add(_text);
        Child = _panel;
        Apply();
    }

    /// <summary>徽标文字（取自状态目录，界面各处同一状态同一说法）。</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    public StatusGlyph Glyph { get => (StatusGlyph)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    /// <summary>true = 命令栏总状态徽标（高 28）；false = 表格 / 节点卡徽标（高 22）。</summary>
    public bool Large { get => (bool)GetValue(LargeProperty); set => SetValue(LargeProperty, value); }

    /// <summary>当前高度。</summary>
    public double BadgeHeight => Large ? Services.Tokens.BadgeHeightLarge : Services.Tokens.BadgeHeight;

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((StatusBadge)d).Apply();

    private void Apply()
    {
        var hasText = !string.IsNullOrEmpty(Text);
        var iconDiameter = Large ? 16 : 14;
        Background = StatusIcon.ToneBrush(Tone);
        _icon.Tone = Tone;
        _icon.Glyph = Glyph;
        _icon.Diameter = iconDiameter;
        _text.Text = Text;
        _text.Foreground = StatusIcon.OnToneBrush(Tone);
        _text.Margin = new Thickness(hasText ? 6 : 0, 0, 0, 0);
        // 没有文字时收紧成纯图标圆点
        Padding = hasText
            ? new Thickness(Large ? 12 : 8, 0, Large ? 14 : 10, 0)
            : new Thickness((BadgeHeight - iconDiameter) / 2, 0, (BadgeHeight - iconDiameter) / 2, 0);
        Height = BadgeHeight;
        CornerRadius = new CornerRadius(BadgeHeight / 2);
        SnapsToDevicePixels = true;
    }
}
