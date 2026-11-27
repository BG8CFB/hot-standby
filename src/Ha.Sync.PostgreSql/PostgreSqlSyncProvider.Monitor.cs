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
        st.Role = role;
        if (role == NodeRole.Standby)
            await StartAsStandbyAsync(job, st, s, ct);
        else
        {
            // 主库：复制槽与保留上限由监视循环的第一拍整理（不阻塞引擎的角色迁移）
            SetStatus(st, "Syncing", lag: "主库运行中");
        }
        StartMonitor(job, st, role);
    }

    /// <summary>
    /// 进入备角色：有种子就恢复；没有种子而本机仍是可写实例（离线翻转：对端接管期间本机未走 Demote）时，
    /// 复用降级机制 pg_rewind 重指对端——仅限曾种子过的节点：全新未种子备机与对端没有共同时间线，rewind 必败
    /// 且耗时 60s，还会把标记压回 false，恰好错过主侧种子的推送窗口。未种子备机的正确路径是等种子。
    /// </summary>
    private async Task StartAsStandbyAsync(SyncJobDefinition job, JobState st, PgJobSettings s, CancellationToken ct)
    {
        if (await HandleSeedOnStandbyAsync(job, st, s, ct))
            return; // 恢复流程已内联完成（恢复内联 await，StartMonitor 在它之后才启动，不与监视循环重入）

        if (File.Exists(Path.Combine(SeedDir(job.Id), RestoreCmdFile)))
            return; // 种子在但处于退避等待期：状态已由 HandleSeedOnStandbyAsync 写明

        bool seededBefore;
        lock (_lock) seededBefore = st.Status.InitialSyncDone;

        // 本机已经是恢复态（刚被 Demote 重指过，或上次就是备库）：无事可做
        bool inRecovery;
        try { inRecovery = (await ReadLocalStandbyViewAsync(s, ct)).InRecovery; }
        catch (Exception ex) when (ex is not OperationCanceledException) { inRecovery = false; }
        if (inRecovery)
        {
            SetStatus(st, "Syncing", lag: "备库运行中");
            return;
        }

        var peer = s.Peer;
        if (seededBefore && (TcpProbeOverride is not null
                ? TcpProbeOverride(peer.Host, peer.Port)
                : TcpProbe(peer.Host, peer.Port, TimeSpan.FromSeconds(3))))
        {
            SetStatus(st, "Syncing", lag: "离线翻转后回加入：pg_rewind 重指对端…");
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

    /// <summary>
    /// 刷新任务状态。备侧：接收器 streaming 且已回放全部已接收 WAL = CaughtUp（自动回切门控按它计时）；
    /// 主侧：pg_stat_replication 有备机连入即 CaughtUp。本机库连不上累计 3 次置 Error（不再停留最后一次成功读数），
    /// 恢复连接时发恢复事件。
    /// </summary>
    private async Task RefreshStatusAsync(SyncJobDefinition job, JobState st, CancellationToken ct)
    {
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, ct);
            var inRecovery = string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase);
            if (inRecovery)
            {
                // 备侧口径见 PgReplicationLogic.EvaluateStandby：pg_stat_wal_receiver 没有延迟列（10~17 全系都没有），
                // 回放延迟用「最后一条已回放事务距今」，但只在实际有未回放 WAL 时才报——主库空闲时读数不得无限增大。
                var view = await ReadStandbyViewAsync(admin, ct);
                var now = DateTime.UtcNow;
                var (state, lagSec, lagText) = PgReplicationLogic.EvaluateStandby(view, now);
                RecordStreamingObservation(st, view, now);

                // 「真实 streaming」= 本机已持有完整副本的事实源之一：外部预置（部署脚本 basebackup 直灌）的流备
                // 没有种子文件可等、也没有恢复路径经过，标记永假 → 接管守卫永久阻断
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
                // 主侧：pg_stat_replication（replay_lag 列真实存在，10+）有备机连入即已建立；
                // replay_lag 为备端回放延迟 interval（备端空闲时 NULL→LagSeconds 置 null=未知，而非 0）
                var rows = await GetReplicationRowsAsync(admin, ct);
                lock (_lock)
                {
                    if (rows.Count == 0)
                    {
                        st.Status.State = "Syncing";
                        st.Status.Lag = st.SeedNote is null ? "等待备节点连接" : $"等待备节点连接（{st.SeedNote}）";
                        st.Status.LagSeconds = null;
                    }
                    else
                    {
                        var row = rows[0];
                        var lagText = row.TryGetValue("replay_lag", out var v) && v.Length > 0 ? $"备端延迟 {v}" : "备端已连接";
                        var stateVal = row.TryGetValue("state", out var sv) ? sv : "?";
                        st.Status.State = "CaughtUp";
                        st.Status.Lag = $"{lagText}（{stateVal}）";
                        st.Status.LagSeconds = row.TryGetValue("replay_lag_sec", out var sec)
                            && int.TryParse(sec, out var secVal) ? secVal : null;
                        st.Status.LastError = null;
                        st.Status.LastSyncUtc = DateTime.UtcNow;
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
}
