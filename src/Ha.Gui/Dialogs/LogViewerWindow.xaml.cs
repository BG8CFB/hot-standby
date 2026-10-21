using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 服务器日志查看器：类型（信息/警告/错误/调试）+ 来源 + 时间范围 +
/// 关键字过滤，客户端分页（第一页/前一页/下一页/最后页/跳转 + 每页条数），另存为/全部保存，
/// 还原为默认值。来源划分（协议 EventLineDto 无来源字段，不虚设）：源服务(S)=后台服务事件
/// （管道拉取）+ 系统(Y)=控制台本地留痕（GuiLocalLog）。
/// 列头 类型|日期|来源|信息（事件协议没有 ID/所有者字段，不设这两列）。按控制台刷新间隔轮询合并。
/// </summary>
public partial class LogViewerWindow : Window
{
    private sealed record LogRow(string Level, DateTime Raw, string Time, string Source, string Message, Brush LevelBrush, bool FromGui);

    private readonly List<LogRow> _rows = new(); // 合并快照（服务事件 + GUI 本地），过滤/分页的原始池
    private List<LogRow> _filtered = new();
    private int _page = 1;
    private bool _pulling;
    private DispatcherTimer? _timer;

    public LogViewerWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await PullAsync(); // 先同步拉一次再开轮询，开窗即有内容
        Closed += (_, _) => _timer?.Stop();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1, GuiSettings.Load().PollSeconds)) };
        _timer.Tick += async (_, _) => await PullAsync();
        _timer.Start();
    }

    // ============ 数据拉取与合并 ============

    /// <summary>拉服务事件（最多 500 条）+ GUI 本地留痕合并去重。在飞跳过（2s 轮询不排队）。</summary>
    private async Task PullAsync()
    {
        if (_pulling) return;
        _pulling = true;
        try
        {
            var (ok, rows, _) = await Task.Run(() => GuiPipe.GetLogs(500));
            var merged = new List<LogRow>();
            if (ok)
                foreach (var ev in rows)
                    merged.Add(ToRow(ev.Level, ev.Time, ev.Message, fromGui: false));
            foreach (var (time, level, message) in GuiLocalLog.Snapshot())
                merged.Add(ToRow(level, time, message, fromGui: true));

            // 时间降序（新事件置顶）；同刻同文按稳定序（服务端在前）
            _rows.Clear();
            _rows.AddRange(merged.OrderByDescending(r => r.Raw).ThenBy(r => r.FromGui));
            ApplyFilter();
        }
        finally
        {
            _pulling = false;
        }
    }

    private static LogRow ToRow(string level, DateTime time, string message, bool fromGui) => new(
        LevelZh(level),
        time,
        time.ToString("yyyy-MM-dd HH:mm:ss"),
        fromGui ? "系统(Y)" : "源服务(S)",
        message,
        LevelBrush(level),
        fromGui);

    private static string LevelZh(string level) => level switch
    {
        "INFO" => "信息",
        "WARN" => "警告",
        "ERROR" => "错误",
        "DEBUG" => "调试",
        _ => level,
    };

    private static Brush LevelBrush(string level) => level switch
    {
        "ERROR" => (Brush)Application.Current.FindResource("BrushDanger"),
        "WARN" => (Brush)Application.Current.FindResource("BrushWarn"),
        "DEBUG" => (Brush)Application.Current.FindResource("BrushMuted"),
        _ => (Brush)Application.Current.FindResource("BrushText"),
    };

    // ============ 过滤与分页 ============

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return; // InitializeComponent 期 IsChecked 设定先行的 guard
        _page = 1;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (LvLogs is null) return;

        bool info = ChkTypeInfo.IsChecked != false, warn = ChkTypeWarn.IsChecked != false,
             error = ChkTypeError.IsChecked != false, debug = ChkTypeDebug.IsChecked != false;
        bool srv = ChkSrcServer.IsChecked != false, gui = ChkSrcGui.IsChecked != false;
        var kw = TbKeyword?.Text?.Trim() ?? "";
        var since = CbTimeRange.SelectedIndex switch
        {
            1 => DateTime.Now.AddHours(-1),
            2 => DateTime.Now.AddHours(-24),
            _ => DateTime.MinValue,
        };
        var size = (CbPageSize.SelectedItem as ComboBoxItem)?.Content as string is { } s && int.TryParse(s, out var n) ? n : 200;

        IEnumerable<LogRow> q = _rows;
        q = q.Where(r => r.Level switch
        {
            "信息" => info,
            "警告" => warn,
            "错误" => error,
            "调试" => debug,
            _ => true, // 未知级别不吞
        });
        q = q.Where(r => r.FromGui ? gui : srv);
        if (since > DateTime.MinValue)
            q = q.Where(r => r.Raw >= since);
        if (kw.Length > 0)
            q = q.Where(r => r.Message.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);
        _filtered = q.ToList();

        var pages = Math.Max(1, (_filtered.Count + size - 1) / size);
        if (_page > pages) _page = pages;
        LvLogs.Items.Clear();
        foreach (var r in _filtered.Skip((_page - 1) * size).Take(size))
            LvLogs.Items.Add(r);
        LblPageInfo.Text = $"共 {_filtered.Count} 条  第 {_page}/{pages} 页";
        BtnFirst.IsEnabled = BtnPrev.IsEnabled = _page > 1;
        BtnNext.IsEnabled = BtnLast.IsEnabled = _page < pages;
    }

    private void BtnFirst_Click(object sender, RoutedEventArgs e) { _page = 1; ApplyFilter(); }
    private void BtnPrev_Click(object sender, RoutedEventArgs e) { if (_page > 1) { _page--; ApplyFilter(); } }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { _page++; ApplyFilter(); }
    private void BtnLast_Click(object sender, RoutedEventArgs e)
    {
        var size = CurrentSize();
        _page = Math.Max(1, (_filtered.Count + size - 1) / size);
        ApplyFilter();
    }

    private void BtnGoto_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbPageNo.Text.Trim(), out var target))
        {
            HintText.Text = "页码须为正整数";
            return;
        }
        var size = CurrentSize();
        var pages = Math.Max(1, (_filtered.Count + size - 1) / size);
        if (target < 1 || target > pages)
        {
            HintText.Text = $"页码超出范围（1~{pages}）";
            return;
        }
        HintText.Text = "";
        _page = target;
        ApplyFilter();
    }

    private int CurrentSize() =>
        (CbPageSize.SelectedItem as ComboBoxItem)?.Content as string is { } s && int.TryParse(s, out var n) ? n : 200;

    // ============ 导出 / 还原默认 / 关闭 ============

    /// <summary>另存为：当前过滤命中的全部条目（不只当前页）。全部保存：合并原始池全量。</summary>
    private void BtnSaveAs_Click(object sender, RoutedEventArgs e) => Export(_filtered, "过滤结果");
    private void BtnSaveAll_Click(object sender, RoutedEventArgs e) => Export(_rows, "全部日志");

    private void Export(IReadOnlyList<LogRow> rows, string label)
    {
        var dlg = new SaveFileDialog
        {
            Title = "保存服务器日志",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = $"HotHA-{label}-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllLines(dlg.FileName, rows.Select(r => $"{r.Time}\t{r.Level}\t{r.Source}\t{r.Message}"));
            HintText.Text = $"已导出 {rows.Count} 条 → {dlg.FileName}";
        }
        catch (Exception ex)
        {
            HintText.Text = $"导出失败：{ex.Message}";
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        ChkTypeInfo.IsChecked = ChkTypeWarn.IsChecked = ChkTypeError.IsChecked = ChkTypeDebug.IsChecked = true;
        ChkSrcServer.IsChecked = ChkSrcGui.IsChecked = true;
        CbTimeRange.SelectedIndex = 0;
        TbKeyword.Text = "";
        CbPageSize.SelectedIndex = 2; // 200
        _page = 1;
        ApplyFilter();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
