using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.PostgreSql;
using Npgsql;

namespace Ha.Tests;

/// <summary>
/// PostgreSQL Provider 离线测试的进程内假环境（与 MySQL 的 MySqlFakeWorld 同构）：若干「假实例」解释 Provider 实际发出的
/// SQL（版本、GUC、复制槽、pg_stat_replication、pg_stat_wal_receiver、提升、ALTER SYSTEM），假的 pg 工具（pg_basebackup /
/// pg_rewind / pg_ctl / psql）按真实工具的输出去改假实例与它的 data 目录文件，假的 Windows 服务控制，假的跨节点传输通道。
/// 假实例的 data 目录是真实临时目录：Provider 对它做的写 standby 配置、改名备份、拷贝种子都是真实文件操作；
/// 「实例启动」时由假世界解析 data 目录里的 standby 配置（primary_conninfo / primary_slot_name）决定是否建立流复制。
/// 单元测试套件不依赖数据库，也不写宿主机真实的 %ProgramData%\HotHA（经 HOTHA_CONFIG_DIR 指到临时目录）。
/// </summary>
public sealed class FakeSlot
{
    public bool Active;
    public bool Lost;
    public string RestartLsn = "";
}

public sealed class FakeWalSender
{
    public FakePgNode Client = null!;
    public string State = "streaming";
}

public sealed class FakePgNode
{
    public string Host = "127.0.0.1";
    public int Port = 5432;
    public string Major = "16";
    /// <summary>GUC 出厂缺省（EDB 安装器形态：wal_log_hints 未开、无 checksums、复制槽 WAL 不限量）。</summary>
    public Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wal_level"] = "replica", ["max_wal_senders"] = "10", ["wal_log_hints"] = "off", ["data_checksums"] = "off",
        ["default_transaction_read_only"] = "off",
    };
    /// <summary>SELECT version() 的输出；可整体覆盖（模拟探测不到版本）。</summary>
    public string? VersionTextOverride;
    public string Version => $"PostgreSQL {Major}.4, compiled by fake world, 64-bit";
    public string DataDir = "";
    /// <summary>Windows 服务名（空=未注册服务，流程走 pg_ctl 便携路径）。</summary>
    public string ServiceName = "";
    public string Password = "pw";
    public bool Running;
    /// <summary>拒绝一切连接（PG 停机 / 网络不通 / 口令错以外的连不上）。</summary>
    public bool Unreachable;
    /// <summary>服务启动/停止失败的返回文本（非 null 即失败）。</summary>
    public string? StartFailure;
    public string? StopFailure;
    /// <summary>以 replication 伪库连入被 pg_hba.conf 拒绝 / 账号没有 REPLICATION 权限。</summary>
    public bool RejectReplication;
    public bool NoReplicationPrivilege;
    /// <summary>pg_promote(wait := true) 返回 false（等待窗内没提升完）。</summary>
    public bool PromoteReturnsFalse;
    /// <summary>曾经经 reload 生效过的 auto.conf 项（RESET 后回到出厂缺省用）。</summary>
    public readonly HashSet<string> AutoConfApplied = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>不管 data 目录配置，启动后一律按恢复态对待（伪造「恢复态但连不上」的备库）。</summary>
    public bool ForceInRecovery;
    /// <summary>启动后忽略 standby 配置，以可写实例身份运行（模拟「起来了但不是备库」）。</summary>
    public bool IgnoreStandbyConfig;
    public long DatabaseBytes = 64L * 1024 * 1024;
    /// <summary>服务 binpath 解析出一个不存在的乱码路径（代码页解码错误的形态）。</summary>
    public bool DataDirProbeGarbled;

    /// <summary>GUC 当前值（SHOW 的输出）。</summary>
    public Dictionary<string, string> Settings = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>pg_settings 的 unit/source。</summary>
    public Dictionary<string, (string Unit, string Source)> GucMeta = new(StringComparer.OrdinalIgnoreCase)
    {
        ["max_slot_wal_keep_size"] = ("MB", "default"),
        ["wal_keep_size"] = ("MB", "default"),
        ["wal_keep_segments"] = ("", "default"),
    };
    /// <summary>ALTER SYSTEM 写入 postgresql.auto.conf 的项（reload 后进入 Settings）。</summary>
    public Dictionary<string, string> AutoConf = new(StringComparer.OrdinalIgnoreCase);
    public List<Dictionary<string, string>> HbaRules = new();
    public Dictionary<string, FakeSlot> Slots = new(StringComparer.OrdinalIgnoreCase);
    public List<FakeWalSender> Senders = new();
    public ulong CurrentLsn = 0x1000000;
    public int Timeline = 1;
    /// <summary>恢复态由「启动时 data 目录有没有 standby 配置」决定。</summary>
    public bool InRecovery;
    /// <summary>pg_stat_wal_receiver.status；空串=接收器进程不在。</summary>
    public string ReceiverStatus = "";
    /// <summary>故障注入：连接正常建立时接收器也停在这个状态（startup / catchup：正在重试连接的卡住备库）。
    /// 此时主库侧没有对应的 walsender 行（连接尚未建立）。</summary>
    public string? ReceiverStatusOverride;
    /// <summary>故障注入：SELECT version() 报错（口令错、权限不足等），其余语句正常。</summary>
    public bool VersionQueryFails;
    public string ReceiverSlot = "";
    public ulong? ReceivedLsn;
    public ulong? ReplayLsn;
    public DateTime? LastReplayUtc;
    public DateTime LastWriteUtc = DateTime.UtcNow;

    internal FakePgNode? StreamTarget;
    internal string StreamPassword = "";
    internal string StreamSlot = "";
    public int BaseBackupCalls;
    private readonly object _sqlLock = new();
    private readonly List<string> _sql = new();

    /// <summary>本实例收到的全部 SQL（按顺序）的快照。</summary>
    public List<string> Sql { get { lock (_sqlLock) return new List<string>(_sql); } }

    internal void Record(string sql) { lock (_sqlLock) _sql.Add(sql); }

    /// <summary>清空已记录的 SQL（用例分阶段断言）。</summary>
    public void ClearSql() { lock (_sqlLock) _sql.Clear(); }

    public bool HasSql(string fragment) => Sql.Any(s => s.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public void AddHbaRule(string type, string databases, string users, string address, string method) =>
        HbaRules.Add(new Dictionary<string, string>
        {
            ["type"] = type, ["database"] = databases, ["user_name"] = users, ["address"] = address, ["netmask"] = "", ["auth_method"] = method,
        });
}

public sealed class FakePgWorld
{
    public List<FakePgNode> Nodes = new();
    public bool BaseBackupFails;
    public string BaseBackupError = "pg_basebackup: error: fake: could not send replication command";
    public bool RewindFails;
    public string RewindError = "pg_rewind: error: could not find previous WAL record";
    /// <summary>主库有写入后备库回放落后这么多字节（0=立即追上）。</summary>
    public ulong LagBytes;

    private readonly object _toolsLock = new();
    private readonly List<string> _toolCalls = new();
    private readonly FakeInstanceControl _control;

    public FakePgWorld() => _control = new FakeInstanceControl(this);

    /// <summary>假工具收到的调用（"pg_basebackup -h 127.0.0.1 ..."，不含口令）。</summary>
    public List<string> ToolCalls { get { lock (_toolsLock) return new List<string>(_toolCalls); } }

    public FakePgNode At(string host, int port) =>
        Nodes.FirstOrDefault(n => n.Host == host && n.Port == port) ?? throw new InvalidOperationException($"假世界里没有 {host}:{port}");

    public FakePgNode ByDataDir(string dataDir) =>
        Nodes.FirstOrDefault(n => SamePath(n.DataDir, dataDir)) ?? throw new InvalidOperationException($"假世界里没有 data 目录 {dataDir}");

    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // ---- 注入 ----

    public void Attach()
    {
        PgAdminClient.OpenOverride = (cs, ct) => Task.Run(() =>
        {
            var node = Nodes.FirstOrDefault(n => n.Host == cs.Host && n.Port == cs.Port);
            if (node is null || node.Unreachable) throw Refused(cs.Host, cs.Port);
            return PgAdminClient.CreateForTests(node.VersionTextOverride ?? node.Version,
                (sql, c) => Task.Run(() => (object?)Scalar(node, sql), c),
                (sql, c) => Task.Run<List<Dictionary<string, string>>?>(() => Rows(node, sql), c));
        }, ct);
        PgTools.RunOverride = RunTool;
        PgTools.SkipPathLookup = true;
        PgTools.ProgramFilesRootsOverride = () => Array.Empty<string>();
        PostgreSqlSyncProvider.InstanceControlOverride = _control;
        PostgreSqlSyncProvider.TcpProbeOverride = (host, port) =>
            Nodes.Any(n => n.Host == host && n.Port == port && n.Running && !n.Unreachable);
    }

    public static void Detach()
    {
        PgAdminClient.OpenOverride = null;
        PgTools.RunOverride = null;
        PgTools.SkipPathLookup = false;
        PgTools.ProgramFilesRootsOverride = null;
        PostgreSqlSyncProvider.InstanceControlOverride = null;
        PostgreSqlSyncProvider.TcpProbeOverride = null;
    }

    public static NpgsqlException Refused(string host, int port) =>
        new($"fake: connection to server at \"{host}\", port {port} failed: Connection refused (0x0000274D/10061)");

    private static PostgresException PgError(string sqlState, string message) =>
        new(message, "ERROR", "ERROR", sqlState);

    // ---- SQL 解释 ----

    internal static string LsnText(ulong lsn) => $"{lsn >> 32:X}/{lsn & 0xFFFFFFFFUL:X}";

    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string? Setting(FakePgNode n, string name) =>
        n.Settings.TryGetValue(name, out var v) ? v
            : n.Defaults.TryGetValue(name, out var d) ? d
            : throw PgError("42704", $"unrecognized configuration parameter \"{name}\"");

    /// <summary>函数调用里的字符串字面量：pg_create_physical_replication_slot('x') / pg_drop_replication_slot('x')。</summary>
    private static string SlotOfCall(string sql) => Regex.Match(sql, @"slot\('([^']+)'\)").Groups[1].Value;

    /// <summary>槽查询的 WHERE 条件里的槽名（SQL 前面还有 COALESCE(x, '') 的空字面量，不能取第一个引号串）。</summary>
    private static string SlotOfWhere(string sql) => Regex.Match(sql, @"slot_name = '([^']+)'").Groups[1].Value;

    internal object? Scalar(FakePgNode n, string sql)
    {
        n.Record(sql);
        var u = sql.Trim();
        if (!n.Running || n.Unreachable) throw Refused(n.Host, n.Port);
        var v = n.VersionTextOverride ?? n.Version;
        if (u.StartsWith("SELECT version()", StringComparison.OrdinalIgnoreCase))
        {
            if (n.VersionQueryFails) throw PgError("28P01", "password authentication failed for user \"postgres\"");
            return v;
        }
        if (u.StartsWith("SELECT pg_is_in_recovery()", StringComparison.OrdinalIgnoreCase)) return n.InRecovery ? "True" : "False";
        if (u.StartsWith("SELECT timeline_id FROM pg_control_checkpoint()", StringComparison.OrdinalIgnoreCase)) return n.Timeline.ToString(CultureInfo.InvariantCulture);
        if (u.StartsWith("SELECT pg_current_wal_lsn()", StringComparison.OrdinalIgnoreCase))
            return n.InRecovery ? throw PgError("55000", "cannot execute pg_current_wal_lsn() during recovery") : LsnText(n.CurrentLsn);
        if (u.StartsWith("SELECT pg_last_wal_receive_lsn()", StringComparison.OrdinalIgnoreCase)) return n.ReceivedLsn is { } r ? LsnText(r) : null;
        if (u.StartsWith("SELECT pg_last_wal_replay_lsn()", StringComparison.OrdinalIgnoreCase)) return n.ReplayLsn is { } p ? LsnText(p) : null;
        if (u.StartsWith("SELECT COALESCE(EXTRACT(EPOCH FROM pg_last_xact_replay_timestamp())", StringComparison.OrdinalIgnoreCase))
            return n.LastReplayUtc is { } t ? ((long)(t - Epoch).TotalSeconds).ToString(CultureInfo.InvariantCulture) : "";
        if (u.StartsWith("SHOW ", StringComparison.OrdinalIgnoreCase)) return Setting(n, u[5..].Trim());
        if (u.StartsWith("SELECT current_setting('", StringComparison.OrdinalIgnoreCase))
            return Setting(n, u[(u.IndexOf('\'') + 1)..u.LastIndexOf('\'')]);
        if (u.StartsWith("SELECT pg_reload_conf()", StringComparison.OrdinalIgnoreCase))
        {
            // 被 ALTER SYSTEM RESET 撤销的项回到出厂缺省，其余 auto.conf 项生效
            foreach (var k in n.AutoConfApplied.Where(k => !n.AutoConf.ContainsKey(k)).ToList())
            {
                if (n.Defaults.TryGetValue(k, out var d)) n.Settings[k] = d;
                else n.Settings.Remove(k);
                n.AutoConfApplied.Remove(k);
            }
            foreach (var kv in n.AutoConf)
            {
                n.Settings[kv.Key] = kv.Value;
                n.AutoConfApplied.Add(kv.Key);
            }
            return "True";
        }
        if (u.StartsWith("SELECT pg_promote(", StringComparison.OrdinalIgnoreCase))
        {
            if (!n.InRecovery) return "False";
            if (n.PromoteReturnsFalse) return "False";
            Promote(n);
            return "True";
        }
        if (u.StartsWith("SELECT pg_create_physical_replication_slot(", StringComparison.OrdinalIgnoreCase))
        {
            var slot = SlotOfCall(u);
            if (n.Slots.ContainsKey(slot)) throw PgError("42710", "replication slot \"" + slot + "\" already exists");
            n.Slots[slot] = new FakeSlot();
            return null;
        }
        if (u.StartsWith("SELECT pg_drop_replication_slot(", StringComparison.OrdinalIgnoreCase))
        {
            var slot = SlotOfCall(u);
            if (!n.Slots.TryGetValue(slot, out var s)) throw PgError("42704", "replication slot \"" + slot + "\" does not exist");
            if (s.Active) throw PgError("55006", "replication slot \"" + slot + "\" is active for PID");
            n.Slots.Remove(slot);
            return null;
        }
        if (u.StartsWith("ALTER SYSTEM SET ", StringComparison.OrdinalIgnoreCase))
        {
            var m = Regex.Match(u, @"^ALTER SYSTEM SET\s+(\w+)\s*=\s*'(.*)'$", RegexOptions.IgnoreCase);
            if (!m.Success) throw PgError("42601", "syntax error");
            n.AutoConf[m.Groups[1].Value] = m.Groups[2].Value;
            return null;
        }
        if (u.StartsWith("ALTER SYSTEM RESET ", StringComparison.OrdinalIgnoreCase))
        {
            n.AutoConf.Remove(u["ALTER SYSTEM RESET ".Length..].Trim());
            return null;
        }
        if (u.StartsWith("SELECT COALESCE(SUM(pg_database_size", StringComparison.OrdinalIgnoreCase))
            return n.DatabaseBytes.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    internal List<Dictionary<string, string>> Rows(FakePgNode n, string sql)
    {
        n.Record(sql);
        if (!n.Running || n.Unreachable) throw Refused(n.Host, n.Port);
        var u = sql.Trim();
        var rows = new List<Dictionary<string, string>>();
        if (u.StartsWith("SELECT status, COALESCE(slot_name, '') AS slot_name", StringComparison.OrdinalIgnoreCase))
        {
            if (n.ReceiverStatus.Length > 0)
                rows.Add(new Dictionary<string, string>
                {
                    ["status"] = n.ReceiverStatus, ["slot_name"] = n.ReceiverSlot,
                    ["sender_host"] = n.StreamTarget?.Host ?? "", ["sender_port"] = (n.StreamTarget?.Port ?? 0).ToString(),
                    ["has_receipt_time"] = "True",
                });
        }
        else if (u.StartsWith("SELECT application_name, state, COALESCE(replay_lsn::text, '') AS replay_lsn", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var s in n.Senders)
                rows.Add(new Dictionary<string, string>
                {
                    ["application_name"] = "hotha", ["state"] = s.State, ["replay_lsn"] = s.Client.ReplayLsn is { } r ? LsnText(r) : "",
                    ["replay_lag"] = "", ["replay_lag_sec"] = "", ["client_addr"] = s.Client.Host,
                });
        }
        else if (u.StartsWith("SELECT active, COALESCE(restart_lsn::text, '') AS restart_lsn", StringComparison.OrdinalIgnoreCase)
                 && u.Contains("FROM pg_replication_slots WHERE slot_name = '", StringComparison.OrdinalIgnoreCase))
        {
            var slot = SlotOfWhere(u);
            if (n.Slots.TryGetValue(slot, out var s))
                rows.Add(new Dictionary<string, string>
                {
                    ["active"] = s.Active ? "True" : "False", ["restart_lsn"] = s.RestartLsn,
                    ["wal_status"] = s.Lost ? "lost" : "reserved",
                });
        }
        else if (u.StartsWith("SELECT setting, COALESCE(unit, '') AS unit, source FROM pg_settings WHERE name = '", StringComparison.OrdinalIgnoreCase))
        {
            var name = Regex.Match(u, @"name = '([^']+)'").Groups[1].Value;
            if (n.Settings.TryGetValue(name, out var setting) || n.Defaults.TryGetValue(name, out setting))
                rows.Add(new Dictionary<string, string>
                {
                    ["setting"] = setting!, ["unit"] = n.GucMeta.TryGetValue(name, out var meta) ? meta.Unit : "", ["source"] = meta.Source,
                });
        }
        else if (u.StartsWith("SELECT type, database, user_name", StringComparison.OrdinalIgnoreCase))
        {
            rows.AddRange(n.HbaRules);
        }
        return rows;
    }

    // ---- 实例生命周期 ----

    /// <summary>启动假实例：解析 data 目录的 standby 配置（连接串按 libpq 规则解析——引用写错在这里就会「启动失败」），
    /// 决定恢复态；之后由 Refresh 建立流复制。</summary>
    public string? Start(FakePgNode n)
    {
        if (n.StartFailure is not null) return n.StartFailure;
        var ver = new PgVersion(int.Parse(n.Major, CultureInfo.InvariantCulture), 0);
        string? recoveryConf = null;
        var autoConf = Path.Combine(n.DataDir, "postgresql.auto.conf");
        var signal = File.Exists(Path.Combine(n.DataDir, "standby.signal"));
        if (!ver.UsesStandbySignal)
            recoveryConf = File.Exists(Path.Combine(n.DataDir, "recovery.conf")) ? File.ReadAllText(Path.Combine(n.DataDir, "recovery.conf")) : null;
        if (ver.UsesStandbySignal && File.Exists(Path.Combine(n.DataDir, "recovery.conf")))
            return "FATAL: configuration file \"recovery.conf\" is not supported"; // PG12+ 拒绝启动
        if (recoveryConf is not null)
        {
            // PG11-：recovery.conf 只接受恢复参数，其它 GUC（如 port）启动即 FATAL（PG11 真实引擎实测）
            foreach (var rawLine in recoveryConf.Split('\n'))
            {
                var t = rawLine.Trim();
                if (t.Length == 0 || t[0] == '#') continue;
                var name = t.Split(new[] { '=' })[0].Trim();
                if (!RecoveryParams.Contains(name))
                    return "FATAL: unrecognized recovery parameter \"" + name + "\"";
            }
        }
        var standby = (signal || recoveryConf is not null) && !n.IgnoreStandbyConfig;
        n.InRecovery = standby || n.ForceInRecovery;
        n.Running = true;
        n.Senders.Clear();
        foreach (var s in n.Slots.Values) s.Active = false;
        n.ReceiverStatus = "";
        if (standby)
        {
            var text = recoveryConf ?? (File.Exists(autoConf) ? File.ReadAllText(autoConf) : "");
            try
            {
                var conn = Guc(text, "primary_conninfo");
                var parts = conn is null ? new Dictionary<string, string>() : ParseConnInfo(conn);
                n.StreamTarget = parts.TryGetValue("host", out var h) && parts.TryGetValue("port", out var p)
                    && int.TryParse(p, out var port) ? Nodes.FirstOrDefault(x => x.Host == h && x.Port == port) : null;
                n.StreamPassword = parts.TryGetValue("password", out var pw) ? pw : "";
                n.StreamSlot = Guc(text, "primary_slot_name") ?? "";
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                n.Running = false;
                return "FATAL: configuration file contains errors: " + ex.Message;
            }
        }
        Refresh();
        return null;
    }

    public void Stop(FakePgNode n)
    {
        n.Running = false;
        Refresh();
    }

    public void Promote(FakePgNode n)
    {
        n.InRecovery = false;
        n.Timeline++;
        TryDelete(Path.Combine(n.DataDir, "standby.signal"));
        TryDelete(Path.Combine(n.DataDir, "recovery.conf"));
        n.ReceiverStatus = "";
        Refresh();
    }

    /// <summary>主库写入：推进 WAL 位点；流备立即跟上（除非设置了 LagBytes）。</summary>
    public void Write(FakePgNode primary, int records = 1)
    {
        if (!primary.Running || primary.InRecovery) throw new InvalidOperationException("只有运行中的主库能写入");
        primary.CurrentLsn += 8192UL * (uint)records;
        primary.LastWriteUtc = DateTime.UtcNow;
        Refresh();
    }

    /// <summary>按各实例的 standby 配置重算流复制状态：谁在 streaming、谁的槽被占用、pg_stat_replication 有谁。</summary>
    public void Refresh()
    {
        foreach (var n in Nodes)
        {
            n.Senders.Clear();
            foreach (var s in n.Slots.Values) s.Active = false;
        }
        foreach (var s in Nodes.Where(x => x.Running && x.InRecovery))
        {
            var t = s.StreamTarget;
            var slotOk = s.StreamSlot.Length == 0
                || (t is not null && t.Slots.TryGetValue(s.StreamSlot, out var slot) && !slot.Lost);
            if (t is null || !slotOk || !t.Running || t.InRecovery
                || t.Password != s.StreamPassword
                || t.RejectReplication || t.NoReplicationPrivilege)
            {
                s.ReceiverStatus = ""; // 接收器进程连不上就退出，重连间隔里没有行
                continue;
            }
            s.ReceiverStatus = s.ReceiverStatusOverride ?? "streaming";
            s.ReceivedLsn = t.CurrentLsn;
            s.ReplayLsn = LagBytes > 0 && t.CurrentLsn > LagBytes ? t.CurrentLsn - LagBytes : t.CurrentLsn;
            s.LastReplayUtc = t.LastWriteUtc;
            if (s.ReceiverStatusOverride is not null) continue; // startup/catchup：复制连接还没建立，主库侧看不到 walsender
            t.Senders.Add(new FakeWalSender { Client = s });
            if (s.StreamSlot.Length > 0)
            {
                var targetSlot = t.Slots[s.StreamSlot];
                targetSlot.Active = true;
                targetSlot.RestartLsn = LsnText(s.ReplayLsn!.Value);
            }
        }
    }

    // ---- 配置文件解析（libpq 连接串 / GUC 行）----

    /// <summary>从配置文本里取 name = 'value' 的值，按 PG 读 GUC 字符串的规则反转义（PG10~17 实测：
    /// '' → '，\x → x；未转义的 ' 结束字符串，其后还有内容即语法错误 → 抛 FormatException，实例「启动失败」）。</summary>
    internal static string? Guc(string text, string name)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq < 0 || !line.Substring(0, eq).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var v = line[(eq + 1)..].Trim();
            if (v[0] != '\'') return v;
            var sb = new StringBuilder();
            var i = 1;
            while (i < v.Length)
            {
                var c = v[i];
                if (c == '\\')
                {
                    if (i + 1 >= v.Length) throw new FormatException("syntax error in configuration file: stray backslash");
                    i++;
                    sb.Append(v[i]);
                    i++;
                }
                else if (c == '\'')
                {
                    if (i + 1 < v.Length && v[i + 1] == '\'') { sb.Append('\''); i += 2; }
                    else break; // 字符串结束
                }
                else { sb.Append(c); i++; }
            }
            if (i >= v.Length) throw new FormatException("unterminated quoted string in configuration file");
            if (v[(i + 1)..].Trim().Length > 0) throw new FormatException("syntax error in configuration file: trailing data after quoted string");
            return sb.ToString();
        }
        return null;
    }

    private static readonly HashSet<string> RecoveryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "restore_command", "archive_cleanup_command", "recovery_end_command", "recovery_target", "recovery_target_lsn",
        "recovery_target_name", "recovery_target_time", "recovery_target_xid", "recovery_target_inclusive",
        "recovery_target_action", "recovery_target_timeline", "pause_at_recovery_target", "primary_conninfo",
        "primary_slot_name", "trigger_file", "standby_mode",
    };

    /// <summary>libpq Keyword/Value 连接串解析（官方规则：值两端空白忽略；单引号包裹的值内 \' 与 \\ 为转义，
    /// '' 也按字面单引号处理；未包裹的值到下一个空白为止）。解析失败抛 FormatException。</summary>
    internal static Dictionary<string, string> ParseConnInfo(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (true)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var eq = s.IndexOf('=', i);
            if (eq < 0) throw new FormatException("missing \"=\" in connection info string");
            var key = s[i..eq].Trim();
            i = eq + 1;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            string value;
            if (i < s.Length && s[i] == '\'')
            {
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < s.Length)
                {
                    var c = s[i];
                    if (c == '\\')
                    {
                        i++;
                        if (i >= s.Length) throw new FormatException("out of memory");
                        sb.Append(s[i]);
                        i++;
                    }
                    else if (c == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i += 2; }
                        else { i++; closed = true; break; }
                    }
                    else { sb.Append(c); i++; }
                }
                if (!closed) throw new FormatException("unterminated quoted string in connection info string");
                value = sb.ToString();
            }
            else
            {
                var start = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                value = s[start..i];
                if (value.Length == 0) throw new FormatException("missing \"=\" in connection info string");
            }
            d[key] = value;
        }
        return d;
    }

    // ---- 假的 pg 工具 ----

    private static string? Opt(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i] == name && i + 1 < args.Count) return args[i + 1];
        return null;
    }

    private static string? Prefixed(IReadOnlyList<string> args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];

    private Task<(int, string)> RunTool(string exe, IReadOnlyList<string> args, string password, CancellationToken ct)
    {
        var name = Path.GetFileName(exe).ToLowerInvariant();
        lock (_toolsLock) _toolCalls.Add(name + " " + string.Join(" ", args));
        (int, string) result = name switch
        {
            "pg_basebackup.exe" => BaseBackup(args, password),
            "pg_rewind.exe" => Rewind(args, password),
            "pg_ctl.exe" => Ctl(args),
            "psql.exe" => Psql(args, password),
            _ => (127, $"{name}: 假世界不认识这个工具"),
        };
        return Task.FromResult(result);
    }

    private (int, string) BaseBackup(IReadOnlyList<string> args, string password)
    {
        var host = Opt(args, "-h") ?? "";
        var port = int.Parse(Opt(args, "-p") ?? "5432", CultureInfo.InvariantCulture);
        var dest = Opt(args, "-D")!;
        var slot = Prefixed(args, "--slot=") ?? "";
        var source = Nodes.FirstOrDefault(n => n.Host == host && n.Port == port);
        if (source is null || !source.Running) return (1, "pg_basebackup: error: could not connect to server: Connection refused");
        if (password != source.Password) return (1, "pg_basebackup: error: FATAL:  password authentication failed for user \"postgres\"");
        if (BaseBackupFails) return (1, BaseBackupError);
        if (Directory.Exists(dest) && Directory.GetFileSystemEntries(dest).Length > 0)
            return (1, $"pg_basebackup: error: directory \"{dest}\" exists but is not empty");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "PG_VERSION"), source.Major + "\n");
        File.WriteAllText(Path.Combine(dest, "backup_label"), "START WAL LOCATION: 0/1000028 (file 000000010000000000000001)\n");
        File.WriteAllText(Path.Combine(dest, "base_1"), new string('x', 64)); // 业务数据的占位
        foreach (var f in new[] { "postgresql.conf", "pg_hba.conf", "pg_ident.conf", "postgresql.auto.conf" })
        {
            var p = Path.Combine(source.DataDir, f);
            if (File.Exists(p)) File.Copy(p, Path.Combine(dest, f));
        }
        if (args.Contains("-R"))
        {
            var conn = $"host={host} port={port} user={Opt(args, "-U") ?? "postgres"} password={password}";
            if (int.Parse(source.Major, CultureInfo.InvariantCulture) >= 12)
            {
                File.WriteAllText(Path.Combine(dest, "standby.signal"), "");
                File.WriteAllText(Path.Combine(dest, "postgresql.auto.conf"),
                    $"primary_conninfo = '{conn}'\nprimary_slot_name = '{slot}'\n");
            }
            else
            {
                // PG11- 的 -R 写 recovery.conf，只带 standby_mode 与 primary_conninfo（不带槽名）
                File.WriteAllText(Path.Combine(dest, "recovery.conf"), $"standby_mode = 'on'\nprimary_conninfo = '{conn}'\n");
            }
        }
        source.BaseBackupCalls++;
        return (0, "");
    }

    private (int, string) Rewind(IReadOnlyList<string> args, string password)
    {
        var targetDir = Opt(args, "-D")!;
        var conn = ParseConnInfo(Prefixed(args, "--source-server=")!);
        var source = Nodes.FirstOrDefault(n => n.Host == conn["host"] && n.Port.ToString(CultureInfo.InvariantCulture) == conn["port"]);
        var target = Nodes.FirstOrDefault(n => SamePath(n.DataDir, targetDir));
        if (target is null) return (1, "pg_rewind: error: target data directory is not a PostgreSQL data directory");
        if (target.Running) return (1, "pg_rewind: error: target server must be shut down cleanly");
        if (source is null || !source.Running) return (1, "pg_rewind: error: could not connect to server: Connection refused");
        if (password != source.Password) return (1, "pg_rewind: error: FATAL:  password authentication failed");
        if (RewindFails || source.InRecovery) return (1, RewindError);

        // 真实 pg_rewind（PG16 实测）：把源库的整套配置文件拷到目标；删除目标里源库没有的文件/目录
        var divergedTimeline = target.Timeline;
        target.InRecovery = false;
        target.Timeline = source.Timeline;
        target.ReceiverStatus = "";
        foreach (var f in new[] { "postgresql.conf", "pg_hba.conf", "pg_ident.conf", "postgresql.auto.conf" })
        {
            var src = Path.Combine(source.DataDir, f);
            var dst = Path.Combine(target.DataDir, f);
            TryDelete(dst);
            if (File.Exists(src)) File.Copy(src, dst);
        }
        foreach (var entry in Directory.GetFileSystemEntries(target.DataDir))
        {
            var fileName = Path.GetFileName(entry);
            if (fileName.StartsWith("hotha", StringComparison.OrdinalIgnoreCase) || fileName is "standby.signal" or "recovery.conf")
                TryDelete(entry);
        }
        // 真实 pg_rewind 的进度输出（12+ 走 stdout 的 pg_log_info，10/11 走 stderr）：分叉位点是量化本地写入丢失的唯一来源
        const string diverged = "0/3000148";
        return (0, "pg_rewind: connected to server\npg_rewind: servers diverged at WAL location " + diverged
            + " on timeline " + divergedTimeline + "\npg_rewind: rewinding from lsx " + diverged + " to " + LsnText(source.CurrentLsn)
            + "\npg_rewind: reading source server list\npg_rewind: done!");
    }

    private (int, string) Ctl(IReadOnlyList<string> args)
    {
        var verb = args[0];
        var node = Nodes.FirstOrDefault(n => SamePath(n.DataDir, Opt(args, "-D")!));
        if (node is null) return (1, $"pg_ctl: directory \"{Opt(args, "-D")}\" is not a data directory");
        switch (verb)
        {
            case "promote":
                if (!node.Running) return (1, "pg_ctl: PID file does not exist");
                if (!node.InRecovery) return (0, "");
                Promote(node);
                return (0, "");
            case "stop":
                if (node.StopFailure is not null) return (1, node.StopFailure);
                Stop(node);
                return (0, "");
            case "start":
                var err = Start(node);
                return err is null ? (0, "") : (1, "pg_ctl: could not start server\n" + err);
            default:
                return (1, "pg_ctl: unrecognized operation mode " + verb);
        }
    }

    private (int, string) Psql(IReadOnlyList<string> args, string password)
    {
        var d = Opt(args, "-d")!;
        var replication = d.IndexOf("replication=true", StringComparison.OrdinalIgnoreCase) >= 0;
        var conn = ParseConnInfo(d.Replace(" replication=true", ""));
        var node = Nodes.FirstOrDefault(n => n.Host == conn["host"] && n.Port.ToString(CultureInfo.InvariantCulture) == conn["port"]);
        if (node is null || !node.Running) return (2, "psql: error: connection refused");
        if (password != node.Password)
            return (2, "psql: error: FATAL:  password authentication failed for user \"" + (conn.TryGetValue("user", out var u) ? u : "") + "\"");
        if (replication && node.NoReplicationPrivilege)
            return (2, "psql: error: FATAL:  permission denied to start WAL sender\nDETAIL:  Only roles with the REPLICATION attribute may start a WAL sender process.");
        if (replication && node.RejectReplication)
            return (2, "psql: error: FATAL:  no pg_hba.conf entry for replication connection from host \"" + node.Host + "\"");
        return (0, "7712267370239291426|" + node.Timeline + "|" + LsnText(node.CurrentLsn) + "|");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 测试环境的尽力清理 */ }
    }
}

/// <summary>假的 Windows 服务控制：按服务名映射到假实例。</summary>
internal sealed class FakeInstanceControl : IPgInstanceControl
{
    private readonly FakePgWorld _world;
    internal FakeInstanceControl(FakePgWorld world) => _world = world;

    private FakePgNode Find(string serviceName) =>
        Current() is { ServiceName.Length: > 0 } cur && cur.ServiceName == serviceName ? cur
        : _world.Nodes.FirstOrDefault(n => n.ServiceName == serviceName)
        ?? throw new InvalidOperationException($"假世界里没有服务 {serviceName}");

    private FakePgNode? Current()
    {
        var cfg = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        return _world.Nodes.FirstOrDefault(n => n.ServiceName.Length > 0 && !string.IsNullOrEmpty(cfg)
            && FakePgWorld.SamePath(Path.GetDirectoryName(n.DataDir)!, cfg));
    }

    public List<string> FindServiceNames() => Current() is { } n ? new List<string> { n.ServiceName } : new List<string>();

    public string? PickService(List<string> services, PgVersion? ver) =>
        ver is null ? services.FirstOrDefault()
        : services.FirstOrDefault(s => s.Equals($"postgresql-x64-{ver.Major}", StringComparison.OrdinalIgnoreCase)) ?? services.FirstOrDefault();

    public string? ProbeDataDir(string serviceName)
    {
        var n = Find(serviceName);
        return n.DataDirProbeGarbled ? n.DataDir + "优选" : n.DataDir;
    }

    public string? QueryState(string serviceName) => Find(serviceName).Running ? "RUNNING" : "STOPPED";

    public Task<string?> StopAsync(string serviceName, TimeSpan? timeout = null)
    {
        var n = Find(serviceName);
        if (n.StopFailure is not null) return Task.FromResult<string?>(n.StopFailure);
        _world.Stop(n);
        return Task.FromResult<string?>(null);
    }

    public Task<string?> StartAsync(string serviceName, TimeSpan? timeout = null) =>
        Task.FromResult(_world.Start(Find(serviceName)));
}

/// <summary>假的跨节点传输通道：远端绝对路径按「发送方配置根目录 → 接收方配置根目录」换算后落真实文件。</summary>
public sealed class FakePgTransfer : ISyncTransfer
{
    public readonly string FromRoot;
    public readonly string ToRoot;
    public readonly List<string> Ops = new();
    public bool Online = true;

    public FakePgTransfer(string fromRoot, string toRoot)
    {
        FromRoot = fromRoot;
        ToRoot = toRoot;
    }

    internal string Map(string remotePath)
    {
        var rel = Ha.Core.Support.PathCompat.GetRelativePath(FromRoot, remotePath);
        return Path.GetFullPath(Path.Combine(ToRoot, rel));
    }

    private void Ensure()
    {
        if (!Online) throw new IOException("对端传输通道不可用");
    }

    public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("pull " + Path.GetFileName(remotePath));
        return Task.FromResult<Stream>(File.OpenRead(Map(remotePath)));
    }

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("push " + Path.GetFileName(remotePath));
        var target = Map(remotePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(localPath, target, true);
        return Task.CompletedTask;
    }

    public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("stat " + remotePath);
        if (remotePath == "/") return Task.FromResult<RemoteFileInfo?>(null);
        var p = Map(remotePath);
        return Task.FromResult(File.Exists(p) ? new RemoteFileInfo(p, false, new FileInfo(p).Length, File.GetLastWriteTimeUtc(p)) : null);
    }

    public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) => Task.FromResult(new List<RemoteFileInfo>());

    public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("delete " + Path.GetFileName(remotePath));
        var p = Map(remotePath);
        if (File.Exists(p)) File.Delete(p);
        return Task.CompletedTask;
    }

    public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        Ensure();
        Ops.Add("mkdir " + remoteDir);
        Directory.CreateDirectory(Map(remoteDir));
        return Task.CompletedTask;
    }
}

/// <summary>一个「节点」：自己的配置目录（HOTHA_CONFIG_DIR 指向它）、假实例及其 data 目录。</summary>
public sealed class PgTestNode
{
    public PgTestNode(string configDir, FakePgNode db, string binDir)
    {
        ConfigDir = configDir;
        Db = db;
        BinDir = binDir;
        Db.DataDir = Path.Combine(configDir, "pgdata");
        Directory.CreateDirectory(Db.DataDir);
        File.WriteAllText(Path.Combine(Db.DataDir, "PG_VERSION"), Db.Major + "\n");
        File.WriteAllText(Path.Combine(Db.DataDir, "postgresql.conf"), "# local postgresql.conf\nshared_buffers = '128MB'\n");
        File.WriteAllText(Path.Combine(Db.DataDir, "pg_hba.conf"), "# local pg_hba.conf\nhost all all all md5\n");
        File.WriteAllText(Path.Combine(Db.DataDir, "pg_ident.conf"), "# local pg_ident.conf\n");
        File.WriteAllText(Path.Combine(Db.DataDir, "postgresql.auto.conf"), "# Do not edit this file manually!\nwork_mem = '8MB'\n");
        File.WriteAllText(Path.Combine(Db.DataDir, "base_1"), new string('x', 64));
    }

    public string ConfigDir { get; }
    public FakePgNode Db { get; }
    public string BinDir { get; }
    public string SeedDirFor(string jobId) => Path.Combine(ConfigDir, "pg-seed", jobId);
}

/// <summary>
/// 每个 PG 测试类自备的临时环境：HOTHA_CONFIG_DIR 指到临时目录（构造时保存、Dispose 时恢复成原值）。
/// Provider 的种子目录、状态文件都跟着配置目录走，不会写到宿主机真实的 %ProgramData%\HotHA。
/// 等待类常量在构造时收紧（用例秒级跑完），Dispose 时还原成生产值。
/// </summary>
public abstract class PgEnvBase : IDisposable
{
    protected readonly string Root;
    private readonly string? _oldConfigDir;
    private readonly List<(string Level, string Message)> _events = new();
    private readonly FakePgWorld _world = new();
    private bool _disposed;

    protected PgEnvBase()
    {
        Root = Path.Combine(Path.GetTempPath(), "hotha-pgtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        _oldConfigDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", Root);
        try
        {
            // 别的测试类可能留下 HotHA 服务的 ambient 状态
            SyncRuntime.Configure(null, null, null);
        }
        catch { /* 无关 */ }
        TightenForTests();
        _world.Attach();
        Ha.Sync.PostgreSql.EventSink.OnEvent += Capture;
    }

    private void Capture(string level, string message) { lock (_events) _events.Add((level, message)); }

    protected FakePgWorld World => _world;

    /// <summary>建一个节点：配置目录 + 假实例（已注册同名服务）+ 放着 pg 工具占位 exe 的 bin 目录。</summary>
    protected PgTestNode Node(string name, int port, string major = "16", string password = "pw", string peerPort = "", string host = "127.0.0.1")
    {
        var dir = Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        var bin = Path.Combine(dir, "bin");
        Directory.CreateDirectory(bin);
        foreach (var t in new[] { "pg_basebackup", "pg_rewind", "pg_ctl", "psql" })
            File.WriteAllBytes(Path.Combine(bin, t + ".exe"), Array.Empty<byte>());
        var db = new FakePgNode
        {
            Host = host, Port = port, Major = major, Password = password,
            ServiceName = "postgresql-x64-" + major, DataDir = Path.Combine(dir, "pgdata"),
        };
        if (int.Parse(major, CultureInfo.InvariantCulture) >= 13) db.Defaults["max_slot_wal_keep_size"] = "-1";
        else db.Defaults["wal_keep_segments"] = "0";
        _world.Nodes.Add(db);
        return new PgTestNode(dir, db, bin);
    }

    /// <summary>当前进程当作某个节点执行（HOTHA_CONFIG_DIR 即该节点的配置目录；传输通道指向对端；调用结束还原）。</summary>
    protected static async Task As(PgTestNode node, PgTestNode peer, Func<Task> action)
    {
        var old = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", node.ConfigDir);
        var oldXfer = SyncRuntime.Transfer;
        var oldPeer = SyncRuntime.PeerAddress;
        var oldSelf = SyncRuntime.SelfName;
        SyncRuntime.Configure(new FakePgTransfer(node.ConfigDir, peer.ConfigDir), peer.Db.Host, Path.GetFileName(node.ConfigDir));
        try { await action(); }
        finally
        {
            SyncRuntime.Configure(oldXfer, oldPeer, oldSelf);
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", old);
        }
    }

    /// <summary>同上，但不开传输通道（单节点用例）。</summary>
    protected static async Task As(PgTestNode node, Func<Task> action)
    {
        var old = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", node.ConfigDir);
        try { await action(); }
        finally { Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", old); }
    }

    /// <summary>PG 任务定义：本机实例端口、对端端口、账号口令、工具目录。</summary>
    protected static SyncJobDefinition Job(PgTestNode self, PgTestNode peer, string id, string slot = "hotha_slot") => new()
    {
        Id = id, Kind = SyncKind.PostgreSql, Name = "pg-" + id,
        Settings = new Dictionary<string, string>
        {
            [PgSettingKeys.Host] = self.Db.Host, [PgSettingKeys.Port] = self.Db.Port.ToString(),
            [PgSettingKeys.PeerHost] = peer.Db.Host, [PgSettingKeys.PeerPort] = peer.Db.Port.ToString(),
            [PgSettingKeys.User] = "postgres", [PgSettingKeys.Password] = self.Db.Password,
            [PgSettingKeys.BinDir] = self.BinDir, [PgSettingKeys.SlotName] = slot,
            [PgSettingKeys.DataDir] = self.Db.DataDir,
        },
    };

    protected List<(string Level, string Message)> Events() { lock (_events) return _events.ToList(); }

    protected void ClearEvents() { lock (_events) _events.Clear(); }

    protected bool HasEvent(string level, string fragment) =>
        Events().Any(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));

    /// <summary>等待类常量的生产值：用例临时收紧它们，Dispose 时在这里还原。</summary>
    protected static void RestoreDefaults()
    {
        PostgreSqlSyncProvider.SeedBackoffFloor = TimeSpan.FromMinutes(1);
        PostgreSqlSyncProvider.SeedBackoffCeiling = TimeSpan.FromMinutes(30);
        PostgreSqlSyncProvider.SeedDeliveryPatience = TimeSpan.FromMinutes(60);
        PostgreSqlSyncProvider.SeedImportFloor = TimeSpan.FromSeconds(30);
        PostgreSqlSyncProvider.RestoreHandshakeWindow = TimeSpan.FromSeconds(30);
        PostgreSqlSyncProvider.RejoinHandshakeWindow = TimeSpan.FromSeconds(30);
        PostgreSqlSyncProvider.SlotCheckInterval = TimeSpan.FromMinutes(1);
        PostgreSqlSyncProvider.EventEmitInterval = TimeSpan.FromMinutes(5);
        PostgreSqlSyncProvider.PromoteWaitSeconds = 60;
        PostgreSqlSyncProvider.RoleConfirmWindow = TimeSpan.FromSeconds(15);
        PostgreSqlSyncProvider.DrainPollInterval = TimeSpan.FromMilliseconds(250);
        PostgreSqlSyncProvider.DiskSpaceOverride = null;
        PostgreSqlSyncProvider.ReplicationProbeOverride = null;
        PostgreSqlSyncProvider.TcpProbeOverride = null;
        PostgreSqlSyncProvider.InstanceControlOverride = null;
        PgTools.ProgramFilesRootsOverride = null;
        PgTools.SkipPathLookup = false;
    }

    private static void TightenForTests()
    {
        RestoreDefaults();
        PostgreSqlSyncProvider.SeedBackoffFloor = TimeSpan.FromSeconds(1);
        PostgreSqlSyncProvider.SeedBackoffCeiling = TimeSpan.FromSeconds(2);
        PostgreSqlSyncProvider.SeedDeliveryPatience = TimeSpan.FromSeconds(4);
        PostgreSqlSyncProvider.SeedImportFloor = TimeSpan.FromSeconds(1);
        PostgreSqlSyncProvider.RestoreHandshakeWindow = TimeSpan.FromSeconds(3);
        PostgreSqlSyncProvider.RejoinHandshakeWindow = TimeSpan.FromSeconds(3);
        PostgreSqlSyncProvider.SlotCheckInterval = TimeSpan.FromMilliseconds(200);
        PostgreSqlSyncProvider.EventEmitInterval = TimeSpan.FromMilliseconds(300);
        PostgreSqlSyncProvider.PromoteWaitSeconds = 1;
        PostgreSqlSyncProvider.RoleConfirmWindow = TimeSpan.FromSeconds(1);
        PostgreSqlSyncProvider.DrainPollInterval = TimeSpan.FromMilliseconds(20);
    }

    protected static async Task Until(Func<bool> condition, TimeSpan budget, string what)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.True(condition(), $"{what}：{budget.TotalSeconds:0.#}s 内未成立");
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Ha.Sync.PostgreSql.EventSink.OnEvent -= Capture;
        FakePgWorld.Detach();
        SyncRuntime.Configure(null, null, null);
        RestoreDefaults();
        if (_oldConfigDir is not null) Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldConfigDir);
        else Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", null);
        try { Directory.Delete(Root, true); } catch { /* 清理尽力而为 */ }
    }
}
