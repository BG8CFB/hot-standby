using System.IO;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 主侧种子流程：判定对端是否需要种子 → （需要才）pg_basebackup → 推送到对端配置根目录下的种子目录。
/// 对端状态按三态处理：健康流备（跳过）/ 确需种子（推送）/ 未知（对端 PG 连不上或探测异常：本轮不动）——
/// 把「连不上」当成「无副本」会让备机 PG 停机期间每个 reconcile 节拍都重做一次全量备份并整份推送。
/// 种子失败按 1→30 分钟指数退避；人工「完全镜像」走强制路径。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    internal enum PeerKind { PrimaryLike, StuckStandby, StreamingStandby }

    /// <summary>种子判定结论：Proceed=本轮做全量种子；Healthy=对端副本健康（本机标记可置真）；Note=状态文案。</summary>
    internal sealed record SeedPlan(bool Proceed, bool Healthy, string Note);

    /// <summary>
    /// 全量种子（主节点调用；引擎 Reconcile 周期重入）。返回错误或 null。
    /// 幂等：对端健康流备、或已推送的种子对端尚未消费、或处于失败退避期 → 不动，返回 null。
    /// 探测异常（未知）→ 不做种子，返回原因（让引擎日志如实记「本轮未执行」而不是「已重新种子」）。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        lock (_lock)
        {
            // 并发去重门：引擎 reconcile 与运行时构建会同时各调一次，两个 pg_basebackup 抢同一暂存目录
            if (st.InitialSyncRunning) return null;
            st.InitialSyncRunning = true;
        }
        try { return await SeedCoreAsync(job, role, st, ct); }
        finally { lock (_lock) st.InitialSyncRunning = false; }
    }

    private async Task<string?> SeedCoreAsync(SyncJobDefinition job, NodeRole role, JobState st, CancellationToken ct)
    {
        if (role != NodeRole.Primary)
        {
            SetStatus(st, "Idle", lag: "备节点等待主节点推送种子");
            return null; // 备侧恢复由 StartAsync / 监视循环检测命令文件完成
        }

        var s = Settings(job);
        var transfer = SyncRuntime.Transfer;
        if (transfer is null)
            return Fail(st, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动或处于单机模式）");

        // 对端可达性预检：对端整机/Agent 离线时调用方可能反复触发种子生成；先探一次，不可达即快速返回等下拍
        try { await transfer.StatOnPeerAsync("/", ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(st, $"对端传输通道不可达（{Trunc(Describe(ex), 120)}），跳过本轮种子生成，等待对端上线");
        }

        var force = DetectForcedResync(st, job.Id);
        SeedPlan plan;
        try
        {
            plan = await PlanSeedAsync(transfer, s, st, job.Id, force, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 未知：对端 PG 宕机 / 连不上 / 探测语句出错。绝不当成「无副本」——那会触发全量备份风暴
            var reason = $"对端 PostgreSQL {s.Peer.Describe} 探测失败（{Trunc(Describe(ex), 160)}），本轮不做种子，等待对端数据库上线";
            lock (_lock) st.SeedNote = reason;
            SetStatus(st, "Syncing", lag: reason);
            EmitWarnThrottled(st, job, reason);
            return reason;
        }

        if (!plan.Proceed)
        {
            lock (_lock) st.SeedNote = plan.Note;
            if (plan.Healthy) MarkInitialSyncDone(st, job.Id, true);
            // 健康流备且本机还残留未送达的强制请求（对端离线时发起、现已归队）：种子终须送达，下一轮继续
            SetStatus(st, plan.Healthy ? "CaughtUp" : "Syncing", lag: plan.Note);
            return null;
        }

        try
        {
            PgVersion ver;
            bool slotBusy;
            await using (var admin = await OpenLocal(s, ct))
            {
                ver = admin.Version ?? throw new InvalidOperationException(
                    $"无法探测本机 PostgreSQL 版本（SELECT version()），不能确定种子格式");
                // 幂等：已存在则跳过（--create-slot 交由这里统一处理）；失效槽重建意味着这次种子是备机离线过久的代价
                if (await admin.EnsureReplicationSlotAsync(s.Slot, ct))
                    EventSink.Warn($"任务 {job.Id}：复制槽 {s.Slot} 曾被服务端判为失效，已重建，改为全量重种子");
                // 备库现在真的在消费这个槽（见 WriteStandbyConfigAsync）：它被占用时 pg_basebackup --slot 会直接报
                // 「replication slot "…" is active for PID」（PG16 实测，完全镜像对健康流备重做必中）。
                // 槽被占用说明 WAL 已有保护，这一份基础备份交给 pg_basebackup 自己的临时复制槽。
                slotBusy = (await admin.GetSlotAsync(s.Slot, ct)) is { Active: true };
            }

            // 1) pg_basebackup 基础备份到暂存目录（密码走 PGPASSWORD；-R 自动写 standby 标识与 primary_conninfo）
            var exe = FindTool("pg_basebackup", s, ver);
            if (exe is null) return RegisterSeedFailure(st, job, MissingTool("pg_basebackup", s, ver));

            var seedDir = LocalSeedDir(s, job.Id);
            try { Directory.CreateDirectory(seedDir); }
            catch (Exception ex) { return RegisterSeedFailure(st, job, $"无法创建种子暂存目录 {seedDir}: {Describe(ex)}"); }

            // 空间预检：整份基础备份先落暂存盘，几百 GB 的库写满系统盘后失败得毫无必要
            long? needBytes;
            try { await using var a = await OpenLocal(s, ct); needBytes = await EstimateSeedBytesAsync(a, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { needBytes = null; }
            var freeBytes = FreeDiskBytes(seedDir);
            if (needBytes is { } need && freeBytes is { } free && need > free)
                return RegisterSeedFailure(st, job,
                    $"磁盘空间不足：种子约需 {PgSize.DescribeMb(need / (1024 * 1024))}，暂存目录 {seedDir} 所在盘仅剩 "
                    + $"{PgSize.DescribeMb(free / (1024 * 1024))}。请在 Settings[\"seedTempDir\"] 指向空间足够的盘");

            // 旧种子清理带重试：Defender/备份软件瞬时锁会让首删 Access denied
            if (!await TryDeleteDirectoryAsync(seedDir, ct))
                return RegisterSeedFailure(st, job, $"无法清理旧种子暂存目录 {seedDir}（疑似被杀毒/备份软件锁定），请稍后重试或手工删除");
            Directory.CreateDirectory(seedDir);

            SetStatus(st, "Syncing", lag: $"正在 pg_basebackup 生成基础备份…（{Trunc(plan.Note, 80)}）");
            var maxRate = string.IsNullOrWhiteSpace(s.MaxRate) ? null : PgSize.NormalizeBaseBackupRate(s.MaxRate!);
            var args = PgTools.BaseBackupArgs(s.ToolsHost, s.Port, s.User, seedDir, slotBusy ? null : s.Slot, maxRate);
            var (code, err) = await PgTools.RunAsync(exe, args, s.Password, ct, s.BackupTimeoutSec);
            if (code != 0)
                return RegisterSeedFailure(st, job, $"pg_basebackup 失败（退出码 {code}）: {Trunc(err, 400)}");

            // 2) data 目录 → 写恢复命令文件（备侧见到即执行恢复）
            var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
            if (dataDir is null)
                return RegisterSeedFailure(st, job, "无法探测本机 data 目录（服务 binpath 未解析到 -D 参数）。"
                    + "请在任务 Settings[\"dataDir\"] 显式填写，例如 C:\\Program Files\\PostgreSQL\\16\\data");

            var cmd = new RestoreCommand
            {
                JobId = job.Id,
                DataDir = dataDir,
                MajorVersion = ver.Major,
                ServiceName = PickLocalService(ver),
                Force = force,
            };
            await FileCompat.WriteAllTextAsync(Path.Combine(seedDir, RestoreCmdFile), cmd.Serialize(), ct);

            // 3) 逐文件推对端。命令文件最后推：目录树先就位，备侧不会消费半截种子。重推前先删对端的旧命令文件——
            //    目录是逐文件覆盖的，旧的若还在，推到一半断链时备侧会把「新旧混合」的目录当成完整种子消费。
            //    推送中标记先于数据落位、命令文件落位之后才撤：备侧见到它就不清理种子目录（清理与推送并发同样会推出残缺种子）
            SetStatus(st, "Syncing", lag: "正在推送种子到备节点…");
            var remoteSeedDir = SeedDir(job.Id);
            try { await transfer.DeleteOnPeerAsync(Path.Combine(remoteSeedDir, RestoreCmdFile), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 删不掉旧命令文件：推送本身多半也会失败，按失败退避 */ }
            var localPushing = Path.Combine(seedDir, PushingMarker);
            await FileCompat.WriteAllTextAsync(localPushing, "", ct);
            try
            {
                await transfer.MkdirOnPeerAsync(remoteSeedDir, ct);
                await transfer.PushToPeerAsync(localPushing, PushingMarkerPath(job.Id), ct);
                await PushDirectoryAsync(transfer, seedDir, remoteSeedDir, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RestoreCmdFile, PushingMarker }, ct);
                try { await transfer.DeleteOnPeerAsync(PushingMarkerPath(job.Id), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EventSink.Warn($"任务 {job.Id} 撤销对端的推送中标记失败（{Trunc(Describe(ex), 120)}）：备侧两倍备份超时后会自行按残留处理");
                }
            }
            finally { TryDeleteFileQuiet(localPushing); }

            // 推送成功即复位退避并落盘（引擎 reconcile 以 NodeStateStore 为准；备侧消费失败由其自身退避重试）
            lock (_lock) { st.SeedFailures = 0; st.SeedNote = null; }
            MarkInitialSyncDone(st, job.Id, true, nameof(NodeRole.Primary));
            ClearForcedResync(st, job.Id);
            var note = force ? "完全镜像：种子已推送，等待备节点恢复" : "种子已推送，等待备节点恢复";
            lock (_lock) st.SeedNote = note;
            SetStatus(st, "CaughtUp", lag: note);
            try { Directory.Delete(seedDir, true); } catch { /* 本地暂存清理失败不影响流程，下次种子前会清 */ }
            return null;
        }
        catch (NpgsqlException ex)
        {
            return RegisterSeedFailure(st, job, $"初始同步失败: {Describe(ex)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RegisterSeedFailure(st, job, $"初始同步失败: {Describe(ex)}");
        }
    }

    /// <summary>种子失败登记：连续失败次数 +1（退避拉长），状态 Error，即时走事件链。</summary>
    private string RegisterSeedFailure(JobState st, SyncJobDefinition job, string err)
    {
        lock (_lock)
        {
            st.SeedFailures++;
            st.LastSeedAttemptUtc = DateTime.UtcNow;
            st.SeedNote = err;
        }
        return Fail(st, err);
    }

    /// <summary>指数退避：第 n 次连续失败后等 floor×2^(n-1)，封顶 ceiling；没有失败则不等。</summary>
    internal static TimeSpan SeedBackoff(int failures, TimeSpan? floor = null, TimeSpan? ceiling = null)
    {
        if (failures <= 0) return TimeSpan.Zero;
        var f = (floor ?? SeedBackoffFloor).TotalSeconds;
        var c = (ceiling ?? SeedBackoffCeiling).TotalSeconds;
        var shift = Math.Min(failures - 1, 16);
        return TimeSpan.FromSeconds(Math.Min(f * (1L << shift), c));
    }

    internal static string DescribeWait(TimeSpan wait) =>
        wait.TotalSeconds < 60 ? $"{(int)wait.TotalSeconds} 秒" : $"{(int)Math.Ceiling(wait.TotalMinutes)} 分钟";

    /// <summary>
    /// 现在要不要给对端做种子。跳过的理由按优先级：上次推送的种子对端还没消费（耐心窗内）→ 本机 pg_stat_replication
    /// 有备机连入 → 对端是健康流备 → 对端「恢复态但没在流复制」第一次观测（瞬态抖动先观察一轮，reconcile 每轮 ≥60s）
    /// → 距上次种子尝试不足退避间隔。探测异常（对端 PG 连不上）直接上抛，由调用方按未知处理。
    /// </summary>
    private async Task<SeedPlan> PlanSeedAsync(ISyncTransfer transfer, PgJobSettings s, JobState st, string jobId,
        bool force, CancellationToken ct)
    {
        if (force) return BackoffGate(st, new SeedPlan(true, false, "完全镜像：覆盖对端数据"));

        // 1) 已推送未消费：备侧按退避自行重试，重推解决不了它的问题，还会和它正在进行的拷贝打架；
        //    超过耐心窗仍未消费才认定备侧恢复失败、需要重推
        var pending = await StatOnPeerQuiet(transfer, Path.Combine(SeedDir(jobId), RestoreCmdFile), ct);
        if (pending is not null)
        {
            var age = DateTime.UtcNow - pending.LastWriteTimeUtc;
            if (age < SeedDeliveryPatience)
                return new SeedPlan(false, false,
                    $"种子已推送，等待备节点恢复（已等待 {DescribeWait(age)}；对端恢复失败会按退避自行重试）");
        }

        await using var admin = await OpenLocal(s, ct);

        // 2) 本机有备机连入（state=streaming 的 walsender）：健康
        if (await HasStreamingSenderAsync(admin, ct))
        {
            lock (_lock) { st.SeedFailures = 0; st.PeerStuckSeen = 0; }
            return new SeedPlan(false, true, "备节点流复制正常，无需全量种子");
        }

        // 2.5) 对端已明确标记「需要全量种子」（pg_rewind 失败 / 重指后起不来，实例保持停止）：此时对端 PG 连不上是
        //      必然的，按「未知」一轮轮等下去就是死路（只有人工把旧主重新拉起来变回可写才肯推）。见到标记即走种子路径
        if (await StatOnPeerQuiet(transfer, AwaitReseedMarkerPath(jobId), ct) is not null)
            return BackoffGate(st, new SeedPlan(true, false, "对端已标记需要全量种子（pg_rewind 失败或重指后未能启动），推送种子"));

        // 3) 对端实况
        var kind = await ProbePeerAsync(s, ct);
        if (kind == PeerKind.StreamingStandby)
        {
            lock (_lock) { st.SeedFailures = 0; st.PeerStuckSeen = 0; }
            return new SeedPlan(false, true, "对端已处于流复制状态，跳过全量");
        }

        bool observing;
        string why;
        lock (_lock)
        {
            if (kind == PeerKind.StuckStandby)
            {
                st.PeerStuckSeen++;
                observing = st.PeerStuckSeen < PeerStuckConfirmations;
            }
            else observing = false;
            why = kind == PeerKind.StuckStandby ? "对端处于恢复态但未建立流复制，重新种子" : "对端无副本挂载";
        }
        if (observing)
            return new SeedPlan(false, false, "对端处于恢复态但未建立流复制，下一轮复核仍异常才重新种子");
        return BackoffGate(st, new SeedPlan(true, false, why));
    }

    /// <summary>退避闸：上次种子尝试失败后不足退避间隔就先不做（强制请求同样受限——否则每次失败都会立刻再来一次全量备份）。</summary>
    private SeedPlan BackoffGate(JobState st, SeedPlan plan)
    {
        lock (_lock)
        {
            var wait = SeedBackoff(st.SeedFailures);
            if (st.SeedFailures > 0 && DateTime.UtcNow - st.LastSeedAttemptUtc < wait)
                return new SeedPlan(false, false, $"距上次种子尝试不足退避间隔（{DescribeWait(wait)}），暂不重试");
            st.SeedFailures++;
            st.LastSeedAttemptUtc = DateTime.UtcNow;
        }
        return plan;
    }

    /// <summary>本机 pg_stat_replication 是否有 state=streaming 的备机连入。backup（本机 pg_basebackup 的 walsender）
    /// 与 startup/catchup（还在建立连接/追赶）都不算：前者会把「正在做基础备份」当成「备机已在」，后者是卡住备库的瞬态。</summary>
    private static async Task<bool> HasStreamingSenderAsync(PgAdminClient admin, CancellationToken ct) =>
        (await GetReplicationRowsAsync(admin, ct)).Any(r => TryGet(r, "state").Equals("streaming", StringComparison.OrdinalIgnoreCase));

    /// <summary>对端实例实况。PrimaryLike=可写实例（空库/旧主）；StuckStandby=恢复态但接收器没在 streaming；抛出=连不上。</summary>
    private async Task<PeerKind> ProbePeerAsync(PgJobSettings s, CancellationToken ct)
    {
        await using var peer = await OpenPeer(s, ct);
        var inRecovery = await peer.IsInRecoveryAsync(ct);
        if (!string.Equals(inRecovery, "true", StringComparison.OrdinalIgnoreCase))
            return PeerKind.PrimaryLike;
        var row = await peer.GetWalReceiverRowAsync(ct);
        var status = row is not null && row.TryGetValue("status", out var rs) ? rs : "";
        // 只有「连上在收」（streaming / catchup）是健康。startup 是正在重试连接的卡住备库（槽被回收、口令错、
        // pg_hba 拒绝）每 5s 重连时的一瞬：把它当健康会在这一瞬跳过种子，恢复变成概率事件——归入 StuckStandby 走两轮
        // 防抖（主库刚重启、备库刚起的瞬态窗口两轮内自愈）。接收器进程不在或已停止同样是 StuckStandby
        return PgReplicationLogic.IsReceiving(status) ? PeerKind.StreamingStandby : PeerKind.StuckStandby;
    }

    /// <summary>对端同路径命令文件是否还在（查询失败按「不在」处理，交给后面的对端实况探测定夺）。</summary>
    private static async Task<RemoteFileInfo?> StatOnPeerQuiet(ISyncTransfer t, string remotePath, CancellationToken ct)
    {
        try { return await t.StatOnPeerAsync(remotePath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>对端「恢复态但未流复制」连续几次观测到才重种子：主库刚重启、备库接收器重连都有几秒的瞬态窗口。</summary>
    internal const int PeerStuckConfirmations = 2;

    /// <summary>种子体积估算：全部数据库大小 × 1.1 再加 64MB 余量（系统目录与 WAL 头）。查询失败返回 null。</summary>
    internal static async Task<long?> EstimateSeedBytesAsync(PgAdminClient admin, CancellationToken ct)
    {
        try
        {
            var v = await admin.ExecuteScalarAsync("SELECT COALESCE(SUM(pg_database_size(datname)), 0)::bigint::text FROM pg_database", ct);
            return long.TryParse(v ?? "", out var bytes) ? bytes / 10 * 11 + 64L * 1024 * 1024 : null;
        }
        catch { return null; }
    }

    /// <summary>测试注入点：返回路径所在盘的（可用字节，总容量字节）；生产恒为 null=真实磁盘。</summary>
    internal static Func<string, (long? Free, long? Total)>? DiskSpaceOverride;

    private static (long? Free, long? Total) DiskSpace(string path)
    {
        var injected = DiskSpaceOverride?.Invoke(path);
        if (injected.HasValue) return injected.Value;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return (null, null);
            var drive = new DriveInfo(root);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch { return (null, null); }
    }

    /// <summary>路径所在盘的可用字节（网络路径/未知盘返回 null）。</summary>
    internal static long? FreeDiskBytes(string path) => DiskSpace(path).Free;

    /// <summary>路径所在盘的总容量字节（未知返回 null）。</summary>
    internal static long? DriveSizeBytes(string path) => DiskSpace(path).Total;

    /// <summary>递归推送目录到对端同路径；excludeTop 里的顶层文件（命令文件）最后推（先建目录树，再落命令文件防半截消费），
    /// skip 里的顶层文件（已单独推过的推送中标记）不再推。</summary>
    private static async Task PushDirectoryAsync(ISyncTransfer t, string srcDir, string remoteDir,
        HashSet<string> excludeTop, CancellationToken ct)
    {
        await t.MkdirOnPeerAsync(remoteDir, ct);
        var last = new List<string>();
        foreach (var f in Directory.GetFiles(srcDir))
        {
            var name = Path.GetFileName(f);
            if (name.Equals(PushingMarker, StringComparison.OrdinalIgnoreCase)) continue;
            if (excludeTop.Contains(name)) { last.Add(f); continue; }
            await t.PushToPeerAsync(f, Path.Combine(remoteDir, name), ct);
        }
        foreach (var d in Directory.GetDirectories(srcDir))
            await PushDirectoryAsync(t, d, Path.Combine(remoteDir, Path.GetFileName(d)), excludeTop, ct);
        foreach (var f in last)
            await t.PushToPeerAsync(f, Path.Combine(remoteDir, Path.GetFileName(f)), ct);
    }

    /// <summary>删目录带 3 次重试（间隔 1s）：瞬时文件锁（杀毒/备份扫描）下首删会抛 Access denied。</summary>
    private static async Task<bool> TryDeleteDirectoryAsync(string dir, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            try { Directory.Delete(dir, true); return true; }
            catch { /* 重试 */ }
            if (!Directory.Exists(dir)) return true;
            await Task.Delay(1000, ct);
        }
        return !Directory.Exists(dir);
    }

    // ---- 强制重做（完全镜像 / 选择数据源）的识别 ----

    /// <summary>
    /// 人工「完全镜像 / 选择数据源」在引擎侧只做一件事：把 NodeStateStore 里该任务的已完成标记置回 false 并立即 reconcile。
    /// 本机内存里的标记仍是 true——「内存已完成、落盘记录存在且为未完成」就是「用户明确要求重做」的信号
    /// （内存标记由本 Provider 独占维护，只在对端确实收到种子后才置位）。落盘记录整个不存在（node-state.json 丢失/损坏）
    /// 不算：那是状态文件问题，不该触发对端全量覆盖。识别到后写标记文件：请求完成前服务重启，重启后由标记文件恢复。
    /// </summary>
    internal bool DetectForcedResync(JobState st, string jobId)
    {
        bool forced;
        lock (_lock) forced = st.ForceResync;
        if (!forced)
        {
            var persisted = NodeStateStore.Load().Jobs;
            lock (_lock) forced = st.Status.InitialSyncDone && persisted.TryGetValue(jobId, out var r) && !r.InitialSyncDone;
        }
        if (!forced && !File.Exists(ResyncMarkerPath(jobId))) return false;

        lock (_lock)
        {
            st.ForceResync = true;
            st.Status.InitialSyncDone = false; // 与落盘值一致：种子重新送达对端之前不算完成
            if (!st.ForceAnnounced)
            {
                st.ForceAnnounced = true;
                EventSink.Warn($"任务 {jobId} 进入完全镜像：全量重推并覆盖对端数据目录（对端该任务数据将被覆盖）");
            }
        }
        if (!File.Exists(ResyncMarkerPath(jobId)))
        {
            try { File.WriteAllText(ResyncMarkerPath(jobId), DateTime.UtcNow.ToString("o")); }
            catch { /* 标记写不进去只影响重启后的请求恢复 */ }
        }
        return true;
    }

    private void ClearForcedResync(JobState st, string jobId)
    {
        lock (_lock) { st.ForceResync = false; st.ForceAnnounced = false; }
        TryDeleteFileQuiet(ResyncMarkerPath(jobId));
    }

    /// <summary>静默删文件（清理用；失败留待下轮，不影响主流程）。</summary>
    private static void TryDeleteFileQuiet(string path)
    {
        try { File.Delete(path); } catch { /* Defender 瞬时锁：下轮再清 */ }
    }

    /// <summary>静默删目录（清理用）。</summary>
    private static void TryDeleteDirectoryQuiet(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* 下轮再清 */ }
    }
}
