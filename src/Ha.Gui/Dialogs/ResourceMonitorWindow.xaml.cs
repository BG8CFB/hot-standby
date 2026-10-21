using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 实时资源监控：CPU/内存/磁盘三条百分比曲线（Y 轴 0~100% 每 10% 一格）
/// + 右侧监控项复选列表（文字颜色=曲线颜色）+ 更新频率 低(5s)/正常(2s)/高(1s)/暂停。
/// 数据源=stats op（Agent 侧 ResourceSampler 2s 采样环形历史），窗口打开时回填历史点、随后按频率轮询追加。
/// </summary>
public partial class ResourceMonitorWindow : Window
{
    private sealed record Sample(DateTime Time, int Cpu, int Mem, int Disk);

    private static readonly Brush CpuBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x6C, 0xFF));
    private static readonly Brush MemBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly Brush DiskBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));

    /// <summary>图表窗口宽度（点数）：2s 采样 × 120 点 ≈ 最近 4 分钟。</summary>
    private const int MaxPoints = 120;

    private readonly List<Sample> _samples = new();
    private DispatcherTimer? _timer;
    private bool _pulling;
    private bool _seeded;

    public ResourceMonitorWindow()
    {
        InitializeComponent();
        TxtServer.Text = $"{Environment.MachineName}（HotHA Agent）";
        Loaded += async (_, _) => await PullAsync(); // 先同步拉一次（含历史回填）再开轮询
        Closed += (_, _) => _timer?.Stop();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        EnsureTimer();
    }

    // ============ 轮询 ============

    private void EnsureTimer()
    {
        var interval = RbPause.IsChecked == true ? TimeSpan.Zero
            : RbLow.IsChecked == true ? TimeSpan.FromSeconds(5)
            : RbHigh.IsChecked == true ? TimeSpan.FromSeconds(1)
            : TimeSpan.FromSeconds(2);
        if (interval == TimeSpan.Zero)
        {
            _timer?.Stop();
            TxtState.Text = "已暂停";
            return;
        }
        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += async (_, _) => await PullAsync();
        }
        _timer.Interval = interval;
        _timer.Start();
        TxtState.Text = $"刷新间隔 {interval.TotalSeconds:0}s";
    }

    private void Freq_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        EnsureTimer();
    }

    /// <summary>拉 stats：首次回填 Agent 环形历史（约 1 小时），之后每次追加当前值。在飞跳过。</summary>
    private async Task PullAsync()
    {
        if (_pulling) return;
        _pulling = true;
        try
        {
            var (ok, stats, err) = await Task.Run(() => GuiPipe.GetStats());
            if (!ok || stats is null)
            {
                HintText.Text = $"服务不可达：{err}";
                return;
            }
            HintText.Text = "";
            if (!_seeded)
            {
                _samples.Clear();
                var baseTime = DateTime.Now.AddSeconds(-stats.Points.Count * 2);
                for (var i = 0; i < stats.Points.Count; i++)
                {
                    var p = stats.Points[i];
                    _samples.Add(new Sample(baseTime.AddSeconds(i * 2), Clamp(p.Cpu), Clamp(p.Mem), Clamp(p.Disk)));
                }
                _seeded = true;
            }
            // DTO 无磁盘占用百分比（只有剩余/总量），按 100×(1-剩余/总量) 现算
            var diskPct = stats.DiskTotalGb > 0
                ? (int)Math.Round(100.0 * (stats.DiskTotalGb - stats.DiskFreeGb) / stats.DiskTotalGb)
                : 0;
            _samples.Add(new Sample(DateTime.Now, Clamp(stats.CpuPercent), Clamp(stats.MemPercent), Clamp(diskPct)));
            while (_samples.Count > MaxPoints) _samples.RemoveAt(0);

            TxtCpu.Text = $"CPU：{stats.CpuPercent}%";
            TxtMem.Text = $"内存：{stats.MemPercent}%";
            TxtDisk.Text = $"磁盘：剩余 {stats.DiskFreeGb:F1} GB / 共 {stats.DiskTotalGb:F1} GB";
            TxtAgentMem.Text = $"Agent 内存：{stats.AgentMemMb:F0} MB";
            TxtUptime.Text = $"运行时长：{TimeSpan.FromSeconds(stats.UptimeSec):hh\\:mm\\:ss}";
            Redraw();
        }
        finally
        {
            _pulling = false;
        }
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > 100 ? 100 : v;

    // ============ 绘制 ============

    private void Series_Changed(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) Redraw();
    }

    private void ChartHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsInitialized) Redraw();
    }

    /// <summary>重画：Y 轴 0~100% 每 10% 网格线 + 刻度、时间轴、三条折线（按复选显隐）。</summary>
    private void Redraw()
    {
        if (ChartCanvas is null) return;
        var w = ChartCanvas.ActualWidth;
        var h = ChartCanvas.ActualHeight;
        if (w < 10 || h < 10) return;

        foreach (var canvas in new[] { ChartCanvas, AxisCanvas, TimeAxis }) canvas.Children.Clear();

        // 网格 + Y 轴刻度
        var labelBrush = (Brush)Application.Current.FindResource("BrushMuted");
        for (var pct = 0; pct <= 100; pct += 10)
        {
            var y = h * (1 - pct / 100.0);
            var line = new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = GridBrush, StrokeThickness = pct == 0 ? 1.2 : 0.6 };
            ChartCanvas.Children.Add(line);
            var label = new TextBlock { Text = pct.ToString(), FontSize = 10, Foreground = labelBrush };
            AxisCanvas.Children.Add(label);
            Canvas.SetTop(label, y - 7);
            Canvas.SetLeft(label, 2);
        }

        // 时间轴：首末点时刻
        if (_samples.Count > 0)
        {
            var first = new TextBlock { Text = _samples[0].Time.ToString("HH:mm:ss"), FontSize = 10, Foreground = labelBrush };
            var last = new TextBlock { Text = _samples[^1].Time.ToString("HH:mm:ss"), FontSize = 10, Foreground = labelBrush };
            TimeAxis.Children.Add(first);
            TimeAxis.Children.Add(last);
            Canvas.SetLeft(first, 0);
            Canvas.SetRight(last, 0);
        }

        if (_samples.Count < 2) return; // 单点画不了折线，等下一样本

        double X(int i) => w * i / (double)(_samples.Count - 1);
        double Y(int v) => h * (1 - v / 100.0);

        void DrawSeries(bool visible, Func<Sample, int> pick, Brush brush)
        {
            if (!visible) return;
            var pl = new Polyline { Stroke = brush, StrokeThickness = 1.8 };
            for (var i = 0; i < _samples.Count; i++)
                pl.Points.Add(new Point(X(i), Y(pick(_samples[i]))));
            ChartCanvas.Children.Add(pl);
        }

        DrawSeries(ChkCpu.IsChecked == true, s => s.Cpu, CpuBrush);
        DrawSeries(ChkMem.IsChecked == true, s => s.Mem, MemBrush);
        DrawSeries(ChkDisk.IsChecked == true, s => s.Disk, DiskBrush);
    }

    private void BtnCheckAll_Click(object sender, RoutedEventArgs e)
    {
        ChkCpu.IsChecked = ChkMem.IsChecked = ChkDisk.IsChecked = true;
    }

    private void BtnUncheckAll_Click(object sender, RoutedEventArgs e)
    {
        ChkCpu.IsChecked = ChkMem.IsChecked = ChkDisk.IsChecked = false;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
