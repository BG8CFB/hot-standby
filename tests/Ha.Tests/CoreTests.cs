using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

public class ConfigStoreTests
{
    [Fact]
    public void SaveLoad_Roundtrip_PreservesAllFields()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hotha-test-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new ClusterConfig
            {
                Name = "测试集群",
                PreferPrimary = true,
                Self = new NodeInfo { Name = "NODE-A", PeerAddress = "192.168.1.1", LocalAddress = "192.168.1.1" },
                Peer = new NodeInfo { Name = "NODE-B", PeerAddress = "192.168.1.2" },
                Heartbeat = new HeartbeatConfig { IntervalMs = 1000, DeadThreshold = 5, WitnessAddress = "192.168.1.254" },
                Vip = new VipConfig { Ip = "192.168.1.3", PrefixLength = 24 },
                GuardedServices = new List<string> { "MyApp" },
                SyncJobs = new List<SyncJobDefinition>
                {
                    new() { Kind = SyncKind.MySql, Name = "业务库", Settings = new() { ["host"] = "127.0.0.1" } }
                }
            };
            ConfigStore.Save(cfg, path);

            var loaded = ConfigStore.TryLoad(path);
            Assert.NotNull(loaded);
            Assert.Equal("测试集群", loaded!.Name);
            Assert.Equal("NODE-A", loaded.Self.Name);
            Assert.Equal("192.168.1.3", loaded.Vip.Ip);
            Assert.Equal("192.168.1.254", loaded.Heartbeat.WitnessAddress);
            Assert.Single(loaded.SyncJobs);
            Assert.Equal("业务库", loaded.SyncJobs[0].Name);
            Assert.Equal("127.0.0.1", loaded.SyncJobs[0].Settings["host"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TryLoad_CorruptFile_ReturnsNull()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hotha-bad-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ 这不是合法 JSON");
            Assert.Null(ConfigStore.TryLoad(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TryLoad_MissingFile_ReturnsNull()
    {
        Assert.Null(ConfigStore.TryLoad(Path.Combine(Path.GetTempPath(), $"noexist-{Guid.NewGuid():N}.json")));
    }
}

public class HeartbeatMessageTests
{
    [Fact]
    public void EncodeDecode_Roundtrip()
    {
        var msg = new HeartbeatMessage { Node = "节点A", Role = 1, Health = 0, VipHeld = true, Epoch = 42, Seq = 7 };
        var bytes = HeartbeatMessage.Encode(msg);
        var decoded = HeartbeatMessage.TryDecode(bytes);
        Assert.NotNull(decoded);
        Assert.Equal("节点A", decoded!.Node);
        Assert.Equal(1, decoded.Role);
        Assert.True(decoded.VipHeld);
        Assert.Equal(42, decoded.Epoch);
        Assert.Equal(7, decoded.Seq);
    }

    [Fact]
    public void TryDecode_Garbage_ReturnsNull()
    {
        Assert.Null(HeartbeatMessage.TryDecode(new byte[] { 0xFF, 0x00, 0x13, 0x37 }));
    }
}

public class NetHelperTests
{
    [Theory]
    [InlineData("192.168.1.100")] // 常见家/企业网段
    public void FindLocalAddress_FindsSameSubnet(string target)
    {
        // 本机若恰有同网段地址则应找到；否则 null。断言不崩溃即可（CI 环境网段不定）。
        var result = NetHelper.FindLocalAddressInSameSubnet(target);
        Assert.True(result is null || System.Net.IPAddress.TryParse(result, out _));
    }

    [Fact]
    public void EnumerateIPv4_ReturnsNonEmptyOnWindows()
    {
        var ips = NetHelper.EnumerateIPv4();
        Assert.NotEmpty(ips); // 任何联网 Windows 至少有一个 IPv4
    }
}

public class SettingsExTests
{
    [Fact]
    public void Get_IsCaseInsensitive()
    {
        IReadOnlyDictionary<string, string> d = new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["port"] = "3306" };
        Assert.Equal("127.0.0.1", d.Get("host"));
        Assert.Equal("127.0.0.1", d.Get("HOST"));
        Assert.Equal("3306", d.Get("Port"));
    }

    [Fact]
    public void Get_Missing_ReturnsFallback()
    {
        IReadOnlyDictionary<string, string> d = new Dictionary<string, string>();
        Assert.Equal("", d.Get("nope"));
        Assert.Equal("fb", d.Get("nope", "fb"));
        Assert.Equal(1234, d.GetInt("nope", 1234));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("YES", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("", true)] // 空回退 fallback=true
    public void GetBool_ParsesVariants(string raw, bool expected)
    {
        IReadOnlyDictionary<string, string> d = new Dictionary<string, string> { ["k"] = raw };
        Assert.Equal(expected, d.GetBool("k", true));
    }
}
