namespace Ha.Sync.PostgreSql;

/// <summary>
/// PostgreSQL 版本能力判定（纯函数，可单测）。
/// 解析 SELECT version() 输出（如 "PostgreSQL 16.4, compiled by ..."）或简单 "16.4"。
/// 能力矩阵（依据 PG 官方各版本 Release Notes / 文档）：
///   >=10 物理复制槽 + pg_basebackup -R --slot（托管基线；10/11 备用配置仍走 recovery.conf）
///   >=12 recovery.conf 移除 → standby.signal + postgresql.auto.conf（PG12 分界）
///   >=12 SELECT pg_promote() 可用（PG12 Release Notes 新增；任务原稿写 13，按官方文档修正为 12，
///         12 起即可 SQL 提升，11 及以下回退 pg_ctl promote）
///   >=17 pg_createsubscriber（物理备库转逻辑订阅；当前流程未启用，仅能力声明）
/// 版本口径（审计修正）：受支持范围与 SupportedVersions 统一为 10~17。
///   18（2025-09 发布）流程上与 17 无分界差异，按「按能力外推」本可放行，但未在双机环境实测验证——
///   验证前保守拒绝（校验层给出明确提示），验证通过后把 IsSupported 上界放开到 18 并同步 SupportedVersions。
/// </summary>
public sealed record PgVersion(int Major, int Minor)
{
    /// <summary>受支持范围：10~17（18 待双机实测验证后放开，见类注释版本口径说明）。</summary>
    public bool IsSupported => Major is >= 10 and <= 17;

    /// <summary>备用标识文件：12+ 用 standby.signal，10/11 用 recovery.conf。</summary>
    public bool UsesStandbySignal => Major >= 12;

    /// <summary>SELECT pg_promote() 可用（12+）；否则回退 pg_ctl promote。</summary>
    public bool HasSqlPromote => Major >= 12;

    /// <summary>pg_createsubscriber 工具可用（17+，当前流程未启用）。</summary>
    public bool SupportsCreateSubscriber => Major >= 17;

    /// <summary>max_slot_wal_keep_size 可用（13+，sighup 生效）：给复制槽保留的 WAL 设上限。
    /// 10~12 没有对应参数——闲置复制槽保留的 WAL 只能靠外部清理（见 PostgreSqlSyncProvider 的槽保留监视）。</summary>
    public bool HasMaxSlotWalKeepSize => Major >= 13;

    public override string ToString() => $"{Major}.{Minor}";

    /// <summary>
    /// 解析 version() 字符串（取首个 x.y 数字段，后缀截断）；空白或无 x.y 数字段返回 null（不抛）。
    /// </summary>
    public static PgVersion? Parse(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(versionText, @"(\d+)\.(\d+)");
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return null;
        if (!int.TryParse(m.Groups[2].Value, out var minor)) return null;
        return new PgVersion(major, minor);
    }
}

/// <summary>LSN（日志序列号）解析与比较：追平判定 pg_current_wal_lsn vs pg_last_wal_replay_lsn 用。格式 "0/16B374D8"。</summary>
public static class Lsn
{
    /// <summary>解析 LSN 字符串 → ulong（高 32 位 << 32 | 低 32 位）；格式非法返回 null。</summary>
    public static ulong? Parse(string? lsn)
    {
        if (string.IsNullOrWhiteSpace(lsn)) return null;
        var parts = lsn.Trim().Split('/');
        if (parts is null || parts.Length != 2) return null;
        if (!ulong.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out var hi)) return null;
        if (!ulong.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out var lo)) return null;
        return (hi << 32) | lo;
    }

    /// <summary>primary - standby 的字节差（落后量，负数归零——备超前视作已追平）；任一侧解析失败返回 null。</summary>
    public static ulong? Diff(string? primary, string? standby)
    {
        var a = Parse(primary);
        var b = Parse(standby);
        if (a is null || b is null) return null;
        return a >= b ? a.Value - b.Value : 0;
    }

    /// <summary>人可读落后描述（GUI Lag 字段）。</summary>
    public static string Describe(ulong? diff) => diff switch
    {
        null => "未知",
        0 => "已追平",
        < 1024 => $"落后 {diff} B",
        < 1024 * 1024 => $"落后 {diff / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"落后 {diff / 1024.0 / 1024:0.#} MB",
        _ => $"落后 {diff / 1024.0 / 1024 / 1024:0.##} GB"
    };
}

/// <summary>标识符白名单（复制槽名等拼入 SQL 的值），防注入面：只放行 [A-Za-z_][A-Za-z0-9_]*。</summary>
public static class PgIdent
{
    /// <summary>合法返回 null；非法返回中文错误（含字段名 what）。</summary>
    public static string? Validate(string name, string what)
    {
        if (string.IsNullOrWhiteSpace(name)) return $"请填写{what}";
        if (name.Length > 63) return $"{what}长度不能超过 63 字符（PostgreSQL NAMEDATALEN 限制）";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-zA-Z_][a-zA-Z0-9_]*$"))
            return $"{what}只允许字母数字下划线，且以字母或下划线开头";
        return null;
    }
}
