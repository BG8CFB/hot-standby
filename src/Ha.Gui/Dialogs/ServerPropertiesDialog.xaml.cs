using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 服务器属性配置（四个页签——常规/网络/日志/资源监控，
/// 不设后端无对应能力的磁盘卷/RAID/SNMP 页，不造假占位）。
/// 常规页=本机信息只读拼装；网络页=集群/心跳/传输/链路/见证/VIP 冗余/回切（PolicyPage 全量迁移+
/// 网络页：端口 ≥1025、互不重复、黄条「重启服务才生效」）；日志页=路径+最近事件+
/// 查看器入口；资源监控页=AppMonitor+受控服务清单（顺序编辑）。
/// 保存=双通道（ConfigStore.Save 落盘 + GuiPipe.SaveConfig 热加载）。
/// </summary>
public partial class ServerPropertiesDialog : Window
{
    private readonly ClusterStatusSnapshot _snap;

    private sealed record GuardedRow(int Order, string Name);
    private sealed record LogRow(string Level, string Time, string Message, Brush LevelBrush);

    private ClusterConfig? _cfg;
    private bool _saving;

    public ServerPropertiesDialog(ClusterStatusSnapshot snap)
    {
        _snap = snap;
        InitializeComponent();
        FillGeneral();
        LoadFromConfig();
        Loaded += async (_, _) => await LoadRecentLogsAsync();
    }

    // ============ 常规页（只读拼装） ============

    private void FillGeneral()
    {
        var ips = NetProbe.EnumIps().ToList();
        RoServerName.Text = $"服务器名称：{Environment.MachineName}";
        RoCluster.Text = $"集群名称：{ConfigStore.TryLoad()?.Name ?? "（未配置）"}";
        RoIps.Text = "IP 地址：\n" + string.Join("\n", ips.Select(i => $"    {i.Ip}/{i.Prefix}（{i.Adapter}）"));
        var os = OsCompat.GetRealVersion();
        RoOs.Text = $"操作系统：Windows NT {os}（{Environment.OSVersion.Platform}）";
        RoMem.Text = $"物理内存：{NetProbe.TotalMemoryGb():F1} GB";
        RoRole.Text = $"当前角色：{Zh.Role(_snap.MyRole)}    引擎：{(_snap.EngineRunning ? "运行中" : "停止")}（{_snap.EngineState}）";
        RoVip.Text = string.IsNullOrEmpty(_snap.Vip) ? "虚拟 IP：未配置" : $"虚拟 IP：{_snap.Vip}{(_snap.VipHeld == true ? "（本机持有）" : "")}";
        RoPeer.Text = _snap.PeerAlive
            ? $"对端服务器：在线（最后心跳 {_snap.PeerLastSeenLocal:HH:mm:ss}）"
            : "对端服务器：离线 / 未配对";
        RoGuiVer.Text = $"管理控制台版本：{AppInfo.DisplayVersion}";
        RoAgentVer.Text = $"后台服务版本：{AppInfo.DisplayVersion}（与服务同包发布，版本一致）";
    }

    // ============ 网络页 / 资源监控页加载 ============

    private void LoadFromConfig()
    {
        _cfg = ConfigStore.TryLoad();
        if (_cfg is null)
        {
            HintText.Text = "未检测到集群配置——请先完成配置向导";
            NetworkPanel.IsEnabled = false;
            ResPanel.IsEnabled = false;
            BtnOk.IsEnabled = false;
            return;
        }
        var cfg = _cfg;

        TbClusterName.Text = cfg.Name;
        TbIntervalSec.Text = (cfg.Heartbeat.IntervalMs / 1000.0).ToString("0.###");
        TbDeadThreshold.Text = cfg.Heartbeat.DeadThreshold.ToString();
        TbHbPort.Text = cfg.Heartbeat.Port.ToString();
        TbPeerHbPort.Text = cfg.Heartbeat.PeerPort?.ToString() ?? "";
        TbPeerAddr.Text = cfg.Peer.PeerAddress ?? "";
        TbTransferPort.Text = cfg.TransferPort.ToString();
        TbPeerTransferPort.Text = cfg.PeerTransferPort?.ToString() ?? "";
        TbTransferAddresses.Text = string.Join(";", cfg.TransferAddresses);

        LvLinks.Items.Clear();
        foreach (var l in cfg.Heartbeat.ExtraLinks) LvLinks.Items.Add(l);

        TbWitnessAddress.Text = cfg.Heartbeat.WitnessAddress ?? "";
        TbWitnessAddresses.Text = string.Join(";", cfg.Heartbeat.WitnessAddresses);
        TbWitnessConfirmCount.Text = cfg.Heartbeat.WitnessConfirmCount.ToString();
        TbProbeTimeoutMs.Text = cfg.Heartbeat.ProbeTimeoutMs.ToString();
        CbWitnessProbeMode.SelectedIndex =
            string.Equals(cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        TbWitnessTcpPort.Text = cfg.Heartbeat.WitnessTcpPort.ToString();
        ChkFailOnHeartbeatOnly.IsChecked = cfg.Heartbeat.FailOnHeartbeatOnly;
        ChkStopAppsWhenIsolated.IsChecked = cfg.Heartbeat.StopAppsWhenIsolated;
        TbMaxReplicaLagSec.Text = cfg.Heartbeat.MaxReplicaLagSec > 0 ? cfg.Heartbeat.MaxReplicaLagSec.ToString() : "";

        TbFailoverAdapter.Text = cfg.Vip.FailoverAdapterName ?? "";
        TbNicErrorDelayMs.Text = cfg.Vip.NicErrorDelayMs.ToString();
        TbGarpCount.Text = cfg.Vip.GratuitousArpCount.ToString();

        CbFailbackPolicy.SelectedIndex = cfg.Failback.IsAuto ? 1 : 0;
        TbPeerStableSec.Text = cfg.Failback.PeerStableSec.ToString();
        TbResyncGateSec.Text = cfg.Failback.ResyncGateSec.ToString();
        ChkVerifyBeforeSwitch.IsChecked = cfg.Failback.VerifyBeforeSwitch;
        TbDeviationFiles.Text = cfg.Failback.DeviationFiles.ToString();
        UpdateGateEnablement();

        ChkAppMonitorEnabled.IsChecked = cfg.AppMonitor.Enabled;
        TbAppIntervalSec.Text = cfg.AppMonitor.IntervalSec.ToString();
        TbRestartLimit.Text = cfg.AppMonitor.RestartLimit.ToString();
        TbWindowSec.Text = cfg.AppMonitor.WindowSec.ToString();
        ReloadGuarded();
    }

    private void ReloadGuarded()
    {
        LvGuarded.Items.Clear();
        if (_cfg is null) return;
        for (var i = 0; i < _cfg.GuardedServices.Count; i++)
            LvGuarded.Items.Add(new GuardedRow(i + 1, _cfg.GuardedServices[i]));
    }

    /// <summary>手动回切时门控时长无意义——置灰减少误导（值仍保留，切回自动时原值可见）。</summary>
    private void UpdateGateEnablement()
    {
        var isAuto = CbFailbackPolicy.SelectedIndex == 1;
        TbPeerStableSec.IsEnabled = isAuto;
        TbResyncGateSec.IsEnabled = isAuto;
    }

    private void CbFailbackPolicy_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TbPeerStableSec is not null) UpdateGateEnablement(); // InitializeComponent 期事件先行的 guard
    }

    // ============ 页签 ============

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb || tb.Tag is not string tag || !int.TryParse(tag, out var idx)) return;
        SwitchTab(idx);
    }

    private void SwitchTab(int idx)
    {
        PageGeneral.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageNetwork.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageLogs.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageRes.Visibility = idx == 3 ? Visibility.Visible : Visibility.Collapsed;
        TabGeneral.IsChecked = idx == 0;
        TabNetwork.IsChecked = idx == 1;
        TabLogs.IsChecked = idx == 2;
        TabRes.IsChecked = idx == 3;
    }

    // ============ 附加心跳链路（HbLinkDialog） ============

    private void BtnLinkAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null) return;
        var list = _cfg.Heartbeat.ExtraLinks;
        var dlg = new HbLinkDialog(list, null, _cfg.Heartbeat.Port) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            list.Add(dlg.Result);
            LvLinks.Items.Add(dlg.Result);
        }
    }

    private void BtnLinkEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null || LvLinks.SelectedItem is not HeartbeatLink link) return;
        var dlg = new HbLinkDialog(_cfg.Heartbeat.ExtraLinks, link, _cfg.Heartbeat.Port) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            var idx = _cfg.Heartbeat.ExtraLinks.IndexOf(link);
            _cfg.Heartbeat.ExtraLinks[idx] = dlg.Result;
            LvLinks.Items[idx] = dlg.Result;
        }
    }

    private void BtnLinkDel_Click(object sender, RoutedEventArgs e)
    {
        if (LvLinks.SelectedItem is not HeartbeatLink link) return;
        _cfg?.Heartbeat.ExtraLinks.Remove(link);
        LvLinks.Items.Remove(link);
    }

    // ============ 受控服务清单 ============

    private void BtnSvcAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null) return;
        var dlg = new SelectNtServiceDialog(_cfg.GuardedServices) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is not null)
        {
            foreach (var name in dlg.Result)
                if (!_cfg.GuardedServices.Contains(name, StringComparer.OrdinalIgnoreCase))
                    _cfg.GuardedServices.Add(name);
            ReloadGuarded();
        }
    }

    private void BtnSvcUp_Click(object sender, RoutedEventArgs e) => MoveGuarded(-1);
    private void BtnSvcDown_Click(object sender, RoutedEventArgs e) => MoveGuarded(+1);

    /// <summary>上移/下移：交换相邻顺序（顺序=接管时拉起顺序，数据库在前应用在后）。</summary>
    private void MoveGuarded(int delta)
    {
        if (_cfg is null || LvGuarded.SelectedItem is not GuardedRow row || row.Order < 1) return;
        var idx = row.Order - 1;
        var to = idx + delta;
        if (to < 0 || to >= _cfg.GuardedServices.Count) return;
        (_cfg.GuardedServices[idx], _cfg.GuardedServices[to]) = (_cfg.GuardedServices[to], _cfg.GuardedServices[idx]);
        ReloadGuarded();
        LvGuarded.SelectedIndex = to;
    }

    private void BtnSvcRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null || LvGuarded.SelectedItem is not GuardedRow row) return;
        _cfg.GuardedServices.RemoveAt(row.Order - 1);
        ReloadGuarded();
    }

    // ============ 日志页 ============

    private async Task LoadRecentLogsAsync()
    {
        var (ok, lines, _) = await Task.Run(() => GuiPipe.GetLogs(50));
        if (!ok) return;
        LvRecent.Items.Clear();
        foreach (var ev in lines.Take(50))
            LvRecent.Items.Add(new LogRow(
                LevelZh(ev.Level), ev.Time.ToString("yyyy-MM-dd HH:mm:ss"), ev.Message, LevelBrush(ev.Level)));
    }

    private static string LevelZh(string level) => level switch
    {
        "INFO" => "信息",
        "WARN" => "警告",
        "ERROR" => "错误",
        "DEBUG" => "调试",
        _ => level,
    };

    private static Brush LevelBrush(string level) => level switch
    {
        "ERROR" => (Brush)Application.Current.FindResource("BrushDanger"),
        "WARN" => (Brush)Application.Current.FindResource("BrushWarn"),
        "DEBUG" => (Brush)Application.Current.FindResource("BrushMuted"),
        _ => (Brush)Application.Current.FindResource("BrushText"),
    };

    private void BtnOpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(AppPaths.ConfigDir, "logs"); // 运行时数据：ProgramData\HotHA\logs\（与 Agent 落盘约定一致）
        if (!Directory.Exists(dir))
        {
            MessageBoxEx.Show(this, $"日志目录不存在：{dir}", "信息", MsgBoxKind.Info);
            return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBoxEx.Show(this, $"打开目录失败：{ex.Message}", "错误", MsgBoxKind.Error); }
    }

    private void BtnLogViewer_Click(object sender, RoutedEventArgs e) =>
        new LogViewerWindow { Owner = this }.Show();

    private void BtnResMon_Click(object sender, RoutedEventArgs e) =>
        new ResourceMonitorWindow { Owner = this }.Show();

    // ============ 校验与保存 ============

    private static bool ParseInt(string text, int min, int max, string label, out int value, out string err)
    {
        if (!int.TryParse(text.Trim(), out value) || value < min || value > max)
        {
            err = $"{label}：需为 {min}~{max} 的整数（当前输入「{text.Trim()}」）";
            return false;
        }
        err = "";
        return true;
    }

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is null || _saving) return;

        // ---- 集群/心跳/端口族（≥1025 + 互不重复）----
        if (!ParseInt(TbIntervalSec.Text, 1, 30, "心跳间隔", out var intervalSec, out var e0)) { Fail(e0); return; }
        if (!ParseInt(TbDeadThreshold.Text, 3, 10, "最大丢失次数", out var deadThreshold, out var e1)) { Fail(e1); return; }
        if (!ParseInt(TbHbPort.Text, 1025, 65535, "本机心跳端口", out var hbPort, out var e2)) { Fail(e2); return; }
        if (!ParseInt(TbTransferPort.Text, 1025, 65535, "本机传输端口", out var transferPort, out var e3)) { Fail(e3); return; }
        int? peerHbPort = null;
        if (TbPeerHbPort.Text.Trim().Length > 0
            && (!int.TryParse(TbPeerHbPort.Text.Trim(), out var phb) || phb is < 1025 or > 65535))
        { Fail("对端心跳端口：需为 1025~65535 的整数（留空=同本机）"); return; }
        else if (TbPeerHbPort.Text.Trim().Length > 0) peerHbPort = int.Parse(TbPeerHbPort.Text.Trim());
        int? peerTransferPort = null;
        if (TbPeerTransferPort.Text.Trim().Length > 0
            && (!int.TryParse(TbPeerTransferPort.Text.Trim(), out var pt) || pt is < 1025 or > 65535))
        { Fail("对端传输端口：需为 1025~65535 的整数（留空=同本机）"); return; }
        else if (TbPeerTransferPort.Text.Trim().Length > 0) peerTransferPort = int.Parse(TbPeerTransferPort.Text.Trim());
        if (!ParseInt(TbWitnessTcpPort.Text, 1, 65535, "见证 TCP 端口", out var witnessTcpPort, out var e4)) { Fail(e4); return; }

        // 端口互斥（「服务器端口号存在相同」——两两不重复）
        var ports = new[] { hbPort, transferPort, witnessTcpPort }.Concat(new[] { peerHbPort, peerTransferPort }.Where(p => p.HasValue).Cast<int>());
        if (ports.GroupBy(p => p).Any(g => g.Count() > 1)) { Fail("服务器端口号存在相同"); return; }

        // ---- 见证（PolicyPage 迁移）----
        if (!ParseInt(TbWitnessConfirmCount.Text, 1, 99, "见证确认次数", out var confirmCount, out var e5)) { Fail(e5); return; }
        if (!ParseInt(TbProbeTimeoutMs.Text, 100, 60000, "探测超时", out var probeTimeout, out var e6)) { Fail(e6); return; }
        // 新鲜度门控：留空=0=不启用（既有行为）；填值须为正整数（秒）
        var maxReplicaLagSec = 0;
        if (TbMaxReplicaLagSec.Text.Trim().Length > 0
            && (!int.TryParse(TbMaxReplicaLagSec.Text.Trim(), out maxReplicaLagSec) || maxReplicaLagSec is < 1 or > 86400))
        { Fail("接管数据新鲜度门控：需为 1~86400 的整数秒（留空=不启用）"); return; }
        var witness = TbWitnessAddress.Text.Trim();
        if (witness.Length > 0 && !NetProbe.IsIPv4(witness)) { Fail($"主见证地址格式无效：{witness}（应为 IPv4）"); return; }
        var extras = TbWitnessAddresses.Text
            .Split(new[] { ';', '，', ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        foreach (var ip in extras)
            if (!NetProbe.IsIPv4(ip)) { Fail($"附加见证地址格式无效：{ip}（应为 IPv4，分号分隔）"); return; }
        if (witness.Length > 0) extras = extras.Where(x => !x.Equals(witness, StringComparison.OrdinalIgnoreCase)).ToList();

        // ---- 附加传输地址 ----
        var transferAddrs = TbTransferAddresses.Text
            .Split(new[] { ';', '，', ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        foreach (var ip in transferAddrs)
            if (!NetProbe.IsIPv4(ip)) { Fail($"附加传输地址格式无效：{ip}（应为 IPv4，分号分隔）"); return; }

        // ---- VIP 冗余 ----
        if (!ParseInt(TbNicErrorDelayMs.Text, 0, 600000, "网卡故障切换延迟", out var nicDelay, out var e7)) { Fail(e7); return; }
        if (!ParseInt(TbGarpCount.Text, 1, 20, "免费 ARP 广播次数", out var garp, out var e8)) { Fail(e8); return; }

        // ---- 回切 ----
        var policy = (CbFailbackPolicy.SelectedItem as ComboBoxItem)?.Tag as string == "Auto" ? "Auto" : "Manual";
        if (!ParseInt(TbPeerStableSec.Text, 1, 86400, "对端稳定时长", out var peerStable, out var e9)) { Fail(e9); return; }
        if (!ParseInt(TbResyncGateSec.Text, 1, 86400, "追平持续时长", out var resyncGate, out var e10)) { Fail(e10); return; }
        if (!ParseInt(TbDeviationFiles.Text, 0, 1000000, "偏差文件阈值", out var deviation, out var e11)) { Fail(e11); return; }

        // ---- 应用监控 ----
        if (!ParseInt(TbAppIntervalSec.Text, 10, 3600, "巡检周期", out var appInterval, out var e12)) { Fail(e12); return; }
        if (!ParseInt(TbRestartLimit.Text, 1, 99, "最大拉起次数", out var restartLimit, out var e13)) { Fail(e13); return; }
        if (!ParseInt(TbWindowSec.Text, 60, 86400, "滑窗时长", out var windowSec, out var e14)) { Fail(e14); return; }

        // ---- 应用（本地落盘 + 服务热加载）----
        var cfg = _cfg;
        cfg.Name = TbClusterName.Text.Trim().Length > 0 ? TbClusterName.Text.Trim() : cfg.Name;
        cfg.Heartbeat.IntervalMs = intervalSec * 1000;
        cfg.Heartbeat.DeadThreshold = deadThreshold;
        cfg.Heartbeat.Port = hbPort;
        cfg.Heartbeat.PeerPort = peerHbPort;
        cfg.TransferPort = transferPort;
        cfg.PeerTransferPort = peerTransferPort;
        cfg.TransferAddresses = transferAddrs;

        cfg.Heartbeat.WitnessAddress = witness.Length == 0 ? null : witness;
        cfg.Heartbeat.WitnessAddresses = extras;
        cfg.Heartbeat.WitnessConfirmCount = confirmCount;
        cfg.Heartbeat.ProbeTimeoutMs = probeTimeout;
        cfg.Heartbeat.FailOnHeartbeatOnly = ChkFailOnHeartbeatOnly.IsChecked == true;
        cfg.Heartbeat.StopAppsWhenIsolated = ChkStopAppsWhenIsolated.IsChecked == true;
        cfg.Heartbeat.MaxReplicaLagSec = maxReplicaLagSec;
        cfg.Heartbeat.WitnessProbeMode = (CbWitnessProbeMode.SelectedItem as ComboBoxItem)?.Tag as string == "Tcp" ? "Tcp" : "Icmp";
        cfg.Heartbeat.WitnessTcpPort = witnessTcpPort;

        cfg.Vip.FailoverAdapterName = TbFailoverAdapter.Text.Trim().Length > 0 ? TbFailoverAdapter.Text.Trim() : null;
        cfg.Vip.NicErrorDelayMs = nicDelay;
        cfg.Vip.GratuitousArpCount = garp;

        cfg.Failback.Policy = policy;
        cfg.Failback.PeerStableSec = peerStable;
        cfg.Failback.ResyncGateSec = resyncGate;
        cfg.Failback.VerifyBeforeSwitch = ChkVerifyBeforeSwitch.IsChecked == true;
        cfg.Failback.DeviationFiles = deviation;
        // 旧布尔位同步（兼容读取侧 PreventAutoFallback 优先级，保持两口径一致，见 VipConfig 注释）
        cfg.Vip.PreventAutoFallback = policy != "Auto";

        cfg.AppMonitor.Enabled = ChkAppMonitorEnabled.IsChecked == true;
        cfg.AppMonitor.IntervalSec = appInterval;
        cfg.AppMonitor.RestartLimit = restartLimit;
        cfg.AppMonitor.WindowSec = windowSec;

        _saving = true;
        try
        {
            ConfigStore.Save(cfg);
        }
        catch (Exception ex)
        {
            Fail($"写入配置失败：{ex.Message}");
            return;
        }

        HintText.Text = "已写入本机配置，正在通知服务热加载…";
        var (pushOk, pushErr) = await Task.Run(() => GuiPipe.SaveConfig(cfg));
        GuiLocalLog.Info($"服务器属性已保存：心跳 {intervalSec}s×{deadThreshold}（端口 {hbPort}），传输 {transferPort}，"
            + $"见证={witness}{(extras.Count > 0 ? "+" + string.Join("+", extras) : "")}，"
            + $"链路={1 + cfg.Heartbeat.ExtraLinks.Count} 条，受控服务={cfg.GuardedServices.Count} 个，"
            + $"应用监控={(cfg.AppMonitor.Enabled ? "开" : "关")}，回切={policy}");
        if (pushOk)
        {
            MessageBoxEx.Show(this, "服务器属性已保存并生效。", "信息", MsgBoxKind.Info);
            DialogResult = true;
            Close();
        }
        else
        {
            // 本地已落盘但服务未确认：保留对话框让用户看到原因，可关闭后重启服务
            HintText.Text = $"已写入本机配置；服务热加载未确认（{pushErr}）——端口类参数请重启 HotHA 服务后生效";
            _saving = false;
        }
    }

    private void Fail(string message) => HintText.Text = message;

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
