using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Ha.Core.Support;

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
    private readonly string? _failoverAdapterHint; // 备用挂载网卡（主网卡失败时兜底）
    private readonly Action<string> _log;

    public VipManager(string vip, int prefix, string? adapterHint, Action<string> log,
        string? failoverAdapterHint = null)
    {
        _vip = vip;
        _prefix = prefix;
        _adapterHint = adapterHint;
        _failoverAdapterHint = failoverAdapterHint;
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
        // 显式 Enumerable.Reverse：net4x 上 byte[].Reverse() 会绑到 Span 版（返回 void）导致编译失败
        uint na = BitConverter.ToUInt32(Enumerable.Reverse(ipA.GetAddressBytes()).ToArray(), 0);
        uint nb = BitConverter.ToUInt32(Enumerable.Reverse(ipB.GetAddressBytes()).ToArray(), 0);
        return (na & mask) == (nb & mask);
    }

    /// <summary>
    /// 把 VIP 绑定到本机网卡（附加地址，不动原有地址/DHCP 状态）。
    /// 备用网卡兜底：主网卡路径任一环节失败（找不到同网段网卡/网卡 Down/DHCP/netsh 失败）
    /// 且配置了 FailoverAdapterName 时，改挂备用网卡——主网卡单点故障不导致 VIP 挂载全失败。
    /// 语法：netsh interface ipv4 add address name="X" addr=VIP mask=掩码（add 的传统参数形态，
    /// 不用 vip/len 斜杠简写——该写法在部分系统等价 set address 语义，会隐式切换静态模式，曾在实测中破坏 DHCP）。
    /// skipassource=yes：防止 VIP 抢占默认出网源地址（行业标准做法，WSFC 同款语义）。
    /// </summary>
    public async Task<string?> BindAsync()
    {
        if (IsHeld()) return null;

        var adapter = FindAdapterName();
        if (adapter is not null && !IsDhcpEnabled(adapter))
        {
            var err = await AddAddress(adapter);
            if (err is null)
            {
                _log($"VIP {_vip} 已绑定到网卡 {adapter}（附加地址，skipassource）");
                return null;
            }
            if (string.IsNullOrWhiteSpace(_failoverAdapterHint))
                return err; // 无备用网卡：主网卡失败即失败（既有行为）
            _log($"主网卡 {adapter} 绑定失败（{err}），尝试备用网卡 {_failoverAdapterHint}");
        }
        else if (!string.IsNullOrWhiteSpace(_failoverAdapterHint))
        {
            var reason = adapter is null ? "找不到与 VIP 同网段的可用网卡" : $"网卡 {adapter} 使用 DHCP";
            _log($"{reason}，尝试备用网卡 {_failoverAdapterHint}");
        }

        // ---- 备用网卡路径 ----
        if (string.IsNullOrWhiteSpace(_failoverAdapterHint))
            return $"找不到与 {_vip} 同网段的可用网卡";
        var failoverAdapter = FindNicByConnectionId(_failoverAdapterHint);
        if (failoverAdapter is null)
            return $"主网卡不可用，且备用网卡「{_failoverAdapterHint}」未找到";
        if (!HasAddressInSubnet(failoverAdapter))
            return $"备用网卡 {failoverAdapter} 与 {_vip} 不同网段";
        if (IsDhcpEnabled(failoverAdapter))
            return $"备用网卡 {failoverAdapter} 使用 DHCP：VIP 网卡必须配置静态 IP";
        var foErr = await AddAddress(failoverAdapter);
        if (foErr is not null) return foErr;
        _log($"VIP {_vip} 已绑定到备用网卡 {failoverAdapter}（主网卡故障期间的降级挂载）");
        return null;
    }

    /// <summary>当前持有 VIP 的网卡的故障描述（P0-1 活动网卡检测）。返回 null=网卡健康或 VIP 不在本机。
    /// Up 之外的状态（Down/NotPresent/LowerLayerDown 等）都算故障——网卡在但链路断同样不可服务。</summary>
    public string? HoldingAdapterError()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!nic.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == _vip)) continue;
                if (nic.OperationalStatus != OperationalStatus.Up)
                    return $"网卡 {nic.Name} 状态 {nic.OperationalStatus}";
                return null;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>活动网卡故障期间把 VIP 迁到备用网卡（运行期版——BindAsync 的兜底只在
    /// 绑定时刻生效，绑定后主网卡 down 无人处理）。从故障网卡解绑 → 备用网卡绑定。
    /// 返回 null=迁移成功（服务不中断，不触发切换）；错误文本=失败原因（调用方决定让位切换）。</summary>
    public async Task<string?> MigrateToFailoverAdapterAsync()
    {
        if (string.IsNullOrWhiteSpace(_failoverAdapterHint)) return "未配置备用网卡";
        // 从现持有网卡解绑（含 Down 状态的网卡——netsh 配置仍在，须显式清掉）
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!nic.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == _vip)) continue;
            var (delExit, _) = await RunNetsh($"interface ipv4 delete address \"{nic.Name}\" {_vip}");
            if (delExit == 0) _log($"网卡故障迁移：VIP {_vip} 已从 {nic.Name} 解绑");
            else _log($"网卡故障迁移：从 {nic.Name} 解绑失败（exit={delExit}，继续尝试备用网卡绑定）");
            break;
        }
        var failoverAdapter = FindNicByConnectionId(_failoverAdapterHint);
        if (failoverAdapter is null) return $"备用网卡「{_failoverAdapterHint}」未找到";
        if (!HasAddressInSubnet(failoverAdapter)) return $"备用网卡 {failoverAdapter} 与 {_vip} 不同网段";
        if (IsDhcpEnabled(failoverAdapter)) return $"备用网卡 {failoverAdapter} 使用 DHCP：VIP 网卡须静态 IP";
        var err = await AddAddress(failoverAdapter);
        if (err is not null) return err;
        _log($"VIP {_vip} 已迁移到备用网卡 {failoverAdapter}（主网卡故障期间的降级挂载）");
        BroadcastGratuitousArp(3);
        return null;
    }

    /// <summary>该网卡是否存在与 VIP 同网段的 IPv4 地址（备用网卡前置校验）。</summary>
    private bool HasAddressInSubnet(string adapterName)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == adapterName);
        if (nic is null) return false;
        foreach (var addr in nic.GetIPProperties().UnicastAddresses)
        {
            if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            if (SameSubnet(addr.Address.ToString(), _vip, addr.PrefixLength)) return true;
        }
        return false;
    }

    private async Task<string?> AddAddress(string adapter)
    {
        // 现代 netsh 形态：address=IP/前缀 是追加语义；skipassource=true 防止 VIP 抢占默认出网源地址。
        // 禁用旧 mask= 形态：2026-10-14 Win11 26100 实测三形态——
        //   mask= + skipassource=yes →「无效 skipassource 参数 (yes)」直接失败；
        //   mask= 不带 skipassource   → 语义等同 set address，整体替换网卡配置（DHCP 主地址被顶掉）；
        //   address=IP/24 + skipassource=true → 静态网卡上正确追加、SkipAsSource=True。
        var out1 = await RunNetsh($"interface ipv4 add address name=\"{adapter}\" address={_vip}/{_prefix} skipassource=true store=active");
        if (out1.exit != 0)
        {
            // 极老系统不认 skipassource 参数：去掉它用纯现代形态重试（仅损失源地址保护，不损追加语义）
            await Task.Delay(300);
            _log("skipassource 参数被拒绝，改用无该参数形态重试（VIP 可能参与源地址选择）");
            var out2 = await RunNetsh($"interface ipv4 add address name=\"{adapter}\" address={_vip}/{_prefix} store=active");
            if (out2.exit != 0)
                return $"netsh 绑定 VIP 失败 (exit={out2.exit}): {out2.output}";
        }
        return null;
    }

    /// <summary>网卡是否启用 DHCP（GetIPv4Properties 需 IPv4 绑定，取不到时按非 DHCP 处理交由 netsh 兜底）。</summary>
    private static bool IsDhcpEnabled(string adapterName)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == adapterName);
        return nic?.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled ?? false;
    }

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
        // SendARP 返回码语义（2026-10-14 实测分类：正常邻居 0 / 无应答 1168 或 31 / 未发出 67、1231）：
        // 对刚绑定本机的 VIP，无人应答（31/1168）才是健康结果——请求已广播，全网邻居缓存已被刷新；
        // 有应答（0）反而说明另一主机持有该 IP（地址冲突/脑裂信号）；67/1231 等表示请求根本没发出。
        var failures = 0;
        var conflict = false;
        for (int i = 0; i < count; i++)
        {
            var rc = ARPBroadcaster.Send(_vip);
            if (rc == 0) conflict = true;               // 有主机应答了 VIP 的 ARP
            else if (rc is not (31 or 1168)) failures++; // 31/1168=已广播无应答，其余=未发出
        }
        if (failures == 0 && !conflict)
            _log($"已广播 {count} 次免费 ARP（VIP={_vip}）");
        else if (failures == 0 && conflict)
            _log($"警告：有主机应答了 VIP={_vip} 的 ARP 请求，疑似地址冲突（请检查是否有其他机器占用该 IP）");
        else
            _log($"警告：免费 ARP 广播 {count} 次中 {failures} 次未发出（VIP 生效可能要等邻居 ARP 表老化）");
    }

    public void Dispose() { }

    /// <summary>netsh 输出编码：简中系统=GBK(936)，其余/取不到=UTF-8。乱码只影响错误文本可读性，不影响 exit code 判定。</summary>
    private static Encoding GetNetshEncoding()
    {
#if NET10_0_OR_GREATER
        try { return CodePagesEncodingProvider.Instance.GetEncoding(936) ?? Encoding.UTF8; }
        catch { return Encoding.UTF8; } // CodePagesEncodingProvider 在裁剪过的运行时上可能抛异常
#else
        // net4x 无 CodePagesEncodingProvider 类型（属 System.Text.Encoding.CodePages 包）；
        // 全功能框架自带全部 Windows 代码页，直取 936 即可
        try { return Encoding.GetEncoding(936); }
        catch { return Encoding.UTF8; }
#endif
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
            try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 进程恰好已自退 */ }
            try { await p.WaitForExitAsync(CancellationToken.None); } catch { /* Kill 后的收尾竞态 */ }
            return (-1, "netsh 执行超时（15s），已强制终止");
        }
        return (p.ExitCode, await stdoutTask + await stderrTask);
    }
}

/// <summary>免费 ARP 发送（IP Helper API SendArp，Win32，无需驱动）。</summary>
internal static class ARPBroadcaster
{
    // 导出名必须逐字符精确：iphlpapi.dll 导出的是 SendARP（ARP 全大写），
    // 写成 SendArp 在运行时抛「Entry point was not found」（2026-10-14 VIP 实测暴露）
    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destIp, uint srcIp, byte[]? macAddr, ref int macAddrLen);

    /// <summary>向全网邻居宣告 VIP→本机 MAC（sender=target=VIP 的经典 GARP 形态）。请求本身即广播，
    /// 收到请求/应答的邻居都会刷新缓存。返回 Win32 错误码：0=有主机应答；31/1168=已广播但无应答
    /// （对刚绑定本机的 VIP 属健康结果）；67/1231 等=请求未发出。</summary>
    public static int Send(string vip)
    {
        if (!IPAddress.TryParse(vip, out var ip)) return -1;
        uint n = BitConverter.ToUInt32(Enumerable.Reverse(ip.GetAddressBytes()).ToArray(), 0); // 显式 Enumerable.Reverse（net4x 绑定差异，见 SameSubnet）
        int len = 6;
        var mac = new byte[6];
        // sender=target=VIP 的经典免费 ARP 形态；显式源地址同时承担接口选择——
        // src=0 时多宿主系统可能选错源接口导致请求发不出（2026-10-14 实测 rc=67）
        return SendARP(n, n, mac, ref len);
    }
}
