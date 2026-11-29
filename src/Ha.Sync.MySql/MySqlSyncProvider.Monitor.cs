using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// 运行期观测：副本状态 → 任务状态/就绪信号、状态监视循环、接管前追平、滞后门控，以及复制挂载原语。
/// 就绪判据（ReplicaReady）只认「本机 IO 与 SQL 线程都在运行且无错误」的观测。源库宕机时 IO 线程必然是
/// Connecting + 连接类错误（8.0 实测 Last_IO_Errno=2003、Seconds_Behind_Source=NULL），这是故障切换的
/// 常态而不是副本失效，不能据此撤销就绪——否则主机一死，备机的接管会被自己的守卫拦住。
/// </summary>
public sealed partial class MySqlSyncProvider
{
    /// <summary>复制线程确认窗（START REPLICA 之后等 IO/SQL 线程起来的时间）。internal 可写仅供测试收紧。</summary>
    internal static TimeSpan ReplicaHandshakeWindow = TimeSpan.FromSeconds(15);

    /// <summary>把一次副本状态观测落进任务状态：就绪时刻、State/Lag/LagSeconds。
    /// rs=null（未配置复制）清就绪；健康刷新就绪；SQL 线程停摆/带错或 IO 线程鉴权类错误撤销就绪；
    /// IO 连接类错误不动就绪。进入 Error 的瞬间外发一次事件。</summary>
    internal void ApplyReplicaObservation(JobState st, ReplicaStatus? rs)
    {
        bool raiseError;
        lock (_lock)
        {
            var prev = st.Status.State;
            st.MonitorFailures = 0;
            var est = SqlText.EstimateLagSeconds(rs);
            st.Status.LagSeconds = est is null ? null : (int)Math.Min(est.Value, int.MaxValue);

            if (st.HoldReason is not null)
            {
                st.ReplicaAttachedUtc = null;
                st.Status.State = "Error";
                st.Status.LastError = st.HoldReason;
                st.Status.Lag = "数据分叉待人工裁决（未挂载复制）";
                raiseError = prev != "Error";
            }
            else if (rs is null)
            {
                st.ReplicaAttachedUtc = null;
                st.Status.State = "Idle";
                st.Status.LastError = null;
                st.Status.Lag = st.AwaitingReseedReason ?? "未配置复制";
                raiseError = false;
            }
            else
            {
                if (rs.Value.IsHealthy) st.ReplicaAttachedUtc = DateTime.UtcNow;
                else if (rs.Value.SqlBroken || rs.Value.IoStopped || (rs.Value.IoErrno != 0 && rs.Value.IoErrorIsConfigural))
                    st.ReplicaAttachedUtc = null;

                if (!rs.Value.IsHealthy)
                {
                    st.Status.State = "Error";
                    st.Status.LastError = SqlText.DescribeLag(rs);
                    st.Status.Lag = SqlText.DescribeLag(rs);
                    raiseError = prev != "Error";
                }
                else
                {
                    var caughtUp = SqlText.IsCaughtUp(rs);
                    st.Status.State = caughtUp ? "CaughtUp" : "Syncing";
                    st.Status.Lag = caughtUp ? "" : SqlText.DescribeLag(rs);
                    st.Status.LastError = null;
                    if (caughtUp) st.Status.LastSyncUtc = DateTime.UtcNow;
                    raiseError = false;
                }
            }
        }
        if (raiseError) EventSink.Warn($"任务 {st.Status.JobId} 复制线程异常或副本状态异常: {st.Status.LastError}");
    }

    private async Task RefreshReplicaStatus(JobState st, MySqlAdminClient admin, CancellationToken ct) =>
        ApplyReplicaObservation(st, await admin.GetReplicaStatusAsync(ct));

    /// <summary>测试入口：以给定角色直接灌一次副本状态观测（不触库），驱动就绪信号与状态文案。</summary>
    internal void ObserveReplica(string jobId, NodeRole role, ReplicaStatus? rs)
    {
        var st = StateFor(jobId);
        lock (_lock) st.Role = role;
        ApplyReplicaObservation(st, rs);
    }

    /// <summary>监视循环连续连不上本机 MySQL 达到阈值：状态置 Error、LastError 指向本机连接、清就绪，
    /// 并在恢复时发恢复通知（只在外发事件的那一轮记录，2s 轮询不刷屏）。</summary>
    private void NoteMonitorFailure(JobState st, Exception ex)
    {
        string? message = null;
        lock (_lock)
        {
            st.MonitorFailures++;
            if (st.MonitorFailures == MonitorFailureThreshold)
            {
                st.Status.State = "Error";
                st.Status.LastError = $"无法连接本机 MySQL（连续 {st.MonitorFailures} 次刷新失败）: {ex.Message}";
                st.Status.Lag = "本机 MySQL 不可达，滞后与同步时间不再更新";
                st.ReplicaAttachedUtc = null;
                message = st.Status.LastError;
            }
            else if (st.MonitorFailures > MonitorFailureThreshold && st.MonitorFailures % 150 == 0) // 约 5 分钟一次
            {
                message = $"本机 MySQL 仍不可达（已连续 {st.MonitorFailures} 次刷新失败）: {ex.Message}";
            }
        }
        if (message is not null) EventSink.Error($"任务 {st.Status.JobId} {message}");
    }

    private void NoteMonitorRecovered(JobState st)
    {
        lock (_lock)
        {
            if (st.MonitorFailures < MonitorFailureThreshold)
            {
                st.MonitorFailures = 0;
                return;
            }
            st.MonitorFailures = 0;
            st.Status.LastError = null;
        }
        EventSink.Info($"任务 {st.Status.JobId} 本机 MySQL 连接恢复");
    }

    /// <summary>状态监视循环：每 2s 刷新 Lag/State（GetStatus 是同步接口，靠此循环保持新鲜）。备侧同时负责
    /// 发现种子文件、按退避重试导入、重试待完成的降级比对。</summary>
    private void StartMonitor(string jobId, MySqlJobSettings s, NodeRole role)
    {
        var st = StateFor(jobId);
        lock (_lock)
        {
            st.MonitorCts?.Cancel();
            var cts = new CancellationTokenSource();
            st.MonitorCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        try
                        {
                            await using var admin = await OpenAdmin(s, cts.Token);
                            NoteMonitorRecovered(st);
                            if (role == NodeRole.Standby) await MonitorStandbyTickAsync(jobId, s, st, admin, cts.Token);
                            else await MonitorPrimaryTickAsync(st, admin, cts.Token);
                        }
                        catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
                        catch (Exception ex) { NoteMonitorFailure(st, ex); }
                        try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                catch (OperationCanceledException) { /* 正常停止 */ }
            }, cts.Token);
        }
    }

    private async Task MonitorStandbyTickAsync(string jobId, MySqlJobSettings s, JobState st, MySqlAdminClient admin, CancellationToken ct)
    {
        var seedPath = Path.Combine(SeedDir(), SeedFileName(jobId));
        if (File.Exists(seedPath))
        {
            await HandleSeedFileAsync(st, admin, s, jobId, ct);
            return;
        }
        // 没有种子时先看待裁决标记是否已被人工裁决清除（新主完全镜像），再决定是否重试比对
        ReconcileHoldMarker(st, jobId);
        await TryResolveHoldAsync(jobId, s, st, admin, ct);
        await RefreshReplicaStatus(st, admin, ct);
        // 待裁决期间每拍重申只读：MySQL 重启会丢运行时值，带着本机独有写入的实例不能在这段时间再被写入。
        // 「等待重种子」不重申：导入种子期间实例会临时解除只读，重申会让导入 1290 失败
        bool held;
        lock (_lock) held = st.HoldReason is not null;
        if (held) await SetStandbyReadOnlyAsync(admin, ct);
    }

    /// <summary>主库「非冻结的只读」自愈尝试的最小间隔：恢复不了（my.ini 里写死只读等）时不该每 2s 发一次语句。</summary>
    internal static TimeSpan ReadOnlyHealInterval = TimeSpan.FromSeconds(30);

    private async Task MonitorPrimaryTickAsync(JobState st, MySqlAdminClient admin, CancellationToken ct)
    {
        var ro = await admin.IsReadOnlyAsync(ct);
        bool frozen, tryHeal;
        lock (_lock)
        {
            // 计划内切换钩子设的只读是切换流程的一部分，不是故障：如实显示「已冻结、排空中」
            frozen = st.SwitchoverFrozen;
            tryHeal = ro && !frozen && DateTime.UtcNow - st.LastReadOnlyHealUtc >= ReadOnlyHealInterval;
            if (tryHeal) st.LastReadOnlyHealUtc = DateTime.UtcNow;
        }
        if (ro && frozen)
        {
            lock (_lock)
            {
                st.Status.State = "Syncing";
                st.Status.Lag = "计划内切换：本机写入已冻结，等待对端排空";
                st.Status.LastError = null;
            }
            return;
        }
        var roError = "主库处于只读状态";
        if (tryHeal)
        {
            // 主库只读而并非切换冻结，没有人会再解除它：解除冻结时管理连接瞬断只留下一行错误日志、冻结之后服务
            // 被杀重启前的窗口——业务写入从此全部 1290。按不变量恢复可写（与主角色启动无条件开写同一口径）
            try
            {
                await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
                ro = await admin.IsReadOnlyAsync(ct);
                if (!ro) EventSink.Warn($"任务 {st.Status.JobId} 主库处于只读状态且并非计划内切换冻结，已恢复可写");
                else roError = "主库处于只读状态，尝试恢复可写后仍为只读（my.ini 里可能写有 read_only，请手工移除后重启 MySQL）";
            }
            catch (MySqlException ex)
            {
                roError = $"主库处于只读状态，恢复可写失败: {DescribeMySqlError(ex)}";
            }
        }
        lock (_lock)
        {
            st.Status.State = ro ? "Error" : "CaughtUp";
            if (ro) st.Status.LastError = roError;
            else
            {
                st.Status.Lag = st.SeedNote ?? "主库运行中";
                st.Status.LastError = null;
                st.Status.LastSyncUtc = DateTime.UtcNow;
            }
        }
    }

    // ---- 追平 / 滞后门控 ----

    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return true; // 主库自身即数据源

        var s = MySqlJobSettings.From(job.Settings);
        var deadline = DateTime.UtcNow + budget;
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var rs = await admin.GetReplicaStatusAsync(ct);
                ApplyReplicaObservation(st, rs);
                if (SqlText.IsCaughtUp(rs))
                {
                    SetStatus(st, "CaughtUp");
                    return true;
                }
                // 复制线程带错停止且不是「正在重连源库」：等不出结果，交引擎走可用性优先
                if (rs is { } x && (x.SqlBroken || x.IoStopped))
                    return false;
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe；patroni maximum_lag_on_failover 对标）。
    /// 判定链（备侧视角，三值语义见接口注释）：
    ///  1) Seconds_Behind_Source 有值 → 直接作为滞后秒数（引擎比阈值）；
    ///  2) SBM=NULL 且还有已接收未回放的事务（GTID 差集 >0，或位点模式下 IO 读取位点领先 SQL 执行位点）
    ///     → 确定陈旧（BlockReason）；
    ///  3) SQL 线程停摆/带错，IO 线程彻底停死（位点被清理等），或 IO 线程的鉴权类错误（方向翻转后从未真正
    ///     连上源库）→ 确定陈旧；
    ///  4) IO 线程在重连（源库不可达——故障切换的常态：8.0 实测 2003/2005 + SBM=NULL）且中继无积压
    ///     → 主死前未送达量任何方案不可知 → 检测不可用（放行）。把它判成「确定陈旧」会让 MaxReplicaLagSec&gt;0
    ///     时每一次真实故障切换都被这道门拦住。
    /// </summary>
    public async Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return (null, null);
        var s = MySqlJobSettings.From(job.Settings);
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            var rs = await admin.GetReplicaStatusAsync(ct);
            if (rs is null) return (null, null); // 未配置复制：ReplicaReady 已按就绪信号阻断，此处不叠加
            if (rs.Value.SecondsBehind is long sbm) return (TimeSpan.FromSeconds(sbm), null);
            var outstanding = SqlText.OutstandingTransactions(rs);
            if (outstanding is > 0)
                return (null, $"存在 {outstanding} 个已接收未重放事务（GTID 差集）——副本确定陈旧");
            if (rs.Value.HasRelayBacklog)
                return (null, $"中继日志尚有未回放事件（已读到 {rs.Value.SourceLogFile}:{rs.Value.ReadSourceLogPos}，已应用到 {rs.Value.RelaySourceLogFile}:{rs.Value.ExecSourceLogPos}）——副本确定陈旧");
            if (rs.Value.SqlBroken || rs.Value.IoStopped || (rs.Value.IoErrno != 0 && rs.Value.IoErrorIsConfigural))
                return (null, $"复制线程异常停止: {SqlText.DescribeLag(rs)}——副本确定陈旧");
            return (null, null); // IO 线程在重连、中继无积压：滞后不可知，按接口语义放行
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"滞后检测异常: {ex.Message}");
        }
    }

    // ---- 复制挂载原语 ----

    /// <summary>停线程并清复制元数据（幂等；本就未配置复制时无操作）。</summary>
    private static async Task StopAndResetReplicaAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        if (await admin.GetReplicaStatusAsync(ct) is null) return;
        await admin.ExecuteWithFallbackAsync(SqlText.StopReplica(admin.Version), SqlText.StopReplicaAlt(admin.Version), ct);
        try
        {
            await admin.ExecuteWithFallbackAsync(SqlText.ResetReplicaAll(admin.Version), SqlText.ResetReplicaAllAlt(admin.Version), ct);
        }
        catch (MySqlException ex) when (ex.Number is 1200 or 3021)
        {
            // 本就未配置复制 / 线程仍在停：幂等通过
        }
    }

    /// <summary>构造并执行 CHANGE ... TO + 启动复制。GTID 能力以「源库」为准（探查走 Agent 视角地址）；
    /// SOURCE_HOST/PORT 用「备库 MySQL 视角」的复制源地址（ReplicationSourceHost/Port 显式指定，
    /// 缺省回落调用方传入的 sourceHost + PeerPort）——容器/NAT 部署下两者不同。
    /// 位点模式只接受种子坐标：没有坐标直接拒绝，绝不退回「源库当前位点」。语句含密码，不入日志。</summary>
    private static async Task<string?> AttachReplicationAsync(
        MySqlAdminClient admin, MySqlJobSettings s, string sourceHost, CancellationToken ct,
        DumpCoordinates? coords = null)
    {
        bool gtid;
        try
        {
            await using var peer = await MySqlAdminClient.OpenAsync(sourceHost, s.PeerPort, s.AdminUser, s.RootPassword, ct);
            gtid = await peer.IsGtidEnabledAsync(ct);
        }
        catch (MySqlException ex)
        {
            return $"无法连接源库 {sourceHost}:{s.PeerPort}（{DescribeMySqlError(ex)}），复制关系未建立";
        }

        if (!gtid && coords is null)
            return $"源库 {sourceHost}:{s.PeerPort} 未开启 GTID 且没有种子坐标：位点复制只传递坐标之后的事件，"
                + "取源库当前位点挂载会让本机永久缺失此前的事务却显示已追平，已拒绝挂载（等待新主推送全量种子）";

        var replHost = s.ReplicationSourceHost ?? sourceHost;
        var replPort = s.ReplicationSourcePort ?? s.PeerPort;

        // 每次都从干净的复制元数据开始：带错自动重连中的 IO 线程占用复制通道（不先停线程 CHANGE 报 3021），
        // GTID 自动定位也要求两线程都停；残留的旧连接参数（SSL/公钥等）不带到新配置里。
        try { await StopAndResetReplicaAsync(admin, ct); }
        catch (MySqlException) { /* 未配置复制时无副作用 */ }

        var sql = SqlText.BuildChangeReplication(
            admin.Version, replHost, replPort, s.User, s.Password, gtid, coords?.LogFile, coords?.LogPos);
        try
        {
            await admin.ExecuteAsync(sql, ct);
            await admin.ExecuteWithFallbackAsync(SqlText.StartReplica(admin.Version), SqlText.StartReplicaAlt(admin.Version), ct);
            return null;
        }
        catch (MySqlException ex)
        {
            return $"建立复制关系失败（指向 {replHost}:{replPort}）: {DescribeMySqlError(ex)}";
        }
    }

    /// <summary>复制线程确认窗：期限内 IO 与 SQL 线程都运行且无错误才算挂载成功——START REPLICA 返回
    /// 成功 ≠ 线程活着，异步握手/认证失败发生在返回之后。SQL 线程带错、IO 线程鉴权类错误立即判失败；
    /// IO 线程还在连源库则等到窗口结束。</summary>
    private static async Task<string?> WaitReplicaHealthyAsync(MySqlAdminClient admin, TimeSpan window, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + window;
        string lastText = "";
        while (DateTime.UtcNow < deadline)
        {
            var rs = await admin.GetReplicaStatusAsync(ct);
            if (rs is { } r)
            {
                if (r.IsHealthy) return null;
                lastText = SqlText.DescribeLag(r);
                if (r.SqlBroken) return $"复制 SQL 线程启动失败: {r.LastError}";
                if (r.IoErrno != 0 && r.IoErrorIsConfigural) return $"复制 IO 线程认证失败: {r.LastError}";
            }
            await Task.Delay(500, ct);
        }
        return $"复制线程 {(int)window.TotalSeconds}s 内未进入运行状态（{lastText}），请检查复制源地址在备库是否可达";
    }

    /// <summary>副本是否指向给定地址端口（备库视角配置的复制源）。</summary>
    private static bool PointsTo(ReplicaStatus rs, string host, int port) =>
        string.Equals(rs.SourceHost.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase)
        && (rs.SourcePort == 0 || rs.SourcePort == port);

    // ---- 杂项 ----

    private static async Task<MySqlAdminClient> OpenAdmin(MySqlJobSettings s, CancellationToken ct) =>
        await MySqlAdminClient.OpenAsync(s.Host, s.Port, s.AdminUser, s.RootPassword, ct);

    private static string EffectivePeerHost(MySqlJobSettings s) => s.EffectivePeerHost(SyncRuntime.PeerAddress);

    /// <summary>保证 server_id 生效且跨重启稳定：缺省值（0/1）按实例 server_uuid 自动分配；SET GLOBAL 改
    /// 运行时值，再尽力写入 my.ini [mysqld] 持久化（写不进只警告不阻断，返回的中文指引由调用方挂到状态文案）。</summary>
    private static async Task<string?> EnsureServerIdAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct)
    {
        var current = await admin.GetServerIdAsync(ct);
        uint wanted;
        if (s.ServerId is uint configured) wanted = configured;
        else if (current > 1) return MySqlConfigFile.TryPersistServerId(admin, current, s.BinDir, ct);
        else wanted = SqlText.SuggestServerId(await admin.GetServerUuidAsync(ct));
        if (wanted != current) await admin.ExecuteAsync($"SET GLOBAL server_id={wanted}", ct);
        return MySqlConfigFile.TryPersistServerId(admin, wanted, s.BinDir, ct);
    }
}
