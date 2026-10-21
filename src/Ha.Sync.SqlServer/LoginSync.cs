namespace Ha.Sync.SqlServer;

/// <summary>
/// 服务器级登录名脚本化同步（审计缺陷 C17：master/msdb 系统库不随日志传送走，接管后 SQL 认证登录名缺失
/// 导致应用无法登录）。行业标准做法（sp_help_revlogin 同源思路）：主侧读 sys.sql_logins 的 SID+password_hash，
/// 在对端 master 以 CREATE LOGIN … WITH PASSWORD=0x… HASHED, SID=0x… 重建——SID 保持一致使数据库用户与
/// 登录名天然映射，接管后无需修复孤儿用户。
/// 同步范围与限制（必须向用户披露）：
///  - 覆盖：SQL 认证登录名（密码哈希+SID+默认库/语言+禁用态）、Windows 登录/组（CREATE LOGIN … FROM WINDOWS；
///    同域部署下域 SID 两端一致）；
///  - 不覆盖：msdb 的 Agent 作业/计划、链接服务器、服务器级触发器与配置、证书/非对称密钥映射——接管前运维自行评估；
///  - 冲突策略：对端同名同 SID（含 sa，SID 恒 0x01）→ 跳过（幂等，绝不动对端已有密码）；
///    对端同名但 SID 不同 → 跳过并告警（不自动 DROP/ALTER，服务器级主体变更属破坏性操作，留人工决策）；
///  - 安全：password_hash 只经 TDS 直连进对端 master（与种子备份同一通道、同一凭据），不落盘、不进日志/状态。
/// </summary>
internal static class LoginSync
{
    /// <summary>主侧读取可同步登录名（排除 ##系统内部## 主体；sa 由对端 SID 天然命中跳过）。</summary>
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

    /// <summary>一个待同步的服务器级登录名（字段均为字符串：SID/哈希为 hex，不含 0x 前缀）。</summary>
    public sealed record LoginInfo(
        string Name, string TypeDesc, string SidHex, string PasswordHashHex,
        bool Disabled, string DefaultDatabase, string DefaultLanguage);

    /// <summary>一次同步的结果计数（Summary 进状态文本；冲突/失败另行经 EventSink 告警）。</summary>
    public sealed record Result(int Created, int SkippedExisting, int SkippedConflict, int Failed, string? FirstError)
    {
        public bool HasProblems => SkippedConflict > 0 || Failed > 0;

        public string Summary =>
            "登录名同步：新建 " + Created + "，已存在跳过 " + SkippedExisting
            + "，SID 冲突跳过 " + SkippedConflict + "，失败 " + Failed
            + (FirstError is null ? "" : "（首个：" + Truncate(FirstError) + "）");

        private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
    }

    /// <summary>构造对端「已存在登录名→SID」查询（IN 列表逐个引号转义，杜绝拼接注入面）。</summary>
    public static string BuildSelectExistingSidsSql(IReadOnlyList<string> names) =>
        "SELECT name, CONVERT(varchar(256), sid, 2) AS sid_hex FROM sys.server_principals WHERE name IN ("
        + string.Join(", ", names.Select(n => SqlText.QuoteStringLiteral(n))) + ")";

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
        if (login.TypeDesc.Equals("WINDOWS_LOGIN", StringComparison.OrdinalIgnoreCase)
            || login.TypeDesc.Equals("WINDOWS_GROUP", StringComparison.OrdinalIgnoreCase))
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

    /// <summary>非空且全为 hex 字符（CONVERT(…,2) 的产物恒满足；白名单校验属纵深防御）。</summary>
    internal static bool IsHex(string? value) =>
        // Uri.IsHexDigit 与 char.IsAsciiHexDigit 判定集一致（0-9a-fA-F），net4x 轨可用
        value is { Length: > 0 } && value.All(Uri.IsHexDigit);

    /// <summary>括号转义标识符：登录名/库名可含反斜杠、空格等（不同于 SqlText.QuoteIdentifier 的库名白名单）。</summary>
    private static string Bracket(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
}
