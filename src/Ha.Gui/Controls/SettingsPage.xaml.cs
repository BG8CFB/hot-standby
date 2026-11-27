using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>设置页的一个分组。</summary>
public sealed class SettingsGroup
{
    public SettingsGroup(string id, string name, string iconKey, string description, bool needsConfig = true)
    {
        Id = id;
        Name = name;
        IconKey = iconKey;
        Description = description;
        NeedsConfig = needsConfig;
    }

    public string Id { get; }
    public string Name { get; }
    public string IconKey { get; }
    public string Description { get; }
    /// <summary>还没有配置集群时是否可用（控制台、备份与危险操作不依赖集群配置）。</summary>
    public bool NeedsConfig { get; }

    /// <summary>列表里显示用的图标。</summary>
    public Geometry? Icon { get; set; }
}

/// <summary>设置页上的一个入口按钮：要么直接绑定命令，要么交给主窗口打开对应对话框（OpenSetting）。</summary>
public sealed record SettingsAction(string Text, ICommand? Command = null, string? OpenKey = null, bool Dangerous = false, string? Hint = null, object? Parameter = null);

/// <summary>
/// 设置页外壳：分组列表 + 每组的说明、当前取值摘要与入口。入口打开现有的对话框（本批不改对话框）；
/// 没有集群配置时依赖配置的分组置灰并说明原因（GUI-40）。内容只在取值真的变化时重建，滚动位置不被轮询打断。
/// </summary>
public partial class SettingsPage : UserControl
{
    private readonly IShell _shell;
    private ClusterViewState? _view;
    private ClusterConfig? _cfg;
    private string _renderedKey = "";
    private SettingsGroup? _selected;

    public static readonly IReadOnlyList<SettingsGroup> Groups = new[]
    {
        new SettingsGroup("network", "心跳与网络", "GeoGlobe", "两台服务器之间怎么互相探测、走哪个地址和端口。"),
        new SettingsGroup("witness", "仲裁见证", "GeoBroadcast", "用来区分「对端宕机」与「网络中断」的第三方地址。"),
        new SettingsGroup("vip", "虚拟 IP", "GeoTag", "随主节点漂移的对外服务地址，以及它绑在哪块网卡上。"),
        new SettingsGroup("failback", "回切策略", "GeoSwapSides", "原主节点恢复后，是否以及何时切回。"),
        new SettingsGroup("services", "受控服务", "GeoAppWindow", "切换时随主备角色一起启停的 Windows 服务。"),
        new SettingsGroup("schedule", "同步限速与调度", "GeoTasks", "每个任务的限速、兜底扫描间隔、首次全量同步时段都在任务里设置。"),
        new SettingsGroup("alert", "告警通知", "GeoBell", "系统盘使用率告警与外部通知（事件钩子）。"),
        new SettingsGroup("advanced", "高级", "GeoWrench", "不常改的参数：附加传输地址、接管前的数据滞后上限等。"),
        new SettingsGroup("console", "控制台", "GeoMonitor", "控制台自己的行为：刷新间隔、事件页保留条数、开机自动启动。", needsConfig: false),
        new SettingsGroup("backup", "备份与危险操作", "GeoDownload", "把集群配置另存为文件，或从备份恢复。", needsConfig: false),
    };

    public SettingsPage(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        foreach (var g in Groups)
        {
            g.Icon = TryFindResource(g.IconKey) as Geometry;
            GroupList.Items.Add(g);
        }
        GroupList.SelectedIndex = 0;
        // 列表项容器要等布局之后才生成：容器生成出来的那一刻按最近一次的配置状态补一遍可用性
        GroupList.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (GroupList.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
                RefreshAvailability();
        };
    }

    private bool _hasConfig = true;

    /// <summary>按「有没有集群配置」刷新各分组的可用性：依赖配置的分组置灰，原因写在工具提示里（GUI-40）。</summary>
    private void RefreshAvailability()
    {
        for (var i = 0; i < GroupList.Items.Count; i++)
        {
            if (GroupList.Items[i] is not SettingsGroup g) continue;
            var container = GroupList.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
            if (container is null) continue;
            var enabled = _hasConfig || !g.NeedsConfig;
            if (container.IsEnabled == enabled) continue;
            container.IsEnabled = enabled;
            ToolTipService.SetShowOnDisabled(container, true);
            if (enabled) container.ClearValue(ToolTipProperty);
            else container.ToolTip = "还没有配置集群：先运行「配置集群」";
        }
    }

    /// <summary>每轮刷新：记住取值，内容只在变化时重建。</summary>
    public void Apply(ClusterViewState view, ClusterConfig? cfg)
    {
        _view = view;
        _cfg = cfg;
        _hasConfig = cfg is not null;
        RefreshAvailability();
        // 没有配置时若停在依赖配置的分组上，退到第一个可用分组
        if (!_hasConfig && _selected is { NeedsConfig: true })
        {
            GroupList.SelectedIndex = IndexOfFirstAvailable(_hasConfig);
            return;
        }
        Render(force: false);
    }

    private int IndexOfFirstAvailable(bool _hasConfig)
    {
        for (var i = 0; i < Groups.Count; i++)
            if (_hasConfig || !Groups[i].NeedsConfig) return i;
        return 0;
    }

    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;   // SelectedIndex 的初值在 InitializeComponent 内触发
        _selected = GroupList.SelectedItem as SettingsGroup;
        Render(force: true);
    }

    /// <summary>选中指定分组（「重新出示配对码」等入口跳转过来时用）。</summary>
    public void SelectGroup(string id)
    {
        for (var i = 0; i < Groups.Count; i++)
            if (Groups[i].Id == id) GroupList.SelectedIndex = i;
    }

    // ============ 内容 ============

    private void Render(bool force)
    {
        if (_selected is null) return;
        var cfg = _cfg;
        var key = $"{_selected.Id}|{cfg?.ConfigRevision}|{cfg?.SyncJobs?.Count}|{_view?.State}|{_view?.ServiceUp}|{_view?.InMaintenance}";
        if (!force && key == _renderedKey) return;
        _renderedKey = key;

        ContentHost.Children.Clear();
        ContentHost.Children.Add(Text(_selected.Name, Tokens.FontPageTitle, StaticBrushes.Text, FontWeights.Bold, new Thickness(0, 0, 0, 4)));
        ContentHost.Children.Add(Text(_selected.Description, Tokens.FontBody, StaticBrushes.TextSecondary, FontWeights.Normal, new Thickness(0, 0, 0, 16)));

        if (_view is { ServiceUp: false } && cfg is not null)
        {
            var offline = new Border
            {
                Background = StaticBrushes.WarnLight, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 16), Child = Text("HotHA 服务没有运行：这里仍可以修改设置，保存后等服务启动再生效。",
                    Tokens.FontBody, StaticBrushes.WarningText, FontWeights.Normal, new Thickness(0)),
            };
            ContentHost.Children.Add(offline);
        }

        var summary = Summary(_selected.Id, cfg, _view);
        if (summary.Count > 0)
        {
            ContentHost.Children.Add(Text("当前设置", Tokens.FontCaption, StaticBrushes.TextSecondary, FontWeights.Normal, new Thickness(0, 0, 0, 6)));
            var card = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
            foreach (var row in summary)
            {
                var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(Text(row.Name, Tokens.FontBody, StaticBrushes.TextSecondary, FontWeights.Normal, new Thickness(0, 0, 12, 0)));
                var value = Text(row.Value, Tokens.FontBody, StaticBrushes.Text, FontWeights.Normal, new Thickness(0));
                Grid.SetColumn(value, 1);
                grid.Children.Add(value);
                card.Children.Add(grid);
            }
            ContentHost.Children.Add(new Border
            {
                Background = StaticBrushes.Bg, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8), Child = card,
            });
        }

        var entryRow = new WrapPanel { Margin = new Thickness(0, 16, 0, 16), Orientation = Orientation.Horizontal };
        foreach (var action in Actions(_selected.Id))
        {
            if (action.Dangerous) continue;   // 危险操作单独排成红字区
            var button = MakeButton(action, new Thickness(0, 0, 8, 8));
            button.VerticalAlignment = VerticalAlignment.Top;
            entryRow.Children.Add(button);
        }
        ContentHost.Children.Add(entryRow);

        if (_selected.Id == "backup")
        {
            ContentHost.Children.Add(new Border { Height = 1, Background = StaticBrushes.Line, Margin = new Thickness(0, 24, 0, 16) });
            ContentHost.Children.Add(Text("危险操作", Tokens.FontEmphasis, StaticBrushes.DangerText, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
            ContentHost.Children.Add(Text("清除后本机不再参与集群，需要重新运行「配置集群」。已经同步的业务数据不受影响。",
                Tokens.FontBody, StaticBrushes.TextSecondary, FontWeights.Normal, new Thickness(0, 0, 0, 8)));
        }
        foreach (var action in Actions(_selected.Id))
        {
            if (!action.Dangerous) continue;
            ContentHost.Children.Add(MakeButton(action, new Thickness(0, 0, 0, 16)));
        }
    }

    private CommandButton MakeButton(SettingsAction action, Thickness margin)
    {
        var b = new CommandButton
        {
            Content = action.Text,
            Margin = margin,
            HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)FindResource(action.Dangerous ? "BtnDanger" : "BtnSecondary"),
            Hint = action.Hint ?? "",
        };
        if (action.Command is not null)
        {
            b.Command = action.Command;
            b.CommandParameter = action.Parameter;
            b.DisabledReason = _shell.UnavailableReason(action.Command, action.Parameter) ?? "";
        }
        else
        {
            b.Click += (_, _) => _shell.OpenSetting(action.OpenKey ?? "");
        }
        return b;
    }

    private static TextBlock Text(string text, double size, Brush brush, FontWeight weight, Thickness margin) => new()
    {
        Text = text, FontSize = size, Foreground = brush, FontWeight = weight, Margin = margin, TextWrapping = TextWrapping.Wrap,
    };

    // ---- 各分组的当前取值 ----

    private IReadOnlyList<DetailRow> Summary(string id, ClusterConfig? cfg, ClusterViewState? view)
    {
        // 「控制台」是控制台自己的偏好，不依赖集群配置；其余分组没有配置时没有可显示的取值
        if (id == "console")
        {
            return new List<DetailRow>
            {
                new("状态刷新间隔", $"{_pollSeconds} 秒"),
                new("事件页保留条数", _eventLimit <= 0 ? "不限制" : $"{_eventLimit} 条"),
            };
        }
        if (cfg is null) return Array.Empty<DetailRow>();
        var hb = cfg.Heartbeat;
        var fb = cfg.Failback;
        var vip = cfg.Vip;
        string YesNo(bool v) => v ? "开启" : "关闭";
        string Seconds(int ms) => $"{Math.Round(ms / 1000.0, 2)} 秒";
        switch (id)
        {
            case "network":
            {
                var links = hb.ExtraLinks?.Count ?? 0;
                return new List<DetailRow>
                {
                    new("集群名", cfg.Name),
                    new("本机心跳地址", cfg.Self?.LocalAddress is { Length: > 0 } selfIp ? $"{selfIp}（UDP {hb.Port}）" : "自动选择"),
                    new("心跳间隔", Seconds(hb.IntervalMs)),
                    new("判定离线所需丢失次数", $"{hb.DeadThreshold} 次"),
                    new("对端节点", cfg.Peer?.PeerAddress is { Length: > 0 } peerAddr
                        ? $"{peerAddr}（心跳 {hb.PeerPort?.ToString() ?? "同本机"}，传输 {cfg.PeerTransferPort?.ToString() ?? "同本机"}）"
                        : "还没有加入"),
                    new("本机传输端口", $"TCP {cfg.TransferPort}"),
                    new("附加心跳链路", links == 0 ? "没有" : $"{links} 条"),
                };
            }
            case "witness":
                return new List<DetailRow>
                {
                    new("主见证地址", hb.WitnessAddress ?? "未配置"),
                    new("附加见证地址", hb.WitnessAddresses is { Count: > 0 } extra ? string.Join("、", extra) : "没有"),
                    new("探测方式", hb.WitnessProbeMode == "Tcp" ? $"TCP 端口 {hb.WitnessTcpPort}" : "ping"),
                    new("探测超时", $"{hb.ProbeTimeoutMs} 毫秒"),
                    new("确认次数", $"{hb.WitnessConfirmCount} 次"),
                    new("网络隔离时停止本机的受控服务", YesNo(hb.StopAppsWhenIsolated)),
                    new("接管前允许的数据滞后上限", hb.MaxReplicaLagSec > 0 ? $"{hb.MaxReplicaLagSec} 秒" : "不限制"),
                };
            case "vip":
                return new List<DetailRow>
                {
                    new("虚拟 IP", string.IsNullOrEmpty(vip.Ip) ? "未配置" : $"{vip.Ip}/{vip.PrefixLength}"),
                    new("绑定网卡", vip.AdapterName ?? "自动选择"),
                    new("备用网卡", string.IsNullOrEmpty(vip.FailoverAdapterName) ? "没有" : vip.FailoverAdapterName!),
                    new("网卡故障确认时间", vip.NicErrorDelayMs > 0 ? $"{vip.NicErrorDelayMs} 毫秒" : "立即"),
                };
            case "failback":
                return new List<DetailRow>
                {
                    new("回切策略", fb.IsAuto ? "自动回切" : "手动回切"),
                    new("原主机稳定时长", $"{fb.PeerStableSec} 秒"),
                    new("数据持续追平时长", $"{fb.ResyncGateSec} 秒"),
                    new("切换前校验数据一致性", YesNo(fb.VerifyBeforeSwitch)),
                    new("允许的偏差文件数", fb.DeviationFiles.ToString()),
                };
            case "services":
            {
                var rows = new List<DetailRow>();
                var live = view?.ServiceUp == true;
                var i = 0;
                foreach (var svc in cfg.GuardedServices)
                {
                    i++;
                    var status = live ? view?.LiveServices.FirstOrDefault(g => g.ServiceName.Equals(svc, StringComparison.OrdinalIgnoreCase))?.Status : null;
                    rows.Add(new DetailRow($"受控服务 {i}", string.IsNullOrEmpty(status) ? svc : $"{svc}（{status}）"));
                }
                if (rows.Count == 0) rows.Add(new DetailRow("受控服务", "没有"));
                rows.Add(new DetailRow("受控服务自愈", cfg.AppMonitor.Enabled
                    ? $"开启，每 {cfg.AppMonitor.IntervalSec} 秒巡检，{cfg.AppMonitor.WindowSec} 秒内最多自动重启 {cfg.AppMonitor.RestartLimit} 次"
                    : "关闭"));
                return rows;
            }
            case "schedule":
            {
                var rows = new List<DetailRow>();
                foreach (var job in cfg.SyncJobs)
                {
                    var p = ClusterStatusMapper.JobParameters(job);
                    string Pick(string name) => p.FirstOrDefault(x => x.Name == name)?.Value ?? "";
                    var parts = new List<string>();
                    if (Pick("限速") is { Length: > 0 } rate) parts.Add($"限速 {rate}");
                    if (Pick("兜底扫描间隔") is { Length: > 0 } scan) parts.Add($"扫描间隔 {scan}");
                    if (Pick("首次全量同步时段") is { Length: > 0 } win) parts.Add($"全量同步时段 {win}");
                    rows.Add(new DetailRow(ClusterStatusMapper.JobName(job), parts.Count == 0 ? "默认" : string.Join("；", parts)));
                }
                if (rows.Count == 0) rows.Add(new DetailRow("同步任务", "还没有同步任务"));
                return rows;
            }
            case "alert":
                return new List<DetailRow>
                {
                    new("系统盘使用率告警阈值", cfg.DiskWarnPercent > 0 ? $"{cfg.DiskWarnPercent}%" : "关闭"),
                    new("事件钩子", cfg.EventHooks is { Count: > 0 } hooks ? $"{hooks.Count} 条（在配置目录的事件钩子文件里维护）" : "没有"),
                };
            case "advanced":
                return new List<DetailRow>
                {
                    new("附加传输地址", cfg.TransferAddresses is { Count: > 0 } ta ? string.Join("、", ta) : "没有"),
                    new("心跳超时即切换", YesNo(hb.FailOnHeartbeatOnly)),
                    new("免费 ARP 广播次数", vip.GratuitousArpCount.ToString()),
                    new("对端心跳端口", hb.PeerPort?.ToString() ?? "同本机"),
                };
            default:
                return Array.Empty<DetailRow>();
        }
    }

    private int _pollSeconds = 2;
    private int _eventLimit = EventFeed.DefaultLimit;

    /// <summary>「控制台」分组摘要里显示当前生效的刷新间隔与保留条数。</summary>
    public void SetConsolePrefs(int pollSeconds, int eventLimit)
    {
        _pollSeconds = pollSeconds;
        _eventLimit = eventLimit;
    }

    // ---- 各分组的入口 ----

    private IReadOnlyList<SettingsAction> Actions(string id)
    {
        var c = _shell.Commands;
        switch (id)
        {
            case "network":
                return new[]
                {
                    new SettingsAction("编辑心跳与网络", OpenKey: "cluster"),
                    new SettingsAction("设置对端节点", OpenKey: "peer"),
                };
            case "witness":
                return new[] { new SettingsAction("编辑仲裁见证", OpenKey: "cluster") };
            case "vip":
                return new[] { new SettingsAction("编辑虚拟 IP", OpenKey: "cluster") };
            case "failback":
                return new[] { new SettingsAction("编辑回切策略", OpenKey: "cluster") };
            case "services":
                return new[] { new SettingsAction("编辑受控服务", OpenKey: "services") };
            case "schedule":
                return new[] { new SettingsAction("去同步任务页编辑", c.Navigate, Parameter: PageKind.Tasks) };
            case "alert":
                return new[]
                {
                    new SettingsAction("编辑告警设置", OpenKey: "cluster"),
                    new SettingsAction("打开配置目录", OpenKey: "configdir", Hint: "事件钩子等高级设置在配置目录里维护"),
                };
            case "advanced":
                return new[] { new SettingsAction("编辑高级设置", OpenKey: "cluster") };
            case "console":
                return new[] { new SettingsAction("打开控制台设置", OpenKey: "console") };
            case "backup":
                return new[]
                {
                    new SettingsAction("备份配置", c.Backup),
                    new SettingsAction("从备份恢复", c.Restore),
                    new SettingsAction("清除本机集群配置", c.ClearConfig, Dangerous: true),
                };
            default:
                return Array.Empty<SettingsAction>();
        }
    }
}
