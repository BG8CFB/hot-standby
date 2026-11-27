using System.Net;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 心跳通道回归（第一轮代码审查 NET-09 / NET-10 / NET-11 / NET-12 / NET-18 / SEC-06）：
///  - NET-11：两节点同名时对端心跳被当成「自己的环回包」丢弃——按报文里的通道实例标识区分自发包，并留痕提示改名；
///  - NET-09：校验被拒的原因必须经日志出口可见（发布版 Debug 被编译掉，原先一条都没有）且限频不刷屏；
///  - NET-10：发送失败不得静默——计数并首次留痕，之后限频；
///  - NET-12：监听地址/端口绑定失败的报错必须带地址、端口与 Win32 错误码；socket 失效后能自行重建；
///  - SEC-06：重放防护（Seq 严格递增 + 通道实例退役 + 首见实例的时间戳容差）。
/// 固定端口 25500-25519（独立段，避开既有类），挂 EnvSensitive 串行。
/// </summary>
[Collection("EnvSensitive")]
public class NetHeartbeatRegressTests
{
    /// <summary>等条件成立；返回是否在预算内成立。</summary>
    private static async Task<bool> UntilAsync(Func<bool> cond, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (cond()) return true;
            await Task.Delay(50);
        }
        return cond();
    }

    private static async Task DrainAsync(params HeartbeatChannel[] channels)
    {
        foreach (var ch in channels)
        {
            try { await ch.DisposeAsync(); } catch { /* 清理尽力而为 */ }
        }
    }

    // ========================= NET-11：同名节点 =========================

    /// <summary>两节点同名（克隆虚拟机未改名）：各自必须收到对方的心跳——自发包按报文里的通道实例标识识别，不是节点名；
    /// 同时必须留痕提示「节点名须唯一」（原先没有任何提示指向节点名重复）。</summary>
    [Fact]
    public async Task NET11_两节点同名_仍能互收心跳_并提示改名()
    {
        const int pa = 25500, pb = 25501;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("SAME-NODE", "127.0.0.1", pa, "tok-same", lines.Enqueue, "127.0.0.1");
        var b = new HeartbeatChannel("SAME-NODE", "127.0.0.1", pb, "tok-same", _ => { }, "127.0.0.1");
        var gotA = 0;
        var gotB = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref gotA);
        b.OnHeartbeat += (_, _) => Interlocked.Increment(ref gotB);
        try
        {
            await a.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: 1, sendPort: pb);
            await b.SendAsync("127.0.0.1", (int)NodeRole.Standby, 0, false, epoch: 2, sendPort: pa);
            await a.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: 1, sendPort: pb);
            await b.SendAsync("127.0.0.1", (int)NodeRole.Standby, 0, false, epoch: 2, sendPort: pa);

            Assert.True(await UntilAsync(() => Volatile.Read(ref gotA) >= 1 && Volatile.Read(ref gotB) >= 1, TimeSpan.FromSeconds(5)),
                $"同名节点互收失败：A 收到 {gotA}，B 收到 {gotB}（按节点名过滤会把对端当成自己的环回包）");
            Assert.Contains(lines, l => l.Contains("节点名") && l.Contains("相同"));
        }
        finally { await DrainAsync(a, b); }
    }

    /// <summary>自己的环回包（发往本通道自己的监听端口）仍然必须被过滤——按实例标识区分不得误伤该防线。</summary>
    [Fact]
    public async Task NET11_自发环回包_仍被过滤()
    {
        const int port = 25502;
        var ch = new HeartbeatChannel("NODE-X", "127.0.0.1", port, "tok-self", _ => { });
        var received = 0;
        ch.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        try
        {
            await ch.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: port);
            await ch.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: port);
            await Task.Delay(700);
            Assert.Equal(0, Volatile.Read(ref received));
        }
        finally { await DrainAsync(ch); }
    }

    // ========================= NET-09：拒收原因可见 =========================

    /// <summary>两节点 Token 不一致：HMAC 拒收必须经日志出口留痕并给出处置提示（配对失败最常见的结果），
    /// 且限频——连续多包被拒不得逐包刷屏。</summary>
    [Fact]
    public async Task NET09_Token不一致_Hmac拒收有日志与处置提示_且限频()
    {
        const int pa = 25503, pb = 25504;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", pa, "token-right", lines.Enqueue, "127.0.0.1");
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", pb, "token-wrong", _ => { });
        try
        {
            for (var i = 0; i < 6; i++)
            {
                await b.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: pa);
                await Task.Delay(100);
            }
            await Task.Delay(300);

            Assert.Equal(0, Volatile.Read(ref received));
            Assert.Equal(6, a.HmacRejectCount);
            var hints = lines.Where(l => l.Contains("Hmac", StringComparison.OrdinalIgnoreCase)
                                       || l.Contains("Token", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.NotEmpty(hints); // 修复前：校验值不符一条日志都没有，发布版无从判断「发不出」还是「收不到」
            Assert.Contains(hints, l => l.Contains("配对") || l.Contains("Token 不一致") || l.Contains("不一致"));
            // 限频：6 包只留 1 条（首次），不随包数线性增长
            Assert.True(hints.Count <= 2, $"拒收提示刷屏：6 包留了 {hints.Count} 条");
        }
        finally { await DrainAsync(a, b); }
    }

    /// <summary>来源地址不符的拒收：同样留痕并提示「部署变更请同步两端配置」，限频。</summary>
    [Fact]
    public async Task NET09_来源地址不符_拒收有日志且限频()
    {
        const int pa = 25505, pb = 25506;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", pa, "tok-src", lines.Enqueue, "10.9.9.9"); // 只信任 10.9.9.9
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", pb, "tok-src", _ => { });
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await b.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: pa);
                await Task.Delay(80);
            }
            await Task.Delay(300);
            Assert.Equal(5, a.SourceRejectCount);
            var src = lines.Where(l => l.Contains("来源")).ToList();
            Assert.NotEmpty(src);
            Assert.True(src.Count <= 2, $"来源拒收提示刷屏：5 包留了 {src.Count} 条");
        }
        finally { await DrainAsync(a, b); }
    }

    // ========================= NET-10：发送失败不得静默 =========================

    /// <summary>向地址族不匹配的目标持续发送（每次必然失败）：首次失败留痕并计数，之后限频不刷屏。</summary>
    [Fact]
    public async Task NET10_发送持续失败_首次留痕并计数_限频不刷屏()
    {
        const int port = 25507;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ch = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-send", lines.Enqueue);
        try
        {
            // IPv6 字面量喂给 IPv4 socket：地址族不匹配，SendTo 每次必然抛 SocketException（不依赖路由环境）
            ch.StartSender("::1", port, 100, () => new HeartbeatSampleValue(1, 0, false, 1));

            var logged = await UntilAsync(() => lines.Any(l => l.Contains("发送失败")), TimeSpan.FromSeconds(5));
            Assert.True(logged, "发送持续失败 5s 内日志出口没有任何记录——失败被静默吞掉");
            await Task.Delay(1500); // 再跑约 15 个周期

            var sendLogs = lines.Where(l => l.Contains("发送失败")).ToList();
            Assert.True(sendLogs.Count == 1, $"限频失效：1.5s 内约 15 次失败留了 {sendLogs.Count} 条");
            Assert.Contains("25507", sendLogs[0]); // 带目标端口：能定位是哪条链路
            Assert.True(ch.SendErrorCount >= 5, $"发送失败未计数（{ch.SendErrorCount}）——运维无法区分「发不出去」与「收不到」");
            Assert.Contains("25507", ch.LastSendError);
        }
        finally { await DrainAsync(ch); }
    }

    /// <summary>正常路径不受影响：发送成功不产生失败日志。</summary>
    [Fact]
    public async Task NET10_发送成功_不产生失败日志()
    {
        const int pa = 25508, pb = 25509;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", pa, "tok-ok", lines.Enqueue);
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", pb, "tok-ok", _ => { });
        try
        {
            await a.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: pb);
            await Task.Delay(300);
            Assert.DoesNotContain(lines, l => l.Contains("失败"));
        }
        finally { await DrainAsync(a, b); }
    }

    // ========================= NET-12：绑定失败带上下文 =========================

    /// <summary>监听地址不是本机地址（10049）：报错必须含地址、端口与 Win32 错误码，并保留原始异常。</summary>
    [Fact]
    public void NET12_监听地址不在本机_报错含地址端口与错误码()
    {
        var ex = Assert.Throws<HeartbeatBindException>(() => new HeartbeatChannel("NODE-A", "192.0.2.77", 25510, "tok-bind"));
        Assert.Contains("192.0.2.77", ex.Message);
        Assert.Contains("25510", ex.Message);
        Assert.Contains("10049", ex.Message);
        Assert.Contains("不在本机", ex.Message); // 处置提示
        Assert.Equal(10049, ex.NativeErrorCode);
        Assert.Equal("192.0.2.77", ex.Address);
        Assert.Equal(25510, ex.Port);
        Assert.IsType<SocketException>(ex.InnerException);
    }

    /// <summary>监听端口被占用（10048）：报错含端口、错误码与「占用」提示。</summary>
    [Fact]
    public void NET12_端口被占用_报错含端口错误码与占用提示()
    {
        using var occupant = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 25511));
        var ex = Assert.Throws<HeartbeatBindException>(() => new HeartbeatChannel("NODE-A", "127.0.0.1", 25511, "tok-bind"));
        Assert.Contains("25511", ex.Message);
        Assert.Contains("10048", ex.Message);
        Assert.Contains("占用", ex.Message);
        Assert.Equal(10048, ex.NativeErrorCode);
        Assert.IsType<SocketException>(ex.InnerException);
    }

    // ========================= SEC-06：重放防护 =========================

    /// <summary>伪造合法心跳的测试工具：按通道同一算法计算 HMAC（密钥=SHA256(token)，截前 8 字节 hex 大写），
    /// 从一个随机源端口发出——充当链路上的「抓包重放者」。</summary>
    private sealed class Forger : IDisposable
    {
        private readonly UdpClient _udp = new();
        private readonly byte[] _key;

        public Forger(string token) => _key = HashCompat.Sha256HashData(Encoding.UTF8.GetBytes(token));

        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

        public Task SendAsync(int targetPort, HeartbeatMessage msg)
        {
            byte[] mac;
            using (var h = new System.Security.Cryptography.HMACSHA256(_key))
                mac = h.ComputeHash(HeartbeatMessage.Encode(msg with { Hmac = null }));
            var signed = msg with { Hmac = HexCompat.ToHexString(mac.Take(8).ToArray()) };
            var bytes = HeartbeatMessage.Encode(signed);
            return _udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, targetPort));
        }

        public void Dispose() => _udp.Dispose();
    }

    private static HeartbeatMessage Beat(string instance, long seq, long ts, string node = "PEER") => new()
    {
        Node = node, Role = 1, Health = 0, VipHeld = true, Epoch = 3, Seq = seq, InstanceId = instance, Ts = ts
    };

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static long MsAt(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds();

    private static long MsFromNow(TimeSpan offset) => NowMs + (long)offset.TotalMilliseconds;

    private static async Task<bool> WaitCountAsync(Func<long> counter, long expected, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (counter() >= expected) return true;
            await Task.Delay(30);
        }
        return counter() >= expected;
    }

    /// <summary>同一份合法报文重放（录下主节点心跳、主节点宕机后 1Hz 重放）：Seq 不大于已收到的最大值，一律丢弃并计数。</summary>
    [Fact]
    public async Task SEC06_重复与重放包被拒_Seq必须严格递增()
    {
        const int port = 25512;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-replay", log.Enqueue);
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        using var forger = new Forger("tok-replay");
        try
        {
            await forger.SendAsync(port, Beat("INST-1", 1, NowMs));
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 1, TimeSpan.FromSeconds(5)), "首包应被接受");

            await forger.SendAsync(port, Beat("INST-1", 1, NowMs)); // 原样重放
            await forger.SendAsync(port, Beat("INST-1", 1, NowMs));
            await forger.SendAsync(port, Beat("INST-1", 2, NowMs)); // 下一包
            await forger.SendAsync(port, Beat("INST-1", 2, NowMs)); // 再重放
            await forger.SendAsync(port, Beat("INST-1", 1, NowMs)); // 更旧的包（乱序/重放）

            await Task.Delay(500);
            Assert.Equal(2, Volatile.Read(ref received));           // 只接受了 Seq 1 与 2
            Assert.Equal(4, a.ReplayRejectCount);
            Assert.Contains(log, l => l.Contains("重放"));
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>对端重启：新实例标识 + 新鲜时间戳 → 接受；对端重启前抓的包（旧实例）此后一律拒绝。</summary>
    [Fact]
    public async Task SEC06_对端重启_新实例接受_旧实例退役后拒绝()
    {
        const int port = 25513;
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-restart", _ => { });
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        using var forger = new Forger("tok-restart");
        try
        {
            await forger.SendAsync(port, Beat("OLD-INST", 7, NowMs));
            await forger.SendAsync(port, Beat("OLD-INST", 8, NowMs));
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 2, TimeSpan.FromSeconds(5)));

            await forger.SendAsync(port, Beat("NEW-INST", 1, NowMs)); // 对端重启后的第一包：Seq 从 1 重新计数
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 3, TimeSpan.FromSeconds(5)),
                "对端重启后 Seq 重新计数的心跳被拒——会把重启的对端误判为死亡");

            await forger.SendAsync(port, Beat("OLD-INST", 9, NowMs)); // 重启前的抓包重放
            await Task.Delay(400);
            Assert.Equal(3, Volatile.Read(ref received));
            Assert.Equal(1, a.RetiredRejectCount);
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>首次见到某实例时报文时间戳已过期（一小时前的抓包重放）：拒绝并提示检查时间同步。</summary>
    [Fact]
    public async Task SEC06_陈旧抓包首次出现_时间戳超出容差被拒()
    {
        const int port = 25514;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-stale", log.Enqueue);
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        using var forger = new Forger("tok-stale");
        try
        {
            await forger.SendAsync(port, Beat("CAPTURED", 1, MsFromNow(-TimeSpan.FromHours(1))));
            await Task.Delay(500);
            Assert.Equal(0, Volatile.Read(ref received));
            Assert.Equal(1, a.StaleRejectCount);
            Assert.Contains(log, l => l.Contains("时间戳") && l.Contains("w32tm"));
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>时钟略偏的对端（偏差在容差内）不受影响；在用链路的后续报文只看 Seq，不看时钟（对端中途被 NTP 拨钟不会掉线）。</summary>
    [Fact]
    public async Task SEC06_时钟略偏在容差内_照常接受()
    {
        const int port = 25515;
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-skew", _ => { });
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        using var forger = new Forger("tok-skew");
        try
        {
            await forger.SendAsync(port, Beat("SKEWED", 1, MsFromNow(-TimeSpan.FromMinutes(2))));
            await forger.SendAsync(port, Beat("SKEWED", 2, MsFromNow(TimeSpan.FromMinutes(9)))); // 容差内的漂移
            await forger.SendAsync(port, Beat("SKEWED", 3, MsFromNow(-TimeSpan.FromHours(3))));     // 在用实例：发送方时钟被回拨 3 小时
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 3, TimeSpan.FromSeconds(5)),
                "在用链路因发送方时钟变动被判为过期——会产生假故障切换");
            Assert.Equal(0, a.StaleRejectCount);
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>旧版对端不带时间戳/实例标识：接受（版本混布期不致于判死），计数并留痕提示升级。</summary>
    [Fact]
    public async Task SEC06_旧版对端报文_接受并计数()
    {
        const int port = 25516;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", port, "tok-legacy", log.Enqueue);
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        using var forger = new Forger("tok-legacy");
        try
        {
            await forger.SendAsync(port, new HeartbeatMessage { Node = "OLD-PEER", Role = 1, Health = 0, VipHeld = false, Epoch = 1, Seq = 1 });
            await forger.SendAsync(port, new HeartbeatMessage { Node = "OLD-PEER", Role = 1, Health = 0, VipHeld = false, Epoch = 1, Seq = 1 }); // 旧版无重放防护：无法识别重复
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 2, TimeSpan.FromSeconds(5)));
            Assert.Equal(2, a.LegacyAcceptCount);
            Assert.Contains(log, l => l.Contains("旧版本"));
        }
        finally { await DrainAsync(a); }
    }

    /// <summary>重放判定纯函数（状态机逐分支）。</summary>
    [Fact]
    public void SEC06_DecideReplay_判定表()
    {
        var now = new DateTime(2026, 11, 26, 4, 0, 0, DateTimeKind.Utc);
        var skew = TimeSpan.FromMinutes(10);
        var live = new HeartbeatChannel.PeerReplayState { InstanceId = "I1", LastSeq = 10 };

        Assert.Equal(HeartbeatAccept.Accept, HeartbeatChannel.DecideReplay(live, Array.Empty<string>(), Beat("I1", 11, 1), now, skew));
        Assert.Equal(HeartbeatAccept.RejectReplay, HeartbeatChannel.DecideReplay(live, Array.Empty<string>(), Beat("I1", 10, 1), now, skew));
        Assert.Equal(HeartbeatAccept.RejectReplay, HeartbeatChannel.DecideReplay(live, Array.Empty<string>(), Beat("I1", 5, 1), now, skew));
        Assert.Equal(HeartbeatAccept.RejectRetired, HeartbeatChannel.DecideReplay(live, new[] { "I0" }, Beat("I0", 99, 1), now, skew));
        Assert.Equal(HeartbeatAccept.Accept, HeartbeatChannel.DecideReplay(live, new[] { "I0" }, Beat("I2", 1, MsAt(now)), now, skew));
        Assert.Equal(HeartbeatAccept.Accept, HeartbeatChannel.DecideReplay(null, new[] { "I0" }, Beat("I9", 1, MsAt(now)), now, skew));
        Assert.Equal(HeartbeatAccept.RejectStale, HeartbeatChannel.DecideReplay(null, Array.Empty<string>(), Beat("I9", 1, MsAt(now.AddMinutes(-11))), now, skew));
        Assert.Equal(HeartbeatAccept.RejectStale, HeartbeatChannel.DecideReplay(null, Array.Empty<string>(), Beat("I9", 1, MsAt(now.AddHours(5))), now, skew));
        Assert.Equal(HeartbeatAccept.AcceptLegacy, HeartbeatChannel.DecideReplay(live, Array.Empty<string>(),
            new HeartbeatMessage { Node = "P", Seq = 1 }, now, skew));
    }

    // ========================= NET-12：socket 失效后自愈 =========================

    /// <summary>本机监听地址被改动后 socket 失效：接收线程按原端点重建，心跳恢复收发（原先只能等引擎重启）。</summary>
    [Fact]
    public async Task NET12_socket失效_自动重建并恢复收发()
    {
        const int pa = 25517, pb = 25518;
        var a = new HeartbeatChannel("NODE-A", "127.0.0.1", pa, "tok-heal", _ => { });
        var b = new HeartbeatChannel("NODE-B", "127.0.0.1", pb, "tok-heal", _ => { });
        var received = 0;
        a.OnHeartbeat += (_, _) => Interlocked.Increment(ref received);
        try
        {
            await b.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: pa);
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 1, TimeSpan.FromSeconds(5)), "基线送达失败");

            a.InvalidateSocketForTest(); // 模拟网卡地址变更导致 socket 失效
            Assert.True(await WaitCountAsync(() => a.SocketRebuildCount, 1, TimeSpan.FromSeconds(5)), "socket 未被重建");

            await Task.Delay(200);
            await b.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: pa);
            await b.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: pa);
            Assert.True(await WaitCountAsync(() => Volatile.Read(ref received), 2, TimeSpan.FromSeconds(5)), "重建后收不到心跳");
        }
        finally { await DrainAsync(a, b); }
    }

    [Fact]
    public void NET18_IPv6监听地址_明确提示仅支持IPv4()
    {
        var ex = Assert.Throws<NotSupportedException>(() => new HeartbeatChannel("NODE-A", "::1", 25519, "tok-v6"));
        Assert.Contains("IPv6", ex.Message);
    }

    /// <summary>配置的对端地址无法解析为 IP：来源白名单不能静默失效，必须留痕。</summary>
    [Fact]
    public async Task NET12_对端地址无法解析_白名单未启用并留痕()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ch = new HeartbeatChannel("NODE-A", "127.0.0.1", 25519, "tok-peer", lines.Enqueue, "not-an-ip");
        try
        {
            Assert.Contains(lines, l => l.Contains("来源白名单未启用"));
        }
        finally { await DrainAsync(ch); }
    }
}
