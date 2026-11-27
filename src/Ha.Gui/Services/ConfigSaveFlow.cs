using System.IO;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;

namespace Ha.Gui.Services;

/// <summary>一次保存配置的结果：界面据此提示，调用方不必再解析应答。</summary>
public enum ConfigSaveOutcome
{
    /// <summary>只改了同步任务：任务运行时已原地重载，虚拟 IP 不受影响。</summary>
    SavedInPlace,
    /// <summary>改了集群级参数：集群引擎已重新加载。</summary>
    SavedEngineReloaded,
    /// <summary>要重启 HotHA 服务才完全生效，用户选了「稍后」。</summary>
    NeedsRestart,
    /// <summary>要重启服务才完全生效，用户选了「立即重启」且服务已重新运行。</summary>
    Restarted,
    /// <summary>服务端拒绝了这次修改（Errors 给出字段级原因）。</summary>
    Rejected,
    /// <summary>等待应答超时，但回读到的配置已经是修改后的内容。</summary>
    TimeoutConfirmed,
    /// <summary>等待应答超时，回读也没能确认（可能仍在后台进行）。</summary>
    TimeoutUnconfirmed,
    /// <summary>服务连不上：只写了本机配置文件，服务启动后生效。</summary>
    SavedLocally,
    /// <summary>服务连不上，本机配置文件也写不进去。</summary>
    Failed,
    /// <summary>窗口关闭等自身原因取消了等待。</summary>
    Canceled,
}

/// <summary>保存配置的结果与给人看的一句话结论。</summary>
public sealed record ConfigSaveResult(ConfigSaveOutcome Outcome, string Summary, IReadOnlyList<FieldErrorDto> Errors)
{
    /// <summary>配置现在是否处于「已保存」状态（含只写本机文件、超时后回读确认）。</summary>
    public bool Saved => Outcome is ConfigSaveOutcome.SavedInPlace or ConfigSaveOutcome.SavedEngineReloaded
        or ConfigSaveOutcome.NeedsRestart or ConfigSaveOutcome.Restarted or ConfigSaveOutcome.TimeoutConfirmed
        or ConfigSaveOutcome.SavedLocally;
};

/// <summary>
/// 保存配置的统一流程（主控裁决 GUI-DECISIONS 2.1）：主窗口的增删改任务与后两批的各个设置对话框都走这里。
/// 带 BaseRevision；按服务的结构化应答分级提示；被拒绝时给出字段级原因；超时回读核对后如实告知；
/// 服务连不上才落本机文件并明示未生效。每次保存都在操作记录里留一条。
/// 用法：var result = await ConfigSaveFlow.RunAsync(shell.Service, shell.Operations, cfg, cfg.ConfigRevision, "修改同步任务「X」", ct, toast: shell.ShowToast);
/// </summary>
public static class ConfigSaveFlow
{
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 执行保存。busy 时显示「正在保存配置…」提示条；结果告知用 MessageBoxEx（测试可拦截），
    /// 无需弹窗的结论经 toast 回调给出一句轻提示。askRestart 返回 true = 用户选择「立即重启」；
    /// 传 null 用默认的询问框。
    /// </summary>
    public static async Task<ConfigSaveResult> RunAsync(IControlService service, OperationRunner ops, ClusterConfig cfg,
        long? baseRevision, string actionName, CancellationToken ct,
        Action<string>? toast = null, Func<string, Task<bool>>? askRestart = null)
    {
        var result = await ops.RunExclusiveAsync("config.save", "正在保存配置…",
            token => service.SaveConfigAsync(cfg, baseRevision, token), ct);
        if (!result.Ok) return await HandleFailureAsync(service, cfg, baseRevision, actionName, result, ct, toast);

        var dto = result.Value;
        var outcome = dto is null ? ConfigSaveOutcome.SavedEngineReloaded
            : dto.ProvidersReloadedOnly ? ConfigSaveOutcome.SavedInPlace
            : dto.RestartRequired ? ConfigSaveOutcome.NeedsRestart
            : ConfigSaveOutcome.SavedEngineReloaded;
        var summary = outcome switch
        {
            ConfigSaveOutcome.SavedInPlace => "已保存并生效",
            ConfigSaveOutcome.NeedsRestart => "已保存。以下修改要重启 HotHA 服务才完全生效",
            _ => "已保存，集群已重新加载",
        };
        OperationLog.Record(actionName, true, summary);

        if (outcome != ConfigSaveOutcome.NeedsRestart)
        {
            toast?.Invoke(summary);
            return new ConfigSaveResult(outcome, summary, new List<FieldErrorDto>());
        }

        var restart = askRestart is not null
            ? await askRestart(summary)
            : MessageBoxEx.Show(null, new MsgBoxOptions("需要重启服务", "已保存。以下修改要重启 HotHA 服务才完全生效。")
            {
                Supplement = "现在重启，还是稍后自己重启 HotHA 服务？重启期间约 1 分钟没有保护。",
                Tone = MsgBoxTone.Warning,
                Buttons = new[]
                {
                    new MsgBoxButton("稍后", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                    new MsgBoxButton("立即重启", true, MsgBoxButtonStyle.Primary),
                },
            });
        if (!restart) return new ConfigSaveResult(ConfigSaveOutcome.NeedsRestart, summary, new List<FieldErrorDto>());

        var restartError = await ops.RunExclusiveAsync("service", "正在重启 HotHA 服务，大约需要 1 分钟，期间没有保护。请勿重复操作。",
            async token => PipeResult<string>.Success((await HotHaService.RestartAsync(RestartTimeout, token)) ?? ""), ct);
        var reason = restartError.Ok ? restartError.Value ?? "" : restartError.Failure!.Error;
        if (string.IsNullOrEmpty(reason))
        {
            OperationLog.Record("重启 HotHA 服务", true, "服务已重新运行");
            toast?.Invoke("HotHA 服务已重启");
            return new ConfigSaveResult(ConfigSaveOutcome.Restarted, "已保存，HotHA 服务已重启", new List<FieldErrorDto>());
        }
        OperationLog.Record("重启 HotHA 服务", false, reason);
        MessageBoxEx.Error(null, "重启服务", "HotHA 服务没有重新启动。", "请打开「服务」查看 HotHA 的状态，或手动启动它。", reason);
        return new ConfigSaveResult(ConfigSaveOutcome.NeedsRestart, summary + "；HotHA 服务没有重新启动", new List<FieldErrorDto>());
    }

    private static async Task<ConfigSaveResult> HandleFailureAsync(IControlService service, ClusterConfig cfg,
        long? baseRevision, string actionName, PipeResult<ConfigSaveResultDto?> result, CancellationToken ct, Action<string>? toast)
    {
        var failure = result.Failure!;
        switch (failure.Kind)
        {
            case PipeFailureKind.Rejected:
            {
                OperationLog.Record(actionName, false, failure.Error);
                var errors = result.Response?.ConfigSave?.Errors ?? new List<FieldErrorDto>();
                var supplement = errors.Count > 0 ? string.Join("\n", errors.Select(e => e.Message)) : "请按提示修改后重试。";
                MessageBoxEx.Error(null, actionName, "配置没有保存：服务没有接受这次修改。", supplement, failure.Detail ?? failure.Error);
                return new ConfigSaveResult(ConfigSaveOutcome.Rejected, "配置没有保存：服务没有接受这次修改。", errors);
            }
            case PipeFailureKind.Timeout:
            {
                // 超时不等于失败：回读配置核对，修订号或内容已更新就如实告知「已生效」
                var readBack = await service.GetConfigAsync(ct);
                var confirmed = readBack.Ok && readBack.Value is { } current
                    && (baseRevision is { } b && current.ConfigRevision > b || SameJobs(current, cfg));
                if (confirmed)
                {
                    OperationLog.Record(actionName, true, "等待应答超时，回读确认已保存");
                    MessageBoxEx.Show(null, MsgBoxOptions.Notice("保存配置", "配置已经保存。",
                        "服务回应较慢，但读到的配置已是修改后的内容。", null, MsgBoxTone.Warning));
                    return new ConfigSaveResult(ConfigSaveOutcome.TimeoutConfirmed, "等待应答超时，回读确认已保存", new List<FieldErrorDto>());
                }
                OperationLog.Record(actionName, false, "等待应答超时，尚未确认");
                MessageBoxEx.Show(null, MsgBoxOptions.Notice("保存配置", "等待服务回应超时，配置可能仍在保存中。",
                    "请稍后查看状态，不要重复保存；如果修改没有出现，再重试一次。", failure.Detail, MsgBoxTone.Warning));
                return new ConfigSaveResult(ConfigSaveOutcome.TimeoutUnconfirmed, "等待应答超时，尚未确认是否已保存", new List<FieldErrorDto>());
            }
            case PipeFailureKind.Canceled:
                return new ConfigSaveResult(ConfigSaveOutcome.Canceled, "已停止等待保存结果", new List<FieldErrorDto>());
            default:
            {
                // 服务连不上：只写本机配置文件，明示未生效、未同步到对端
                try
                {
                    ConfigStore.Save(cfg);
                    OperationLog.Record(actionName, true, "HotHA 服务没有运行，已写入本机配置文件；服务启动后生效，尚未同步到另一台服务器");
                    MessageBoxEx.Show(null, MsgBoxOptions.Notice("保存配置", "已保存到本机，还没有生效。",
                        "HotHA 服务没有运行，这次修改只保存在本机的配置文件里。服务启动后自动生效，并在那之后同步到另一台服务器。",
                        null, MsgBoxTone.Warning));
                    return new ConfigSaveResult(ConfigSaveOutcome.SavedLocally, "已保存到本机，还没有生效", new List<FieldErrorDto>());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    OperationLog.Record(actionName, false, ex.Message);
                    MessageBoxEx.Error(null, actionName, "配置没有保存：无法写入配置文件。", "请关闭控制台，右键选择\"以管理员身份运行\"后重试。", ex.Message);
                    return new ConfigSaveResult(ConfigSaveOutcome.Failed, "无法写入配置文件", new List<FieldErrorDto>());
                }
            }
        }
    }

    /// <summary>回读核对用：修订号没推进（旧版服务）时比较任务清单与集群名是否已是修改后的内容。</summary>
    private static bool SameJobs(ClusterConfig a, ClusterConfig b) =>
        JsonSerializer.Serialize(a.SyncJobs) == JsonSerializer.Serialize(b.SyncJobs)
        && string.Equals(a.Name, b.Name, StringComparison.Ordinal);
}
