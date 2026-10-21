using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL Server 同步 Provider：托管式原生日志传送（Log Shipping）。
/// 方案（2012~2022 全版本通吃，不依赖镜像/AG 的版本/企业版限制）：
/// - 主节点：循环 BACKUP LOG → 按「推送游标」把积压的 .trn 全量按序推到对端 BackupDir（对端离线期间的漏推自动补齐）；
/// - 备节点：按文件名（UTC 毫秒时间戳，字典序=时间序=LSN 序）依次 RESTORE LOG WITH NORECOVERY；
/// - 接管：RESTORE DATABASE WITH RECOVERY；受控降级先取尾日志（WITH NORECOVERY,NO_TRUNCATE）推对端再降级，
///   把切换点事务补齐；回切：不接反向日志链，直接重新种子（取舍见 DemoteAsync）。
/// 初始全量同步的业务影响管控（任务书§5.2，审计缺陷 C15）：
/// - 限速：种子分片与日志推送统一过 TransferThrottle 令牌桶（Settings[MaxMBPerSec]，HTTP 通道逐 1MB 块限速）；
/// - 分批/暂停恢复：BACKUP STRIPE 多分片（Settings[StripeCount]），片间为暂停/恢复边界（借既有暂停机制：
///   pause→StopAsync 置 Paused，resume→StartAsync 复位），按已推分片大小比对断点续传；
/// - 低峰调度：Settings[InitialSyncWindow] 窗口外不启动种子（引擎 60s 重试至窗口开启）。
/// 服务器级登录名同步（审计缺陷 C17）：种子只搬用户库，master 登录名经 LoginSync 脚本化重建到对端
/// （初始种子完成时 + 主循环周期指纹比对），接管后应用方可登录；范围限制见 LoginSync 注释并在校验时披露。
/// 所有库名/路径进 SQL 前经 SqlText 白名单校验；密码只进连接串，绝不写入状态/日志。
/// </summary>
public sealed partial class SqlServerSyncProvider : ISyncProvider, Ha.Core.Contracts.IReplicaLagProbe
{
    public string Id => "sqlserver";

    public string DisplayName => "SQL Server 数据同步（托管日志传送）";

    /// <summary>支持的引擎大版本（探测用）。</summary>
    public IReadOnlyList<string> SupportedVersions { get; } = new[] { "2012", "2014", "2016", "2017", "2019", "2022" };

    private const string SeedFileName = "seed.bak";
    private const string AppliedMarkerFileName = "_hotah_last_applied.txt";
    private const int DefaultLogBackupIntervalSec = 5;
    private const int DefaultRetentionHours = 24;
    private const int DefaultLagWarnSec = 300;
    /// <summary>种子/日志分块流式推送的块大小（与 Files 模块一致）：限速按块过桶，消除「先长等后突发」。</summary>
    private const long PushChunkBytes = 1024 * 1024;
    /// <summary>主循环登录名指纹复查间隔：新增/改密登录名最迟此时延内推到对端。</summary>
    private static readonly TimeSpan LoginResyncInterval = TimeSpan.FromHours(1);
    /// <summary>包含式用户建议（C17 披露）的最小重复间隔：ValidateSettings 每分钟可能被 reconcile 重入，限频防刷屏。</summary>
    private static readonly TimeSpan ContainmentAdviceInterval = TimeSpan.FromHours(1);
    /// <summary>告警类事件（滞后 Warn / 持续错误 Error）的最小上报间隔：源头限频，防每轮循环刷屏（Windows 事件日志通道无自带节流）。</summary>
    private static readonly TimeSpan EventEmitInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StandbyPollInterval = TimeSpan.FromSeconds(2);
    /// <summary>C17 披露限频状态（jobId → 上次建议时间）。非任务运行状态，纯告警节流，不受「校验禁止写状态」约束。</summary>
    private static readonly Dictionary<string, DateTime> ContainmentAdviceAtUtc = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, JobRuntime> _jobs = new();

    /// <summary>单个同步任务的运行时状态（含后台循环句柄）。生命周期与本 Provider 实例一致。</summary>
    private sealed class JobRuntime
    {
        public SyncJobDefinition Def { get; set; } = new();
        public SyncJobStatus Status { get; } = new();
        public NodeRole Role { get; set; } = NodeRole.Unknown;
        public CancellationTokenSource? Cts { get; set; }
        public Task? Loop { get; set; }
        /// <summary>推送限速令牌桶（种子分片+日志推送共用；构造即按 Cfg 生效——引擎流程 InitialSyncAsync 先于 StartAsync）。</summary>
        public TransferThrottle Throttle { get; set; } = new(0);
        /// <summary>InitialSyncAsync 是否在途。主循环用它区分「等种子完成」（暂停恢复场景 StartAsync 先行）与「未种子」。</summary>
        public bool SeedRunning { get; set; }
        /// <summary>暂停请求（pause→StopAsync 置位；resume→StartAsync 复位）。种子推送在分片边界轮询此标志。</summary>
        public bool Paused { get; set; }
        /// <summary>备侧已应用到的最后一个 .trn 文件名（应用游标，持久化在 BackupDir 标记文件）。</summary>
        public string LastAppliedFile { get; set; } = "";
        /// <summary>主侧已成功推送的最大 .trn 文件名（推送游标，内存态）。对端离线期间的漏推文件按此游标逐轮补推。</summary>
        public string LastPushedFile { get; set; } = "";
        /// <summary>上次滞后告警时间（限频用）。</summary>
        public DateTime LastLagWarnUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次持续错误上报时间（限频 5 分钟）。</summary>
        public DateTime LastErrorEmitUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次登录名再同步尝试时间（无论成败都记录，防失败热重试）。</summary>
        public DateTime LastLoginSyncUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次成功同步到对端的登录名集合指纹（数量+MAX(modify_date)，变化才全量重放）。</summary>
        public string LastLoginFingerprint { get; set; } = "";
    }

    // ---------- ISyncProvider ----------

    /// <summary>
    /// 安装向导校验（只读探测 + 可选 AutoFix）：本机实例可达且版本受支持、库名/路径合法、
    /// 主侧库存在且恢复模式 FULL（非 FULL 且未开 AutoFix 时返回修复指引）、对端 1433 TCP 可达。
    /// 禁止写运行时状态；AutoFixRecoveryModel=true 时会实际执行 ALTER+全量基准备份（唯一例外，属设置修复非状态写入）。
    /// </summary>
    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) =>
        ValidateAsync(job, onPrimary).GetAwaiter().GetResult();

    /// <summary>
    /// 全量种子（主节点调用）：主侧 BACKUP（STRIPE 分片）→ 逐片限速推送 → 对端 RESTORE WITH NORECOVERY
    /// → 清两端旧日志链残留 → 登录名脚本化同步到对端 master（C17）。
    /// 业务影响管控（任务书§5.2，审计缺陷 C15）：
    /// - 低峰窗口（Settings[InitialSyncWindow]）：窗口外不启动（返回提示由引擎 60s 重试）；已开始的种子不因窗口结束而中止；
    /// - 限速（Settings[MaxMBPerSec]）：分片与推送统一过令牌桶，HTTP 通道逐 1MB 块限速；
    /// - 分批（Settings[StripeCount]）：BACKUP TO DISK=f1,f2,… 分片，片间是暂停/恢复边界（pause→StopAsync、resume→StartAsync）；
    /// - 断点续传：备份成功即写 manifest；重入时清单与本地分片吻合则不重备份，对端已完整到达的分片按大小跳过重推。
    ///   续传复用同一份全量快照安全：种子完成后首个 BACKUP LOG 从该快照 LSN 起链，事务不丢。
    /// 幂等、可重复调用（引擎 Reconcile 周期重入）：全新备份 WITH INIT 覆盖旧分片、对端 RESTORE WITH REPLACE
    /// 覆盖旧库、两端旧 .trn/应用游标清空重置——不留半成品状态，对端复活后重入即全新链路。
    /// 返回错误或 null。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role != NodeRole.Primary)
            return "初始同步只能在主节点执行（当前节点角色不是 Primary）";

        var db = Cfg(job, SettingsKeys.Database);
        if (!SqlText.IsValidIdentifier(db)) return "Settings[Database] 缺失或非法（仅允许字母/数字/下划线/中文/点）";
        var dir = Cfg(job, SettingsKeys.BackupDir);
        if (!SqlText.IsAcceptablePath(dir)) return "Settings[BackupDir] 缺失或非法（需 D:\\… 或 \\\\server\\share\\… 绝对路径）";

        var rt = GetOrCreate(job);

        // 低峰窗口门控（C15）：窗口外不启动重活。返回非 null 由引擎按「初始同步失败（下轮重试）」处理——
        // 引擎每 60s reconcile 重入，窗口开启后自动开始；窗口等待不是故障，状态文本如实展示等待原因
        var windowText = Cfg(job, SettingsKeys.InitialSyncWindow);
        if (windowText.Length > 0)
        {
            if (!InitialSyncWindow.TryParse(windowText, out var window))
                return "Settings[InitialSyncWindow] 格式非法（应为 HH:mm-HH:mm，如 22:00-06:00；留空=不限时间）";
            if (!window.Contains(DateTime.Now))
            {
                lock (_gate)
                {
                    rt.Status.State = "Idle";
                    rt.Status.Lag = $"等待低峰窗口 {window}（当前 {DateTime.Now:HH:mm}），窗口开启后自动开始";
                }
                return $"初始同步等待低峰窗口 {window}（Settings[InitialSyncWindow]），窗口开启后由引擎自动重试";
            }
        }

        var transfer = SyncRuntime.Transfer;
        if (transfer is null) return "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动？）";
        var peerHost = ResolvePeerHost(job);
        if (string.IsNullOrWhiteSpace(peerHost)) return "无法确定对端地址（Settings[PeerHost] 与 SyncRuntime.PeerAddress 均为空）";

        lock (_gate)
        {
            rt.Status.JobId = job.Id;
            rt.Status.State = "Syncing";
            rt.Status.LastError = null;
            rt.Status.Lag = "种子同步中";
            rt.SeedRunning = true;
        }

        try
        {
            Directory.CreateDirectory(dir);
            var instance = Cfg(job, SettingsKeys.Instance, ".");
            var password = PasswordOf(job);
            var localTarget = "本机实例 " + instance;
            var cs = ConnString.Build(instance, password);
            var maxMBps = CfgInt(job, SettingsKeys.MaxMBPerSec, 0, 0, 1_000_000);
            var stripeCount = CfgInt(job, SettingsKeys.StripeCount, 1, 1, 64);
            rt.Throttle.Configure(maxMBps); // GetOrCreate 已初始化，这里显式重读（窗口等待期间配置可能热更新）
            var rateHint = maxMBps > 0 ? $"，限速 {maxMBps} MB/s" : "";

            // 1) 本地种子分片：manifest 与本地分片完全吻合 → 复用（断点续传，跳过重备份）；
            //    否则全新备份（WITH INIT 全片覆盖）。COMPRESSION 双发（失败去掉压缩重试，2012 RTM 标准版路径）
            var manifestPath = Path.Combine(dir, SeedBackup.ManifestFileName);
            var parsed = SeedBackup.TryParseManifest(ReadTextSafe(manifestPath));
            var reuseLocal = false;
            List<SeedBackup.StripeInfo> stripes;
            if (parsed is not null && SeedBackup.LocalStripesMatch(dir, parsed))
            {
                stripes = parsed;
                reuseLocal = true;
                lock (_gate) rt.Status.Lag = $"复用上次中断的种子分片（{stripes.Count} 片），断点续传…";
            }
            else
            {
                lock (_gate) rt.Status.Lag = $"正在全量备份（{stripeCount} 个分片{rateHint}）…";
                var names = Enumerable.Range(1, stripeCount).Select(SeedBackup.StripeName).ToList();
                await BackupDatabaseAsync(localTarget, cs, db,
                    names.Select(n => Path.Combine(dir, n)).ToList(), ct).ConfigureAwait(false);
                stripes = names.Select(n => new SeedBackup.StripeInfo(n, SizeOfFile(Path.Combine(dir, n)))).ToList();
                try { File.WriteAllText(manifestPath, SeedBackup.BuildManifest(db, stripes, DateTime.UtcNow)); }
                catch (IOException) { /* 清单写失败：种子仍可完成，中断后退化全量重做（安全方向） */ }
                catch (UnauthorizedAccessException) { }
            }

            // 2) 逐片推送（分批执行 + 片间可暂停）：HTTP 通道逐 1MB 块过令牌桶；
            //    仅复用本地分片（同一次备份产物）时才信任对端大小比对跳过——对端 PUT 原子替换，「存在即完整」；
            //    重新备份后内容已换代，必须全部重推（+ 还原端 CHECKSUM，双保险防新旧分片混装）
            await transfer.MkdirOnPeerAsync(dir, ct).ConfigureAwait(false);
            for (var i = 0; i < stripes.Count; i++)
            {
                await WaitWhilePausedAsync(rt, ct).ConfigureAwait(false);
                var stripe = stripes[i];
                var localPath = Path.Combine(dir, stripe.FileName);
                var remotePath = Path.Combine(dir, stripe.FileName);
                if (reuseLocal && await StatPeerSizeAsync(transfer, remotePath, ct).ConfigureAwait(false) == SizeOfFile(localPath))
                    continue; // 上次中断前已完整推送：按分片续传跳过
                lock (_gate)
                {
                    rt.Status.Lag = $"分片推送中 {i + 1}/{stripes.Count}（{stripe.FileName}{rateHint}）";
                    rt.Status.QueueDepth = stripes.Count - i;
                }
                await PushFileThrottledAsync(rt, transfer, localPath, remotePath, ct).ConfigureAwait(false);
            }

            // 3) 对端 RESTORE：FILELISTONLY 读逻辑文件名（首个分片）→ 按对端实例默认数据/日志目录 MOVE 重定位
            //    → FROM DISK=(全部分片) WITH NORECOVERY, REPLACE, CHECKSUM
            lock (_gate)
            {
                rt.Status.Lag = "对端还原种子中…";
                rt.Status.QueueDepth = 0;
            }
            var peerInstance = ConnString.PeerDataSource(peerHost!, instance);
            await RestoreSeedOnPeerAsync("对端实例 " + peerInstance,
                ConnString.Build(peerInstance, password), db,
                stripes.Select(s => Path.Combine(dir, s.FileName)).ToList(), ct).ConfigureAwait(false);

            // 4) 清两端旧日志链残留（幂等重种子的关键，防 4305 死循环）：旧链 .trn 与旧应用游标若不清，
            // 备侧会把上一条链的文件按序重放到新种子上（LSN 对不上，4305/4326）→ 又标记 InitialSyncDone=false
            // 再次重种子，无限循环。两端 BackupDir 同路径互为镜像，必须两端都清；同时回收不属于当前清单的陈旧分片。
            // ToHashSet 为 net472+ API（net462 轨缺失），HashSet 构造等价替换
            var keepSeedNames = new HashSet<string>(stripes.Select(s => s.FileName), StringComparer.OrdinalIgnoreCase);
            PurgeOldChainFiles(dir, keepSeedNames);
            try
            {
                await PurgeOldChainOnPeerAsync(transfer, dir, ct, keepSeedNames).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 种子恢复刚在对端成功，此时对端清理失败极罕见；最坏后果是备侧 4305 → 引擎再次重种子（自愈路径），
                // 不据此判 InitialSync 失败。经事件桥告警（状态 LastError 稍后会被成功路径清空）
                EventSink.Warn($"任务 [{job.Name}] 重种子后清理对端旧日志链失败，备侧可能需要再次重种子：{SafeMessage(ex)}");
            }

            // 5) 登录名脚本化同步（C17）：种子只搬用户库，master 登录名须重建到对端，接管后应用才能登录。
            //    失败不判种子失败（数据保护已建立，登录名属可告警的运维缺口），主循环每小时会重试
            string loginSummary;
            if (SyncLoginsEnabled(job))
            {
                LoginSync.Result loginResult;
                try
                {
                    loginResult = await ApplyLoginsToPeerAsync(job, instance, peerHost!, password, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    loginResult = new LoginSync.Result(0, 0, 0, 1, SafeMessage(ex));
                    EventSink.Warn($"任务 [{job.Name}] 登录名同步失败（接管后应用可能无法用 SQL 认证登录，主循环将周期重试）: {SafeMessage(ex)}");
                }
                loginSummary = loginResult.Summary;
                // 记录指纹与时间：主循环启动后不会立刻重复一次全量登录名重放（查询在锁外，锁内只写字段）
                string fingerprint;
                try
                {
                    fingerprint = await Sql.ScalarAsync(localTarget, cs,
                        LoginSync.SelectFingerprintSql, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fingerprint = ""; // 指纹读取失败：主循环首小时多一次幂等重放，无害
                }
                lock (_gate)
                {
                    rt.LastLoginSyncUtc = DateTime.UtcNow;
                    // 有失败/冲突时不推进：主循环下轮周期重试（幂等重放），与周期路径的推进条件一致
                    if (!loginResult.HasProblems) rt.LastLoginFingerprint = fingerprint;
                }
            }
            else
            {
                loginSummary = "登录名同步未启用（Settings[SyncLogins]=false，接管后 SQL 认证登录名需自行保证）";
            }

            lock (_gate)
            {
                rt.LastAppliedFile = "";
                rt.LastPushedFile = ""; // 新链从零开始推送
                rt.Status.InitialSyncDone = true;
                Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true);
                rt.Status.State = "CaughtUp";
                rt.Status.Lag = $"种子完成，等待日志流；{loginSummary}";
                rt.Status.LastSyncUtc = DateTime.UtcNow;
                rt.Status.LagSeconds = null;
                rt.Status.QueueDepth = 0;
                rt.Status.LastError = null;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
            {
                rt.Status.State = "Error";
                rt.Status.InitialSyncDone = false;
                Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false);
                rt.Status.LastError = SafeMessage(ex);
            }
            return SafeMessage(ex);
        }
        finally
        {
            lock (_gate) rt.SeedRunning = false;
        }
    }

    /// <summary>启动角色循环：Primary=日志备份+推送；Standby=轮询本地 BackupDir 并按序重放。</summary>
    public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        CancellationTokenSource cts;
        lock (_gate)
        {
            rt.Status.JobId = job.Id;
            rt.Cts?.Cancel(); // 重入保护：先停旧循环再起新的
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rt.Cts = cts;
            rt.Role = role;
            rt.Paused = false; // resume：解除暂停门（在途种子推送的分片边界等待点放行，C15 可暂停/恢复）
            rt.Status.LastError = null;
            rt.Status.State = "Syncing";
            if (role == NodeRole.Standby)
                rt.LastAppliedFile = ReadAppliedMarker(BackupDirOf(job));
            rt.Loop = role == NodeRole.Primary
                ? Task.Run(() => PrimaryLoopAsync(rt, cts.Token), cts.Token)
                : Task.Run(() => StandbyLoopAsync(rt, cts.Token), cts.Token);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 停止后台循环（角色切换或服务停止；pause op 也走这里）。状态保留，循环内不再有新动作。
    /// 同时置暂停门：在途的种子分片推送会在下一个分片边界停下等待（C15 可暂停），resume（StartAsync）放行。
    /// 粒度边界=分片：单个分片的备份/推送中途无法暂停（SQL 命令不中断），到边界即停。
    /// </summary>
    public Task StopAsync(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        CancelAndAwaitLoop(rt);
        lock (_gate)
        {
            rt.Paused = true;
            if (rt.Status.State != "Error")
                rt.Status.State = "Paused";
        }
        return Task.CompletedTask;
    }

    /// <summary>备侧追赶：把本地未应用的 .trn 依次重放，budget 内全部应用完返回 true。</summary>
    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        try
        {
            return await ApplyPendingAsync(rt, budget, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
            {
                rt.Status.State = "Error";
                rt.Status.LastError = SafeMessage(ex);
                // 只有 LSN 断洞（4305 日志对不上 / 4214 缺全量基准）才降标记并持久化，触发引擎重种子；
                // 瞬时异常（网络抖动/对端重启）保持原值——否则秒级抖动也会被持久化成 false，引发全量重灌
                if (ex is SqlServerError { SqlErrorNumber: 4305 or 4214 })
                {
                    rt.Status.InitialSyncDone = false;
                    Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false); // 日志链断洞：需重新种子
                }
            }
            EmitErrorPeriodically(job, rt);
            return false;
        }
    }

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe）。语义边界（诚实披露）：
    ///  - pending&gt;0（已送达未应用的 .trn）→ 真实追赶滞后，取积压队头文件生成年龄，门控可靠；
    ///  - pending=0 → 无法区分「主死前链路健康」与「网断期间主侧 .trn 未送达」——日志传送的固有
    ///    RPO 黑洞（未送达的数据备机不可见）。报「检测不可用」放行
    ///    （可用性优先；未送达丢失由 WaitForCatchUpOnFailover + 降级尾日志机制缓解）。
    /// 调用前提：引擎仅在备机接管路径调用（主侧调用无意义）。
    /// </summary>
    public Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        try
        {
            var dir = BackupDirOf(job);
            var lastApplied = SnapshotLastApplied(rt);
            var pending = Directory.Exists(dir)
                ? LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), lastApplied)
                : [];
            if (pending.Count > 0)
            {
                var age = AgeOf(pending[0]);
                if (age is int sec) return Task.FromResult<(TimeSpan?, string?)>((TimeSpan.FromSeconds(sec), null));
                return Task.FromResult<(TimeSpan?, string?)>((null, $"存在 {pending.Count} 个未应用日志但队头文件名无法解析时间——副本确定陈旧"));
            }
            return Task.FromResult<(TimeSpan?, string?)>((null, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult<(TimeSpan?, string?)>((null, $"滞后检测异常: {ex.Message}"));
        }
    }

    /// <summary>
    /// 备升主：应用完剩余 .trn 后 RESTORE WITH RECOVERY 使库可写。幂等：库已 ONLINE 时直接成功。
    /// 「建同名作业反向待命」由引擎完成——接管后引擎对本节点调 StartAsync(Primary) 即开始向新备推送日志。
    /// </summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = "本机实例 " + instance;
        var cs = ConnString.Build(instance, PasswordOf(job));
        try
        {
            CancelAndAwaitLoop(rt);

            // 幂等检查：已恢复可写则直接成功
            var state = await Sql.ScalarAsync(target, cs,
                $"SELECT state_desc FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(db)}",
                CancellationToken.None).ConfigureAwait(false);
            if (state.Equals("ONLINE", StringComparison.OrdinalIgnoreCase))
            {
                lock (_gate)
                {
                    rt.Status.State = "CaughtUp";
                    rt.Status.Lag = "已提升为主（库可写）";
                }
                return null;
            }

            await ApplyPendingAsync(rt, null, CancellationToken.None).ConfigureAwait(false);
            await Sql.ExecAsync(target, cs,
                $"RESTORE DATABASE {SqlText.QuoteIdentifier(db)} WITH RECOVERY",
                CancellationToken.None).ConfigureAwait(false);

            lock (_gate)
            {
                rt.Status.State = "CaughtUp";
                rt.Status.Lag = "已提升为主（库可写）";
                rt.Status.LastSyncUtc = DateTime.UtcNow;
                // 新主已可写，但对新备尚未种子：置 false，由引擎再次 InitialSync 推向新备
                rt.Status.InitialSyncDone = false;
                Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false);
            }
            return null;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                rt.Status.State = "Error";
                rt.Status.LastError = SafeMessage(ex);
            }
            return SafeMessage(ex);
        }
    }

    /// <summary>
    /// 原主降级。受控倒换（对端可达）时先取尾日志：停推送循环 → BACKUP LOG WITH NORECOVERY,NO_TRUNCATE
    /// （旧主最后一段事务）→ 推到对端 BackupDir → 再完成降级；对端随后 Promote 时应用全部已推送 .trn
    /// （含尾日志）后 WITH RECOVERY，把切换点事务补齐。顺序铁律：尾日志必须先于对端 Promote 落到对端目录。
    /// 降级后的重对接仍走简化取舍：不把老主历史日志链接到新主链（两边链已分叉，对接需人工比对 LSN），
    /// 引擎在新主上重新 InitialSync，种子经 WITH REPLACE 覆盖本地旧库文件。代价是一次全量种子带宽/时长。
    /// 故障接管场景（对端已死）：无尾日志可取可推，保持旧行为（等新主重新种子，丢失窗口=上一次成功推送）。
    /// </summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var rt = GetOrCreate(job);
        // 先停日志推送循环再取尾日志：循环若仍在跑会与本方法的 BACKUP LOG 竞争同一段日志链
        CancelAndAwaitLoop(rt);
        var dir = BackupDirOf(job);
        try { File.Delete(Path.Combine(dir, AppliedMarkerFileName)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        // 尾日志：对端可达（受控倒换）才做；失败不阻断降级（引擎整体切换可用性优先），但记入状态与告警链
        string? tailErr = null;
        try { await BackupAndPushTailLogAsync(job, rt, dir).ConfigureAwait(false); }
        catch (Exception ex) { tailErr = SafeMessage(ex); }

        // 本地应用游标直接推到旧链末尾：本地库本就包含旧链全部内容（这些日志备份产自本库），
        // 逐个试应用只会收获一串 4326 跳过；新主重种子时 PurgeOldChainFiles 会连游标标记一起清掉重置。
        // 不推游标的话，降级→重种子之间的窗口内备循环会对保留期内全部旧文件各打一次 RESTORE。
        var newestLocal = NewestLogBackup(dir);
        lock (_gate)
        {
            rt.Role = NodeRole.Standby;
            rt.LastAppliedFile = newestLocal ?? "";
            rt.Status.State = "Idle";
            rt.Status.InitialSyncDone = false;
            rt.Status.Lag = $"已降级，等待新主 {newPrimaryAddress} 重新种子";
            rt.Status.LagSeconds = null;
            rt.Status.QueueDepth = null;
            rt.Status.LastError = tailErr is null
                ? null
                : $"尾日志备份/推送失败，对端将丢失最后一次成功推送之后的事务：{tailErr}";
        }
        if (tailErr is not null)
            EventSink.Error($"任务 [{job.Name}] 降级尾日志处理失败，切换点事务可能丢失（RPO 回退到上一次成功推送）：{tailErr}");
        if (newestLocal is not null)
            WriteAppliedMarker(dir, newestLocal); // 游标落盘：降级后服务重启也不回放旧链
        return null;
    }

    /// <summary>
    /// 旧主尾日志：BACKUP LOG WITH NORECOVERY, NO_TRUNCATE 后推送到对端 BackupDir。
    /// - NORECOVERY：取尾后本库停在 RESTORING 态——杜绝降级后旧主仍可写导致的双写脑裂；
    ///   新主重种子时 RESTORE ... WITH REPLACE 直接覆盖，无需人工解锁。
    /// - NO_TRUNCATE：库可疑/不可正常访问时也强制取尾（受损场景最后手段，能抢回多少是多少）。
    /// - 对端 TCP 不可达=故障接管场景，直接返回（无尾日志可推，见 DemoteAsync 注释取舍）。
    /// 幂等性：重复调用时库已 RESTORING，BACKUP LOG 报错由调用方记为告警，不影响降级流程完成。
    /// </summary>
    private async Task BackupAndPushTailLogAsync(SyncJobDefinition job, JobRuntime rt, string dir)
    {
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = "本机实例 " + instance;
        var cs = ConnString.Build(instance, PasswordOf(job));
        var peerHost = ResolvePeerHost(job);
        if (string.IsNullOrWhiteSpace(peerHost))
            throw new SqlServerError(target, "无法确定对端地址（PeerHost/PeerAddress 均空），尾日志无处可推");

        var peerDs = ConnString.PeerDataSource(peerHost!, instance);
        if (!await ProbeTcpAsync(HostOf(peerDs), PortOf(peerDs) ?? 1433, TimeSpan.FromSeconds(3)).ConfigureAwait(false))
            return; // 对端不可达：故障接管场景，无尾日志可取

        var fileName = LogBackupFile.Name(DateTime.UtcNow); // 时间戳命名保证排在旧链文件之后，对端按序应用到最后
        var path = Path.Combine(dir, fileName);
        Directory.CreateDirectory(dir);
        await Sql.ExecAsync(target, cs,
            $"BACKUP LOG {SqlText.QuoteIdentifier(db)} TO DISK={SqlText.QuotePath(path)} WITH NORECOVERY, NO_TRUNCATE",
            CancellationToken.None).ConfigureAwait(false);

        var transfer = SyncRuntime.Transfer
            ?? throw new SqlServerError(target, "跨节点传输通道未就绪，尾日志已备份在本地但未能推送");
        await transfer.MkdirOnPeerAsync(dir, CancellationToken.None).ConfigureAwait(false);
        await transfer.PushToPeerAsync(path, Path.Combine(dir, fileName), CancellationToken.None).ConfigureAwait(false);
        lock (_gate) rt.LastPushedFile = fileName; // 推送游标推进到旧链末尾
    }

    /// <summary>当前状态快照（深拷贝，调用方修改不影响内部）。未知 jobId 返回 Idle 空状态。</summary>
    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out var rt))
                return new SyncJobStatus { JobId = jobId, State = "Idle" };
            return new SyncJobStatus
            {
                JobId = rt.Status.JobId,
                State = rt.Status.State,
                Lag = rt.Status.Lag,
                LastError = rt.Status.LastError,
                LastSyncUtc = rt.Status.LastSyncUtc,
                InitialSyncDone = rt.Status.InitialSyncDone,
                LagSeconds = rt.Status.LagSeconds,
                QueueDepth = rt.Status.QueueDepth
            };
        }
    }

    /// <summary>接管前置校验：SQL Server 的 InitialSyncDone 是主侧推送视角（promote 后还会回置 false），
    /// 不能当备侧就绪判据。备侧真实信号=「应用游标标记文件存在」（每应用一个 .trn 落盘一次，跨重启）——
    /// 标记存在=种子与日志链已在本机建立；重种子时主侧 PurgeOldChainOnPeerAsync 会清掉它，翻转后未重种子即未就绪。</summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        lock (_gate)
        {
            if (rt.Role == NodeRole.Primary) return null; // 主库自身即数据源
        }
        var dir = BackupDirOf(job);
        return ReadinessReason(ReadAppliedMarker(dir).Length > 0);
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；纯判定逻辑不触库
    internal static string? ReadinessReason(bool chainEstablished) =>
        chainEstablished ? null
        : "SQL Server 日志链尚未在本机应用（初始种子未完成或重种子进行中）——升主将无库可写或以陈旧库对外服务";

    // ---------- 校验 ----------

    private async Task<string?> ValidateAsync(SyncJobDefinition job, bool onPrimary)
    {
        var db = Cfg(job, SettingsKeys.Database);
        if (!SqlText.IsValidIdentifier(db))
            return "Settings[Database] 缺失或非法（仅允许字母/数字/下划线/中文/点）";
        var dir = Cfg(job, SettingsKeys.BackupDir);
        if (!SqlText.IsAcceptablePath(dir))
            return "Settings[BackupDir] 缺失或非法（需 D:\\… 或 \\\\server\\share\\… 绝对路径）";
        var windowText = Cfg(job, SettingsKeys.InitialSyncWindow);
        if (windowText.Length > 0 && !InitialSyncWindow.TryParse(windowText, out _))
            return "Settings[InitialSyncWindow] 格式非法（应为 HH:mm-HH:mm，如 22:00-06:00；留空=不限时间）";
        var peerHost = ResolvePeerHost(job);
        if (string.IsNullOrWhiteSpace(peerHost))
            return "无法确定对端地址（Settings[PeerHost] 或集群 PeerAddress 均为空）";

        try { Directory.CreateDirectory(dir); }
        catch (Exception ex) { return $"BackupDir 创建失败：{ex.Message}"; }

        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = "本机实例 " + instance;
        var cs = ConnString.Build(instance, PasswordOf(job));
        string version;
        try
        {
            version = await Sql.ScalarAsync(target, cs,
                "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128))",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqlServerError err)
        {
            return $"{target} 连接失败：{err.Message}（检查实例名/服务是否启动/防火墙 1433；认证默认走 Windows 集成，SQL 认证请配 SaPassword）";
        }

        // 版本探测：@@VERSION/ProductVersion → 能力集（2012~2022 之外不支持）
        if (!VersionCapabilities.TryParse(version, out var caps) || !caps.IsSupported)
            return $"{target} 版本不受支持：ProductVersion=\"{version}\"，本模块支持 SQL Server 2012/2014/2016/2017/2019/2022";

        if (onPrimary)
        {
            string model;
            try
            {
                model = await Sql.ScalarAsync(target, cs,
                    $"SELECT recovery_model_desc FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(db)}",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlServerError err) { return $"{target} 查询恢复模式失败：{err.Message}"; }

            if (model.Length == 0)
                return $"数据库 {db} 在本机实例不存在（主节点必须先有源库）";
            if (!model.Equals("FULL", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTrue(job, SettingsKeys.AutoFixRecoveryModel))
                    return $"请先将数据库恢复模式改为完整：ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET RECOVERY FULL"
                         + "（或在 Settings[AutoFixRecoveryModel]=\"true\" 时由本模块自动切换并做基准备份）";

                try
                {
                    await Sql.ExecAsync(target, cs,
                        $"ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET RECOVERY FULL",
                        CancellationToken.None).ConfigureAwait(false);
                    // 切到 FULL 后必须立刻做一次全量备份激活日志链，否则 BACKUP LOG 会因缺基准失败（错误 4214）
                    await BackupDatabaseAsync(target, cs, db, new[] { Path.Combine(dir, SeedFileName) },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return $"自动修复恢复模式失败：{ex.Message}";
                }
            }

            // 审计缺陷 C17 披露：未启用包含式数据库用户时，库内用户映射服务器级登录名，接管后依赖
            // 登录名同步（Settings[SyncLogins]，默认开启）或运维自备。探测失败不影响校验结论（纯披露性检查）
            try
            {
                var containment = await Sql.ScalarAsync(target, cs,
                    $"SELECT CAST(containment AS nvarchar(10)) FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(db)}",
                    CancellationToken.None).ConfigureAwait(false);
                if (containment.Trim() == "0")
                    EmitContainmentAdviceOnce(job.Id, db);
            }
            catch (SqlServerError) { /* containment 探测失败：跳过披露，不阻断校验 */ }
        }

        // 对端连通性：TCP 探测（默认 1433；命名实例用固定端口的请在防火墙放行并在 Instance/PeerHost 中带上 ,端口）
        var peerDs = ConnString.PeerDataSource(peerHost!, instance);
        var probeHost = HostOf(peerDs);
        var probePort = PortOf(peerDs) ?? 1433;
        if (!await ProbeTcpAsync(probeHost, probePort, TimeSpan.FromSeconds(3)).ConfigureAwait(false))
            return $"对端 {probeHost}:{probePort} TCP 探测失败（SQL 未启动/防火墙未放行；命名实例动态端口需固定端口或放行 UDP 1434）";

        return null;
    }

    // ---------- 主侧循环 ----------

    private async Task PrimaryLoopAsync(JobRuntime rt, CancellationToken ct)
    {
        var job = rt.Def;
        var intervalSec = CfgInt(job, SettingsKeys.LogBackupIntervalSec, DefaultLogBackupIntervalSec, 1, 3600);
        var retention = TimeSpan.FromHours(CfgInt(job, SettingsKeys.RetentionHours, DefaultRetentionHours, 1, 24 * 30));
        var lagWarnSec = CfgInt(job, SettingsKeys.LagWarnSec, DefaultLagWarnSec, 1, 24 * 3600);
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = "本机实例 " + instance;
        var cs = ConnString.Build(instance, PasswordOf(job));
        var dir = BackupDirOf(job);
        var dbq = SqlText.QuoteIdentifier(db);

        // 推送游标初始化：优先取对端「已应用」位点（对端恢复后此前的文件都已应用，无需重推）；
        // 读不到（对端未就绪/尚无标记/通道未起）从空开始——按序重推靠对端幂等跳过兜底，多付带宽不损正确性
        var initTransfer = SyncRuntime.Transfer;
        if (initTransfer is not null)
        {
            var peerCursor = await ReadPeerAppliedMarkerAsync(initTransfer, dir, ct).ConfigureAwait(false);
            lock (_gate) rt.LastPushedFile = peerCursor;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var transfer = SyncRuntime.Transfer
                    ?? throw new SqlServerError(target, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空）");
                var seedInFlight = false;
                lock (_gate)
                {
                    if (!rt.Status.InitialSyncDone)
                    {
                        if (rt.SeedRunning)
                            seedInFlight = true; // 种子仍在跑（暂停恢复场景 StartAsync 先于种子完成）：本轮让路等它
                        else
                            throw new SqlServerError(target, "尚未完成初始种子同步（InitialSyncDone=false），等待引擎执行 InitialSyncAsync");
                    }
                }
                if (seedInFlight)
                {
                    // 种子完成（置 InitialSyncDone）后下轮自然进入正常推送；失败则下轮转上方告警等 reconcile 重种子。
                    // 显式延时再 continue：continue 会跳过循环底部的 interval 延时，不等待会热自旋
                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                Directory.CreateDirectory(dir);
                var fileName = LogBackupFile.Name(DateTime.UtcNow);
                var path = Path.Combine(dir, fileName);
                await Sql.ExecAsync(target, cs,
                    $"BACKUP LOG {dbq} TO DISK={SqlText.QuotePath(path)} WITH CHECKSUM", ct).ConfigureAwait(false);
                await transfer.MkdirOnPeerAsync(dir, ct).ConfigureAwait(false);

                // 漏推补推：不推「当轮生成」的单个文件，而是推「序号 > 推送游标」的全部文件（升序）。
                // 对端短暂离线期间的积压文件在其复活后由此补齐，消除断洞（4305）及其引发的全量重灌；
                // 对端按自身应用游标忽略已应用文件，故游标回退/重启导致的重复推送幂等（取舍：多付重传带宽，换秒级抖动自愈）
                // 推送统一过限速桶（任务书§5.1 带宽上限，C15）：限速导致滞后增大时 LagSeconds 如实反映并按阈值告警
                string cursor;
                lock (_gate) cursor = rt.LastPushedFile;
                foreach (var f in LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), cursor))
                {
                    await PushFileThrottledAsync(rt, transfer, Path.Combine(dir, f), Path.Combine(dir, f), ct).ConfigureAwait(false);
                    lock (_gate) rt.LastPushedFile = f; // 每推成一个推进一格：中途失败下轮从断点续推
                }

                lock (_gate)
                {
                    rt.Status.State = "CaughtUp";
                    rt.Status.Lag = $"已推送 {fileName}（间隔 {intervalSec}s）";
                    rt.Status.LastSyncUtc = DateTime.UtcNow;
                    rt.Status.LagSeconds = AgeOf(rt.LastPushedFile); // 刚推完最新文件，≈0；持续增大=推送实际没成功
                    rt.Status.QueueDepth = 0; // 游标以上已全部推送
                    rt.Status.LastError = null;
                }
                EmitLagWarnIfNeeded(job, rt, lagWarnSec);

                // 登录名周期再同步（C17）：master 登录名不随日志传送走，新增/改密后推到对端；
                // 指纹（数量+MAX(modify_date)）无变化则跳过；失败只告警不阻断日志链，下个周期重试
                if (SyncLoginsEnabled(job) && DateTime.UtcNow - SnapshotLastLoginSyncUtc(rt) >= LoginResyncInterval)
                    await TrySyncLoginsIfChangedAsync(job, rt, target, cs, ct).ConfigureAwait(false);

                // 主侧只清「已确认推送」（游标以下）的文件：对端离线期间积压的未推送文件即使超保留期也不清——
                // 清掉它们等于亲手制造下一个断洞
                string cleanupCursor;
                lock (_gate) cleanupCursor = rt.LastPushedFile;
                CleanupOldFiles(dir, retention, name => string.CompareOrdinal(name, cleanupCursor) <= 0);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_gate)
                {
                    rt.Status.State = "Error";
                    rt.Status.LastError = SafeMessage(ex);
                    // 4214=日志链断（缺全量基准）；4305=日志对不上（对端断洞）→ 只有这两种确需重种子的损伤才降标记并持久化；
                    // 瞬时异常（网络抖动/对端重启）保持原标记，避免抖动被放大成全量重灌（本循环每 interval 秒自动重试）
                    if (ex is SqlServerError { SqlErrorNumber: 4214 or 4305 })
                    {
                        rt.Status.InitialSyncDone = false;
                        Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false);
                    }
                    // 推送失败期间对端真实滞后 = 距上次成功推送的时长；积压深度 = 游标以上未推送文件数
                    rt.Status.LagSeconds = AgeOf(rt.LastPushedFile);
                    rt.Status.QueueDepth = CountUnpushed(dir, rt.LastPushedFile);
                }
                EmitLagWarnIfNeeded(job, rt, lagWarnSec);
                EmitErrorPeriodically(job, rt);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ---------- 备侧循环 ----------

    private async Task StandbyLoopAsync(JobRuntime rt, CancellationToken ct)
    {
        var job = rt.Def;
        var retention = TimeSpan.FromHours(CfgInt(job, SettingsKeys.RetentionHours, DefaultRetentionHours, 1, 24 * 30));
        var lagWarnSec = CfgInt(job, SettingsKeys.LagWarnSec, DefaultLagWarnSec, 1, 24 * 3600);
        var dir = BackupDirOf(job);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var caughtUp = await ApplyPendingAsync(rt, null, ct).ConfigureAwait(false);

                // LagSeconds 口径（备侧端到端滞后）：有积压时取「积压队头文件的生成年龄」（滞后的诚实下界）；
                // 追平后取「最后应用文件的生成年龄」——主侧每 interval 秒必产出新 .trn（空事务也产文件），
                // 因此追平态下该值正常应≈备份间隔+轮询间隔，持续增大即代表链路断了（主死/网断/推送停）
                var pending = new List<string>();
                try
                {
                    if (Directory.Exists(dir))
                        pending = LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), SnapshotLastApplied(rt));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                var lastApplied = SnapshotLastApplied(rt);
                var lagSec = pending.Count > 0 ? AgeOf(pending[0]) : AgeOf(lastApplied);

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
                EmitLagWarnIfNeeded(job, rt, lagWarnSec);
                CleanupOldFiles(dir, retention, name =>
                    string.CompareOrdinal(name, SnapshotLastApplied(rt)) <= 0); // 备侧：只清已应用过的
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_gate)
                {
                    rt.Status.State = "Error";
                    rt.Status.LastError = SafeMessage(ex);
                    // 4305=日志对不上（断洞）；4214=缺日志基准 → 只有确需重种子的损伤才降标记并持久化；
                    // 瞬时异常（网络抖动/主侧重启）保持原标记，避免抖动被放大成全量重灌
                    if (ex is SqlServerError { SqlErrorNumber: 4305 or 4214 })
                    {
                        rt.Status.InitialSyncDone = false;
                        Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false);
                    }
                }
                EmitErrorPeriodically(job, rt);
            }

            try { await Task.Delay(StandbyPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 备侧按序应用未处理的 .trn（RESTORE LOG WITH NORECOVERY）。
    /// budget=null 表示不限时；返回 true 表示目录内已无待应用文件。
    /// 4326/4325（本段日志已应用过，重启/重复推送后常见）→ 跳过并推进游标（幂等）；
    /// 4305（对不上号/断洞）→ 原样抛出，由上层标记重新种子。
    /// </summary>
    private async Task<bool> ApplyPendingAsync(JobRuntime rt, TimeSpan? budget, CancellationToken ct)
    {
        var job = rt.Def;
        var db = Cfg(job, SettingsKeys.Database);
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = "本机实例 " + instance;
        var cs = ConnString.Build(instance, PasswordOf(job));
        var dir = BackupDirOf(job);
        var dbq = SqlText.QuoteIdentifier(db);
        var stopwatch = budget is null ? null : Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (stopwatch is not null && stopwatch.Elapsed >= budget)
                return false; // 预算耗尽，仍有剩余

            var pending = Directory.Exists(dir)
                ? LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), rt.LastAppliedFile)
                : [];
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
                    $"RESTORE LOG {dbq} FROM DISK={SqlText.QuotePath(Path.Combine(dir, next))} WITH NORECOVERY",
                    ct).ConfigureAwait(false);
            }
            catch (SqlServerError err) when (err.SqlErrorNumber is 4326 or 4325)
            {
                // 已应用过：跳过（幂等），游标照常推进
            }

            lock (_gate) rt.LastAppliedFile = next;
            WriteAppliedMarker(dir, next);
            lock (_gate) rt.Status.LastSyncUtc = DateTime.UtcNow;
        }
    }

    // ---------- 种子备份/恢复 ----------

    /// <summary>
    /// 全量备份到一组分片文件（STRIPE，WITH INIT 覆盖；引擎自动均衡各片大小）。
    /// 单分片=兼容单文件路径（AutoFix 基准备份等）；多分片=分批推送/断点续传的载体（C15）。
    /// COMPRESSION 双发：先带 COMPRESSION（2012 SP1+/2014+ 标准版可用），失败则去掉重试（2008R2 及 2012 RTM 标准版路径）。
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
    /// 对端种子恢复：RESTORE FILELISTONLY 逻辑文件名（首个分片）+ 对端 SERVERPROPERTY('InstanceDefaultDataPath'/'LogPath')
    /// 重定位（备机盘符/目录布局通常与主不同），FROM DISK=(全部分片) WITH NORECOVERY 留在恢复态等日志流；
    /// REPLACE 覆盖旧库文件（回切重种子场景）；CHECKSUM 校验备份完整性——备份恒带 CHECKSUM 生成，
    /// 混入异代/损坏分片时在此失败重种子，而非静默还原坏数据（断点续传防混装的最后一道闸）。
    /// </summary>
    private static async Task RestoreSeedOnPeerAsync(
        string target, string connectionString, string db, IReadOnlyList<string> seedOnPeerPaths, CancellationToken ct)
    {
        var dbq = SqlText.QuoteIdentifier(db);

        var files = await Sql.QueryAsync(target, connectionString,
            $"RESTORE FILELISTONLY FROM DISK={SqlText.QuotePath(seedOnPeerPaths[0])}", ct).ConfigureAwait(false);
        if (files.Count == 0)
            throw new SqlServerError(target, $"种子备份 FILELISTONLY 未返回文件（{seedOnPeerPaths[0]} 可能未推送成功或损坏）");

        var paths = await Sql.QueryAsync(target, connectionString,
            "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)) AS DataPath, "
            + "CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000)) AS LogPath",
            ct).ConfigureAwait(false);
        var dataDir = NormalizeDirPath(paths.Count > 0 && paths[0].TryGetValue("DataPath", out var dataPath) ? dataPath! : "");
        var logDir = NormalizeDirPath(paths.Count > 0 && paths[0].TryGetValue("LogPath", out var logPath) ? logPath! : "");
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
        }
        if (moves.Count == 0)
            throw new SqlServerError(target, "种子备份中未找到数据/日志文件（FILELISTONLY Type D/L）");

        var disks = string.Join(", ", seedOnPeerPaths.Select(p => "DISK=" + SqlText.QuotePath(p)));
        var sql = $"RESTORE DATABASE {dbq} FROM {disks} WITH NORECOVERY, REPLACE, CHECKSUM, "
            + string.Join(", ", moves);
        await Sql.ExecAsync(target, connectionString, sql, ct).ConfigureAwait(false);
    }

    // ---------- 辅助 ----------

    /// <summary>锁内读备侧应用游标（循环里多处使用，避免无锁读字符串撕裂的隐患）。</summary>
    private string SnapshotLastApplied(JobRuntime rt)
    {
        lock (_gate) return rt.LastAppliedFile;
    }

    /// <summary>
    /// 种子推送的暂停门（C15 可暂停/恢复）：置 Paused（pause→StopAsync）后在分片边界等待，
    /// resume（StartAsync）复位放行；服务停止/任务取消经 ct 中断等待。等待期间状态文本如实展示。
    /// </summary>
    private async Task WaitWhilePausedAsync(JobRuntime rt, CancellationToken ct)
    {
        var announced = false;
        while (true)
        {
            lock (_gate)
            {
                if (!rt.Paused)
                    return;
                if (!announced)
                {
                    rt.Status.Lag = "种子同步已暂停（手动暂停/维护模式），等待恢复后从当前分片继续…";
                    announced = true;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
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

    private static string? ReadTextSafe(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static long SizeOfFile(string path) => new FileInfo(path).Length;

    private DateTime SnapshotLastLoginSyncUtc(JobRuntime rt)
    {
        lock (_gate) return rt.LastLoginSyncUtc;
    }

    /// <summary>登录名同步默认开启（C17 场景默认要保住应用登录能力）；显式 "false"/"0" 关闭。</summary>
    private static bool SyncLoginsEnabled(SyncJobDefinition job) =>
        !(job.Settings.TryGetValue(SettingsKeys.SyncLogins, out var v)
          && (v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) || v.Trim() == "0"));

    /// <summary>
    /// 包含式数据库用户建议（C17 披露，限频 1 小时）：ValidateSettings 会被引擎每分钟重入，
    /// 无限频会在事件日志里刷屏。内容即「范围与限制」的用户可见披露。
    /// </summary>
    private static void EmitContainmentAdviceOnce(string jobId, string db)
    {
        lock (ContainmentAdviceAtUtc)
        {
            if (ContainmentAdviceAtUtc.TryGetValue(jobId, out var last)
                && DateTime.UtcNow - last < ContainmentAdviceInterval)
                return;
            ContainmentAdviceAtUtc[jobId] = DateTime.UtcNow;
        }
        EventSink.Warn(
            $"数据库 {db} 未启用包含式数据库用户（CONTAINMENT=NONE）：库内用户映射服务器级登录名，接管后依赖登录名同步。"
            + "本模块已默认开启登录名同步（Settings[SyncLogins]：SQL 认证登录名按 SID+密码哈希重建到对端 master，Windows 登录/组按名重建），"
            + "如需彻底解耦可 ALTER DATABASE … SET CONTAINMENT = PARTIAL 并改用包含式用户。"
            + "注意：msdb 的 Agent 作业、链接服务器、服务器级配置不随同步，接管前请在对端预建或自行评估。");
    }

    /// <summary>
    /// 把主侧登录名脚本化重建到对端 master（C17 核心机制，详见 LoginSync 类注释）：
    /// 读主侧 sys.server_principals/sys.sql_logins → 对端查同名 SID → 缺失则 CREATE（带 SID+HASHED），
    /// 同名同 SID 跳过（幂等），同名异 SID 记冲突跳过并告警。密码哈希只进对端 SQL 连接，不落盘不进日志。
    /// </summary>
    private static async Task<LoginSync.Result> ApplyLoginsToPeerAsync(
        SyncJobDefinition job, string instance, string peerHost, string? password, CancellationToken ct)
    {
        var localTarget = "本机实例 " + instance;
        var localCs = ConnString.Build(instance, password);
        var peerDs = ConnString.PeerDataSource(peerHost, instance);
        var peerTarget = "对端实例 " + peerDs;
        var peerCs = ConnString.Build(peerDs, password);

        var rows = await Sql.QueryAsync(localTarget, localCs, LoginSync.SelectLoginsSql, ct).ConfigureAwait(false);
        var logins = new List<LoginSync.LoginInfo>();
        var unscriptable = 0;
        foreach (var row in rows)
        {
            var info = LoginSync.FromRow(row);
            if (info is null) unscriptable++;
            else logins.Add(info);
        }

        var existingSids = logins.Count > 0
            ? LoginSync.ParseSidMap(await Sql.QueryAsync(peerTarget, peerCs,
                LoginSync.BuildSelectExistingSidsSql(logins.Select(l => l.Name).ToList()), ct).ConfigureAwait(false))
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var created = 0;
        var skipped = 0;
        var conflicts = 0;
        var failed = unscriptable;
        string? firstError = unscriptable > 0 ? "存在不可脚本化的登录名（SID/密码哈希缺失）" : null;
        foreach (var login in logins)
        {
            if (existingSids.TryGetValue(login.Name, out var peerSid))
            {
                if (string.Equals(peerSid, login.SidHex, StringComparison.OrdinalIgnoreCase))
                    skipped++; // 对端已有一致登录名（含 sa）：绝不动对端已有密码
                else
                    conflicts++; // 同名异 SID：不自动 DROP/ALTER（破坏性操作留人工），告警披露
                continue;
            }
            try
            {
                await Sql.ExecAsync(peerTarget, peerCs, LoginSync.BuildCreateLoginSql(login), ct).ConfigureAwait(false);
                created++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                firstError ??= $"{login.Name}: {ex.Message}";
            }
        }

        var result = new LoginSync.Result(created, skipped, conflicts, failed, firstError);
        if (result.HasProblems)
            EventSink.Warn($"任务 [{job.Name}] 登录名同步存在冲突/失败（接管后相关登录名可能缺失，需人工处理）: {result.Summary}");
        return result;
    }

    /// <summary>
    /// 主循环登录名再同步（C17）：指纹（数量+MAX(modify_date)）与上次成功值一致则跳过；
    /// 失败只告警不阻断日志链。LastLoginSyncUtc 在尝试时即记录（无论成败），防失败热重试。
    /// </summary>
    private async Task TrySyncLoginsIfChangedAsync(
        SyncJobDefinition job, JobRuntime rt, string target, string cs, CancellationToken ct)
    {
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var peerHost = ResolvePeerHost(job);
        lock (_gate) rt.LastLoginSyncUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(peerHost))
        {
            EventSink.Warn($"任务 [{job.Name}] 登录名再同步跳过：无法确定对端地址（PeerHost/PeerAddress 均空）");
            return;
        }
        try
        {
            var fingerprint = await Sql.ScalarAsync(target, cs, LoginSync.SelectFingerprintSql, ct).ConfigureAwait(false);
            string last;
            lock (_gate) last = rt.LastLoginFingerprint;
            if (fingerprint.Length > 0 && fingerprint == last)
                return; // 登录名集合无变化
            var result = await ApplyLoginsToPeerAsync(job, instance, peerHost!, PasswordOf(job), ct).ConfigureAwait(false);
            // 有失败/冲突时不推进指纹（结果告警已由 ApplyLoginsToPeerAsync 发出）：主侧登录名集合
            // 不变时下轮周期仍会重放——CREATE LOGIN 幂等，瞬时失败自愈；SID 冲突则持续提醒人工处理
            if (!result.HasProblems)
            {
                lock (_gate) rt.LastLoginFingerprint = fingerprint;
                EventSink.Warn($"任务 [{job.Name}] {result.Summary}"); // 周期再同步的成功结果也留痕（无 INFO 级别，用 WARN）
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EventSink.Warn($"任务 [{job.Name}] 登录名再同步失败（登录名可能滞后于主库，接管前请检查）: {SafeMessage(ex)}");
        }
    }

    /// <summary>文件名时间戳距今的秒数（解析失败返回 null）。主侧=距上次成功推送；备侧=距最后应用/积压队头的备份生成时刻。</summary>
    private static int? AgeOf(string fileName) =>
        LogBackupFile.TryGetTimestamp(fileName, out var ts)
            ? (int)(DateTime.UtcNow - ts).TotalSeconds
            : null;

    /// <summary>序号大于推送游标的未推送日志文件数（目录暂不可访问返回 0：状态展示用非关键路径，下一轮自愈）。</summary>
    private static int CountUnpushed(string dir, string cursor)
    {
        try
        {
            return Directory.Exists(dir)
                ? LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), cursor).Count
                : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    /// <summary>目录中最新的 .trn 文件名（升序末位；目录为空/不可访问返回 null）。降级时用它把应用游标推到旧链末尾。</summary>
    private static string? NewestLogBackup(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), "").LastOrDefault()
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>读对端应用游标标记文件（不存在/对端未就绪/通道异常一律返回空串）。主侧用它初始化推送游标，收敛重启后的重推窗口。</summary>
    private static async Task<string> ReadPeerAppliedMarkerAsync(ISyncTransfer transfer, string dir, CancellationToken ct)
    {
        try
        {
            // net4x 的 Stream 无 IAsyncDisposable，同步 Dispose 语义等价
            using var stream = await transfer.OpenReadFromPeerAsync(
                Path.Combine(dir, AppliedMarkerFileName), ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var v = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
            return LogBackupFile.IsLogBackup(v) ? v : "";
        }
        catch
        {
            return ""; // 对端未就绪/标记尚不存在：从空游标开始，靠按序重推+对端幂等跳过兜底
        }
    }

    /// <summary>
    /// 删除本地 BackupDir 中旧日志链的全部 .trn 与应用游标标记（重种子后新链从零开始，防 4305 死循环）；
    /// 同时回收不属于当前清单的陈旧种子分片（StripeCount 改变/换代残留，防误当续传素材）。
    /// </summary>
    // IReadOnlySet 为 net5+ 类型（net4x 轨缺失），改收 HashSet（调用方实参本就是 HashSet）
    private static void PurgeOldChainFiles(string dir, HashSet<string> keepSeedNames)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(path);
                if (LogBackupFile.IsLogBackup(name)
                    || (SeedBackup.IsSeedStripe(name) && !keepSeedNames.Contains(name)))
                    File.Delete(path);
            }
            File.Delete(Path.Combine(dir, AppliedMarkerFileName));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>删除对端 BackupDir 中旧日志链残留（.trn 与应用游标标记）及清单外陈旧分片。两端同路径镜像，只清本地会留死角。</summary>
    private static async Task PurgeOldChainOnPeerAsync(ISyncTransfer transfer, string dir, CancellationToken ct,
        HashSet<string> keepSeedNames)
    {
        foreach (var f in await transfer.ListOnPeerAsync(dir, ct).ConfigureAwait(false))
        {
            if (f.IsDirectory) continue;
            var name = Path.GetFileName(f.FullPath);
            if (LogBackupFile.IsLogBackup(name)
                || name.Equals(AppliedMarkerFileName, StringComparison.OrdinalIgnoreCase)
                || (SeedBackup.IsSeedStripe(name) && !keepSeedNames.Contains(name)))
            {
                await transfer.DeleteOnPeerAsync(f.FullPath, ct).ConfigureAwait(false);
            }
        }
    }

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

    private JobRuntime GetOrCreate(SyncJobDefinition job)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(job.Id, out var rt))
            {
                rt = new JobRuntime { Def = job, Throttle = new TransferThrottle(CfgInt(job, SettingsKeys.MaxMBPerSec, 0, 0, 1_000_000)) };
                rt.Status.JobId = job.Id;
                // 服务重启恢复持久化标记（否则每次重启重做 BACKUP DATABASE 全量种子）
                rt.Status.InitialSyncDone = Ha.Core.Support.NodeStateStore.GetInitialSyncDone(job.Id);
                _jobs[job.Id] = rt;
            }
            else
            {
                rt.Def = job; // 引擎可能传入更新过 Settings 的同一任务定义
                rt.Throttle.Configure(CfgInt(job, SettingsKeys.MaxMBPerSec, 0, 0, 1_000_000)); // 限速值热更新
            }
            return rt;
        }
    }

    private void CancelAndAwaitLoop(JobRuntime rt)
    {
        Task? loop;
        lock (_gate)
        {
            rt.Cts?.Cancel();
            loop = rt.Loop;
            rt.Loop = null;
            rt.Cts = null;
        }
        if (loop is not null)
        {
            try { loop.Wait(StopTimeout); }
            catch (AggregateException) { } // 循环内的业务异常已记入状态，这里只等它退出
        }
    }

    private static string Cfg(SyncJobDefinition job, string key, string fallback = "") =>
        job.Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    private static int CfgInt(SyncJobDefinition job, string key, int fallback, int min, int max)
    {
        if (job.Settings.TryGetValue(key, out var v) && int.TryParse(v.Trim(), out var n))
            return n < min ? min : n > max ? max : n; // Math.Clamp 为 netcore2+ API，net4x 轨手写夹取
        return fallback;
    }

    private static bool IsTrue(SyncJobDefinition job, string key) =>
        job.Settings.TryGetValue(key, out var v) && v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>认证方式：IntegratedSecurity=true 或未配 SaPassword → 集成认证（默认）；配了 SaPassword → sa 认证。</summary>
    private static string? PasswordOf(SyncJobDefinition job)
    {
        if (IsTrue(job, SettingsKeys.IntegratedSecurity))
            return null;
        return job.Settings.TryGetValue(SettingsKeys.SaPassword, out var p) && p.Length > 0 ? p : null;
    }

    private static string? ResolvePeerHost(SyncJobDefinition job)
    {
        var configured = Cfg(job, SettingsKeys.PeerHost);
        return configured.Length > 0 ? configured : SyncRuntime.PeerAddress;
    }

    private static string BackupDirOf(SyncJobDefinition job) => Cfg(job, SettingsKeys.BackupDir);

    /// <summary>异常消息裁剪（状态/日志体积保护）。消息来自 SqlException 等，不含密码。</summary>
    private static string SafeMessage(Exception ex)
    {
        // ReplaceLineEndings 为 net5+ API，net4x 轨按 \r\n→\n→\r 顺序替换（语义等价）
        var msg = ex.Message.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
        return msg.Length <= 600 ? msg : msg[..600] + "…";
    }

    private static string NormalizeDirPath(string? dir)
    {
        dir = (dir ?? "").Trim();
        if (dir.Length == 0) return "";
        return dir.EndsWith('\\') || dir.EndsWith('/') ? dir : dir + @"\";
    }

    private static string AppliedMarkerPath(string dir) => Path.Combine(dir, AppliedMarkerFileName);

    private static string ReadAppliedMarker(string dir)
    {
        try { return File.Exists(AppliedMarkerPath(dir)) ? File.ReadAllText(AppliedMarkerPath(dir)).Trim() : ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private static void WriteAppliedMarker(string dir, string fileName)
    {
        try { File.WriteAllText(AppliedMarkerPath(dir), fileName); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>按保留期清理备份文件。include(file) 为 false 的文件不动（如备侧未应用完的日志）。</summary>
    private static void CleanupOldFiles(string dir, TimeSpan retention, Func<string, bool> include)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var cutoff = DateTime.UtcNow - retention;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(path);
                var isOurs = LogBackupFile.IsLogBackup(name)
                    || name.Equals(SeedFileName, StringComparison.OrdinalIgnoreCase)
                    || SeedBackup.IsSeedStripe(name) // 分片时代的种子文件（含换代残留，由保留期统一回收）
                    || name.Equals(SeedBackup.ManifestFileName, StringComparison.OrdinalIgnoreCase);
                if (!isOurs || !include(name)) continue;
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // GeneratedRegex 为 net7+ 专属（net4x 轨无 GeneratedRegexAttribute），退回运行期 Compiled 正则
    private static readonly Regex PortSuffixRegex = new(@",(\d{1,5})$", RegexOptions.Compiled);

    private static string HostOf(string dataSource)
    {
        var host = dataSource.Split('\\', ',')[0];
        return host.Length > 0 ? host : dataSource;
    }

    private static int? PortOf(string dataSource)
    {
        var m = PortSuffixRegex.Match(dataSource);
        return m.Success && int.TryParse(m.Groups[1].Value, out var port) ? port : null;
    }

    private static async Task<bool> ProbeTcpAsync(string host, int port, TimeSpan timeout)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeout);
            // TcpClient 属 BCL：net10 轨 ConnectAsync(host, port, ct) 带 ct 重载，
            // net4x 轨只有无 ct 的 Task 重载，取消语义改由外层 Wait(cts.Token) 兜底
#if NET10_0_OR_GREATER
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
#else
            tcp.ConnectAsync(host, port).Wait(cts.Token);
#endif
            return true;
        }
        catch
        {
            return false;
        }
    }
}
