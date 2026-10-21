using System.Net.NetworkInformation;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// MySQL 原生异步复制托管 Provider（5.7 / 8.0 双版本，GTID 优先、binlog 位点回退）。
/// 模型：主备各自守护本机实例（Settings.Host 缺省 localhost:3306），复制连接走对端地址；
/// 主节点 mysqldump 导出 → SyncRuntime.Transfer 推送 → 备节点 mysql 导入 → CHANGE ... TO + START REPLICA。
/// 幂等性：InitialSyncAsync 发现对端已配置复制时跳过全量（引擎重启不重复灌数据）；
/// Promote/Demote 重复调用无副作用。全部方法不抛出，失败返回中文可读错误或记入状态。
/// </summary>
public sealed class MySqlSyncProvider : ISyncProvider, Ha.Core.Contracts.IReplicaLagProbe
{
    public string Id => "mysql";
    public string DisplayName => "MySQL 数据同步";
    public IReadOnlyList<string> SupportedVersions => new[] { "5.7", "8.0" };

    private sealed class JobState
    {
        public SyncJobStatus Status = new() { State = "Idle" };
        public NodeRole Role = NodeRole.Unknown;
        public CancellationTokenSource? MonitorCts;
        public DateTime LastSeedImportUtc = DateTime.MinValue; // 备侧种子导入重试节流（30s）
        /// <summary>本机以备角色观测到复制已挂载（IO/SQL 线程配置在跑）的最近时刻；null=未挂载。
        /// 接管前置校验（ReplicaReady）判据——只在备侧真实观测点更新，Demote/Promote 清除，
        /// 防「从未种子」或「方向翻转后未重新挂载」时空库/陈旧库升主。</summary>
        public DateTime? ReplicaAttachedUtc;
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
        EventSink.Error(err); // 引擎只记录返回值所属的自身视角日志；Provider 侧失败留痕走事件桥（e2e 实测 B 侧曾完全静默）
        return err;
    }

    /// <summary>初始全量完成：内存标记 + NodeStateStore 落盘（引擎 60s reconcile 与进程重启恢复都以落盘值为准）。</summary>
    private void MarkInitialSyncDone(JobState st, string jobId)
    {
        lock (_lock) { st.Status.InitialSyncDone = true; st.ReplicaAttachedUtc = DateTime.UtcNow; }
        Ha.Core.Support.NodeStateStore.SetInitialSyncDone(jobId, true);
    }

    /// <summary>备侧观测到复制已挂载（就绪信号更新；主侧路径也会调用，但 ReplicaReady 只看备角色）。</summary>
    private void NoteReplicaAttached(JobState st)
    {
        lock (_lock) st.ReplicaAttachedUtc = DateTime.UtcNow;
    }

    /// <summary>接管前置校验：备角色下，本机复制必须真实挂载过（种子已导入并挂载，或降级后已重新指向新主）。
    /// 判据用「本侧观测」而非 InitialSyncDone 标记——标记在主侧推送种子时也会置位（视角是「对端已收」），
    /// 方向翻转后本机若尚未重新挂载，标记仍是旧值，据此放行会让陈旧库升主。</summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock) return ReadinessReason(st.Role, st.ReplicaAttachedUtc is not null);
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；不触 DB，纯判定逻辑
    internal static string? ReadinessReason(NodeRole role, bool replicaAttached) =>
        role == NodeRole.Primary ? null // 主库自身即数据源
        : replicaAttached ? null
        : "MySQL 副本尚未在本机挂载（初始种子未完成导入，或方向翻转后未重新指向新主）——升主将以空库/陈旧库对外服务";

    // ---- 校验（只读探测 + 幂等的复制账号补建；不写 Provider 状态）----

    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
    {
        var s = MySqlJobSettings.From(job.Settings);
        if (string.IsNullOrWhiteSpace(s.User) || string.IsNullOrEmpty(s.Password))
            return "请填写复制账号 User 与 Password（两节点共用的复制连接账号）";

        MySqlAdminClient a;
        try
        {
            a = OpenAdmin(s, CancellationToken.None).GetAwaiter().GetResult();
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
            // 1) 版本
            if (!a.Version.IsSupported)
                return $"本机 MySQL 版本 {a.Version} 不在受支持范围（5.7 / 8.x）";

            // 2) binlog（复制的硬前提）
            var logBin = a.GetVariableAsync("log_bin", CancellationToken.None).GetAwaiter().GetResult();
            if (!string.Equals(logBin, "ON", StringComparison.OrdinalIgnoreCase))
                return "本机 MySQL 未开启二进制日志（log_bin=OFF）。请在 my.ini 的 [mysqld] 段设置 log-bin=binlog 与 gtid_mode=ON、enforce-gtid-consistency=ON（server-id 两机各不相同）后重启 MySQL 再试";

            // 3) server_id 两机不同：先比对配置值，再尽力直连对端读实际值
            var localId = a.GetServerIdAsync(CancellationToken.None).GetAwaiter().GetResult();
            uint? peerId = s.PeerServerId;
            try
            {
                using var peerCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var peer = MySqlAdminClient.OpenAsync(EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, peerCts.Token)
                    .GetAwaiter().GetResult();
                try
                {
                    var actual = peer.GetServerIdAsync(peerCts.Token).GetAwaiter().GetResult();
                    if (actual != 0) peerId = actual;
                }
                finally { peer.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            catch { /* 对端未就绪时按配置值比对（安装期常见，不阻断） */ }
            if (peerId is uint pid && localId != 0 && pid == localId)
                return $"两节点 server_id 相同（均为 {localId}）。请在两侧 my.ini 分别设置不同的 server-id（或在本任务 Settings 里填 ServerId / PeerServerId，可各用本机 IP 末段），改完重启 MySQL";

            // 4) 复制账号可连通（SELECT 1 等价）；不存在时用管理员幂等补建后复测
            var userOk = TryProbe(s.User, s.Password, s, out var probeErr);
            if (!userOk)
            {
                EnsureReplicationUserAsync(a, s, CancellationToken.None).GetAwaiter().GetResult();
                if (!TryProbe(s.User, s.Password, s, out _))
                    return $"复制账号 {s.User} 无法登录（{probeErr}）。已尝试用管理员自动创建/修正失败，请检查管理员权限或手工执行：CREATE USER '{s.User}'@'%' IDENTIFIED BY '***'; GRANT REPLICATION SLAVE,REPLICATION CLIENT ON *.* TO '{s.User}'@'%'";
            }

            // 5) 初始同步工具（已做过全量则不再强制；主节点要 mysqldump，备节点要 mysql 客户端）
            if (!GetStatus(job.Id).InitialSyncDone)
            {
                if (onPrimary && MySqlTools.Locate(s.BinDir, "mysqldump") is null)
                    return MissingTool("mysqldump", s.BinDir);
                if (!onPrimary && MySqlTools.Locate(s.BinDir, "mysql") is null)
                    return MissingTool("mysql", s.BinDir);
            }

            return null; // GTID 未开启不阻断：自动回退 binlog 文件+位点模式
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
            a.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private bool TryProbe(string user, string password, MySqlJobSettings s, out string err)
    {
        try
        {
            var probe = MySqlAdminClient.OpenAsync(s.Host, s.Port, user, password, CancellationToken.None).GetAwaiter().GetResult();
            probe.DisposeAsync().AsTask().GetAwaiter().GetResult();
            err = "";
            return true;
        }
        catch (MySqlException ex)
        {
            err = DescribeMySqlError(ex);
            return false;
        }
        catch (Exception ex)
        {
            err = ex.Message;
            return false;
        }
    }

    private static string MissingTool(string tool, string? binDir) =>
        $"未找到 {tool}(.exe)（当前 BinDir={(string.IsNullOrWhiteSpace(binDir) ? "未设置" : binDir)}）。请把 MySQL 安装的 bin 目录填入 Settings[\"BinDir\"]，例如 C:\\Program Files\\MySQL\\MySQL Server 8.0\\bin";

    private static string DescribeMySqlError(MySqlException ex) => ex.Number switch
    {
        1045 => "账号或密码错误（Access denied）",
        1042 => "主机名解析失败",
        2003 => "无法建立连接（服务未启动或端口/防火墙不通）",
        _ => ex.Message,
    };

    // ---- 初始全量（引擎只在主节点调用）----

    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        if (role != NodeRole.Primary)
            return "MySQL 初始同步只应在主节点触发（备节点导入由 StartAsync 自动完成）";

        var transfer = SyncRuntime.Transfer;
        if (transfer is null)
            return Fail(st, "跨节点传输通道未就绪（SyncRuntime.Transfer 为空，引擎尚未启动或处于单机模式）");

        try
        {
            // 幂等跳过：对端已配置复制（引擎重启后内存状态丢失，以 MySQL 实际状态为准）
            if (await PeerReplicationAttachedAsync(s, ct))
            {
                MarkInitialSyncDone(st, job.Id);
                SetStatus(st, "CaughtUp", lag: "备节点复制已配置，跳过全量");
                return null;
            }

            var dump = MySqlTools.Locate(s.BinDir, "mysqldump");
            if (dump is null) return Fail(st, MissingTool("mysqldump", s.BinDir));

            await using var admin = await OpenAdmin(s, ct);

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

            // 导出源放临时目录：推送目标 SeedDir 是双端约定路径，若导出源同名同目录，
            // 推送后删除本机导出源时会波及（单机双进程拓扑下两者是同一物理文件，e2e 实测种子被自删）
            var localDir = Path.Combine(Path.GetTempPath(), "hotha-mysql-seed");
            Directory.CreateDirectory(localDir);
            var localDump = Path.Combine(localDir, SeedFileName(job.Id));

            SetStatus(st, "Syncing", lag: $"正在 mysqldump 导出 {dbs.Count} 个库…" + WarnSuffix(sidWarn));
            var dumpArgs = SqlText.BuildDumpArgs(admin.Version, s.Host, s.Port, s.AdminUser, dbs, localDump);
            var (dumpCode, dumpErr) = await MySqlTools.RunAsync(dump, dumpArgs, s.RootPassword, null, ct);
            if (dumpCode != 0)
                return Fail(st, $"mysqldump 导出失败（退出码 {dumpCode}）: {dumpErr}");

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
                return Fail(st, "种子文件缺少复制坐标（--master-data 注释未找到），无法以文件位点模式挂载");

            var remoteDump = Path.Combine(SeedDir(), SeedFileName(job.Id));
            await transfer.MkdirOnPeerAsync(SeedDir(), ct);
            SetStatus(st, "Syncing", lag: "正在推送种子文件到备节点…");
            await transfer.PushToPeerAsync(localDump, remoteDump, ct);

            // 推送成功即落盘（引擎 60s reconcile 以 NodeStateStore 为准；不落盘会无限重种子，e2e 实测）。
            // 备侧消费失败由其自身种子监视重试兜底（见 StartAsync/监控循环），不依赖主侧重推
            MarkInitialSyncDone(st, job.Id);
            SetStatus(st, "CaughtUp", lag: "种子已推送，等待备节点导入" + WarnSuffix(sidWarn));
            try { File.Delete(localDump); } catch { /* 本地临时文件清理失败不影响流程 */ }
            return null;
        }
        catch (MySqlException ex)
        {
            return Fail(st, $"初始同步失败: {DescribeMySqlError(ex)}");
        }
        catch (Exception ex)
        {
            return Fail(st, $"初始同步失败: {ex.Message}");
        }
    }

    // ---- 启动 / 停止 ----

    public async Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        st.Role = role;
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            // 自愈残留只读：上一运行周期被强杀/断电时实例可能仍挂着 super_read_only，
            // 而启动期需要写（建复制账号/导种子/配复制）；解除开关本身在只读模式下允许执行。
            // 只读收敛移到备侧任务真正就绪之后（下方各路径），否则重启即 Error → 节点 Degraded（bench 实测）。
            await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
            var sidWarn = await EnsureServerIdAsync(admin, s, ct);
            await EnsureReplicationUserAsync(admin, s, ct); // 账号双端就绪：接管后备机直接可当主

            if (role == NodeRole.Primary)
            {
                try { await admin.ExecuteAsync("SET GLOBAL binlog_format=ROW", ct); }
                catch { /* 5.7 若已锁定格式则沿用现有值，不阻断 */ }
                SetStatus(st, "CaughtUp", lag: "主库运行中");
            }
            else
            {
                var configured = await admin.GetReplicaStatusAsync(ct) is not null;

                // 备机种子发现：主节点推送直写本机 SeedDir 约定路径，查本地文件即可
                //（旧实现 stat 对端路径，而主侧推送后即清理，任何拓扑下都永远探测不到——e2e 实测）
                var seedPath = Path.Combine(SeedDir(), SeedFileName(job.Id));
                if (File.Exists(seedPath))
                {
                    SetStatus(st, "Syncing", lag: "发现种子文件，开始导入…");
                    var err = await ImportSeedAndAttachAsync(admin, SyncRuntime.Transfer, s, job.Id, seedPath, ct);
                    if (err is not null)
                    {
                        await SetStandbyReadOnlyAsync(admin, ct);
                        SetStatus(st, "Error", err);
                        EventSink.Error($"任务 {job.Id} 种子导入失败: {err}");
                        StartMonitor(job.Id, s, role); // 监控循环按 30s 节流重试导入
                        return;
                    }
                    MarkInitialSyncDone(st, job.Id);
                }
                else if (!configured)
                {
                    // 首挂直连（Hyper-V 双 VM 矩阵实测缺陷）：本机在对端接管期间离线、回加入时
                    // 从未配置过复制（离线翻转不走 Demote 路径）——GTID 自动定位下直接挂载对端
                    // 即可收敛（缺失事务由对端 binlog 补齐），无需全量种子；而主侧 reconcile 因
                    // InitialSyncDone 标记不重推种子，「等待推送」会成为死锁（守卫永久阻断回切）。
                    // 直连失败（对端未就绪/拓扑分叉）退回原种子等待路径，不改变既有语义。
                    var directErr = await AttachReplicationAsync(admin, s, EffectivePeerHost(s), ct);
                    if (directErr is null)
                        directErr = await WaitReplicaIoAsync(admin, TimeSpan.FromSeconds(15), ct); // 握手窗：START 成功≠线程活着
                    if (directErr is null)
                    {
                        MarkInitialSyncDone(st, job.Id);
                        NoteReplicaAttached(st);
                        EventSink.Info($"任务 {job.Id} 首挂直连成功：已按 GTID 挂载对端 {EffectivePeerHost(s)}，追赶中");
                    }
                    else
                    {
                        EventSink.Warn($"任务 {job.Id} 首挂直连失败（{directErr}），退回等待主节点推送种子");
                        await SetStandbyReadOnlyAsync(admin, ct); // 等待种子期间保持只读
                        SetStatus(st, "Idle", lag: "等待主节点推送初始数据");
                        StartMonitor(job.Id, s, role); // 监控循环负责发现随后到达的种子
                        return;
                    }
                }
                else
                {
                    // 已配置复制：确保线程在跑（幂等）
                    var cur = await admin.GetReplicaStatusAsync(ct);
                    if (cur is not null && (!cur.Value.IoRunning || !cur.Value.SqlRunning))
                        await admin.ExecuteWithFallbackAsync(
                            SqlText.StartReplica(admin.Version), SqlText.StartReplicaAlt(admin.Version), ct);
                    MarkInitialSyncDone(st, job.Id);
                }

                await RefreshReplicaStatus(st, admin, ct);
                await SetStandbyReadOnlyAsync(admin, ct); // 备库运行态只读（复制命令不受其影响）
            }

            // server_id 持久化失败：不阻断启动（运行时值已生效），但把指引挂到 Lag 文案供 GUI/日志可见
            if (sidWarn is not null)
                lock (_lock)
                    st.Status.Lag = st.Status.Lag.Length == 0 ? $"注意：{sidWarn}" : $"{st.Status.Lag}（注意：{sidWarn}）";

            StartMonitor(job.Id, s, role);
        }
        catch (MySqlException ex)
        {
            var msg = $"MySQL 任务 {job.Id} 启动失败: {DescribeMySqlError(ex)}";
            SetStatus(st, "Error", msg);
            EventSink.Error(msg);
        }
        catch (Exception ex)
        {
            var msg = $"MySQL 任务 {job.Id} 启动失败: {ex.Message}";
            SetStatus(st, "Error", msg);
            EventSink.Error(msg);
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

    // ---- 追平 / 提升 / 降级 ----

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
                var status = await admin.GetReplicaStatusAsync(ct);
                if (status is not null) NoteReplicaAttached(st); // 接管前追平窗口也是就绪观测点
                if (SqlText.IsCaughtUp(status))
                {
                    SetStatus(st, "CaughtUp");
                    return true;
                }
                if (status is not null && (!status.Value.IoRunning || !status.Value.SqlRunning) && status.Value.HasError)
                    return false; // 复制线程带错停止：等不出结果，交引擎走可用性优先
                SetStatus(st, "Syncing", lag: SqlText.DescribeLag(status));
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 接管数据新鲜度门控（IReplicaLagProbe；patroni maximum_lag_on_failover 对标）。
    /// 判定链（备侧视角，三值语义见接口注释）：
    ///  1) Seconds_Behind_Master 有值 → 直接作为滞后秒数（引擎比阈值）；
    ///  2) SBM=NULL 且复制线程带错/停止 → 确定陈旧（BlockReason）——线程停摆时滞后无法量化但只会更大；
    ///  3) SBM=NULL 且线程在跑 → GTID 差集（Retrieved-Executed）>0 = 已接收未重放，确定陈旧；
    ///  4) 差集=0 → 已重放全部已接收事务，主死前未送达量任何方案不可知 → 检测不可用（放行）。
    /// </summary>
    public async Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return (null, null); // 主侧自身即数据源，无副本滞后概念
        var s = MySqlJobSettings.From(job.Settings);
        try
        {
            await using var admin = await OpenAdmin(s, ct);
            var rs = await admin.GetReplicaStatusAsync(ct);
            if (rs is null) return (null, null); // 未配置复制：ReplicaReady 已按就绪信号阻断，此处不叠加
            if (rs.Value.SecondsBehind is long sbm) return (TimeSpan.FromSeconds(sbm), null);
            if (rs.Value.HasError || !rs.Value.IoRunning || !rs.Value.SqlRunning)
                return (null, $"复制线程异常停止: {SqlText.DescribeLag(rs)}——副本确定陈旧");
            var retrieved = SqlText.CountGtidTransactions(rs.Value.GtidRetrieved);
            var executed = SqlText.CountGtidTransactions(rs.Value.GtidExecuted);
            if (retrieved > executed)
                return (null, $"存在 {retrieved - executed} 个已接收未重放事务（GTID 差集）——副本确定陈旧");
            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"滞后检测异常: {ex.Message}");
        }
    }

    /// <summary>备升主：停复制 → 清复制元数据 → 开写。幂等（未配置复制时停/复位步骤跳过）。</summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        try
        {
            await using var admin = await OpenAdmin(s, CancellationToken.None);
            if (await admin.GetReplicaStatusAsync(CancellationToken.None) is not null)
            {
                await admin.ExecuteWithFallbackAsync(
                    SqlText.StopReplica(admin.Version), SqlText.StopReplicaAlt(admin.Version), CancellationToken.None);
                await ResetReplicationMetadataAsync(admin);
            }
            lock (_lock) st.ReplicaAttachedUtc = null; // 升主=停止并清除复制，就绪信号失效（幂等重入安全）
            await admin.ExecuteAsync(SqlText.SetReadOnly(false), CancellationToken.None);
            // 方向翻转防护（Hyper-V 矩阵实测缺陷）：新主必须自带复制账号——备机系统库独立初始化、
            // 种子只导业务库，原主降级重挂时靠它认证。必须在 SetReadOnly(false) 之后执行：
            // super_read_only 下 CREATE USER 会报错（矩阵实测踩坑）。幂等；失败降级为告警不阻断升主
            //（存量集群可能自备不同账号拓扑，被覆写的风险为零：IF NOT EXISTS 不动已有账号）
            try
            {
                await admin.ExecuteAsync(
                    SqlText.BuildEnsureReplicationUser(admin.Version, s.User, s.Password), CancellationToken.None);
            }
            catch (Exception ex)
            {
                EventSink.Warn($"任务 {job.Id} 升主时确保复制账号失败（降级重挂可能认证失败，将按 30s 重试）: {ex.Message}");
            }
            st.Role = NodeRole.Primary;
            SetStatus(st, "CaughtUp", lag: "已提升为主库");
            return null;
        }
        catch (MySqlException ex) { return Fail(st, $"升主失败: {DescribeMySqlError(ex)}"); }
        catch (Exception ex) { return Fail(st, $"升主失败: {ex.Message}"); }
    }

    /// <summary>原主降级：立即只读 → 断开并清除旧复制 → 按新主地址重建（GTID 自动定位 / 位点取新主当前坐标）。幂等。</summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var s = MySqlJobSettings.From(job.Settings);
        var st = StateFor(job.Id);
        try
        {
            if (string.IsNullOrWhiteSpace(newPrimaryAddress))
                return Fail(st, "降级失败：未提供新主地址");

            await using var admin = await OpenAdmin(s, CancellationToken.None);

            lock (_lock) st.ReplicaAttachedUtc = null; // 旧复制链被断开清除，重新挂载成功前不算就绪

            await admin.ExecuteAsync(SqlText.SetReadOnly(true), CancellationToken.None); // 杜绝双写

            if (await admin.GetReplicaStatusAsync(CancellationToken.None) is not null)
            {
                await admin.ExecuteWithFallbackAsync(
                    SqlText.StopReplica(admin.Version), SqlText.StopReplicaAlt(admin.Version), CancellationToken.None);
                await ResetReplicationMetadataAsync(admin);
            }

            var err = await AttachReplicationAsync(admin, s, newPrimaryAddress.Trim(), CancellationToken.None);
            if (err is not null) return Fail(st, err);
            NoteReplicaAttached(st); // 已指向新主并挂载（GTID 自动定位/位点坐标），追赶中即就绪

            st.Role = NodeRole.Standby;
            SetStatus(st, "Syncing", lag: $"已指向新主 {newPrimaryAddress}，追赶中");
            return null;
        }
        catch (MySqlException ex) { return Fail(st, $"降级失败: {DescribeMySqlError(ex)}"); }
        catch (Exception ex) { return Fail(st, $"降级失败: {ex.Message}"); }
    }

    // ---- 私有编排 ----

    /// <summary>备库收敛为只读（super_read_only+read_only）；失败不阻断——由监视循环在状态里暴露。</summary>
    private static async Task SetStandbyReadOnlyAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        try { await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); }
        catch { /* 连接已断等场景：任务状态机仍按流程收敛 */ }
    }

    private static async Task<MySqlAdminClient> OpenAdmin(MySqlJobSettings s, CancellationToken ct) =>
        await MySqlAdminClient.OpenAsync(s.Host, s.Port, s.AdminUser, s.RootPassword, ct);

    private static string EffectivePeerHost(MySqlJobSettings s) => s.EffectivePeerHost(SyncRuntime.PeerAddress);

    private static string SeedFileName(string jobId) => $"seed-{jobId}.sql";

    /// <summary>种子目录约定（两节点一致的绝对路径）：Windows 为 C:\ProgramData\HotHA\mysql-seed，其余平台 /tmp/hotha-mysql。</summary>
    private static string SeedDir()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return string.IsNullOrWhiteSpace(common)
            ? Path.Combine(Path.GetTempPath(), "hotha-mysql")
            : Path.Combine(common, "HotHA", "mysql-seed");
    }

    private static async Task<bool> PeerReplicationAttachedAsync(MySqlJobSettings s, CancellationToken ct)
    {
        try
        {
            await using var peer = await MySqlAdminClient.OpenAsync(
                EffectivePeerHost(s), s.PeerPort, s.AdminUser, s.RootPassword, ct);
            return await peer.GetReplicaStatusAsync(ct) is not null;
        }
        catch { return false; }
    }

    private static async Task ResetReplicationMetadataAsync(MySqlAdminClient admin)
    {
        try
        {
            await admin.ExecuteWithFallbackAsync(
                SqlText.ResetReplicaAll(admin.Version), SqlText.ResetReplicaAllAlt(admin.Version),
                CancellationToken.None);
        }
        catch (MySqlException ex) when (ex.Number is 1200 or 3021)
        {
            // 本就未配置复制 / 已停止：幂等通过
        }
    }

    private static async Task<List<string>> ListUserDatabasesAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        var rows = await admin.QueryRowsAsync("SHOW DATABASES", ct);
        var names = rows.Select(r => SqlText.Get(r, "Database", "Database") ?? "").Where(x => x.Length > 0);
        return SqlText.FilterUserDatabases(names).ToList();
    }

    /// <summary>导入种子并挂载复制（备侧）。seedPath 是主侧推送落地的双端约定路径：
    /// 本地存在直接消费；缺失且传输通道可用时从对端拉取兜底。完成后清理两端种子副本。</summary>
    private async Task<string?> ImportSeedAndAttachAsync(
        MySqlAdminClient admin, ISyncTransfer? transfer, MySqlJobSettings s, string jobId, string seedPath, CancellationToken ct)
    {
        var client = MySqlTools.Locate(s.BinDir, "mysql");
        if (client is null) return MissingTool("mysql", s.BinDir);

        // 1) 种子就位：主节点推送直写本机约定路径，直接消费；仅本地缺失时从对端拉取兜底
        var localDump = Path.Combine(SeedDir(), SeedFileName(jobId));
        if (!File.Exists(localDump))
        {
            if (transfer is null)
                return "本地无种子文件，且跨节点传输通道未就绪，无法从主节点拉取";
            EventSink.Info($"任务 {jobId} 从主节点拉取种子文件…");
            Directory.CreateDirectory(SeedDir());
            using (var src = await transfer.OpenReadFromPeerAsync(seedPath, ct))
            using (var dst = File.Create(localDump))
                await src.CopyToAsync(dst, 81920, ct); // net48 无 CopyToAsync(Stream, ct) 重载，81920=两轨缺省缓冲
        }
        EventSink.Info($"任务 {jobId} 种子就位，开始导入（含挂载复制）…");

        // 2) 解析 dump 头：坐标 / 是否含 GTID 清单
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
            return "种子文件缺少复制坐标且本机未开启 GTID，无法挂载复制";

        // 3) 导入（临时开写；GTID 模式先清空本机 gtid_executed，容许 dump 内 SET gtid_purged 执行）
        await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
        try
        {
            if (gtidOn) await ClearGtidHistoryAsync(admin, ct);
            var args = SqlText.BuildImportArgs(s.Host, s.Port, s.AdminUser);
            var (code, err) = await MySqlTools.RunAsync(client, args, s.RootPassword, localDump, ct);
            if (code != 0)
                return $"种子导入失败（退出码 {code}）: {err}";
        }
        finally
        {
            try { await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); }
            catch { /* 恢复只读失败会在监视循环暴露 */ }
        }

        // 4) 挂载复制（GTID 判定以源库为准）并启动
        var attachErr = await AttachReplicationAsync(admin, s, EffectivePeerHost(s), ct, coords);
        if (attachErr is not null) return attachErr;

        // 5) IO 线程握手窗口（种子导入路径）
        var ioErr = await WaitReplicaIoAsync(admin, TimeSpan.FromSeconds(15), ct);
        if (ioErr is not null) return ioErr;

        // 6) 消费完毕：清两端种子（失败不阻断，下次幂等重导）
        if (transfer is not null) { try { await transfer.DeleteOnPeerAsync(seedPath, ct); } catch { /* */ } }
        try { File.Delete(localDump); } catch { /* */ }
        EventSink.Info($"任务 {jobId} 种子导入完成，复制已挂载");
        return null;
    }

    /// <summary>复制 IO 线程握手确认窗：期限内确认拉起（出现 Last_IO_Error 立即报告）；
    /// 超时仍未拉起报失败——静默返回成功会让「复制未建立」伪装成已同步（e2e 实测假成功路径；
    /// START REPLICA 返回成功 ≠ 线程活着，异步握手/认证失败发生在返回之后）。</summary>
    private static async Task<string?> WaitReplicaIoAsync(MySqlAdminClient admin, TimeSpan window, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            var rs = await admin.GetReplicaStatusAsync(ct);
            if (rs is not null && rs.Value.IoRunning) return null;
            if (rs is not null && rs.Value.HasError) return $"复制线程启动失败: {rs.Value.LastError}";
            await Task.Delay(500, ct);
        }
        return $"复制 IO 线程 {(int)window.TotalSeconds}s 内未确认运行（无错误输出），请检查复制源地址在备库是否可达";
    }

    /// <summary>清空本机 binlog 与 GTID 执行历史（备机重灌前的状态归零；8.4+ 用 RESET BINARY LOGS AND GTIDS，旧版 RESET MASTER）。</summary>
    private static async Task ClearGtidHistoryAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        var preferred = admin.Version.PrefersBinaryLogStatus ? "RESET BINARY LOGS AND GTIDS" : "RESET MASTER";
        var fallback = admin.Version.PrefersBinaryLogStatus ? "RESET MASTER" : "RESET BINARY LOGS AND GTIDS";
        try { await admin.ExecuteWithFallbackAsync(preferred, fallback, ct); }
        catch { /* 清理失败由导入报错兜底 */ }
    }

    /// <summary>构造并执行 CHANGE ... TO + 启动复制。GTID 能力以「源库」为准（探查走 Agent 视角地址）；
    /// SOURCE_HOST/PORT 用「备库 MySQL 视角」的复制源地址（ReplicationSourceHost/Port 显式指定，
    /// 缺省回落调用方传入的 sourceHost + PeerPort）——容器/NAT 部署下两者不同。
    /// 非 GTID 模式坐标优先用 dump 坐标，缺省再读源库当前位点。语句含密码，绝不入日志。</summary>
    private static async Task<string?> AttachReplicationAsync(
        MySqlAdminClient admin, MySqlJobSettings s, string sourceHost, CancellationToken ct,
        DumpCoordinates? coords = null)
    {
        bool gtid;
        try
        {
            await using var peer = await MySqlAdminClient.OpenAsync(
                sourceHost, s.PeerPort, s.AdminUser, s.RootPassword, ct);
            gtid = await peer.IsGtidEnabledAsync(ct);
            if (!gtid && coords is null)
                coords = await peer.GetMasterCoordinatesAsync(ct);
        }
        catch (MySqlException ex)
        {
            return $"无法连接源库 {sourceHost}:{s.PeerPort}（{DescribeMySqlError(ex)}），复制关系未建立";
        }

        if (!gtid && coords is null)
            return $"源库 {sourceHost}:{s.PeerPort} 未开启 binlog，无法建立位点复制";

        var replHost = s.ReplicationSourceHost ?? sourceHost;
        var replPort = s.ReplicationSourcePort ?? s.PeerPort;

        // 重挂幂等：IO 线程带错自动重连中也占用复制通道，未先停线程时 CHANGE 报 3021（e2e 实测）
        try
        {
            if (await admin.GetReplicaStatusAsync(ct) is not null)
                await admin.ExecuteWithFallbackAsync(
                    SqlText.StopReplica(admin.Version), SqlText.StopReplicaAlt(admin.Version), ct);
        }
        catch { /* 未配置复制时无副作用 */ }

        var sql = SqlText.BuildChangeReplication(
            admin.Version, replHost, replPort, s.User, s.Password, gtid, coords?.LogFile, coords?.LogPos);
        try
        {
            await admin.ExecuteAsync(sql, ct);
            await admin.ExecuteWithFallbackAsync(
                SqlText.StartReplica(admin.Version), SqlText.StartReplicaAlt(admin.Version), ct);
            return null;
        }
        catch (MySqlException ex)
        {
            return $"建立复制关系失败（指向 {replHost}:{replPort}）: {DescribeMySqlError(ex)}";
        }
    }

    /// <summary>
    /// 保证 server_id 生效且跨重启稳定：SET GLOBAL 改运行时值，再尽力写入 my.ini [mysqld] 持久化
    /// （定位失败/无权限/编码不安全时返回给用户的中文指引，调用方挂到状态文案，不阻断主流程）。
    /// </summary>
    private static async Task<string?> EnsureServerIdAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct)
    {
        var current = await admin.GetServerIdAsync(ct);
        var wanted = s.ServerId
            ?? (current == 1 ? SqlText.SuggestServerId(GetLocalIpv4() ?? "127.0.0.1") : current);
        if (wanted != current && wanted > 0)
            await admin.ExecuteAsync($"SET GLOBAL server_id={wanted}", ct);
        // 即便运行时值已正确也要对齐配置文件——否则 MySQL 服务重启后回退为默认 1，两机同值复制报错
        return MySqlConfigFile.TryPersistServerId(admin, wanted, s.BinDir, ct);
    }

    /// <summary>持久化警告 → Lag 文案后缀（null=无警告）。</summary>
    private static string WarnSuffix(string? warn) => warn is null ? "" : $"（注意：{warn}）";

    /// <summary>确保复制账号存在且密码与配置一致（幂等；语句含密码，不入日志）。</summary>
    private static async Task EnsureReplicationUserAsync(MySqlAdminClient admin, MySqlJobSettings s, CancellationToken ct)
    {
        var user = SqlText.EscapeLiteral(s.User);
        var pwd = SqlText.EscapeLiteral(s.Password);
        await admin.ExecuteAsync($"CREATE USER IF NOT EXISTS {user}@'%' IDENTIFIED BY {pwd}", ct);
        await admin.ExecuteAsync($"ALTER USER {user}@'%' IDENTIFIED BY {pwd}", ct);
        await admin.ExecuteAsync($"GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO {user}@'%'", ct);
        await admin.ExecuteAsync("FLUSH PRIVILEGES", ct);
    }

    private async Task RefreshReplicaStatus(JobState st, MySqlAdminClient admin, CancellationToken ct)
    {
        var rs = await admin.GetReplicaStatusAsync(ct);
        if (rs is not null) NoteReplicaAttached(st); // 备侧监视循环观测到复制已配置（就绪信号）
        lock (_lock)
        {
            // 结构化延迟（自动回切门控 Lag≤5s 判据与 GUI 徽章共用）：Seconds_Behind 优先，NULL 时 GTID 差集估算
            var est = SqlText.EstimateLagSeconds(rs);
            st.Status.LagSeconds = est is null ? null : (int)Math.Min(est.Value, int.MaxValue);
            if (rs is null)
            {
                st.Status.State = "Idle";
                st.Status.Lag = "未配置复制";
            }
            else if (rs.Value.HasError || !rs.Value.IoRunning || !rs.Value.SqlRunning)
            {
                var prev = st.Status.State;
                st.Status.State = "Error";
                st.Status.LastError = SqlText.DescribeLag(rs);
                st.Status.Lag = SqlText.DescribeLag(rs);
                // 仅状态翻转瞬间外发事件（2s 轮询全量外发会刷屏；恢复由 CaughtUp 分支自然复位）
                if (prev != "Error")
                    EventSink.Warn($"任务 {st.Status.JobId} 复制线程异常: {SqlText.DescribeLag(rs)}");
            }
            else if (SqlText.IsCaughtUp(rs))
            {
                st.Status.State = "CaughtUp";
                st.Status.Lag = "";
                st.Status.LastError = null;
                st.Status.LastSyncUtc = DateTime.UtcNow;
            }
            else
            {
                st.Status.State = "Syncing";
                st.Status.Lag = SqlText.DescribeLag(rs);
            }
        }
    }

    /// <summary>状态监视循环：每 2s 刷新 Lag/State（GetStatus 是同步接口，靠此循环保持新鲜）。</summary>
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
                            if (role == NodeRole.Standby)
                            {
                                // 种子到达监视（e2e 实测缺陷）：StartAsync 时刻种子未到 → 主节点随后推送落地
                                // 本机 SeedDir，在此发现并导入。30s 节流防失败热循环（导入幂等：清 GTID 历史+全量重灌）
                                var seedPath = Path.Combine(SeedDir(), SeedFileName(jobId));
                                bool done;
                                lock (_lock) done = st.Status.InitialSyncDone;
                                if (!done && File.Exists(seedPath)
                                    && DateTime.UtcNow - st.LastSeedImportUtc >= TimeSpan.FromSeconds(30))
                                {
                                    lock (_lock) st.LastSeedImportUtc = DateTime.UtcNow;
                                    SetStatus(st, "Syncing", lag: "发现种子文件，开始导入…");
                                    var err = await ImportSeedAndAttachAsync(admin, SyncRuntime.Transfer, s, jobId, seedPath, cts.Token);
                                    if (err is null) MarkInitialSyncDone(st, jobId);
                                    else
                                    {
                                        SetStatus(st, "Error", err);
                                        EventSink.Error($"任务 {jobId} 种子导入失败（监视循环重试中）: {err}");
                                    }
                                }
                                else
                                    await RefreshReplicaStatus(st, admin, cts.Token);
                            }
                            else
                            {
                                var ro = await admin.IsReadOnlyAsync(cts.Token);
                                lock (_lock)
                                {
                                    st.Status.State = ro ? "Error" : "CaughtUp";
                                    if (ro) st.Status.LastError = "主库处于只读状态";
                                    else { st.Status.Lag = "主库运行中"; st.Status.LastSyncUtc = DateTime.UtcNow; }
                                }
                            }
                        }
                        catch { /* 单次刷新失败保持旧状态 */ }
                        try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                catch (OperationCanceledException) { /* 正常停止 */ }
            }, cts.Token);
        }
    }

    private static string? GetLocalIpv4()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?
                .ToString();
        }
        catch { return null; }
    }
}
