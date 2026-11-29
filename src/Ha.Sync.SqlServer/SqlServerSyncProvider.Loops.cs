using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 主侧后台循环：日志备份 → 推送 → 水位 → 保留期清理 → 空间监视 → 登录名再同步。
/// 状态口径：等待类结论（未种子、处于还原态）都不是故障，状态不置 Error、不发 ERROR 事件；只有确需人工介入的才进 Error。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    private async Task PrimaryLoopAsync(JobRuntime rt, CancellationToken ct)
    {
        var job = rt.Def;
        var intervalSec = CfgInt(job, SettingsKeys.LogBackupIntervalSec, DefaultLogBackupIntervalSec, 1, 3600);
        var retention = TimeSpan.FromHours(CfgInt(job, SettingsKeys.RetentionHours, DefaultRetentionHours, 1, 24 * 30));
        var lagWarnSec = CfgInt(job, SettingsKeys.LagWarnSec, DefaultLagWarnSec, 1, 24 * 3600);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);
        var dbq = SqlText.QuoteIdentifier(db);
        var root = BackupDirOf(job);
        var taskDir = EnsureTaskDir(job, rt);
        EnsureJournalLoaded(rt, taskDir);

        // 推送游标初始化：优先取对端「已应用」位点（对端恢复后此前的文件都已应用，无需重推），
        // 但只认到本侧生产记录范围内（见 ClampCursorToProduced）；对端读不到（离线）就退回本机上次成功推送
        // 的水位（服务重启后内存游标没了，否则重启前已推送的旧文件在长时间离线期间永远不按保留期清理）；
        // 两者都没有才从空开始，按序重推靠对端幂等跳过兜底
        var initTransfer = SyncRuntime.Transfer;
        if (initTransfer is not null)
        {
            var peerCursor = await ReadPeerAppliedMarkerAsync(initTransfer, taskDir, ct).ConfigureAwait(false);
            if (peerCursor.Length == 0) peerCursor = ReadWatermark(taskDir);
            var initialCursor = ClampCursorToProduced(rt, peerCursor);
            lock (_gate) rt.LastPushedFile = initialCursor;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                EnsureTaskDir(job, rt);

                // 本机库必须可写才能备份：接管后恢复中断、排空后回滚未完成、被人工置只读等情形在这里自愈。
                // 恢复不了就隔一段时间再看，不对还原态的库反复发 BACKUP LOG（引擎报 927）
                if (!await EnsureWritableForPrimaryAsync(job, rt, target, cs, ct).ConfigureAwait(false))
                {
                    // 排空钩子冻结期间：保持不可写，等引擎解除冻结（回滚）或降级；崩溃重启后冻结标志不在，走自愈恢复。
                    // 冻结等待只查库状态、不发 SQL，按秒轮询，回滚（解除冻结）后下一秒就恢复日志备份；恢复失败才按重试间隔等
                    var frozenWait = SnapshotFrozen(rt);
                    SetStatus(rt, frozenWait ? "Idle" : "Syncing",
                        frozenWait ? "本机库已排空并冻结，等待引擎完成角色变更" : "本机库处于还原/只读态，正在恢复可写…");
                    await Task.Delay(frozenWait ? FrozenPollInterval : PromoteRetryInterval, ct).ConfigureAwait(false);
                    continue;
                }

                string fileName;
                try
                {
                    // 与切换钩子/降级串行化同一任务上的 BACKUP（SQL Server 对同一库的并发备份会互相等待，先后关系不可预期）
                    await rt.DbGate.WaitAsync(ct).ConfigureAwait(false);
                    try { fileName = await BackupLogAsync(rt, target, cs, dbq, taskDir, ct).ConfigureAwait(false); }
                    finally { rt.DbGate.Release(); }
                }
                catch (SqlServerError backupError)
                {
                    var backupKind = SqlFailure.ClassifyLogBackup(backupError);
                    if (backupKind == SqlFailureKind.AlreadyRestoring)
                    {
                        // 排空已完成或角色变更中：库在还原态，等引擎变更角色，不是故障
                        SetStatus(rt, "Idle", "本机库处于还原态（切换排空已完成或角色变更中），等待引擎变更角色");
                        await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                        continue;
                    }
                    if (backupKind == SqlFailureKind.NoLogBase && !SnapshotInitialSyncDone(rt))
                    {
                        // 从未做过全量基准、种子尚未完成：等引擎的 InitialSync，不是故障
                        SetStatus(rt, "Idle", "等待初始全量同步：本机库尚无全量基准（BACKUP LOG 报 4214），引擎完成种子后开始日志备份");
                        await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                        continue;
                    }
                    throw;
                }

                var seeded = SnapshotInitialSyncDone(rt);
                var transfer = SyncRuntime.Transfer
                    ?? throw new SqlServerError(target, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空）");

                if (seeded)
                {
                    // 把生产记录在案、游标以上的文件按序推到对端，再推水位。对端离线期间的积压在其复活后由此补齐；
                    // 对端按自身应用游标忽略已应用文件，故游标回退/重启导致的重复推送幂等（多付带宽，换秒级抖动自愈）。
                    // 推送统一过限速桶（任务书§5.1）：限速导致滞后增大时 LagSeconds 如实反映并按阈值告警
                    SetStatus(rt, "Syncing", "推送日志备份中…");
                    await PushProducedAsync(rt, transfer, taskDir, ct).ConfigureAwait(false);
                    var pushedCursor = SnapshotLastPushed(rt);
                    await PushWatermarkAsync(transfer, taskDir, pushedCursor, ct).ConfigureAwait(false);
                    lock (_gate)
                    {
                        rt.Status.State = "CaughtUp";
                        rt.Status.Lag = $"已推送 {pushedCursor}（间隔 {intervalSec}s）";
                        rt.Status.LastSyncUtc = DateTime.UtcNow;
                        // 刚推完最新文件，≈0；持续增大=推送实际没成功
                        rt.Status.LagSeconds = pushedCursor.Length > 0 ? AgeOf(pushedCursor) : null;
                        rt.Status.QueueDepth = 0;
                        rt.Status.LastError = null;
                    }
                }
                else
                {
                    // 尚未种子（等待低峰窗口、等对端回归重做全量）：日志照常本地备份——否则主库事务日志在等待期间
                    // 无限增长；但不推送，对端没有可应用的基准。种子成功时这些早于新基准的文件被整批清掉
                    lock (_gate)
                    {
                        rt.Status.State = "Idle";
                        rt.Status.Lag = $"等待对端完成初始种子（本机日志照常本地备份以截断事务日志，{CountUnpushed(rt)} 个未送达）";
                        rt.Status.QueueDepth = CountUnpushed(rt);
                        rt.Status.LagSeconds = null;
                        rt.Status.LastError = null;
                    }
                }

                HousekeepingPrimary(job, rt, root, taskDir, retention, lagWarnSec);
                await RetryReseedFlagCleanupAsync(rt, ct).ConfigureAwait(false);
                if (seeded && SyncLoginsEnabled(job)
                    && DateTime.UtcNow - SnapshotLastLoginSyncUtc(rt) >= LoginSyncInterval(job))
                {
                    await TrySyncLoginsIfChangedAsync(job, rt, target, cs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HandlePrimaryLoopFailureAsync(job, rt, db, root, taskDir, retention, lagWarnSec, ex);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>主循环失败处理：分类给出针对性中文提示；保留期清理在失败分支照常做（已推送的旧文件与本轮失败无关）。</summary>
    private void HandlePrimaryLoopFailureAsync(
        SyncJobDefinition job, JobRuntime rt, string db, string root, string taskDir, TimeSpan retention, int lagWarnSec, Exception ex)
    {
        try
        {
            if (ex is SqlServerError sqlError)
            {
                var kind = SqlFailure.Classify(sqlError.Numbers, sqlError.Message);
                // 4214=日志链断（缺全量基准）；4305=日志对不上 → 只有这两种确需重种子的损伤才降标记并持久化；
                // 瞬时异常（网络抖动/对端重启）保持原标记，避免抖动被放大成全量重灌（本循环每 interval 秒自动重试）
                if (SqlFailure.NeedsReseed(kind))
                {
                    lock (_gate) rt.Status.InitialSyncDone = false;
                    NodeStateStore.SetInitialSyncDone(job.Id, false);
                }
                lock (_gate)
                {
                    rt.Status.State = "Error";
                    rt.Status.LastError = DescribeBackupFailure(job, rt, taskDir, db, sqlError, kind);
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
            // 推送失败期间对端真实滞后 = 距上次成功推送的时长；积压深度 = 游标以上未推送文件数
            lock (_gate)
            {
                rt.Status.LagSeconds = rt.LastPushedFile.Length > 0 ? AgeOf(rt.LastPushedFile) : null;
                rt.Status.QueueDepth = CountUnpushed(rt);
            }
            HousekeepingPrimary(job, rt, root, taskDir, retention, lagWarnSec);
            EmitErrorPeriodically(job, rt);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 失败处理自身出错不影响下一轮重试 */ }
    }

    /// <summary>按失败类别给用户看得懂的提示与处理办法。</summary>
    private string DescribeBackupFailure(SyncJobDefinition job, JobRuntime rt, string taskDir, string db, SqlServerError error, SqlFailureKind kind)
    {
        switch (kind)
        {
            case SqlFailureKind.DiskFull:
                return $"备份目录所在磁盘已满（{SafeMessage(error)}）：BACKUP LOG 失败，主库事务日志无法截断、将持续增长。"
                    + $"请清理 {taskDir} 所在磁盘或把 BackupDir 迁到更大的卷；未送达对端的日志不会被自动删除";
            case SqlFailureKind.AccessDenied:
            {
                string account;
                lock (_gate) account = rt.ServiceAccount;
                var who = account.Length > 0 ? account : "SQL Server 服务账户";
                return $"备份目录 {taskDir} 对 {who} 不可写（{SafeMessage(error)}）。请执行："
                    + $"icacls \"{taskDir}\" /grant \"{who}:(OI)(CI)M\"（服务账户可用 SELECT service_account FROM sys.dm_server_services 查询）";
            }
            case SqlFailureKind.PathNotFound:
                return $"备份目录不存在或路径不可达（{SafeMessage(error)}）：请确认 {taskDir} 存在且 SQL Server 服务账户可以访问";
            case SqlFailureKind.NoLogBase:
                return $"日志链失去全量基准（{SafeMessage(error)}）：数据库 {db} 可能被切换过恢复模式或被还原过，"
                    + "需要重新做初始全量同步（已置为待重新种子，引擎将自动执行）";
            default:
                return SafeMessage(error);
        }
    }

    /// <summary>
    /// 保留期清理与空间监视：主侧只清「已确认推送」（游标以下）的日志——对端离线期间积压的未推送文件即使超保留期也不清，
    /// 清掉它们等于亲手制造下一个断洞；不在生产记录里的同名规则文件（残缺半成品、外部拷入）超保留期后回收，
    /// 真正的日志链文件都在生产记录里，不会误删。
    /// </summary>
    private void HousekeepingPrimary(SyncJobDefinition job, JobRuntime rt, string root, string taskDir, TimeSpan retention, int lagWarnSec)
    {
        var cursor = SnapshotLastPushed(rt);
        CleanupTaskDir(taskDir, retention, name => string.CompareOrdinal(name, cursor) <= 0 || !IsProduced(rt, name),
            seedInFlight: SnapshotSeedRunning(rt));
        CleanupLegacyDuplicates(root, taskDir, retention);
        CompactJournalIfNeeded(rt, taskDir);
        EmitLagWarnIfNeeded(job, rt, lagWarnSec);
        MonitorBackupSpace(job, rt, taskDir);
    }

    /// <summary>
    /// 种子收尾时没能从对端删掉的重新种子标志在这里补删：留着它备侧会一直暂停应用日志（直到标志过期）。
    /// </summary>
    private async Task RetryReseedFlagCleanupAsync(JobRuntime rt, CancellationToken ct)
    {
        bool pending;
        lock (_gate) pending = rt.ReseedFlagCleanupPending;
        var transfer = SyncRuntime.Transfer;
        if (!pending || transfer is null) return;
        try
        {
            if (await ClearReseedingFlagAsync(transfer, TaskDirOf(rt.Def)).ConfigureAwait(false))
            {
                lock (_gate) rt.ReseedFlagCleanupPending = false;
                return;
            }
            // 没清成（对端删除失败在 ClearReseedingFlagAsync 内部转为 false，不抛出）：下一轮再试，失败留痕
            //（限频 EventEmitInterval）——对端长期不可达时备侧一直报 reseeding，没有这条日志主侧无从知道补删一直在失败
            WarnReseedFlagCleanupStuck(rt, "");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 防御：清标志链路上意料之外的异常同样按「没清成、下一轮再试」处理，留痕后不放大
            WarnReseedFlagCleanupStuck(rt, SafeMessage(ex));
        }
    }

    private void WarnReseedFlagCleanupStuck(JobRuntime rt, string detail)
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - rt.LastReseedFlagCleanupWarnUtc < EventEmitInterval) return;
            rt.LastReseedFlagCleanupWarnUtc = DateTime.UtcNow;
            EventSink.Warn($"任务 [{rt.Def.Name}] 重新种子标志补删失败（每轮循环自动重试）{(detail.Length > 0 ? "：" + detail : "")}。"
                + "补删成功前对端会一直按重新种子暂停应用日志——请检查对端可达性与任务目录权限");
        }
    }

    private bool IsProduced(JobRuntime rt, string fileName)
    {
        lock (_gate) return rt.Produced.ContainsKey(fileName);
    }

    private int CountUnpushed(JobRuntime rt)
    {
        lock (_gate) return rt.Produced.Keys.Count(k => string.CompareOrdinal(k, rt.LastPushedFile) > 0);
    }

    /// <summary>
    /// 做一次日志备份并登记到生产记录。文件名严格排在既有文件（生产记录与磁盘上的）之后，
    /// 时钟回拨也不乱序、不会与既有文件同名（见 LogBackupFile.NameAfter）。失败时的目标文件按完整性处理，
    /// 见 ResolveFailedBackupAsync。
    /// </summary>
    private async Task<string> BackupLogAsync(
        JobRuntime rt, string target, string cs, string dbq, string taskDir, CancellationToken ct, bool tail = false)
    {
        string last;
        lock (_gate)
        {
            last = rt.Produced.Keys.Concat(new[] { rt.LastPushedFile, rt.LastAppliedFile })
                .OrderBy(k => k, StringComparer.Ordinal).LastOrDefault() ?? "";
        }
        var newestOnDisk = LogBackupFile.Newest(TryEnumerateFiles(taskDir));
        if (newestOnDisk is not null && string.CompareOrdinal(newestOnDisk, last) > 0) last = newestOnDisk;
        var fileName = LogBackupFile.NameAfter(DateTime.UtcNow, last);
        var path = Path.Combine(taskDir, fileName);
        Directory.CreateDirectory(taskDir);
        try
        {
            // tail=true：尾部日志（降级/排空）带 NORECOVERY——取完库进入还原态，本机不再可写。
            // 不带 NO_TRUNCATE（官方文档：只用于库已损坏或脱机的情形）
            var options = tail ? "WITH NORECOVERY, CHECKSUM" : "WITH CHECKSUM";
            await Sql.ExecAsync(target, cs,
                $"BACKUP LOG {dbq} TO DISK={SqlText.QuotePath(path)} {options}", ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await ResolveFailedBackupAsync(target, cs, taskDir, path, rt, ct).ConfigureAwait(false);
            throw;
        }
        RecordProduced(rt, taskDir, fileName, SizeOfFile(path));
        lock (_gate)
        {
            // 本机库已包含截至这个文件的全部内容：游标对齐。之后若降级/排空回滚，不会把已含有的日志再应用一遍
            if (string.CompareOrdinal(fileName, rt.LastAppliedFile) > 0) rt.LastAppliedFile = fileName;
            if (tail)
            {
                rt.WritableConfirmed = false;
                rt.DbStateCheckedUtc = DateTime.MinValue;
            }
        }
        return fileName;
    }

    private static IEnumerable<string?> TryEnumerateFiles(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).ToList() : new List<string?>(); }
        catch (IOException) { return new List<string?>(); }
        catch (UnauthorizedAccessException) { return new List<string?>(); }
    }

    /// <summary>
    /// 备份命令失败或被取消后处理留在盘上的目标文件。真实引擎在失败/中止时会自己删掉半成品
    /// （2022 与 2012 SP4 实测：会话被杀、磁盘写满都不留文件），所以文件还在只有两种可能：
    /// 引擎没来得及删的残缺文件，或者「服务端已写完、应答没收到」的完整备份——后者截断过事务日志，是日志链上的一环，
    /// 删掉就是数据丢失。用 RESTORE HEADERONLY 区分：完整的日志备份就登记续用，否则隔离；
    /// 判不出来就原样留着但不登记（生产记录里没有的文件永远不会被推送）。
    /// </summary>
    private async Task ResolveFailedBackupAsync(string target, string cs, string taskDir, string path, JobRuntime rt, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path)) return;
            var fileName = Path.GetFileName(path);
            long size;
            try { size = new FileInfo(path).Length; }
            catch (IOException) { return; }
            if (size == 0)
            {
                TryDeleteFile(path); // 0 字节：必然是没写完的空壳
                return;
            }
            List<Dictionary<string, string>> rows;
            try
            {
                rows = await Sql.QueryAsync(target, cs, $"RESTORE HEADERONLY FROM DISK = {SqlText.QuotePath(path)}", CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlServerError)
            {
                EventSink.Warn($"日志备份 {fileName} 的备份命令失败，且无法判定目标文件是否完整：文件保留原位、不推送");
                return;
            }
            if (BackupHeaderIsCompleteLog(rows))
            {
                lock (_gate) rt.Produced[fileName] = size;
                WriteJournalFile(rt, taskDir);
                EventSink.Warn($"日志备份 {fileName} 的备份命令报错或被取消，但目标文件是完整的日志备份（事务日志已在这一点截断），已登记续用");
            }
            else
            {
                MoveToQuarantine(taskDir, path);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 处理失败不影响把原始错误报给调用方 */ }
    }

    /// <summary>
    /// RESTORE HEADERONLY 的结果是不是一个完整的日志备份：全是日志备份集（BackupType=2）且没有 INCOMPLETE 标记
    /// （截断的备份文件头一列是 *** INCOMPLETE ***，2022 实测）。
    /// </summary>
    internal static bool BackupHeaderIsCompleteLog(IReadOnlyList<Dictionary<string, string>> rows) =>
        rows.Count > 0
        && rows.All(r => (r.TryGetValue("DatabaseName", out var n) ? n : "") != "*** INCOMPLETE ***")
        && rows.All(r => (r.TryGetValue("BackupType", out var t) ? t.Trim() : "") == "2");
}
