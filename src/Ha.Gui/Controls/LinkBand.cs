using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 链路带（规格 1/2 §3.2）：两张节点卡之间的 96 宽竖带。中间一条 3px 横线连接两卡，两端各一个节点圆点，
/// 数据流向一端带 20px 箭头（主节点 → 备节点）；线上方是心跳状态，下方是同步状态——文字与箭头一起表达，
/// 「同步中」「待同步」「已同步」「同步中断」各有自己的说法与色调：中间态黄色、只有真正追平才绿（GUI-38 / R3G-03）。
/// </summary>
public sealed class LinkBand : Grid
{
    private readonly TextBlock _top = new()
    {
        FontSize = Tokens.FontCaption,
        FontWeight = FontWeights.SemiBold,
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly TextBlock _bottom = new()
    {
        FontSize = Tokens.FontCaption,
        Foreground = StaticBrushes.TextSecondary,
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly LinkLine _line = new();

    public LinkBand()
    {
        Width = 96;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _top.Margin = new Thickness(0, 0, 0, 2);
        _bottom.Margin = new Thickness(0, 2, 0, 0);
        Children.Add(_top);
        Grid.SetRow(_line, 1);
        Children.Add(_line);
        Grid.SetRow(_bottom, 2);
        Children.Add(_bottom);
    }

    /// <summary>按链路状态刷新。selfOnLeft：本机卡当前是否在左侧（「交换节点位置」后箭头方向随之翻转）。</summary>
    public void Apply(LinkView view, bool selfOnLeft)
    {
        _top.Text = view.HeartbeatText;
        _top.Foreground = view.Tone switch
        {
            StatusTone.Success => StaticBrushes.SuccessText,
            StatusTone.Danger => StaticBrushes.DangerText,
            StatusTone.Warning => StaticBrushes.WarningText,
            _ => StaticBrushes.TextSecondary,
        };
        var idle = view.Tone == StatusTone.Muted;
        _line.Tone = idle ? StaticBrushes.Muted
            : view.Tone == StatusTone.Danger ? StaticBrushes.Danger
            : view.Tone == StatusTone.Warning ? StaticBrushes.Warn
            : StaticBrushes.Success;
        _line.ArrowRight = idle ? (bool?)null : view.DataFromSelf == selfOnLeft;
        _bottom.Text = view.SyncText;
        _bottom.Visibility = string.IsNullOrEmpty(view.SyncText) ? Visibility.Collapsed : Visibility.Visible;
        _bottom.Foreground = view.SyncTone switch
        {
            StatusTone.Danger => StaticBrushes.DangerText,
            StatusTone.Primary => StaticBrushes.Primary,
            StatusTone.Warning => StaticBrushes.WarningText,
            _ => StaticBrushes.TextSecondary,
        };
        ToolTip = view.Caption;
    }

    private sealed class LinkLine : FrameworkElement
    {
        private Brush _tone = StaticBrushes.Muted;

        public Brush Tone { get => _tone; set { _tone = value; InvalidateVisual(); } }

        /// <summary>null = 没有数据流（引擎未运行 / 等待对端），不画箭头。</summary>
        public bool? ArrowRight { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            var h = ActualHeight;
            var w = ActualWidth;
            if (w <= 0 || h <= 0) return;
            var y = h / 2;
            var pen = new Pen(_tone, 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            // 横线：两端留出节点圆点的位置
            dc.DrawLine(pen, new Point(8, y), new Point(w - 8, y));
            dc.DrawEllipse(_tone, null, new Point(5, y), 5, 5);
            dc.DrawEllipse(_tone, null, new Point(w - 5, y), 5, 5);

            if (ArrowRight is { } right)
            {
                // 20px 箭头（12 高），指向数据流向的一端
                var tipX = right ? w - 10 : 10;
                var dir = right ? -1 : 1;
                var geo = new StreamGeometry();
                using (var c = geo.Open())
                {
                    c.BeginFigure(new Point(tipX, y), true, true);
                    c.LineTo(new Point(tipX + dir * 20, y - 6), true, true);
                    c.LineTo(new Point(tipX + dir * 20, y + 6), true, true);
                }
                dc.DrawGeometry(StaticBrushes.Primary, null, geo);
            }
        }
    }
}
