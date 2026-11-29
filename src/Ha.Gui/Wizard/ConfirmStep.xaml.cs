using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ⑦ 步（创建支）：确认并启动。集群名可编辑；点「开始保护」后依次执行
/// 保存配置 → 应用到后台服务 → 启动集群引擎 → 确认运行状态，结论以服务返回的状态为准。
/// 结果三种：A 全部成功（待配对时出示配对码）/ B 服务没有运行 / C 某一步失败。
/// </summary>
public partial class ConfirmStep : ApplyPageBase
{
    private ClusterConfig? _saved;
    private bool _suppress = true;

    public ConfirmStep()
    {
        InitializeComponent();
    }

    protected override string StartButtonText => "开始保护";
    protected override string ActionName => State.IsEditMode ? "更新集群配置" : "配置集群";
    public override WizardStep Step => WizardStep.Confirm;
    protected override ResultBanner BannerBox => Banner;
    protected override TextBlock DetailBox => DetailText;
    protected override Expander DetailFoldBox => DetailFold;

    /// <summary>结果条文字（测试读取）。</summary>
    internal string ResultText => Banner.Text;

    /// <summary>保存下来（或发给服务）的那份配置（测试读取）。</summary>
    internal ClusterConfig? SavedConfig => _saved;

    public override Task EnterAsync()
    {
        // 失败后跳去别的步骤改字段再回来：回到未执行状态，重新显示摘要
        SetPhase(WizardPagePhase.Editing);
        Header.Description = "核对下面的配置，然后点「开始保护」。";
        SummaryPanel.Visibility = Visibility.Visible;
        ExecutionPanel.Visibility = Visibility.Collapsed;
        _suppress = true;
        TbClusterName.Text = State.ClusterName;
        _suppress = false;
        NameError.Error = "";
        FillSummary();
        return Task.CompletedTask;
    }

    private void FillSummary()
    {
        RoleValue.Text = WizardRules.RoleText(State.PreferPrimary);
        HeartbeatValue.Text = State.HeartbeatIp + " · UDP " + State.HeartbeatPort.Trim();
        WitnessValue.Text = string.IsNullOrWhiteSpace(State.Witness) ? "未配置" : State.Witness.Trim();
        VipValue.Text = State.Vip.Trim() + "/" + State.VipPrefix.Trim() + (State.VipAdapter is { } adapter ? " · " + adapter : "");
        JobsValue.Text = State.Jobs.Count == 0 ? "没有（以后可以在「同步任务」页添加）" : State.Jobs.Count + " 个";
        JobsDetailText.Text = string.Join("\n", State.Jobs.Select(j =>
            "· " + ClusterStatusMapper.JobName(j) + "（" + ClusterStatusMapper.KindText(j.Kind) + "）→ " + WizardRules.JobTarget(j)));
        JobsDetail.Visibility = State.Jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ServicesValue.Text = State.GuardedServices.Count == 0
            ? "没有"
            : string.Join("、", State.GuardedServices.Select(g => g.DisplayText));
        FailbackValue.Text = WizardRules.FailbackText(State.AutoFailback);

        // 编辑模式：列出这次会改掉的部分，没改就说明没有需要更新的项目
        if (State.Existing is not { } existing)
        {
            ChangedAreas.Visibility = Visibility.Collapsed;
            return;
        }
        var changed = WizardRules.ChangedAreas(existing, WizardRules.BuildConfig(State, null, Environment.MachineName));
        ChangedAreas.Text = changed.Count == 0
            ? "与当前配置相同，没有需要更新的项目。"
            : "与当前配置相比，将更新：" + string.Join("、", changed);
        ChangedAreas.Visibility = Visibility.Visible;
    }

    private void TbClusterName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.ClusterName = TbClusterName.Text;
        MarkDirty();
        Debounce("name", () => ValidateName());
    }

    private void TbClusterName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        CancelDebounced();
        ValidateName();
    }

    private bool ValidateName()
    {
        NameError.Error = WizardRules.ClusterNameError(TbClusterName.Text) ?? "";
        return NameError.Error.Length == 0;
    }

    public override bool ShowServerErrors(IReadOnlyList<FieldErrorDto> errors)
    {
        var mine = errors.Where(e => e.Field.Equals("Name", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return false;
        NameError.Error = string.Join("；", mine.Select(e => e.Message));
        return true;
    }

    protected override async Task RunAsync()
    {
        if (Phase == WizardPagePhase.Editing)
        {
            // 执行前复核前面各步：哪一步不过就带着错误回到那一步
            var heartbeat = Host.Page<HeartbeatStep>();
            if (!heartbeat.IsValid())
            {
                Host.GoTo(WizardStep.Heartbeat);
                heartbeat.ValidateAll();
                return;
            }
            var vip = Host.Page<VipStep>();
            if (!await vip.EnsureCheckedAsync())
            {
                Host.GoTo(WizardStep.Vip);
                vip.ValidateAll();
                return;
            }
            CancelDebounced();
            if (!ValidateName())
            {
                FocusFirst(TbClusterName);
                return;
            }
        }

        // 从这里开始执行：窗口进入不可关闭、不可重复触发的状态
        Header.Description = "";
        SummaryPanel.Visibility = Visibility.Collapsed;
        ExecutionPanel.Visibility = Visibility.Visible;
        ProgressColumn.Width = double.NaN; // 结论占满整行；只有出示配对码时才让出右栏
        Banner.Clear();
        ResultActions.Visibility = Visibility.Collapsed;
        PairPanel.Visibility = Visibility.Collapsed;
        DetailFold.Visibility = Visibility.Collapsed;
        Progress.SetSteps("保存配置", "应用到后台服务", "启动集群引擎", "确认运行状态");
        SetPhase(WizardPagePhase.Executing);

        // 1. 保存配置：以磁盘上的最新配置为基底，带上它的修订号，经服务端保存
        Progress.SetState(0, StepState.Running);
        var latest = await Task.Run(() => ConfigStore.TryLoad());
        var cfg = WizardRules.BuildConfig(State, latest, Environment.MachineName);
        ConfigValidator.Normalize(cfg);
        var localErrors = WizardRules.LocalErrors(cfg, State.HeartbeatIp);
        if (localErrors.Count > 0)
        {
            Progress.SetState(0, StepState.Failed, "保存失败：配置没有通过校验");
            Fail("应用配置失败：配置没有通过校验。", "请回到对应的步骤修改后重试。", string.Join("\n", localErrors));
            return;
        }
        var save = await SaveAsync(cfg, latest?.ConfigRevision ?? 0);
        switch (save.Outcome)
        {
            case SaveOutcome.Rejected:
            {
                // 被拒绝时没有落盘：先退出执行态，字段级原因才能把向导带回出错的步骤并显示在输入框下方；
                // 定位不到的留在结果区的「详细信息」里；没有字段清单时服务端原话是唯一线索，同样透出（R3G-02）
                Progress.SetState(0, StepState.Failed, save.Text);
                SetPhase(WizardPagePhase.Editing);
                var unresolved = Host.ShowServerErrors(save.Errors);
                var reason = save.Reason?.Trim();
                var lines = unresolved.Select(e => e.Message).ToList();
                if (lines.Count == 0 && reason is { Length: > 0 }) lines.Add(reason);
                Fail("应用配置失败：配置没有保存。",
                    save.Errors.Count > 0 ? "请按输入框下方的提示修改后重试。" : "服务没有接受这次修改，原因见下方详细信息。",
                    lines.Count == 0 ? null : string.Join("\n", lines));
                return;
            }
            case SaveOutcome.Failed when save.Unconfirmed:
                Progress.SetState(0, StepState.Failed, save.Text);
                Fail("配置有没有保存还不能确认。", "服务回应超时，保存可能仍在后台进行。请稍后在主窗口查看状态，不要重复操作。", null);
                return;
            case SaveOutcome.Failed:
                Progress.SetState(0, StepState.Failed, save.Text);
                Fail("应用配置失败：配置没有保存。", "请确认程序以管理员身份运行后重试。", null);
                return;
        }
        Progress.SetState(0, StepState.Done, save.Text);
        _saved = cfg;

        if (save.Outcome == SaveOutcome.SavedLocally)
        {
            Progress.SetState(1, StepState.Skipped, "服务没有运行，配置已保存，服务启动后自动生效");
            Progress.SetState(2, StepState.Skipped, "等待服务启动");
            Progress.SetState(3, StepState.Skipped, "等待服务启动");
            ShowServiceDown();
            return;
        }
        if (save.Outcome == SaveOutcome.NeedsRestart)
        {
            Progress.SetState(1, StepState.Skipped, "要重启 HotHA 服务后才生效");
            Progress.SetState(2, StepState.Skipped, "等待重启服务");
            Progress.SetState(3, StepState.Skipped, "等待重启服务");
            FinishWithWarning("配置已保存，但要重启 HotHA 服务才完全生效。", "重启服务后新的设置才会被使用。", "已保存，等待重启 HotHA 服务");
            return;
        }

        // 2. 应用到后台服务：保存时服务已经加载了新配置并重新加载了集群引擎
        Progress.SetState(1, StepState.Running);
        Progress.SetState(1, StepState.Done, "已应用");

        // 3. 启动集群引擎；4. 以服务返回的运行状态为准下结论
        await StartEngineAsync(Progress, 2);
        Progress.SetState(3, StepState.Running);
        var (snap, failure) = await WaitForEngineAsync(Host.Service, EngineWaitSeconds, Host.Lifetime);
        if (snap is { EngineRunning: true })
        {
            Progress.SetState(2, StepState.Done, "集群引擎已在运行");
            Progress.SetState(3, StepState.Done, RunningStateText(snap));
            await ShowRunningAsync(snap);
        }
        else if (snap is not null)
        {
            Progress.SetState(3, StepState.Failed, "集群引擎没有在运行");
            var reason = string.IsNullOrEmpty(snap.TransitionError) ? "" : snap.TransitionError + "。";
            Fail("应用配置失败：集群引擎没有启动。", reason + "请到「事件」页查看引擎没有启动的原因，处理后重试。", snap.TransitionError);
        }
        else if (failure is { Kind: PipeFailureKind.Timeout or PipeFailureKind.Rejected or PipeFailureKind.Protocol })
        {
            Progress.SetState(3, StepState.Skipped, "读不到运行状态");
            Fail("应用配置失败：读不到集群引擎的状态。", StatusFailureText(failure), null);
        }
        else
        {
            // 保存之后服务停了：配置在，保护没有开始
            Progress.SetState(3, StepState.Skipped, "HotHA 服务没有运行");
            ShowServiceDown();
        }
    }

    /// <summary>A：配置已生效、集群引擎在运行。还没有对端时出示配对码。</summary>
    private async Task ShowRunningAsync(ClusterStatusSnapshot snap)
    {
        var awaitingPeer = "pendingpair".Equals(snap.EngineState, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(_saved?.Peer.PeerAddress);
        var edit = State.IsEditMode;
        PairPanel.Service = Host.Service;
        PairPanel.TokenProvider = Host.TokenProvider;
        PairPanel.PrimaryAddress = State.HeartbeatIp;
        PairPanel.ConfigForExport = _saved;
        PairPanel.Clear();

        if (awaitingPeer)
        {
            // 进度与结论留在左栏，配对码面板放右栏：两栏并排才放得进一屏
            UpdateResultColumns();
            PairPanel.Visibility = Visibility.Visible;
            await PairPanel.RefreshAsync();
            Succeed("配置已生效，集群已启动，正在等待另一台服务器加入。",
                "按右边的步骤在另一台服务器上加入。",
                edit ? "配置已更新，等待对端加入" : "配置已生效，等待对端加入");
            return;
        }

        PairPanel.Visibility = Visibility.Collapsed;
        var role = ClusterStatusMapper.RoleText(snap.MyRole);
        Succeed(edit ? "配置已更新并生效。" : "配置已生效，集群已启动。",
            "当前角色：" + role + "。", edit ? "配置已更新并生效" : "配置已生效，当前角色：" + role);
    }

    /// <summary>
    /// 结果分两栏时的左栏宽度：默认窗口宽度下 264（结论的主句正好折成两行）；
    /// 窗口缩到最小时让出宽度给右栏，配对码面板才不用滚动。
    /// </summary>
    private void UpdateResultColumns() =>
        ProgressColumn.Width = ActualWidth < 590 ? 224 : 264;

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PairPanel is not null && PairPanel.Visibility == Visibility.Visible) UpdateResultColumns();
    }

    /// <summary>B：配置已保存，但 HotHA 服务没有运行，保护还没有开始。</summary>
    private void ShowServiceDown()
    {
        FinishWithWarning("配置已保存，但 HotHA 服务没有运行，保护还没有开始。",
            "请在「服务」中启动 HotHA，启动后配置自动生效。", "已保存到本机，HotHA 服务没有运行");
        ResultActions.Visibility = Visibility.Visible;
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_saved is null) return;
        PeerConfigExport.Export(Window.GetWindow(this), _saved, Host.TokenProvider);
    }
}
