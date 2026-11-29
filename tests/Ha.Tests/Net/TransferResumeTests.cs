using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 断点续传真机回环测试（syncthing .tmp 块复用对标）：
///  截断请求保留半成品（Content-Length 校验拒绝不完整落盘）→ partstat 探测（大小+头 1MB 哈希）→
///  客户端续传（resume 偏移 + 全文件 SHA 校验含前缀）→ 最终逐字节一致；
///  头部哈希不吻合（半成品属另一文件）→ 回退整传；完整成功推送无 tmp 残留；
///  协议临时文件被对账排除（MirrorScanner.IsProtocolTempFile）。
/// </summary>
public sealed class TransferResumeTests : IAsyncLifetime
{
    private const string Token = "hotha-resume-test-token";

    private string _root = null!;
    private string _peerDir = null!;
    private TransferServer _server = null!;
    private TransferClient _client = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "hotha-resume-tests-" + Guid.NewGuid().ToString("N"));
        _peerDir = Path.Combine(_root, "peer");
        Directory.CreateDirectory(_peerDir);
        Directory.CreateDirectory(Path.Combine(_root, "local"));
        for (var attempt = 0; ; attempt++)
        {
            var port = GetFreeTcpPort();
            var candidate = new TransferServer(port, Token);
            try { candidate.Start(); _server = candidate; _port = port; break; }
            catch (InvalidOperationException) when (attempt < 2) { }
        }
        _client = new TransferClient("127.0.0.1", _port, Token);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* 尽力清理 */ }
        await Task.CompletedTask;
    }

    private string Peer(string rel) => Path.Combine(_peerDir, rel);
    private string Local(string rel) => Path.Combine(_root, "local", rel);

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    /// <summary>手写原始 HTTP PUT 只发送部分 body 后断开（模拟传输中途截断）。
    /// 不用 HttpClient 短写：框架短写时的实际冲刷字节数不确定，TcpClient 直写完全可控——
    /// 服务端视角：headers + 声明 Content-Length=全长 + 恰好 sendLength 字节 body + 连接关闭。</summary>
    private static void RawTcpTruncatedPut(int port, string token, string remotePath, byte[] body, int sendLength)
    {
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var head = $"PUT /hotha/file?path={Uri.EscapeDataString(remotePath)} HTTP/1.1\r\n"
            + $"Host: 127.0.0.1:{port}\r\n"
            + $"X-HotHA-Token: {token}\r\n"
            + "Content-Type: application/octet-stream\r\n"
            + $"Content-Length: {body.LongLength}\r\n"
            + "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        stream.Write(body, 0, sendLength);
        stream.Flush();
        // 半关写侧再关连接：让服务端读到确定的 EOF（发送缓冲冲刷完成）
        tcp.Client.Shutdown(SocketShutdown.Send);
        try
        {
            var buf = new byte[4096];
            while (stream.Read(buf, 0, buf.Length) > 0) { } // 读尽响应（服务端 400）
        }
        catch { /* 服务端先关则退出 */ }
    }

    private static byte[] MakeData(long size, int seed)
    {
        var data = new byte[size];
        var rnd = new Random(seed);
        rnd.NextBytes(data);
        return data;
    }

    /// <summary>前 1MB 拷贝（net4x 轨 byte[] Range 切片缺 GetSubArray，显式拷贝规避）。</summary>
    private static byte[] HeadOf(byte[] data)
    {
        var n = (int)Math.Min(1024 * 1024, data.LongLength);
        var head = new byte[n];
        Array.Copy(data, head, n);
        return head;
    }

    [Fact]
    public async Task 截断请求_保留半成品并拒绝落盘()
    {
        var data = MakeData(3 * 1024 * 1024, 1);
        var local = Local("big1.bin");
        await FileCompat.WriteAllBytesAsync(local, data);
        var remote = Peer("big1.bin");

        // 声明全量长度、只发前 1MB（截断）
        RawTcpTruncatedPut(_port, Token, remote, data, 1024 * 1024);
        await Task.Delay(200); // 服务端异步处理收尾（读到 EOF 后 400 路径落 tmp）

        // 半成品保留（不 move）；目标文件不存在（截断拒绝落盘）
        Assert.True(File.Exists(remote + ".hotha.tmp"), "截断请求应保留半成品 tmp");
        Assert.False(File.Exists(remote), "截断内容不得被当完整文件落盘");

        // partstat 报告半成品状态
        var part = await _client.GetPeerPartStatAsync(remote, CancellationToken.None);
        Assert.NotNull(part);
        Assert.Equal(1024 * 1024, part!.Size);
    }

    [Fact]
    public async Task 断点续传全链路_半成品续传后逐字节一致()
    {
        var data = MakeData(3 * 1024 * 1024 + 7777, 2);
        var local = Local("big2.bin");
        await FileCompat.WriteAllBytesAsync(local, data);
        File.SetLastWriteTimeUtc(local, new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var remote = Peer("big2.bin");

        // ① 制造半成品：截断请求留下 1MB tmp
        RawTcpTruncatedPut(_port, Token, remote, data, 1024 * 1024);
        await Task.Delay(200);

        // ② 探测半成品并续传（PushStreamToPeerAsync 内部不探测——探测在 FileSyncProvider；
        //    这里直接演示通道层续传原语：先取 partstat，再带 resumeFrom 推送）
        var part = await _client.GetPeerPartStatAsync(remote, CancellationToken.None);
        Assert.NotNull(part);
        var headSha = HashCompat.Sha256HashData(HeadOf(data));
        Assert.Equal(HexCompat.ToHexString(headSha), part!.HeadSha256); // 头 1MB 哈希吻合

        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 1024 * 1024,
            chunkGate: null, sourceMtimeUtc: File.GetLastWriteTimeUtc(local),
            sendChecksum: true, CancellationToken.None, resumeFrom: part.Size);

        // ③ 最终文件逐字节一致、mtime 保留、tmp 已 move 消失
        Assert.True(File.Exists(remote));
        Assert.Equal(data.LongLength, new FileInfo(remote).Length);
        Assert.Equal(data, await FileCompat.ReadAllBytesAsync(remote));
        Assert.Equal(new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(remote));
        Assert.False(File.Exists(remote + ".hotha.tmp"));
    }

    [Fact]
    public async Task 头部哈希不吻合_客户端回退整传()
    {
        // 本地文件：内容 A；对端 tmp：内容 B 的前缀（模拟 tmp 属于旧版本文件）
        var dataA = MakeData(2 * 1024 * 1024, 3);
        var local = Local("big3.bin");
        await FileCompat.WriteAllBytesAsync(local, dataA);
        var remote = Peer("big3.bin");

        var dataB = MakeData(2 * 1024 * 1024, 4);
        RawTcpTruncatedPut(_port, Token, remote, dataB, 1024 * 1024);
        await Task.Delay(200);

        var part = await _client.GetPeerPartStatAsync(remote, CancellationToken.None);
        Assert.NotNull(part);
        var localHeadSha = HashCompat.Sha256HashData(HeadOf(dataA));
        Assert.NotEqual(HexCompat.ToHexString(localHeadSha), part!.HeadSha256); // 哈希不吻合

        // 回退整传（resumeFrom=0 覆盖旧 tmp）
        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: null, sendChecksum: true, CancellationToken.None, resumeFrom: 0);
        Assert.Equal(dataA, await FileCompat.ReadAllBytesAsync(remote));
        Assert.False(File.Exists(remote + ".hotha.tmp"));
    }

    /// <summary>
    /// 续传的前提「半成品是本版本的前缀」只由头 1MB 哈希证明（R3F-06）：上次中断留下的 tmp 是内容 A 的前缀，
    /// 之后源文件在「头 1MB 之后、断点之前」被原地改写（内容 B，头 1MB 不变）。探测吻合 → 续传 →
    /// 「旧前缀 + 新尾部」的全文件哈希必不符 → 400。改写必须落在断点之前：落在断点之后的话拼接结果恰好等于 B，
    /// 校验通过，测不到「前提被证伪」。此前服务端保留这个 tmp：下次探测条件仍成立，每轮原样失败、
    /// 每轮白传剩余字节，文件永远同步不下来。修复后续传被拒时半成品一并删除，整传一次即成功。
    /// </summary>
    [Fact]
    public async Task R3F06_续传拼接后哈希不符_半成品不再保留_整传一次成功()
    {
        var a = MakeData(9 * 1024 * 1024, 31);
        var b = ((byte[])a.Clone());
        Array.Copy(MakeData(4 * 1024 * 1024, 32), 0, b, 1100 * 1024, 4 * 1024 * 1024); // 改写 1.1MB 起的 4MB：头 1MB 不变，1.2MB 断点之前已有差异
        var local = Local("r3f06.bin");
        await FileCompat.WriteAllBytesAsync(local, b);
        var remote = Peer("r3f06.bin");

        // ① 中断的旧推送留下 1.2MB 的 tmp（内容 A 的前缀）
        RawTcpTruncatedPut(_port, Token, remote, a, 1200 * 1024 + 777);
        await Task.Delay(200);
        var part = await _client.GetPeerPartStatAsync(remote, CancellationToken.None);
        Assert.NotNull(part);
        Assert.Equal(HexCompat.ToHexString(HashCompat.Sha256HashData(HeadOf(b))), part!.HeadSha256); // 头 1MB 吻合：客户端会续传

        // ② 续传：服务端用「旧前缀 + 请求体」算全文件哈希 → 不符 → 400，半成品不得保留成永久失败的前提
        var ex = await Assert.ThrowsAsync<PeerRejectedException>(() =>
            _client.PushStreamToPeerAsync(local, remote, chunkBytes: 0, chunkGate: null, sourceMtimeUtc: null,
                sendChecksum: true, CancellationToken.None, resumeFrom: part.Size));
        Assert.Equal(400, ex.StatusCode);
        // 应答文案与实际行为对齐（R3FN-02）：这条路径的半成品已删除，不得再说「已保留供断点续传」误导排障
        Assert.Contains("已删除", ex.Message);
        Assert.DoesNotContain("已保留", ex.Message);
        Assert.False(File.Exists(remote + ".hotha.tmp"), "续传前提已被证伪：半成品应被删除");
        Assert.False(File.Exists(remote));

        // ③ 整传一次 → 成功
        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 0, chunkGate: null, sourceMtimeUtc: null,
            sendChecksum: true, CancellationToken.None, resumeFrom: 0);
        Assert.Equal(b, await FileCompat.ReadAllBytesAsync(remote));
        Assert.False(File.Exists(remote + ".hotha.tmp"));
    }

    [Fact]
    public async Task 无半成品时探测为空_整传正常()
    {
        var data = "no part file"u8.ToArray();
        var local = Local("small.bin");
        await FileCompat.WriteAllBytesAsync(local, data);
        var remote = Peer("fresh" + Path.DirectorySeparatorChar + "small.bin");

        Assert.Null(await _client.GetPeerPartStatAsync(remote, CancellationToken.None));
        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: null, sendChecksum: true, CancellationToken.None);
        Assert.Equal(data, await FileCompat.ReadAllBytesAsync(remote));
        Assert.False(File.Exists(remote + ".hotha.tmp"));
    }

    [Fact]
    public void 协议临时文件_被对账排除()
    {
        // 断点续传后 tmp 生命周期变长：对账把 tmp 当「对端多余文件」删除会破坏进行中的续传——
        // 扫描层必须跳过协议自身临时文件（正确性前提，非优化）
        Assert.True(MirrorScanner.IsProtocolTempFile("data.bin.hotha.tmp"));
        Assert.True(MirrorScanner.IsProtocolTempFile("D:\\x\\y\\data.hotha.pull.tmp"));
        Assert.False(MirrorScanner.IsProtocolTempFile("data.bin"));
        Assert.False(MirrorScanner.IsProtocolTempFile("hotha.tmp.doc")); // 后缀不匹配不算

        // 扫描清单不含 tmp（本地侧）
        var dir = Path.Combine(_root, "scan");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "x");
        File.WriteAllText(Path.Combine(dir, "half.bin.hotha.tmp"), "x");
        var (items, complete) = MirrorScanner.ScanLocal(dir, Array.Empty<string>());
        Assert.True(complete);
        Assert.Single(items);
        Assert.Equal("keep.txt", items[0].RelativePath);
    }
}
