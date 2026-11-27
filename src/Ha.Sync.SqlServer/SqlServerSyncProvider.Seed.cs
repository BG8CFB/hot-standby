using System.Security.Cryptography;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 全量种子（主节点调用）：BACKUP（STRIPE 分片）→ 逐片限速推送 → 对端先清旧链再 RESTORE WITH NORECOVERY →
/// 清两端旧链残留 → 登录名脚本化同步到对端 master（C17）。
/// 业务影响管控（任务书§5.2，审计缺陷 C15）：
/// - 低峰窗口（Settings[InitialSyncWindow]）：窗口外不启动；
/// - 限速（Settings[MaxMBPerSec]）：分片与推送统一过令牌桶，HTTP 通道逐 1MB 块限速；
/// - 分批（Settings[StripeCount]）：BACKUP TO DISK=f1,f2,… 分片，片间是暂停边界；
/// - 断点续传：备份成功即写清单；重入时清单与本地分片吻合则不重备份，对端已完整到达的分片跳过重推。
///   续传只在同一轮种子内成立：种子被对端成功消费后两端清分片——跨轮复用旧快照曾把对端重基线到旧 LSN，
///   而当前 .trn 链早已越过旧基线（备侧 4305 死循环）。对端还原失败则作废本地清单与分片，下一轮全新备份全量重推。
/// 引擎会周期重入本方法（失败后重试），因此所有「等待类」结论都以非 null 文本快速返回且不把状态置为 Error：
/// 窗口外、退避期内、已暂停、已在途。全程跟随 CancellationToken；分片之间检查暂停与取消。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    /// <summary>种子失败后的指数退避起点（1 分钟，逐次翻倍，上限 30 分钟）。</summary>
    internal static TimeSpan SeedBackoffFloor = TimeSpan.FromMinutes(1);

    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role != NodeRole.Primary)
            return "初始同步只能在主节点执行（当前节点角色不是 Primary）";

        var db = Cfg(job, SettingsKeys.Database);
        if (!SqlText.IsValidIdentifier(db)) return "Settings[Database] 缺失或非法（仅允许字母/数字/下划线/中文/点）";
        var root = Cfg(job, SettingsKeys.BackupDir);
        if (!SqlText.IsAcceptablePath(root)) return "Settings[BackupDir] 缺失或非法（需 D:\\… 或 \\\\server\\share\\… 绝对路径）";
        var peerHost = ResolvePeerHost(job);
        if (string.IsNullOrWhiteSpace(peerHost)) return "无法确定对端地址（Settings[PeerHost] 与 SyncRuntime.PeerAddress 均为空）";
        if (!AllowSelfPeer && SelfReference.IsSelf(peerHost, Environment.MachineName, SyncRuntime.SelfName, LocalAddressLiterals()))
            return $"对端地址 {peerHost} 指向本机，拒绝执行种子：那会在本机实例上对自己的生产库 {db} 执行 RESTORE … WITH NORECOVERY, REPLACE";

        var rt = GetOrCreate(job);
        // 同一任务同时只允许一轮种子：引擎的构建线程、reconcile 线程与控制管道线程都可能调进来，
        // 并发的两次 BACKUP … WITH INIT 会互相重写对方正在推送的分片
        if (!await rt.SeedGate.WaitAsync(0, ct).ConfigureAwait(false))
            return "种子已在进行中（上一轮尚未结束），本轮跳过";
        try
        {
            ct.ThrowIfCancellationRequested();
            return await SeedAsync(job, rt, db, root, peerHost!, ct).ConfigureAwait(false);
        }
        finally
        {
            rt.SeedGate.Release();
        }
    }

    private async Task<string?> SeedAsync(SyncJobDefinition job, JobRuntime rt, string db, string root, string peerHost, CancellationToken ct)
    {
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        var cs = ConnectionStringOf(job, instance);

        // 低峰窗口门控（C15）：窗口外不启动重活。不是故障：状态如实展示等待原因，不置 Error
        var windowText = Cfg(job, SettingsKeys.InitialSyncWindow);
        if (windowText.Length > 0)
        {
            if (!InitialSyncWindow.TryParse(windowText, out var window))
                return "Settings[InitialSyncWindow] 格式非法（应为 HH:mm-HH:mm，如 22:00-06:00；留空=不限时间）";
            if (!window.Contains(DateTime.Now))
            {
                SetStatus(rt, "Idle", $"等待低峰窗口 {window}（当前 {DateTime.Now:HH:mm}），窗口开启后自动开始");
                return $"初始同步等待低峰窗口 {window}（Settings[InitialSyncWindow]），窗口开启后由引擎自动重试";
            }
        }

        // 失败后的指数退避：引擎每 60s 重入，没有退避就是每分钟对生产库做一次注定失败的全量备份
        DateTime? backoffUntil;
        string? lastFailure;
        lock (_gate)
        {
            backoffUntil = rt.SeedBackoffUntil;
            lastFailure = rt.Status.LastError;
        }
        if (backoffUntil is not null && DateTime.UtcNow < backoffUntil.Value)
        {
            var wait = $"种子上次失败（{lastFailure}），{backoffUntil.Value.ToLocalTime():HH:mm} 后自动重试";
            SetStatus(rt, "Idle", wait);
            return wait;
        }

        if (SnapshotPaused(rt))
        {
            SetStatus(rt, "Paused", "种子已暂停（手动暂停/维护模式）。恢复同步后由引擎自动重入，从已完成的分片续传");
            return "种子已暂停：恢复同步后由引擎重入续传";
        }

        var transfer = SyncRuntime.Transfer;
        if (transfer is null)
        {
            SetStatus(rt, "Error", "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动？）", isError: true);
            return "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动？）";
        }

        lock (_gate)
        {
            rt.Status.JobId = job.Id;
            rt.Status.State = "Syncing";
            rt.Status.LastError = null;
            rt.Status.Lag = "种子同步中";
            rt.SeedRunning = true;
        }

        var taskDir = EnsureTaskDir(job, rt);
        try
        {
            EnsureJournalLoaded(rt, taskDir);
            var maxMBps = CfgInt(job, SettingsKeys.MaxMBPerSec, 0, 0, 1_000_000);
            var stripeCount = CfgInt(job, SettingsKeys.StripeCount, 1, 1, 64);
            rt.Throttle.Configure(maxMBps); // GetOrCreate 已初始化，这里显式重读（窗口等待期间配置可能热更新）
            var rateHint = maxMBps > 0 ? $"，限速 {maxMBps} MB/s" : "";
            var peerDs = ConnString.PeerDataSource(peerHost, instance);
            var peerTarget = "对端实例 " + peerDs;
            var peerCs = ConnectionStringOf(job, peerDs);

            // 1) 本地种子分片
            var manifestPath = Path.Combine(taskDir, SeedBackup.ManifestFileName);
            var parsed = SeedBackup.TryParseManifest(ReadTextSafe(manifestPath));
            var reuseLocal = false;
            List<SeedBackup.StripeInfo> stripes;
            if (parsed is not null && SeedBackup.LocalStripesMatch(taskDir, parsed))
            {
                stripes = parsed;
                reuseLocal = true;
                SetStatus(rt, "Syncing", $"复用上次中断的种子分片（{stripes.Count} 片），断点续传…");
            }
            else
            {
                var spaceError = await CheckSeedSpaceAsync(job, target, cs, peerTarget, peerCs, db, taskDir, ct).ConfigureAwait(false);
                if (spaceError is not null)
                    throw new SqlServerError(target, spaceError);

                SetStatus(rt, "Syncing", $"正在全量备份（{stripeCount} 个分片{rateHint}）…");
                var names = Enumerable.Range(1, stripeCount).Select(SeedBackup.StripeName).ToList();
                try
                {
                    await BackupDatabaseAsync(target, cs, db,
                        names.Select(n => Path.Combine(taskDir, n)).ToList(), ct).ConfigureAwait(false);
                }
                catch (SqlServerError)
                {
                    // 全量备份都没成功：清掉可能的半成品与过期清单；若恢复模式是本模块为这次种子切过去的，切回去
                    foreach (var n in names) TryDeleteFile(Path.Combine(taskDir, n));
                    TryDeleteFile(manifestPath);
                    await RevertAutoFixAsync(target, cs, db, taskDir).ConfigureAwait(false);
                    throw;
                }
                stripes = names.Select(n => new SeedBackup.StripeInfo(n, SizeOfFile(Path.Combine(taskDir, n)))).ToList();
                try { File.WriteAllText(manifestPath, SeedBackup.BuildManifest(db, stripes, DateTime.UtcNow)); }
                catch (IOException) { /* 清单写失败：种子仍可完成，中断后退化全量重做（安全方向） */ }
                catch (UnauthorizedAccessException) { }
            }

            // 2) 逐片推送（分批执行 + 片间可暂停）：仅复用本地分片（同一次备份产物）时才允许跳过对端已有的分片，
            //    且要求大小与内容都一致——长度相同内容不同的分片被跳过会让对端 CHECKSUM 还原每轮失败。
            //    重新备份后内容已换代，必须全部重推
            await transfer.MkdirOnPeerAsync(taskDir, ct).ConfigureAwait(false);
            for (var i = 0; i < stripes.Count; i++)
            {
                var pause = PauseOrCancel(rt, ct);
                if (pause is not null) return pause;
                var stripe = stripes[i];
                var localPath = Path.Combine(taskDir, stripe.FileName);
                var remotePath = Path.Combine(taskDir, stripe.FileName);
                if (reuseLocal && await StripeAlreadyOnPeerAsync(transfer, localPath, remotePath, ct).ConfigureAwait(false))
                    continue;
                SetStatus(rt, "Syncing", $"分片推送中 {i + 1}/{stripes.Count}（{stripe.FileName}{rateHint}）", queueDepth: stripes.Count - i);
                await PushFileThrottledAsync(rt, transfer, localPath, remotePath, ct).ConfigureAwait(false);
            }

            // 3) 对端：先让备侧暂停重放并清掉旧链，再还原种子，还原后再清一遍。
            //    顺序不能反：旧链文件若在还原之后才清，备侧循环会在「库刚进入还原态」的窗口里把它们重放到新种子上。
            // 两轮清理的保留集不同：还原前那一轮必须留下本轮刚推上去的分片，还原成功后那一轮才把它们清掉
            var keepStripes = new HashSet<string>(stripes.Select(s => s.FileName), StringComparer.OrdinalIgnoreCase);
            var keepNothing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await SetReseedingFlagAsync(transfer, taskDir, true, ct).ConfigureAwait(false);
            try
            {
                await PurgeOldChainOnPeerAsync(transfer, taskDir, ct, keepStripes, peerTarget).ConfigureAwait(false);
                SetStatus(rt, "Syncing", "对端还原种子中…", queueDepth: 0);
                try
                {
                    await RestoreSeedOnPeerAsync(peerTarget, peerCs, db,
                        stripes.Select(s => Path.Combine(taskDir, s.FileName)).ToList(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 对端还原失败：作废本地续传素材，下一轮全新备份全量重推（不能每轮复用同一批可疑分片）
                    TryDeleteFile(manifestPath);
                    foreach (var s in stripes) TryDeleteFile(Path.Combine(taskDir, s.FileName));
                    lock (_gate) rt.Produced.Clear();
                    throw;
                }
                await PurgeOldChainOnPeerAsync(transfer, taskDir, ct, keepNothing, peerTarget).ConfigureAwait(false);
            }
            finally
            {
                await SetReseedingFlagAsync(transfer, taskDir, false, ct).ConfigureAwait(false);
            }
            // 新链从零开始：本地旧日志、游标与生产记录一并清空；种子分片成功消费后两端清除
            PurgeOldChainFiles(taskDir, keepNothing);
            lock (_gate)
            {
                rt.Produced.Clear();
                rt.LastAppliedFile = "";
                rt.LastPushedFile = "";
            }
            WriteJournalFile(rt, taskDir);
            await PushWatermarkAsync(transfer, taskDir, "", ct).ConfigureAwait(false);
            await PushSmallTextAsync(transfer, taskDir, BackupLayout.PeerStateFileName,
                PeerState.Format(PeerState.Health.Seeded, "", 0, "种子已还原，等待首个日志", DateTime.UtcNow), ct).ConfigureAwait(false);
            TryDeleteFile(Path.Combine(taskDir, AutoFixMarkerFileName));

            // 4) 登录名脚本化同步（C17）：种子只搬用户库，master 登录名须重建到对端，接管后应用才能登录。
            //    失败不判种子失败（数据保护已建立，登录名属可告警的运维缺口），主循环会周期重试
            string loginSummary;
            if (SyncLoginsEnabled(job))
            {
                LoginSync.Result loginResult;
                try
                {
                    loginResult = await ApplyLoginsToPeerAsync(job, instance, target, cs, peerHost!, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    loginResult = new LoginSync.Result(0, 0, 0, 1, SafeMessage(ex), TransientFailures: 1);
                    EventSink.Warn($"任务 [{job.Name}] 登录名同步失败（接管后应用可能无法用 SQL 认证登录，主循环将周期重试）: {SafeMessage(ex)}");
                }
                loginSummary = loginResult.Summary;
                string fingerprint;
                try
                {
                    fingerprint = await Sql.ScalarAsync(target, cs, LoginSync.SelectFingerprintSql, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fingerprint = ""; // 指纹读取失败：主循环下一轮多一次幂等重放，无害
                }
                lock (_gate)
                {
                    rt.LastLoginSyncUtc = DateTime.UtcNow;
                    // 与对端已一致才推进指纹；有可重试失败时下轮周期重放（幂等）
                    if (loginResult.Converged) rt.LastLoginFingerprint = fingerprint;
                }
            }
            else
            {
                loginSummary = "登录名同步未启用（Settings[SyncLogins]=false，接管后 SQL 认证登录名需自行保证）";
            }

            lock (_gate)
            {
                rt.Status.InitialSyncDone = true;
                rt.Status.State = "CaughtUp";
                rt.Status.Lag = $"种子完成，等待日志流；{loginSummary}";
                rt.Status.LastSyncUtc = DateTime.UtcNow;
                rt.Status.LagSeconds = null;
                rt.Status.QueueDepth = 0;
                rt.Status.LastError = null;
                rt.LastSeedCompletedUtc = DateTime.UtcNow;
                rt.SeedFailures = 0;
                rt.SeedBackoffUntil = null;
            }
            NodeStateStore.SetInitialSyncDone(job.Id, true);
            return null;
        }
        catch (OperationCanceledException)
        {
            SetStatus(rt, "Paused", "种子已取消（暂停同步/服务停止/角色变更）。恢复后由引擎重入，从已完成的分片续传");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = SafeMessage(ex);
            TimeSpan delay;
            lock (_gate)
            {
                rt.SeedFailures++;
                delay = TimeSpan.FromTicks(Math.Min(SeedBackoffFloor.Ticks << Math.Min(rt.SeedFailures - 1, 10), SeedBackoffCeiling.Ticks));
                rt.Status.State = "Error";
                rt.Status.InitialSyncDone = false;
                rt.Status.LastError = message;
                rt.Status.Lag = $"种子失败，{delay.TotalMinutes:0} 分钟后重试";
                rt.SeedBackoffUntil = DateTime.UtcNow + delay;
            }
            NodeStateStore.SetInitialSyncDone(job.Id, false);
            return message;
        }
        finally
        {
            lock (_gate) rt.SeedRunning = false;
        }
    }

    /// <summary>分片边界：已暂停或已取消则返回给引擎的说明（已置 Paused 状态、不算失败），否则返回 null。</summary>
    private string? PauseOrCancel(JobRuntime rt, CancellationToken ct)
    {
        if (SnapshotPaused(rt))
        {
            SetStatus(rt, "Paused", "种子已暂停（手动暂停/维护模式）。恢复同步后由引擎自动重入，从下一个分片续传");
            return "种子已暂停：恢复同步后由引擎重入续传";
        }
        return null;
    }

    private bool SnapshotPaused(JobRuntime rt)
    {
        lock (_gate) return rt.Paused;
    }

    private void SetStatus(JobRuntime rt, string state, string lag, int? queueDepth = null, bool isError = false)
    {
        lock (_gate)
        {
            rt.Status.State = state;
            rt.Status.Lag = lag;
            if (queueDepth is not null) rt.Status.QueueDepth = queueDepth;
            if (!isError) rt.Status.LastError = null;
            else rt.Status.LastError = lag;
        }
    }

    /// <summary>
    /// 复用本地分片时判断对端那一片是否已经完整到达且内容一致。对端通道支持哈希时比对 SHA256；
    /// 不支持（返回 null）时退回只比大小——那一步还有对端还原的 CHECKSUM 兜底，失败则作废续传素材。
    /// </summary>
    private static async Task<bool> StripeAlreadyOnPeerAsync(ISyncTransfer transfer, string localPath, string remotePath, CancellationToken ct)
    {
        if (await StatPeerSizeAsync(transfer, remotePath, ct).ConfigureAwait(false) != SizeOfFile(localPath))
            return false;
        if (transfer is not IEnhancedSyncTransfer enhanced) return true;
        string? peerSha;
        try { peerSha = await enhanced.GetPeerSha256Async(remotePath, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        if (peerSha is null) return true;
        return string.Equals(peerSha, Sha256OfFile(localPath), StringComparison.OrdinalIgnoreCase);
    }

    private static string Sha256OfFile(string path)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = sha.ComputeHash(stream);
        var sb = new System.Text.StringBuilder(hash.Length * 2);
        foreach (var b in hash) sb.Append(b.ToString("X2"));
        return sb.ToString();
    }

    /// <summary>查询对端文件大小（不存在/查询失败返回 null——按「未推送」处理走重推，安全方向）。</summary>
    private static async Task<long?> StatPeerSizeAsync(ISyncTransfer transfer, string remotePath, CancellationToken ct)
    {
        try
        {
            var info = await transfer.StatOnPeerAsync(remotePath, ct).ConfigureAwait(false);
            return info is null || info.IsDirectory ? null : info.Size;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 限速推送一个文件到对端（种子分片与日志 .trn 共用；C15/§6.1）：
    /// HTTP 通道走分块流式（1MB/块逐块过令牌桶，消除先长等后突发），非 HTTP 通道退回整文件先等待再推。
    /// 种子/日志不做内容 SHA256（多 GB 备份多读一遍代价高；完整性由 RESTORE CHECKSUM/日志链校验兜底，
    /// 与 TransferClient.PushToPeerAsync 基础路径的取舍一致）。
    /// </summary>
    private static async Task PushFileThrottledAsync(
        JobRuntime rt, ISyncTransfer transfer, string localPath, string remotePath, CancellationToken ct)
    {
        if (transfer is IEnhancedSyncTransfer http)
        {
            await http.PushStreamToPeerAsync(localPath, remotePath, PushChunkBytes,
                (bytes, token) => rt.Throttle.WaitAsync(bytes, token),
                sourceMtimeUtc: null, sendChecksum: false, ct).ConfigureAwait(false);
        }
        else
        {
            await rt.Throttle.WaitAsync(SizeOfFile(localPath), ct).ConfigureAwait(false);
            await transfer.PushToPeerAsync(localPath, remotePath, ct).ConfigureAwait(false);
        }
    }

    /// <summary>把一小段文本写到对端任务目录下的指定文件（临时文件 + 推送 + 删除临时文件）。</summary>
    private static async Task PushSmallTextAsync(ISyncTransfer transfer, string taskDir, string fileName, string text, CancellationToken ct)
    {
        var local = Path.Combine(taskDir, fileName);
        try
        {
            Directory.CreateDirectory(taskDir);
            AtomicWriteText(local, text);
            await transfer.MkdirOnPeerAsync(taskDir, ct).ConfigureAwait(false);
            await transfer.PushToPeerAsync(local, Path.Combine(taskDir, fileName), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>重新种子标志：置位后推到对端；清除时两端都删。推送失败不阻断种子（备侧最坏多重放一轮，由 4305 兜底）。</summary>
    private static async Task SetReseedingFlagAsync(ISyncTransfer transfer, string taskDir, bool on, CancellationToken ct)
    {
        var local = Path.Combine(taskDir, BackupLayout.ReseedingFlagFileName);
        var remote = Path.Combine(taskDir, BackupLayout.ReseedingFlagFileName);
        try
        {
            if (on)
            {
                Directory.CreateDirectory(taskDir);
                AtomicWriteText(local, DateTime.UtcNow.ToString("O"));
                await transfer.MkdirOnPeerAsync(taskDir, ct).ConfigureAwait(false);
                await transfer.PushToPeerAsync(local, remote, ct).ConfigureAwait(false);
            }
            else
            {
                TryDeleteFile(local);
                await transfer.DeleteOnPeerAsync(remote, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 全量备份到一组分片文件（STRIPE，WITH INIT 覆盖；引擎自动均衡各片大小）。
    /// COMPRESSION 双发：先带 COMPRESSION（2012 SP1+/2014+ 标准版可用），失败则去掉重试
    /// （2022 Express 实测第一次报 1844「not supported on Express Edition」+ 3013，走第二条成功）。
    /// </summary>
    private static async Task BackupDatabaseAsync(
        string target, string connectionString, string db, IReadOnlyList<string> stripePaths, CancellationToken ct)
    {
        var dbq = SqlText.QuoteIdentifier(db);
        var disks = string.Join(", ", stripePaths.Select(p => "DISK=" + SqlText.QuotePath(p)));
        try
        {
            await Sql.ExecAsync(target, connectionString,
                $"BACKUP DATABASE {dbq} TO {disks} WITH INIT, CHECKSUM, COMPRESSION", ct).ConfigureAwait(false);
        }
        catch (SqlServerError first)
        {
            try
            {
                await Sql.ExecAsync(target, connectionString,
                    $"BACKUP DATABASE {dbq} TO {disks} WITH INIT, CHECKSUM", ct).ConfigureAwait(false);
            }
            catch (SqlServerError second)
            {
                // 两次错误都带上（压缩失败的根因往往在第一次），错误号透传（备档号如 3201 供排障定位）
                throw new SqlServerError(target,
                    $"全量备份失败（带 COMPRESSION 报错「{first.Message}」，去掉 COMPRESSION 重试仍失败）：{second.Message}",
                    second, second.SqlErrorNumber);
            }
        }
    }

    /// <summary>
    /// 种子前的磁盘空间预检：库数据文件总量（sys.master_files）对比本机与对端备份目录所在卷的剩余空间。
    /// 压缩后的备份通常远小于库，所以只有「剩余连库大小的四分之一都不到」才拒绝并说明需要多少；
    /// 对端剩余空间经对端实例的 xp_fixeddrives 查询（需 sysadmin，查不到则跳过）。返回 null 表示可以继续。
    /// </summary>
    private static async Task<string?> CheckSeedSpaceAsync(
        SyncJobDefinition job, string target, string cs, string peerTarget, string peerCs, string db, string taskDir, CancellationToken ct)
    {
        long dbBytes = -1;
        try
        {
            var sizeText = await Sql.ScalarAsync(target, cs,
                $"SELECT CAST(SUM(size) * 8 AS bigint) FROM sys.master_files WHERE database_id = DB_ID({SqlText.QuoteStringLiteral(db)})",
                ct).ConfigureAwait(false);
            long.TryParse(sizeText.Trim(), out dbBytes);
        }
        catch (SqlServerError) { return null; }
        if (dbBytes <= 0) return null;

        const long marginBytes = 256L * 1024 * 1024;
        var gb = 1024.0 * 1024 * 1024;
        var local = DriveSpaceOf(taskDir);
        if (local is not null)
        {
            var available = local.Value.AvailableBytes;
            if (available < dbBytes / 4 + marginBytes)
                return $"本机备份目录所在卷剩余 {available / gb:0.0} GB，放不下 {db} 的全量备份（数据文件 {dbBytes / gb:0.0} GB）。请清理磁盘或把 BackupDir 换到更大的卷";
            if (available < dbBytes + marginBytes)
                EventSink.Warn($"任务 [{job.Name}] 本机备份目录所在卷剩余 {available / gb:0.0} GB，仅略大于 {db} 的数据文件大小（{dbBytes / gb:0.0} GB）；"
                    + "未压缩的全量备份可能写不满，失败后会按 1/2/4… 分钟退避重试");
        }

        try
        {
            var rows = await Sql.QueryAsync(peerTarget, peerCs, "EXEC master.dbo.xp_fixeddrives", ct).ConfigureAwait(false);
            var root = (Path.GetPathRoot(taskDir) ?? "").TrimEnd('\\');
            foreach (var row in rows)
            {
                var drive = row.TryGetValue("Drive", out var d) ? d.Trim() : "";
                if (!string.Equals(drive, root, StringComparison.OrdinalIgnoreCase)) continue;
                if (long.TryParse(row.TryGetValue("MB Free", out var freeMb) ? freeMb.Trim() : "", out var mb))
                {
                    var peerBytes = mb * 1024L * 1024;
                    if (peerBytes < dbBytes / 4 + marginBytes)
                        return $"对端实例的 {root}\\ 剩余 {peerBytes / gb:0.0} GB，接收不了 {db} 的全量备份（数据文件 {dbBytes / gb:0.0} GB）。请清理对端磁盘或更换 BackupDir";
                }
                break;
            }
        }
        catch (SqlServerError) { /* 对端盘剩余查不到（无权限等）：不据此拒绝 */ }
        return null;
    }

    /// <summary>
    /// 对端种子恢复：RESTORE FILELISTONLY 列出全部介质族成员读逻辑文件名，按对端实例默认数据/日志目录重定位
    /// （备机盘符/目录布局通常与主不同），FROM DISK=(全部分片) WITH NORECOVERY 留在恢复态等日志流；
    /// REPLACE 覆盖旧库文件（回切重种子场景）；CHECKSUM 校验备份完整性——备份恒带 CHECKSUM 生成。
    /// FILESTREAM/内存优化容器（Type S）没有文件名、是一个目录，重定位到对端默认数据目录下的同名文件夹。
    /// </summary>
    private static async Task RestoreSeedOnPeerAsync(
        string target, string connectionString, string db, IReadOnlyList<string> seedOnPeerPaths, CancellationToken ct)
    {
        var dbq = SqlText.QuoteIdentifier(db);

        // 条带集（多介质族）必须列全成员：只给首片时 RESTORE 报 3132「All members must be provided」
        // （2022/2012 SP4 实测 FILELISTONLY 单片也能过，但 HEADERONLY/VERIFYONLY/RESTORE 都要求列全，统一列全不留侥幸）
        var allDisks = string.Join(", ", seedOnPeerPaths.Select(p => "DISK=" + SqlText.QuotePath(p)));
        var files = await Sql.QueryAsync(target, connectionString,
            $"RESTORE FILELISTONLY FROM {allDisks}", ct).ConfigureAwait(false);
        if (files.Count == 0)
            throw new SqlServerError(target, $"种子备份 FILELISTONLY 未返回文件（{seedOnPeerPaths[0]} 可能未推送成功或损坏）");

        var paths = await Sql.QueryAsync(target, connectionString,
            "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)) AS DataPath, "
            + "CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000)) AS LogPath",
            ct).ConfigureAwait(false);
        var dataDir = WithTrailingSeparator(paths.Count > 0 && paths[0].TryGetValue("DataPath", out var dataPath) ? dataPath! : "");
        var logDir = WithTrailingSeparator(paths.Count > 0 && paths[0].TryGetValue("LogPath", out var logPath) ? logPath! : "");
        if (dataDir.Length == 0)
            throw new SqlServerError(target, "无法获取对端实例默认数据目录（SERVERPROPERTY('InstanceDefaultDataPath')，需 SQL Server 2012+）");

        var moves = new List<string>();
        var dataIndex = 0;
        var logIndex = 0;
        foreach (var file in files)
        {
            var type = file.TryGetValue("Type", out var typeValue) ? typeValue! : "";
            var logical = file.TryGetValue("LogicalName", out var logicalName) ? logicalName! : "";
            if (logical.Length == 0) continue;
            if (type == "D")
            {
                dataIndex++;
                var to = Path.Combine(dataDir, db + (dataIndex > 1 ? dataIndex.ToString() : "") + ".mdf");
                moves.Add($"MOVE {SqlText.QuoteStringLiteral(logical)} TO {SqlText.QuotePath(to)}");
            }
            else if (type == "L")
            {
                logIndex++;
                var to = Path.Combine(logDir.Length > 0 ? logDir : dataDir, db + "_log" + (logIndex > 1 ? logIndex.ToString() : "") + ".ldf");
                moves.Add($"MOVE {SqlText.QuoteStringLiteral(logical)} TO {SqlText.QuotePath(to)}");
            }
            else if (type == "S")
            {
                var to = Path.Combine(dataDir, db + "_" + logical);
                moves.Add($"MOVE {SqlText.QuoteStringLiteral(logical)} TO {SqlText.QuotePath(to)}");
            }
        }
        if (moves.Count == 0)
            throw new SqlServerError(target, "种子备份中未找到数据/日志文件（FILELISTONLY Type D/L）");

        var sql = $"RESTORE DATABASE {dbq} FROM {allDisks} WITH NORECOVERY, REPLACE, CHECKSUM, "
            + string.Join(", ", moves);
        await Sql.ExecAsync(target, connectionString, sql, ct).ConfigureAwait(false);
    }

    private static string WithTrailingSeparator(string? dir)
    {
        dir = (dir ?? "").Trim();
        if (dir.Length == 0) return "";
        return dir.EndsWith('\\') || dir.EndsWith('/') ? dir : dir + @"\";
    }

    /// <summary>
    /// 删除本地任务目录中旧日志链的全部 .trn 与游标类标记（重种子后新链从零开始，防 4305 死循环）；
    /// 同时回收清单外的陈旧种子分片。隔离目录与本地尾日志目录不动。
    /// </summary>
    // IReadOnlySet 为 net5+ 类型（net4x 轨缺失），收 HashSet
    private static void PurgeOldChainFiles(string taskDir, HashSet<string> keepSeedNames)
    {
        try
        {
            if (!Directory.Exists(taskDir)) return;
            foreach (var path in Directory.EnumerateFiles(taskDir))
            {
                var name = Path.GetFileName(path);
                if (LogBackupFile.IsLogBackup(name)
                    || (SeedBackup.IsSeedStripe(name) && !keepSeedNames.Contains(name)))
                    TryDeleteFile(path);
            }
            TryDeleteFile(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName));
            TryDeleteFile(Path.Combine(taskDir, BackupLayout.FrozenMarkerFileName));
            TryDeleteFile(Path.Combine(taskDir, BackupLayout.BaselineBackupFileName));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 删除对端任务目录中的旧日志链残留（.trn、应用游标、推送水位、对端状态、清单外分片）。
    /// 单个文件删除失败不中止整轮：其余文件照删，失败的在还原之后再清一遍，仍有残留则告警。
    /// </summary>
    private static async Task PurgeOldChainOnPeerAsync(
        ISyncTransfer transfer, string taskDir, CancellationToken ct, HashSet<string> keepSeedNames, string peerTarget)
    {
        List<RemoteFileInfo> entries;
        try { entries = await transfer.ListOnPeerAsync(taskDir, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return; }
        var failed = 0;
        var failedNames = new List<string>();
        foreach (var f in entries)
        {
            if (f.IsDirectory) continue;
            var name = Path.GetFileName(f.FullPath);
            var remove = LogBackupFile.IsLogBackup(name)
                         || name.Equals(BackupLayout.AppliedMarkerFileName, StringComparison.OrdinalIgnoreCase)
                         || name.Equals(BackupLayout.PushedWatermarkFileName, StringComparison.OrdinalIgnoreCase)
                         || name.Equals(BackupLayout.PeerStateFileName, StringComparison.OrdinalIgnoreCase)
                         || name.Equals(BackupLayout.FrozenMarkerFileName, StringComparison.OrdinalIgnoreCase)
                         || (SeedBackup.IsSeedStripe(name) && !keepSeedNames.Contains(name));
            if (!remove) continue;
            try { await transfer.DeleteOnPeerAsync(f.FullPath, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                failedNames.Add(name);
            }
        }
        if (failed > 0)
            EventSink.Warn($"清理对端 {peerTarget} 旧日志链时有 {failed} 个文件删不掉（{string.Join(", ", failedNames.Take(5))}）："
                + "多半是 SQL Server 正在读取。备侧若把旧链文件重放到新种子上会报 4305/3154 并被隔离，不影响新种子");
    }

}
