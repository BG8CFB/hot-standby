using Microsoft.Data.SqlClient;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 连接字符串构造纯函数。
/// 输入：实例名（如 "." / ".\SQLEXPRESS" / "192.168.1.2\INST,1433"）、可选 sa 密码、超时秒数。
/// 输出：可用于 SqlConnection 的连接串。规则：无密码→集成认证；TrustServerCertificate=true；默认超时 5s。
/// 失败条件：实例名为空抛 ArgumentException。
/// 注意：sa 认证时密码会出现在返回值中（连接串必需），调用方不得把它写入日志或状态。
/// </summary>
public static class ConnString
{
    public static string Build(string instance, string? saPassword, int timeoutSeconds = 5)
    {
        if (string.IsNullOrWhiteSpace(instance))
            throw new ArgumentException("SQL Server 实例名不能为空（如 \".\" 或 \".\\SQLEXPRESS\"）", nameof(instance));
        if (timeoutSeconds is < 1 or > 300)
            timeoutSeconds = 5;

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = instance.Trim(),
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = timeoutSeconds
        };

        if (string.IsNullOrWhiteSpace(saPassword))
            builder.IntegratedSecurity = true;
        else
        {
            builder.UserID = "sa";
            builder.Password = saPassword;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// 把「本机实例名」换算成「对端机器上同名实例」的数据源。
    /// 两节点共享同一份 Settings，Instance 描述的是各自本机实例（如 ".\SQLEXPRESS"），到对端执行 RESTORE 时需拼成 "PeerHost\SQLEXPRESS"。
    /// 规则："." / "(local)" / "(localhost)" / "localhost" → peerHost；".\XXX" 等本地前缀 → peerHost\XXX；
    /// 已是 host\instance 形式 → 用 peerHost 替换主机部分保留实例后缀；裸实例名视为默认实例返回 peerHost。
    /// </summary>
    public static string PeerDataSource(string peerHost, string? instance)
    {
        if (string.IsNullOrWhiteSpace(peerHost))
            throw new ArgumentException("对端地址不能为空", nameof(peerHost));
        peerHost = peerHost.Trim();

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
