using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 传输通道回归（第一轮代码审查 NET-01 / NET-05 / SEC-12 / NET-16 / NET-04 / NET-15 / NET-18 / NET-26）：
///  - NET-01（P0）：服务端对已解码的 path/dir 做了二次 URL 解码，名字含「%+两位十六进制」的文件/目录被改写——
///    拉取恒 404、目录列举为空（备端镜像因此被清空且误报追平）。此处走真实 HttpListener 回环：
///    文件名含 %、中文、空格、+、#、&、括号时 stat / list / push / pull / hash / partstat / delete 全部不变名。
///  - NET-05 / SEC-12：免鉴权 POST /hotha/pair 与 POST /hotha/config-sync 的请求体不限长——超限必须 413 且不触发回调。
///  - NET-16：中断 PUT 留下的 .hotha.tmp 孤儿——源端删除原文件后（DELETE /file 目标已不存在）对端同名 tmp 必须一并清掉。
///  - NET-04：审查称交付轨（net48）HttpClient 对同一对端默认仅 2 条并发连接、两个慢 PUT 即可饿死集群命令。
///    实测（探针）4.x 目标进程的 ServicePoint 连接数默认不限，前提不成立；此处留作守卫：慢 PUT 占住连接期间
///    集群命令照常返回，且每对端连接数不低于并发下限。
///  - NET-15：监听失败的最终异常必须带 Win32 错误码与排查提示；实际生效的前缀对外可见。
///  - NET-18 / NET-26：IPv6 对端字面量给出明确「不支持」；全局根设备路径不得被放行。
/// TCP 端口全部取内核分配的空闲端口（不占固定端口段，可与其余测试类并行）。
/// </summary>
public sealed class NetTransferRegressTests : IAsyncLifetime
{
    private const string Token = "hotha-net-regress-token";

    private string _root = null!;
    private string _peerDir = null!;
    private TransferServer _server = null!;
    private TransferClient _client = null!;
    private HttpClient _raw = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "hotha-netreg-" + Guid.NewGuid().ToString("N"));
        _peerDir = Path.Combine(_root, "peer");
        Directory.CreateDirectory(_peerDir);
        Directory.CreateDirectory(Path.Combine(_root, "local"));
        for (var attempt = 0; ; attempt++)
        {
            var port = GetFreeTcpPort();
            var candidate = new TransferServer(port, Token);
            try { candidate.Start(); _server = candidate; _port = port; break; }
            catch (InvalidOperationException) when (attempt < 2) { /* 端口被抢：换口重试 */ }
        }
        _client = new TransferClient("127.0.0.1", _port, Token);
        _raw = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        _raw?.Dispose();
        if (_server is not null) await _server.DisposeAsync();
        TestTempCleanup.DeleteDirectory(_root);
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

    /// <summary>Windows 文件名允许的「URL 语义字符」样本：每个都必须原样往返。</summary>
    private static readonly string[] TrickyNames =
    {
        "a%20b.txt",          // %20：二次解码会变成空格
        "报表%25.xlsx",       // %25：二次解码变成单个 %
        "折扣%50",            // 目录：%50 二次解码变成 P
        "a%2Bb+c.bin",        // 加号（EscapeDataString 输出 %2B；裸 + 不得被当作空格）
        "井号#1.txt",          // # 在 URL 里是片段分隔符
        "与&符.bin",           // & 是查询串分隔符
        "括号(1)号.txt",       // 括号不被 EscapeDataString 转义
        "中文 空格.bin",       // 中文 + 空格（net4x 的 GBK 老坑）
        "a%G1b.txt",          // % 后不是两位十六进制：原样保留
        "100%.done.txt",      // 以 % 结尾的片段
    };

    // ========================= NET-01：二次 URL 解码 =========================

    /// <summary>名字含 % / 中文 / 空格 / + / # / & / 括号的文件：stat、hash、partstat、拉取、删除全部按原名工作。</summary>
    [Fact]
    public async Task NET01_特殊字符文件名_stat_hash_拉取_删除_名字不被改写()
    {
        foreach (var name in TrickyNames)
        {
            var remote = Peer(name);
            var bytes = Encoding.UTF8.GetBytes("内容-" + name);
            await FileCompat.WriteAllBytesAsync(remote, bytes);

            var stat = await _client.StatOnPeerAsync(remote, CancellationToken.None);
            Assert.True(stat is not null, $"[{name}] stat 应命中真实文件（二次解码会把它改写成别的名字而 404）");
            Assert.Equal(remote, stat!.FullPath); // 通道回传的是未改写的原名
            Assert.Equal((long)bytes.Length, stat.Size);

            Assert.Equal(HexCompat.ToHexString(HashCompat.Sha256HashData(bytes)),
                await _client.GetPeerSha256Async(remote, CancellationToken.None));

            using var rs = await _client.OpenReadFromPeerAsync(remote, CancellationToken.None);
            using var ms = new MemoryStream();
            await rs.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());

            var part = await _client.GetPeerPartStatAsync(remote, CancellationToken.None);
            Assert.Null(part); // 无半成品：不得因为名字被改写而误查别的路径

            await _client.DeleteOnPeerAsync(remote, CancellationToken.None);
            Assert.False(File.Exists(remote));
            Assert.Null(await _client.StatOnPeerAsync(remote, CancellationToken.None));
        }
    }

    /// <summary>PUT 推送到含特殊字符的目标路径：对端落盘名与请求名逐字符相同（推送方向不被改写）。</summary>
    [Fact]
    public async Task NET01_特殊字符目标路径_PUSH落盘名与请求名一致()
    {
        foreach (var name in TrickyNames)
        {
            var local = Local("src.bin");
            var payload = Encoding.UTF8.GetBytes("push-" + name);
            await FileCompat.WriteAllBytesAsync(local, payload);
            var remote = Peer("push\\" + name);

            await _client.PushToPeerAsync(local, remote, CancellationToken.None);

            Assert.True(File.Exists(remote), $"[{name}] PUT 应落在请求指定的原始路径");
            Assert.Equal(payload, await FileCompat.ReadAllBytesAsync(remote));
            Assert.False(File.Exists(remote + ".hotha.tmp"));
        }
        // 目录内只有请求过的那些名字：没有因改写而多出「别名」文件
        var pushed = Directory.GetFiles(Peer("push")).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(TrickyNames.OrderBy(x => x, StringComparer.Ordinal).ToArray(), pushed);
    }

    /// <summary>目录名含 %XX（默认配置即可触发）：list 必须返回其真实子项，而不是「目录不存在 → 200 + 空数组」。</summary>
    [Fact]
    public async Task NET01_目录名含百分号序列_list返回真实子项而非空数组()
    {
        var dir = Peer("折扣%50");
        Directory.CreateDirectory(dir);
        await FileCompat.WriteAllBytesAsync(Path.Combine(dir, "a.xlsx"), "xlsx"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(dir, "子%2F目录"));

        var items = await _client.ListOnPeerAsync(dir, CancellationToken.None);
        Assert.Equal(2, items.Count); // 二次解码会查「折扣P」→ 不存在 → 空数组 → 备端据此清空本地副本
        Assert.Contains(items, i => !i.IsDirectory && i.FullPath == Path.Combine(dir, "a.xlsx") && i.Size == 4);
        Assert.Contains(items, i => i.IsDirectory && i.FullPath == Path.Combine(dir, "子%2F目录"));

        var stat = await _client.StatOnPeerAsync(dir, CancellationToken.None);
        Assert.True(stat is not null && stat.IsDirectory);

        // 根目录本身含 %XX：同样能列举
        var root = Peer("根%41目录");
        Directory.CreateDirectory(root);
        await FileCompat.WriteAllBytesAsync(Path.Combine(root, "x.txt"), "x"u8.ToArray());
        var rootItems = await _client.ListOnPeerAsync(root, CancellationToken.None);
        Assert.Single(rootItems);
    }

    /// <summary>mkdir + 递归删除（带受管根申报）对含特殊字符的路径同样不改写。</summary>
    [Fact]
    public async Task NET01_特殊字符路径_mkdir与受管根递归删除生效()
    {
        var root = Peer("受管%20根");
        var target = Path.Combine(root, "子#目录");
        await _client.MkdirOnPeerAsync(target, CancellationToken.None);
        Assert.True(Directory.Exists(target));

        await _client.DeleteDirOnPeerAsync(target, root, CancellationToken.None);
        Assert.False(Directory.Exists(target)); // 改写后的路径查不到目录 → 「静默无操作」会让删除假成功
    }

    /// <summary>设备路径防御（NET-26）：全局根设备路径不得经 Sanitize 放行（本机不真实访问设备）。</summary>
    [Fact]
    public async Task NET26_全局根设备路径_被拒绝()
    {
        var path = Uri.EscapeDataString(@"\\?\GLOBALROOT\Device\Null");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/hotha/file?path={path}");
        req.Headers.Add("X-HotHA-Token", Token);
        using var resp = await _raw.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode); // Sanitize 抛「非法路径」→ 外层统一 500
    }

    // ========================= NET-05 / SEC-12：请求体限长 =========================

    private static HttpRequestMessage PairPost(int port, byte[] body, bool withLength = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/hotha/pair")
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!withLength) req.Content.Headers.ContentLength = null; // chunked：没有 Content-Length
        return req;
    }

    /// <summary>免鉴权的 /hotha/pair：超大请求体（声明长度超限）必须 413，且 onPair 不被调用、不把请求体读进内存。</summary>
    [Fact]
    public async Task NET05_pair请求体超限_返回413_不触发配对回调()
    {
        var called = 0;
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token, onPair: (_, _) => { Interlocked.Increment(ref called); return null; });
        server.Start();
        await using var _ = server;

        var big = Encoding.UTF8.GetBytes("{\"code\":\"" + new string('A', 256 * 1024) + "\"}"); // 远超 64KB 上限
        using var resp = await _raw.SendAsync(PairPost(port, big));
        Assert.Equal((HttpStatusCode)413, resp.StatusCode);
        Assert.Equal(0, Volatile.Read(ref called));
    }

    /// <summary>chunked（无 Content-Length）的超限体同样在读取途中被截断并 413——限长不能只看声明长度。</summary>
    [Fact]
    public async Task NET05_pair请求体无声明长度_读超限后413()
    {
        var called = 0;
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token, onPair: (_, _) => { Interlocked.Increment(ref called); return null; });
        server.Start();
        await using var _ = server;

        // 手写 chunked：HttpClient 的 ByteArrayContent 总会给出 Content-Length，这里用 TcpClient 控制。
        // 总量 2 × 48KB = 96KB > 64KB 上限；回环上全部先入 socket 缓冲，服务端拒绝时客户端已发完
        using var tcp = new TcpClient("127.0.0.1", port);
        using var stream = tcp.GetStream();
        var head = "POST /hotha/pair HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        stream.Write(headBytes, 0, headBytes.Length);
        foreach (var size in new[] { 48 * 1024, 48 * 1024 })
        {
            var chunk = new string('A', size);
            var part = Encoding.ASCII.GetBytes(size.ToString("x") + "\r\n" + chunk + "\r\n");
            try { stream.Write(part, 0, part.Length); } catch (IOException) { /* 服务端判超限后可能先关连接 */ }
        }
        var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
        try { stream.Write(end, 0, end.Length); } catch (IOException) { /* 同上 */ }

        var buf = new byte[4096];
        int n;
        var sb = new StringBuilder();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && sb.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0
               && (n = await stream.ReadAsync(buf, 0, buf.Length)) > 0)
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
        Assert.Contains(" 413 ", sb.ToString());
        Assert.Equal(0, Volatile.Read(ref called));
    }

    /// <summary>正常大小的配对请求不受限长影响（上限之内照常处理）。</summary>
    [Fact]
    public async Task NET05_pair请求体在上限内_正常处理()
    {
        var port = GetFreeTcpPort();
        var seen = 0;
        var server = new TransferServer(port, Token, onPair: (code, _) => { seen++; return code == "ABCD1234" ? new Ha.Core.Models.ClusterConfig { Name = "c" } : null; });
        server.Start();
        await using var _ = server;

        using var resp = await _raw.SendAsync(PairPost(port, Encoding.UTF8.GetBytes("{\"code\":\"ABCD1234\"}")));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, seen);
    }

    /// <summary>/hotha/config-sync（有 Token 门）同样限长：超限 413 且不进入配置同步回调。</summary>
    [Fact]
    public async Task NET05_configSync请求体超限_返回413_不触发回调()
    {
        var called = 0;
        var port = GetFreeTcpPort();
        var server = new TransferServer(port, Token, onConfigSync: (_, _) =>
        {
            Interlocked.Increment(ref called);
            return Task.FromResult(new Ha.Core.Contracts.ConfigSyncResult { Accepted = true });
        });
        server.Start();
        await using var _ = server;

        var big = Encoding.UTF8.GetBytes("{\"config\":\"" + new string('x', 1024 * 1024 + 64 * 1024) + "\"}"); // 超过 1MB 上限（配置本身为 KB 级）
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/hotha/config-sync") { Content = new ByteArrayContent(big) };
        req.Headers.Add("X-HotHA-Token", Token);
        using var resp = await _raw.SendAsync(req);
        Assert.Equal((HttpStatusCode)413, resp.StatusCode);
        Assert.Equal(0, Volatile.Read(ref called));
    }

    // ========================= NET-16：.hotha.tmp 孤儿清理 =========================

    /// <summary>源端文件已删除（对端 stat 404）后触发删除传播：DELETE /file 对不存在的目标也必须清掉同名半成品，
    /// 否则轮转备份/临时大文件的孤儿 tmp 永久占着备机磁盘。</summary>
    [Fact]
    public async Task NET16_目标已不存在_DELETE顺带清理孤儿半成品()
    {
        var remote = Peer("gone\\big.bak");
        Directory.CreateDirectory(Path.GetDirectoryName(remote)!);
        await FileCompat.WriteAllBytesAsync(remote + ".hotha.tmp", new byte[128 * 1024]);
        Assert.Null(await _client.StatOnPeerAsync(remote, CancellationToken.None)); // 前提：目标本身已不存在

        await _client.DeleteOnPeerAsync(remote, CancellationToken.None);

        Assert.False(File.Exists(remote + ".hotha.tmp"), "源端已删除的文件，其半成品应随删除传播一并清理");
    }

    /// <summary>目标存在时删除：连同半成品一起清（一个已被删除的文件不应再留续传资产）。</summary>
    [Fact]
    public async Task NET16_删除现存文件_同时清掉半成品()
    {
        var remote = Peer("replaced.bin");
        await FileCompat.WriteAllBytesAsync(remote, "old"u8.ToArray());
        await FileCompat.WriteAllBytesAsync(remote + ".hotha.tmp", "partial"u8.ToArray());

        await _client.DeleteOnPeerAsync(remote, CancellationToken.None);

        Assert.False(File.Exists(remote));
        Assert.False(File.Exists(remote + ".hotha.tmp"));
    }

    /// <summary>没有半成品时删除照常成功（清理动作不改变既有语义）。</summary>
    [Fact]
    public async Task NET16_无半成品_删除照常成功()
    {
        var remote = Peer("plain.bin");
        await FileCompat.WriteAllBytesAsync(remote, "x"u8.ToArray());
        await _client.DeleteOnPeerAsync(remote, CancellationToken.None);
        Assert.False(File.Exists(remote));
    }

    // ========================= NET-18：IPv6 =========================

    /// <summary>IPv6 对端字面量：请求时给出明确的「不支持 IPv6」，而不是拼出非法 URI 报「无效的 URI」。</summary>
    [Fact]
    public async Task NET18_IPv6对端地址_明确提示不支持()
    {
        var client = new TransferClient("fe80::1", _port, Token);
        var ex = await Assert.ThrowsAsync<NotSupportedException>(
            () => client.StatOnPeerAsync(Peer("x.bin"), CancellationToken.None));
        Assert.Contains("IPv6", ex.Message);
    }

    /// <summary>地址列表里混有 IPv6 备选（TransferAddresses）：只忽略 IPv6 字面量，IPv4 首选照常工作（第二轮审核 R3N-06）——
    /// 此前只要列表里有任何一个 IPv6 地址，整个通道对所有请求（包括走 IPv4 的）都抛「不支持 IPv6」。</summary>
    [Fact]
    public async Task R3N06_地址列表含IPv6备选_IPv4首选照常工作()
    {
        using var client = new TransferClient(new[] { "127.0.0.1", "fd00::2" }, _port, Token);
        Assert.Equal(new[] { "fd00::2" }, client.IgnoredAddresses);
        var remote = Peer("r3n06.txt");
        await FileCompat.WriteAllBytesAsync(remote, "x"u8.ToArray());
        var stat = await client.StatOnPeerAsync(remote, CancellationToken.None);
        Assert.NotNull(stat);
        Assert.Equal(1, stat!.Size);
    }

    // ========================= 接收端配合事项 3 / 4：对端改名原语与磁盘空间查询 =========================

    /// <summary>POST /move：申报受管根后在根内同卷改名，目标已存在则覆盖、mtime 保留；不申报受管根一律 400；源不存在 / 旧版本对端（404）统一转 NotSupportedException 供调用方降级。</summary>
    [Fact]
    public async Task MOVE_受管根内改名_覆盖已存在目标并保留mtime_未申报受管根拒绝_源不存在404()
    {
        var root = Peer("move-root");
        Directory.CreateDirectory(Path.Combine(root, "conflict"));
        var src = Path.Combine(root, "a.bin");
        var dst = Path.Combine(root, "conflict", "a.bin");
        var mtime = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        await FileCompat.WriteAllBytesAsync(src, "AAA"u8.ToArray());
        File.SetLastWriteTimeUtc(src, mtime);
        await FileCompat.WriteAllBytesAsync(dst, "old"u8.ToArray());

        // 不申报受管根：拒绝（通用文件通道不知道边界，改名必须是受管根内的操作）
        var bare = await Assert.ThrowsAsync<InvalidOperationException>(() => _client.MoveOnPeerAsync(src, dst, CancellationToken.None));
        Assert.Contains("400", bare.Message);
        Assert.True(File.Exists(src));

        var rooted = new ManagedRootTransfer(_client, root);
        await rooted.MoveOnPeerAsync(src, dst, CancellationToken.None);
        Assert.False(File.Exists(src));
        Assert.Equal("AAA"u8.ToArray(), await FileCompat.ReadAllBytesAsync(dst)); // 目标已存在：覆盖
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(dst));                        // 同卷改名：mtime 保留

        // 源已不在（404）：按「对端不支持本原语」转 NotSupportedException——与旧版本对端（无 /move 端点，
        // default 分支同样 404）统一口径，调用方（冲突隔离）catch 它退回「下载到本机再传回」，升级窗口内隔离通道不失效
        var missing = await Assert.ThrowsAsync<NotSupportedException>(
            () => rooted.MoveOnPeerAsync(src, dst, CancellationToken.None));
        Assert.Contains("不支持改名原语", missing.Message);
    }

    /// <summary>GET /disk：回报目录所在卷的可用 / 总字节数；目录不存在返回 null。</summary>
    [Fact]
    public async Task DISK_回报目录所在卷的空间_目录不存在为null()
    {
        var dir = Peer("disk-probe");
        Directory.CreateDirectory(dir);
        var space = await _client.GetPeerDiskSpaceAsync(dir, CancellationToken.None);
        Assert.NotNull(space);
        Assert.True(space!.AvailableBytes > 0 && space.TotalBytes >= space.AvailableBytes, $"可用 {space.AvailableBytes} / 总 {space.TotalBytes}");

        Assert.Null(await _client.GetPeerDiskSpaceAsync(Peer("disk-probe\\missing"), CancellationToken.None));
    }

    /// <summary>对端以 4xx 拒绝配置同步（R3N-10）：不是「离线」——返回携带状态码的拒因（Accepted=false），
    /// 调用方据此停止对同一负载的周期重推并留痕；只有连接层失败才返回 null（真离线，重推有意义）。
    /// 用超过 /config-sync 1MB 上限的请求体触发真实 413（须挂上 onConfigSync 回调，否则服务端在限量检查前就回 501）。</summary>
    [Fact]
    public async Task R3N10_配置同步被对端413拒绝_返回拒因而不是当作离线()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        await using var server = new TransferServer(port, Token,
            onConfigSync: (p, _) => Task.FromResult(new Ha.Core.Contracts.ConfigSyncResult { Accepted = true }));
        server.Start();

        var payload = new Ha.Core.Contracts.ConfigSyncPayload
        {
            Revision = 7,
            Sender = "node-a",
            Config = new Ha.Core.Models.ClusterConfig
            {
                SyncJobs = new List<Ha.Core.Models.SyncJobDefinition>
                {
                    new() { Id = "oversize", Kind = Ha.Core.Models.SyncKind.Files, Settings = new Dictionary<string, string> { ["pad"] = new string('x', 1200 * 1024) } }
                }
            }
        };
        using var client = new TransferClient("127.0.0.1", port, Token);
        var result = await client.ConfigSyncToPeerAsync(payload, CancellationToken.None);

        Assert.NotNull(result); // 413 不是离线：不得返回 null 让调用方无限重推
        Assert.False(result!.Accepted);
        Assert.Contains("413", result.Reason);
    }

    // ========================= NET-15：监听失败的上下文 =========================

    /// <summary>监听前缀被别的监听者占住：最终异常必须带每个前缀组的 HttpListener Win32 错误码与排查提示——
    /// 原先只有一句「无法监听任何前缀」，错误码被 catch 丢弃，用户无从判断「端口被谁占了」。
    /// 占位方注册本进程注册得到的前缀：非提权宿主上强通配被 URL ACL 拒绝，此时候选的两组前缀全部失败。</summary>
    [Fact]
    public void NET15_监听前缀被占_异常含错误码与排查提示()
    {
        var port = GetFreeTcpPort();
        using var occupant = new HttpListener();
        occupant.Prefixes.Add($"http://localhost:{port}/hotha/");
        occupant.Prefixes.Add($"http://127.0.0.1:{port}/hotha/");
        occupant.Start();
        try
        {
            var server = new TransferServer(port, Token);
            var ex = Assert.Throws<InvalidOperationException>(() => server.Start());
            Assert.Contains("无法监听", ex.Message);
            Assert.Matches(@"Win32 错误 \d+", ex.Message); // HttpListenerException.ErrorCode 被带出
            Assert.Contains("netstat -ano", ex.Message);    // 排查提示
            Assert.Empty(server.EffectivePrefixes);
        }
        finally
        {
            occupant.Stop();
            occupant.Close();
        }
    }

    /// <summary>正常启动后对外暴露实际在听的前缀：强通配可用时是跨机可达形态，否则是回环降级形态（二者必居其一，
    /// 回环降级下 IsLoopbackOnly 为真——对端连不上本机，状态快照须能显示）。</summary>
    [Fact]
    public void NET15_正常启动_暴露实际生效的前缀()
    {
        if (_server.EffectivePrefixes.Any(p => p.StartsWith("http://+:", StringComparison.Ordinal)))
        {
            Assert.Equal(new[] { $"http://+:{_port}/hotha/" }, _server.EffectivePrefixes);
            Assert.False(_server.IsLoopbackOnly);
        }
        else
        {
            Assert.Equal(new[] { $"http://localhost:{_port}/hotha/", $"http://127.0.0.1:{_port}/hotha/" }, _server.EffectivePrefixes);
            Assert.True(_server.IsLoopbackOnly);
        }
    }

    // ========================= NET-04：命令通道不被大文件传输饿死 =========================

    /// <summary>本机一个「能自连成功」的非回环 IPv4 地址。.NET Framework 对回环地址的 ServicePoint 不限连接数
    /// （上限 2 只作用于真实网卡地址），复现「两条连接被慢 PUT 占满」必须用真实网卡地址——同机访问自己仍走
    /// 环回路径、不经防火墙。逐个地址做「监听 + 自连」验证：本机常有不可自连的虚拟适配器（连上去只会超时）。
    /// 没有可用地址的环境返回 null（用例退化为不含区分度的守卫）。</summary>
    private static string? LocalBindableLanAddress()
    {
        foreach (var (_, ip, _) in NetHelper.EnumerateIPv4())
        {
            if (!IPAddress.TryParse(ip, out var address) || IPAddress.IsLoopback(address)) continue;
            if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue; // APIPA：不是可用业务地址
            TcpListener? probe = null;
            TcpClient? self = null;
            try
            {
                probe = new TcpListener(address, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                self = new TcpClient();
                if (self.ConnectAsync(address, port).Wait(TimeSpan.FromSeconds(2)) && self.Connected)
                    return ip;
            }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException)
            {
                // 该地址当前不可绑定：试下一个
            }
            finally
            {
                self?.Dispose();
                probe?.Stop();
            }
        }
        return null;
    }

    /// <summary>
    /// 最小 HTTP/1.1 服务端（TcpListener）：不需要 URL ACL 与管理员权限，可以监听本机的真实网卡地址。
    /// PUT 只收请求头、回 100 Continue 后不读请求体（连接被这次 PUT 占住）；其余请求回 200 JSON。
    /// </summary>
    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly List<TcpClient> _clients = new();
        private readonly CancellationTokenSource _stop = new();
        private long _accepted;
        private long _heldPuts;
        private long _commands;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        /// <summary>已收完请求头并被占住的 PUT 连接数。</summary>
        /// <summary>已接受的连接数。</summary>
        public long Accepted => Interlocked.Read(ref _accepted);
        public long HeldPuts => Interlocked.Read(ref _heldPuts);
        /// <summary>收到的非 PUT 请求（集群命令）数。</summary>
        public long Commands => Interlocked.Read(ref _commands);

        public MiniHttpServer(IPAddress address)
        {
            _listener = new TcpListener(address, 0);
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
                using (client)
                {
                    var stream = client.GetStream();
                    var head = await ReadHeadAsync(stream);
                    if (head is null) return;
                    if (head.StartsWith("PUT ", StringComparison.Ordinal))
                    {
                        if (head.Contains("Expect: 100-continue", StringComparison.OrdinalIgnoreCase))
                        {
                            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                            await stream.WriteAsync(cont, 0, cont.Length);
                        }
                        Interlocked.Increment(ref _heldPuts);
                        await Task.Delay(Timeout.Infinite, _stop.Token); // 不读请求体：占住连接直到测试结束
                        return;
                    }
                    Interlocked.Increment(ref _commands);
                    var body = Encoding.UTF8.GetBytes("{\"ok\":true,\"error\":null}");
                    var head200 = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n");
                    await stream.WriteAsync(head200, 0, head200.Length);
                    await stream.WriteAsync(body, 0, body.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
            {
                // 连接被对端关闭 / 测试结束停机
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

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { /* 已停 */ }
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    try { client.Dispose(); } catch { /* 已关 */ }
                }
                _clients.Clear();
            }
        }
    }

    /// <summary>两个慢 PUT（请求头已发出、请求体被闸门扣住）占住数据连接期间，集群命令必须照常返回。
    /// 守卫用例：.NET Framework 4.x 目标进程默认不限连接数，修复前后都应通过；若运行环境的 connectionManagement
    /// 把每对端连接数压到 2 以下，本用例会变红。服务端用 <see cref="MiniHttpServer"/>：测试宿主通常非提权，
    /// HttpListener 只能监听回环。</summary>
    [Fact]
    public async Task NET04_两个慢PUT进行中_集群命令不被饿死()
    {
        var host = LocalBindableLanAddress() ?? "127.0.0.1";
        using var server = new MiniHttpServer(IPAddress.Parse(host));
        var client = new TransferClient(host, server.Port, Token);

        var local = Local("slow.bin");
        await FileCompat.WriteAllBytesAsync(local, new byte[2 * 1024 * 1024]);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); // 置位后永久放行

        async Task PushGated(string name)
        {
            var passed = 0;
            // 前 2 块放行，之后停在闸门：.NET 10 的 HttpClient 在首个请求体分块写出前不刷新请求头，
            // 第一块就挡住的话连接虽已建立、服务端却收不到请求头
            await client.PushStreamToPeerAsync(local, Peer(name), chunkBytes: 64 * 1024,
                chunkGate: (_, ct) => Interlocked.Increment(ref passed) <= 2 ? Task.CompletedTask : gate.Task.WaitAsync(TimeSpan.FromMinutes(2), ct),
                sourceMtimeUtc: null, sendChecksum: false, CancellationToken.None);
        }

        // 两个 PUT：服务端各占一条连接（数据面的两个慢传输）
        var pushes = new[] { PushGated("slow1.bin"), PushGated("slow2.bin") };
        var pushAll = Task.WhenAll(pushes);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && server.HeldPuts < 2) await Task.Delay(50);
        var diag = string.Join(" | ", pushes.Select((p, i) =>
            $"PUT{i}={p.Status}" + (p.IsFaulted ? $"({p.Exception!.GetBaseException().GetType().Name}: {p.Exception!.GetBaseException().Message})" : "")));
        Assert.True(server.HeldPuts >= 2, $"服务端只占住 {server.HeldPuts} 条 PUT 连接（host={host} port={server.Port} accepted={server.Accepted}）——测试前置失效：{diag}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 同地址同端口：命令与数据走同一对端。看门狗远小于既有 60s 命令预算
            var cmd = client.PeerTakeoverAsync(CancellationToken.None);
            var winner = await Task.WhenAny(cmd, Task.Delay(TimeSpan.FromSeconds(8)));
            Assert.True(ReferenceEquals(cmd, winner),
                $"两个慢 PUT 期间集群命令 8s 未返回（已等 {sw.Elapsed.TotalSeconds:0.0}s）——命令被数据连接饿死");
            Assert.Null(await cmd);
            Assert.Equal(1, server.Commands);
        }
        finally
        {
            // 测试服务端不读请求体，PUT 无法收尾：放行闸门并关停服务端，令推送以失败结束；带看门狗，不让用例挂起占住全局测试锁
            gate.SetResult(true);
            server.Dispose();
            var finished = await Task.WhenAny(pushAll, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.True(ReferenceEquals(pushAll, finished), "服务端关停后 20s 内 PUT 仍未结束");
            try { await pushAll; } catch { /* 连接被关：推送以失败收尾，属本用例的预期 */ }
        }
    }

    /// <summary>交付轨每对端连接数不低于文件同步并发所需的下限（只升不降；net10 轨本就无上限，仅 net4x 断言）。
    /// 断言对象是真实网卡地址的 ServicePoint。</summary>
    [Fact]
    public void NET04_net4x轨_对端连接上限高于并发推送数()
    {
#if NET10_0_OR_GREATER
        // SocketsHttpHandler 默认不限每服务器连接数，ServicePoint 不参与；本用例在 net10 轨为空跑哨兵
        Assert.True(true);
#else
        var host = LocalBindableLanAddress() ?? "127.0.0.1";
        _ = new TransferClient(host, _port, Token);
        var sp = ServicePointManager.FindServicePoint(new Uri($"http://{host}:{_port}/hotha/"));
        Assert.True(sp.ConnectionLimit >= TransferClient.MinConnectionLimit,
            $"交付轨对端 ServicePoint.ConnectionLimit={sp.ConnectionLimit}，低于并发下限：4 路并发推送都排不下");
#endif
    }
}
