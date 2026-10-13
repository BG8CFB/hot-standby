using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Pages;

/// <summary>日志行展示模型（绑定安全：字段全预置）。</summary>
public sealed class LogRow
{
    public string TimeText { get; init; } = "";
    public string LevelText { get; init; } = "";
    public string Message { get; init; } = "";
    public System.Windows.Media.Brush LevelBrush { get; init; } = StaticBrushes.Muted;
    public System.Windows.Media.Brush MsgBrush { get; init; } = System.Windows.Media.Brushes.Black;

    public static LogRow From(DateTime time, string level, string msg)
    {
        var (levelText, levelBrush) = level.ToUpperInvariant() switch
        {
            "INFO" => ("信息", StaticBrushes.Success),
            "WARN" => ("警告", StaticBrushes.Warn),
            "ERROR" => ("错误", StaticBrushes.Danger),
            "DEBUG" => ("调试", StaticBrushes.Muted),
            _ => (string.IsNullOrEmpty(level) ? "未知" : level, StaticBrushes.Muted)
        };
        return new LogRow
        {
            TimeText = time.ToString("yyyy-MM-dd HH:mm:ss"),
            LevelText = levelText,
            LevelBrush = levelBrush,
            Message = msg,
            MsgBrush = level == "ERROR" ? StaticBrushes.Danger : System.Windows.Media.Brushes.Black
        };
    }
}

/// <summary>事件日志页：管道拉 Agent 事件（Op=logs Tail=200）+ GUI 本地事件合流展示。</summary>
public partial class LogsPage : UserControl
{
    /// <summary>管道日志（服务侧）。翻转序：最新在前。</summary>
    private readonly ObservableCollection<LogRow> _pipeRows = new();

    /// <summary>本地 GUI 日志（操作留痕）。翻转序：最新在前。</summary>
    private readonly ObservableCollection<LogRow> _localRows = new();

    private bool _autoRefresh = true;
    private bool _away;                 // 页面不可见时挂起合流渲染，回来一次性刷新
    private string _lastPipeErr = "";
    private bool _pipeOk;
    private bool _pulling;              // 管道拉取在飞标记：慢管道下跳过本轮，防止 2s 定时器任务堆积

    public LogsPage()
    {
        InitializeComponent();
        GuiLocalLog.Changed += OnLocalLogChanged;
        RefreshLocalRows();
        LogList.ItemsSource = _pipeRows;
        Unloaded += (_, _) => GuiLocalLog.Changed -= OnLocalLogChanged;
    }

    /// <summary>
    /// 主窗口 2s 轮询回调：服务可达时拉日志，失败时展示原因。页面隐藏时跳过管道拉取。
    /// 管道调用放 Task.Run（最长 2s 超时，同步调会阻塞 UI 线程）；await 后回 UI 线程渲染。
    /// </summary>
    public async void OnPoll(bool ok, string err)
    {
        _lastPipeErr = err;
        _pipeOk = ok;
        if (!ok)
        {
            SourceText.Text = "服务未运行（仅显示本机操作记录）";
            SourceBadge.Background = StaticBrushes.GrayBadgeBg;
            SourceText.Foreground = StaticBrushes.Muted;
            return;
        }

        if (_away || !_autoRefresh || _pulling) return;

        _pulling = true;
        try
        {
            var (lok, rows, lerr) = await Task.Run(() => GuiPipe.GetLogs(200));
            if (!lok)
            {
                // 协议已统一为 EventLineDto（ControlResponse.Events），此处直接展示服务端/网络侧中文原因
                SourceText.Text = lerr;
                SourceBadge.Background = StaticBrushes.WarnLight;
                SourceText.Foreground = StaticBrushes.Warn;
                return;
            }

            SourceText.Text = "服务事件";
            SourceBadge.Background = StaticBrushes.SuccessLight;
            SourceText.Foreground = StaticBrushes.Success;

            if (_away || !_autoRefresh) return;
            _pipeRows.Clear();
            foreach (var (time, level, msg) in rows.OrderByDescending(r => r.Time).Take(200))
                _pipeRows.Add(LogRow.From(time, level, msg));
            CountText.Text = $"{_pipeRows.Count} 条";
        }
        finally
        {
            _pulling = false;
        }
    }

    /// <summary>页面切换可见性变化。</summary>
    public void OnShown(bool away)
    {
        _away = away;
        if (!away && _autoRefresh && _pipeOk) BtnRefreshNow_Click(this, new RoutedEventArgs());
    }

    private void OnLocalLogChanged() => Dispatcher.Invoke(RefreshLocalRows);

    private void RefreshLocalRows()
    {
        _localRows.Clear();
        foreach (var (time, level, msg) in GuiLocalLog.Snapshot().OrderByDescending(r => r.Time))
            _localRows.Add(LogRow.From(time, level, msg));
    }

    // ============ 按钮 ============

    private void BtnAutoRefresh_Click(object sender, RoutedEventArgs e)
    {
        _autoRefresh = !_autoRefresh;
        BtnAutoRefresh.Content = $"自动刷新：{(_autoRefresh ? "开" : "关")}";
        if (_autoRefresh && _pipeOk) BtnRefreshNow_Click(sender, e);
    }

    /// <summary>手动拉取：与轮询同路径放后台，服务无响应时不冻结 UI。</summary>
    private async void BtnRefreshNow_Click(object sender, RoutedEventArgs e)
    {
        var (ok, rows, err) = await Task.Run(() => GuiPipe.GetLogs(200));
        _pipeOk = ok;
        _lastPipeErr = err;
        if (ok)
        {
            _pipeRows.Clear();
            foreach (var row in rows.OrderByDescending(r => r.Time).Take(200))
                _pipeRows.Add(LogRow.From(row.Time, row.Level, row.Message));
            CountText.Text = $"{_pipeRows.Count} 条";
            SourceText.Text = "服务事件";
        }
        else
        {
            SourceText.Text = err;
        }
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出事件日志",
            Filter = "文本文件 (*.txt)|*.txt|CSV 文件 (*.csv)|*.csv|全部文件 (*.*)|*.*",
            FileName = $"HotHA-事件日志-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            AddExtension = true
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            var lines = new List<string>
            {
                $"HotHA 双机热备 - 事件日志导出",
                $"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"机器：{Environment.MachineName}",
                ""
            };

            if (_pipeRows.Count > 0)
            {
                lines.Add("==== 服务事件（最新在前） ====");
                lines.AddRange(_pipeRows.Select(r => $"{r.TimeText}\t{r.LevelText}\t{r.Message}"));
                lines.Add("");
            }
            else
            {
                lines.Add("==== 服务事件：无（服务未运行或日志通道不可用） ====");
                lines.Add("");
            }

            if (_localRows.Count > 0)
            {
                lines.Add("==== 本机操作记录（最新在前） ====");
                lines.AddRange(_localRows.Select(r => $"{r.TimeText}\t{r.LevelText}\t{r.Message}"));
            }

            File.WriteAllText(dlg.FileName, string.Join(Environment.NewLine, lines));
            GuiLocalLog.Info($"已导出事件日志到 {dlg.FileName}");
            MessageBox.Show(Window.GetWindow(this), $"已导出到：\r\n{dlg.FileName}", "导出成功",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            GuiLocalLog.Error($"导出日志失败：{ex.Message}");
            MessageBox.Show(Window.GetWindow(this), $"导出失败：{ex.Message}", "HotHA",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
