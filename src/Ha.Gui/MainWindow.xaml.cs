using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui;

/// <summary>
/// 主窗口：菜单栏+工具栏+左树+拓扑视图+对象属性树+在线消息。
/// 菜单九组全量接线：每项都连真实 op/对话框，无后端的功能不渲染（不做假实现）。
/// 轮询驱动一切：status（拓扑/属性/左树/菜单态）+ logs（在线消息），管道调用在 Task.Run 防 UI 冻结
/// （ControlClient 全链路无 ConfigureAwait(false)，UI 线程同步等管道会永久死锁），在飞跳过防堆积。
/// </summary>
public partial class MainWindow : Window
{
    private readonly System.Windows.Threading.DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromSeconds(2)
    };
    private bool _polling;
    private ClusterStatusSnapshot? _lastSnap;
    private ClusterConfig? _lastCfg;
    private string? _selectedJobId;    // 当前选中任务（菜单/工具栏/右键作用对象）
    private bool _selectedIsSelf = true;
    private HeartbeatLink? _selPnet;   // 当前选中私有网对象（null=未选；ShowPnet 用 null 区分主链路须另配 bool）
    private bool _selPnetActive;       // 私有网对象是否为当前选中类别（_selPnet=null 且 true=主链路）
    private bool _selNic;              // 网卡对象是否为当前选中类别
    private bool _opBusy;              // failover 类长操作（切换/接管/强制启动/数据源选择，预算 60s/150s）执行中：防重入（同 WizardWindow.LockNav 范式）
    private WizardWindow? _wizardWin;
    private LogViewerWindow? _logWin;
    private ResourceMonitorWindow? _resMonWin;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"HotHA 控制中心 - {Environment.MachineName}";
        SbVersion.Text = $"HotHA v{AppInfo.DisplayVersion} · 免费开源";
        MsgBar.CollapsedChanged += OnMsgCollapsed;
        Topology.JobSelected += id => { _selectedJobId = id; _selPnetActive = _selNic = false; RefreshSelectionPanels(); };
        Topology.NodeDoubleClicked += isSelf => { _selectedIsSelf = isSelf; _selectedJobId = null; _selPnetActive = _selNic = false; RefreshSelectionPanels(); };
        Topology.PnetSelected += link => { _selPnet = link; _selPnetActive = true; _selNic = false; _selectedJobId = null; RefreshSelectionPanels(); };
        Topology.NicSelected += () => { _selNic = true; _selPnetActive = false; _selectedJobId = null; RefreshSelectionPanels(); };

        // 启动应用持久化偏好（「选项」）：轮询间隔/消息上限重启后仍生效（须在 Loaded 的 _timer.Start 前就位）
        var prefs = GuiSettings.Load();
        _timer.Interval = TimeSpan.FromSeconds(prefs.PollSeconds);
        MsgBar.SetLimit(prefs.MessageLimit >= 10000 ? 0 : prefs.MessageLimit); // 落盘 10000=不限制 → 运行时 0（SetLimit(0) 即不裁剪）

        _timer.Tick += (_, _) => PollOnce();
        Loaded += (_, _) =>
        {
            if (ConfigStore.TryLoad() is null)
            {
                GuiLocalLog.Info("未检测到集群配置，建议运行配置向导（向导▸配置向导）");
                OpenWizard();
            }
            _timer.Start();
            PollOnce();
        };
    }

    // ============ 轮询数据流 ============

    private async void PollOnce()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var (ok, snap, err) = await Task.Run(GuiPipe.GetStatus);
            _lastSnap = ok ? snap : null;
            var cfg = ConfigStore.TryLoad();
            _lastCfg = cfg;

            if (ok && snap is not null)
            {
                Topology.ApplySnapshot(snap, cfg);
                SbConnDot.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                SbConnText.Text = "已连接本机服务";
                SbEngine.Text = $"引擎：{(snap.EngineRunning ? "运行" : "停止")}（{Zh.EngineState(snap.EngineState)}）";
            }
            else
            {
                SbConnDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                SbConnText.Text = $"服务不可达：{err}";
                SbEngine.Text = "引擎：未知";
                Topology.ApplyOffline(); // 断连降级：两卡灰化+红X、连线灰（保留剪影不清内容）
            }
            Topology.SetPipeReachable(ok); // 连接自检 → 未登录挂锁独立于快照刷新
            SbCluster.Text = $"集群：{cfg?.Name ?? "未配置"}";
            Title = $"HotHA 控制中心 - {Environment.MachineName}{(cfg is null ? "（未配置）" : "")}";

            var (lok, lines, _) = await Task.Run(() => GuiPipe.GetLogs(200));
            if (lok && lines is not null) MsgBar.SetEvents(lines);

            BuildNavTree();
            UpdateMenuStates();
            RefreshSelectionPanels();
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>属性树按当前选中对象刷新（拓扑磁贴/私有网/网卡/左树/双击卡片/右键共用入口）。</summary>
    private void RefreshSelectionPanels()
    {
        if (_lastSnap is null) return;
        if (_selectedJobId is not null) PropTree.ShowJob(_selectedJobId, _lastSnap, _lastCfg);
        else if (_selPnetActive) PropTree.ShowPnet(_selPnet, _lastCfg);
        else if (_selNic) PropTree.ShowNic(_selectedIsSelf, _lastCfg);
        else PropTree.ShowHost(_selectedIsSelf, _lastSnap, _lastCfg);
    }

    // ============ 左侧作业树 ============

    private readonly NavNode _navCluster = new() { Kind = NavNode.KindCluster, Label = "集群" };
    private readonly NavNode _navSelf = new() { Kind = NavNode.KindSelf, Label = "本机" };
    private readonly NavNode _navPeer = new() { Kind = NavNode.KindPeer, Label = "对端" };
    private readonly Dictionary<string, NavNode> _navJobs = new();
    private bool _navTreeBuilt;

    private static Brush Dot(Color c) => new SolidColorBrush(c);

    private void BuildNavTree()
    {
        var snap = _lastSnap;
        var cfg = _lastCfg;
        var green = Dot(Color.FromRgb(0x10, 0xB9, 0x81));
        var gray = Dot(Color.FromRgb(0x9C, 0xA3, 0xAF));
        var red = Dot(Color.FromRgb(0xEF, 0x44, 0x44));
        var blue = Dot(Color.FromRgb(0x0A, 0x6C, 0xFF));

        _navCluster.Refresh(cfg?.Name is { Length: > 0 } n ? $"集群 {n}" : "集群（未配置）", blue);
        _navSelf.Refresh($"本机（{Zh.Role(snap?.MyRole ?? NodeRole.Unknown)}）", snap?.EngineRunning == true ? green : gray);
        _navPeer.Refresh(snap?.PeerAlive == true ? "对端（在线）" : "对端（失联）", snap?.PeerAlive == true ? green : red);

        // 任务节点：增删在位同步（保留展开/选中态）
        var liveIds = new HashSet<string>();
        foreach (var job in cfg?.SyncJobs ?? new List<SyncJobDefinition>())
        {
            liveIds.Add(job.Id);
            if (!_navJobs.TryGetValue(job.Id, out var node))
            {
                node = new NavNode { Kind = NavNode.KindJob, Id = job.Id };
                _navJobs[job.Id] = node;
                _navSelf.Children.Add(node);
            }
            var st = snap?.Jobs?.FirstOrDefault(j => j.JobId == job.Id);
            node.Refresh(string.IsNullOrEmpty(job.Name) ? Zh.Kind(job.Kind) : job.Name,
                st?.State switch { "Error" => red, "Syncing" => blue, "Paused" => Dot(Color.FromRgb(0xEC, 0xB9, 0x1B)), _ => gray });
        }
        foreach (var gone in _navJobs.Where(kv => !liveIds.Contains(kv.Key)).ToList())
        {
            _navSelf.Children.Remove(gone.Value);
            _navJobs.Remove(gone.Key);
        }

        if (!_navTreeBuilt)
        {
            _navCluster.Children.Add(_navSelf);
            _navCluster.Children.Add(_navPeer);
            NavTree.ItemsSource = new List<NavNode> { _navCluster };
            _navCluster.IsExpanded = true;
            _navSelf.IsExpanded = true;
            _navTreeBuilt = true;
        }
    }

    private void NavTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not NavNode node) return;
        _selPnetActive = _selNic = false; // 左树选择与其他对象类别互斥
        switch (node.Kind)
        {
            case NavNode.KindJob:
                _selectedJobId = node.Id;
                break;
            case NavNode.KindPeer:
                _selectedJobId = null;
                _selectedIsSelf = false;
                break;
            default:
                _selectedJobId = null;
                _selectedIsSelf = true;
                break;
        }
        RefreshSelectionPanels();
        UpdateMenuStates();
    }

    // ============ 菜单/工具栏状态机 ============

    private void UpdateMenuStates()
    {
        var snap = _lastSnap;
        bool online = snap is not null;
        bool primary = snap?.MyRole == NodeRole.Primary;
        bool standby = snap?.MyRole == NodeRole.Standby;
        bool engineOn = snap?.EngineRunning == true;
        bool jobSel = _selectedJobId is not null;
        bool inMaint = snap?.InMaintenance == true;

        MiJobCreate.IsEnabled = _lastCfg is not null; // 未配对（无 cluster.json）须先走配置向导；服务离线仍可编辑（双通道落盘）
        TbJobNew.IsEnabled = MiJobCreate.IsEnabled;
        MiJobModify.IsEnabled = jobSel;
        MiJobDelete.IsEnabled = jobSel;
        MiBringIn.IsEnabled = online && inMaint;      // 带入=退出维护（恢复自动接管）
        MiBringOut.IsEnabled = online && !inMaint;    // 带出=进入维护（挂起自动接管）
        // 切换单入口按侧变义——主机侧=切换（转移），备机侧+对端在线=协调接管（takeover.guarded）；
        // 备机+对端失联走「强制启动」独立入口，不混入此门。_opBusy=长操作执行中防重入
        MiSwitch.IsEnabled = online && engineOn && !_opBusy && (primary || (standby && snap?.PeerAlive == true));
        MiSwitch.Header = standby ? "接管（成为主机）(_S)" : "切换（主备倒换）(_S)";
        MiForceStart.IsEnabled = online && standby && !_opBusy && snap?.PeerAlive == false;
        MiTransPause.IsEnabled = online && engineOn;
        MiTransResume.IsEnabled = online && engineOn;
        MiResync.IsEnabled = online && jobSel;        // 完全镜像=per-Job 全量重推
        MiVerifyStart.IsEnabled = online && engineOn && jobSel;
        MiVerifyStop.IsEnabled = online && engineOn;  // 停止校验全局生效（无需选中）
        MiElectSource.IsEnabled = online && !_opBusy; // 弹窗内再讲清前提（对端须离线）
        MiHostProps.IsEnabled = online;               // 属性页需实时快照
        MiClearCfg.IsEnabled = online;                // 清除走服务 op

        TbModify.IsEnabled = jobSel;
        TbBringIn.IsEnabled = MiBringIn.IsEnabled;
        TbBringOut.IsEnabled = MiBringOut.IsEnabled;
        TbVerifyStart.IsEnabled = MiVerifyStart.IsEnabled;
        TbVerifyStop.IsEnabled = MiVerifyStop.IsEnabled;
        TbForceStart.IsEnabled = MiForceStart.IsEnabled;

        MiBringIn.Header = inMaint ? "带入(_I)" : "带入(_I)（当前带出，点击恢复）";
        MiBringOut.Header = !inMaint ? "带出(_O)" : "带出(_O)（当前带出，点击进入维护）";
    }

    // ============ 系统菜单 ============

    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => PollOnce();

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        // 退出确认框文案：仅关闭控制台，不影响后台服务
        if (MessageBoxEx.Ask(this, "确定要退出控制中心吗？\r\n\r\n（仅关闭管理界面，后台 HotHA 服务与集群保护不受影响）", "退出"))
            Close();
    }

    private void MenuOptions_Click(object sender, RoutedEventArgs e)
    {
        // 落盘的 MessageLimit 用 10000 表示「不限制」，展示前换回 0（不限制档）
        var saved = GuiSettings.Load().MessageLimit;
        var dlg = new OptionsDialog((int)_timer.Interval.TotalSeconds, saved >= 10000 ? 0 : saved)
        {
            Owner = this,
        };
        if (dlg.ShowDialog() == true)
        {
            _timer.Interval = TimeSpan.FromSeconds(dlg.PollSeconds);
            MsgBar.SetLimit(dlg.MessageLimit);
            GuiLocalLog.Info($"轮询间隔已调整为 {dlg.PollSeconds} 秒，消息保留 {dlg.MessageLimit} 条");
        }
    }

    // ============ 向导菜单 ============

    private void MenuWizard_Click(object sender, RoutedEventArgs e) => OpenWizard();

    // ============ 主机菜单 ============

    /// <summary>主机▸登录：登录即连接到被管端；HotHA 本机服务即被管端 → 连接自检（管道/引擎/端口/对端）。</summary>
    private async void MenuLogin_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        var (ok, snap, err) = await Task.Run(GuiPipe.GetStatus);
        sb.AppendLine(ok ? "✓ 控制管道：已连接本机 HotHA 服务" : $"✗ 控制管道：{err}");
        if (ok && snap is not null)
        {
            sb.AppendLine($"· 引擎状态：{(snap.EngineRunning ? "运行中" : "停止")}（{Zh.EngineState(snap.EngineState)}）");
            sb.AppendLine($"· 本机角色：{Zh.Role(snap.MyRole)}");
            sb.AppendLine($"· 对端节点：{(snap.PeerAlive ? "在线" : "失联")}");
        }
        try
        {
            var ports = await Task.Run(GuiPipe.ProbePorts);
            if (ports is not null)
                sb.AppendLine("· 端口探测：" + string.Join("；", ports.Select(p =>
                    $"{p.Proto.ToUpper()} {p.Port} {(p.Status == "free" ? "空闲" : $"被 {p.Owner} 占用")}")));
        }
        catch (Exception ex) { sb.AppendLine($"· 端口探测失败：{ex.Message}"); }
        MessageBoxEx.Show(this, sb.ToString().TrimEnd(), "连接自检", ok ? MsgBoxKind.Info : MsgBoxKind.Warn);
    }

    private void MenuHostProps_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSnap is not { } snap)
        {
            MessageBoxEx.Show(this, "服务不可达，服务器属性暂不可用（属性页需实时状态）。", "服务器属性", MsgBoxKind.Warn);
            return;
        }
        var dlg = new ServerPropertiesDialog(snap) { Owner = this };
        dlg.ShowDialog();
        PollOnce();
    }

    private void MenuComm_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ConnectionSettingsDialog { Owner = this };
        dlg.ShowDialog();
        PollOnce();
    }

    private void MenuHostLog_Click(object sender, RoutedEventArgs e)
    {
        if (_logWin is null || !_logWin.IsLoaded)
        {
            _logWin = new LogViewerWindow { Owner = this };
            _logWin.Show(); // 非模态：边看日志边观察拓扑（窗口内自带轮询，关闭即停）
        }
        else _logWin.Activate();
    }

    /// <summary>主机▸清除配置（R3 两段确认后执行 op=clear.config：停引擎并清空配置）。</summary>
    private async void MenuClearCfg_Click(object sender, RoutedEventArgs e)
    {
        if (!MessageBoxEx.Confirm(this,
                "清除集群配置将：\r\n\r\n· 停止集群引擎与 VIP 保护\r\n· 清空当前节点配置（cluster.json）\r\n\r\n已同步的业务数据不受影响。确定继续？",
                "清除配置", MsgBoxKind.Query)) return;
        if (!MessageBoxEx.Confirm(this,
                "最后确认：此操作立即生效且不可撤销，清除后需重新运行配置向导。确定清除？",
                "清除配置", MsgBoxKind.Sorry)) return;

        var (ok, err) = await Task.Run(GuiPipe.ClearConfig);
        if (ok)
        {
            GuiLocalLog.Warn("已清除集群配置（主机▸清除配置）");
            MessageBoxEx.Show(this, "集群配置已清除。可经「向导▸配置向导」重新配置。", "清除配置", MsgBoxKind.Info);
        }
        else MessageBoxEx.Show(this, $"清除失败：{err}", "清除配置", MsgBoxKind.Error);
        PollOnce();
    }

    // ============ 私有网菜单（附加心跳链路） ============

    private static List<HeartbeatLink> LinksOf(ClusterConfig cfg) =>
        cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>();

    private void MenuPnetCreate_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _lastCfg ?? new ClusterConfig();
        var dlg = new HbLinkDialog(LinksOf(cfg), null, cfg.Heartbeat.Port) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is { } link)
        {
            cfg.Heartbeat.ExtraLinks ??= new List<HeartbeatLink>();
            cfg.Heartbeat.ExtraLinks.Add(link);
            SaveConfigFlow(cfg, $"已创建私有网 {link.LocalAddress} ←→ {link.PeerAddress}");
        }
    }

    private void MenuPnetModify_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _lastCfg ?? new ClusterConfig();
        var links = LinksOf(cfg);
        if (links.Count == 0) { ShowNoLinks(); return; }
        var idx = PickLink(links, "修改私有网", "修改");
        if (idx < 0) return;
        var dlg = new HbLinkDialog(links, links[idx], cfg.Heartbeat.Port) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is { } link)
        {
            cfg.Heartbeat.ExtraLinks ??= new List<HeartbeatLink>();
            cfg.Heartbeat.ExtraLinks[idx] = link;
            SaveConfigFlow(cfg, $"已修改私有网 {link.LocalAddress} ←→ {link.PeerAddress}");
        }
    }

    private void MenuPnetDelete_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _lastCfg ?? new ClusterConfig();
        var links = LinksOf(cfg);
        if (links.Count == 0) { ShowNoLinks(); return; }
        var idx = PickLink(links, "删除私有网", "删除");
        if (idx < 0) return;
        var victim = links[idx];
        if (!MessageBoxEx.Confirm(this, $"确定删除私有网 {victim.LocalAddress} ←→ {victim.PeerAddress} 吗？\r\n\r\n删除后该链路心跳立即停用（主链路不受影响）。", "删除私有网", MsgBoxKind.Warn))
            return;
        cfg.Heartbeat.ExtraLinks ??= new List<HeartbeatLink>();
        cfg.Heartbeat.ExtraLinks.RemoveAt(idx);
        SaveConfigFlow(cfg, $"已删除私有网 {victim.LocalAddress} ←→ {victim.PeerAddress}");
    }

    private void ShowNoLinks() => MessageBoxEx.Show(this,
        "当前没有附加心跳私有网（主链路之外无冗余链路）。\r\n可经「私有网▸创建▸Socket」添加直连网链路。",
        "私有网", MsgBoxKind.Info);

    /// <summary>链路选择器（私有网修改/删除共用；返回选中索引，取消=-1）。code-only 小窗。</summary>
    private int PickLink(List<HeartbeatLink> links, string title, string okText)
    {
        var list = new ListBox { MinHeight = 120, MaxHeight = 260, FontSize = 13 };
        foreach (var l in links)
            list.Items.Add($"{l.LocalAddress} ←→ {l.PeerAddress}  :{(l.Port?.ToString() is { Length: > 0 } p ? p : "同主链路")}");
        list.SelectedIndex = 0;

        int result = -1;
        var win = new Window
        {
            Title = title, Owner = this, Width = 480, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var ok = new Button { Content = $"{okText}(_O)", MinWidth = 88, Padding = new Thickness(12, 6, 12, 6), Cursor = Cursors.Hand };
        ok.SetResourceReference(Control.BackgroundProperty, "BrushPrimary");
        ok.SetResourceReference(Control.ForegroundProperty, "BrushCard");
        ok.Click += (_, _) => { if (list.SelectedIndex >= 0) { result = list.SelectedIndex; win.Close(); } };
        var cancel = new Button { Content = "取消(_C)", MinWidth = 88, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => win.Close();
        win.Content = new StackPanel { Margin = new Thickness(18), Children =
        {
            new TextBlock { Text = "选择要操作的附加心跳链路（私有网）：", FontSize = 13, Margin = new Thickness(0, 0, 0, 8) },
            list,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0), Children = { ok, cancel } },
        } };
        win.ShowDialog();
        return result;
    }

    // ============ 数据菜单 ============

    private async void MenuTransPause_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await Task.Run(GuiPipe.PauseSync);
        if (ok) GuiLocalLog.Warn("已暂停全部同步任务（数据▸传输▸暂停）");
        else MessageBoxEx.Show(this, $"暂停失败：{err}", "暂停", MsgBoxKind.Warn);
        PollOnce();
    }

    private async void MenuTransResume_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await Task.Run(GuiPipe.ResumeSync);
        if (ok) GuiLocalLog.Info("已恢复全部同步任务（数据▸传输▸恢复）");
        else MessageBoxEx.Show(this, $"恢复失败：{err}", "恢复", MsgBoxKind.Warn);
        PollOnce();
    }

    private async void MenuResync_Click(object sender, RoutedEventArgs e)
    {
        var jobId = _selectedJobId;
        if (jobId is null) return;
        var job = _lastCfg?.SyncJobs?.FirstOrDefault(j => j.Id == jobId);
        var name = job is null ? jobId : (string.IsNullOrEmpty(job.Name) ? job.Kind.ToString() : job.Name);
        if (!MessageBoxEx.Confirm(this,
                $"对应用服务「{name}」发起完全镜像（job.resync）：\r\n\r\n· 本机数据将全量重推覆盖对端\r\n· 期间对端副本以本机为准，耗时视数据量而定\r\n\r\n确定继续？",
                "完全镜像", MsgBoxKind.Query)) return;
        var (ok, err) = await Task.Run(() => GuiPipe.ResyncJob(jobId));
        if (ok) GuiLocalLog.Warn($"已发起完全镜像：{name}（全量重推进行中，首页可看进度）");
        else MessageBoxEx.Show(this, $"完全镜像发起失败：{err}", "完全镜像", MsgBoxKind.Error);
        PollOnce();
    }

    private async void MenuVerifyStart_Click(object sender, RoutedEventArgs e)
    {
        var jobId = _selectedJobId;
        if (jobId is null) return;
        var (ok, err) = await Task.Run(() => GuiPipe.VerifyJob(jobId));
        if (ok) GuiLocalLog.Info($"已启动数据校验（任务 {jobId}）");
        else MessageBoxEx.Show(this, $"启动校验失败：{err}", "校验", MsgBoxKind.Warn);
        PollOnce();
    }

    private async void MenuVerifyStop_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await Task.Run(GuiPipe.VerifyJobStop);
        if (ok) GuiLocalLog.Info("已停止数据校验");
        else MessageBoxEx.Show(this, $"停止校验失败：{err}", "校验", MsgBoxKind.Warn);
        PollOnce();
    }

    // ============ 应用服务菜单 ============

    private IReadOnlyCollection<string> JobNames() =>
        (_lastCfg?.SyncJobs ?? new List<SyncJobDefinition>())
        .Select(j => string.IsNullOrEmpty(j.Name) ? j.Id : j.Name).ToList();

    private void MenuJobNew_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _lastCfg ?? new ClusterConfig();
        var dlg = new TaskEditorDialog(existingNames: JobNames()) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            cfg.SyncJobs.Add(dlg.Result);
            SaveConfigFlow(cfg, $"已创建任务 {dlg.Result.Name}");
        }
    }

    private void MenuJobModify_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedJobId is null) return;
        var cfg = _lastCfg;
        var job = cfg?.SyncJobs?.FirstOrDefault(j => j.Id == _selectedJobId);
        if (cfg is null || job is null) return;
        var dlg = TaskEditorDialog.ForModify(job, JobNames());
        dlg.Owner = this;
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            var idx = cfg.SyncJobs.FindIndex(j => j.Id == dlg.Result.Id);
            if (idx >= 0) cfg.SyncJobs[idx] = dlg.Result;
            SaveConfigFlow(cfg, $"已修改任务 {dlg.Result.Name}");
        }
    }

    private void MenuJobDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedJobId is null) return;
        var cfg = _lastCfg;
        var job = cfg?.SyncJobs?.FirstOrDefault(j => j.Id == _selectedJobId);
        if (cfg is null || job is null) return;
        if (!MessageBoxEx.Ask(this,
                $"确定要删除应用服务「{job.Name}」吗？\r\n\r\n· 任务定义将从集群配置移除（两节点同步生效）\r\n· 已同步的数据文件/复制关系不会被删除",
                "删除应用服务", MsgBoxKind.Warn)) return;
        cfg.SyncJobs.RemoveAll(j => j.Id == job.Id);
        _selectedJobId = null;
        SaveConfigFlow(cfg, $"已删除任务 {job.Name}");
    }

    private async void MenuBringIn_Click(object sender, RoutedEventArgs e)
    {
        // 带入=退出维护（恢复自动接管/回切）
        var (ok, err) = await Task.Run(() => GuiPipe.RawOpAsync("{\"op\":\"maintenance.off\"}"));
        if (ok) GuiLocalLog.Info("已带入（退出维护模式，恢复自动接管）");
        else MessageBoxEx.Show(this, $"带入失败：{err}", "带入", MsgBoxKind.Warn);
        PollOnce();
    }

    private async void MenuBringOut_Click(object sender, RoutedEventArgs e)
    {
        // 带出=进入维护（挂起自动接管/回切，手动操作不受限）；时长可选 1~1440 分钟
        var dlg = new MaintenanceDialog { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var minutes = dlg.Minutes;
        // tail 字段被 maintenance.on op 复用为分钟数；必须显式传——省略时协议默认 200，会变成 200 分钟维护
        var (ok, err) = await Task.Run(() => GuiPipe.RawOpAsync("{\"op\":\"maintenance.on\",\"tail\":" + minutes + "}"));
        if (ok) GuiLocalLog.Warn($"已带出（进入维护模式 {minutes} 分钟，自动接管暂停）");
        else MessageBoxEx.Show(this, $"带出失败：{err}", "带出", MsgBoxKind.Warn);
        PollOnce();
    }

    // 长操作 busy 门：切换/接管/强制启动/数据源选择预算 60s/150s，执行期间锁重复触发（含 Ctrl+S 直调路径）
    private void OpBegin()
    {
        _opBusy = true;
        Mouse.OverrideCursor = Cursors.Wait;
        UpdateMenuStates();
    }

    private void OpEnd()
    {
        _opBusy = false;
        Mouse.OverrideCursor = null;
        UpdateMenuStates();
    }

    private async void MenuSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_opBusy) return;
        var snap = _lastSnap;
        var cfg = _lastCfg;
        // 备机侧执行此入口=协调接管（op=takeover.guarded：命令对端降级后接管），文案与主机侧转移区分
        if (snap?.MyRole == NodeRole.Standby)
        {
            if (!MessageBoxEx.Ask(this,
                    $"即将执行接管（成为主机）。\r\n\r\n" +
                    $"· 虚拟 IP 将漂移到本机\r\n" +
                    $"· 对端将被协调降级为备机，业务会中断数秒（通常 3~10 秒）\r\n\r\n确定要继续吗？",
                    "确认接管", MsgBoxKind.Warn)) return;
            OpBegin();
            try
            {
                var (gok, gerr) = await Task.Run(GuiPipe.GuardedTakeover);
                if (gok) GuiLocalLog.Info("已下发接管指令（协调式：对端在线，命令其降级后接管）");
                else MessageBoxEx.Show(this, $"接管失败：{gerr}", "接管", MsgBoxKind.Error);
            }
            finally { OpEnd(); }
            PollOnce();
            return;
        }
        if (!MessageBoxEx.Ask(this,
                $"即将执行主备倒换（切换）。\r\n\r\n" +
                $"· 虚拟 IP 将漂移到对端节点（{cfg?.Peer.PeerAddress ?? cfg?.Peer.Name ?? "对端"}）\r\n" +
                $"· 业务会中断数秒（通常 3~10 秒）\r\n" +
                $"· 切换前若数据偏差超限将被阻断（偏差校验默认开启）\r\n\r\n确定要继续吗？",
                "确认切换", MsgBoxKind.Warn)) return;
        OpBegin();
        try
        {
            var (ok, err) = await Task.Run(GuiPipe.Failover);
            if (ok)
            {
                GuiLocalLog.Info("已下发切换指令（主备倒换）");
            }
            else
            {
                // 偏差校验阻断 → 就地提供 Failover(force) 强切入口（不再只让用户去 CLI）
                var blocked = err.Contains("偏差") || err.Contains("校验");
                if (blocked && MessageBoxEx.Ask(this,
                        $"切换被偏差校验阻断：\r\n{err}\r\n\r\n强制切换将跳过偏差校验（对端数据以本机为准覆盖），业务中断数秒。确定强制切换吗？",
                        "强制切换", MsgBoxKind.Warn))
                {
                    var (fok, ferr) = await Task.Run(() => GuiPipe.Failover(true));
                    if (fok) GuiLocalLog.Warn("已强制切换（跳过偏差校验，操作者确认）");
                    else MessageBoxEx.Show(this, $"强制切换失败：{ferr}", "切换", MsgBoxKind.Error);
                }
                else if (!blocked)
                {
                    MessageBoxEx.Show(this, $"切换失败：{err}", "切换", MsgBoxKind.Error);
                }
            }
        }
        finally { OpEnd(); }
        PollOnce();
    }

    private async void MenuForceStart_Click(object sender, RoutedEventArgs e)
    {
        if (_opBusy) return;
        var snap = _lastSnap;
        var peerSeen = snap?.PeerLastSeenLocal;
        var seenText = peerSeen is { } s
            ? $"{s:yyyy-MM-dd HH:mm:ss}（{Math.Max(0, (int)(DateTime.Now - s).TotalSeconds)} 秒前）" : "从未收到";
        if (!MessageBoxEx.Ask(this,
                "即将【强制启动】（强制接管）：跳过仲裁与副本就绪校验，让本机立即成为主节点。\r\n\r\n" +
                $"· 对端最后心跳：{seenText}\r\n" +
                "· 风险：① 对端实际仍在运行 → 双主，可能损坏数据一致性；\r\n" +
                "          ② 本机副本未同步完成 → 以陈旧数据对外服务（数据丢失）；\r\n" +
                "          ③ 绕过全部自动防护。\r\n\r\n仅在对端确认已停机时使用。确定继续？",
                "强制启动 - 第 1/2 步确认", MsgBoxKind.Warn)) return;
        if (!MessageBoxEx.Ask(this,
                "最后确认：你已确认对端处于停机状态，并接受全部数据风险？",
                "强制启动 - 第 2/2 步确认", MsgBoxKind.Sorry)) return;

        OpBegin();
        try
        {
            var (ok, err) = await Task.Run(GuiPipe.Takeover);
            if (ok) GuiLocalLog.Warn("已执行强制启动（操作者确认对端停机并承担数据风险）");
            else MessageBoxEx.Show(this, $"强制启动未执行：{err}", "强制启动", MsgBoxKind.Error);
        }
        finally { OpEnd(); }
        PollOnce();
    }

    /// <summary>应用服务▸数据源选择（elect.source）：两步确认对话框（方向单选+确认码）后才执行 op。</summary>
    private async void MenuElectSource_Click(object sender, RoutedEventArgs e)
    {
        if (_opBusy) return;
        if (_lastSnap is null)
        {
            MessageBoxEx.Show(this, "服务不可达，无法执行数据源选择。", "数据源选择", MsgBoxKind.Warn);
            return;
        }
        var cfg = _lastCfg;
        var dlg = new ElectSourceDialog(cfg?.Self.Name ?? Environment.MachineName, cfg?.Peer.Name ?? "对端节点")
        {
            Owner = this,
        };
        if (dlg.ShowDialog() != true) return;

        OpBegin();
        try
        {
            var (ok, err) = await Task.Run(GuiPipe.ElectSource);
            if (ok)
            {
                GuiLocalLog.Warn("已执行数据源选择（本机为权威端，全部任务全量重推覆盖对端）");
                MessageBoxEx.Show(this,
                    "✓ 数据源选择已执行：本机已成为权威端，全部同步任务将以本机数据全量重推覆盖对端。\r\n可在首页仪表盘查看各任务进度。",
                    "数据源选择", MsgBoxKind.Info);
            }
            else
            {
                MessageBoxEx.Show(this,
                    $"数据源选择未执行：{err}\r\n\r\n（常见原因：对端心跳仍在线——在线场景请走「应用服务▸切换」）",
                    "数据源选择", MsgBoxKind.Error);
            }
        }
        finally { OpEnd(); }
        PollOnce();
    }

    // ============ 视图菜单 ============

    private void MenuSwap_Click(object sender, RoutedEventArgs e) => Topology.SwapSides();

    private void MiViewMsg_Click(object sender, RoutedEventArgs e)
    {
        bool show = MiViewMsg.IsChecked;
        MsgHost.Height = show ? 150 : 0;
        MsgBar.SetCollapsed(!show);
        if (show) MsgBar.Show();
    }

    private void MiViewDetail_Click(object sender, RoutedEventArgs e)
    {
        PropTree.Visibility = MiViewDetail.IsChecked ? Visibility.Visible : Visibility.Collapsed;
    }

    // ============ 工具菜单 ============

    private void MenuResMon_Click(object sender, RoutedEventArgs e)
    {
        if (_resMonWin is null || !_resMonWin.IsLoaded)
        {
            _resMonWin = new ResourceMonitorWindow { Owner = this };
            _resMonWin.Show(); // 非模态实时监控（窗口内自带轮询，关闭即停）
        }
        else _resMonWin.Activate();
    }

    private void MenuBackup_Click(object sender, RoutedEventArgs e) =>
        new BackupConfigDialog { Owner = this }.ShowDialog();

    private void MenuRestore_Click(object sender, RoutedEventArgs e)
    {
        new RestoreConfigDialog { Owner = this }.ShowDialog();
        PollOnce(); // 恢复会重启服务并重载配置，立即刷一轮状态
    }

    // ============ 帮助菜单 ============

    private void MenuHelp_Click(object sender, RoutedEventArgs e) => new HelpWindow { Owner = this }.ShowDialog();

    private void MenuAbout_Click(object sender, RoutedEventArgs e) => MessageBoxEx.Show(this,
        $"HotHA 双机热备管理平台 v{AppInfo.DisplayVersion}\n免费开源的 Windows 双机热备方案\n\n" +
        "· 虚拟 IP 漂移 + 免费 ARP 秒级切换\n· 心跳 + 见证仲裁防脑裂\n· MySQL / SQL Server / PostgreSQL / 文件目录同步\n\n" +
        $"配置目录：{AppPaths.ConfigDir}\n\n功能范围说明见 帮助▸帮助。",
        "关于 HotHA", MsgBoxKind.Info);

    // ============ 拓扑右键菜单族（按命中对象分流：任务磁贴/本机卡/对端卡/空白） ============

    /// <summary>自底向上找最近祖先（磁贴命中测试：Border.Tag=jobId 的磁贴/ServerNodeCard 卡片）。</summary>
    private static T? AncestorOf<T>(DependencyObject start) where T : DependencyObject
    {
        for (var o = start; o is not null; o = VisualTreeHelper.GetParent(o))
            if (o is T t) return t;
        return null;
    }

    private void Topology_RightUp(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(Topology);
        var hit = VisualTreeHelper.HitTest(Topology, pos)?.VisualHit;
        e.Handled = true;

        // ① 任务磁贴：Border 且 Tag 为 jobId（ServerNodeCard 内磁贴约定）
        for (var o = (DependencyObject?)hit; o is not null && !ReferenceEquals(o, Topology); o = VisualTreeHelper.GetParent(o))
        {
            if (o is Border { Tag: string jobId } && AncestorOf<ServerNodeCard>(o) is not null)
            {
                _selectedJobId = jobId;
                RefreshSelectionPanels();
                UpdateMenuStates();
                OpenTileMenu();
                return;
            }
        }

        // ② 主机卡片（本机/对端）
        var card = hit is null ? null : AncestorOf<ServerNodeCard>(hit);
        if (ReferenceEquals(card, Topology.SelfCard)) { OpenSelfMenu(); return; }
        if (ReferenceEquals(card, Topology.PeerCard)) { OpenPeerMenu(); return; }

        // ③ 空白区
        OpenBlankMenu();
    }

    private ContextMenu NewMenu() => new()
    {
        PlacementTarget = Topology,
        Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
    };

    private static MenuItem Mi(string header, RoutedEventHandler onClick, bool enabled = true)
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled };
        mi.Click += onClick;
        return mi;
    }

    /// <summary>任务磁贴右键：三态查看 + 修改/删除 + 完全镜像 + 校验 + 运维项
    /// （带入/带出、切换/接管、传输暂停恢复、强制启动、选择数据源；「清除错误标记」后端无 op，按禁假实现不渲染）。</summary>
    private void OpenTileMenu()
    {
        var snap = _lastSnap;
        bool online = snap is not null;
        bool engineOn = snap?.EngineRunning == true;
        bool primary = snap?.MyRole == NodeRole.Primary;
        bool standby = snap?.MyRole == NodeRole.Standby;
        bool inMaint = snap?.InMaintenance == true;
        var job = _lastCfg?.SyncJobs?.FirstOrDefault(j => j.Id == _selectedJobId);
        var menu = NewMenu();
        if (job is not null)
        {
            menu.Items.Add(Mi($"查看：{job.Name}(_V)", (_, _) =>
            {
                var dlg = TaskEditorDialog.ForView(job);
                dlg.Owner = this;
                dlg.ShowDialog();
            }));
        }
        menu.Items.Add(Mi("修改(_M)", MenuJobModify_Click, online || _lastCfg is not null));
        menu.Items.Add(Mi("删除(_D)", MenuJobDelete_Click, _lastCfg is not null));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("完全镜像（全量重推）(_R)", MenuResync_Click, online));
        menu.Items.Add(Mi("启动校验(_S)", MenuVerifyStart_Click, online && engineOn));
        menu.Items.Add(Mi("停止校验(_T)", MenuVerifyStop_Click, online && engineOn));
        menu.Items.Add(new Separator());
        menu.Items.Add(inMaint
            ? Mi("带入（退出维护）(_I)", MenuBringIn_Click, online)
            : Mi("带出（进入维护）(_O)", MenuBringOut_Click, online));
        if (primary)
            menu.Items.Add(Mi("切换（主备倒换）(_S)...", MenuSwitch_Click, online && engineOn));
        if (standby && snap?.PeerAlive == true)
            menu.Items.Add(Mi("接管（成为主机）(_S)...", MenuSwitch_Click, online && engineOn));
        if (standby && snap?.PeerAlive == false)
            menu.Items.Add(Mi("强制启动（接管）(_F)...", MenuForceStart_Click, online));
        var trans = new MenuItem { Header = "传输(_T)..." };
        trans.Items.Add(Mi("暂停(_P)", MenuTransPause_Click, online && engineOn));
        trans.Items.Add(Mi("恢复(_R)", MenuTransResume_Click, online && engineOn));
        menu.Items.Add(trans);
        menu.Items.Add(Mi("选择数据源(_E)...", MenuElectSource_Click, online));
        menu.IsOpen = true;
    }

    /// <summary>本机卡右键：属性/日志/资源监控 + 按角色显示切换或强制启动。</summary>
    private void OpenSelfMenu()
    {
        var snap = _lastSnap;
        bool online = snap is not null;
        bool primary = snap?.MyRole == NodeRole.Primary;
        bool standby = snap?.MyRole == NodeRole.Standby;
        bool engineOn = snap?.EngineRunning == true;
        bool inMaint = snap?.InMaintenance == true;

        _selectedIsSelf = true;
        _selectedJobId = null;
        _selPnetActive = _selNic = false;
        RefreshSelectionPanels();
        UpdateMenuStates();

        // 本机卡清单：刷新/属性/连接设置/创建应用服务/配置向导/查看日志 + 资源监控
        var menu = NewMenu();
        menu.Items.Add(Mi("刷新(_F)", MenuRefresh_Click));
        menu.Items.Add(Mi("服务器属性(_P)...", MenuHostProps_Click, online));
        menu.Items.Add(Mi("连接设置(_M)...", MenuComm_Click));
        menu.Items.Add(Mi("创建应用服务(_C)", MenuJobNew_Click, _lastCfg is not null));
        menu.Items.Add(Mi("配置向导(_W)...", MenuWizard_Click));
        menu.Items.Add(Mi("查看日志(_L)...", MenuHostLog_Click));
        menu.Items.Add(Mi("资源监控(_R)...", MenuResMon_Click));
        menu.Items.Add(new Separator());
        menu.Items.Add(inMaint
            ? Mi("带入（退出维护）(_I)", MenuBringIn_Click, online)
            : Mi("带出（进入维护）(_O)", MenuBringOut_Click, online));
        if (primary) menu.Items.Add(Mi("切换（主备倒换）(_S)...", MenuSwitch_Click, online && engineOn));
        if (standby && snap?.PeerAlive == true)
            menu.Items.Add(Mi("接管（成为主机）(_S)...", MenuSwitch_Click, online && engineOn)); // 备机侧=协调接管
        if (standby && snap?.PeerAlive == false)
            menu.Items.Add(Mi("强制启动（接管）(_F)...", MenuForceStart_Click, online));
        menu.IsOpen = true;
    }

    /// <summary>对端卡右键：只读对象——连接设置与刷新（对端不可直接操作）。</summary>
    private void OpenPeerMenu()
    {
        _selectedIsSelf = false;
        _selectedJobId = null;
        _selPnetActive = _selNic = false;
        RefreshSelectionPanels();

        // 对端卡清单：刷新/属性（只读）+ 连接设置（对端不可直接操作）
        var menu = NewMenu();
        menu.Items.Add(Mi("刷新(_R)", MenuRefresh_Click));
        menu.Items.Add(Mi("属性（只读）(_P)", MenuPeerProps_Click));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("连接设置（对端可达性）(_C)...", MenuComm_Click));
        menu.IsOpen = true;
    }

    /// <summary>对端属性（只读）：对端卡清单项；数据=status 快照只读转述，
    /// 与双击对端卡同路径（NodeDoubleClicked→ShowHost(false)）——不冒充对端视角的 ServerPropertiesDialog（那是对本机 WMI 的编辑视图）。</summary>
    private void MenuPeerProps_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSnap is null)
        {
            MessageBoxEx.Show(this, "服务不可达，无法读取对端状态。", "对端属性", MsgBoxKind.Warn);
            return;
        }
        RefreshSelectionPanels(); // 已置 _selectedIsSelf=false → PropTree.ShowHost(false, …)
    }

    private void OpenBlankMenu()
    {
        // 空白区右键菜单项：创建私有网▶Socket / 创建应用服务 / 显示在线日志 / 显示属性 / 交换位置 / 向导
        var menu = NewMenu();
        menu.Items.Add(Mi("刷新(_R)", MenuRefresh_Click));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("创建私有网▶Socket(_N)", MenuPnetCreate_Click, _lastCfg is not null));
        menu.Items.Add(Mi("创建应用服务(_J)", MenuJobNew_Click, _lastCfg is not null));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("显示在线日志(_O)", MiViewMsg_Click));
        menu.Items.Add(Mi("显示属性详细信息(_P)", MiViewDetail_Click));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("交换主机位置(_S)", MenuSwap_Click));
        menu.Items.Add(Mi("配置向导(_W)...", MenuWizard_Click));
        menu.IsOpen = true;
    }

    // ============ 配置落盘 ============

    private async void SaveConfigFlow(ClusterConfig cfg, string doneMsg)
    {
        // 双通道：本地落盘（服务不在线也能保存）+ 管道热加载（在线时立即生效）
        try { ConfigStore.Save(cfg); } catch (Exception ex)
        {
            MessageBoxEx.Show(this, $"配置保存失败：{ex.Message}", "配置保存", MsgBoxKind.Error);
            return;
        }
        var (ok, err) = await Task.Run(() => GuiPipe.SaveConfig(cfg));
        if (ok) GuiLocalLog.Info($"{doneMsg}（已热加载生效）");
        else GuiLocalLog.Warn($"{doneMsg}（服务不在线，仅落盘；服务启动后生效）");
        PollOnce();
    }

    // ============ 向导承载 ============

    private void OpenWizard()
    {
        if (_wizardWin is null || !_wizardWin.IsLoaded)
        {
            _wizardWin = new WizardWindow { Owner = this };
            _wizardWin.Closed += (_, _) => PollOnce();
            _wizardWin.Show();
        }
        else _wizardWin.Activate();
    }

    private void OnMsgCollapsed()
    {
        MsgHost.Height = MsgBar.IsCollapsed ? 0 : 150;
        MiViewMsg.IsChecked = !MsgBar.IsCollapsed;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        // 快捷键五连：创建/修改/带入/带出/切换；Ctrl+W 配置向导为扩展项
        switch (e.Key)
        {
            case Key.N: if (MiJobCreate.IsEnabled) MenuJobNew_Click(this, e); e.Handled = true; break;
            case Key.M: MenuJobModify_Click(this, e); e.Handled = true; break;
            case Key.I: MenuBringIn_Click(this, e); e.Handled = true; break;
            case Key.O: MenuBringOut_Click(this, e); e.Handled = true; break;
            case Key.S: MenuSwitch_Click(this, e); e.Handled = true; break;
            case Key.W: MenuWizard_Click(this, e); e.Handled = true; break;
        }
    }
}
