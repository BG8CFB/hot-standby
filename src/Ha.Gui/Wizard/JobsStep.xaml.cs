using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ⑤ 步（创建支）：同步任务。任务编辑器沿用现有对话框；自动扫描经后台服务，
/// 服务没有运行时如实说明。任务只记在向导状态里，保存时才写进配置。
/// </summary>
public partial class JobsStep : WizardPage
{
    private sealed class JobRow
    {
        public JobRow(SyncJobDefinition job)
        {
            Definition = job;
            Name = ClusterStatusMapper.JobName(job);
            KindText = ClusterStatusMapper.KindText(job.Kind);
            Target = WizardRules.JobTarget(job);
        }

        public SyncJobDefinition Definition { get; }
        public string Name { get; }
        public string KindText { get; }
        public string Target { get; }
    }

    private readonly List<(DbInstanceRow Row, CheckBox Box)> _scanBoxes = new();

    public override WizardStep Step => WizardStep.Jobs;

    public JobsStep()
    {
        InitializeComponent();
    }

    /// <summary>任务表当前显示的目标列文字（测试读取，顺序与状态里的任务一致）。</summary>
    internal IReadOnlyList<string> Targets => State.Jobs.Select(WizardRules.JobTarget).ToList();

    public override Task EnterAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void Refresh()
    {
        var selectedId = Selected?.Id;
        var rows = State.Jobs.Select(j => new JobRow(j)).ToList();
        JobList.ItemsSource = rows;
        if (selectedId is not null) JobList.SelectedItem = rows.FirstOrDefault(r => r.Definition.Id == selectedId);
        EmptyPanel.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var has = Selected is not null;
        BtnEdit.IsEnabled = has;
        BtnRemove.IsEnabled = has;
    }

    private SyncJobDefinition? Selected => (JobList.SelectedItem as JobRow)?.Definition;

    private IReadOnlyCollection<string> Names() => State.Jobs.Select(ClusterStatusMapper.JobName).ToList();

    /// <summary>打开任务编辑器加一个任务；kind 为数据库时带出扫描到的连接参数。</summary>
    private Task AddAsync(SyncKind kind, DbInstanceRow? instance)
    {
        SyncJobPrefill? prefill = kind == SyncKind.Files ? null : new SyncJobPrefill(kind,
            Host: "127.0.0.1", Port: instance?.Port?.ToString() ?? "", InstanceName: InstanceNameOf(instance));
        var editor = new TaskEditorDialog(prefill, Names()) { Owner = Window.GetWindow(this) };
        editor.EnableConnectionTest(Host.Service);
        if (editor.ShowDialog() == true && editor.Result is { } job)
        {
            State.Jobs.Add(WizardState.CloneJob(job));
            MarkDirty();
            Refresh();
        }
        return Task.CompletedTask;
    }

    /// <summary>默认实例两种来源形态（服务名 MSSQLSERVER / 端口探测的「默认实例」）都直连主机，不带 \实例名。</summary>
    private static string InstanceNameOf(DbInstanceRow? row) =>
        row is null ? "" : row.Name is "默认实例" or "MSSQLSERVER" ? "127.0.0.1" : @"127.0.0.1\" + row.Name;

    private static SyncKind? KindOf(string? kind) => kind?.ToLowerInvariant() switch
    {
        "mysql" => SyncKind.MySql,
        "sqlserver" => SyncKind.SqlServer,
        "postgresql" or "postgres" => SyncKind.PostgreSql,
        _ => null,
    };

    private void AddMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !Enum.TryParse<SyncKind>(tag, out var kind)) return;
        _ = GuardAsync(() => AddAsync(kind, null), "添加同步任务");
    }

    private void EmptyAdd_Click(object sender, RoutedEventArgs e) => _ = GuardAsync(() => AddAsync(SyncKind.Files, null), "添加同步任务");

    private void JobList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private Task EditAsync()
    {
        if (Selected is not { } job) return Task.CompletedTask;
        var editor = TaskEditorDialog.ForModify(job, Names());
        editor.EnableConnectionTest(Host.Service);
        editor.Owner = Window.GetWindow(this);
        if (editor.ShowDialog() != true || editor.Result is not { } edited) return Task.CompletedTask;
        var index = State.Jobs.FindIndex(j => j.Id == edited.Id);
        if (index >= 0) State.Jobs[index] = WizardState.CloneJob(edited);
        MarkDirty();
        Refresh();
        return Task.CompletedTask;
    }

    private Task RemoveAsync()
    {
        if (Selected is not { } job) return Task.CompletedTask;
        var name = ClusterStatusMapper.JobName(job);
        // 已经在配置里的任务移除后保存才生效：先确认，说明已同步的数据不受影响
        if (State.OriginalJobs.Any(j => j.Id == job.Id)
            && !MessageBoxEx.ConfirmWarning(Window.GetWindow(this), "移除任务", $"确定要从配置里移除任务「{name}」吗？",
                "完成向导后生效。已经同步的数据不受影响；需要时可以重新添加。", "移除"))
            return Task.CompletedTask;
        State.Jobs.RemoveAll(j => j.Id == job.Id);
        MarkDirty();
        Refresh();
        return Task.CompletedTask;
    }

    internal async Task ScanAsync()
    {
        BtnScan.IsEnabled = false;
        ScanPanel.Visibility = Visibility.Visible;
        ScanRows.Children.Clear();
        _scanBoxes.Clear();
        BtnAddScanned.Visibility = Visibility.Collapsed;
        ScanResult.Busy("正在扫描本机的数据库实例…");
        try
        {
            var result = await Host.Operations.RunExclusiveAsync("probe.db", null, ct => Host.Service.ScanDbInstancesAsync(ct), Host.Lifetime);
            if (!result.Ok)
            {
                // 服务连不上：如实说需要服务在运行，不做假扫描
                if (result.Failure!.Kind is PipeFailureKind.Unreachable or PipeFailureKind.AccessDenied)
                    ScanResult.Warning("自动扫描需要 HotHA 服务正在运行。可以先手动添加。");
                else
                    ScanResult.Error(PipeMessage.Describe(result.Failure, "自动扫描没有完成"));
                return;
            }
            var found = result.Value ?? new List<DbInstanceRow>();
            if (found.Count == 0)
            {
                ScanResult.Info("没有发现本机的数据库实例。可以手动添加任务。");
                return;
            }
            ScanResult.Success($"发现 {found.Count} 个数据库实例，勾选后点「添加选中的实例」：");
            foreach (var row in found)
            {
                var text = row.KindText + " · " + row.Name
                    + (row.Port is { } port ? $"（端口 {port}）" : "")
                    + (string.IsNullOrEmpty(row.Version) ? "" : " · 版本 " + row.Version);
                var box = new CheckBox
                {
                    Style = (Style)FindResource("CheckIn"),
                    Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text },
                    Margin = new Thickness(0, 2, 0, 2),
                };
                ScanRows.Children.Add(box);
                _scanBoxes.Add((row, box));
            }
            BtnAddScanned.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnScan.IsEnabled = true;
        }
    }

    private async Task AddScannedAsync()
    {
        // 勾选的实例逐个补凭据：每个实例打开一次任务编辑器，取消某一个不影响其余的
        foreach (var (row, _) in _scanBoxes.Where(b => b.Box.IsChecked == true).ToList())
        {
            if (KindOf(row.Kind) is not { } kind) continue;
            await AddAsync(kind, row);
        }
        foreach (var (_, box) in _scanBoxes) box.IsChecked = false;
    }

    public override bool ShowServerErrors(IReadOnlyList<FieldErrorDto> errors)
    {
        var mine = errors.Where(e => e.Field.StartsWith("SyncJobs", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return false;
        ScanPanel.Visibility = Visibility.Visible;
        ScanResult.Error(string.Join("；", mine.Select(e => e.Message)));
        return true;
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e) => await GuardAsync(ScanAsync, "自动扫描数据库");

    private async void BtnEdit_Click(object sender, RoutedEventArgs e) => await GuardAsync(EditAsync, "编辑同步任务");

    private async void BtnRemove_Click(object sender, RoutedEventArgs e) => await GuardAsync(RemoveAsync, "移除同步任务");

    private async void BtnAddScanned_Click(object sender, RoutedEventArgs e) => await GuardAsync(AddScannedAsync, "添加同步任务");
}
