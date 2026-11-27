using System.IO;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Gui.Services;

// 配置向导的服务层之一：环境检查（规格 1/2 §4.1 ②）。探测全部可注入（测试与截图工具不碰本机网络、
// WMI、netsh、服务控制管理器），默认实现是真实探测；管道调用一律经 IControlService。

/// <summary>一次 ping 的结果：是否可达与往返时延。</summary>
public readonly record struct PingOutcome(bool Reachable, long RoundtripMs);

/// <summary>Windows 时间服务的状态（环境检查「系统时间」项的依据）。</summary>
public enum TimeSyncState { Running, Stopped, Disabled, Unknown }

/// <summary>
/// 已连接网卡上的一个 IPv4 地址：心跳地址下拉、虚拟 IP 绑定网卡下拉的候选项。
/// </summary>
public sealed record WizardNic(string Adapter, string Ip, int Prefix, long SpeedBps, string? Gateway, bool Virtual)
{
    /// <summary>下拉项文字：「192.168.1.204/24 · 以太网」。</summary>
    public string ItemText => Ip + "/" + Prefix + " · " + Adapter;

    /// <summary>链路速率文字；读不到时为空串。</summary>
    public string SpeedText => WizardNics.SpeedText(SpeedBps);

    /// <summary>网卡状态行：「已连接 · 1 Gbps」；读不到速率时只有「已连接」。</summary>
    public string StatusText => SpeedText.Length == 0 ? "已连接" : "已连接 · " + SpeedText;
}

/// <summary>从系统接口采到的一块网卡的原始事实（过滤与排序之前）；测试里直接构造。</summary>
public sealed record RawNic(string Name, string Description, bool Up, IReadOnlyList<(string Ip, int Prefix)> Addresses,
    string? Gateway, long SpeedBps);

/// <summary>已连接网卡的清单采集：有线在前、虚拟网卡在后。</summary>
public static class WizardNics
{
    /// <summary>
    /// 采集全部已连接网卡上的 IPv4 地址。已断开的网卡不列：向导的默认值曾落在没插网线的网卡上，
    /// 一路「下一步」会把心跳配到错误的网卡（UX-14）。枚举失败时返回空清单，由页面提示无法自动检测。
    /// </summary>
    public static IReadOnlyList<WizardNic> Capture()
    {
        var raw = new List<RawNic>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var props = nic.GetIPProperties();
                    var addresses = props.UnicastAddresses
                        .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        .Select(a => (a.Address.ToString(), a.PrefixLength))
                        .ToList();
                    var gateway = props.GatewayAddresses
                        .Select(g => g.Address?.ToString())
                        .FirstOrDefault(g => !string.IsNullOrEmpty(g) && g!.IndexOf('.') > 0);
                    long speed;
                    try { speed = nic.Speed; } catch { speed = -1; }
                    raw.Add(new RawNic(nic.Name, nic.Description, nic.OperationalStatus == OperationalStatus.Up, addresses, gateway, speed));
                }
                catch { /* 这块网卡的属性读不了：跳过 */ }
            }
        }
        catch { /* 网卡枚举失败：返回空清单 */ }
        return Select(raw);
    }

    /// <summary>
    /// 过滤与排序（纯函数）：只留已连接网卡上的 IPv4 地址（APIPA 自动私有地址不展示），
    /// 有线在前、虚拟网卡在后；同组内保持传入顺序。
    /// </summary>
    public static IReadOnlyList<WizardNic> Select(IEnumerable<RawNic> nics)
    {
        var list = new List<WizardNic>();
        foreach (var nic in nics)
        {
            if (!nic.Up) continue;
            if (nic.Name.StartsWith("Loopback", StringComparison.OrdinalIgnoreCase)) continue;
            var virtualNic = NicCache.IsVirtual(nic.Name) || NicCache.IsVirtual(nic.Description);
            foreach (var (ip, prefix) in nic.Addresses)
            {
                if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                list.Add(new WizardNic(nic.Name, ip, prefix, nic.SpeedBps, nic.Gateway, virtualNic));
            }
        }
        // OrderBy 是稳定排序：同组内保持传入顺序
        return list.OrderBy(n => n.Virtual ? 1 : 0).ToList();
    }

    /// <summary>链路速率的人读文字（Gbps / Mbps / Kbps）；未知或非法值返回空串。</summary>
    public static string SpeedText(long bps)
    {
        if (bps <= 0) return "";
        if (bps >= 1_000_000_000) return (bps / 1_000_000_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " Gbps";
        if (bps >= 1_000_000) return (bps / 1_000_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " Mbps";
        return (bps / 1_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " Kbps";
    }
}

/// <summary>
/// 向导用到的本机探测。默认实现做真实探测（阻塞几十毫秒到几秒，只能在后台线程调用）；
/// 测试与截图工具替换成固定结果，不触碰宿主机的 WMI、netsh、服务控制管理器与网络。
/// </summary>
public sealed class WizardProbes
{
    public Func<IReadOnlyList<WizardNic>> CaptureNics { get; set; } = WizardNics.Capture;

    /// <summary>本机全部 IPv4 地址（含已断开的网卡）：虚拟 IP 不得与其中任何一个相同（GUI-06）。</summary>
    public Func<IReadOnlyCollection<string>> LocalAddresses { get; set; } =
        () => NetProbe.EnumIps().Select(e => e.Ip).ToList();

    /// <summary>ping 一次：参数是地址与超时毫秒。</summary>
    public Func<string, int, PingOutcome> Ping { get; set; } = (ip, timeoutMs) => RealPing(ip, timeoutMs);

    public Func<bool> IsAdmin { get; set; } = NetProbe.IsAdmin;
    public Func<Version> OsVersion { get; set; } = OsCompat.GetRealVersion;
    public Func<bool> Is64Bit { get; set; } = () => Environment.Is64BitOperatingSystem;
    public Func<double> TotalMemoryGb { get; set; } = NetProbe.TotalMemoryGb;
    public Func<double?> SystemDriveFreeGb { get; set; } = RealSystemDriveFreeGb;
    public Func<string> FrameworkVersion { get; set; } = RealFrameworkVersion;
    public Func<TimeSyncState> TimeSync { get; set; } = RealTimeSync;

    /// <summary>能找到客户端工具的数据库（「MySQL」/「PostgreSQL」）。</summary>
    public Func<IReadOnlyList<string>> DbClientTools { get; set; } = RealDbClientTools;

    /// <summary>HotHA 的防火墙放行规则是否已存在；null = 查不出来。</summary>
    public Func<bool?> FirewallRulesPresent { get; set; } = RealFirewallRulesPresent;

    /// <summary>服务连不上时的本机端口自查：参数是心跳端口与传输端口。</summary>
    public Func<int, int, IReadOnlyList<PortProbeRow>> LocalPortProbe { get; set; } = (heartbeat, transfer) =>
        NetProbe.LocalPortProbe(heartbeat, transfer)
            .Select(r => new PortProbeRow(r.Proto, int.TryParse(r.Port, out var p) ? p : 0, r.Status == "free", r.Owner, false))
            .ToList();

    /// <summary>
    /// 不碰宿主机的固定探测结果（测试与截图工具用）：网卡清单仍由调用方另行指定。
    /// </summary>
    public static WizardProbes Detached() => new()
    {
        Ping = (_, _) => new PingOutcome(false, 0),
        IsAdmin = () => true,
        OsVersion = () => new Version(10, 0, 26100),
        Is64Bit = () => true,
        TotalMemoryGb = () => 31.9,
        SystemDriveFreeGb = () => 118.4,
        FrameworkVersion = () => RealFrameworkVersion(),
        TimeSync = () => TimeSyncState.Running,
        DbClientTools = () => new List<string> { "MySQL" },
        FirewallRulesPresent = () => true,
        LocalPortProbe = (heartbeat, transfer) => new List<PortProbeRow>
        {
            new("UDP", heartbeat, true, "", false), new("TCP", transfer, true, "", false),
        },
    };

    public static PingOutcome RealPing(string ip, int timeoutMs)
    {
        try
        {
            using var p = new Ping();
            var r = p.Send(ip, timeoutMs);
            return new PingOutcome(r.Status == IPStatus.Success, r.RoundtripTime);
        }
        catch { return new PingOutcome(false, 0); }
    }

    private static double? RealSystemDriveFreeGb()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrEmpty(root)) return null;
            return new DriveInfo(root).TotalFreeSpace / 1024.0 / 1024 / 1024;
        }
        catch { return null; }
    }

    /// <summary>运行时版本的人读文字，例如「.NET Framework 4.8」「.NET 10.0」。</summary>
    public static string RealFrameworkVersion()
    {
#if NET462
        // RuntimeInformation 是 .NET Framework 4.7.1 才有的类型：这条轨道只能跑在 4.6.2 及以上，如实写明
        return ".NET Framework 4.6.2 或更高版本";
#else
        var text = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        // 文字形态「.NET Framework 4.8.9256.0」「.NET 10.0.0」：名称之后只留前两段版本号
        var match = Regex.Match(text, @"^(.*?\s)(\d+\.\d+)");
        return match.Success ? match.Groups[1].Value + match.Groups[2].Value : text;
#endif
    }

    private static TimeSyncState RealTimeSync()
    {
        try
        {
            using var sc = new ServiceController("W32Time");
            var status = sc.Status;
            if (status == ServiceControllerStatus.Running) return TimeSyncState.Running;
            return sc.StartType == ServiceStartMode.Disabled ? TimeSyncState.Disabled : TimeSyncState.Stopped;
        }
        catch { return TimeSyncState.Unknown; }
    }

    /// <summary>
    /// 找得到客户端工具的数据库。MySQL 的任务运行时按 PATH 查找 mysqldump；PostgreSQL 按 PATH 与
    /// Program Files\PostgreSQL\*\bin 查找——这里的判据与两边一致，只判断「找得到 / 找不到」。
    /// </summary>
    private static IReadOnlyList<string> RealDbClientTools()
    {
        var found = new List<string>();
        try
        {
            if (OnPath("mysqldump.exe")) found.Add("MySQL");
            var pg = OnPath("pg_dump.exe");
            if (!pg)
            {
                foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    var baseDir = Path.Combine(root, "PostgreSQL");
                    if (!Directory.Exists(baseDir)) continue;
                    pg = Directory.GetDirectories(baseDir).Any(dir => File.Exists(Path.Combine(dir, "bin", "pg_dump.exe")));
                    if (pg) break;
                }
            }
            if (pg) found.Add("PostgreSQL");
        }
        catch { /* 目录不可读：按没找到处理 */ }
        return found;
    }

    private static bool OnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(Path.PathSeparator)
            .Where(dir => dir.Length > 0)
            .Any(dir => File.Exists(Path.Combine(dir.Trim('"'), fileName)));
    }

    /// <summary>只读查询 HotHA 的入站放行规则是否存在（netsh show rule，任何权限可查）。</summary>
    private static bool? RealFirewallRulesPresent()
    {
        try
        {
            return FirewallHelper.RuleExists(FirewallHelper.RuleHeartbeat)
                && FirewallHelper.RuleExists(FirewallHelper.RuleTransfer);
        }
        catch { return null; }
    }
}

/// <summary>环境检查单项的结果分级：通过 / 警告（不阻断）/ 阻断。</summary>
public enum PreflightLevel { Pass, Warn, Block }

/// <summary>环境检查的一项：检查项名称、分级与「说明与处理办法」。</summary>
public sealed record PreflightItem(string Name, PreflightLevel Level, string Detail)
{
    public string LevelText => Level switch
    {
        PreflightLevel.Pass => "通过",
        PreflightLevel.Warn => "警告",
        _ => "阻断",
    };

    /// <summary>阻断项：不解决就不能进入下一步。</summary>
    public bool IsBlocker => Level == PreflightLevel.Block;
}

/// <summary>环境检查的输入：要检查的端口取自现有配置（没有配置时用默认端口）。</summary>
public sealed record PreflightContext(ClusterConfig? Existing, string? PreferredLocalIp, string? PeerAddress)
{
    public int HeartbeatPort => Existing?.Heartbeat.Port ?? 5390;
    public int TransferPort => Existing?.TransferPort ?? 5391;
}

/// <summary>环境检查（规格 1/2 §4.1 ②，13 项；填了对端地址时追加「与对端的连通性」）。</summary>
public static class WizardPreflight
{
    /// <summary>前 13 项的固定名称；两个端口项的名称带实际端口号。</summary>
    private static readonly string[] BaseNames =
    {
        "管理员权限", "操作系统", "处理器", "物理内存", "磁盘可用空间", ".NET Framework",
        "HotHA 后台服务", "防火墙", "数据库客户端工具", "默认网关连通", "系统时间",
    };

    public const string PeerItemName = "与对端的连通性";

    /// <summary>全部检查项的名称（即界面上的行顺序）。</summary>
    public static IReadOnlyList<string> ItemNames(PreflightContext ctx) => ItemNameList(ctx);

    private static List<string> ItemNameList(PreflightContext ctx)
    {
        var names = new List<string>();
        // 与 BaseNames 的顺序不同：端口两项紧跟在「HotHA 后台服务」之后
        for (var i = 0; i < BaseNames.Length; i++)
        {
            names.Add(BaseNames[i]);
            if (BaseNames[i] == "HotHA 后台服务")
            {
                names.Add(HeartbeatName(ctx.HeartbeatPort));
                names.Add(TransferName(ctx.TransferPort));
            }
        }
        if (!string.IsNullOrEmpty(ctx.PeerAddress)) names.Add(PeerItemName);
        return names;
    }

    public static string HeartbeatName(int port) => "心跳端口 UDP " + port;
    public static string TransferName(int port) => "传输端口 TCP " + port;

    /// <summary>
    /// 逐项检查。每完成一项就调用 onItem（下标对应 <see cref="ItemNames"/>，完成顺序不固定），
    /// 界面据此刷新「正在检查 n/13」。全部探测都在线程池上跑，调用方在界面线程上 await。
    /// </summary>
    public static async Task RunAsync(IControlService service, WizardProbes probes, PreflightContext ctx,
        Action<int, PreflightItem> onItem, CancellationToken ct)
    {
        var names = ItemNameList(ctx);
        int Index(string name) => names.IndexOf(name);

        // 服务状态先探一次：后面的端口检查走服务还是本机自查，都取决于它
        var status = await service.GetStatusAsync(ct);
        var serviceUp = status.Ok;
        onItem(Index("HotHA 后台服务"), ServiceItem(status));

        var pending = new List<(int Index, Task<PreflightItem> Task)>();
        void Start(string name, Func<PreflightItem> probe) =>
            pending.Add((Index(name), Task.Run(() => Safe(name, probe), ct)));

        Start("管理员权限", () => probes.IsAdmin()
            ? new PreflightItem("管理员权限", PreflightLevel.Pass, "以管理员身份运行")
            : new PreflightItem("管理员权限", PreflightLevel.Block, "HotHA 需要管理员权限才能管理虚拟 IP 和后台服务。请关闭后右键 HotHA 控制台，选择\"以管理员身份运行\"。"));
        Start("操作系统", () =>
        {
            var v = probes.OsVersion();
            return v >= OsCompat.MinimumSupported
                ? new PreflightItem("操作系统", PreflightLevel.Pass, $"Windows {v.Major}.{v.Minor}（内部版本 {v.Build}）")
                : new PreflightItem("操作系统", PreflightLevel.Block, $"当前系统版本 {v} 不受支持，最低要求 Windows Server 2008 R2 SP1。");
        });
        Start("处理器", () => probes.Is64Bit()
            ? new PreflightItem("处理器", PreflightLevel.Pass, "64 位操作系统")
            : new PreflightItem("处理器", PreflightLevel.Block, "需要 64 位操作系统。"));
        Start("物理内存", () =>
        {
            var gb = probes.TotalMemoryGb();
            if (gb < 0) return new PreflightItem("物理内存", PreflightLevel.Warn, "读不到物理内存大小。");
            return gb >= 4
                ? new PreflightItem("物理内存", PreflightLevel.Pass, gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB")
                : new PreflightItem("物理内存", PreflightLevel.Warn, gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB。内存偏小，建议 4 GB 以上。");
        });
        Start("磁盘可用空间", () =>
        {
            var free = probes.SystemDriveFreeGb();
            if (free is null) return new PreflightItem("磁盘可用空间", PreflightLevel.Warn, "读不到系统盘的剩余空间。");
            var text = free.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
            return free.Value >= 10
                ? new PreflightItem("磁盘可用空间", PreflightLevel.Pass, "系统盘剩余 " + text)
                : new PreflightItem("磁盘可用空间", PreflightLevel.Warn, "系统盘剩余 " + text + "，不足 10 GB，同步缓存可能写满。");
        });
        Start(".NET Framework", () => new PreflightItem(".NET Framework", PreflightLevel.Pass, probes.FrameworkVersion()));
        Start("防火墙", () => probes.FirewallRulesPresent() switch
        {
            true => new PreflightItem("防火墙", PreflightLevel.Pass, "已放行 HotHA 的端口"),
            false => new PreflightItem("防火墙", PreflightLevel.Warn, "还没有放行 HotHA 的端口，集群引擎首次启动时会自动放行。"),
            null => new PreflightItem("防火墙", PreflightLevel.Warn, "还不能确认防火墙是否放行；集群引擎首次启动时会自动放行。"),
        });
        Start("数据库客户端工具", () => DbToolsItem(probes.DbClientTools()));
        Start("系统时间", () => probes.TimeSync() switch
        {
            TimeSyncState.Running => new PreflightItem("系统时间", PreflightLevel.Pass, "Windows 时间服务正在运行"),
            TimeSyncState.Disabled => new PreflightItem("系统时间", PreflightLevel.Warn, "这台机器禁用了时间同步；两台服务器请用同一个时间源。"),
            TimeSyncState.Stopped => new PreflightItem("系统时间", PreflightLevel.Warn, "Windows 时间服务没有运行；两台服务器请用同一个时间源。"),
            _ => new PreflightItem("系统时间", PreflightLevel.Warn, "还不能确认时间同步的设置；两台服务器请用同一个时间源。"),
        });
        Start("默认网关连通", () => GatewayItem(probes, ctx.PreferredLocalIp));

        pending.Add((Index(HeartbeatName(ctx.HeartbeatPort)), PortItemAsync(true, service, probes, serviceUp, ctx)));
        pending.Add((Index(TransferName(ctx.TransferPort)), PortItemAsync(false, service, probes, serviceUp, ctx)));
        if (!string.IsNullOrEmpty(ctx.PeerAddress))
            pending.Add((Index(PeerItemName), PeerItemAsync(service, probes, ctx)));

        while (pending.Count > 0)
        {
            if (ct.IsCancellationRequested) return;
            var done = await Task.WhenAny(pending.Select(p => p.Task));
            var hit = pending.First(p => p.Task == done);
            pending.Remove(hit);
            onItem(hit.Index, done.Result);
        }
    }

    private static PreflightItem Safe(string name, Func<PreflightItem> probe)
    {
        try { return probe(); }
        catch (Exception ex)
        {
            // 单项探测出错不拖垮整轮检查：如实标成警告
            return new PreflightItem(name, PreflightLevel.Warn, "这一项没有检查完成：" + ClusterStatusMapper.FirstSentence(ex.Message));
        }
    }

    /// <summary>「HotHA 后台服务」项：以服务是否应答为准，连不上时写明是哪一种原因与办法。</summary>
    public static PreflightItem ServiceItem(PipeResult<ClusterStatusSnapshot> status) => status.Ok
        ? new PreflightItem("HotHA 后台服务", PreflightLevel.Pass, "正在运行")
        : new PreflightItem("HotHA 后台服务", PreflightLevel.Block, ServiceDownText(status.Failure!));

    /// <summary>
    /// 连不上服务的原因与办法（表格里一行以内）：分类沿用状态映射器的未安装 / 已停止 / 启动中 / 无权限 / 超时。
    /// </summary>
    public static string ServiceDownText(PipeFailure failure)
    {
        if (failure.Service is { } s)
        {
            return s.Reason switch
            {
                ServiceDownReason.NotInstalled => "本机没有安装 HotHA 服务，请先安装。",
                ServiceDownReason.AccessDenied => "控制台没有权限连接服务，请以管理员身份运行。",
                ServiceDownReason.Starting => "HotHA 服务正在启动，稍后点「重新检查」。",
                ServiceDownReason.Timeout => "HotHA 服务没有回应，请稍后点「重新检查」。",
                _ => "HotHA 服务没有运行，请在「服务」中启动 HotHA。",
            };
        }
        return failure.Kind == PipeFailureKind.Rejected
            ? "服务没有回应状态查询：" + ClusterStatusMapper.FirstSentence(failure.Error)
            : "连不上本机 HotHA 服务，请确认它已安装并在运行。";
    }

    private static PreflightItem DbToolsItem(IReadOnlyList<string> found)
    {
        var wanted = new[] { "MySQL", "PostgreSQL" };
        var missing = wanted.Where(db => !found.Contains(db)).ToList();
        if (missing.Count == 0) return new PreflightItem("数据库客户端工具", PreflightLevel.Pass, "已找到 " + string.Join("、", wanted) + " 的客户端工具");
        var names = string.Join("、", missing);
        // 说明列最窄（最小窗口宽度下约 296px）：这句话要在一行以内放下
        return new PreflightItem("数据库客户端工具", PreflightLevel.Warn, $"没找到 {names} 的客户端工具，请先安装。");
    }

    private static PreflightItem GatewayItem(WizardProbes probes, string? preferredIp)
    {
        // 见证地址默认取所选网卡的网关；还没选网卡时取第一块有网关的网卡
        var nics = probes.CaptureNics();
        var gateway = nics.FirstOrDefault(n => n.Ip == preferredIp && !string.IsNullOrEmpty(n.Gateway))?.Gateway
            ?? nics.FirstOrDefault(n => !string.IsNullOrEmpty(n.Gateway))?.Gateway;
        if (gateway is null || gateway.Length == 0)
            return new PreflightItem("默认网关连通", PreflightLevel.Warn, "没有找到默认网关，见证地址请填两台都能 ping 通的地址。");
        var ping = probes.Ping(gateway, 1500);
        return ping.Reachable
            ? new PreflightItem("默认网关连通", PreflightLevel.Pass, $"{gateway} 可达（{ping.RoundtripMs} 毫秒）")
            : new PreflightItem("默认网关连通", PreflightLevel.Warn, $"网关 {gateway} 没有响应，见证地址请填两台都能 ping 通的。");
    }

    private static async Task<PreflightItem> PortItemAsync(bool heartbeat, IControlService service, WizardProbes probes,
        bool serviceUp, PreflightContext ctx)
    {
        var port = heartbeat ? ctx.HeartbeatPort : ctx.TransferPort;
        var proto = heartbeat ? "UDP" : "TCP";
        var name = heartbeat ? HeartbeatName(port) : TransferName(port);
        PortProbeRow? row = null;
        if (serviceUp)
        {
            // 服务在线时由服务探测（它能认出自己占用的端口）
            var result = await service.ProbePortsAsync().ConfigureAwait(false);
            if (result.Ok)
                row = result.Value!.FirstOrDefault(p => string.Equals(p.Proto, proto, StringComparison.OrdinalIgnoreCase) && p.Port == port);
        }
        else
        {
            var rows = await Task.Run(() => probes.LocalPortProbe(ctx.HeartbeatPort, ctx.TransferPort)).ConfigureAwait(false);
            row = rows.FirstOrDefault(p => string.Equals(p.Proto, proto, StringComparison.OrdinalIgnoreCase) && p.Port == port);
        }
        return PortItem(name, heartbeat, row, ctx.TransferPort);
    }

    /// <summary>
    /// 端口项的结论：空闲、或被 HotHA 自己占用（不算冲突，GUI-26）都算通过；被别的程序占用是阻断项。
    /// </summary>
    public static PreflightItem PortItem(string name, bool heartbeat, PortProbeRow? row, int ownTransferPort)
    {
        if (row is null)
            return new PreflightItem(name, PreflightLevel.Warn, "没有查到这个端口的占用情况，请确认没有其他程序在用。");
        if (WizardRules.IsSelfOccupied(row, ownTransferPort))
            return new PreflightItem(name, PreflightLevel.Pass, "由 HotHA 自己使用，不算冲突");
        if (row.Free) return new PreflightItem(name, PreflightLevel.Pass, "空闲");
        var advice = heartbeat ? "请在下一步换一个心跳端口，或停用该程序。" : "请停用该程序，或换一个传输端口。";
        return new PreflightItem(name, PreflightLevel.Block, "被 " + OwnerName(row.Owner) + " 占用。" + advice);
    }

    /// <summary>占用者文字里的人读进程名：「PID 1234（mysql）」取「mysql」；说明性文字一律写「其他程序」。</summary>
    private static string OwnerName(string? owner)
    {
        var text = (owner ?? "").Trim();
        var open = text.IndexOfAny(new[] { '（', '(' });
        var close = text.IndexOfAny(new[] { '）', ')' });
        if (open >= 0 && close > open)
        {
            var inner = text.Substring(open + 1, close - open - 1);
            if (inner.Length > 24 || inner.IndexOfAny(new[] { '，', ':', '：' }) >= 0 || inner.StartsWith("http.sys", StringComparison.OrdinalIgnoreCase))
                return "其他程序";
            return inner;
        }
        return text.Length == 0 ? "其他程序" : text;
    }

    /// <summary>「与对端的连通性」：先 ping，再连对端的传输端口（GUI-DECISIONS §2.2）。</summary>
    private static async Task<PreflightItem> PeerItemAsync(IControlService service, WizardProbes probes, PreflightContext ctx)
    {
        var peer = ctx.PeerAddress ?? "";
        var ping = await Task.Run(() => probes.Ping(peer, 1500)).ConfigureAwait(false);
        if (!ping.Reachable)
            return new PreflightItem(PeerItemName, PreflightLevel.Warn, "对端不可达。请检查网线、IP 地址与防火墙。");
        var tcp = await service.ProbeTcpAsync(peer, ctx.TransferPort, 3000).ConfigureAwait(false);
        return tcp.Ok
            ? new PreflightItem(PeerItemName, PreflightLevel.Pass, "可达（HotHA 已响应）")
            : new PreflightItem(PeerItemName, PreflightLevel.Warn, "能 ping 通，但对端的 HotHA 没有响应；对端加入集群后即可。");
    }
}
