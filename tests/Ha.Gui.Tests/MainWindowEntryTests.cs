using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 主窗口上的其余逻辑缺陷回归与「现有功能入口全部可达」（规格 1/2 §2.3 映射表）：
/// GUI-09 断连后不用陈旧快照、GUI-10 选中任务行出详情、GUI-14 离线时操作记录仍进事件页、
/// GUI-29 维护按钮文字随状态、GUI-38 链路带区分同步中与已同步、GUI-43 托盘与菜单同一个退出确认。
/// </summary>
public class MainWindowEntryTests
{
    private static T Field<T>(object obj, string name) =>
        (T)(obj.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(obj)
            ?? throw new InvalidOperationException($"字段 {name} 为 null"));

    private static void With(string state, Action<Scenario> body)
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, state);
            Tree.Layout(scenario.Window, 1366, 728);
            body(scenario);
        });
    }

    // ============ GUI-09 ============

    [Fact]
    public void 服务断连后节点卡回到读不到状态_不再用断连前的快照重画()
    {
        With("保护中", scenario =>
        {
            var window = scenario.Window;
            var overview = Field<OverviewPage>(window, "_overview");
            Assert.Equal("主节点", overview.SelfCard.Current!.RoleText);
            Assert.Equal("备节点", overview.PeerCard.Current!.RoleText);

            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Fail(
                new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
            StaContext.InvokeAsync(() => window.RefreshNowAsync());
            StaContext.InvokeAsync(() => window.RefreshNowAsync());   // 旧实现第二轮会用陈旧快照复位

            Assert.Equal("暂时读不到状态", overview.SelfCard.Current.ConditionText);
            Assert.False(overview.SelfCard.Current.RoleVisible);       // 读不到状态时不冒充主节点
            Assert.False(overview.PeerCard.Current.RoleVisible);       // 也不冒充备节点
            Assert.Contains("状态未知", overview.SelfCard.Current.VipText);
            Assert.True(overview.SelfCard.Current.Dim);
            Assert.Equal("未保护·服务未运行", window.View!.BadgeText);
            Assert.Null(overview.PeerCard.Current.Cpu);                 // 判死前的陈旧占用率不再显示
        });
    }

    // ============ GUI-10 ============

    [Fact]
    public void 点选任务行即显示详情与操作_不再依赖右键或左树()
    {
        With("需要注意", scenario =>
        {
            var window = scenario.Window;
            window.Navigate(PageKind.Tasks);
            window.UpdateLayout();
            StaContext.Pump();
            var tasks = Field<TasksPage>(window, "_tasks");
            var list = Field<ListBox>(tasks, "TaskList");
            var row = list.Items.OfType<JobView>().First(j => j.Id == "mysql-biz");
            list.SelectedItem = row;
            StaContext.Pump();

            Assert.Equal("mysql-biz", tasks.SelectedJobId);
            var texts = Tree.Texts(Field<Border>(tasks, "DetailPanel"));
            Assert.Contains("MySQL数据同步", texts);
            Assert.Contains("同步中断", texts);
            Assert.Contains("需要人工处理", texts);
            Assert.Contains("复制", texts);                        // 最后错误全文可复制
            Assert.Contains("完全重新同步", texts);
            Assert.Contains("校验数据", texts);
            // 参数只读：折叠区展开后才在可视化树里
            var fold = Tree.Of<Expander>(Field<Border>(tasks, "DetailPanel")).Single();
            Assert.False(fold.IsExpanded);
            fold.IsExpanded = true;
            window.UpdateLayout();
            StaContext.Pump();
            Assert.Contains(Tree.Texts(Field<Border>(tasks, "DetailPanel")), t => t == "127.0.0.1:3306");

            // 换选另一行，详情随之切换
            list.SelectedItem = list.Items.OfType<JobView>().First(j => j.Id == "pg-biz");
            StaContext.Pump();
            Assert.Equal("pg-biz", tasks.SelectedJobId);
            Assert.Contains(Tree.Texts(Field<Border>(tasks, "DetailPanel")), t => t == "PostgreSQL数据同步");
        });
    }

    // ============ GUI-14 ============

    [Fact]
    public void 服务离线时控制台的操作记录与本地事件仍进事件页()
    {
        using var scenario = new Scenario();
        using var answered = new Answered();
        StaContext.InvokeAsync(async () =>
        {
            States.Apply(scenario, "保护中");
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Fail(
                new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
            await scenario.Window.RefreshNowAsync();

            // 服务连不上 → 走本机落盘；这条操作记录要出现在事件页上（旧实现只在服务在线时才渲染本地留痕）
            scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz");
            // 命令链的收尾刷新含一次真正的异步跳转（配置读取在线程池上，R3G-10）：泵到这条链落地，
            // 再做一次显式刷新让事件页并入操作记录（期间 _polling 守卫会让紧跟着的刷新空跑）
            var deadline = DateTime.Now + TimeSpan.FromSeconds(5);
            while (Field<bool>(scenario.Window, "_polling") && DateTime.Now < deadline) StaContext.Pump();
            await scenario.Window.RefreshNowAsync();

            var events = Field<EventsPage>(scenario.Window, "_events");
            var visible = events.VisibleItems();
            Assert.Contains(visible, e => e.Kind == EventKind.Operation && e.Source == EventSource.Console
                && e.Message.Contains("停用同步任务") && e.Message.Contains("成功"));
            // 离线说明写在事件页底部（窗口没有上屏，直接读控件文字）
            Assert.Contains(Field<TextBlock>(events, "OfflineHint").Text, "这里只显示控制台自己的操作记录");
        });
        Assert.Contains(answered.Shown, box => box.Instruction == "已保存到本机，还没有生效。");   // 明示未生效
        Assert.False(ConfigStore.TryLoad()!.SyncJobs.First(j => j.Id == "files-biz").Enabled);       // 确实落了盘
        Assert.Empty(scenario.UnexpectedBoxes);
    }

    // ============ GUI-29 ============

    [Theory]
    [InlineData("保护中", "进入维护模式")]
    [InlineData("维护模式", "退出维护模式")]
    [InlineData("备节点", "进入维护模式")]
    public void 命令栏的维护按钮文字与本机是否处于维护一致(string state, string expected)
    {
        With(state, scenario =>
        {
            var button = Field<CommandButton>(scenario.Window, "_btnMaint");
            StaContext.Invoke(() => scenario.Window.UpdateLayout());
            Assert.Contains(Tree.Texts(button), t => t == expected);
            var menu = Field<ContextMenu>(scenario.Window, "_moreMenu");
            Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), m => (m.Header as string)?.Contains("带入") == true || (m.Header as string)?.Contains("带出") == true);
        });
    }

    // ============ GUI-38 ============

    [Fact]
    public void 链路带把同步中_待同步_已同步_同步中断分开说()
    {
        var snap = Samples.Protecting();
        var cfg = Samples.Config();
        var jobs = snap.Jobs.ToDictionary(j => j.JobId);
        var synced = ClusterStatusMapper.Map(snap, cfg, null, NicSnapshot.Empty, DateTime.Now, "HA-A").Link;
        Assert.Equal("数据已同步", synced.SyncText);
        Assert.Equal(StatusTone.Success, synced.SyncTone);

        jobs["files-biz"].State = "Syncing";
        jobs["files-biz"].InitialSyncDone = false;
        var syncing = ClusterStatusMapper.Map(snap, cfg, null, NicSnapshot.Empty, DateTime.Now, "HA-A").Link;
        Assert.Equal("同步中", syncing.SyncText);
        Assert.Equal(StatusTone.Warning, syncing.SyncTone);   // 同步中是中间态：黄色，不再绿（R3G-03）

        jobs["files-biz"].State = "Error";
        var broken = ClusterStatusMapper.Map(snap, cfg, null, NicSnapshot.Empty, DateTime.Now, "HA-A").Link;
        Assert.Equal("同步中断", broken.SyncText);
        Assert.Equal(StatusTone.Danger, broken.SyncTone);

        // 待同步（还没做初始全量同步）：中间态，不能显示成绿色「数据已同步」（R3G-03）
        jobs["files-biz"].State = "idle";
        jobs["files-biz"].InitialSyncDone = false;
        var pending = ClusterStatusMapper.Map(snap, cfg, null, NicSnapshot.Empty, DateTime.Now, "HA-A").Link;
        Assert.Equal("待同步", pending.SyncText);
        Assert.Equal(StatusTone.Warning, pending.SyncTone);
    }

    // ============ GUI-43：托盘与菜单同一个退出确认 ============

    [Fact]
    public void 退出要经过确认_确认框写明后台服务不受影响()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: false);
        StaContext.Invoke(() => scenario.Window.Commands.Exit!.Execute(null));
        var box = answered.Shown.Single();
        Assert.Equal("退出", box.Title);
        Assert.Contains("后台 HotHA 服务与集群保护不受影响", box.Supplement);
        Assert.Contains(box.Buttons!, b => b.Text == "退出" && b.Affirm);
        Assert.Contains(box.Buttons!, b => b.Text == "取消" && b.IsCancel);
    }

    [Fact]
    public void 托盘提示不再出现已已停止这类拼错的文案()
    {
        var tip = TrayTip(new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" }, null);
        Assert.DoesNotContain("已已", tip);
        Assert.Contains("未保护·引擎已停止", tip);
    }

    [Fact]
    public void 页面构造期绑定的命令引用必须已经建好()
    {
        With("保护中", scenario =>
        {
            var window = scenario.Window;
            var c = window.Commands;
            var tasks = Field<TasksPage>(window, "_tasks");
            // 回归（2026-11-29 VM 实测）：页面构造早于 BuildCommands 时，「添加任务」菜单项与
            // 「自动扫描数据库」按钮的 Command 定格为 null——WPF 对 null command 静默不执行，
            // 点击后菜单关掉但什么都不发生。Command 属性是值拷贝，必须在构造页面之前建好命令。
            var addBtn = Field<DropDownButton>(tasks, "AddButton");
            var items = addBtn.Menu!.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "文件目录", "MySQL", "PostgreSQL", "SQL Server" }, items.Select(m => m.Header as string));
            Assert.NotNull(c.AddJob);
            Assert.All(items, m => Assert.Same(c.AddJob, m.Command));
            var scanBtn = Field<System.Windows.Controls.Primitives.ButtonBase>(tasks, "ScanButton");
            Assert.NotNull(c.ScanDb);
            Assert.Same(c.ScanDb, scanBtn.Command);

            // 同一构造顺序下受害的还有：任务详情区的 9 个操作按钮、总览页节点卡的右键菜单。
            // Assert.Same(null, null) 会通过，所以先断言命令本身非 null，再断言控件真的接到了它。
            var actionButtons = Field<System.Collections.Generic.List<CommandButton>>(tasks, "_actionButtons");
            Assert.Equal(9, actionButtons.Count);
            System.Windows.Input.ICommand?[] detailCommands = { c.EditJob, c.VerifyJob, c.StopVerify, c.PauseJob, c.ResumeJob, c.ToggleJobEnabled, c.ResyncJob, c.DeleteJob };
            Assert.All(detailCommands, cmd => Assert.NotNull(cmd));
            Assert.All(actionButtons, b => Assert.Contains(b.Command, detailCommands));

            var overview = Field<OverviewPage>(window, "_overview");
            var nodeMenu = overview.SelfCard.ContextMenu;
            Assert.NotNull(nodeMenu);
            System.Windows.Input.ICommand?[] nodeCommands = { c.Diagnose, c.OpenLogs, c.OpenResourceMonitor };
            Assert.All(nodeCommands, cmd => Assert.NotNull(cmd));
            // 「详情」是本地命令不算；走 ShellCommands 的那三项必须真的接到
            Assert.All(nodeMenu.Items.OfType<MenuItem>().Where(m => (m.Header as string) != "详情").Select(m => m.Command),
                cmd => Assert.Contains(cmd, nodeCommands));
        });
    }

    private static string TrayTip(ClusterStatusSnapshot snap, ServiceFailure? failure)
    {
        // TrayIconService 在测试宿主里创建不出通知图标：只核对给它的文字（经映射器）
        var view = ClusterStatusMapper.Map(snap, Samples.Config(), failure, NicSnapshot.Empty, DateTime.Now, "HA-A");
        return $"HotHA · {view.BadgeText}\n{view.Summary}";
    }

    // ============ 现有功能入口全部可达（规格 1/2 §2.3） ============

    [Fact]
    public void 规格映射表里的每个入口都有去处()
    {
        With("保护中", scenario =>
        {
            var window = scenario.Window;
            var c = window.Commands;
            var more = Field<ContextMenu>(window, "_moreMenu").Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList();
            var switchMenu = Field<ContextMenu>(window, "_switchMenu").Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList();
            var nav = Tree.Of<System.Windows.Controls.RadioButton>(Field<Border>(window, "NavHost")).Select(b => b.Content as string ?? "").ToList();
            var settings = SettingsPage.Groups.Select(g => g.Name).ToList();

            // 系统 ▸ 更新系统信息 → 刷新
            Assert.NotNull(c.Refresh);
            Assert.Equal(c.Refresh, Field<CommandButton>(window, "_btnRefresh").Command);
            Assert.Equal("刷新状态（F5）", Field<CommandButton>(window, "_btnRefresh").Hint);
            // 系统 ▸ 选项 → 设置 ▸ 控制台（这一组本身就是表单）
            Assert.Contains("控制台", settings);
            window.OpenSetting("console");
            Assert.Equal(PageKind.Settings, window.CurrentPage);
            Assert.Equal("console", Settings(window).SelectedGroupId);
            Assert.IsType<Ha.Gui.Settings.ConsoleSettings>(Settings(window).FormOf("console"));
            // 系统 ▸ 退出 → 更多 ▸ 退出
            Assert.Contains("退出", more);
            // 向导 ▸ 配置向导 → 更多 ▸ 配置集群（未配置时告警条也给入口）
            Assert.Contains("配置集群", more);
            // 主机 ▸ 登录（连接自检）→ 更多 ▸ 连接诊断
            Assert.Contains("连接诊断", more);
            // 主机 ▸ 属性 → 节点卡「详情」+ 设置页（心跳与网络分组是表单）
            Assert.True(Field<OverviewPage>(window, "_overview").SelfCard.ContextMenu is not null);
            window.OpenSetting("cluster");
            Assert.Equal(PageKind.Settings, window.CurrentPage);
            Assert.Equal("network", Settings(window).SelectedGroupId);
            Assert.Equal("心跳与网络", Settings(window).Header);
            Assert.NotNull(Settings(window).FormOf("network"));
            // 主机 ▸ 清除配置 → 设置 ▸ 备份与危险操作
            Assert.Contains(SettingsActions(window, "backup"), a => a.Dangerous && a.Command == c.ClearConfig);
            // 主机 ▸ 通信 → 设置 ▸ 心跳与网络 ▸ 对端节点（地址与两个端口就在表单里，带「测试连接」）
            window.OpenSetting("peer");
            Assert.Equal("network", Settings(window).SelectedGroupId);
            var network = Settings(window).FormOf("network")!;
            Assert.NotNull(network.FindName("TbPeerAddr"));
            Assert.NotNull(network.FindName("NumPeerPort"));
            Assert.NotNull(network.FindName("BtnTestPeer"));
            // 私有网增删改 → 设置 ▸ 心跳与网络 的附加心跳链路列表（行内添加 / 编辑 / 删除）
            Assert.NotNull(network.FindName("LinkList"));
            Assert.NotNull(network.FindName("BtnLinkAdd"));
            Assert.NotNull(network.FindName("BtnLinkEdit"));
            Assert.NotNull(network.FindName("BtnLinkRemove"));
            // 受控服务 → 设置 ▸ 受控服务（清单与自愈都在表单里，带「选择服务…」）
            window.OpenSetting("services");
            Assert.Equal("services", Settings(window).SelectedGroupId);
            Assert.NotNull(Settings(window).FormOf("services")!.FindName("ServiceList"));
            Assert.NotNull(Settings(window).FormOf("services")!.FindName("BtnPick"));
            // 数据 ▸ 传输暂停 / 恢复 → 命令栏
            Assert.Equal(c.PauseAll, Field<CommandButton>(window, "_btnPause").Command);
            // 数据 ▸ 完全镜像 / 校验 → 任务详情
            Assert.NotNull(c.ResyncJob);
            Assert.NotNull(c.VerifyJob);
            Assert.NotNull(c.StopVerify);
            // 应用服务增删改 / 单任务暂停恢复 / 启用停用 → 同步任务页
            Assert.NotNull(c.AddJob);
            Assert.NotNull(c.EditJob);
            Assert.NotNull(c.DeleteJob);
            Assert.NotNull(c.PauseJob);
            Assert.NotNull(c.ResumeJob);
            Assert.NotNull(c.ToggleJobEnabled);
            // 应用服务 ▸ 带入 / 带出 → 维护模式
            Assert.Equal(c.ToggleMaintenance, Field<CommandButton>(window, "_btnMaint").Command);
            // 应用服务 ▸ 切换 / 接管 → 命令栏；强制启动 → 切换 ▾
            Assert.Equal(c.Switch, Field<CommandButton>(window, "_btnSwitch").Command);
            Assert.Contains("强制接管", switchMenu);
            // 应用服务 ▸ 选择数据源 → 更多 ▸ 以本机数据为准（告警条上的入口见下面的用例）
            Assert.Contains("以本机数据为准", more);
            // 视图 ▸ 在线日志 → 事件页；交换主机位置 → 概览页右上角
            Assert.Contains("事件", nav);
            Assert.Contains(Tree.Of<Button>(Field<OverviewPage>(window, "_overview")), b => b.Name == "SwapButton");
            // 工具 ▸ 主机日志 / 资源监控 / 备份配置 / 恢复配置
            Assert.Contains("日志查看器", more);
            Assert.Contains("资源监控", more);
            Assert.Contains("备份配置", more);
            Assert.Contains("恢复配置", more);
            // 帮助 / 关于
            Assert.Contains("帮助", more);
            Assert.Contains("关于 HotHA", more);
            // 右键：任务行 / 本机卡 / 对端卡
            var tasks = Field<TasksPage>(window, "_tasks");
            window.Navigate(PageKind.Tasks);
            window.UpdateLayout();
            StaContext.Pump();
            var rowMenu = Field<ListBox>(tasks, "TaskList").ContextMenu!;
            rowMenu.Opened += (_, _) => { rowMenu.IsOpen = false; };
            var overview = Field<OverviewPage>(window, "_overview");
            Assert.NotNull(rowMenu);
            Assert.Contains(overview.SelfCard.ContextMenu!.Items.OfType<MenuItem>(), m => (m.Header as string) == "连接诊断");
            Assert.Contains(overview.PeerCard.ContextMenu!.Items.OfType<MenuItem>(), m => (m.Header as string) == "详情");
        });
    }

    [Fact]
    public void 对端失联且尚未接管时_告警条同时给出强制接管与以本机数据为准()
    {
        With("尚未接管", scenario =>
        {
            var bar = Field<AlertBar>(scenario.Window, "AlertBar");
            var buttons = Tree.Of<Button>(bar).Select(b => b.Content as string).ToList();
            Assert.Contains("强制接管", buttons);
            Assert.Contains("以本机数据为准", buttons);
            Assert.True(scenario.Window.Commands.ElectSource!.CanExecute(null));
        });
    }

    private static SettingsPage Settings(MainWindow window) => Field<SettingsPage>(window, "_settings");

    private static IReadOnlyList<SettingsAction> SettingsActions(MainWindow window, string groupId)
    {
        var page = new SettingsPage(window);   // 主窗口自己就是页面的 IShell：命令对象与命令栏是同一批
        var method = typeof(SettingsPage).GetMethod("Actions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (IReadOnlyList<SettingsAction>)method.Invoke(page, new object[] { groupId })!;
    }
}
