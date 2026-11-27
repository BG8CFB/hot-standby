using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// PostgreSQL 流复制托管 Provider（10~17，patroni/repmgr 同款内核机制）。
/// 主侧：保证物理复制槽可用 + pg_basebackup 种子推对端 + 每 2s 刷 pg_stat_replication；
///       对端是否需要种子按三态判定（健康流备 / 确需种子 / 未知→本轮不动），种子失败按 1→30 分钟指数退避。
/// 备侧：检测种子命令文件（hotha-restore.json）执行数据目录恢复
///       （停实例 → 旧 data 改名 data.hotha-bak-时间戳 → 拷入种子 → standby.signal/recovery.conf + primary_conninfo
///         + primary_slot_name → 启动 → 确认进入恢复态且接收器 streaming 才算完成），之后 PG 自身维持流复制，本模块只监控。
/// CatchUp：备库回放位点 ≥ 本轮开始时主库写位点，且已回放全部已接收 WAL 即追平（持续有写入的库也能追平）；
///       对端不可达（故障接管场景）时回退本机 received vs replay 收敛判定。
/// Promote：pg_is_in_recovery()=false 直接成功（幂等）；PG12+ SELECT pg_promote(wait := true) 并核对返回值与恢复态，10/11 pg_ctl promote。
/// Demote：pg_rewind 指向新主（要求 wal_log_hints=on 或 initdb checksums；失败=标记 InitialSyncDone=false 等重种子）
///       → 还原本机配置文件 → 重建 standby 标识 + primary_conninfo + primary_slot_name → 启动并确认进入恢复态。
/// 安全约束：密码只进连接串与 PGPASSWORD 环境变量，绝不写入日志/状态/异常消息。
/// 文件布局：本文件（状态/路径/设置/校验/对端探测）、.Seed（主侧种子）、.Standby（备侧恢复）、.Role（升主/降级/追平/滞后门控）、
///       .Monitor（监视循环）、.Switchover（计划内切换钩子）。
/// </summary>
public sealed partial class PostgreSqlSyncProvider : ISyncProvider, Ha.Core.Contracts.IPeerReplicaProbe,
    Ha.Core.Contracts.IReplicaLagProbe, Ha.Core.Contracts.IPlannedSwitchoverHook
{
    public string Id => "postgresql";
    public string DisplayName => "PostgreSQL 数据同步";
    public IReadOnlyList<string> SupportedVersions => new[] { "10", "11", "12", "13", "14", "15", "16", "17" };

    /// <summary>种子目录里的恢复命令文件：主侧最后推送，备侧见到即执行数据目录恢复。</summary>
    internal const string RestoreCmdFile = "hotha-restore.json";

    /// <summary>data 目录内的标记：种子已拷入并配置完毕（恢复流程中断后重入时据此跳过拷贝阶段）。</summary>
    internal const string SeedAppliedMarker = "hotha-seed-applied";

    // ---- 等待类常量：生产值；测试基类临时收紧、Dispose 还原 ----

    /// <summary>种子失败指数退避的起止（1 分钟起、每次翻倍、上限 30 分钟；推送成功复位）。</summary>
    internal static TimeSpan SeedBackoffFloor = TimeSpan.FromMinutes(1);
    internal static TimeSpan SeedBackoffCeiling = TimeSpan.FromMinutes(30);

    /// <summary>主侧：种子已推送（对端命令文件仍在）时等多久才认定备侧恢复失败、需要重推。</summary>
    internal static TimeSpan SeedDeliveryPatience = TimeSpan.FromMinutes(60);

    /// <summary>备侧：发现种子到开始恢复的最小间隔（失败后的重试节流，同样走指数退避）。</summary>
    internal static TimeSpan SeedImportFloor = TimeSpan.FromSeconds(30);

    /// <summary>备侧：种子恢复后等待「进入恢复态且接收器 streaming」的窗口。</summary>
    internal static TimeSpan RestoreHandshakeWindow = TimeSpan.FromSeconds(30);

    /// <summary>降级重指：实例启动后等待进入恢复态的窗口。</summary>
    internal static TimeSpan RejoinHandshakeWindow = TimeSpan.FromSeconds(30);

    /// <summary>主侧复制槽保留 WAL 的检查周期与告警限频。</summary>
    internal static TimeSpan SlotCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>告警类事件（滞后 Warn / 持续错误 Error）的最小上报间隔：源头限频，防监视循环每 2s 刷屏。</summary>
    internal static TimeSpan EventEmitInterval = TimeSpan.FromMinutes(5);

    /// <summary>本机实例操作（服务/进程）。测试用假实现替换；生产恒走真实实现。</summary>
    internal static IPgInstanceControl? InstanceControlOverride;

    private static readonly PgServiceControl RealInstanceControl = new();
    private static IPgInstanceControl Instances => InstanceControlOverride ?? RealInstanceControl;

    internal sealed class JobState
    {
        public SyncJobStatus Status = new() { State = "Idle" };
        public NodeRole Role = NodeRole.Unknown;
        public CancellationTokenSource? MonitorCts;
        /// <summary>上次滞后告警时间（限频用，防 2s 监视周期刷屏）。</summary>
        public DateTime LastLagWarnUtc = DateTime.MinValue;
        /// <summary>上次持续错误上报时间（限频 5 分钟）。</summary>
        public DateTime LastErrorEmitUtc = DateTime.MinValue;
        /// <summary>备侧上次尝试种子恢复的时间（退避计时起点）。</summary>
        public DateTime LastSeedImportUtc = DateTime.MinValue;
        /// <summary>备侧连续种子恢复失败次数（指数退避用）。</summary>
        public int SeedImportFailures;
        /// <summary>初始全量进行中标志：去重并发调用（引擎 reconcile + 运行时构建）。</summary>
        public bool InitialSyncRunning;
        /// <summary>主侧连续种子失败次数与上次尝试时间（指数退避用；推送成功复位）。</summary>
        public int SeedFailures;
        public DateTime LastSeedAttemptUtc = DateTime.MinValue;
        /// <summary>主侧连续观测到「对端恢复态但未流复制」的次数（防抖：连续两轮才重种子）。</summary>
        public int PeerStuckSeen;
        /// <summary>主侧最近一次种子判定的说明（随状态文案显示）。</summary>
        public string? SeedNote;
        /// <summary>人工「完全镜像」已识别（强制重做）；种子送达对端前一直为真。</summary>
        public bool ForceResync;
        public bool ForceAnnounced;
        /// <summary>监视循环连续连不上本机库的次数（连续 3 次置 Error）。</summary>
        public int RefreshFailures;
        /// <summary>已因「连不上本机库」上报过 Error（恢复连接时据此发恢复事件）。</summary>
        public bool UnreachableReported;
        /// <summary>备侧最后一次观测到 WAL 接收器 streaming 的时刻（滞后门控的「最近一次同步」基准）。</summary>
        public DateTime? LastStreamingSeenUtc;
        /// <summary>计划内切换：本机写入已冻结（default_transaction_read_only=on）。</summary>
        public bool Frozen;
        /// <summary>限频：对端探测失败告警 / 复制槽保留 WAL 告警 / 复制槽检查异常。</summary>
        public DateTime LastPeerWarnUtc = DateTime.MinValue;
        public DateTime LastSlotWarnUtc = DateTime.MinValue;
        public DateTime LastSlotErrorUtc = DateTime.MinValue;
    }

    private readonly Dictionary<string, JobState> _states = new();
    private readonly object _lock = new();

    // ---- 状态存取 ----

    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_lock)
            return _states.TryGetValue(jobId, out var st) ? Clone(st.Status) : new SyncJobStatus { JobId = jobId };
    }

    /// <summary>接管前置校验：PG 的 InitialSyncDone 是本节点视角（备侧种子恢复完成且流复制已建立/主侧种子推送完成均置位；
    /// pg_rewind 后启动失败、种子恢复未确认时回置 false 等重种子）——备角色下标记为 true 即本机持有完整副本，可直接判据。</summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock) return ReadinessReason(st.Role, st.Status.InitialSyncDone);
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；纯判定逻辑不触库
    internal static string? ReadinessReason(NodeRole role, bool initialSyncDone) =>
        role == NodeRole.Primary ? null // 主库自身即数据源
        : initialSyncDone ? null
        : "PostgreSQL 初始全量未在本机完成（尚无完整数据副本，或 pg_rewind 失败待重种子）——升主将以空库/陈旧库对外服务";

    private static SyncJobStatus Clone(SyncJobStatus s) => new()
    {
        JobId = s.JobId,
        State = s.State,
        Lag = s.Lag,
        LastError = s.LastError,
        LastSyncUtc = s.LastSyncUtc,
        InitialSyncDone = s.InitialSyncDone,
        LagSeconds = s.LagSeconds,
        QueueDepth = s.QueueDepth,
    };

    private JobState StateFor(string jobId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(jobId, out var st))
            {
                st = new JobState { Status = new SyncJobStatus { JobId = jobId, State = "Idle" } };
                // 服务重启恢复持久化标记（否则每次重启重做 pg_basebackup 全量种子）
                st.Status.InitialSyncDone = NodeStateStore.GetInitialSyncDone(jobId);
                _states[jobId] = st;
            }
            return st;
        }
    }

    private void SetStatus(JobState st, string state, string? err = null, string lag = "")
    {
        lock (_lock)
        {
            st.Status.State = state;
            st.Status.Lag = lag;
            if (err is not null) st.Status.LastError = err;
            if (state is "CaughtUp" or "Syncing") st.Status.LastError = null;
            if (state == "CaughtUp") st.Status.LastSyncUtc = DateTime.UtcNow;
        }
    }

    private string Fail(JobState st, string err)
    {
        lock (_lock)
        {
            st.Status.State = "Error";
            st.Status.LastError = err;
        }
        // 与 MySQL 模块一致：失败即时走事件链（EmitErrorPeriodically 有 5 分钟限频，排障窗口太慢）
        EventSink.Error(err);
        return err;
    }

    /// <summary>内存与落盘同步置位「初始全量已完成」（两处不一致会让强制重做的识别误判）。</summary>
    private void MarkInitialSyncDone(JobState st, string jobId, bool done, string? role = null)
    {
        lock (_lock) st.Status.InitialSyncDone = done;
        NodeStateStore.SetInitialSyncDone(jobId, done, role);
    }

    // ---- 种子目录 ----

    /// <summary>配置根目录：沿用 Ha.Core 对 HOTHA_CONFIG_DIR 的解析入口（ConfigStore.DefaultPath 所在目录），不复制逻辑。</summary>
    internal static string ConfigRoot =>
        Path.GetDirectoryName(ConfigStore.DefaultPath)
        ?? throw new InvalidOperationException("无法确定 HotHA 配置目录");

    /// <summary>备侧消费路径：主侧推送的对端目标目录，位于对端的配置根目录下（缺省部署即 %ProgramData%\HotHA\pg-seed）。</summary>
    internal static string SeedDir(string jobId) => Path.Combine(ConfigRoot, "pg-seed", jobId);

    /// <summary>主侧本地暂存目录：任务 Settings[seedTempDir]，未配置时为 %TEMP%\hotha-pg-seed。
    /// 必须与对端目标目录 SeedDir 分离：单机双进程拓扑下推送后清理本机暂存会直接清空正被备侧消费的种子。</summary>
    internal string LocalSeedDir(PgJobSettings s, string jobId) =>
        string.IsNullOrWhiteSpace(s.SeedTempDir)
            ? Path.Combine(Path.GetTempPath(), "hotha-pg-seed", jobId)
            : Path.Combine(s.SeedTempDir, jobId);

    /// <summary>人工「完全镜像」的请求标记：种子送达对端前服务重启也不丢请求。</summary>
    internal static string ResyncMarkerPath(string jobId) => Path.Combine(ConfigRoot, "pg-resync-" + jobId + ".pending");

    // ---- 设置解析与连接 ----

    /// <summary>任务设置的一次性解析（大小写不敏感；缺省值见 PgSettingKeys）。</summary>
    internal sealed record PgJobSettings(
        string Host, int Port, string User, string Password, string? BinDir, string Slot,
        string PeerHost, int PeerPort, string DataDir,
        string? SslMode, string? SslRootCert, string? MaxSlotWalKeepSize, string? SeedTempDir,
        string? MaxRate, int BackupTimeoutSec, int BackupKeep, int LagWarnSec,
        string? ReplicationHost, int ReplicationPort)
    {
        public string EffectivePeerHost =>
            PeerHost.Length > 0 ? PeerHost
            : !string.IsNullOrWhiteSpace(SyncRuntime.PeerAddress) ? SyncRuntime.PeerAddress!.Trim()
            : Host;
        public int PeerPortEffective => PeerPort > 0 ? PeerPort : Port;

        /// <summary>数据库之间互连用的主机与端口：显式 replicationHost/replicationPort 优先，否则同对端管理地址。</summary>
        public string ReplicationTargetHost => string.IsNullOrWhiteSpace(ReplicationHost) ? EffectivePeerHost : ReplicationHost!;
        public int ReplicationTargetPort => ReplicationPort > 0 ? ReplicationPort : PeerPortEffective;
        /// <summary>命令行工具用的主机名：localhost 归一 127.0.0.1（规避 ::1 解析差异）。</summary>
        public string ToolsHost => string.Equals(Host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : Host;

        /// <summary>本机实例的管理连接。</summary>
        public PgConnSettings Local => new(Host, Port, User, Password, SslMode, SslRootCert);

        /// <summary>对端实例的管理连接（探测 / pg_rewind 源）。</summary>
        public PgConnSettings Peer => new(EffectivePeerHost, PeerPortEffective, User, Password, SslMode, SslRootCert);
    }

    private static PgJobSettings Settings(SyncJobDefinition job) => new(
        PgSettingKeys.GetHost(job).Trim(),
        PgSettingKeys.GetPort(job),
        PgSettingKeys.GetUser(job).Trim(),
        PgSettingKeys.GetPassword(job),
        PgSettingKeys.GetBinDir(job),
        PgSettingKeys.GetSlot(job).Trim().ToLowerInvariant(),
        Ha.Core.Support.SettingsEx.Get(job.Settings, PgSettingKeys.PeerHost).Trim(),
        PgSettingKeys.GetPeerPort(job),
        PgSettingKeys.GetDataDir(job)?.Trim() ?? "",
        PgSettingKeys.GetSslMode(job),
        PgSettingKeys.GetSslRootCert(job),
        Ha.Core.Support.SettingsEx.Get(job.Settings, PgSettingKeys.MaxSlotWalKeepSize).Trim(),
        Ha.Core.Support.SettingsEx.Get(job.Settings, PgSettingKeys.SeedTempDir).Trim(),
        Ha.Core.Support.SettingsEx.Get(job.Settings, PgSettingKeys.BaseBackupMaxRate).Trim(),
        PgSettingKeys.GetBaseBackupTimeoutSec(job),
        PgSettingKeys.GetDataDirBackupKeep(job),
        PgSettingKeys.GetLagWarnSec(job),
        PgSettingKeys.GetReplicationHost(job),
        PgSettingKeys.GetReplicationPort(job));

    private static Task<PgAdminClient> OpenLocal(PgJobSettings s, CancellationToken ct) => OpenAt(s.Local, ct);

    private static Task<PgAdminClient> OpenPeer(PgJobSettings s, CancellationToken ct) => OpenAt(s.Peer, ct);

    private static async Task<PgAdminClient> OpenAt(PgConnSettings cs, CancellationToken ct)
    {
        var client = await PgAdminClient.OpenAsync(cs, ct);
        try { client.Version ??= PgVersion.Parse(await client.ExecuteScalarAsync("SELECT version()", ct)); }
        catch { /* 版本解析失败不阻断管理会话 */ }
        return client;
    }

    // ---- 本机实例：版本 / data 目录 / 服务 / 工具 ----

    /// <summary>解析本机 data 目录：任务显式 dataDir → 按大版本匹配的 postgresql* 服务 → （未知版本时）首个服务。</summary>
    internal static async Task<string?> ResolveLocalDataDirAsync(PgVersion? ver)
    {
        var names = Instances.FindServiceNames();
        var svc = Instances.PickService(names, ver);
        if (svc is null) return null;
        return await Task.Run(() => Instances.ProbeDataDir(svc));
    }

    /// <summary>本机实例对应的服务名：按大版本精确匹配，找不到时退回 EDB 惯例名（服务可能存在但枚举不到）。</summary>
    private static string? PickLocalService(PgVersion? ver, string? fallback = null) =>
        Instances.PickService(Instances.FindServiceNames(), ver) ?? fallback ?? PgConnString.GuessServiceName(ver);

    /// <summary>实例未运行时（pg_rewind / pg_ctl promote 的目标可能停着）从 data 目录的 PG_VERSION 读大版本：
    /// 文件首行是主版本号（10 起不再有小版本）。读不到返回 null。</summary>
    internal static PgVersion? VersionFromDataDir(string dataDir)
    {
        try
        {
            var p = Path.Combine(dataDir, "PG_VERSION");
            if (!File.Exists(p)) return null;
            var first = File.ReadLines(p).FirstOrDefault()?.Trim() ?? "";
            return int.TryParse(first, out var major) ? new PgVersion(major, 0) : null;
        }
        catch { return null; }
    }

    /// <summary>任务可以用的 pg 工具：按实例大版本解析；解析不到实例版本时不设版本（交给探测逻辑兜底）。</summary>
    private static string? FindTool(string tool, PgJobSettings s, PgVersion? ver) =>
        PgTools.Find(tool, s.BinDir, ver?.Major);

    private static string MissingTool(string tool, PgJobSettings s, PgVersion? ver) =>
        $"未找到 {tool}.exe（当前 binDir={(string.IsNullOrWhiteSpace(s.BinDir) ? "未设置" : s.BinDir)}"
        + (ver is null ? "" : $"，实例大版本 {ver.Major}") + "）。"
        + "请在 Settings[\"binDir\"] 填写与实例同版本的 bin 目录，"
        + @"例如 C:\Program Files\PostgreSQL\16\bin";

    private static string Trunc(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

    /// <summary>异常的可读摘要（不含连接串/口令：NpgsqlException.Message 只有服务端消息）。</summary>
    private static string Describe(Exception ex) =>
        ex is AggregateException ae && ae.InnerException is not null ? Describe(ae.InnerException)
        : ex.InnerException is PostgresException pe ? pe.MessageText
        : ex.Message;
}
