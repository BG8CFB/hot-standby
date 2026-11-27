using System.Windows;
using System.Windows.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ⑥ 步（创建支）：受控服务（按启动顺序排列）与回切策略。服务显示名在线程池上查服务控制管理器，
/// 查不到的服务只显示服务名。
/// </summary>
public partial class SwitchStep : WizardPage
{
    private sealed class ServiceRow
    {
        public ServiceRow(int order, GuardedServiceEntry entry, string? displayName)
        {
            Order = order.ToString();
            ServiceName = entry.ServiceName;
            Display = new GuardedServiceEntry(entry.ServiceName, displayName).DisplayText;
        }

        public string Order { get; }
        public string ServiceName { get; }
        public string Display { get; }
    }

    private Dictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppress = true;

    public override WizardStep Step => WizardStep.Switch;

    public SwitchStep()
    {
        InitializeComponent();
    }

    public override async Task EnterAsync()
    {
        PageError.Clear();
        _suppress = true;
        try
        {
            if (State.AutoFailback) CardAuto.IsChecked = true;
            else CardManual.IsChecked = true;
            ChkIsolated.IsChecked = State.StopWhenIsolated;
        }
        finally
        {
            _suppress = false;
        }
        await RefreshDisplayNamesAsync();
    }

    private async Task RefreshDisplayNamesAsync()
    {
        var names = State.GuardedServices.Select(g => g.ServiceName).ToList();
        var resolved = await WizardRules.ServiceDisplayNamesAsync(names);
        if (HostOrNull is null) return;
        foreach (var pair in resolved) _displayNames[pair.Key] = pair.Value;
        Rebuild();
    }

    private void Rebuild()
    {
        var selected = (ServiceList.SelectedItem as ServiceRow)?.ServiceName;
        var rows = new List<ServiceRow>();
        for (var i = 0; i < State.GuardedServices.Count; i++)
        {
            var entry = State.GuardedServices[i];
            _displayNames.TryGetValue(entry.ServiceName, out var displayName);
            rows.Add(new ServiceRow(i + 1, entry, displayName));
        }
        ServiceList.ItemsSource = rows;
        if (selected is not null) ServiceList.SelectedItem = rows.FirstOrDefault(r => r.ServiceName == selected);
        ServiceEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private int SelectedIndex => ServiceList.SelectedIndex;

    private void UpdateButtons()
    {
        var has = SelectedIndex >= 0;
        BtnMoveUp.IsEnabled = has && SelectedIndex > 0;
        BtnMoveDown.IsEnabled = has && SelectedIndex < State.GuardedServices.Count - 1;
        BtnRemoveService.IsEnabled = has;
    }

    /// <summary>列表内容（测试读取）：序号与服务显示文字。</summary>
    internal IReadOnlyList<string> Rows => ServiceList.Items.OfType<ServiceRow>().Select(r => r.Order + " " + r.Display).ToList();

    private Task PickAsync()
    {
        var dialog = new SelectNtServiceDialog(State.GuardedServices.Select(g => g.ServiceName)) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Result is null) return Task.CompletedTask;
        // 对话框按选择顺序返回；已经在清单里的不重复加
        foreach (var name in dialog.Result)
            if (!State.GuardedServices.Any(g => string.Equals(g.ServiceName, name, StringComparison.OrdinalIgnoreCase)))
                State.GuardedServices.Add(new GuardedServiceEntry(name, null));
        MarkDirty();
        _ = GuardAsync(RefreshDisplayNamesAsync, "读取服务显示名");
        return Task.CompletedTask;
    }

    private void Move(int delta)
    {
        var index = SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= State.GuardedServices.Count) return;
        (State.GuardedServices[index], State.GuardedServices[target]) = (State.GuardedServices[target], State.GuardedServices[index]);
        MarkDirty();
        Rebuild();
        ServiceList.SelectedIndex = target;
    }

    private void Remove()
    {
        if (SelectedIndex >= 0) State.GuardedServices.RemoveAt(SelectedIndex);
        MarkDirty();
        Rebuild();
    }

    private void Card_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.AutoFailback = ReferenceEquals(sender, CardAuto);
        MarkDirty();
    }

    private void ChkIsolated_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.StopWhenIsolated = ChkIsolated.IsChecked == true;
        MarkDirty();
    }

    private void ServiceList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    /// <summary>服务端拒绝保存时，回切策略与受控服务的原因显示在页面底部。</summary>
    public override bool ShowServerErrors(IReadOnlyList<Ha.Core.Contracts.FieldErrorDto> errors)
    {
        var mine = errors.Where(e => e.Field.StartsWith("Failback", StringComparison.OrdinalIgnoreCase)
            || e.Field.StartsWith("GuardedServices", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return false;
        PageError.Error(string.Join("；", mine.Select(e => e.Message)));
        return true;
    }

    private async void BtnPickService_Click(object sender, RoutedEventArgs e) => await GuardAsync(PickAsync, "选择服务");

    private void BtnMoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);

    private void BtnMoveDown_Click(object sender, RoutedEventArgs e) => Move(1);

    private void BtnRemoveService_Click(object sender, RoutedEventArgs e) => Remove();
}
