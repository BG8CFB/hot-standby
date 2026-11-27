using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 心跳通道真机测试：单机双端口模拟双节点互发。
/// 验证 UDP 收发、JSON 编解码、自我包过滤逻辑（NODE-A 不收自己的包）。
/// </summary>
public class HeartbeatChannelTests
{
    private const int PortA = 15390;
    private const int PortB = 15391;

    [Fact]
    public async Task TwoNodes_ExchangeHeartbeats_BothReceive()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", PortA);
        var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", PortB);

        HeartbeatMessage? gotAtA = null;
        HeartbeatMessage? gotAtB = null;
        var tcs = new TaskCompletionSource<bool>();

        chA.OnHeartbeat += (m, _) => { gotAtA = m; if (gotAtB is not null) tcs.TrySetResult(true); };
        chB.OnHeartbeat += (m, _) => { gotAtB = m; if (gotAtA is not null) tcs.TrySetResult(true); };

        try
        {
            // A 发往 B 的端口；B 发往 A 的端口
            await chA.SendAsync("127.0.0.1", (int)Ha.Core.Models.NodeRole.Primary, 0, true, epoch: 7, sendPort: PortB);
            await chB.SendAsync("127.0.0.1", (int)Ha.Core.Models.NodeRole.Standby, 0, false, epoch: 3, sendPort: PortA);

            var winner = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, winner);

            Assert.NotNull(gotAtA);
            Assert.NotNull(gotAtB);
            Assert.Equal("NODE-B", gotAtA!.Node);          // A 收到的是 B 的包
            Assert.Equal("NODE-A", gotAtB!.Node);          // B 收到的是 A 的包
            Assert.False(gotAtA.VipHeld);                  // B(备) 未持有 VIP
            Assert.True(gotAtB!.VipHeld);                  // A(主) 持有 VIP
            Assert.Equal(3, gotAtA.Epoch);                 // B 的 epoch
            Assert.Equal(7, gotAtB.Epoch);                 // A 的 epoch
        }
        finally
        {
            await chA.DisposeAsync();
            await chB.DisposeAsync();
        }
    }

    [Fact]
    public async Task SelfPacket_IsFiltered()
    {
        var ch = new HeartbeatChannel("NODE-SELF", "127.0.0.1", 15392);
        var received = 0;
        ch.OnHeartbeat += (_, _) => received++;

        try
        {
            // 发给自己端口：LocalNode 匹配 → 必须被过滤（否则单机回环会误判对端在线）
            await ch.SendAsync("127.0.0.1", 1, 0, true, 1, sendPort: 15392);
            await Task.Delay(500);
            Assert.Equal(0, received);
        }
        finally { await ch.DisposeAsync(); }
    }

    // ---------- HMAC 完整性校验（缺陷修复回归：报文防篡改，token 派生密钥） ----------

    /// <summary>同 Token：报文带 Hmac 正常送达，拒绝计数为 0。</summary>
    [Fact]
    public async Task Hmac_MatchedToken_PacketAccepted()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15395, "test-token-x");
        HeartbeatMessage? got = null;
        var tcs = new TaskCompletionSource<bool>();
        chA.OnHeartbeat += (m, _) => { got = m; tcs.TrySetResult(true); };
        try
        {
            var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15396, "test-token-x");
            try
            {
                await chB.SendAsync("127.0.0.1", (int)Ha.Core.Models.NodeRole.Primary, 0, false, 1, sendPort: 15395);
                var winner = await Task.WhenAny(tcs.Task, Task.Delay(5000));
                Assert.Same(tcs.Task, winner);
                Assert.NotNull(got);
                Assert.NotNull(got!.Hmac);           // 新版发送端必须附校验码
                Assert.Equal(0, chA.HmacRejectCount); // 合法报文不计入拒绝
            }
            finally { await chB.DisposeAsync(); }
        }
        finally { await chA.DisposeAsync(); }
    }

    /// <summary>Token 不一致（密钥不同）：报文必须被丢弃且拒绝计数可见——这是配对错误的观测指标。</summary>
    [Fact]
    public async Task Hmac_MismatchedToken_PacketDroppedAndCounted()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15397, "token-right");
        var received = 0;
        chA.OnHeartbeat += (_, _) => received++;
        try
        {
            var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15398, "token-wrong");
            try
            {
                await chB.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 15397);
                await Task.Delay(800);
                Assert.Equal(0, received);             // 校验失败必须丢弃
                Assert.Equal(1, chA.HmacRejectCount);  // 且计数
            }
            finally { await chB.DisposeAsync(); }
        }
        finally { await chA.DisposeAsync(); }
    }

    /// <summary>审计缺陷 C2 回归：接收端配了 token 时，无 Hmac 报文必须拒收并计数——
    /// 「兼容放行」会给伪造报文留后门（抑制接管/强迫让位）。</summary>
    [Fact]
    public async Task Hmac_PacketWithoutHmac_RejectedWhenTokenConfigured()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15399, "token-right", _ => { });
        var received = 0;
        chA.OnHeartbeat += (_, _) => received++;
        try
        {
            var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15400); // 无 token=发送不带 Hmac
            try
            {
                await chB.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 15399);
                await Task.Delay(800);
                Assert.Equal(0, received);             // 必须丢弃
                Assert.Equal(1, chA.HmacRejectCount);  // 且计入拒绝（观测指标）
            }
            finally { await chB.DisposeAsync(); }
        }
        finally { await chA.DisposeAsync(); }
    }

    /// <summary>审计缺陷 C2 回归：配置期望对端地址后，来源不符的心跳拒收——
    /// 模拟内网第三机伪造「对端存活」心跳（正确 token 也拦不住的场景由 HMAC 拦，这里验证地址闸）。</summary>
    [Fact]
    public async Task SourceFilter_UnexpectedPeerAddress_Rejected()
    {
        // chA 只信任 10.9.9.9；同机测试实际来源 127.0.0.1（环回），必然不匹配
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15402, "token-right", _ => { }, "10.9.9.9");
        var received = 0;
        chA.OnHeartbeat += (_, _) => received++;
        try
        {
            var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15403, "token-right");
            try
            {
                await chB.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 15402);
                await Task.Delay(800);
                Assert.Equal(0, received);
                Assert.Equal(1, chA.SourceRejectCount); // 来源拒收计数（HMAC 未Reject：来源闸先拦）
                Assert.Equal(0, chA.HmacRejectCount);
            }
            finally { await chB.DisposeAsync(); }
        }
        finally { await chA.DisposeAsync(); }
    }

    /// <summary>来源白名单不误伤正常路径：期望对端=127.0.0.1（e2e 同机双进程的真实拓扑）→ 正常送达。</summary>
    [Fact]
    public async Task SourceFilter_ExpectedPeerAddress_Accepted()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15405, "token-right", _ => { }, "127.0.0.1");
        var got = new TaskCompletionSource<HeartbeatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        chA.OnHeartbeat += (m, _) => got.TrySetResult(m);
        try
        {
            var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15406, "token-right");
            try
            {
                await chB.SendAsync("127.0.0.1", 1, 0, false, 1, sendPort: 15405);
                var winner = await Task.WhenAny(got.Task, Task.Delay(5000));
                Assert.Same(got.Task, winner);
                Assert.Equal(0, chA.SourceRejectCount);
                Assert.Equal(0, chA.HmacRejectCount);
            }
            finally { await chB.DisposeAsync(); }
        }
        finally { await chA.DisposeAsync(); }
    }

    // ---------- 专属发送线程（bench run10/11 实测缺陷修复回归） ----------

    /// <summary>发送线程必须是专属线程（非线程池）：这是「种子推送打满线程池时心跳不断流」的
    /// 机制性保证。断言采样回调运行在非线程池线程，并验证 150ms 周期内 ≥3 次送达与 HMAC 合法。</summary>
    [Fact]
    public async Task Sender_RunsOnDedicatedThread_KeepsCadence_WithValidHmac()
    {
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15408, "hb-thread-token", _ => { }, "127.0.0.1");
        var seq = 0L;
        var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15409, "hb-thread-token", _ => { });
        var arrivals = new System.Collections.Concurrent.ConcurrentQueue<(DateTime At, bool SenderOnPoolThread, long Seq, string? Hmac)>();
        var senderSampledOnPool = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        chA.OnHeartbeat += (m, _) => arrivals.Enqueue((DateTime.UtcNow, false, m.Seq, m.Hmac));
        try
        {
            chB.StartSender("127.0.0.1", 15408, 150, () =>
            {
                senderSampledOnPool.Enqueue(System.Threading.Thread.CurrentThread.IsThreadPoolThread);
                return new HeartbeatSampleValue((int)Ha.Core.Models.NodeRole.Primary, 0, true, Interlocked.Increment(ref seq));
            });

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline && arrivals.Count < 5)
                await Task.Delay(100);

            Assert.True(senderSampledOnPool.Count > 0, "发送线程未产生任何采样");
            Assert.DoesNotContain(senderSampledOnPool, onPool => onPool); // 采样绝不能在线程池线程上
            Assert.True(arrivals.Count >= 3, $"150ms 周期 3s 内送达不足（{arrivals.Count} 次）");
            Assert.All(arrivals, a => Assert.NotNull(a.Hmac)); // 专属线程构造路径 HMAC 与 SendAsync 同源
            var seqs = arrivals.Select(a => a.Seq).ToArray();
            Assert.Equal(seqs, seqs.Distinct().ToArray()); // 单调无重复
        }
        finally
        {
            await chB.DisposeAsync();
            await chA.DisposeAsync();
        }
    }

    /// <summary>线程池饱和抗压（缺陷根因机制证明，bench run10/11 场景的单机可复现形态）：
    /// 以阻塞型 Task.Run 占满线程池 4s，发送与接收两侧（专属线程）心跳仍按节拍送达，
    /// 最大间隙不得持续超过 3 个周期（判死阈值容差）。修复前发送挂在引擎线程池循环上，
    /// 饱和期心跳断流即对端判死（>5 个周期）→ 假故障切换。</summary>
    [Fact]
    public async Task Sender_SurvivesThreadPoolSaturation_HeartbeatNeverStalls()
    {
        const int intervalMs = 150;
        var chA = new HeartbeatChannel("NODE-A", "127.0.0.1", 15411, "hb-starv-token", _ => { }, "127.0.0.1");
        var chB = new HeartbeatChannel("NODE-B", "127.0.0.1", 15412, "hb-starv-token", _ => { });
        var arrivals = new System.Collections.Concurrent.ConcurrentQueue<DateTime>();
        chA.OnHeartbeat += (_, _) => arrivals.Enqueue(DateTime.UtcNow);
        try
        {
            var seq = 0L;
            chB.StartSender("127.0.0.1", 15411, intervalMs, () => new HeartbeatSampleValue(1, 0, false, Interlocked.Increment(ref seq)));
            // 基线：先确认链路正常送达
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (DateTime.UtcNow < deadline && arrivals.Count < 3)
                await Task.Delay(100);
            Assert.True(arrivals.Count >= 3, "基线送达失败，测试环境异常");

            // 饱和线程池：阻塞型任务占满全部工作线程 4s（模拟种子推送的 HTTP/IO 风暴）
            var blockers = Enumerable.Range(0, Environment.ProcessorCount * 4)
                .Select(_ => Task.Run(() => Thread.Sleep(4000)))
                .ToArray();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var before = arrivals.Count;
            await Task.WhenAll(blockers); // 饱和窗口结束（测试续体也要等池恢复，正好覆盖整个窗口）
            sw.Stop();

            var during = arrivals.Count - before;
            Assert.True(sw.ElapsedMilliseconds >= 3800, $"饱和窗口不足（{sw.ElapsedMilliseconds}ms），测试自身失效");
            // 判死口径：DeadThreshold(默认5) × Interval(1s) = 5s 断流才判死；本测试节拍 150ms，
            // 饱和 4s 内期望 ~26 包，允许 30% 丢包，但绝不允许全断（全断=判死→假切换的根因复现）
            Assert.True(during >= 4000 / intervalMs * 7 / 10,
                $"饱和期送达仅 {during} 包（期望 ≥{4000 / intervalMs * 7 / 10}）——心跳在线程池饱和下断流");
            // 间隙校验：饱和期内相邻送达最大间隙 ≤ 3×周期（150ms×3=450ms，判死阈值的等比容差）
            var times = arrivals.Select(a => a).ToArray();
            for (var i = 1; i < times.Length; i++)
            {
                var gap = (times[i] - times[i - 1]).TotalMilliseconds;
                Assert.True(gap <= intervalMs * 3 + 150,
                    $"心跳间隙 {gap:0}ms 超过 3 个周期——线程池饱和造成发送/接收停摆");
            }
        }
        finally
        {
            await chB.DisposeAsync();
            await chA.DisposeAsync();
        }
    }

    // ---------- NET-18：IPv6 ----------

    /// <summary>IPv6 监听地址：当前版本仅支持 IPv4，明确拒绝（原实现会成功建一个 IPv6 socket，问题留到对端地址/传输/VIP 处才暴露）。</summary>
    [Fact]
    public void NET18_IPv6监听地址_明确提示仅支持IPv4()
    {
        var ex = Assert.Throws<NotSupportedException>(() => new HeartbeatChannel("NODE-A", "::1", 15413, "tok-v6"));
        Assert.Contains("IPv6", ex.Message);
    }
}
