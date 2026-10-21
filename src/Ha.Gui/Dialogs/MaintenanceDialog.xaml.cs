using System.Windows;
using System.Windows.Controls;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 带出（进入维护）时长选择（维护时长可选，1~1440 分钟，默认 60）。
/// 确定=DialogResult=true 且 Minutes 有效；取消/关闭=无副作用。tail 字段被 maintenance.on op 复用为分钟数。
/// </summary>
public partial class MaintenanceDialog : Window
{
    /// <summary>确定后的维护时长（分钟）。仅 DialogResult=true 时有意义。</summary>
    public int Minutes { get; private set; } = 60;

    public MaintenanceDialog()
    {
        InitializeComponent();
    }

    private void TbMinutes_TextChanged(object sender, TextChangedEventArgs e)
    {
        BtnOk.IsEnabled = int.TryParse(TbMinutes.Text.Trim(), out var m) && m is >= 1 and <= 1440;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        Minutes = int.Parse(TbMinutes.Text.Trim());
        DialogResult = true;
    }
}
