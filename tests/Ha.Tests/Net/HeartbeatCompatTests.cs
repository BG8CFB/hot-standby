using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ha.Net;
using Ha.Net.Transfer;
using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 心跳报文新增字段的向后兼容与对端指令端点。旧版本节点重算报文校验码时会被它不认识的字段改变字节而拒收——
/// 所以扩展字段只在得知对端同协议版本之后才携带；这里既验证「不带扩展时逐字节不变」，也把这个约束本身固化下来。
/// </summary>
[Collection("EnvSensitive")]
public class HeartbeatCompatTests
{
    private const string Token = "compat-token";

    /// <summary>引入扩展字段之前的报文形状（属性顺序即序列化顺序）。</summary>
    private sealed record LegacyMessage
    {
        public string Node { get; init; } = "";
        public int Role { get; init; }
        public int Health { get; init; }
        public bool VipHeld { get; init; }
        public long Epoch { get; init; }
        public long Seq { get; init; }
        public string? Hmac { get; init; }
        public string? Cluster { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Cpu { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Mem { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Disk { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? Ts { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? InstanceId { get; init; }
    }

    /// <summary>旧版本节点的校验码算法：只认旧字段。</summary>
    private static string LegacyHmac(HeartbeatMessage msg)
    {
        var legacy = new LegacyMessage
        {
            Node = msg.Node, Role = msg.Role, Health = msg.Health, VipHeld = msg.VipHeld, Epoch = msg.Epoch,
            Seq = msg.Seq, Cluster = msg.Cluster, Cpu = msg.Cpu, Mem = msg.Mem, Disk = msg.Disk,
            Ts = msg.Ts, InstanceId = msg.InstanceId,
        };
        using var h = new HMACSHA256(Ha.Core.Support.HashCompat.Sha256HashData(Encoding.UTF8.GetBytes(Token)));
        var mac = h.ComputeHash(JsonSerializer.SerializeToUtf8Bytes(legacy));
        var prefix = new byte[8];
        Buffer.BlockCopy(mac, 0, prefix, 0, 8);
        return Ha.Core.Support.HexCompat.ToHexString(prefix);
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client!.LocalEndPoint!).Port;
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    private static async Task<string> CaptureJsonAsync(Action<int> sendToPort)
    {
        using var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)raw.Client!.LocalEndPoint!).Port;
        sendToPort(port);
        raw.Client.ReceiveTimeout = 5000;
        var ep = new IPEndPoint(IPAddress.Any, 0);
        var bytes = raw.Receive(ref ep);
        return Encoding.UTF8.GetString(bytes);
    }

    [Fact]
    public async Task 不提供扩展_报文与引入前一致_不含任何新字段()
    {
        await using var a = new HeartbeatChannel("NODE-A", "127.0.0.1", FreeUdpPort(), Token);
        var json = await CaptureJsonAsync(port => a.SendAsync("127.0.0.1", 1, 0, true, 7, sendPort: port).GetAwaiter().GetResult());
        foreach (var field in new[] { "ProtocolVersion", "EpochFloor", "Transition", "InMaintenance" })
            Assert.DoesNotContain($"\"{field}\"", json);
        var msg = HeartbeatMessage.TryDecode(Encoding.UTF8.GetBytes(json))!;
        Assert.Null(msg.ProtocolVersion);
        Assert.Null(msg.EpochFloor);
        Assert.Null(msg.Transition);
        Assert.Null(msg.InMaintenance);
        Assert.False(Ha.Net.HeartbeatProtocol.IsCurrent(msg));
        Assert.Equal(LegacyHmac(msg), msg.Hmac); // 旧版本节点能原样校验通过
    }

    [Fact]
    public async Task 提供扩展_新字段随报文携带_接收端读到并纳入校验码()
    {
        await using var a = new HeartbeatChannel("NODE-A", "127.0.0.1", FreeUdpPort(), Token);
        var json = await CaptureJsonAsync(port => a.SendAsync("127.0.0.1", 1, 0, true, 7, sendPort: port,
            extension: new HeartbeatExtension { EpochFloor = 42, Transition = "SwitchoverOut:s1", InMaintenance = true }).GetAwaiter().GetResult());
        Assert.Contains("\"ProtocolVersion\":1", json);
        Assert.Contains("\"EpochFloor\":42", json);
        Assert.Contains("\"Transition\":\"SwitchoverOut:s1\"", json);
        Assert.Contains("\"InMaintenance\":true", json);

        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", FreeUdpPort(), Token, null, "127.0.0.1");
        var received = new TaskCompletionSource<HeartbeatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.OnHeartbeat += (msg, _) => received.TrySetResult(msg);
        try
        {
            await a.SendAsync("127.0.0.1", 2, 0, false, 9, sendPort: b.Port,
                extension: new HeartbeatExtension { EpochFloor = 100, Transition = "SwitchoverIn:s2", InMaintenance = false });
            var msg = await TestWait.Within(received.Task, TimeSpan.FromSeconds(5), "扩展报文应被同版本节点接受");
            Assert.Equal(Ha.Net.HeartbeatProtocol.Version, msg.ProtocolVersion);
            Assert.Equal(100, msg.EpochFloor);
            Assert.Equal("SwitchoverIn:s2", msg.Transition);
            Assert.False(msg.InMaintenance ?? true);
            Assert.Equal(9, msg.Epoch);
            Assert.Equal(0, b.HmacRejectCount);
        }
        finally { await b.DisposeAsync(); }
    }

    [Fact]
    public async Task 旧格式的校验码不认扩展字段_所以发送侧必须先得知对端同版本()
    {
        await using var a = new HeartbeatChannel("NODE-A", "127.0.0.1", FreeUdpPort(), Token);
        var json = await CaptureJsonAsync(port => a.SendAsync("127.0.0.1", 1, 0, true, 7, sendPort: port,
            extension: new HeartbeatExtension { EpochFloor = 42 }).GetAwaiter().GetResult());
        var msg = HeartbeatMessage.TryDecode(Encoding.UTF8.GetBytes(json))!;
        // 固化约束：带扩展字段的报文过不了旧版本节点的校验（旧节点会拒收）——这正是引擎只在得知对端
        // 同协议版本后才提供扩展字段的原因
        Assert.NotEqual(LegacyHmac(msg), msg.Hmac);
    }

    /// <summary>在空闲端口上起服务端（端口被抢就换口）。返回服务端与实际端口。</summary>
    private static (TransferServer Server, int Port) StartServer(Func<string> token,
        Func<Task<string?>>? onTakeover = null, Func<Task<string?>>? onDemote = null,
        Func<string?, int, Task<string?>>? onSwitchover = null, Func<string?, Task<string?>>? onPromote = null,
        Func<string?, string?, ClusterConfig?>? onPair = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = FreeTcpPort();
            var candidate = new TransferServer(port, token, onTakeover, onDemote, onPair, null, null, onSwitchover, onPromote);
            try { candidate.Start(); return (candidate, port); }
            catch (InvalidOperationException) when (attempt < 3) { /* 端口被抢：换口 */ }
        }
    }

    [Fact]
    public async Task 对端信息端点_带协议版本_供对端得知本节点是否为新版本()
    {
        var (server, port) = StartServer(() => Token);
        await using var _ = server;
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("X-HotHA-Token", Token);
        using var resp = await http.GetAsync($"http://127.0.0.1:{port}/hotha/info");
        Assert.True(resp.IsSuccessStatusCode);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"protocolVersion\":" + Ha.Net.HeartbeatProtocol.Version, text);
        Assert.Contains("serverTimeUtc", text);
    }

    [Fact]
    public async Task 计划内切换端点_回调收到会话与预算_预算由本机上限把关()
    {
        string? seenSession = null;
        var seenBudget = -1;
        var promoteSession = "unset";
        var (server, port) = StartServer(() => Token,
            onSwitchover: (sid, budget) => { seenSession = sid; seenBudget = budget; return Task.FromResult<string?>("排空未完成"); },
            onPromote: sid => { promoteSession = sid; return Task.FromResult<string?>(null); });
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, Token);

        Assert.Equal("排空未完成", await client.PeerSwitchoverAsync("sess-42", int.MaxValue, CancellationToken.None));
        Assert.Equal("sess-42", seenSession);
        Assert.Equal(TransferServer.MaxSwitchoverBudgetMs, seenBudget); // 请求方申报多大的预算都不能让本机停服更久
        Assert.Null(await client.PeerPromoteAsync("sess-43", CancellationToken.None));
        Assert.Equal("sess-43", promoteSession);
    }

    [Fact]
    public async Task 计划内切换端点_未挂回调_返回501()
    {
        var (server, port) = StartServer(() => Token);
        await using var _ = server;
        using var raw = new HttpClient();
        raw.DefaultRequestHeaders.Add("X-HotHA-Token", Token);
        using var resp = await raw.PostAsync($"http://127.0.0.1:{port}/hotha/peer/switchover",
            new StringContent("{\"sessionId\":\"x\",\"budgetMs\":1000}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotImplemented, (HttpStatusCode)resp.StatusCode);
    }

    [Fact]
    public async Task 客户端_对端为旧版本没有新端点时_回退到旧端点_滚动升级不被404打断()
    {
        // 旧版本服务端：只有 /peer/takeover 与 /peer/demote
        var (server, port) = StartServer(() => Token,
            onTakeover: () => Task.FromResult<string?>("legacy-takeover"),
            onDemote: () => Task.FromResult<string?>("legacy-demote"));
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, Token);
        Assert.Equal("legacy-demote", await client.PeerSwitchoverAsync("sess", 5000, CancellationToken.None));
        Assert.Equal("legacy-takeover", await client.PeerPromoteAsync("sess", CancellationToken.None));
    }

    // ---------------- SEC-02：配对下发物的校验 ----------------

    private static ClusterConfig Grant() => new()
    {
        Name = "grant-cluster",
        PreferPrimary = false,
        Self = new NodeInfo { Name = "", PeerAddress = "192.0.2.9", LocalAddress = "192.0.2.10" }, // 占位：加入方随后用本机信息覆盖
        Peer = new NodeInfo { Name = "NODE-A", PeerAddress = "192.0.2.9" },
        Vip = new VipConfig { Ip = "192.0.2.50", PrefixLength = 24 },
        PairingToken = "grant-token-32-bytes-at-least!!!!!",
    };

    [Fact]
    public void 配对下发物校验_集群级字段非法被拒_占位的本机节点信息不拦()
    {
        Assert.Null(TransferClient.ValidateGrant(Grant()));

        var badVip = Grant();
        badVip.Vip.Ip = "";
        var reason = TransferClient.ValidateGrant(badVip);
        Assert.NotNull(reason);
        Assert.Contains("未通过校验", reason);
        Assert.Contains("虚拟 IP", reason);

        var badPort = Grant();
        badPort.Heartbeat.Port = 70000;
        Assert.Contains("心跳端口", TransferClient.ValidateGrant(badPort)!);

        var sameName = Grant();
        sameName.Self.Name = "NODE-A"; // 校验时本机名取自真实机器名，不会因为下发物里的占位名而误拦
        Assert.Null(TransferClient.ValidateGrant(sameName));
    }

    [Fact]
    public async Task 配对端到端_下发非法配置的主节点_加入方拒绝采纳并说明原因()
    {
        var pairing = new Ha.Core.Support.PairingService();
        var code = pairing.IssueCode();
        var bad = Grant();
        bad.Vip.Ip = "999.1.1.1";
        var (server, port) = StartServer(() => Token, onPair: (c, _) => pairing.TryConsume(c) ? bad : null);
        await using var _ = server;
        var (ok, cfg, err) = await TransferClient.JoinClusterAsync("127.0.0.1", port, code);
        Assert.False(ok);
        Assert.Null(cfg);
        Assert.Contains("未通过校验", err);

        var goodCode = pairing.IssueCode();
        var (good, port2) = StartServer(() => Token, onPair: (c, _) => pairing.TryConsume(c) ? Grant() : null);
        await using var __ = good;
        var (ok2, cfg2, err2) = await TransferClient.JoinClusterAsync("127.0.0.1", port2, goodCode);
        Assert.True(ok2, err2);
        Assert.Equal("", cfg2!.Self.Name); // 返回给调用方的仍是原样的下发物
    }
}
