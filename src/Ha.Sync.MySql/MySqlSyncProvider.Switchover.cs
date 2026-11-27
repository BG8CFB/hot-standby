using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// 计划内切换钩子（IPlannedSwitchoverHook）。
/// 只在当前主机上执行：冻结（实例置只读）→ 排空（等到对端已应用本机当前位点）→ 解除（回滚时置回）。
/// 为什么需要：此前的倒换是「备先升主、旧主后降级」，两步之间旧主仍可写，那几百毫秒到几秒的事务
/// 只存在于旧主——GTID 自动定位不会把它们送到新主，降级时分叉检测只能把旧主挂起等人工裁决。
/// 先冻结再排空，切换时刻就不存在「旧主有、新主没有」的数据。三个方法幂等、可取消，被取消时返回
/// 中文原因而不抛出。
/// </summary>
public sealed partial class MySqlSyncProvider
{
    /// <summary>排空轮询间隔：对端应用进度每 500ms 看一次（副本 SQL 线程追平通常是亚秒级）。</summary>
    internal static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 冻结本机写入：实例置 super_read_only + read_only。幂等（重复执行无副作用）。
    /// 不问本机当前是什么角色：计划内切换要求「本机不再产生新变更」，任务尚未启动或刚翻转时
    /// 置只读也是安全方向。只改运行时值、不写 my.ini——这是切换期间的临时状态，不是备机身份。
    /// </summary>
    public async Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct);
            lock (_lock) st.SwitchoverFrozen = true;
            SetStatus(st, "Syncing", lag: "计划内切换：本机写入已冻结，等待对端排空");
            EventSink.Info($"任务 {job.Id} 计划内切换：本机写入已冻结");
            return null;
        }
        catch (OperationCanceledException)
        {
            return $"任务 [{job.Name}] 冻结写入被取消";
        }
        catch (MySqlException ex)
        {
            return $"任务 [{job.Name}] 冻结写入失败: {DescribeMySqlError(ex)}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"任务 [{job.Name}] 冻结写入失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 排空：等到对端已应用「冻结时刻本机的位点」。GTID 模式比集合包含（本机 gtid_executed ⊆ 对端
    /// gtid_executed）；位点模式比坐标（对端 SQL 线程的执行位点到达或越过本机当前 binlog 位点）。
    /// 对端的复制线程带错停止、复制的不是本机、没配复制——等不出结果的状态立即返回；对端暂时连不上、
    /// 还在追赶——轮询到预算用尽再返回。返回 null=已排空；否则为中文原因（含任务名与还差多少）。
    /// </summary>
    public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var name = $"任务 [{job.Name}]";
        var sw = Stopwatch.StartNew();
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            var gtid = await admin.IsGtidEnabledAsync(ct);
            string targetSet = "";
            DumpCoordinates target = default;
            if (gtid)
            {
                targetSet = await admin.GetGtidExecutedAsync(ct);
            }
            else
            {
                var coords = await admin.GetBinlogCoordinatesAsync(ct);
                if (coords is null) return $"{name} 未排空：本机未开启 binlog，无法确定排空位点";
                target = coords.Value;
            }
            var myUuid = (await admin.GetServerUuidAsync(ct)).Trim();

            string lastReason = gtid ? "尚未读到对端的 GTID 执行集合" : "尚未读到对端的复制状态";
            while (sw.Elapsed < budget)
            {
                try
                {
                    // 每轮新开对端管理连接：短查询，对端重启后也不复用死连接
                    await using var peer = await MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, ct);
                    string? reason;
                    var retryable = true;
                    if (gtid)
                    {
                        var outstanding = SqlText.GtidDifference(targetSet, await peer.GetGtidExecutedAsync(ct));
                        reason = outstanding.Count == 0 ? null : DescribeOutstanding(outstanding);
                    }
                    else
                    {
                        var (text, canRetry) = PositionDrainReason(
                            await peer.GetReplicaStatusAsync(ct), myUuid, EffectivePeerHost(s), s, target);
                        reason = text;
                        retryable = canRetry;
                    }
                    if (reason is null) return null;
                    if (!retryable) return $"{name} 未排空：{reason}";
                    lastReason = reason;
                }
                catch (MySqlException ex)
                {
                    lastReason = $"无法连接对端 MySQL {EffectivePeerHost(s)}:{s.PeerPort}（{DescribeMySqlError(ex)}）";
                }
                var remaining = budget - sw.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(DrainPollInterval < remaining ? DrainPollInterval : remaining, ct);
            }
            return $"{name} 未排空（{budget.TotalSeconds:0}s 预算内未排平）：{lastReason}";
        }
        catch (OperationCanceledException)
        {
            return $"{name} 排空被取消";
        }
        catch (MySqlException ex)
        {
            return $"{name} 未排空：访问本机 MySQL 失败（{DescribeMySqlError(ex)}）";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"{name} 未排空：{ex.Message}";
        }
    }

    /// <summary>集合差 → 「还有 N 个事务未应用（GTID …）」。</summary>
    internal static string DescribeOutstanding(IReadOnlyList<(string Sid, SqlText.GtidInterval Interval)> outstanding)
    {
        long count = 0;
        foreach (var (_, iv) in outstanding) count += iv.Count;
        return $"对端还有 {count} 个事务未应用（GTID {SqlText.DescribeGtidDifference(outstanding, 3)}）";
    }

    /// <summary>位点模式的排空判定（纯函数）：null=对端已应用到目标位点；否则为 (原因, 继续等是否有意义)。
    /// 等不出结果的状态（没配复制、复制的不是本机、线程带错停止）不再占用预算；还在追赶或在重连才有意义等。</summary>
    internal static (string? Reason, bool Retryable) PositionDrainReason(
        ReplicaStatus? rs, string myUuid, string sourceHost, MySqlJobSettings s, DumpCoordinates target)
    {
        if (rs is null) return ("对端尚未配置复制", false);
        var pointsAtMe = rs.Value.SourceUuid.Length > 0
            ? myUuid.Length > 0 && string.Equals(rs.Value.SourceUuid.Trim(), myUuid, StringComparison.OrdinalIgnoreCase)
            : IsLocalReplicationSource(rs.Value.SourceHost, rs.Value.SourcePort, s);
        if (!pointsAtMe) return ($"对端复制的不是本机（当前指向 {rs.Value.SourceHost}:{rs.Value.SourcePort}）", false);
        if (rs.Value.SqlBroken) return ($"对端复制 SQL 线程已停止: {rs.Value.LastError}", false);
        if (rs.Value.IoStopped) return ($"对端复制 IO 线程已停止: {rs.Value.LastError}", false);
        if (rs.Value.IoErrno != 0 && rs.Value.IoErrorIsConfigural)
            return ($"对端复制 IO 线程认证失败: {rs.Value.LastError}", false);
        if (SqlText.HasReachedPosition(rs.Value.ExecSourceLogPos, rs.Value.RelaySourceLogFile, target.LogPos, target.LogFile))
            return (null, false); // 已排平
        return ($"对端已应用到 {rs.Value.RelaySourceLogFile}:{rs.Value.ExecSourceLogPos}，尚差到 {target.LogFile}:{target.LogPos}", true);
    }

    /// <summary>
    /// 解除冻结（切换中止回滚、或排空后被要求恢复）：把实例置回可写。幂等。
    /// 冻结不是本钩子设的、或者本机已经完成降级成了副本，就不动——副本必须保持只读。
    /// </summary>
    public async Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        bool frozenByHook, standby;
        lock (_lock)
        {
            frozenByHook = st.SwitchoverFrozen;
            standby = st.Role == NodeRole.Standby;
            st.SwitchoverFrozen = false;
        }
        if (!frozenByHook || standby) return null;
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
            SetStatus(st, "CaughtUp", lag: "主库运行中");
            EventSink.Info($"任务 {job.Id} 计划内切换：本机写入冻结已解除");
            return null;
        }
        catch (OperationCanceledException)
        {
            return $"任务 [{job.Name}] 解除冻结被取消";
        }
        catch (MySqlException ex)
        {
            return $"任务 [{job.Name}] 解除冻结失败: {DescribeMySqlError(ex)}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"任务 [{job.Name}] 解除冻结失败: {ex.Message}";
        }
    }
}
