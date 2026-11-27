using System.Collections.Concurrent;
using System.Diagnostics;

namespace Ha.Core.Support;

/// <summary>事件触发器名（EventHookConfig.Trigger 的合法值；引擎各触发点使用）。</summary>
public static class EventTriggers
{
    public const string Takeover = "Takeover";
    public const string Demote = "Demote";
    public const string IsolationStop = "IsolationStop";
    public const string IsolationRecovery = "IsolationRecovery";
    public const string DualPrimaryLose = "DualPrimaryLose";
    public const string Failback = "Failback";

    /// <summary>全部合法触发器名（配置校验用）。</summary>
    public static readonly string[] All =
    {
        Takeover, Demote, IsolationStop, IsolationRecovery, DualPrimaryLose, Failback,
    };
}

/// <summary>
/// 事件外部钩子执行器（repmgr create_event_notification 对标）：集群关键事件触发用户自定义命令，
/// 运维闭环出口（短信/工单/审计联动）。设计约束：
///  - fire-and-forget：绝不阻塞引擎循环（钩子慢/卡由超时强杀兜底）；
///  - 同一 Trigger 运行中跳过新触发（防连环切换时命令风暴重入）；
///  - 命令经 shell 执行（Windows=cmd /c；多平台适配时仅需切换此处解释器，机制与平台细节分离）；
///  - 上下文经环境变量传递（HOTHA_EVENT/NODE/ROLE/DETAIL），不拼进命令行——杜绝注入面，
///    DETAIL 含路径/节点名等任意文本，拼接命令行会被 &amp;| 等字符打穿。
/// 不可重入的执行失败仅告警（钩子是旁路，失败不影响集群动作本身）。
/// </summary>
public sealed class EventHookRunner
{
    private readonly RingEventLog _log;
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>钩子超时秒数的上限。Task.Delay 只接受约 24.8 天以内的时长（net48 上限更低），超出即抛
    /// ArgumentOutOfRangeException——钩子进程已经启动却既不被等待也不被杀，重入闸门随即释放等于失管。</summary>
    internal const int MaxTimeoutSec = 86400;

    public EventHookRunner(RingEventLog log) => _log = log;

    /// <summary>是否配置了指定触发器的钩子（调用方可借此省去无谓的事件构造）。</summary>
    public bool HasHooks(IEnumerable<Models.EventHookConfig>? hooks, string trigger) =>
        hooks?.Any(h => TriggerMatches(h.Trigger, trigger)) == true;

    /// <summary>
    /// 触发事件：遍历配置，逐个匹配执行（fire-and-forget，立即返回）。
    /// hooks 通常传 cluster.json 的 EventHooks；为空/无匹配直接返回（零开销）。
    /// </summary>
    /// <param name="hooks">钩子配置（热重载后自然取到最新值）。</param>
    /// <param name="trigger">触发器名（见 EventTriggers）。</param>
    /// <param name="nodeName">本机节点名。</param>
    /// <param name="role">本机当前角色名（Primary/Standby/Unknown）。</param>
    /// <param name="detail">事件人读描述（进日志与环境变量，不进命令行）。</param>
    public void Fire(IEnumerable<Models.EventHookConfig>? hooks, string trigger, string nodeName, string role, string detail)
    {
        if (hooks is null) return;
        foreach (var h in hooks)
        {
            if (!TriggerMatches(h.Trigger, trigger)) continue;
            if (string.IsNullOrWhiteSpace(h.Command)) continue;
            var cmd = h;
            // 重入闸门：同一命令此刻仍在跑则跳过本轮（日志留痕），命令风控优先于触发完整性
            if (!_running.TryAdd(cmd.Command, 1))
            {
                _log.Warn($"事件钩子 [{trigger}] 的命令仍在执行中，本次触发被跳过");
                continue;
            }
            _ = RunAsync(cmd, trigger, nodeName, role, detail);
        }
    }

    private async Task RunAsync(Models.EventHookConfig hook, string trigger, string nodeName, string role, string detail)
    {
        try
        {
            // shell 解释器：Windows 用 cmd /c（命令行语义与批处理一致）；多平台适配点（bash -lc）
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + hook.Command,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.EnvironmentVariables["HOTHA_EVENT"] = trigger;
            psi.EnvironmentVariables["HOTHA_NODE"] = nodeName ?? "";
            psi.EnvironmentVariables["HOTHA_ROLE"] = role ?? "";
            psi.EnvironmentVariables["HOTHA_DETAIL"] = detail ?? "";
            using var p = Process.Start(psi);
            if (p is null)
            {
                _log.Warn($"事件钩子 [{trigger}] 启动失败：Process.Start 返回 null");
                return;
            }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            // 非正数按默认 30s，超过上限截断到 1 天：保证下面的超时等待始终有效
            var timeoutSec = Math.Min(hook.TimeoutSec > 0 ? hook.TimeoutSec : 30, MaxTimeoutSec);
            var timeout = TimeSpan.FromSeconds(timeoutSec);
            // 超时判定用 WhenAny 而非 WaitForExitAsync(ct)：net4x polyfill 的取消语义是
            // 「放弃等待」且已启动的阻塞委托不会转 Canceled——await 会一直等到进程自然退出，
            // 超时分支在 net48 永不触发（2026-10-20 实测暴露；同 TcpProbeAsync 的处理模式）
            var exitTask = p.WaitForExitAsync();
            if (await Task.WhenAny(exitTask, Task.Delay(timeout)) != exitTask)
            {
                try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 恰好已退出 */ }
                _log.Warn($"事件钩子 [{trigger}] 超时（{timeout.TotalSeconds:0}s）已强杀: {hook.Command}");
                return;
            }
            if (p.ExitCode != 0)
                _log.Warn($"事件钩子 [{trigger}] 退出码 {p.ExitCode}: {(await stderr).Trim()}");
            else
                _log.Info($"事件钩子 [{trigger}] 已执行");
        }
        catch (Exception ex)
        {
            _log.Warn($"事件钩子 [{trigger}] 执行异常: {ex.Message}");
        }
        finally
        {
            _running.TryRemove(hook.Command, out _);
        }
    }

    private static bool TriggerMatches(string configured, string trigger) =>
        string.Equals(configured?.Trim(), trigger, StringComparison.OrdinalIgnoreCase);
}
