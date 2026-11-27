using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>
/// 防火墙规则管理（netsh advfirewall，行业通用做法——无需 FireWall COM 组件，Server 2008 R2 SP1 起可用）。
/// 规则名约定：HotHA-Heartbeat(UDP 心跳端口)、HotHA-Transfer(TCP 传输端口)、
/// HotHA-Heartbeat-Extra-&lt;port&gt;(附加心跳链路端口)、HotHA-Probe-ICMPv4(探活 echo 放行，无端口维度)。
/// 幂等：按名称查规则并逐项核对（已启用 / 入站 / 允许 / 协议 / 端口 / 远程地址范围 / 配置文件），
/// 任一不符或输出无法解析（非中英文系统）即删除重建——宁可每次启动重建，也不把失效规则当成「已放行」。
/// 作用域：规则以 remoteip 限定为集群地址（VIP / 两节点 / 附加链路 / 传输地址）所在网段；本机尚无集群配置时
/// 取本地全部子网（新节点加入前的配对请求须能到达）；profile=any（网卡的网络类别随部署环境变化，不在此收口）。
/// 权限：add/delete 需管理员；show 任何权限可用（预检场景）。
/// </summary>
public static class FirewallHelper
{
    public const string RuleHeartbeat = "HotHA-Heartbeat";
    public const string RuleTransfer = "HotHA-Transfer";
    public const string RuleProbeIcmp4 = "HotHA-Probe-ICMPv4";
    /// <summary>早期版本创建过的 ICMPv6 探活规则名：集群不使用 IPv6，现已不再创建，仅卸载/清理时按名删除。</summary>
    public const string RuleProbeIcmp6 = "HotHA-Probe-ICMPv6";
    public const string RuleHeartbeatExtraPrefix = RuleHeartbeat + "-Extra-";

    /// <summary>探活 echo 请求的协议规格：icmpv4:8,any = echo request、任意代码。</summary>
    public const string ProtocolProbeIcmp4 = "icmpv4:8,any";

    private static FirewallRuleEngine Engine => new(NetshRunner.Run);

    /// <summary>规则是否存在（任何权限可查）：按名称精确查询并解析输出里的规则名。</summary>
    public static bool RuleExists(string ruleName) => Engine.RuleExists(ruleName);

    /// <summary>确保入站放行规则存在且与期望一致（幂等；失败返回中文错误）。
    /// 端口改配、规则被禁用 / 改方向 / 改动作 / 改协议、远程地址范围或配置文件不符 → 删除重建。</summary>
    public static string? EnsureInbound(string ruleName, string protocol, int port, IEnumerable<string>? clusterAddresses = null) =>
        Engine.EnsurePortRule(ruleName, protocol, port, FirewallScope.Compute(clusterAddresses));

    /// <summary>确保探活 ICMP echo 入站放行（幂等；失败返回中文错误）。
    /// 防脑裂的第三条件（ping 对端 IP 不通才切）依赖对端能 ping 通本机，而 Windows Server 默认防火墙挡入站 echo。
    /// ICMP 规则无端口维度，按协议与远程地址范围核对。</summary>
    public static string? EnsureProbeIcmp(string ruleName, string protocol, IEnumerable<string>? clusterAddresses = null) =>
        Engine.EnsureIcmpRule(ruleName, protocol, FirewallScope.Compute(clusterAddresses));

    /// <summary>删除规则（幂等；规则不存在视为成功）。</summary>
    public static void Remove(string ruleName) => Engine.Remove(ruleName);

    /// <summary>一键放行 HotHA 全部端口（引擎启动自愈 + 安装期共用）。附加心跳链路端口各建独立规则；
    /// 配置里已删除的链路 / 改配的旧端口，其规则一并清理。未显式给出集群地址时取本机集群配置。
    /// 返回需要告警的错误文本（空=全部就绪）。</summary>
    public static List<string> EnsureAll(int heartbeatPort, int transferPort,
        IEnumerable<int>? extraHeartbeatPorts = null, IEnumerable<string>? clusterAddresses = null) =>
        Engine.EnsureAll(heartbeatPort, transferPort, extraHeartbeatPorts,
            clusterAddresses ?? ClusterAddressesFromConfig());

    /// <summary>删除 HotHA 的全部防火墙规则（含附加心跳链路规则），供卸载使用。返回删除失败的描述。</summary>
    public static List<string> RemoveAll() => Engine.RemoveAll();

    /// <summary>本机集群配置里参与通信的全部地址：VIP、两节点的本机/对端地址、附加心跳链路两端、附加传输地址。
    /// 见证地址不在内——见证只需要本机能 ping 出去（出站默认放行），不需要放行见证入站。</summary>
    internal static List<string> ClusterAddressesFromConfig()
    {
        var result = new List<string>();
        try
        {
            var cfg = ConfigStore.TryLoad();
            if (cfg is null) return result;
            Add(cfg.Vip?.Ip);
            Add(cfg.Self?.LocalAddress);
            Add(cfg.Peer?.PeerAddress);
            Add(cfg.Peer?.LocalAddress);
            foreach (var link in cfg.Heartbeat?.ExtraLinks ?? new List<HeartbeatLink>())
            {
                Add(link?.LocalAddress);
                Add(link?.PeerAddress);
            }
            foreach (var addr in cfg.TransferAddresses ?? new List<string>()) Add(addr);
        }
        catch { /* 配置损坏/不可读：按无地址处理，作用域回落到本地全部子网 */ }
        return result;

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !result.Contains(value!)) result.Add(value.Trim());
        }
    }
}

/// <summary>
/// netsh advfirewall 命令行拼装（纯函数）。规则名经 <see cref="ValidateName"/> 校验后才进入命令行：
/// netsh 参数不经 shell，引号是唯一的结构字符，名字里出现引号即可注入任意 netsh 参数。
/// </summary>
internal static class NetshCommands
{
    private static readonly Regex SafeToken = new("^[A-Za-z0-9.:,/-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeProtocol = new("^(TCP|UDP|icmpv[46]:[0-9]+,(any|[0-9]+))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string ShowRule(string ruleName) => $"advfirewall firewall show rule name=\"{ValidateName(ruleName)}\"";

    public static string DeleteRule(string ruleName) => $"advfirewall firewall delete rule name=\"{ValidateName(ruleName)}\"";

    /// <summary>入站放行端口规则：dir=in action=allow protocol localport [remoteip] profile=any。</summary>
    public static string AddPortRule(string ruleName, string protocol, int port, IReadOnlyList<string>? remoteScope) =>
        $"advfirewall firewall add rule name=\"{ValidateName(ruleName)}\" dir=in action=allow protocol={ValidateProtocol(protocol)} localport={port}"
        + RemoteIp(remoteScope) + " profile=any";

    /// <summary>入站放行 ICMP 规则（无端口维度）。</summary>
    public static string AddIcmpRule(string ruleName, string protocol, IReadOnlyList<string>? remoteScope) =>
        $"advfirewall firewall add rule name=\"{ValidateName(ruleName)}\" dir=in action=allow protocol={ValidateProtocol(protocol)}"
        + RemoteIp(remoteScope) + " profile=any";

    private static string RemoteIp(IReadOnlyList<string>? remoteScope) =>
        remoteScope is null || remoteScope.Count == 0
            ? ""
            : " remoteip=" + string.Join(",", remoteScope.Select(ValidateToken));

    /// <summary>规则名只接受可打印 ASCII 且不含引号与换行。</summary>
    public static string ValidateName(string ruleName)
    {
        if (string.IsNullOrWhiteSpace(ruleName) || ruleName.Length > 128 || ruleName.Any(c => c == '"' || c < 0x20 || c > 0x7E))
            throw new ArgumentException("防火墙规则名非法（仅限可打印 ASCII 且不含引号）", nameof(ruleName));
        return ruleName;
    }

    /// <summary>remoteip 取值：单地址、网段 CIDR 或 localsubnet 关键字。</summary>
    public static string ValidateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || !SafeToken.IsMatch(token))
            throw new ArgumentException($"remoteip 取值非法: {token}", nameof(token));
        return token;
    }

    public static string ValidateProtocol(string protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol) || !SafeProtocol.IsMatch(protocol))
            throw new ArgumentException($"协议规格非法: {protocol}", nameof(protocol));
        return protocol;
    }
}

/// <summary>
/// 规则远程地址范围。集群地址逐个解析到「本机与其同网段的网卡所在网段」：同网段内改对端地址不必重建规则；
/// 本机没有同网段地址的（经路由的跨网段对端）只放行该地址本身。没有任何可用地址时回落到 localsubnet。
/// </summary>
internal static class FirewallScope
{
    public const string LocalSubnet = "localsubnet";

    public static List<string> Compute(IEnumerable<string>? clusterAddresses,
        IEnumerable<(string Ip, int Prefix)>? localAddresses = null)
    {
        var locals = (localAddresses ?? NetHelper.EnumerateIPv4WithPrefix().Select(a => (a.Ip.ToString(), a.Prefix))).ToList();
        var result = new List<string>();
        foreach (var raw in clusterAddresses ?? Enumerable.Empty<string>())
        {
            // IPv6 字面量与主机名不参与：集群不支持 IPv6，主机名随时可能改指向
            if (!IPAddress.TryParse((raw ?? "").Trim(), out var addr) || addr.AddressFamily != AddressFamily.InterNetwork) continue;
            string? subnet = null;
            foreach (var (ipText, prefix) in locals)
            {
                // 前缀 0（0.0.0.0/0）与任意地址都「同网段」，不代表一个可界定的网段，跳过
                if (prefix is < 1 or > 32 || !IPAddress.TryParse(ipText, out var local)) continue;
                if (!IPv4Math.SameSubnet(local, addr, prefix)) continue;
                subnet = $"{IPv4Math.NetworkAddress(local, prefix)}/{prefix}";
                break;
            }
            var token = subnet ?? addr.ToString();
            if (!result.Contains(token, StringComparer.OrdinalIgnoreCase)) result.Add(token);
        }
        if (result.Count == 0) result.Add(LocalSubnet);
        return result;
    }

    /// <summary>把规则 RemoteIP 行（或期望范围）拆成规范化集合：any / localsubnet / 地址 / CIDR，大小写与语言无关。</summary>
    public static HashSet<string> NormalizeTokens(string csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in csv.Split(','))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;
            if (token.Equals("any", StringComparison.OrdinalIgnoreCase) || token == "任何") token = "any";
            else if (token.Equals(LocalSubnet, StringComparison.OrdinalIgnoreCase) || token == "本地子网") token = LocalSubnet;
            else
            {
                // 单地址按 /32 归一，写入用 10.0.0.5、显示用 10.0.0.5/32 两种形态视为等价
                if (token.IndexOf('/') < 0 && IPAddress.TryParse(token, out var plain)) token += "/32";
            }
            set.Add(token);
        }
        return set;
    }

    public static HashSet<string> NormalizeTokens(IEnumerable<string> tokens) =>
        NormalizeTokens(string.Join(",", tokens));
}

/// <summary>一条已解析的规则。字符串字段为 null 表示该行在输出里缺失或无法识别（按「不符」处理）。</summary>
internal sealed class FirewallRuleInfo
{
    public string Name { get; set; } = "";
    public string? Enabled { get; set; }      // yes / no
    public string? Direction { get; set; }    // inbound / outbound
    public string? Profiles { get; set; }     // 原始值（逗号分隔）
    public string? Protocol { get; set; }
    public string? LocalPort { get; set; }
    public string? RemoteIp { get; set; }
    public string? Action { get; set; }       // allow / block

    /// <summary>端口规则是否与期望完全一致：启用 + 入站 + 允许 + 全部配置文件 + 协议 + 端口精确相等 + 远程范围相等。</summary>
    public bool MatchesPortRule(string protocol, int port, IReadOnlyList<string> remoteScope) =>
        Enabled == "yes" && Direction == "inbound" && Action == "allow" && HasAllProfiles()
        && Protocol is not null && string.Equals(Protocol, protocol, StringComparison.OrdinalIgnoreCase)
        && LocalPort is not null
        && LocalPort.Split(',').Select(t => t.Trim()).DefaultIfEmpty("").All(t => t == port.ToString(CultureInfo.InvariantCulture))
        && RemoteIp is not null
        && FirewallScope.NormalizeTokens(RemoteIp).SetEquals(FirewallScope.NormalizeTokens(remoteScope));

    /// <summary>ICMP 规则是否与期望一致：协议按 icmpv4 / icmpv6 族名比对（netsh 不显示 type:code 明细）。</summary>
    public bool MatchesIcmpRule(string protocol, IReadOnlyList<string>? remoteScope)
    {
        if (Enabled != "yes" || Direction != "inbound" || Action != "allow" || !HasAllProfiles()) return false;
        var family = protocol.Split(':')[0];
        if (Protocol is null || !Protocol.StartsWith(family, StringComparison.OrdinalIgnoreCase)) return false;
        return RemoteIp is not null
               && FirewallScope.NormalizeTokens(RemoteIp).SetEquals(FirewallScope.NormalizeTokens(remoteScope ?? new[] { "any" }));
    }

    /// <summary>配置文件须覆盖 域/专用/公用 三类（网卡的网络类别由部署环境决定，少一类就可能在某些环境下被挡）。</summary>
    private bool HasAllProfiles()
    {
        if (Profiles is null) return false;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in Profiles.Split(','))
        {
            var token = raw.Trim();
            if (token.Equals("domain", StringComparison.OrdinalIgnoreCase) || token == "域") set.Add("domain");
            else if (token.Equals("private", StringComparison.OrdinalIgnoreCase) || token == "专用") set.Add("private");
            else if (token.Equals("public", StringComparison.OrdinalIgnoreCase) || token == "公用") set.Add("public");
            else if (token.Equals("any", StringComparison.OrdinalIgnoreCase) || token == "任何") return true;
        }
        return set.Contains("domain") && set.Contains("private") && set.Contains("public");
    }
}

/// <summary>
/// netsh advfirewall 输出解析（纯函数）。输出随系统显示语言本地化，键名按「英文 / 简中」两套识别，
/// 其余语言的行一律视为未识别（字段留空 → 调用方按不符重建）。
/// </summary>
internal static class FirewallRuleParser
{
    private static readonly Dictionary<string, string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rulename"] = "name", ["规则名称"] = "name",
        ["enabled"] = "enabled", ["已启用"] = "enabled",
        ["direction"] = "direction", ["方向"] = "direction",
        ["profiles"] = "profiles", ["配置文件"] = "profiles",
        ["protocol"] = "protocol", ["协议"] = "protocol",
        ["localport"] = "localport", ["本地端口"] = "localport",
        ["remoteip"] = "remoteip", ["远程ip"] = "remoteip",
        ["action"] = "action", ["操作"] = "action",
    };

    private static readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yes"] = "yes", ["是"] = "yes", ["true"] = "yes",
        ["no"] = "no", ["否"] = "no", ["false"] = "no",
        ["inbound"] = "inbound", ["入站"] = "inbound",
        ["outbound"] = "outbound", ["出站"] = "outbound",
        ["allow"] = "allow", ["允许"] = "allow",
        ["block"] = "block", ["阻止"] = "block",
    };

    /// <summary>解析 show rule 输出：每个「规则名称」行起一条规则；没有规则块时返回空表。</summary>
    public static List<FirewallRuleInfo> Parse(string output)
    {
        var rules = new List<FirewallRuleInfo>();
        if (string.IsNullOrEmpty(output)) return rules;
        FirewallRuleInfo? current = null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            // 键值分隔符取行内第一个冒号（半角或全角）；标签本身不含冒号
            var sep = line.IndexOfAny(new[] { ':', '：' });
            if (sep < 0) continue;
            var key = line.Substring(0, sep).Trim().Replace(" ", "").ToLowerInvariant();
            var value = line.Substring(sep + 1).Trim();
            if (!Keys.TryGetValue(key, out var field)) continue;
            if (field == "name")
            {
                current = new FirewallRuleInfo { Name = value };
                rules.Add(current);
                continue;
            }
            if (current is null) continue; // name=all 输出首部有一条空的规则名称头，其后的字段不属于任何规则
            var normalized = Values.TryGetValue(value, out var mapped) ? mapped : value;
            switch (field)
            {
                case "enabled": current.Enabled = mapped ?? current.Enabled; break;
                case "direction": current.Direction = mapped ?? current.Direction; break;
                case "profiles": current.Profiles = value; break;
                case "protocol": current.Protocol = value; break;
                case "localport": current.LocalPort = value; break;
                case "remoteip": current.RemoteIp = value; break;
                case "action": current.Action = mapped ?? current.Action; break;
            }
        }
        return rules;
    }

    /// <summary>从输出中取出全部附加心跳链路规则名（HotHA-Heartbeat-Extra-&lt;端口&gt;）。</summary>
    public static List<string> ExtraRuleNames(string output, string extraPrefix)
    {
        if (string.IsNullOrEmpty(output)) return new List<string>();
        var escaped = Regex.Escape(extraPrefix);
        var names = new List<string>();
        foreach (Match m in Regex.Matches(output, escaped + @"([0-9]{1,5})(?![0-9A-Za-z_-])"))
        {
            var name = m.Value;
            if (!names.Contains(name)) names.Add(name);
        }
        return names;
    }
}

/// <summary>
/// 规则管理引擎（可注入 netsh 执行函数，单测用假执行器断言命令序列，不触碰真实防火墙）。
/// </summary>
internal sealed class FirewallRuleEngine
{
    private readonly Func<string, (int Exit, string Output)> _run;

    public FirewallRuleEngine(Func<string, (int Exit, string Output)> run) => _run = run;

    private static bool Named(FirewallRuleInfo rule, string ruleName) =>
        string.Equals(rule.Name, ruleName, StringComparison.OrdinalIgnoreCase);

    public bool RuleExists(string ruleName) =>
        FirewallRuleParser.Parse(_run(NetshCommands.ShowRule(ruleName)).Output).Any(r => Named(r, ruleName));

    public string? EnsurePortRule(string ruleName, string protocol, int port, IReadOnlyList<string> remoteScope)
    {
        var (exit, output) = _run(NetshCommands.ShowRule(ruleName));
        var existing = FirewallRuleParser.Parse(output).Where(r => Named(r, ruleName)).ToList();
        if (exit == 0 && existing.Count == 1 && existing[0].MatchesPortRule(protocol, port, remoteScope)) return null;
        Rebuild(ruleName, NetshCommands.AddPortRule(ruleName, protocol, port, remoteScope), out var failure);
        return failure;
    }

    public string? EnsureIcmpRule(string ruleName, string protocol, IReadOnlyList<string> remoteScope)
    {
        var (exit, output) = _run(NetshCommands.ShowRule(ruleName));
        var existing = FirewallRuleParser.Parse(output).Where(r => Named(r, ruleName)).ToList();
        if (exit == 0 && existing.Count == 1 && existing[0].MatchesIcmpRule(protocol, remoteScope)) return null;
        Rebuild(ruleName, NetshCommands.AddIcmpRule(ruleName, protocol, remoteScope), out var failure);
        return failure;
    }

    /// <summary>先删后加：同名多条、禁用、改配的旧规则一并清掉。删除失败不单独上报——添加成功即达成目标，
    /// 残留的旧规则下次启动仍会被核对出来重建。</summary>
    private void Rebuild(string ruleName, string addCommand, out string? failure)
    {
        _run(NetshCommands.DeleteRule(ruleName));
        var (addExit, addOut) = _run(addCommand);
        failure = addExit == 0 ? null : $"规则 {ruleName}: 添加防火墙规则失败（需管理员）: {addOut}";
    }

    public string? Remove(string ruleName)
    {
        var (exit, output) = _run(NetshCommands.DeleteRule(ruleName));
        if (exit == 0 || IsNoMatchingRule(output)) return null;
        return $"规则 {ruleName}: 删除防火墙规则失败（需管理员）: {output}";
    }

    /// <summary>netsh 对「没有匹配规则」的提示（随系统语言本地化）：视为删除成功（幂等）。</summary>
    internal static bool IsNoMatchingRule(string output) =>
        output.Contains("没有与指定标准相匹配的规则", StringComparison.Ordinal)
        || output.IndexOf("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase) >= 0;

    public List<string> EnsureAll(int heartbeatPort, int transferPort, IEnumerable<int>? extraHeartbeatPorts,
        IEnumerable<string>? clusterAddresses)
    {
        var errs = new List<string>();
        var scope = FirewallScope.Compute(clusterAddresses);
        Add(errs, EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", heartbeatPort, scope));
        Add(errs, EnsurePortRule(FirewallHelper.RuleTransfer, "TCP", transferPort, scope));

        var extras = (extraHeartbeatPorts ?? Enumerable.Empty<int>())
            .Where(p => p is >= 1 and <= 65535 && p != heartbeatPort).Distinct().OrderBy(p => p).ToList();
        foreach (var p in extras)
            Add(errs, EnsurePortRule(FirewallHelper.RuleHeartbeatExtraPrefix + p, "UDP", p, scope));
        Add(errs, RemoveStaleExtraHeartbeatRules(extras));

        // ICMPv4 探活放行：限定在集群地址所在网段（防脑裂的 ping 只来自对端）
        Add(errs, EnsureIcmpRule(FirewallHelper.RuleProbeIcmp4, FirewallHelper.ProtocolProbeIcmp4, scope));
        return errs;
    }

    /// <summary>清理已不在配置里的附加心跳链路规则（链路被删或端口改配后的残留）。返回 null=完成。</summary>
    public string? RemoveStaleExtraHeartbeatRules(IReadOnlyCollection<int> keepPorts)
    {
        // 通配查询：不支持通配的系统按字面名查不到任何规则，等同无事可做（残留规则保留，不影响放行）
        var (exit, output) = _run(NetshCommands.ShowRule(FirewallHelper.RuleHeartbeatExtraPrefix + "*"));
        if (exit == -1) return $"查询附加心跳链路规则失败: {output}"; // 仅超时上报；「无匹配」是常态
        var failures = new List<string>();
        foreach (var name in FirewallRuleParser.ExtraRuleNames(output, FirewallHelper.RuleHeartbeatExtraPrefix))
        {
            var port = int.Parse(name.Substring(FirewallHelper.RuleHeartbeatExtraPrefix.Length), CultureInfo.InvariantCulture);
            if (keepPorts.Contains(port)) continue;
            var err = Remove(name);
            if (err is not null) failures.Add(err);
        }
        return failures.Count == 0 ? null : string.Join("；", failures);
    }

    public List<string> RemoveAll()
    {
        var errs = new List<string>();
        foreach (var name in new[] { FirewallHelper.RuleHeartbeat, FirewallHelper.RuleTransfer,
                                          FirewallHelper.RuleProbeIcmp4, FirewallHelper.RuleProbeIcmp6 })
        Add(errs, Remove(name));
        Add(errs, RemoveStaleExtraHeartbeatRules(Array.Empty<int>()));
        return errs;
    }

    private static void Add(List<string> errs, string? error)
    {
        if (error is not null) errs.Add(error);
    }
}
