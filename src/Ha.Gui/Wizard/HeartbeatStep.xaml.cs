using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ③ 步（创建支）：心跳网络。心跳地址只列已连接的网卡（有线在前），编辑模式按已配置的地址选中（GUI-07）；
/// 校验在输入停顿 400 毫秒与失焦时做，点「下一步」时全量检查。
/// </summary>
public partial class HeartbeatStep : WizardPage
{
    private IReadOnlyList<WizardNic> _nics = Array.Empty<WizardNic>();
    private bool _suppress = true;
    private int _version;

    /// <summary>见证地址是不是自动带入的默认网关：是的话换网卡时跟着换，用户改过就不再动。</summary>
    private bool _witnessIsDefault;
    private bool _witnessInitialized;

    public override WizardStep Step => WizardStep.Heartbeat;

    public HeartbeatStep()
    {
        InitializeComponent();
    }

    /// <summary>下拉里的网卡清单（测试读取）。</summary>
    internal IReadOnlyList<WizardNic> Nics => _nics;

    public override async Task EnterAsync()
    {
        var version = ++_version;
        HeartbeatStatus.Text = "正在读取本机网卡…";
        var nics = await Task.Run(Host.Probes.CaptureNics);
        if (version != _version) return;
        _nics = nics;

        _suppress = true;
        try
        {
            CbHeartbeat.Items.Clear();
            foreach (var nic in _nics)
                CbHeartbeat.Items.Add(new ComboBoxItem { Content = nic.ItemText, Tag = nic });

            // 编辑模式：选中已配置的心跳地址；本机已连接的网卡上没有这个地址时留空并醒目标注，不静默换成别的网卡
            var selected = State.ResolveHeartbeat(_nics);
            CbHeartbeat.SelectedIndex = selected is null
                ? (State.HeartbeatIp.Length == 0 && _nics.Count > 0 ? 0 : -1)
                : _nics.ToList().IndexOf(selected);

            TbHeartbeatPort.Text = State.HeartbeatPort;
            TbWitness.Text = State.Witness;
            TbPeer.Text = State.PeerHeartbeatAddress;
            if (!_witnessInitialized)
            {
                _witnessIsDefault = !State.IsEditMode && string.IsNullOrEmpty(State.Witness);
                _witnessInitialized = true;
            }
        }
        finally
        {
            _suppress = false;
        }
        // 首次配置时选中的第一块网卡就是心跳地址；编辑模式原地址已不在本机时保留原值，留给校验拦下
        if (SelectedNic is { } chosen) State.HeartbeatIp = chosen.Ip;
        PeerResult.Clear();
        UpdateHeartbeatStatus();
        // 自动带入的网关在这之后才出现：换过网卡就按新网卡重取
        if (_witnessIsDefault && SelectedNic?.Gateway is { } gateway && TbWitness.Text.Trim() != gateway)
        {
            _suppress = true;
            TbWitness.Text = gateway;
            _suppress = false;
            State.Witness = gateway;
        }
    }

    private WizardNic? SelectedNic =>
        CbHeartbeat.SelectedIndex >= 0 && CbHeartbeat.SelectedIndex < _nics.Count ? _nics[CbHeartbeat.SelectedIndex] : null;

    private void UpdateHeartbeatStatus()
    {
        var nic = SelectedNic;
        HeartbeatStatus.Text = nic is null
            ? (State.MissingHeartbeatAddress is { } missing
                ? $"已配置的心跳地址 {missing} 不在本机已连接的网卡上。" // 一行以内；怎么办由下面的错误提示说
                : _nics.Count == 0 ? "没有检测到已连接的网卡。请插好网线后重新进入这一步。" : "请选择一块网卡")
            : nic.StatusText + (nic.Virtual ? "（虚拟网卡）" : "");
        HeartbeatStatus.Foreground = State.MissingHeartbeatAddress is not null && nic is null
            ? StaticBrushes.DangerText
            : StaticBrushes.TextSecondary;
    }

    private void CbHeartbeat_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.MissingHeartbeatAddress = null;
        var nic = SelectedNic;
        if (nic is not null) State.HeartbeatIp = nic.Ip;
        if (_witnessIsDefault && nic?.Gateway is { } gateway)
        {
            _suppress = true;
            TbWitness.Text = gateway;
            _suppress = false;
            State.Witness = gateway;
            WitnessResult.Clear();
        }
        UpdateHeartbeatStatus();
        HeartbeatError.Error = "";
        if (WitnessError.Error.Length > 0) ValidateWitness();
        if (PeerError.Error.Length > 0) ValidatePeer();
        MarkDirty();
    }

    private void TbHeartbeatPort_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.HeartbeatPort = TbHeartbeatPort.Text;
        MarkDirty();
        Debounce("port", ValidatePort);
    }

    private void TbWitness_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.Witness = TbWitness.Text;
        _witnessIsDefault = false;
        WitnessResult.Clear();
        MarkDirty();
        Debounce("witness", ValidateWitness);
    }

    private void TbPeer_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.PeerHeartbeatAddress = TbPeer.Text;
        // 地址一改，上次的连通性结果作废
        PeerResult.Clear();
        MarkDirty();
        Debounce("peer", ValidatePeer);
    }

    private void Field_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        CancelDebounced();
        ValidatePort();
        ValidateWitness();
        ValidatePeer();
    }

    private void ValidatePort() => PortError.Error = WizardRules.PortError(TbHeartbeatPort.Text) ?? "";

    private void ValidateWitness()
    {
        var text = TbWitness.Text.Trim();
        WitnessError.Error = text.Length > 0 && !WizardRules.IsIPv4(text) ? "请输入 IPv4 地址（例如 192.168.1.1），或留空" : "";
    }

    private void ValidatePeer()
    {
        var text = TbPeer.Text.Trim();
        PeerError.Error = text.Length == 0 ? ""
            : !WizardRules.IsIPv4(text) ? "请输入对端的 IPv4 地址，或留空"
            : text == State.HeartbeatIp ? "对端心跳地址不能是本机地址"
            : "";
    }

    /// <summary>全部校验通过（不显示错误）；确认页开始执行前用它复核。</summary>
    public bool IsValid() =>
        SelectedNic is not null
        && WizardRules.PortError(TbHeartbeatPort.Text) is null
        && (TbWitness.Text.Trim().Length == 0 || WizardRules.IsIPv4(TbWitness.Text))
        && (TbPeer.Text.Trim().Length == 0 || (WizardRules.IsIPv4(TbPeer.Text) && TbPeer.Text.Trim() != State.HeartbeatIp));

    public override bool ValidateAll()
    {
        CancelDebounced();
        HeartbeatError.Error = SelectedNic is null ? "请选择心跳地址" : "";
        ValidatePort();
        ValidateWitness();
        ValidatePeer();
        if (HeartbeatError.Error.Length > 0 || PortError.Error.Length > 0 || WitnessError.Error.Length > 0 || PeerError.Error.Length > 0)
        {
            FocusFirst(HeartbeatError.Error.Length > 0 ? CbHeartbeat : null,
                PortError.Error.Length > 0 ? TbHeartbeatPort : null,
                WitnessError.Error.Length > 0 ? TbWitness : null,
                PeerError.Error.Length > 0 ? TbPeer : null);
            return false;
        }
        return true;
    }

    /// <summary>服务端拒绝保存时，把心跳相关的原因显示到对应输入框下方；接不住的返回 false。</summary>
    public override bool ShowServerErrors(IReadOnlyList<FieldErrorDto> errors)
    {
        var shown = false;
        void Put(FieldHint hint, string text)
        {
            hint.Error = text;
            shown = true;
        }
        var ports = errors.Where(e => e.Field.EndsWith("HeartbeatPort", StringComparison.OrdinalIgnoreCase) || e.Field.Equals("Heartbeat.Port", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ports.Count > 0) Put(PortError, string.Join("；", ports.Select(e => e.Message)));
        var local = errors.Where(e => e.Field.Equals("Self.LocalAddress", StringComparison.OrdinalIgnoreCase)).ToList();
        if (local.Count > 0) Put(HeartbeatError, string.Join("；", local.Select(e => e.Message)));
        var witness = errors.Where(e => e.Field.Equals("Heartbeat.WitnessAddress", StringComparison.OrdinalIgnoreCase)).ToList();
        if (witness.Count > 0) Put(WitnessError, string.Join("；", witness.Select(e => e.Message)));
        var peer = errors.Where(e => e.Field is "Peer.PeerAddress" or "Peer.LocalAddress" or "Self.PeerAddress").ToList();
        if (peer.Count > 0) Put(PeerError, string.Join("；", peer.Select(e => e.Message)));
        if (shown) FocusFirst(ports.Count > 0 ? TbHeartbeatPort : local.Count > 0 ? CbHeartbeat : witness.Count > 0 ? TbWitness : TbPeer);
        return shown;
    }

    private async void BtnTestWitness_Click(object sender, RoutedEventArgs e) => await GuardAsync(TestWitnessAsync, "测试见证地址");

    internal async Task TestWitnessAsync()
    {
        var address = TbWitness.Text.Trim();
        if (!WizardRules.IsIPv4(address))
        {
            WitnessResult.Error("请先输入 IPv4 地址");
            return;
        }
        BtnTestWitness.IsEnabled = false;
        WitnessResult.Busy("正在测试…");
        try
        {
            var outcome = await Task.Run(() => Host.Probes.Ping(address, 2000));
            // 等待期间地址改了：这次的结果作废
            if (TbWitness.Text.Trim() != address) return;
            if (outcome.Reachable) WitnessResult.Success($"可达（{outcome.RoundtripMs} 毫秒）");
            else WitnessResult.Error("没有响应。请换一个两台服务器都能 ping 通的地址，例如交换机管理地址。");
        }
        finally
        {
            BtnTestWitness.IsEnabled = true;
        }
    }

    private async void BtnTestPeer_Click(object sender, RoutedEventArgs e) => await GuardAsync(TestPeerAsync, "测试对端连通");

    internal async Task TestPeerAsync()
    {
        var address = TbPeer.Text.Trim();
        if (!WizardRules.IsIPv4(address))
        {
            PeerResult.Error("请先输入对端的 IPv4 地址");
            return;
        }
        BtnTestPeer.IsEnabled = false;
        PeerResult.Busy($"正在测试 {address}…");
        try
        {
            var ping = await Task.Run(() => Host.Probes.Ping(address, 2000));
            if (TbPeer.Text.Trim() != address) return;
            if (!ping.Reachable)
            {
                PeerResult.Error("对端不可达。请检查网线、IP 地址与防火墙。");
                return;
            }
            // 先 ping 再连对端的集群传输端口：端口有响应说明对端的 HotHA 已经在运行
            var transferPort = State.Existing?.TransferPort ?? 5391;
            var tcp = await Host.Service.ProbeTcpAsync(address, transferPort, 3000, Host.Lifetime);
            if (TbPeer.Text.Trim() != address) return;
            if (tcp.Ok) PeerResult.Success("可达（HotHA 已响应）");
            else PeerResult.Info("地址可以 ping 通，但对端的 HotHA 没有响应。对端装好 HotHA 并加入集群后即可。");
        }
        finally
        {
            BtnTestPeer.IsEnabled = true;
        }
    }
}
