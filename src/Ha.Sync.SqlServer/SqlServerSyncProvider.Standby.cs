using System.Diagnostics;
using System.Globalization;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 备侧后台循环与本机库状态：核对库不可写 → 按序重放 → 写对端状态 → 清理。
/// 不变量：本节点是备角色时，受保护的库必须处于不可写状态（还原态或只读）。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    private async Task StandbyLoopAsync(JobRuntime rt, CancellationToken ct)
    {
        var job = rt.Def;
        var retention = TimeSpan.FromHours(CfgInt(job, SettingsKeys.RetentionHours, DefaultRetentionHours, 1, 24 * 30));
        var lagWarnSec = CfgInt(job, SettingsKeys.LagWarnSec, DefaultLagWarnSec, 1, 24 * 3600);
        var taskDir = EnsureTaskDir(job, rt);
        var nextDbStateCheck = DateTime.MinValue;
        var wasReseeding = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var flagPath = Path.Combine(taskDir, BackupLayout.ReseedingFlagFileName);
                var reseeding = File.Exists(flagPath);
                if (reseeding && ReseedingFlagIsStale(flagPath, DateTime.UtcNow))
                {
                    // 上一轮种子没收干净的标志（对端还原阶段被服务停止取消、删除对端文件失败）会让本机永远暂停应用，
                    // 而状态文件还报「健康」。标志带置位时刻：过期的视为残留，摘掉后照常应用
                    var setAt = ReadTextSafe(flagPath) ?? "?";
                    TryDeleteFile(flagPath);
                    reseeding = false;
                    EventSink.Warn($"任务 [{job.Name}] 的重新种子标志已过期（置位于 {setAt}），按残留处理并清除，本机恢复应用日志。"
                        + "若主节点确有种子在途，它会重新置位");
                }
                if (wasReseeding && !reseeding) nextDbStateCheck = DateTime.MinValue; // 种子刚结束：立刻重新核对库状态
                wasReseeding = reseeding;
                // 核对库状态与重放日志都在数据库操作互斥量内：接管前追赶（CatchUpAsync）与本循环并发对同一库发 RESTORE LOG
                // 会各取到同一个「下一个文件」，一条成功、另一条报错，计划内切换因此可能被误判「未追平」而取消
                await rt.DbGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (DateTime.UtcNow >= nextDbStateCheck)
                    {
                        // 首轮与每隔一段时间：核对本机库不可写（回归的旧主、被人工恢复的备库在这里被纠正）
                        nextDbStateCheck = DateTime.UtcNow + StandbyDbStateRefresh;
                        await EnsureStandbyNotWritableAsync(job, rt, taskDir, ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    SyncCursorWithMarker(rt, taskDir);

                    bool caughtUp;
                    if (reseeding)
                    {
                        // 主侧清旧链与还原种子之间有窗口：这时重放会把旧链文件应用到新种子上，暂停。
                        // 如实报告 reseeding（而不是健康）：主侧没有种子在途时据此发现这是残留标志
                        caughtUp = true;
                        lock (_gate)
                        {
                            rt.Status.State = "Syncing";
                            rt.Status.Lag = "主节点正在重新种子，本机暂停应用…";
                            rt.Status.LastError = null;
                            rt.Status.QueueDepth = 0;
                            rt.Status.LagSeconds = null;
                        }
                    }
                    else if (SnapshotCachedDbState(rt) is DbState.Online or DbState.ReadOnly)
                    {
                        // 本机库不在还原态（排空后只读降级的旧主、被人工恢复的备库）：不是可续接的副本，日志备份无处可应用，
                        // 逐个重放只会收获 3117。应用游标已在核对时作废、对端状态报 not_restoring，这里只如实说明在等重新种子
                        caughtUp = false;
                        lock (_gate)
                        {
                            rt.Status.State = "Idle";
                            rt.Status.Lag = "本机库不在还原态（只读/在线），无法应用日志备份，等待主节点重新种子";
                            rt.Status.LastError = null;
                            rt.Status.LagSeconds = null;
                            rt.Status.QueueDepth = ListLogBackups(taskDir, "", null).Count;
                        }
                    }
                    else
                    {
                        caughtUp = await ApplyPendingAsync(rt, null, ct, ignoreWatermark: false).ConfigureAwait(false);
                        var cursor = SnapshotLastApplied(rt);
                        var watermark = ReadWatermark(taskDir);
                        var pending = ListLogBackups(taskDir, cursor, watermark);
                        // LagSeconds 口径（备侧端到端滞后）：有积压时取「积压队头文件的生成年龄」（滞后的诚实下界）；
                        // 追平后取「最后应用文件的生成年龄」——主侧每 interval 秒必产出新 .trn（空事务也产文件），
                        // 因此追平态下该值正常应≈备份间隔+轮询间隔，持续增大即代表链路断了（主死/网断/推送停）
                        var lagSec = pending.Count > 0 ? AgeOf(pending[0]) : (cursor.Length > 0 ? AgeOf(cursor) : null);
                        lock (_gate)
                        {
                            rt.Status.LastError = null;
                            rt.Status.LagSeconds = lagSec;
                            rt.Status.QueueDepth = pending.Count;
                            if (caughtUp)
                            {
                                rt.Status.State = "CaughtUp";
                                rt.Status.Lag = "已追平";
                                rt.Status.LastSyncUtc = DateTime.UtcNow;
                            }
                            else
                            {
                                rt.Status.State = "Syncing";
                            }
                        }
                        ReportForeignFiles(job, rt, taskDir, watermark);
                        // 备侧：只清已应用过的；未应用的日志是还可能用上的数据，不按时间清。
                        // 主侧种子在途（重新种子标志还在）时不动种子类文件：跨保留期的续传素材正在被用
                        CleanupTaskDir(taskDir, retention, name => string.CompareOrdinal(name, cursor) <= 0,
                            seedInFlight: File.Exists(flagPath));
                    }
                    WritePeerState(rt, taskDir, reseeding ? PeerState.Health.Reseeding : StandbyHealth(rt, caughtUp), SnapshotChainBrokenReason(rt));
                }
                finally
                {
                    rt.DbGate.Release();
                }
                EmitLagWarnIfNeeded(job, rt, lagWarnSec);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HandleStandbyLoopFailure(job, rt, taskDir, ex);
            }

            try { await Task.Delay(StandbyPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>重新种子标志的有效期：标志带置位时刻，超过它就视为上一轮种子留下的残留（正常一轮「清旧链 + 对端还原」远短于此）。</summary>
    internal static TimeSpan ReseedingFlagMaxAge = TimeSpan.FromHours(2);

    /// <summary>
    /// 重新种子标志是否过期。标志内容是置位时刻（UTC，O 格式）；解析不了时退回看文件修改时间；
    /// 两个时间都拿不到按未过期处理（保守：多等一轮有效期，不与应用中的种子还原撞车）。
    /// </summary>
    internal static bool ReseedingFlagIsStale(string flagPath, DateTime nowUtc)
    {
        DateTime? setUtc = null;
        var text = ReadTextSafe(flagPath);
        if (text is not null && DateTime.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            setUtc = parsed.ToUniversalTime();
        if (setUtc is null)
        {
            try { setUtc = File.GetLastWriteTimeUtc(flagPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return setUtc is { } at && nowUtc - at > ReseedingFlagMaxAge;
    }

    /// <summary>
    /// 备侧对主侧报告的健康状况：链断或库不在还原态 → 必须重新种子；从未应用过且库不在还原态/不存在 → 没有副本；
    /// 本机 SQL 实例查不到库状态时沿用上一次的结论（不因为探测失败就报「没有副本」触发全量重推）。
    /// </summary>
    private PeerState.Health StandbyHealth(JobRuntime rt, bool caughtUp)
    {
        lock (_gate)
        {
            if (rt.ChainBroken) return PeerState.Health.Broken;
            var dbState = rt.CachedDbState;
            if (dbState is DbState.Online or DbState.ReadOnly) return PeerState.Health.NotRestoring;
            if (dbState is DbState.Missing) return PeerState.Health.Absent;
            if (rt.LastAppliedFile.Length == 0)
            {
                // 没有应用游标：库在还原态或状态未知 = 沿用盘上/上次的结论（主侧种子刚还原时写的是 seeded）
                if (dbState is DbState.Restoring || dbState is null)
                    return rt.LastHealth == PeerState.Health.Unknown ? PeerState.Health.Seeded : rt.LastHealth;
                return PeerState.Health.Absent; // 库不存在或处于 ONLINE/只读：没有可用副本
            }
            return caughtUp ? PeerState.Health.CaughtUp : PeerState.Health.CatchingUp;
        }
    }

    private string SnapshotChainBrokenReason(JobRuntime rt)
    {
        lock (_gate) return rt.ChainBrokenReason;
    }

    private DbState? SnapshotCachedDbState(JobRuntime rt)
    {
        lock (_gate) return rt.CachedDbState;
    }

    /// <summary>备侧循环失败处理：断链类降标记并给针对性提示；瞬时错误只记状态，下一轮（2s）自动重试。</summary>
    private void HandleStandbyLoopFailure(SyncJobDefinition job, JobRuntime rt, string taskDir, Exception ex)
    {
        try
        {
            if (ex is SqlServerError sqlError)
            {
                var kind = SqlFailure.ClassifyLogRestore(sqlError);
                // 4305=日志对不上（断洞）；4214=缺日志基准 → 只有确需重种子的损伤才降标记并持久化；
                // 瞬时异常（网络抖动/主侧重启）保持原标记，避免抖动被放大成全量重灌
                if (SqlFailure.NeedsReseed(kind))
                {
                    MarkChainBroken(job, rt, sqlError);
                    EmitChainGapHint(job, rt, sqlError);
                }
                lock (_gate)
                {
                    rt.Status.State = "Error";
                    rt.Status.LastError = SafeMessage(sqlError);
                }
            }
            else
            {
                lock (_gate)
                {
                    rt.Status.State = "Error";
                    rt.Status.LastError = SafeMessage(ex);
                }
            }
            WritePeerState(rt, taskDir, StandbyHealth(rt, false), SnapshotChainBrokenReason(rt));
            EmitErrorPeriodically(job, rt);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 失败处理自身出错不影响下一轮重试 */ }
    }

    /// <summary>
    /// 目录里有、但主侧从未推送过的日志文件（文件名在推送水位之外）：不动它们，只在状态与事件里提示。
    /// 正常运行时这里应为 0——出现即说明有人往目录里放了文件，或主侧推送水位长期没更新。
    /// </summary>
    private void ReportForeignFiles(SyncJobDefinition job, JobRuntime rt, string taskDir, string watermark)
    {
        if (watermark.Length == 0) return; // 没有水位时按时间上界判断，这里不重复报
        var foreign = ListLogBackups(taskDir, watermark, null).Count;
        if (foreign == 0) return;
        bool emit;
        lock (_gate)
        {
            emit = DateTime.UtcNow - rt.LastForeignFilesWarnUtc >= EventEmitInterval;
            if (emit) rt.LastForeignFilesWarnUtc = DateTime.UtcNow;
        }
        if (emit)
            EventSink.Warn($"任务 [{job.Name}] 的备份目录 {taskDir} 里有 {foreign} 个不在主侧推送范围内的日志文件（文件名排在推送水位 {watermark} 之后）："
                + "它们不是主侧推送的，本机不会应用、应用游标不受影响。请核对这些文件的来源（人工拷入/残留），确认无用后手工删除");
    }

    /// <summary>日志链断裂的针对性提示（限频 5 分钟）：4305 最常见的原因是主库上同时存在其它日志备份。</summary>
    private void EmitChainGapHint(SyncJobDefinition job, JobRuntime rt, SqlServerError error)
    {
        bool emit;
        lock (_gate)
        {
            emit = DateTime.UtcNow - rt.LastErrorEmitUtc >= EventEmitInterval;
            if (emit) rt.LastErrorEmitUtc = DateTime.UtcNow;
        }
        if (!emit) return;
        EventSink.Error($"任务 [{job.Name}] 日志链断裂（{SafeMessage(error)}）。常见原因："
            + "① 主库上同时存在其它日志备份（维护计划/第三方备份软件/手工 BACKUP LOG），它截断了同一段事务日志；"
            + "② 主库被切换过恢复模式或被还原过；③ 备份目录里的日志文件被人为删除或磁盘损坏。"
            + "本机已标记需要重新种子，主节点会自动重新推送全量种子；若反复出现，请先停用针对同一数据库的其它日志备份再重新种子");
    }

    /// <summary>
    /// 备侧按序应用未处理的 .trn（RESTORE LOG WITH NORECOVERY）。
    /// budget=null 表示不限时；返回 true 表示已无可应用文件。
    /// 上界：常态重放只到主侧声明的推送水位（ignoreWatermark=false）；接管前追赶不受水位限制（目录里有的都是已完整落盘的）。
    /// 4326/4325（本段日志已应用过，重启/重复推送后常见）→ 跳过并推进游标（幂等）；
    /// 3241/3254/3287/3203/3154（残缺、垃圾、空、别的库的备份）→ 隔离后继续——卡在坏文件上会让接管时到不了 WITH RECOVERY；
    /// 3201+2（文件已不在）→ 跳过；4305（对不上号/断洞）→ 原样抛出，由上层标记重新种子；
    /// 其余（被占用、库不在还原态等）→ 本轮停止，下一轮重试。
    /// </summary>
    private async Task<bool> ApplyPendingAsync(JobRuntime rt, TimeSpan? budget, CancellationToken ct, bool ignoreWatermark)
    {
        var job = rt.Def;
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);
        var taskDir = TaskDirOf(job);
        var dbq = SqlText.QuoteIdentifier(db);
        var stopwatch = budget is null ? null : Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (stopwatch is not null && stopwatch.Elapsed >= budget)
                return false; // 预算耗尽，仍有剩余

            var cursor = SnapshotLastApplied(rt);
            string? upperBound = null;
            if (!ignoreWatermark)
            {
                upperBound = ReadWatermark(taskDir);
                // 尚无推送水位（升级后首轮、水位文件损坏）：退化为时间上界——文件名时间戳不得晚于「现在 + 5 分钟」
                if (upperBound.Length == 0) upperBound = LogBackupFile.Name(DateTime.UtcNow.AddMinutes(5));
            }
            var pending = ListLogBackups(taskDir, cursor, upperBound);
            if (pending.Count == 0)
                return true;
            var next = pending[0];

            lock (_gate)
            {
                rt.Status.Lag = $"落后 {pending.Count} 个文件（应用 {next}）";
                rt.Status.QueueDepth = pending.Count;
            }

            try
            {
                await Sql.ExecAsync(target, cs,
                    $"RESTORE LOG {dbq} FROM DISK={SqlText.QuotePath(Path.Combine(taskDir, next))} WITH NORECOVERY",
                    ct).ConfigureAwait(false);
            }
            catch (SqlServerError err)
            {
                var kind = SqlFailure.ClassifyLogRestore(err);
                switch (kind)
                {
                    case SqlFailureKind.AlreadyApplied:
                        break; // 已应用过：跳过（幂等），游标照常推进
                    case SqlFailureKind.UnusableBackup:
                        QuarantinePendingFile(job, rt, taskDir, next, err);
                        break;
                    case SqlFailureKind.MissingFile:
                        break; // 列出之后被清掉了：跳过
                    default:
                        throw; // 断洞 / 缺基准 / 被占用 / 库不在还原态：交给上层
                }
            }

            AdvanceAppliedCursor(rt, taskDir, next);
            lock (_gate) rt.Status.LastSyncUtc = DateTime.UtcNow;
        }
    }

    /// <summary>无法应用的备份文件移入隔离目录（移动失败就改名让出原文件名），并告警。</summary>
    private void QuarantinePendingFile(SyncJobDefinition job, JobRuntime rt, string taskDir, string fileName, SqlServerError error)
    {
        var path = Path.Combine(taskDir, fileName);
        var dest = MoveToQuarantine(taskDir, path);
        string detail;
        if (dest is null)
        {
            var renamed = path + ".bad";
            try { File.Move(path, renamed); detail = $"已改名为 {Path.GetFileName(renamed)}"; }
            catch (IOException) { detail = "移动失败，文件保留原位（下一轮会再次尝试并再次跳过）"; }
            catch (UnauthorizedAccessException) { detail = "移动失败，文件保留原位（下一轮会再次尝试并再次跳过）"; }
        }
        else detail = $"已隔离到 {dest}";

        bool emit;
        lock (_gate)
        {
            emit = DateTime.UtcNow - rt.LastQuarantineWarnUtc >= EventEmitInterval;
            if (emit) rt.LastQuarantineWarnUtc = DateTime.UtcNow;
        }
        if (emit)
            EventSink.Error($"任务 [{job.Name}] 日志备份 {fileName} 无法应用（{SafeMessage(error)}），{detail}，已跳过。"
                + "如果它是日志链上的一环，下一个文件会报 4305 并触发自动重新种子；如果是外部拷入的文件则无影响。请核对来源");
    }

    /// <summary>
    /// 备角色启动时核对落盘的应用游标是否可信：文件名时间戳不得晚于「现在 + 5 分钟」，且不得超过主侧声明的推送水位。
    /// 不可信（目录里被放过伪造文件、或游标被人为改过）就回到空游标：已应用过的日志会被引擎以 4326 跳过，很快追回；
    /// 照单全收则此后所有真实日志都因文件名小于游标而永不应用。
    /// 本机自己声明的游标（降级时推到本机旧链末尾，见 AppliedMarkerLocalSource）不校验水位：未送达对端的日志本机库同样包含。
    /// </summary>
    private string SanitizeAppliedCursor(string taskDir, string marker)
    {
        if (marker.Length == 0) return "";
        string? why = null;
        if (LogBackupFile.TryGetTimestamp(marker, out var ts) && ts > DateTime.UtcNow.AddMinutes(5))
            why = "文件名时间戳在未来";
        else if (!AppliedMarkerIsLocal(taskDir))
        {
            var watermark = ReadWatermark(taskDir);
            if (watermark.Length > 0 && string.CompareOrdinal(marker, watermark) > 0)
                why = "超过了主侧声明的推送水位 " + watermark;
        }
        if (why is null) return marker;
        TryDeleteFile(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName));
        EventSink.Error($"本机应用游标 {marker} 不可信（{why}）：已重置，本机将按序重新核对日志备份（已应用过的会被引擎跳过）");
        return "";
    }

    // ---------- 本机库状态 ----------

    /// <summary>查本机受保护库的状态（缓存 30 秒）。实例不可达等查询失败返回 null。</summary>
    private async Task<DbState?> QueryDbStateAsync(SyncJobDefinition job, JobRuntime rt, bool force, CancellationToken ct)
    {
        if (!force)
        {
            DbState? cached;
            lock (_gate)
            {
                cached = rt.CachedDbState;
                if (cached is not null && DateTime.UtcNow - rt.DbStateCheckedUtc < StandbyDbStateRefresh) return cached;
            }
        }
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        try
        {
            var rows = await Sql.QueryAsync(TargetOf(instance), ConnectionStringOf(job, instance),
                $"SELECT state, is_read_only, state_desc FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(Cfg(job, SettingsKeys.Database))}",
                ct).ConfigureAwait(false);
            var state = DbStateOf(rows);
            lock (_gate)
            {
                rt.CachedDbState = state;
                rt.DbStateCheckedUtc = DateTime.UtcNow;
            }
            return state;
        }
        catch (SqlServerError)
        {
            return null;
        }
    }

    /// <summary>
    /// sys.databases 查询行 → 库状态。没有行=库不存在；is_read_only 为 True/1 视为只读。
    /// 状态优先看数值列 state（0=ONLINE，1=RESTORING，其余=其它）：文本列 state_desc 是否随实例语言本地化没有官方保证，
    /// 而备角色不变量、接管幂等、冻结判定全押在这个判定上。数值列拿不到（旧测试桩只给文本列）时退回按文本判定。
    /// </summary>
    internal static DbState DbStateOf(IReadOnlyList<Dictionary<string, string>> rows)
    {
        if (rows.Count == 0) return DbState.Missing;
        var row = rows[0];
        var codeText = row.TryGetValue("state", out var c) ? c.Trim() : "";
        var descText = row.TryGetValue("state_desc", out var s) ? s.Trim().ToUpperInvariant() : "";
        DbState state;
        if (int.TryParse(codeText, NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            state = code == 0 ? DbState.Online : code == 1 ? DbState.Restoring : DbState.Other;
        else if (descText == "RESTORING") state = DbState.Restoring;
        else if (descText == "ONLINE") state = DbState.Online;
        else state = DbState.Other;
        if (state == DbState.Online && (row.TryGetValue("is_read_only", out var r) ? r.Trim() : "") is "True" or "1")
            return DbState.ReadOnly;
        return state;
    }

    /// <summary>
    /// 备角色不变量：本机库必须不可写。库处于 ONLINE（可写或只读）说明本节点是崩溃后回归的旧主、
    /// 对端不可达时降级的原主、或被人工恢复过的备库——它不是对端的有效副本：
    ///  - 应用游标标记作废（就绪判定不再放行），对端状态报告 not_restoring，主节点据此重新种子；
    ///  - 可写的库用本机尾部日志置为还原态（BACKUP LOG … WITH NORECOVERY, NO_TRUNCATE：库可疑时也尽力取），
    ///    备份落在 local-tail 子目录供人工抢救本机未同步的写入，不进日志链；
    ///  - 尾日志取不了（库受损、缺全量基准）就退而置只读——同样是可解除的不可写态。
    /// </summary>
    private async Task EnsureStandbyNotWritableAsync(SyncJobDefinition job, JobRuntime rt, string taskDir, CancellationToken ct)
    {
        var dbState = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false);
        if (dbState is null) return; // 实例暂不可达：保持「未核对」，下一轮再看
        lock (_gate) rt.StandbyVerified = true;
        if (dbState is not (DbState.Online or DbState.ReadOnly)) return;

        bool announced;
        lock (_gate) announced = rt.StandbyNotWritableAnnounced;
        ResetAppliedCursor(rt, taskDir); // 标记作废：这个库不能作为副本对外服务

        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);
        var dbq = SqlText.QuoteIdentifier(db);
        // 纠正之后库实际处于的状态（尾日志取成=还原态；退到只读=只读）：缓存与对端状态都按实际结果写
        var resultingState = DbState.ReadOnly;
        if (dbState == DbState.Online)
        {
            var tailDir = Path.Combine(taskDir, BackupLayout.LocalTailDirName);
            var tailName = LogBackupFile.NameAfter(DateTime.UtcNow, LogBackupFile.Newest(TryEnumerateFiles(tailDir)) ?? "");
            var tailPath = Path.Combine(tailDir, tailName);
            try
            {
                Directory.CreateDirectory(tailDir);
                await Sql.ExecAsync(target, cs,
                    $"BACKUP LOG {dbq} TO DISK={SqlText.QuotePath(tailPath)} WITH NORECOVERY, NO_TRUNCATE", ct).ConfigureAwait(false);
                resultingState = DbState.Restoring;
                if (!announced)
                    EventSink.Warn($"任务 [{job.Name}] 本机数据库 {db} 处于 ONLINE 状态而本节点是备节点（回归的旧主或被人工恢复的备库），不是对端的有效副本："
                        + $"已用本机尾部日志把它置为还原态，本机尚未送达对端的写入封存于 {tailPath}（仅供人工核对抢救，不会进入对端），等待主节点重新种子");
            }
            catch (SqlServerError) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (SqlServerError tailError)
            {
                try
                {
                    await Sql.ExecAsync(target, cs,
                        $"ALTER DATABASE {dbq} SET READ_ONLY WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
                    if (!announced)
                        EventSink.Warn($"任务 [{job.Name}] 本机数据库 {db} 处于 ONLINE 状态而本节点是备节点，且取不了本机尾部日志（{SafeMessage(tailError)}）："
                            + "已改为只读，本机不再接受写入，等待主节点重新种子");
                }
                catch (SqlServerError) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (SqlServerError readOnlyError)
                {
                    EventSink.Error($"任务 [{job.Name}] 本机数据库 {db} 处于 ONLINE 状态且无法置为还原/只读态（{SafeMessage(readOnlyError)}）："
                        + "本机库当前仍可写，这期间的写入在重新种子时会被覆盖。请立即停止向本机该库写入");
                    return;
                }
            }
        }
        else if (!announced)
        {
            EventSink.Warn($"任务 [{job.Name}] 本机数据库 {db} 处于只读状态而本节点是备节点：只读库不是可续接的副本，等待主节点重新种子");
        }
        lock (_gate)
        {
            rt.StandbyNotWritableAnnounced = true;
            rt.CachedDbState = resultingState;
        }
        WritePeerState(rt, taskDir, PeerState.Health.NotRestoring,
            $"本机库处于 {(resultingState == DbState.Restoring ? "还原态" : "只读")} 状态（回归的旧主或被人工恢复的备库），不是有效副本，等待主节点重新种子");
    }

    /// <summary>
    /// 主角色不变量：本机库必须可写。接管后恢复中断（Promote 中途失败）、排空后回滚未完成、被人工置只读
    /// 等情形在这里自愈：只读 → 置回可写；还原态 → 把本机尾日志应用回去再恢复，没有尾日志就直接恢复。
    /// 返回当前是否可写；恢复失败时按固定间隔重试，不刷屏。
    /// 排空钩子（冻结/降级）与这里互斥：冻结标志在持有数据库操作互斥量时置位，所以这里必须拿到互斥量之后
    /// 再读一次——查询库状态与拿到互斥量之间钩子可能刚好取完尾日志（库进还原态）并冻结，按过期的「未冻结」
    /// 去恢复可写会把刚完成的排空撤销掉。
    /// </summary>
    private async Task<bool> EnsureWritableForPrimaryAsync(SyncJobDefinition job, JobRuntime rt, string target, string cs, CancellationToken ct)
    {
        bool confirmed;
        lock (_gate) confirmed = rt.WritableConfirmed;
        if (confirmed) return true;

        var dbState = await QueryDbStateAsync(job, rt, force: false, ct).ConfigureAwait(false);
        if (dbState is null) return true; // 实例暂不可达：交给后面的备份报错，不在这里卡住

        var db = Cfg(job, SettingsKeys.Database);
        var dbq = SqlText.QuoteIdentifier(db);
        switch (dbState)
        {
            case DbState.Online when !SnapshotFrozen(rt):
                lock (_gate) rt.WritableConfirmed = true;
                return true;
            case DbState.Restoring:
            case DbState.ReadOnly:
            {
                var taskDir = EnsureTaskDir(job, rt);
                await rt.DbGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (SnapshotFrozen(rt))
                        return false; // 排空钩子的冻结：不自行恢复可写，由 UnfreezeWritesAsync / DemoteAsync 收尾
                    if (dbState == DbState.ReadOnly)
                    {
                        await Sql.ExecAsync(target, cs, $"ALTER DATABASE {dbq} SET READ_WRITE WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
                    }
                    else if (!await RecoverLocalDatabaseAsync(job, rt, target, cs, dbq, taskDir, ct).ConfigureAwait(false))
                    {
                        return false;
                    }
                }
                catch (SqlServerError) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                catch (SqlServerError)
                {
                    return false;
                }
                finally
                {
                    rt.DbGate.Release();
                }
                lock (_gate)
                {
                    rt.WritableConfirmed = true;
                    rt.CachedDbState = DbState.Online;
                    rt.Frozen = false;
                }
                return true;
            }
            default:
                if (dbState == DbState.Online && SnapshotFrozen(rt)) return false; // 已排空：只读库之外还有别的只读手段时同样保持
                lock (_gate) rt.WritableConfirmed = true; // 库不存在/其它状态：由备份报错给出原因
                return true;
        }
    }

    /// <summary>
    /// 把本机处于还原态/只读态的库恢复到可写：
    ///  - 只读（排空钩子冻结后未取尾日志）→ 置回可写；
    ///  - 还原态 → 先把游标之后、本机库还没有的日志应用掉（接管中途失败留下的积压；排空时取的尾日志——
    ///    库已含有的日志会被引擎以 4326「已应用」跳过，不需要单独区分），再 RESTORE WITH RECOVERY。
    /// 幂等：已恢复（3153）视为成功。返回是否已可写；失败只记录原因，由调用方按间隔重试。
    /// </summary>
    private async Task<bool> RecoverLocalDatabaseAsync(
        SyncJobDefinition job, JobRuntime rt, string target, string cs, string dbq, string taskDir, CancellationToken ct)
    {
        DbState? state;
        try { state = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        if (state is null)
        {
            EmitPromoteFailure(job, rt, "无法查询本机库状态（SQL 实例不可达？），暂不能确认本机库可写");
            return false;
        }
        var frozenMarker = Path.Combine(taskDir, BackupLayout.FrozenMarkerFileName);
        if (state == DbState.Online)
        {
            TryDeleteFile(frozenMarker);
            return true;
        }
        try
        {
            if (state == DbState.ReadOnly)
            {
                await Sql.ExecAsync(target, cs, $"ALTER DATABASE {dbq} SET READ_WRITE WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
                TryDeleteFile(frozenMarker);
                return true;
            }
            try
            {
                await ApplyPendingAsync(rt, null, ct, ignoreWatermark: true).ConfigureAwait(false);
            }
            catch (SqlServerError gap) when (SqlFailure.NeedsReseed(SqlFailure.ClassifyLogRestore(gap)))
            {
                // 积压里有断洞：只恢复已应用的部分，并如实告警
                EventSink.Error($"任务 [{job.Name}] 恢复本机库可写时发现积压日志有断洞（{SafeMessage(gap)}），只恢复已应用的部分，之后的日志不再补入");
            }
            await Sql.ExecAsync(target, cs, $"RESTORE DATABASE {dbq} WITH RECOVERY", ct).ConfigureAwait(false);
        }
        catch (SqlServerError err) when (err.SqlErrorNumber == 3153)
        {
            // 已完全恢复：幂等成功
        }
        catch (SqlServerError) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (SqlServerError err)
        {
            EmitPromoteFailure(job, rt, "本机库恢复可写失败，稍后自动重试：" + SafeMessage(err));
            return false;
        }
        TryDeleteFile(frozenMarker);
        return true;
    }

    private void EmitPromoteFailure(SyncJobDefinition job, JobRuntime rt, string message)
    {
        lock (_gate)
        {
            rt.Status.State = "Error";
            rt.Status.LastError = message;
            if (DateTime.UtcNow - rt.LastPromoteErrorEmitUtc < EventEmitInterval) return;
            rt.LastPromoteErrorEmitUtc = DateTime.UtcNow;
        }
        EventSink.Error($"任务 [{job.Name}] {message}");
    }

    // ---------- 告警 ----------

    /// <summary>滞后超阈值告警（限频 5 分钟）：主侧=距上次成功推送，备侧=端到端滞后。源头限频防每轮循环刷屏。</summary>
    private void EmitLagWarnIfNeeded(SyncJobDefinition job, JobRuntime rt, int lagWarnSec)
    {
        int? lagSec;
        lock (_gate) lagSec = rt.Status.LagSeconds;
        if (lagSec is null || lagSec < lagWarnSec) return;
        lock (_gate)
        {
            if (DateTime.UtcNow - rt.LastLagWarnUtc < EventEmitInterval) return;
            rt.LastLagWarnUtc = DateTime.UtcNow;
        }
        EventSink.Warn($"同步滞后 {lagSec}s 超阈值 {lagWarnSec}s（任务 [{job.Name}]）");
    }

    /// <summary>持续 Error 状态周期上报（限频 5 分钟）：进入 Error 即报一次，之后每 5 分钟提醒，直到恢复。</summary>
    private void EmitErrorPeriodically(SyncJobDefinition job, JobRuntime rt)
    {
        string? err;
        lock (_gate)
        {
            err = rt.Status.LastError;
            if (err is null) return;
            if (DateTime.UtcNow - rt.LastErrorEmitUtc < EventEmitInterval) return;
            rt.LastErrorEmitUtc = DateTime.UtcNow;
        }
        EventSink.Error($"任务 [{job.Name}] 同步持续异常（每 5 分钟限频上报）: {err}");
    }

    // ---------- 登录名 ----------

    private DateTime SnapshotLastLoginSyncUtc(JobRuntime rt)
    {
        lock (_gate) return rt.LastLoginSyncUtc;
    }

    private static TimeSpan LoginSyncInterval(SyncJobDefinition job) =>
        TimeSpan.FromSeconds(CfgInt(job, SettingsKeys.LoginSyncIntervalSec, DefaultLoginSyncIntervalSec, 5, 86400));

    /// <summary>登录名同步默认开启（C17 场景默认要保住应用登录能力）；显式 "false"/"0" 关闭。</summary>
    private static bool SyncLoginsEnabled(SyncJobDefinition job) =>
        !(TryCfg(job, SettingsKeys.SyncLogins, out var v)
          && (v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) || v.Trim() == "0"));
}
