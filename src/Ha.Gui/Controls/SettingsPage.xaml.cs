using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Settings;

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

/// <summary>不承载表单的分组（同步限速与调度、备份与危险操作）上的一个入口按钮：直接绑定命令，或交给主窗口打开对应对话框。</summary>
public sealed record SettingsAction(string Text, ICommand? Command = null, string? OpenKey = null, bool Dangerous = false, string? Hint = null, object? Parameter = null);

/// <summary>
/// 设置页（规格 2/2 §5.2）。每个需要改参数的分组是一个真正的表单（Settings/ 下的 UserControl）：字段就地显示当前值，
/// 改过之后点这一组右下角的「应用」，经统一的保存流程提交——带修订号、按应答分级提示、服务端拒绝时原因显示到字段下面。
/// 表单实例在轮询与分组切换之间保持不变：输入不会被刷新打断；配置在别处更新过而本组还有未应用的修改时，如实提示而不是悄悄重载。
/// 没有集群配置时依赖配置的分组置灰并说明原因（GUI-40）。
/// </summary>
public partial class SettingsPage : UserControl
{
    private readonly IShell _shell;
    private readonly Dictionary<string, SettingsForm> _forms = new(StringComparer.Ordinal);
    private ClusterViewState? _view;
    private ClusterConfig? _cfg;
    private string _renderedKey = "";
    private SettingsGroup? _selected;
    private SettingsForm? _form;
    private bool _hasConfig = true;
    /// <summary>表单打开期间配置在别处被更新过，而本组还有未应用的修改（不能自动重载）。</summary>
    private bool _stale;
    private string _status = "";
    private int _pollSeconds = 2;
    private int _eventLimit = EventFeed.DefaultLimit;

    /// <summary>控制台分组应用成功：新的刷新间隔（秒）与事件保留条数（0 = 不限制）。主窗口据此立即生效。</summary>
    public event Action<int, int>? ConsolePrefsChanged;

    public static readonly IReadOnlyList<SettingsGroup> Groups = new[]
    {
        new SettingsGroup("network", "心跳与网络", "GeoGlobe", "两台服务器之间怎么互相探测、走哪个地址和端口。"),
        new SettingsGroup("witness", "仲裁见证", "GeoBroadcast", "用来区分「对端宕机」与「网络中断」的第三方地址，以及防脑裂的几道保险。"),
        new SettingsGroup("vip", "虚拟 IP", "GeoTag", "随主节点漂移的对外服务地址，以及它绑在哪块网卡上。"),
        new SettingsGroup("failback", "回切策略", "GeoSwapSides", "原主节点恢复后，是否以及何时回切。"),
        new SettingsGroup("services", "受控服务", "GeoAppWindow", "切换时随主备角色一起启停的 Windows 服务，以及它们的自愈。"),
        new SettingsGroup("schedule", "同步限速与调度", "GeoTasks", "每个任务的限速、兜底扫描间隔、首次全量同步时段都在任务里设置。"),
        new SettingsGroup("alert", "告警通知", "GeoBell", "系统盘使用率告警，以及关键事件的外部通知。"),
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

    /// <summary>每轮刷新：配置修订号变了且本组没有未应用的修改时重新载入表单；只读的实时信息顺手更新。</summary>
    public void Apply(ClusterViewState view, ClusterConfig? cfg)
    {
        _view = view;
        _cfg = cfg;
        _hasConfig = cfg is not null;
        RefreshAvailability();
        // 没有配置时若停在依赖配置的分组上，退到第一个可用分组
        if (!_hasConfig && _selected is { NeedsConfig: true })
        {
            GroupList.SelectedIndex = IndexOfFirstAvailable();
            return;
        }
        if (_renderedKey != RenderKey()) Render(force: true);
        else SyncForm();
    }

    private string RenderKey() => $"{_selected?.Id}|{_hasConfig}|{_view?.ServiceUp == false && _hasConfig}";

    private int IndexOfFirstAvailable()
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

    /// <summary>选中指定分组（主窗口「受控服务」「控制台」「心跳与网络」等入口跳转过来时用）。</summary>
    public void SelectGroup(string id)
    {
        for (var i = 0; i < Groups.Count; i++)
            if (Groups[i].Id == id) GroupList.SelectedIndex = i;
    }

    // ============ 内容 ============

    private SettingsForm? FormFor(SettingsGroup group)
    {
        if (!group.NeedsForm()) return null;
        if (!_forms.TryGetValue(group.Id, out var form))
        {
            form = CreateForm(group.Id);
            form.StateChanged += (_, _) => UpdateFooter();
            if (form is ConsoleSettings console)
            {
                console.LoadPrefs(_pollSeconds, _eventLimit);
                console.PrefsApplied += (seconds, limit) =>
                {
                    _pollSeconds = seconds;
                    _eventLimit = limit;
                    _status = "已保存并生效";
                    ConsolePrefsChanged?.Invoke(seconds, limit);
                    UpdateFooter();
                };
            }
            _forms[group.Id] = form;
        }
        return form;
    }

    private SettingsForm CreateForm(string id) => id switch
    {
        "network" => new NetworkSettings(_shell),
        "witness" => new WitnessSettings(_shell),
        "vip" => new VipSettings(_shell),
        "failback" => new FailbackSettings(_shell),
        "services" => new ServicesSettings(_shell),
        "alert" => new AlertSettings(_shell),
        "console" => new ConsoleSettings(_shell),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "没有这个设置分组"),
    };

    private void Render(bool force)
    {
        if (_selected is null) return;
        _renderedKey = RenderKey();
        _stale = false;
        HeaderTitle.Text = _selected.Name;
        HeaderHint.Text = _selected.Description;
        HeaderNotice.Visibility = Visibility.Collapsed;

        // 服务没有运行时仍可以改设置：保存只写本机配置，服务启动后再生效
        if (_hasConfig && _view is { ServiceUp: false } && _selected.NeedsForm())
        {
            HeaderNotice.Visibility = Visibility.Visible;
            HeaderNoticeText.Text = "HotHA 服务没有运行：这里仍可以修改设置，保存后等服务启动再生效。";
        }

        ContentHost.Children.Clear();
        _form = null;
        switch (_selected.Id)
        {
            case "schedule":
                RenderSchedule();
                break;
            case "backup":
                RenderBackup();
                break;
            default:
                if (FormFor(_selected) is { } form)
                {
                    _form = form;
                    ContentHost.Children.Add(form);
                    // 表单带着未应用的修改时保留现场：服务在线/离线翻转、来回切换分组都不重填（R3G-05）；
                    // 配置在别处更新过的提示交给 SyncForm 的 stale 机制（Dirty 时只标注不覆盖）
                    if (_cfg is not null && !form.Dirty && form.LoadedRevision != _cfg.ConfigRevision) form.LoadFrom(_cfg);
                    _status = "";
                }
                break;
        }
        UpdateFooter();
    }

    private void SyncForm()
    {
        if (_form is null) return;
        if (_cfg is { } cfg && _form.LoadedRevision != cfg.ConfigRevision)
        {
            if (_form.Dirty || _form.Busy) _stale = true;
            else
            {
                _form.LoadFrom(cfg);
                _stale = false;
                _status = "";
            }
        }
        _form.OnLiveUpdate(_view ?? ClusterStatusMapper.Map(null, _cfg, null, null, DateTime.Now, Environment.MachineName));
        UpdateFooter();
    }

    private void UpdateFooter()
    {
        if (_form is null)
        {
            Footer.Visibility = Visibility.Collapsed;
            return;
        }
        Footer.Visibility = Visibility.Visible;
        BtnApply.IsEnabled = !_form.Busy;
        BtnApply.Content = _form.Busy ? "正在应用…" : "应用";
        BtnRevert.Visibility = _form.Dirty && !_form.Busy ? Visibility.Visible : Visibility.Collapsed;
        var offline = _hasConfig && _view is { ServiceUp: false };
        string text;
        Brush brush;
        if (_form.TopError is { } error)
        {
            text = error;
            brush = StaticBrushes.DangerText;
        }
        else if (_form.Busy)
        {
            text = "正在保存，请稍候…";
            brush = StaticBrushes.TextSecondary;
        }
        else if (_stale)
        {
            text = "配置在别处更新过。你还没有应用的修改已保留：应用时只提交这一组的内容；也可以点「还原修改」载入最新值。";
            brush = StaticBrushes.WarningText;
        }
        else if (_form.Dirty)
        {
            text = offline ? "有尚未应用的修改。HotHA 服务没有运行，应用后等服务启动再生效。" : "有尚未应用的修改";
            brush = StaticBrushes.TextSecondary;
        }
        else
        {
            text = _status.Length > 0 ? _status : offline ? "HotHA 服务没有运行，保存后等服务启动再生效。" : "";
            brush = StaticBrushes.TextSecondary;
        }
        StatusText.Text = text;
        StatusText.Foreground = brush;
    }

    private async void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplyAsync();
        }
        catch (Exception ex)
        {
            // 保存流程自己会说明失败；这里是流程之外的异常
            GuiLocalLog.Error("应用设置时出现内部错误：" + ex);
            if (_form is { Busy: true } form) form.FinishBusy();
        }
    }

    /// <summary>
    /// 「应用」当前分组：以最新的配置为基底，只提交这一组的内容；保存流程自己带修订号、分级提示、超时回读、离线落本机。
    /// 保存进行中再次触发不会重复提交。返回是否已保存。
    /// </summary>
    internal async Task<bool> ApplyAsync()
    {
        if (_form is null || _form.Busy) return false;
        var latest = ConfigStore.TryLoad() ?? _cfg;
        if (latest is null)
        {
            _form.ShowTopError("本机还没有集群配置：请先运行「配置集群」。");
            return false;
        }
        var name = _selected?.Name ?? "设置";
        var saved = await _form.ApplyAsync(latest, (cfg, revision) =>
            FormSaveFlow.SaveAsync(_shell.Service, _shell.Operations, cfg, revision, $"修改设置「{name}」",
                _shell.OwnerWindow, Token, _shell.ShowToast));
        if (saved)
        {
            _stale = false;
            if (_form.LastSummary is { Length: > 0 } summary) _status = summary;
        }
        UpdateFooter();
        return saved;
    }

    /// <summary>当前选中的分组 Id。</summary>
    internal string SelectedGroupId => _selected?.Id ?? "";

    /// <summary>底部一行左侧的状态文字（有未应用的修改 / 保存结论 / 错误）。</summary>
    internal string FooterStatus => StatusText.Text;

    /// <summary>当前分组承载的表单是否正处在「有未应用的修改」。</summary>
    internal bool FormDirty => _form?.Dirty == true;

    /// <summary>当前分组的标题。</summary>
    internal string Header => HeaderTitle.Text;

    private CancellationToken Token => _shell.OwnerWindow is ILifetimeSource source ? source.Lifetime : CancellationToken.None;

    private void BtnRevert_Click(object sender, RoutedEventArgs e)
    {
        if (_form is null || _form.Busy) return;
        if (_cfg is not null) _form.LoadFrom(_cfg);
        _stale = false;
        _status = "";
        UpdateFooter();
    }

    private void RenderSchedule()
    {
        var rows = new List<DetailRow>();
        if (_cfg is not null)
        {
            foreach (var job in _cfg.SyncJobs)
            {
                var p = ClusterStatusMapper.JobParameters(job);
                string Pick(string name) => p.FirstOrDefault(x => x.Name == name)?.Value ?? "";
                var parts = new List<string>();
                if (Pick("限速") is { Length: > 0 } rate) parts.Add($"限速 {rate}");
                if (Pick("兜底扫描间隔") is { Length: > 0 } scan) parts.Add($"扫描间隔 {scan}");
                if (Pick("首次全量同步时段") is { Length: > 0 } win) parts.Add($"全量同步时段 {win}");
                rows.Add(new DetailRow(ClusterStatusMapper.JobName(job), parts.Count == 0 ? "默认" : string.Join("；", parts)));
            }
        }
        if (rows.Count == 0) rows.Add(new DetailRow("同步任务", _cfg is null ? "还没有配置集群" : "还没有同步任务"));
        AddSummaryCard(rows);
        var button = MakeButton(new SettingsAction("去同步任务页编辑", _shell.Commands.Navigate, Parameter: PageKind.Tasks), new Thickness(0, 16, 0, 0));
        ContentHost.Children.Add(button);
    }

    private void RenderBackup()
    {
        ContentHost.Children.Add(Text("备份文件里有同步任务的数据库密码，请妥善保管；不含集群密钥。", Tokens.FontCaption, StaticBrushes.TextSecondary, new Thickness(0, 0, 0, 12)));
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(MakeButton(new SettingsAction("备份配置…", _shell.Commands.Backup), new Thickness(0, 0, 8, 0)));
        row.Children.Add(MakeButton(new SettingsAction("从备份恢复…", _shell.Commands.Restore), new Thickness(0, 0, 8, 0)));
        ContentHost.Children.Add(row);

        ContentHost.Children.Add(new Border { Height = 1, Background = StaticBrushes.Line, Margin = new Thickness(0, 24, 0, 16) });
        var zone = new Border { Style = (Style)FindResource("DangerZone") };
        var panel = new StackPanel();
        panel.Children.Add(Text("危险操作", Tokens.FontEmphasis, StaticBrushes.DangerText, new Thickness(0, 0, 0, 4)));
        panel.Children.Add(Text("清除后本机不再参与集群，需要重新运行「配置集群」。已经同步的业务数据不受影响。", Tokens.FontBody, StaticBrushes.Text, new Thickness(0, 0, 0, 12)));
        panel.Children.Add(MakeButton(new SettingsAction("清除本机集群配置…", _shell.Commands.ClearConfig, Dangerous: true), new Thickness(0)));
        zone.Child = panel;
        ContentHost.Children.Add(zone);
    }

    private void AddSummaryCard(IReadOnlyList<DetailRow> rows)
    {
        var card = new StackPanel();
        foreach (var row in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(Text(row.Name, Tokens.FontBody, StaticBrushes.TextSecondary, new Thickness(0, 0, 12, 0)));
            var value = Text(row.Value, Tokens.FontBody, StaticBrushes.Text, new Thickness(0));
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            card.Children.Add(grid);
        }
        ContentHost.Children.Add(new Border
        {
            Style = (Style)FindResource("SummaryCard"),
            Child = card,
        });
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

    private static TextBlock Text(string text, double size, Brush brush, Thickness margin) => new()
    {
        Text = text, FontSize = size, Foreground = brush, Margin = margin, TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>主窗口把当前生效的控制台偏好交给「控制台」分组显示。</summary>
    public void SetConsolePrefs(int pollSeconds, int eventLimit)
    {
        _pollSeconds = pollSeconds;
        _eventLimit = eventLimit;
        if (_forms.TryGetValue("console", out var form) && form is ConsoleSettings console) console.LoadPrefs(pollSeconds, eventLimit);
    }

    // ---- 各分组的入口（不承载表单的分组） ----

    private IReadOnlyList<SettingsAction> Actions(string id) => id switch
    {
        "schedule" => new[] { new SettingsAction("去同步任务页编辑", _shell.Commands.Navigate, Parameter: PageKind.Tasks) },
        "backup" => new[]
        {
            new SettingsAction("备份配置…", _shell.Commands.Backup),
            new SettingsAction("从备份恢复…", _shell.Commands.Restore),
            new SettingsAction("清除本机集群配置…", _shell.Commands.ClearConfig, Dangerous: true),
        },
        "alert" => new[] { new SettingsAction("打开配置目录", OpenKey: "configdir", Hint: "外部通知在配置目录里的配置文件中维护") },
        _ => Array.Empty<SettingsAction>(),
    };

    /// <summary>测试与截图工具用：某个分组承载的表单（没有表单的分组为 null）。</summary>
    internal SettingsForm? FormOf(string id) => _forms.TryGetValue(id, out var form) ? form : null;
}

/// <summary>设置分组是否承载表单（需要改参数的分组）。</summary>
public static class SettingsGroupExtensions
{
    /// <summary>「同步限速与调度」与「备份与危险操作」只有入口，没有表单。</summary>
    public static bool NeedsForm(this SettingsGroup group) => group.Id is not ("schedule" or "backup");
}
