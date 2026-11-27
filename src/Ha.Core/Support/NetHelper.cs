using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Ha.Core.Support;

/// <summary>网络工具：IPv4 运算、本机地址探测（不依赖外部命令，便于单元测试与普通 Windows 兼容）。
/// 系统网络命令（netsh）的执行入口见 <see cref="NetshRunner"/>。</summary>
public static class NetHelper
{
    /// <summary>找与 <paramref name="peerOrVip"/> 同网段的本机 IPv4 地址（物理/虚拟网卡均可）。</summary>
    public static string? FindLocalAddressInSameSubnet(string peerOrVip)
    {
        if (!IPAddress.TryParse(peerOrVip, out var target)) return null;
        foreach (var (ip, prefix) in EnumerateIPv4WithPrefix())
        {
            if (IPv4Math.SameSubnet(ip, target, prefix)) return ip.ToString();
        }
        return null;
    }

    /// <summary>枚举本机所有 IPv4 单播地址（含网卡名），用于安装向导展示。</summary>
    public static List<(string Adapter, string Ip, int Prefix)> EnumerateIPv4()
    {
        var list = new List<(string, string, int)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                list.Add((nic.Name, addr.Address.ToString(), addr.PrefixLength));
            }
        }
        return list;
    }

    /// <summary>处于 Up 状态的非回环网卡上的 IPv4 单播地址及其前缀长度（网段判定的口径：只认在用网卡）。</summary>
    internal static List<(IPAddress Ip, int Prefix)> EnumerateIPv4WithPrefix()
    {
        var list = new List<(IPAddress, int)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (addr.PrefixLength is < 0 or > 32) continue;
                    list.Add((addr.Address, addr.PrefixLength));
                }
            }
        }
        catch { /* 网卡枚举在协议栈未就绪时抛 NetworkInformationException：按无地址处理 */ }
        return list;
    }
}

/// <summary>
/// IPv4 运算（纯函数）。uint 采用「首字节为最高位」的主机序语义（与点分十进制读法一致）：
/// 192.168.1.204 → 0xC0A801CC，掩码按 prefix 左移构造。涉及 Win32 IP Helper API（SendARP 等）的入参
/// 必须用 <see cref="ToIpAddr"/>——那是网络字节序的原样读出，与本类其余方法的语义相反。
/// </summary>
public static class IPv4Math
{
    /// <summary>点分十进制语义的 uint：192.168.1.204 → 0xC0A801CC。</summary>
    public static uint ToUint(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    /// <summary>
    /// Win32 IP Helper API 的 IPAddr 入参（SendARP / ResolveIpNetEntry2 等）：地址字节不经反转、原样小端读出。
    /// IPAddr 的文档语义是网络字节序的 ULONG——192.168.1.204 的四个字节 C0 A8 01 CC 在小端机器上直接读出
    /// 即 0xCC01A8C0。先反转再读得到的是另一个地址（204.1.168.192），请求根本发不出去。
    /// </summary>
    public static uint ToIpAddr(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 ? BitConverter.ToUInt32(b, 0) : throw new ArgumentException("仅支持 IPv4 地址", nameof(ip));
    }

    /// <summary>前缀长度 → 掩码（主机序语义）；prefix 钳制在 0..32。</summary>
    public static uint Mask(int prefix) => prefix <= 0 ? 0u : prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);

    public static bool SameSubnet(IPAddress a, IPAddress b, int prefix)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork || b.AddressFamily != AddressFamily.InterNetwork) return false;
        if (prefix is < 0 or > 32) return false;
        var mask = Mask(prefix);
        return (ToUint(a) & mask) == (ToUint(b) & mask);
    }

    /// <summary>该地址所在子网的网络地址（prefix=31/32 无网络/广播之分，返回自身）。</summary>
    public static IPAddress NetworkAddress(IPAddress ip, int prefix)
    {
        var n = ToUint(ip) & Mask(prefix);
        return FromUint(prefix >= 31 ? ToUint(ip) : n);
    }

    /// <summary>该地址所在子网的广播地址（prefix=31/32 返回自身）。</summary>
    public static IPAddress BroadcastAddress(IPAddress ip, int prefix)
    {
        var b = ToUint(ip) | ~Mask(prefix);
        return FromUint(prefix >= 31 ? ToUint(ip) : b);
    }

    /// <summary>主机序 uint → IPAddress。</summary>
    public static IPAddress FromUint(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    /// <summary>
    /// 可用作虚拟 IP 的 IPv4 单播地址：排除回环、未指定、链路本地（APIPA）、组播、保留类与广播。
    /// IPv6 不属于「格式错误」而是当前版本不支持——调用方按 <see cref="AddressFamily"/> 另行给出提示。
    /// </summary>
    public static bool IsUsableVipAddress(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var v = ToUint(ip);
        if (IPAddress.IsLoopback(ip) || v == 0) return false;            // 127/8 回环、0.0.0.0
        var first = (byte)(v >> 24);
        if (first >= 224) return false;                                   // 组播 224-239、保留 240-255（含 255.255.255.255）
        return (v & 0xFFFF0000) != 0xA9FE0000u;                           // 169.254.0.0/16 链路本地（APIPA）
    }
}

/// <summary>
/// 系统网络命令 netsh 的统一执行入口（VIP 管理与防火墙规则共用）。
///  - 以 %SystemRoot%\System32 全路径启动：不经搜索路径解析，安装在用户可写目录时不会被同名程序顶替；
///  - 两路输出并行异步读取 + 真超时：超时判定用 WhenAny（不依赖取消异常，两轨一致），到点强杀并返回 Exit=-1，
///    不与输出读取互锁；
///  - 输出按系统 OEM 代码页解码：netsh 是控制台程序，重定向时按系统代码页输出（简中 936、英文 437），
///    乱码只影响错误文本可读性，不影响退出码判定。
/// 失败条件：netsh 无法启动（文件缺失/权限）时返回 Exit=1 与异常消息，不抛出。
/// </summary>
public static class NetshRunner
{
    public const int DefaultTimeoutMs = 15000;

    /// <summary>同步执行（防火墙规则管理等服务启动期的调用方使用）。</summary>
    public static (int Exit, string Output) Run(string args) => Run(args, DefaultTimeoutMs);

    /// <summary>同步执行并指定超时。</summary>
    public static (int Exit, string Output) Run(string args, int timeoutMs) =>
        RunAsync(args, timeoutMs).GetAwaiter().GetResult();

    /// <summary>异步执行（VIP 绑定/解绑等在引擎线程上等待的调用方使用）。</summary>
    public static async Task<(int Exit, string Output)> RunAsync(string args, int timeoutMs = DefaultTimeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(ProcessCompat.SystemToolPath("netsh.exe"), args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ProcessCompat.SystemToolEncoding,
                StandardErrorEncoding = ProcessCompat.SystemToolEncoding
            };
            using var p = Process.Start(psi)!;
            return await WaitOutputAsync(p, timeoutMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (1, $"netsh 无法执行: {ex.Message}");
        }
    }

    /// <summary>并行读两路输出并限时等待退出；超时强杀整棵进程树。</summary>
    internal static async Task<(int Exit, string Output)> WaitOutputAsync(Process p, int timeoutMs)
    {
        // 读流任务先行：若先同步 ReadToEnd 再等退出，stderr 超出管道缓冲时两路会互相等死
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        var exitTask = ProcessCompat.WaitForExitAsync(p, CancellationToken.None);
        var finished = await Task.WhenAny(exitTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (finished != exitTask)
        {
            try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 进程恰好已自退 */ }
            await Task.WhenAny(exitTask, Task.Delay(3000)).ConfigureAwait(false);
            return (-1, $"netsh 执行超时（{timeoutMs / 1000}s），已强制终止");
        }
        try { await exitTask.ConfigureAwait(false); } catch { /* 退出码仍可读 */ }
        // 进程已退出：输出随后即到；若被同进程树的子进程继承了管道句柄，最多再等 2s 而不是无限等
        var outputs = Task.WhenAll(stdoutTask, stderrTask);
        if (await Task.WhenAny(outputs, Task.Delay(2000)).ConfigureAwait(false) == outputs)
            return (p.ExitCode, stdoutTask.Result + stderrTask.Result);
        return (p.ExitCode, (stdoutTask.Status == TaskStatus.RanToCompletion ? stdoutTask.Result : "")
                                    + (stderrTask.Status == TaskStatus.RanToCompletion ? stderrTask.Result : ""));
    }
}
