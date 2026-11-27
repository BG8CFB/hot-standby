using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Tests;

/// <summary>
/// HTTP 传输通道真机回环测试（审计缺陷 C4/C14 回归）：TransferServer + TransferClient
/// 走真实 localhost HTTP（每测试实例随机空闲端口 + 独立临时目录），与 FileSyncTests 的
/// 内存 FakeTransfer 互补——验证线上实际走的那条 HTTP 路径：
///  Token 鉴权（错误/缺失全端点 401 且无副作用）、PUT 落盘与 X-HotHA-MTime 保留、
///  GET /hash 正确 SHA256、PUT Content-SHA256 校验失败（400 + 半成品清理 + 旧版本保留）、
///  递归删除受管根闸门（根内放行 / 越界·前缀兄弟·无申报·卷根拒绝）、
///  ChunkGatedStream 分块限速（块边界精确、限速下限、内容一致）、大文件多分块 round-trip、
///  向导配对端点 POST /hotha/pair（免集群 Token 凭一次性配对码鉴权：正确码下发镜像配置、
///  错误码 403、一次性、未挂 onPair 的服务端 404、配对豁免不放松其他端点 Token 门）。
/// </summary>
public sealed class TransferChannelTests : IAsyncLifetime
{
    private const string Token = "hotha-transfer-channel-test-token";

    private string _root = null!;        // 临时根：peer\ 模拟对端磁盘，local\ 放本侧源文件
    private string _peerDir = null!;
    private TransferServer _server = null!;
    private TransferClient _client = null!;
    private HttpClient _raw = null!;     // 不带默认 Token 的原始客户端（手工加头，测 401/闸门原始语义）
    private int _port;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "hotha-tc-tests-" + Guid.NewGuid().ToString("N"));
        _peerDir = Path.Combine(_root, "peer");
        Directory.CreateDirectory(_peerDir);
        Directory.CreateDirectory(Path.Combine(_root, "local"));

        // 端口探测（绑定→读取→释放）与真实监听之间存在极小抢占窗口：失败换口重试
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
        try { Directory.Delete(_root, recursive: true); } catch { /* 尽力清理 */ }
    }

    private string Peer(string rel) => Path.Combine(_peerDir, rel);
    private string Local(string rel) => Path.Combine(_root, "local", rel);

    /// <summary>探测一个空闲 TCP 端口（绑定端口 0 由内核分配→读取→立即释放），避免与并行测试/本机服务撞口。</summary>
    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    // ========================= Token 正确：基础端点 round-trip =========================

    /// <summary>PUT 基础路径（PushToPeerAsync）：对端自动建父目录落盘、逐字节一致、
    /// 源 mtime 经 X-HotHA-MTime 保留（否则服务重启后指纹丢失会整库重推）、删除生效。</summary>
    [Fact]
    public async Task PUT基础路径_对端落盘_保留源Mtime_删除生效()
    {
        var local = Local("a 数据.bin"); // 故意带中文与空格：覆盖 URL 转义往返
        var bytes = "hello hot-standby 推送内容"u8.ToArray();
        var mtime = new DateTime(2020, 5, 4, 3, 2, 1, 123, DateTimeKind.Utc).AddTicks(4567);
        await FileCompat.WriteAllBytesAsync(local, bytes);
        File.SetLastWriteTimeUtc(local, mtime);

        var remote = Peer("sub\\a 数据.bin"); // 父目录不存在：PUT 应自动创建（反斜杠：FullName 不归一正斜杠，round-trip 才严格相等）
        await _client.PushToPeerAsync(local, remote, CancellationToken.None);

        Assert.True(Directory.Exists(Peer("sub")));
        Assert.True(File.Exists(remote));
        Assert.Equal(bytes.Length, new FileInfo(remote).Length);
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(remote)); // 落盘侧：精确到 tick

        var stat = await _client.StatOnPeerAsync(remote, CancellationToken.None);
        Assert.NotNull(stat);
        Assert.False(stat!.IsDirectory);
        Assert.Equal(mtime, stat.LastWriteTimeUtc); // 通道往返（JSON 序列化）后仍精确到 tick
        // 契约断言（曾实测服务端键名 FullName/Length 与 RemoteFileInfo(FullPath/Size) 绑不上 → null/0，已修）
        Assert.Equal(remote, stat.FullPath);
        Assert.Equal(bytes.Length, stat.Size);

        using (var rs = await _client.OpenReadFromPeerAsync(remote, CancellationToken.None))
        using (var ms = new MemoryStream())
        {
            await rs.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
        }

        await _client.DeleteOnPeerAsync(remote, CancellationToken.None);
        Assert.Null(await _client.StatOnPeerAsync(remote, CancellationToken.None));
    }

    /// <summary>MKDIR/LIST/STAT round-trip：递归建目录、单层列举（目录/文件标志与大小）、
    /// 目录与文件元信息查询、缺失文件 stat/hash 返回 null、缺失目录列举返回空（接口约定）。</summary>
    [Fact]
    public async Task MKDIR与LIST与STAT_基本RoundTrip_缺失文件stat为空_缺失目录列举报404()
    {
        var dir = Peer("lvl1\\lvl2");
        await _client.MkdirOnPeerAsync(dir, CancellationToken.None); // 递归建目录
        Assert.True(Directory.Exists(dir));

        await FileCompat.WriteAllBytesAsync(Peer("lvl1\\f1.txt"), "f1"u8.ToArray());
        await FileCompat.WriteAllBytesAsync(Peer("lvl1\\lvl2\\f2.txt"), "f2-content"u8.ToArray());

        var items = await _client.ListOnPeerAsync(Peer("lvl1"), CancellationToken.None);
        Assert.Equal(2, items.Count);
        var f1 = Assert.Single(items, i => !i.IsDirectory);
        // 契约断言（曾实测 list 键名 FullName 与 FullPath 绑不上 → null，已修）
        Assert.Equal(Peer("lvl1\\f1.txt"), f1.FullPath);
        Assert.Equal(2, f1.Size);
        Assert.True(Assert.Single(items, i => i.IsDirectory).Size == 0); // 目录条目大小恒为 0

        var statDir = await _client.StatOnPeerAsync(dir, CancellationToken.None);
        Assert.NotNull(statDir);
        Assert.True(statDir!.IsDirectory);

        // 接口约定：缺失文件的 stat 返回 null；缺失目录的列举必须报错而不是「空清单」——
        // 备拉比对把空清单当成完整结果，会据此把本地对应子树判为多余并删除
        Assert.Null(await _client.StatOnPeerAsync(Peer("no-such.bin"), CancellationToken.None));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.ListOnPeerAsync(Peer("no-such-dir"), CancellationToken.None));
        Assert.Contains("NotFound", ex.Message);
        Assert.True(Directory.Exists(dir)); // 上面的失败不影响已存在的目录
        Assert.Equal(2, (await _client.ListOnPeerAsync(Peer("lvl1"), CancellationToken.None)).Count);
    }

    /// <summary>GET /hash：返回对端文件 SHA256（hex 大写），与本地计算一致；
    /// 1.5MB 跨过服务端 1MB 流式哈希分块；sendChecksum=true 同时覆盖 Content-SHA256 校验路径。</summary>
    [Fact]
    public async Task GET_hash_跨分块返回正确SHA256()
    {
        var local = Local("hash 目标.bin");
        var data = new byte[1536 * 1024]; // 1.5MB > 服务端 1MB IO 分块
        new Random(7).NextBytes(data);
        await FileCompat.WriteAllBytesAsync(local, data);

        var remote = Peer("hash 目标.bin");
        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: null, sendChecksum: true, CancellationToken.None);

        Assert.Equal(HexCompat.ToHexString(HashCompat.Sha256HashData(data)),
            await _client.GetPeerSha256Async(remote, CancellationToken.None)); // hex 大写
        Assert.Null(await _client.GetPeerSha256Async(Peer("不存在.bin"), CancellationToken.None)); // 404→null
    }

    // ========================= Token 错误/缺失：全端点 401 =========================

    /// <summary>Token 错误或缺失：所有端点（含集群命令与 PUT）在进入任何业务逻辑前 401，
    /// 且不产生落盘副作用。</summary>
    [Fact]
    public async Task Token错误或缺失_全部端点返回401且无副作用()
    {
        var baseUri = $"http://127.0.0.1:{_port}/hotha";
        var path = Uri.EscapeDataString(Peer("x.bin"));
        var forbiddenDir = Uri.EscapeDataString(Peer("不应被创建"));

        var cases = new List<(HttpMethod Method, string Url)>
        {
            (HttpMethod.Get, $"{baseUri}/stat?path={path}"),
            (HttpMethod.Get, $"{baseUri}/list?dir={Uri.EscapeDataString(_peerDir)}"),
            (HttpMethod.Get, $"{baseUri}/file?path={path}"),
            (HttpMethod.Get, $"{baseUri}/hash?path={path}"),
            (HttpMethod.Get, $"{baseUri}/info"),
            (HttpMethod.Post, $"{baseUri}/mkdir?dir={forbiddenDir}"),
            (HttpMethod.Post, $"{baseUri}/peer/takeover"),
            (HttpMethod.Post, $"{baseUri}/peer/demote"),
            (HttpMethod.Post, $"{baseUri}/peer/switchover"),
            (HttpMethod.Post, $"{baseUri}/peer/promote"),
            (HttpMethod.Post, $"{baseUri}/config-sync"),
            (HttpMethod.Get, $"{baseUri}/partstat?path={path}"),
            (HttpMethod.Delete, $"{baseUri}/file?path={path}"),
            (HttpMethod.Put, $"{baseUri}/file?path={path}"),
        };
        foreach (var (method, url) in cases)
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Add("X-HotHA-Token", "wrong-token");
            if (method == HttpMethod.Put)
            {
                req.Content = new ByteArrayContent("junk"u8.ToArray());
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }
            using var resp = await _raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 无 Token 头同样拒收
        using var noToken = await _raw.GetAsync($"{baseUri}/stat?path={path}");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        // 拒收不得产生副作用：既没建目录也没落文件，也没有半成品
        Assert.False(Directory.Exists(Peer("不应被创建")));
        Assert.False(File.Exists(Peer("x.bin")));
        Assert.Empty(Directory.GetFiles(_peerDir, "*", SearchOption.AllDirectories));
    }

    // ========================= PUT 内容 SHA256 校验失败：400 + 半成品保留（断点续传语义） =========================

    /// <summary>PUT 请求体与 Content-SHA256 声明不符（传输中内容被篡改的场景）：
    /// 400 + 错误信息可观测、旧版本文件原样保留（Move 未执行）、半成品保留供断点续传
    /// （2026-10-20 语义演进：断点续传引入后失败半成品是续传资产，不再删除；对账扫描会跳过
    /// .hotha.tmp，下次同文件 PUT 续传或覆盖自愈）。</summary>
    [Fact]
    public async Task PUT内容SHA256不符_返回400_半成品保留供续传_旧版本保留()
    {
        var remote = Peer("keep.bin");
        var old = "OLD-CONTENT-旧版本"u8.ToArray();
        await FileCompat.WriteAllBytesAsync(remote, old); // 模拟对端已持有的上一版本

        using var req = new HttpRequestMessage(HttpMethod.Put,
            $"http://127.0.0.1:{_port}/hotha/file?path={Uri.EscapeDataString(remote)}");
        req.Headers.Add("X-HotHA-Token", Token);
        req.Content = new ByteArrayContent("TAMPERED-BODY-内容被篡改"u8.ToArray());
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.Add("Content-SHA256",
            HexCompat.ToHexString(HashCompat.Sha256HashData("OTHER-DATA"u8.ToArray()))); // 声明的是别的内容的哈希

        using var resp = await _raw.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("SHA256", await resp.Content.ReadAsStringAsync()); // 客户端异常链路可观测

        Assert.Equal(old, await FileCompat.ReadAllBytesAsync(remote)); // 旧版本保留（Move 未执行）
        // 半成品保留（断点续传资产；对账扫描跳过 .hotha.tmp 不参与镜像与删除传播）
        Assert.NotEmpty(Directory.GetFiles(_peerDir, "*.hotha.tmp", SearchOption.AllDirectories));
    }

    // ========================= 递归删除受管根闸门 =========================

    /// <summary>目标严格位于申报受管根内 → 递归删除成功且只删目标本身；
    /// 越界目标与「目标=受管根本身」均拒绝且原样保留。</summary>
    [Fact]
    public async Task 递归删除_受管根内放行_越界与根本身拒绝且不误删()
    {
        var root = Peer("m\\rootA");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(Path.Combine(sub, "nested"));
        await FileCompat.WriteAllBytesAsync(Path.Combine(sub, "a.txt"), "a"u8.ToArray());
        await FileCompat.WriteAllBytesAsync(Path.Combine(sub, "nested\\b.txt"), "b"u8.ToArray());
        var outside = Peer("m\\outside");
        Directory.CreateDirectory(outside);
        await FileCompat.WriteAllBytesAsync(Path.Combine(outside, "keep.txt"), "keep"u8.ToArray());

        await _client.DeleteDirOnPeerAsync(sub, root, CancellationToken.None); // 根内：放行
        Assert.False(Directory.Exists(sub));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt"))); // 只删申报目标，不殃及邻居

        // 越界（目标在申报根之外）：拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.DeleteDirOnPeerAsync(outside, root, CancellationToken.None));
        Assert.True(Directory.Exists(outside));

        // 目标=受管根本身：不算「严格位于其内」，拒绝（防把整个 DestDir 连锅端）
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.DeleteDirOnPeerAsync(root, root, CancellationToken.None));
        Assert.True(Directory.Exists(root));
    }

    /// <summary>闸门对抗性场景：前缀兄弟目录（rootA vs rootAB）不得骗过前缀判断；
    /// 不带 root 申报的裸递归删除拒绝；卷根无论如何拒绝；
    /// 非递归目录 DELETE 为静默无操作（历史语义：空目录由镜像比对收敛，按实现断言）。</summary>
    [Fact]
    public async Task 递归删除_前缀兄弟无申报卷根_均拒绝_非递归目录静默无操作()
    {
        var rootA = Peer("g\\rootA");
        var target = Path.Combine(Peer("g\\rootAB"), "sub"); // 前缀兄弟：rootAB 不是 rootA 的子目录
        Directory.CreateDirectory(target);
        await FileCompat.WriteAllBytesAsync(Path.Combine(target, "x.txt"), "x"u8.ToArray());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.DeleteDirOnPeerAsync(target, rootA, CancellationToken.None));
        Assert.True(Directory.Exists(target)); // 原样保留

        using (var req = new HttpRequestMessage(HttpMethod.Delete,
            $"http://127.0.0.1:{_port}/hotha/file?path={Uri.EscapeDataString(target)}&recurse=1"))
        {
            req.Headers.Add("X-HotHA-Token", Token); // 不带 root 申报：拒绝
            using var resp = await _raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        Assert.True(Directory.Exists(target));

        using (var req = new HttpRequestMessage(HttpMethod.Delete,
            $"http://127.0.0.1:{_port}/hotha/file?path={Uri.EscapeDataString(Path.GetPathRoot(_peerDir)!)}" +
            $"&recurse=1&root={Uri.EscapeDataString(_peerDir)}"))
        {
            req.Headers.Add("X-HotHA-Token", Token); // 卷根（如 C:\）：无论如何拒绝
            using var resp = await _raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        using (var req = new HttpRequestMessage(HttpMethod.Delete,
            $"http://127.0.0.1:{_port}/hotha/file?path={Uri.EscapeDataString(target)}"))
        {
            req.Headers.Add("X-HotHA-Token", Token); // 非递归目录 DELETE：静默无操作但成功返回
            using var resp = await _raw.SendAsync(req);
            Assert.True(resp.IsSuccessStatusCode);
        }
        Assert.True(Directory.Exists(target)); // 目录仍在
    }

    // ========================= ChunkGatedStream 分块限速 =========================

    /// <summary>ChunkGatedStream 直测（internal，经仓库级 InternalsVisibleTo 可见）：
    /// 每块先过闸再放行、块大小精确（10 字节 @ 块 4 → 4/4/2）、EOF 不再过闸、
    /// 块内多次小读不重复过闸、CanSeek=false 防 Seek 倒退绕过限速。</summary>
    [Fact]
    public async Task ChunkGatedStream_直测_块边界精确_EOF不过闸_不可Seek()
    {
        var payload = new byte[10];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i + 1);

        var gateSizes = new List<long>();
        using (var s = new ChunkGatedStream(new MemoryStream(payload), chunkBytes: 4,
                         (n, ct) => { gateSizes.Add(n); return Task.CompletedTask; }))
        {
            Assert.True(s.CanRead);
            Assert.False(s.CanSeek);
            Assert.Equal(payload.Length, s.Length);
            Assert.Throws<NotSupportedException>(() => s.Seek(0, SeekOrigin.Begin));

            var buf = new byte[8]; // 缓冲大于块：一次也只放行一个块
            var read = new List<byte>();
            int n;
            while ((n = await s.ReadAsync(buf, 0, buf.Length, CancellationToken.None)) > 0)
                for (var i = 0; i < n; i++) read.Add(buf[i]);
            Assert.Equal(payload, read);
            Assert.Equal(0, await s.ReadAsync(buf, 0, buf.Length, CancellationToken.None)); // EOF：不再过闸
        }
        Assert.Equal(new long[] { 4, 4, 2 }, gateSizes); // 10 = 4+4+2，块边界即闸门边界

        // 块内小读拆分：读缓冲 3 < 块 4 → 第二次读继续消耗同一块（不重复过闸）
        var gateSizes2 = new List<long>();
        using (var s = new ChunkGatedStream(new MemoryStream(payload), chunkBytes: 4,
                         (n, ct) => { gateSizes2.Add(n); return Task.CompletedTask; }))
        {
            var buf = new byte[3];
            var sizes = new List<int>();
            int n;
            while ((n = await s.ReadAsync(buf, 0, buf.Length, CancellationToken.None)) > 0) sizes.Add(n);
            Assert.Equal(new[] { 3, 1, 3, 1, 2 }, sizes); // 4=(3+1)、4=(3+1)、2
            Assert.Equal(new long[] { 4, 4, 2 }, gateSizes2);
        }

        // 文件小于块大小：退化为一次等待一次发完（尾块语义）
        var gateSizes3 = new List<long>();
        using (var s = new ChunkGatedStream(new MemoryStream("tiny"u8.ToArray()), chunkBytes: 64 * 1024,
                         (n, ct) => { gateSizes3.Add(n); return Task.CompletedTask; }))
        {
            var buf = new byte[64 * 1024];
            Assert.Equal(4, await s.ReadAsync(buf, 0, buf.Length, CancellationToken.None));
        }
        Assert.Equal(new long[] { 4 }, gateSizes3);
    }

    /// <summary>分块限速推送端到端：200KB@64KB → 闸门按 4/4/64+8KB 精确调用；
    /// 每块 40ms 令牌延迟 → 总耗时存在理论下限（4 块 ≥160ms，留抖动余量）；
    /// 内容经限速流后端到端一致（sendChecksum 同时覆盖校验路径）。</summary>
    [Fact]
    public async Task ChunkGatedStream_端到端_分块边界与限速下限_内容一致()
    {
        var local = Local("gated.bin");
        var data = new byte[200 * 1024];
        CryptoCompat.Shared.NextBytes(data);
        await FileCompat.WriteAllBytesAsync(local, data);

        var chunks = new List<long>();
        var sw = Stopwatch.StartNew();
        await _client.PushStreamToPeerAsync(local, Peer("gated.bin"), chunkBytes: 64 * 1024,
            chunkGate: async (n, ct) => { chunks.Add(n); await Task.Delay(40, ct); }, // 每块 40ms 令牌延迟
            sourceMtimeUtc: null, sendChecksum: true, CancellationToken.None);
        sw.Stop();

        Assert.Equal(new long[] { 65536, 65536, 65536, 8192 }, chunks); // 200KB = 64+64+64+8
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(130),
            $"限速流总耗时 {sw.Elapsed} 未达到 4 块 ×40ms 令牌延迟的理论下限"); // 160ms 留 30ms 余量
        Assert.Equal(data, await FileCompat.ReadAllBytesAsync(Peer("gated.bin"))); // 端到端逐字节一致
    }

    // ========================= 向导配对端点 POST /hotha/pair =========================

    /// <summary>在独立端口起一个「主节点」形态的服务端（onPair = PairingService 校验 + 返回镜像配置），
    /// 模拟 Ha.Agent 的真实接线（Program.cs GrantJoin）。返回 (server, port, code)。</summary>
    private static (TransferServer Server, int Port, string Code) StartPairServer()
    {
        var pairing = new PairingService();
        var code = pairing.IssueCode();
        var grant = new ClusterConfig
        {
            Name = "pair-test-cluster",
            PreferPrimary = false,                                  // 镜像反演：加入方做备
            Self = new NodeInfo { Name = "NODE-B", PeerAddress = "192.0.2.9", LocalAddress = "192.0.2.10" },
            Peer = new NodeInfo { Name = "NODE-A", PeerAddress = "192.0.2.9", LocalAddress = "192.0.2.9" },
            Vip = new VipConfig { Ip = "192.0.2.50", PrefixLength = 24 },
            PairingToken = "pair-test-cluster-token-32bytes-minimum!!"
        };
        for (var attempt = 0; ; attempt++)
        {
            var port = GetFreeTcpPort();
            var candidate = new TransferServer(port, "cluster-token-A",
                onPair: (c, _) => pairing.TryConsume(c) ? grant : null);
            try { candidate.Start(); return (candidate, port, code); }
            catch (InvalidOperationException) when (attempt < 2) { /* 端口被抢：换口重试 */ }
        }
    }

    /// <summary>正确码换取镜像配置（字段含 PairingToken 完整往返）、同一码二次拒绝（一次性）、
    /// 错误码 403 带中文指引。JoinClusterAsync 不携带集群 Token——配对端点的免 Token 语义由此覆盖。</summary>
    [Fact]
    public async Task 配对端点_正确码换镜像配置_一次性_错误码403()
    {
        var (server, port, code) = StartPairServer();
        await using var _ = server;

        var (ok, cfg, err) = await TransferClient.JoinClusterAsync("127.0.0.1", port, code);
        Assert.True(ok, $"加入应成功: {err}");
        Assert.NotNull(cfg);
        Assert.Equal("pair-test-cluster", cfg!.Name);
        Assert.False(cfg.PreferPrimary);                                   // 镜像反演：B 做备
        Assert.Equal("192.0.2.9", cfg.Peer.PeerAddress);                   // B 视角的对端 = A
        Assert.Equal("pair-test-cluster-token-32bytes-minimum!!", cfg.PairingToken); // Token 随配置下发（B 侧采纳）

        var (ok2, cfg2, err2) = await TransferClient.JoinClusterAsync("127.0.0.1", port, code);
        Assert.False(ok2, "同一码第二次必须拒绝（一次性）");
        Assert.Null(cfg2);
        Assert.Contains("配对码无效或已过期", err2);

        var (ok3, _, err3) = await TransferClient.JoinClusterAsync("127.0.0.1", port, "WRONGWRONG");
        Assert.False(ok3);
        Assert.Contains("配对码无效或已过期", err3);
    }

    /// <summary>未挂 onPair 的服务端（本测试类主服务端即此形态）对 /pair 返回 404 →
    /// 客户端语义化为「对端版本过旧」提示；且配对端点的存在不放松其他端点的 Token 门
    /// （无 Token 打 /info 仍 401，已在 Token错误或缺失 用例覆盖，此处针对本端口再核一次）。</summary>
    [Fact]
    public async Task 配对端点_未挂onPair返回404语义化为版本过旧_其他端点仍需Token()
    {
        // 主服务端（无 onPair）：/pair → 404
        var (ok, _, err) = await TransferClient.JoinClusterAsync("127.0.0.1", _port, "ANYSUCH8");
        Assert.False(ok);
        Assert.Contains("版本过旧", err);

        // 同端口其他端点 Token 门不受影响
        using var resp = await _raw.GetAsync($"http://127.0.0.1:{_port}/hotha/info");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    /// <summary>Token 热刷新（Func provider 构造重载）：服务端运行中 provider 换值后，
    /// 下一请求即用新 Token 判定（旧 401 / 新 200）——备节点向导在线采纳新 Token 后
    /// 免重启服务的实现依据。</summary>
    [Fact]
    public async Task Token热刷新_Func按请求生效()
    {
        var current = "token-phase-1";
        TransferServer? server = null;
        var port = 0;
        for (var attempt = 0; ; attempt++)
        {
            port = GetFreeTcpPort();
            var candidate = new TransferServer(port, () => current);
            try { candidate.Start(); server = candidate; break; }
            catch (InvalidOperationException) when (attempt < 2) { /* 端口被抢：换口重试 */ }
        }
        try
        {
            using var old1 = await _raw.SendAsync(WithToken($"http://127.0.0.1:{port}/hotha/info", "token-phase-1"));
            Assert.True(old1.IsSuccessStatusCode, "旧 Token 阶段应通过");
            current = "token-phase-2"; // 运行中切换（模拟 token.txt 被向导采纳覆写）
            using var old2 = await _raw.SendAsync(WithToken($"http://127.0.0.1:{port}/hotha/info", "token-phase-1"));
            Assert.Equal(HttpStatusCode.Unauthorized, old2.StatusCode);
            using var now1 = await _raw.SendAsync(WithToken($"http://127.0.0.1:{port}/hotha/info", "token-phase-2"));
            Assert.True(now1.IsSuccessStatusCode, "新 Token 阶段应通过（无需重启服务端）");
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
        }
    }

    private static HttpRequestMessage WithToken(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-HotHA-Token", token);
        return req;
    }

    // ========================= 大文件：跨多个分块阈值 =========================

    /// <summary>3MB 文件（> 客户端 1MB 分块与服务端 1MB IO 块）PUT round-trip：
    /// 闸门按整块调用 3 次，对端大小/mtime/SHA256/逐字节内容与本地一致。</summary>
    [Fact]
    public async Task 大文件_跨多个分块_PUT_RoundTrip内容一致()
    {
        var local = Local("big.bin");
        var data = new byte[3 * 1024 * 1024];
        new Random(20260101).NextBytes(data); // 固定种子：失败可复现
        await FileCompat.WriteAllBytesAsync(local, data);
        var mtime = new DateTime(2019, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(123_4567);

        var chunks = new List<long>();
        var remote = Peer("big\\deep\\big.bin"); // 父目录不存在：PUT 自动建
        await _client.PushStreamToPeerAsync(local, remote, chunkBytes: 1024 * 1024,
            chunkGate: (n, ct) => { chunks.Add(n); return Task.CompletedTask; },
            sourceMtimeUtc: mtime, sendChecksum: true, CancellationToken.None);

        Assert.Equal(new long[] { 1024 * 1024, 1024 * 1024, 1024 * 1024 }, chunks);

        var stat = await _client.StatOnPeerAsync(remote, CancellationToken.None);
        Assert.NotNull(stat);
        Assert.False(stat!.IsDirectory);
        Assert.Equal(data.Length, new FileInfo(remote).Length); // 落盘侧大小
        Assert.Equal(data.Length, stat!.Size); // 契约断言（曾实测恒 0：键名 Length 绑不上 Size，已修）
        Assert.Equal(mtime, stat.LastWriteTimeUtc); // mtime 经通道保留

        Assert.Equal(HexCompat.ToHexString(HashCompat.Sha256HashData(data)),
            await _client.GetPeerSha256Async(remote, CancellationToken.None)); // GET /hash 一致

        using var rs = await _client.OpenReadFromPeerAsync(remote, CancellationToken.None); // GET /file 回读
        using var ms = new MemoryStream();
        await rs.CopyToAsync(ms);
        Assert.Equal(data, ms.ToArray());
    }
}
