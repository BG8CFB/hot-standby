using System.Net;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 「对端地址是不是本机」的纯函数。任务 Settings 在两节点原样镜像，PeerHost 一旦等于某台机器自己的地址，
/// 这台机器就会把自己当对端——种子会在本机实例上对自己的生产库执行 RESTORE … WITH NORECOVERY, REPLACE。
/// 校验与种子入口都用它拒绝。
/// </summary>
public static class SelfReference
{
    /// <summary>
    /// 判定 peer 是否指向本机：本机名、带域前缀的本机名、回环名/地址、本机任一网卡地址（IPv4 / IPv6）、节点名，均算本机。
    /// localAddresses 为调用方收集的本机 IP 字面量；machineName/selfName 可为空。
    /// 地址按地址本身比对（不比字符串）：IPv6 的零压缩、大小写、%作用域后缀、方括号写法各不相同，却是同一个地址。
    /// </summary>
    public static bool IsSelf(string? peer, string? machineName, string? selfName, IEnumerable<string>? localAddresses)
    {
        if (string.IsNullOrWhiteSpace(peer)) return false;
        var raw = peer!.Trim().ToLowerInvariant();
        if (raw is "." or "(local)" or "(localhost)" or "localhost") return true;
        var p = raw.TrimEnd('.');
        if (p.Length == 0) return false;
        // PeerHost 可以写成完整数据源（主机\实例 或 主机,端口）：只比较主机部分
        var cut = p.IndexOfAny(new[] { '\\', ',' });
        var host = cut > 0 ? p[..cut] : p;
        // IPv6 字面量带方括号的写法（[fe80::1]）：括号不是地址的一部分
        if (host.StartsWith("[", StringComparison.Ordinal)) // StartsWith(char) 为 netcore API，net4x 轨用字符串重载
        {
            var close = host.IndexOf(']');
            if (close > 1) host = host[1..close];
        }
        if (host is "." or "localhost" or "127.0.0.1" or "::1" or "(local)" or "(localhost)" or "0.0.0.0") return true;
        foreach (var name in new[] { machineName, selfName })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var n = name!.Trim().TrimEnd('.').ToLowerInvariant();
            var slash = n.IndexOf('\\');
            var shortName = slash >= 0 ? n[(slash + 1)..] : n;
            if (host == n || host == shortName) return true;
        }
        if (localAddresses is null) return false;
        foreach (var address in localAddresses)
        {
            if (string.IsNullOrWhiteSpace(address)) continue;
            if (string.Equals(address.Trim(), host, StringComparison.OrdinalIgnoreCase)) return true;
            if (TryParseAddress(host, out var peerAddress) && TryParseAddress(address, out var localAddress)
                && peerAddress.Equals(localAddress))
                return true;
        }
        return false;
    }

    /// <summary>解析 IP 字面量；IPv6 的 %作用域 后缀先去掉（它是网卡编号，不是地址的一部分）。解析不了返回 false。</summary>
    private static bool TryParseAddress(string text, out IPAddress address)
    {
        var scope = text.IndexOf('%');
        return IPAddress.TryParse(scope > 0 ? text[..scope] : text, out address!);
    }
}
