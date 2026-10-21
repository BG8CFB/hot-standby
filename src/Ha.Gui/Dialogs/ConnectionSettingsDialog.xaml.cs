using System.Windows;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 连接设置：编辑对端可达性参数——对端地址（心跳/传输目标，
/// 空=待配对）、对端专属端口（单机双进程异端口拓扑用）。本机侧端口族在「服务器属性▸网络」编辑。
/// 写入 cfg.Peer.PeerAddress 与 cfg.Self.PeerAddress（冗余副本，配对流程约定双写一致）；
/// 不动 Peer.Name/Peer.LocalAddress（配对/加入流程的产物，手改通信不应覆盖机器名）。
/// 保存双通道：ConfigStore.Save + GuiPipe.SaveConfig。
/// </summary>
public partial class ConnectionSettingsDialog : Window
{
    private ClusterConfig? _cfg;

    public ConnectionSettingsDialog()
    {
        InitializeComponent();
        RoBudget.Text = "操作超时预算（GUI→服务）：状态/日志 2s · 配对码 6s · 保存配置 8s · 引擎启停 10s · "
            + "数据库探查 10s · 端口探测 6s · 切换 150s · 强制接管 60s";

        _cfg = ConfigStore.TryLoad();
        if (_cfg is null)
        {
            HintText.Text = "未检测到集群配置——请先完成配置向导";
            BtnOk.IsEnabled = false;
            return;
        }
        TbPeerAddr.Text = _cfg.Peer.PeerAddress ?? "";
        TbPeerHbPort.Text = _cfg.Heartbeat.PeerPort?.ToString() ?? "";
        TbPeerTransferPort.Text = _cfg.PeerTransferPort?.ToString() ?? "";
    }

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null) return;

        var peer = TbPeerAddr.Text.Trim();
        if (peer.Length > 0 && !NetProbe.IsIPv4(peer))
        {
            HintText.Text = $"对端地址格式无效：{peer}（应为 IPv4，或留空=待配对）";
            return;
        }
        int? peerHb = null;
        if (TbPeerHbPort.Text.Trim().Length > 0
            && (!int.TryParse(TbPeerHbPort.Text.Trim(), out var phb) || phb is < 1025 or > 65535))
        {
            HintText.Text = "对端心跳端口：需为 1025~65535 的整数（留空=同本机）";
            return;
        }
        else if (TbPeerHbPort.Text.Trim().Length > 0) peerHb = int.Parse(TbPeerHbPort.Text.Trim());

        int? peerTransfer = null;
        if (TbPeerTransferPort.Text.Trim().Length > 0
            && (!int.TryParse(TbPeerTransferPort.Text.Trim(), out var pt) || pt is < 1025 or > 65535))
        {
            HintText.Text = "对端传输端口：需为 1025~65535 的整数（留空=同本机）";
            return;
        }
        else if (TbPeerTransferPort.Text.Trim().Length > 0) peerTransfer = int.Parse(TbPeerTransferPort.Text.Trim());

        _cfg.Peer.PeerAddress = peer;
        _cfg.Self.PeerAddress = peer; // 冗余副本双写（向导回填/BuildPeer 读取，约定两口径一致）
        _cfg.Heartbeat.PeerPort = peerHb;
        _cfg.PeerTransferPort = peerTransfer;

        try
        {
            ConfigStore.Save(_cfg);
        }
        catch (Exception ex)
        {
            HintText.Text = $"写入配置失败：{ex.Message}";
            return;
        }

        HintText.Text = "已写入本机配置，正在通知服务热加载…";
        var (pushOk, pushErr) = await Task.Run(() => GuiPipe.SaveConfig(_cfg));
        GuiLocalLog.Info($"连接设置已保存：对端={peer}（心跳 {(peerHb?.ToString() ?? "同本机")}，传输 {(peerTransfer?.ToString() ?? "同本机")}）");
        if (pushOk)
        {
            DialogResult = true;
            Close();
        }
        else
        {
            HintText.Text = $"已写入本机配置；服务热加载未确认（{pushErr}）——端口类参数请重启 HotHA 服务后生效";
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
