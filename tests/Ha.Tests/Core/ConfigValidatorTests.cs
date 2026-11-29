using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>配置空值归一与校验（AGT-04 / SEC-11）：显式 null 的子对象在读取侧归一；结构性毒配置被拒绝并给出可展示的原因。</summary>
public class ConfigValidatorTests
{
    private static ClusterConfig Valid() => new()
    {
        Self = new NodeInfo { Name = "NODE-A", LocalAddress = "127.0.0.1", PeerAddress = "127.0.0.2" },
        Peer = new NodeInfo { Name = "NODE-B", LocalAddress = "127.0.0.2", PeerAddress = "127.0.0.1" },
        Vip = new VipConfig { Ip = "192.168.50.10", PrefixLength = 24 },
        SyncJobs = { new SyncJobDefinition { Id = "job-1", Name = "业务库", Settings = { { "host", "10.0.0.5" } } } },
        EventHooks = { new EventHookConfig { Trigger = EventTriggers.Takeover, Command = "cmd /c echo ok" } },
    };

    private static IReadOnlyList<string> Errors(Action<ClusterConfig> mutate)
    {
        var cfg = Valid();
        mutate(cfg);
        return ConfigValidator.NormalizeAndValidate(cfg).Errors;
    }

    private static void AssertSingle(Action<ClusterConfig> mutate, string expectedFragment)
    {
        var errors = Errors(mutate);
        var error = Assert.Single(errors);
        Assert.Contains(expectedFragment, error);
    }

    [Fact]
    public void 合法配置_无错误_本机地址可留空或星号()
    {
        Assert.Empty(ConfigValidator.NormalizeAndValidate(Valid()).Errors);

        var autoDetect = Valid();
        autoDetect.Self.LocalAddress = "";
        Assert.Empty(ConfigValidator.NormalizeAndValidate(autoDetect).Errors);

        var anyAddress = Valid();
        anyAddress.Self.LocalAddress = "*";
        anyAddress.Heartbeat.ExtraLinks.Add(new HeartbeatLink { LocalAddress = "127.0.0.1", PeerAddress = "127.0.0.2", Port = 25390 });
        anyAddress.TransferAddresses.Add("127.0.0.3");
        anyAddress.Heartbeat.WitnessAddresses.Add("10.0.0.254");
        Assert.Empty(ConfigValidator.NormalizeAndValidate(anyAddress).Errors);

        var wildcardV4 = Valid();
        wildcardV4.Self.LocalAddress = "0.0.0.0"; // 通配监听地址与 "*" 同义，不是「别人的地址」
        Assert.Empty(ConfigValidator.NormalizeAndValidate(wildcardV4).Errors);
    }

    [Fact]
    public void IPv6虚拟IP_前缀长度按128判定()
    {
        var v6 = Valid();
        v6.Vip = new VipConfig { Ip = "fe80::1", PrefixLength = 64 };
        Assert.Empty(ConfigValidator.NormalizeAndValidate(v6).Errors);
        AssertSingle(c => c.Vip = new VipConfig { Ip = "fe80::1", PrefixLength = 129 }, "0~128");
    }

    [Fact]
    public void 见证确认次数_须在1到60_零与负值被拒()
    {
        // ENG2-12：≤0 会让「见证连续可达满 N 窗」的判定恒真——见证不可达也放行接管
        AssertSingle(c => c.Heartbeat.WitnessConfirmCount = 0, "见证确认次数须在 1~60");
        AssertSingle(c => c.Heartbeat.WitnessConfirmCount = -1, "见证确认次数须在 1~60");
        AssertSingle(c => c.Heartbeat.WitnessConfirmCount = 61, "见证确认次数须在 1~60");
        var ok = Valid();
        ok.Heartbeat.WitnessConfirmCount = 1;
        Assert.Empty(ConfigValidator.NormalizeAndValidate(ok).Errors);
        var max = Valid();
        max.Heartbeat.WitnessConfirmCount = 60;
        Assert.Empty(ConfigValidator.NormalizeAndValidate(max).Errors);
    }

    [Fact]
    public void 计划内切换排空预算_缺省30与60_预排空可为0_终排空至少5秒_上限1800()
    {
        var (normalized, errors) = ConfigValidator.NormalizeAndValidate(Valid());
        Assert.Empty(errors);
        Assert.Equal(30, normalized.Switchover.PreDrainBudgetSec); // 默认值与现状一致：预排空 30s
        Assert.Equal(60, normalized.Switchover.DrainBudgetSec);     // 终排空 60s

        var nullSection = Valid();
        nullSection.Switchover = null!;
        var (renormalized, nullErrors) = ConfigValidator.NormalizeAndValidate(nullSection);
        Assert.Empty(nullErrors);
        Assert.Equal(60, renormalized.Switchover.DrainBudgetSec);   // 子对象为 null：归一为缺省，不让引擎 NRE

        var skip = Valid();
        skip.Switchover.PreDrainBudgetSec = 0;                      // 0=跳过预排空
        Assert.Empty(ConfigValidator.NormalizeAndValidate(skip).Errors);

        AssertSingle(c => c.Switchover.PreDrainBudgetSec = -1, "预排空预算须在 0~1800");
        AssertSingle(c => c.Switchover.PreDrainBudgetSec = 1801, "预排空预算须在 0~1800");
        AssertSingle(c => c.Switchover.DrainBudgetSec = 4, "排空预算须在 5~1800");
        AssertSingle(c => c.Switchover.DrainBudgetSec = 1801, "排空预算须在 5~1800");
        var top = Valid();
        top.Switchover.DrainBudgetSec = 1800;
        Assert.Empty(ConfigValidator.NormalizeAndValidate(top).Errors);
    }

    [Theory]
    [InlineData("999.1.1.1", "虚拟 IP 格式无效")]
    [InlineData("", "虚拟 IP 格式无效")]
    [InlineData("192.168.1.1/24", "虚拟 IP 格式无效")]
    public void 虚拟IP非法_报错(string ip, string expected)
    {
        AssertSingle(c => c.Vip.Ip = ip, expected);
    }

    [Theory]
    [InlineData(-1, "子网前缀长度须在 0~32")]
    [InlineData(33, "子网前缀长度须在 0~32")]
    public void IPv4前缀长度越界_报错(int prefix, string expected)
    {
        AssertSingle(c => c.Vip.PrefixLength = prefix, expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void 端口越界_报错(int port)
    {
        AssertSingle(c => c.Heartbeat.Port = port, "心跳端口（Heartbeat.Port） 须在 1~65535");
        AssertSingle(c => c.Heartbeat.PeerPort = port, "对端心跳端口（Heartbeat.PeerPort） 须在 1~65535");
        AssertSingle(c => c.Heartbeat.WitnessTcpPort = port, "见证 TCP 探测端口（WitnessTcpPort） 须在 1~65535");
        AssertSingle(c => c.TransferPort = port, "传输端口（TransferPort） 须在 1~65535");
        AssertSingle(c => c.PeerTransferPort = port, "对端传输端口（PeerTransferPort） 须在 1~65535");
        AssertSingle(c => c.Heartbeat.ExtraLinks.Add(new HeartbeatLink { PeerAddress = "127.0.0.2", Port = port }),
            "附加心跳链路 1 的端口 须在 1~65535");
    }

    [Theory]
    [InlineData("255.255.255.254", "不是本机网卡地址")]   // 广播段地址：不会出现在本机单播地址里
    [InlineData("240.0.0.1", "不是本机网卡地址")]   // E 类保留地址：不会被分配
    [InlineData("not-an-ip", "格式无效")]
    public void 本机监听地址非法_报错(string address, string expected)
    {
        AssertSingle(c => c.Self.LocalAddress = address, expected);
    }

    [Theory]
    [InlineData("not-an-ip", "对端地址（Peer.PeerAddress）格式无效")]
    [InlineData("127.0.0.1:5390", "对端地址（Peer.PeerAddress）格式无效")]
    public void 对端地址非法_报错(string address, string expected)
    {
        AssertSingle(c => c.Peer.PeerAddress = address, expected);
    }

    [Fact]
    public void 对端地址为空_待配对形态_放行()
    {
        Assert.Empty(Errors(c => c.Peer.PeerAddress = ""));
    }

    [Fact]
    public void 附加心跳链路_缺对端地址或地址非法_报错()
    {
        AssertSingle(c => c.Heartbeat.ExtraLinks.Add(new HeartbeatLink { LocalAddress = "127.0.0.1" }), "附加心跳链路 1 的对端地址不能为空");
        AssertSingle(c => c.Heartbeat.ExtraLinks.Add(new HeartbeatLink { PeerAddress = "127.0.0.2", LocalAddress = "240.0.0.1" }),
            "附加心跳链路 1 的本机监听地址 240.0.0.1 不是本机网卡地址");
    }

    [Fact]
    public void 附加传输地址与见证地址_非法_报错()
    {
        AssertSingle(c => c.TransferAddresses.Add("peer.example"), "附加传输地址格式无效");
        AssertSingle(c => c.Heartbeat.WitnessAddress = "http://gw/", "见证地址（WitnessAddress）格式无效");
        Assert.Empty(Errors(c => c.Heartbeat.WitnessAddress = "gateway.example")); // 见证地址允许主机名
    }

    [Fact]
    public void 心跳参数越界_报错()
    {
        AssertSingle(c => c.Heartbeat.IntervalMs = 10, "心跳间隔须在 100ms~60s");
        AssertSingle(c => c.Heartbeat.DeadThreshold = 0, "心跳判死阈值须在 1~60");
        AssertSingle(c => c.Heartbeat.WitnessProbeMode = "Ping", "见证探活方式须为 Icmp 或 Tcp");
        AssertSingle(c => c.Heartbeat.MaxReplicaLagSec = 90000, "接管数据新鲜度门控秒数");
    }

    [Fact]
    public void 同步任务_Id为空_重复_名称为空_报错()
    {
        var missingId = Errors(c => c.SyncJobs.Add(new SyncJobDefinition { Id = "", Name = "x" }));
        Assert.Contains(missingId, e => e.Contains("缺少 Id"));

        var duplicate = Errors(c => c.SyncJobs.Add(new SyncJobDefinition { Id = "job-1", Name = "y" }));
        Assert.Contains(duplicate, e => e.Contains("Id 重复：'job-1'"));

        var unnamed = Errors(c => c.SyncJobs.Add(new SyncJobDefinition { Id = "job-2", Name = "" }));
        Assert.Contains(unnamed, e => e.Contains("同步任务 'job-2' 的名称为空"));
    }

    /// <summary>任务 Id 会被拼进种子文件名、台账路径、校验日志与 SQL Server 备份子目录：
    /// 含路径分隔符、盘符冒号或「..」会越出所属目录（越界写入，或恒写失败且静默）。</summary>
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../escape")]
    [InlineData(@"..\escape")]
    [InlineData("a:b")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("job name")]            // 空格
    [InlineData("任务1")]
    public void 同步任务_Id含路径或文件名不安全字符_报错(string id)
    {
        AssertSingle(c => c.SyncJobs.Add(new SyncJobDefinition { Id = id, Name = "x" }), "不合法");
    }

    [Theory]
    [InlineData("cbde26629734")]         // 产品生成的默认 Id
    [InlineData("sql-appdb.v2_2026")]
    [InlineData("A-Z_a-z.0-9")]
    public void 同步任务_Id常见合法形态_通过(string id)
    {
        Assert.Empty(Errors(c => c.SyncJobs.Add(new SyncJobDefinition { Id = id, Name = "x" })));
    }

    [Fact]
    public void 事件钩子_触发器未知_命令为空_报错()
    {
        AssertSingle(c => c.EventHooks[0].Trigger = "Takeovered", "触发器无效：'Takeovered'");
        AssertSingle(c => c.EventHooks[0].Command = "", "事件钩子 [Takeover] 的命令为空");
        Assert.Empty(Errors(c => c.EventHooks[0].Trigger = "failback")); // 触发器不区分大小写
    }

    [Fact]
    public void 回切策略与磁盘阈值_越界_报错()
    {
        AssertSingle(c => c.Failback.Policy = "Sometimes", "回切策略须为 Auto 或 Manual");
        AssertSingle(c => c.Failback.PeerStableSec = -1, "自动回切的心跳稳定时长不能为负");
        AssertSingle(c => c.Failback.ResyncGateSec = -1, "自动回切的追平时长不能为负");
        AssertSingle(c => c.DiskWarnPercent = 101, "系统盘告警阈值须在 0~100");
        Assert.Empty(Errors(c => c.DiskWarnPercent = 0)); // 0=禁用
    }

    [Fact]
    public void 本机节点名为空_报错()
    {
        AssertSingle(c => c.Self.Name = "  ", "本机节点名不能为空");
    }

    [Fact]
    public void 多处非法_错误全部列出()
    {
        var errors = Errors(c =>
        {
            c.Vip.Ip = "bad";
            c.TransferPort = 0;
            c.Self.Name = "";
        });
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void 归一化_去空白_剔空项与重复_空白可空值归null()
    {
        var cfg = new ClusterConfig
        {
            Name = "  cluster  ",
            Self = new NodeInfo { Name = " A ", LocalAddress = " 127.0.0.1 ", PeerAddress = "" },
            Vip = new VipConfig { Ip = " 192.168.1.10 ", AdapterName = "   ", FailoverAdapterName = " 网卡2 " },
            GuardedServices = { "Svc1", "svc1", "  ", null!, "Svc2" },
            TransferAddresses = { "10.0.0.2", "10.0.0.2 ", "" },
            Heartbeat = new HeartbeatConfig { WitnessProbeMode = " tcp " },
        };

        var same = ConfigValidator.Normalize(cfg);

        Assert.Same(cfg, same);
        Assert.Equal("cluster", cfg.Name);
        Assert.Equal("A", cfg.Self.Name);
        Assert.Equal("127.0.0.1", cfg.Self.LocalAddress);
        Assert.Equal("192.168.1.10", cfg.Vip.Ip);
        Assert.Null(cfg.Vip.AdapterName);
        Assert.Equal("网卡2", cfg.Vip.FailoverAdapterName);
        Assert.Equal(new[] { "Svc1", "Svc2" }, cfg.GuardedServices);
        Assert.Equal(new[] { "10.0.0.2" }, cfg.TransferAddresses);
        Assert.Equal("tcp", cfg.Heartbeat.WitnessProbeMode);
    }

    [Fact]
    public void NormalizeAndValidate_返回同一对象与错误列表()
    {
        var cfg = Valid();
        var (returned, errors) = ConfigValidator.NormalizeAndValidate(cfg);
        Assert.Same(cfg, returned);
        Assert.Empty(errors);
    }
}
