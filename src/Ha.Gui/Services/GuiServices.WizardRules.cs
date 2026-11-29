using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Gui.Services;

// 配置向导的服务层之二：向导收集的输入、校验规则、配置合并。全部是纯函数，不碰界面、不做 IO。

/// <summary>受控服务列表里的一行：服务名与显示名（显示名由服务控制管理器解析，解析不到时为 null）。</summary>
public sealed record GuardedServiceEntry(string ServiceName, string? DisplayName)
{
    public string DisplayText => string.IsNullOrEmpty(DisplayName) || DisplayName == ServiceName
        ? ServiceName
        : DisplayName + "（" + ServiceName + "）";
}

/// <summary>
/// 向导收集到的全部输入。创建支与加入支共用一份：页面从它读、往它写，保存时由
/// <see cref="WizardRules.BuildConfig"/> 套到最新配置上。
/// </summary>
public sealed class WizardState
{
    public bool JoinMode { get; set; }
    public bool PreferPrimary { get; set; } = true;
    public string ClusterName { get; set; } = "ha-cluster";
    public string HeartbeatIp { get; set; } = "";
    public string HeartbeatPort { get; set; } = "5390";
    public string Witness { get; set; } = "";
    /// <summary>对端心跳地址（选填，GUI-DECISIONS §2.2）；留空 = 待配对、对端加入时回写。</summary>
    public string PeerHeartbeatAddress { get; set; } = "";
    public string Vip { get; set; } = "";
    public string VipPrefix { get; set; } = "24";
    public string? VipAdapter { get; set; }
    public List<GuardedServiceEntry> GuardedServices { get; } = new();

    /// <summary>回切策略：true = 自动切回。</summary>
    public bool AutoFailback { get; set; }

    /// <summary>「网络隔离时停止本机的受控服务」：新配置默认勾选（GUI-DECISIONS §2.3），已有配置按原值。</summary>
    public bool StopWhenIsolated { get; set; } = true;

    /// <summary>当前的任务清单（添加 / 编辑 / 删除都作用在这里，保存时才写进配置）。</summary>
    public List<SyncJobDefinition> Jobs { get; } = new();

    /// <summary>打开向导时的任务快照：保存时据此算出被删掉的任务，不影响期间从对端同步来的任务。</summary>
    public List<SyncJobDefinition> OriginalJobs { get; } = new();

    /// <summary>打开向导时磁盘上的配置；null = 首次配置。</summary>
    public ClusterConfig? Existing { get; private set; }

    /// <summary>已配置的心跳地址不在本机已连接的网卡上（网卡被拔掉或改了地址）：页面醒目标注，不静默换成别的网卡（GUI-07）。</summary>
    public string? MissingHeartbeatAddress { get; internal set; }

    /// <summary>用户改过字段：关闭窗口前要确认是否放弃（规格 1/2 §4.4）。</summary>
    public bool Modified { get; set; }

    public bool IsEditMode => Existing is not null;

    // ---- 加入支 ----
    public string JoinAddress { get; set; } = "";
    public string JoinPort { get; set; } = "5391";
    public string JoinCode { get; set; } = "";

    /// <summary>主节点下发的配置（连接成功或导入文件后持有，加入时以此为基底）。</summary>
    public ClusterConfig? JoinGrant { get; set; }

    /// <summary>编辑模式下按现有配置带入全部向导涉及的字段（GUI-03 / GUI-07）。</summary>
    public void LoadFrom(ClusterConfig cfg)
    {
        Existing = cfg;
        PreferPrimary = cfg.PreferPrimary;
        ClusterName = string.IsNullOrEmpty(cfg.Name) ? "ha-cluster" : cfg.Name;
        HeartbeatIp = cfg.Self.LocalAddress ?? "";
        HeartbeatPort = cfg.Heartbeat.Port.ToString(CultureInfo.InvariantCulture);
        Witness = cfg.Heartbeat.WitnessAddress ?? "";
        PeerHeartbeatAddress = cfg.Peer.PeerAddress ?? "";
        Vip = cfg.Vip.Ip ?? "";
        VipPrefix = cfg.Vip.PrefixLength.ToString(CultureInfo.InvariantCulture);
        VipAdapter = cfg.Vip.AdapterName;
        // 与引擎同一口径（IsAutoEffective = Policy=Auto 或 PreventAutoFallback=false）：存量配置可能
        // 只带旧布尔位表达自动回切，只读 Policy 会显示成手动、引擎却在自动回切（R3G-01）
        AutoFailback = cfg.Failback.IsAutoEffective(cfg.Vip);
        StopWhenIsolated = cfg.Heartbeat.StopAppsWhenIsolated;
        GuardedServices.Clear();
        foreach (var name in cfg.GuardedServices) GuardedServices.Add(new GuardedServiceEntry(name, null));
        Jobs.Clear();
        OriginalJobs.Clear();
        foreach (var job in cfg.SyncJobs)
        {
            Jobs.Add(CloneJob(job));
            OriginalJobs.Add(CloneJob(job));
        }
    }

    /// <summary>对照已连接的网卡清单核对心跳地址：找到了返回对应的网卡，找不到登记 MissingHeartbeatAddress。</summary>
    public WizardNic? ResolveHeartbeat(IReadOnlyList<WizardNic> nics)
    {
        var hit = HeartbeatIp.Length == 0 ? null : nics.FirstOrDefault(n => n.Ip == HeartbeatIp);
        MissingHeartbeatAddress = hit is null && HeartbeatIp.Length > 0 ? HeartbeatIp : null;
        return hit;
    }

    /// <summary>任务的深拷贝（JSON 往返），避免向导里的编辑改到向导外的对象。</summary>
    public static SyncJobDefinition CloneJob(SyncJobDefinition job) =>
        JsonSerializer.Deserialize<SyncJobDefinition>(JsonSerializer.Serialize(job)) ?? new SyncJobDefinition();
}

/// <summary>虚拟 IP 与本机、与现有配置的关系：决定占用检查怎么做、怎么说。</summary>
public enum VipRelation
{
    /// <summary>与本机某个网卡地址相同，而它不是现有配置里的虚拟 IP：这是别人的真实地址，不能用。</summary>
    OnLocalNic,
    /// <summary>就是现有配置里的虚拟 IP，而且已经绑在本机网卡上。</summary>
    ClusterVipHere,
    /// <summary>就是现有配置里的虚拟 IP，但不在本机：由另一台服务器持有，不算被别人占用。</summary>
    ClusterVipOnPeer,
    /// <summary>与本机、与现有配置都无关：需要 ping 一下看有没有人应答。</summary>
    NeedsProbe,
}

/// <summary>向导的校验规则与配置合并。端口范围与服务端同一口径（1~65535，GUI-17）。</summary>
public static class WizardRules
{
    public const int MinPort = 1;
    public const int MaxPort = 65535;
    public const int MinPrefix = 8;
    public const int MaxPrefix = 32;
    public const int DefaultPrefix = 24;
    public const int ClusterNameMaxLength = 32;
    public const int PairCodeLength = 8;

    private static readonly Regex ClusterNamePattern = new("^[A-Za-z0-9-]+$", RegexOptions.Compiled);

    // ============ 格式校验 ============

    /// <summary>端口文字是否是 1~65535 的整数；不是时给出错误文案。</summary>
    public static string? PortError(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0
            || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port < MinPort || port > MaxPort)
            return "请输入 " + MinPort + " 到 " + MaxPort + " 之间的端口";
        return null;
    }

    public static bool IsIPv4(string? text) => NetProbe.IsIPv4((text ?? "").Trim());

    /// <summary>把 IPv4 文字解析成 32 位整数（网络字节序：最高位是第一段）。</summary>
    public static bool TryIPv4(string? text, out uint value)
    {
        value = 0;
        if (!IsIPv4(text)) return false;
        foreach (var part in text!.Trim().Split('.'))
            value = (value << 8) | uint.Parse(part, CultureInfo.InvariantCulture);
        return true;
    }

    public static bool SameSubnet(uint a, uint b, int prefix)
    {
        if (prefix <= 0) return true;
        if (prefix >= 32) return a == b;
        var mask = uint.MaxValue << (32 - prefix);
        return (a & mask) == (b & mask);
    }

    private static string Format(uint ip) =>
        (ip >> 24) + "." + ((ip >> 16) & 255) + "." + ((ip >> 8) & 255) + "." + (ip & 255);

    /// <summary>子网前缀长度的校验（规格要求 8~32）。</summary>
    public static string? PrefixError(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0
            || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix < MinPrefix || prefix > MaxPrefix)
            return "请输入 " + MinPrefix + " 到 " + MaxPrefix + " 之间的前缀长度，通常是 " + DefaultPrefix;
        return null;
    }

    /// <summary>集群名：字母、数字、连字符，32 个字符以内。</summary>
    public static string? ClusterNameError(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return "请输入集群名";
        if (value.Length > ClusterNameMaxLength || !ClusterNamePattern.IsMatch(value))
            return "集群名只能包含字母、数字和连字符，32 个字符以内";
        return null;
    }

    // ============ 配对码 ============

    /// <summary>去掉空白与分隔符并转大写（服务端按同一规则归一）。</summary>
    public static string NormalizePairCode(string? raw) =>
        new((raw ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>「XXXX-XXXX」：两组四位之间加连字符。</summary>
    public static string FormatPairCode(string normalized) =>
        normalized.Length <= 4 ? normalized : normalized.Substring(0, 4) + "-" + normalized.Substring(4);

    /// <summary>配对码输入框的即时格式化：转大写、只留字母数字、满四位后自动加连字符；返回值是新的光标位置。</summary>
    public static string? FormatPairCodeInput(string raw, int caret, out int newCaret)
    {
        var formatted = FormatPairCode(NormalizePairCode(raw));
        // 光标按「光标前的有效字符数」映射到新文字上，插在连字符之后的位置不会被连字符挤回去
        var kept = NormalizePairCode(raw.Substring(0, Math.Min(caret, raw.Length)));
        newCaret = FormatPairCode(kept).Length;
        return formatted == raw ? null : formatted;
    }

    public static string? PairCodeError(string? raw) =>
        NormalizePairCode(raw).Length == PairCodeLength ? null : "请输入主节点显示的 " + PairCodeLength + " 位配对码";

    // ============ 虚拟 IP ============

    /// <summary>
    /// 虚拟 IP 的格式与关系校验（占用检查之外的部分）。localAddresses 是本机全部 IPv4 地址（含已断开的网卡），
    /// peerAddresses 是心跳页与现有配置里的对端地址。通过返回 null。
    /// </summary>
    public static string? VipRuleError(string vipText, int prefix, string heartbeatIp, int heartbeatPrefix,
        IReadOnlyCollection<string> localAddresses, IEnumerable<string> peerAddresses, ClusterConfig? existing)
    {
        var vip = (vipText ?? "").Trim();
        if (!IsIPv4(vip)) return "请输入 IPv4 地址，例如 192.168.1.250";
        if (vip == "127.0.0.1" || vip.StartsWith("127.", StringComparison.Ordinal)) return "虚拟 IP 不能是回环地址";
        if (vip == heartbeatIp.Trim()) return "虚拟 IP 不能和心跳地址相同";
        if (peerAddresses.Any(peer => peer.Length > 0 && peer == vip)) return "虚拟 IP 不能和对端地址相同";
        if (localAddresses.Contains(vip))
        {
            // 本机网卡上已经有这个地址：只有它正是现有配置里的虚拟 IP（本机当前持有）才算正常，其余都是别人的真实地址（GUI-06）
            return existing is not null && string.Equals(existing.Vip.Ip, vip, StringComparison.Ordinal)
                ? null
                : "虚拟 IP 不能与本机网卡地址相同";
        }
        if (TryIPv4(vip, out var vipValue) && TryIPv4(heartbeatIp, out var heartbeatValue) && !SameSubnet(vipValue, heartbeatValue, heartbeatPrefix))
            return "虚拟 IP 必须和心跳地址在同一个网段（当前心跳地址 " + heartbeatIp.Trim() + "/" + heartbeatPrefix + "）";
        return null;
    }

    /// <summary>虚拟 IP 与本机、与现有配置的关系（决定占用检查的结论）。</summary>
    public static VipRelation ClassifyVip(string vipText, IReadOnlyCollection<string> localAddresses, ClusterConfig? existing)
    {
        var vip = (vipText ?? "").Trim();
        if (localAddresses.Contains(vip))
        {
            return existing is not null && string.Equals(existing.Vip.Ip, vip, StringComparison.Ordinal)
                ? VipRelation.ClusterVipHere
                : VipRelation.OnLocalNic;
        }
        return existing is not null && string.Equals(existing.Vip.Ip, vip, StringComparison.Ordinal)
            ? VipRelation.ClusterVipOnPeer
            : VipRelation.NeedsProbe;
    }

    /// <summary>
    /// 默认建议值：心跳地址同网段的 .250、.251、.252（网段小于 /24 时取网段内最后一个可用地址）。
    /// 这里只做算术，调用方再剔除本机地址、网关并探测占用。
    /// </summary>
    public static IReadOnlyList<string> SuggestVips(string heartbeatIp, int heartbeatPrefix)
    {
        if (!TryIPv4(heartbeatIp, out var ip)) return Array.Empty<string>();
        var prefix = heartbeatPrefix is >= MinPrefix and <= MaxPrefix ? heartbeatPrefix : DefaultPrefix;
        if (prefix > DefaultPrefix)
        {
            var blockSize = 1u << (32 - prefix);
            return blockSize >= 4 ? new[] { Format((ip & (uint.MaxValue << (32 - prefix))) + blockSize - 2) } : Array.Empty<string>();
        }
        var network = ip & (uint.MaxValue << (32 - prefix));
        return new[] { Format(network | 250), Format(network | 251), Format(network | 252) }
            .Where(candidate => candidate != heartbeatIp.Trim())
            .ToList();
    }

    /// <summary>
    /// 端口被本服务自己占用不算冲突（GUI-26）：新版服务在探测结果里标了 self；旧版没有该标记时，
    /// 属主是 Ha.Agent、或「传输端口且属主为 PID 4（http.sys 代为监听）」都判为自身占用。
    /// </summary>
    public static bool IsSelfOccupied(PortProbeRow row, int ownTransferPort) =>
        row.Self
        || (row.Owner ?? "").IndexOf("Ha.Agent", StringComparison.OrdinalIgnoreCase) >= 0
        || (string.Equals(row.Proto, "TCP", StringComparison.OrdinalIgnoreCase) && row.Port == ownTransferPort
            && (row.Owner ?? "").IndexOf("PID 4", StringComparison.Ordinal) >= 0);

    // ============ 保存前的本地校验 ============

    /// <summary>
    /// 保存前的本地预检：与服务端同一份校验（服务连不上、只能写本机文件时靠它把关）。
    /// 心跳监听地址「是不是本机网卡地址」这一条以向导自己的已连接网卡清单为准——下拉里只列真实存在的地址，
    /// 而校验器另行枚举网卡，两者在网卡刚插拔的瞬间可能不一致。
    /// </summary>
    public static IReadOnlyList<string> LocalErrors(ClusterConfig cfg, string heartbeatIp)
    {
        var heartbeat = (heartbeatIp ?? "").Trim();
        return ConfigValidator.Validate(cfg)
            .Where(error => !(heartbeat.Length > 0 && error.Contains("Self.LocalAddress") && error.Contains(heartbeat)))
            .ToList();
    }

    // ============ 配置合并 ============

    /// <summary>
    /// 把向导收集的字段套到最新配置上（GUI-03）：以 latest 为基底，只覆盖向导明确编辑的字段，
    /// 附加心跳链路、传输端口、回切门控、事件钩子等向导没有涉及的配置原样保留。
    /// latest 为 null（首次配置）时从一份新配置起步。
    /// </summary>
    public static ClusterConfig BuildConfig(WizardState state, ClusterConfig? latest, string machineName)
    {
        var cfg = latest ?? new ClusterConfig();
        if (latest is null)
        {
            // 新配置的默认值（GUI-DECISIONS §2.3）：网络隔离时停止本机的受控服务
            cfg.Heartbeat.StopAppsWhenIsolated = true;
            cfg.Self.Name = machineName;
        }
        var port = int.Parse(state.HeartbeatPort.Trim(), CultureInfo.InvariantCulture);

        cfg.Name = state.ClusterName.Trim();
        cfg.PreferPrimary = state.PreferPrimary;
        if (string.IsNullOrWhiteSpace(cfg.Self.Name)) cfg.Self.Name = machineName;

        cfg.Self.LocalAddress = state.HeartbeatIp.Trim();
        cfg.Self.HeartbeatPort = port;
        cfg.Heartbeat.Port = port;
        cfg.Heartbeat.WitnessAddress = string.IsNullOrWhiteSpace(state.Witness) ? null : state.Witness.Trim();
        cfg.Heartbeat.StopAppsWhenIsolated = state.StopWhenIsolated;

        // 对端地址选填：填了就写入，对端加入时仍会按加入来源核对 / 回写；留空 = 待配对。
        // Self.PeerAddress 是同一对端地址的冗余副本（引擎与连接设置都按双写一致读取）。
        // 对端名没填或只是旧地址的占位（影子名）时跟着换成新地址；真实的机器名保留。
        // 首配（latest 为 null）时无条件换成新值：NodeInfo.Name 的默认值是 Environment.MachineName，
        // new ClusterConfig() 的 Peer.Name 于是等于本机名，与 Self.Name 同名过不了「两节点不能同名」校验；
        // 向导没有对端名输入框，这里留空（或地址占位）等对端加入时回写真实名字。
        var peer = state.PeerHeartbeatAddress.Trim();
        var oldPeer = cfg.Peer.PeerAddress ?? "";
        cfg.Peer.PeerAddress = peer;
        cfg.Peer.LocalAddress = peer;
        cfg.Self.PeerAddress = peer;
        if (latest is null || string.IsNullOrWhiteSpace(cfg.Peer.Name) || cfg.Peer.Name == oldPeer) cfg.Peer.Name = peer;
        cfg.Peer.HeartbeatPort = port;

        cfg.Vip.Ip = state.Vip.Trim();
        cfg.Vip.PrefixLength = int.Parse(state.VipPrefix.Trim(), CultureInfo.InvariantCulture);
        cfg.Vip.AdapterName = string.IsNullOrWhiteSpace(state.VipAdapter) ? null : state.VipAdapter;
        cfg.Failback.Policy = state.AutoFailback ? "Auto" : "Manual";
        // 旧布尔位与 Policy 双写（引擎 IsAutoEffective 取两者之或，单写 Policy 改不动存量配置的行为）
        cfg.Vip.PreventAutoFallback = !state.AutoFailback;
        cfg.GuardedServices = state.GuardedServices.Select(g => g.ServiceName).ToList();
        cfg.SyncJobs = MergeJobs(cfg.SyncJobs, state.OriginalJobs, state.Jobs);
        return cfg;
    }

    /// <summary>
    /// 任务清单按差异套用：向导打开期间从对端同步来的任务（不在快照里）原样保留；
    /// 用户删掉的（在快照里、不在当前清单里）移除；改过的按 Id 原位替换；新加的追加。
    /// </summary>
    public static List<SyncJobDefinition> MergeJobs(IReadOnlyList<SyncJobDefinition> latest,
        IReadOnlyList<SyncJobDefinition> original, IReadOnlyList<SyncJobDefinition> current)
    {
        var result = new List<SyncJobDefinition>();
        foreach (var job in latest)
        {
            var edited = current.FirstOrDefault(j => j.Id == job.Id);
            if (edited is not null)
            {
                result.Add(SameJob(edited, job) ? job : edited);
                continue;
            }
            if (original.Any(j => j.Id == job.Id)) continue;
            result.Add(job);
        }
        foreach (var job in current)
            if (!latest.Any(j => j.Id == job.Id)) result.Add(CloneJob(job));
        return result;
    }

    private static bool SameJob(SyncJobDefinition a, SyncJobDefinition b) =>
        JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    private static SyncJobDefinition CloneJob(SyncJobDefinition job) => WizardState.CloneJob(job);

    /// <summary>
    /// 编辑模式下，这次向导会改掉现有配置的哪些部分（确认页据此列出「将更新的项目」）。
    /// 没有变化的返回空清单。
    /// </summary>
    public static IReadOnlyList<string> ChangedAreas(ClusterConfig existing, ClusterConfig next)
    {
        var list = new List<string>();
        if (existing.Name != next.Name) list.Add("集群名");
        if (existing.PreferPrimary != next.PreferPrimary) list.Add("本机角色");
        if (existing.Self.LocalAddress != next.Self.LocalAddress || existing.Heartbeat.Port != next.Heartbeat.Port) list.Add("心跳地址与端口");
        if ((existing.Heartbeat.WitnessAddress ?? "") != (next.Heartbeat.WitnessAddress ?? "")) list.Add("见证地址");
        if ((existing.Peer.PeerAddress ?? "") != (next.Peer.PeerAddress ?? "")) list.Add("对端地址");
        if (existing.Vip.Ip != next.Vip.Ip || existing.Vip.PrefixLength != next.Vip.PrefixLength
            || (existing.Vip.AdapterName ?? "") != (next.Vip.AdapterName ?? "")) list.Add("虚拟 IP");
        if (!SameJobs(existing.SyncJobs, next.SyncJobs)) list.Add("同步任务");
        if (!existing.GuardedServices.SequenceEqual(next.GuardedServices)) list.Add("受控服务");
        // 按引擎的有效口径比较：本次保存会不会改变引擎的实际回切行为（R3G-01）
        if (existing.Failback.IsAutoEffective(existing.Vip) != next.Failback.IsAutoEffective(next.Vip)) list.Add("回切策略");
        if (existing.Heartbeat.StopAppsWhenIsolated != next.Heartbeat.StopAppsWhenIsolated) list.Add("网络隔离时停止受控服务");
        return list;
    }

    private static bool SameJobs(IReadOnlyList<SyncJobDefinition> a, IReadOnlyList<SyncJobDefinition> b) =>
        a.Count == b.Count && a.Zip(b, SameJob).All(same => same);

    // ============ 文案 ============

    public static string RoleText(bool preferPrimary) => preferPrimary ? "主节点" : "备节点";

    public static string FailbackText(bool autoFailback) => autoFailback ? "自动回切" : "手动回切";

    /// <summary>任务表「目标」列：文件目录写目录，数据库写服务器或实例与库名。键名大小写两种写法都能读到（UX-13）。</summary>
    public static string JobTarget(SyncJobDefinition job)
    {
        var rows = ClusterStatusMapper.JobParameters(job);
        string Get(string label) => rows.FirstOrDefault(r => r.Name == label)?.Value ?? "";
        switch (job.Kind)
        {
            case SyncKind.Files:
            {
                var source = Get("源目录");
                var target = Get("目标目录");
                if (source.Length == 0) return "未填写目录";
                return target.Length == 0 || target == "与源目录相同" || target == source
                    ? source + "（两端同路径）"
                    : source + " → " + target;
            }
            case SyncKind.SqlServer:
            {
                var instance = Get("实例");
                var database = Get("数据库");
                if (instance.Length == 0 && database.Length == 0) return "未填写连接信息";
                return database.Length == 0 ? instance : instance.Length == 0 ? database : instance + " · " + database;
            }
            default:
            {
                var server = Get("服务器").TrimEnd(':');
                return server.Length == 0 ? "未填写连接信息" : server;
            }
        }
    }

    /// <summary>受控服务的显示名：在线程池上查一次服务控制管理器，查不到的服务保留服务名。</summary>
    public static async Task<Dictionary<string, string>> ServiceDisplayNamesAsync(IEnumerable<string> names)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return await Task.Run(() =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var sc in System.ServiceProcess.ServiceController.GetServices())
                {
                    using (sc)
                    {
                        if (wanted.Contains(sc.ServiceName) && !string.IsNullOrEmpty(sc.DisplayName))
                            map[sc.ServiceName] = sc.DisplayName;
                    }
                }
            }
            catch { /* 服务控制管理器读不了（权限不足）：只显示服务名 */ }
            return map;
        });
    }
}
