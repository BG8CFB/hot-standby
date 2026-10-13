using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Ha.Net;

/// <summary>
/// 虚拟 IP 管理：把 VIP 作为附加地址绑定到网卡 / 解绑 / 免费ARP广播刷新交换机 MAC 表。
/// 实现方式（行业标准）：netsh interface ipv4 add/delete address —— 与 WSFC 一致，
/// 兼容 Windows Server 2008R2 ~ 2025 与 Win10/11（netsh 语法多年稳定）。
/// 备用路径：直接调 NetTCpip 私有 API 不做，netsh 是微软官方支持面，维护成本最低。
/// </summary>
public sealed partial class VipManager : IDisposable
{
    private readonly string _vip;
    private readonly int _prefix;
    private readonly string? _adapterHint;
    private readonly Action<string> _log;

    public VipManager(string vip, int prefix, string? adapterHint, Action<string> log)
    {
        _vip = vip;
        _prefix = prefix;
        _adapterHint = adapterHint;
        _log = log;
    }

    public string Vip => _vip;

    /// <summary>VIP 是否当前绑定在本机任一网卡上。</summary>
    public bool IsHeld()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.ToString() == _vip);
        }
        catch { return false; }
    }

    /// <summary>绑定的网卡接口名（netsh 用接口 index 更稳，这里用名字，中英文系统均可用）。</summary>
    public string? FindAdapterName()
    {
        if (!string.IsNullOrWhiteSpace(_adapterHint))
        {
            var hinted = FindNicByConnectionId(_adapterHint);
            if (hinted is not null) return hinted;
            _log($"提示的网卡「{_adapterHint}」未找到，自动选择同网段网卡");
        }

        // 自动：找与 VIP 同网段的 UP 状态物理网卡
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                if (SameSubnet(addr.Address.ToString(), _vip, addr.PrefixLength)) return nic.Name;
            }
        }
        return null;
    }

    private static string? FindNicByConnectionId(string connectionId)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            // NetworkInterface.Name 就是接口名（"以太网"/"Ethernet"），与 netsh 界面名一致
            if (string.Equals(nic.Name, connectionId, StringComparison.OrdinalIgnoreCase)) return nic.Name;
            var desc = nic.Description;
            if (!string.IsNullOrEmpty(desc) && desc.Contains(connectionId, StringComparison.OrdinalIgnoreCase)) return nic.Name;
        }
        return null;
    }

    private static bool SameSubnet(string a, string b, int prefix)
    {
        if (!IPAddress.TryParse(a, out var ipA) || !IPAddress.TryParse(b, out var ipB)) return false;
        if (prefix is < 0 or > 32) return false;
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        uint na = BitConverter.ToUInt32(ipA.GetAddressBytes().Reverse().ToArray(), 0);
        uint nb = BitConverter.ToUInt32(ipB.GetAddressBytes().Reverse().ToArray(), 0);
        return (na & mask) == (nb & mask);
    }

    /// <summary>把 VIP 绑定到本机网卡。成功返回 null，失败返回错误描述。</summary>
    /// <summary>
    /// 把 VIP 绑定到本机网卡（附加地址，不动原有地址/DHCP 状态）。
    /// 语法：netsh interface ipv4 add address name="X" addr=VIP mask=掩码（add 的传统参数形态，
    /// 不用 vip/len 斜杠简写——该写法在部分系统等价 set address 语义，会隐式切换静态模式，曾在实测中破坏 DHCP）。
    /// skipassource=yes：防止 VIP 抢占默认出网源地址（行业标准做法，WSFC 同款语义）。
    /// </summary>
    public async Task<string?> BindAsync()
    {
        if (IsHeld()) return null;

        var adapter = FindAdapterName();
        if (adapter is null) return $"找不到与 {_vip} 同网段的可用网卡";

        var mask = PrefixToMask(_prefix);
        var err = await AddAddress(adapter, mask);
        if (err is not null) return err;

        _log($"VIP {_vip} 已绑定到网卡 {adapter}（附加地址，skipassource）");
        return null;
    }

    private async Task<string?> AddAddress(string adapter, string mask)
    {
        var args = $"interface ipv4 add address name=\"{adapter}\" addr={_vip} mask={mask} skipassource=yes store=active";
        var out1 = await RunNetsh(args);
        if (out1.exit != 0)
        {
            // 个别旧系统不认 skipassource：去掉该参数重试一次
            await Task.Delay(300);
            var args2 = $"interface ipv4 add address name=\"{adapter}\" addr={_vip} mask={mask} store=active";
            out1 = await RunNetsh(args2);
            if (out1.exit != 0)
                return $"netsh 绑定 VIP 失败 (exit={out1.exit}): {out1.output}";
        }
        return null;
    }

    /// <summary>前缀长度 → 点分掩码（24→255.255.255.0）。</summary>
    public static string PrefixToMask(int prefix) =>
        prefix <= 0 ? "0.0.0.0" :
        prefix >= 32 ? "255.255.255.255" :
        $"{string.Join(".", Enumerable.Range(0, 4).Select(i =>
        {
            var bits = Math.Clamp(prefix - i * 8, 0, 8);
            return bits == 0 ? 0 : (255 << (8 - bits)) & 255;
        }))}";

    /// <summary>从本机网卡移除 VIP。</summary>
    public async Task<string?> UnbindAsync()
    {
        if (!IsHeld()) return null;
        // 接口名未知时逐个网卡尝试删除
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == _vip))
            {
                var out1 = await RunNetsh($"interface ipv4 delete address \"{nic.Name}\" {_vip}");
                if (out1.exit == 0)
                {
                    _log($"VIP {_vip} 已从网卡 {nic.Name} 解绑");
                    return null;
    }
            }
        }
        return $"VIP {_vip} 未找到绑定网卡";
    }

    /// <summary>广播免费 ARP（gratuitous ARP），让交换机/邻居立刻把 VIP 的 MAC 指向本机。切换秒级生效的关键。</summary>
    public void BroadcastGratuitousArp(int count = 5)
    {
        var failures = 0;
        for (int i = 0; i < count; i++)
            if (ARPBroadcaster.Send(_vip) != 0) failures++;
        if (failures == 0)
            _log($"已广播 {count} 次免费 ARP（VIP={_vip}）");
        else
            _log($"警告：免费 ARP 广播 {count} 次中 {failures} 次失败（SendArp 返回非 0，VIP 生效可能要等邻居 ARP 表老化）");
    }

    public void Dispose() { }

    /// <summary>netsh 输出编码：简中系统=GBK(936)，其余/取不到=UTF-8。乱码只影响错误文本可读性，不影响 exit code 判定。</summary>
    private static Encoding GetNetshEncoding()
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(936) ?? Encoding.UTF8; }
        catch { return Encoding.UTF8; } // CodePagesEncodingProvider 在裁剪过的运行时上可能抛异常
    }

    private static async Task<(int exit, string output)> RunNetsh(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = GetNetshEncoding(),
            StandardErrorEncoding = GetNetshEncoding()
        };
        using var p = Process.Start(psi)!;
        // 读流任务与等待退出并行启动：若先同步 ReadToEnd 再 WaitForExit，进程挂死时会互相等死
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        try
        {
            // 15s 超时强杀（参照 DiagCollector.RunCapture 模式）：netsh 卡死绝不能拖住 VIP 漂移主流程
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await p.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* 进程恰好已自退 */ }
            try { await p.WaitForExitAsync(CancellationToken.None); } catch { /* Kill 后的收尾竞态 */ }
            return (-1, "netsh 执行超时（15s），已强制终止");
        }
        return (p.ExitCode, await stdoutTask + await stderrTask);
    }
}

/// <summary>免费 ARP 发送（IP Helper API SendArp，Win32，无需驱动）。</summary>
internal static class ARPBroadcaster
{
    [DllImport("iphlpapi.dll")]
    private static extern int SendArp(uint destIp, uint srcIp, byte[]? macAddr, ref int macAddrLen);

    /// <summary>向全网邻居宣告 VIP→本机 MAC。SendArp 请求的响应者会更新 ARP 缓存。
    /// 返回 Win32 错误码（0=成功），失败时调用方可记录并告警。</summary>
    public static int Send(string vip)
    {
        if (!IPAddress.TryParse(vip, out var ip)) return -1;
        uint dest = BitConverter.ToUInt32(ip.GetAddressBytes().Reverse().ToArray(), 0);
        int len = 6;
        var mac = new byte[6];
        // 目标=VIP：本地直连网络上的主机/交换机收到对该 IP 的 ARP 请求都会刷新缓存
        return SendArp(dest, 0, mac, ref len);
    }
}
