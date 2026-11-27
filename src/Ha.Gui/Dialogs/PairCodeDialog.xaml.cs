using System.Windows;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 「出示配对码」窗口：待配对期间从主窗口的告警条打开，也可在向导完成之后随时重新出示（GUI-21）。
/// 签发、复制、重新生成、导出对端配置文件都在面板里；本窗口只负责承载。
/// </summary>
public partial class PairCodeDialog : Window
{
    public PairCodeDialog() : this(null)
    {
    }

    /// <param name="service">签发配对码的服务通道；null = 连接本机真实服务。</param>
    public PairCodeDialog(IControlService? service)
    {
        InitializeComponent();
        Panel.Service = service ?? new ControlService();
    }

    /// <summary>对端要填的主节点地址（本机心跳地址）。</summary>
    public string LocalIp { get => Panel.PrimaryAddress; set => Panel.PrimaryAddress = value; }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 导出需要本机配置：先读出来，再签发配对码
        await Panel.LoadConfigAsync();
        await Panel.RefreshAsync();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
