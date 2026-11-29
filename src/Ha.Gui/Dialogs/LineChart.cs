using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 简单的折线图（资源监控用）：多条曲线画在同一坐标系里，三条横向网格线（上限、一半、0）带刻度文字，
/// 左右下角标出时间范围。百分比图固定 0–100；速率图按数据自适应上限（取 1 / 2 / 5 × 量级的整数）。
/// 只用 WPF 自带的绘制接口，Win7 / .NET Framework 4.8 可用。
/// </summary>
public sealed class LineChart : FrameworkElement
{
    public sealed record Series(string Name, Brush Stroke, IReadOnlyList<double> Values);

    private static readonly Typeface Face = new(new FontFamily(Tokens.FontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Pen GridPen = Frozen(StaticBrushes.Line, 0.6);
    private static readonly Pen BasePen = Frozen(StaticBrushes.LineStrong, 1);
    private static readonly Dictionary<Brush, Pen> Pens = new();

    private List<Series> _series = new();
    private double _maximum = 100;

    /// <summary>true = 纵轴固定 0–100（百分比）；false = 按数据的最大值自适应。</summary>
    public bool Percent { get; set; } = true;

    /// <summary>刻度文字的写法（如「512 Kbps」「1.5 Mbps」）；null 时只写数字加单位。</summary>
    public Func<double, string>? Format { get; set; }

    /// <summary>纵轴上限。</summary>
    public double Maximum => _maximum;

    /// <summary>时间范围（左下、右下角）。</summary>
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }

    /// <summary>是否画着曲线（至少一条曲线有两个以上的点）。</summary>
    public bool HasCurves => _series.Any(s => s.Values.Count >= 2);

    public void Set(IEnumerable<Series> series)
    {
        _series = series.ToList();
        if (!Percent)
        {
            var max = _series.SelectMany(s => s.Values).DefaultIfEmpty(0).Max();
            _maximum = Nice(max);
        }
        else
        {
            _maximum = 100;
        }
        InvalidateVisual();
    }

    public void Clear()
    {
        _series = new List<Series>();
        StartTime = EndTime = null;
        InvalidateVisual();
    }

    private static Pen Frozen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen PenOf(Brush brush)
    {
        lock (Pens)
        {
            if (!Pens.TryGetValue(brush, out var pen))
            {
                pen = new Pen(brush, 1.8);
                pen.Freeze();
                Pens[brush] = pen;
            }
            return pen;
        }
    }

    /// <summary>取 1 / 2 / 5 × 量级的整数作为纵轴上限；没有数据时为 1。</summary>
    public static double Nice(double max)
    {
        if (max <= 0 || double.IsNaN(max) || double.IsInfinity(max)) return 1;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(max)));
        var scaled = max / magnitude;
        double nice = scaled <= 1 ? 1 : scaled <= 2 ? 2 : scaled <= 5 ? 5 : 10;
        return nice * magnitude;
    }

    private string Label(double value) => Format is { } format ? format(value) : value.ToString("0.#", CultureInfo.InvariantCulture) + (Percent ? "%" : "");

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 40) return;
        var labelWidth = 64.0;
        var plotWidth = Math.Max(10, width - labelWidth - 8);
        var plotHeight = Math.Max(10, height - 18);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var muted = StaticBrushes.TextSecondary;

        for (var line = 0; line <= 2; line++)
        {
            var y = plotHeight * line / 2.0;
            dc.DrawLine(line == 2 ? BasePen : GridPen, new Point(0, y), new Point(plotWidth, y));
            var value = _maximum * (2 - line) / 2;
            var text = new FormattedText(Label(value), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, Tokens.FontCaption, muted, dip);
            dc.DrawText(text, new Point(plotWidth + 8, Math.Max(0, y - text.Height / 2)));
        }

        if (StartTime is { } start)
        {
            var left = new FormattedText(start.ToString("HH:mm:ss"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, Tokens.FontCaption, muted, dip);
            dc.DrawText(left, new Point(0, plotHeight + 3));
        }
        if (EndTime is { } end)
        {
            var right = new FormattedText(end.ToString("HH:mm:ss"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, Tokens.FontCaption, muted, dip);
            dc.DrawText(right, new Point(Math.Max(0, plotWidth - right.Width), plotHeight + 3));
        }

        foreach (var series in _series)
        {
            var count = series.Values.Count;
            if (count < 2) continue;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                for (var i = 0; i < count; i++)
                {
                    var value = series.Values[i];
                    if (double.IsNaN(value) || value < 0) value = 0;
                    var point = new Point(plotWidth * i / (count - 1), plotHeight * (1 - Math.Min(1, value / _maximum)));
                    if (i == 0) context.BeginFigure(point, false, false);
                    else context.LineTo(point, true, false);
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, PenOf(series.Stroke), geometry);
        }
    }
}
