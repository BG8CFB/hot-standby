using System.Windows;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 附加心跳链路（Socket 私有网）编辑器（创建 / 修改）。
/// 创建与修改共用：editLink 非空=修改态（回填、重名校验排除自身）。
/// 返回 HeartbeatLink（DialogResult=true）；校验：两端 IPv4、端口 1~65535、
/// 与既有附加链路不重复。
/// 与主链路重复不在本框拦截：引擎启动时跳过与主链路同地址同端口的附加链路并告警（ClusterEngine 附加链路段）。
/// </summary>
public partial class HbLinkDialog : Window
{
    private readonly List<HeartbeatLink> _existing;
    private readonly HeartbeatLink? _editing;

    /// <summary>确定后的产物；取消为 null。</summary>
    public HeartbeatLink? Result { get; private set; }

    /// <summary>existing=当前全部附加链路（修改态含被编辑项，重名校验时排除自身指针）。</summary>
    public HbLinkDialog(List<HeartbeatLink> existing, HeartbeatLink? editLink, int defaultPort)
    {
        _existing = existing;
        _editing = editLink;
        InitializeComponent();

        // 本机地址下拉：枚举本机 IPv4 + 允许手输（目标机地址场景）
        var localIps = NetProbe.EnumIps().ToList();
        foreach (var ip in localIps)
            CbLocalIp.Items.Add(ip.Ip);
        CbLocalIp.Text = localIps.FirstOrDefault()?.Ip ?? "";

        TbLinkPort.Text = defaultPort.ToString();
        PortHint.Text = $"默认与主心跳端口一致（{defaultPort}）";

        if (editLink is not null)
        {
            Title = "修改Socket类型的私有网";
            CbLocalIp.Text = editLink.LocalAddress;
            TbPeerAddr.Text = editLink.PeerAddress;
            TbLinkPort.Text = editLink.Port?.ToString() ?? defaultPort.ToString();
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        var local = CbLocalIp.Text.Trim();
        var peer = TbPeerAddr.Text.Trim();
        string err = "";
        if (!NetProbe.IsIPv4(local)) err = "本机地址必须是有效的 IPv4 地址";
        else if (!NetProbe.IsIPv4(peer)) err = "对端地址必须是有效的 IPv4 地址";
        else if (!int.TryParse(TbLinkPort.Text.Trim(), out var port) || port is < 1 or > 65535) err = "链路端口必须是 1~65535";
        else if (_existing.Where(l => !ReferenceEquals(l, _editing))
                          .Any(l => l.LocalAddress == local && l.PeerAddress == peer && l.Port == port))
            err = "该私有网已存在。";

        if (err.Length > 0)
        {
            HintText.Text = err;
            return;
        }

        Result = new HeartbeatLink { LocalAddress = local, PeerAddress = peer, Port = int.Parse(TbLinkPort.Text.Trim()) };
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
