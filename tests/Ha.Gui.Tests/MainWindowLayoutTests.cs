using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 主窗口的布局验收（规格 2/2 §11）：三种显示配置下没有横向滚动条、徽标与一句话状态取自状态目录、
/// 对端卡不出现「本机持有」、界面文字不出现内部名词、每个窗口最多一个主色实心按钮。
/// 状态经假的管道通道走真实刷新路径渲染。
/// </summary>
public class MainWindowLayoutTests
{
    public static IEnumerable<object[]> DisplayCases() =>
        from state in States.All
        from display in States.Displays
        select new object[] { state, display.Name, display.Width, display.Height };

    public static IEnumerable<object[]> StateCases() => States.All.Select(s => new object[] { s });

    private static void With(string state, double width, double height, Action<Scenario> body)
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, state);
            Tree.Layout(scenario.Window, width, height);
            body(scenario);
        });
    }

    private static void ForEachPage(MainWindow window, Action<PageKind> body)
    {
        foreach (var page in StatesPages())
        {
            window.Navigate(page);
            window.UpdateLayout();
            StaContext.Pump();
            window.UpdateLayout();
            body(page);
        }
    }

    private static IEnumerable<PageKind> StatesPages() => new[] { PageKind.Overview, PageKind.Tasks, PageKind.Events, PageKind.Settings };

    [Theory]
    [MemberData(nameof(DisplayCases))]
    public void 三种显示配置下所有滚动区都没有横向滚动条(string state, string display, double width, double height)
    {
        With(state, width, height, scenario =>
        {
            var window = scenario.Window;
            Assert.True(window.ActualWidth > 0 && window.ActualHeight > 0, "窗口没有参与布局");
            var checkedPages = 0;
            ForEachPage(window, page =>
            {
                var viewers = Tree.Of<ScrollViewer>(window).ToList();
                foreach (var viewer in viewers)
                    Assert.True(viewer.ScrollableWidth == 0, $"{state} / {display} / {page}：滚动区出现横向滚动（可滚动宽度 {viewer.ScrollableWidth}）");
                checkedPages++;
            });
            Assert.Equal(4, checkedPages);
        });
    }

    [Theory]
    [MemberData(nameof(StateCases))]
    public void 每种状态下命令栏徽标与一句话状态非空且取自状态目录(string state)
    {
        With(state, 1366, 728, scenario =>
        {
            var badge = StaContext.Invoke(() => Field<StatusBadge>(scenario.Window, "CmdBadge"));
            var summary = Field<TextBlock>(scenario.Window, "CmdSummary");
            Assert.False(string.IsNullOrWhiteSpace(badge.Text), $"{state}：徽标文字为空");
            Assert.Contains(badge.Text, ClusterStatusMapper.CatalogBadgeTexts.Concat(new[] { "未保护·尚未接管", "未保护·虚拟 IP 未绑定", "未保护·已被网络隔离" }));
            Assert.False(string.IsNullOrWhiteSpace(summary.Text), $"{state}：一句话状态为空");
            Assert.True(summary.ActualWidth > 50, $"{state}：一句话状态被挤没了");
            Assert.NotEqual(StatusGlyph.None, badge.Glyph);   // 颜色必须配图标
        });
    }

    [Theory]
    [MemberData(nameof(StateCases))]
    public void 注入状态后界面文字不出现内部名词(string state)
    {
        With(state, 1366, 728, scenario =>
        {
            var window = scenario.Window;
            // 节点详情与任务参数是折叠区，展开后再查（收起的折叠区没有参与布局，不在可视化树里）
            Field<OverviewPage>(window, "_overview").SelfCard.ShowDetails(true);
            Field<OverviewPage>(window, "_overview").PeerCard.ShowDetails(true);
            var texts = new List<string>();
            ForEachPage(window, page => texts.AddRange(Tree.Texts(window)));
            texts.AddRange(Field<ContextMenu>(window, "_moreMenu").Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? ""));
            texts.AddRange(Field<ContextMenu>(window, "_switchMenu").Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? ""));
            texts.AddRange(Tree.Of<Button>(window).Select(b => b.ToolTip as string ?? ""));
            texts.Add(Field<DropDownButton>(window, "MoreButton").ToolTip as string ?? "");

            foreach (var text in texts.Where(t => t.Length > 0))
            {
                Assert.False(Regex.IsMatch(text, @"\b(Primary|Standby|Negotiating|PendingPair|CaughtUp|Idle|Paused|Syncing|Error)\b"), $"{state}：出现英文枚举名「{text}」");
                foreach (var word in ClusterStatusMapperTests.BannedWords)
                    Assert.False(text.Contains(word, StringComparison.Ordinal), $"{state}：出现禁用词「{word}」：{text}");
            }
        });
    }

    [Theory]
    [MemberData(nameof(StateCases))]
    public void 每个窗口最多一个主色实心按钮(string state)
    {
        With(state, 1366, 728, scenario =>
        {
            ForEachPage(scenario.Window, page =>
            {
                var count = Tree.PrimarySolidButtonCount(scenario.Window);
                Assert.True(count <= 1, $"{state} / {page}：主色实心按钮有 {count} 个");
            });
        });
    }

    [Theory]
    [MemberData(nameof(StateCases))]
    public void 断点规则_窄窗口导航收成图标栏且任务详情移到下方(string state)
    {
        With(state, 1366, 728, scenario =>
        {
            var window = scenario.Window;
            var nav = Field<Border>(window, "NavHost");
            Assert.Equal(160, nav.Width);
            Assert.False(NavRail.GetIsRail(nav));
            var tasks = Field<TasksPage>(window, "_tasks");
            var detail = Field<Border>(tasks, "DetailPanel");
            Assert.Equal(2, Grid.GetColumn(detail));
            Assert.Equal(0, Grid.GetRow(detail));

            Tree.Layout(window, 1024, 728);
            Assert.Equal(48, nav.Width);
            Assert.True(NavRail.GetIsRail(nav));
            Assert.Equal(0, Grid.GetColumn(detail));
            Assert.Equal(2, Grid.GetRow(detail));
            Assert.Equal(240, detail.Height);

            // 图标栏形态下导航名称只在工具提示里可见：四项都带名称
            var navNames = Tree.Of<System.Windows.Controls.RadioButton>(nav).Select(b => b.ToolTip as string ?? "").ToList();
            Assert.Equal(4, navNames.Count);
            Assert.All(navNames, tip => Assert.Contains("：", tip));
            Assert.Contains(navNames, tip => tip.StartsWith("概览："));
        });
    }

    [Fact]
    public void 主节点视图下对端节点卡不出现本机持有()
    {
        With("保护中", 1366, 728, scenario =>
        {
            var overview = Field<OverviewPage>(scenario.Window, "_overview");
            var peerTexts = Tree.Texts(overview.PeerCard);
            Assert.Contains(peerTexts, t => t == "未持有虚拟 IP");
            Assert.DoesNotContain(peerTexts, t => t.Contains("本机持有") || t.Contains("对端持有"));
            var selfTexts = Tree.Texts(overview.SelfCard);
            Assert.Contains(selfTexts, t => t == "持有虚拟 IP 192.168.1.250");
            Assert.DoesNotContain(selfTexts, t => t.Contains("本机持有"));
        });
    }

    [Fact]
    public void 概览页有四个指标_两张节点卡_链路带_最近事件()
    {
        With("保护中", 1366, 728, scenario =>
        {
            var overview = Field<OverviewPage>(scenario.Window, "_overview");
            var metrics = Tree.Of<MetricCard>(overview).Select(m => m.Title).ToList();
            Assert.Equal(new[] { "心跳", "同步延迟", "队列积压", "见证" }, metrics);
            Assert.Single(Tree.Of<LinkBand>(overview));
            var texts = Tree.Texts(overview);
            Assert.Contains(texts, t => t == "HA-A");
            Assert.Contains(texts, t => t == "HA-B");
            Assert.Contains(texts, t => t == "心跳正常");
            Assert.Contains(texts, t => t == "最近事件");
            Assert.Contains(texts, t => t.Contains("心跳正常：对端"));
        });
    }

    [Fact]
    public void 服务连不上时出现红色告警条_写明原因与办法_并有诊断与重试按钮()
    {
        With("服务未运行", 1366, 728, scenario =>
        {
            var window = scenario.Window;
            var bar = Field<AlertBar>(window, "AlertBar");
            Assert.Equal(Visibility.Visible, bar.Visibility);
            Assert.Same(StaticBrushes.DangerLight, bar.Background);
            var texts = Tree.Texts(bar);
            var line = texts.Single(t => t.Contains("本机没有安装 HotHA 服务"));
            Assert.Contains("请先安装 HotHA", line);                 // 三段式：原因与办法写在同一行
            Assert.Contains(texts, t => t == "连不上 HotHA 服务");
            // 「诊断 / 重试」在命令栏里（规格 1/2 §3.1），告警条只写原因与办法、不重复放按钮
            var commands = Field<StackPanel>(window, "_offlineCommands");
            var buttons = Tree.Of<Button>(commands).Select(b => b.Content as string).ToList();
            Assert.Contains("诊断", buttons);
            Assert.Contains("重试", buttons);
            Assert.Empty(Tree.Of<Button>(bar));
            Assert.Equal(Visibility.Collapsed, Field<StackPanel>(window, "_normalCommands").Visibility);
            Assert.Equal("未保护·服务未运行", Field<StatusBadge>(window, "CmdBadge").Text);
            Assert.Contains(Tree.Texts(window), t => t == "无法连接本机 HotHA 服务，保护状态未知");
        });
    }

    [Fact]
    public void 未配置时提供配置集群入口_事件页与任务页显示空状态说明()
    {
        With("未配置", 1366, 728, scenario =>
        {
            var window = scenario.Window;
            var bar = Field<AlertBar>(window, "AlertBar");
            Assert.Equal(Visibility.Visible, bar.Visibility);
            Assert.Contains(Tree.Of<Button>(bar).Select(b => b.Content as string), t => t == "配置集群");

            window.Navigate(PageKind.Events);
            window.UpdateLayout();
            Assert.Contains(Tree.Texts(window), t => t == "还没有事件");

            window.Navigate(PageKind.Tasks);
            window.UpdateLayout();
            Assert.Contains(Tree.Texts(window), t => t == "还没有配置集群");
        });
    }

    [Fact]
    public void 窄高度下指标卡压成单行_告警条占位后先压缩最近事件()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, "需要注意");
            var window = scenario.Window;
            var overview = Field<OverviewPage>(window, "_overview");

            Tree.Layout(window, 1366, 728);
            var metrics = Tree.Of<MetricCard>(overview).ToList();
            Assert.Equal(4, metrics.Count);
            Assert.All(metrics, m => Assert.False(m.Compact));

            Tree.Layout(window, 1366, 640);
            Assert.All(metrics, m => Assert.True(m.Compact));
            var events = Field<Border>(overview, "EventsCard");
            Assert.True(events.ActualHeight >= 64, $"最近事件区被压没（{events.ActualHeight}）");
            Assert.True(events.TranslatePoint(new Point(0, events.ActualHeight), window).Y <= window.ActualHeight - 28 + 0.5,
                "最近事件区伸出内容区");
        });
    }

    [Fact]
    public void 切换两个节点的显示位置后链路箭头随之翻转()
    {
        With("保护中", 1366, 728, scenario =>
        {
            var overview = Field<OverviewPage>(scenario.Window, "_overview");
            Assert.True(overview.SelfOnLeft);
            var band = Tree.Of<LinkBand>(overview).First();
            var captionBefore = band.ToolTip as string;
            Field<Button>(overview, "SwapButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            StaContext.Pump();
            Assert.False(overview.SelfOnLeft);
            Assert.Equal(captionBefore, band.ToolTip as string);   // 数据流向不随显示位置改变
        });
    }

    private static T Field<T>(object obj, string name)
    {
        var f = obj.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {name} 不存在（XAML 与 code-behind 是否同步改名？）");
        return (T)(f.GetValue(obj) ?? throw new InvalidOperationException($"字段 {name} 为 null"));
    }
}
