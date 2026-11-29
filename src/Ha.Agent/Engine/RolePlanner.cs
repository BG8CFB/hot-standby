using Ha.Core.Models;

namespace Ha.Agent.Engine;

/// <summary>角色变更的种类（也是切换日志里的 Kind）。</summary>
public enum TransitionKind
{
    /// <summary>升主（非计划接管 / 强制接管 / 双备收敛）。追加数据后才翻转角色。</summary>
    Promote = 1,
    /// <summary>降备（双主收敛败者 / 对端指令 / 非协调降级）。</summary>
    Demote,
    /// <summary>计划内切换——主机侧：静默、排空、让出，再叫对端升主。</summary>
    SwitchoverOut,
    /// <summary>计划内切换——备机侧：请求主机让出后升主。</summary>
    SwitchoverIn,
    /// <summary>隔离自停：对端与见证均不可达，停受控服务并释放 VIP，角色不变。</summary>
    Isolate,
    /// <summary>隔离解除后恢复服务（对端不是主且本机仍是主）。</summary>
    Recover,
    /// <summary>让位：活动网卡故障（先尝试迁备用网卡）或受控服务反复故障。</summary>
    Relinquish,
    /// <summary>收回主角色：计划内交接后对端未在期限内升主。</summary>
    Reclaim,
    /// <summary>配置热应用 / 任务原地重载：不改角色，只因要动任务运行时与受控服务而与角色变更串行。</summary>
    ApplyConfig,
    /// <summary>同步任务的暂停 / 恢复：不改角色，只因与升主的 PromoteAll 操作同一批运行时而与角色变更串行。</summary>
    SyncControl,
}

/// <summary>自动决策所依据的前提；执行器在不可逆点之前按它复核，前提已变则中止。</summary>
public enum DecisionBasis
{
    /// <summary>人工指令 / 对端指令 / 协商结论：不按环境前提复核，只响应停止。</summary>
    Commanded = 0,
    /// <summary>对端判死且接管仲裁成立。</summary>
    PeerDead = 1,
    /// <summary>双方在线且均为备机。</summary>
    DualStandby = 2,
    /// <summary>自动回切门控满足。</summary>
    AutoFailback = 3,
}

/// <summary>一次决策：要做哪种变更、为什么、归因是什么。</summary>
public sealed class RoleDecision
{
    public TransitionKind Kind { get; init; }
    /// <summary>人可读的触发原因（进事件日志与切换记录）。</summary>
    public string Reason { get; init; } = "";
    /// <summary>切换归因（快照 LastFailoverReason）。None=本次变更不更新归因（隔离 / 收回等）。</summary>
    public FailoverReason ReasonKind { get; init; } = FailoverReason.None;
    public DecisionBasis Basis { get; init; } = DecisionBasis.Commanded;
    public bool RelinquishForNic { get; init; }
}

/// <summary>接管仲裁走的是哪条分支。</summary>
public enum TakeoverBranch
{
    None = 0,
    HeartbeatOnly,
    WeakArbitration,
    WitnessArbitration,
}

/// <summary>接管仲裁结论。Granted=false 时 BlockedReason 给出「此刻为什么不能接管」（进日志与快照）。</summary>
public sealed class TakeoverVerdict
{
    public bool Granted { get; init; }
    public TakeoverBranch Branch { get; init; }
    public string Reason { get; init; } = "";
    public FailoverReason ReasonKind { get; init; } = FailoverReason.None;
    public string? BlockedReason { get; init; }

    internal static TakeoverVerdict Deny(TakeoverBranch branch, string reason) =>
        new() { Branch = branch, BlockedReason = reason };

    internal static TakeoverVerdict Grant(TakeoverBranch branch, string reason, FailoverReason kind) =>
        new() { Granted = true, Branch = branch, Reason = reason, ReasonKind = kind };
}

/// <summary>
/// 角色决策（纯函数，无 I/O、不访问网络 / 磁盘 / Provider）：输入一份观测快照与当前角色，输出「要不要做变更」。
/// 决策是电平触发的：每个节拍（250ms）按当前事实重新计算，不依赖某个事件刚好触发过；执行器忙时决策只是被丢弃，
/// 下一节拍会基于最新事实重新判定。全部规则可单测：给一组观测，断言决策。
///
/// 规则表（先命中者胜；编号与 DESIGN §3.2 对应）：
///   R3  主机 ∧ 对端判死 ∧ 配了见证 ∧ 见证连续 N 窗不可达且确认计数归零 ∧ StopAppsWhenIsolated ∧ 非人工强制接管在效 → Isolate
///   R4  隔离中 ∧ 连续 N 窗「对端在线或见证可达」→ 对端是主则 Demote；对端仍判死则须接管仲裁成立才 Recover；否则 Recover
///   R5  主机 ∧ 对端在线 ∧ 对端为主 ∧ 双方都不在切换会话 ∧ 升主豁免期已过 ∧ 对端代次更高（同值名字小者胜）→ Demote
///   H   备机 ∧ 计划内交接逾期（对端未在期限内升主，且不在 SwitchoverIn 会话内）→ Reclaim
///   R1  维护模式内：以下自动动作全部暂停（隔离自停与双主收敛是安全动作，不暂停）
///   R9  主机 ∧ 活动网卡故障持续超 NicErrorDelayMs → Relinquish（先迁备用网卡，失败再让位）
///   R10 主机 ∧ 受控服务滑窗内拉起超限 → Relinquish
///   R2  备机 ∧ 对端判死 ∧ 仲裁成立 → Promote
///   R6  备机 ∧ 双方在线且均为备机 ∧ 持续到期 ∧ 不在让位抑制期 ∧ 不在交接等待 / 切换会话 → Promote
///   R7  备机 ∧ 自动回切门控全部满足 → SwitchoverIn
/// </summary>
public static class RolePlanner
{
    /// <summary>隔离解除需要的连续确认窗数（每窗 2s）。</summary>
    public const int IsolationRecoveryConfirm = 3;

    /// <summary>未配见证时，对端主机「连续不可达」的确认窗数（每窗 2s）——与见证确认对称，单次 ICMP 失败不接管。</summary>
    public const int DefaultPeerConfirmCount = 3;

    /// <summary>见证确认次数的缺省值（配置写了 ≤0 的非法值时判定侧按它兜底：不让「见证不可达也放行」成为可能）。</summary>
    public const int DefaultWitnessConfirmCount = 3;

    /// <summary>双备收敛：主发方（PreferPrimary 一方）等待双备持续的时长。</summary>
    public const int DualStandbyLeadSec = 20;

    /// <summary>双备收敛：同名次内按节点名字典序分先后的时间差。</summary>
    public const int DualStandbyNameStaggerSec = 5;

    /// <summary>双备收敛：非主发方等主发方先动的额外时长（主发方在让位抑制期或失效时由本机兜底）。</summary>
    public const int DualStandbyFallbackExtraSec = 10;

    /// <summary>让位后的抑制窗：此间不参与双备收敛（优先对端接管）；须长于非主发方的兜底等待。</summary>
    public const int RelinquishSuppressSec = 40;

    /// <summary>计划内交接后等待对端升主的时限下限（T2 的最小值，秒）。</summary>
    public const int HandoffPromoteWaitMinSec = 15;

    /// <summary>
    /// 计划内交接后等待对端升主的时限（T2）：取下限与「追平预算 + 3 个心跳间隔 + 余量」的较大者。
    /// 对端的升主流程里最大的一项耗时是最终追平，之后角色翻转、下一包心跳才携带主节点身份——时限短于这段
    /// 合法耗时时，本机会在对端正在升主时收回主角色（双主、双 VIP）。对端在线且在会话内时本机不回收（见
    /// <see cref="HandoffExpired"/>），所以 T2 实际约束的是「对端掉线 / 放弃之后」本机空等多久。
    /// </summary>
    public static TimeSpan HandoffWait(TimeSpan catchUpBudget, int heartbeatIntervalMs)
    {
        var scaled = catchUpBudget + TimeSpan.FromMilliseconds(Math.Max(50, heartbeatIntervalMs) * 3L) + TimeSpan.FromSeconds(5);
        var floor = TimeSpan.FromSeconds(HandoffPromoteWaitMinSec);
        return scaled > floor ? scaled : floor;
    }

    /// <summary>
    /// 交接会话豁免的绝对上限：T2 + 受控服务启停预算（<see cref="ServiceGuard.RoleChangeBudget"/>，对端升主流程里
    /// 绑 VIP 之后起服务的一段）+ 30s 余量。对端在线且在本会话的 SwitchoverIn 里时本机不收回——但豁免不能无限：
    /// 对端升主流程挂死（宿主卡死、看门狗只告警不强断）时会话心跳可能一直刷，集群会停在「无主也无人在升」的
    /// 状态。超上限即视同逾期，回收前照常过接管仲裁。
    /// </summary>
    public static TimeSpan HandoffSessionExemptCap(TimeSpan catchUpBudget, int heartbeatIntervalMs) =>
        HandoffWait(catchUpBudget, heartbeatIntervalMs) + ServiceGuard.RoleChangeBudget + TimeSpan.FromSeconds(30);

    /// <summary>对端心跳携带的切换标识是否是「指定种类的会话」：标识形如「SwitchoverIn:会话id」。</summary>
    public static bool PeerInSession(string? peerTransition, TransitionKind kind, string? sessionId = null)
    {
        if (string.IsNullOrEmpty(peerTransition)) return false;
        var prefix = kind + ":";
        return peerTransition!.StartsWith(prefix, StringComparison.Ordinal)
               && (sessionId is null || string.Equals(peerTransition.Substring(prefix.Length), sessionId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 计划内交接是否逾期（本机应收回主角色）。对端以主节点心跳出现由调用方先行了结；此处只判「等不下去了」：
    ///   对端在线且正在本会话的 SwitchoverIn 里 → 不逾期（它还在为升主干活，回收即双主）——
    ///     但豁免有绝对上限（<see cref="HandoffSessionExemptCap"/>）：对端挂死在会话里、会话心跳一直刷新时
    ///     集群也不能永远无主，超限即视同逾期；
    ///   其余情形 → 自「本机让出完成」与「对端最近一包会话内心跳」的较晚者起算满 T2 即逾期
    ///     （会话豁免超限时改自让出完成时刻起算——会话心跳持续刷新的锚点永远不会到期）。
    /// 对端在线却已不在会话（放弃 / 被守卫阻断 / 升主后心跳尚未到达）与对端掉线同一口径。
    /// </summary>
    public static bool HandoffExpired(ObservationView o)
    {
        var handoff = o.Handoff;
        if (handoff is null) return false;
        var exemptExceeded = SessionExemptExceeded(o, handoff);
        if (o.PeerAlive && PeerInSession(o.PeerTransition, TransitionKind.SwitchoverIn, handoff.SessionId)
            && !exemptExceeded) return false;
        var anchor = !exemptExceeded && handoff.SessionSeenUtc is DateTime seen && seen > handoff.StartedUtc
            ? seen : handoff.StartedUtc;
        return o.NowUtc - anchor >= HandoffWait(o.CatchUpBudget, o.HeartbeatIntervalMs);
    }

    /// <summary>对端的会话豁免是否已过绝对上限（执行侧的互锁复核同样引用它：超限后对端会话不再视为占主）。
    /// 锚点固定为让出完成时刻：会话内心跳会持续刷新 SessionSeenUtc，以它为锚「绝对上限」就永远凑不满。</summary>
    public static bool SessionExemptExceeded(ObservationView o, SwitchoverHandoff handoff) =>
        o.NowUtc - handoff.StartedUtc >= HandoffSessionExemptCap(o.CatchUpBudget, o.HeartbeatIntervalMs);

    /// <summary>本机刚升主后对双主收敛的豁免：这么多个心跳间隔内不把对端过时的主节点心跳当成冲突。</summary>
    public const int PromoteExemptBeats = 2;

    /// <summary>自动回切 / 自动接管失败后的防抖。</summary>
    public const int FailbackRetryDebounceSec = 30;

    /// <summary>接管被守卫阻断后的重试间隔。</summary>
    public const int TakeoverBlockedRetrySec = 30;

    /// <summary>让位在效的自动解除：本机故障已消除并连续健康这么久（兜底；升入健康任期时立即清除）。</summary>
    public static readonly TimeSpan RelinquishClearAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 自动接管前的路径判定：备机 ∧ 对端判死 ∧ 到了重试时间 ∧ 本机让位原因未消除。
    /// 返回 null=不尝试接管（不出结论）；否则给出仲裁结论（可能是不接管）。
    /// </summary>
    public static TakeoverVerdict? EvaluateAutoTakeover(ObservationView o)
    {
        if (o.Role != NodeRole.Standby || !o.PeerDead) return null;
        if (o.NowUtc < o.NextTakeoverAttemptUtc) return null;
        if (o.RelinquishActive && RelinquishFaultStillPresent(o))
        {
            return TakeoverVerdict.Deny(TakeoverBranch.None,
                $"本机因「{o.RelinquishReason}」让位且故障未消除，暂不自动升主（故障消除后恢复接管资格；确需升主请用强制接管）");
        }
        return EvaluateTakeoverArbitration(o);
    }

    /// <summary>
    /// 接管仲裁（R2，DESIGN §5.1）：
    ///   心跳超时即切换：对端所有心跳链路均判死，且对端 Agent 传输端口不应答（被拒绝=主机活着，不切）；
    ///   配了见证：见证连续可达满确认数 ∧ 对端 IP 连续 PeerConfirmCount 窗不通；
    ///   未配见证：对端 IP 连续 3 窗不通 ∧ 对端 Agent 传输端口不通（连接被拒=主机活着，不切）——弱仲裁。
    /// 本轮判死尚未出过探测结果时不做结论（不用上一轮的陈旧证据）。
    /// </summary>
    public static TakeoverVerdict EvaluateTakeoverArbitration(ObservationView o)
    {
        if (!o.PeerProbeDone)
            return TakeoverVerdict.Deny(TakeoverBranch.None, "对端判死成立，可达性探测中…");

        if (o.FailOnHeartbeatOnly)
        {
            if (o.PeerAgentAlive == true)
                return TakeoverVerdict.Deny(TakeoverBranch.HeartbeatOnly,
                    "对端心跳全丢，但对端 Agent 传输端口仍应答（Agent 重启窗口或仅心跳链路中断）——不切换，等待心跳恢复");
            return TakeoverVerdict.Grant(TakeoverBranch.HeartbeatOnly,
                "对端心跳超时（心跳超时即切换模式）", FailoverReason.HeartbeatTimeout);
        }

        if (!o.WitnessConfigured)
        {
            if (o.PeerHostReachable == true)
                return TakeoverVerdict.Deny(TakeoverBranch.WeakArbitration,
                    "对端心跳丢失但其 IP 仍 ping 通（可能仅 Agent 挂死）。无见证配置下为防脑裂暂不接管。");
            if (o.PeerAgentAlive == true)
                return TakeoverVerdict.Deny(TakeoverBranch.WeakArbitration,
                    "对端心跳丢失但其 Agent 传输端口仍应答（仅心跳链路中断）。无见证配置下为防脑裂暂不接管。");
            if (o.PeerDownStreak < o.PeerConfirmCount)
                return TakeoverVerdict.Deny(TakeoverBranch.WeakArbitration,
                    $"对端心跳丢失，确认对端主机不可达中（{o.PeerDownStreak}/{o.PeerConfirmCount}）…");
            return TakeoverVerdict.Grant(TakeoverBranch.WeakArbitration,
                "对端主机不可达（无见证弱仲裁）", FailoverReason.WeakArbitration);
        }

        // 确认次数 ≤0 会让下面的判定恒假——见证不可达也落到「授予」。配置校验拦不住未经校验的配置，判定侧按缺省值兜底
        var witnessConfirm = o.WitnessConfirmCount < 1 ? DefaultWitnessConfirmCount : o.WitnessConfirmCount;
        if (o.WitnessOkCount < witnessConfirm)
        {
            return o.WitnessReachable == false
                ? TakeoverVerdict.Deny(TakeoverBranch.WitnessArbitration,
                    "对端死亡判定成立，但见证不可达——无仲裁，拒绝接管（防脑裂）。请检查网络。")
                : TakeoverVerdict.Deny(TakeoverBranch.WitnessArbitration,
                    $"对端死亡判定成立，见证可达性确认中（{o.WitnessOkCount}/{o.WitnessConfirmCount}）…");
        }
        if (o.PeerHostReachable == true)
            return TakeoverVerdict.Deny(TakeoverBranch.WitnessArbitration,
                "心跳全丢但对端 IP 仍 ping 通（仅 Agent 进程死亡），不接管；等待人工处理");
        if (o.PeerDownStreak < o.PeerConfirmCount)
            return TakeoverVerdict.Deny(TakeoverBranch.WitnessArbitration,
                $"见证可达已确认，等待对端主机不可达的连续确认（{o.PeerDownStreak}/{o.PeerConfirmCount}）…");
        return TakeoverVerdict.Grant(TakeoverBranch.WitnessArbitration,
            $"对端主机死亡（见证 {o.WitnessAddress ?? "附加见证"} 可达已确认）", FailoverReason.WitnessArbitration);
    }

    /// <summary>
    /// 双主收敛的裁决（R5）：代次高者胜（更近的角色变更），同值节点名字典序小者胜（确定性平局）。
    /// 名字取对端心跳里的节点名，配置名兜底。
    /// </summary>
    public static bool PeerWinsDualPrimary(long selfEpoch, string selfName, long peerEpoch, string peerName) =>
        peerEpoch > selfEpoch
        || (peerEpoch == selfEpoch && string.Compare(peerName, selfName, StringComparison.Ordinal) < 0);

    /// <summary>
    /// 双备收敛（R6）本机应等待的双备持续时长。双方无需知道对端的 PreferPrimary 即可错开：
    /// PreferPrimary 一方是主发方（互斥配置下恰好一台），等 Lead 秒；其余为兜底方，再等 Extra 秒。
    /// 双 true / 双 false 的异常配置下两台同为主发方（或同为兜底方），按节点名字典序再错开 Stagger 秒——
    /// 先动方升主后的心跳让后动方放弃，不会两边同时接管。
    /// 兜底等待短于让位抑制窗：主发方刚让位时由兜底方接管，而不是让回刚因故障让位的节点。
    /// </summary>
    public static TimeSpan DualStandbyWait(bool selfPrefer, string selfName, string peerName)
    {
        var nameFirst = string.Compare(selfName, peerName, StringComparison.Ordinal) < 0;
        int seconds;
        if (selfPrefer) seconds = DualStandbyLeadSec + (nameFirst ? 0 : DualStandbyNameStaggerSec);
        else seconds = DualStandbyLeadSec + DualStandbyFallbackExtraSec + (nameFirst ? 0 : DualStandbyNameStaggerSec);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>让位后本机是否仍不具备服务能力（网卡故障未消除）。应用故障类让位以抑制窗计。</summary>
    public static bool RelinquishFaultStillPresent(ObservationView o) =>
        o.RelinquishActive && (o.RelinquishFaultPresent || o.NowUtc < o.RelinquishUntilUtc);

    /// <summary>自动回切的时间门控（R7 的可判部分）：返回不满足的原因；null=时间门控已满足。</summary>
    public static string? FailbackTimeGate(ObservationView o)
    {
        if (o.Role != NodeRole.Standby) return null; // 不适用
        if (!o.FailbackAuto) return "策略为手动回切（Failback.Policy=Manual）";
        if (!o.PreferPrimary) return "本机不是优先主（PreferPrimary=false），不自动回切";
        if (o.RelinquishActive) return $"让位在效（{o.RelinquishReason}）：" + (o.RelinquishFaultPresent
            ? "故障未消除，恢复资格暂缓"
            : (o.RelinquishHealthySinceUtc is DateTime h
                ? $"故障已消除，连续健康 {RelinquishClearAfter - (o.NowUtc - h):g} 后恢复资格"
                : "等待故障消除后恢复资格"));
        if (o.InMaintenance) return "维护模式中";
        if (!o.PeerAlive) return "等待对端上线";
        if (o.PeerRole != NodeRole.Primary) return "等待对端成为主节点";
        if (o.PeerStableSinceUtc is not DateTime stable) return null; // 节拍维护尚未记起点：下一拍即有
        var stableFor = o.NowUtc - stable;
        if (stableFor.TotalSeconds < o.PeerStableSec)
            return $"等待对端稳定 {(int)stableFor.TotalSeconds}/{o.PeerStableSec}s";
        return null;
    }

    /// <summary>
    /// 时间门控满足后，数据门控是否也就位：全部任务追平且持续满 ResyncGateSec。
    /// 返回 (就位, 卡在哪)。
    /// </summary>
    public static (bool Ready, string? WhyNot) FailbackDataGate(ObservationView o)
    {
        var laggard = FirstNotCaughtUp(o.Jobs);
        if (laggard is not null)
            return (false, $"等待数据追平：{laggard.JobId} {DescribeJob(laggard)}");
        if (o.GateSinceUtc is not DateTime gate)
            return (false, null); // 节拍维护尚未记起点
        var gateFor = o.NowUtc - gate;
        if (gateFor.TotalSeconds < o.ResyncGateSec)
            return (false, $"数据已追平，保持 {(int)gateFor.TotalSeconds}/{o.ResyncGateSec}s");
        return (true, null);
    }

    /// <summary>
    /// 自动回切此刻卡在哪个门控（快照 FailbackGate）。null=不适用（本机不是备机，或门控正在推进且无异常）。
    /// </summary>
    public static string? DescribeFailbackGate(ObservationView o)
    {
        if (o.Role != NodeRole.Standby) return null;
        var timeGate = FailbackTimeGate(o);
        if (timeGate is not null) return timeGate;
        var (ready, whyNot) = FailbackDataGate(o);
        if (!ready) return whyNot;
        if (o.LastFailbackError is not null && o.NowUtc - o.LastFailbackErrorUtc < TimeSpan.FromSeconds(60))
        {
            var retryIn = FailbackRetryDebounceSec - (o.NowUtc - o.LastFailbackAttemptUtc).TotalSeconds;
            return retryIn > 0 ? $"上次回切未完成：{o.LastFailbackError}（{(int)retryIn}s 后重试）" : o.LastFailbackError;
        }
        return null;
    }

    /// <summary>全部任务是否追平：状态为 CaughtUp 且滞后不超过 5s（无时间维度滞后的任务 LagSeconds 为 null，按追平计）。</summary>
    public static bool AllJobsCaughtUp(IReadOnlyList<SyncJobStatus> jobs) => FirstNotCaughtUp(jobs) is null;

    /// <summary>第一个未追平的任务；无任务或全部追平为 null。</summary>
    public static SyncJobStatus? FirstNotCaughtUp(IReadOnlyList<SyncJobStatus> jobs)
    {
        foreach (var j in jobs)
        {
            if (j.State != "CaughtUp") return j;
            if (j.LagSeconds is int lag && lag > 5) return j;
        }
        return null;
    }

    private static string DescribeJob(SyncJobStatus j) =>
        !string.IsNullOrEmpty(j.Lag) ? j.Lag
        : j.LagSeconds is int s ? $"滞后 {s}s" : $"状态 {j.State}";

    /// <summary>安全动作（隔离自停、双主收敛败者降级）：到达时可以打断执行器里可中断的在途变更，排在它收尾之后执行。</summary>
    public static bool IsSafetyAction(RoleDecision d) =>
        d.Kind == TransitionKind.Isolate
        || (d.Kind == TransitionKind.Demote && d.ReasonKind == FailoverReason.DualPrimaryResolution);

    /// <summary>
    /// 本节拍的决策。返回 null=保持现状。调用方保证执行器空闲时才对自动决策入队。
    /// </summary>
    public static RoleDecision? Plan(ObservationView o)
    {
        if (o.Role == NodeRole.Unknown || o.ExecutorBusy) return null;

        // R3 隔离自停（安全动作，维护模式不暂停）。见证须连续满确认数的探测窗不可达——与接管侧「见证连续可达
        // 满确认数」对称：判死那一刻一次 ping 丢包不应让主机停服
        var witnessConfirm = o.WitnessConfirmCount < 1 ? DefaultWitnessConfirmCount : o.WitnessConfirmCount;
        if (o.Role == NodeRole.Primary && !o.Isolated && o.PeerDead && o.WitnessConfigured && o.StopAppsWhenIsolated
            && o.WitnessReachable == false && o.WitnessOkCount == 0 && o.WitnessFailStreak >= witnessConfirm
            && !o.ManualOverrideActive)
        {
            return new RoleDecision
            {
                Kind = TransitionKind.Isolate,
                // 「隔离检测」这个标题只出现在执行器的停止日志里（停完服务之后），这里不重复：
                // 判定日志比动作早，两处都带标题会让人以为已经停了
                Reason = "对端与见证均不可达——本机可能已被隔离（对端或正接管）",
            };
        }

        // R4 隔离恢复：先看对端——对端已是主则本机走降备，不回绑 VIP。隔离只发生在主机上（R3 仅对 Primary 判定），
        // 备机带着 Isolated 即残留：不在备机上恢复（Recover 会绑 VIP 起服务），残留由降备 / 恢复过程自己清掉
        if (o.Isolated && o.Role == NodeRole.Primary)
        {
            if (o.IsolationRecoveryOkCount < IsolationRecoveryConfirm) return null;
            // 对端样本须新鲜：对端刚翻转角色而下一包心跳未达时，最后一包样本还带着升主前的身份——凭陈旧
            // 样本恢复服务（PromoteAll + 绑 VIP）会造成秒级双可写。等一包对端心跳再动
            if (o.PeerAlive && !o.PeerRoleSampleFresh) return null;
            if (o.PeerAlive && o.PeerRole == NodeRole.Primary)
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.Demote,
                    Reason = "隔离期间对端已升主：本机以备节点回归（不回绑虚拟 IP）",
                    ReasonKind = FailoverReason.PeerDirected,
                };
            }
            // 对端仍判死：恢复服务等于重新升主绑 VIP，须满足与接管相同的仲裁——见证丢了几个包又先恢复、
            // 而对端其实已凭同一见证接管时，本机若只凭「见证可达」就回绑，心跳链路恢复前就是两台同时对外服务
            if (!o.PeerAlive && !EvaluateTakeoverArbitration(o).Granted) return null;
            return new RoleDecision
            {
                Kind = TransitionKind.Recover,
                Reason = "隔离解除：对端不是主节点，恢复本机服务并回绑虚拟 IP",
            };
        }

        // R5 双主收敛（安全动作，维护模式不暂停）。对端正处于 SwitchoverOut 会话（正在让出）时同样豁免：
        // 它即将降备，此刻按代次裁决可能把两边都打成备机
        if (o.Role == NodeRole.Primary && o.PeerAlive && o.PeerRole == NodeRole.Primary
            && !o.InSession && !PeerInSession(o.PeerTransition, TransitionKind.SwitchoverOut)
            && o.NowUtc >= o.PromoteExemptUntilUtc
            && PeerWinsDualPrimary(o.Epoch, o.SelfName, o.PeerEpoch, o.PeerNameInHeartbeat))
        {
            return new RoleDecision
            {
                Kind = TransitionKind.Demote,
                Reason = $"双主冲突（对端 epoch={o.PeerEpoch} 本机 epoch={o.Epoch}），让位于 {o.PeerName}",
                ReasonKind = FailoverReason.DualPrimaryResolution,
            };
        }

        // 计划内交接逾期：对端没在期限内升主（也不在升主的会话里），本机收回
        if (o.Handoff is not null && o.Role == NodeRole.Standby && HandoffExpired(o))
        {
            // 心跳收不到对端时收回 = 强绑 VIP，与接管同属脑裂面：先过同一仲裁（对端可能只是心跳链路单向断，
            // 主机其实活着甚至已升主）。仲裁不成立 → 不收回、周期复查；「暂不收回」的留痕由 LogStandbyHoldReasons 负责
            if (o.PeerDead && !EvaluateTakeoverArbitration(o).Granted) return null;
            return new RoleDecision
            {
                Kind = TransitionKind.Reclaim,
                Reason = $"切换未完成：对端 {o.Handoff.PeerName} 未在 {(int)HandoffWait(o.CatchUpBudget, o.HeartbeatIntervalMs).TotalSeconds}s 内升主，收回主角色",
            };
        }

        // R1 维护模式：其后的自动动作暂停
        if (o.InMaintenance) return null;

        if (o.Role == NodeRole.Primary)
        {
            // R9 活动网卡故障
            if (o.NicErrorSinceUtc is DateTime since && o.NicError is not null
                && (o.NowUtc - since).TotalMilliseconds >= o.NicErrorDelayMs)
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.Relinquish,
                    Reason = $"活动网卡故障持续 {o.NicErrorDelayMs}ms（{o.NicError}）",
                    ReasonKind = FailoverReason.NicError,
                    RelinquishForNic = true,
                };
            }
            // R10 受控服务反复故障
            if (o.AppFailureRelinquishPending)
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.Relinquish,
                    Reason = o.AppFailureReason ?? "受控服务反复故障",
                    ReasonKind = FailoverReason.AppFailure,
                };
            }
            return null;
        }

        if (o.Role == NodeRole.Standby)
        {
            // R2 非计划接管
            var takeover = EvaluateAutoTakeover(o);
            if (takeover is { Granted: true })
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.Promote,
                    Reason = takeover.Reason,
                    ReasonKind = takeover.ReasonKind,
                    Basis = DecisionBasis.PeerDead,
                };
            }

            // R6 双备收敛。交接等待期、本机切换会话内、对端正在升主的会话内都不参与：交接逾期的收回（上面的规则）
            // 是指定的恢复路径，双备收敛抢先升主会与对端的升主流程撞车；会话内的角色由会话本身决出
            if (o.PeerAlive && o.PeerRole == NodeRole.Standby && o.BothStandbySinceUtc is DateTime both
                && o.Handoff is null && !o.InSession && !PeerInSession(o.PeerTransition, TransitionKind.SwitchoverIn)
                && o.NowUtc - both >= DualStandbyWait(o.PreferPrimary, o.SelfName, o.PeerName)
                && o.NowUtc >= o.RelinquishUntilUtc && o.NowUtc >= o.NextTakeoverAttemptUtc)
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.Promote,
                    Reason = "双备收敛：双方均在线且均为备机（对端已让位或异常降级）",
                    ReasonKind = FailoverReason.PeerDirected,
                    Basis = DecisionBasis.DualStandby,
                };
            }

            // R7 自动回切
            if (FailbackTimeGate(o) is null && FailbackDataGate(o).Ready
                && (o.NowUtc - o.LastFailbackAttemptUtc).TotalSeconds >= FailbackRetryDebounceSec)
            {
                return new RoleDecision
                {
                    Kind = TransitionKind.SwitchoverIn,
                    Reason = "自动回切：原主已恢复且数据追平，协调倒换回原主",
                    ReasonKind = FailoverReason.AutoFailback,
                    Basis = DecisionBasis.AutoFailback,
                };
            }
        }

        return null;
    }
}
