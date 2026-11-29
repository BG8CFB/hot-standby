using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>
/// 设置 ▸ 心跳与网络。字段与校验在 NetworkInput；附加心跳链路在这里直接增删改（工作副本，应用时整体写回）。
/// 对端节点的「测试连接」从控制台进程直接向对端的传输端口做一次 TCP 探测，不依赖后台服务。
/// </summary>
public partial class NetworkSettings : SettingsForm
{
    private const string InheritLocal = "沿用主心跳的监听地址";

    private sealed record LinkRow(string LocalText, string PeerText, string PortText, HeartbeatLink Link);

    private readonly List<HeartbeatLink> _links = new();
    private List<string> _localIps = new();
    private int _editingIndex = -1;
    private ClusterConfig? _loaded;

    public NetworkSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.ClusterName, TbClusterName, ClusterNameHint);
        Fields.Map(SettingsField.IntervalMs, NumInterval, IntervalHint);
        Fields.Map(SettingsField.DeadThreshold, NumDead, DeadHint);
        Fields.Map(SettingsField.HeartbeatPort, NumHbPort, HbPortHint);
        Fields.Map(SettingsField.TransferPort, NumTransferPort, TransferPortHint);
        Fields.Map(SettingsField.TransferAddresses, TbTransferAddresses, TransferAddressesHint);
        Fields.Map(SettingsField.PeerAddress, TbPeerAddr, PeerAddrHint);
        Fields.Map(SettingsField.PeerPort, NumPeerPort, PeerPortHint);
        Fields.Map(SettingsField.PeerTransferPort, NumPeerTransferPort, PeerTransferHint);
        TrackChanges();
        TbPeerAddr.TextChanged += (_, _) => ClearPeerTest();
        NumPeerTransferPort.ValueChanged += (_, _) => ClearPeerTest();
        NumTransferPort.ValueChanged += (_, _) => ClearPeerTest();
        _ = LoadLocalIpsAsync();
    }

    private async Task LoadLocalIpsAsync()
    {
        // 网卡枚举是同步系统调用，放后台（GUI-37）
        var ips = await Task.Run(() => NicCache.Capture().Facts.Select(f => f.Ip).Distinct().ToList());
        _localIps = ips;
        // 清单异步到达：重填下拉并保持选中项，不算用户的修改
        SuppressTracking(RefreshLocalAddressItems);
    }

    private void RefreshLocalAddressItems()
    {
        var selected = (CbLinkLocal.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        CbLinkLocal.Items.Clear();
        CbLinkLocal.Items.Add(new ComboBoxItem { Content = InheritLocal, Tag = "" });
        foreach (var ip in _localIps) CbLinkLocal.Items.Add(new ComboBoxItem { Content = ip, Tag = ip });
        CbLinkLocal.SelectedIndex = selected.Length == 0 ? 0 : Math.Max(0, IndexOfLocal(selected));
    }

    private int IndexOfLocal(string value)
    {
        for (var i = 0; i < CbLinkLocal.Items.Count; i++)
            if ((CbLinkLocal.Items[i] as ComboBoxItem)?.Tag as string == value) return i;
        return -1;
    }

    // ============ 载入 / 应用 / 校验 ============

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        _loaded = cfg;
        var input = NetworkInput.From(cfg);
        TbClusterName.Text = input.ClusterName;
        NumInterval.Text = input.IntervalSec;
        NumDead.Text = input.DeadThreshold;
        NumHbPort.Text = input.HeartbeatPort;
        NumTransferPort.Text = input.TransferPort;
        TbTransferAddresses.Text = input.TransferAddresses;
        TbSelfIp.Text = cfg.Self.LocalAddress.Length > 0 ? cfg.Self.LocalAddress : "自动选择";
        TbPeerAddr.Text = input.PeerAddress;
        NumPeerPort.Text = input.PeerPort;
        NumPeerTransferPort.Text = input.PeerTransferPort;
        _links.Clear();
        _links.AddRange(cfg.Heartbeat.ExtraLinks.Select(Clone));
        CloseLinkEditor();
        RefreshLinks();
        ClearPeerTest();
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg)
    {
        Read().ApplyTo(cfg);
        cfg.Heartbeat.ExtraLinks = _links.Select(Clone).ToList();
    }

    public override bool SameAs(ClusterConfig cfg) =>
        Read().SameAs(cfg)
        && _links.Select(LinkKey).SequenceEqual(cfg.Heartbeat.ExtraLinks.Select(LinkKey), StringComparer.Ordinal);

    public override List<FieldError> Validate() => Read().Validate();

    private NetworkInput Read() => new()
    {
        ClusterName = TbClusterName.Text,
        IntervalSec = NumInterval.Text,
        DeadThreshold = NumDead.Text,
        HeartbeatPort = NumHbPort.Text,
        TransferPort = NumTransferPort.Text,
        TransferAddresses = TbTransferAddresses.Text,
        PeerAddress = TbPeerAddr.Text,
        PeerPort = NumPeerPort.Text,
        PeerTransferPort = NumPeerTransferPort.Text,
    };

    protected override bool PrepareApply()
    {
        // 行内编辑器还开着：先把这一条收进来（有错就停在编辑器里）
        if (LinkEditor.Visibility == Visibility.Visible && !CommitLinkEditor()) return false;
        return true;
    }

    private static HeartbeatLink Clone(HeartbeatLink link) => new()
    {
        LocalAddress = link.LocalAddress ?? "", PeerAddress = link.PeerAddress ?? "", Port = link.Port,
    };

    private static string LinkKey(HeartbeatLink link) => $"{link.LocalAddress}|{link.PeerAddress}|{link.Port}";

    // ============ 对端节点的「测试连接」 ============

    private void ClearPeerTest() => PeerTestResult.Visibility = Visibility.Collapsed;

    private async void BtnTestPeer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TestPeerAsync();
        }
        catch (Exception ex)
        {
            // 只读探测：失败只影响结果文字
            GuiLocalLog.Error("测试对端连接时出现内部错误：" + ex);
            BtnTestPeer.IsEnabled = true;
        }
    }

    /// <summary>「测试连接」：地址格式不对先显示到字段；否则向对端的传输端口发一次探测，结果写在按钮右侧。</summary>
    internal async Task TestPeerAsync()
    {
        if (Busy || BtnTestPeer.IsEnabled == false) return;
        var address = TbPeerAddr.Text.Trim();
        if (!NetProbe.IsIPv4(address))
        {
            var error = address.Length == 0 ? "请先填写对端节点的 IPv4 地址" : "请输入对端的 IPv4 地址，或留空表示还没有加入";
            Fields.ShowFieldError(SettingsField.PeerAddress, error);
            Fields.Focus(SettingsField.PeerAddress);
            return;
        }
        var port = NumPeerTransferPort.IntValue ?? NumTransferPort.IntValue ?? 5391;
        BtnTestPeer.IsEnabled = false;
        var original = BtnTestPeer.Content;
        BtnTestPeer.Content = "正在测试…";
        ClearPeerTest();
        try
        {
            var result = await PeerProbe.TestAsync(Shell.Service, address, port, Token);
            PeerTestIcon.Tone = result.Reached ? StatusTone.Success : StatusTone.Danger;
            PeerTestIcon.Glyph = result.Reached ? StatusGlyph.Check : StatusGlyph.Close;
            PeerTestText.Text = result.Text;
            PeerTestText.ToolTip = result.Detail;
            PeerTestResult.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnTestPeer.Content = original;
            BtnTestPeer.IsEnabled = true;
        }
    }

    // ============ 附加心跳链路的增删改 ============

    private void RefreshLinks()
    {
        var selected = LinkList.SelectedIndex;
        LinkList.ItemsSource = null;
        LinkList.ItemsSource = _links.Select(l => new LinkRow(
            l.LocalAddress.Length == 0 ? "同主心跳的监听地址" : l.LocalAddress,
            l.PeerAddress, l.Port?.ToString() ?? "同心跳端口", l)).ToList();
        LinkEmpty.Visibility = _links.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLinkButtons();
        if (selected >= 0 && selected < _links.Count) LinkList.SelectedIndex = selected;
    }

    private void UpdateLinkButtons()
    {
        var hasSelection = LinkList.SelectedIndex >= 0 && LinkList.SelectedIndex < _links.Count;
        BtnLinkEdit.DisabledReason = hasSelection ? "" : "请先在列表里选中一条链路";
        BtnLinkEdit.IsEnabled = hasSelection && LinkEditor.Visibility != Visibility.Visible;
        BtnLinkRemove.DisabledReason = hasSelection ? "" : "请先在列表里选中一条链路";
        BtnLinkRemove.IsEnabled = hasSelection && LinkEditor.Visibility != Visibility.Visible;
        BtnLinkAdd.IsEnabled = LinkEditor.Visibility != Visibility.Visible;
    }

    private void LinkList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLinkButtons();

    private void BtnLinkAdd_Click(object sender, RoutedEventArgs e)
    {
        _editingIndex = -1;
        OpenLinkEditor("添加附加心跳链路", new HeartbeatLink());
    }

    private void BtnLinkEdit_Click(object sender, RoutedEventArgs e)
    {
        if (LinkList.SelectedIndex < 0 || LinkList.SelectedIndex >= _links.Count) return;
        _editingIndex = LinkList.SelectedIndex;
        OpenLinkEditor("修改附加心跳链路", _links[_editingIndex]);
    }

    private void OpenLinkEditor(string title, HeartbeatLink link)
    {
        LinkEditorTitle.Text = title;
        RefreshLocalAddressItems();
        var local = link.LocalAddress ?? "";
        var index = IndexOfLocal(local);
        if (index < 0 && local.Length > 0)
        {
            // 这条链路的本机地址当前不在网卡上（网卡拔了或换了）：照原样列出来，由校验提示
            CbLinkLocal.Items.Add(new ComboBoxItem { Content = local + "（本机当前没有这个地址）", Tag = local });
            index = CbLinkLocal.Items.Count - 1;
        }
        CbLinkLocal.SelectedIndex = Math.Max(0, index);
        TbLinkPeer.Text = link.PeerAddress ?? "";
        NumLinkPort.Text = link.Port?.ToString() ?? "";
        ClearLinkErrors();
        LinkEditor.Visibility = Visibility.Visible;
        UpdateLinkButtons();
        TbLinkPeer.Focus();
    }

    private void ClearLinkErrors()
    {
        LinkLocalHint.Error = "";
        LinkPeerHint.Error = "";
        LinkPortHint.Error = "";
    }

    private void CloseLinkEditor()
    {
        LinkEditor.Visibility = Visibility.Collapsed;
        UpdateLinkButtons();
    }

    private void BtnLinkCancel_Click(object sender, RoutedEventArgs e) => CloseLinkEditor();

    private void LinkEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ReferenceEquals(e.OriginalSource, BtnLinkCancel)) return;
        e.Handled = true;
        CommitLinkEditor();
    }

    private void BtnLinkSave_Click(object sender, RoutedEventArgs e) => CommitLinkEditor();

    /// <summary>校验行内编辑器的内容并写回工作副本；有错时显示在编辑器的字段下面。</summary>
    private bool CommitLinkEditor()
    {
        var local = (CbLinkLocal.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var peer = TbLinkPeer.Text;
        var port = NumLinkPort.Text;
        var mainPort = NumHbPort.IntValue ?? _loaded?.Heartbeat.Port ?? 5390;
        var mainLocal = _loaded?.Self?.LocalAddress ?? "";
        var mainPeer = _loaded?.Peer?.PeerAddress ?? "";
        var others = _links.Where((_, i) => i != _editingIndex);
        var errors = HeartbeatLinkRules.Validate(local, peer, port, others, mainPort, mainLocal, mainPeer);
        ClearLinkErrors();
        foreach (var error in errors)
        {
            if (error.Key == "Local") LinkLocalHint.Error = error.Message;
            else if (error.Key == "Peer") LinkPeerHint.Error = error.Message;
            else LinkPortHint.Error = error.Message;
        }
        if (errors.Count > 0)
        {
            if (errors[0].Key == "Local") CbLinkLocal.Focus();
            else if (errors[0].Key == "Peer") TbLinkPeer.Focus();
            else NumLinkPort.FocusEdit();
            return false;
        }
        var built = HeartbeatLinkRules.Build(local, peer, port);
        if (_editingIndex < 0) _links.Add(built);
        else _links[_editingIndex] = built;
        CloseLinkEditor();
        RefreshLinks();
        if (_editingIndex < 0) LinkList.SelectedIndex = _links.Count - 1;
        else LinkList.SelectedIndex = _editingIndex;
        MarkDirty();
        return true;
    }

    private void BtnLinkRemove_Click(object sender, RoutedEventArgs e)
    {
        if (LinkList.SelectedIndex < 0 || LinkList.SelectedIndex >= _links.Count) return;
        // 只从工作副本里移除；点「应用」才写进配置，「还原修改」可以撤销
        _links.RemoveAt(LinkList.SelectedIndex);
        RefreshLinks();
        MarkDirty();
    }
}
