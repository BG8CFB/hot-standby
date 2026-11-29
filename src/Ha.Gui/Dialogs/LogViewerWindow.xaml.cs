using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>日志级别。</summary>
public enum LogKind { Info, Warning, Error, Debug, Operation }

/// <summary>日志查看器的一行。</summary>
public sealed record LogRow(DateTime Time, LogKind Kind, bool FromService, string Message)
{
    public string TimeText => Time.ToString("yyyy-MM-dd HH:mm:ss");

    public string LevelText => Kind switch
    {
        LogKind.Warning => "警告",
        LogKind.Error => "错误",
        LogKind.Debug => "调试",
        LogKind.Operation => "操作",
        _ => "信息",
    };

    public string SourceText => FromService ? "后台服务" : "控制台";

    /// <summary>级别文字的颜色：警告用深琥珀（规格 2/2 §5.4），不用亮黄。</summary>
    public Brush LevelBrush => Kind switch
    {
        LogKind.Warning => StaticBrushes.WarningText,
        LogKind.Error => StaticBrushes.DangerText,
        _ => StaticBrushes.TextSecondary,
    };

    public StatusTone Tone => Kind switch
    {
        LogKind.Warning => StatusTone.Warning,
        LogKind.Error => StatusTone.Danger,
        _ => StatusTone.Primary,
    };

    public StatusGlyph Glyph => Kind switch
    {
        LogKind.Warning => StatusGlyph.Alert,
        LogKind.Error => StatusGlyph.Close,
        LogKind.Debug or LogKind.Operation => StatusGlyph.None,
        _ => StatusGlyph.Info,
    };

    public Visibility IconVisibility => Kind == LogKind.Operation ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>分页锚点用的键（同一时刻、同一来源、同一内容的两行算一条）。</summary>
    public string Key => $"{Time.Ticks}|{(FromService ? 1 : 0)}|{Message}";
}

/// <summary>
/// 日志查看器（规格 2/2 §5.4）。数据是后台服务的日志尾段 + 控制台自己的操作记录与本地事件，按时间倒序合并去重。
/// 翻过页之后贴着本页第一条重切，新事件到达不会把当前页顶走（GUI-39）；服务没有运行时如实说明，只列控制台自己的记录。
/// 全部管道调用经 IControlService（异步、带超时），关窗即停。
/// </summary>
public partial class LogViewerWindow : Window
{
    private const int Tail = 2000;
    private static readonly TimeSpan KeywordDebounce = TimeSpan.FromMilliseconds(300);

    private readonly IControlService _service;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _keywordTimer;
    private readonly LogPager _pager = new(200);
    private readonly CancellationTokenSource _lifetime = new();
    private List<LogRow> _rows = new();
    private List<LogRow> _filtered = new();
    private string? _serviceDown;
    private bool _pulling;
    private bool _closed;

    public LogViewerWindow(IControlService service, int pollSeconds = 2)
    {
        InitializeComponent();
        _service = service;
        DialogSizing.FitToWorkArea(this);
        _pager.Resize(PageSize());
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(Math.Max(1, Math.Min(10, pollSeconds))) };
        _timer.Tick += async (_, _) => await PullAsync();
        _keywordTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = KeywordDebounce };
        _keywordTimer.Tick += (_, _) => { _keywordTimer.Stop(); _pager.Reset(); Render(); };
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); StatusText.Text = ""; };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Loaded += async (_, _) =>
        {
            await PullAsync();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _keywordTimer.Stop();
            _lifetime.Cancel();
        };
        UpdatePager();
    }

    /// <summary>服务没有运行时的原因；服务在线为 null。</summary>
    internal string? ServiceDownReason => _serviceDown;

    /// <summary>服务离线说明条的全文；服务在线为空串。</summary>
    internal string OfflineNote => OfflineBar.Visibility == Visibility.Visible ? OfflineText.Text : "";

    /// <summary>当前页显示的行（测试与截图用）。</summary>
    internal IReadOnlyList<LogRow> Page => LogList.Items.OfType<LogRow>().ToList();

    internal int PageNo => _pager.PageNo;

    internal int TotalCount => _filtered.Count;

    /// <summary>全部行（服务与控制台合并后的原始池）。</summary>
    internal IReadOnlyList<LogRow> All => _rows;

    private int PageSize() => (CbSize.SelectedItem as ComboBoxItem)?.Content as string is { } text && int.TryParse(text, out var size) ? size : 200;

    // ============ 拉取与合并 ============

    /// <summary>测试与截图工具用：直接给一次后台服务事件的结果，走与轮询相同的合并路径。keepPage = true 时像轮询一样保留当前页（默认回到第一页）。</summary>
    internal Task ShowAsync(PipeResult<IReadOnlyList<EventLineDto>> serviceEvents, bool keepPage = false)
    {
        Merge(serviceEvents);
        if (!keepPage) _pager.Reset();
        Render();
        return Task.CompletedTask;
    }

    private async Task PullAsync()
    {
        if (_pulling || _closed) return;
        _pulling = true;
        try
        {
            var events = await _service.GetEventsAsync(Tail, _lifetime.Token);
            if (_closed) return;
            Merge(events);
            Render();
        }
        finally
        {
            _pulling = false;
        }
    }

    private void Merge(PipeResult<IReadOnlyList<EventLineDto>> events)
    {
        var rows = new Dictionary<string, LogRow>();
        if (events.Ok && events.Value is { } serviceRows)
        {
            _serviceDown = null;
            foreach (var e in serviceRows) Add(new LogRow(e.Time, KindOf(e.Level), true, e.Message));
        }
        else if (events.Failure is { Kind: not PipeFailureKind.Canceled } failure)
        {
            // 服务没有运行：读不到后台服务的日志，只显示控制台自己的记录
            _serviceDown = failure.Service?.Explain() ?? failure.Error ?? "HotHA 服务没有运行";
        }
        foreach (var record in OperationLog.Snapshot())
            Add(new LogRow(record.Time, LogKind.Operation, false,
                $"操作记录：{record.User} {record.Action} —— {(record.Success ? "成功" : "失败")}{(string.IsNullOrEmpty(record.Detail) ? "" : "：" + record.Detail)}"));
        foreach (var (time, level, message) in GuiLocalLog.Snapshot())
            Add(new LogRow(time, KindOf(level), false, message));
        _rows = rows.Values.OrderByDescending(r => r.Time).ThenBy(r => r.FromService).ToList();

        void Add(LogRow row) => rows[row.Key] = row;
    }

    private static LogKind KindOf(string? level) => level?.ToLowerInvariant() switch
    {
        "warn" or "warning" => LogKind.Warning,
        "error" or "fatal" => LogKind.Error,
        "debug" or "trace" => LogKind.Debug,
        _ => LogKind.Info,
    };

    // ============ 筛选与分页 ============

    private bool Passes(LogRow row)
    {
        if (row.FromService ? ChkService.IsChecked != true : ChkConsole.IsChecked != true) return false;
        switch (row.Kind)
        {
            case LogKind.Info: if (ChkInfo.IsChecked != true) return false; break;
            case LogKind.Warning: if (ChkWarn.IsChecked != true) return false; break;
            case LogKind.Error: if (ChkError.IsChecked != true) return false; break;
            case LogKind.Debug: if (ChkDebug.IsChecked != true) return false; break;
        }
        var since = CbRange.SelectedIndex switch
        {
            1 => DateTime.Now.AddHours(-1),
            2 => DateTime.Now.AddHours(-24),
            _ => DateTime.MinValue,
        };
        if (row.Time < since) return false;
        var keyword = TbKeyword.Text.Trim();
        return keyword.Length == 0 || row.Message.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void Render()
    {
        _filtered = _rows.Where(Passes).ToList();
        var selectedKey = (LogList.SelectedItem as LogRow)?.Key;
        var page = _pager.Slice(_filtered, r => r.Key);
        // 整体换成新一批行对象：原来选中的那一行还在就重新选中，刷新不打断阅读
        LogList.ItemsSource = page;
        if (selectedKey is not null && page.FirstOrDefault(r => r.Key == selectedKey) is { } again) LogList.SelectedItem = again;

        OfflineBar.Visibility = _serviceDown is null ? Visibility.Collapsed : Visibility.Visible;
        OfflineText.Text = "无法读取后台服务的日志：" + _serviceDown + "。这里只显示控制台自己的操作记录。";
        ListEmpty.Visibility = page.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (page.Count == 0)
        {
            ListEmpty.Title = _rows.Count == 0 ? "还没有日志" : "没有符合条件的日志";
            ListEmpty.Hint = _rows.Count == 0 ? "后台服务与控制台产生记录后会出现在这里" : "放宽筛选条件，或点「重置筛选」";
        }
        UpdatePager();
    }

    private void UpdatePager()
    {
        var pages = _pager.PageCount;
        PageInfo.Text = $"共 {_filtered.Count} 条 · 第 {_pager.PageNo} / {pages} 页";
        BtnFirst.IsEnabled = BtnPrev.IsEnabled = !_pager.Newest;
        BtnNext.IsEnabled = BtnLast.IsEnabled = _pager.PageNo < pages;
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        _pager.Reset();
        _pager.Resize(PageSize());
        Render();
    }

    private void TbKeyword_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        // 关键字输入停顿 300 毫秒再筛
        _keywordTimer.Stop();
        _keywordTimer.Start();
    }

    private void BtnFirst_Click(object sender, RoutedEventArgs e) { _pager.First(); Render(); }
    private void BtnPrev_Click(object sender, RoutedEventArgs e) { _pager.Prev(); Render(); }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { _pager.Next(); Render(); }
    private void BtnLast_Click(object sender, RoutedEventArgs e) { _pager.Last(); Render(); }

    private void TbPageNo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        GoToPage();
    }

    private void BtnGoto_Click(object sender, RoutedEventArgs e) => GoToPage();

    private void GoToPage()
    {
        HintText.Text = !int.TryParse(TbPageNo.Text.Trim(), out var target) || target < 1
            ? "请输入从 1 开始的页码"
            : !_pager.GoToPage(target) ? $"页码超出范围（1 到 {_pager.PageCount}）" : "";
        Render();
    }

    // ============ 导出 / 重置 / 关闭 ============

    private void Export(IReadOnlyList<LogRow> rows, string label)
    {
        if (rows.Count == 0)
        {
            StatusText.Text = "没有可导出的日志";
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存日志",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = $"HotHA-日志-{label}-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            // 与事件页的导出同一格式（UTF-8 带 BOM、制表符分隔）
            var text = new StringBuilder();
            text.AppendLine("时间\t级别\t来源\t内容");
            foreach (var row in rows.OrderBy(r => r.Time))
                text.Append(row.TimeText).Append('\t').Append(row.LevelText).Append('\t').Append(row.SourceText).Append('\t')
                    .Append(row.Message.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')).AppendLine();
            System.IO.File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"已导出 {rows.Count} 条";
            _statusTimer.Start();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            StatusText.Text = "导出失败：无法写入这个文件";
        }
    }

    private void BtnSaveAs_Click(object sender, RoutedEventArgs e) => Export(_filtered, "筛选结果");
    private void BtnSaveAll_Click(object sender, RoutedEventArgs e) => Export(_rows, "全部");

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        ChkInfo.IsChecked = ChkWarn.IsChecked = ChkError.IsChecked = ChkService.IsChecked = ChkConsole.IsChecked = true;
        ChkDebug.IsChecked = false;
        CbRange.SelectedIndex = 0;
        CbSize.SelectedIndex = 1;
        TbKeyword.Text = "";
        HintText.Text = "";
        _pager.Reset();
        Render();
    }

    private void LogList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LogList.SelectedItem is not LogRow row) return;
        try
        {
            // 双击复制这一条的完整内容（列表里的内容列是省略显示的）
            Clipboard.SetText(row.Message);
            StatusText.Text = "已复制这条日志的完整内容";
            _statusTimer.Start();
        }
        catch
        {
            StatusText.Text = "剪贴板正被其他程序占用，请稍后再试";
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
