using System.Windows;
using System.Windows.Controls;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 选择数据源（两步）：第一步选方向（仅「本机为权威端」，
/// 对端方向在对端机器执行，禁用+说明——不做无后端语义的假双向）；第二步确认码回输解锁确定
/// （对端数据将被本机数据覆盖，需回输确认码
/// 才能执行）。对话框只做危险确认交互，实际 elect.source op 由调用方（主窗口）执行。
/// </summary>
public partial class ElectSourceDialog : Window
{
    private readonly Random _rng = new();
    private string _code = "";

    public ElectSourceDialog(string selfName, string peerName)
    {
        InitializeComponent();
        TxtSelfDir.Text = $"{selfName}  ----->  {peerName}";
        TxtPeerDir.Text = $"{peerName}  ----->  {selfName}";
        RegenerateCode();
    }

    /// <summary>生成 6 位十六进制确认码并刷新文案（每次进入第二步重新生成，用后即弃）。</summary>
    private void RegenerateCode()
    {
        _code = _rng.Next(0x100000, 0xFFFFFF).ToString("X6");
        TxtCode.Text = _code;
        TxtWarning.Text = $"目标服务器（对端）的数据将被源服务器（本机）数据覆盖。\n"
            + $"建议将目标服务器数据做备份，否则目标服务器数据无法恢复。\n"
            + $"输入确认码执行命令（{_code}）";
    }

    /// <summary>选定「本机为源」→ 进入第二步（取消随时可退）。</summary>
    private void RbSelfSource_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        Page1.Visibility = Visibility.Collapsed;
        Page2.Visibility = Visibility.Visible;
        RegenerateCode();
    }

    private void TbCode_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized || BtnOk is null) return;
        BtnOk.IsEnabled = string.Equals(TbCode.Text.Trim(), _code, StringComparison.OrdinalIgnoreCase);
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true; // 调用方（主窗口）在此后执行 elect.source op
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
