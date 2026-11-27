using System.Net;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 防火墙规则管理回归（第一轮代码审查 NET-06 / NET-07 / NET-08 / SEC-08 / NET-20）。
/// 全部用可注入的假 netsh 执行器（<see cref="FirewallRuleEngine"/>）断言命令序列，不在宿主机执行 netsh。
///  - NET-06：RuleExists 把管道符不经 shell 直接传给 netsh，存在性判断恒失败 → 每次启动重复 add、doctor 恒报缺失；
///  - NET-07：以「端口号子串」判断规则有效，且不看协议 / 方向 / 启用状态——端口改配或规则被禁用后假放行；
///  - NET-08 / SEC-08：附加心跳链路规则只建不收；规则不限远程地址范围（任意源可达 5391/TCP 与 ICMP）；
///  - 输出解析须同时兼容中英文系统，解析不了的行按「不符」重建（宁重建不假放行）。
/// </summary>
public class NetFirewallRegressTests
{
    private const string ZhNoMatch = "没有与指定标准相匹配的规则。\r\n\r\n确定。\r\n";
    private const string EnNoMatch = "No rules match the specified criteria.\r\n\r\nOk.\r\n";

    /// <summary>netsh 输出夹具（简中）：一条与期望完全一致的 UDP 5390 入站放行规则，远程范围 192.168.1.0/24。</summary>
    private static string ZhRule(string enabled = "是", string direction = "入站", string protocol = "UDP",
        string localPort = "5390", string remoteIp = "192.168.1.0/24", string action = "允许", string profiles = "域,专用,公用") =>
        "规则名称:                             HotHA-Heartbeat\r\n"
        + "----------------------------------------------------------------------\r\n"
        + $"已启用:                               {enabled}\r\n"
        + $"方向:                                 {direction}\r\n"
        + $"配置文件:                              {profiles}\r\n"
        + "分组:                                 \r\n"
        + "本地 IP:                              任何\r\n"
        + $"远程 IP:                              {remoteIp}\r\n"
        + $"协议:                                 {protocol}\r\n"
        + $"本地端口:                              {localPort}\r\n"
        + "远程端口:                              任何\r\n"
        + "边缘遍历:                              否\r\n"
        + $"操作:                                 {action}\r\n";

    /// <summary>netsh 输出夹具（英文）。</summary>
    private static string EnRule(string enabled = "Yes", string direction = "Inbound", string protocol = "TCP",
        string localPort = "5391", string remoteIp = "Any", string action = "Allow", string profiles = "Domain,Private,Public") =>
        "Rule Name:                             HotHA-Transfer\r\n"
        + "----------------------------------------------------------------------\r\n"
        + $"Enabled:                               {enabled}\r\n"
        + $"Direction:                             {direction}\r\n"
        + $"Profiles:                              {profiles}\r\n"
        + "Grouping:                              \r\n"
        + "LocalIP:                               Any\r\n"
        + $"RemoteIP:                              {remoteIp}\r\n"
        + $"Protocol:                              {protocol}\r\n"
        + $"LocalPort:                             {localPort}\r\n"
        + "RemotePort:                            Any\r\n"
        + "Edge traversal:                        No\r\n"
        + $"Action:                               {action}\r\n";

    /// <summary>记录全部命令、按前缀返回预设输出的假 netsh。</summary>
    private sealed class FakeNetsh
    {
        public List<string> Commands { get; } = new();
        public Func<string, (int Exit, string Output)> Answer = _ => (0, "确定。\r\n");

        public (int Exit, string Output) Run(string args)
        {
            Commands.Add(args);
            return Answer(args);
        }

        public IEnumerable<string> Adds => Commands.Where(c => c.Contains(" add rule "));
        public IEnumerable<string> Deletes => Commands.Where(c => c.Contains(" delete rule "));
        public FirewallRuleEngine Engine() => new(Run);
    }

    // ========================= NET-06：存在性判断 =========================

    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public void NET06_RuleExists_规则存在时为真(string lang)
    {
        var netsh = new FakeNetsh { Answer = _ => (0, lang == "zh" ? ZhRule() : EnRule()) };
        var name = lang == "zh" ? FirewallHelper.RuleHeartbeat : FirewallHelper.RuleTransfer;

        Assert.True(netsh.Engine().RuleExists(name));
        Assert.Equal($"advfirewall firewall show rule name=\"{name}\"", Assert.Single(netsh.Commands)); // 按名称精确查询，无管道符
    }

    [Theory]
    [InlineData(ZhNoMatch, 1)]
    [InlineData(EnNoMatch, 1)]
    [InlineData(EnNoMatch, 0)] // 退出码不可靠时以内容为准：没有任何规则块即为不存在
    public void NET06_RuleExists_无匹配规则时为假(string output, int exit)
    {
        var netsh = new FakeNetsh { Answer = _ => (exit, output) };
        Assert.False(netsh.Engine().RuleExists(FirewallHelper.RuleHeartbeat));
    }

    // ========================= NET-07：逐项核对 =========================

    /// <summary>规则与期望一致（中英文输出各一）：不删除不重建。期望范围按本机真实网卡计算，夹具随之生成，
    /// 用例不依赖宿主机的具体网段。</summary>
    [Theory]
    [InlineData("zh")]
    [InlineData("en")]
    public void NET07_规则与期望一致_不重建(string lang)
    {
        var cluster = new[] { "192.168.1.10", "192.168.1.20" };
        var remoteIp = string.Join(",", FirewallScope.Compute(cluster));
        var netsh = lang == "zh"
            ? new FakeNetsh { Answer = _ => (0, ZhRule(remoteIp: remoteIp)) }
            : new FakeNetsh { Answer = _ => (0, EnRule(remoteIp: remoteIp)) };

        var errs = lang == "zh"
            ? netsh.Engine().EnsureAll(5390, 6000, null, cluster)
            : netsh.Engine().EnsureAll(6000, 5391, null, cluster);

        Assert.Empty(errs);
        // 只有 ICMP 与另一条端口规则被重建；与期望一致的那条不再 add
        Assert.DoesNotContain(netsh.Adds, c => c.Contains(lang == "zh" ? "HotHA-Heartbeat\"" : "HotHA-Transfer\""));
    }

    /// <summary>端口改配 15390 → 5390：旧规则输出含子串「5390」但本地端口是 15390——必须重建。</summary>
    [Fact]
    public void NET07_端口改配_旧端口含新端口子串_仍重建()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (0, ZhRule(localPort: "15390")) : (0, "确定。") };

        var err = netsh.Engine().EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", 5390, new List<string> { "192.168.1.0/24" });

        Assert.Null(err);
        Assert.Contains(netsh.Deletes, c => c.Contains("delete rule name=\"HotHA-Heartbeat\""));
        Assert.Contains(netsh.Adds, c => c.EndsWith("protocol=UDP localport=5390 remoteip=192.168.1.0/24 profile=any", StringComparison.Ordinal));
    }

    /// <summary>规则被禁用 / 方向被改 / 动作被改 / 协议被改 / 配置文件收窄：一律重建。</summary>
    [Theory]
    [InlineData("enabled", "否")]
    [InlineData("direction", "出站")]
    [InlineData("action", "阻止")]
    [InlineData("protocol", "TCP")]
    [InlineData("profiles", "域")]
    public void NET07_规则被禁用或改配_重建(string field, string value)
    {
        var output = field switch
        {
            "enabled" => ZhRule(enabled: value),
            "direction" => ZhRule(direction: value),
            "action" => ZhRule(action: value),
            "protocol" => ZhRule(protocol: value),
            _ => ZhRule(profiles: value),
        };
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (0, output) : (0, "确定。") };

        netsh.Engine().EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", 5390, new List<string> { "192.168.1.0/24" });

        Assert.Single(netsh.Adds);
        Assert.Single(netsh.Deletes);
    }

    /// <summary>输出无法解析（非中英文系统的标签）：字段留空 → 按不符重建，不假放行。</summary>
    [Fact]
    public void NET07_输出无法解析_按不符重建()
    {
        var ja = "規則名:                             HotHA-Heartbeat\r\n--------------------------------------\r\n"
               + "有効:                                 はい\r\n方向:                               受信\r\n";
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (0, ja) : (0, "OK") };

        netsh.Engine().EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", 5390, new List<string> { "localsubnet" });

        Assert.Single(netsh.Adds);
    }

    /// <summary>同名规则成对残留（旧版 RuleExists 恒假导致每次启动重复 add）：两条同名 → 删除全部并只重建一条。</summary>
    [Fact]
    public void NET07_同名规则重复_删除后只留一条()
    {
        var doubled = ZhRule() + "\r\n" + ZhRule();
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (0, doubled) : (0, "已删除 2 条规则。") };

        netsh.Engine().EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", 5390, new List<string> { "192.168.1.0/24" });

        Assert.Single(netsh.Deletes);
        Assert.Single(netsh.Adds);
    }

    [Fact]
    public void NET07_add失败_返回含规则名与输出的错误()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (1, ZhNoMatch) : (1, "请求的操作需要提升(作为管理员运行)。") };

        var err = netsh.Engine().EnsurePortRule(FirewallHelper.RuleHeartbeat, "UDP", 5390, new List<string> { "localsubnet" });

        Assert.NotNull(err);
        Assert.Contains("HotHA-Heartbeat", err);
        Assert.Contains("需管理员", err);
        Assert.Contains("提升", err);
    }

    // ========================= SEC-08：作用域 =========================

    /// <summary>远程地址范围不符（旧规则是任意源 Any）→ 重建为集群地址所在网段。</summary>
    [Fact]
    public void SEC08_规则对任意源放行_重建为集群网段()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (0, EnRule()) : (0, "Ok.") };

        netsh.Engine().EnsurePortRule(FirewallHelper.RuleTransfer, "TCP", 5391, new List<string> { "192.168.1.0/24" });

        var add = Assert.Single(netsh.Adds);
        Assert.Contains("remoteip=192.168.1.0/24 profile=any", add);
        Assert.DoesNotContain("remoteip=Any", add);
    }

    /// <summary>期望范围逐地址落到「本机同网段网卡所在网段」；本机没有同网段地址的只放行该地址；IPv6/主机名不参与；
    /// 没有任何可用地址回落到 localsubnet。</summary>
    [Fact]
    public void SEC08_作用域计算_落到集群地址所在网段()
    {
        var local = new List<(string Ip, int Prefix)> { ("192.168.1.10", 24), ("10.0.0.1", 24), ("172.16.5.9", 16) };

        var scope = FirewallScope.Compute(new[] { "192.168.1.20", "10.0.0.7", "172.20.1.1", "fe80::1", "node-b", "" }, local);

        Assert.Equal(new[] { "192.168.1.0/24", "10.0.0.0/24", "172.20.1.1" }, scope);
        Assert.Equal(new[] { "localsubnet" }, FirewallScope.Compute(null, local));
        Assert.Equal(new[] { "localsubnet" }, FirewallScope.Compute(new[] { "fe80::1" }, local));
    }

    /// <summary>前缀 0（0.0.0.0/0）的网卡地址不代表可界定的网段：不据此把作用域放大成 0.0.0.0/0。</summary>
    [Fact]
    public void SEC08_作用域计算_前缀0的地址不当作同网段()
    {
        var local = new List<(string Ip, int Prefix)> { ("0.0.0.0", 0), ("192.168.1.10", 24) };
        var scope = FirewallScope.Compute(new[] { "192.168.1.20" }, local);
        Assert.Equal(new[] { "192.168.1.0/24" }, scope);
        Assert.DoesNotContain("0.0.0.0/0", scope);
    }

    /// <summary>ICMP 探活规则同样带 remoteip；集群不用 IPv6，不再创建 ICMPv6 入站规则。</summary>
    [Fact]
    public void SEC08_EnsureAll_ICMP规则限定集群网段_不再创建ICMPv6规则()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (1, EnNoMatch) : (0, "Ok.") };

        netsh.Engine().EnsureAll(5390, 5391, null, new[] { "192.168.1.20" });

        var icmpAdd = Assert.Single(netsh.Adds, c => c.Contains("HotHA-Probe-ICMPv4"));
        Assert.Contains("protocol=icmpv4:8,any remoteip=", icmpAdd);
        Assert.Contains("profile=any", icmpAdd);
        Assert.DoesNotContain(netsh.Adds, c => c.Contains("ICMPv6"));
    }

    // ========================= NET-08：附加链路规则的清理 =========================

    /// <summary>附加心跳链路端口各建独立规则；配置里删掉的链路（6000）其规则在下一次 EnsureAll 时被清理。</summary>
    [Fact]
    public void NET08_链路删除后_旧端口规则被清理()
    {
        var wildcardShow = "advfirewall firewall show rule name=\"HotHA-Heartbeat-Extra-*\"";
        var stale = "Rule Name:                             HotHA-Heartbeat-Extra-6000\r\n----\r\nEnabled:  Yes\r\n"
                  + "Rule Name:                             HotHA-Heartbeat-Extra-6001\r\n----\r\nEnabled:  Yes\r\n";
        var netsh = new FakeNetsh
        {
            Answer = a => a == wildcardShow ? (0, stale) : a.Contains("show rule") ? (1, EnNoMatch) : (0, "Ok.")
        };

        var errs = netsh.Engine().EnsureAll(5390, 5391, new[] { 6001 }, new[] { "192.168.1.20" });

        Assert.Empty(errs);
        Assert.Contains(netsh.Deletes, c => c == "advfirewall firewall delete rule name=\"HotHA-Heartbeat-Extra-6000\"");
        Assert.Contains(netsh.Adds, c => c.Contains("HotHA-Heartbeat-Extra-6001")); // 仍在配置里的链路：照常确保
        Assert.DoesNotContain(netsh.Adds, c => c.Contains("Extra-6000"));
    }

    /// <summary>与主心跳端口相同的附加端口不建重复规则；越界端口忽略。</summary>
    [Fact]
    public void NET08_附加端口等于主端口或越界_不建规则()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (1, EnNoMatch) : (0, "Ok.") };
        netsh.Engine().EnsureAll(5390, 5391, new[] { 5390, 0, 70000, 6000, 6000 }, null);
        var extraAdds = netsh.Adds.Where(c => c.Contains("Extra-")).ToList();
        Assert.Single(extraAdds);
        Assert.Contains("Extra-6000", extraAdds[0]);
    }

    /// <summary>卸载清理：四条固定规则名加全部附加链路规则。</summary>
    [Fact]
    public void NET08_RemoveAll_删除固定规则与全部附加链路规则()
    {
        var wildcardShow = "advfirewall firewall show rule name=\"HotHA-Heartbeat-Extra-*\"";
        var stale = "规则名称:  HotHA-Heartbeat-Extra-6000\r\n已启用: 是\r\n规则名称:  HotHA-Heartbeat-Extra-6001\r\n已启用: 是\r\n";
        var netsh = new FakeNetsh { Answer = a => a == wildcardShow ? (0, stale) : (0, "已删除 1 条规则。") };

        var errs = netsh.Engine().RemoveAll();

        Assert.Empty(errs);
        foreach (var name in new[] { "HotHA-Heartbeat", "HotHA-Transfer", "HotHA-Probe-ICMPv4", "HotHA-Probe-ICMPv6", "HotHA-Heartbeat-Extra-6000", "HotHA-Heartbeat-Extra-6001" })
            Assert.Contains(netsh.Deletes, c => c == $"advfirewall firewall delete rule name=\"{name}\"");
    }

    /// <summary>通配查询不被支持时按字面名查不到规则：视为无事可做，不报错。</summary>
    [Fact]
    public void NET08_通配查询不支持_视为无残留()
    {
        var netsh = new FakeNetsh { Answer = a => a.Contains("show rule") ? (1, ZhNoMatch) : (0, "确定。") };
        var err = netsh.Engine().RemoveStaleExtraHeartbeatRules(new[] { 6000 });
        Assert.Null(err);
        Assert.Empty(netsh.Deletes);
    }

    // ========================= 删除语义 =========================

    [Fact]
    public void Remove_规则不存在_视为成功()
    {
        var netsh = new FakeNetsh { Answer = _ => (1, ZhNoMatch) };
        Assert.Null(netsh.Engine().Remove(FirewallHelper.RuleHeartbeat));
    }

    [Fact]
    public void Remove_删除被拒_返回错误()
    {
        var netsh = new FakeNetsh { Answer = _ => (1, "请求的操作需要提升。") };
        var err = netsh.Engine().Remove(FirewallHelper.RuleHeartbeat);
        Assert.NotNull(err);
        Assert.Contains("需管理员", err);
    }

    // ========================= 命令行拼装 =========================

    [Fact]
    public void 命令行_含引号的规则名被拒绝()
    {
        Assert.Throws<ArgumentException>(() => NetshCommands.ShowRule("x\" dir=out"));
        Assert.Throws<ArgumentException>(() => NetshCommands.AddPortRule("a\"b", "UDP", 1, null));
        Assert.Throws<ArgumentException>(() => NetshCommands.ValidateToken("1.1.1.1 & calc"));
        Assert.Throws<ArgumentException>(() => NetshCommands.ValidateProtocol("TCP localport=22"));
        Assert.Equal("advfirewall firewall show rule name=\"HotHA-Heartbeat-Extra-*\"", NetshCommands.ShowRule("HotHA-Heartbeat-Extra-*"));
    }

    // ========================= NET-20：netsh 执行的超时 =========================

    /// <summary>执行体挂住（这里用一个长跑的回环 ping 代替，不执行 netsh）：到点必须返回 -1 并终止进程，而不是无限等。</summary>
    [Fact]
    public async Task NET20_命令执行超时_到点返回并强杀()
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ProcessCompat.SystemToolPath("ping.exe"), "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (exit, output) = await NetshRunner.WaitOutputAsync(p, 800);
        sw.Stop();

        Assert.Equal(-1, exit);
        Assert.Contains("超时", output);
        Assert.True(sw.ElapsedMilliseconds < 10000, $"超时路径耗时 {sw.ElapsedMilliseconds}ms");
        await Task.Delay(300);
        Assert.True(p.HasExited, "超时后进程应被终止");
    }

    /// <summary>正常退出的命令：退出码与两路输出都被带回（大量 stderr 不得与 stdout 读取互锁）。</summary>
    [Fact]
    public async Task NET20_正常退出_带回退出码与两路输出()
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ProcessCompat.SystemToolPath("cmd.exe"), "/c echo OUT-LINE& echo ERR-LINE 1>&2 & exit /b 3")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var (exit, output) = await NetshRunner.WaitOutputAsync(p, 15000);
        Assert.Equal(3, exit);
        Assert.Contains("OUT-LINE", output);
        Assert.Contains("ERR-LINE", output);
    }

    /// <summary>系统工具以 System32 全路径启动（不经搜索路径解析）。</summary>
    [Fact]
    public void NET26_系统工具取System32全路径()
    {
        var netsh = ProcessCompat.SystemToolPath("netsh.exe");
        Assert.EndsWith("\\netsh.exe", netsh, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("System32", netsh, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(netsh));
    }
}
