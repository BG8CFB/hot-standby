using System.Text;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 连接串构造（纯函数，可单测）。三种语法各按各自的规则引用，互不混用：
///   Build          Npgsql 连接串（管理连接）；
///   ConnInfo       libpq 连接串（primary_conninfo 的值、pg_rewind --source-server）；
///   PrimaryConnInfo postgresql.auto.conf / recovery.conf 的配置行（GUC 语法，包住 ConnInfo）。
/// 安全约束：返回值含密码，调用方不得写入日志/状态/异常。
/// 管理连接（Build）都是「开→几条查询→关」的短会话，不走连接池（Pooling=false）：数据库重启后留在池里的旧连接
/// 要到首次使用才暴露，表现为莫名其妙的 Connection is not open。
/// 失败条件：host 为空抛 ArgumentException；port/timeout 越界回退默认值。
/// </summary>
public static class PgConnString
{
    /// <summary>Npgsql 支持的 SSL 模式（与 libpq 的 sslmode 取值一一映射）。</summary>
    public static readonly string[] SslModes = { "Prefer", "Require", "VerifyCA", "VerifyFull" };

    /// <summary>管理连接串（连 postgres 库）。host 空或 port 越界抛 ArgumentException（配置错误应显式暴露，不静默回退）。
    /// sslMode 为空时用 Prefer（ opportunistic：服务端支持才加密，兼容未开 SSL 的存量实例）；
    /// sslRootCert 非空且未显式给 sslMode 时用 VerifyFull——给了 CA 证书就是要求校验服务器身份。
    /// 值含 ; ' \ = 空格时单引号包裹，引号内单引号双写；反斜杠不转义（Npgsql 官方 keywords.md）。</summary>
    public static string Build(string host, int port, string user, string password, int timeoutSec = 5,
        string? sslMode = null, string? sslRootCert = null)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("PostgreSQL 主机不能为空", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentException($"端口非法: {port}", nameof(port));
        if (timeoutSec is < 1 or > 300) timeoutSec = 5;

        var mode = NormalizeSslMode(sslMode, sslRootCert);
        var cs = new StringBuilder()
            .Append("Host=").Append(Value(host.Trim()))
            .Append(";Port=").Append(port)
            .Append(";Username=").Append(Value(user))
            .Append(";Password=").Append(Value(password))
            .Append(";Database=postgres;Timeout=").Append(timeoutSec)
            .Append(";Pooling=false") // 短会话不走连接池：数据库重启后池里的旧连接要到首次使用才报错
            .Append(";SSL Mode=").Append(mode);
        if (!string.IsNullOrWhiteSpace(sslRootCert))
            cs.Append(";Root Certificate=").Append(Value(sslRootCert!.Trim()));
        return cs.ToString();
    }

    /// <summary>规范化的 Npgsql SSL 模式：显式配置合法则用之；未配置时，有 CA 证书用 VerifyFull，否则 Prefer。
    /// 非法取值回退 Prefer（连接不该因为一个拼写错误整体不可用；校验层另行提示）。</summary>
    public static string NormalizeSslMode(string? sslMode, string? sslRootCert)
    {
        if (!string.IsNullOrWhiteSpace(sslMode))
        {
            // Npgsql 写法 VerifyFull 与 libpq 写法 verify-full 都接受
            var wanted = sslMode!.Trim().Replace("-", "");
            var found = SslModes.FirstOrDefault(m =>
                string.Equals(m, wanted, StringComparison.OrdinalIgnoreCase));
            if (found is not null) return found;
        }
        return string.IsNullOrWhiteSpace(sslRootCert) ? "Prefer" : "VerifyFull";
    }

    /// <summary>Npgsql SSL 模式 → libpq sslmode 关键字取值（verify-ca / verify-full 为连字符小写）。</summary>
    public static string ToLibpqSslMode(string sslMode) => sslMode.ToLowerInvariant() switch
    {
        "verifyca" => "verify-ca",
        "verifyfull" => "verify-full",
        _ => sslMode.ToLowerInvariant(),
    };

    /// <summary>任务设置里的 sslMode 是否为合法取值（空=未配置，合法）。</summary>
    public static bool IsValidSslMode(string? sslMode) =>
        string.IsNullOrWhiteSpace(sslMode)
        || SslModes.Any(m => string.Equals(m, sslMode!.Trim().Replace("-", ""), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// libpq 连接串（Keyword/Value 形式）。每个值一律单引号包裹、内层单引号与反斜杠用反斜杠转义——
    /// libpq 官方规则（libpq-connect.html）：值含空白、单引号、反斜杠时必须如此，否则口令里的空格会被当成
    /// 参数分隔符、反斜杠被当成转义符。一律包裹是为了不去枚举「哪些字符在未引用时安全」。
    /// password 为空则不写（交给 PGPASSWORD / .pgpass）。sslMode 为空不写 sslmode（libpq 默认 prefer）。</summary>
    public static string ConnInfo(string host, int port, string user, string? password,
        string applicationName, string? sslMode = null, string? sslRootCert = null, string database = "postgres")
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("PostgreSQL 主机不能为空", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentException($"端口非法: {port}", nameof(port));
        var sb = new StringBuilder()
            .Append("host=").Append(LibpqValue(host.Trim()))
            .Append(" port=").Append(LibpqValue(port.ToString()))
            .Append(" user=").Append(LibpqValue(user));
        if (!string.IsNullOrEmpty(password))
            sb.Append(" password=").Append(LibpqValue(password));
        sb.Append(" dbname=").Append(LibpqValue(database));
        if (!string.IsNullOrEmpty(applicationName))
            sb.Append(" application_name=").Append(LibpqValue(applicationName));
        if (!string.IsNullOrWhiteSpace(sslMode))
        {
            sb.Append(" sslmode=").Append(ToLibpqSslMode(NormalizeSslMode(sslMode, sslRootCert)));
            if (!string.IsNullOrWhiteSpace(sslRootCert))
                sb.Append(" sslrootcert=").Append(LibpqValue(sslRootCert!.Trim()));
        }
        return sb.ToString();
    }

    /// <summary>libpq 单个值的引用：单引号包裹，内层反斜杠与单引号前加反斜杠（null 按空串）。</summary>
    public static string LibpqValue(string? v) =>
        "'" + (v ?? "").Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    /// <summary>standby 配置行（postgresql.auto.conf / recovery.conf 通用）：primary_conninfo = '…'。
    /// GUC 值必须整体单引号包裹——裸写 host=127.0.0.1 会让 PG 启动报「配置文件 postgresql.auto.conf 有错
    /// （.0 附近语法错误）」而拒绝启动（e2e 实测根因）。值内是 libpq 连接串（ConnInfo），两层语法各自独立：
    /// GUC 层按 Gucline 把反斜杠与单引号都双写，PG 读回 ConnInfo 原文，libpq 再按自己的规则去转义。
    /// PG10/11/12 真实引擎实测：口令含空格、单引号、反斜杠时只有这样写备库才能建流复制；只双写引号的写法
    /// （pg_basebackup -R 自己写出的 primary_conninfo 就是这种形态）在口令含 ' 时让配置文件语法错误、含 \ 时认证失败。
    /// password 必须写入：standby 的 WAL 接收器靠它向主库认证，缺密码流复制永远连不上
    /// （pg_basebackup -R 同样会把密码写进 auto.conf，此为 PG 官方既定行为；该文件位于数据目录内）。</summary>
    public static string PrimaryConnInfo(string host, int port, string user, string? password = null,
        string applicationName = "hotha", string? sslMode = null, string? sslRootCert = null) =>
        Gucline("primary_conninfo", ConnInfo(host, port, user, password, applicationName, sslMode, sslRootCert));

    /// <summary>GUC 配置行：name = 'value'。PG 读 GUC 字符串时 '' → '、\x → x（PG10~17 实测），
    /// 所以值里的反斜杠与单引号都要双写——只双写引号时，libpq 转义 \' 写进 GUC 成了 \''，
    /// PG 读成「\' + 字符串结束」，配置文件直接语法错误。</summary>
    public static string Gucline(string name, string value) =>
        $"{name} = '{value.Replace("\\", "\\\\").Replace("'", "''")}'";

    /// <summary>Npgsql 连接串值转义：含分隔符/引号/等号/空白的值单引号包裹，内层单引号双写。</summary>
    private static string Value(string v) =>
        v.Length == 0 || v.IndexOfAny(new[] { ';', '\'', '\\', '=', ' ' }) >= 0
            ? "'" + v.Replace("'", "''") + "'"
            : v;

    /// <summary>按 EDB Windows 安装器惯例猜服务名：postgresql-x64-&lt;主版本&gt;。ver 为 null 时返回 null。</summary>
    public static string? GuessServiceName(PgVersion? v) =>
        v is null ? null : $"postgresql-x64-{v.Major}";
}
