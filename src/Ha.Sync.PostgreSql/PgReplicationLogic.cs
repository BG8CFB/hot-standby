namespace Ha.Sync.PostgreSql;

/// <summary>备库的一次观测快照（纯数据，离线测试直接构造）。</summary>
internal sealed record PgStandbyView(
    bool InRecovery,
    /// <summary>pg_stat_wal_receiver.status；接收器进程不在时为空串。</summary>
    string ReceiverStatus,
    string? ReceiveLsn,
    string? ReplayLsn,
    /// <summary>pg_last_xact_replay_timestamp()（主库时钟上最后一条已回放事务的提交时间）；尚无回放事务为 null。</summary>
    DateTime? LastReplayUtc);

/// <summary>
/// 流复制状态的纯判定：备侧状态文案、接管新鲜度门控、追平判定、复制槽保留上限。不触库、不读时钟
/// （now 由调用方传入），全部可离线单测。
/// </summary>
internal static class PgReplicationLogic
{
    internal const string Streaming = "streaming";

    /// <summary>接收器是否「连上了、在收 WAL」：streaming，或 catchup（重连后回放积压、已连上在追）。
    /// 不含 startup：那是接收器每次重连尝试的一瞬，卡住的备库（槽被回收、口令错、pg_hba 拒绝）每 5s 就有一次，
    /// 把它当「在收」会在这一瞬把正要用来救它的种子当陈旧清掉、或让主侧跳过种子。</summary>
    internal static bool IsReceiving(string receiverStatus) =>
        IsStreaming(receiverStatus) || string.Equals(receiverStatus, "catchup", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否已追上进入稳定流复制（就绪判据；catchup 仍在追、不算持有完整副本）。</summary>
    internal static bool IsStreaming(string receiverStatus) =>
        string.Equals(receiverStatus, Streaming, StringComparison.OrdinalIgnoreCase);

    /// <summary>已回放全部已接收的 WAL（两侧位点相同；两侧都读不到也算相同——调用方已先行排除）。</summary>
    internal static bool FullyReplayed(string? receive, string? replay) =>
        string.Equals(receive ?? "", replay ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 备侧任务状态。自动回切门控要求全部任务 State=="CaughtUp"：只有「接收器 streaming 且已回放全部已接收 WAL」
    /// 才算追平；接收器没在流复制（主库不可达、认证被拒、WAL 被回收）或仍有未回放 WAL 都是 Syncing。
    /// LagSeconds：追平=0（主库空闲时不得把延迟报成无限增大）；未回放完=最后回放事务距今的秒数（估不出=null=未知）；
    /// 未连接=null。
    /// </summary>
    internal static (string State, int? LagSeconds, string Lag) EvaluateStandby(PgStandbyView v, DateTime now)
    {
        var replayText = v.ReplayLsn ?? "?";
        if (IsStreaming(v.ReceiverStatus) && FullyReplayed(v.ReceiveLsn, v.ReplayLsn))
            return ("CaughtUp", 0, $"已追平（streaming，回放至 {replayText}）");
        if (IsStreaming(v.ReceiverStatus))
        {
            var pending = Lsn.Diff(v.ReceiveLsn, v.ReplayLsn);
            var lag = ReplayLagSeconds(v.LastReplayUtc, now);
            return ("Syncing", lag,
                $"回放中：未回放 {Lsn.Describe(pending)}，回放延迟 {(lag is { } s ? s + "s" : "未知")}（streaming，回放至 {replayText}）");
        }
        var status = v.ReceiverStatus.Length > 0 ? v.ReceiverStatus : "接收器进程未启动";
        return ("Syncing", null, $"WAL 接收器未连接（{status}），回放至 {replayText}——通常是主库不可达、认证被拒或主库 pg_hba.conf 缺 replication 条目");
    }

    /// <summary>最后回放事务距 now 的秒数；没有回放事务或时钟倒挂时为 null。</summary>
    internal static int? ReplayLagSeconds(DateTime? lastReplayUtc, DateTime now) =>
        lastReplayUtc is { } t && now > t ? (int)(now - t).TotalSeconds : null;

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe 三值语义，备侧视角，全部本机可算——主死场景不依赖对端）：
    ///  - 接收器 streaming 且已回放全部已接收 WAL → 检测不可用（放行）：主死前未送达的量任何方案都不可知；
    ///  - 接收器 streaming 且有未回放 WAL → 滞后=最后回放事务距今秒数；估不出按「确定存在」阻断；
    ///  - 接收器不在 streaming：
    ///      · 仍有未回放 WAL → 确定陈旧，阻断（链路已断，中继不会自己重放完）；
    ///      · 已回放全部已接收 WAL → 副本可能陈旧的时长 = 距「最近一次与主库同步」的时间（本机最后观测到 streaming
    ///        的时刻与最后回放事务时间取较晚者）。主库刚死几秒就接管时这个值很小、由引擎按 MaxReplicaLagSec 放行；
    ///        断连数小时的备库则会超过阈值被阻断。完全没有同步时间可参考时按不可检测处理（放行）。
    /// </summary>
    internal static (TimeSpan? Lag, string? BlockReason) EvaluateLagGate(PgStandbyView v, DateTime? lastStreamingSeenUtc, DateTime now)
    {
        if (!v.InRecovery) return (null, null); // 不是备库：门控无意义
        var fullyReplayed = FullyReplayed(v.ReceiveLsn, v.ReplayLsn);
        var pending = Lsn.Diff(v.ReceiveLsn, v.ReplayLsn);
        if (IsStreaming(v.ReceiverStatus))
        {
            if (fullyReplayed) return (null, null);
            var lag = ReplayLagSeconds(v.LastReplayUtc, now);
            return lag is { } s ? (TimeSpan.FromSeconds(s), null)
                : (null, $"存在未回放 WAL（{Lsn.Describe(pending)}）且无回放时间戳可估滞后——副本确定陈旧");
        }

        if (!fullyReplayed)
            return (null, $"WAL 接收器未连接（{ReceiverName(v.ReceiverStatus)}）且仍有 {Lsn.Describe(pending)} 未回放——副本确定陈旧");

        var contact = latest(lastStreamingSeenUtc, v.LastReplayUtc);
        if (contact is null) return (null, null);
        var since = now - contact.Value;
        return since > TimeSpan.Zero ? (since, null) : (null, null);
    }

    private static DateTime? latest(DateTime? a, DateTime? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a > b ? a : b;
    }

    private static string ReceiverName(string status) => status.Length > 0 ? status : "接收器进程未启动";

    /// <summary>
    /// 追平判定：备库回放位点已到达本轮开始时的主库写位点（target），且已回放全部已接收 WAL。
    /// 与「主库当前位点严格相等」的区别：持续有写入的库两次查询之间总有新提交，严格相等几乎碰不到；
    /// 以一个固定目标 + 已接收全部回放为准，切换时刻在途的那点 WAL 由冻结/排空阶段收尾。
    /// target 为 null（主库不可达）时只看已接收 vs 已回放。
    /// </summary>
    internal static bool IsCaughtUp(string? receive, string? replay, string? target)
    {
        if (!FullyReplayed(receive, replay)) return false;
        var reached = Lsn.Parse(replay);
        var goal = Lsn.Parse(target);
        return reached is { } r && (goal is null || r >= goal.Value);
    }

    /// <summary>复制槽保留 WAL 上限的自动取值：数据目录所在卷容量的 20%，夹在 2GB~200GB——小盘不至于被保留的 WAL
    /// 写满，大盘不至于一次短暂离线就迫使备机全量重种子。卷容量未知时用 10GB。</summary>
    internal const long DefaultSlotKeepLimitMb = 10 * 1024;
    internal const long SlotKeepLimitMinMb = 2 * 1024;
    internal const long SlotKeepLimitMaxMb = 200L * 1024;

    internal static long AutoSlotKeepLimitMb(long? volumeBytes)
    {
        if (volumeBytes is null || volumeBytes <= 0) return DefaultSlotKeepLimitMb;
        var mb = volumeBytes.Value / (1024 * 1024) / 5;
        return Math.Min(Math.Max(mb, SlotKeepLimitMinMb), SlotKeepLimitMaxMb);
    }

    /// <summary>任务设置 → 保留上限（MB）：空/auto/0=按卷容量自动；-1=不限制；否则按解析值（非法按自动）。</summary>
    internal static long ResolveSlotKeepLimitMb(string? setting, long? volumeBytes)
    {
        var t = (setting ?? "").Trim();
        if (t == "-1") return -1;
        if (t.Length == 0 || t.Equals("auto", StringComparison.OrdinalIgnoreCase) || t == "0") return AutoSlotKeepLimitMb(volumeBytes);
        return PgSize.ParseMb(t) is { } mb && mb >= 16 ? mb : AutoSlotKeepLimitMb(volumeBytes);
    }

    /// <summary>闲置复制槽当前保留的 WAL（MB）。没有 restart_lsn（从未被消费过）或位点读不出返回 null。</summary>
    internal static long? RetainedWalMb(string? restartLsn, string? currentLsn)
    {
        var diff = Lsn.Diff(currentLsn, restartLsn);
        return diff is { } d ? (long)(d / (1024 * 1024)) : null;
    }
}
