using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 概览页：集群指标 + 两张节点卡 + 链路带 + 最近事件。全部内容由 ClusterStatusMapper 的结果驱动；
/// 「交换节点位置」只调换两张卡的左右位置，链路带的数据箭头随之翻转。
/// </summary>
public partial class OverviewPage : UserControl
{
    private const double RowHeight = 28;
    private const int MaxRecentRows = 5;

    private readonly IShell _shell;
    private readonly List<MetricCard> _metrics = new();
    private readonly LinkBand _link = new();
    private LinkView _currentLink = new("心跳未建立", "没有同步任务", StatusTone.Muted, true, "", StatusTone.Muted);
    private IReadOnlyList<EventItem> _recent = Array.Empty<EventItem>();
    private int _totalEvents;
    private int _recentCapacity = -1;   // 最近事件区放得下几行；-1 = 还没量过尺寸

    /// <summary>本机卡是否在左侧（「交换节点位置」只改显示）。</summary>
    public bool SelfOnLeft { get; private set; } = true;

    /// <summary>本机卡。</summary>
    public NodeCard SelfCard { get; }

    /// <summary>对端卡。</summary>
    public NodeCard PeerCard { get; }

    public OverviewPage(IShell shell)
    {
        InitializeComponent();
        _shell = shell;

        // 四张指标卡：对象复用，每轮只改文字，不重建
        for (var i = 0; i < 4; i++)
        {
            var card = new MetricCard { Margin = new Thickness(8) };
            _metrics.Add(card);
            MetricsHost.Children.Add(card);
        }

        SelfCard = new NodeCard(isSelf: true);
        PeerCard = new NodeCard(isSelf: false);
        ArrangeCards();
        CardsRow.Children.Add(_link);
        Grid.SetColumn(_link, 2);

        Root.SizeChanged += (_, _) => UpdateCompact();

        // 右键菜单（规格 1/2 §2.3）：诊断 / 日志 / 资源监控与命令栏共用同一批命令对象
        SelfCard.ContextMenu = BuildCardMenu(self: true);
        PeerCard.ContextMenu = BuildCardMenu(self: false);
    }

    private void ArrangeCards()
    {
        CardsRow.Children.Remove(SelfCard);
        CardsRow.Children.Remove(PeerCard);
        var left = SelfOnLeft ? SelfCard : PeerCard;
        var right = SelfOnLeft ? PeerCard : SelfCard;
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 4);
        CardsRow.Children.Add(left);
        CardsRow.Children.Add(right);
        _link.Apply(_currentLink, SelfOnLeft);
    }

    /// <summary>按映射结果刷新指标、节点卡与链路带。</summary>
    public void Apply(ClusterViewState view)
    {
        SelfCard.Apply(view.Self);
        PeerCard.Apply(view.Peer);
        _currentLink = view.Link;
        _link.Apply(view.Link, SelfOnLeft);

        for (var i = 0; i < _metrics.Count; i++)
        {
            var card = _metrics[i];
            if (i >= view.Metrics.Count)
            {
                card.Visibility = Visibility.Collapsed;
                continue;
            }
            var m = view.Metrics[i];
            card.Title = m.Title;
            card.Value = m.Value;
            card.Sub = m.Sub;
            card.Tone = m.Tone;
            card.Icon = TryFindResource(m.IconKey) as Geometry;
        }
    }

    /// <summary>内容区（已扣除 16 的外边距）放得下「四张指标卡 + 节点区 + 两行事件」所需的高度。</summary>
    private const double NormalContentHeight = 472;

    private bool _forceCompact;

    /// <summary>
    /// 指标卡压成单行（只留数值）：主窗口在高度 ≤700 时要求压缩（ForceCompact）；
    /// 内容区自己放不下完整布局时也会自动压缩（告警条占位后的规则）。
    /// </summary>
    public void SetCompactMetrics(bool compact)
    {
        _forceCompact = compact;
        UpdateCompact();
    }

    private void UpdateCompact()
    {
        var compact = _forceCompact || (Root.ActualHeight > 0 && Root.ActualHeight < NormalContentHeight);
        foreach (var m in _metrics) m.Compact = compact;
    }

    /// <summary>主窗口每轮把最近的事件送进来（已按时间倒序）。量过尺寸后才渲染。</summary>
    public void SetRecent(IReadOnlyList<EventItem> recent, int totalEvents)
    {
        _recent = recent;
        _totalEvents = totalEvents;
        if (_recentCapacity >= 0) RenderRecent();
    }

    /// <summary>最近事件：按可用高度显示 1–5 行；放不下两行时折成一行「最新一条 · 查看全部」。</summary>
    private void RenderRecent()
    {
        RecentList.Children.Clear();
        CompactLine.Children.Clear();

        if (_recentCapacity >= 2)
        {
            var rows = Math.Min(Math.Min(_recentCapacity, MaxRecentRows), _recent.Count);
            for (var i = 0; i < rows; i++) RecentList.Children.Add(EventRow(_recent[i]));
            RecentScroll.Visibility = rows > 0 ? Visibility.Visible : Visibility.Collapsed;
            RecentScroll.MaxHeight = rows * RowHeight;
            RecentEmpty.Visibility = rows > 0 ? Visibility.Collapsed : Visibility.Visible;
            RecentEmpty.Title = _shell.View?.ServiceUp == false ? "读不到事件" : "还没有事件";
            RecentEmpty.Hint = _shell.View?.ServiceUp == false ? "HotHA 服务没有运行" : "集群运行过程中产生的消息会出现在这里";
            CompactLine.Visibility = Visibility.Collapsed;
            MoreLink.Text = _totalEvents > rows ? $"查看全部事件（共 {_totalEvents} 条） ›" : "查看全部事件 ›";
            return;
        }

        // 单行形态
        RecentScroll.Visibility = Visibility.Collapsed;
        RecentEmpty.Visibility = Visibility.Collapsed;
        CompactLine.Visibility = Visibility.Visible;
        if (_recent.Count > 0)
        {
            var latest = _recent[0];
            CompactLine.Children.Add(new StatusIcon
            {
                Tone = latest.Tone, Glyph = latest.Glyph, Diameter = 16, VerticalAlignment = VerticalAlignment.Center,
            });
            CompactLine.Children.Add(new TextBlock
            {
                Text = ShortTime(latest.Time), FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0),
            });
            var message = new TextBlock
            {
                Text = latest.Message, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = latest.Message,
            };
            // 给右侧的「查看全部」留位置：消息最宽到卡片宽度的一半
            message.MaxWidth = Math.Max(160, EventsCard.ActualWidth / 2);
            CompactLine.Children.Add(message);
            MoreLink.Text = $"最近 {Math.Min(_totalEvents, MaxRecentRows)} 条事件 · 查看全部（共 {_totalEvents} 条） ›";
        }
        else
        {
            CompactLine.Children.Add(new TextBlock
            {
                Text = _shell.View?.ServiceUp == false ? "HotHA 服务没有运行，读不到事件" : "还没有事件",
                FontSize = Tokens.FontBody, Foreground = StaticBrushes.TextSecondary, VerticalAlignment = VerticalAlignment.Center,
            });
            MoreLink.Text = "查看全部事件 ›";
        }
    }

    private static string ShortTime(DateTime t) => t.Date == DateTime.Today ? t.ToString("HH:mm:ss") : t.ToString("MM-dd HH:mm");

    /// <summary>最近事件的一行：级别图标 + 时间 + 内容（级别图标 + 文字，不只靠颜色）。</summary>
    public static Grid EventRow(EventItem e)
    {
        var grid = new Grid { Height = RowHeight };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new StatusIcon { Tone = e.Tone, Glyph = e.Glyph, Diameter = 16, VerticalAlignment = VerticalAlignment.Center });
        var time = new TextBlock
        {
            Text = ShortTime(e.Time), FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(time, 1);
        grid.Children.Add(time);
        var message = new TextBlock
        {
            Text = e.Message, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = e.Message,
        };
        Grid.SetColumn(message, 2);
        grid.Children.Add(message);
        return grid;
    }

    private void EventsCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 可用高度 = 卡片高度 − 上下内边距 − 标题行
        var capacity = (int)Math.Floor((EventsCard.ActualHeight - 20 - 24) / RowHeight);
        if (capacity == _recentCapacity) return;
        _recentCapacity = capacity;
        RenderRecent();
    }

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        SelfOnLeft = !SelfOnLeft;
        ArrangeCards();
    }

    private void MoreLink_Click(object sender, MouseButtonEventArgs e) => _shell.Navigate(PageKind.Events);

    private ContextMenu BuildCardMenu(bool self)
    {
        var menu = new ContextMenu();
        var card = self ? SelfCard : PeerCard;
        menu.Items.Add(MakeMenuItem("详情", new RelayCommand(() => card.ShowDetails(!card.DetailsVisible))));
        if (self)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeMenuItem("连接诊断", _shell.Commands.Diagnose));
            menu.Items.Add(MakeMenuItem("打开日志", _shell.Commands.OpenLogs));
            menu.Items.Add(MakeMenuItem("资源监控", _shell.Commands.OpenResourceMonitor));
        }
        return menu;
    }

    private static MenuItem MakeMenuItem(string header, ICommand? command) => new() { Header = header, Command = command };
}
