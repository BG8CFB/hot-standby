using System.Windows;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 状态图标：实心圆底 + 白色符号（规格 2/2 §8.5「状态图标 = 实心圆底 + 白色符号」）。
/// 四个尺寸 16 / 20 / 24 / 32 由 Diameter 指定，符号线宽随直径缩放。
/// 用法：&lt;ctl:StatusIcon Tone="Success" Glyph="Check" Diameter="16" /&gt;。
/// 离开可视化树也能画（不查应用资源）：扳手与链环两个符号的几何内嵌在本类。
/// </summary>
public sealed class StatusIcon : FrameworkElement
{
    // 与 Icons.xaml 的 GeoWrench / GeoLink 同一几何（24 设计网格）
    private const string WrenchPath = "F0 M2.4,7 a4.6,4.6 0 1 1 9.2,0 a4.6,4.6 0 1 1 -9.2,0 M4.7,7 a2.3,2.3 0 1 0 4.6,0 a2.3,2.3 0 1 0 -4.6,0 M10.04,7.64 L21.7,19.3 L19.3,21.7 L7.64,10.04 Z M4.24,2.12 L2.12,4.24 L4.28,6.40 L6.40,4.28 Z";
    private const string LinkPath = "M10,13.6 a4,4 0 0 1 0,-5.7 L13.1,4.8 a4,4 0 0 1 5.7,5.7 L17,12.3 M14,10.4 a4,4 0 0 1 0,5.7 L10.9,19.2 a4,4 0 0 1 -5.7,-5.7 L7,11.7";

    private static Geometry? _wrench;
    private static Geometry? _link;

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StatusTone), typeof(StatusIcon),
        new FrameworkPropertyMetadata(StatusTone.Primary, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(StatusGlyph), typeof(StatusIcon),
        new FrameworkPropertyMetadata(StatusGlyph.None, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DiameterProperty = DependencyProperty.Register(
        nameof(Diameter), typeof(double), typeof(StatusIcon),
        new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public StatusTone Tone { get => (StatusTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }
    public StatusGlyph Glyph { get => (StatusGlyph)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public double Diameter { get => (double)GetValue(DiameterProperty); set => SetValue(DiameterProperty, value); }

    public StatusIcon()
    {
        // 不参与命中测试：嵌在徽标 / 列表行里时把点击交给外层
        IsHitTestVisible = false;
    }

    protected override Size MeasureOverride(Size availableSize) => new(Diameter, Diameter);

    /// <summary>色调对应的底色画刷（冻结，可跨线程复用）。</summary>
    public static Brush ToneBrush(StatusTone tone) => tone switch
    {
        StatusTone.Primary => Services.StaticBrushes.Primary,
        StatusTone.Success => Services.StaticBrushes.Success,
        StatusTone.Warning => Services.StaticBrushes.Warn,
        StatusTone.Danger => Services.StaticBrushes.Danger,
        StatusTone.Maintenance => Services.StaticBrushes.Maintenance,
        StatusTone.Muted => Services.StaticBrushes.Muted,
        _ => Services.StaticBrushes.Unconfigured,
    };

    /// <summary>色调底上最易读的文字 / 符号颜色：橙色底配深棕（白字对比度不足 4.5:1），其余配白色。</summary>
    public static Brush OnToneBrush(StatusTone tone) => tone == StatusTone.Warning
        ? Services.StaticBrushes.OnWarning
        : Brushes.White;

    protected override void OnRender(DrawingContext dc)
    {
        var d = Diameter;
        if (d <= 0) return;
        var r = d / 2;
        dc.DrawEllipse(ToneBrush(Tone), null, new Point(r, r), r, r);

        var unit = r; // 符号以圆半径为单位
        var ink = OnToneBrush(Tone);
        var pen = new Pen(ink, Math.Max(1.2, d * 0.095))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };

        Point P(double x, double y) => new(r + x * unit, r + y * unit);
        switch (Glyph)
        {
            case StatusGlyph.Check:
                dc.DrawGeometry(null, pen, Line(P(-0.48, 0.03), P(-0.12, 0.38), P(0.5, -0.38)));
                break;
            case StatusGlyph.Alert:
                dc.DrawGeometry(null, pen, Line(P(0, -0.52), P(0, 0.12)));
                dc.DrawEllipse(ink, null, P(0, 0.5), d * 0.055, d * 0.055);
                break;
            case StatusGlyph.Close:
                dc.DrawGeometry(null, pen, Line(P(-0.38, -0.38), P(0.38, 0.38)));
                dc.DrawGeometry(null, pen, Line(P(0.38, -0.38), P(-0.38, 0.38)));
                break;
            case StatusGlyph.Pause:
                dc.DrawGeometry(null, pen, Line(P(-0.22, -0.38), P(-0.22, 0.38)));
                dc.DrawGeometry(null, pen, Line(P(0.22, -0.38), P(0.22, 0.38)));
                break;
            case StatusGlyph.Info:
                dc.DrawGeometry(null, pen, Line(P(0, -0.08), P(0, 0.52)));
                dc.DrawEllipse(ink, null, P(0, -0.46), d * 0.055, d * 0.055);
                break;
            case StatusGlyph.Circle:
                dc.DrawEllipse(null, pen, new Point(r, r), unit * 0.42, unit * 0.42);
                break;
            case StatusGlyph.Spin:
            {
                // 300° 的缺口圆环 + 箭头（箭头指向顺时针运动方向；终点在 -60°，切向 (0.866, 0.5)）
                var rr = unit * 0.58;
                var start = new Point(r + rr, r);
                var ex = r + rr * 0.5;
                var ey = r - rr * 0.866;
                dc.DrawGeometry(null, pen, Arc(start, new Point(ex, ey), rr));
                dc.DrawGeometry(ink, null, Triangle(
                    new Point(ex + 0.173 * unit, ey + 0.1 * unit),
                    new Point(ex - 0.311 * unit, ey + 0.098 * unit),
                    new Point(ex - 0.071 * unit, ey - 0.318 * unit)));
                break;
            }
            case StatusGlyph.Wrench:
            {
                _wrench ??= Geometry.Parse(WrenchPath);
                DrawFitted(dc, _wrench, ink, unit * 1.5, null);
                break;
            }
            case StatusGlyph.Link:
            {
                _link ??= Geometry.Parse(LinkPath);
                DrawFitted(dc, _link, null, unit * 1.5, ink);
                break;
            }
        }
    }

    /// <summary>把 24 设计网格的几何居中缩放到 box 边长后画出来（填充或描边；描边线宽约 2.25 设计单位）。</summary>
    private void DrawFitted(DrawingContext dc, Geometry geo, Brush? fill, double box, Brush? stroke)
    {
        var s = box / 24.0;
        var r = Diameter / 2;
        dc.PushTransform(new TransformGroup
        {
            Children =
            {
                new TranslateTransform(r - box / 2, r - box / 2),
                new ScaleTransform(s, s),
            },
        });
        Pen? pen = null;
        if (stroke is not null)
        {
            pen = new Pen(stroke, Math.Max(1.2, Diameter * 0.095) / s)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
        }
        dc.DrawGeometry(fill, pen, geo);
        dc.Pop();
    }

    private static Geometry Line(params Point[] points)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(points[0], false, false);
            c.PolyLineTo(points.Skip(1).ToArray(), true, true);
        }
        return g;
    }

    private static Geometry Triangle(Point a, Point b, Point c0)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(a, true, true);
            c.LineTo(b, true, true);
            c.LineTo(c0, true, true);
        }
        return g;
    }

    /// <summary>从 start 顺时针画到 end 的圆弧（两点同在半径 radius 的圆上，圆心在两点连线的中垂线上）。</summary>
    private static Geometry Arc(Point start, Point end, double radius)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(start, false, false);
            c.ArcTo(end, new Size(radius, radius), 0, true, SweepDirection.Clockwise, true, false);
        }
        return g;
    }
}
