using System.Windows;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 向导完成（创建侧）后的对端加入引导：展示一次性配对码（op=pair.code 签发，对端向导经
/// POST /hotha/pair 校验换取镜像配置+Token）。支持重新生成（作废旧码）与复制；「导出配置文件」
/// 为离线兜底（对端网络不可达时走原有 ExportPeer 路径，由调用方响应 ExportRequested）。
/// 管道调用放 Task.Run（同向导约定：ControlClient 全链路无 ConfigureAwait(false)，UI 线程同步等会死锁）。
/// </summary>
public partial class PairCodeDialog : Window
{
    /// <summary>用户点了「导出配置文件…」——调用方据此走 ExportPeer 离线路径。</summary>
    public bool ExportRequested { get; private set; }

    /// <summary>展示用：本机（对端要填的）IP，由向导航入。</summary>
    public string LocalIp { private get; init; } = "";

    public PairCodeDialog()
    {
        InitializeComponent();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        CodeHint.Text = string.IsNullOrEmpty(LocalIp) ? "" : $"对端机器「主节点 IP」填：{LocalIp}";
        await FetchCodeAsync();
    }

    private async Task FetchCodeAsync()
    {
        TbCode.Text = "········";
        BtnRegen.IsEnabled = false;
        BtnCopy.IsEnabled = false;
        PairHint.Text = "";
        try
        {
            var (ok, code, err) = await Task.Run(GuiPipe.PairCode);
            if (ok)
            {
                // 展示格式 XXXX-XXXX（PairingService 归一化会剥掉分隔符，两种形态输入均可通过）
                var display = code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;
                TbCode.Text = display;
                BtnRegen.IsEnabled = true;
                BtnCopy.IsEnabled = true;
            }
            else
            {
                PairHint.Text = $"✗ 配对码签发失败：{err}——可关闭本窗改用「导出配置文件」离线方式。";
            }
        }
        finally
        {
            BtnRegen.IsEnabled = true; // 允许失败后重试签发
        }
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TbCode.Text);
            PairHint.Text = "✓ 已复制到剪贴板";
        }
        catch
        {
            PairHint.Text = "剪贴板不可用，请手动选中复制";
        }
    }

    private async void BtnRegen_Click(object sender, RoutedEventArgs e)
    {
        // IssueCode 语义即「签发新码并作废旧码」，直接再取一次
        await FetchCodeAsync();
        GuiLocalLog.Info("向导重新生成配对码（旧码已作废）");
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        ExportRequested = true;
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
