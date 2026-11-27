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
        Assert.Null(decoded.Cpu);
        Assert.Null(decoded.Mem);
        Assert.Null(decoded.Disk);
    }

    [Fact]
    public void Decode_OldJsonWithoutResourceFields_LeavesThemNull()
    {
        var json = "{\"Node\":\"A\",\"Role\":1,\"Health\":0,\"VipHeld\":true,\"Epoch\":1,\"Seq\":2}";
        var msg = HeartbeatMessage.TryDecode(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.NotNull(msg);
        Assert.Null(msg!.Cpu);
        Assert.Null(msg.Mem);
        Assert.Null(msg.Disk);
    }

    [Fact]
    public void EncodeDecode_ResourceFields_Roundtrip_AndNullsAreOmitted()
    {
        var with = new HeartbeatMessage
        {
            Node = "A", Role = 1, Health = 0, VipHeld = false, Epoch = 1, Seq = 2, Cpu = 12, Mem = 34, Disk = 56
        };
        var decoded = HeartbeatMessage.TryDecode(HeartbeatMessage.Encode(with));
        Assert.Equal(12, decoded!.Cpu);
        Assert.Equal(34, decoded.Mem);
        Assert.Equal(56, decoded.Disk);

        var bare = new HeartbeatMessage { Node = "A", Role = 1, Health = 0, VipHeld = false, Epoch = 1, Seq = 2 };
        var json = System.Text.Encoding.UTF8.GetString(HeartbeatMessage.Encode(bare));
        Assert.DoesNotContain("\"Cpu\"", json);
        Assert.DoesNotContain("\"Mem\"", json);
        Assert.DoesNotContain("\"Disk\"", json);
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
        // 审计附加修测项：原断言「result is null || TryParse」恒真（返回值错误也通过）。
        // 收紧为 oracle 判定——按实现同款过滤口径（Up、非环回、IPv4、前缀 0..32）枚举本机候选：
        //   存在同网段地址 → 必须返回其中一个（且是可解析 IPv4）；
        //   不存在同网段地址 → 必须返回 null（null 是可证正确的，而非兜底放过）。
        var result = NetHelper.FindLocalAddressInSameSubnet(target);

        Assert.True(System.Net.IPAddress.TryParse(target, out var tgt));
        var expected = new HashSet<string>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                if (addr.PrefixLength is < 0 or > 32) continue;
                if (SameSubnet(addr.Address, addr.PrefixLength, tgt))
                    expected.Add(addr.Address.ToString());
            }
        }

        if (expected.Count > 0)
        {
            Assert.NotNull(result);
            Assert.True(System.Net.IPAddress.TryParse(result, out var parsed)
                && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork,
                $"返回值不是可解析 IPv4: {result}");
            Assert.Contains(result!, expected);
        }
        else
        {
            Assert.Null(result);
        }
    }

    /// <summary>按地址自身前缀长度的掩码判两地址是否同网段（与 FindLocalAddressInSameSubnet 口径一致）。</summary>
    private static bool SameSubnet(System.Net.IPAddress addr, int prefixLength, System.Net.IPAddress target)
    {
        uint mask = prefixLength == 0 ? 0 : uint.MaxValue << (32 - prefixLength);
        var b = addr.GetAddressBytes();
        var t = target.GetAddressBytes();
        uint a1 = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint a2 = (uint)(t[0] << 24 | t[1] << 16 | t[2] << 8 | t[3]);
        return (a1 & mask) == (a2 & mask);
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
