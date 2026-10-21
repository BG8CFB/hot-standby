using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// PostgreSQL 流复制托管 Provider（10~17，patroni/repmgr 同款内核机制）。
/// 主侧：幂等建物理复制槽 + pg_basebackup 种子推对端 + 每 2s 刷 pg_stat_replication。
/// 备侧：检测种子命令文件（hotha-restore.json）执行数据目录恢复
///       （sc stop → 旧 data 改名 data.hotha-bak-时间戳 → 拷入种子 → standby.signal/recovery.conf + primary_conninfo → sc start），
///       之后 PG 自身维持流复制，本模块只监控。
/// CatchUp：对端(主) pg_current_wal_lsn() vs 本机(备) pg_last_wal_replay_lsn()，差=0 即追平；
///       对端不可达（故障接管场景）时回退本机 received vs replay 收敛判定。
/// Promote：pg_is_in_recovery()=false 直接成功（幂等）；PG12+ SELECT pg_promote()，10/11 pg_ctl promote。
/// Demote：pg_rewind 指向新主（要求 wal_log_hints=on 或 initdb checksums；失败回退=标记 InitialSyncDone=false 等重种子）
///       → 重建 standby 标识 + primary_conninfo 指向新主。
/// 安全约束：密码只进连接串与 PGPASSWORD 环境变量，绝不写入日志/状态/异常消息。
/// </summary>
public sealed class PostgreSqlSyncProvider : ISyncProvider, Ha.Core.Contracts.IPeerReplicaProbe,
    Ha.Core.Contracts.IReplicaLagProbe
{
    public string Id => "postgresql";
    public string DisplayName => "PostgreSQL 数据同步";
    public IReadOnlyList<string> SupportedVersions => new[] { "10", "11", "12", "13", "14", "15", "16", "17" };

    private const string RestoreCmdFile = "hotha-restore.json";
    private const int BaseBackupTimeoutSec = 4 * 3600;

    private sealed class JobState
    {
        public SyncJobStatus Status = new() { State = "Idle" };
        public NodeRole Role = NodeRole.Unknown;
        public CancellationTokenSource? MonitorCts;
        /// <summary>上次滞后告警时间（限频用，防 2s 监视周期刷屏）。</summary>
        public DateTime LastLagWarnUtc = DateTime.MinValue;
        /// <summary>上次持续错误上报时间（限频 5 分钟）。</summary>
        public DateTime LastErrorEmitUtc = DateTime.MinValue;
        /// <summary>备侧种子恢复重试节流（30s），与 MySQL 模块同款。</summary>
        public DateTime LastSeedImportUtc = DateTime.MinValue;
        /// <summary>初始全量进行中标志：去重并发调用（引擎 reconcile + 运行时构建）。</summary>
        public bool InitialSyncRunning;
    }

    private readonly Dictionary<string, JobState> _states = new();
    private readonly object _lock = new();

    /// <summary>告警类事件（滞后 Warn / 持续错误 Error）的最小上报间隔：源头限频，防监视循环每 2s 刷屏。</summary>
    private static readonly TimeSpan EventEmitInterval = TimeSpan.FromMinutes(5);

    // ---- 状态存取（与 MySQL Provider 同款模式）----

    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_lock)
            return _states.TryGetValue(jobId, out var st) ? Clone(st.Status) : new SyncJobStatus { JobId = jobId };
    }

    /// <summary>接管前置校验：PG 的 InitialSyncDone 是本节点视角（备侧种子恢复完成/主侧种子推送完成均置位；
    /// pg_rewind 失败回置 false 等重种子）——备角色下标记为 true 即本机持有完整副本，可直接判据。</summary>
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
                // 服务重启恢复持久化标记（P0 修复：否则每次重启重做 pg_basebackup 全量种子）
                st.Status.InitialSyncDone = Ha.Core.Support.NodeStateStore.GetInitialSyncDone(jobId);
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

    // ---- 种子目录（每任务独立子目录，多任务并存不冲突）----

    /// <summary>备侧消费路径：主侧推送的对端目标目录。固定 ProgramData 约定路径（与 MySQL 模块的
    /// mysql-seed 同款协议）——推送目标由主侧按约定路径字符串解析，真机双节点两机路径一致即命中。
    /// 同机双 Agent（e2e Tier-B）两侧共享此路径：主侧本地暂存另走 %TEMP%（LocalSeedDir），生成/清理
    /// 不波及共享消费路径；「主侧让位成备后消费到对端种子」仅在双主风暴下可能，e2e 放宽判死阈值规避。</summary>
    private static string SeedDir(string jobId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA", "pg-seed", jobId);

    /// <summary>主侧本地暂存目录（%TEMP%）。必须与对端目标目录 SeedDir 分离：
    /// 双 Agent 同机部署（e2e Tier-B）时两路径物理同盘，共用会让主侧生成/清理直接覆写/删除
    /// 正被备侧消费的种子（实测竞态：备侧拷贝撞上主侧重推，FileNotFound；主侧推送后清理直接清空种子）。</summary>
    private static string LocalSeedDir(string jobId) => Path.Combine(
        Path.GetTempPath(), "hotha-pg-seed", jobId);

    // ---- 校验（只读探测，不写状态）----

    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
    {
        var slot = PgSettingKeys.GetSlot(job).Trim();
        var slotErr = PgIdent.Validate(slot, "复制槽名称");
        if (slotErr is not null) return slotErr;
        if (string.IsNullOrWhiteSpace(PgSettingKeys.GetPassword(job)))
            return "请填写 PostgreSQL 密码（两节点共用的管理员/复制账号）";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var admin = OpenAdmin(job, cts.Token).GetAwaiter().GetResult();

            // 1) 版本
            var verText = admin.ExecuteScalarAsync("SELECT version()", cts.Token).GetAwaiter().GetResult() ?? "";
            Console.WriteLine($"[HotHA][postgresql] 本机 {verText}");
            var ver = PgVersion.Parse(verText);
            if (ver is null || !ver.IsSupported)
                return $"本机 PostgreSQL 版本不受支持（{Trunc(verText, 80)}）；本模块支持 10~17（18 待双机实测验证后放开）";

            // 2) wal_level：replica/logical 才能流复制
            var walLevel = (admin.ShowAsync("wal_level", cts.Token).GetAwaiter().GetResult() ?? "").Trim();
            if (!walLevel.Equals("replica", StringComparison.OrdinalIgnoreCase) &&
                !walLevel.Equals("logical", StringComparison.OrdinalIgnoreCase))
                return $"本机 wal_level={walLevel}，必须为 replica 或 logical。"
                    + "请在 postgresql.conf 设置 wal_level=replica（同时建议 max_wal_senders=10、wal_log_hints=on 供降级回切用 pg_rewind），重启 PostgreSQL 后重试";

            // 3) max_wal_senders
            var senders = admin.ShowAsync("max_wal_senders", cts.Token).GetAwaiter().GetResult();
            if (int.TryParse(senders, out var n) && n < 3)
                return $"max_wal_senders={n} 过小（流复制至少占用 2 个发送进程）。请在 postgresql.conf 设置 max_wal_senders=10 后重启 PostgreSQL";

            // 3.5) wal_log_hints 预检（pg_rewind 硬前提，M2 硬性补强）：
            //   PG17 起默认 initdb 开 checksums，17 前无 checksums 时必须 wal_log_hints=on，
            //   否则故障接管后原主无法 rewind 回切、只能全量重种子（RTO 小时级）。不阻断安装，给出中文指引。
            var walLogHints = (admin.ShowAsync("wal_log_hints", cts.Token).GetAwaiter().GetResult() ?? "").Trim().ToLowerInvariant();
            var hasChecksums = HasDataChecksums(admin, cts.Token);
            if (walLogHints != "on" && !hasChecksums)
                // 经 EventSink 走告警链（审计缺陷 C16）：ValidateSettings 由 SyncProviderHost 在 Agent
                // 服务进程内调用，直写 Console 服务态不可见；该警告影响回切 RTO，属应被告知的操作风险
                //（消息含「接管」关键词，WARN 级可过 Alerter 级别门）
                EventSink.Warn("wal_log_hints=off 且 data checksums 未开启——"
                    + "故障接管后原主将无法 pg_rewind 在线回切（退化为全量重种子，RTO 显著变长）。"
                    + "建议在 postgresql.conf 设置 wal_log_hints=on 后重启 PostgreSQL（或接受回切时重种子的代价）");

            // 3.6) max_slot_wal_keep_size 建议（防复制槽积压 WAL 撑盘，PG13+）
            if (ver.Major >= 13)
            {
                var slotKeep = admin.ShowAsync("max_slot_wal_keep_size", cts.Token).GetAwaiter().GetResult();
                if (int.TryParse(slotKeep, out var mb) && mb < 10240)
                    Console.WriteLine($"[HotHA][postgresql] 提示：max_slot_wal_keep_size={slotKeep}MB 偏小——"
                        + "备机长时间离线时复制槽会保留 WAL，可能撑满磁盘。建议 postgresql.conf 设置 max_slot_wal_keep_size=10240（10GB，按磁盘容量调整）");
            }

            // 4) 对端 TCP 探测（不阻断安装：对端可能尚未就绪，仅提示）
            var peerHost = PgSettingKeys.GetPeerHost(job);
            var peerPort = PgSettingKeys.GetPeerPort(job);
            if (!TcpProbe(peerHost, peerPort, TimeSpan.FromSeconds(3)))
                Console.WriteLine($"[HotHA][postgresql] 提示：对端 {peerHost}:{peerPort} 端口暂不可达（对端未就绪或防火墙拦截，不阻断本机校验）");

            // 5) 工具探测
            var binDir = PgSettingKeys.GetBinDir(job);
            foreach (var tool in new[] { "pg_basebackup", "pg_rewind", "pg_ctl" })
                if (PgTools.Find(tool, binDir) is null)
                    return $"未找到 {tool}.exe。请在任务 Settings[\"binDir\"] 填写 PostgreSQL 的 bin 目录，"
                        + @"例如 C:\Program Files\PostgreSQL\16\bin（或将其加入 PATH）";

            return null;
        }
        catch (NpgsqlException ex)
        {
            return $"无法连接本机 PostgreSQL {PgSettingKeys.GetHost(job)}:{PgSettingKeys.GetPort(job)}（{ex.Message}）。请核对 host/port/user/password";
        }
        catch (Exception ex)
        {
            return $"校验失败: {ex.Message}";
        }
    }

    /// <summary>data checksums 是否开启（pg_rewind 的另一条满足路径；查询失败按未开处理）。</summary>
    private static bool HasDataChecksums(PgAdminClient admin, CancellationToken ct)
    {
        try
        {
            var v = admin.ExecuteScalarAsync("SELECT current_setting('data_checksums')", ct).GetAwaiter().GetResult();
            return string.Equals((v ?? "").Trim(), "on", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TcpProbe(string host, int port, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            using var tcp = new TcpClient();
            // TcpClient 属 BCL 非 Npgsql：net10 轨 ConnectAsync(host, port, ct) 返回 ValueTask，
            // net4x 轨只有无 ct 的 Task 重载，取消语义改由外层 Wait(cts.Token) 兜底
#if NET10_0_OR_GREATER
            var connect = tcp.ConnectAsync(host, port, cts.Token);
            connect.AsTask().Wait(cts.Token);
#else
            tcp.ConnectAsync(host, port).Wait(cts.Token);
#endif
            return true;
        }
        catch { return false; }
    }

    // ---- 初始全量（引擎只在主节点调用）----

    /// <summary>
    /// 全量种子：幂等、可重复调用（引擎 Reconcile 周期重入/对端复活后重入）——
    /// 对端已是备库则跳过（以对端实际状态为准）；否则重建复制槽（幂等）、种子目录删旧重建、
    /// 命令文件整文件覆盖推送、备侧旧 data 目录改名留存后拷入新种子，不残留半成品状态。
    /// 返回错误或 null。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        lock (_lock)
        {
            // 并发去重门（run12 实测）：引擎 reconcile 与运行时构建会同时各调一次，
            // 两个 pg_basebackup 抢同一暂存目录报 File exists
            if (st.InitialSyncRunning) return null;
            st.InitialSyncRunning = true;
        }
        try { return await InitialSyncCoreAsync(job, role, st, ct); }
        finally { lock (_lock) st.InitialSyncRunning = false; }
    }

    private async Task<string?> InitialSyncCoreAsync(SyncJobDefinition job, NodeRole role, JobState st, CancellationToken ct)
    {
        if (role != NodeRole.Primary)
        {
            SetStatus(st, "Idle", lag: "备节点等待主节点推送种子");
            return null; // 备侧导入由 StartAsync 检测命令文件完成
        }

            var transfer = SyncRuntime.Transfer;
            if (transfer is null)
                return Fail(st, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动或处于单机模式）");

            // 对端可达性预检（矩阵实测缺陷）：对端整机/Agent 离线时调用方可能反复触发种子生成，
            // pg_basebackup 每次空转 ~40s CPU/IO；先 ~1s 探一次对端 5391，不可达即快速失败等下拍
            try { await transfer.StatOnPeerAsync("/", ct); }
            catch (Exception ex) { return Fail(st, $"对端传输通道不可达（{Trunc(ex.Message, 120)}），跳过本轮种子生成，等待对端上线"); }

        try
        {
            var s = Settings(job);
            var slot = s.Slot;

            // 0) 幂等跳过：对端已是备库（引擎重启后内存状态丢失，以对端实际状态为准）
            if (await PeerIsStandbyAsync(s, ct))
            {
                lock (_lock) st.Status.InitialSyncDone = true;
                // 跳过路径也落盘（矩阵实测缺陷）：只写内存时主侧 node-state 永远 false，
                // failover 后新主 StateFor 从磁盘重建读到 false，误判自己从未种子
                Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true);
                SetStatus(st, "CaughtUp", lag: "对端已处于流复制状态，跳过全量");
                return null;
            }

            await using (var admin = await OpenAdmin(job, ct))
            {
                await admin.EnsureReplicationSlotAsync(slot, ct); // 幂等：已存在则跳过（--create-slot 交由这里统一处理）
            }

            // 1) pg_basebackup 基础备份到种子目录（密码走 PGPASSWORD；-R 自动写 standby 标识与 primary_conninfo）
            var exe = PgTools.Find("pg_basebackup", s.BinDir);
            if (exe is null)
                return Fail(st, MissingTool("pg_basebackup", s.BinDir));

            var seedDir = LocalSeedDir(job.Id);
            // 旧种子清理带重试：Defender/备份软件瞬时锁会让首删 Access denied（e2e 实测偶发，下轮重试才自愈）
            if (!await TryDeleteDirectoryAsync(seedDir, ct))
                return Fail(st, $"无法清理旧种子暂存目录 {seedDir}（疑似被杀毒/备份软件锁定），请稍后重试或手工删除");
            Directory.CreateDirectory(seedDir);

            SetStatus(st, "Syncing", lag: "正在 pg_basebackup 生成基础备份…");
            var args = PgTools.BaseBackupArgs(s.ToolsHost, s.Port, s.User, seedDir, slot);
            var (code, err) = await PgTools.RunAsync(exe, args, s.Password, ct, BaseBackupTimeoutSec);
            if (code != 0)
                return Fail(st, $"pg_basebackup 失败（退出码 {code}）: {Trunc(err, 400)}");

            // 2) 版本 + data 目录 → 写恢复命令文件（备侧 StartAsync 检测执行）
            string verText;
            await using (var admin = await OpenAdmin(job, ct))
                verText = await admin.ExecuteScalarAsync("SELECT version()", ct) ?? "";
            var ver = PgVersion.Parse(verText) ?? new PgVersion(16, 0);
            var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
            if (dataDir is null)
                return Fail(st, "无法探测本机 data 目录（Windows 服务 binpath 未解析到 -D 参数）。"
                    + "请在任务 Settings[\"dataDir\"] 显式填写，例如 C:\\Program Files\\PostgreSQL\\16\\data");

            var cmd = new RestoreCommand
            {
                JobId = job.Id,
                DataDir = dataDir,
                MajorVersion = ver.Major,
                ServiceName = PgServiceControl.PickService(PgServiceControl.FindServiceNames(), ver),
                // primary_conninfo 不在命令文件里预写（审计：死字段）——备侧 WriteStandbyConfigAsync
                // 按本机 Settings/PeerAddress 现算，主侧预写的地址对备机本来就不一定可达
            };
            await FileCompat.WriteAllTextAsync(Path.Combine(seedDir, RestoreCmdFile), cmd.Serialize(), ct);

            // 3) 种子目录逐文件推对端目标目录（命令文件最后推，保证目录树先就位、备侧不会消费半截种子）
            SetStatus(st, "Syncing", lag: "正在推送种子到备节点…");
            await PushDirectoryAsync(transfer, seedDir, SeedDir(job.Id), RestoreCmdFile, ct);

            lock (_lock) st.Status.InitialSyncDone = true;
            Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true, nameof(NodeRole.Primary)); // 持久化：服务重启不重做全量种子
            SetStatus(st, "CaughtUp", lag: "种子已推送，等待备节点恢复");
            try { Directory.Delete(seedDir, true); } catch { /* 本地暂存清理失败不影响流程 */ }
            return null;
        }
        catch (NpgsqlException ex)
        {
            return Fail(st, $"初始同步失败: {ex.Message}");
        }
        catch (Exception ex)
        {
            return Fail(st, $"初始同步失败: {ex.Message}");
        }
    }

    /// <summary>停止本机 PG 实例：Windows 服务优先；未注册服务（便携版/控制台实例，无 sc 权限或未安装）
    /// 回退 pg_ctl stop -m fast。pg_ctl 对「本就未运行」返回非零（PID 文件缺失），同样视为已达成停止语义。
    /// 返回 null=成功。</summary>
    private static async Task<string?> StopInstanceAsync(PgVersion ver, string? svc, string? binDir, string dataDir)
    {
        if (svc is not null)
        {
            var err = await PgServiceControl.StopAsync(svc);
            if (err is null) return null;
            if (!IsServiceMissing(err)) return err;
        }
        var ctl = PgTools.Find("pg_ctl", binDir);
        if (ctl is null)
            return $"既无 PG Windows 服务（{svc ?? "无"}），也未找到 pg_ctl（BinDir 未配置），无法停止实例";
        var (code, errText) = await PgTools.RunAsync(ctl,
            new[] { "stop", "-D", dataDir, "-m", "fast" }, "", CancellationToken.None, 180, detachOutput: true);
        return code == -1 ? $"pg_ctl stop 失败: {errText}" : null;
    }

    /// <summary>启动本机 PG 实例：Windows 服务优先；未注册服务回退 pg_ctl start -w（就绪探测）。
    /// pg_ctl 走 detach 输出模式——postgres 继承管道写端不关闭，重定向读端会死等 EOF 直到超时
    ///（实测 10min 假超时）；错误详情看 data 目录 server.log。返回 null=成功。</summary>
    private static async Task<string?> StartInstanceAsync(PgVersion ver, string? svc, string? binDir, string dataDir)
    {
        if (svc is not null)
        {
            var err = await PgServiceControl.StartAsync(svc);
            if (err is null) return null;
            if (!IsServiceMissing(err)) return err;
        }
        var ctl = PgTools.Find("pg_ctl", binDir);
        if (ctl is null)
            return $"既无 PG Windows 服务（{svc ?? "无"}），也未找到 pg_ctl（BinDir 未配置），无法启动实例";
        var (code, errText) = await PgTools.RunAsync(ctl,
            new[] { "start", "-D", dataDir, "-l", Path.Combine(dataDir, "server.log"), "-w" },
            "", CancellationToken.None, 180, detachOutput: true);
        return code == 0 ? null : $"pg_ctl start 失败（退出码 {code}），详见 {Path.Combine(dataDir, "server.log")}";
    }

    /// <summary>服务控制报错是否属于「服务不存在」（sc 1060）——是则可转 pg_ctl 便携路径。</summary>
    private static bool IsServiceMissing(string err) =>
        err.Contains("1060") || err.Contains("不存在", StringComparison.Ordinal)
            || err.Contains("not exist", StringComparison.OrdinalIgnoreCase);

    /// <summary>递归推送目录到对端同路径；excludeTop 顶层文件最后推（先建目录树，再落命令文件防半截消费）。</summary>
    private static async Task PushDirectoryAsync(ISyncTransfer t, string srcDir, string remoteDir,
        string excludeTop, CancellationToken ct)
    {
        await t.MkdirOnPeerAsync(remoteDir, ct);
        var last = new List<string>();
        foreach (var f in Directory.GetFiles(srcDir))
        {
            if (Path.GetFileName(f).Equals(excludeTop, StringComparison.OrdinalIgnoreCase)) { last.Add(f); continue; }
            await t.PushToPeerAsync(f, Path.Combine(remoteDir, Path.GetFileName(f)), ct);
        }
        foreach (var d in Directory.GetDirectories(srcDir))
            await PushDirectoryAsync(t, d, Path.Combine(remoteDir, Path.GetFileName(d)), excludeTop, ct);
        foreach (var f in last)
            await t.PushToPeerAsync(f, Path.Combine(remoteDir, Path.GetFileName(f)), ct);
    }

    private static async Task<bool> PeerIsStandbyAsync(Parsed s, CancellationToken ct)
    {
        try
        {
            await using var peer = await OpenAdminAt(s.EffectivePeerHost, s.PeerPortEffective, s.User, s.Password, ct);
            // 必须验证「真实流复制」而非仅 in_recovery（矩阵实测缺陷）：rewind 失败后被写成
            // standby.signal 强行拉起的伪备库 in_recovery=t 但 wal_receiver 空/带错——据此跳过
            // 种子推送会让对端永久停在无有效基线的假 standby 上（守卫随之永久阻断）。
            var inRecovery = await peer.IsInRecoveryAsync(ct);
            if (!string.Equals(inRecovery, "true", StringComparison.OrdinalIgnoreCase)) return false;
            var streaming = await peer.ExecuteScalarAsync(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_wal_receiver WHERE status = 'streaming')", ct);
            return string.Equals(streaming, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>本机 PG 是否为「真实流备」：in_recovery 且 wal_receiver streaming。探测失败=false。</summary>
    private async Task<bool> IsStreamingStandbyLocalAsync(SyncJobDefinition job, CancellationToken ct)
    {
        try
        {
            await using var admin = await OpenAdmin(job, ct);
            if (!string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase))
                return false;
            var v = await admin.ExecuteScalarAsync(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_wal_receiver WHERE status = 'streaming')", ct);
            return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>静默删文件（陈旧种子清理用；失败留待下轮，不影响主流程）。</summary>
    private static void TryDeleteFileQuiet(string path)
    {
        try { File.Delete(path); } catch { /* Defender 瞬时锁：下轮再清 */ }
    }

    /// <summary>
    /// 引擎 reconcile 复核（IPeerReplicaProbe）：本机作为主，对端是否真实挂载副本。
    /// 口径=pg_stat_replication 有备机连入（streaming=健康；startup/catchup=追赶中同样算在册）。
    /// 探测异常一律返回 true——宁可不重种子（备侧还有 rewind 重指等自愈路径），
    /// 也不因瞬时连不上本机库就误触发一次 40s 级的 pg_basebackup 全量推送。
    /// </summary>
    public async Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct)
    {
        try
        {
            await using var admin = await OpenAdmin(job, ct);
            var v = await admin.ExecuteScalarAsync(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_replication WHERE state IN ('streaming','startup','catchup'))", ct);
            return !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    // ---- 启动 / 停止 ----

    public async Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        st.Role = role;
        if (role == NodeRole.Standby)
        {
            var cmdFile = Path.Combine(SeedDir(job.Id), RestoreCmdFile);
            if (File.Exists(cmdFile) && !await IsStreamingStandbyLocalAsync(job, ct))
            {
                SetStatus(st, "Syncing", lag: "发现种子，开始恢复数据目录…");
                // 内联 await（与 MySQL 模块一致）：StartMonitor 在恢复完成后才启动，天然不与监视循环重入
                await RestoreFromSeedAsync(job, st, ct);
            }
            else if (File.Exists(cmdFile))
            {
                // 守护（矩阵实测缺陷）：本机已是健康流备时，陈旧种子命令文件必须清理——
                // 否则下次服务重启 StartAsync 会无条件恢复它，把正在流复制的副本推倒重灌
                TryDeleteFileQuiet(cmdFile);
                EventSink.Info($"任务 {job.Id} 已处于流复制状态，忽略并清理过期的种子命令文件");
            }
            else
            {
                // 首挂重指（Hyper-V 双 VM 矩阵实测缺陷，与 MySQL 首挂直连同族）：本机曾在对端
                // 接管期间离线翻转（未走 Demote），本地是旧主数据目录且无种子文件可等——直接
                // 复用降级机制：pg_rewind 回退时间线并指向对端成为 standby。
                // 【仅限曾种子过的备机】（矩阵实测回归教训）：全新未种子备机与对端无共同时间线，
                // rewind 必败且耗时 60s——期间停掉本机 PG、失败还把标记压回 false，恰好错过
                // 主侧种子的推送窗口（A 在 B 重指进行中被杀 → B 永久未就绪 → 守卫阻断切换）。
                // 未种子备机的正确路径仍是等种子（主侧 reconcile 推送）。
                var seededBefore = false;
                lock (_lock) seededBefore = st.Status.InitialSyncDone;
                var peerHost = PgSettingKeys.GetPeerHost(job);
                var peerPort = PgSettingKeys.GetPeerPort(job);
                var rejoined = false;
                if (seededBefore && peerHost.Length > 0 && TcpProbe(peerHost, peerPort, TimeSpan.FromSeconds(3)))
                {
                    SetStatus(st, "Syncing", lag: "离线翻转后回加入：pg_rewind 重指对端…");
                    var rewindErr = await DemoteAsync(job, peerHost);
                    // 用状态字判别 rewind 结果：成功路径落「Syncing（已指向新主）」；失败路径落
                    // 「Idle（待重种子）」——两条路径 DemoteAsync 都返回 null 且 Role 均为 Standby，
                    // 不能用返回值/角色区分（误判会让 rewind 失败也标记已就绪）
                    lock (_lock) rejoined = rewindErr is null && st.Status.State == "Syncing";
                    if (rejoined)
                    {
                        // rewind 重指成功=本机已持有完整副本（时间线回退到对端，缺失 WAL 由流复制补齐），
                        // 与种子恢复完成同义：必须落 InitialSyncDone，否则接管前置守卫会阻断本机升主
                        lock (_lock) st.Status.InitialSyncDone = true;
                        Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true);
                    }
                }
                if (!rejoined)
                    SetStatus(st, "Idle", lag: "等待主节点推送初始数据");
            }
        }
        else
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = Settings(job);
                    await using var admin = await OpenAdmin(job, ct);
                    await admin.EnsureReplicationSlotAsync(s.Slot, ct); // 幂等建槽
                }
                catch (Exception ex)
                {
                    lock (_lock) st.Status.LastError = $"建槽失败: {ex.Message}";
                }
            }, ct);
            SetStatus(st, "Syncing", lag: "主库运行中");
        }

        StartMonitor(job, st, role);
    }

    public Task StopAsync(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock)
        {
            st.MonitorCts?.Cancel(); // 不 Dispose：监视循环可能仍持有 token（与 MySQL 模块一致的安全模式）
            st.MonitorCts = null;
            if (st.Status.State != "Error") st.Status.State = "Paused";
        }
        return Task.CompletedTask; // 不停服务：流复制续追日志，下次启动无缝衔接
    }

    // ---- 追平 / 提升 / 降级 ----

    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return true; // 主库自身即数据源

        var s = Settings(job);
        var deadline = DateTime.UtcNow + budget;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                string? replay, current;
                await using (var local = await OpenAdmin(job, ct))
                    replay = await local.GetLastWalReplayLsnAsync(ct);

                current = await TryPeerCurrentLsnAsync(s, ct);
                if (current is not null)
                {
                    var diff = Lsn.Diff(current, replay ?? "");
                    if (diff == 0) { SetStatus(st, "CaughtUp"); return true; }
                    SetStatus(st, "Syncing", lag: Lsn.Describe(diff));
                }
                else
                {
                    // 对端（旧主）不可达——故障接管场景：退化为本机已接收 vs 已回放收敛
                    await using var local2 = await OpenAdmin(job, ct);
                    var received = await local2.ExecuteScalarAsync("SELECT pg_last_wal_receive_lsn()", ct);
                    var diff2 = Lsn.Diff(received ?? "", replay ?? "");
                    if (diff2 == 0) { SetStatus(st, "CaughtUp", lag: "已回放全部本地接收的 WAL"); return true; }
                    SetStatus(st, "Syncing", lag: Lsn.Describe(diff2));
                }
                await Task.Delay(500, ct);
            }
            return false;
        }
        catch
        {
            return false; // 追平判定异常按未追平处理，交引擎走可用性优先
        }
    }

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe；patroni maximum_lag_on_failover 对标）。
    /// 判定链（备侧视角，全部本机可算——主死场景不依赖对端）：
    ///  1) pg_last_wal_receive_lsn == pg_last_wal_replay_lsn → 已重放全部已接收 WAL；
    ///     主死前未送达量任何方案不可知（patroni 靠 DCS 最后快照近似）→ 检测不可用（放行）；
    ///  2) 两者不等（存在未重放 WAL）→ 用 now()-pg_last_xact_replay_timestamp() 估滞后秒数
    ///     （安静库时该值虚高，但前置条件「确有未重放 WAL」已排除安静库误报主路径）；
    ///  3) 无回放时间戳且确有未重放 WAL → 确定陈旧（BlockReason）。
    /// </summary>
    public async Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return (null, null); // 主侧自身即数据源
        try
        {
            await using var admin = await OpenAdmin(job, ct);
            var received = await admin.ExecuteScalarAsync("SELECT pg_last_wal_receive_lsn()", ct);
            var replay = await admin.GetLastWalReplayLsnAsync(ct);
            if (string.Equals(received ?? "", replay ?? "", StringComparison.OrdinalIgnoreCase))
                return (null, null);
            var lagText = await admin.ExecuteScalarAsync(
                "SELECT FLOOR(EXTRACT(EPOCH FROM (clock_timestamp() - pg_last_xact_replay_timestamp())))::bigint::text", ct);
            if (long.TryParse(lagText, out var lagSec) && lagSec >= 0)
                return (TimeSpan.FromSeconds(lagSec), null);
            return (null, "存在未重放 WAL 且无回放时间戳可估滞后——副本确定陈旧");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"滞后检测异常: {ex.Message}");
        }
    }

    private static async Task<string?> TryPeerCurrentLsnAsync(Parsed s, CancellationToken ct)
    {
        try
        {
            await using var peer = await OpenAdminAt(s.EffectivePeerHost, s.PeerPortEffective, s.User, s.Password, ct);
            return await peer.GetCurrentWalLsnAsync(ct);
        }
        catch { return null; }
    }

    /// <summary>备升主：pg_is_in_recovery()=false 直接成功（幂等）；否则 PG12+ pg_promote(wait:=true)，10/11 pg_ctl promote。</summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        try
        {
            await using var admin = await OpenAdmin(job, CancellationToken.None);
            var inRecovery = await admin.IsInRecoveryAsync(CancellationToken.None);
            if (!string.Equals(inRecovery, "true", StringComparison.OrdinalIgnoreCase))
            {
                st.Role = NodeRole.Primary;
                SetStatus(st, "CaughtUp", lag: "已是主库（幂等）");
                return null;
            }

            var ver = admin.Version ?? new PgVersion(16, 0);
            if (ver.HasSqlPromote)
            {
                await admin.ExecuteAsync("SELECT pg_promote(wait := true)", CancellationToken.None);
                st.Role = NodeRole.Primary;
                SetStatus(st, "CaughtUp", lag: "已提升为主库");
                return null;
            }

            // PG10/11 回退 pg_ctl promote
            var s = Settings(job);
            var ctl = PgTools.Find("pg_ctl", s.BinDir);
            var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
            if (ctl is null)
                return Fail(st, MissingTool("pg_ctl", s.BinDir));
            if (dataDir is null)
                return Fail(st, "PG10/11 需用 pg_ctl promote 提升但未解析到 data 目录。"
                    + "请运行 sc qc postgresql-x64-<版本> 查看 BINARY_PATH_NAME 中 -D 参数，或直接在任务 Settings[\"dataDir\"] 填写");

            var (code, err) = await PgTools.RunAsync(ctl, PgTools.CtlArgs("promote", dataDir), s.Password, CancellationToken.None);
            if (code != 0)
                return Fail(st, $"pg_ctl promote 失败（退出码 {code}）: {Trunc(err, 300)}");
            st.Role = NodeRole.Primary;
            SetStatus(st, "CaughtUp", lag: "已提升为主库");
            return null;
        }
        catch (Exception ex)
        {
            return Fail(st, $"升主失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 原主降级：pg_rewind 回退时间线到新主 → 重建 standby 标识 + primary_conninfo 指向新主。
    /// pg_rewind 前提：新主 wal_log_hints=on 或 initdb 时开启 checksums——不满足时 rewind 失败，
    /// 回退策略=标记 InitialSyncDone=false 等引擎重新种子（与 SQL Server 模块回切取舍一致；
    /// 代价是回切要全量重灌，换来的是不依赖归档日志、流程确定性高）。
    /// </summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var st = StateFor(job.Id);
        try
        {
            if (string.IsNullOrWhiteSpace(newPrimaryAddress))
                return Fail(st, "降级失败：未提供新主地址");

            var s = Settings(job);
            PgVersion ver;
            await using (var admin = await OpenAdmin(job, CancellationToken.None))
            {
                ver = admin.Version ?? new PgVersion(16, 0);
            }

            var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
            if (dataDir is null)
                return Fail(st, "降级需要 data 目录（pg_rewind -D 目标），未能解析。请运行 sc qc postgresql-* 查看服务 binpath 的 -D 参数，或在任务 Settings[\"dataDir\"] 填写");

            var rewind = PgTools.Find("pg_rewind", s.BinDir);
            if (rewind is null)
                return Fail(st, MissingTool("pg_rewind", s.BinDir));

            var svc = PgServiceControl.PickService(PgServiceControl.FindServiceNames(), ver)
                      ?? PgConnString.GuessServiceName(ver);
            var stopErr = await StopInstanceAsync(ver, svc, s.BinDir, dataDir);
            if (stopErr is not null) return Fail(st, $"降级失败（{stopErr}）");

            var rewindFailed = false;
            try
            {
                // M2 硬性补强：rewind 前备份配置文件——pg_rewind 会用源库（新主）的 postgresql.conf/
                // auto.conf/hba 覆盖本地（含 port 等机器特定项），无备份时人工排障无从回溯。
                BackupConfigsBeforeRewind(dataDir);

                // 密码经 PGPASSWORD；--source-server 不含密码，stderr 不回显密码
                var args = PgTools.RewindArgs(dataDir, newPrimaryAddress.Trim(), s.PeerPortEffective, s.User);
                var (code, err) = await PgTools.RunAsync(rewind, args, s.Password, CancellationToken.None, 1800);
                if (code != 0)
                {
                    lock (_lock) st.Status.InitialSyncDone = false;
                    Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false); // rewind 失败待重种子也要持久化
                    SetStatus(st, "Idle", lag: $"pg_rewind 失败（{Trunc(err, 200)}），已标记待重新种子。"
                        + "常见原因：未开启 wal_log_hints=on 或 data checksums——pg_rewind 至少需要其一；"
                        + "或新主保留的 WAL 已覆盖分叉点。开启后可支持在线回切，否则回切走全量重种子");
                    rewindFailed = true;
                    return null;
                }
            }
            finally
            {
                // rewind 失败时不再伪造 standby（矩阵实测缺陷）：失败的数据目录没有有效基线，
                // 写 standby.signal 强行拉起只会得到 in_recovery=t 但 wal_receiver 空/带错的伪备库——
                // 它会骗过主侧幂等跳过（PeerIsStandby 只看 in_recovery），种子永不推送、守卫永久阻断。
                // 正确路径：保持 PG 停机 + 标记待种子，主侧检测到对端非流复制即推送，备侧恢复后自然起备。
                if (!rewindFailed)
                {
                    try
                    {
                        // rewind 产物只有半套 standby 配置，下面补全后再启动；异常路径也尝试拉起服务防本机 PG 直接消失
                        await WriteStandbyConfigAsync(ver, dataDir, newPrimaryAddress.Trim(), s, CancellationToken.None);
                    }
                    finally
                    {
                        _ = await StartInstanceAsync(ver, svc, s.BinDir, dataDir);
                    }
                }
            }

            st.Role = NodeRole.Standby;
            SetStatus(st, "Syncing", lag: $"已指向新主 {newPrimaryAddress}，追赶中");
            return null;
        }
        catch (Exception ex)
        {
            return Fail(st, $"降级失败: {ex.Message}");
        }
    }

    /// <summary>rewind 前备份三份关键配置到 dataDir\hotha-rewind-bak-{时间}\（已存在同类文件跳过，幂等）。</summary>
    private static void BackupConfigsBeforeRewind(string dataDir)
    {
        try
        {
            var bakDir = Path.Combine(dataDir, "hotha-rewind-bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(bakDir);
            foreach (var f in new[] { "postgresql.conf", "postgresql.auto.conf", "pg_hba.conf" })
            {
                var src = Path.Combine(dataDir, f);
                if (File.Exists(src)) File.Copy(src, Path.Combine(bakDir, f), overwrite: true);
            }
        }
        catch
        {
            // 备份失败不阻断 rewind（主流程继续）；失败明细见日志
        }
    }

    /// <summary>按版本写备用配置：PG12+ standby.signal + postgresql.auto.conf 追加 primary_conninfo；PG10/11 recovery.conf。
    /// 关键实测经验（2026-10-13 双实例验证）：pg_rewind/pg_basebackup 会把「源库的 port」一并拷进 auto.conf——
    /// 本机作为备库时若沿用源 port 会与新主的监听端口冲突（Only one usage of each socket address）。
    /// 因此本方法无条件把 auto.conf 的 port 重写为本机配置端口（Settings.port），primary_conninfo 里的对端端口保持不变。</summary>
    private static async Task WriteStandbyConfigAsync(PgVersion ver, string dataDir, string primaryHost, Parsed s, CancellationToken ct)
    {
        var connInfo = PgConnString.PrimaryConnInfo(primaryHost, s.PeerPortEffective, s.User, s.Password);
        if (ver.UsesStandbySignal)
        {
            await FileCompat.WriteAllTextAsync(Path.Combine(dataDir, "standby.signal"), "", ct);
            var autoConf = Path.Combine(dataDir, "postgresql.auto.conf");
            // 剔除旧行：primary_conninfo（-R/rewind 指向旧主）与 port（源库端口残留），再写入本机正确值
            var lines = File.Exists(autoConf)
                ? (await FileCompat.ReadAllLinesAsync(autoConf, ct))
                    .Where(l => !l.TrimStart().StartsWith("primary_conninfo", StringComparison.OrdinalIgnoreCase)
                             && !l.TrimStart().StartsWith("port", StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : new List<string>();
            lines.Add(connInfo);
            lines.Add($"port = {s.Port}"); // 本机监听端口（与主库可不同）
            await FileCompat.WriteAllLinesAsync(autoConf, lines, ct);
        }
        else
        {
            await FileCompat.WriteAllTextAsync(Path.Combine(dataDir, "recovery.conf"),
                $"{connInfo}\nstandby_mode = 'on'\nport = {s.Port}\n", ct);
        }
    }

    // ---- 备侧种子恢复 ----

    private async Task RestoreFromSeedAsync(SyncJobDefinition job, JobState st, CancellationToken ct)
    {
        try
        {
            var seedDir = SeedDir(job.Id);
            var cmd = RestoreCommand.Deserialize(await FileCompat.ReadAllTextAsync(Path.Combine(seedDir, RestoreCmdFile), ct));
            if (cmd is null || string.IsNullOrWhiteSpace(cmd.DataDir))
            {
                Fail(st, "恢复命令文件（hotha-restore.json）损坏，请重新触发初始同步");
                return;
            }

            var s = Settings(job);
            var ver = new PgVersion(cmd.MajorVersion, 0);

            // data 目录：本机 settings/服务探测优先（主侧记录值仅兜底——两机盘符布局可能不同）
            var dataDir = s.DataDir.Length > 0 ? s.DataDir
                : await ResolveLocalDataDirAsync(ver) ?? cmd.DataDir;

            // 服务名：本机枚举优先，主侧记录值兜底
            var svc = PgServiceControl.PickService(PgServiceControl.FindServiceNames(), ver) ?? cmd.ServiceName;

            SetStatus(st, "Syncing", lag: "停止本机 PostgreSQL…");
            var stopErr = await StopInstanceAsync(ver, svc, s.BinDir, dataDir);
            if (stopErr is not null) { Fail(st, $"种子恢复失败（{stopErr}）"); return; }
            EventSink.Info($"任务 {job.Id} 本机 PostgreSQL 已停止，准备替换数据目录 {dataDir}");

            // 旧 data 目录改名保留（可回退），再拷入种子。名字加冲突后缀：同秒内两次恢复（重入场景）
            // 目录同名时 Directory.Move 会抛 IOException 把整次恢复打断——幂等重入不允许这种假失败
            var backup = dataDir + ".hotha-bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            for (var i = 0; Directory.Exists(backup); i++)
                backup = dataDir + ".hotha-bak-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + i;
            if (Directory.Exists(dataDir)) Directory.Move(dataDir, backup);
            CopyDirectory(seedDir, dataDir, RestoreCmdFile);
            EventSink.Info($"任务 {job.Id} 种子拷贝完成（旧数据目录备份于 {backup}）");

            // primary_conninfo 改指对端（pg_basebackup -R 写的是主侧生成时地址，备机不可达）
            var peerHost = s.EffectivePeerHost;
            await WriteStandbyConfigAsync(ver, dataDir, peerHost, s, ct);

            SetStatus(st, "Syncing", lag: "启动本机 PostgreSQL…");
            var startErr = await StartInstanceAsync(ver, svc, s.BinDir, dataDir);
            if (startErr is not null) { Fail(st, $"种子恢复失败（{startErr}）。data 已备份至 {backup}"); return; }

            // 流复制握手窗口：30s 内确认进入恢复状态
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    await using var admin = await OpenAdmin(job, ct);
                    if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase))
                        break;
                }
                catch { /* 服务尚未就绪，继续等 */ }
                await Task.Delay(1000, ct);
            }

            // 消费完毕：清两端种子（失败不阻断，幂等靠命令文件已删）
            try { File.Delete(Path.Combine(seedDir, RestoreCmdFile)); } catch { /* */ }
            try { if (SyncRuntime.Transfer is { } t) await t.DeleteOnPeerAsync(Path.Combine(seedDir, RestoreCmdFile), ct); } catch { /* */ }
            try { Directory.Delete(seedDir, true); } catch { /* */ }

            lock (_lock) st.Status.InitialSyncDone = true;
            Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true); // 持久化：Agent 重启不重做恢复
            SetStatus(st, "Syncing", lag: $"流复制已建立（旧数据目录备份于 {backup}）");
            EventSink.Info($"任务 {job.Id} 种子恢复完成，standby 流复制已建立");
        }
        catch (Exception ex)
        {
            Fail(st, $"种子恢复失败: {ex.Message}");
        }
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

    private static void CopyDirectory(string src, string dst, string excludeTop)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            if (Path.GetFileName(f).Equals(excludeTop, StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }
        foreach (var d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)), excludeTop);
    }

    // ---- 监控循环（每 2s 刷 Lag/State）----

    private void StartMonitor(SyncJobDefinition job, JobState st, NodeRole role)
    {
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
                            if (role == NodeRole.Standby)
                            {
                                // 种子到达监视（e2e 实测缺陷，与 MySQL 模块同款）：StartAsync 时刻种子未到 →
                                // 主节点随后推送落地本机 SeedDir，在此发现并恢复。30s 节流防失败热循环；
                                // 恢复内联 await 占住循环，进行中不会重入
                                var cmdFile = Path.Combine(SeedDir(job.Id), RestoreCmdFile);
                                bool done;
                                lock (_lock) done = st.Status.InitialSyncDone;
                                var streamingNow = false;
                                if (File.Exists(cmdFile))
                                    streamingNow = await IsStreamingStandbyLocalAsync(job, cts.Token);
                                if (!done && File.Exists(cmdFile) && !streamingNow
                                    && DateTime.UtcNow - st.LastSeedImportUtc >= TimeSpan.FromSeconds(30))
                                {
                                    lock (_lock) st.LastSeedImportUtc = DateTime.UtcNow;
                                    SetStatus(st, "Syncing", lag: "发现种子命令文件，开始恢复数据目录…");
                                    await RestoreFromSeedAsync(job, st, cts.Token);
                                }
                                else if (File.Exists(cmdFile) && streamingNow)
                                {
                                    // 与 StartAsync 同款守护：健康流备不吃陈旧种子（否则推倒重灌），
                                    // 无论标记真假都要清掉，防止下次重启误恢复
                                    TryDeleteFileQuiet(cmdFile);
                                    EventSink.Info($"任务 {job.Id} 已处于流复制状态，忽略并清理过期的种子命令文件");
                                }
                                else
                                    await RefreshStatusAsync(job, st, role, cts.Token);
                            }
                            else
                                await RefreshStatusAsync(job, st, role, cts.Token);
                        }
                        catch { /* 单次刷新失败保持旧状态 */ }
                        // 持续 Error 周期上报放在刷新之外：DB 连不上（刷新必抛被吞）时恰恰是最该报的时刻
                        EmitErrorPeriodically(job, st);
                        try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                catch (OperationCanceledException) { /* 正常停止 */ }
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

    private async Task RefreshStatusAsync(SyncJobDefinition job, JobState st, NodeRole role, CancellationToken ct)
    {
        await using var admin = await OpenAdmin(job, ct);
        var inRecovery = await admin.IsInRecoveryAsync(ct);
        if (string.Equals(inRecovery, "true", StringComparison.OrdinalIgnoreCase))
        {
            // 备侧滞后主口径：now()-pg_last_xact_replay_timestamp()=最后回放事务的提交距现在秒数（NULL=尚无回放事务）。
            // 弃用 pg_stat_wal_receiver.replay_lag 的原因：该视图没有这一列（PG 官方文档 pg_stat_wal_receiver 表，
            // 10~17 全系均无；旧查询每轮必抛 42703 column does not exist）。辅助口径：接收器状态（status 列）+ 回放位点。
            // 取舍：时间差口径在主库长时间空闲时会偏大（与 MySQL Seconds_Behind_Master 同款固有缺陷），
            // 超阈值告警误报时优先确认主库是否空闲，而非怀疑链路。
            var lagSecText = await admin.ExecuteScalarAsync(
                "SELECT FLOOR(EXTRACT(EPOCH FROM (now() - pg_last_xact_replay_timestamp())))::bigint::text", ct);
            var receiver = await admin.QuerySingleRowAsync("SELECT status FROM pg_stat_wal_receiver", ct);
            var replay = await admin.GetLastWalReplayLsnAsync(ct);
            var receiverState = receiver is not null && receiver.TryGetValue("status", out var rs) && rs.Length > 0
                ? rs
                : "接收器未连接";
            int? lagSec = int.TryParse(lagSecText, out var s) ? s : null;

            // 「真实 streaming」= 本机已持有完整副本的唯一事实源（Hyper-V 矩阵实测缺陷）：
            // 备机数据目录可能经种子恢复、rewind 重指、或外部预置（部署脚本 basebackup 直灌）任一路径
            // 成为合法流备——只有前两条会落 InitialSyncDone，外部预置的流备没有种子文件可等、
            // 也没有恢复路径经过，标记永假 → 接管守卫永久阻断。凡 wal_receiver 实际 streaming，
            // 一律视同初始全量完成（主侧 PeerIsStandbyAsync 幂等跳过用的是同一判据，两侧对齐）。
            var markStreaming = false;
            lock (_lock)
            {
                st.Status.State = "Syncing";
                st.Status.Lag = lagSec is not null
                    ? $"回放延迟 {lagSec}s（{receiverState}，回放至 {replay ?? "?"}）"
                    : $"尚无回放事务（{receiverState}，回放至 {replay ?? "?"}）";
                st.Status.LagSeconds = lagSec;
                st.Status.LastError = null;
                if (string.Equals(receiverState, "streaming", StringComparison.OrdinalIgnoreCase)
                    && !st.Status.InitialSyncDone)
                {
                    st.Status.InitialSyncDone = true;
                    markStreaming = true;
                }
            }
            if (markStreaming)
            {
                Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, true);
                EventSink.Info($"任务 {job.Id} 已处于流复制状态，视同初始全量完成");
            }
            EmitLagWarnIfNeeded(job, st);
        }
        else
        {
            // 主侧：pg_stat_replication（replay_lag 列真实存在，10+）有备机连入即已建立；
            // replay_lag 为备端回放延迟 interval（备端空闲时 NULL→LagSeconds 置 null=未知，而非 0，
            // 避免 0 误导读到「已追平」的自动回切判据）
            var row = await admin.QuerySingleRowAsync(
                "SELECT application_name, state, COALESCE(replay_lag::text, '') AS replay_lag,"
                + " COALESCE(FLOOR(EXTRACT(EPOCH FROM replay_lag))::bigint::text, '') AS replay_lag_sec,"
                + " COALESCE(client_addr::text, '') AS client_addr"
                + " FROM pg_stat_replication ORDER BY replay_lag NULLS LAST LIMIT 1", ct);
            lock (_lock)
            {
                if (row is null)
                {
                    st.Status.State = "Syncing";
                    st.Status.Lag = "等待备节点连接";
                    st.Status.LagSeconds = null;
                }
                else
                {
                    st.Status.State = "CaughtUp";
                    var lagText = row.TryGetValue("replay_lag", out var v) && v.Length > 0 ? $"备端延迟 {v}" : "备端已连接";
                    st.Status.Lag = $"{lagText}（{(row.TryGetValue("state", out var stateVal) ? stateVal : "?")}）";
                    st.Status.LagSeconds = row.TryGetValue("replay_lag_sec", out var sec)
                        && int.TryParse(sec, out var secVal) ? secVal : null;
                    st.Status.LastError = null;
                    st.Status.LastSyncUtc = DateTime.UtcNow;
                }
            }
            EmitLagWarnIfNeeded(job, st);
        }
    }

    // ---- 设置解析与连接 ----

    private sealed record Parsed(
        string Host, int Port, string User, string Password, string? BinDir, string Slot,
        string PeerHost, int PeerPort, string DataDir)
    {
        public string EffectivePeerHost =>
            PeerHost.Length > 0 ? PeerHost
            : !string.IsNullOrWhiteSpace(SyncRuntime.PeerAddress) ? SyncRuntime.PeerAddress!.Trim()
            : Host;
        public int PeerPortEffective => PeerPort > 0 ? PeerPort : Port;
        /// <summary>命令行工具用的主机名：localhost 归一 127.0.0.1（规避 ::1 解析差异）。</summary>
        public string ToolsHost => string.Equals(Host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : Host;
    }

    private static Parsed Settings(SyncJobDefinition job) => new(
        PgSettingKeys.GetHost(job).Trim(),
        PgSettingKeys.GetPort(job),
        PgSettingKeys.GetUser(job).Trim(),
        PgSettingKeys.GetPassword(job),
        PgSettingKeys.GetBinDir(job),
        PgSettingKeys.GetSlot(job).Trim().ToLowerInvariant(),
        Ha.Core.Support.SettingsEx.Get(job.Settings, PgSettingKeys.PeerHost).Trim(),
        PgSettingKeys.GetPeerPort(job),
        PgSettingKeys.GetDataDir(job)?.Trim() ?? "");

    private static Task<PgAdminClient> OpenAdmin(SyncJobDefinition job, CancellationToken ct) =>
        OpenAdminAt(PgSettingKeys.GetHost(job), PgSettingKeys.GetPort(job),
            PgSettingKeys.GetUser(job), PgSettingKeys.GetPassword(job), ct);

    private static async Task<PgAdminClient> OpenAdminAt(string host, int port, string user, string password, CancellationToken ct)
    {
        var client = new PgAdminClient(PgConnString.Build(host, port, user, password));
        await client.EnsureOpenAsync(ct);
        try { client.Version = PgVersion.Parse(await client.ExecuteScalarAsync("SELECT version()", ct)); }
        catch { /* 版本解析失败不阻断管理会话 */ }
        return client;
    }

    /// <summary>解析本机 data 目录：枚举 postgresql* 服务 → 匹配版本 → sc qc 解析 -D。</summary>
    private static async Task<string?> ResolveLocalDataDirAsync(PgVersion ver)
    {
        var svc = PgServiceControl.PickService(PgServiceControl.FindServiceNames(), ver);
        if (svc is null) return null;
        return await Task.Run(() => PgServiceControl.ProbeDataDir(svc));
    }

    private static string MissingTool(string tool, string? binDir) =>
        $"未找到 {tool}.exe（当前 binDir={(string.IsNullOrWhiteSpace(binDir) ? "未设置" : binDir)}）。"
        + "请在 Settings[\"binDir\"] 填写 PostgreSQL 的 bin 目录，"
        + @"例如 C:\Program Files\PostgreSQL\16\bin";

    private static string Trunc(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}
