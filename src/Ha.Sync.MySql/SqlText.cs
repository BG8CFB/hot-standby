using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ha.Core.Support;

namespace Ha.Sync.MySql;

/// <summary>MySQL 版本能力集：由 SELECT VERSION() 结果推导，决定 SQL 语法分支（纯函数，可单测）。</summary>
/// <param name="Major">大版本号（5/8/9）。</param>
/// <param name="Minor">小版本号。</param>
/// <param name="Patch">修订号。</param>
public readonly record struct MySqlVersion(int Major, int Minor, int Patch) : IComparable<MySqlVersion>
{
    /// <summary>解析 "8.0.36"、"5.7.44-log"、"10.11.6-MariaDB" 等形式（后缀截断）；失败抛 FormatException。</summary>
    public static MySqlVersion Parse(string versionString)
    {
        if (string.IsNullOrWhiteSpace(versionString)) throw new FormatException("版本号为空");
        var span = versionString.Trim();
        int end = span.IndexOf('-');
        if (end >= 0) span = span[..end];
        var parts = span.ToString().Split('.');
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor))
            throw new FormatException($"无法解析 MySQL 版本号: {versionString}");
        int.TryParse(parts.Length > 2 ? parts[2] : "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var patch);
        return new MySqlVersion(major, minor, patch);
    }

    public int CompareTo(MySqlVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    public static bool operator >=(MySqlVersion a, MySqlVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(MySqlVersion a, MySqlVersion b) => a.CompareTo(b) <= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    /// <summary>≥8.0.23（含 8.4/9.x）：REPLICA 术语（CHANGE REPLICATION SOURCE TO / SHOW REPLICA STATUS / START REPLICA）。</summary>
    public bool UsesReplicaSyntax => this >= new MySqlVersion(8, 0, 23);

    /// <summary>≥8.0.26：CHANGE REPLICATION SOURCE TO 支持 GET_SOURCE_PUBLIC_KEY（caching_sha2_password 复制握手需要）。</summary>
    public bool SupportsGetSourcePublicKey => this >= new MySqlVersion(8, 0, 26);

    /// <summary>≥8.0.26：mysqldump 才有 --source-data（8.0.23-8.0.25 仍是 --master-data，尽管 SQL 侧已改名）。</summary>
    public bool SupportsSourceDataDump => this >= new MySqlVersion(8, 0, 26);

    /// <summary>≥8.4.0：SHOW BINARY LOG STATUS 取代 SHOW MASTER STATUS（旧语法在 8.x 仍可用）。</summary>
    public bool PrefersBinaryLogStatus => this >= new MySqlVersion(8, 4, 0);

    /// <summary>本 Provider 声明支持的大版本（5.7 与 8.x；9.x 语法同 8.4 一并放行）。</summary>
    public bool IsSupported => (Major == 5 && Minor == 7) || Major is 8 or 9;
}

/// <summary>SHOW REPLICA STATUS / SHOW SLAVE STATUS 一行的解析结果容器（列名忽略大小写，新旧两套列名都接受）。</summary>
public sealed class MySqlRow : Dictionary<string, string>
{
    public MySqlRow() : base(StringComparer.OrdinalIgnoreCase) { }
}

/// <summary>binlog 写入坐标（mysqldump 头注释 / SHOW MASTER STATUS 产物）。</summary>
public readonly record struct DumpCoordinates(string LogFile, long LogPos);

/// <summary>SHOW REPLICA STATUS 解析出的结构化从库状态。</summary>
public readonly record struct ReplicaStatus(
    bool IoRunning,
    bool SqlRunning,
    long? SecondsBehind,
    string LastError,
    string GtidExecuted,
    string GtidRetrieved)
{
    public bool HasError => !string.IsNullOrEmpty(LastError);
}

/// <summary>
/// SQL 文本构造与状态解析的纯函数集（不触库、不持状态，全部可单测）。
/// 安全规则：
/// 1. 库名等标识符必须过 QuoteIdentifier 白名单校验，禁止直接拼接。
/// 2. 无法参数化的语句内字符串值（如 CHANGE REPLICATION 里的 PASSWORD）用 EscapeLiteral 转义；
///    该类语句文本含密码，绝不能写入日志。
/// </summary>
public static class SqlText
{
    private static readonly string[] SystemDatabases =
        { "mysql", "information_schema", "performance_schema", "sys" };

    private static bool IsIdentifierChar(char c) => CharCompat.IsAsciiLetterOrDigit(c) || c == '_' || c == '$';

    /// <summary>校验标识符（库名）白名单：非法字符（引号/分号/空格/横杠等）抛 ArgumentException——
    /// 宁拒勿险；≥U+4E00 的 CJK 库名放行。校验通过返回原名（CLI 参数直传用：无 shell 参与时
    /// 反引号会被 mysqldump 当作库名的一部分，e2e 实测 1049 Unknown database）。</summary>
    public static string ValidateIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
            throw new ArgumentException($"非法的 MySQL 标识符: '{name}'", nameof(name));
        foreach (var c in name)
            if (!IsIdentifierChar(c) && c < 0x4E00)
                throw new ArgumentException($"非法的 MySQL 标识符: '{name}'", nameof(name));
        return name;
    }

    /// <summary>校验并反引号包裹标识符（库名），用于 SQL 文本内拼接（CLI 参数一律用 ValidateIdentifier）。</summary>
    public static string QuoteIdentifier(string name) => $"`{ValidateIdentifier(name)}`";

    /// <summary>单引号字符串字面量转义（反斜杠与单引号双写）。</summary>
    public static string EscapeLiteral(string value) => "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";

    /// <summary>CHANGE 命令内字段前缀：8.0.23+ 用 SOURCE_，旧版用 MASTER_。</summary>
    public static string SourceKeyword(MySqlVersion v) => v.UsesReplicaSyntax ? "SOURCE" : "MASTER";

    /// <summary>
    /// 构造「确保本机存在复制账号」（升主路径执行；Hyper-V 双 VM 矩阵实测缺陷）：
    /// 备机的 mysql 系统库独立初始化、初始种子只导业务库 → 方向翻转后新主上没有 repl 账号，
    /// 原主降级重挂 CHANGE REPLICATION 时认证失败 → 副本永挂不上 → 接管前置守卫永久阻断回切。
    /// 幂等（CREATE USER IF NOT EXISTS）；授权词实测（8.0.46 实机验证）：GRANT 权限名在 5.7~8.x
    /// 全系仍是 REPLICATION SLAVE——8.0.23 的 REPLICA 改名只覆盖复制命令/状态（CHANGE REPLICATION
    /// SOURCE / SHOW REPLICA STATUS 等），并未引入权限别名，写 REPLICATION REPLICA 直接 1064 语法错。
    /// 文本含密码，禁止入日志。
    /// </summary>
    public static string BuildEnsureReplicationUser(MySqlVersion v, string user, string password) =>
        $"CREATE USER IF NOT EXISTS {EscapeLiteral(user)}@'%' IDENTIFIED BY {EscapeLiteral(password)}; "
        + $"GRANT REPLICATION SLAVE ON *.* TO {EscapeLiteral(user)}@'%'; FLUSH PRIVILEGES";

    /// <summary>
    /// 构造 CHANGE REPLICATION SOURCE TO / CHANGE MASTER TO（在从库侧执行）。
    /// GTID 模式加 AUTO_POSITION；位点模式必须给 logFile/logPos。返回文本含密码，禁止入日志。
    /// </summary>
    public static string BuildChangeReplication(
        MySqlVersion v, string host, int port, string user, string password,
        bool gtid, string? logFile = null, long? logPos = null, int connectRetrySeconds = 10)
    {
        var p = SourceKeyword(v);
        var sb = new StringBuilder();
        sb.Append(v.UsesReplicaSyntax ? "CHANGE REPLICATION SOURCE TO " : "CHANGE MASTER TO ");
        sb.Append($"{p}_HOST={EscapeLiteral(host)}, {p}_PORT={port}, {p}_USER={EscapeLiteral(user)}, {p}_PASSWORD={EscapeLiteral(password)}");
        sb.Append($", {p}_CONNECT_RETRY={connectRetrySeconds}");
        if (v.UsesReplicaSyntax && v.SupportsGetSourcePublicKey)
            sb.Append(", GET_SOURCE_PUBLIC_KEY=1");
        if (gtid)
        {
            sb.Append(v.UsesReplicaSyntax ? ", SOURCE_AUTO_POSITION=1" : ", MASTER_AUTO_POSITION=1");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(logFile)) throw new ArgumentException("非 GTID 模式必须提供 binlog 文件名", nameof(logFile));
            if (logPos is not > 0) throw new ArgumentException("非 GTID 模式必须提供有效位点", nameof(logPos));
            sb.Append($", {p}_LOG_FILE={EscapeLiteral(logFile)}, {p}_LOG_POS={logPos.Value}");
        }
        return sb.ToString();
    }

    /// <summary>SHOW REPLICA STATUS（8.0.23+）/ SHOW SLAVE STATUS。</summary>
    public static string ShowReplicaStatus(MySqlVersion v) => v.UsesReplicaSyntax ? "SHOW REPLICA STATUS" : "SHOW SLAVE STATUS";

    /// <summary>同一命令的另一种拼写（双发回退用）。</summary>
    public static string ShowReplicaStatusAlt(MySqlVersion v) => v.UsesReplicaSyntax ? "SHOW SLAVE STATUS" : "SHOW REPLICA STATUS";

    public static string StartReplica(MySqlVersion v) => v.UsesReplicaSyntax ? "START REPLICA" : "START SLAVE";
    public static string StartReplicaAlt(MySqlVersion v) => v.UsesReplicaSyntax ? "START SLAVE" : "START REPLICA";

    public static string StopReplica(MySqlVersion v) => v.UsesReplicaSyntax ? "STOP REPLICA" : "STOP SLAVE";
    public static string StopReplicaAlt(MySqlVersion v) => v.UsesReplicaSyntax ? "STOP SLAVE" : "STOP REPLICA";

    /// <summary>RESET REPLICA ALL / RESET SLAVE ALL：清除复制连接参数（提升后彻底脱离旧主）。</summary>
    public static string ResetReplicaAll(MySqlVersion v) => v.UsesReplicaSyntax ? "RESET REPLICA ALL" : "RESET SLAVE ALL";
    public static string ResetReplicaAllAlt(MySqlVersion v) => v.UsesReplicaSyntax ? "RESET SLAVE ALL" : "RESET REPLICA ALL";

    /// <summary>查看本机 binlog 写入坐标：8.4+ 优先 SHOW BINARY LOG STATUS，旧版优先 SHOW MASTER STATUS（返回值即双发顺序）。</summary>
    public static IReadOnlyList<string> MasterStatusCandidates(MySqlVersion v) =>
        v.PrefersBinaryLogStatus
            ? new[] { "SHOW BINARY LOG STATUS", "SHOW MASTER STATUS" }
            : new[] { "SHOW MASTER STATUS", "SHOW BINARY LOG STATUS" };

    /// <summary>只读开关：super_read_only 与 read_only 同设（super_read_only 防止有 SUPER 权限的会话误写）。</summary>
    public static string SetReadOnly(bool on) => on
        ? "SET GLOBAL super_read_only=1, read_only=1"
        : "SET GLOBAL super_read_only=0, read_only=0";

    /// <summary>
    /// mysqldump 参数（密码经 MYSQL_PWD 环境变量传入，不出现在命令行/日志）。
    /// --single-transaction 一致性快照；--source-data=2（≥8.0.26）/--master-data=2 把复制坐标写进 dump 注释；
    /// 库名经 QuoteIdentifier 白名单校验。databases 为空抛异常（全库模式由调用方先解析出用户库列表）。
    /// </summary>
    public static IReadOnlyList<string> BuildDumpArgs(
        MySqlVersion v, string host, int port, string adminUser,
        IReadOnlyList<string> databases, string outputFile)
    {
        if (databases is null || databases.Count == 0)
            throw new ArgumentException("至少需要一个数据库（系统库以外的用户库）", nameof(databases));
        var args = new List<string>
        {
            $"--host={host}",
            $"--port={port}",
            $"--user={adminUser}",
            "--single-transaction",
            "--skip-lock-tables",
            "--triggers",
            "--routines",
            "--events",
            "--hex-blob",
            v.SupportsSourceDataDump ? "--source-data=2" : "--master-data=2",
            $"--result-file={outputFile}",
            "--databases",
        };
        args.AddRange(databases.Select(ValidateIdentifier));
        return args;
    }

    /// <summary>mysql 客户端导入参数（密码经 MYSQL_PWD 传入；dump 内含 CREATE DATABASE/USE，无需指定库）。</summary>
    public static IReadOnlyList<string> BuildImportArgs(string host, int port, string adminUser) => new[]
    {
        $"--host={host}",
        $"--port={port}",
        $"--user={adminUser}",
        "--binary-mode",
        "--default-character-set=utf8mb4",
    };

    /// <summary>过滤系统库（mysql/information_schema/performance_schema/sys），返回可安全同步的用户库。</summary>
    public static IReadOnlyList<string> FilterUserDatabases(IEnumerable<string> names) =>
        names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Where(n => !SystemDatabases.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static readonly Regex CoordRegex = new(
        @"--\s*CHANGE\s+(?:REPLICATION\s+SOURCE|MASTER)\s+TO\s+(?:SOURCE|MASTER)_LOG_FILE='(?<file>[^']+)',\s+(?:SOURCE|MASTER)_LOG_POS=(?<pos>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>从 dump 文本头部解析复制坐标（--master-data=2/--source-data=2 注释行）。找不到返回 null。</summary>
    public static DumpCoordinates? ParseDumpCoordinates(string dumpHead)
    {
        if (string.IsNullOrEmpty(dumpHead)) return null;
        var m = CoordRegex.Match(dumpHead);
        if (!m.Success) return null;
        var file = m.Groups["file"].Value;
        var pos = long.Parse(m.Groups["pos"].Value, CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(file) || pos <= 0 ? null : new DumpCoordinates(file, pos);
    }

    /// <summary>SHOW REPLICA STATUS / SHOW SLAVE STATUS 行 → 结构化状态；空行（未配置复制）返回 null。新旧列名都识别。</summary>
    public static ReplicaStatus? ParseReplicaStatus(MySqlRow? row)
    {
        if (row is null || row.Count == 0) return null;
        return new ReplicaStatus(
            IoRunning: IsYes(Get(row, "Replica_IO_Running", "Slave_IO_Running")),
            SqlRunning: IsYes(Get(row, "Replica_SQL_Running", "Slave_SQL_Running")),
            SecondsBehind: long.TryParse(Get(row, "Seconds_Behind_Source", "Seconds_Behind_Master"), out var b) ? b : null,
            LastError: FirstNonEmpty(Get(row, "Last_IO_Error", "Last_IO_Error"), Get(row, "Last_SQL_Error", "Last_SQL_Error")) ?? "",
            GtidExecuted: Get(row, "Executed_Gtid_Set", "Executed_Gtid_Set") ?? "",
            GtidRetrieved: Get(row, "Retrieved_Gtid_Set", "Retrieved_Gtid_Set") ?? "");
    }

    /// <summary>
    /// GTID 集合事务计数：形如 "uuid:1-5:7,uuid2:2-4"，按区间求和（1-5 计 5 个）。
    /// 空串/无法解析的段按 0 计（宁缺勿假）。用于 Seconds_Behind 为 NULL 时的延迟估算。
    /// </summary>
    public static long CountGtidTransactions(string? gtidSet)
    {
        if (string.IsNullOrWhiteSpace(gtidSet)) return 0;
        long total = 0;
        foreach (var seg in gtidSet!.SplitTrim(','))
        {
            var colon = seg.IndexOf(':');
            if (colon <= 0 || colon == seg.Length - 1) continue; // 非 "<uuid>:<区间>" 形态跳过
            foreach (var iv in seg[(colon + 1)..].SplitTrim(':'))
            {
                var dash = iv.IndexOf('-');
                if (dash < 0)
                {
                    if (long.TryParse(iv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var single) && single > 0)
                        total += 1;
                }
                else if (long.TryParse(iv[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lo)
                    && long.TryParse(iv[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hi)
                    && hi >= lo && lo > 0)
                {
                    total += hi - lo + 1;
                }
            }
        }
        return total;
    }

    /// <summary>
    /// 有效延迟秒数（供 SyncJobStatus.LagSeconds / 自动回切门控）：
    /// Seconds_Behind 有值优先（服务端权威）；为 NULL（SQL 线程卡住等场景）且 GTID 集齐全时，
    /// 用 Retrieved-Executed 事务差估算（事务数≈秒是粗估，好过未知）；两者皆缺返回 null。
    /// </summary>
    public static long? EstimateLagSeconds(ReplicaStatus? s)
    {
        if (s is null) return null;
        if (s.Value.SecondsBehind is long b) return b;
        if (s.Value.GtidRetrieved.Length > 0 && s.Value.GtidExecuted.Length > 0)
        {
            var backlog = CountGtidTransactions(s.Value.GtidRetrieved) - CountGtidTransactions(s.Value.GtidExecuted);
            return backlog > 0 ? backlog : 0;
        }
        return null;
    }

    /// <summary>
    /// CatchUp 判定：IO/SQL 两线程运行、无复制错误、Seconds_Behind 收敛到 0；
    /// Seconds_Behind 为 NULL 但 GTID 集齐全时以「已取回 ≤ 已执行」判定追平（0 也算）。
    /// </summary>
    public static bool IsCaughtUp(ReplicaStatus? s) =>
        s is not null && s.Value.IoRunning && s.Value.SqlRunning && !s.Value.HasError
        && (s.Value.SecondsBehind == 0
            || (s.Value.SecondsBehind is null
                && s.Value.GtidRetrieved.Length > 0
                && CountGtidTransactions(s.Value.GtidRetrieved) <= CountGtidTransactions(s.Value.GtidExecuted)));

    /// <summary>GUI Lag 字段文案。</summary>
    public static string DescribeLag(ReplicaStatus? s)
    {
        if (s is null) return "未配置复制";
        if (!s.Value.IoRunning || !s.Value.SqlRunning) return "复制线程未运行";
        if (s.Value.HasError) return $"复制错误: {Truncate(s.Value.LastError, 120)}";
        return s.Value.SecondsBehind is long b ? $"落后 {b} 秒"
            : EstimateLagSeconds(s) is long g ? $"落后约 {g} 个事务（GTID 估算）" : "延迟未知";
    }

    /// <summary>自动生成 server_id：取 IPv4 末段（保证两机不同），非法地址回退随机值。</summary>
    public static uint SuggestServerId(string ipAddress)
    {
        var parts = (ipAddress ?? "").Split('.');
        if (parts.Length == 4 && int.TryParse(parts[3], out var last) && last > 0)
            return (uint)last;
        return (uint)CryptoCompat.Shared.Next(1000, int.MaxValue);
    }

    private static bool IsYes(string? v) => string.Equals(v, "Yes", StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] vals) => vals.FirstOrDefault(x => !string.IsNullOrEmpty(x));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    internal static string? Get(MySqlRow row, string newKey, string oldKey)
    {
        if (row.TryGetValue(newKey, out var v) && !string.IsNullOrEmpty(v)) return v;
        if (row.TryGetValue(oldKey, out var v2) && !string.IsNullOrEmpty(v2)) return v2;
        return null;
    }
}
