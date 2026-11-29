using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 同步任务页：任务表 + 任务详情与操作。列表、详情按钮、右键菜单上的操作全部绑定主窗口的同一个命令对象；
/// 按钮不可用时置灰并在工具提示里写出原因。窗口宽度不到 1200 时详情面板移到列表下方。
/// </summary>
public partial class TasksPage : UserControl
{
    private readonly IShell _shell;
    private readonly List<CommandButton> _actionButtons = new();
    private IReadOnlyList<JobView> _jobs = Array.Empty<JobView>();
    private bool _configPresent;
    private bool _detailBelow;

    /// <summary>当前选中的任务 Id。</summary>
    public string? SelectedJobId { get; private set; }

    public TasksPage(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        ScanButton.Command = shell.Commands.ScanDb;
        BuildAddMenu();
        BuildActions();
        TaskList.ContextMenu = BuildJobMenu();
    }

    // ============ 布局 ============

    /// <summary>true = 详情面板移到列表下方（高 240）；false = 在列表右侧（宽 320）。</summary>
    public void SetDetailBelow(bool below)
    {
        if (_detailBelow == below) return;
        _detailBelow = below;
        if (below)
        {
            Grid.SetColumn(DetailPanel, 0);
            Grid.SetColumnSpan(DetailPanel, 3);
            Grid.SetRow(DetailPanel, 2);
            DetailPanel.Height = 240;
            DetailPanel.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetColumn(DetailPanel, 2);
            Grid.SetColumnSpan(DetailPanel, 1);
            Grid.SetRow(DetailPanel, 0);
            DetailPanel.ClearValue(HeightProperty);
        }
    }

    // ============ 数据 ============

    /// <summary>按映射结果刷新任务表与详情。</summary>
    public void Apply(ClusterViewState view, ClusterConfig? cfg)
    {
        _jobs = view.Jobs;
        _configPresent = cfg is not null;

        var selected = SelectedJobId;
        TaskList.ItemsSource = null;
        TaskList.ItemsSource = _jobs;
        if (selected is not null && _jobs.Any(j => j.Id == selected))
            TaskList.SelectedItem = _jobs.First(j => j.Id == selected);
        else
            SelectedJobId = null;

        // 空状态与服务离线说明
        if (!_configPresent)
        {
            ListEmpty.Icon = TryFindResource("GeoWand") as System.Windows.Media.Geometry;
            ListEmpty.Title = "还没有配置集群";
            ListEmpty.Hint = "先运行「更多 ▸ 配置集群」，再回来添加同步任务";
            ListEmpty.Visibility = Visibility.Visible;
        }
        else if (_jobs.Count == 0)
        {
            ListEmpty.Icon = TryFindResource("GeoInbox") as System.Windows.Media.Geometry;
            ListEmpty.Title = "还没有同步任务";
            ListEmpty.Hint = "点右上角「添加任务」创建第一个任务：一个目录或一个数据库";
            ListEmpty.Visibility = Visibility.Visible;
        }
        else
        {
            ListEmpty.Visibility = Visibility.Collapsed;
        }
        OfflineHint.Visibility = !_configPresent || view.ServiceUp || _jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        OfflineHintText.Text = view.Failure is null
            ? "HotHA 服务没有运行：显示的是本机保存的任务清单，运行状态暂时读不到"
            : view.Failure.Explain();

        RefreshDetail();
        RefreshAddButtonState();
    }

    private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 带初值 / 数据源切换会在 InitializeComponent 期间触发，此时面板还没接线
        if (!IsInitialized) return;
        SelectedJobId = (TaskList.SelectedItem as JobView)?.Id;
        if (SelectedJobId is not null) ScanPanel.Visibility = Visibility.Collapsed;
        RefreshDetail();
    }

    /// <summary>选中指定任务（告警条「查看任务」跳转过来时用）。</summary>
    public void SelectJob(string jobId)
    {
        var job = _jobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) return;
        TaskList.SelectedItem = job;
        TaskList.ScrollIntoView(job);
        RefreshDetail();
    }

    private JobView? Selected => _jobs.FirstOrDefault(j => j.Id == SelectedJobId);

    // ============ 详情面板 ============

    private void RefreshDetail()
    {
        var job = Selected;
        if (job is null)
        {
            DetailEmpty.Visibility = Visibility.Visible;
            DetailBody.Visibility = Visibility.Collapsed;
            return;
        }

        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailBody.Visibility = Visibility.Visible;

        JobName.Text = job.Name;
        JobName.ToolTip = job.Name;
        JobBadge.Text = job.StatusText;
        JobBadge.Tone = job.Tone;
        JobBadge.Glyph = job.Glyph;
        JobKind.Text = job.Enabled ? job.KindText : $"{job.KindText} · 已停用";
        JobFacts.Text = $"延迟 {JobNotes.DisplayStatus(job.LagText)} · 队列 {job.QueueText} · 最后同步 {job.LastSyncText}";
        JobDetail.Text = job.DetailText;
        JobDetail.Visibility = string.IsNullOrEmpty(job.DetailText) ? Visibility.Collapsed : Visibility.Visible;

        // 后台服务的完整状态文字 + 需要解释时的说明（文件任务「来历不明的文件 N 个」：默认不会被删除，只有完全重新同步才清除）
        var status = job.Raw?.Lag;
        JobStatus.Text = string.IsNullOrEmpty(status) ? "" : "后台服务报告：" + JobNotes.DisplayStatus(status);
        JobStatus.ToolTip = status;
        JobStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        NotesList.Children.Clear();
        foreach (var note in JobNotes.NotesFor(job.Definition, status))
        {
            var row = new Border
            {
                Background = StaticBrushes.WarnLight, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 8, 0, 0),
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new StatusIcon { Tone = StatusTone.Warning, Glyph = StatusGlyph.Alert, Diameter = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 6, 0) });
            line.Children.Add(new TextBlock
            {
                Text = note, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap, MaxWidth = 250,
            });
            row.Child = line;
            NotesList.Children.Add(row);
        }

        var hasError = !string.IsNullOrEmpty(job.LastError);
        ErrorSection.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = hasError ? job.LastError! : "";
        ErrorText.ToolTip = job.LastError;

        ParamRows.Children.Clear();
        foreach (var p in job.Parameters)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock
            {
                Text = p.Name, FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top,
            });
            var value = new TextBlock { Text = p.Value, FontSize = Tokens.FontBody, TextWrapping = TextWrapping.Wrap, Foreground = StaticBrushes.Text };
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            ParamRows.Children.Add(grid);
        }

        RefreshActions(job);
    }

    private void CopyErrorButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ErrorText.Text ?? "");
            _shell.ShowToast("错误信息已复制");
        }
        catch
        {
            _shell.ShowToast("剪贴板正被其他程序占用，请手动选中复制");
        }
    }

    // ============ 操作 ============

    private CommandButton _edit = null!, _verify = null!, _stopVerify = null!, _pause = null!, _resume = null!, _disable = null!, _enable = null!, _resync = null!, _delete = null!;

    private void BuildActions()
    {
        var c = _shell.Commands;
        _edit = Button("编辑", c.EditJob, "BtnSecondary", ActionRow);
        _verify = Button("校验数据", c.VerifyJob, "BtnSecondary", ActionRow);
        _stopVerify = Button("停止校验", c.StopVerify, "BtnSecondary", ActionRow);
        _pause = Button("暂停", c.PauseJob, "BtnSecondary", ActionRow);
        _resume = Button("恢复", c.ResumeJob, "BtnSecondary", ActionRow);
        _disable = Button("停用任务", c.ToggleJobEnabled, "BtnSecondary", ActionRow);
        _enable = Button("启用任务", c.ToggleJobEnabled, "BtnSecondary", ActionRow);
        _resync = Button("完全重新同步", c.ResyncJob, "BtnDanger", DangerRow);
        _delete = Button("删除", c.DeleteJob, "BtnDanger", DangerRow);
    }

    private CommandButton Button(string text, ICommand? command, string style, Panel parent)
    {
        var b = new CommandButton
        {
            Content = text, Command = command, Margin = new Thickness(0, 0, 8, 8), Style = (Style)FindResource(style),
        };
        parent.Children.Add(b);
        _actionButtons.Add(b);
        return b;
    }

    private void RefreshActions(JobView job)
    {
        var verifying = _shell.IsVerifying(job.Id);
        _verify.Visibility = verifying ? Visibility.Collapsed : Visibility.Visible;
        _stopVerify.Visibility = verifying ? Visibility.Visible : Visibility.Collapsed;
        _pause.Visibility = job.Condition == JobCondition.Paused ? Visibility.Collapsed : Visibility.Visible;
        _resume.Visibility = job.Condition == JobCondition.Paused ? Visibility.Visible : Visibility.Collapsed;
        _disable.Visibility = job.Enabled ? Visibility.Visible : Visibility.Collapsed;
        _enable.Visibility = job.Enabled ? Visibility.Collapsed : Visibility.Visible;
        foreach (var b in _actionButtons)
        {
            b.CommandParameter = job.Id;
            b.DisabledReason = _shell.UnavailableReason(b.Command, job.Id) ?? "";
        }
    }

    private void BuildAddMenu()
    {
        var menu = new ContextMenu();
        AddButton.Menu = menu;
        AddKind("文件目录", SyncKind.Files);
        AddKind("MySQL", SyncKind.MySql);
        AddKind("PostgreSQL", SyncKind.PostgreSql);
        AddKind("SQL Server", SyncKind.SqlServer);
        // 下拉按钮自己不执行操作：命令在菜单项上，按钮的可用性与置灰原因跟随菜单项
        AddButton.IsEnabledChanged += (_, _) => AddButton.ToolTip = AddButton.IsEnabled ? null : _shell.UnavailableReason(_shell.Commands.AddJob, null);

        void AddKind(string text, SyncKind kind)
        {
            var item = new MenuItem { Header = text, Command = _shell.Commands.AddJob, CommandParameter = kind };
            menu.Items.Add(item);
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e) => RefreshAddButtonState();

    /// <summary>弹出「添加任务」的类型菜单（Ctrl+N）。</summary>
    public void OpenAddMenu() => AddButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>每轮刷新后同步「添加任务」的可用性与置灰原因（未配置集群时不可用）。</summary>
    public void RefreshAddButtonState()
    {
        var can = _shell.Commands.AddJob?.CanExecute(null) == true;
        AddButton.IsEnabled = can;
        ScanButton.DisabledReason = _shell.UnavailableReason(_shell.Commands.ScanDb, null) ?? "";
    }

    // ============ 右键菜单：查看详情 / 编辑 / 删除 / 完全重新同步 / 校验数据 / 暂停或恢复 ============

    private ContextMenu BuildJobMenu()
    {
        var c = _shell.Commands;
        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            // 每次打开按当前选中项重建：菜单项的参数与可用性跟随选中任务
            menu.Items.Clear();
            var id = SelectedJobId;
            menu.Items.Add(Item("查看详情", new RelayCommand(() => { if (id is not null) SelectJob(id); }), id));
            menu.Items.Add(Item("编辑", c.EditJob, id));
            menu.Items.Add(Item("删除", c.DeleteJob, id));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("完全重新同步", c.ResyncJob, id));
            var verifying = _shell.IsVerifying(id ?? "");
            menu.Items.Add(Item(verifying ? "停止校验" : "校验数据", verifying ? c.StopVerify : c.VerifyJob, id));
            var job = Selected;
            var paused = job?.Condition == JobCondition.Paused;
            menu.Items.Add(Item(paused ? "恢复" : "暂停", paused ? c.ResumeJob : c.PauseJob, id));
        };
        return menu;

        MenuItem Item(string header, ICommand? command, object? parameter)
        {
            var item = new MenuItem { Header = header, Command = command, CommandParameter = parameter };
            // 置灰的菜单项也要能把「为什么不可用」提示出来
            ToolTipService.SetShowOnDisabled(item, true);
            item.ToolTip = _shell.UnavailableReason(command, parameter);
            return item;
        }
    }

    /// <summary>右键点在一行上时先选中这一行（菜单作用于所见的那一行）。</summary>
    protected override void OnPreviewMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseRightButtonDown(e);
        if (e.OriginalSource is DependencyObject source && FindAncestor<ListBoxItem>(source) is { } item)
            item.IsSelected = true;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var o = start; o is not null; o = System.Windows.Media.VisualTreeHelper.GetParent(o))
            if (o is T t) return t;
        return null;
    }

    // ============ 自动扫描数据库 ============

    /// <summary>显示扫描结果：每个实例一行，右侧「添加为任务」自动填入连接参数。</summary>
    public void ShowScanResults(IReadOnlyList<DbInstanceRow> rows, string? errorText)
    {
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailBody.Visibility = Visibility.Collapsed;
        ScanPanel.Visibility = Visibility.Visible;
        ScanRows.Children.Clear();
        if (rows.Count == 0)
        {
            ScanTitle.Text = "没有发现数据库实例";
            ScanHint.Text = errorText ?? "自动扫描需要 HotHA 服务正在运行。可以手动添加任务。";
            return;
        }
        ScanTitle.Text = $"发现 {rows.Count} 个数据库实例";
        ScanHint.Text = "点「添加为任务」会自动填入连接参数，补上账号后保存。";
        foreach (var row in rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = $"{row.KindText} · {row.Name}{(row.Port is { } p ? $"（端口 {p}）" : "")}", FontSize = Tokens.FontBody,
                Foreground = StaticBrushes.Text,
            });
            text.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(row.Version) ? "版本未知" : $"版本 {row.Version}", FontSize = Tokens.FontCaption,
                Foreground = StaticBrushes.TextSecondary,
            });
            grid.Children.Add(text);
            var add = new CommandButton
            {
                Content = "添加为任务", Command = new RelayCommand(() => _ = _shell.AddJobFromScanAsync(row)),
                Style = (Style)FindResource("BtnSecondary"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(add, 1);
            grid.Children.Add(add);
            ScanRows.Children.Add(grid);
        }
    }
}
