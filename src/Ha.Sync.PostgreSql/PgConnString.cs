namespace Ha.Sync.PostgreSql;

/// <summary>
/// Npgsql 连接串构造（纯函数，可单测）。
/// 固定 Database=postgres（建槽/复制状态/提升等管理命令都在 postgres 库执行）、Timeout=5、SSL Mode=Prefer。
/// 安全约束：返回值含密码，调用方不得写入日志/状态/异常；密码含特殊字符时以单引号包裹（内层单引号双写）——
/// Npgsql 连接串语法（官方 keywords.md）：值含 ; ' \ = 空格时引号包裹，引号内单引号双写；反斜杠不转义。
/// 失败条件：host 为空抛 ArgumentException；port/timeout 越界回退默认值。
/// </summary>
public static class PgConnString
{
    /// <summary>管理连接串（连 postgres 库）。host 空或 port 越界抛 ArgumentException（配置错误应显式暴露，不静默回退）。</summary>
    public static string Build(string host, int port, string user, string password, int timeoutSec = 5)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("PostgreSQL 主机不能为空", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentException($"端口非法: {port}", nameof(port));
        if (timeoutSec is < 1 or > 300) timeoutSec = 5;

        return $"Host={Value(host.Trim())};Port={port};Username={Value(user)};Password={Value(password)};"
             + $"Database=postgres;Timeout={timeoutSec};SSL Mode=Prefer";
    }

    /// <summary>primary_conninfo 值（写 standby 配置用）：值含空白或单引号时单引号包裹。</summary>
    /// <summary>standby 配置行（postgresql.auto.conf / recovery.conf 通用）：primary_conninfo = '…'。
    /// 值必须整体单引号包裹（内层单引号双写）——裸写 host=127.0.0.1 会让 PG 启动报
    /// 「配置文件 postgresql.auto.conf 有错（.0 附近语法错误）」而拒绝启动（e2e 实测根因）。
    /// password 必须写入：standby 的 WAL 接收器靠它向主库认证，缺密码流复制永远连不上
    /// （pg_basebackup -R 同样会把密码写进 auto.conf，此为 PG 官方既定行为；该文件位于数据目录内）。</summary>
    public static string PrimaryConnInfo(string host, int port, string user, string? password = null, string applicationName = "hotha")
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("PostgreSQL 主机不能为空", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentException($"端口非法: {port}", nameof(port));
        var value = $"host={host.Trim()} port={port} user={user}"
            + (string.IsNullOrEmpty(password) ? "" : $" password={password}")
            + $" application_name={applicationName}";
        return $"primary_conninfo = '{value.Replace("'", "''")}'";
    }

    /// <summary>Npgsql 连接串值转义：含分隔符/引号/等号/空白的值单引号包裹，内层单引号双写。</summary>
    private static string Value(string v) =>
        v.Length == 0 || v.IndexOfAny(new[] { ';', '\'', '\\', '=', ' ' }) >= 0
            ? "'" + v.Replace("'", "''") + "'"
            : v;

    /// <summary>按 EDB Windows 安装器惯例猜服务名：postgresql-x64-&lt;主版本&gt;。ver 为 null 时返回 null。</summary>
    public static string? GuessServiceName(PgVersion? v) =>
        v is null ? null : $"postgresql-x64-{v.Major}";
}
