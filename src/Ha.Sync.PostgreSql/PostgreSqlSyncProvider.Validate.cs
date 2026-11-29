using System.Net.Sockets;
using Ha.Core.Models;
using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 安装向导/引擎重建期的设置校验：只读探测本机实例与对端实例，不写任务状态（备角色下会把可写的本机实例收敛为只读：
/// 只碰数据库实例，与 MySQL 组同一口径）。阻断项（返回错误）：槽名/口令/TLS/尺寸类设置非法；本机版本不受支持、wal_level 不对、max_wal_senders 过小、
/// 找不到与实例同版本的 pg 工具、显式填写的目录不存在；对端 PostgreSQL 端口可达但「以复制协议连过去」失败
/// （pg_hba.conf 无 replication 条目 / 账号无 REPLICATION 权限 / 口令错）或两节点大版本不一致。
/// 提示项（经 EventSink 走告警链，不阻断）：对端暂不可达、wal_log_hints 未开、复制槽保留 WAL 未设上限、
/// 本机 pg_hba.conf 没有任何 replication 规则、data 目录未能解析。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    /// <summary>校验总预算。</summary>
    private static readonly TimeSpan ValidateBudget = TimeSpan.FromSeconds(20);

    /// <summary>测试注入点：以复制协议连对端的探测（生产恒为 null，走同版本 psql）。</summary>
    internal static Func<PgConnSettings, CancellationToken, Task<string?>>? ReplicationProbeOverride;

    /// <summary>测试注入点：对端 PostgreSQL 端口是否可达（生产恒为 null，走真实 TCP 探测）。</summary>
    internal static Func<string, int, bool>? TcpProbeOverride;

    private static bool PeerPortReachable(PgConnSettings peer) =>
        TcpProbeOverride is not null
            ? TcpProbeOverride(peer.Host, peer.Port)
            : TcpProbe(peer.Host, peer.Port, TimeSpan.FromSeconds(3));

    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary) =>
        ValidateSettingsCoreAsync(job, onPrimary).GetAwaiter().GetResult();

    private async Task<string?> ValidateSettingsCoreAsync(SyncJobDefinition job, bool onPrimary)
    {
        var s = Settings(job);

        // ---- 纯配置项（不触库）----
        var slotErr = PgIdent.Validate(s.Slot, "复制槽名称");
        if (slotErr is not null) return slotErr;
        if (string.IsNullOrWhiteSpace(s.Password))
            return "请填写 PostgreSQL 密码（两节点共用的管理员/复制账号）";
        if (!PgConnString.IsValidSslMode(s.SslMode))
            return $"Settings[\"sslMode\"] 取值非法（{s.SslMode}）：只支持 Prefer / Require / VerifyCA / VerifyFull";
        if (s.SslRootCert is not null && !File.Exists(s.SslRootCert))
            return $"Settings[\"sslRootCert\"] 指向的 CA 证书文件不存在：{s.SslRootCert}";
        var keepErr = ValidateSlotKeepSetting(s.MaxSlotWalKeepSize);
        if (keepErr is not null) return keepErr;
        if (!string.IsNullOrWhiteSpace(s.MaxRate) && !PgSize.IsValidBaseBackupRate(s.MaxRate))
            return $"Settings[\"baseBackupMaxRate\"] 取值非法（{s.MaxRate}）：形如 100M、1G 或纯数字（字节/秒）";
        if (!string.IsNullOrWhiteSpace(s.SeedTempDir) && !Path.IsPathRooted(s.SeedTempDir))
            return $"Settings[\"seedTempDir\"] 必须是绝对路径：{s.SeedTempDir}";
        if (!string.IsNullOrWhiteSpace(s.DataDir) && !Directory.Exists(s.DataDir))
            return $"Settings[\"dataDir\"] 指向的目录不存在：{s.DataDir}";

        try
        {
            using var cts = new CancellationTokenSource(ValidateBudget);
            var ct = cts.Token;

            await using var admin = await OpenLocal(s, ct);

            // 0) 备角色：本机不是恢复态就把实例收敛为只读（与 StartAsStandbyAsync / IStandbySafeState 同一口径）——
            //    全新双机的备机在种子恢复前是可写的，直连写入会在恢复时被无声抹掉；降级失败的旧主更要立刻止写。
            //    校验不过的任务同样执行（校验失败即 continue，没有别的机会）。只碰实例，不写任务状态；失败只告警
            if (!onPrimary)
            {
                try { await ConvergeToStandbyReadOnlyAsync(admin, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EventSink.Warn($"任务 {job.Id} 未能把本机实例收敛为只读: {Trunc(Describe(ex), 160)}");
                }
            }

            // 1) 版本
            var verText = await admin.ExecuteScalarAsync("SELECT version()", ct) ?? "";
            var ver = PgVersion.Parse(verText);
            if (ver is null || !ver.IsSupported)
                return $"本机 PostgreSQL 版本不受支持（{Trunc(verText, 80)}）；本模块支持 10~17（18 待双机实测验证后放开）";

            // 2) wal_level：replica/logical 才能流复制
            var walLevel = (await admin.ShowAsync("wal_level", ct) ?? "").Trim();
            if (!walLevel.Equals("replica", StringComparison.OrdinalIgnoreCase) &&
                !walLevel.Equals("logical", StringComparison.OrdinalIgnoreCase))
                return $"本机 wal_level={walLevel}，必须为 replica 或 logical。"
                    + "请在 postgresql.conf 设置 wal_level=replica（同时建议 max_wal_senders=10、wal_log_hints=on 供降级回切用 pg_rewind），重启 PostgreSQL 后重试";

            // 3) max_wal_senders
            var senders = await admin.ShowAsync("max_wal_senders", ct);
            if (int.TryParse(senders, out var n) && n < 3)
                return $"max_wal_senders={n} 过小（流复制至少占用 2 个发送进程）。请在 postgresql.conf 设置 max_wal_senders=10 后重启 PostgreSQL";

            // 3.5) wal_log_hints 预检（pg_rewind 硬前提）：PG17 起默认 initdb 开 checksums，17 前无 checksums 时必须
            // wal_log_hints=on，否则故障接管后原主无法 rewind 回切、只能全量重种子（RTO 小时级）。不阻断安装，给出中文指引。
            // 经 EventSink 走告警链：本方法在 Agent 服务进程内调用，直写 Console 服务态不可见。
            var walLogHints = (await admin.ShowAsync("wal_log_hints", ct) ?? "").Trim().ToLowerInvariant();
            if (walLogHints != "on" && !await HasDataChecksumsAsync(admin, ct))
                EventSink.Warn("wal_log_hints=off 且 data checksums 未开启——"
                    + "故障接管后原主将无法 pg_rewind 在线回切（退化为全量重种子，RTO 显著变长）。"
                    + "建议在 postgresql.conf 设置 wal_log_hints=on 后重启 PostgreSQL（或接受回切时重种子的代价）");

            // 3.6) 复制槽保留 WAL 的上限
            await AdviseSlotWalKeep(admin, ver, s, ct);

            // 3.7) 本机 pg_hba.conf 是否有 replication 规则（备机的 WAL 接收器要从对端地址以 replication 伪库连入；
            // EDB 安装器默认只放行本机）。只做「一条都没有」的粗判并提示——精确匹配地址/角色/认证方式不可靠，误报会误导排查。
            var hba = await HasReplicationHbaRuleAsync(admin, ct);
            if (hba is false)
                EventSink.Warn("本机 pg_hba.conf 没有任何 replication 连接规则（host replication …）——备机的 WAL 接收器连入时会被拒绝，"
                    + "流复制永远建立不起来。请添加例如「host replication all <对端IP>/32 scram-sha-256」（或 md5）后 reload");

            // 4) 工具：与实例同版本
            foreach (var tool in new[] { "pg_basebackup", "pg_rewind", "pg_ctl" })
                if (FindTool(tool, s, ver) is null)
                    return MissingTool(tool, s, ver);

            // 5) data 目录：未显式填写时须能从服务 binpath 解析（降级回切、pg_ctl promote、种子恢复都要用）
            if (string.IsNullOrWhiteSpace(s.DataDir) && await ResolveLocalDataDirAsync(ver) is null)
                EventSink.Warn("未能从 PostgreSQL 服务的 binpath 解析出 data 目录（-D 参数）——计划内回切与 PG10/11 接管需要它。"
                    + "请在任务 Settings[\"dataDir\"] 显式填写，例如 C:\\Program Files\\PostgreSQL\\16\\data");

            // 6) 对端：端口不可达只提示（对端可能尚未安装就绪）；可达则必须能以复制协议连过去，且大版本一致
            var peer = s.Peer;
            if (!PeerPortReachable(peer))
            {
                EventSink.Info($"对端 PostgreSQL {peer.Describe} 暂不可达，跳过对端认证与大版本校验（对端就绪后重新校验）");
                return null;
            }
            var probeErr = await ProbeReplicationAccessAsync(s, ver, ct);
            if (probeErr == NoPsqlTool)
                EventSink.Warn("未找到与实例同版本的 psql.exe，无法校验到对端的复制协议连通性"
                    + "（对端 pg_hba.conf 的 replication 条目 / 账号的 REPLICATION 权限 / 口令）");
            else if (probeErr is not null)
                return $"无法以复制协议连接对端 PostgreSQL {peer.Describe}（{Trunc(probeErr, 300)}）。"
                    + "请检查对端 pg_hba.conf 是否有允许来自本机的 host replication 条目、账号是否有 REPLICATION 权限、口令是否正确";
            var (peerVersionText, peerVersionError) = await PeerVersionTextAsync(peer, ct);
            var peerVer = PgVersion.Parse(peerVersionText);
            if (peerVer is null)
            {
                // 查询失败（连接被拒、口令错）不是「版本串无法识别」：把原因如实报出来，别把异常文本当成版本号回显
                return peerVersionError is null
                    ? $"无法识别对端 PostgreSQL 版本（{Trunc(peerVersionText ?? "(空)", 80)}）"
                    : $"读取对端 PostgreSQL {peer.Describe} 版本失败（{Trunc(peerVersionError, 160)}），无法核对两节点大版本";
            }
            if (peerVer.Major != ver.Major)
                return $"两节点 PostgreSQL 大版本不一致（本机 {ver.Major}，对端 {peerVer.Major}）——"
                    + "物理流复制要求两节点同一大版本，请先统一版本";

            return null;
        }
        catch (NpgsqlException ex)
        {
            return $"无法连接本机 PostgreSQL {s.Local.Describe}（{Describe(ex)}）。请核对 host/port/user/password";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"校验失败: {Describe(ex)}";
        }
    }

    /// <summary>复制槽保留上限设置的合法性：空/auto/0=自动；-1=不限制；其余须可解析为尺寸且不小于 16MB（一个 WAL 段）。</summary>
    internal static string? ValidateSlotKeepSetting(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0 || t.Equals("auto", StringComparison.OrdinalIgnoreCase) || t == "0" || t == "-1") return null;
        var mb = PgSize.ParseMb(t);
        if (mb is null) return $"Settings[\"maxSlotWalKeepSize\"] 取值非法（{text}）：形如 10GB、10240（MB）、auto 或 -1";
        return mb < 16 ? $"Settings[\"maxSlotWalKeepSize\"] 不能小于 16MB（{text}）" : null;
    }

    /// <summary>
    /// DBP-17：max_slot_wal_keep_size 的提示与自动设置说明，经 EventSink 走告警链。
    ///  13+：按 pg_settings 的 setting+unit 读（SHOW 的文本可能带单位或为 -1）；-1 且 source=default 表示无人配置，
    ///       本模块会在主角色启动时按任务设置写入上限；-1 且被显式配置=运维有意不限制，告警提示磁盘风险；
    ///       有限值小于 1GB 提示偏小（备机离线稍久复制槽就会失效、只能全量重种子）。
    ///  10~12：没有该参数，提示本版本的服务端无法限制、由本模块按同一上限监视并清理闲置槽。</summary>
    private static async Task AdviseSlotWalKeep(PgAdminClient admin, PgVersion ver, PgJobSettings s, CancellationToken ct)
    {
        try
        {
            if (!ver.HasMaxSlotWalKeepSize)
            {
                EventSink.Warn($"PostgreSQL {ver.Major} 没有 max_slot_wal_keep_size，服务端不会限制闲置复制槽保留的 WAL——"
                    + $"本模块按任务设置的上限（当前：{DescribeKeepTarget(s.MaxSlotWalKeepSize)}）监视并清理闲置槽，备机长期离线请关注数据盘用量");
                return;
            }
            var guc = await admin.GetGucAsync("max_slot_wal_keep_size", ct);
            if (guc is null) return;
            var mb = PgSize.SettingToMb(guc.Setting, guc.Unit);
            if (mb is null) return;
            if (mb < 0)
            {
                if (guc.Source.Equals("default", StringComparison.OrdinalIgnoreCase))
                    EventSink.Info($"本机 max_slot_wal_keep_size 未配置（缺省 -1=不限量）：复制槽闲置时 WAL 会无限保留。"
                        + $"本模块将在主角色启动时把它设为 {DescribeKeepTarget(s.MaxSlotWalKeepSize)}（任务 Settings[\"maxSlotWalKeepSize\"] 可调）");
                else
                    EventSink.Warn($"本机 max_slot_wal_keep_size 被显式设为 -1（不限制）：备机离线期间主库会为复制槽无限保留 WAL，"
                        + "写入量大的库可能写满数据盘。建议在 postgresql.conf 设置一个有限值，或在任务 Settings[\"maxSlotWalKeepSize\"] 填写上限");
                return;
            }
            if (mb == 0)
                EventSink.Warn("本机 max_slot_wal_keep_size=0：只要备机断开（哪怕几秒），复制槽就会在下次检查点失效，"
                    + "备机恢复后只能全量重种子。建议设为不小于 1GB 的值");
            else if (mb < 1024)
                EventSink.Warn($"本机 max_slot_wal_keep_size={PgSize.DescribeMb(mb.Value)} 偏小：备机离线稍久复制槽就会失效、"
                    + "恢复后只能全量重种子。建议不小于 1GB（按磁盘容量调整）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 读不到该参数（旧小版本/权限）：提示只是辅助，不阻断校验
        }
    }

    /// <summary>任务设置的保留上限文案（文案不触库）。</summary>
    internal static string DescribeKeepTarget(string? setting)
    {
        var t = (setting ?? "").Trim();
        if (t == "-1") return "不限制";
        if (t.Length == 0 || t.Equals("auto", StringComparison.OrdinalIgnoreCase) || t == "0")
            return "自动（数据目录所在卷容量的 20%）";
        return PgSize.ParseMb(t) is { } mb ? PgSize.DescribeMb(mb) : t;
    }

    /// <summary>data checksums 是否开启（pg_rewind 的另一条满足路径；查询失败按未开处理）。</summary>
    private static async Task<bool> HasDataChecksumsAsync(PgAdminClient admin, CancellationToken ct)
    {
        try
        {
            var v = await admin.ExecuteScalarAsync("SELECT current_setting('data_checksums')", ct);
            return string.Equals((v ?? "").Trim(), "on", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>本机 pg_hba.conf 是否解析出至少一条 host/hostssl/hostnossl 的 replication（或 all 库）规则。
    /// 查询失败（非超级用户读不了 pg_hba_file_rules）返回 null=未知。</summary>
    internal static async Task<bool?> HasReplicationHbaRuleAsync(PgAdminClient admin, CancellationToken ct)
    {
        try
        {
            var rules = await admin.GetHbaRulesAsync(ct);
            return rules.Any(IsReplicationHbaRule);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>一条 hba 规则是否能放行 replication 伪库连接：类型为 host 系，且 database 列表含 replication 或 all。
    /// database 列表的文本形态：PG 输出为 "{replication}" / "{all,appdb}"。</summary>
    internal static bool IsReplicationHbaRule(Dictionary<string, string> rule)
    {
        var type = (rule.TryGetValue("type", out var t0) ? t0 : "").Trim().ToLowerInvariant();
        if (type is not ("host" or "hostssl" or "hostnossl")) return false;
        var dbs = (rule.TryGetValue("database", out var d0) ? d0 : "").Trim().Trim('{', '}').Split(',');
        return dbs.Any(d => d.Trim().Trim('"') is "replication" or "all");
    }

    /// <summary>找不到同版本 psql 时 ProbeReplicationAccessAsync 的返回值（调用方按「无法校验」提示，不阻断）。</summary>
    internal const string NoPsqlTool = "__no_psql__";

    /// <summary>以复制协议连一次对端：复制连接走 pg_hba.conf 的 replication 伪库条目，普通管理连接成功不代表它成功。
    /// 用同版本 psql（replication=true + IDENTIFY_SYSTEM）——Npgsql 的复制模式是官方刻意不公开的内部 API，
    /// 而 psql 本来就是服务端自带客户端（PG16 实测：无 REPLICATION 权限、口令错、hba 无条目都在连接阶段报 FATAL）。
    /// 返回 null=成功；否则为服务端原文（含 hba 提示）。失败条件：对端拒绝认证/hba/权限，或网络错误。</summary>
    internal static async Task<string?> ProbeReplicationAccessAsync(PgJobSettings s, PgVersion ver, CancellationToken ct)
    {
        if (ReplicationProbeOverride is not null) return await ReplicationProbeOverride(s.Peer, ct);
        var psql = FindTool("psql", s, ver);
        if (psql is null) return NoPsqlTool;
        // 口令走 PGPASSWORD 环境变量，连接串里不带口令
        var connInfo = PgConnString.ConnInfo(s.Peer.Host, s.PeerPortEffective, s.User, null, "", s.SslMode, s.SslRootCert)
            + " replication=true";
        var (code, err) = await PgTools.RunAsync(psql, new[] { "-d", connInfo, "-A", "-t", "-c", "IDENTIFY_SYSTEM" },
            s.Password, ct, 20);
        return code == 0 ? null : err;
    }

    /// <summary>对端 SELECT version()：成功给文本；失败给原因（Text=null）。</summary>
    private static async Task<(string? Text, string? Error)> PeerVersionTextAsync(PgConnSettings cs, CancellationToken ct)
    {
        try
        {
            await using var peer = await OpenAt(cs, ct);
            return (await peer.ExecuteScalarAsync("SELECT version()", ct), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, Describe(ex));
        }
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

    // ---- 引擎 reconcile 复核（IPeerReplicaProbe）----

    /// <summary>
    /// 本机作为主，对端是否真实挂载副本。口径=本机 pg_stat_replication 有 state=streaming 的备机连入
    ///（backup 是本机 pg_basebackup 自己的连接，startup/catchup 是追赶中，都不算「副本在」）。
    /// 探测异常一律返回 true——宁可不重种子（备侧还有 rewind 重指等自愈路径），也不因瞬时连不上本机库就误触发一次
    /// 40s 级的 pg_basebackup 全量推送。真正的「对端是否需要种子」三态判定在 InitialSyncAsync 里做。
    /// </summary>
    public async Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct)
    {
        try
        {
            var s = Settings(job);
            await using var admin = await OpenLocal(s, ct);
            return await HasStreamingSenderAsync(admin, ct);
        }
        catch { return true; }
    }

    /// <summary>pg_stat_replication 行：有备机连入即非空。</summary>
    private static Task<List<Dictionary<string, string>>> GetReplicationRowsAsync(PgAdminClient admin, CancellationToken ct) =>
        admin.QueryRowsAsync(
            "SELECT application_name, state, COALESCE(replay_lsn::text, '') AS replay_lsn,"
            + " COALESCE(replay_lag::text, '') AS replay_lag,"
            + " COALESCE(FLOOR(EXTRACT(EPOCH FROM replay_lag))::bigint::text, '') AS replay_lag_sec,"
            + " COALESCE(client_addr::text, '') AS client_addr"
            + " FROM pg_stat_replication ORDER BY replay_lag NULLS LAST", ct);

    private static string TryGet(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var v) ? v : "";
}
