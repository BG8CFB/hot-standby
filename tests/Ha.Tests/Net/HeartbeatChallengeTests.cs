using System.Net;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 心跳身份质询（第二轮代码审核 CORE2-02）：两机时钟偏差超过重放容差（10 分钟）时，新通道实例的报文全被判为
/// 「陈旧」而拒收——任一侧通道重启（服务重启、引擎热重载）后双方互判死亡，集群无法切换。
/// 现在超差的新实例先拒收并发出身份质询，对端用集群密钥回应后即被接受：时钟差多大都能恢复；
/// 而没有密钥的重放设备回应不了，照样被拒。固定 UDP 端口，挂 EnvSensitive 串行执行。
/// </summary>
[Collection("EnvSensitive")]
public sealed class HeartbeatChallengeTests
{
    private const int PortA = 25650;
    private const int PortB = 25651;
    private const int PortC = 25652;

    private static HeartbeatExtension? CurrentProtocol() => new();

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline && !condition()) await Task.Delay(50);
        return condition();
    }

    private static async Task DrainAsync(params HeartbeatChannel[] channels)
    {
        foreach (var ch in channels)
        {
            try { await ch.DisposeAsync(); } catch { /* 清理尽力而为 */ }
        }
    }

    [Fact]
    public async Task 对端时钟慢十一分钟_仍在运行_经身份质询后双向恢复心跳()
    {
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", PortA, "tok-skew-11", _ => { });
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", PortB, "tok-skew-11", _ => { });
        b.ClockOverrideForTest = () => DateTime.UtcNow - TimeSpan.FromMinutes(11);
        var recvA = 0;
        var recvB = 0;
        a.OnHeartbeat += (m, _) => { if (m.Node == "NODE-B") Interlocked.Increment(ref recvA); };
        b.OnHeartbeat += (m, _) => { if (m.Node == "NODE-A") Interlocked.Increment(ref recvB); };
        a.ExtensionProvider = CurrentProtocol;
        b.ExtensionProvider = CurrentProtocol;
        try
        {
            a.StartSender("127.0.0.1", PortB, 100, () => new HeartbeatSampleValue(1, 0, true, 1));
            b.StartSender("127.0.0.1", PortA, 100, () => new HeartbeatSampleValue(2, 0, false, 1));

            // 双向都要恢复：A 看见的 B 慢 11 分钟，B 看见的 A 快 11 分钟——两侧都得经过一次质询
            Assert.True(await WaitAsync(() => Volatile.Read(ref recvA) >= 3 && Volatile.Read(ref recvB) >= 3, TimeSpan.FromSeconds(20)),
                $"心跳未恢复：A 收到 B {Volatile.Read(ref recvA)} 包、B 收到 A {Volatile.Read(ref recvB)} 包");
            Assert.Equal(1, a.ChallengeAcceptCount);
            Assert.Equal(1, b.ChallengeAcceptCount);
            Assert.True(a.StaleRejectCount >= 1, "质询成立之前，超差的新实例必须先被拒收（不能无条件放行超差报文）");
        }
        finally { await DrainAsync(a, b); }
    }

    /// <summary>修复之前的对称现象：双方都在运行，仅因时钟偏差而互判死亡——固定为回归基线（把质询关掉即复现）。
    /// 质询依赖 HMAC 密钥；不配 Token 的通道不具备条件，必须维持「拒收」而不是放行。</summary>
    [Fact]
    public async Task 未配置Token的通道_无密钥可回应_超差报文维持拒收()
    {
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", PortA, null, _ => { });
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", PortB, null, _ => { });
        b.ClockOverrideForTest = () => DateTime.UtcNow - TimeSpan.FromMinutes(11);
        var recvA = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref recvA);
        a.ExtensionProvider = CurrentProtocol;
        b.ExtensionProvider = CurrentProtocol;
        try
        {
            b.StartSender("127.0.0.1", PortA, 100, () => new HeartbeatSampleValue(2, 0, false, 1));
            await Task.Delay(2500);
            Assert.Equal(0, Volatile.Read(ref recvA));
            Assert.Equal(0, a.ChallengeAcceptCount);
            Assert.True(a.StaleRejectCount >= 1);
        }
        finally { await DrainAsync(a, b); }
    }

    /// <summary>抓包重放：报文带合法校验码（过去抓到的真报文），但发出方不是在运行的节点——回应不了质询。
    /// 反复发送、变化 Seq 都没用。这是质询机制相对于「直接放宽时间容差」的安全意义所在。</summary>
    [Fact]
    public async Task 旧抓包重放_校验码合法_回应不了质询_始终被拒()
    {
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", PortA, "tok-replay", _ => { });
        var recv = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref recv);
        using var raw = new UdpClient();
        try
        {
            var key = HashCompat.Sha256HashData(Encoding.UTF8.GetBytes("tok-replay"));
            var capturedAt = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
            for (var i = 1; i <= 6; i++)
            {
                // 每一包都「合法」：带协议版本、实例标识、递增 Seq、正确 HMAC；只是时间戳是一小时前的
                var msg = new HeartbeatMessage
                {
                    Node = "CAPTURED-PEER", Role = 1, Health = 0, VipHeld = true, Epoch = 3, Seq = i,
                    InstanceId = "CAPTURED-INST", Ts = capturedAt + i * 1000, ProtocolVersion = HeartbeatProtocol.Version,
                };
                byte[] mac;
                using (var h = new System.Security.Cryptography.HMACSHA256(key))
                    mac = h.ComputeHash(HeartbeatMessage.Encode(msg with { Hmac = null }));
                var bytes = HeartbeatMessage.Encode(msg with { Hmac = HexCompat.ToHexString(mac.Take(8).ToArray()) });
                raw.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, PortA));
                await Task.Delay(150);
            }
            await Task.Delay(600);
            Assert.Equal(0, Volatile.Read(ref recv));
            Assert.Equal(0, a.ChallengeAcceptCount);
            Assert.Equal(6, a.StaleRejectCount); // 每一包都被拒，且都按「陈旧」计数
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>回应由「随机数 + 回应方实例标识 + 集群密钥」共同决定：换质询、换实例、换密钥都对不上。</summary>
    [Fact]
    public void ComputeEcho_由随机数_实例标识_密钥共同决定()
    {
        var a = new HeartbeatChannel("A", "127.0.0.1", PortA, "tok-echo", _ => { });
        var sameKey = new HeartbeatChannel("B", "127.0.0.1", PortB, "tok-echo", _ => { });
        var otherKey = new HeartbeatChannel("C", "127.0.0.1", PortC, "tok-echo-2", _ => { });
        try
        {
            var expected = a.ComputeEcho("nonce-1", "INST-1");
            Assert.Equal(expected, sameKey.ComputeEcho("nonce-1", "INST-1"));     // 同密钥、同随机数、同实例：相等
            Assert.Matches("^[0-9A-F]{16}$|^[0-9a-f]{16}$", expected);              // 截前 8 字节的 hex
            Assert.NotEqual(expected, a.ComputeEcho("nonce-1", "INST-2"));         // 回应绑定实例标识：别人的实例冒用不了
            Assert.NotEqual(expected, a.ComputeEcho("nonce-2", "INST-1"));         // 回应绑定随机数：旧回应重用不了
            Assert.NotEqual(expected, otherKey.ComputeEcho("nonce-1", "INST-1"));  // 回应需要集群密钥
        }
        finally { DrainAsync(a, sameKey, otherKey).GetAwaiter().GetResult(); }
    }
}
