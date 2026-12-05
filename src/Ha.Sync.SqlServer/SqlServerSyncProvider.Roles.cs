using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 角色变更与计划内切换钩子：接管（Promote）、降级（Demote）、冻结/排空/解除（IPlannedSwitchoverHook）、
/// 对端副本探测（IPeerReplicaProbe）。
/// 同一任务上的数据库重操作经 DbGate 串行化：切换钩子由引擎线程驱动，主循环可能仍在跑。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    // ---------- 接管（备 → 主） ----------

    /// <summary>
    /// 备升主：在预算内应用完积压的 .trn，再 RESTORE WITH RECOVERY 使库可写。幂等：库已可写时直接成功。
    /// 本节点一直是主角色时（引擎在冻结/排空后收回主角色：对端升主失败、隔离解除）只把库恢复可写——
    /// 只读/还原态来自冻结与排空，不是「取不了尾日志的备库」，不置待重新种子、不发数据可能落后的告警。
    /// 升主后对新备尚未种子：置 InitialSyncDone=false，由引擎再次 InitialSync 推向新备。
    /// 失败（积压里有应用不了的文件、恢复本身出错）时库仍在还原态，返回错误；引擎随后以主角色启动循环，
    /// 循环每轮先确认本机库可写，不可写就重试接管，直到成功。
    /// </summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        await CancelAndAwaitLoop(rt).ConfigureAwait(false);
        return await PromoteCoreAsync(job, rt, PromoteBudgetOf(job), CancellationToken.None).ConfigureAwait(false);
    }

    private static TimeSpan? PromoteBudgetOf(SyncJobDefinition job)
    {
        var seconds = CfgInt(job, SettingsKeys.PromoteBudgetSec, DefaultPromoteBudgetSec, 0, 24 * 3600);
        return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
    }

    private async Task<string?> PromoteCoreAsync(SyncJobDefinition job, JobRuntime rt, TimeSpan? budget, CancellationToken ct)
    {
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);
        var dbq = SqlText.QuoteIdentifier(db);
        var taskDir = EnsureTaskDir(job, rt);
        // 接管会改变本机库的可写性：在途的种子先让路（它只属于「主角色且库可写」期间）
        await WaitDbAbortingSeedAsync(rt, ct).ConfigureAwait(false);
        try
        {
            return await PromoteUnderDbGateAsync(job, rt, budget, ct, db, target, cs, dbq, taskDir).ConfigureAwait(false);
        }
        finally
        {
            rt.DbGate.Release();
        }
    }

    /// <summary>
    /// 接管的主体（调用方已持有数据库操作互斥量）。三种情形：
    ///  - 本节点一直是主角色（引擎在冻结后收回主角色：对端升主失败、隔离解除 RecoverAsync）：库的只读/还原态来自
    ///    计划内切换的冻结与排空，日志链完好、对端副本健康——只把库恢复可写，不置待重新种子、不发「数据可能落后」的告警；
    ///  - 备库已可写：幂等成功；
    ///  - 备库：还原态先把积压日志尽量应用掉再恢复，只读态（取不了尾日志时被置只读）直接恢复可写并如实告警数据可能陈旧。
    /// </summary>
    private async Task<string?> PromoteUnderDbGateAsync(
        SyncJobDefinition job, JobRuntime rt, TimeSpan? budget, CancellationToken ct,
        string db, string target, string cs, string dbq, string taskDir)
    {
        DbState? state;
        try { state = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        if (state == DbState.Missing)
            return $"本机实例上没有数据库 {db}：没有可升主的数据副本（初始种子未完成或被删除）";
        if (SnapshotRole(rt) == NodeRole.Primary)
        {
            // 与解除冻结同一套恢复：只读置回可写；还原态把本机尾日志应用回去再恢复（切换点的最后一笔写入不丢）
            if (!await RecoverLocalDatabaseAsync(job, rt, target, cs, dbq, taskDir, ct).ConfigureAwait(false))
            {
                string? last;
                lock (_gate) last = rt.Status.LastError;
                return last ?? $"数据库 {db} 恢复可写失败";
            }
            lock (_gate)
            {
                rt.Status.State = "CaughtUp";
                rt.Status.Lag = "本机库已恢复可写（主角色未变，无需重新种子）";
                rt.Status.LastError = null;
                rt.WritableConfirmed = true;
                rt.Frozen = false;
                rt.CachedDbState = DbState.Online;
            }
            return null;
        }
        if (state == DbState.Online)
        {
            // 幂等：已恢复可写则直接成功（不改动种子标记——那是「对新备尚未种子」的语义，只在真正升主时置位）
            lock (_gate)
            {
                rt.Status.State = "CaughtUp";
                rt.Status.Lag = "已提升为主（库可写）";
                rt.Status.LastError = null;
                rt.WritableConfirmed = true;
                rt.Frozen = false;
            }
            return null;
        }
        if (state == DbState.ReadOnly)
        {
            // 取不了尾日志时被置只读的备库：没有可续接的日志链（游标已作废）。强制接管属操作者的明确决定，
            // 这里只负责把库恢复可写，并如实告警数据可能陈旧
            try
            {
                await Sql.ExecAsync(target, cs, $"ALTER DATABASE {dbq} SET READ_WRITE WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
            }
            catch (SqlServerError) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (SqlServerError err) { return SafeMessage(err); }
            EventSink.Error($"任务 [{job.Name}] 本机数据库 {db} 是只读状态的无效副本（日志链未在本机建立），现已按要求恢复可写并对外服务："
                + "其中的数据可能落后于主节点，请尽快核对业务数据并在对端执行「完全重新同步」");
            MarkPromoted(job, rt);
            return null;
        }

        // 还原态（或其它状态）：先把积压的日志尽量应用掉
        try
        {
            var appliedAll = await ApplyPendingAsync(rt, budget, ct, ignoreWatermark: true).ConfigureAwait(false);
            if (!appliedAll)
            {
                var remaining = ListLogBackups(taskDir, SnapshotLastApplied(rt), null).Count;
                var reason = $"接管预算 {budget!.Value.TotalSeconds:0}s 已用完，仍有 {remaining} 个日志未应用：按 Settings[PromoteBudgetSec] 直接恢复可写，"
                    + $"接管后的库缺少这部分数据。未应用的文件保留在 {taskDir}，如需抢救请停止对外服务后按序 RESTORE LOG";
                lock (_gate)
                {
                    rt.Status.LastError = reason;
                    rt.PromoteBudgetExhausted = true;
                }
                EventSink.Error($"任务 [{job.Name}] {reason}");
            }
            await Sql.ExecAsync(target, cs, $"RESTORE DATABASE {dbq} WITH RECOVERY", ct).ConfigureAwait(false);
        }
        catch (SqlServerError err) when (err.SqlErrorNumber == 3153)
        {
            // 「已完全恢复」：幂等成功
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = "升主失败，本机库仍在还原态，将自动重试：" + SafeMessage(ex);
            lock (_gate)
            {
                rt.Status.State = "Error";
                rt.Status.LastError = message;
            }
            EmitPromoteFailure(job, rt, message);
            return message;
        }
        MarkPromoted(job, rt);
        return null;
    }

    private void MarkPromoted(SyncJobDefinition job, JobRuntime rt)
    {
        lock (_gate)
        {
            rt.Status.State = "CaughtUp";
            rt.Status.Lag = "已提升为主（库可写）";
            rt.Status.LastSyncUtc = DateTime.UtcNow;
            // 新主已可写，但对新备尚未种子：置 false，由引擎再次 InitialSync 推向新备
            rt.Status.InitialSyncDone = false;
            rt.Status.LastError = rt.PromoteBudgetExhausted ? rt.Status.LastError : null;
            rt.WritableConfirmed = true;
            rt.Frozen = false;
            rt.ChainBroken = false;
            rt.ChainBrokenReason = "";
            rt.DemotedInProcess = false;
            rt.CachedDbState = DbState.Online;
        }
        NodeStateStore.SetInitialSyncDone(job.Id, false);
    }

    // ---------- 降级（主 → 备） ----------

    /// <summary>
    /// 原主降级。库还在线（ONLINE 或只读）时先取尾部日志：BACKUP LOG WITH NORECOVERY —— 旧主切换点之前的最后一段事务，
    /// 推到对端任务目录，新主升主前应用全部已送达日志，切换点事务不丢。取完尾日志本库停在还原态（只读态下取则保持只读），
    /// 本机不再可写。幂等：库已在还原态（排空钩子或上一次降级已取过）就直接完成，不重复取（重复 BACKUP LOG 必然报错）。
    /// 降级后的重对接走简化取舍：不把老主历史日志链接到新主链（两边链已分叉，对接需人工比对 LSN），
    /// 引擎在新主上重新 InitialSync，种子经 WITH REPLACE 覆盖本地旧库文件。代价是一次全量种子带宽/时长。
    /// 尾日志推不到对端（对端已死/网络断）时把它留在 local-tail 目录供人工抢救，本机照常进入还原态。
    /// </summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var rt = GetOrCreate(job);
        // 先停日志推送循环再取尾日志：循环若仍在跑会与本方法的 BACKUP LOG 竞争同一段日志链
        await CancelAndAwaitLoop(rt).ConfigureAwait(false);
        var taskDir = EnsureTaskDir(job, rt);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);

        string? tailErr = null;
        string? pushedTail = null;
        await WaitDbAbortingSeedAsync(rt, CancellationToken.None).ConfigureAwait(false);
        try
        {
            var state = await QueryDbStateAsync(job, rt, force: true, CancellationToken.None).ConfigureAwait(false);
            // 排空钩子已经取过尾日志、库保持只读且此后没有新日志：切换点就是那一份，降级不再重复取
            // （对端此时已经升主，再推一个空尾日志过去也无人应用）
            var drainedTail = (ReadTextSafe(Path.Combine(taskDir, BackupLayout.FrozenMarkerFileName)) ?? "").Trim();
            var alreadyDrained = state == DbState.ReadOnly && SnapshotFrozen(rt)
                                 && LogBackupFile.IsLogBackup(drainedTail) && File.Exists(Path.Combine(taskDir, drainedTail))
                                 && string.CompareOrdinal(NewestProducedName(rt), drainedTail) <= 0;
            if ((state == DbState.Online || state == DbState.ReadOnly) && !alreadyDrained)
            {
                try
                {
                    EnsureJournalLoaded(rt, taskDir);
                    var tailFile = await BackupLogAsync(rt, target, cs, SqlText.QuoteIdentifier(db), taskDir, CancellationToken.None, tail: true).ConfigureAwait(false);
                    var transfer = SyncRuntime.Transfer;
                    if (transfer is not null)
                    {
                        try
                        {
                            await PushProducedAsync(rt, transfer, taskDir, CancellationToken.None).ConfigureAwait(false);
                            pushedTail = SnapshotLastPushed(rt);
                            await PushWatermarkAsync(transfer, taskDir, pushedTail, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception pushError) when (pushError is not OperationCanceledException)
                        {
                            // 尾日志已备份但送不到对端：从生产记录里摘掉，挪到 local-tail 留给人工抢救
                            MoveToLocalTail(rt, taskDir, tailFile);
                            throw new SqlServerError(target, "尾日志已备份但未能送达对端：" + SafeMessage(pushError));
                        }
                    }
                }
                catch (SqlServerError ex)
                {
                    tailErr = SafeMessage(ex);
                }
            }
        }
        finally
        {
            rt.DbGate.Release();
        }

        // 本地应用游标直接推到旧链末尾：本地库本就包含旧链全部内容（这些日志备份产自本库），
        // 逐个试应用只会收获一串 4326 跳过；新主重种子时会连游标标记一起清掉重置。
        // 不推游标的话，降级→重种子之间的窗口内备循环会对保留期内全部旧文件各打一次 RESTORE。
        var newestLocal = LogBackupFile.Newest(TryEnumerateFiles(taskDir));
        lock (_gate)
        {
            rt.Role = NodeRole.Standby;
            rt.LastAppliedFile = newestLocal ?? "";
            // 降级后不续接新主的链（见方法注释）：对端状态报告为「需要重新种子」
            rt.ChainBroken = true;
            rt.ChainBrokenReason = "已降级，等待新主重新种子";
            rt.Status.State = "Idle";
            rt.Status.InitialSyncDone = false;
            rt.Status.Lag = $"已降级，等待新主 {newPrimaryAddress} 重新种子";
            rt.Status.LagSeconds = null;
            rt.Status.QueueDepth = null;
            rt.Status.LastError = tailErr is null
                ? null
                : $"尾日志备份/推送失败，对端将丢失最后一次成功推送之后的事务：{tailErr}";
            rt.DemotedInProcess = true;
            rt.WritableConfirmed = false;
            rt.Frozen = false;
            rt.CachedDbState = null;
        }
        if (tailErr is not null)
            EventSink.Error($"任务 [{job.Name}] 降级尾日志处理失败，切换点事务可能丢失（RPO 回退到上一次成功推送）：{tailErr}");
        if (newestLocal is not null)
            WriteAppliedMarker(taskDir, newestLocal, local: true); // 游标落盘并标记为本机声明：降级后服务重启也不回放旧链
        else
            TryDeleteFile(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName));
        WritePeerState(rt, taskDir, PeerState.Health.Broken, "已降级，等待新主重新种子");
        return null;
    }

    private void MoveToLocalTail(JobRuntime rt, string taskDir, string fileName)
    {
        try
        {
            var dir = Path.Combine(taskDir, BackupLayout.LocalTailDirName);
            Directory.CreateDirectory(dir);
            File.Move(Path.Combine(taskDir, fileName), Path.Combine(dir, fileName));
            RemoveProduced(rt, fileName);
            WriteJournalFile(rt, taskDir);
            lock (_gate) rt.LastPushedFile = "";
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---------- 计划内切换钩子（只在当前主机上执行） ----------

    /// <summary>
    /// 冻结本机写入：ALTER DATABASE … SET READ_ONLY WITH ROLLBACK IMMEDIATE（官方文档：切换读写状态需要独占访问，
    /// ROLLBACK IMMEDIATE 会断开其它连接并回滚未完成事务）。只读库拒绝一切写入（引擎报 3906），
    /// 受控服务若被自动拉起也写不进来；只读是持久属性，进程崩溃后依然生效，可解除。
    /// 库已在还原态/只读即视为已冻结。
    /// </summary>
    public async Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        await WaitDbAbortingSeedAsync(rt, ct).ConfigureAwait(false);
        try
        {
            var state = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false);
            if (state is null)
                return $"无法查询数据库 {db} 的状态（本机 SQL 实例不可达？），未冻结";
            if (state != DbState.Online)
            {
                lock (_gate)
                {
                    rt.Frozen = true;
                    rt.WritableConfirmed = false;
                }
                return null;
            }
            try
            {
                await Sql.ExecAsync(target, ConnectionStringOf(job, instance),
                    $"ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET READ_ONLY WITH ROLLBACK IMMEDIATE", ct).ConfigureAwait(false);
            }
            catch (SqlServerError) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (SqlServerError err)
            {
                return $"无法将数据库 {db} 置为只读（{SafeMessage(err)}）：仍有连接占用（受控服务可能未完全停止），"
                    + "或当前登录没有 ALTER DATABASE 权限";
            }
            lock (_gate)
            {
                rt.Frozen = true;
                rt.WritableConfirmed = false;
                rt.CachedDbState = DbState.ReadOnly;
            }
            return null;
        }
        finally
        {
            rt.DbGate.Release();
        }
    }

    /// <summary>
    /// 排空：把截至当前的本机变更全部送达对端并确认已应用。
    ///  1) 先把此前已生产未推送的积压全部送达（限速推送）；
    ///  2) 做一次尾部日志备份（WITH NORECOVERY：取完库进入还原态——2022/2012 SP4 实测只读态下取尾日志同样成功，
    ///     库保持只读；两种状态都不可写），推送，并推送水位；
    ///  3) 轮询对端状态文件，直到对端报告「已应用到」最后一个送达的文件；预算内未到返回未排空原因（含还差多少）。
    /// 幂等、可取消：库已在还原态说明尾日志已取过，不再重复备份；取消后尾日志文件留在生产记录里，恢复后照常推送。
    /// </summary>
    public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        var transfer = SyncRuntime.Transfer;
        if (transfer is null) return "跨节点传输通道未就绪，无法排空";
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var deadline = DateTime.UtcNow + budget;
        var taskDir = EnsureTaskDir(job, rt);

        string drainedThrough;
        await WaitDbAbortingSeedAsync(rt, ct).ConfigureAwait(false);
        try
        {
            EnsureJournalLoaded(rt, taskDir);
            SetStatus(rt, "Syncing", "计划内切换：送达积压日志…");
            try
            {
                await PushProducedAsync(rt, transfer, taskDir, ct).ConfigureAwait(false);
            }
            catch (SqlServerError) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return $"积压的日志备份未能全部送达对端（{SafeMessage(ex)}）";
            }

            var state = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false);
            // 上一轮排空留下的尾日志标记：库已在还原态，或库已只读且此后没有新的日志备份时，它仍然有效
            var frozenTail = (ReadTextSafe(Path.Combine(taskDir, BackupLayout.FrozenMarkerFileName)) ?? "").Trim();
            var frozenReusable = LogBackupFile.IsLogBackup(frozenTail) && File.Exists(Path.Combine(taskDir, frozenTail))
                                 && string.CompareOrdinal(NewestProducedName(rt), frozenTail) <= 0;
            string tail;
            if (state == DbState.Restoring && frozenReusable)
            {
                // 上次排空已取过尾日志（进程重启后重入）：沿用盘上的冻结标记
                tail = frozenTail;
                lock (_gate) rt.Frozen = true;
            }
            else if (state == DbState.ReadOnly && frozenReusable)
            {
                // 只读库取过 NORECOVERY 尾日志后仍是只读 ONLINE（实测）：库不可写、此后没有新日志，上一轮的尾日志就是切换点
                tail = frozenTail;
                lock (_gate) rt.Frozen = true;
            }
            else
            {
                // 外层已持有 DbGate：尾日志备份直接做，与主循环的常规备份串行化（同一信号量不可重入，不能再次获取）
                SetStatus(rt, "Syncing", "计划内切换：备份尾部日志…");
                tail = await BackupLogAsync(rt, target, ConnectionStringOf(job, instance),
                    SqlText.QuoteIdentifier(db), taskDir, ct, tail: true).ConfigureAwait(false);
                AtomicWriteText(Path.Combine(taskDir, BackupLayout.FrozenMarkerFileName), tail + Environment.NewLine);
                lock (_gate) rt.Frozen = true;
            }
            try
            {
                await PushProducedAsync(rt, transfer, taskDir, ct).ConfigureAwait(false);
                var pushed = SnapshotLastPushed(rt);
                drainedThrough = string.CompareOrdinal(pushed, tail) >= 0 ? pushed : tail;
                await PushWatermarkAsync(transfer, taskDir, drainedThrough, ct).ConfigureAwait(false);
            }
            catch (SqlServerError) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return $"尾部日志 {tail} 未能全部送达对端（{SafeMessage(ex)}）";
            }
        }
        finally
        {
            rt.DbGate.Release();
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var peerState = PeerState.Parse(await ReadPeerTextAsync(transfer, Path.Combine(taskDir, BackupLayout.PeerStateFileName), ct).ConfigureAwait(false));
            if (drainedThrough.Length == 0 || string.CompareOrdinal(peerState.Applied, drainedThrough) >= 0)
                break; // 对端已应用到（或超过）最后一个送达的文件
            var remaining = Math.Max(0, ListLogBackups(taskDir, peerState.Applied, drainedThrough).Count);
            if (DateTime.UtcNow >= deadline)
            {
                var detail = peerState.Health == PeerState.Health.Unknown ? "对端状态文件不可读" : $"对端状态 {peerState.Health}，已应用到 {peerState.Applied}";
                return $"任务 [{job.Name}] 未排空：预算 {budget.TotalSeconds:0}s 内对端未确认应用尾部日志（目标 {drainedThrough}，还差 {remaining} 个文件；{detail}）";
            }
            if (peerState.Health is PeerState.Health.Broken or PeerState.Health.NotRestoring or PeerState.Health.Absent)
                return $"任务 [{job.Name}] 未排空：对端副本不可用（{peerState.Health}：{peerState.Reason}）";
            await Task.Delay(PeerAckPollInterval, ct).ConfigureAwait(false);
        }
        // 本机库已包含截至尾日志的全部内容：游标对齐，之后若回滚恢复，不会把已含有的日志再应用一遍
        lock (_gate)
        {
            if (string.CompareOrdinal(drainedThrough, rt.LastAppliedFile) > 0) rt.LastAppliedFile = drainedThrough;
            rt.Status.State = "Idle";
            rt.Status.Lag = $"计划内切换：已排空，对端已应用到 {drainedThrough}";
            rt.Status.LastError = null;
        }
        return null;
    }

    /// <summary>
    /// 解除冻结（切换中止回滚、排空后被要求恢复）：还原态 → 应用本机尾日志后恢复可写（切换点前的最后一笔写入不丢）；
    /// 只读 → 置回可写。幂等：已可写直接成功。
    /// 备角色下是空操作：引擎在成功降级之后也调用本钩子做收尾清理，此时库的只读/还原态正是备角色不变量要求的不可写态，
    /// 恢复可写会让刚降级的备库重新接受写入（这些写入在重新种子时被静默覆盖）。只清冻结标志、不碰库。
    /// </summary>
    public async Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var taskDir = EnsureTaskDir(job, rt);
        if (SnapshotRole(rt) == NodeRole.Standby)
        {
            lock (_gate)
            {
                rt.Frozen = false;
                rt.WritableConfirmed = false;
            }
            EventSink.Warn($"任务 [{job.Name}] 本节点是备角色，忽略解除冻结：本机数据库 {db} 保持不可写，等待主节点重新种子");
            return null;
        }
        await WaitDbAbortingSeedAsync(rt, ct).ConfigureAwait(false);
        try
        {
            var state = await QueryDbStateAsync(job, rt, force: true, ct).ConfigureAwait(false);
            if (state is null) return $"无法查询数据库 {db} 的状态（本机 SQL 实例不可达？），未解除冻结";
            if (state == DbState.Online)
            {
                ClearFrozen(rt);
                return null;
            }
            var recovered = await RecoverLocalDatabaseAsync(job, rt, target, ConnectionStringOf(job, instance),
                SqlText.QuoteIdentifier(db), taskDir, ct).ConfigureAwait(false);
            if (!recovered)
            {
                string? last;
                lock (_gate) last = rt.Status.LastError;
                return last ?? $"数据库 {db} 恢复可写失败";
            }
            ClearFrozen(rt);
            return null;
        }
        finally
        {
            rt.DbGate.Release();
        }
    }

    private void ClearFrozen(JobRuntime rt)
    {
        lock (_gate)
        {
            rt.Frozen = false;
            rt.WritableConfirmed = true;
            rt.CachedDbState = DbState.Online;
            rt.Status.LastError = null;
        }
    }

    // ---------- 对端副本探测（主侧） ----------

    /// <summary>
    /// 主侧据实探测「对端是否有健康的副本」：读对端任务目录里备侧写的状态文件（见 PeerState）。
    ///  - 种子已还原 / 追赶中 / 已追平 → 健康；
    ///  - 备侧被重新种子标志暂停（Reseeding）→ 本侧有种子在途即健康；没有则标志是陈旧的，替对端摘掉（副本无需重灌），
    ///    摘不掉按下面的不健康路径处理；
    ///  - 库不在还原态、库不存在、日志链断裂 → 没有可用副本，返回 false 让引擎重新种子；
    ///  - 状态文件读不到（旧版本对端、通道故障）→ 退回看对端的应用游标标记；探测自身异常 → true（宁可不重种子）。
    /// 重新种子有最短间隔节流：刚种子完不久对端又报不可用（典型是本库同时存在其它日志备份）时，
    /// 按间隔暂缓并给出针对性提示，而不是每分钟做一次全量重灌。
    /// </summary>
    public async Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        var transfer = SyncRuntime.Transfer;
        var taskDir = EnsureTaskDir(job, rt);
        if (transfer is null) return true;

        PeerState.Snapshot state;
        try
        {
            var text = await ReadPeerTextAsync(transfer, Path.Combine(taskDir, BackupLayout.PeerStateFileName), ct).ConfigureAwait(false);
            state = PeerState.Parse(text);
            if (state.Health == PeerState.Health.Unknown)
            {
                var marker = await ReadPeerAppliedMarkerAsync(transfer, taskDir, ct).ConfigureAwait(false);
                return marker.Length > 0;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return true; // 探测自身异常：宁可不重种子也不误触发全量推送
        }
        if (PeerState.IsHealthy(state.Health)) return true;
        if (state.Health == PeerState.Health.Reseeding)
        {
            // 备侧被重新种子标志暂停：本侧确有种子在途时它就是应有状态；没有的话标志是上一轮种子没收干净留下的
            // （对端还原阶段被服务停止取消等），替对端摘掉它，副本本身不需要重灌——摘不掉才交给下面的重种子路径
            if (SnapshotSeedRunning(rt)) return true;
            bool cleared;
            try { cleared = await ClearReseedingFlagAsync(transfer, taskDir).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException) { cleared = false; }
            if (cleared)
            {
                EventSink.Warn($"任务 [{job.Name}] 对端残留着上一轮种子的重新种子标志（本侧没有种子在途），已替它清除，备侧将恢复应用日志");
                return true;
            }
        }

        var minInterval = TimeSpan.FromSeconds(CfgInt(job, SettingsKeys.MinReseedIntervalSec, (int)MinReseedInterval.TotalSeconds, 0, 24 * 3600));
        DateTime lastSeed;
        lock (_gate) lastSeed = rt.LastSeedCompletedUtc;
        if (DateTime.UtcNow - lastSeed < minInterval)
        {
            bool emit;
            lock (_gate)
            {
                emit = DateTime.UtcNow - rt.LastReseedHoldWarnUtc >= EventEmitInterval;
                if (emit) rt.LastReseedHoldWarnUtc = DateTime.UtcNow;
            }
            if (emit)
            {
                var hint = "";
                try
                {
                    var instance = Cfg(job, SettingsKeys.Instance, ".");
                    hint = await DescribeForeignLogBackupsAsync(TargetOf(instance), ConnectionStringOf(job, instance),
                        Cfg(job, SettingsKeys.Database), BackupDirOf(job), (int)Math.Max(1, (DateTime.UtcNow - lastSeed).TotalHours + 1)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { hint = ""; }
                EventSink.Warn($"任务 [{job.Name}] 对端副本不可用（{state.Health}：{state.Reason}），但 {minInterval.TotalMinutes:0} 分钟前刚完成过种子，暂不重复重种子。"
                    + (hint.Length > 0
                        ? $"本库在此期间有不由本模块产生的日志备份：{hint}——其它日志备份会反复截断本模块的日志链，请先停用它们"
                        : "若反复出现，请检查主库上是否有其它日志备份（维护计划/备份软件/手工 BACKUP LOG）"));
            }
            return true;
        }

        EventSink.Warn($"任务 [{job.Name}] 对端副本不可用（{state.Health}：{state.Reason}），将重新推送种子");
        return false;
    }

    /// <summary>生产记录里最大的文件名（没有返回空串）。</summary>
    private string NewestProducedName(JobRuntime rt)
    {
        lock (_gate)
        {
            var newest = rt.Produced.Keys.Concat(new[] { rt.LastPushedFile }).OrderBy(k => k, StringComparer.Ordinal).LastOrDefault();
            return newest ?? "";
        }
    }

    /// <summary>重新种子最短间隔的缺省值（Settings[MinReseedIntervalSec] 未设时）。</summary>
    internal static TimeSpan MinReseedInterval = TimeSpan.FromMinutes(10);
}
