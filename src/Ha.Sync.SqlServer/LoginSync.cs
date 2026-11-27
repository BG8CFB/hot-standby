namespace Ha.Sync.SqlServer;

/// <summary>
/// 服务器级登录名脚本化同步（审计缺陷 C17：master/msdb 系统库不随日志传送走，接管后 SQL 认证登录名缺失
/// 导致应用无法登录）。行业标准做法（sp_help_revlogin 同源思路）：主侧读 sys.sql_logins 的 SID+password_hash，
/// 在对端 master 以 CREATE LOGIN … WITH PASSWORD=0x… HASHED, SID=0x… 重建——SID 保持一致使数据库用户与
/// 登录名天然映射，接管后无需修复孤儿用户。
/// 同步范围与限制（必须向用户披露）：
///  - 新建：对端没有的登录名——SQL 认证登录名（密码哈希+SID+默认库/语言+禁用态）、Windows 登录/组
///    （CREATE LOGIN … FROM WINDOWS；同域部署下域 SID 两端一致）；
///  - 变更：对端已有且 SID 相同的登录名，比对密码哈希 / 禁用态 / 默认库 / 默认语言，不同则 ALTER LOGIN。
///    官方文档对 HASHED 的说明即「只用于两台服务器之间的登录名同步」（ALTER LOGIN 示例 G）。
///    传递的是 password_hash（varbinary，转 hex），口令明文从头到尾不出现在任何地方；
///    对端登录名开着 CHECK_POLICY 时 HASHED 被拒（15025），先关策略再同步；
///  - sa：永不改对端口令（对端 sa 口令是运维自己掌握的后门，且本模块正是用它连接对端）；
///  - 冲突策略：对端同名但 SID 不同 → 跳过并告警（不自动 DROP/ALTER，服务器级主体变更属破坏性操作，留人工决策）；
///  - 主库已删除的登录名：不在对端自动 DROP，只在结果里报「对端多出 N 个」提示人工处理；
///  - 不覆盖：msdb 的 Agent 作业/计划、链接服务器、服务器级触发器与配置、证书/非对称密钥映射——接管前运维自行评估；
///  - 对端解析不了的 Windows 主体（本机账户、不可达的信任域，错误 15401）属环境限制：计入失败并披露，
///    但不阻止「登录名集合指纹」推进——否则只要有一个这样的登录名，每小时都会全量重放并重复告警。
///  - 安全：password_hash 只经 TDS 直连进对端 master，不落盘、不进日志/状态/事件；线路是否加密取决于 Settings[Encrypt]。
/// </summary>
internal static class LoginSync
{
    /// <summary>主侧读取可同步登录名（排除 ##系统内部## 主体）。</summary>
    public const string SelectLoginsSql =
        "SELECT p.name AS name, p.type_desc AS type_desc, "
        + "CONVERT(varchar(256), p.sid, 2) AS sid_hex, p.is_disabled AS is_disabled, "
        + "ISNULL(p.default_database_name, '') AS default_database_name, "
        + "ISNULL(p.default_language_name, '') AS default_language_name, "
        + "ISNULL(CONVERT(varchar(512), sl.password_hash, 2), '') AS password_hash_hex "
        + "FROM sys.server_principals p "
        + "LEFT JOIN sys.sql_logins sl ON sl.principal_id = p.principal_id "
        + "WHERE p.type IN ('S','U','G') AND p.name NOT LIKE '##%##'";

    /// <summary>登录名集合指纹（数量+最后修改时间）：主循环周期比对，变化才做全量重放，避免每轮都查对端。</summary>
    public const string SelectFingerprintSql =
        "SELECT CONVERT(varchar(20), COUNT(*)) + '|' + ISNULL(CONVERT(varchar(30), MAX(modify_date), 126), '') "
        + "FROM sys.server_principals WHERE type IN ('S','U','G') AND name NOT LIKE '##%##'";

    /// <summary>对端全部可同步登录名（计算「对端多出的」用）。</summary>
    public const string SelectPeerLoginNamesSql =
        "SELECT name, type_desc FROM sys.server_principals WHERE type IN ('S','U','G') AND name NOT LIKE '##%##'";

    /// <summary>一个待同步的服务器级登录名（字段均为字符串：SID/哈希为 hex，不含 0x 前缀）。</summary>
    public sealed record LoginInfo(
        string Name, string TypeDesc, string SidHex, string PasswordHashHex,
        bool Disabled, string DefaultDatabase, string DefaultLanguage);

    /// <summary>对端一个已存在登录名的现状（与 LoginInfo 同维度，用于比对）。</summary>
    public sealed record PeerLoginState(
        string Name, string TypeDesc, string SidHex, string PasswordHashHex,
        bool Disabled, string DefaultDatabase, string DefaultLanguage);

    /// <summary>
    /// 一次同步的结果计数（Summary 进状态文本；冲突/失败另行经 EventSink 告警）。
    /// Failed 含两类：瞬时失败（连接、权限等可重试，计入 TransientFailures）与已披露的环境限制
    /// （不可脚本化的本地登录名、对端解析不了的 Windows 主体）。后者不阻止指纹推进。
    /// </summary>
    public sealed record Result(int Created, int SkippedExisting, int SkippedConflict, int Failed, string? FirstError,
        int Updated = 0, int PeerExtra = 0, int TransientFailures = 0)
    {
        public bool HasProblems => SkippedConflict > 0 || Failed > 0;

        /// <summary>本次结果是否足以认为「对端已与主库一致」：没有可重试的失败才推进指纹、不再周期重放。</summary>
        public bool Converged => TransientFailures == 0;

        public string Summary =>
            "登录名同步：新建 " + Created + "，已存在跳过 " + SkippedExisting
            + "，SID 冲突跳过 " + SkippedConflict + "，失败 " + Failed
            + (Updated > 0 ? "，已同步变更 " + Updated : "")
            + (PeerExtra > 0 ? "，对端多出 " + PeerExtra + "（不自动删除，请人工确认）" : "")
            + (FirstError is null ? "" : "（首个：" + Truncate(FirstError) + "）");

        private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
    }

    /// <summary>构造对端「已存在登录名→SID」查询（IN 列表逐个引号转义，杜绝拼接注入面）。</summary>
    public static string BuildSelectExistingSidsSql(IReadOnlyList<string> names) =>
        "SELECT name, CONVERT(varchar(256), sid, 2) AS sid_hex FROM sys.server_principals WHERE name IN ("
        + string.Join(", ", names.Select(n => SqlText.QuoteStringLiteral(n))) + ")";

    /// <summary>
    /// 对端「已存在登录名的现状」查询：SID、密码哈希、禁用态、默认库/语言、主体类型
    /// （sys.sql_logins 的 password_hash 需 sysadmin / CONTROL SERVER 才读得到，与本模块其余操作同级）。
    /// </summary>
    public static string BuildSelectPeerLoginStatesSql(IReadOnlyList<string> names) =>
        "SELECT sp.name AS name, sp.type_desc AS type_desc, CONVERT(varchar(256), sp.sid, 2) AS sid_hex, "
        + "sp.is_disabled AS is_disabled, ISNULL(sp.default_database_name, '') AS default_database_name, "
        + "ISNULL(sp.default_language_name, '') AS default_language_name, "
        + "ISNULL(CONVERT(varchar(512), sl.password_hash, 2), '') AS password_hash_hex "
        + "FROM sys.server_principals sp LEFT JOIN sys.sql_logins sl ON sl.principal_id = sp.principal_id "
        + "WHERE sp.name IN (" + string.Join(", ", names.Select(n => SqlText.QuoteStringLiteral(n))) + ")";

    /// <summary>对端已存在登录名查询行 → name→sid_hex 映射（键大小写不敏感，与 SQL 登录名排序规则一致）。</summary>
    public static Dictionary<string, string> ParseSidMap(IReadOnlyList<Dictionary<string, string>> rows)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var name = row.TryGetValue("name", out var nameValue) ? nameValue! : "";
            if (name.Length > 0)
                map[name] = row.TryGetValue("sid_hex", out var sidValue) ? sidValue! : "";
        }
        return map;
    }

    /// <summary>对端登录名现状行 → name→PeerLoginState 映射。缺列（旧测试桩只给 name/sid_hex）按「未知」处理。</summary>
    public static Dictionary<string, PeerLoginState> ParsePeerLoginStates(IReadOnlyList<Dictionary<string, string>> rows)
    {
        var map = new Dictionary<string, PeerLoginState>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var name = row.TryGetValue("name", out var nameValue) ? nameValue! : "";
            if (name.Length == 0) continue;
            map[name] = new PeerLoginState(
                name,
                row.TryGetValue("type_desc", out var type) ? type! : "",
                row.TryGetValue("sid_hex", out var sid) ? sid! : "",
                row.TryGetValue("password_hash_hex", out var hash) ? hash! : "",
                (row.TryGetValue("is_disabled", out var disabledValue) ? disabledValue! : "") is "True" or "1",
                row.TryGetValue("default_database_name", out var db) ? db! : "",
                row.TryGetValue("default_language_name", out var lang) ? lang! : "");
        }
        return map;
    }

    /// <summary>
    /// 查询行 → LoginInfo。不可脚本化的行（名字/SID 缺失、hex 非法、SQL 登录缺密码哈希）返回 null，
    /// 由调用方计入失败并告警——绝不用降级拼凑的脚本上对端。
    /// </summary>
    public static LoginInfo? FromRow(Dictionary<string, string> row)
    {
        var name = row.TryGetValue("name", out var nameValue) ? nameValue! : "";
        var type = row.TryGetValue("type_desc", out var typeValue) ? typeValue! : "";
        var sid = row.TryGetValue("sid_hex", out var sidValue) ? sidValue! : "";
        var hash = row.TryGetValue("password_hash_hex", out var hashValue) ? hashValue! : "";
        if (name.Length == 0 || !IsHex(sid))
            return null;
        var isSql = type.Equals("SQL_LOGIN", StringComparison.OrdinalIgnoreCase);
        var isWindows = type.Equals("WINDOWS_LOGIN", StringComparison.OrdinalIgnoreCase)
                     || type.Equals("WINDOWS_GROUP", StringComparison.OrdinalIgnoreCase);
        if (!isSql && !isWindows)
            return null;
        if (isSql && !IsHex(hash)) // SQL 登录必须带密码哈希（空=不可脚本化）
            return null;
        var disabled = (row.TryGetValue("is_disabled", out var disabledValue) ? disabledValue! : "") is "True" or "1";
        return new LoginInfo(name, type, sid, hash, disabled,
            row.TryGetValue("default_database_name", out var dbValue) ? dbValue! : "",
            row.TryGetValue("default_language_name", out var langValue) ? langValue! : "");
    }

    /// <summary>
    /// 生成对端 master 的 CREATE LOGIN 脚本。SQL 登录带 PASSWORD…HASHED + SID（CHECK_POLICY/EXPIRATION
    /// 必须 OFF，否则 HASHED 导入被拒）；Windows 主体 FROM WINDOWS（域 SID 由域保证一致）。
    /// 登录名/默认库名来自系统目录（DBA 可控），括号转义 + hex 白名单双防线杜绝拼接注入。
    /// </summary>
    public static string BuildCreateLoginSql(LoginInfo login)
    {
        var name = Bracket(login.Name);
        if (IsWindows(login))
        {
            return login.Disabled
                ? $"CREATE LOGIN {name} FROM WINDOWS; ALTER LOGIN {name} DISABLE"
                : $"CREATE LOGIN {name} FROM WINDOWS";
        }

        if (!IsHex(login.SidHex) || !IsHex(login.PasswordHashHex))
            throw new SqlServerError("logins",
                $"登录名 {login.Name} 的 SID/密码哈希非法（必须为非空 hex），拒绝生成脚本");
        var sql = $"CREATE LOGIN {name} WITH PASSWORD = 0x{login.PasswordHashHex} HASHED, SID = 0x{login.SidHex}"
            + ", CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF";
        if (login.DefaultDatabase.Length > 0)
            sql += $", DEFAULT_DATABASE = {Bracket(login.DefaultDatabase)}";
        if (login.DefaultLanguage.Length > 0)
            sql += $", DEFAULT_LANGUAGE = {Bracket(login.DefaultLanguage)}";
        if (login.Disabled)
            sql += $"; ALTER LOGIN {name} DISABLE";
        return sql;
    }

    /// <summary>
    /// 同名同 SID 的登录名：按主侧现状生成对端需要的 ALTER 语句（按执行顺序）。
    ///  - 密码哈希不同 → ALTER LOGIN … WITH PASSWORD = 0x… HASHED（官方文档：HASHED 用于服务器间登录名同步）；
    ///    对端口令哈希未知（查询没返回该列）时不改口令——宁可不动也不能凭空断定对端口令过期；
    ///  - 禁用态不同 → DISABLE / ENABLE；
    ///  - 默认库 / 默认语言不同 → ALTER LOGIN … WITH DEFAULT_DATABASE = …, DEFAULT_LANGUAGE = …。
    /// sa 恒不产生口令变更。返回空列表表示对端已一致。
    /// </summary>
    public static List<string> BuildAlterLoginSql(LoginInfo primary, PeerLoginState peer)
    {
        var statements = new List<string>();
        var name = Bracket(primary.Name);
        if (!IsWindows(primary) && !IsSa(primary.Name) && peer.PasswordHashHex.Length > 0
            && !string.Equals(peer.PasswordHashHex, primary.PasswordHashHex, StringComparison.OrdinalIgnoreCase)
            && IsHex(primary.PasswordHashHex))
        {
            statements.Add($"ALTER LOGIN {name} WITH CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF");
            statements.Add($"ALTER LOGIN {name} WITH PASSWORD = 0x{primary.PasswordHashHex} HASHED");
        }
        if (peer.Disabled != primary.Disabled)
            statements.Add(primary.Disabled ? $"ALTER LOGIN {name} DISABLE" : $"ALTER LOGIN {name} ENABLE");
        if (!string.Equals(peer.DefaultDatabase, primary.DefaultDatabase, StringComparison.OrdinalIgnoreCase)
            && primary.DefaultDatabase.Length > 0)
        {
            statements.Add($"ALTER LOGIN {name} WITH DEFAULT_DATABASE = {Bracket(primary.DefaultDatabase)}");
        }
        if (!string.Equals(peer.DefaultLanguage, primary.DefaultLanguage, StringComparison.OrdinalIgnoreCase)
            && primary.DefaultLanguage.Length > 0)
        {
            statements.Add($"ALTER LOGIN {name} WITH DEFAULT_LANGUAGE = {Bracket(primary.DefaultLanguage)}");
        }
        return statements;
    }

    /// <summary>
    /// 登录名语句失败的归类：15401（对端找不到这个 Windows 主体）属于已披露的环境限制；
    /// 15025（对端 CHECK_POLICY 开着不接受 HASHED）在先关策略后不应再出现，出现则按瞬时失败重试；
    /// 其余一律按瞬时失败。
    /// </summary>
    public static bool IsEnvironmentLimit(SqlServerError error) =>
        error.SqlErrorNumber == 15401 || error.SqlErrorNumber == 15063;

    /// <summary>sa：对端口令永不由本模块改动。</summary>
    public static bool IsSa(string loginName) =>
        string.Equals(loginName, "sa", StringComparison.OrdinalIgnoreCase);

    private static bool IsWindows(LoginInfo login) =>
        login.TypeDesc.Equals("WINDOWS_LOGIN", StringComparison.OrdinalIgnoreCase)
        || login.TypeDesc.Equals("WINDOWS_GROUP", StringComparison.OrdinalIgnoreCase);

    /// <summary>非空且全为 hex 字符（CONVERT(…,2) 的产物恒满足；白名单校验属纵深防御）。</summary>
    internal static bool IsHex(string? value) =>
        // Uri.IsHexDigit 与 char.IsAsciiHexDigit 判定集一致（0-9a-fA-F），net4x 轨可用
        value is { Length: > 0 } && value.All(Uri.IsHexDigit);

    /// <summary>括号转义标识符：登录名/库名可含反斜杠、空格等（不同于 SqlText.QuoteIdentifier 的库名白名单）。</summary>
    private static string Bracket(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
}
