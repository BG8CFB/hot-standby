using System.IO;
using System.Text.Json;
using System.Windows;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 备份配置：把当前 cluster.json 另存到用户指定文件。
/// 无配置时以「对不起」档提示。备份不含 Token（token.txt 单独
/// 管理，入备份文件会把集群密钥带出 ProgramData，违反密钥不扩散约束）。
/// </summary>
public partial class BackupConfigDialog : Window
{
    public BackupConfigDialog()
    {
        InitializeComponent();
        TbPath.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            $"HotHA-配置备份-{DateTime.Now:yyyyMMdd-HHmmss}.json");
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "备份集群配置",
            Filter = "HotHA 配置 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = Path.GetFileName(TbPath.Text.Trim()),
        };
        if (dlg.ShowDialog(this) == true) TbPath.Text = dlg.FileName;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        var target = TbPath.Text.Trim();
        if (target.Length == 0)
        {
            HintText.Text = "请填写备份文件路径";
            return;
        }

        var cfg = ConfigStore.TryLoad();
        if (cfg is null)
        {
            MessageBoxEx.Show(this, "没有配置需要备份。", "对不起", MsgBoxKind.Sorry);
            return;
        }

        try
        {
            cfg.PairingToken = null; // 双保险：常规运行配置本不含 Token，写副本前显式清空防泄漏
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(target, json);
        }
        catch (Exception ex)
        {
            MessageBoxEx.Show(this, $"备份失败：{ex.Message}", "错误", MsgBoxKind.Error);
            return;
        }

        GuiLocalLog.Info($"配置已备份 → {target}");
        MessageBoxEx.Show(this, "备份成功！", "信息", MsgBoxKind.Info);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
