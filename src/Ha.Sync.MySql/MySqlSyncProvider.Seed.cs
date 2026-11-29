using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// 主侧种子流程：判定对端是否需要种子、导出（应用账号 + mysqldump）、推送。
/// 对端状态只有三种可区分的结论——没有副本 / 副本指向本机且健康 / 副本指向本机但不健康；连不上对端是
/// 第四种情况，按「未知」处理：不导出、不推送（2026-10-24 实测教训：把「连接超时」当成「对端无副本」
/// 会触发全量重推，重推负载反过来加剧超时——每分钟重灌死循环）。
/// </summary>
public sealed partial class MySqlSyncProvider
{
    private sealed record SeedEvaluation(bool Proceed, bool PeerHealthy, string Reason);

    /// <summary>对端副本探测（IPeerReplicaProbe）。true=不需要重种子（副本健康，或对端有待裁决标记 /
    /// 种子已推送待导入 / 处于观察或退避期）；false=现在就该重新种子。探测链路异常上浮给调用方
    /// （SyncProviderHost 记日志并跳过本轮种子复核）——异常≠无副本。</summary>
    public async Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        await using var admin = await OpenAdmin(s, ct);
        var evaluation = await EvaluateSeedNeedAsync(admin, s, st, job.Id, force: false, ct);
        return !evaluation.Proceed;
    }

    /// <summary>
    /// 全量初始同步（主节点）：对端已有健康副本时跳过（服务重启不重复灌数据）；否则导出应用账号与业务库并
    /// 推送到备节点的约定种子目录。用户发起的「完全镜像 / 选择数据源」走强制路径：导出成功后先停并清除对端复制、
    /// 清掉对端的待裁决标记，再推送，最后落强制标记——对端不会因为「已有复制配置」被跳过，也不会拿这份种子
    /// 再做分叉预检。返回错误或 null。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        if (role != NodeRole.Primary)
            return "MySQL 初始同步只应在主节点触发（备节点导入由 StartAsync 自动完成）";
        var transfer = SyncRuntime.Transfer;
        if (transfer is null)
            return Fail(st, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动或处于单机模式）");

        // 在途去重门：引擎 reconcile 与后台 Rebuild 会同时各调一次，两个 mysqldump 写同一个 --result-file
        // 会推出一份损坏的 dump。重入直接返回：进行中的那一次会把种子推到位
        lock (_lock)
        {
            if (st.SeedRunning) return null;
            st.SeedRunning = true;
        }
        try { return await SeedCoreAsync(job, s, st, transfer, ct); }
        finally { lock (_lock) st.SeedRunning = false; }
    }

    private async Task<string?> SeedCoreAsync(SyncJobDefinition job, MySqlJobSettings s, JobState st, ISyncTransfer transfer, CancellationToken ct)
    {
        var force = DetectForcedResync(st, job.Id);
        try
        {
            await using var admin = await OpenAdmin(s, ct);

            SeedEvaluation evaluation;
            try
            {
                evaluation = await EvaluateSeedNeedAsync(admin, s, st, job.Id, force, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 对端 MySQL 连不上 ≠ 对端无副本：本轮不做种子。这也不是本机的同步故障（主库健康、副本探测只是
                // 没做成）——状态 Syncing 带原因、WARN 限频，返回原因让引擎记「本轮未执行」
                var reason = $"对端 {EffectivePeerHost(s)}:{s.PeerPort} 副本探测失败（{DescribeException(ex)}），本轮不做种子，等待对端数据库上线";
                lock (_lock) st.SeedNote = reason;
                SetStatus(st, "Syncing", lag: reason);
                EmitPeerWarnThrottled(st, job.Id, reason);
                return reason;
            }
            if (!evaluation.Proceed)
            {
                lock (_lock) st.SeedNote = evaluation.PeerHealthy ? null : evaluation.Reason;
                if (evaluation.PeerHealthy) MarkInitialSyncDone(st, job.Id);
                SetStatus(st, "CaughtUp", lag: evaluation.Reason);
                return null;
            }

            if (force)
            {
                // 完全镜像先确认对端 MySQL 可达：不可达时连导出都不做（大库小时级），请求保留等下一轮
                try
                {
                    await using var peer = await MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, ct);
                    await peer.GetServerUuidAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var reason = $"完全镜像暂未执行：无法连接对端 MySQL {EffectivePeerHost(s)}:{s.PeerPort}（{DescribeException(ex)}）。请求已保留，对端可达后自动继续";
                    lock (_lock) { st.SeedNote = reason; st.LastSeedPushUtc = DateTime.UtcNow; st.SeedPushFailures++; }
                    return Fail(st, reason);
                }
            }

            var dump = MySqlTools.Locate(s.BinDir, "mysqldump");
            if (dump is null) return Fail(st, MissingTool("mysqldump", s.BinDir));

            var logBin = await admin.GetVariableAsync("log_bin", ct);
            if (!string.Equals(logBin, "ON", StringComparison.OrdinalIgnoreCase))
                return Fail(st, "本机未开启 log_bin，无法导出复制种子。请在 my.ini 开启 log-bin 与 gtid_mode=ON 后重启 MySQL");

            // server_id：运行时改 + 尽力写 my.ini（写不进只警告不阻断，后续 Lag 文案带指引）
            var sidWarn = await EnsureServerIdAsync(admin, s, ct);
            await EnsureReplicationUserAsync(admin, s, ct);

            // 导出库集合：显式配置优先，否则全库（自动排除系统库）
            var dbs = s.Databases.Count > 0 ? s.Databases.ToList()
                : (await ListUserDatabasesAsync(admin, ct));
            if (dbs.Count == 0)
                return Fail(st, "没有可同步的用户数据库（系统库 mysql/information_schema/performance_schema/sys 已排除）。请在 Settings[\"Databases\"] 指定，或先在主库创建业务库");

            // 导出源放暂存目录（任务可指定，缺省系统临时目录）：推送目标 SeedDir 是双端约定路径，若导出源同名同目录，
            // 推送后删除本机导出源时会波及（单机双进程拓扑下两者是同一物理文件，e2e 实测种子被自删）
            var localDir = LocalTempDir(s);
            Directory.CreateDirectory(localDir);
            var localDump = Path.Combine(localDir, SeedFileName(job.Id));
            var localUsers = Path.Combine(localDir, UsersFileName(job.Id));

            // 应用账号先于业务库导出：带 DEFINER 的视图/触发器/存储过程/事件在备机使用时要账号在，
            // 接管后应用也要能照常登录
            var (accountCount, accountWarn) = await ExportUserAccountsAsync(admin, s, localUsers, ct);

            SetStatus(st, "Syncing", lag: $"正在 mysqldump 导出 {dbs.Count} 个库…（应用账号 {accountCount} 个已导出）" + WarnSuffix(sidWarn));
            var dumpArgs = SqlText.BuildDumpArgs(admin.Version, s.Host, s.Port, s.AdminUser, dbs, localDump);
            var (dumpCode, dumpErr) = await MySqlTools.RunAsync(dump, dumpArgs, s.RootPassword, null, ct, s.SeedTimeoutSec);
            if (dumpCode != 0)
            {
                DeleteQuietly(localUsers);
                return RegisterSeedFailure(st, $"mysqldump 导出失败（退出码 {dumpCode}）: {dumpErr}");
            }

            // 坐标校验：非 GTID 模式必须能从 dump 头解析出复制坐标
            string head;
            using (var fs = File.OpenRead(localDump))
            using (var sr = new StreamReader(fs))
            {
                var buf = new char[64 * 1024];
                var n = await sr.ReadAsync(buf, ct);
                head = new string(buf, 0, n); // net48 无 RuntimeHelpers.GetSubArray，char[] 不能用 [..n] 切片
            }
            var coords = SqlText.ParseDumpCoordinates(head);
            var gtidOn = await admin.IsGtidEnabledAsync(ct);
            if (!gtidOn && coords is null)
            {
                DeleteQuietly(localUsers);
                return RegisterSeedFailure(st, "种子文件缺少复制坐标（--master-data 注释未找到），无法以文件位点模式挂载");
            }

            if (force)
            {
                // 完全镜像：导出已成，现在才停并清除对端复制——对端从此不是「已有副本」，种子到达时会被导入。
                // 放在导出之后：导出可能长达小时级，中途失败时对端的复制不该已经被清掉（否则对端无副本且要等退避）
                try
                {
                    await using var peer = await MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, ct);
                    await StopAndResetReplicaAsync(peer, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DeleteQuietly(localUsers);
                    var reason = $"完全镜像暂未执行：无法连接对端 MySQL {EffectivePeerHost(s)}:{s.PeerPort}（{DescribeException(ex)}）。请求已保留，对端可达后自动继续";
                    lock (_lock) { st.SeedNote = reason; st.LastSeedPushUtc = DateTime.UtcNow; st.SeedPushFailures++; }
                    return Fail(st, reason);
                }
                // 对端若停在「数据分叉待人工裁决」：完全镜像就是那条人工裁决（放弃对端那部分写入）。
                // 删掉对端的待裁决标记——对端见标记消失即转入等待重种子；之后种子万一导入不了被对端放弃，
                // 本机下一次 reconcile 也不会再被这个标记挡住不重推
                var peerHold = Path.Combine(SeedDir(), HoldMarkerName(job.Id));
                if (await StatOnPeer(transfer, peerHold, ct) is not null)
                {
                    try { await transfer.DeleteOnPeerAsync(peerHold, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* 删不掉：强制种子带强制标记，对端照常导入 */ }
                }
            }

            var remoteDump = Path.Combine(SeedDir(), SeedFileName(job.Id));
            var remoteUsers = Path.Combine(SeedDir(), UsersFileName(job.Id));
            SetStatus(st, "Syncing", lag: "正在推送种子文件到备节点…");
            try
            {
                await transfer.MkdirOnPeerAsync(SeedDir(), ct);
                // 账号文件先到：备侧导入业务库之前要它
                if (accountCount > 0) await transfer.PushToPeerAsync(localUsers, remoteUsers, ct);
                await transfer.PushToPeerAsync(localDump, remoteDump, ct);
                // 强制标记最后落位，相当于这份种子的「提交」：半途失败的推送不会留下它，
                // 对端不会把之后到达的自动种子误当成人工裁决
                if (force)
                {
                    var localForce = Path.Combine(localDir, ForceMarkerName(job.Id));
                    WriteMarker(localForce, "forced-seed");
                    await transfer.PushToPeerAsync(localForce, ForceMarkerPath(job.Id), ct);
                    DeleteQuietly(localForce);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DeleteQuietly(localUsers);
                return RegisterSeedFailure(st, $"种子推送失败: {ex.Message}");
            }

            // 推送成功即落盘（引擎 60s reconcile 以 NodeStateStore 为准；不落盘会无限重种子，e2e 实测）。
            // 备侧消费失败由其自身种子监视按退避重试，不依赖主侧重推。
            MarkInitialSyncDone(st, job.Id);
            ClearForcedResync(st, job.Id);
            var note = (force ? "完全镜像：种子已推送" : "种子已推送") + "，等待备节点导入";
            lock (_lock)
            {
                st.LastSeedPushUtc = DateTime.UtcNow;
                st.SeedNote = note;
            }
            SetStatus(st, "CaughtUp", lag: note + WarnSuffix(sidWarn) + WarnSuffix(accountWarn));
            DeleteQuietly(localDump);
            DeleteQuietly(localUsers);
            return null;
        }
        catch (MySqlException ex)
        {
            return RegisterSeedFailure(st, $"初始同步失败: {DescribeMySqlError(ex)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RegisterSeedFailure(st, $"初始同步失败: {ex.Message}");
        }
    }

    private string RegisterSeedFailure(JobState st, string err)
    {
        lock (_lock)
        {
            st.SeedPushFailures++;
            st.LastSeedPushUtc = DateTime.UtcNow;
            st.SeedNote = err;
        }
        return Fail(st, err);
    }

    /// <summary>
    /// 判定现在要不要给对端做种子。跳过的理由按优先级：对端有待裁决标记（分叉/待比对，不自动重种子）→
    /// 上次推送的种子对端还没消费 → 对端副本指向本机且健康（含本机已完成标记补齐）→ 对端副本指向本机
    /// 但不健康且是第一轮观测（瞬态抖动先观察一轮，reconcile 每轮 ≥60s）→ 距上次种子尝试不足退避间隔。
    /// 探测异常（对端 MySQL 连不上）直接上抛。
    /// </summary>
    private async Task<SeedEvaluation> EvaluateSeedNeedAsync(
        MySqlAdminClient admin, MySqlJobSettings s, JobState st, string jobId, bool force, CancellationToken ct)
    {
        if (force) return new SeedEvaluation(true, false, "完全镜像"); // 人工选择覆盖对端：不做「是否需要」的判定

        var transfer = SyncRuntime.Transfer;
        if (transfer is not null)
        {
            if (await StatOnPeer(transfer, Path.Combine(SeedDir(), HoldMarkerName(jobId)), ct) is not null)
                return new SeedEvaluation(false, false, "对端处于数据分叉待人工裁决状态，不自动重种子（在新主执行「完全镜像」或对端「选择数据源」解除）");
            if (await StatOnPeer(transfer, Path.Combine(SeedDir(), SeedFileName(jobId)), ct) is not null)
                return new SeedEvaluation(false, false, "种子已推送，等待备节点导入（对端导入失败会按 1→30 分钟退避重试）");
        }

        var view = await ProbePeerReplicaAsync(admin, s, ct);
        if (view is { HasReplica: true, Healthy: true, PointsAtMe: true })
        {
            lock (_lock)
            {
                st.PeerUnhealthySeen = 0;
                st.SeedPushFailures = 0;
            }
            return new SeedEvaluation(false, true, "备节点复制正常，无需全量种子");
        }

        bool observing = false;
        lock (_lock)
        {
            if (view is { HasReplica: true, PointsAtMe: true })
            {
                // 已有指向本机的副本却不健康：连接抖动、线程重启都会在几秒内自愈，连续两轮仍异常才认定需要重种子
                st.PeerUnhealthySeen++;
                observing = st.PeerUnhealthySeen < PeerUnhealthyConfirmations;
            }
            else st.PeerUnhealthySeen = 0;

            var wait = SeedBackoff(st.SeedPushFailures);
            if (!observing && DateTime.UtcNow - st.LastSeedPushUtc < wait)
                return new SeedEvaluation(false, false, $"距上次种子尝试不足退避间隔（{DescribeBackoff(wait)}），暂不重试");
        }
        if (observing)
            return new SeedEvaluation(false, false, "对端复制指向本机但不健康，下一轮复核仍异常才重新种子");
        return new SeedEvaluation(true, false, view is { HasReplica: true }
            ? "对端复制持续异常，重新种子" : "对端无副本挂载");
    }

    private sealed record PeerReplicaView(bool HasReplica, bool Healthy, bool PointsAtMe);

    /// <summary>连上对端实例读它的副本状态。对端是不是「在复制本机」以 Source_UUID 比对本机 @@server_uuid
    /// 为准（IO 线程首次连上后写入复制元数据，线程停掉也保留）；尚未连上过时退回比对复制源地址。
    /// 失败条件：对端 MySQL 不可达或查询出错时抛出（调用方按未知处理）。</summary>
    private async Task<PeerReplicaView> ProbePeerReplicaAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct)
    {
        await using var peer = await MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, ct);
        var rs = await peer.GetReplicaStatusAsync(ct);
        if (rs is null) return new PeerReplicaView(false, false, false);

        var pointsAtMe = false;
        var myUuid = (await admin.GetServerUuidAsync(ct)).Trim();
        if (rs.Value.SourceUuid.Length > 0)
            pointsAtMe = myUuid.Length > 0 && string.Equals(rs.Value.SourceUuid.Trim(), myUuid, StringComparison.OrdinalIgnoreCase);
        if (!pointsAtMe && rs.Value.SourceHost.Length > 0)
            pointsAtMe = IsLocalReplicationSource(rs.Value.SourceHost, rs.Value.SourcePort, s);
        return new PeerReplicaView(true, rs.Value.IsHealthy, pointsAtMe);
    }

    /// <summary>对端配置的复制源地址是否就是本机：等于本机主机名或任一网卡地址；或本机实例与该地址同为
    /// 环回且端口一致（单机双实例拓扑）。</summary>
    private static bool IsLocalReplicationSource(string host, int port, MySqlJobSettings s)
    {
        var h = host.Trim();
        if (IsLocalInstanceHost(h))
            return IsLocalInstanceHost(s.Host) && (port == 0 || port == s.Port);
        try
        {
            if (string.Equals(h, Dns.GetHostName(), StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var a in n.GetIPProperties().UnicastAddresses)
                    if (string.Equals(a.Address.ToString(), h, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (NetworkInformationException) { /* 网卡枚举失败：按「不是本机」处理 */ }
        return false;
    }

    private static async Task<RemoteFileInfo?> StatOnPeer(ISyncTransfer transfer, string remotePath, CancellationToken ct)
    {
        try { return await transfer.StatOnPeerAsync(remotePath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    // ---- 强制重做（完全镜像 / 选择数据源）的识别 ----

    /// <summary>
    /// 用户发起的「完全镜像 / 选择数据源」在引擎侧只做一件事：把 NodeStateStore 里该任务的已完成标记置回
    /// false 并立即 reconcile。本机内存里的标记仍是 true——「内存已完成、落盘记录存在且为未完成」就是
    /// 「用户明确要求重做」的信号（内存标记由本 Provider 独占维护，只在对端确实收到种子后才置位）。
    /// 落盘记录整个不存在（node-state.json 丢失/损坏）不算：那是状态文件问题，不该触发对端全量覆盖。
    /// 识别到后写标记文件：请求完成前服务重启，重启后由标记文件恢复，不丢失。
    /// </summary>
    private bool DetectForcedResync(JobState st, string jobId)
    {
        bool forced;
        lock (_lock) forced = st.ForceResync;
        if (!forced)
        {
            var persisted = NodeStateStore.Load().Jobs;
            lock (_lock) forced = st.Status.InitialSyncDone && persisted.TryGetValue(jobId, out var r) && !r.InitialSyncDone;
        }
        if (!forced) return false;

        lock (_lock)
        {
            st.ForceResync = true;
            st.Status.InitialSyncDone = false; // 与落盘值一致：种子重新送达对端之前不算完成
            if (!st.ForceAnnounced)
            {
                st.ForceAnnounced = true;
                EventSink.Warn($"任务 {jobId} 进入完全镜像：先清除对端复制再全量重推（对端该任务数据将被覆盖）");
            }
        }
        if (!File.Exists(ResyncMarkerPath(jobId))) WriteMarker(ResyncMarkerPath(jobId));
        return true;
    }

    private void ClearForcedResync(JobState st, string jobId)
    {
        lock (_lock) { st.ForceResync = false; st.ForceAnnounced = false; }
        DeleteQuietly(ResyncMarkerPath(jobId));
    }

    private static string WarnSuffix(string? warn) => string.IsNullOrEmpty(warn) ? "" : $"（注意：{warn}）";

    /// <summary>对端探测失败类告警限频（同一任务 PeerWarnInterval 内只报一次）。</summary>
    private void EmitPeerWarnThrottled(JobState st, string jobId, string message)
    {
        lock (_lock)
        {
            if (DateTime.UtcNow - st.LastPeerWarnUtc < PeerWarnInterval) return;
            st.LastPeerWarnUtc = DateTime.UtcNow;
        }
        EventSink.Warn($"任务 {jobId} {message}");
    }

    internal static string DescribeBackoff(TimeSpan wait) =>
        wait.TotalSeconds < 60 ? $"{(int)wait.TotalSeconds} 秒" : $"{(int)wait.TotalMinutes} 分钟";
}
