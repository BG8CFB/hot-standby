using System.ComponentModel;

namespace Ha.Cli;

/// <summary>
/// 服务启停的状态机：对「下发控制 → 等到目标状态」给出可靠结果。
/// 关键规则：进入时服务若处在过渡态（StopPending / StartPending 等）先等它落定再决定动作——
/// 过渡态下发控制会落空（StopPending 期间 Start 不生效、StartPending 期间 Stop 被拒），
/// 而「停止中」的服务随时会变成 Stopped，基于过期状态下发就会把它留在停止态。
/// 成功只在服务真正到达 Running / Stopped 时成立。
/// 失败条件：落定或到达目标状态超出预算时返回失败原因（不抛异常）；无权操作时同样转为失败原因。
/// </summary>
internal static class ServiceLifecycle
{
    /// <summary>等待落定与等待到达目标状态各自的预算。与 Agent 侧停服（含 netsh 解绑 VIP）、单文件首启的耗时量级匹配。</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultPoll = TimeSpan.FromMilliseconds(300);

    /// <summary>安装失败回滚用的短预算：回滚路径上多等一分钟没有意义，短预算内停不下就标记删除。</summary>
    public static readonly TimeSpan RollbackWait = TimeSpan.FromSeconds(10);

    /// <summary>停止服务并等到 Stopped。成功返回 null，失败返回原因。</summary>
    public static string? TryStop(IServiceController sc, TimeSpan? wait = null, TimeSpan? poll = null)
    {
        var budget = wait ?? DefaultWait;
        var state = sc.GetState();
        if (state == SvcState.NotInstalled) return NotInstalled(sc);

        if (state.IsPending()) state = WaitSettled(sc, budget, poll ?? DefaultPoll);
        if (state != SvcState.Stopped && state != SvcState.StopPending)
        {
            // 仍处 StartPending（落定超时）时 SCM 可能还没开始接受停止控制：下发被拒就如实返回
            var sendError = Send(sc, sc.Stop, "停止", SvcState.Stopped, SvcState.StopPending);
            if (sendError != null) return sendError;
        }
        // 已是 StopPending 的服务不必再下发停止，直接等它停完
        if (state != SvcState.Stopped && !sc.WaitFor(SvcState.Stopped, budget))
            return $"{sc.ServiceName} 服务 {Seconds(budget)} 秒内未停止（详见 %ProgramData%\\HotHA 日志）";
        return null;
    }

    /// <summary>启动服务并等到 Running。已是 Running 或 Paused 时按现状处理（Paused 走 Continue）。成功返回 null，失败返回原因。</summary>
    public static string? TryStart(IServiceController sc, TimeSpan? wait = null, TimeSpan? poll = null)
    {
        var budget = wait ?? DefaultWait;
        var state = sc.GetState();
        if (state == SvcState.NotInstalled) return NotInstalled(sc);

        if (state.IsPending()) state = WaitSettled(sc, budget, poll ?? DefaultPoll);
        string? sendError;
        switch (state)
        {
            case SvcState.Running:
                sendError = null;
                break;
            case SvcState.Stopped:
                sendError = Send(sc, sc.Start, "启动", SvcState.Running, SvcState.StartPending);
                break;
            case SvcState.Paused:
                sendError = Send(sc, sc.Continue, "恢复", SvcState.Running, SvcState.ContinuePending);
                break;
            default:
                return $"{sc.ServiceName} 服务状态 {Seconds(budget)} 秒内未落定（当前 {state}），请稍后重试";
        }
        if (sendError != null) return sendError;
        return sc.WaitFor(SvcState.Running, budget)
            ? null
            : $"{sc.ServiceName} 服务 {Seconds(budget)} 秒内未进入运行状态（详见 %ProgramData%\\HotHA 日志）";
    }

    /// <summary>轮询到服务离开过渡态为止；超出预算时原样返回当前（仍是过渡态的）状态。</summary>
    public static SvcState WaitSettled(IServiceController sc, TimeSpan budget, TimeSpan poll)
    {
        var deadline = DateTime.UtcNow + budget;
        while (true)
        {
            var state = sc.GetState();
            if (!state.IsPending()) return state;
            if (DateTime.UtcNow >= deadline) return state;
            if (poll > TimeSpan.Zero) Thread.Sleep(poll);
        }
    }

    /// <summary>下发一次控制。下发失败但服务此刻已朝目标方向变化（如下发瞬间 SCM 已自行启动）时不算失败，交给后续等待裁决。</summary>
    private static string? Send(IServiceController sc, Action action, string verb, params SvcState[] alreadyOnTrack)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            var now = sc.GetState();
            return Array.IndexOf(alreadyOnTrack, now) >= 0
                ? null
                : $"{sc.ServiceName} 服务{verb}失败: {ExceptionText.Describe(ex)}";
        }
    }

    private static string NotInstalled(IServiceController sc) => $"{sc.ServiceName} 服务未安装（先执行 hotha install）";

    private static string Seconds(TimeSpan budget) => ((int)budget.TotalSeconds).ToString();
}
