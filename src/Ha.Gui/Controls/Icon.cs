using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ha.Gui.Controls;

/// <summary>
/// 矢量图标（规格 2/2 §8.5）：把 Themes/Icons.xaml 里 24×24 设计网格的几何按控件尺寸等比画出来。
/// 用法：&lt;ctl:Icon Data="{StaticResource GeoRefresh}" Width="16" Height="16" /&gt;。
/// 单色随前景：Stroke 不设时取文字前景色（继承自所在按钮 / 文字的 Foreground），按钮置灰时图标一起变灰。
/// 线宽按 16px 下 1.5、20px 下约 1.9 取值（设计网格 2.25），不随各自外接矩形伸缩——光学大小一致。
/// </summary>
public sealed class Icon : FrameworkElement
{
    /// <summary>Icons.xaml 的设计网格边长。</summary>
    public const double DesignSize = 24;

    /// <summary>设计网格内的线宽；缩放到 16px 时为 1.5。</summary>
    private const double DesignStroke = 2.25;

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(
        nameof(Data), typeof(Geometry), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.SubPropertiesDoNotAffectRender));

    public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(
        nameof(Filled), typeof(bool), typeof(Icon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>图标几何（通常来自 Icons.xaml 的 Geo* 资源）。</summary>
    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }

    /// <summary>画刷；null = 继承文字前景色。</summary>
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    /// <summary>true = 按填充绘制（圆点、播放等实心图形）；false = 按线条绘制。</summary>
    public bool Filled { get => (bool)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Data is not { } geo) return;
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0 || geo.Bounds.IsEmpty) return;

        var brush = Stroke ?? System.Windows.Documents.TextElement.GetForeground(this);
        if (brush is null || brush.Opacity == 0) return;

        var scale = size / DesignSize;
        dc.PushTransform(new TransformGroup
        {
            Children =
            {
                new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2),
                new ScaleTransform(scale, scale),
            },
        });
        if (Filled) dc.DrawGeometry(brush, null, geo);
        else dc.DrawGeometry(null, PenOf(brush), geo);
        dc.Pop();
    }

    private static readonly Dictionary<Brush, Pen> Pens = new();

    private static Pen PenOf(Brush brush)
    {
        if (brush.IsFrozen && Pens.TryGetValue(brush, out var cached)) return cached;
        var pen = new Pen(brush, DesignStroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (brush.IsFrozen)
        {
            pen.Freeze();
            Pens[brush] = pen;
        }
        return pen;
    }
}
