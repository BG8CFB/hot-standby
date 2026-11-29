using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// MySQL 原生异步复制托管 Provider（5.7 / 8.0，GTID 或 binlog 位点两种模式）。
/// 模型：主备各自守护本机实例（Settings.Host 缺省 localhost:3306），复制连接走对端地址；
/// 主节点 mysqldump 导出（含应用账号）→ SyncRuntime.Transfer 推送 → 备节点回放账号、导入、
/// CHANGE ... TO + START REPLICA。种子目录是两节点同一约定路径（配置根目录下 mysql-seed）。
///
/// 数据安全不变量（各条路径都不得违反）：
///  1. 没有「本机完整持有源库数据」的证据就不挂载复制。位点模式只有种子坐标可用——取源库「当前位点」
///     直连会让本机永久缺失此前的事务却显示已追平；GTID 模式的自动定位只补「本机缺的」，本机多出的
///     事务（倒换窗口内的本地写入）会原地滞留。所以凡「本机将以备机身份面对新主」的入口——活体降级、
///     崩溃/重启后归队的直连、种子导入——都先经同一道 GTID 分叉裁决（ResolveDemotionAsync）：有本机独有
///     事务就保持只读等人工裁决，不直连、不导入种子（导入 = RESET MASTER + 整库覆盖，会销毁证据）。
///  2. 就绪（可升主）只认「本机 IO 与 SQL 线程都在跑且无错误」的观测，不认「复制配置过」。
///  3. 用户发起的「完全镜像 / 选择数据源」必须真的重做：先停并清除对端复制，再导出推送；带强制标记的
///     种子是人工裁决的执行，备侧不做分叉预检。
/// 幂等性：服务重启不重复全量种子；Promote/Demote 重复调用无副作用。全部方法不抛出，失败返回中文
/// 可读错误或记入状态。种子/导入编排见 MySqlSyncProvider.Seed.cs 与 .Import.cs。
/// </summary>
public sealed partial class MySqlSyncProvider : ISyncProvider, IReplicaLagProbe, IPeerReplicaProbe, IPlannedSwitchoverHook
{
    public string Id => "mysql";
    public string DisplayName => "MySQL 数据同步";
    public IReadOnlyList<string> SupportedVersions => new[] { "5.7", "8.0" };

    /// <summary>单个同步任务在本进程内的运行态（internal：仓库级 InternalsVisibleTo 供测试直接驱动）。</summary>
    internal sealed class JobState
    {
        public SyncJobStatus Status = new() { State = "Idle" };
        public NodeRole Role = NodeRole.Unknown;
        public CancellationTokenSource? MonitorCts;

        /// <summary>监视循环连续连不上本机 MySQL 的次数（恢复清零）。</summary>
        public int MonitorFailures;

        /// <summary>最近一次「本机 IO 与 SQL 线程都在运行且无错误」的观测时刻；null=未就绪。
        /// 接管前置校验（ReplicaReady）的判据。只在真实观测点更新；SQL 线程停摆或 IO 线程鉴权类错误时清除。</summary>
        public DateTime? ReplicaAttachedUtc;

        /// <summary>非空=数据分叉待人工裁决（GTID 降级重挂前发现本机有新主没有的事务）：保持只读、不挂载，
        /// 并在对端可见的标记文件里登记，主侧据此跳过自动重种子。只有人工选择（完全镜像 / 选择数据源）能解除。</summary>
        public string? HoldReason;

        /// <summary>待裁决的类型：true=新主当时不可达、等它可达后自动重做比对；false=已确认分叉，只认人工选择。</summary>
        public bool HoldAwaitCheck;

        /// <summary>待裁决期间要连的新主地址（降级时传入）与最近一次重试时刻（30s 节流）。</summary>
        public string? HoldNewPrimaryAddress;
        public DateTime HoldLastAttemptUtc = DateTime.MinValue;

        /// <summary>非空=等待对端推送全量种子（原因文案）。此时已完成标记已清，备侧监视循环见到种子文件就导入；
        /// 主侧探测到本机无副本会重种子。</summary>
        public string? AwaitingReseedReason;

        /// <summary>用户发起的完全镜像尚未完成（服务重启后由标记文件恢复）。</summary>
        public bool ForceResync;

        /// <summary>本次完全镜像请求已对外发过「进入完全镜像」事件（防重试期间重复告警）。</summary>
        public bool ForceAnnounced;

        /// <summary>计划内切换钩子把本机置成了只读（FreezeWritesAsync 设、UnfreezeWritesAsync / 升降位清）。
        /// 期间的只读不是故障：监视循环不把它报成「主库处于只读状态」，解除冻结也只认这个标记。</summary>
        public bool SwitchoverFrozen;

        /// <summary>主侧：最近一次「主库非冻结只读 → 恢复可写」自愈尝试的时刻（限频）。</summary>
        public DateTime LastReadOnlyHealUtc = DateTime.MinValue;

        /// <summary>主侧：对端「复制指向本机但不健康」的连续观测轮数（瞬态抖动不重种子，连续两轮才动手）。</summary>
        public int PeerUnhealthySeen;

        /// <summary>主侧：最近一次导出/推送尝试的时刻与连续失败次数（指数退避 1→30 分钟）。</summary>
        public DateTime LastSeedPushUtc = DateTime.MinValue;
        public int SeedPushFailures;

        /// <summary>主侧：一次种子流程（导出→推送）正在进行；期间的 InitialSyncAsync 重入直接返回。</summary>
        public bool SeedRunning;

        /// <summary>主侧：最近一次「对端探测失败」告警时刻（限频，引擎每 60s reconcile 一次不该每轮一条事件）。</summary>
        public DateTime LastPeerWarnUtc = DateTime.MinValue;

        /// <summary>主侧：种子流程给用户看的状态备注（「已推送待导入」等），监视循环用它代替「主库运行中」。</summary>
        public string? SeedNote;

        /// <summary>备侧：最近一次种子导入尝试的时刻与连续失败次数（指数退避 1→30 分钟）。</summary>
        public DateTime LastSeedImportUtc = DateTime.MinValue;
        public int SeedImportFailures;

        /// <summary>备侧：已成功导入、只差挂载的种子文件标识——挂载失败后的重试只重挂载，不再清库重灌。</summary>
        public SeedStamp? LoadedSeed;

        /// <summary>备侧：同一份种子（身份相同）连续导入失败的次数与那份种子的身份。主侧见「对端种子未消费」
        /// 就不重推，一份导入始终失败的种子若一直留着，主侧永远不会再推、备侧永远在重试它。</summary>
        public int SameSeedFailures;
        public SeedStamp? FailingSeed;

        /// <summary>备侧：本次导入尝试是否真的把 dump 灌进了客户端（工具在位、导入前的实例准备都成功）。
        /// 没走到这一步的失败是环境问题，不累计到「放弃这份种子」的计数里。</summary>
        public bool ImportClientStarted;
    }

    /// <summary>种子文件身份（长度 + 最后写入时间）：主侧重推会原子替换文件，身份随之改变。</summary>
    internal readonly record struct SeedStamp(long Length, DateTime LastWriteUtc);

    /// <summary>同一份种子连续导入失败到这个次数就删除它，让主侧下一次 reconcile 重新导出推送。</summary>
    internal const int SeedGiveUpFailures = 3;

    /// <summary>「对端探测失败」类告警的最小上报间隔：引擎 reconcile 每 60s 一次，对端数据库没装好时每轮一条会刷屏。
    /// internal 可写仅供测试收紧。</summary>
    internal static TimeSpan PeerWarnInterval = TimeSpan.FromMinutes(5);

    /// <summary>任务设置校验的总预算。校验在引擎循环线程内同步执行，实例停机（连接超时而非拒绝）时
    /// 原先要串行等满 10s + 5s + 10s×2，期间网卡巡检、双备收敛全部延后。</summary>
    internal static readonly TimeSpan ValidateBudget = TimeSpan.FromSeconds(8);

    /// <summary>种子失败后的重试退避：1 分钟起步、每失败一次翻倍、上限 30 分钟，成功后复位。
    /// internal 可写仅供测试收紧（测试基类在 Dispose 时还原）。</summary>
    internal static TimeSpan SeedBackoffFloor = TimeSpan.FromMinutes(1);
    internal static TimeSpan SeedBackoffCeiling = TimeSpan.FromMinutes(30);

    /// <summary>监视循环连续这么多轮连不上本机 MySQL 才把状态置 Error（单次瞬断保持旧状态）。</summary>
    internal const int MonitorFailureThreshold = 3;

    /// <summary>对端「复制指向本机但不健康」要连续这么多轮 reconcile（每轮 ≥60s）观测到才重种子。</summary>
    internal const int PeerUnhealthyConfirmations = 2;

    /// <summary>孤儿清理阈值：备侧种子目录里超过这个天数仍未被消费的种子、主侧临时目录里崩溃残留的 dump。</summary>
    internal static readonly TimeSpan StaleArtifactAge = TimeSpan.FromDays(7);
    internal static readonly TimeSpan StaleTempDumpAge = TimeSpan.FromHours(24);

    internal static TimeSpan SeedBackoff(int consecutiveFailures)
    {
        if (consecutiveFailures <= 1) return SeedBackoffFloor;
        var shifted = SeedBackoffFloor.Ticks << Math.Min(consecutiveFailures - 1, 12);
        var delay = TimeSpan.FromTicks(shifted);
        return delay > SeedBackoffCeiling ? SeedBackoffCeiling : delay;
    }

    private readonly Dictionary<string, JobState> _states = new();
    private readonly object _lock = new();

    // ---- 状态存取 ----

    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_lock)
            return _states.TryGetValue(jobId, out var st) ? Clone(st.Status) : new SyncJobStatus { JobId = jobId };
    }

    private static SyncJobStatus Clone(SyncJobStatus s) => new()
    {
        JobId = s.JobId,
        State = s.State,
        Lag = s.Lag,
        LastError = s.LastError,
        LastSyncUtc = s.LastSyncUtc,
        InitialSyncDone = s.InitialSyncDone,
        LagSeconds = s.LagSeconds,
    };

    private JobState StateFor(string jobId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(jobId, out var st))
            {
                st = new JobState { Status = new SyncJobStatus { JobId = jobId, State = "Idle" } };
                // 服务重启恢复持久化标记（否则每次重启重做 mysqldump 全量种子）
                st.Status.InitialSyncDone = NodeStateStore.GetInitialSyncDone(jobId);
                st.ForceResync = File.Exists(ResyncMarkerPath(jobId));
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
            st.Status.Lag = lag ?? "";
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
        EventSink.Error(err); // 引擎只记录返回值所属的自身视角日志；Provider 侧失败留痕走事件桥（e2e 实测 B 侧曾完全静默）
        return err;
    }

    /// <summary>初始全量完成：内存标记 + NodeStateStore 落盘（引擎 60s reconcile 与进程重启恢复都以落盘值为准）。
    /// 就绪信号另由副本观测给出（见 ApplyReplicaObservation），这里不动它。</summary>
    private void MarkInitialSyncDone(JobState st, string jobId)
    {
        lock (_lock) st.Status.InitialSyncDone = true;
        NodeStateStore.SetInitialSyncDone(jobId, true);
    }

    /// <summary>已完成标记回撤（内存 + 落盘）：本机需要重新种子时调用，主侧 reconcile 据此重推。</summary>
    private void ClearInitialSyncDone(JobState st, string jobId)
    {
        lock (_lock) st.Status.InitialSyncDone = false;
        NodeStateStore.SetInitialSyncDone(jobId, false);
    }

    /// <summary>接管前置校验：备角色下，本机复制必须真实在跑过（IO 与 SQL 线程都运行且无错误的观测），
    /// 且不处于「数据分叉待裁决」。判据用「本侧观测」而非 InitialSyncDone 标记——标记在主侧推送种子时
    /// 也会置位（视角是「对端已收」），方向翻转后本机若尚未重新挂载，标记仍是旧值。</summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock) return ReadinessReason(st.Role, st.ReplicaAttachedUtc is not null && st.HoldReason is null);
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；不触 DB，纯判定逻辑
    internal static string? ReadinessReason(NodeRole role, bool replicaAttached) =>
        role == NodeRole.Primary ? null // 主库自身即数据源
        : replicaAttached ? null
        : "MySQL 副本尚未在本机真实运行（初始种子未完成导入，或方向翻转后未重新指向新主，或数据分叉待人工裁决）——升主将以空库/陈旧库对外服务";

    // ---- 文件位置（种子/标记/基线）----

    /// <summary>配置根目录：沿用 ConfigStore 对 HOTHA_CONFIG_DIR 的解析（缺省 %ProgramData%\HotHA）。
    /// 种子目录挂在它下面，测试/便携部署与真实目录互不沾染。</summary>
    private static string ConfigRoot()
    {
        var dir = Path.GetDirectoryName(ConfigStore.DefaultPath);
        return string.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir!;
    }

    /// <summary>种子目录约定（两节点一致的绝对路径）：配置根目录下 mysql-seed。主侧推送的目标路径按
    /// 本机解析出的同名路径给出——两节点配置根目录不同的部署（如单机双进程各设 HOTHA_CONFIG_DIR）
    /// 推送路径与备侧查找路径会不一致。</summary>
    private static string SeedDir() => Path.Combine(ConfigRoot(), "mysql-seed");

    /// <summary>主侧导出用的本机暂存目录：任务 Settings["SeedTempDir"]，未配置时为系统临时目录下的固定子目录
    ///（系统盘不够大时在任务里指到数据盘）。与推送目标分开：单机双进程拓扑下两者是同一物理文件，
    /// 同名同目录时推送后删本机暂存会把种子一起删掉（e2e 实测种子被自删）。</summary>
    private static string LocalTempDir(MySqlJobSettings s) =>
        string.IsNullOrWhiteSpace(s.SeedTempDir) ? Path.Combine(Path.GetTempPath(), "hotha-mysql-seed") : s.SeedTempDir!;

    /// <summary>任务 ID 进文件名前过一遍白名单：ID 来自配置，带路径分隔符会写出种子目录。</summary>
    internal static string FilePart(string jobId) =>
        new string((jobId ?? "").Select(c => c < 0x80 && (char.IsLetterOrDigit(c) || c == '-' || c == '_') ? c : '_').ToArray());

    internal static string SeedFileName(string jobId) => $"seed-{FilePart(jobId)}.sql";
    private static string UsersFileName(string jobId) => $"seed-{FilePart(jobId)}.users.sql";
    private static string HoldMarkerName(string jobId) => $"hold-{FilePart(jobId)}.pending";

    /// <summary>强制种子的「提交」标记：主侧完全镜像路径在种子推送成功之后才推它（半途失败的推送不会留下标记）。
    /// 备侧见到它与种子同在，即知这份种子是人工裁决（放弃本机数据）的执行：不做分叉预检、待裁决也照常导入；
    /// 导入成功后删除。主侧下次完全镜像会重新推送。</summary>
    private static string ForceMarkerName(string jobId) => $"force-{FilePart(jobId)}.pending";
    private static string ResyncMarkerPath(string jobId) => Path.Combine(SeedDir(), $"resync-{FilePart(jobId)}.pending");
    private static string GtidBaselinePath(string jobId) => Path.Combine(ConfigRoot(), $"mysql-gtid-baseline-{FilePart(jobId)}.txt");

    private static string HoldMarkerPath(string jobId) => Path.Combine(SeedDir(), HoldMarkerName(jobId));
    private static string ForceMarkerPath(string jobId) => Path.Combine(SeedDir(), ForceMarkerName(jobId));

    /// <summary>写标记文件：首行是写入时刻，其后是调用方给的行（待裁决标记存类型、新主地址与原因，
    /// 服务重启后据此原样恢复待裁决状态）。落不了盘时内存态仍在，仅本进程内有效。</summary>
    private static void WriteMarker(string path, params string[] lines)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Join(Environment.NewLine, new[] { DateTime.UtcNow.ToString("O") }.Concat(lines)) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EventSink.Warn($"标记文件写入失败（{Path.GetFileName(path)}）: {ex.Message}");
        }
    }

    /// <summary>读标记文件里调用方写入的行（首行是时刻，跳过）；文件不存在或读不出返回 null。</summary>
    private static List<string>? ReadMarkerLines(string path)
    {
        try { return File.Exists(path) ? File.ReadAllLines(path).Skip(1).ToList() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 清理尽力而为 */ }
    }

    /// <summary>孤儿清理：目录下匹配前缀且最后写入早于 maxAge 的文件删除。种子重试期间文件会不断被读写，
    /// 不会被误判；真正的孤儿（任务已删除/长期无人消费/进程被杀后的残留）超过阈值才清。</summary>
    internal static int SweepStaleFiles(string dir, string[] prefixes, TimeSpan maxAge, DateTime? nowUtc = null)
    {
        var deleted = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            var now = nowUtc ?? DateTime.UtcNow;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(f);
                if (!prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                if (now - File.GetLastWriteTimeUtc(f) < maxAge) continue;
                DeleteQuietly(f);
                deleted++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 目录不可读：下轮再清 */ }
        return deleted;
    }

    // ---- 校验（只读探测 + 幂等的复制账号补建；不写任务状态）----

    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
    {
        var s = MySqlJobSettings.From(job.Settings);
        if (string.IsNullOrWhiteSpace(s.User) || string.IsNullOrEmpty(s.Password))
            return "请填写复制账号 User 与 Password（两节点共用的复制连接账号）";
        // 端口写错（如 33O6）静默回退 3306 会连到别的实例上，后面的校验全部在错误的实例上做
        if (MySqlJobSettings.ValidatePorts(job.Settings) is { } portErr) return portErr;
        try { return ValidateCoreAsync(s, job.Id, onPrimary).GetAwaiter().GetResult(); }
        catch (MySqlException ex) { return $"校验失败: {DescribeMySqlError(ex)}"; }
        catch (Exception ex) { return $"校验失败: {ex.Message}"; }
    }

    private static int RemainingSeconds(DateTime deadline)
    {
        var left = (deadline - DateTime.UtcNow).TotalSeconds;
        return left < 1 ? 1 : (int)Math.Min(left, 10);
    }

    /// <summary>校验主体，整段受 ValidateBudget 约束：每一步的连接超时取「剩余预算」与该步上限的较小值，
    /// 实例停机（连接超时而非拒绝）时整段在预算内返回，而不是 10s+5s+10s×2 串行累加。</summary>
    private async Task<string?> ValidateCoreAsync(MySqlJobSettings s, string jobId, bool onPrimary)
    {
        var deadline = DateTime.UtcNow + ValidateBudget;
        MySqlAdminClient a;
        try
        {
            a = await MySqlAdminClient.OpenAsync(s.Host, s.Port, s.AdminUser, s.RootPassword, CancellationToken.None, RemainingSeconds(deadline));
        }
        catch (MySqlException ex)
        {
            return $"无法连接本机 MySQL {s.Host}:{s.Port}（{DescribeMySqlError(ex)}）。请检查 Host/Port 与管理员密码（RootPassword）";
        }
        catch (FormatException fe)
        {
            return fe.Message;
        }

        try
        {
            var result = await ValidateConnectedAsync(a, s, jobId, onPrimary, deadline);
            // 备角色的任务无论校验是否通过，本机实例都应是只读副本：校验不过的任务 StartAsync 永不执行，
            // 若不在这一步收敛，副本会一直可写（MySQL 重启后到 HotHA 启动任务之间也是）。
            // 这里只碰数据库实例，不写 Provider 的任务状态；任务正在跑（含导入种子）时不插手——
            // 导入中途被置只读会 1290 失败，已启动的任务自有备角色的只读流程
            if (!onPrimary) await ConvergeStandbyReadOnlyOnValidationAsync(a, s, jobId);
            return result;
        }
        catch (MySqlException ex)
        {
            return $"校验失败: {DescribeMySqlError(ex)}";
        }
        catch (Exception ex)
        {
            return $"校验失败: {ex.Message}";
        }
        finally
        {
            await a.DisposeAsync();
        }
    }

    /// <summary>校验阶段把本机实例收敛为只读（运行时值 + 尽力写 my.ini）。失败静默：校验结果已另有结论。</summary>
    private async Task ConvergeStandbyReadOnlyOnValidationAsync(MySqlAdminClient a, MySqlJobSettings s, string jobId)
    {
        var st = StateFor(jobId);
        bool running;
        lock (_lock) running = st.MonitorCts is not null || st.Status.State == "Syncing";
        if (running) return;
        try
        {
            await a.ExecuteAsync(SqlText.SetReadOnly(true), CancellationToken.None);
            PersistStandbyReadOnlyAsync(a, s, CancellationToken.None);
        }
        catch (MySqlException) { /* 只读收敛失败：StartAsync / 监视循环会再收敛，并在状态里暴露 */ }
    }

    /// <summary>校验主体（管理员连接已建立）。返回 null=通过。</summary>
    private static async Task<string?> ValidateConnectedAsync(
        MySqlAdminClient a, MySqlJobSettings s, string jobId, bool onPrimary, DateTime deadline)
    {
        {
            // 1) 版本
            if (!a.Version.IsSupported)
                return $"本机 MySQL 版本 {a.Version} 不在受支持范围（5.7 / 8.x）";

            // 2) binlog（复制的硬前提）
            var logBin = await a.GetVariableAsync("log_bin", CancellationToken.None);
            if (!string.Equals(logBin, "ON", StringComparison.OrdinalIgnoreCase))
                return "本机 MySQL 未开启二进制日志（log_bin=OFF）。请在 my.ini 的 [mysqld] 段设置 log-bin=binlog 与 gtid_mode=ON、enforce-gtid-consistency=ON（server-id 两机各不相同）后重启 MySQL 再试";

            // 3) server_id 两机不同：比对两台实例的实际运行值；连不上对端时按任务里登记的 PeerServerId 兜底。
            //    两台都是安装缺省值 1 时不在这里拒绝（MySQL Installer 的默认 my.ini 不写 server-id，这是
            //    最常见的初始状态）：放行后由 StartAsync 按各实例的 server_uuid 自动分配并写入 my.ini。
            var localId = await a.GetServerIdAsync(CancellationToken.None);
            uint? peerId = s.PeerServerId;
            try
            {
                var peerSeconds = Math.Min(5, RemainingSeconds(deadline));
                using var peerCts = new CancellationTokenSource(TimeSpan.FromSeconds(peerSeconds));
                var peer = await MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, peerCts.Token, peerSeconds);
                try
                {
                    var actual = await peer.GetServerIdAsync(peerCts.Token);
                    if (actual != 0) peerId = actual;
                }
                finally { await peer.DisposeAsync(); }
            }
            catch { /* 对端未就绪时按登记值比对（安装期常见，不阻断） */ }
            if (peerId is uint pid && localId != 0 && pid == localId && localId != 1)
                return $"两节点 server_id 相同（均为 {localId}）。请在两台机器各自的 my.ini [mysqld] 段设置不同的 server-id 后重启 MySQL"
                    + "（不要在本任务 Settings 里填 ServerId：任务配置两节点共用同一份，会把两机设成同一个值）";

            // 4) 复制账号可连通；连不上时用管理员幂等补建/改密后复测（账号本来可用时不改密——装了口令
            //    策略或口令历史的服务器会拒绝无谓的重复改密，见 EnsureReplicationUserAsync）
            var (userOk, probeErr) = await ReplicaUserLoginWorksAsync(s, RemainingSeconds(deadline), CancellationToken.None);
            if (!userOk)
            {
                await EnsureReplicationUserAsync(a, s, CancellationToken.None);
                var retry = await ReplicaUserLoginWorksAsync(s, RemainingSeconds(deadline), CancellationToken.None);
                if (!retry.Ok)
                    return $"复制账号 {s.User} 无法登录（{probeErr}）。已尝试用管理员自动创建/修正失败，请检查管理员权限或手工执行：CREATE USER '{s.User}'@'%' IDENTIFIED BY '***'; GRANT REPLICATION SLAVE,REPLICATION CLIENT ON *.* TO '{s.User}'@'%'";
            }

            // 5) 初始同步工具（已做过全量则不再强制；主节点要 mysqldump，备节点要 mysql 客户端）。
            //    仅本机实例（127.0.0.1/localhost）预检——远程实例（DB 在容器/NAT/别机，只有 IP+账号+端口）
            //    本机常未装 MySQL 客户端，此时不应阻断建任务；真正需要工具的种子阶段会返回同一指引
            //    并由 60s reconcile 重试兜底。
            if (!NodeStateStore.GetInitialSyncDone(jobId) && IsLocalInstanceHost(s.Host))
            {
                if (onPrimary && MySqlTools.Locate(s.BinDir, "mysqldump") is null)
                    return MissingTool("mysqldump", s.BinDir);
                if (!onPrimary && MySqlTools.Locate(s.BinDir, "mysql") is null)
                    return MissingTool("mysql", s.BinDir);
            }

            return null; // GTID 未开启不阻断：位点模式靠种子坐标挂载
        }
    }

    /// <summary>Host 是否指向本机实例（127.0.0.1/localhost/(local)/./::1）。非本机实例=DB 在容器映射端口
    /// 或别机（只有 IP+账号+端口可达），本机未必装有 MySQL 客户端工具，工具预检应跳过。</summary>
    internal static bool IsLocalInstanceHost(string? host)
    {
        var h = (host ?? "").Trim().TrimStart('[', '(').TrimEnd(']', ')').ToLowerInvariant();
        return h is "" or "." or "local" or "localhost" or "127.0.0.1" or "::1" or "ipv6-localhost";
    }

    private static string MissingTool(string tool, string? binDir) =>
        $"未找到 {tool}(.exe)（当前 BinDir={(string.IsNullOrWhiteSpace(binDir) ? "未设置，PATH 中也没有" : binDir)}）。"
        + "请把 MySQL 安装的 bin 目录填入 Settings[\"BinDir\"]（任务编辑器可点击浏览选择），"
        + "或把 MySQL 客户端 bin 目录加入系统 PATH 后重试";

    private static string DescribeMySqlError(MySqlException ex) => ex.Number switch
    {
        1045 => "账号或密码错误（Access denied）",
        1042 => "主机名解析失败",
        2003 => "无法建立连接（服务未启动或端口/防火墙不通）",
        _ => ex.Message,
    };

    // ---- 复制账号 ----

    /// <summary>复制账号登录探测的测试注入点（生产行恒为 null）：非 null 时不发真实连接，直接返回 (Ok, Err)。</summary>
    internal static Func<CancellationToken, Task<(bool Ok, string Err)>>? LoginProbeOverride;

    /// <summary>用复制账号本人试连（等价于 SELECT 1）。连接超时压到 3s 内——这是「账号可用吗」的快速判定，
    /// 不是管理连接。必须关闭连接池：池里残留的旧物理连接保持着当初认证过的会话，账号随后被删除或改密
    /// 也不会重新认证，复用它会把「已失效的账号」判成可用而跳过补建（真实引擎 e2e 实测）。</summary>
    private static async Task<(bool Ok, string Err)> ReplicaUserLoginWorksAsync(MySqlJobSettings s, int timeoutSeconds, CancellationToken ct)
    {
        var hook = LoginProbeOverride;
        if (hook is not null) return await hook(ct);
        var csb = new MySqlConnectionStringBuilder
        {
            Server = s.Host,
            Port = (uint)s.Port,
            UserID = s.User,
            Password = s.Password,
            ConnectionTimeout = (uint)Math.Max(1, Math.Min(timeoutSeconds, 3)),
            SslMode = MySqlSslMode.Preferred,
            AllowPublicKeyRetrieval = true,
            Pooling = false,
        };
        try
        {
            await using var conn = new MySqlConnection(csb.ConnectionString);
            await conn.OpenAsync(ct);
            return (true, "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex is MySqlException me ? DescribeMySqlError(me) : ex.Message);
        }
    }

    /// <summary>
    /// 确保复制账号存在且口令与配置一致。账号本来能登录时什么都不做：每次启动无条件
    /// ALTER USER … IDENTIFIED BY 在装了 validate_password（弱口令 1819）或 password_history
    /// （同口令重复设置 3638，8.0 实测）的服务器上会让任务恒启动失败，而且平白清掉源库对该账号的
    /// 认证缓存。建号/改密/授权在 sql_log_bin=0 下执行——账号由两机各自保证，不进 binlog；否则备机
    /// 每次启动都会在 gtid_executed 里留下本机 UUID 的事务（8.0 实测 CREATE USER IF NOT EXISTS /
    /// ALTER USER / GRANT / FLUSH PRIVILEGES 各记 1 个），分叉检测会把它们误判成本机写入。
    /// 授权词用 REPLICATION SLAVE（8.0.46 实测）：5.7~8.x 全系如此——8.0.23 的 REPLICA 改名只覆盖复制
    /// 命令 / 状态（CHANGE REPLICATION SOURCE / SHOW REPLICA STATUS 等），并未引入权限别名，
    /// 写 REPLICATION REPLICA 直接 1064 语法错。
    /// 备机处于只读时临时解除（CREATE USER 在 super_read_only 下报 1290），完成后恢复。
    /// 语句含密码，不入日志。
    /// </summary>
    private static async Task EnsureReplicationUserAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct)
    {
        if ((await ReplicaUserLoginWorksAsync(s, 3, ct)).Ok) return;

        var wasReadOnly = false;
        try { wasReadOnly = await admin.IsReadOnlyAsync(ct); }
        catch (MySqlException) { /* 读不到只读状态按非只读处理，建号失败会由后续探测暴露 */ }
        if (wasReadOnly) await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
        try
        {
            await SuppressBinlogAsync(admin, ct);
            var user = SqlText.EscapeLiteral(s.User);
            var pwd = SqlText.EscapeLiteral(s.Password);
            await admin.ExecuteAsync($"CREATE USER IF NOT EXISTS {user}@'%' IDENTIFIED BY {pwd}", ct);
            await admin.ExecuteAsync($"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {user}@'%'", ct);
            await admin.ExecuteAsync("FLUSH PRIVILEGES", ct);
            // 账号早已存在但口令与配置不符：只有这时才改密
            if (!(await ReplicaUserLoginWorksAsync(s, 3, ct)).Ok)
            {
                await admin.ExecuteAsync($"ALTER USER {user}@'%' IDENTIFIED BY {pwd}", ct);
                await admin.ExecuteAsync("FLUSH PRIVILEGES", ct);
            }
        }
        finally
        {
            if (wasReadOnly)
            {
                try { await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); }
                catch (MySqlException) { /* 恢复只读失败会在监视循环暴露 */ }
            }
        }
    }

    /// <summary>让后续会话内语句不写 binlog（需 SUPER/SYSTEM_VARIABLES_ADMIN；无权时按原样执行）。</summary>
    private static async Task SuppressBinlogAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        try { await admin.ExecuteAsync("SET SESSION sql_log_bin=0", ct); }
        catch (MySqlException) { /* 管理员无权改会话变量：语句照常进 binlog */ }
    }

    // ---- 启动 / 停止 ----

    public async Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        lock (_lock) st.Role = role;

        // 崩溃/长期无人消费的残留清理（任务已删或长期离线的孤儿种子、进程被杀留下的临时 dump）
        SweepStaleFiles(SeedDir(), new[] { "seed-", "force-" }, StaleArtifactAge);
        if (role == NodeRole.Primary) SweepStaleFiles(LocalTempDir(s), new[] { "seed-" }, StaleTempDumpAge);

        MySqlAdminClient? admin = null;
        try
        {
            admin = await OpenAdmin(s, ct);
            // 主角色启动必须保证复制线程已停：引擎在 PromoteAsync 失败（如 STOP REPLICA 超时）后仍会调用
            // StartAsync(Primary)，实例一旦解除只读，残留的复制线程会继续回放旧主事件、覆盖新主的写入。
            // 放在 server_id 之前：复制线程在跑时 SET GLOBAL server_id 会被拒绝
            if (role == NodeRole.Primary) await StopAndResetReplicaAsync(admin, ct);
            var sidWarn = await EnsureServerIdAsync(admin, s, ct);
            await EnsureReplicationUserAsync(admin, s, ct); // 账号双端就绪：接管后备机直接可当主

            var notes = new List<string?> { sidWarn };
            if (role == NodeRole.Primary)
            {
                notes.Add(MySqlConfigFile.TryPersistOptions(admin, s.BinDir, ct, ("read_only", null), ("super_read_only", null)));
                lock (_lock)
                {
                    st.HoldReason = null;
                    st.HoldAwaitCheck = false;
                    st.HoldNewPrimaryAddress = null;
                    st.AwaitingReseedReason = null;
                    st.SwitchoverFrozen = false; // 主角色启动即开写：计划内切换的冻结到此为止
                }
                DeleteQuietly(Path.Combine(SeedDir(), HoldMarkerName(job.Id)));
                DeleteQuietly(ForceMarkerPath(job.Id)); // 本机不再是种子的接收方
                try { await admin.ExecuteAsync("SET GLOBAL binlog_format=ROW", ct); }
                catch { /* 5.7 若已锁定格式则沿用现有值，不阻断 */ }
                // 首次升级到本版本时尚无基线：本机已有的全部事务按「已被对端收下或历史遗留」看待。
                // 必须在开放写入之前取——之后的写入是本机作为主的合法产出，要留给分叉检测去比对
                notes.Add(await CaptureBaselineIfMissingAsync(admin, job.Id, ct));
                await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
                SetStatus(st, "CaughtUp", lag: "主库运行中");
            }
            else
            {
                notes.AddRange(await EnterStandbyAsync(job, s, st, admin, ct));
            }
            AppendNotes(st, notes.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList());
            StartMonitor(job.Id, s, role);
        }
        catch (MySqlException ex)
        {
            await HandleStartFailureAsync(job.Id, s, st, role, admin, $"MySQL 任务 {job.Id} 启动失败: {DescribeMySqlError(ex)}");
        }
        catch (Exception ex)
        {
            await HandleStartFailureAsync(job.Id, s, st, role, admin, $"MySQL 任务 {job.Id} 启动失败: {ex.Message}");
        }
        finally
        {
            if (admin is not null) await admin.DisposeAsync();
        }
    }

    /// <summary>启动失败：状态置 Error 并发事件；备角色下把实例收回只读——启动流程里可能已临时解除只读
    /// （建复制账号、导入种子），中途抛异常时不能让副本停在可写。</summary>
    private async Task HandleStartFailureAsync(string jobId, MySqlJobSettings s, JobState st, NodeRole role, MySqlAdminClient? admin, string message)
    {
        SetStatus(st, "Error", message);
        EventSink.Error(message);
        if (role == NodeRole.Standby && admin is not null)
        {
            try { await SetStandbyReadOnlyAsync(admin, CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 收不回只读：状态已是 Error */ }
        }
    }

    /// <summary>备角色启动：种子文件优先；没有种子时按本机现状决定「重新挂载 / 等种子 / 保持待裁决」。
    /// 返回要挂到状态文案的提示（my.ini 持久化失败指引等）。全程不把「复制配置过」当作就绪。</summary>
    private async Task<List<string?>> EnterStandbyAsync(SyncJobDefinition job, MySqlJobSettings s, JobState st, MySqlAdminClient admin, CancellationToken ct)
    {
        var notes = new List<string?>();
        var seedPath = Path.Combine(SeedDir(), SeedFileName(job.Id));
        // 备角色第一件事是只读：重启后归队的旧主在 my.ini 里没有只读项（升主时移除了），从 MySQL 起来到这里
        // 之间实例可写；裁决与种子导入都在只读之下进行（导入自己会临时解除再恢复）
        await SetStandbyReadOnlyAsync(admin, ct);
        // 上个进程周期停在待裁决：先从标记文件恢复（待裁决期间不导入种子、await-check 的自动重试都靠它）
        RestoreHoldFromMarker(st, job.Id);
        if (File.Exists(seedPath))
        {
            // 种子导入自己管理只读与就绪信号；失败时状态/事件已落，监视循环按退避重试
            await HandleSeedFileAsync(st, admin, s, job.Id, ct);
            await SetStandbyReadOnlyAsync(admin, ct);
            return notes;
        }

        var rs = await admin.GetReplicaStatusAsync(ct);
        bool seededBefore;
        lock (_lock) seededBefore = st.Status.InitialSyncDone;

        // 待裁决标记已被人工裁决（新主完全镜像）清除而种子还没到：如实转成等待重种子
        ReconcileHoldMarker(st, job.Id);

        if (st.HoldReason is not null || st.AwaitingReseedReason is not null)
        {
            // 分叉待裁决 / 等待重种子：保持现状（不挂载），状态文案带原因
            ApplyReplicaObservation(st, rs);
        }
        else if (rs is null)
        {
            // 本机当前没有复制配置。全新备机不得直连：只能收到挂载之后的事务，基础数据永远缺（GTID 下重放主库
            // 现存 binlog 还会撞不存在的表），位点模式下没有种子坐标更无从挂起
            if (!seededBefore)
            {
                var reason = "等待主节点推送初始数据（全新备机必须先完成全量种子，不直连）";
                EnterAwaitingReseed(st, job.Id, reason);
                EventSink.Warn($"任务 {job.Id} {reason}");
            }
            else
            {
                // 本机曾持有完整副本：崩溃/重启后以备机身份归队的旧主，或复制配置被清掉的备机。与活体降级走
                // 同一道裁决——旧主归队同样可能带着接管窗口内的本地写入，AUTO_POSITION 直连只会让它们原地滞留
                // 且无人知晓。比对在只读之下进行（上方已置只读），杜绝窗口内的写入
                var reason = await ResolveDemotionAsync(job.Id, s, st, admin, EffectivePeerHost(s), RejoinContext, firstAttempt: true, ct);
                if (reason is null)
                {
                    var after = await admin.GetReplicaStatusAsync(ct);
                    ApplyReplicaObservation(st, after);
                    if (after is { IsHealthy: true })
                    {
                        notes.Add(PersistStandbyReadOnlyAsync(admin, s, ct));
                        EventSink.Info($"任务 {job.Id} 已重新挂载对端 {EffectivePeerHost(s)}（归队前分叉比对通过），追赶中");
                    }
                }
                else
                {
                    bool held;
                    lock (_lock) held = st.HoldReason is not null;
                    if (!held)
                    {
                        // 比对通过、挂载本身失败（认证/握手）：与此前一致，转入等待全量种子——主侧探测到「指向本机
                        // 但不健康」持续两轮即重推，备侧导入时重新 CHANGE
                        var waiting = $"等待主节点推送全量种子（直连未成功：{reason}）";
                        EnterAwaitingReseed(st, job.Id, waiting);
                        EventSink.Warn($"任务 {job.Id} {waiting}");
                    }
                }
            }
        }
        else
        {
            // 已配置复制：确保线程在跑（幂等）。健康 = 本机持有完整副本，回置已完成标记
            //（await-check 自动重挂过的节点标记已清，不回置会被当成「从未种子过」）
            if (!rs.Value.IoRunning || !rs.Value.SqlRunning)
                await admin.ExecuteWithFallbackAsync(SqlText.StartReplica(admin.Version), SqlText.StartReplicaAlt(admin.Version), ct);
            var after = await admin.GetReplicaStatusAsync(ct);
            ApplyReplicaObservation(st, after);
            if (after is { IsHealthy: true }) MarkInitialSyncDone(st, job.Id);
            notes.Add(PersistStandbyReadOnlyAsync(admin, s, ct));
        }

        await SetStandbyReadOnlyAsync(admin, ct);
        return notes;
    }

    private void AppendNotes(JobState st, List<string> notes)
    {
        if (notes.Count == 0) return;
        lock (_lock)
        {
            var extra = string.Join("；", notes);
            st.Status.Lag = st.Status.Lag.Length == 0 ? $"注意：{extra}" : $"{st.Status.Lag}（注意：{extra}）";
        }
    }

    public Task StopAsync(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock)
        {
            st.MonitorCts?.Cancel(); // 不 STOP REPLICA：复制线程续追日志，下次启动无缝续传
            st.MonitorCts = null;
            if (st.Status.State != "Error") st.Status.State = "Paused";
        }
        return Task.CompletedTask;
    }

    /// <summary>进入「等待对端推送全量种子」：已完成标记回撤（主侧 reconcile 据此重种子），就绪信号清除，
    /// 状态 Idle（不是 CaughtUp）并带原因文案。</summary>
    private void EnterAwaitingReseed(JobState st, string jobId, string reason)
    {
        lock (_lock)
        {
            st.AwaitingReseedReason = reason;
            st.ReplicaAttachedUtc = null;
            st.Status.State = "Idle";
            st.Status.Lag = reason;
            st.Status.LastError = null;
        }
        ClearInitialSyncDone(st, jobId);
    }

    private void ClearAwaitingReseed(JobState st)
    {
        lock (_lock) st.AwaitingReseedReason = null;
    }

    /// <summary>备库收敛为只读（super_read_only+read_only）；失败不阻断——由监视循环在状态里暴露。</summary>
    private static async Task SetStandbyReadOnlyAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        try { await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); }
        catch (MySqlException) { /* 连接已断等场景：任务状态机仍按流程收敛 */ }
    }

    /// <summary>备机就位后把只读写进 my.ini：运行期的 SET GLOBAL 在 MySQL 重启后失效，实例起来到 HotHA
    /// 启动任务之间副本可写（脑裂窗口内误连备机的写入就是数据分叉）。返回 null=已写/本就一致；
    /// 非空=持久化失败的中文指引（挂到状态文案，不阻断）。</summary>
    private static string? PersistStandbyReadOnlyAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct) =>
        MySqlConfigFile.TryPersistOptions(admin, s.BinDir, ct, ("read_only", "ON"), ("super_read_only", "ON"));
}


