using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>
/// 设置 ▸ 受控服务。清单在这里是工作副本（选择、排序、移除），点「应用」才写进配置；
/// 「当前状态」一列来自后台服务的快照（服务没有运行或版本较旧时留空）。
/// </summary>
public partial class ServicesSettings : SettingsForm
{
    private sealed record GuardedRow(int Order, string DisplayName, string ServiceName, string Status);

    private List<string> _services = new();
    private Dictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<GuardedServiceStatusDto> _live = Array.Empty<GuardedServiceStatusDto>();

    public ServicesSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.AppMonitorInterval, NumInterval, IntervalHint);
        Fields.Map(SettingsField.AppMonitorRestartLimit, NumLimit, LimitHint);
        Fields.Map(SettingsField.AppMonitorWindow, NumWindow, WindowHint);
        TrackChanges();
        _ = LoadDisplayNamesAsync();
    }

    /// <summary>显示名要枚举系统服务才能拿到：放后台，读不到时清单里只显示服务名。</summary>
    private async Task LoadDisplayNamesAsync()
    {
        var catalog = await ServiceCatalog.ListAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase), Token);
        if (catalog.Failed) return;
        _displayNames = catalog.Rows.ToDictionary(r => r.Name, r => r.DisplayName, StringComparer.OrdinalIgnoreCase);
        RefreshList();
    }

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        var input = ServicesInput.From(cfg);
        _services = input.GuardedServices.ToList();
        ChkMonitor.IsChecked = input.MonitorEnabled;
        NumInterval.Text = input.IntervalSec;
        NumLimit.Text = input.RestartLimit;
        NumWindow.Text = input.WindowSec;
        UpdateMonitorState();
        RefreshList();
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg) => Read().ApplyTo(cfg);

    public override bool SameAs(ClusterConfig cfg) => Read().SameAs(cfg);

    public override List<FieldError> Validate() => Read().Validate();

    public override void OnLiveUpdate(ClusterViewState view)
    {
        // 只改只读的状态列：不算用户的修改，也不动选中行
        _live = view.LiveServices;
        SuppressTracking(RefreshList);
    }

    private ServicesInput Read() => new()
    {
        GuardedServices = _services,
        MonitorEnabled = ChkMonitor.IsChecked == true,
        IntervalSec = NumInterval.Text,
        RestartLimit = NumLimit.Text,
        WindowSec = NumWindow.Text,
    };

    private void RefreshList()
    {
        var selected = ServiceList.SelectedIndex;
        ServiceList.ItemsSource = null;
        ServiceList.ItemsSource = _services.Select((name, index) => new GuardedRow(
            index + 1,
            _displayNames.TryGetValue(name, out var display) ? display : "（本机没有找到这个服务）",
            name,
            _live.FirstOrDefault(l => string.Equals(l.ServiceName, name, StringComparison.OrdinalIgnoreCase))?.Status is { } status && status.Length > 0
                ? ServiceCatalog.StatusTextOf(status) : "—")).ToList();
        ServiceEmpty.Visibility = _services.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
        if (selected >= 0 && selected < _services.Count) ServiceList.SelectedIndex = selected;
    }

    private void UpdateButtons()
    {
        var index = ServiceList.SelectedIndex;
        var hasSelection = index >= 0 && index < _services.Count;
        BtnUp.DisabledReason = !hasSelection ? "请先在列表里选中一个服务" : index == 0 ? "已经在最前面" : "";
        BtnDown.DisabledReason = !hasSelection ? "请先在列表里选中一个服务" : index == _services.Count - 1 ? "已经在最后面" : "";
        BtnRemove.DisabledReason = !hasSelection ? "请先在列表里选中一个服务" : "";
        BtnUp.IsEnabled = hasSelection && index > 0;
        BtnDown.IsEnabled = hasSelection && index < _services.Count - 1;
        BtnRemove.IsEnabled = hasSelection;
    }

    private void ServiceList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private async void BtnPick_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        var dialog = new SelectServiceDialog(_services) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Result is not { Count: > 0 } picked) return;
        AddServices(picked);
    }

    /// <summary>把选中的服务追加到受控清单的工作副本末尾（已经在清单里的不重复添加）。</summary>
    internal void AddServices(IReadOnlyList<string> names)
    {
        foreach (var name in names)
            if (!_services.Contains(name, StringComparer.OrdinalIgnoreCase)) _services.Add(name);
        RefreshList();
        MarkDirty();
    }

    private void BtnUp_Click(object sender, RoutedEventArgs e) => Move(-1);

    private void BtnDown_Click(object sender, RoutedEventArgs e) => Move(+1);

    private void Move(int delta)
    {
        var index = ServiceList.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _services.Count) return;
        (_services[index], _services[target]) = (_services[target], _services[index]);
        RefreshList();
        ServiceList.SelectedIndex = target;
        MarkDirty();
    }

    private void BtnRemove_Click(object sender, RoutedEventArgs e)
    {
        var index = ServiceList.SelectedIndex;
        if (index < 0 || index >= _services.Count) return;
        // 只从工作副本里移除；点「应用」才写进配置，「还原修改」可以撤销
        _services.RemoveAt(index);
        RefreshList();
        MarkDirty();
    }

    private void Monitor_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateMonitorState();
    }

    /// <summary>没启用巡检时三个参数置灰（值保留，启用后原值可见）。</summary>
    private void UpdateMonitorState() => MonitorFields.IsEnabled = ChkMonitor.IsChecked == true;
}
