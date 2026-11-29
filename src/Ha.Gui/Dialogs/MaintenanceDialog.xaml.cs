using System.Windows;
using System.Windows.Input;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 进入维护模式（规格 2/2 §5.8）：选一个时长，到期自动退出。操作可逆，所以点「进入维护模式」后不再确认。
/// 自定义时长填错时在输入框下面说明原因，不靠置灰按钮拦（UX-30）。
/// 「直到手动退出」在本版本不可用：后台服务的维护模式只有「到期自动退出」一种语义，选项保留并写明原因。
/// </summary>
public partial class MaintenanceDialog : Window
{
    public MaintenanceDialog()
    {
        InitializeComponent();
        DialogSizing.FitToWorkArea(this);
        RbIndefinite.ToolTip = MaintenanceRules.IndefiniteReason;
        NumMinutes.Text = "60";
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    /// <summary>确定后的维护时长（分钟，1–1440）。仅 DialogResult 为 true 时有意义。</summary>
    public int Minutes { get; private set; } = 60;

    internal string MinutesError => MinutesHint.Error;

    /// <summary>当前选中的时长；自定义时长不合法时为 null。</summary>
    internal int? SelectedMinutes => TryGetMinutes(out var minutes) ? minutes : null;

    internal bool CustomInputEnabled => NumMinutes.IsEnabled;

    internal bool IndefiniteAvailable => RbIndefinite.IsEnabled;

    private bool TryGetMinutes(out int minutes)
    {
        if (Rb30.IsChecked == true) minutes = 30;
        else if (Rb60.IsChecked == true) minutes = 60;
        else if (Rb240.IsChecked == true) minutes = 240;
        else
        {
            minutes = MaintenanceRules.ParseCustom(NumMinutes.Text) ?? 0;
            return minutes != 0;
        }
        return true;
    }

    private void Duration_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        NumMinutes.IsEnabled = RbCustom.IsChecked == true;
        if (RbCustom.IsChecked != true) MinutesHint.Error = "";
    }

    private void NumMinutes_ValueChanged(object? sender, EventArgs e)
    {
        // 改了数字之后，上一次的报错如果已经不成立就立即消掉
        if (IsInitialized && MinutesHint.Error.Length > 0) MinutesHint.Error = MaintenanceRules.CustomError(NumMinutes.Text) ?? "";
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (Submit() is null) return;
        DialogCloser.CloseDialog(this, true);
    }

    /// <summary>
    /// 提交：时长合法时记下分钟数并返回它；不合法时在输入框下面写出原因、把焦点放进去并返回 null。
    /// </summary>
    internal int? Submit()
    {
        if (!TryGetMinutes(out var minutes))
        {
            MinutesHint.Error = MaintenanceRules.CustomError(NumMinutes.Text) ?? "";
            NumMinutes.FocusEdit();
            return null;
        }
        Minutes = minutes;
        return minutes;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
