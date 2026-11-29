using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL Server 同步 Provider：托管式原生日志传送（Log Shipping）。
/// 方案（2012~2022 全版本通吃，不依赖镜像/AG 的版本/企业版限制）：
/// - 主节点：循环 BACKUP LOG → 把「生产记录在案、游标以上」的 .trn 按序推到对端同路径的任务目录，并推送水位；
/// - 备节点：按文件名（UTC 毫秒时间戳，字典序=时间序=LSN 序）把水位以下的 .trn 依次 RESTORE LOG WITH NORECOVERY；
/// - 接管：应用完积压日志后 RESTORE DATABASE WITH RECOVERY；
/// - 计划内切换：冻结（库置只读）→ 排空（尾部日志备份、推送、等对端应用）→ 解除（见 IPlannedSwitchoverHook 实现）；
/// - 降级/回归：本机库进入还原或只读态（不可写），等新主重新种子（两边日志链已分叉，不对接旧链）。
/// 目录布局与升级兼容见 <see cref="BackupLayout"/>；对端副本探测见 <see cref="PeerState"/>。
/// 文件分 partial：核心（本文件）/ 布局 / 校验 / 种子 / 主备循环 / 角色与切换钩子 / 登录名同步。
/// 所有库名/路径进 SQL 前经 SqlText 白名单校验；密码只进连接串，绝不写入状态/日志。
/// </summary>
public sealed partial class SqlServerSyncProvider : ISyncProvider, IReplicaLagProbe, IPeerReplicaProbe, IPlannedSwitchoverHook
{
    public string Id => "sqlserver";

    public string DisplayName => "SQL Server 数据同步（托管日志传送）";

    /// <summary>支持的引擎大版本（探测用）。</summary>
    public IReadOnlyList<string> SupportedVersions { get; } = new[] { "2012", "2014", "2016", "2017", "2019", "2022" };

    private const int DefaultLogBackupIntervalSec = 5;
    private const int DefaultRetentionHours = 24;
    private const int DefaultLagWarnSec = 300;
    private const int DefaultPromoteBudgetSec = 600;
    private const int DefaultLoginSyncIntervalSec = 60;
    private const int DefaultSpaceWarnPercent = 15;
    private const int DefaultSpaceCriticalPercent = 5;
    /// <summary>种子/日志分块流式推送的块大小（与 Files 模块一致）：限速按块过桶，消除「先长等后突发」。</summary>
    private const long PushChunkBytes = 1024 * 1024;
    /// <summary>空间告警的绝对下限：百分比之外，剩余不足这些字节也告警（小卷上百分比不敏感）。</summary>
    private const long SpaceWarnFloorBytes = 1024L * 1024 * 1024;
    private const long SpaceCriticalFloorBytes = 256L * 1024 * 1024;
    /// <summary>生产记录超过这个条数就压缩重写（只保留游标以上的与最近的一部分）。</summary>
    private const int JournalCompactionThreshold = 5000;

    /// <summary>告警类事件（滞后 Warn / 持续错误 Error）的最小上报间隔：源头限频，防每轮循环刷屏（Windows 事件日志通道无自带节流）。</summary>
    internal static TimeSpan EventEmitInterval = TimeSpan.FromMinutes(5);
    /// <summary>包含式用户建议（C17 披露）的最小重复间隔：ValidateSettings 每分钟可能被 reconcile 重入，限频防刷屏。</summary>
    private static readonly TimeSpan ContainmentAdviceInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
    internal static TimeSpan StandbyPollInterval = TimeSpan.FromSeconds(2);
    /// <summary>备侧每轮都核对「库不可写」太贵（一次系统目录查询），按此间隔核对；循环首轮必核对。</summary>
    internal static TimeSpan StandbyDbStateRefresh = TimeSpan.FromSeconds(30);
    /// <summary>排空时轮询对端应用进度的间隔。</summary>
    private static readonly TimeSpan PeerAckPollInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>接管后库未恢复可写时的重试间隔（Promote 中途失败/被取消的自愈）。</summary>
    internal static TimeSpan PromoteRetryInterval = TimeSpan.FromSeconds(10);
    /// <summary>排空钩子冻结期间主循环的轮询间隔：只查库状态，解除冻结后按此间隔恢复日志备份。</summary>
    internal static readonly TimeSpan FrozenPollInterval = TimeSpan.FromSeconds(1);
    /// <summary>种子失败后的指数退避上限（引擎每 60s 重入，没有退避就是每分钟对生产库做一次全量备份）。</summary>
    internal static TimeSpan SeedBackoffCeiling = TimeSpan.FromMinutes(30);
    /// <summary>
    /// 角色/可写性变更等待在途种子让出数据库操作互斥量的硬上限。取消发出后健康连接的 attention 在秒级生效，
    /// 这里兜的是网络栈卡死、取消永不返回的极端场景：到点把「种子无法中止」当失败抛出（切换以失败告终、留痕），
    /// 而不是让引擎的切换线程在这一个任务上无限期挂起。全量备份/还原语句另有 24 小时级的命令超时最终兜底
    /// （见 Sql.CommandTimeoutOf），两者互补。测试用它缩短等待。
    /// </summary>
    internal static TimeSpan SeedAbortWaitCeiling = TimeSpan.FromMinutes(10);
    /// <summary>对端状态文件的最小重写间隔（内容变化时立即写）。</summary>
    private static readonly TimeSpan PeerStateRewriteInterval = TimeSpan.FromSeconds(10);

    /// <summary>C17 披露限频状态（jobId → 上次建议时间）。非任务运行状态，纯告警节流，不受「校验禁止写状态」约束。</summary>
    private static readonly Dictionary<string, DateTime> ContainmentAdviceAtUtc = new();

    /// <summary>
    /// 测试台专用：同一台机器上用两个实例模拟双机时放行「对端指向本机」（生产恒为 false，自引用一律拒绝）。
    /// </summary>
    internal static bool AllowSelfPeer;

    private readonly object _gate = new();
    private readonly Dictionary<string, JobRuntime> _jobs = new();

    /// <summary>
    /// 单个同步任务的运行时状态（含后台循环句柄）。生命周期与本 Provider 实例一致。
    /// 约定：Status 与游标类字段的读写都在 _gate 内；跨 await 的 I/O 一律在锁外做，回到锁内只写结果。
    /// DbGate 串行化同一任务上的数据库重操作（BACKUP / RESTORE / ALTER DATABASE）：主循环、切换钩子、种子
    /// 由不同线程驱动，SQL Server 对同一库的并发备份会互相等待，串行化后各步骤的先后关系可预期。
    /// 种子全程持有它（见 SeedAsync）；持有它的方法不得再获取（SemaphoreSlim 不可重入）。
    /// </summary>
    private sealed class JobRuntime
    {
        public SyncJobDefinition Def { get; set; } = new();
        public SyncJobStatus Status { get; } = new();
        public NodeRole Role { get; set; } = NodeRole.Unknown;
        public CancellationTokenSource? Cts { get; set; }
        public Task? Loop { get; set; }
        /// <summary>推送限速令牌桶（种子分片+日志推送共用；构造即按 Cfg 生效——引擎流程 InitialSyncAsync 先于 StartAsync）。</summary>
        public TransferThrottle Throttle { get; set; } = new(0);
        /// <summary>InitialSyncAsync 的在途互斥：同一任务同时只允许一轮种子，后来的立即返回「种子已在进行」。</summary>
        public SemaphoreSlim SeedGate { get; } = new(1, 1);
        /// <summary>数据库重操作互斥（主循环 / 切换钩子 / 降级 / 接管 / 种子）。</summary>
        public SemaphoreSlim DbGate { get; } = new(1, 1);
        /// <summary>InitialSyncAsync 是否在途（从取得数据库操作互斥量起，到两端清链、游标复位结束）。</summary>
        public bool SeedRunning { get; set; }
        /// <summary>
        /// 在途种子的取消源（与调用方的令牌联动）。角色/可写性即将改变的入口（接管、降级、冻结、解除冻结）经它中止种子：
        /// 种子会对本机做全量备份、对对端做 RESTORE … WITH REPLACE，只应在「本节点是该库的主角色且库可写」期间运行。
        /// </summary>
        public CancellationTokenSource? SeedCts { get; set; }
        /// <summary>数据库角色/可写性变更的代次：种子取得互斥量后比对，变了就说明有角色变更在等它让路。</summary>
        public int DbRoleEpoch { get; set; }
        /// <summary>重新种子标志在种子收尾时没能从对端删掉：主循环每轮补删，直到成功（否则备侧一直暂停应用）。</summary>
        public bool ReseedFlagCleanupPending { get; set; }
        /// <summary>上次就「重新种子标志补删失败」发告警的时间（限频 EventEmitInterval，防每轮循环刷屏）。</summary>
        public DateTime LastReseedFlagCleanupWarnUtc { get; set; } = DateTime.MinValue;
        /// <summary>暂停请求（pause→StopAsync 置位；resume→StartAsync 复位）。种子在分片边界见到它就返回，由引擎稍后续传。</summary>
        public bool Paused { get; set; }
        /// <summary>备侧已应用到的最后一个 .trn 文件名（应用游标，持久化在任务目录的标记文件）。</summary>
        public string LastAppliedFile { get; set; } = "";
        /// <summary>主侧已成功推送的最大 .trn 文件名（推送游标，内存态）。对端离线期间的漏推文件按此游标逐轮补推。</summary>
        public string LastPushedFile { get; set; } = "";
        /// <summary>主侧生产记录（文件名→字节数）：只有记录在案的 .trn 才被视为本任务产物并推送。</summary>
        public Dictionary<string, long> Produced { get; } = new(StringComparer.Ordinal);
        public bool JournalLoaded { get; set; }
        /// <summary>生产记录是按目录内容补登出来的（而非读自记录文件）。</summary>
        public bool JournalBootstrapped { get; set; }
        /// <summary>旧版平铺文件归入任务目录是否已完成（未完成时每次使用任务目录前重试）。</summary>
        public bool LayoutAdopted { get; set; }
        public DateTime LastLagWarnUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次持续错误上报时间（限频 5 分钟）。</summary>
        public DateTime LastErrorEmitUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次登录名再同步尝试时间（无论成败都记录，防失败热重试）。</summary>
        public DateTime LastLoginSyncUtc { get; set; } = DateTime.MinValue;
        /// <summary>上次与对端一致的登录名集合指纹（数量+MAX(modify_date)，由同步结果推进）。</summary>
        public string LastLoginFingerprint { get; set; } = "";
        /// <summary>备侧：本机日志链已确认断裂（4305/4214），直到重新种子或游标重置。</summary>
        public bool ChainBroken { get; set; }
        public string ChainBrokenReason { get; set; } = "";
        public DbState? CachedDbState { get; set; }
        public DateTime DbStateCheckedUtc { get; set; } = DateTime.MinValue;
        /// <summary>备角色启动后库状态是否已核对过：核对前不对外报告「副本就绪」。</summary>
        public bool StandbyVerified { get; set; } = true;
        /// <summary>本进程内刚由 DemoteAsync 写过应用游标（此时节点状态里的 LastRole 可能仍是 Primary）。</summary>
        public bool DemotedInProcess { get; set; }
        /// <summary>排空钩子是否已把库冻结。</summary>
        public bool Frozen { get; set; }
        /// <summary>备侧最近一次写到状态文件的健康状况（库状态查不到时沿用）。</summary>
        public PeerState.Health LastHealth { get; set; } = PeerState.Health.Unknown;
        /// <summary>备侧：本轮已就「本机库处于 ONLINE/只读」发过告警（同一状态只提示一次）。</summary>
        public bool StandbyNotWritableAnnounced { get; set; }
        /// <summary>主侧：本机库已确认可写（循环每轮备份前检查；降级/冻结/接管后复位）。</summary>
        public bool WritableConfirmed { get; set; }
        public string LastPeerStateKey { get; set; } = "";
        public DateTime PeerStateWrittenUtc { get; set; } = DateTime.MinValue;
        public DateTime LastSeedCompletedUtc { get; set; } = DateTime.MinValue;
        public DateTime? SeedBackoffUntil { get; set; }
        public int SeedFailures { get; set; }
        public string SpaceAlertLevel { get; set; } = "";
        public DateTime LastSpaceAlertUtc { get; set; } = DateTime.MinValue;
        public DateTime LastReseedHoldWarnUtc { get; set; } = DateTime.MinValue;
        public DateTime LastQuarantineWarnUtc { get; set; } = DateTime.MinValue;
        public DateTime LastForeignFilesWarnUtc { get; set; } = DateTime.MinValue;
        public DateTime LastPromoteErrorEmitUtc { get; set; } = DateTime.MinValue;
        /// <summary>最近一次接管因预算耗尽而放弃了未应用的日志（状态里保留这条提示）。</summary>
        public bool PromoteBudgetExhausted { get; set; }
        /// <summary>滞后计时冻结的时刻与当时的「最后一次接收时间」（见 LagReferenceUtc）。</summary>
        public DateTime? LagAnchorUtc { get; set; }
        public DateTime? LagAnchorArrivalUtc { get; set; }
        /// <summary>最近一次校验查到的 SQL Server 服务账户（目录不可写时给 icacls 建议）。</summary>
        public string ServiceAccount { get; set; } = "";
    }

    /// <summary>本机受保护库的状态（sys.databases）。</summary>
    internal enum DbState { Missing, Online, ReadOnly, Restoring, Other }

    // ---------- ISyncProvider ----------

    /// <summary>
    /// 安装向导校验（只读探测 + 可选 AutoFix），返回 null 表示通过。规则与提示见 ValidateAsync。
    /// 禁止写运行时状态；AutoFixRecoveryModel=true 时会实际执行 ALTER+全量基准备份（唯一例外，属设置修复非状态写入）。
    /// </summary>
    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) =>
        ValidateAsync(job, onPrimary).GetAwaiter().GetResult();

    /// <summary>
    /// 启动角色循环：Primary=日志备份+推送；Standby=核对库不可写、轮询任务目录并按序重放。
    /// 重入安全：先停旧循环再起新的。resume 语义：解除暂停门（在途种子在下一个分片边界放行）。
    /// </summary>
    public async Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        lock (_gate) rt.Paused = false;
        await CancelAndAwaitLoop(rt).ConfigureAwait(false);
        var taskDir = EnsureTaskDir(job, rt);
        // 节点状态落盘读取放在状态锁外（它有自己的跨进程文件锁）
        var stalePrimaryMarker = role == NodeRole.Standby && !SnapshotDemotedInProcess(rt) && IsLastRolePrimary();
        CancellationTokenSource cts;
        lock (_gate)
        {
            rt.Status.JobId = job.Id;
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rt.Cts = cts;
            rt.Role = role;
            rt.Status.LastError = null;
            rt.Status.State = "Syncing";
            if (role == NodeRole.Standby)
            {
                // 崩溃重启后回归的旧主（节点状态里最近角色仍是 Primary）：其库是断电前的 ONLINE 状态，
                // 不是对端的有效副本——应用游标标记必须作废，否则就绪判定会让它带着陈旧数据再次接管。
                // 正常降级时节点状态已是 Standby（或本进程内刚由 DemoteAsync 写过游标），标记有效。
                if (stalePrimaryMarker)
                    TryDeleteFile(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName));
                rt.LastAppliedFile = SanitizeAppliedCursor(taskDir, ReadAppliedMarker(taskDir));
                rt.ChainBroken = false;
                rt.StandbyVerified = false; // 循环首轮核对库状态后才对外报告就绪
            }
            else
            {
                EnsureJournalLoaded(rt, taskDir);
                rt.DemotedInProcess = false;
                // 引擎明确以主角色启动本节点：上一轮切换遗留的冻结不再保持，循环会把库恢复可写
                rt.Frozen = false;
            }
            rt.Loop = Task.Run(
                () => role == NodeRole.Primary ? PrimaryLoopAsync(rt, cts.Token) : StandbyLoopAsync(rt, cts.Token),
                cts.Token);
        }
    }

    /// <summary>
    /// 停止后台循环（角色切换或服务停止；pause op 也走这里）。状态保留，循环内不再有新动作。
    /// 同时置暂停门：在途的种子在下一个分片边界见到它就返回「已暂停」，resume（StartAsync）后由引擎重入续传。
    /// 粒度边界=分片：单个分片的备份/推送中途不打断（跟随其取消令牌），到边界即停。
    /// </summary>
    public async Task StopAsync(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        await CancelAndAwaitLoop(rt).ConfigureAwait(false);
        lock (_gate)
        {
            rt.Paused = true;
            if (rt.Status.State != "Error") rt.Status.State = "Paused";
        }
    }

    /// <summary>
    /// 备侧追赶：把本地未应用的 .trn 依次重放，budget 内全部应用完返回 true。接管路径：不受推送水位限制。
    /// 与备侧循环经数据库操作互斥量串行：两者并发对同一库发 RESTORE LOG 会各取到同一个「下一个文件」。
    /// </summary>
    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var rt = GetOrCreate(job);
        try
        {
            EnsureTaskDir(job, rt); // 平铺目录尚未归入时先归入，再按任务目录重放
            await rt.DbGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ApplyPendingAsync(rt, budget, ct, ignoreWatermark: true).ConfigureAwait(false);
            }
            finally
            {
                rt.DbGate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
            {
                rt.Status.State = "Error";
                rt.Status.LastError = SafeMessage(ex);
                // 只有 LSN 断洞（4305 日志对不上 / 4214 缺全量基准）才降标记并持久化，触发引擎重种子；
                // 瞬时异常（网络抖动/对端重启）保持原值——否则秒级抖动也会被持久化成 false，引发全量重灌
                if (ex is SqlServerError sqlError && SqlFailure.NeedsReseed(SqlFailure.ClassifyLogRestore(sqlError)))
                {
                    MarkChainBroken(job, rt, sqlError);
                    EmitChainGapHint(job, rt, sqlError); // 接管前追赶也会遇到断链：同样给出针对性的原因提示
                }
            }
            WritePeerState(rt, EnsureTaskDir(job, rt), rt.ChainBroken ? PeerState.Health.Broken : PeerState.Health.CatchingUp, SafeMessage(ex));
            EmitErrorPeriodically(job, rt);
            return false;
        }
    }

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe）：
    ///  - 有已送达未应用的 .trn → 取积压队头文件的生成年龄（滞后的诚实下界）；
    ///  - 已全部应用 → 取「最后应用的文件」的生成年龄，但链路已停止接收时从第一次被问起就冻结计时：
    ///    主侧每个备份间隔必产出一个 .trn（空事务也产文件），健康链路追平后这个值≈备份间隔+轮询间隔；
    ///    主节点死亡后它本会随时间变大，而引擎对被拦的接管每 30s 重试一次，不冻结的话任何阈值最终都会被超过、
    ///    健康接管被永久拦住。冻结后健康接管的滞后恒为「判死时延+备份间隔」；网络分区三小时后主死，备机仍报三小时。
    ///  - 从未应用过任何日志（无游标）→ (null, null)：检测不可用，引擎按可用性优先放行。
    /// 调用前提：引擎仅在备机接管路径调用。MaxReplicaLagSec 应大于「判死时延+备份间隔」。
    /// </summary>
    public Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        try
        {
            var lastApplied = SnapshotLastApplied(GetOrCreate(job));
            // 只读探测不做归入：任务目录与旧版平铺位置都看
            var pending = ListLogBackups(TaskDirOf(job), lastApplied, null)
                .Concat(ListLogBackups(BackupDirOf(job), lastApplied, null))
                .Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (pending.Count > 0)
            {
                var age = AgeOf(pending[0]);
                if (age is int sec) return Task.FromResult<(TimeSpan?, string?)>((TimeSpan.FromSeconds(sec), null));
                return Task.FromResult<(TimeSpan?, string?)>((null, $"存在 {pending.Count} 个未应用日志但队头文件名无法解析时间——副本确定陈旧"));
            }
            if (lastApplied.Length == 0) return Task.FromResult<(TimeSpan?, string?)>((null, null));
            if (!LogBackupFile.TryGetTimestamp(lastApplied, out var appliedUtc))
                return Task.FromResult<(TimeSpan?, string?)>((null, null));
            var lag = LagReferenceUtc(GetOrCreate(job), TaskDirOf(job)) - appliedUtc;
            return Task.FromResult<(TimeSpan?, string?)>(lag > TimeSpan.Zero ? (lag, null) : (TimeSpan.Zero, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult<(TimeSpan?, string?)>((null, $"滞后检测异常: {ex.Message}"));
        }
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

    /// <summary>
    /// 接管前置校验：SQL Server 的 InitialSyncDone 是主侧推送视角（promote 后还会回置 false），
    /// 不能当备侧就绪判据。备侧真实信号=「应用游标标记文件存在」（每应用一个 .trn 落盘一次，跨重启）——
    /// 标记存在=日志链已在本机建立；重种子时主侧会清掉它，翻转后未重种子即未就绪。
    /// 标记可能仍在旧的平铺位置（升级后尚未归入任务目录），两处都看。
    /// 备角色刚启动、库状态尚未核对时也按未就绪处理：核对会作废回归旧主的陈旧标记。
    /// </summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        var rt = GetOrCreate(job);
        lock (_gate)
        {
            if (rt.Role == NodeRole.Primary) return null; // 主库自身即数据源
            if (!rt.StandbyVerified) return ReadinessReason(false) + "（备角色刚启动，本机库状态尚未核对）";
        }
        return ReadinessReason(ReadAppliedMarker(TaskDirOf(job)).Length > 0
                                || ReadAppliedMarker(BackupDirOf(job)).Length > 0);
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；纯判定逻辑不触库
    internal static string? ReadinessReason(bool chainEstablished) =>
        chainEstablished ? null
            : "SQL Server 日志链尚未在本机应用（初始种子未完成或重种子进行中）——升主将无库可写或以陈旧库对外服务";

    // ---------- 运行时存取 ----------

    private JobRuntime GetOrCreate(SyncJobDefinition job)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(job.Id, out var rt))
            {
                rt = new JobRuntime { Def = job, Throttle = new TransferThrottle(CfgInt(job, SettingsKeys.MaxMBPerSec, 0, 0, 1_000_000)) };
                rt.Status.JobId = job.Id;
                // 服务重启恢复持久化标记（否则每次重启重做 BACKUP DATABASE 全量种子）
                rt.Status.InitialSyncDone = NodeStateStore.GetInitialSyncDone(job.Id);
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

    private static bool IsLastRolePrimary()
    {
        try { return string.Equals(NodeStateStore.Load().LastRole, "Primary", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private bool SnapshotDemotedInProcess(JobRuntime rt)
    {
        lock (_gate) return rt.DemotedInProcess;
    }

    /// <summary>取消并等待后台循环退出（最多 StopTimeout）。循环内的业务异常已记入状态，这里只等它退出。</summary>
    private async Task CancelAndAwaitLoop(JobRuntime rt)
    {
        Task? loop;
        lock (_gate)
        {
            rt.Cts?.Cancel();
            loop = rt.Loop;
            rt.Loop = null;
            rt.Cts = null;
        }
        if (loop is null) return;
        try { await loop.WaitAsync(StopTimeout).ConfigureAwait(false); }
        catch (AggregateException) { }
        catch (OperationCanceledException) { } // 启动后立刻停止：循环任务还没开始跑就被取消，属正常
        catch (TimeoutException) { }
    }

    private bool SnapshotSeedRunning(JobRuntime rt)
    {
        lock (_gate) return rt.SeedRunning;
    }

    private NodeRole SnapshotRole(JobRuntime rt)
    {
        lock (_gate) return rt.Role;
    }

    /// <summary>
    /// 数据库角色/可写性即将改变的入口（接管、降级、冻结、排空、解除冻结）取得数据库操作互斥量前先经这里：
    /// 中止在途的种子并等它让出互斥量。种子只应在「本节点是该库的主角色且库可写」期间运行——它对本机做全量备份、
    /// 对对端做 RESTORE … WITH REPLACE，角色翻转后继续跑等于往刚升主的对端上覆盖一份旧快照；不中止的话，
    /// 引擎同步等待的降级也会被一次长种子卡住。代次用于关掉「种子还没登记取消源」的窗口：
    /// 种子取得互斥量后发现代次变了同样自行退出。等待有 SeedAbortWaitCeiling 硬上限：种子卡死不返回时
    /// 抛 TimeoutException（本次角色变更按失败告终），调用方必须在 finally 里释放互斥量。
    /// </summary>
    private async Task WaitDbAbortingSeedAsync(JobRuntime rt, CancellationToken ct)
    {
        CancellationTokenSource? seedCts;
        lock (_gate)
        {
            rt.DbRoleEpoch++;
            seedCts = rt.SeedCts;
        }
        try { seedCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        // 等锁不无限等：降级路径传 None（引擎停止也取消不了它），网络栈卡死时种子可能永不返回——
        // 硬上限到期把「种子无法中止」当失败抛出，调用方在 try/finally 之外收到异常，不会误释放自己没拿到的互斥量
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(SeedAbortWaitCeiling);
        try
        {
            await rt.DbGate.WaitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"在 {SeedAbortWaitCeiling.TotalSeconds:0} 秒内未能中止在途种子（数据库操作互斥量未让出：备份/还原语句可能已在网络层卡死）。"
                + "本次角色变更按失败处理；请检查本机与对端实例的网络与磁盘状态后重试切换");
        }
    }

    /// <summary>Settings 读取统一大小写不敏感（GUI 1.3.20 及更早写小写键 instance/database/backupDir/...，
    /// 权威拼法仍以 SettingsKeys 常量为准，这里只做兼容回退）。</summary>
    private static bool TryCfg(SyncJobDefinition job, string key, out string value)
    {
        if (job.Settings.TryGetValue(key, out value!)) return true;
        foreach (var kv in job.Settings)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) { value = kv.Value; return true; }
        return false;
    }

    private static string Cfg(SyncJobDefinition job, string key, string fallback = "") =>
        TryCfg(job, key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    private static int CfgInt(SyncJobDefinition job, string key, int fallback, int min, int max)
    {
        if (TryCfg(job, key, out var v) && int.TryParse(v.Trim(), out var n))
            return n < min ? min : n > max ? max : n; // Math.Clamp 为 netcore2+ API，net4x 轨手写夹取
        return fallback;
    }

    private static bool IsTrue(SyncJobDefinition job, string key) =>
        TryCfg(job, key, out var v) && v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>认证方式：IntegratedSecurity=true 或未配 SaPassword → 集成认证（默认）；配了 SaPassword → SQL 认证（登录名默认 sa）。</summary>
    private static string? PasswordOf(SyncJobDefinition job)
    {
        if (IsTrue(job, SettingsKeys.IntegratedSecurity))
            return null;
        return TryCfg(job, SettingsKeys.SaPassword, out var p) && p.Length > 0 ? p : null;
    }

    /// <summary>到某个 SQL Server 实例的连接串（加密选项取自任务 Settings）。</summary>
    private static string ConnectionStringOf(SyncJobDefinition job, string instance, int timeoutSeconds = 5) =>
        ConnString.Build(instance, PasswordOf(job), timeoutSeconds,
            user: Cfg(job, SettingsKeys.SqlUser, "sa"),
            encrypt: Cfg(job, SettingsKeys.Encrypt, "Optional"),
            trustServerCertificate: !Cfg(job, SettingsKeys.TrustServerCertificate, "true").Trim().Equals("false", StringComparison.OrdinalIgnoreCase));

    private static string? ResolvePeerHost(SyncJobDefinition job)
    {
        var configured = Cfg(job, SettingsKeys.PeerHost);
        return configured.Length > 0 ? configured : SyncRuntime.PeerAddress;
    }

    private static string BackupDirOf(SyncJobDefinition job) => Cfg(job, SettingsKeys.BackupDir);

    /// <summary>任务目录（BackupDir\数据库名-任务Id）。BackupDir 非法时原样返回：校验阶段会给出明确错误，这里不抛。</summary>
    private static string TaskDirOf(SyncJobDefinition job)
    {
        var root = BackupDirOf(job);
        if (!SqlText.IsAcceptablePath(root)) return root;
        return BackupLayout.TaskDir(root, Cfg(job, SettingsKeys.Database), job.Id);
    }

    /// <summary>异常消息裁剪（状态/日志体积保护）。消息来自 SqlException 等，不含密码与 SQL 文本。</summary>
    private static string SafeMessage(Exception ex)
    {
        // ReplaceLineEndings 为 net5+ API，net4x 轨按 \r\n→\n→\r 顺序替换（语义等价）
        var msg = ex.Message.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
        return msg.Length <= 600 ? msg : msg[..600] + "…";
    }

    private static string TargetOf(string instance) => "本机实例 " + instance;

    private string SnapshotLastApplied(JobRuntime rt)
    {
        lock (_gate) return rt.LastAppliedFile;
    }

    private string SnapshotLastPushed(JobRuntime rt)
    {
        lock (_gate) return rt.LastPushedFile;
    }

    private bool SnapshotInitialSyncDone(JobRuntime rt)
    {
        lock (_gate) return rt.Status.InitialSyncDone;
    }

    private bool SnapshotFrozen(JobRuntime rt)
    {
        lock (_gate) return rt.Frozen;
    }

    private static int? AgeOf(string fileName) =>
        LogBackupFile.TryGetTimestamp(fileName, out var ts)
            ? (int)(DateTime.UtcNow - ts).TotalSeconds
            : null;

    /// <summary>链路停止接收多久之后开始冻结滞后计时（判死 + 见证确认需要的时间之内不算「停」）。</summary>
    internal static TimeSpan LagAnchorDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 滞后计算的参考时刻。链路还在接收主侧推送（推送水位文件最近被写过）时就是当前时间；
    /// 链路停止接收超过 LagAnchorDelay 后，从第一次被问起的时刻起冻结，直到最后一次接收时间变化。
    /// </summary>
    private DateTime LagReferenceUtc(JobRuntime rt, string taskDir)
    {
        var now = DateTime.UtcNow;
        var arrivalUtc = TryFileWriteTimeUtc(Path.Combine(taskDir, BackupLayout.PushedWatermarkFileName));
        lock (_gate)
        {
            var chainIdle = arrivalUtc is null || now - arrivalUtc.Value > LagAnchorDelay;
            if (!chainIdle || rt.LagAnchorArrivalUtc != arrivalUtc)
            {
                rt.LagAnchorUtc = null; // 链路活着，或停在了另一个位置：重新计时
                rt.LagAnchorArrivalUtc = arrivalUtc;
            }
            if (chainIdle)
            {
                rt.LagAnchorUtc ??= now;
                return rt.LagAnchorUtc.Value;
            }
        }
        return now;
    }

    private static DateTime? TryFileWriteTimeUtc(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
