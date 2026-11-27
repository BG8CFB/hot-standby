using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ② 步：环境检查（13 项，填了对端地址时追加「与对端的连通性」）。进入本步自动开始；
/// 结果以服务与本机的真实探测为准，阻断项带处理办法。检查中与检查结论都显示在表格上方的状态行里，
/// 页面自己显示进度，底部按钮栏不再重复提示。
/// </summary>
public partial class PreflightStep : WizardPage
{
    private PreflightItem?[] _items = Array.Empty<PreflightItem?>();
    private readonly List<PreflightRowView> _rows = new();
    private CancellationTokenSource? _run;
    private int _version;
    private string? _checkedForPeer;

    public override WizardStep Step => WizardStep.Preflight;

    private const string FullDescription = "自动进行，约 10 秒。标红的项目需要先解决。";

    /// <summary>页面高度低于这个值时收起说明文字：最小尺寸加上编辑模式的提示带时，14 行要靠这两行的高度才放得下。</summary>
    private const double CompactBelow = 470;

    public PreflightStep()
    {
        InitializeComponent();
    }

    public bool IsChecking => _run is not null;
    public override bool IsBusy => IsChecking;
    public override string BusyHint => "";

    /// <summary>检查是否已完整跑过一遍（再次进入时不必自动重跑）。</summary>
    public bool Completed => _run is null && _items.Length > 0 && _items.All(i => i is not null);

    public int BlockerCount => _items.Count(i => i?.IsBlocker == true);
    public int WarningCount => _items.Count(i => i is { IsBlocker: false, Level: PreflightLevel.Warn });

    /// <summary>最近一轮检查的结果（测试与截图工具读取）。</summary>
    internal IReadOnlyList<PreflightItem?> Items => _items.ToList();

    /// <summary>状态行当前显示的文字（测试读取）。</summary>
    internal string StatusText => SummaryText.Text;

    public override Task EnterAsync()
    {
        // 首次进入自动检查；之后只在上一轮没跑完、或对端地址变了（检查项集合不同）时重跑
        var peer = State.PeerHeartbeatAddress.Trim();
        if (Completed && _checkedForPeer == peer) return Task.CompletedTask;
        return RunCheckAsync();
    }

    /// <summary>跑一轮环境检查（进入本步、「重新检查」与测试都走这里）。</summary>
    internal Task RunCheckAsync() => RunAsync();

    private async Task RunAsync()
    {
        _run?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Host.Lifetime);
        _run = cts;
        var version = ++_version;
        var peer = State.PeerHeartbeatAddress.Trim();
        _checkedForPeer = peer;
        var ctx = new PreflightContext(State.Existing, State.HeartbeatIp, peer);
        var names = WizardPreflight.ItemNames(ctx);
        _items = new PreflightItem?[names.Count];
        _rows.Clear();
        foreach (var name in names) _rows.Add(new PreflightRowView(name, null));
        Bind();
        ShowProgress();
        BtnRecheck.IsEnabled = false;
        Host.RefreshBar();
        try
        {
            await WizardPreflight.RunAsync(Host.Service, Host.Probes, ctx, (index, item) =>
            {
                if (version != _version) return;
                _items[index] = item;
                _rows[index] = new PreflightRowView(names[index], item);
                Bind();
                ProgressText.Text = $"正在检查 {_items.Count(i => i is not null)}/{names.Count}…";
            }, cts.Token);
            if (version != _version) return;
            ShowSummary(names.Count);
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭：没有界面要更新
        }
        finally
        {
            if (version == _version)
            {
                _run = null;
                BtnRecheck.IsEnabled = true;
                Host.RefreshBar();
            }
        }
    }

    private void ShowProgress()
    {
        StatusRow.Background = Brushes.Transparent;
        ProgressRow.Visibility = Visibility.Visible;
        SummaryRow.Visibility = Visibility.Collapsed;
        ProgressText.Text = $"正在检查 0/{_items.Length}…";
    }

    private void ShowSummary(int total)
    {
        var blockers = BlockerCount;
        var warnings = WarningCount;
        ProgressRow.Visibility = Visibility.Collapsed;
        SummaryRow.Visibility = Visibility.Visible;
        StatusRow.Background = Brushes.Transparent;
        SummaryIcon.Visibility = Visibility.Visible;
        if (blockers > 0)
        {
            SummaryText.Text = $"{total} 项检查完成：{blockers} 项必须解决" + (warnings > 0 ? $"，{warnings} 项需要注意" : "");
            SummaryIcon.Tone = StatusTone.Danger;
            SummaryIcon.Glyph = StatusGlyph.Alert;
            SummaryText.Foreground = StaticBrushes.DangerText;
        }
        else if (warnings > 0)
        {
            SummaryText.Text = $"{total} 项检查完成：{warnings} 项需要注意，其余通过";
            SummaryIcon.Tone = StatusTone.Warning;
            SummaryIcon.Glyph = StatusGlyph.Alert;
            SummaryText.Foreground = StaticBrushes.WarningText;
        }
        else
        {
            SummaryText.Text = $"{total} 项检查全部通过";
            SummaryIcon.Tone = StatusTone.Success;
            SummaryIcon.Glyph = StatusGlyph.Check;
            SummaryText.Foreground = StaticBrushes.SuccessText;
        }
    }

    private void Bind()
    {
        // 行数在 14 以内：整表重建比给每行做属性通知更直接
        List.ItemsSource = null;
        List.ItemsSource = _rows;
    }

    public override Task<bool> AdvanceAsync()
    {
        if (IsChecking)
        {
            ShowBlockBar("检查还没有完成，请稍候。");
            return Task.FromResult(false);
        }
        if (BlockerCount > 0)
        {
            ShowBlockBar($"还有 {BlockerCount} 项必须解决，请按说明处理后重新检查。");
            var first = _rows.FindIndex(r => r.IsBlocker);
            if (first >= 0) List.ScrollIntoView(_rows[first]);
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }

    /// <summary>状态行变成红条：不另加一行，表格的可视高度不变。</summary>
    private void ShowBlockBar(string text)
    {
        StatusRow.Background = StaticBrushes.DangerLight;
        ProgressRow.Visibility = Visibility.Collapsed;
        SummaryRow.Visibility = Visibility.Visible;
        SummaryIcon.Visibility = Visibility.Visible;
        SummaryIcon.Tone = StatusTone.Danger;
        SummaryIcon.Glyph = StatusGlyph.Alert;
        SummaryText.Text = text;
        SummaryText.Foreground = StaticBrushes.DangerText;
    }

    private async void BtnRecheck_Click(object sender, RoutedEventArgs e) => await GuardAsync(RunAsync, "环境检查");

    /// <summary>页面变矮（窗口缩到最小尺寸、或编辑模式多出提示带）时收起说明文字，把高度让给结果表（规格 1/2 §4.0）。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Header is null) return; // 构造期 XAML 里的初值触发的事件
        Header.Description = ActualHeight < CompactBelow ? "" : FullDescription;
    }
}
