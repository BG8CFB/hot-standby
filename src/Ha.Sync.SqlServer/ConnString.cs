using Microsoft.Data.SqlClient;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 连接字符串构造纯函数。
/// 输入：实例名（如 "." / ".\SQLEXPRESS" / "192.168.1.2\INST,1433"）、可选 SQL 口令、超时秒数、
/// SQL 登录名（默认 sa）、加密选项、是否信任服务器证书。
/// 规则：无口令→集成认证；默认 ConnectTimeout 5s。
/// 加密与服务器认证（默认值保持既有部署不变）：
///  - Encrypt=Optional（默认）且服务端不强制加密时，官方文档写明「只加密登录包，后续流量不加密」，且不做证书校验——
///    sa 口令与登录名口令哈希（CREATE/ALTER LOGIN … HASHED 语句）在线路上是明文，服务器身份不被验证；
///  - Encrypt=Mandatory：全部流量加密；配 TrustServerCertificate=false 时校验证书链、有效期与主机名，
///    两端实例都必须装有为各自主机名签发、客户端信任的证书；
///  - Encrypt=Strict（TDS 8.0）：仅 SQL Server 2022 起支持。
/// 依据：Microsoft Learn「Encryption and certificate validation in Microsoft.Data.SqlClient」
/// （docs/connect/ado-net/encryption-and-certificate-validation.md）。
/// .NET Framework 4.8 轨的加密能力取决于操作系统的 TLS 配置：Server 2008 R2 / 2012 默认未启用 TLS 1.2
/// （需 KB3140245 与注册表开关），SQL Server 2012 需 SP3 及以上才支持 TLS 1.2（KB3135244）。
/// 失败条件：实例名为空抛 ArgumentException。
/// 注意：sa 认证时密码会出现在返回值中（连接串必需），调用方不得把它写入日志或状态。
/// </summary>
public static class ConnString
{
    /// <summary>
    /// 构造连接串。encrypt 取值（大小写不敏感）：Optional / false（默认）、Mandatory / true / required、Strict。
    /// </summary>
    public static string Build(string instance, string? saPassword, int timeoutSeconds = 5,
        string? user = null, string encrypt = "Optional", bool trustServerCertificate = true)
    {
        if (string.IsNullOrWhiteSpace(instance))
            throw new ArgumentException("SQL Server 实例名不能为空（如 \".\" 或 \".\\SQLEXPRESS\"）", nameof(instance));
        if (timeoutSeconds is < 1 or > 300)
            timeoutSeconds = 5;

        var option = ParseEncryptOption(encrypt);
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = instance.Trim(),
            Encrypt = option,
            // Optional 下驱动不依赖证书；Mandatory 下默认仍信任自签证书（保持既有部署可连），
            // 需要认证服务器时显式关掉；Strict 自带强制校验，不接受信任开关
            TrustServerCertificate = option == SqlConnectionEncryptOption.Strict ? false : trustServerCertificate,
            ConnectTimeout = timeoutSeconds
        };

        if (string.IsNullOrWhiteSpace(saPassword))
            builder.IntegratedSecurity = true;
        else
        {
            var login = string.IsNullOrWhiteSpace(user) ? "sa" : user!.Trim();
            builder.UserID = login;
            builder.Password = saPassword;
        }

        return builder.ConnectionString;
    }

    /// <summary>Settings[Encrypt] 取值 → 驱动的加密选项；无法识别的值按 Optional（不因拼写错误把实例拒之门外）。</summary>
    internal static SqlConnectionEncryptOption ParseEncryptOption(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Equals("strict", StringComparison.OrdinalIgnoreCase)) return SqlConnectionEncryptOption.Strict;
        if (v.Equals("mandatory", StringComparison.OrdinalIgnoreCase)
            || v.Equals("true", StringComparison.OrdinalIgnoreCase)
            || v.Equals("required", StringComparison.OrdinalIgnoreCase)
            || v == "1")
            return SqlConnectionEncryptOption.Mandatory;
        return SqlConnectionEncryptOption.Optional;
    }

    /// <summary>
    /// 把「本机实例名」换算成「对端机器上同名实例」的数据源。
    /// 两节点共享同一份 Settings，Instance 描述的是各自本机实例（如 ".\SQLEXPRESS"），到对端执行 RESTORE 时需拼成 "PeerHost\SQLEXPRESS"。
    /// 规则："." / "(local)" / "(localhost)" / "localhost" → peerHost；".\XXX" 等本地前缀 → peerHost\XXX；
    /// 已是 host\instance 形式 → 用 peerHost 替换主机部分保留实例后缀；裸实例名视为默认实例返回 peerHost。
    /// PeerHost 自己写成完整数据源（含反斜杠「主机\实例」或含逗号「主机,端口」）时原样使用：两节点实例名/端口可以不同。
    /// </summary>
    public static string PeerDataSource(string peerHost, string? instance)
    {
        if (string.IsNullOrWhiteSpace(peerHost))
            throw new ArgumentException("对端地址不能为空", nameof(peerHost));
        peerHost = peerHost.Trim();
        if (peerHost.IndexOf('\\') >= 0 || peerHost.IndexOf(',') >= 0)
            return peerHost; // 显式写了对端实例/端口：不再按本机实例名换算

        if (string.IsNullOrWhiteSpace(instance))
            return peerHost;
        var inst = instance!.Trim(); // net4x 引用程序集无 NotNullWhen 注解，守卫后需显式断言（下同）

        if (inst is "." or "(local)" or "(localhost)" or "localhost")
            return peerHost;

        foreach (var prefix in new[] { @".\", @"(local)\", @"(localhost)\", @"localhost\" })
        {
            if (inst.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return peerHost + @"\" + inst[prefix.Length..].TrimStart('\\');
        }

        var slash = inst.IndexOf('\\');
        return slash < 0 ? peerHost : peerHost + inst[slash..];
    }
}
