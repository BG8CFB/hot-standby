using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// 角色切换：升主（PromoteAsync）与降级（DemoteAsync）。
/// 顺序背景：自动回切/计划内倒换是「备先升主，旧主观测到对端心跳后才降级」，两步之间 VIP 仍在旧主、
/// 旧主可写——这几百毫秒到数秒的事务只存在于旧主。降级重挂必须先回答「本机有没有新主没有的数据」，
/// 回答不了（连不上新主）就等，绝不能先挂上再说。
/// </summary>
public sealed partial class MySqlSyncProvider
{
    /// <summary>「新主暂不可达」的待裁决重试间隔（监视循环节流）。internal 可写仅供测试收紧。</summary>
    internal static TimeSpan HoldRetryInterval = TimeSpan.FromSeconds(30);

    private const string HoldKindAwaitCheck = "await-check";
    private const string HoldKindDiverged = "diverged";

    /// <summary>分叉裁决的入口语境（文案用）：活体降级 vs 崩溃/重启后归队。两者走同一道裁决。</summary>
    private const string DemoteContext = "降级";
    private const string RejoinContext = "归队";

    /// <summary>备升主：停复制 → 清复制元数据 → 记录 GTID 基线 → 开写。幂等（未配置复制时停/复位步骤跳过）。</summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        try
        {
            var ct = CancellationToken.None;
            await using var admin = await OpenAdmin(s, ct);
            await StopAndResetReplicaAsync(admin, ct);

            // 基线在开放写入之前取：此刻本机刚停止作为副本，gtid_executed 里已有的事务全部视为
            // 「已被对端收下或历史遗留」；之后的写入是本机作为主的合法产出，由对端负责接收。
            var baseWarn = await CaptureBaselineAsync(admin, job.Id, ct);

            lock (_lock)
            {
                st.ReplicaAttachedUtc = null; // 升主=停止并清除复制，就绪信号失效（幂等重入安全）
                st.HoldReason = null;
                st.HoldAwaitCheck = false;
                st.HoldNewPrimaryAddress = null;
                st.AwaitingReseedReason = null;
                st.SwitchoverFrozen = false; // 升主后实例可写：计划内切换的冻结到此为止
                st.SeedNote = null;
                st.SeedPushFailures = 0;
                st.PeerUnhealthySeen = 0;
            }
            DeleteQuietly(Path.Combine(SeedDir(), HoldMarkerName(job.Id)));

            await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
            // 备机期间写进 my.ini 的只读要撤掉：本机重启后是主，实例必须可写
            var roWarn = MySqlConfigFile.TryPersistOptions(admin, s.BinDir, ct, ("read_only", null), ("super_read_only", null));

            // 方向翻转防护（Hyper-V 矩阵实测缺陷）：新主必须自带复制账号——原主降级重挂时靠它认证。
            // 在解除只读之后执行：super_read_only 下 CREATE USER 会报错。账号本来可用时不做任何改动；
            // 失败降级为告警不阻断升主。
            try { await EnsureReplicationUserAsync(admin, s, ct); }
            catch (Exception ex)
            {
                EventSink.Warn($"任务 {job.Id} 升主时确保复制账号失败（降级重挂可能认证失败，将按退避重试）: {ex.Message}");
            }

            lock (_lock) st.Role = NodeRole.Primary;
            SetStatus(st, "CaughtUp", lag: "已提升为主库");
            AppendNotes(st, new List<string?> { baseWarn, roWarn }.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList());
            return null;
        }
        catch (MySqlException ex) { return Fail(st, $"升主失败: {DescribeMySqlError(ex)}"); }
        catch (Exception ex) { return Fail(st, $"升主失败: {ex.Message}"); }
    }

    /// <summary>
    /// 原主降级：立即只读 → 断开并清除旧复制 → 判定能否安全重挂。幂等。
    /// GTID 新主：比对本机与新主的 gtid_executed，本机有基线之后新增、新主没有的事务即分叉——保持只读、
    /// 不挂载、发 ERROR 事件并给出人工处理指引（GTID 自动定位只补本机缺的，本机多出的会原地滞留，
    /// 下次回切重新浮现）。位点新主：没有种子坐标无从挂起（取当前位点会永久缺失接管窗口的事务），
    /// 进入等待全量重种子。新主 MySQL 连不上：先挂起，等它可达再做比对，不先挂上再说。
    /// </summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        var ct = CancellationToken.None;
        try
        {
            if (string.IsNullOrWhiteSpace(newPrimaryAddress))
                return Fail(st, "降级失败：未提供新主地址");

            await using var admin = await OpenAdmin(s, ct);
            lock (_lock)
            {
                st.ReplicaAttachedUtc = null; // 旧复制链即将断开清除，重新挂载成功前不算就绪
                st.SwitchoverFrozen = false; // 从此是只读副本：只读出自备机身份，不再是切换期的冻结
            }
            await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); // 杜绝双写
            await StopAndResetReplicaAsync(admin, ct);
            ClearAwaitingReseed(st);

            return await ResolveDemotionAsync(job.Id, s, st, admin, newPrimaryAddress.Trim(), DemoteContext, firstAttempt: true, ct);
        }
        catch (MySqlException ex) { return Fail(st, $"降级失败: {DescribeMySqlError(ex)}"); }
        catch (Exception ex) { return Fail(st, $"降级失败: {ex.Message}"); }
    }

    /// <summary>本机以备机身份面对新主的数据面裁决——活体降级、崩溃/重启后归队的直连、待裁决的重试共用这一道。
    /// 前提：本机已只读且复制配置已清除。返回 null=已安全重挂（或已进入无需人工的等待重种子）；
    /// 非 null=给人看的原因（待比对 / 分叉待裁决）。context 是入口语境（「降级」/「归队」），只影响文案。</summary>
    private async Task<string?> ResolveDemotionAsync(
        string jobId, MySqlJobSettings s, JobState st, MySqlAdminClient admin, string newPrimary, string context, bool firstAttempt, CancellationToken ct)
    {
        bool gtid;
        string newPrimarySet;
        var localSet = "";
        try
        {
            await using var peer = await MySqlAdminClient.OpenAsync(newPrimary, s.PeerPort, s.AdminUser, s.RootPassword, ct);
            gtid = await peer.IsGtidEnabledAsync(ct);
            newPrimarySet = gtid ? await peer.GetGtidExecutedAsync(ct) : "";
            if (gtid) localSet = await admin.GetGtidExecutedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 连不上新主：无法判断本机数据是否超前，不能先挂载。挂起等新主可达后重做本裁决（监视循环
            // 每 30s 重试），期间对端不会自动重种子（标记文件）。
            var reason = $"新主 {newPrimary}:{s.PeerPort} 的 MySQL 暂不可达（{DescribeException(ex)}），未能比对本机与新主的数据，"
                + "暂不挂载复制；本机已保持只读，新主可达后自动继续";
            EnterHold(st, jobId, reason, HoldKindAwaitCheck, newPrimary);
            lock (_lock) st.Role = NodeRole.Standby;
            if (firstAttempt)
            {
                SetStatus(st, "Idle", lag: reason);
                EventSink.Warn($"任务 {jobId} {context}待完成: {reason}");
            }
            return reason;
        }

        if (!gtid)
        {
            var reason = "新主未开启 GTID（binlog 位点模式）：位点复制只传递坐标之后的事件，取新主「当前位点」挂载会让本机"
                + "永久缺失接管窗口内的事务却显示已追平。本机已停止复制并保持只读，等待新主推送全量种子后按种子坐标挂载。"
                + "注意：接管窗口内若有人写入了本机，这部分数据不会被保留。";
            ClearHold(st, jobId);
            EnterAwaitingReseed(st, jobId, reason);
            lock (_lock) st.Role = NodeRole.Standby;
            SetStatus(st, "Idle", lag: reason);
            EventSink.Warn($"任务 {jobId} {context}进入全量重种子: {reason}");
            return null;
        }

        string? baseline = null;
        try
        {
            if (File.Exists(GtidBaselinePath(jobId)))
                baseline = (await FileCompat.ReadAllTextAsync(GtidBaselinePath(jobId), ct)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 基线读不出来就不做豁免：宁可多报一次分叉，不可漏报
        }

        var localOnly = LocalOnlySinceBaseline(localSet, newPrimarySet, baseline);
        if (localOnly.Count > 0)
        {
            var cause = context == RejoinContext
                ? "多为「本机宕机前已提交、尚未送达对端」或「对端接管后仍有写入落到本机」，也可能是强制接管后两边各自写过"
                : "多为「对端升主之后、本机降级之前」写入本机，或强制接管后两边各自写过";
            var reason = $"{context}检测到数据分叉：本机存在新主没有的事务（GTID " + SqlText.DescribeGtidDifference(localOnly) + "），"
                + cause + "。GTID 自动定位不会清除它们，"
                + "直接挂载会让这些写入滞留本机、下次回切重新浮现。本机已保持只读且未挂载复制，等待人工裁决："
                + "① 保留本机数据——停掉对端后在本机执行「选择数据源」（对端数据将被本机覆盖）；"
                + "② 放弃本机这部分写入——在新主对该任务执行「完全镜像」（本机数据将被新主全量覆盖）。裁决前新主不会自动重种子。";
            EnterHold(st, jobId, reason, HoldKindDiverged, newPrimary);
            lock (_lock) st.Role = NodeRole.Standby;
            return Fail(st, reason); // ERROR 事件 + 状态 Error
        }

        // 没有分叉：按 GTID 自动定位挂到新主
        ClearHold(st, jobId);
        var err = await AttachReplicationAsync(admin, s, newPrimary, ct);
        if (err is null) err = await WaitReplicaHealthyAsync(admin, ReplicaHandshakeWindow, ct);
        lock (_lock)
        {
            st.Role = NodeRole.Standby;
            st.ReplicaAttachedUtc = err is null ? DateTime.UtcNow : null; // 就绪=IO 与 SQL 都在跑且无错误（上方等待窗确认）
        }
        if (err is not null) return Fail(st, err);
        // 健康副本 = 本机持有完整副本：回置已完成标记（待裁决路径进来的节点标记已清；不回置会被当成
        // 「从未种子过」，下次遇到无复制配置时不再走这道裁决，校验也会误要求 mysql.exe）
        MarkInitialSyncDone(st, jobId);
        SetStatus(st, "Syncing", lag: $"已指向新主 {newPrimary}，追赶中");
        return null;
    }

    /// <summary>本机有而新主没有的事务，扣掉基线快照里已有的部分。</summary>
    internal static IReadOnlyList<(string Sid, SqlText.GtidInterval Interval)> LocalOnlySinceBaseline(
        string? localSet, string newPrimarySet, string? baselineSet)
    {
        var localOnly = SqlText.GtidDifference(localSet, newPrimarySet);
        if (localOnly.Count == 0 || string.IsNullOrWhiteSpace(baselineSet)) return localOnly;
        return SqlText.GtidDifference(SqlText.ToGtidSet(localOnly), baselineSet);
    }

    // ---- 待裁决（hold）状态 ----

    /// <summary>进入待裁决：已完成标记回撤（人工选择后的种子到达时本机才肯导入）、就绪清除、写对端可见的
    /// 标记文件（主侧探测到就不跳过自动重种子）。kind=await-check 时监视循环会自动重试裁决；
    /// kind=diverged 只有人工选择能解除：新主执行「完全镜像」时强制路径会删掉本机的标记并重推种子，
    /// 本机见到标记消失即转入等待重种子，种子导入成功后重新就绪。</summary>
    private void EnterHold(JobState st, string jobId, string reason, string kind, string newPrimaryAddress)
    {
        lock (_lock)
        {
            st.HoldReason = reason;
            st.HoldAwaitCheck = kind == HoldKindAwaitCheck;
            st.HoldNewPrimaryAddress = newPrimaryAddress;
            st.HoldLastAttemptUtc = DateTime.UtcNow;
            st.ReplicaAttachedUtc = null;
            st.AwaitingReseedReason = null;
        }
        // 标记里带上类型 / 新主地址 / 原因：服务重启后内存态丢失，启动时据此原样恢复待裁决
        WriteMarker(HoldMarkerPath(jobId), kind, newPrimaryAddress, reason);
        ClearInitialSyncDone(st, jobId);
    }

    private void ClearHold(JobState st, string jobId)
    {
        lock (_lock)
        {
            st.HoldReason = null;
            st.HoldAwaitCheck = false;
            st.HoldNewPrimaryAddress = null;
        }
        DeleteQuietly(HoldMarkerPath(jobId));
    }

    /// <summary>服务重启后的待裁决恢复：内存里没有待裁决、磁盘上有标记文件，说明上个进程周期停在待裁决
    ///（主侧据这个标记不自动重种子）。不恢复的话界面会把它显示成「全新备机等待初始数据」，await-check
    /// 的自动重试也不会再发生。返回 true=发生了恢复。</summary>
    private bool RestoreHoldFromMarker(JobState st, string jobId)
    {
        lock (_lock)
        {
            if (st.HoldReason is not null || !File.Exists(HoldMarkerPath(jobId))) return false;
        }
        var lines = ReadMarkerLines(HoldMarkerPath(jobId));
        var kind = lines is { Count: >= 3 } ? lines[0] : HoldKindDiverged;
        var address = lines is { Count: >= 3 } ? lines[1] : null;
        var reason = lines is { Count: >= 3 } ? lines[2]
            : "本机处于数据分叉待人工裁决（服务重启前进入）。请在新主对该任务执行「完全镜像」或在本机执行「选择数据源」";
        lock (_lock)
        {
            st.HoldReason = reason;
            st.HoldAwaitCheck = kind == HoldKindAwaitCheck;
            st.HoldNewPrimaryAddress = address;
            st.HoldLastAttemptUtc = DateTime.MinValue;
            st.ReplicaAttachedUtc = null;
            st.AwaitingReseedReason = null;
        }
        ClearInitialSyncDone(st, jobId);
        EventSink.Warn($"任务 {jobId} 待裁决状态已从标记文件恢复: {reason}");
        return true;
    }

    /// <summary>本机仍在待裁决，但标记文件已不在：只有一种来源——人工在新主上执行了「完全镜像」，其强制
    /// 路径删掉了本机的标记。把状态如实转成「等待重种子」（仍然未就绪），种子导入成功后才重新就绪；
    /// 否则界面会一直显示「等待人工裁决」而人已经裁决过了。返回 true=发生了转换。</summary>
    private bool ReconcileHoldMarker(JobState st, string jobId)
    {
        lock (_lock)
        {
            if (st.HoldReason is null || File.Exists(Path.Combine(SeedDir(), HoldMarkerName(jobId)))) return false;
        }
        var wasDiverged = !st.HoldAwaitCheck;
        lock (_lock)
        {
            st.HoldReason = null;
            st.HoldAwaitCheck = false;
            st.HoldNewPrimaryAddress = null;
        }
        EnterAwaitingReseed(st, jobId, wasDiverged
            ? "人工已裁决放弃本机这部分写入（新主执行了完全镜像），等待新主推送全量种子后重新挂载"
            : "新主已执行完全镜像，等待新主推送全量种子后重新挂载");
        EventSink.Info($"任务 {jobId} 待裁决标记已被人工裁决（完全镜像）清除，转入等待全量重种子");
        return true;
    }

    /// <summary>await-check 的重试（监视循环每 30s）：新主可达后重做裁决——分叉则转为待人工裁决，
    /// 位点模式转入等待重种子，无分叉则挂载。连不上则继续等。</summary>
    private async Task TryResolveHoldAsync(string jobId, MySqlJobSettings s, JobState st, MySqlAdminClient admin, CancellationToken ct)
    {
        string? target;
        lock (_lock)
        {
            if (st.HoldReason is null || !st.HoldAwaitCheck) return;
            if (DateTime.UtcNow - st.HoldLastAttemptUtc < HoldRetryInterval) return;
            st.HoldLastAttemptUtc = DateTime.UtcNow;
            target = st.HoldNewPrimaryAddress;
        }
        if (string.IsNullOrWhiteSpace(target)) return;

        var err = await ResolveDemotionAsync(jobId, s, st, admin, target!, DemoteContext, firstAttempt: false, ct);
        if (err is null)
        {
            bool reattached;
            lock (_lock) reattached = st.HoldReason is null && st.AwaitingReseedReason is null;
            EventSink.Info(reattached
                ? $"任务 {jobId} 新主已可达，分叉比对通过，已重新挂载复制"
                : $"任务 {jobId} 新主已可达：比对已做完，按结果转入等待全量重种子");
        }
    }

    // ---- GTID 基线 ----

    /// <summary>把本机当前 gtid_executed 落盘为分叉检测的基线。返回 null=成功；非空=写盘失败提示（不阻断）。</summary>
    private static async Task<string?> CaptureBaselineAsync(MySqlAdminClient admin, string jobId, CancellationToken ct)
    {
        try
        {
            var set = await admin.GetGtidExecutedAsync(ct);
            var path = GtidBaselinePath(jobId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, set);
            FileCompat.MoveWithOverwrite(tmp, path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MySqlException)
        {
            return $"GTID 基线记录失败（{ex.Message}）：本机下次降级时分叉检测无法区分历史事务，可能误报待裁决";
        }
    }

    private static async Task<string?> CaptureBaselineIfMissingAsync(MySqlAdminClient admin, string jobId, CancellationToken ct) =>
        File.Exists(GtidBaselinePath(jobId)) ? null : await CaptureBaselineAsync(admin, jobId, ct);

    private static string DescribeException(Exception ex) =>
        ex is MySqlException me ? DescribeMySqlError(me) : $"{ex.GetType().Name}: {ex.Message}";
}
