using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Ha.Core.Support;

namespace Ha.Net;

/// <summary>
/// 集群地址上下文（由引擎按配置注入，可选）：
///  - <see cref="Self"/> / <see cref="Peer"/> 是两节点自身的地址（本机地址、对端地址、附加心跳链路两端、附加传输地址）。
///    VIP 不得与其中任何一个相同：相同即拒绝绑定与解绑——解绑会把该节点自己的网卡地址删掉，节点直接掉出网络。
/// 绑定前的冲突探测不看这份上下文：计划内切换的时序是「旧主先解绑、新主后才绑定」，绑定时还有主机应答 VIP
/// 就说明旧主仍在以主节点身份运行（或集群外有主机占用），一律按冲突拒绝——对端不应答 VIP 是切换协议的前提。
/// 未注入时：VIP 与节点地址相同的校验不生效。
/// </summary>
public sealed class VipClusterAddresses
{
    public IReadOnlyList<string> Self { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Peer { get; init; } = Array.Empty<string>();
}

/// <summary>一次 ARP 探测的结果：Win32 返回码与应答方 MAC（无应答或未发出时为 null）。</summary>
internal readonly record struct ArpReply(int Rc, byte[]? Mac);

/// <summary>ARP 探测结果的分类。</summary>
internal enum ArpOutcome
{
    /// <summary>有应答，且应答 MAC 属于本机网卡：协议栈对本机地址自答，属正常。</summary>
    SelfAnswered,
    /// <summary>有应答，且应答 MAC 不属于本机：有其它主机在用这个地址。</summary>
    ForeignAnswered,
    /// <summary>请求已发出但无人应答（ERROR_BAD_NET_NAME 67；2003 及更早系统为 ERROR_GEN_FAILURE 31）。</summary>
    NoReply,
    /// <summary>ERROR_NOT_FOUND 1168：源地址不是本机接口地址——绑定之前调用、或地址已被移除，请求未发出。</summary>
    SourceNotLocal,
    /// <summary>其它错误：请求未发出。</summary>
    NotSent,
}

/// <summary>ARP 返回码分类（纯函数）。返回码语义取自 SendARP 官方文档。</summary>
internal static class ArpClassifier
{
    public const int NoError = 0;
    public const int ErrorGenFailure = 31;
    public const int ErrorBadNetName = 67;
    public const int ErrorNotFound = 1168;

    public static ArpOutcome Classify(int rc, byte[]? mac, IEnumerable<string> localMacHexes)
    {
        if (rc == NoError)
        {
            if (mac is null || mac.Length < 6) return ArpOutcome.NotSent; // 成功却没有 MAC：当作没拿到结果
            return localMacHexes.Contains(MacHex(mac)) ? ArpOutcome.SelfAnswered : ArpOutcome.ForeignAnswered;
        }
        if (rc is ErrorBadNetName or ErrorGenFailure) return ArpOutcome.NoReply;
        if (rc == ErrorNotFound) return ArpOutcome.SourceNotLocal;
        return ArpOutcome.NotSent;
    }

    /// <summary>MAC 的可读形态（前 6 字节，AA-BB-CC-DD-EE-FF）。</summary>
    public static string MacHex(byte[] mac) =>
        BitConverter.ToString(mac, 0, Math.Min(6, mac.Length));
}

/// <summary>
/// 邻居表 / ARP 的 Win32 IP Helper 调用。入参地址一律用 <see cref="IPv4Math.ToIpAddr"/>（网络字节序）。
/// 失败条件：ResolveIpNetEntry2 自 Vista SP1 / Server 2008 起可用，更老系统抛 EntryPointNotFoundException，由调用方回落 SendARP。
/// </summary>
internal static class NeighborArp
{
    // 导出名必须逐字符精确：iphlpapi.dll 导出的是 SendARP（ARP 全大写），
    // 写成 SendArp 在运行时抛「Entry point was not found」（2026-10-14 VIP 实测暴露）
    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref int macAddrLen);

    [DllImport("iphlpapi.dll")]
    private static extern int ResolveIpNetEntry2(ref MibIpNetRow2 row, ref SockaddrInet sourceAddress);

    [DllImport("iphlpapi.dll", EntryPoint = "ResolveIpNetEntry2")]
    private static extern int ResolveIpNetEntry2NoSource(ref MibIpNetRow2 row, IntPtr sourceAddress);

    /// <summary>
    /// SendARP：向 dest 发 ARP 请求，src 用于选择出接口（须为本机接口地址或 0.0.0.0）。
    /// pMacAddr 文档要求至少两个 ULONG（8 字节）。
    /// </summary>
    public static ArpReply SendArp(IPAddress dest, IPAddress src)
    {
        var mac = new byte[8];
        var len = 8;
        var rc = SendARP(IPv4Math.ToIpAddr(dest), src.Equals(IPAddress.Any) ? 0u : IPv4Math.ToIpAddr(src), mac, ref len);
        return rc == 0 && len >= 1 && len <= mac.Length
            ? new ArpReply(rc, mac.Take(Math.Min(len, 6)).ToArray())
            : new ArpReply(rc, null);
    }

    /// <summary>
    /// ResolveIpNetEntry2：先清掉该接口上目标地址的近邻缓存项，再发真实 ARP 请求解析（官方文档语义）。
    /// 用它做绑定前的冲突探测而不用 SendARP：SendARP 命中近邻缓存时直接返回缓存里的旧 MAC——旧主生前留下的
    /// 陈旧缓存项会把「对端已死」误报成「有人应答」。
    /// </summary>
    public static ArpReply Resolve(IPAddress target, int interfaceIndex, IPAddress sourceAddress)
    {
        var row = new MibIpNetRow2();
        FillSockaddr(ref row.Address, target);
        row.InterfaceIndex = unchecked((uint)interfaceIndex);
        var rc = sourceAddress.Equals(IPAddress.Any) ? ResolveIpNetEntry2NoSource(ref row, IntPtr.Zero) : ResolveIpNetEntry2WithSource(ref row, sourceAddress);
        var len = (int)row.PhysicalAddressLength;
        var mac = new byte[Math.Min(len, row.PhysicalAddress.Length)];
        Array.Copy(row.PhysicalAddress, mac, mac.Length);
        return rc == 0 && len is >= 1 and <= 32 ? new ArpReply(rc, mac) : new ArpReply(rc, null);
    }

    private static int ResolveIpNetEntry2WithSource(ref MibIpNetRow2 row, IPAddress sourceAddress)
    {
        var src = new SockaddrInet();
        FillSockaddr(ref src, sourceAddress);
        return ResolveIpNetEntry2(ref row, ref src);
    }

    /// <summary>SOCKADDR_INET 是 sockaddr_in（16 字节）与 sockaddr_in6（28 字节）的联合：IPv4 地址落在偏移 4~8。</summary>
    private static void FillSockaddr(ref SockaddrInet s, IPAddress ipv4)
    {
        s = default;
        s.si_family = 2; // AF_INET
        s.AddressOrFlowInfo = IPv4Math.ToIpAddr(ipv4); // sockaddr_in.sin_addr 与联合体首 4 字节同位置，网络字节序原样写入
    }

    /// <summary>
    /// SOCKADDR_INET（28 字节）：si_family(2) + 端口(2) + IPv4 地址或 flowinfo(4) + IPv6 地址(16) + scope id(4)。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SockaddrInet
    {
        public ushort si_family;
        public ushort sin_port;
        public uint AddressOrFlowInfo;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] Ipv6Address;
        public uint sin_scope_id;
    }

    /// <summary>
    /// MIB_IPNET_ROW2（x64/x86 默认 8 字节对齐下均为 88 字节）：Address(28) @0、InterfaceIndex(4) @28、
    /// InterfaceLuid(8) @32、PhysicalAddress[32] @40、PhysicalAddressLength(4) @72、State(4) @76、Flags(1) @80、
    /// ReachabilityTime(4) @84。布局由单测以 Marshal.OffsetOf 锁定。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow2
    {
        public SockaddrInet Address;
        public uint InterfaceIndex;
        public ulong InterfaceLuid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PhysicalAddress;
        public uint PhysicalAddressLength;
        public int State;
        public byte Flags;
        public uint ReachabilityTime;
    }

    /// <summary>结构体布局自检（单测用）：返回 (MIB_IPNET_ROW2 大小, SOCKADDR_INET 大小)。</summary>
    public static (int RowSize, int SockaddrSize) StructSizes() =>
        (Marshal.SizeOf(typeof(MibIpNetRow2)), Marshal.SizeOf(typeof(SockaddrInet)));

    /// <summary>MIB_IPNET_ROW2 各字段偏移（单测用，锁定 x64/x86 下的布局）。</summary>
    public static (IntPtr Address, IntPtr InterfaceIndex, IntPtr InterfaceLuid, IntPtr PhysicalAddress,
        IntPtr PhysicalAddressLength, IntPtr State, IntPtr Flags, IntPtr ReachabilityTime) RowOffsets() => (
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.Address)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.InterfaceIndex)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.InterfaceLuid)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.PhysicalAddress)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.PhysicalAddressLength)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.State)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.Flags)),
        Marshal.OffsetOf(typeof(MibIpNetRow2), nameof(MibIpNetRow2.ReachabilityTime)));
}

/// <summary>本机网卡快照：VIP 管理的全部网卡判定都基于它，单测注入假网卡而不触碰真实网络。</summary>
public sealed record NicSnapshot
{
    public string Name { get; init; } = "";
    public string Id { get; init; } = "";
    /// <summary>IPv4 接口索引（ResolveIpNetEntry2 用）；取不到为 -1。</summary>
    public int Index { get; init; } = -1;
    public OperationalStatus Status { get; init; } = OperationalStatus.Up;
    public NetworkInterfaceType Type { get; init; } = NetworkInterfaceType.Ethernet;
    public string Description { get; init; } = "";
    public bool IsDhcp { get; init; }
    public IReadOnlyList<(string Ip, int Prefix)> Addresses { get; init; } = Array.Empty<(string, int)>();
    /// <summary>Addresses 中各地址的重复地址检测状态（与 Addresses 同序同长；空=未采集到，按 Preferred 处理）。
    /// 处于 Duplicate / Invalid 的地址内核不收不发——挂在网卡上也不可用。</summary>
    public IReadOnlyList<DuplicateAddressDetectionState> DadStates { get; init; } = Array.Empty<DuplicateAddressDetectionState>();
    public IReadOnlyList<string> Gateways { get; init; } = Array.Empty<string>();
    /// <summary>MAC（AA-BB-CC-DD-EE-FF）；无物理地址的虚拟适配器为空串。</summary>
    public string Mac { get; init; } = "";
}

/// <summary>真实网卡快照。</summary>
internal static class NetworkSnapshot
{
    public static List<NicSnapshot> Capture()
    {
        var list = new List<NicSnapshot>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var props = nic.GetIPProperties();
                var v4 = props.GetIPv4Properties();
                var addresses = new List<(string, int)>();
                var dadStates = new List<DuplicateAddressDetectionState>();
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    addresses.Add((addr.Address.ToString(), addr.PrefixLength));
                    // 重复地址检测状态：个别隧道 / 虚拟适配器上读不到，按「未知=Preferred」记
                    try { dadStates.Add(addr.DuplicateAddressDetectionState); }
                    catch (NetworkInformationException) { dadStates.Add(DuplicateAddressDetectionState.Preferred); }
                }
                var gateways = new List<string>();
                foreach (var gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork) gateways.Add(gw.Address.ToString());
                }
                var mac = nic.GetPhysicalAddress()?.GetAddressBytes();
                list.Add(new NicSnapshot
                {
                    Name = nic.Name,
                    Id = nic.Id,
                    Index = v4?.Index ?? -1,
                    Status = nic.OperationalStatus,
                    Type = nic.NetworkInterfaceType,
                    Description = nic.Description ?? "",
                    IsDhcp = v4?.IsDhcpEnabled ?? false,
                    Addresses = addresses,
                    DadStates = dadStates,
                    Gateways = gateways,
                    Mac = mac is { Length: > 0 } ? BitConverter.ToString(mac) : ""
                });
            }
            catch { /* 个别隧道/虚拟适配器读属性抛 NetworkInformationException：跳过，不影响其余网卡 */ }
        }
        return list;
    }
}

/// <summary>VIP 管理的环境依赖（网卡枚举、netsh 执行、ARP 调用），生产用默认值，单测注入替身。</summary>
internal sealed class VipEnvironment
{
    public Func<List<NicSnapshot>> Capture { get; init; } = NetworkSnapshot.Capture;
    public Func<string, Task<(int Exit, string Output)>> Netsh { get; init; } = args => NetshRunner.RunAsync(args);
    /// <summary>绑定前冲突探测：清近邻缓存项后发真实 ARP 请求。</summary>
    public Func<IPAddress, int, IPAddress, ArpReply> ResolveNeighbor { get; init; } = NeighborArp.Resolve;
    /// <summary>SendARP。</summary>
    public Func<IPAddress, IPAddress, ArpReply> SendArp { get; init; } = NeighborArp.SendArp;

    /// <summary>
    /// 冲突探测等待预算的覆写（仅测试用）：null = 产品默认 <see cref="VipManager.ConflictProbeBudgetMs"/>。
    /// 探测经 Task.Run 上线程池，满载测试机上的排队延迟可超过产品预算，让「有应答→拒绝」用例走成超时放行——
    /// 环境假象，非产品缺陷；测试放宽预算以确定性等到替身应答。生产路径不设此值，预算仍是 500ms。
    /// </summary>
    public int? ConflictProbeBudgetMsOverride { get; init; }
}

/// <summary>netsh interface ipv4 命令行拼装与输出解析（纯函数）。</summary>
internal static class VipNetsh
{
    /// <summary>现代 netsh 形态：address=IP/前缀 是追加语义；skipassource=true 防止 VIP 抢占默认出网源地址。</summary>
    public static string AddAddress(string nic, string vip, int prefix, bool skipAsSource) =>
        $"interface ipv4 add address name=\"{QuoteNic(nic)}\" address={vip}/{prefix}{(skipAsSource ? " skipassource=true" : "")} store=active";

    public static string DeleteAddress(string nic, string vip) =>
        $"interface ipv4 delete address \"{QuoteNic(nic)}\" {vip}";

    /// <summary>禁用 / 恢复网卡的重复地址检测。store=active 只改运行中的协议栈（重启即还原），缺省形态写持久配置。</summary>
    public static string SetDadTransmits(string nic, int transmits, bool persistent) =>
        $"interface ipv4 set interface \"{QuoteNic(nic)}\" dadtransmits={transmits}{(persistent ? "" : " store=active")}";

    /// <summary>网卡的持久地址配置：区分「网卡自有地址」与「HotHA 以 store=active 追加的 VIP」。</summary>
    public static string ShowPersistentAddresses(string nic) =>
        $"interface ipv4 show addresses name=\"{QuoteNic(nic)}\" store=persistent";

    /// <summary>网卡名里的引号会截断 netsh 参数，直接剔除。</summary>
    private static string QuoteNic(string nic) => (nic ?? "").Replace("\"", "");
}

/// <summary>
/// 虚拟 IP 管理：把 VIP 作为附加地址绑定到网卡 / 解绑 / 免费 ARP 通告。
/// 实现方式（行业标准）：netsh interface ipv4 add/delete address —— 与 WSFC（Windows 故障转移群集）一致，
/// 兼容 Windows Server 2008R2 ~ 2025 与 Win10/11（netsh 语法多年稳定）。
/// 地址归属：HotHA 追加的 VIP 用 store=active，不进网卡的持久配置；网卡自有的地址（静态配置、DHCP 租约）
/// 一律拒绝绑定与解绑——否则解绑会把节点自己的主 IP 从网卡上删掉。
/// 禁用旧 mask= 形态：2026-10-14 Win11 26100 实测——mask= 形态语义等同 set address，会整体替换网卡配置
/// （DHCP 主地址被顶掉）；skipassource 取值是 true/false，写 yes 报「无效 skipassource 参数」。
/// </summary>
public sealed partial class VipManager : IDisposable
{
    /// <summary>Windows IPv4 重复地址检测的默认探测次数（系统默认值）：持有 VIP 期间置 0，释放后恢复。</summary>
    public const int DefaultDadTransmits = 3;

    /// <summary>
    /// 绑定前冲突探测的等待预算。活动主机的 ARP 应答在数十毫秒内返回；无人应答时系统要 3~4 秒才报无应答——
    /// 非计划倒换（对端已死）不能等这么久：预算内无应答即按无冲突放行，迟到的结果只留痕。
    /// </summary>
    public const int ConflictProbeBudgetMs = 500;

    /// <summary>线路级通告的重复次数上限：以 VIP 为源向网关发正常 ARP 请求，请求帧必上线路。</summary>
    public const int WireAnnounceMaxCount = 3;

    private const int DadStoreUnknown = 0, DadStoreActive = 1, DadStorePersistentOnly = 2;

    private static readonly string[] VirtualAdapterKeywords =
        { "virtual", "虚拟", "hyper-v", "vmware", "virtualbox", "vpn", "tap-", "wsl", "bluetooth", "loopback", "tunnel" };

    private readonly string _vip;
    private readonly int _prefix;
    private readonly IPAddress? _vipAddress;
    private readonly string? _vipInvalidReason;
    private readonly string? _adapterHint;
    private readonly string? _failoverAdapterHint; // 备用挂载网卡（主网卡失败时兜底）
    private readonly Action<string> _log;
    private readonly VipClusterAddresses _cluster;
    private readonly VipEnvironment _env;
    private readonly Regex _vipToken;
    private int _dadStoreMode = DadStoreUnknown;
    private Task _pendingAnnouncements = Task.CompletedTask;

    /// <param name="vip">虚拟 IP（IPv4 单播）。</param>
    /// <param name="prefix">前缀长度。</param>
    /// <param name="adapterHint">提示网卡名（接口名或描述片段）；null=自动选择。</param>
    /// <param name="log">日志出口。</param>
    /// <param name="failoverAdapterHint">备用挂载网卡名。</param>
    /// <param name="cluster">集群地址上下文（可选，见 <see cref="VipClusterAddresses"/>）。</param>
    public VipManager(string vip, int prefix, string? adapterHint, Action<string> log,
        string? failoverAdapterHint = null, VipClusterAddresses? cluster = null)
        : this(vip, prefix, adapterHint, log, failoverAdapterHint, cluster, new VipEnvironment())
    {
    }

    /// <summary>带环境依赖的构造（测试注入假网卡 / 假 netsh / 假 ARP）。</summary>
    internal VipManager(string vip, int prefix, string? adapterHint, Action<string> log,
        string? failoverAdapterHint, VipClusterAddresses? cluster, VipEnvironment env)
    {
        _vip = (vip ?? "").Trim();
        _prefix = prefix;
        _adapterHint = adapterHint;
        _failoverAdapterHint = failoverAdapterHint;
        _log = log;
        _cluster = cluster ?? new VipClusterAddresses();
        _env = env;
        _vipToken = new Regex(@"(?<![\d.])" + Regex.Escape(_vip) + @"(?![\d.])", RegexOptions.CultureInvariant);
        _vipInvalidReason = ValidateVip(_vip, prefix, out _vipAddress);
    }

    private static string? ValidateVip(string vip, int prefix, out IPAddress? parsed)
    {
        parsed = null;
        if (!IPAddress.TryParse(vip, out var ip))
            return $"虚拟 IP「{vip}」不是合法的 IP 地址";
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return $"虚拟 IP {vip} 是 IPv6 地址——当前版本仅支持 IPv4";
        if (!IPv4Math.IsUsableVipAddress(ip))
            return $"虚拟 IP {vip} 不是可用的 IPv4 单播地址（不能是回环、链路本地、组播、广播或保留地址）";
        if (prefix is < 1 or > 32)
            return $"虚拟 IP {vip} 的前缀长度 {prefix} 非法（应为 1~32）";
        parsed = ip;
        return null;
    }

    public string Vip => _vip;

    /// <summary>
    /// VIP 是否当前「可用地」在本机任一网卡上：地址在网卡上，且不处于 DAD 重复 / 无效态。
    /// 重复态的地址内核不收不发（禁用 DAD 失败且仍有主机在应答 VIP 的 ARP 时会出现）——把它算作「已持有」，
    /// 引擎就会报「主节点、VIP 本机持有」而业务不通，回绑自愈也不触发。
    /// </summary>
    public bool IsHeld()
    {
        if (_vipAddress is null) return false;
        try { return _env.Capture().Any(n => HasUsableAddress(n, _vipAddress)); }
        catch { return false; }
    }

    /// <summary>VIP 将要使用的网卡接口名（netsh 用接口 index 更稳，这里用名字，中英文系统均可用）；
    /// 找不到返回 null。只做名称匹配，是否可用由 <see cref="BindAsync"/> 校验。</summary>
    public string? FindAdapterName()
    {
        if (_vipAddress is null) return null;
        var nics = _env.Capture();
        if (!string.IsNullOrWhiteSpace(_adapterHint))
        {
            var hinted = FindNic(nics, _adapterHint);
            if (hinted is not null) return hinted.Name;
        }
        return AutoSelect(nics)?.Name;
    }

    private static NicSnapshot? FindNic(List<NicSnapshot> nics, string hint)
    {
        foreach (var nic in nics)
        {
            // NetworkInterface.Name 就是接口名（"以太网"/"Ethernet"），与 netsh 界面名一致
            if (string.Equals(nic.Name, hint, StringComparison.OrdinalIgnoreCase)) return nic;
            if (!string.IsNullOrEmpty(nic.Description) && nic.Description.Contains(hint, StringComparison.OrdinalIgnoreCase)) return nic;
        }
        return null;
    }

    private static bool HasAddress(NicSnapshot nic, IPAddress ip) =>
        nic.Addresses.Any(a => string.Equals(a.Ip, ip.ToString(), StringComparison.OrdinalIgnoreCase));

    /// <summary>该网卡上的这个 IPv4 地址是否存在且可用：不处于 DAD 重复 / 无效态。Tentative（检测进行中，短暂）与
    /// Deprecated 仍算可用；未采集到状态的快照（空 DadStates）按 Preferred 处理。</summary>
    private static bool HasUsableAddress(NicSnapshot nic, IPAddress ip)
    {
        var text = ip.ToString();
        for (var i = 0; i < nic.Addresses.Count; i++)
        {
            if (!string.Equals(nic.Addresses[i].Ip, text, StringComparison.OrdinalIgnoreCase)) continue;
            var state = i < nic.DadStates.Count ? nic.DadStates[i] : DuplicateAddressDetectionState.Preferred;
            return state != DuplicateAddressDetectionState.Duplicate && state != DuplicateAddressDetectionState.Invalid;
        }
        return false;
    }

    /// <summary>该网卡是否有与 VIP 同网段的 IPv4 地址。前缀 0（0.0.0.0/0）与任何地址都「同网段」，不代表一个可界定的网段，跳过。</summary>
    private static bool HasAddressInSubnet(NicSnapshot nic, IPAddress vip) =>
        nic.Addresses.Any(a => IPAddress.TryParse(a.Ip, out var local) && a.Prefix is >= 1 and <= 32
                                                                         && IPv4Math.SameSubnet(local, vip, a.Prefix));

    /// <summary>自动选卡：Up、非回环/隧道、有同网段 IPv4、静态 IP、VIP 不与网关/网络/广播地址重合；实体网卡排在虚拟适配器之前。</summary>
    private NicSnapshot? AutoSelect(List<NicSnapshot> nics) =>
        nics.Where(n => n.Status == OperationalStatus.Up
                        && n.Type != NetworkInterfaceType.Loopback
                        && n.Type != NetworkInterfaceType.Tunnel
                        && HasAddressInSubnet(n, _vipAddress!)
                        && AdapterProblem(n) is null)
            .OrderBy(n => IsVirtualLike(n) ? 1 : 0)
            .FirstOrDefault();

    /// <summary>自动选卡落空的原因：取第一块「在用且有同网段地址」的网卡的具体不可用原因（DHCP / VIP 与网关或网络、广播地址重合），
    /// 让报错指向真实原因；连这样的网卡都没有才是「找不到同网段的可用网卡」。</summary>
    private string SelectionFailureReason(List<NicSnapshot> nics)
    {
        foreach (var nic in nics)
        {
            if (nic.Status != OperationalStatus.Up
                || nic.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || !HasAddressInSubnet(nic, _vipAddress!)) continue;
            if (AdapterProblem(nic) is { } problem) return problem;
        }
        return "找不到与 VIP 同网段的可用网卡";
    }

    /// <summary>描述里带虚拟适配器特征的网卡（Hyper-V vEthernet、VMware、VPN、WSL 等）：向导把它们一并列出，自动选卡时排后。</summary>
    private static bool IsVirtualLike(NicSnapshot nic) =>
        VirtualAdapterKeywords.Any(k => nic.Description.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>VIP 是否与该网卡自身的网络参数重合（网关 / 所在网段的网络地址或广播地址）。</summary>
    private string? ReservedOnNic(NicSnapshot nic)
    {
        if (_vipAddress is null) return null;
        if (nic.Gateways.Any(g => string.Equals(g, _vip, StringComparison.OrdinalIgnoreCase)))
            return $"虚拟 IP {_vip} 与网卡 {nic.Name} 的网关地址相同——不能作为虚拟 IP";
        foreach (var addr in nic.Addresses)
        {
            if (!IPAddress.TryParse(addr.Ip, out var local) || addr.Prefix is < 1 or > 31) continue;
            if (!IPv4Math.SameSubnet(local, _vipAddress, addr.Prefix)) continue;
            if (_vipAddress.Equals(IPv4Math.NetworkAddress(local, addr.Prefix)))
                return $"虚拟 IP {_vip} 是网卡 {nic.Name} 所在网段（{IPv4Math.NetworkAddress(local, addr.Prefix)}/{addr.Prefix}）的网络地址——不能作为虚拟 IP";
            if (_vipAddress.Equals(IPv4Math.BroadcastAddress(local, addr.Prefix)))
                return $"虚拟 IP {_vip} 是网卡 {nic.Name} 所在网段（{IPv4Math.NetworkAddress(local, addr.Prefix)}/{addr.Prefix}）的广播地址——不能作为虚拟 IP";
        }
        return null;
    }

    /// <summary>网卡不能承载 VIP 的具体原因；null=可用。提示网卡与自动选中的网卡同一口径：Up、同网段、静态 IP、非保留地址。</summary>
    private string? AdapterProblem(NicSnapshot nic)
    {
        if (nic.Status != OperationalStatus.Up)
            return $"网卡 {nic.Name} 未处于连接状态（{nic.Status}）";
        if (!HasAddressInSubnet(nic, _vipAddress!))
            return $"网卡 {nic.Name} 与虚拟 IP {_vip} 不同网段";
        if (nic.IsDhcp)
            return $"网卡 {nic.Name} 使用 DHCP：VIP 网卡必须配置静态 IP（附加地址会顶掉 DHCP 租约）";
        return ReservedOnNic(nic);
    }

    private bool IsProtectedAddress() =>
        _vipAddress is not null
        && _cluster.Self.Concat(_cluster.Peer).Any(a => IPAddress.TryParse((a ?? "").Trim(), out var ip) && ip.Equals(_vipAddress));

    private string ProtectedMessage() =>
        $"虚拟 IP {_vip} 与本机/对端节点自身的地址相同——拒绝操作：节点地址不能同时当虚拟 IP，请在配置中另选一个未被任何节点占用的地址";

    /// <summary>
    /// 该网卡上的 VIP 是不是网卡「自有」地址：DHCP 网卡上的地址、或写在该网卡持久配置里的地址。
    /// HotHA 追加的 VIP 用 store=active，不在持久配置里；查询失败时按「不是自有地址」处理（宁可释放，也不留下双机同答）。
    /// </summary>
    private async Task<bool> IsOwnInterfaceAddressAsync(NicSnapshot nic)
    {
        if (nic.IsDhcp) return true;
        var (exit, output) = await _env.Netsh(VipNetsh.ShowPersistentAddresses(nic.Name));
        return exit == 0 && _vipToken.IsMatch(output ?? "");
    }

    /// <summary>
    /// 把 VIP 绑定到本机网卡（附加地址，不动原有地址/DHCP 状态）。
    /// 绑定前先做地址冲突探测：有任何其它主机应答 VIP 的 ARP 即拒绝（force=true 时只留痕继续）。
    /// 备用网卡兜底：主网卡不可用或绑定失败且配置了 FailoverAdapterName 时，改挂备用网卡。
    /// 返回 null=已持有（本次绑定或此前以附加地址添加）；错误文本=失败原因。
    /// </summary>
    public async Task<string?> BindAsync(bool force = false)
    {
        if (_vipAddress is null) return _vipInvalidReason;
        if (IsProtectedAddress()) return ProtectedMessage();

        var nics = _env.Capture();
        foreach (var holder in nics.Where(n => HasAddress(n, _vipAddress)))
        {
            if (await IsOwnInterfaceAddressAsync(holder))
                return $"虚拟 IP {_vip} 是本机网卡 {holder.Name} 自有的地址（静态配置或 DHCP 分配）——拒绝绑定。"
                       + "请从网卡配置里移除该地址，或另选一个未被占用的虚拟 IP";
        }
        if (nics.Any(n => HasUsableAddress(n, _vipAddress))) return null; // 已作为附加地址持有（含服务重启后的存量）

        // 地址挂在网卡上却不可用（DAD 判为重复 / 无效：内核不收不发）：重复态不会自行恢复，直接 add 也只会报「对象已存在」。
        // 走到这里它只能是 HotHA 以 store=active 追加的地址（网卡自有地址上面已拒绝）——先从持有它的网卡上移除，
        // 再按正常流程绑定：冲突探测判断是否真有别的机器在用这个地址，有就拒绝
        var afterUnusableRemoval = false;
        foreach (var stale in nics.Where(n => HasAddress(n, _vipAddress)))
        {
            var removed = await _env.Netsh(VipNetsh.DeleteAddress(stale.Name, _vip));
            if (removed.Exit != 0)
                return $"VIP {_vip} 在网卡 {stale.Name} 上处于重复地址检测的重复/无效态（不可用），移除失败 (exit={removed.Exit}): {Truncate(removed.Output)}"
                       + "——请在该网卡上手工删除此地址后重试";
            _log($"VIP {_vip} 在网卡 {stale.Name} 上处于 DAD 重复/无效态（内核不收不发），已移除，重新绑定");
            afterUnusableRemoval = true;
        }

        NicSnapshot? primary = null;
        string? failure = null;
        if (!string.IsNullOrWhiteSpace(_adapterHint))
        {
            var hinted = FindNic(nics, _adapterHint);
            if (hinted is null)
            {
                _log($"提示的网卡「{_adapterHint}」未找到，自动选择同网段网卡");
                primary = AutoSelect(nics);
            }
            else if (AdapterProblem(hinted) is { } problem)
            {
                // 点名的网卡不可用：原样报出原因。不悄悄改绑别的网卡——用户点名这块网卡自有其意图
                failure = problem;
                _log($"提示的网卡不可用于 VIP：{problem}");
            }
            else primary = hinted;
        }
        else
        {
            primary = AutoSelect(nics);
            if (primary is null) failure = SelectionFailureReason(nics);
        }

        if (primary is not null)
        {
            failure = await AddAddressAsync(primary, force, afterUnusableRemoval);
            if (failure is null)
            {
                _log($"VIP {_vip} 已绑定到网卡 {primary.Name}（附加地址，skipassource）");
                return null;
            }
        }
        failure ??= "找不到与 VIP 同网段的可用网卡";

        // ---- 备用网卡路径 ----
        if (string.IsNullOrWhiteSpace(_failoverAdapterHint)) return failure;
        _log(primary is not null
            ? $"主网卡 {primary.Name} 绑定失败（{failure}），尝试备用网卡 {_failoverAdapterHint}"
            : $"{failure}，尝试备用网卡 {_failoverAdapterHint}");

        var failoverAdapter = FindNic(nics, _failoverAdapterHint);
        if (failoverAdapter is null)
            return $"主网卡不可用（{failure}），且备用网卡「{_failoverAdapterHint}」未找到";
        var failoverProblem = AdapterProblem(failoverAdapter);
        if (failoverProblem is not null) return $"备用网卡不可用：{failoverProblem}";
        var foErr = await AddAddressAsync(failoverAdapter, force, afterUnusableRemoval);
        if (foErr is not null) return foErr;
        _log($"VIP {_vip} 已绑定到备用网卡 {failoverAdapter.Name}（主网卡故障期间的降级挂载）");
        return null;
    }

    /// <summary>当前持有 VIP 的网卡的故障描述（活动网卡检测）。返回 null=网卡健康或 VIP 不在本机。
    /// Up 之外的状态（Down/NotPresent/LowerLayerDown 等）都算故障——网卡在但链路断同样不可服务。</summary>
    public string? HoldingAdapterError()
    {
        if (_vipAddress is null) return null;
        try
        {
            foreach (var nic in _env.Capture())
            {
                if (!HasAddress(nic, _vipAddress)) continue;
                if (nic.Status != OperationalStatus.Up)
                    return $"网卡 {nic.Name} 状态 {nic.Status}";
                return null;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 绑定前的地址冲突探测（「VIP 已被别的机器占用」的标准防线）。流程：
    /// ① 在目标接口上清掉 VIP 的近邻缓存项并发真实 ARP 请求，最多等 <see cref="ConflictProbeBudgetMs"/>；
    /// ② 预算内无结果 → 按无冲突放行（无人应答），后台任务记录迟到结果；
    /// ③ 有应答：应答 MAC 是本机网卡的 → 放行；否则一律视为占用，返回错误文本（拒绝绑定）。
    /// 不区分应答方是不是对端：计划内切换里旧主先解绑 VIP、新主才绑定，对端仍在应答 VIP 就说明对端还是主节点
    /// （或让出尚未完成），此刻绑定就是双 VIP。
    /// </summary>
    private async Task<string?> ProbeConflictAsync(NicSnapshot nic)
    {
        if (_vipAddress is null || nic.Index < 0) return null;
        var source = FirstIPv4(nic) ?? IPAddress.Any;
        var resolve = Task.Run(() => _env.ResolveNeighbor(_vipAddress, nic.Index, source));
        var finished = await Task.WhenAny(resolve, Task.Delay(_env.ConflictProbeBudgetMsOverride ?? ConflictProbeBudgetMs));
        if (finished != resolve)
        {
            _ = LogLateProbeAsync(resolve, source); // 预算内无应答：对端多半已死，不能让倒换等满系统的 3~4 秒
            return null;
        }

        ArpReply reply;
        try { reply = await resolve; }
        catch (Exception ex)
        {
            _log($"提示：VIP {_vip} 的冲突探测不可用（{ex.GetType().Name}: {ex.Message}）——按无冲突继续绑定");
            return null;
        }
        // 先经分类器判定，再取 MAC：rc=0 却没有可用 MAC（地址长度为 0 或越界）时也是「未得到结果」，对它取 MAC 会空引用
        var outcome = ArpClassifier.Classify(reply.Rc, reply.Mac, _env.Capture().Select(n => n.Mac).ToList());
        switch (outcome)
        {
            case ArpOutcome.NoReply:
            case ArpOutcome.SelfAnswered:
                return null; // 无人应答：地址空闲；本机协议栈自答：正常
            case ArpOutcome.NotSent:
            case ArpOutcome.SourceNotLocal:
                if (reply.Rc == ArpClassifier.NoError)
                    _log($"提示：VIP {_vip} 的冲突探测返回成功却没有应答方 MAC——按无冲突继续绑定");
                else if (reply.Rc is not (ArpClassifier.ErrorBadNetName or ArpClassifier.ErrorGenFailure))
                    _log($"提示：VIP {_vip} 的冲突探测未得到结果（Win32 错误 {reply.Rc}）——按无冲突继续绑定");
                return null;
        }

        var mac = ArpClassifier.MacHex(reply.Mac!);
        if (_env.Capture().Any(n => string.Equals(n.Mac, mac, StringComparison.OrdinalIgnoreCase))) return null;
        return $"VIP {_vip} 已被其它主机占用（ARP 应答 MAC {mac}）——拒绝绑定。"
               + "计划内切换中对端须先解绑 VIP：对端仍在应答说明它还是主节点（或让出未完成）；"
               + "若应答方不是对端，则是集群外主机占用该地址，请排除后重试";
    }

    private IPAddress? FirstIPv4(NicSnapshot nic)
    {
        foreach (var addr in nic.Addresses)
        {
            if (IPAddress.TryParse(addr.Ip, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork) return ip;
        }
        return null;
    }

    /// <summary>迟到应答留痕：绑定之后才收到的非本机 MAC 应答——疑似地址冲突。</summary>
    private async Task LogLateProbeAsync(Task<ArpReply> resolve, IPAddress source)
    {
        try
        {
            var reply = await resolve;
            if (reply.Rc != 0 || reply.Mac is null || reply.Mac.Length < 6) return;
            var mac = ArpClassifier.MacHex(reply.Mac);
            if (_env.Capture().Any(n => string.Equals(n.Mac, mac, StringComparison.OrdinalIgnoreCase))) return;
            _log($"警告：绑定后才收到 VIP {_vip} 的 ARP 应答（MAC {mac}，疑似地址冲突）——请检查是否有其它主机占用该地址");
        }
        catch { /* 探测通道异常在主路径已留痕 */ }
    }

    /// <summary>禁用网卡的重复地址检测。返回 dadtransmits=0 是否已生效——没生效时 VIP 仍可能被 DAD 判为重复地址而不可用。</summary>
    private async Task<bool> DisableDadAsync(NicSnapshot nic)
    {
        var hint = $"提示：网卡 {nic.Name} 禁用重复地址检测失败——优雅倒换时 VIP 可能被 DAD 判为重复地址而不可达";
        if (_dadStoreMode != DadStorePersistentOnly)
        {
            var active = await _env.Netsh(VipNetsh.SetDadTransmits(nic.Name, 0, persistent: false));
            if (active.Exit == 0)
            {
                _dadStoreMode = DadStoreActive;
                return true;
            }
            if (_dadStoreMode == DadStoreActive)
            {
                _log($"{hint} (exit={active.Exit}): {active.Output}");
                return false;
            }
            _dadStoreMode = DadStorePersistentOnly;
            _log("netsh 不接受 store=active 形态：禁用重复地址检测将写入网卡的持久配置，解绑时恢复默认值");
        }
        var persistent = await _env.Netsh(VipNetsh.SetDadTransmits(nic.Name, 0, persistent: true));
        if (persistent.Exit != 0)
        {
            _log($"{hint} (exit={persistent.Exit}): {persistent.Output}");
            return false;
        }
        return true;
    }

    private async Task RestoreDadAsync(NicSnapshot nic)
    {
        var persistent = _dadStoreMode == DadStorePersistentOnly;
        var result = await _env.Netsh(VipNetsh.SetDadTransmits(nic.Name, DefaultDadTransmits, persistent));
        if (result.Exit != 0 && !persistent)
            result = await _env.Netsh(VipNetsh.SetDadTransmits(nic.Name, DefaultDadTransmits, persistent: true));
        if (result.Exit != 0)
            _log($"提示：网卡 {nic.Name} 恢复重复地址检测失败 (exit={result.Exit}): {result.Output}");
    }

    /// <summary>
    /// 追加地址。顺序：与冲突探测并行动作 DAD 禁用 → 冲突结论 → netsh add。
    /// 2026-10-24 VMware 双机实测（P5 优雅倒换竞态）：新主节点绑定 VIP 时对端尚未完成解绑/ARP
    /// 收敛，Windows DAD（重复地址检测）探测到应答即把 VIP 置为 Duplicate 态——地址挂在网卡上
    /// 但内核拒收一切流量，而引擎自认倒换成功。行业做法（WSFC 集群网卡同款）：绑 VIP 的网卡禁用 DAD
    /// ——VIP 唯一性由集群仲裁与免费 ARP 宣告保证，不依赖单播 DAD。该设置只作用于运行中的协议栈
    /// （store=active），解绑时恢复系统默认值。
    /// afterUnusableRemoval：这次绑定之前刚因 DAD 重复态移除过同一个地址。此时若禁用 DAD 没有生效，就不再加回去：
    /// 刚被 DAD 判过重复的地址加回去多半再判重复，引擎会每隔一两秒看到「持有→不持有→移除重绑」来回抖；
    /// 返回错误让引擎按既有节奏（30 秒）重试，期间若占用方消失，下一次按正常路径绑定即可成功。
    /// </summary>
    private async Task<string?> AddAddressAsync(NicSnapshot nic, bool force, bool afterUnusableRemoval = false)
    {
        var probe = ProbeConflictAsync(nic);
        var dadDisabled = await DisableDadAsync(nic);
        var conflict = await probe;
        if (conflict is not null)
        {
            if (!force)
            {
                // 拒绝绑定时恢复网卡默认的重复地址检测（R3N-08）：dadtransmits=0 留在协议栈上（store=active，
                // 重启才还原）的话，冲突期间该网卡上新增的任何地址都不做重复地址检测——真正的地址冲突会被静默接入
                if (dadDisabled) await RestoreDadAsync(nic);
                return conflict;
            }
            _log($"警告：强制绑定——{conflict}");
        }
        if (afterUnusableRemoval && !dadDisabled)
            return $"VIP {_vip} 刚因重复地址检测判为重复地址而移除，且无法禁用网卡 {nic.Name} 的重复地址检测——"
                   + "加回去仍会被判为重复地址而不可用；30 秒后重试，若仍失败请检查网段上是否有其它主机占用该地址";

        // 现代 netsh 形态：address=IP/前缀 是追加语义；skipassource=true 防止 VIP 抢占默认出网源地址。
        var out1 = await _env.Netsh(VipNetsh.AddAddress(nic.Name, _vip, _prefix, skipAsSource: true));
        if (out1.Exit != 0)
        {
            // 极老系统不认 skipassource 参数：去掉它用纯现代形态重试（仅损失源地址保护，不损追加语义）
            await Task.Delay(300);
            _log($"带 skipassource 的绑定形态未成功 (exit={out1.Exit}): {Truncate(out1.Output)}，改用无该参数形态重试（VIP 可能参与源地址选择）");
            var out2 = await _env.Netsh(VipNetsh.AddAddress(nic.Name, _vip, _prefix, skipAsSource: false));
            if (out2.Exit != 0)
            {
                // 幂等兜底（2026-10-24 D-5，VMware 双机实测）：并发重绑竞态（IsHeld 预检早于另一路 add
                // 落地）或残留配置时，netsh 报「对象已存在」(exit=1) 但地址实际已在网卡上（AddressState=Preferred）
                // ——目标已达成，按成功处理，别把健康节点误报 Degraded。
                if (IsHeld())
                {
                    _log($"netsh 报 VIP {_vip} 已存在，实测地址在网卡上——按重绑成功处理（幂等）");
                    return null;
                }
                return $"netsh 绑定 VIP 失败 (网卡 {nic.Name}，exit={out2.Exit}): {out2.Output}";
            }
        }
        return null;
    }

    private static string Truncate(string s) =>
        string.IsNullOrEmpty(s) || s.Length <= 200 ? s ?? "" : s.Substring(0, 200);

    /// <summary>
    /// 从本机全部持有 VIP 的网卡移除 VIP（多网卡同持时逐个删），结束后复核；成功释放的网卡恢复重复地址检测。
    /// VIP 是网卡自有地址（DHCP / 持久配置）时拒绝解绑——否则会把节点自己的主 IP 从网卡上删掉。
    /// 返回 null=已全部移除；错误文本带网卡名、退出码与 netsh 输出。
    /// </summary>
    public async Task<string?> UnbindAsync()
    {
        if (_vipAddress is null) return _vipInvalidReason;
        var holders = _env.Capture().Where(n => HasAddress(n, _vipAddress)).ToList();
        if (holders.Count == 0) return null;

        var errors = new List<string>();
        var released = new List<NicSnapshot>();
        foreach (var nic in holders)
        {
            if (IsProtectedAddress())
            {
                errors.Add(ProtectedMessage() + $"（网卡 {nic.Name}）");
                continue;
            }
            if (await IsOwnInterfaceAddressAsync(nic))
            {
                errors.Add($"虚拟 IP {_vip} 是本机网卡 {nic.Name} 自有的地址（静态配置或 DHCP 分配），未解绑");
                continue;
            }
            var result = await _env.Netsh(VipNetsh.DeleteAddress(nic.Name, _vip));
            if (result.Exit == 0)
            {
                _log($"VIP {_vip} 已从网卡 {nic.Name} 解绑");
                released.Add(nic);
            }
            else errors.Add($"网卡 {nic.Name} 解绑失败 (exit={result.Exit}): {Truncate(result.Output)}");
        }

        var stillHeld = _env.Capture().Where(n => HasAddress(n, _vipAddress)).Select(n => n.Name).ToList();
        if (stillHeld.Count > 0)
            return $"VIP {_vip} 解绑后仍在网卡 {string.Join("、", stillHeld)} 上" + (errors.Count > 0 ? "：" + string.Join("；", errors) : "");
        foreach (var nic in released) await RestoreDadAsync(nic);
        return null;
    }

    /// <summary>活动网卡故障期间把 VIP 迁到备用网卡（运行期版——BindAsync 的兜底只在
    /// 绑定时刻生效，绑定后主网卡 down 无人处理）。从全部现持有网卡解绑 → 备用网卡绑定。
    /// 现持有网卡仍在连接状态却解不掉时中止迁移：两块在用网卡同持 VIP 会让客户端在两个 MAC 间来回跳。
    /// 返回 null=迁移成功（服务不中断，不触发切换）；错误文本=失败原因（调用方决定让位切换）。</summary>
    public async Task<string?> MigrateToFailoverAdapterAsync()
    {
        if (_vipAddress is null) return _vipInvalidReason;
        if (string.IsNullOrWhiteSpace(_failoverAdapterHint)) return "未配置备用网卡";
        if (IsProtectedAddress()) return ProtectedMessage();
        var nics = _env.Capture();
        var failures = new List<string>();
        var staleOperational = new List<string>();
        // 含 Down 状态的网卡——netsh 配置仍在，须显式清掉
        foreach (var nic in nics.Where(n => HasAddress(n, _vipAddress)))
        {
            if (await IsOwnInterfaceAddressAsync(nic))
                return $"虚拟 IP {_vip} 是本机网卡 {nic.Name} 自有的地址（静态配置或 DHCP 分配），拒绝迁移解绑";
            var (delExit, delOut) = await _env.Netsh(VipNetsh.DeleteAddress(nic.Name, _vip));
            if (delExit == 0) _log($"网卡故障迁移：VIP {_vip} 已从 {nic.Name} 解绑");
            else
            {
                failures.Add($"从 {nic.Name} 解绑失败 (exit={delExit}): {Truncate(delOut)}");
                if (nic.Status == OperationalStatus.Up) staleOperational.Add(nic.Name);
            }
        }
        if (staleOperational.Count > 0)
            return $"VIP {_vip} 无法从仍在连接状态的网卡 {string.Join("、", staleOperational)} 解绑，中止迁移（{string.Join("；", failures)}）";
        if (failures.Count > 0)
            _log($"网卡故障迁移：已停用的网卡上仍有 VIP 残留（{string.Join("；", failures)}），下次解绑时清理");

        var failoverAdapter = FindNic(nics, _failoverAdapterHint);
        if (failoverAdapter is null) return $"备用网卡「{_failoverAdapterHint}」未找到";
        var problem = AdapterProblem(failoverAdapter);
        if (problem is not null) return $"备用网卡不可用：{problem}";
        var err = await AddAddressAsync(failoverAdapter, force: false);
        if (err is not null) return err;
        _log($"VIP {_vip} 已迁移到备用网卡 {failoverAdapter.Name}（主网卡故障期间的降级挂载）");
        BroadcastGratuitousArp(3);
        return null;
    }

    /// <summary>免费 ARP 通告，让交换机/邻居立刻把 VIP 的 MAC 指向本机。切换秒级生效的关键。
    /// 返回码语义（网络字节序入参下实测）：0 + 本机网卡 MAC = 协议栈对本机地址自答，正常；
    /// 0 + 其它 MAC = 有主机应答，疑似地址冲突；67（2003 及更早为 31）= 已发出无应答；
    /// 1168 = 源地址不是本机接口地址（尚未绑定）；其余 = 未发出。
    /// 另以 VIP 为源向网关发正常 ARP 请求（请求帧必上线路，邻居据发送方字段刷新 VIP 的缓存）。</summary>
    public void BroadcastGratuitousArp(int count = 5)
    {
        if (_vipAddress is null || count <= 0) return;
        var nics = _env.Capture();
        var localMacs = nics.Where(n => n.Mac.Length > 0).Select(n => n.Mac).ToList();
        var self = 0; var foreign = 0; var noReply = 0; var notSent = 0; var lastRc = 0; string? foreignMac = null;
        for (var i = 0; i < count; i++)
        {
            ArpReply reply;
            try { reply = _env.SendArp(_vipAddress, _vipAddress); } // sender=target=VIP 的经典免费 ARP 形态；显式源地址同时承担接口选择
            catch (Exception ex) { reply = new ArpReply(-1, null); _log($"警告：免费 ARP 调用异常：{ex.Message}"); }
            switch (ArpClassifier.Classify(reply.Rc, reply.Mac, localMacs))
            {
                case ArpOutcome.SelfAnswered: self++; break;
                case ArpOutcome.ForeignAnswered: foreign++; foreignMac = ArpClassifier.MacHex(reply.Mac!); break;
                case ArpOutcome.NoReply: noReply++; break;
                default: notSent++; lastRc = reply.Rc; break;
            }
        }

        if (notSent == count)
            _log($"警告：免费 ARP {count} 次均未发出（VIP={_vip}，Win32 返回码 {lastRc}；1168=VIP 尚未绑定到本机）——VIP 生效要等邻居 ARP 表老化");
        else if (notSent > 0)
            _log($"警告：免费 ARP 广播 {count} 次中 {notSent} 次未发出（Win32 返回码 {lastRc}）——VIP 生效可能要等邻居 ARP 表老化");
        if (foreign > 0)
            _log($"警告：有主机（MAC {foreignMac}）应答了 VIP={_vip} 的 ARP 请求，疑似地址冲突（请检查是否有其他机器占用该 IP）");
        if (notSent < count)
            _log($"已广播 {count - notSent} 次免费 ARP（VIP={_vip}；本机协议栈应答 {self} 次，无应答 {noReply} 次）");

        var holder = nics.FirstOrDefault(n => HasAddress(n, _vipAddress));
        if (holder is not null) _pendingAnnouncements = Task.Run(() => AnnounceViaGatewayAsync(holder, Math.Min(count, WireAnnounceMaxCount)));
    }

    /// <summary>等待后台的线路级通告结束（测试同步用）。</summary>
    internal Task PendingAnnouncements => _pendingAnnouncements;

    /// <summary>
    /// 线路级通告：向网卡网关发「源地址=VIP」的 ARP 请求。SendARP 对本机地址可能被协议栈短路、不上线路，
    /// 这里目标不是本机地址，请求帧必然出线；收到请求的邻居按发送方字段刷新已有的 VIP→MAC 缓存。
    /// 网关不应答也无妨（请求已广播），但 SendARP 要等 3~4 秒才返回，所以放后台执行。
    /// 网卡没有网关（单网段直连的双机）时改向对端节点地址发——对端正是最需要刷新 VIP→MAC 缓存的邻居；
    /// 对端地址也没有时留痕，不静默返回。
    /// </summary>
    private async Task AnnounceViaGatewayAsync(NicSnapshot nic, int count)
    {
        try
        {
            IPAddress? target;
            string targetDesc;
            var gatewayText = nic.Gateways.FirstOrDefault();
            if (IPAddress.TryParse(gatewayText, out var gateway) && gateway.AddressFamily == AddressFamily.InterNetwork)
            {
                target = gateway;
                targetDesc = $"网关 {gateway}";
            }
            else
            {
                target = _cluster.Peer
                    .Select(raw => IPAddress.TryParse((raw ?? "").Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null)
                    .FirstOrDefault(ip => ip is not null);
                if (target is null)
                {
                    _log($"提示：网卡 {nic.Name} 没有配置网关，也未提供对端地址——线路级 ARP 通告跳过，VIP 生效要等邻居 ARP 表老化");
                    return;
                }
                targetDesc = $"对端节点 {target}（网卡 {nic.Name} 没有配置网关）";
            }

            var sent = 0; var lastRc = 0;
            for (var i = 0; i < count; i++)
            {
                ArpReply reply;
                try { reply = _env.SendArp(target, _vipAddress!); }
                catch (Exception ex) { _log($"警告：线路级 ARP 通告异常：{ex.Message}"); return; }
                if (reply.Rc == 0 || reply.Rc == ArpClassifier.ErrorBadNetName) sent++; // 无应答也说明请求已发出
                else lastRc = reply.Rc;
            }
            if (sent > 0) _log($"已向{targetDesc} 发出 {sent}/{count} 次线路级 ARP 通告（源地址=VIP {_vip}）");
            else _log($"警告：线路级 ARP 通告 {count} 次均未发出（Win32 返回码 {lastRc}）");
        }
        catch (Exception ex)
        {
            _log($"警告：线路级 ARP 通告失败：{ex.Message}");
        }
    }

    public void Dispose() { }
}
