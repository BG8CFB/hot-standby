using System.Net;
using Ha.Core.Models;
using Ha.Net;

namespace Ha.Agent.Engine;

/// <summary>
/// 计划内交接的待确认：本机（原主）已让出主角色并应答了对端，对端须在时限内以主节点心跳出现；
/// 逾期未出现则本机收回主角色（Reclaim），不让集群停在「无人持有 VIP」的状态。
/// 时限自 <see cref="StartedUtc"/>（本机让出完成的时刻）起算；对端每发来一包「正在 SwitchoverIn 会话」的心跳，
/// <see cref="SessionSeenUtc"/> 就刷新——对端仍在为升主干活，本机就不回收（回收与升主之间由此互锁）。
/// </summary>
public sealed record SwitchoverHandoff
{
    public string SessionId { get; init; } = "";
    /// <summary>本机让出完成、开始等待对端升主的时刻。</summary>
    public DateTime StartedUtc { get; init; }
    /// <summary>最近一次收到对端「SwitchoverIn 会话内」心跳的时刻；从未收到为 null。</summary>
    public DateTime? SessionSeenUtc { get; init; }
    public string PeerName { get; init; } = "";
}

/// <summary>
/// 观测快照：引擎每个节拍在状态锁内一次性拷出的「对端 / 环境」事实，供 <see cref="RolePlanner"/>（纯函数）判定与快照透出。
/// 不可变：拿到之后与引擎后续状态变化互不影响，判定不依赖「某个事件刚好触发过」。
/// </summary>
public sealed record ObservationView
{
    public DateTime NowUtc { get; init; }

    // ---- 本机 ----
    public NodeRole Role { get; init; }
    public long Epoch { get; init; }
    public bool VipHeld { get; init; }
    public bool ExecutorBusy { get; init; }

    // ---- 对端（最近一包心跳 + 判死） ----
    public bool PeerStateSeen { get; init; }
    public bool PeerAlive { get; init; }
    public DateTime PeerLastSeenUtc { get; init; }
    public NodeRole PeerRole { get; init; }
    public long PeerEpoch { get; init; }
    /// <summary>对端已持久化的代次下限（心跳 EpochFloor）；旧报文不带时为 null，只能退回按 PeerEpoch 样本。</summary>
    public long? PeerEpochFloor { get; init; }
    public string? PeerTransition { get; init; }
    public int? PeerProtocolVersion { get; init; }
    public bool PeerDead { get; init; }
    /// <summary>对端报文里的节点名（仲裁平局用）；缺省取配置里的对端名。</summary>
    public string PeerNameInHeartbeat { get; init; } = "";

    // ---- 接管仲裁的探测结果 ----
    public bool WitnessConfigured { get; init; }
    public string? WitnessAddress { get; init; }
    public bool? WitnessReachable { get; init; }
    public int WitnessOkCount { get; init; }
    /// <summary>连续判定「见证不可达」的探测窗数（每窗 2s）：隔离自停要求它满确认数，与接管侧的可达确认对称。</summary>
    public int WitnessFailStreak { get; init; }
    public int WitnessConfirmCount { get; init; }
    /// <summary>本轮判死后是否已出过一次探测结果（未出过时不做接管结论，避免用上一轮的陈旧证据）。</summary>
    public bool PeerProbeDone { get; init; }
    public bool? PeerHostReachable { get; init; }
    /// <summary>对端 Agent 传输端口是否应答（连接建立或被拒绝都算主机活着）；null=未探测或不适用。</summary>
    public bool? PeerAgentAlive { get; init; }
    /// <summary>连续判定「对端主机不可达」的探测窗数（每窗 2s）。</summary>
    public int PeerDownStreak { get; init; }
    public int PeerConfirmCount { get; init; }

    // ---- 隔离 / 维护 / 会话 ----
    public bool Isolated { get; init; }
    public int IsolationRecoveryOkCount { get; init; }
    public bool ManualOverrideActive { get; init; }
    public bool InMaintenance { get; init; }
    public bool InSession { get; init; }
    public SwitchoverHandoff? Handoff { get; init; }
    /// <summary>本机刚完成升主后的豁免期截止：期间不把对端过时的主节点心跳当成双主冲突。</summary>
    public DateTime PromoteExemptUntilUtc { get; init; }

    // ---- 回切门控 / 让位 / 节流 ----
    public DateTime? BothStandbySinceUtc { get; init; }
    public DateTime? PeerStableSinceUtc { get; init; }
    public DateTime? GateSinceUtc { get; init; }
    public DateTime LastFailbackAttemptUtc { get; init; }
    public string? LastFailbackError { get; init; }
    public DateTime LastFailbackErrorUtc { get; init; }
    public DateTime RelinquishUntilUtc { get; init; }
    public bool RelinquishActive { get; init; }
    public string? RelinquishReason { get; init; }
    /// <summary>让位时的故障此刻仍在（网卡仍 down）：本机不具备服务能力，不自动升主。</summary>
    public bool RelinquishFaultPresent { get; init; }
    /// <summary>让位后故障已消除并连续健康的起点（达到时限即恢复自动回切资格）；null=故障未消除。</summary>
    public DateTime? RelinquishHealthySinceUtc { get; init; }
    public DateTime NextTakeoverAttemptUtc { get; init; }

    // ---- 网卡 / 受控服务 ----
    public string? NicError { get; init; }
    public DateTime? NicErrorSinceUtc { get; init; }
    public bool AppFailureRelinquishPending { get; init; }
    public string? AppFailureReason { get; init; }

    // ---- 配置派生（可热应用，取当前生效值） ----
    public bool FailOnHeartbeatOnly { get; init; }
    public bool StopAppsWhenIsolated { get; init; }
    public bool FailbackAuto { get; init; }
    public bool PreferPrimary { get; init; }
    public int PeerStableSec { get; init; }
    public int ResyncGateSec { get; init; }
    public int NicErrorDelayMs { get; init; }
    public int HeartbeatIntervalMs { get; init; }
    /// <summary>计划内切换升主前的最终追平预算：交接回收的时限随它伸缩（对端合法的升主耗时里它是最大的一项）。</summary>
    public TimeSpan CatchUpBudget { get; init; }
    public string SelfName { get; init; } = "";
    public string PeerName { get; init; } = "";

    /// <summary>各同步任务的当前状态（锁外先行取得）；可能为空列表。</summary>
    public IReadOnlyList<SyncJobStatus> Jobs { get; init; } = Array.Empty<SyncJobStatus>();

    /// <summary>对端在线且角色样本在新鲜度窗口内（<see cref="EngineObservation.PeerSampleFreshness"/>）：
    /// 凭样本做恢复 / 收回这类「绑 VIP」决策前须确认样本没有过旧——长心跳间隔下在线与新鲜是两回事。</summary>
    public bool PeerRoleSampleFresh =>
        PeerAlive && PeerLastSeenUtc > NowUtc - EngineObservation.PeerSampleFreshness;
}

/// <summary>一次心跳到达在锁内产生的、需要锁外处理的副作用（日志用）。</summary>
public readonly record struct HeartbeatOutcome(
    bool RestoredAlive, bool ManualOverrideCleared, bool WarnLoss, double LossForLog, int WindowForLog);

/// <summary>判死节拍的结论。</summary>
public readonly record struct DeadTracking(bool PeerDead, bool JustDied, bool NeverSeenDead);

/// <summary>
/// 观测状态：对端 / 环境的全部事实集中在本对象，由引擎的状态锁保护（与引擎自身的角色、健康字段同一把锁，
/// 读方在同一临界区内得到一致快照）。写入方只有三类：心跳接收线程、探测任务、引擎主循环的节拍维护。
/// 任何写入都不做 I/O、不调用 Provider、不发日志——那些在锁外进行。
/// </summary>
public sealed class EngineObservation
{
    /// <summary>对端角色样本的新鲜度窗口：协商与双备 / 回切判定只认这段时间内的心跳。</summary>
    public static readonly TimeSpan PeerSampleFreshness = TimeSpan.FromSeconds(3);

    private readonly object _lock;

    internal EngineObservation(object stateLock) => _lock = stateLock;

    // ---- 对端心跳 ----
    internal DateTime PeerLastSeenUtc = DateTime.MinValue;
    internal DateTime PeerFirstSeenUtc = DateTime.MinValue;
    internal NodeRole LastPeerRole = NodeRole.Unknown;
    internal bool PeerStateSeen;
    internal NodeHealth LastPeerHealth = NodeHealth.Offline;
    internal bool LastPeerVipHeld;
    internal string LastPeerNodeName = "";
    internal int? PeerCpu, PeerMem, PeerDisk;
    internal long LastPeerEpoch;
    internal long? LastPeerEpochFloor;
    internal string? LastPeerTransition;
    internal int? LastPeerProtocolVersion;
    internal bool? LastPeerInMaintenance;
    internal int PeerMissedBeats;
    internal bool PeerAlive;
    internal DateTime LastMissCountUtc = DateTime.MinValue;
    internal bool NeverSeenDeadLogged;
    internal DateTime LastAliveRestoredLogUtc = DateTime.MinValue;

    // ---- 丢包统计（按来源链路分窗） ----
    internal sealed class SeqLossTracker
    {
        public long LastSeq = -1; // -1=尚无样本
        public DateTime LastSampleUtc = DateTime.MinValue;
        public readonly Queue<long> Window = new();
    }

    internal readonly Dictionary<string, SeqLossTracker> PeerLossBySource = new(StringComparer.OrdinalIgnoreCase);
    internal double PeerPacketLoss = -1; // -1=未知（尚无统计样本）
    internal DateTime LastPktLossWarnUtc = DateTime.MinValue;

    // ---- 探测结果 ----
    internal bool? WitnessReachable;
    internal int WitnessOkCount;
    /// <summary>连续判定「见证不可达」的探测窗数；见证一旦可达即清零，新的判死 episode 从零起算。</summary>
    internal int WitnessFailStreak;
    internal bool? PeerHostReachable;
    internal bool? PeerAgentAlive;
    internal int PeerDownStreak;
    internal DateTime LastProbeRoundUtc = DateTime.MinValue;
    internal DateTime LastPeerDownUtc = DateTime.MinValue;
    /// <summary>本次判死episode内是否已拿到探测结果；对端恢复在线时清零。</summary>
    internal bool PeerProbeDone;

    // ---- 隔离 ----
    internal bool Isolated;
    internal int IsolationRecoveryOkCount;
    internal DateTime LastIsolationEvalUtc = DateTime.MinValue;
    /// <summary>探测轮序号；<see cref="LastIsolationEvalRound"/> 记录最近一次计入防抖的那一轮。</summary>
    internal int ProbeRoundSeq;
    internal int LastIsolationEvalRound;
    internal bool ManualOverrideActive;

    // ---- 维护 ----
    internal DateTime MaintenanceUntilUtc = DateTime.MinValue;
    internal bool MaintenanceExpiryLogged = true;

    // ---- 回切门控 ----
    internal DateTime? PeerStableSinceUtc;
    internal DateTime? GateSinceUtc;
    internal DateTime LastFailbackAttemptUtc = DateTime.MinValue;
    internal string? LastFailbackError;
    internal DateTime LastFailbackErrorUtc = DateTime.MinValue;

    // ---- 双备收敛 / 让位 ----
    internal DateTime BothStandbySinceUtc = DateTime.MinValue;
    internal DateTime RelinquishUntilUtc = DateTime.MinValue;
    internal bool RelinquishActive;
    internal bool RelinquishIsNic;
    internal string? RelinquishReason;
    /// <summary>让位时的网卡故障此刻仍在（网卡未恢复）：本机不具备服务能力，不自动升主。</summary>
    internal bool RelinquishFaultPresent;
    internal DateTime? RelinquishHealthySinceUtc;
    internal DateTime NextTakeoverAttemptUtc = DateTime.MinValue;
    internal DateTime LastTakeoverBlockedLogUtc = DateTime.MinValue;

    /// <summary>最近一次接管被守卫阻断的原因（快照透出）；随 30s 重试节流一起失效。</summary>
    internal string? TakeoverBlockedReason;

    // ---- 会话 / 豁免 ----
    internal bool InSession;
    internal SwitchoverHandoff? Handoff;
    internal DateTime PromoteExemptUntilUtc = DateTime.MinValue;

    // ---- 网卡 / 受控服务 ----
    internal string? NicError;
    internal DateTime? NicErrorSinceUtc;
    internal bool AppFailureRelinquishPending;
    internal string? AppFailureReason;

    /// <summary>对端是否在线且角色样本新鲜（协商与各判定共用的「对端当前角色可信」口径）。</summary>
    internal bool PeerSampleFresh(DateTime nowUtc) =>
        PeerAlive && PeerLastSeenUtc > nowUtc - PeerSampleFreshness;

    /// <summary>
    /// 收到一包对端心跳：只更新观测，不触发任何角色动作（双主冲突由 Planner 在下一节拍判定）。
    /// 返回锁外需要处理的副作用。丢包窗口按来源地址分窗（多链路各算各的），超过 30s 没有新样本的来源不再参与
    /// 最差值计算（链路切换后旧来源的陈旧窗口不应长期拉低质量评估）。
    /// </summary>
    internal HeartbeatOutcome RecordHeartbeat(HeartbeatMessage msg, IPEndPoint from, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (PeerLastSeenUtc == DateTime.MinValue) PeerFirstSeenUtc = nowUtc; // 协商的样本新鲜度基准
            PeerLastSeenUtc = nowUtc;
            LastMissCountUtc = nowUtc; // 判死节流：收到心跳即重置 miss 计数基准
            LastPeerRole = Enum.IsDefined(typeof(NodeRole), msg.Role) ? (NodeRole)msg.Role : NodeRole.Unknown;
            PeerStateSeen = true;
            LastPeerHealth = Enum.IsDefined(typeof(NodeHealth), msg.Health) ? (NodeHealth)msg.Health : NodeHealth.Offline;
            LastPeerVipHeld = msg.VipHeld;
            LastPeerNodeName = msg.Node ?? "";
            // null 保持未上报：旧版报文没有这三项，不能把缺省 0 当成 0%
            PeerCpu = msg.Cpu;
            PeerMem = msg.Mem;
            PeerDisk = msg.Disk;
            LastPeerEpoch = msg.Epoch;
            LastPeerEpochFloor = msg.EpochFloor; // 新节点只在得知对端同协议版本后才携带；旧格式为 null
            LastPeerTransition = msg.Transition;
            if (msg.ProtocolVersion is int v) LastPeerProtocolVersion = v;
            LastPeerInMaintenance = msg.InMaintenance;
            PeerMissedBeats = 0;
            PeerDownStreak = 0;
            PeerProbeDone = false;
            // 探测轮只在判死期间跑（ScheduleProbeRound），对端恢复在线后不再刷新——
            // 隔离期得出的「见证/对端不可达」若不清空会作为陈旧值一直显示在 status 里误导排查
            WitnessReachable = null;
            PeerHostReachable = null;
            PeerAgentAlive = null;
            var restored = !PeerAlive;
            PeerAlive = true;
            if (restored) LastIsolationEvalUtc = DateTime.MinValue; // 心跳恢复：隔离恢复改为按节拍计，立即开始计第一窗
            bool logRestored = false;
            if (restored && nowUtc - LastAliveRestoredLogUtc >= TimeSpan.FromSeconds(60))
            {
                // 判死告警必须有对应的恢复留痕；心跳抖动（时断时续）时同一条文案 60s 内只记一次，不淹没真正的事件
                LastAliveRestoredLogUtc = nowUtc;
                logRestored = true;
            }

            var overrideCleared = ManualOverrideActive; // 对端心跳再次出现：人工强制接管后的隔离抑制解除
            ManualOverrideActive = false;

            // Seq 间隙统计：间隙-1 即丢包数；滚动窗口（最近 100 包）算丢包率。对端 Seq 回退视为对端重启，窗口作废重建
            var srcKey = from.Address.ToString();
            if (!PeerLossBySource.TryGetValue(srcKey, out var tracker))
                tracker = PeerLossBySource[srcKey] = new SeqLossTracker();
            if (tracker.LastSeq >= 0)
            {
                if (msg.Seq > tracker.LastSeq + 1) tracker.Window.Enqueue(msg.Seq - tracker.LastSeq - 1);
                else if (msg.Seq == tracker.LastSeq + 1) tracker.Window.Enqueue(0);
                else tracker.Window.Clear();
            }
            tracker.LastSeq = msg.Seq;
            tracker.LastSampleUtc = nowUtc;
            while (tracker.Window.Count > 100) tracker.Window.Dequeue();
            foreach (var stale in PeerLossBySource.Where(kv => nowUtc - kv.Value.LastSampleUtc > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList())
                PeerLossBySource.Remove(stale);

            double worstLoss = 0;
            var worstWindow = 0;
            foreach (var t in PeerLossBySource.Values)
            {
                if (t.Window.Count == 0) continue;
                long lost = 0;
                foreach (var l in t.Window) lost += l;
                var loss = (double)lost / (lost + t.Window.Count);
                if (loss >= worstLoss) { worstLoss = loss; worstWindow = t.Window.Count; }
            }
            PeerPacketLoss = PeerLossBySource.Count > 0 ? worstLoss : -1;
            var warnLoss = false;
            if (worstLoss > 0.20 && nowUtc - LastPktLossWarnUtc >= TimeSpan.FromSeconds(60))
            {
                LastPktLossWarnUtc = nowUtc;
                warnLoss = true;
            }

            return new HeartbeatOutcome(logRestored, overrideCleared, warnLoss, worstLoss, worstWindow);
        }
    }

    /// <summary>
    /// 判死节拍：每个完整心跳间隔最多计一次 miss（循环 250ms 一轮，按间隔节流才不会在一个周期内重复计数）。
    /// 从未收到过对端心跳时，自引擎启动超过宽限窗起按同样节奏累计——「对端先死、本机后启动」的备机才判得出对端死亡。
    /// 存活只由收到心跳置位（<see cref="RecordHeartbeat"/> 独家负责），本函数不做任何「恢复」推断。
    /// </summary>
    internal DeadTracking TrackDead(DateTime nowUtc, int intervalMs, int deadThreshold, DateTime neverSeenGraceStartUtc, int neverSeenGraceMs)
    {
        lock (_lock)
        {
            if (PeerAlive && (nowUtc - PeerLastSeenUtc).TotalMilliseconds > intervalMs
                && (nowUtc - LastMissCountUtc).TotalMilliseconds >= intervalMs)
            {
                PeerMissedBeats++;
                LastMissCountUtc = nowUtc;
            }
            else if (PeerLastSeenUtc == DateTime.MinValue
                && (nowUtc - neverSeenGraceStartUtc).TotalMilliseconds >= neverSeenGraceMs
                && (nowUtc - LastMissCountUtc).TotalMilliseconds >= intervalMs)
            {
                PeerMissedBeats++;
                LastMissCountUtc = nowUtc;
            }

            var peerDead = PeerMissedBeats >= deadThreshold;
            var justDied = false;
            var neverSeenDead = false;
            if (peerDead && PeerAlive)
            {
                PeerAlive = false;
                justDied = true;
                LastPeerDownUtc = nowUtc;
                PeerDownStreak = 0;
                PeerProbeDone = false;
                WitnessOkCount = 0; // 新的判死 episode 从零积累见证确认
                WitnessFailStreak = 0; // 隔离判定同样按本 episode 的连续不可达计数
            }
            else if (peerDead && PeerLastSeenUtc == DateTime.MinValue && !NeverSeenDeadLogged)
            {
                NeverSeenDeadLogged = true;
                neverSeenDead = true;
                if (LastPeerDownUtc == DateTime.MinValue) LastPeerDownUtc = nowUtc;
            }

            return new DeadTracking(peerDead, justDied, neverSeenDead);
        }
    }

    /// <summary>记录一轮探测结论：见证是否可达、对端主机是否可达、对端 Agent 端口是否应答。
    /// 探测结论只属于判死期：对端心跳已恢复时丢弃在途探测轮的结论——判死起的那轮最长跑数秒，
    /// 几乎总与恢复时刻重叠，照写会把恢复前发出的探测结果留在 status 里误导排查。</summary>
    internal void RecordProbeRound(bool? witnessReachable, bool? peerHostReachable, bool? peerAgentAlive, bool peerDown, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (PeerAlive) return;
            LastProbeRoundUtc = nowUtc;
            PeerProbeDone = true;
            ProbeRoundSeq++;
            if (witnessReachable is bool w)
            {
                WitnessReachable = w;
                // 衰减式计数（Hyper-V 矩阵实测教训）：瞬断只衰减一格，持续不可达 3 个检查窗内归零
                if (w) WitnessOkCount++;
                else WitnessOkCount = Math.Max(0, WitnessOkCount - 1);
                // 不可达侧对称计数：一次丢包不隔离，连续满确认数才隔离
                WitnessFailStreak = w ? 0 : WitnessFailStreak + 1;
            }
            PeerHostReachable = peerHostReachable;
            PeerAgentAlive = peerAgentAlive;
            PeerDownStreak = peerDown ? PeerDownStreak + 1 : 0;
        }
    }

    /// <summary>
    /// 隔离恢复的防抖计数：连续 N 窗观测「对端在线或见证可达」才解除，任一窗失败清零。
    /// 对端仍判死时每轮探测的结论恰好计一次（按探测轮序号去重）——探测轮与节拍同为 2s 周期，若按节拍采样，
    /// 两个同频周期会混叠：见证通断交替时可能连采三次「通」而误判为稳定。对端心跳恢复后不再有探测轮，
    /// 那时唯一的事实在心跳里，按 2s 节拍计。
    /// </summary>
    internal void TrackIsolationRecovery(DateTime nowUtc)
    {
        lock (_lock)
        {
            if (!Isolated) return;
            if (!PeerAlive)
            {
                if (ProbeRoundSeq == LastIsolationEvalRound) return;
                LastIsolationEvalRound = ProbeRoundSeq;
            }
            else
            {
                if (nowUtc - LastIsolationEvalUtc < TimeSpan.FromMilliseconds(2000)) return;
                LastIsolationEvalUtc = nowUtc;
            }
            var healthy = PeerAlive || WitnessReachable == true;
            IsolationRecoveryOkCount = healthy ? IsolationRecoveryOkCount + 1 : 0;
        }
    }
}
