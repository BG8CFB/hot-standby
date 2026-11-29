using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 传输通道的对端失联防护回归（R3N-02，P1）：此前 TransferClient 的全部请求都没有单请求超时、也不开 TCP keepalive——
/// 对端在请求中途崩溃（掉电/蓝屏/内核挂死，不发 FIN/RST）时，等响应头的请求与流式读取永久挂起，
/// 文件同步静默停滞到服务重启/角色翻转。
///  - 元数据类请求（stat / partstat / list / mkdir / DELETE 文件）：单请求硬超时，到点抛 TimeoutException；
///  - 流式读取（GET /file 正文）与 PUT（请求体 + 等响应）：「无进展」看门狗，这么久没有推进一个字节即判失联；
///  - 没有固定总时长：限速推送一个大文件可以合法地持续数十小时（推送用例里闸门每块停 1.5 秒，总时长超过元数据硬超时仍必须成功）；
///  - 调用方取消仍是 OperationCanceledException，不被包装成超时；
///  - TCP keepalive 必须打开（对端「消失但不发任何报文」时，本端作为接收方无数据可重传，TCP 自身永远不会报错）；
///  - 服务端 PUT 读请求体加空闲超时：客户端在请求体中途消失，半成品保留并解锁，不长期占住 handler 与 .hotha.tmp。
/// 假对端是 raw TcpListener（内核分配端口，不占固定端口段）：接受连接、读完请求后按模式静默——保持连接、不发任何字节。
/// </summary>
public sealed class NetTransferTimeoutTests
{
    private const string Token = "hotha-net-timeout-token";

    // ========================= 假对端 =========================

    public enum StallMode
    {
        /// <summary>读完整个请求（头 + 体）后不应答，连接保持——对端在应答前崩溃。</summary>
        AfterRequest,
        /// <summary>只读完请求头就不读了（PUT 的请求体也不再收），不应答——对端在收请求体时崩溃。</summary>
        AfterHead,
        /// <summary>回响应头 + 前 1000 字节正文后静默——对端在流式响应中途崩溃。</summary>
        HeadersThenStall,
    }

    /// <summary>静默假对端：只做 TCP 层的「读请求 / 按模式停住」，不实现 HTTP 语义。</summary>
    private sealed class SilentPeer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _clients = new();
        private readonly CancellationTokenSource _stop = new();
        private long _accepted;
        private long _requestsRead;

        public StallMode Mode { get; set; } = StallMode.AfterRequest;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        /// <summary>已接受的连接数。</summary>
        public long Accepted => Interlocked.Read(ref _accepted);
        /// <summary>已读完请求头的连接数。</summary>
        public long RequestsRead => Interlocked.Read(ref _requestsRead);

        public SilentPeer()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                Interlocked.Increment(ref _accepted);
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);
                if (head is null) return;
                Interlocked.Increment(ref _requestsRead);
                var mode = Mode;
                if (mode == StallMode.HeadersThenStall)
                {
                    var head200 = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n"
                                  + "Content-Length: 1000000\r\n\r\n";
                    var headBytes = Encoding.ASCII.GetBytes(head200);
                    await stream.WriteAsync(headBytes, 0, headBytes.Length);
                    var body = new byte[1000];
                    await stream.WriteAsync(body, 0, body.Length);
                    await stream.FlushAsync();
                }
                else if (mode == StallMode.AfterRequest)
                {
                    await DrainBodyAsync(stream, head);
                }
                await Task.Delay(Timeout.Infinite, _stop.Token); // 静默：不发不应答、不关连接（不回 FIN/RST）
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
            {
                // 客户端超时后放弃连接 / 测试结束
            }
        }

        private static async Task<string?> ReadHeadAsync(NetworkStream stream)
        {
            var buffer = new byte[8192];
            var text = new StringBuilder();
            int n;
            while ((n = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                text.Append(Encoding.ASCII.GetString(buffer, 0, n));
                if (text.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0 || text.Length > 65536) break;
            }
            return text.Length == 0 ? null : text.ToString();
        }

        private static async Task DrainBodyAsync(NetworkStream stream, string head)
        {
            var m = System.Text.RegularExpressions.Regex.Match(head, @"Content-Length:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return;
            var remaining = long.Parse(m.Groups[1].Value);
            // 头部读取可能已经带入一部分正文
            var headEnd = head.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            remaining -= Encoding.ASCII.GetByteCount(head) - headEnd;
            var buffer = new byte[64 * 1024];
            while (remaining > 0)
            {
                var n = await stream.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n <= 0) return;
                remaining -= n;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { /* 已停 */ }
            lock (_clients)
            {
                foreach (var c in _clients)
                {
                    try { c.Dispose(); } catch { /* 已关 */ }
                }
                _clients.Clear();
            }
        }
    }

    private static TransferClient Client(SilentPeer peer) => new("127.0.0.1", peer.Port, Token);

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    // ========================= 元数据类请求：单请求硬超时 =========================

    [Theory]
    [InlineData("stat")]
    [InlineData("partstat")]
    [InlineData("list")]
    [InlineData("mkdir")]
    [InlineData("delete")]
    public async Task R3N02_元数据请求_对端读完请求后不应答_硬超时内抛TimeoutException(string op)
    {
        using var peer = new SilentPeer { Mode = StallMode.AfterRequest };
        var client = Client(peer);
        client.MetadataTimeout = TimeSpan.FromSeconds(2);
        client.ListTimeout = TimeSpan.FromSeconds(2);
        var remote = Path.Combine(Path.GetTempPath(), "hotha-timeout-probe", "x.bin");

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => InvokeAsync(client, op, remote));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10_000, $"应在硬超时附近返回（实际 {sw.ElapsedMilliseconds}ms）");
        Assert.True(peer.RequestsRead >= 1, "前提：假对端确实收到了请求");
    }

    private static Task InvokeAsync(TransferClient client, string op, string remote) => op switch
    {
        "stat" => client.StatOnPeerAsync(remote, CancellationToken.None),
        "partstat" => client.GetPeerPartStatAsync(remote, CancellationToken.None),
        "list" => client.ListOnPeerAsync(remote, CancellationToken.None),
        "mkdir" => client.MkdirOnPeerAsync(remote, CancellationToken.None),
        "delete" => client.DeleteOnPeerAsync(remote, CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    /// <summary>调用方取消必须仍是 OperationCanceledException：不能被包装成超时，也不能等满硬超时。</summary>
    [Fact]
    public async Task R3N02_元数据请求_调用方取消仍抛OperationCanceledException_不等满硬超时()
    {
        using var peer = new SilentPeer { Mode = StallMode.AfterRequest };
        var client = Client(peer);
        client.MetadataTimeout = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource(500);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.StatOnPeerAsync(Path.Combine(Path.GetTempPath(), "hotha-timeout-probe", "y.bin"), cts.Token));
        sw.Stop();

        Assert.IsNotType<TimeoutException>(ex);
        Assert.True(sw.ElapsedMilliseconds < 8000, $"取消应及时生效（实际 {sw.ElapsedMilliseconds}ms）");
    }

    // ========================= 流式读取：无进展看门狗 =========================

    /// <summary>假对端回了响应头与 1000 字节后静默（不回 FIN）：读流必须在空闲超时内报错，而不是永久挂起。</summary>
    [Fact]
    public async Task R3N02_流式读取_对端读到一半静默_空闲超时内抛TimeoutException()
    {
        using var peer = new SilentPeer { Mode = StallMode.HeadersThenStall };
        var client = Client(peer);
        client.StreamIdleTimeout = TimeSpan.FromSeconds(2);
        var remote = Path.Combine(Path.GetTempPath(), "hotha-timeout-probe", "z.bin");

        using var stream = await client.OpenReadFromPeerAsync(remote, CancellationToken.None);
        var buffer = new byte[64 * 1024];
        long received = 0;
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)) > 0)
                Interlocked.Add(ref received, n);
        });
        sw.Stop();

        Assert.True(received >= 1000, $"前提：先收到了对端发出的那一部分正文（实际 {received} 字节）");
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"应在空闲超时附近报错（实际 {sw.ElapsedMilliseconds}ms）");
    }

    // ========================= PUT：无进展看门狗，但没有固定总时长 =========================

    [Theory]
    [InlineData(StallMode.AfterRequest)] // 请求体全部送达、对端读完却不应答
    [InlineData(StallMode.AfterHead)]    // 对端连请求体都不再收
    public async Task R3N02_PUT_对端中途静默_无进展看门狗内抛TimeoutException(StallMode mode)
    {
        using var peer = new SilentPeer { Mode = mode };
        var client = Client(peer);
        client.StreamIdleTimeout = TimeSpan.FromSeconds(2);
        var probeDir = Path.Combine(Path.GetTempPath(), "hotha-timeout-probe");
        Directory.CreateDirectory(probeDir);
        var local = Path.Combine(probeDir, Guid.NewGuid().ToString("N") + ".bin");
        await FileCompat.WriteAllBytesAsync(local, new byte[16 * 1024 * 1024]);
        try
        {
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<TimeoutException>(
                () => client.PushToPeerAsync(local, Path.Combine(probeDir, "push.bin"), CancellationToken.None));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 30_000, $"应在看门狗附近报错（实际 {sw.ElapsedMilliseconds}ms）");
        }
        finally
        {
            try { File.Delete(local); } catch { /* 尽力清理 */ }
        }
    }

    /// <summary>守住「不做固定总时长」：限速推送每块都要在闸门前等待，总时长远超元数据硬超时，但每块都有进展——必须成功。</summary>
    [Fact]
    public async Task R3N02_限速推送很慢但持续有进展_不被超时误杀()
    {
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token);
        server.Start();
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, Token)
        {
            MetadataTimeout = TimeSpan.FromSeconds(1),
            ListTimeout = TimeSpan.FromSeconds(1),
            StreamIdleTimeout = TimeSpan.FromSeconds(8)
        };

        var root = Path.Combine(Path.GetTempPath(), "hotha-timeout-slow-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "local.bin");
        var remote = Path.Combine(root, "peer", "slow.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(remote)!);
        var data = new byte[3 * 1024 * 1024 + 123];
        await FileCompat.WriteAllBytesAsync(local, data);
        try
        {
            var gateCount = 0;
            var sw = Stopwatch.StartNew();
            await client.PushStreamToPeerAsync(local, remote, chunkBytes: 1024 * 1024,
                chunkGate: async (_, ct) => { Interlocked.Increment(ref gateCount); await Task.Delay(1500, ct); },
                sourceMtimeUtc: null, sendChecksum: true, CancellationToken.None);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds >= 4000, $"前提：推送确实被闸门拖到 4 秒以上（实际 {sw.ElapsedMilliseconds}ms）");
            Assert.Equal(data, await FileCompat.ReadAllBytesAsync(remote));
            Assert.False(File.Exists(remote + ".hotha.tmp"));
        }
        finally
        {
            TestTempCleanup.DeleteDirectory(root);
        }
    }

    // ========================= TCP keepalive =========================

    [Fact]
    public void R3N02_TCP_keepalive已打开()
    {
        using var peer = new SilentPeer();
        var client = Client(peer);
        var keepAlive = client.TcpKeepAliveForTests;
        Assert.True(keepAlive.Enabled, "对端通道必须打开 TCP keepalive：对端消失但不发 FIN/RST 时，TCP 自身永不报错");
        Assert.True(keepAlive.Delay > TimeSpan.Zero && keepAlive.Delay <= TimeSpan.FromSeconds(60), $"keepalive 空闲探测延迟应在 1 分钟内（实际 {keepAlive.Delay}）");
        Assert.True(keepAlive.Interval > TimeSpan.Zero && keepAlive.Interval <= TimeSpan.FromSeconds(30), $"keepalive 探测间隔应在 30 秒内（实际 {keepAlive.Interval}）");
    }

    // ========================= 服务端：PUT 读请求体空闲超时 =========================

    /// <summary>客户端在 PUT 请求体中途消失（半开连接）：服务端必须在空闲超时内结束这次处理——
    /// 回 408、保留半成品供续传、释放对 .hotha.tmp 的占用。</summary>
    [Fact]
    public async Task R3N02_服务端PUT_客户端请求体中途静默_空闲超时内回408_半成品保留且不再被占用()
    {
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token) { RequestIdleTimeout = TimeSpan.FromSeconds(2) };
        server.Start();
        await using var _ = server;
        var root = Path.Combine(Path.GetTempPath(), "hotha-timeout-server-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var remote = Path.Combine(root, "stalled.bin");
        var tmp = remote + ".hotha.tmp";

        var head = "PUT /hotha/file?path=" + Uri.EscapeDataString(remote) + " HTTP/1.1\r\n"
                   + "Host: 127.0.0.1\r\n"
                   + "X-HotHA-Token: " + Token + "\r\n"
                   + "Content-Type: application/octet-stream\r\n"
                   + "Content-Length: 10485760\r\n\r\n";
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        var body = new byte[256 * 1024];
        stream.Write(body, 0, body.Length);
        stream.Flush();
        // 此后静默：既不发余下的请求体，也不关连接（半开）

        var response = new StringBuilder();
        var buf = new byte[4096];
        var sw = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        int n;
        while (DateTime.UtcNow < deadline && response.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0
               && (n = await stream.ReadAsync(buf, 0, buf.Length)) > 0)
            response.Append(Encoding.ASCII.GetString(buf, 0, n));
        sw.Stop();

        var text = response.ToString();
        Assert.True(text.Length > 0, "服务端应在空闲超时内应答（连接被挂住 20 秒无任何字节）");
        Assert.Contains(" 408 ", text);
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"应在空闲超时附近应答（实际 {sw.ElapsedMilliseconds}ms）");
        Assert.True(File.Exists(tmp), "半成品保留供断点续传");

        // 处理已结束：半成品不再被这次 PUT 占用（能以独占写方式打开）
        var unlocked = false;
        var unlockDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < unlockDeadline && !unlocked)
        {
            try
            {
                using var probe = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.None);
                unlocked = true;
            }
            catch (IOException)
            {
                await Task.Delay(100);
            }
        }
        Assert.True(unlocked, "空闲超时后 .hotha.tmp 不应继续被那次 PUT 占用");
        TestTempCleanup.DeleteDirectory(root);
    }

    /// <summary>正常 PUT（请求体持续到达）不受空闲超时影响。</summary>
    [Fact]
    public async Task R3N02_服务端PUT_请求体正常到达_不受空闲超时影响()
    {
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token) { RequestIdleTimeout = TimeSpan.FromSeconds(2) };
        server.Start();
        await using var _ = server;
        var client = new TransferClient("127.0.0.1", port, Token);
        var root = Path.Combine(Path.GetTempPath(), "hotha-timeout-ok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var local = Path.Combine(root, "local.bin");
        var remote = Path.Combine(root, "peer.bin");
        await FileCompat.WriteAllBytesAsync(local, new byte[512 * 1024]);
        try
        {
            await client.PushToPeerAsync(local, remote, CancellationToken.None);
            Assert.Equal(512 * 1024, new FileInfo(remote).Length);
        }
        finally
        {
            TestTempCleanup.DeleteDirectory(root);
        }
    }
}
