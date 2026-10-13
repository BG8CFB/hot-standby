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
        var tcs = new TaskCompletionSource();

        chA.OnHeartbeat += (m, _) => { gotAtA = m; if (gotAtB is not null) tcs.TrySetResult(); };
        chB.OnHeartbeat += (m, _) => { gotAtB = m; if (gotAtA is not null) tcs.TrySetResult(); };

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
        var tcs = new TaskCompletionSource();
        chA.OnHeartbeat += (m, _) => { got = m; tcs.TrySetResult(); };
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
}
