using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 资源监控（规格 2/2 §5.5）。数据来自后台服务的采样（约 2 秒一点）：窗口打开时回填历史，之后按更新频率追加当前值。
/// CPU / 内存 / 系统盘三条曲线始终显示；网络与磁盘读写只有后台服务给了采样数据才显示，不放空图。
/// 更新频率是一个下拉（1 秒 / 2 秒 / 5 秒 / 暂停）；服务没有运行时显示空状态说明。非模态，关窗即停。
/// </summary>
public partial class ResourceMonitorWindow : Window
{
    private const int MaxPoints = 600;

    private readonly IControlService _service;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<(DateTime Time, StatsPoint Point)> _samples = new();
    private DispatcherTimer? _timer;
    private bool _pulling;
    private bool _seeded;
    private bool _offline;
    private bool _closed;

    public ResourceMonitorWindow(IControlService service)
    {
        InitializeComponent();
        _service = service;
        DialogSizing.FitToWorkArea(this);
        ServerName.Text = $"{Environment.MachineName} 的资源";
        NetChart.Format = FormatKbps;
        IoChart.Format = FormatKbps;
        Closed += (_, _) =>
        {
            _closed = true;
            _timer?.Stop();
            _lifetime.Cancel();
        };
        Loaded += async (_, _) =>
        {
            await PullAsync();
            ApplyFrequency();
        };
    }

    /// <summary>运行时长的写法：不满一天写「N 小时 M 分」，满一天时大字写天数、副文写时分。</summary>
    internal static (string Value, string Sub) UptimeText(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (t.TotalDays >= 1) return ($"{(int)t.TotalDays} 天", $"已运行 {t.Hours} 小时 {t.Minutes} 分");
        return (t.TotalHours >= 1 ? $"{t.Hours} 小时 {t.Minutes} 分" : $"{t.Minutes} 分 {t.Seconds} 秒", "HotHA 服务本次运行的时长");
    }

    private static string FormatKbps(double value) => value >= 1000
        ? (value / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps"
        : value.ToString("0", CultureInfo.InvariantCulture) + " Kbps";

    internal bool IsOffline => _offline;

    internal bool NetworkChartVisible => NetCard.Visibility == Visibility.Visible;

    internal bool IoChartVisible => IoCard.Visibility == Visibility.Visible;

    internal string State => StateText.Text;

    private void CbFreq_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        ApplyFrequency();
    }

    /// <summary>更新频率：暂停时停表并写明；否则按所选秒数重启定时器。</summary>
    private void ApplyFrequency()
    {
        var seconds = CbFreq.SelectedIndex switch
        {
            0 => 1,
            1 => 2,
            2 => 5,
            _ => 0,
        };
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background);
            _timer.Tick += async (_, _) => await PullAsync();
        }
        if (seconds == 0)
        {
            _timer.Stop();
            StateText.Text = "已暂停";
            return;
        }
        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.Start();
        StateText.Text = _offline ? "" : $"每 {seconds} 秒刷新";
    }

    private async Task PullAsync()
    {
        if (_pulling || _closed) return;
        _pulling = true;
        try
        {
            var stats = await _service.GetStatsAsync(_lifetime.Token);
            if (_closed) return;
            if (!stats.Ok || stats.Value is null)
            {
                if (!_offline)
                {
                    _offline = true;
                    Offline.Visibility = Visibility.Visible;
                    Offline.Hint = stats.Failure?.Service?.Explain() ?? "启动 HotHA 服务后这里会显示资源曲线。";
                    StateText.Text = "";
                    ClearCharts();
                }
                return;
            }
            var value = stats.Value;
            _offline = false;
            Offline.Visibility = Visibility.Collapsed;
            if (CbFreq.SelectedIndex != 3) StateText.Text = StateText.Text.Length == 0 ? "每 2 秒刷新" : StateText.Text;

            if (!_seeded)
            {
                _samples.Clear();
                foreach (var point in value.Points)
                {
                    if (DateTime.TryParseExact(point.TimeLocal, new[] { "HH:mm:ss", "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces, out var time))
                        _samples.Add((time, point));
                }
                _seeded = true;
            }
            var diskUsedPercent = value.DiskTotalGb > 0 ? (int)Math.Round(100.0 * (value.DiskTotalGb - value.DiskFreeGb) / value.DiskTotalGb) : 0;
            _samples.Add((DateTime.Now, new StatsPoint(DateTime.Now.ToString("HH:mm:ss"), value.CpuPercent, value.MemPercent, 100 - diskUsedPercent,
                value.NetSendKbps ?? 0, value.NetRecvKbps ?? 0, value.DiskReadKbps ?? 0, value.DiskWriteKbps ?? 0)));
            while (_samples.Count > MaxPoints) _samples.RemoveAt(0);

            CardCpu.Value = $"{value.CpuPercent}%";
            CardMem.Value = $"{value.MemPercent}%";
            CardDisk.Value = $"{diskUsedPercent}%";
            CardDisk.Sub = $"已用，剩余 {value.DiskFreeGb:0.#} GB";
            CardAgent.Value = $"{value.AgentMemMb:0} MB";
            var (uptime, uptimeSub) = UptimeText(value.UptimeSec);
            CardUptime.Value = uptime;
            CardUptime.Sub = uptimeSub;

            Redraw();
        }
        finally
        {
            _pulling = false;
        }
    }

    /// <summary>三条百分比曲线；时间轴写首末采样的时刻。</summary>
    private void Redraw()
    {
        DateTime? start = _samples.Count > 0 ? _samples[0].Time : null;
        DateTime? end = _samples.Count > 0 ? _samples[^1].Time : null;
        void Draw(LineChart chart, Brush stroke, Func<StatsPoint, double> pick)
        {
            chart.StartTime = start;
            chart.EndTime = end;
            chart.Set(new[] { new LineChart.Series("值", stroke, _samples.Select(s => pick(s.Point)).ToList()) });
        }
        // 曲线颜色不借用语义色（规格 2/2 §8.1）
        Draw(CpuChart, StaticBrushes.ChartCpu, p => p.Cpu);
        Draw(MemChart, StaticBrushes.ChartMemory, p => p.Mem);
        Draw(DiskChart, StaticBrushes.ChartDisk, p => 100 - p.Disk);

        // 网络与磁盘读写：历史点全是 0 就不画（后台服务没有采样时不放空图）
        var hasNet = _samples.Any(s => s.Point.NetSendKbps > 0 || s.Point.NetRecvKbps > 0);
        var hasIo = _samples.Any(s => s.Point.DiskReadKbps > 0 || s.Point.DiskWriteKbps > 0);
        NetCard.Visibility = hasNet ? Visibility.Visible : Visibility.Collapsed;
        IoCard.Visibility = hasIo ? Visibility.Visible : Visibility.Collapsed;
        RateRow.Visibility = hasNet || hasIo ? Visibility.Visible : Visibility.Collapsed;
        if (hasNet)
        {
            NetChart.StartTime = start;
            NetChart.EndTime = end;
            NetChart.Set(new[]
            {
                new LineChart.Series("发送", StaticBrushes.ChartNetwork, _samples.Select(s => (double)s.Point.NetSendKbps).ToList()),
                new LineChart.Series("接收", StaticBrushes.ChartCpu, _samples.Select(s => (double)s.Point.NetRecvKbps).ToList()),
            });
        }
        if (hasIo)
        {
            IoChart.StartTime = start;
            IoChart.EndTime = end;
            IoChart.Set(new[]
            {
                new LineChart.Series("读", StaticBrushes.ChartDiskIo, _samples.Select(s => (double)s.Point.DiskReadKbps).ToList()),
                new LineChart.Series("写", StaticBrushes.ChartCpu, _samples.Select(s => (double)s.Point.DiskWriteKbps).ToList()),
            });
        }
    }

    private void ClearCharts()
    {
        foreach (var chart in new[] { CpuChart, MemChart, DiskChart, NetChart, IoChart }) chart.Clear();
        RateRow.Visibility = Visibility.Collapsed;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
