using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ha.Core.Contracts;

namespace Ha.Net.Transfer;

/// <summary>
/// 增强传输能力（HTTP 通道实现；文件同步 Provider 按能力检测选用，未实现者退回基础 ISyncTransfer 路径）：
///  - 分块限速流式推送：每块先过调用方令牌桶再进请求流，消除「先等足整文件配额再全速突发」；
///  - PUT 保留源 mtime（X-HotHA-MTime）+ 内容 SHA256 校验（端到端完整性，不匹配服务端删半成品返 400）；
///  - 对端文件 SHA256 查询（verifyChecksum 全量比对模式用）；
///  - 受管根内目录递归删除（服务端强校验目标必须在申报根内，防误删）。
/// </summary>
public interface IEnhancedSyncTransfer
{
    /// <summary>
    /// 分块流式推送：chunkBytes&gt;0 且 chunkGate 非空时逐块限速（文件小于块大小退化为一次）；
    /// sourceMtimeUtc 透传对端落盘保留；sendChecksum=true 附 Content-SHA256 由服务端落盘校验。
    /// </summary>
    Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct);

    /// <summary>对端文件 SHA256（hex 大写）；不存在返回 null。</summary>
    Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct);

    /// <summary>递归删除对端目录。managedRoot=受管根（任务 DestDir），服务端校验目标严格在其内才执行。</summary>
    Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct);
}

/// <summary>
/// 跨节点数据通道：HTTP（HttpListener，轻量无 ASP.NET 依赖）。
/// 端点（Header X-HotHA-Token 鉴权，Token=集群密钥，安装向导生成，两节点一致）：
///   GET    /stat?path=...      → 文件元信息 JSON 或 404
///   GET    /list?dir=...       → 一层子项 JSON 数组
///   GET    /file?path=...      → 文件字节流
///   GET    /hash?path=...      → 文件 SHA256（分块流式计算，verifyChecksum 比对用）
///   PUT    /file?path=...      → 请求体写入（1MB 分块流式落盘临时文件+替换，原子；
///                                X-HotHA-MTime=源 mtime ticks 则落盘后保留；Content-SHA256 校验失败删半成品+400）
///   DELETE /file?path=...[&amp;recurse=1&amp;root=受管根] → 文件删除；目录需 recurse=1 且目标严格位于 root 内才递归删
///   POST   /mkdir?dir=...
///   POST   /peer/takeover      → 集群命令：本节点立即升主（手动倒换协调用）
///   POST   /peer/demote        → 集群命令：本节点降级（对端协调倒换用）
/// </summary>
public sealed class TransferServer : IAsyncDisposable
{
    private const int IoChunkBytes = 1024 * 1024; // 服务端流式 IO 块大小：内存占用与文件大小无关

    private HttpListener _listener = new();
    private readonly string _token;
    private readonly List<string> _prefixes;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly Func<Task<string?>>? _onPeerTakeover;
    private readonly Func<Task<string?>>? _onPeerDemote;

    public TransferServer(int port, string token,
        Func<Task<string?>>? onPeerTakeover = null,
        Func<Task<string?>>? onPeerDemote = null)
    {
        _token = token;
        _onPeerTakeover = onPeerTakeover;
        _onPeerDemote = onPeerDemote;
        // 前缀候选（构造期不探测——Prefixes.Add 不校验 URL ACL，探测无意义；Start 实测才知道）：
        //   ① 强通配 +：LocalSystem 服务，任意 Host 跨机可达
        //   ② localhost+127.0.0.1 双回环：非管理员降级。双前缀必须同挂——HttpListener 按 Host 头匹配，
        //      只挂 localhost 时客户端打 127.0.0.1 会被协议层 400（内核 HTML 错误页，不进 HandleAsync，实测排障代价高）
        _prefixes = new List<string>
        {
            $"http://+:{port}/hotha/",
            $"http://localhost:{port}/hotha/",
            $"http://127.0.0.1:{port}/hotha/"
        };
    }

    /// <summary>启动监听：先试强通配（LocalSystem 跨机可达），被 URL ACL 拒绝时降级双回环（同 listener 双前缀）。</summary>
    public void Start()
    {
        var attempts = new List<List<string>>
        {
            new() { _prefixes[0] },                 // ① 强通配
            _prefixes.Skip(1).ToList()               // ② 双回环（一组同挂）
        };
        foreach (var group in attempts)
        {
            if (group.Count == 0) continue;
            try
            {
                foreach (var p in group) _listener.Prefixes.Add(p);
                _listener.Start();
                _loop = Task.Run(AcceptLoopAsync);
                return;
            }
            catch (HttpListenerException)
            {
                try { _listener.Close(); } catch { /* 已关 */ }
                _listener = new HttpListener();
            }
        }
        throw new InvalidOperationException($"TransferServer 无法监听任何前缀: {string.Join(", ", _prefixes)}");
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) when (_cts.IsCancellationRequested) { break; }
            catch { await Task.Delay(500); continue; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            if (!string.Equals(ctx.Request.Headers["X-HotHA-Token"], _token, StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Close();
                return;
            }

            var rawPath = ctx.Request.QueryString?["path"];
            var path = Sanitize(rawPath ?? "");
            var dir = Sanitize(ctx.Request.QueryString?["dir"] ?? "");
            var op = $"{ctx.Request.HttpMethod} {ctx.Request.Url!.AbsolutePath}";

            switch (op)
            {
                case "GET /hotha/stat":
                    if (File.Exists(path))
                    {
                        var fi = new FileInfo(path);
                        // 键名对齐 RemoteFileInfo 契约（FullPath/Size）——客户端按属性名绑定，
                        // 旧键 FullName/Length 绑不上导致真实 HTTP 路径 FullPath=null、Size=0（审计 C4/C14 实测缺陷）
                        await WriteJsonAsync(ctx, new { FullPath = fi.FullName, IsDirectory = false, Size = fi.Length, fi.LastWriteTimeUtc });
                    }
                    else if (Directory.Exists(path))
                    {
                        var di = new DirectoryInfo(path);
                        await WriteJsonAsync(ctx, new { FullPath = di.FullName, IsDirectory = true, Size = 0L, di.LastWriteTimeUtc });
                    }
                    else { ctx.Response.StatusCode = 404; ctx.Response.Close(); }
                    break;

                case "GET /hotha/list":
                {
                    if (!Directory.Exists(dir)) { await WriteJsonAsync(ctx, Array.Empty<object>()); break; }
                    var items = new List<object>();
                    foreach (var fi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        items.Add(new
                        {
                            FullPath = fi.FullName,
                            IsDirectory = fi is DirectoryInfo,
                            Size = fi is FileInfo f ? f.Length : 0L,
                            fi.LastWriteTimeUtc
                        });
                    }
                    await WriteJsonAsync(ctx, items);
                    break;
                }

                case "GET /hotha/file":
                    if (!File.Exists(path)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
                    ctx.Response.ContentType = "application/octet-stream";
                    await using (var fs = File.OpenRead(path))
                        await fs.CopyToAsync(ctx.Response.OutputStream, _cts.Token);
                    ctx.Response.Close();
                    break;

                case "GET /hotha/hash":
                {
                    if (!File.Exists(path)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
                    // 分块流式计算：GB 级文件也不进内存（verifyChecksum 全量比对模式逐文件调用）
                    string hex;
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    {
                        await using (var fs = File.OpenRead(path))
                        {
                            var buf = new byte[IoChunkBytes];
                            int n;
                            while ((n = await fs.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                                sha.TransformBlock(buf, 0, n, null, 0);
                            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            hex = Convert.ToHexString(sha.Hash!);
                        }
                    }
                    await WriteJsonAsync(ctx, new { sha256 = hex });
                    break;
                }

                case "PUT /hotha/file":
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp = path + ".hotha.tmp";
                    try
                    {
                        var expectedSha = ctx.Request.Headers["Content-SHA256"];
                        string? actualSha = null;
                        await using (var fs = File.Create(tmp))
                        {
                            // 1MB 分块流式落盘（内存与文件大小无关）；带校验头时边收边算哈希
                            var buf = new byte[IoChunkBytes];
                            using var sha = !string.IsNullOrEmpty(expectedSha)
                                ? System.Security.Cryptography.SHA256.Create()
                                : null;
                            int n;
                            while ((n = await ctx.Request.InputStream.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                            {
                                await fs.WriteAsync(buf, 0, n, _cts.Token);
                                sha?.TransformBlock(buf, 0, n, null, 0);
                            }
                            if (sha is not null)
                            {
                                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                                actualSha = Convert.ToHexString(sha.Hash!);
                            }
                        }
                        if (actualSha is not null && !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                        {
                            // 内容校验失败：删半成品 + 400。旧版本文件不受影响（Move 未执行）；
                            // 失败重试由客户端既有批次机制承担
                            try { File.Delete(tmp); } catch { /* 尽力清理 */ }
                            ctx.Response.StatusCode = 400;
                            ctx.Response.ContentType = "application/json";
                            var msg = System.Text.Encoding.UTF8.GetBytes("{\"error\":\"SHA256 校验失败，半成品已删除\"}");
                            await ctx.Response.OutputStream.WriteAsync(msg);
                            ctx.Response.Close();
                            break;
                        }
                        File.Move(tmp, path, overwrite: true);
                        // 保留源 mtime：否则对端落盘时间=写入时刻，与源永不相等 → 服务重启后指纹丢失即整库重推
                        //（对齐拉取路径 File.SetLastWriteTimeUtc 的既有行为）
                        var mtimeTicks = ctx.Request.Headers["X-HotHA-MTime"];
                        if (long.TryParse(mtimeTicks, out var ticks) &&
                            ticks > DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
                            File.SetLastWriteTimeUtc(path, new DateTime(ticks, DateTimeKind.Utc));
                        await WriteJsonAsync(ctx, new { ok = true });
                    }
                    catch
                    {
                        try { File.Delete(tmp); } catch { /* 半成品清理尽力而为 */ }
                        throw; // 交外层统一 500
                    }
                    break;
                }

                case "DELETE /hotha/file":
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                    else if (Directory.Exists(path))
                    {
                        var recursive = string.Equals(ctx.Request.QueryString?["recurse"], "1", StringComparison.Ordinal);
                        if (recursive)
                        {
                            // 防误删闸门：目标必须严格位于调用方申报的受管根（=任务 DestDir）之下且非卷根。
                            // 通用文件通道不知道 job 布局，信任边界只能由「调用方申报 + 服务端校验」共同构成；
                            // 不带 root 或越界一律拒绝（400）
                            var root = Sanitize(ctx.Request.QueryString?["root"] ?? "").TrimEnd('\\');
                            var strictlyUnder = root.Length > 0 && path.Length > root.Length + 1 &&
                                path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
                            var volumeRoot = string.Equals(path.TrimEnd('\\'),
                                Path.GetPathRoot(path)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                            if (!strictlyUnder || volumeRoot)
                            {
                                ctx.Response.StatusCode = 400;
                                await WriteJsonAsync(ctx, new { ok = false, error = "拒绝递归删除：目标不在受管根内或为卷根" });
                                break;
                            }
                            Directory.Delete(path, recursive: true);
                        }
                        // 非递归目录 DELETE：保持历史语义（静默无操作，空目录由镜像比对收敛）
                    }
                    await WriteJsonAsync(ctx, new { ok = true });
                    break;
                }

                case "POST /hotha/mkdir":
                    Directory.CreateDirectory(dir);
                    await WriteJsonAsync(ctx, new { ok = true });
                    break;

                case "GET /hotha/info":
                    // 双机时间偏差检测材料（对端时钟；Token 鉴权已过）
                    await WriteJsonAsync(ctx, new { serverTimeUtc = DateTime.UtcNow, node = Environment.MachineName });
                    break;

                case "POST /hotha/peer/takeover":
                {
                    if (_onPeerTakeover is null) { ctx.Response.StatusCode = 501; ctx.Response.Close(); break; }
                    var err = await _onPeerTakeover();
                    await WriteJsonAsync(ctx, new { ok = err is null, error = err });
                    break;
                }

                case "POST /hotha/peer/demote":
                {
                    if (_onPeerDemote is null) { ctx.Response.StatusCode = 501; ctx.Response.Close(); break; }
                    var err = await _onPeerDemote();
                    await WriteJsonAsync(ctx, new { ok = err is null, error = err });
                    break;
                }

                default:
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    break;
            }
        }
        catch (Exception ex)
        {
            // 排障刚需：把服务端异常写到响应体（客户端 StatusErrorAsync 会带出），并尽力设 500
            try
            {
                var msg = System.Text.Encoding.UTF8.GetBytes($"{{\"serverError\":\"{ex.GetType().Name}: {ex.Message}\"}}");
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(msg, 0, msg.Length);
            }
            catch { /* 已写一半的响应只能放弃 */ }
            try { ctx.Response.Close(); } catch { /* 已关闭 */ }
        }
    }

    /// <summary>禁止路径穿越：必须是绝对路径且非设备路径。</summary>
    private static string Sanitize(string p)
    {
        var decoded = Uri.UnescapeDataString(p);
        if (string.IsNullOrWhiteSpace(decoded)) return decoded;
        var full = Path.GetFullPath(decoded);
        if (!Path.IsPathRooted(full) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException("非法路径");
        return full;
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, object obj)
    {
        ctx.Response.ContentType = "application/json";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* 关闭路径 */ }
        if (_loop is not null) { try { await _loop; } catch { /* 关闭路径 */ } }
        _cts.Dispose();
    }
}

/// <summary>传输/对端命令客户端（指向对端节点）。</summary>
public sealed class TransferClient : ISyncTransfer, IEnhancedSyncTransfer
{
    private readonly string _baseUrl;
    private readonly HttpClient _http;

    public TransferClient(string peerAddress, int port, string token)
    {
        _baseUrl = $"http://{peerAddress}:{port}/hotha";
        // 超时=无限，取消职责移交调用方 CancellationToken（所有请求都带 ct）：
        // 分块限速推送下，大文件+低速率的总时长远超任何固定超时（100GB@8Mbps≈27h），固定 30min 会误杀合法慢传输
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-HotHA-Token", token);
    }

    private static string Q(string s) => Uri.EscapeDataString(s);

    public async Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
    {
        var resp = await _http.GetAsync($"{_baseUrl}/file?path={Q(remotePath)}", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStreamAsync(ct);
    }

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct) =>
        // 基础路径（SQL 种子等调用方）：同样保留源 mtime；不做内容校验（多 GB 备份文件多读一遍代价高，
        // 且种子路径的完整性由数据库还原校验兜底）
        PushStreamToPeerAsync(localPath, remotePath, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: File.GetLastWriteTimeUtc(localPath), sendChecksum: false, ct);

    /// <summary>
    /// 分块流式推送。注意：本方法刻意不 ConfigureAwait(false)——调用方（文件同步 Provider）可能运行在
    /// 低优先级泵线程上，保留同步上下文让「先算哈希再重发」的读取延续也保持低优先级（IO 优先级控制）。
    /// </summary>
    public async Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct)
    {
        await using var fs = File.OpenRead(localPath); // FileStream 可 Seek：先流式算哈希再 seek 回起点重发（一遍打开两遍用）
        string? shaHex = null;
        if (sendChecksum)
        {
            fs.Position = 0;
            using var sha = System.Security.Cryptography.SHA256.Create();
            var buf = new byte[1024 * 1024];
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
                sha.TransformBlock(buf, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            shaHex = Convert.ToHexString(sha.Hash!);
            fs.Position = 0; // seek 回起点发送
        }

        Stream body = chunkGate is null || chunkBytes <= 0
            ? fs
            : new ChunkGatedStream(fs, chunkBytes, chunkGate);
        using var content = new StreamContent(body);
        // 必须显式 Content-Type：HttpListener 对无类型 PUT 体在部分系统返回 400
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = fs.Length; // 已知长度：免 chunked 分帧，服务端按长度收
        if (shaHex is not null)
            content.Headers.Add("Content-SHA256", shaHex); // 服务端落盘校验：不匹配删半成品 + 400
        if (sourceMtimeUtc.HasValue)
            content.Headers.Add("X-HotHA-MTime", sourceMtimeUtc.Value.Ticks.ToString()); // 对端落盘保留源 mtime

        using var resp = await _http.PutAsync($"{_baseUrl}/file?path={Q(remotePath)}", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"PUT {resp.StatusCode}: {TruncateBody(respBody)}");
        }
    }

    public async Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_baseUrl}/hash?path={Q(remotePath)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET hash", resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<HashResult>(cancellationToken: ct);
        return body?.Sha256;
    }

    public async Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct)
    {
        // recurse=1 + root 申报：服务端校验目标严格位于受管根内才执行递归删除（防误删闸门）
        using var resp = await _http.DeleteAsync($"{_baseUrl}/file?path={Q(remotePath)}&recurse=1&root={Q(managedRoot)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("DELETE dir", resp, ct);
    }

    private static string TruncateBody(string s) => s.Length <= 200 ? s : s[..200];

    public async Task<Ha.Core.Contracts.RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_baseUrl}/stat?path={Q(remotePath)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET stat", resp, ct);
        return await resp.Content.ReadFromJsonAsync<Ha.Core.Contracts.RemoteFileInfo>(cancellationToken: ct);
    }

    public async Task<List<Ha.Core.Contracts.RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_baseUrl}/list?dir={Q(remoteDir)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET list", resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Ha.Core.Contracts.RemoteFileInfo>>(cancellationToken: ct)
               ?? new List<Ha.Core.Contracts.RemoteFileInfo>();
    }

    public async Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await _http.DeleteAsync($"{_baseUrl}/file?path={Q(remotePath)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("DELETE file", resp, ct);
    }

    public async Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        using var resp = await _http.PostAsync($"{_baseUrl}/mkdir?dir={Q(remoteDir)}", content: null, ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("POST mkdir", resp, ct);
    }

    /// <summary>统一状态码异常（带端点名与响应体，实测排障刚需）。</summary>
    private static async Task<Exception> StatusErrorAsync(string op, HttpResponseMessage resp, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);
        return new InvalidOperationException($"{op} {resp.StatusCode}: {TruncateBody(body)}");
    }

    /// <summary>命令对端立即升主（手动倒换协调）。返回 null=成功。</summary>
    public async Task<string?> PeerTakeoverAsync(CancellationToken ct)
    {
        using var resp = await _http.PostAsync($"{_baseUrl}/peer/takeover", content: null, ct);
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct);
        return body?.Error;
    }

    /// <summary>命令对端降级。返回 null=成功。</summary>
    public async Task<string?> PeerDemoteAsync(CancellationToken ct)
    {
        using var resp = await _http.PostAsync($"{_baseUrl}/peer/demote", content: null, ct);
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct);
        return body?.Error;
    }

    private sealed record PeerCmdResult(bool Ok, string? Error);

    private sealed record HashResult(string? Sha256);
}

/// <summary>
/// 按块限速的只读流包装（PUT 请求体方向）：HttpClient 拉取时每次至多放行一个块，块首先过令牌桶（gate）
/// 再返回数据——实现「边发边限速」，而不是「先攒足整文件配额再全速突发」。仅支持异步读。
/// </summary>
internal sealed class ChunkGatedStream : Stream
{
    private readonly Stream _inner;
    private readonly long _chunkBytes;
    private readonly Func<long, CancellationToken, Task> _gate;
    private long _leftInChunk;

    public ChunkGatedStream(Stream inner, long chunkBytes, Func<long, CancellationToken, Task> gate)
    {
        _inner = inner;
        _chunkBytes = Math.Max(1, chunkBytes);
        _gate = gate;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false; // 不可 Seek：防上层倒退读取绕过限速
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(new Memory<byte>(buffer, offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_leftInChunk == 0)
        {
            var leftInFile = _inner.Length - _inner.Position;
            if (leftInFile <= 0) return 0;
            var chunk = (int)Math.Min(_chunkBytes, leftInFile); // 文件小于块大小 → 一次等待一次发完
            await _gate(chunk, cancellationToken);               // 先过令牌桶，再放行这一块
            _leftInChunk = chunk;
        }
        var toRead = (int)Math.Min(buffer.Length, _leftInChunk);
        var n = await _inner.ReadAsync(buffer[..toRead], cancellationToken);
        _leftInChunk -= n;
        return n;
    }
}
