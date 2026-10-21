using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using System.Windows;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 恢复配置（选文件→摘要→确认→重启服务）。
/// 确认框文案：「这个操作将重启服务，继续吗？」。
/// 执行：反序列化校验 → ConfigStore.Save → 重启 HotHA 服务（Stop→Start→等管道回联）。
/// 无服务环境（开发机）退化为仅落盘并提示手动重启。备份文件不含 Token（PairingToken 置空），
/// 恢复不覆盖本机 token.txt——Token 属节点身份，与集群配置分离管理。
/// </summary>
public partial class RestoreConfigDialog : Window
{
    private ClusterConfig? _pending;
    private bool _busy;

    public RestoreConfigDialog()
    {
        InitializeComponent();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择备份文件",
            Filter = "HotHA 配置 (*.json)|*.json|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true) TbPath.Text = dlg.FileName;
    }

    /// <summary>路径变化即重新校验+摘要（选完文件直接看到将恢复什么，再点执行）。</summary>
    private void TbPath_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!IsInitialized || BtnOk is null) return;
        _pending = null;
        BtnOk.IsEnabled = false;
        var path = TbPath.Text.Trim();
        if (path.Length == 0) { RoSummary.Text = "选择备份文件后显示配置摘要。"; return; }
        try
        {
            if (!File.Exists(path)) { RoSummary.Text = $"文件不存在：{path}"; return; }
            var cfg = JsonSerializer.Deserialize<ClusterConfig>(File.ReadAllText(path));
            if (cfg is null || string.IsNullOrEmpty(cfg.Name) || cfg.Heartbeat is null)
            {
                RoSummary.Text = "文件不是有效的 HotHA 集群配置（缺少 Name/Heartbeat）。";
                return;
            }
            _pending = cfg;
            BtnOk.IsEnabled = true;
            RoSummary.Text = $"集群名：{cfg.Name}\n"
                + $"本机节点：{cfg.Self?.Name}（期望角色 {(cfg.PreferPrimary == true ? "主机" : "备机")}）\n"
                + $"对端节点：{(string.IsNullOrEmpty(cfg.Peer?.PeerAddress) ? "未配对" : cfg.Peer.Name + " / " + cfg.Peer.PeerAddress)}\n"
                + $"心跳：{cfg.Heartbeat.IntervalMs / 1000.0:0.###}s×{cfg.Heartbeat.DeadThreshold}（端口 {cfg.Heartbeat.Port}）\n"
                + $"虚拟 IP：{(string.IsNullOrEmpty(cfg.Vip?.Ip) ? "未配置" : cfg.Vip.Ip)}\n"
                + $"同步任务：{cfg.SyncJobs?.Count ?? 0} 个    受控服务：{cfg.GuardedServices?.Count ?? 0} 个";
        }
        catch (Exception ex)
        {
            RoSummary.Text = $"读取/解析失败：{ex.Message}";
        }
    }

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (_pending is null || _busy) return;

        // 确认时明示：操作将重启服务 + 心跳中断风险
        if (!MessageBoxEx.Confirm(this,
                "这个操作将重启服务，继续吗？\n\n重启期间本机心跳中断：若对端在线且判死条件达成可能触发接管，请在对端维护窗口执行。",
                "警告", MsgBoxKind.Warn))
            return;

        _busy = true;
        BtnOk.IsEnabled = false;
        HintText.Text = "正在写入配置…";
        var cfg = _pending;
        cfg.PairingToken = null; // 备份文件理论上不含 Token；防御性清空，不覆盖本机节点身份
        try
        {
            ConfigStore.Save(cfg);
        }
        catch (Exception ex)
        {
            HintText.Text = $"写入配置失败：{ex.Message}";
            _busy = false;
            BtnOk.IsEnabled = true;
            return;
        }

        GuiLocalLog.Info($"配置已从备份恢复：集群={cfg.Name}，任务={cfg.SyncJobs?.Count ?? 0} 个，正在重启服务…");
        HintText.Text = "配置已写入，正在重启 HotHA 服务…";
        var (restarted, restartErr) = await Task.Run(RestartServiceAsync);

        if (restarted)
        {
            GuiLocalLog.Info("恢复完成：HotHA 服务已重启并恢复在线");
            MessageBoxEx.Show(this, "恢复配置成功，服务已重启并采用新配置。", "信息", MsgBoxKind.Info);
            DialogResult = true;
            Close();
        }
        else
        {
            HintText.Text = $"配置已写入本机；服务重启未完成（{restartErr}）——请手动重启 HotHA 服务使配置完全生效";
            _busy = false;
            BtnOk.IsEnabled = true;
        }
    }

    /// <summary>重启 HotHA 服务并等控制管道回联（最多 ~60s）。返回 (是否成功, 原因)。</summary>
    private static (bool, string) RestartServiceAsync()
    {
        try
        {
            using var sc = new ServiceController("HotHA");
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Running)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            sc.Refresh();
            if (sc.Status != ServiceControllerStatus.Running)
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
        }
        catch (Exception ex)
        {
            // 无服务（开发环境）/ SCM 拒绝：不算恢复失败（配置已落盘），但须让用户知道
            return (false, ex.Message);
        }

        // 等控制管道回联（服务 Running 后监听器启动略有延迟）
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (GuiPipe.IsServiceUp()) return (true, "");
            Thread.Sleep(500);
        }
        return (false, "服务已启动但控制管道未回联");
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
