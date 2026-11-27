using System.Windows;
using System.Windows.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ④ 步（创建支）：虚拟 IP。默认建议值避开本机地址（GUI-06）；虚拟 IP 不得与本机网卡地址相同；
/// 运行中的集群重跑向导时，集群正在使用的虚拟 IP 不算被占用（GUI-05）。
/// </summary>
public partial class VipStep : WizardPage
{
    private enum Check { Unknown, Checking, Available, OnThisMachine, ClusterVip, Occupied, Invalid }

    private IReadOnlyList<WizardNic> _nics = Array.Empty<WizardNic>();
    private IReadOnlyCollection<string> _local = Array.Empty<string>();
    private bool _suppress = true;
    private bool _loaded;
    private bool _userTyped;
    private int _version;
    private int _checkVersion;
    private Check _check = Check.Unknown;

    public override WizardStep Step => WizardStep.Vip;

    public VipStep()
    {
        InitializeComponent();
    }

    /// <summary>最近一次占用检查的结论文字（测试读取）。</summary>
    internal string ResultText => VipResult.Text;

    /// <summary>占用检查已通过：可用，或就是本集群正在使用的虚拟 IP。</summary>
    internal bool CheckPassed => _check is Check.Available or Check.OnThisMachine or Check.ClusterVip;

    public override async Task EnterAsync()
    {
        var version = ++_version;
        // 上一次离开时还没出结论的检查已随页面离开作废
        if (_check == Check.Checking) _check = Check.Unknown;
        if (State.Vip.Length == 0) _userTyped = false;
        if (!_loaded)
        {
            AdapterStatus.Text = "正在读取本机网卡…";
            var nics = await Task.Run(Host.Probes.CaptureNics);
            if (version != _version) return;
            var local = await Task.Run(Host.Probes.LocalAddresses);
            if (version != _version) return;
            _nics = nics;
            _local = local;
            _loaded = true;
        }

        _suppress = true;
        try
        {
            var adapters = _nics.Select(n => n.Adapter).Distinct().ToList();
            CbVipAdapter.Items.Clear();
            foreach (var adapter in adapters) CbVipAdapter.Items.Add(adapter);

            // 绑定网卡默认跟随心跳地址所在网卡；原来选的那块仍在本机已连接的网卡里时保留
            var heartbeat = _nics.FirstOrDefault(n => n.Ip == State.HeartbeatIp);
            var wanted = State.VipAdapter is { } saved && adapters.Contains(saved) ? saved : heartbeat?.Adapter;
            CbVipAdapter.SelectedIndex = wanted is null ? -1 : adapters.IndexOf(wanted);
            if (heartbeat is not null && WizardRules.PrefixError(State.VipPrefix) is not null)
                State.VipPrefix = heartbeat.Prefix.ToString();
            TbVipPrefix.Text = State.VipPrefix;
            TbVip.Text = State.Vip;
        }
        finally
        {
            _suppress = false;
        }
        State.VipAdapter = CbVipAdapter.SelectedItem as string;
        UpdateAdapterStatus();

        if (State.Vip.Length == 0) await SuggestAsync(version);
        else if (_check == Check.Unknown) await CheckAsync();
    }

    private void UpdateAdapterStatus()
    {
        var adapter = CbVipAdapter.SelectedItem as string;
        var nic = _nics.FirstOrDefault(n => n.Adapter == adapter);
        AdapterStatus.Text = nic is null ? "" : nic.StatusText;
    }

    /// <summary>
    /// 默认建议：心跳地址同网段的 .250；被占用就依次试 .251、.252，都不行留空。
    /// 期间用户一旦动手输入就停止，不覆盖用户填的地址。
    /// </summary>
    private async Task SuggestAsync(int version)
    {
        var heartbeat = _nics.FirstOrDefault(n => n.Ip == State.HeartbeatIp);
        if (heartbeat is null) return;
        var taken = new HashSet<string>(_local, StringComparer.Ordinal) { State.HeartbeatIp, State.PeerHeartbeatAddress.Trim(), State.Witness.Trim() };
        var candidates = WizardRules.SuggestVips(heartbeat.Ip, heartbeat.Prefix).Where(c => !taken.Contains(c)).ToList();
        if (candidates.Count == 0) return;
        _check = Check.Checking;
        VipResult.Busy("正在检查占用…");
        foreach (var candidate in candidates)
        {
            var outcome = await Task.Run(() => Host.Probes.Ping(candidate, 1000));
            if (version != _version || _userTyped) return;
            if (!outcome.Reachable)
            {
                _suppress = true;
                TbVip.Text = candidate;
                _suppress = false;
                State.Vip = candidate;
                await CheckAsync();
                return;
            }
        }
        if (version != _version) return;
        _check = Check.Unknown;
        VipResult.Warning("常用地址都已被占用，请手动填写一个空闲的地址。");
    }

    /// <summary>
    /// 占用检查：先过规则（格式、与本机 / 对端地址的关系、同网段），再按关系出结论——
    /// 本集群正在使用的虚拟 IP 直接放行，其余地址 ping 一下看有没有设备应答。
    /// </summary>
    public async Task CheckAsync()
    {
        var version = ++_checkVersion;
        CancelDebounced();
        var vip = TbVip.Text.Trim();
        if (!FormatCheck())
        {
            _check = Check.Invalid;
            VipResult.Clear();
            return;
        }
        switch (WizardRules.ClassifyVip(vip, _local, State.Existing))
        {
            case VipRelation.ClusterVipHere:
                _check = Check.OnThisMachine;
                VipResult.Info("已经配置在本机网卡上，可以继续使用");
                return;
            case VipRelation.ClusterVipOnPeer:
                _check = Check.ClusterVip;
                VipResult.Info("这是集群正在使用的虚拟 IP，当前由另一台服务器持有，可以继续使用");
                return;
        }
        _check = Check.Checking;
        VipResult.Busy("正在检查占用…");
        var outcome = await Task.Run(() => Host.Probes.Ping(vip, 1500));
        // 等待期间地址改了：这次的结果作废
        if (version != _checkVersion || TbVip.Text.Trim() != vip) return;
        if (outcome.Reachable)
        {
            _check = Check.Occupied;
            VipResult.Error("已被其他设备占用，请换一个地址");
        }
        else
        {
            _check = Check.Available;
            VipResult.Success("可用");
        }
    }

    /// <summary>格式类检查：虚拟 IP、前缀、绑定网卡。通过返回 true。</summary>
    private bool FormatCheck()
    {
        var heartbeat = _nics.FirstOrDefault(n => n.Ip == State.HeartbeatIp);
        var heartbeatPrefix = heartbeat?.Prefix ?? WizardRules.DefaultPrefix;
        var peers = new[] { State.PeerHeartbeatAddress.Trim() };
        VipError.Error = WizardRules.VipRuleError(TbVip.Text, heartbeatPrefix, State.HeartbeatIp, heartbeatPrefix, _local, peers, State.Existing) ?? "";
        PrefixError.Error = WizardRules.PrefixError(TbVipPrefix.Text) ?? "";
        AdapterError.Error = _nics.Count > 0 && CbVipAdapter.SelectedItem is null ? "请选择绑定网卡" : "";
        return VipError.Error.Length == 0 && PrefixError.Error.Length == 0 && AdapterError.Error.Length == 0;
    }

    /// <summary>确认页开始执行前调用：格式必须通过，占用检查没做过就补做一次。</summary>
    public async Task<bool> EnsureCheckedAsync()
    {
        if (!_loaded) await EnterAsync();
        if (!FormatCheck()) return false;
        if (CheckPassed) return true;
        await CheckAsync();
        return CheckPassed;
    }

    public override bool ValidateAll()
    {
        if (!FormatCheck())
        {
            FocusFirst(VipError.Error.Length > 0 ? TbVip : null,
                PrefixError.Error.Length > 0 ? TbVipPrefix : null,
                AdapterError.Error.Length > 0 ? CbVipAdapter : null);
            return false;
        }
        if (CheckPassed) return true;
        if (_check == Check.Unknown)
        {
            // 还没检查过：现在就查，结论出来后再点一次「下一步」
            _ = GuardAsync(CheckAsync, "检查虚拟 IP 占用");
        }
        if (_check != Check.Occupied) VipResult.Info("请等占用检查完成后再继续");
        return false;
    }

    private void TbVip_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.Vip = TbVip.Text;
        _userTyped = true;
        _check = Check.Unknown;
        VipResult.Clear();
        MarkDirty();
        Debounce("vip", () => { VipError.Error = ""; FormatCheck(); });
    }

    private async void TbVip_LostFocus(object sender, RoutedEventArgs e)
    {
        // 已有检查在进行（默认建议正在探测）时不重复发起
        if (_suppress || HostOrNull is null || TbVip.Text.Trim().Length == 0 || _check == Check.Checking) return;
        CancelDebounced();
        await GuardAsync(CheckAsync, "检查虚拟 IP 占用");
    }

    private void TbVipPrefix_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.VipPrefix = TbVipPrefix.Text;
        _check = Check.Unknown;
        VipResult.Clear();
        MarkDirty();
        Debounce("prefix", () => PrefixError.Error = WizardRules.PrefixError(TbVipPrefix.Text) ?? "");
    }

    private void TbVipPrefix_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        CancelDebounced();
        PrefixError.Error = WizardRules.PrefixError(TbVipPrefix.Text) ?? "";
    }

    private void CbVipAdapter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.VipAdapter = CbVipAdapter.SelectedItem as string;
        AdapterError.Error = "";
        UpdateAdapterStatus();
        MarkDirty();
    }

    /// <summary>服务端拒绝保存时，把虚拟 IP 相关的原因显示到对应输入框下方。</summary>
    public override bool ShowServerErrors(IReadOnlyList<Ha.Core.Contracts.FieldErrorDto> errors)
    {
        var shown = false;
        var ip = errors.Where(e => e.Field.Equals("Vip.Ip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ip.Count > 0) { VipError.Error = string.Join("；", ip.Select(e => e.Message)); shown = true; }
        var prefix = errors.Where(e => e.Field.Equals("Vip.PrefixLength", StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefix.Count > 0) { PrefixError.Error = string.Join("；", prefix.Select(e => e.Message)); shown = true; }
        var adapter = errors.Where(e => e.Field.Equals("Vip.AdapterName", StringComparison.OrdinalIgnoreCase)).ToList();
        if (adapter.Count > 0) { AdapterError.Error = string.Join("；", adapter.Select(e => e.Message)); shown = true; }
        if (shown) FocusFirst(ip.Count > 0 ? TbVip : prefix.Count > 0 ? TbVipPrefix : CbVipAdapter);
        return shown;
    }

    private async void BtnCheckVip_Click(object sender, RoutedEventArgs e) => await GuardAsync(CheckAsync, "检查虚拟 IP 占用");
}
