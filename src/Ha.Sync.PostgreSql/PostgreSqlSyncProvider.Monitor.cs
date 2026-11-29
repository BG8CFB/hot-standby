using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 启动与监视循环（每 2s 刷一次状态；复制槽整理每分钟一次）。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    /// <summary>监视循环连续多少次连不上本机库就把任务置 Error（单次抖动不报）。</summary>
    internal const int UnreachableErrorThreshold = 3;

    public async Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        lock (_lock) st.Role = role;
        // 崩溃/长期无人消费的残留清理（节点长期离线或任务已删除后的孤儿「等待全量种子」标记）
        SweepStaleAwaitReseedMarkers(Path.Combine(ConfigRoot, "pg-seed"), StaleArtifactAge);
        if (role == NodeRole.Standby)
            await StartAsStandbyAsync(job, st, s, ct);
        else
        {
            TryDeleteFileQuiet(AwaitReseedMarkerPath(job.Id)); // 以主角色运行：本机不再是种子的接收方
            // 主库必须可写：上次计划内切换的冻结可能残留在 postgresql.auto.conf（解除冻结时连接瞬断、冻结之后服务被杀）。
            // 尽力撤销，失败交给监视循环的第一拍（它同样会做）；复制槽与保留上限也在那里整理，不阻塞角色迁移
            try
            {
                await using var admin = await OpenLocal(s, ct);
                var thawErr = await ClearFreezeAsync(admin, ct);
                lock (_lock) st.Frozen = false;
                if (thawErr is not null) EventSink.Warn($"任务 {job.Id} 主角色启动：{thawErr}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 实例暂不可达：监视循环会再试 */ }
            SetStatus(st, "Syncing", lag: "主库运行中");
        }
        StartMonitor(job, st, role);
    }

    /// <summary>
    /// 进入备角色：有种子就恢复；没有种子而本机仍是可写实例（离线翻转：对端接管期间本机未走 Demote，或上次降级
    /// 在 pg_rewind 之前就失败）时，复用降级机制 pg_rewind 重指对端——仅限曾种子过的节点或明确待重试降级的节点：
    /// 全新未种子备机与对端没有共同时间线，rewind 必败且耗时 60s，还会把标记压回 false，恰好错过主侧种子的推送窗口。
    /// 未种子备机的正确路径是等种子。本机可写时先收敛为只读：等待期间落到本机的写入会在恢复时被无声抹掉。
    /// </summary>
    private async Task StartAsStandbyAsync(SyncJobDefinition job, JobState st, PgJobSettings s, CancellationToken ct)
    {
        if (await HandleSeedOnStandbyAsync(job, st, s, ct))
            return; // 恢复流程已内联完成（恢复内联 await，StartMonitor 在它之后才启动，不与监视循环重入）

        if (File.Exists(Path.Combine(SeedDir(job.Id), RestoreCmdFile)))
            return; // 种子在但处于退避等待期：状态已由 HandleSeedOnStandbyAsync 写明

        bool seededBefore, rejoinPending;
        lock (_lock) { seededBefore = st.Status.InitialSyncDone; rejoinPending = st.RejoinPending; }

        // 本机已经是恢复态（刚被 Demote 重指过，或上次就是备库）：无事可做
        bool inRecovery;
        try { inRecovery = (await ReadLocalStandbyViewAsync(s, ct)).InRecovery; }
        catch (Exception ex) when (ex is not OperationCanceledException) { inRecovery = false; }
        if (inRecovery)
        {
            SetStatus(st, "Syncing", lag: "备库运行中");
            return;
        }
        try
        {
            await using var admin = await OpenLocal(s, ct);
            await ConvergeToStandbyReadOnlyAsync(admin, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* 实例不可达：监视循环按 Error 上报 */ }

        var peer = s.Peer;
        if ((seededBefore || rejoinPending) && (TcpProbeOverride is not null
                ? TcpProbeOverride(peer.Host, peer.Port)
                : TcpProbe(peer.Host, peer.Port, TimeSpan.FromSeconds(3))))
        {
            SetStatus(st, "Syncing", lag: rejoinPending ? "以备角色重试降级：pg_rewind 重指对端…" : "离线翻转后回加入：pg_rewind 重指对端…");
            var rewindErr = await DemoteAsync(job, peer.Host);
            // 失败路径返回非 null 且 InitialSyncDone=false；rewind 失败但已标记待种子的路径返回 null、状态 Idle
            if (rewindErr is not null) return;
        }
        else
        {
            SetStatus(st, "Idle", lag: "等待主节点推送初始数据");
        }
    }

    private void StartMonitor(SyncJobDefinition job, JobState st, NodeRole role)
    {
        lock (_lock)
        {
            st.MonitorCts?.Cancel();
            var cts = new CancellationTokenSource();
            st.MonitorCts = cts;
            _ = Task.Run(async () =>
            {
                var nextSlotCheck = DateTime.MinValue;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        if (role == NodeRole.Standby)
                        {
                            if (!await HandleSeedOnStandbyAsync(job, st, Settings(job), cts.Token))
                                await RefreshStatusAsync(job, st, cts.Token);
                        }
                        else
                            await RefreshStatusAsync(job, st, cts.Token);

                        if (DateTime.UtcNow >= nextSlotCheck)
                        {
                            nextSlotCheck = DateTime.UtcNow + SlotCheckInterval;
                            await SlotHousekeepingAsync(job, st, cts.Token);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* 单次刷新失败保持旧状态 */ }
                    // 持续 Error 周期上报放在刷新之外：DB 连不上（刷新必抛被吞）时恰恰是最该报的时刻
                    try { EmitErrorPeriodically(job, st); } catch { /* 事件订阅方异常不影响循环 */ }
                    try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }, cts.Token);
        }
    }

    /// <summary>滞后超阈值告警（限频 5 分钟）：主侧=备端回放延迟，备侧=事务回放延迟。阈值 Settings[lagWarnSec]，默认 300s。</summary>
    private void EmitLagWarnIfNeeded(SyncJobDefinition job, JobState st)
    {
        int? lagSec;
        lock (_lock) lagSec = st.Status.LagSeconds;
        var lagWarnSec = PgSettingKeys.GetLagWarnSec(job);
        if (lagSec is null || lagSec < lagWarnSec) return;
        lock (_lock)
        {
            if (DateTime.UtcNow - st.LastLagWarnUtc < EventEmitInterval) return;
            st.LastLagWarnUtc = DateTime.UtcNow;
        }
        EventSink.Warn($"同步滞后 {lagSec}s 超阈值 {lagWarnSec}s（任务 [{job.Name}]）");
    }

    /// <summary>持续 Error 状态周期上报（限频 5 分钟）：进入 Error 报一次，之后每 5 分钟提醒，直到恢复。</summary>
    private void EmitErrorPeriodically(SyncJobDefinition job, JobState st)
    {
        string? err;
        lock (_lock)
        {
            err = st.Status.LastError;
            if (err is null) return;
            if (DateTime.UtcNow - st.LastErrorEmitUtc < EventEmitInterval) return;
            st.LastErrorEmitUtc = DateTime.UtcNow;
        }
        EventSink.Error($"任务 [{job.Name}] 同步持续异常（每 5 分钟限频上报）: {err}");
    }

    /// <summary>限频告警（同类每 5 分钟一条）：对端探测失败 / 复制槽保留 WAL 超限。</summary>
    private void EmitWarnThrottled(JobState st, SyncJobDefinition job, string message, bool slotWarning = false)
    {
        lock (_lock)
        {
            var last = slotWarning ? st.LastSlotWarnUtc : st.LastPeerWarnUtc;
            if (DateTime.UtcNow - last < EventEmitInterval) return;
            if (slotWarning) st.LastSlotWarnUtc = DateTime.UtcNow;
            else st.LastPeerWarnUtc = DateTime.UtcNow;
        }
        EventSink.Warn($"任务 [{job.Name}] {message}");
    }

    /// <summary>主库「非冻结的只读」自愈尝试的最小间隔：恢复不了（postgresql.conf 里写死只读）时不该每 2s 发一轮语句。</summary>
    internal static TimeSpan ReadOnlyHealInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 刷新任务状态。备侧（恢复态）：接收器 streaming 且已回放全部已接收 WAL = CaughtUp（自动回切门控按它计时）。
    /// 备角色但本机不是恢复态：降级未完成的旧主（仍可写）→ Error、回撤就绪、收敛只读；从未种子的待种子实例 → Idle 等待；
    /// 两者都不走主库分支（会把降级失败的 Error 冲成「等待备节点连接」）。
    /// 主侧：只有 streaming 的 walsender 才算备机连入；default_transaction_read_only=on 而并非计划内切换冻结 → 自愈并告警。
    /// 本机库连不上累计 3 次置 Error（不再停留最后一次成功读数），恢复连接时发恢复事件。
    /// </summary>
    private async Task RefreshStatusAsync(SyncJobDefinition job, JobState st, CancellationToken ct)
    {
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, ct);
            var inRecovery = string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase);
            NodeRole role;
            lock (_lock) role = st.Role;

            if (!inRecovery && role == NodeRole.Standby)
            {
                bool wasDone, rejoinPending, keepError;
                lock (_lock) { wasDone = st.Status.InitialSyncDone; rejoinPending = st.RejoinPending; keepError = st.Status.State == "Error"; }
                if (wasDone) MarkInitialSyncDone(st, job.Id, false); // 可写的旧主不是可接管的副本
                try { await ConvergeToStandbyReadOnlyAsync(admin, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { EventSink.Warn($"任务 {job.Id} 未能把本机实例收敛为只读: {Trunc(Describe(ex), 160)}"); }
                lock (_lock) st.RefreshFailures = 0;
                if (wasDone || rejoinPending)
                    FailIfNew(st, "本机不是备库（pg_is_in_recovery()=false）：降级未完成，本机仍是带着接管窗口写入的旧主，不能作为可接管的副本；已置只读，"
                        + "下次以备角色启动时重试 pg_rewind，或等待主节点重新种子");
                else if (!keepError)
                    SetStatus(st, "Idle", lag: "等待主节点推送初始数据（本机实例尚未恢复为备库，此期间不是可接管的副本）");
                return;
            }

            if (inRecovery)
            {
                // 备侧口径见 PgReplicationLogic.EvaluateStandby：pg_stat_wal_receiver 没有延迟列（10~17 全系都没有），
                // 回放延迟用「最后一条已回放事务距今」，但只在实际有未回放 WAL 时才报——主库空闲时读数不得无限增大。
                var view = await ReadStandbyViewAsync(admin, ct);
                var now = DateTime.UtcNow;
                var (state, lagSec, lagText) = PgReplicationLogic.EvaluateStandby(view, now);
                RecordStreamingObservation(st, view, now);

                // 「真实 streaming」= 本机已持有完整副本的事实源之一：外部预置（部署脚本 basebackup 直灌）的流备
                // 没有种子文件可等、也没有恢复路径经过，标记永假 → 接管守卫永久阻断。
                // pg_rewind 后「起了但没连上」的节点同样在这里等：流复制建立那一刻才算持有完整副本
                bool markStreaming;
                lock (_lock)
                {
                    st.Status.State = state;
                    st.Status.Lag = lagText;
                    st.Status.LagSeconds = lagSec;
                    st.Status.LastError = null;
                    if (state == "CaughtUp") st.Status.LastSyncUtc = now;
                    markStreaming = PgReplicationLogic.IsStreaming(view.ReceiverStatus) && !st.Status.InitialSyncDone;
                    if (markStreaming) st.Status.InitialSyncDone = true;
                }
                if (markStreaming)
                {
                    NodeStateStore.SetInitialSyncDone(job.Id, true);
                    EventSink.Info($"任务 {job.Id} 已处于流复制状态，视同初始全量完成");
                }
            }
            else
            {
                // 主侧：pg_stat_replication（replay_lag 列真实存在，10+）里只有 state=streaming 的行才是备机连入——
                // backup 是本机 pg_basebackup 自己的 walsender，startup/catchup 是还在建立连接/追赶，都不是「已建立」。
                // replay_lag 为备端回放延迟 interval（备端空闲时 NULL→LagSeconds 置 null=未知，而非 0）
                var rows = await GetReplicationRowsAsync(admin, ct);
                var streaming = rows.FirstOrDefault(r => TryGet(r, "state").Equals("streaming", StringComparison.OrdinalIgnoreCase));
                var connecting = rows.Where(r => !ReferenceEquals(r, streaming))
                    .Select(r => TryGet(r, "state")).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string? seedNote;
                lock (_lock) seedNote = st.SeedNote;

                // 主库只读监测（计划内切换的冻结是切换流程的一部分，不是故障）
                var readOnly = IsReadOnlyOn(await admin.ShowAsync(FreezeGuc, ct));
                bool frozen, tryHeal;
                var now = DateTime.UtcNow;
                lock (_lock)
                {
                    frozen = st.Frozen;
                    tryHeal = readOnly && !frozen && now - st.LastReadOnlyHealUtc >= ReadOnlyHealInterval;
                    if (tryHeal) st.LastReadOnlyHealUtc = now;
                }
                var readOnlyError = "主库处于只读状态（default_transaction_read_only=on）且并非计划内切换冻结，业务写入全部被拒（25006）";
                if (readOnly && frozen)
                {
                    lock (_lock)
                    {
                        st.Status.State = "Syncing";
                        st.Status.Lag = "计划内切换：本机写入已冻结，排空中";
                        st.Status.LastError = null;
                        st.Status.LagSeconds = null;
                    }
                }
                else
                {
                    if (tryHeal)
                    {
                        // 解除冻结时连接瞬断只留下一行错误日志、冻结之后服务被杀重启前的窗口、Unfreeze 之后别的进程又写了 on——
                        // 没有人会再解除它。ALTER SYSTEM 写进了 postgresql.auto.conf，重启 PG 也只读。按不变量恢复可写
                        try
                        {
                            var healErr = await ClearFreezeAsync(admin, ct);
                            readOnly = IsReadOnlyOn(await admin.ShowAsync(FreezeGuc, ct));
                            if (!readOnly) EventSink.Warn($"任务 {job.Id} {readOnlyError}；已撤销 default_transaction_read_only 并重载，恢复可写");
                            else readOnlyError += "；已尝试 ALTER SYSTEM RESET 并重载但仍为 on（postgresql.conf 里写有该项，请手工改为 off 后重载）" + (healErr is null ? "" : $"：{healErr}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            readOnlyError += $"；恢复可写失败: {Trunc(Describe(ex), 160)}";
                        }
                    }
                    lock (_lock)
                    {
                        if (readOnly)
                        {
                            var prev = st.Status.State;
                            st.Status.State = "Error";
                            st.Status.LastError = readOnlyError;
                            st.Status.Lag = "主库只读：业务写入被拒";
                            st.Status.LagSeconds = null;
                            if (prev != "Error") EventSink.Error($"任务 {job.Id} {readOnlyError}");
                        }
                        else if (streaming is null)
                        {
                            st.Status.State = "Syncing";
                            st.Status.Lag = connecting.Count > 0
                                ? $"备端连接中（{string.Join("/", connecting)}），尚未进入 streaming"
                                : seedNote is null ? "等待备节点连接" : $"等待备节点连接（{seedNote}）";
                            st.Status.LagSeconds = null;
                            if (st.Status.LastError is not null && st.Status.LastError.StartsWith("主库只读", StringComparison.Ordinal)) st.Status.LastError = null;
                        }
                        else
                        {
                            var lagText = streaming.TryGetValue("replay_lag", out var v) && v.Length > 0 ? $"备端延迟 {v}" : "备端已连接";
                            st.Status.State = "CaughtUp";
                            st.Status.Lag = $"{lagText}（streaming）";
                            st.Status.LagSeconds = streaming.TryGetValue("replay_lag_sec", out var sec)
                                && int.TryParse(sec, out var secVal) ? secVal : null;
                            st.Status.LastError = null;
                            st.Status.LastSyncUtc = DateTime.UtcNow;
                        }
                    }
                }
            }
            EmitLagWarnIfNeeded(job, st);

            // 整轮刷新成功才清零连续失败计数（放在第一条查询之前清零会让计数永远数不到阈值）
            bool recovered;
            lock (_lock)
            {
                st.RefreshFailures = 0;
                recovered = st.UnreachableReported;
                st.UnreachableReported = false;
            }
            if (recovered)
                EventSink.Info($"任务 [{job.Name}] 本机 PostgreSQL 已恢复连接（{s.Local.Describe}）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            bool markError;
            lock (_lock)
            {
                st.RefreshFailures++;
                markError = st.RefreshFailures == UnreachableErrorThreshold;
                st.UnreachableReported |= markError;
            }
            if (markError)
                Fail(st, $"无法连接本机 PostgreSQL {s.Local.Describe}（{Trunc(Describe(ex), 160)}）——实例可能已停止，或端口/口令配置有误");
        }
    }

    /// <summary>同一个错误持续存在时不重复发即时事件（持续 Error 的周期上报由 EmitErrorPeriodically 负责，5 分钟一次）。</summary>
    private void FailIfNew(JobState st, string err)
    {
        bool same;
        lock (_lock)
        {
            same = st.Status.State == "Error" && st.Status.LastError == err;
            if (same) return;
        }
        Fail(st, err);
    }
}
