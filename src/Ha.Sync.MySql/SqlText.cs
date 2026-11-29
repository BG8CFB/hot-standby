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

    /// <summary>
    /// 复制握手取源库 RSA 公钥的 CHANGE 选项名：8.0 起默认认证插件是 caching_sha2_password，非加密连接上
    /// 源库只在副本主动请求时才下发公钥，不带该选项 IO 线程恒报 2061（Authentication requires secure
    /// connection）。选项随 8.0.23 的术语改名：之前是 GET_MASTER_PUBLIC_KEY（8.0.4 起），之后是
    /// GET_SOURCE_PUBLIC_KEY（8.0.25 实机验证已接受）。5.7 的 CHANGE MASTER TO 不认识任何一种写法（1064）。
    /// </summary>
    public string? PublicKeyOption => Major < 8 ? null : UsesReplicaSyntax ? "GET_SOURCE_PUBLIC_KEY" : "GET_MASTER_PUBLIC_KEY";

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

/// <summary>SHOW REPLICA STATUS 解析出的结构化从库状态。
/// 扩展列带缺省值：早期调用点与测试仍可按六参构造。</summary>
public readonly record struct ReplicaStatus(
    bool IoRunning,
    bool SqlRunning,
    long? SecondsBehind,
    string LastError,
    string GtidExecuted,
    string GtidRetrieved,
    string SourceHost = "",
    int SourcePort = 0,
    string SourceUuid = "",
    int IoErrno = 0,
    int SqlErrno = 0,
    bool IoConnecting = false,
    string SourceLogFile = "",
    long ReadSourceLogPos = 0,
    string RelaySourceLogFile = "",
    long ExecSourceLogPos = 0)
{
    public bool HasError => !string.IsNullOrEmpty(LastError);

    /// <summary>中继日志里还有已接收未回放的事件：IO 线程的读取位点（源库 binlog 坐标 Source_Log_File +
    /// Read_Source_Log_Pos）领先于 SQL 线程的执行位点（Relay_Source_Log_File + Exec_Source_Log_Pos）。
    /// 位点模式下 GTID 集合是空的，积压只能从这两对坐标看出来。</summary>
    public bool HasRelayBacklog => SourceLogFile.Length > 0 && RelaySourceLogFile.Length > 0
        && SqlText.HasReachedPosition(ReadSourceLogPos, SourceLogFile, ExecSourceLogPos, RelaySourceLogFile)
        && !(ReadSourceLogPos == ExecSourceLogPos && string.Equals(SourceLogFile, RelaySourceLogFile, StringComparison.OrdinalIgnoreCase));

    /// <summary>SQL 线程停摆或带错：本机回放中断，副本数据不完整——与源库是否在线无关（源库宕机只影响 IO 线程）。</summary>
    public bool SqlBroken => !SqlRunning || SqlErrno != 0;

    /// <summary>IO 线程错误是否为「鉴权/配置类」而非「源库不可达」。源库宕机时 IO 线程必然带连接类错误
    /// （2003/2013 等，Seconds_Behind_Source 同时为 NULL），这是故障切换的常态而非副本失效，不能据此
    /// 撤销就绪；鉴权被拒（1045/1698）、认证插件要求安全连接（2061）、库/表权限不符（1044）则说明
    /// 复制关系本身建不起来，副本自方向翻转后从未真正收到数据。</summary>
    public bool IoErrorIsConfigural =>
        IoErrno is 1044 or 1045 or 1698 or 2061 or 1524;

    /// <summary>IO 线程彻底停死（不是在重连）：源库判定无法继续——位点找不到、server_id 冲突等
    /// （8.0.22 实测位点被清理时 IO=No、errno 13114）。与「Connecting」不同，它不会自己恢复，
    /// 期间副本持续陈旧。</summary>
    public bool IoStopped => !IoRunning && !IoConnecting;

    /// <summary>IO 与 SQL 线程都在运行且无错误：副本正在真实接收并回放。</summary>
    public bool IsHealthy => IoRunning && SqlRunning && !HasError;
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
        // 8.0 全系列：caching_sha2_password 复制账号在非加密连接上必须请求源库公钥，否则 IO 线程 2061
        if (v.PublicKeyOption is string publicKey) sb.Append($", {publicKey}=1");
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

    /// <summary>只读开关：super_read_only 与 read_only 同设（super_read_only 防止有 SUPER 权限的会话误写）。</summary>
    public static string SetReadOnly(bool on) => on
        ? "SET GLOBAL super_read_only=1, read_only=1"
        : "SET GLOBAL super_read_only=0, read_only=0";

    /// <summary>
    /// mysqldump 参数（密码经 MYSQL_PWD 环境变量传入，不出现在命令行/日志）。
    /// --single-transaction 一致性快照；--source-data=2（≥8.0.26）/--master-data=2 把复制坐标写进 dump 注释；
    /// --add-drop-database 让导入成为完全镜像；库名经 ValidateIdentifier 白名单校验后原样直传。
    /// databases 为空抛异常（全库模式由调用方先解析出用户库列表）。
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
            // 不导出表空间信息：8.0.21+ 的 mysqldump 读表空间需要 PROCESS 权限，管理员账号被收紧时导出直接失败；
            // 种子也不需要它（5.7 / 8.0 / 8.4 的 mysqldump 都认这个选项）
            "--no-tablespaces",
            // 完全镜像语义：每个业务库先 DROP DATABASE IF EXISTS 再重建——否则备机上「源库已删除/从未有过」
            // 的表会残留在重新种子的副本里（dump 内只有各表的 DROP TABLE，覆盖不到多出来的表）
            "--add-drop-database",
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
        var ioState = Get(row, "Replica_IO_Running", "Slave_IO_Running") ?? "";
        return new ReplicaStatus(
            IoRunning: IsYes(ioState),
            SqlRunning: IsYes(Get(row, "Replica_SQL_Running", "Slave_SQL_Running")),
            SecondsBehind: long.TryParse(Get(row, "Seconds_Behind_Source", "Seconds_Behind_Master"), out var b) ? b : null,
            LastError: FirstNonEmpty(Get(row, "Last_IO_Error", "Last_IO_Error"), Get(row, "Last_SQL_Error", "Last_SQL_Error")) ?? "",
            GtidExecuted: Get(row, "Executed_Gtid_Set", "Executed_Gtid_Set") ?? "",
            GtidRetrieved: Get(row, "Retrieved_Gtid_Set", "Retrieved_Gtid_Set") ?? "",
            SourceHost: Get(row, "Source_Host", "Master_Host") ?? "",
            SourcePort: int.TryParse(Get(row, "Source_Port", "Master_Port"), out var port) ? port : 0,
            // Source_UUID 在 IO 线程首次连上源库后写入复制元数据，线程停掉也保留——是「对端在复制谁」最可靠的判据
            SourceUuid: Get(row, "Source_UUID", "Master_UUID") ?? "",
            IoErrno: ParseErrno(Get(row, "Last_IO_Errno", "Last_IO_Errno")),
            SqlErrno: ParseErrno(Get(row, "Last_SQL_Errno", "Last_SQL_Errno")),
            IoConnecting: string.Equals(ioState.Trim(), "Connecting", StringComparison.OrdinalIgnoreCase),
            // IO 线程的读取位点与 SQL 线程的执行位点，都是「源库 binlog 坐标」：两者之差即中继日志积压
            SourceLogFile: Get(row, "Source_Log_File", "Master_Log_File") ?? "",
            ReadSourceLogPos: ParsePos(Get(row, "Read_Source_Log_Pos", "Read_Master_Log_Pos")),
            RelaySourceLogFile: Get(row, "Relay_Source_Log_File", "Relay_Master_Log_File") ?? "",
            ExecSourceLogPos: ParsePos(Get(row, "Exec_Source_Log_Pos", "Exec_Master_Log_Pos")));
    }

    private static int ParseErrno(string? v) => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static long ParsePos(string? v) => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;

    /// <summary>binlog 文件名先后：同前缀比编号（binlog.000003 &lt; binlog.000010），否则按名称序。
    /// 任一方不是「前缀 + 纯数字后缀」的常规命名时退回序号比较（不区分大小写）。</summary>
    public static int CompareBinlogFiles(string a, string b)
    {
        SplitBinlogName(a, out var pa, out var na);
        SplitBinlogName(b, out var pb, out var nb);
        if (na.HasValue && nb.HasValue)
        {
            var c = string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : na.Value.CompareTo(nb.Value);
        }
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static void SplitBinlogName(string name, out string prefix, out long? number)
    {
        var dot = name.LastIndexOf('.');
        var tail = dot >= 0 ? name[(dot + 1)..] : "";
        number = tail.Length > 0 && long.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        prefix = dot >= 0 ? name[..dot] : name;
    }

    /// <summary>源库 binlog 坐标 (file, pos) 是否已到达或越过 (targetFile, targetPos)：
    /// 同文件比位点，不同文件比先后。用于排空判定（对端执行位点 vs 本机当前位点）与中继积压判断。</summary>
    public static bool HasReachedPosition(long pos, string file, long targetPos, string targetFile) =>
        string.Equals(file, targetFile, StringComparison.OrdinalIgnoreCase) ? pos >= targetPos
            : CompareBinlogFiles(file, targetFile) > 0;

    /// <summary>查看本机 binlog 写入坐标的语句：8.4+ 用 SHOW BINARY LOG STATUS，旧版用 SHOW MASTER STATUS
    ///（返回值即双发顺序：首选不认识时用另一个）。</summary>
    public static IReadOnlyList<string> MasterStatusCandidates(MySqlVersion v) =>
        v.PrefersBinaryLogStatus
            ? new[] { "SHOW BINARY LOG STATUS", "SHOW MASTER STATUS" }
            : new[] { "SHOW MASTER STATUS", "SHOW BINARY LOG STATUS" };

    // ---- GTID 集合运算 ----
    // 集合形态："sid:区间[:区间…][,sid:区间…]"，sid 是 UUID 或带标签的 "UUID:tag"（8.0 GTID 标签，
    // tag 本身可含冒号），区间是单个序号 "n" 或闭区间 "n-m"。服务端输出在集合间夹换行。

    /// <summary>一个闭区间 [Start, End]（序号从 1 起）。</summary>
    public readonly record struct GtidInterval(long Start, long End)
    {
        public long Count => End - Start + 1;
    }

    private static bool IsGno(string token) => long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0;

    private static bool IsGnoRange(string token)
    {
        var dash = token.IndexOf('-');
        return dash > 0 && IsGno(token[..dash]) && IsGno(token[(dash + 1)..]);
    }

    /// <summary>把 GTID 集合文本解析为 sid → 有序合并后的闭区间表。无法识别的段整体丢弃（宁缺勿假）：
    /// 非法的序号、倒置的区间、"garbage" 这类非集合文本一律不计入。</summary>
    internal static Dictionary<string, List<GtidInterval>> ParseGtidSet(string? gtidSet)
    {
        var result = new Dictionary<string, List<GtidInterval>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(gtidSet)) return result;
        foreach (var seg in gtidSet!.SplitTrim(','))
        {
            var tokens = seg.Split(':');
            if (tokens.Length < 2 || tokens[0].Length == 0) continue;
            // 首段是 UUID；其后直到首个序号形态之前的段都属于 GTID 标签（"aaa:1-5:7" 是无标签双区间，
            // "uuid:tag:1-5" 才是带标签——以第一个可解析为序号的段为界）
            var firstGno = 1;
            while (firstGno < tokens.Length && !IsGno(tokens[firstGno]) && !IsGnoRange(tokens[firstGno])) firstGno++;
            if (firstGno >= tokens.Length) continue;
            var sid = string.Join(":", tokens.Take(firstGno));
            var list = new List<GtidInterval>();
            var valid = true;
            for (var i = firstGno; i < tokens.Length; i++)
            {
                var t = tokens[i];
                var dash = t.IndexOf('-');
                long start, end;
                if (dash < 0)
                {
                    if (!long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start <= 0) { valid = false; break; }
                    end = start;
                }
                else if (!long.TryParse(t[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out start)
                    || !long.TryParse(t[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out end)
                    || start <= 0 || end < start)
                {
                    valid = false; break;
                }
                list.Add(new GtidInterval(start, end));
            }
            if (!valid) continue;
            if (!result.TryGetValue(sid, out var existing)) result[sid] = existing = new List<GtidInterval>();
            existing.AddRange(list);
        }
        foreach (var list in result.Values) MergeIntervals(list);
        return result;
    }

    /// <summary>区间表原地排序并合并相邻/重叠项，得到规范形态。</summary>
    private static void MergeIntervals(List<GtidInterval> list)
    {
        list.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<GtidInterval>(list.Count);
        foreach (var iv in list)
        {
            if (merged.Count > 0 && iv.Start <= merged[^1].End + 1)
            {
                if (iv.End > merged[^1].End) merged[^1] = new GtidInterval(merged[^1].Start, iv.End);
            }
            else merged.Add(iv);
        }
        list.Clear();
        list.AddRange(merged);
    }

    /// <summary>
    /// 集合差 a − b，展开为闭区间清单（按 sid、起点有序）。分叉检测（本机有而新主没有的事务）与
    /// 延迟估算（已接收未回放）共用：这两处要的都是集合语义，不能用两个不同全集的计数相减。
    /// </summary>
    public static IReadOnlyList<(string Sid, GtidInterval Interval)> GtidDifference(string? a, string? b)
    {
        var left = ParseGtidSet(a);
        var right = ParseGtidSet(b);
        var result = new List<(string, GtidInterval)>();
        foreach (var entry in left)
        {
            var sid = entry.Key;
            var sub = right.TryGetValue(sid, out var holes) ? holes : new List<GtidInterval>();
            foreach (var iv in entry.Value)
            {
                // 逐个被 b 覆盖的洞切分：游标 cursor 沿区间前进，洞与洞之间的空隙就是 a 独有的部分
                var cursor = iv.Start;
                foreach (var hole in sub)
                {
                    if (hole.End < cursor) continue;
                    if (hole.Start > iv.End) break;
                    if (hole.Start > cursor) result.Add((sid, new GtidInterval(cursor, hole.Start - 1)));
                    cursor = hole.End + 1;
                    if (cursor > iv.End) break;
                }
                if (cursor <= iv.End) result.Add((sid, new GtidInterval(cursor, iv.End)));
            }
        }
        return result;
    }

    /// <summary>
    /// GTID 集合事务计数：形如 "uuid:1-5:7,uuid2:2-4"，按区间求和（1-5 计 5 个）。
    /// 空串/无法解析的段按 0 计（宁缺勿假）。
    /// </summary>
    public static long CountGtidTransactions(string? gtidSet)
    {
        long total = 0;
        foreach (var intervals in ParseGtidSet(gtidSet).Values)
            foreach (var iv in intervals) total += iv.Count;
        return total;
    }

    /// <summary>
    /// 已接收未回放的事务数 = |Retrieved_Gtid_Set − Executed_Gtid_Set|。
    /// 返回 null 表示无法量化：未配置复制、非 GTID 模式，或 IO 线程尚未收到任何事务
    /// （此时既不能证明追平、也不能证明落后——调用方按「未知」处理，不得当作 0）。
    /// </summary>
    public static long? OutstandingTransactions(ReplicaStatus? s)
    {
        if (s is null || s.Value.GtidRetrieved.Length == 0) return null;
        long total = 0;
        foreach (var (_, iv) in GtidDifference(s.Value.GtidRetrieved, s.Value.GtidExecuted)) total += iv.Count;
        return total;
    }

    /// <summary>
    /// 有效延迟秒数（供 SyncJobStatus.LagSeconds / 自动回切门控）：
    /// Seconds_Behind 有值优先（服务端权威）；为 NULL（SQL 线程卡住、线程刚起等场景）时用
    /// 「已接收未回放」事务数估算（事务数≈秒是粗估，好过未知）；无法量化返回 null。
    /// </summary>
    public static long? EstimateLagSeconds(ReplicaStatus? s)
    {
        if (s is null) return null;
        if (s.Value.SecondsBehind is long b) return b;
        return OutstandingTransactions(s);
    }

    /// <summary>
    /// CatchUp 判定：IO/SQL 两线程运行、无复制错误、已接收的事务全部回放完（无法量化时按未知，不算追平），
    /// 且 Seconds_Behind 收敛到 0（或为 NULL）。先看 GTID 积压再看 SBM：积压都是 1 秒内的事务时 SBM=0
    /// 但并未回放完——判追平会让升主丢掉中继日志里的事件，自动回切时旧主还会因此被误报分叉。
    /// </summary>
    public static bool IsCaughtUp(ReplicaStatus? s) =>
        s is not null && s.Value.IsHealthy
        && OutstandingTransactions(s) is not > 0
        && (s.Value.SecondsBehind == 0
            || (s.Value.SecondsBehind is null && OutstandingTransactions(s) == 0));

    /// <summary>集合差 → 人工可读文案（"sid:1-5:9, sid2:3"），空差集返回空串。截断到前若干段，避免分叉很大时刷屏。</summary>
    public static string DescribeGtidDifference(IReadOnlyList<(string Sid, GtidInterval Interval)> diff, int maxIntervals = 10)
    {
        if (diff.Count == 0) return "";
        var parts = diff.Take(maxIntervals)
            .GroupBy(x => x.Sid)
            .Select(g => g.Key + ":" + string.Join(":", g.Select(x => x.Interval.Start == x.Interval.End ? x.Interval.Start.ToString(CultureInfo.InvariantCulture) : x.Interval.Start.ToString(CultureInfo.InvariantCulture) + "-" + x.Interval.End.ToString(CultureInfo.InvariantCulture))));
        var text = string.Join(", ", parts);
        return diff.Count > maxIntervals ? text + $" …（共 {diff.Count} 段）" : text;
    }

    /// <summary>区间清单 → GTID 集合文本（"sid:1-5:9,sid2:3"），与 GtidDifference 的输出互逆：
    /// 需要把一次差集的结果再对另一个集合求差时用。</summary>
    internal static string ToGtidSet(IReadOnlyList<(string Sid, GtidInterval Interval)> intervals)
    {
        var ordered = new List<string>();
        var parts = new Dictionary<string, List<string>>();
        foreach (var (sid, iv) in intervals)
        {
            if (!parts.TryGetValue(sid, out var list)) parts[sid] = list = new List<string>();
            if (list.Count == 0) ordered.Add(sid);
            list.Add(iv.Start == iv.End
                ? iv.Start.ToString(CultureInfo.InvariantCulture)
                : iv.Start.ToString(CultureInfo.InvariantCulture) + "-" + iv.End.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join(",", ordered.Select(sid => sid + ":" + string.Join(":", parts[sid])));
    }

    /// <summary>GUI Lag 字段文案。带错时优先给出错误原文——源库宕机时 IO 线程是 Connecting + 连接错误，
    /// 这比「复制线程未运行」更能说明问题。</summary>
    public static string DescribeLag(ReplicaStatus? s)
    {
        if (s is null) return "未配置复制";
        if (s.Value.HasError) return $"复制错误: {Truncate(s.Value.LastError, 120)}";
        if (!s.Value.IoRunning || !s.Value.SqlRunning) return "复制线程未运行";
        return s.Value.SecondsBehind is long b ? $"落后 {b} 秒"
            : EstimateLagSeconds(s) is long g ? $"落后约 {g} 个事务（GTID 估算）" : "延迟未知";
    }

    /// <summary>
    /// 自动生成 server_id：由实例的 @@server_uuid 稳定哈希得到 2 ~ 2^32-2 内的值。
    /// 为什么不用本机 IP 末段：双机常配置同网段末段相同的地址，同机双实例（容器/单机 e2e）更是同一地址，
    /// 而且取哪块网卡取决于枚举顺序（VMware/Hyper-V 虚拟网卡常排在前面）——两机算出同值复制直接报错。
    /// server_uuid 是每个实例初始化时生成并落 auto.cnf 的，实例间必不同且跨重启稳定。
    /// </summary>
    public static uint SuggestServerId(string serverUuid)
    {
        // FNV-1a 32 位：位运算在 unchecked 下环绕，结果与平台无关
        uint hash = 2166136261;
        foreach (var ch in (serverUuid ?? "").Trim().ToLowerInvariant())
            hash = unchecked((hash ^ ch) * 16777619);
        const uint span = uint.MaxValue - 1; // 2 .. 2^32-2
        return 2 + hash % span;
    }

    // ---- 账号导出/回放（应用账号随种子同步）----

    /// <summary>MySQL 内置系统账号：每个实例自带，8.0 直接拒绝重建，不随种子同步。</summary>
    private static readonly string[] BuiltInAccounts = { "mysql.sys", "mysql.session", "mysql.infoschema" };

    /// <summary>该账号是否不随种子同步：内置系统账号，或 HotHA 自己管理的账号（复制账号、管理员账号——
    /// 两端由任务配置各自保证一致，覆盖它们会让备机失去自己的管理入口）。</summary>
    public static bool IsExcludedAccount(string user, string? hotHaManagedUser) =>
        BuiltInAccounts.Contains(user, StringComparer.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(hotHaManagedUser) && string.Equals(user, hotHaManagedUser, StringComparison.OrdinalIgnoreCase));

    /// <summary>账号引用，用反引号标识符引用（单引号/反斜杠转义受 sql_mode 影响，反引号 doubling 不受）：
    /// SHOW CREATE USER / SHOW GRANTS 的 FOR 子句在 5.7 与 8.0 都接受该形态。</summary>
    public static string QuoteAccount(string user, string host) =>
        $"`{user.Replace("`", "``")}`@`{host.Replace("`", "``")}`";

    /// <summary>SHOW CREATE USER 文本拆成「账号字面量 + 其余子句」。其余子句必须以 IDENTIFIED / REQUIRE /
    /// PASSWORD / ACCOUNT 之一开头（或为空），否则视为格式不认识（返回 false，调用方跳过该账号并告警）。</summary>
    internal static bool TrySplitCreateUserText(string? text, out string account, out string rest)
    {
        account = "";
        rest = "";
        const string prefix = "CREATE USER ";
        if (text is null || !text.StartsWith(prefix, StringComparison.Ordinal) || text.Length <= prefix.Length) return false;
        var i = prefix.Length;
        if (!TryReadQuoted(text, ref i, out _) || !SkipSpaces(text, ref i) || text[i] != '@') return false;
        i++;
        if (!SkipSpaces(text, ref i) || !TryReadQuoted(text, ref i, out _)) return false;
        account = text[prefix.Length..i];
        rest = text[i..].TrimStart();
        // 不按分号/引号/反斜杠判非法：caching_sha2_password 的口令哈希是任意字节，SHOW CREATE USER 只转义
        // 换行、回车、NUL、Ctrl-Z、退格、引号和反斜杠，分号等原样出现在哈希字面量里（8.0.22 实测 300 个账号
        // 中 39 个含分号、41 个含引号）。形态是否可信只看账号字面量之后是不是已知的账号选项子句。
        return rest.Length == 0
            || rest.StartsWith("IDENTIFIED", StringComparison.Ordinal)
            || rest.StartsWith("REQUIRE", StringComparison.Ordinal)
            || rest.StartsWith("PASSWORD", StringComparison.Ordinal)
            || rest.StartsWith("ACCOUNT", StringComparison.Ordinal);
    }

    private static bool SkipSpaces(string s, ref int i)
    {
        while (i < s.Length && s[i] == ' ') i++;
        return i < s.Length;
    }

    /// <summary>读取一个引号字面量（单引号或反引号，内部以同引号 doubling 转义），i 推进到字面量之后。</summary>
    private static bool TryReadQuoted(string s, ref int i, out string literal)
    {
        literal = "";
        if (i >= s.Length || (s[i] != '\'' && s[i] != '`')) return false;
        var quote = s[i];
        var j = i + 1;
        while (j < s.Length)
        {
            if (s[j] == quote)
            {
                if (j + 1 < s.Length && s[j + 1] == quote) { j += 2; continue; }
                literal = s[i..(j + 1)];
                i = j + 1;
                return true;
            }
            j++;
        }
        return false;
    }

    private static bool IsYes(string? v) => string.Equals(v, "Yes", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex ClientErrorLine = new(@"ERROR\s+(\d+)\s+\(([A-Z0-9]+)\)(?:\s+at line\s+(\d+))?", RegexOptions.Compiled);

    /// <summary>mysql 客户端 stderr 的可外发摘要：只取第一个「ERROR 错误号 (SQLSTATE) [at line N]」。
    /// 客户端的错误消息会回显出错点附近的语句原文（INSERT 的值、口令哈希字面量都可能出现），整段进事件日志
    /// 等于把数据写进日志；排障真正需要的是错误号与行号，原文请到备机上手工重放定位。</summary>
    public static string DescribeClientError(string stderr)
    {
        var m = ClientErrorLine.Match(stderr ?? "");
        if (!m.Success) return "客户端未给出错误号（请在备机上手工导入种子文件定位）";
        var line = m.Groups[3].Success ? $"，第 {m.Groups[3].Value} 行" : "";
        return $"错误号 {m.Groups[1].Value}（SQLSTATE {m.Groups[2].Value}）{line}";
    }

    private static string? FirstNonEmpty(params string?[] vals) => vals.FirstOrDefault(x => !string.IsNullOrEmpty(x));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    internal static string? Get(MySqlRow row, string newKey, string oldKey)
    {
        if (row.TryGetValue(newKey, out var v) && !string.IsNullOrEmpty(v)) return v;
        if (row.TryGetValue(oldKey, out var v2) && !string.IsNullOrEmpty(v2)) return v2;
        return null;
    }
}
