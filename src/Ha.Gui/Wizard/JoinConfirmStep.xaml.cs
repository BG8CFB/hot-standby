using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ④ 步（加入支）：确认并加入。集群级配置来自主节点，本机只选心跳地址；
/// 依次执行 保存配置 → 应用到后台服务 → 启动集群引擎 → 等待主节点心跳，结论以服务返回的状态为准。
/// </summary>
public partial class JoinConfirmStep : ApplyPageBase
{
    private IReadOnlyList<WizardNic> _nics = Array.Empty<WizardNic>();
    private bool _suppress = true;

    protected override string StartButtonText => "加入集群";
    protected override string ActionName => "加入集群";
    public override WizardStep Step => WizardStep.JoinConfirm;
    protected override ResultBanner BannerBox => Banner;
    protected override TextBlock DetailBox => DetailText;
    protected override Expander DetailFoldBox => DetailFold;

    /// <summary>结果条文字（测试读取）。</summary>
    internal string ResultText => Banner.Text;

    /// <summary>保存下来（或发给服务）的那份配置（测试读取）。</summary>
    internal ClusterConfig? SavedConfig { get; private set; }

    public JoinConfirmStep()
    {
        InitializeComponent();
    }

    /// <summary>等待主节点心跳的秒数（测试里调短）。</summary>
    internal int PeerWaitSeconds { get; set; } = 15;

    public override async Task EnterAsync()
    {
        // 失败后跳回上一步再回来：回到未执行状态，重新显示摘要
        SetPhase(WizardPagePhase.Editing);
        if (State.JoinGrant is not { } grant)
        {
            // 没有拿到主节点的配置：回到上一步
            Host.GoTo(WizardStep.JoinConnect);
            return;
        }
        Header.Description = "以下配置来自主节点，本机作为备节点加入。";
        SummaryPanel.Visibility = Visibility.Visible;
        ExecutionPanel.Visibility = Visibility.Collapsed;
        FillSummary(grant);

        HeartbeatStatus.Text = "正在读取本机网卡…";
        var nics = await Task.Run(Host.Probes.CaptureNics);
        _nics = nics;
        _suppress = true;
        try
        {
            CbHeartbeat.Items.Clear();
            foreach (var nic in _nics) CbHeartbeat.Items.Add(new ComboBoxItem { Content = nic.ItemText, Tag = nic });
            // 默认选与主节点心跳地址同网段的已连接网卡，有线优先；用户上次选过的保留
            var pick = _nics.FirstOrDefault(n => n.Ip == State.HeartbeatIp) ?? PickNic(grant);
            CbHeartbeat.SelectedIndex = pick is null ? -1 : _nics.ToList().IndexOf(pick);
        }
        finally
        {
            _suppress = false;
        }
        OnHeartbeatChanged(markDirty: false);
    }

    /// <summary>默认心跳网卡：与主节点心跳地址同网段的已连接网卡（清单已是有线在前），都没有就取第一块。</summary>
    private WizardNic? PickNic(ClusterConfig grant)
    {
        var primary = grant.Peer.PeerAddress;
        if (WizardRules.TryIPv4(primary, out var primaryIp))
        {
            var sameSubnet = _nics.FirstOrDefault(n => WizardRules.TryIPv4(n.Ip, out var ip) && WizardRules.SameSubnet(ip, primaryIp, n.Prefix));
            if (sameSubnet is not null) return sameSubnet;
        }
        return _nics.FirstOrDefault();
    }

    private void FillSummary(ClusterConfig grant)
    {
        NameValue.Text = grant.Name;
        PrimaryValue.Text = (string.IsNullOrEmpty(grant.Peer.Name) || grant.Peer.Name == grant.Peer.PeerAddress ? "" : grant.Peer.Name + " · ")
            + grant.Peer.PeerAddress;
        VipValue.Text = grant.Vip.Ip + "/" + grant.Vip.PrefixLength;
        JobsValue.Text = grant.SyncJobs.Count == 0
            ? "没有"
            : grant.SyncJobs.Count + " 个：" + Environment.NewLine + string.Join(Environment.NewLine,
                grant.SyncJobs.Select(j => "· " + ClusterStatusMapper.JobName(j) + "（" + ClusterStatusMapper.KindText(j.Kind) + "）→ " + WizardRules.JobTarget(j)));
        ServicesValue.Text = grant.GuardedServices.Count == 0 ? "没有" : string.Join("、", grant.GuardedServices);
        // 与引擎同一有效口径：主节点下发的 grant 里 Policy 与旧布尔位原样同传（R3G-01）
        FailbackValue.Text = WizardRules.FailbackText(grant.Failback.IsAutoEffective(grant.Vip));
    }

    private WizardNic? SelectedNic =>
        CbHeartbeat.SelectedIndex >= 0 && CbHeartbeat.SelectedIndex < _nics.Count ? _nics[CbHeartbeat.SelectedIndex] : null;

    private void CbHeartbeat_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        OnHeartbeatChanged(markDirty: true);
    }

    private void OnHeartbeatChanged(bool markDirty)
    {
        var nic = SelectedNic;
        if (nic is not null) State.HeartbeatIp = nic.Ip;
        HeartbeatStatus.Text = nic is null
            ? (_nics.Count == 0 ? "没有检测到已连接的网卡。请插好网线后重新进入这一步。" : "请选择一块网卡")
            : nic.StatusText + (nic.Virtual ? "（虚拟网卡）" : "");
        HeartbeatError.Error = "";
        if (markDirty) MarkDirty();
    }

    public override bool ValidateAll()
    {
        if (SelectedNic is not null)
        {
            HeartbeatError.Error = "";
            return true;
        }
        HeartbeatError.Error = "请选择心跳地址";
        FocusFirst(CbHeartbeat);
        return false;
    }

    protected override async Task RunAsync()
    {
        if (State.JoinGrant is not { } grant)
        {
            Host.GoTo(WizardStep.JoinConnect);
            return;
        }
        if (Phase == WizardPagePhase.Editing && !ValidateAll()) return;

        Header.Description = "";
        SummaryPanel.Visibility = Visibility.Collapsed;
        ExecutionPanel.Visibility = Visibility.Visible;
        Banner.Clear();
        DetailFold.Visibility = Visibility.Collapsed;
        Progress.SetSteps("保存配置", "应用到后台服务", "启动集群引擎", "等待主节点心跳");
        SetPhase(WizardPagePhase.Executing);

        // 1. 保存配置：主节点下发的配置落到本机视角，先采纳集群密钥
        Progress.SetState(0, StepState.Running);
        var local = await Task.Run(() => ConfigStore.TryLoad());
        var cfg = WizardJoin.BuildJoinConfig(grant, local, SelectedNic!.Ip, _nics.Select(n => n.Adapter).Distinct().ToList(), Environment.MachineName);
        var (_, tokenWarning) = WizardJoin.AdoptToken(cfg, Host.AdoptToken);
        var localErrors = WizardRules.LocalErrors(cfg, SelectedNic!.Ip);
        if (localErrors.Count > 0)
        {
            Progress.SetState(0, StepState.Failed, "保存失败：主节点下发的配置没有通过校验");
            Fail("加入集群失败：主节点下发的配置没有通过校验。", "请在主节点核对配置后重新出示配对码。", string.Join("\n", localErrors));
            return;
        }
        var save = await SaveAsync(cfg, local?.ConfigRevision ?? 0);
        switch (save.Outcome)
        {
            case SaveOutcome.Rejected:
            {
                // 拒绝原因透出到结果区：本页没有可定位的字段（配置来自主节点），清单与服务端原话是全部线索（R3G-02）
                Progress.SetState(0, StepState.Failed, save.Text);
                var lines = save.Errors.Select(e => e.Message).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
                var reason = save.Reason?.Trim();
                if (lines.Count == 0 && reason is { Length: > 0 }) lines.Add(reason);
                Fail("加入集群失败：配置没有保存。", "主节点或本机服务没有接受这份配置，原因见下方详细信息；请在主节点处理后重新出示配对码。",
                    lines.Count == 0 ? null : string.Join("\n", lines));
                return;
            }
            case SaveOutcome.Failed when save.Unconfirmed:
                Progress.SetState(0, StepState.Failed, save.Text);
                Fail("配置有没有保存还不能确认。", "服务回应超时，保存可能仍在后台进行。请稍后在主窗口查看状态，不要重复操作。", null);
                return;
            case SaveOutcome.Failed:
                Progress.SetState(0, StepState.Failed, save.Text);
                Fail("加入集群失败：配置没有保存。", "请确认程序以管理员身份运行后重试。", null);
                return;
        }
        Progress.SetState(0, StepState.Done, save.Text);
        SavedConfig = cfg;
        var tokenNote = tokenWarning is null ? null : "提示：" + tokenWarning;

        if (save.Outcome == SaveOutcome.SavedLocally)
        {
            Progress.SetState(1, StepState.Skipped, "服务没有运行，配置已保存，服务启动后自动生效");
            Progress.SetState(2, StepState.Skipped, "等待服务启动");
            Progress.SetState(3, StepState.Skipped, "等待服务启动");
            FinishWithWarning("配置已保存到本机，但 HotHA 服务没有运行。",
                "请在「服务」中启动 HotHA，启动后集群自动启动并连接主节点。", "已保存到本机，HotHA 服务没有运行");
            return;
        }
        if (save.Outcome == SaveOutcome.NeedsRestart)
        {
            Progress.SetState(1, StepState.Skipped, "要重启 HotHA 服务后才生效");
            Progress.SetState(2, StepState.Skipped, "等待重启服务");
            Progress.SetState(3, StepState.Skipped, "等待重启服务");
            FinishWithWarning("配置已保存，但要重启 HotHA 服务才完全生效。", "重启服务后本机才会连接主节点。", "已保存，等待重启 HotHA 服务");
            return;
        }

        // 2. 应用到后台服务；3. 启动集群引擎
        Progress.SetState(1, StepState.Running);
        Progress.SetState(1, StepState.Done, "已应用");
        await StartEngineAsync(Progress, 2);

        // 4. 等待主节点心跳：先确认本机的集群引擎真的在运行
        Progress.SetState(3, StepState.Running);
        var (snap, failure) = await WaitForEngineAsync(Host.Service, EngineWaitSeconds, Host.Lifetime);
        if (snap is null)
        {
            Progress.SetState(3, StepState.Skipped, "读不到运行状态");
            if (failure is { Kind: PipeFailureKind.Timeout or PipeFailureKind.Rejected or PipeFailureKind.Protocol })
                Fail("加入集群失败：读不到集群引擎的状态。", StatusFailureText(failure!), null);
            else
                FinishWithWarning("配置已保存，但 HotHA 服务现在没有运行。", "请在「服务」中启动 HotHA，启动后集群自动启动并连接主节点。", "服务中途停止运行");
            return;
        }
        if (!snap.EngineRunning)
        {
            Progress.SetState(3, StepState.Skipped, "集群引擎没有在运行");
            var reason = string.IsNullOrEmpty(snap.TransitionError) ? "" : snap.TransitionError + "。";
            Fail("加入集群失败：集群引擎没有启动。", reason + "请到「事件」页查看引擎没有启动的原因，处理后重试。", snap.TransitionError);
            return;
        }
        Progress.SetState(2, StepState.Done, "集群引擎已在运行");

        var waitSeconds = PeerWaitSeconds;
        var heartbeatPort = cfg.Heartbeat.Port;
        // 步骤名已经是「等待主节点心跳」，状态文字只报剩余秒数
        var (alive, _) = await WizardJoin.WaitForPeerAsync(Host.Service, waitSeconds,
            left => Progress.SetState(3, StepState.Running, $"还剩 {(int)Math.Ceiling(left.TotalSeconds)} 秒"), Host.Lifetime);
        if (alive == true)
        {
            Progress.SetState(3, StepState.Done, "心跳互通");
            Succeed("已加入集群，与主节点心跳互通。",
                "首次全量同步视数据量需要一段时间，可以在「同步任务」页查看进度。" + (tokenNote is null ? "" : Environment.NewLine + tokenNote),
                "已加入集群，与主节点心跳互通");
        }
        else if (alive == false)
        {
            Progress.SetState(3, StepState.Skipped, waitSeconds + " 秒内没有收到主节点心跳");
            FinishWithWarning($"配置已保存、集群已启动，但 {waitSeconds} 秒内没有收到主节点心跳。",
                $"请检查：主节点的集群引擎是否在运行；两边的防火墙是否放行 UDP {heartbeatPort}。",
                "已加入集群，主节点心跳未确认");
        }
        else
        {
            Progress.SetState(3, StepState.Skipped, "HotHA 服务没有运行");
            FinishWithWarning("配置已保存，但 HotHA 服务现在没有运行。", "请在「服务」中启动 HotHA，启动后集群自动启动并连接主节点。", "服务中途停止运行");
        }
    }
}
