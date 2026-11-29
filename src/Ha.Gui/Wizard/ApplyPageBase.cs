using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 执行结果条：20px 状态图标 + 14px 主句 + 可选的 12px 补充说明，底色随分级（成功 / 注意 / 错误）。
/// 颜色永远与图标、文字一起出现。
/// </summary>
public sealed class ResultBanner : Border
{
    private readonly StatusIcon _icon = new() { Diameter = 20, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _title = new()
    {
        FontSize = Tokens.FontEmphasis,
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock _detail = new()
    {
        FontSize = Tokens.FontCaption,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
        Visibility = Visibility.Collapsed,
    };

    public ResultBanner()
    {
        var text = new StackPanel();
        text.Children.Add(_title);
        text.Children.Add(_detail);
        // DockPanel 让文字占满图标右侧的宽度：窄栏里主句与补充说明都会折行
        var panel = new DockPanel();
        DockPanel.SetDock(_icon, Dock.Left);
        _icon.Margin = new Thickness(0, 2, 10, 0);
        panel.Children.Add(_icon);
        panel.Children.Add(text);
        Child = panel;
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12, 10, 12, 10);
        SnapsToDevicePixels = true;
        Visibility = Visibility.Collapsed;
    }

    public string Text => _title.Text;

    /// <summary>补充说明（原因、办法）；null 或空串时不显示。</summary>
    public string Detail => _detail.Text;

    public void Show(StatusTone tone, StatusGlyph glyph, string title, string? detail = null)
    {
        _icon.Tone = tone;
        _icon.Glyph = glyph;
        Background = tone switch
        {
            StatusTone.Success => StaticBrushes.SuccessLight,
            StatusTone.Warning => StaticBrushes.WarnLight,
            StatusTone.Danger => StaticBrushes.DangerLight,
            _ => StaticBrushes.PrimaryLight,
        };
        var ink = tone switch
        {
            StatusTone.Success => StaticBrushes.SuccessText,
            StatusTone.Warning => StaticBrushes.OnWarning,
            StatusTone.Danger => StaticBrushes.DangerText,
            _ => StaticBrushes.Text,
        };
        _title.Foreground = ink;
        _detail.Foreground = tone == StatusTone.Warning ? StaticBrushes.WarningText : ink;
        _title.Text = title;
        _detail.Text = detail ?? "";
        _detail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
        Visibility = Visibility.Visible;
    }

    public void Success(string title, string? detail = null) => Show(StatusTone.Success, StatusGlyph.Check, title, detail);
    public void Warning(string title, string? detail = null) => Show(StatusTone.Warning, StatusGlyph.Alert, title, detail);
    public void Error(string title, string? detail = null) => Show(StatusTone.Danger, StatusGlyph.Close, title, detail);

    public void Clear()
    {
        _title.Text = "";
        _detail.Text = "";
        Visibility = Visibility.Collapsed;
    }
}

/// <summary>
/// 最后一步（确认并启动 / 确认并加入）的公共部分：主按钮随阶段变化、执行期间不可重复触发、
/// 保存走统一的配置保存流程（带修订号、分级结论、超时回读、离线落盘），结论以服务返回的状态为准。
/// </summary>
public abstract class ApplyPageBase : WizardPage
{
    protected enum SaveOutcome { Saved, SavedLocally, NeedsRestart, Rejected, Failed }

    /// <summary>服务日志所在目录：失败时在「详细信息」里给出。</summary>
    protected static string LogDirectory => Path.Combine(AppPaths.ConfigDir, "logs");

    protected abstract string StartButtonText { get; }

    /// <summary>操作记录里的动作名。</summary>
    protected abstract string ActionName { get; }

    protected abstract Task RunAsync();

    /// <summary>等待集群引擎起来的秒数（测试里调短）。</summary>
    internal int EngineWaitSeconds { get; set; } = 12;

    public override string? PrimaryText => Phase switch
    {
        WizardPagePhase.Editing => StartButtonText,
        WizardPagePhase.Executing => "正在应用…",
        WizardPagePhase.Done => "完成",
        WizardPagePhase.Failed => "重试",
        _ => null,
    };

    /// <summary>主按钮只做两件事：开始执行，或在完成后关闭窗口。执行中与完成后再次触发都不会重复执行（GUI-02）。</summary>
    public override async Task<bool> AdvanceAsync()
    {
        if (Phase == WizardPagePhase.Executing) return false;
        try
        {
            await RunAsync();
        }
        catch (OperationCanceledException) when (Host.Lifetime.IsCancellationRequested)
        {
            // 窗口关闭：没有界面要更新
        }
        catch (Exception ex)
        {
            // 任何没有预料到的错误都要让页面离开执行态，否则窗口关不掉
            if (Phase == WizardPagePhase.Executing)
                Fail(ActionName + "没有完成。", "请到「事件」页查看原因，处理后重试。", ex.Message);
        }
        return false;
    }

    /// <summary>本页的结果条、详细说明折叠区及其文字（由各页的 XAML 提供）。</summary>
    protected abstract ResultBanner BannerBox { get; }
    protected abstract TextBlock DetailBox { get; }
    protected abstract Expander DetailFoldBox { get; }

    protected void Fail(string instruction, string howTo, string? detail = null)
    {
        BannerBox.Error(instruction, howTo);
        DetailBox.Text = string.IsNullOrEmpty(detail) ? "日志目录：" + LogDirectory : detail + "\n\n日志目录：" + LogDirectory;
        DetailFoldBox.Visibility = Visibility.Visible;
        OperationLog.Record(ActionName, false, instruction + " " + howTo);
        SetPhase(WizardPagePhase.Failed);
    }

    protected void Succeed(string instruction, string? detail, string record)
    {
        BannerBox.Success(instruction, detail);
        DetailFoldBox.Visibility = Visibility.Collapsed;
        OperationLog.Record(ActionName, true, record);
        SetPhase(WizardPagePhase.Done);
    }

    /// <summary>有后果但不算失败的结局（服务没有运行、要重启服务、心跳未确认）：橙色提示，主按钮变「完成」。</summary>
    protected void FinishWithWarning(string instruction, string detail, string record)
    {
        BannerBox.Warning(instruction, detail);
        DetailFoldBox.Visibility = Visibility.Collapsed;
        OperationLog.Record(ActionName, true, record);
        SetPhase(WizardPagePhase.Done);
    }

    /// <summary>保存这一步的结论：种类、给进度列表用的状态文字、被拒绝时的字段级原因与服务端原话，以及是否「超时未确认」。</summary>
    protected sealed record SaveStep(SaveOutcome Outcome, string Text, IReadOnlyList<FieldErrorDto> Errors, bool Unconfirmed, string? Reason = null);

    /// <summary>
    /// 保存配置：走统一的保存流程。结论压成四种：已保存 / 只存到本机 / 要重启服务 / 没有保存，
    /// 每种带一句给进度列表用的状态文字。被拒绝时的字段级原因随结果带回。
    /// </summary>
    protected async Task<SaveStep> SaveAsync(ClusterConfig cfg, long? baseRevision)
    {
        var result = await ConfigSaveFlow.RunAsync(Host.Service, Host.Operations, cfg, baseRevision, "保存集群配置",
            Host.Lifetime, toast: null, askRestart: AskRestartAsync, quiet: true);   // 结论由向导的结果区呈现，不再弹框
        var errors = result.Errors ?? new List<FieldErrorDto>();
        switch (result.Outcome)
        {
            case ConfigSaveOutcome.SavedInPlace:
                return new SaveStep(SaveOutcome.Saved, "已保存", errors, false);
            case ConfigSaveOutcome.SavedEngineReloaded:
                return new SaveStep(SaveOutcome.Saved, "已保存，集群已重新加载", errors, false);
            case ConfigSaveOutcome.Restarted:
                return new SaveStep(SaveOutcome.Saved, "已保存，HotHA 服务已重启", errors, false);
            case ConfigSaveOutcome.TimeoutConfirmed:
                return new SaveStep(SaveOutcome.Saved, "等待应答超时，回读确认已保存", errors, false);
            case ConfigSaveOutcome.NeedsRestart:
                return new SaveStep(SaveOutcome.NeedsRestart, "已保存。重启 HotHA 服务后才完全生效", errors, false);
            case ConfigSaveOutcome.SavedLocally:
                return new SaveStep(SaveOutcome.SavedLocally, "已保存到本机；HotHA 服务没有运行，启动后自动生效", errors, false);
            case ConfigSaveOutcome.Rejected:
                // 无字段清单时用服务端原话拼进度文字，避免只剩一个「保存失败：」前缀（R3G-02）
                return new SaveStep(SaveOutcome.Rejected,
                    "保存失败：" + (errors.Count > 0 ? string.Join("；", errors.Select(e => e.Message))
                        : !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason : "服务没有接受这份配置"),
                    errors, false, result.Reason);
            case ConfigSaveOutcome.TimeoutUnconfirmed:
                return new SaveStep(SaveOutcome.Failed, "等待服务回应超时，尚未确认是否已保存", errors, true);
            default:
                return new SaveStep(SaveOutcome.Failed, "保存失败：" + result.Summary, errors, false);
        }
    }

    /// <summary>保存了要重启才生效的修改时询问是否现在重启；询问框属于向导窗口。</summary>
    private Task<bool> AskRestartAsync(string summary) => Task.FromResult(MessageBoxEx.Show(Window.GetWindow(this),
        new MsgBoxOptions("需要重启服务", summary)
        {
            Supplement = "现在重启，还是稍后自己重启 HotHA 服务？重启期间约 1 分钟没有保护。",
            Tone = MsgBoxTone.Warning,
            Buttons = new[]
            {
                new MsgBoxButton("稍后", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                new MsgBoxButton("立即重启", true, MsgBoxButtonStyle.Primary),
            },
        }));

    /// <summary>
    /// 启动集群引擎。启动指令的应答不能说明引擎真的起来了（服务端启动失败时也可能应答成功、
    /// 启动重试要几十秒会让指令超时），所以这里只记录指令的结果，真实结论由随后的状态确认给出。
    /// </summary>
    protected async Task StartEngineAsync(StepList progress, int index)
    {
        progress.SetState(index, StepState.Running);
        var start = await Host.Operations.RunExclusiveAsync("engine", null, ct => Host.Service.RunAsync(Ops.EngineStart, null, ct), Host.Lifetime);
        if (start.Ok)
        {
            progress.SetState(index, StepState.Done, "启动指令已下发");
            return;
        }
        var failure = start.Failure!;
        switch (failure.Kind)
        {
            case PipeFailureKind.Timeout:
                progress.SetState(index, StepState.Skipped, "等待应答超时，引擎可能仍在启动");
                break;
            case PipeFailureKind.Unreachable:
            case PipeFailureKind.AccessDenied:
                progress.SetState(index, StepState.Skipped, "HotHA 服务没有运行");
                break;
            default:
                progress.SetState(index, StepState.Failed, "启动失败：" + failure.Error);
                break;
        }
    }

    /// <summary>
    /// 确认运行状态：每秒读一次状态，引擎运行起来或等满 waitSeconds 为止；服务中途连不上时提前结束。
    /// 返回最后一次读到的快照（服务在线但引擎没起来时也有值）与最后一次失败。
    /// </summary>
    protected static async Task<(ClusterStatusSnapshot? Snapshot, PipeFailure? Failure)> WaitForEngineAsync(IControlService service,
        int waitSeconds, CancellationToken ct)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(waitSeconds);
        ClusterStatusSnapshot? last = null;
        PipeFailure? failure = null;
        while (true)
        {
            var status = await service.GetStatusAsync(ct);
            if (status.Ok)
            {
                last = status.Value;
                failure = null;
                if (last!.EngineRunning) return (last, null);
            }
            else
            {
                last = null;
                failure = status.Failure;
                if (failure!.Kind is PipeFailureKind.Unreachable or PipeFailureKind.AccessDenied) return (null, failure);
            }
            var left = deadline - DateTime.Now;
            if (left <= TimeSpan.Zero) return (last, failure);
            await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>进度列表最后一行的文字：「引擎运行中，当前角色：主节点」。</summary>
    /// <summary>进度列表最后一行的文字。两栏并排时左栏最窄只有 224 宽：状态文字要在一行以内放下。</summary>
    protected static string RunningStateText(ClusterStatusSnapshot snap)
    {
        var role = ClusterStatusMapper.RoleText(snap.MyRole);
        return (snap.EngineState ?? "").ToLowerInvariant() switch
        {
            "pendingpair" => "等待对端加入",
            "negotiating" => "正在确定主备角色",
            _ => "运行中，当前角色：" + role,
        };
    }

    /// <summary>等待期间读不到状态时的如实说明：超时不说成拒绝，连不上不说成失败。</summary>
    protected static string StatusFailureText(PipeFailure failure) => failure.Kind == PipeFailureKind.Timeout
        ? "等待服务回应超时，集群引擎可能仍在启动。请稍后在主窗口查看状态，不要重复操作。"
        : PipeMessage.Describe(failure, "读不到集群引擎的状态");
}
