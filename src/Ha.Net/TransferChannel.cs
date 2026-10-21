using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Support;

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
    /// sourceMtimeUtc 透传对端落盘保留；sendChecksum=true 附 Content-SHA256（恒为完整文件哈希）由服务端落盘校验。
    /// resumeFrom&gt;0 时从该字节偏续传（本地 Skip 前缀；服务端对齐半成品追加；Content-SHA256 仍覆盖完整文件）。
    /// </summary>
    Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom = 0);

    /// <summary>对端文件 SHA256（hex 大写）；不存在返回 null。</summary>
    Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct);

    /// <summary>
    /// 断点续传探测：对端 PUT 半成品的 (长度, 头 1MB SHA256)。
    /// null=无半成品或对端版本过旧（统一回退整传，能力探测式兼容，无版本协商）。
    /// </summary>
    Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct);

    /// <summary>递归删除对端目录。managedRoot=受管根（任务 DestDir），服务端校验目标严格在其内才执行。</summary>
    Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct);
}

/// <summary>对端 PUT 半成品状态（GetPeerPartStatAsync 产物；Size=已落盘字节数，HeadSha256=前 1MB 哈希）。</summary>
public sealed record PeerPartStat(long Size, string HeadSha256);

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
///   POST   /pair               → 向导配对（免集群 Token：一次性配对码鉴权，见 onPair）
/// </summary>
public sealed class TransferServer : IAsyncDisposable
{
    private const int IoChunkBytes = 1024 * 1024; // 服务端流式 IO 块大小：内存占用与文件大小无关

    private HttpListener _listener = new();
    private readonly Func<string> _token;
    private readonly List<string> _prefixes;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly Func<Task<string?>>? _onPeerTakeover;
    private readonly Func<Task<string?>>? _onPeerDemote;
    /// <summary>配对授权回调：(code, sourceIp) → 镜像配置或 null(403)。sourceIp=加入请求的来源地址，
    /// Ha.Agent 侧据此回写本机对端地址（对端预填占位/留空的自动纠偏，见 GrantJoin）。</summary>
    private readonly Func<string?, string?, Ha.Core.Models.ClusterConfig?>? _onPair;

    /// <summary>固定 Token 便捷构造（既有调用方/测试兼容）。热刷新场景用 Func 重载。</summary>
    public TransferServer(int port, string token,
        Func<Task<string?>>? onPeerTakeover = null,
        Func<Task<string?>>? onPeerDemote = null,
        Func<string?, string?, Ha.Core.Models.ClusterConfig?>? onPair = null)
        : this(port, () => token, onPeerTakeover, onPeerDemote, onPair)
    {
    }

    /// <summary>
    /// Token 按请求经 provider 解析（默认构造形态）：备节点向导加入时经 /pair 采纳主节点 Token 落盘
    /// token.txt，随后 config.save 热重载引擎——provider 每请求重读即令本服务端无需重启就切换到新 Token
    /// （引擎重启会用新 Token 发 HMAC 心跳，服务端若仍持旧值则主节点推送数据全部 401）。
    /// </summary>
    public TransferServer(int port, Func<string> tokenProvider,
        Func<Task<string?>>? onPeerTakeover = null,
        Func<Task<string?>>? onPeerDemote = null,
        Func<string?, string?, Ha.Core.Models.ClusterConfig?>? onPair = null)
    {
        _token = tokenProvider;
        _onPeerTakeover = onPeerTakeover;
        _onPeerDemote = onPeerDemote;
        _onPair = onPair;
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
            // 向导配对端点（唯一豁免 Token 门的路径）：此刻两机尚未共享 Token——正是本端点要解决的问题，
            // 改凭一次性配对码鉴权（onPair 回调在 Ha.Agent 侧校验 PairingService 并返回本机镜像配置）。
            // 暴露面评估：授予物=本机 Token，而数据面每个同步请求本来就在明文 HTTP 上携带同值 Token，
            // 经配对码返回不新增中间人暴露；配对码一次性+30min TTL+错误 5 次作废（PairingService）。
            if (ctx.Request.HttpMethod == "POST" && ctx.Request.Url!.AbsolutePath == "/hotha/pair")
            {
                if (_onPair is null) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }
                string? code = null;
                try
                {
                    using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8);
                    var body = await reader.ReadToEndAsync(); // 请求体仅含配对码，KB 级
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("code", out var c))
                        code = c.GetString();
                }
                catch { /* 畸形请求体按无码处理 → 403 */ }
                // 来源地址随回调透出：对端地址「以加入时刻的事实为准」的依据（对端→本机可达路径的对端侧地址）
                var sourceIp = ctx.Request.RemoteEndPoint?.Address.ToString();
                var grant = _onPair(code, sourceIp);
                if (grant is null)
                {
                    ctx.Response.StatusCode = 403;
                    await WriteJsonAsync(ctx, new { error = "配对码无效或已过期（一次性、30 分钟内有效，错误 5 次作废；请到主节点向导重新生成）" });
                }
                else
                {
                    await WriteJsonAsync(ctx, grant);
                }
                return;
            }

            if (!string.Equals(ctx.Request.Headers["X-HotHA-Token"], _token(), StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Close();
                return;
            }

            var rawPath = QueryParam(ctx.Request, "path");
            var path = Sanitize(rawPath ?? "");
            var dir = Sanitize(QueryParam(ctx.Request, "dir") ?? "");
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
                    // 显式 81920 缓冲=两轨 CopyToAsync 的默认缓冲（net4x 无 (Stream, ct) 两参重载）
                    using (var fs = File.OpenRead(path))
                        await fs.CopyToAsync(ctx.Response.OutputStream, 81920, _cts.Token);
                    ctx.Response.Close();
                    break;

                case "GET /hotha/hash":
                {
                    if (!File.Exists(path)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
                    // 分块流式计算：GB 级文件也不进内存（verifyChecksum 全量比对模式逐文件调用）
                    string hex;
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    {
                        using (var fs = File.OpenRead(path))
                        {
                            var buf = new byte[IoChunkBytes];
                            int n;
                            while ((n = await fs.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                                sha.TransformBlock(buf, 0, n, null, 0);
                            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            hex = HexCompat.ToHexString(sha.Hash!);
                        }
                    }
                    await WriteJsonAsync(ctx, new { sha256 = hex });
                    break;
                }

                case "PUT /hotha/file":
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp = path + ".hotha.tmp";
                    // 断点续传（syncthing .tmp 块复用对标）：resume=<offset> 且 tmp 存在
                    // 且长度精确吻合 → 追加续写；不吻合（残留属另一版本/被外部清理）→ 全量覆盖重写。
                    // 校验语义：Content-SHA256 恒为「完整文件」的哈希——续传时先把 tmp 既有前缀喂入哈希
                    // 再喂请求体，校验失败保留 tmp（下次续传的资产；孤儿由覆盖式 PUT/磁盘守卫收敛）
                    var resumeOffset = 0L;
                    long.TryParse(QueryParam(ctx.Request, "resume"), out resumeOffset);
                    var append = resumeOffset > 0;
                    if (append)
                    {
                        try { append = new FileInfo(tmp).Length == resumeOffset; }
                        catch { append = false; }
                    }
                    try
                    {
                        var expectedSha = ctx.Request.Headers["Content-SHA256"];
                        string? actualSha = null;
                        long received = 0;
                        using (var fs = append
                                   ? new FileStream(tmp, FileMode.Append, FileAccess.Write, FileShare.Read)
                                   : File.Create(tmp))
                        {
                            // 1MB 分块流式落盘（内存与文件大小无关）；带校验头时边收边算哈希
                            var buf = new byte[IoChunkBytes];
                            using var sha = !string.IsNullOrEmpty(expectedSha)
                                ? System.Security.Cryptography.SHA256.Create()
                                : null;
                            if (sha is not null && append)
                            {
                                // 续传前缀并入全文件哈希：读一遍本地盘（不占网络），保证校验覆盖完整内容。
                                // 共享标志双方向显式（FileStream 默认 FileShare.None，两流互斥直接 IOException——
                                // 2026-10-20 续传测试实测暴露）
                                using var prefix = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                int p;
                                while ((p = await prefix.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                                    sha.TransformBlock(buf, 0, p, null, 0);
                            }
                            int n;
                            while ((n = await ctx.Request.InputStream.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                            {
                                await fs.WriteAsync(buf, 0, n, _cts.Token);
                                sha?.TransformBlock(buf, 0, n, null, 0);
                                received += n;
                            }
                            if (sha is not null)
                            {
                                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                                actualSha = HexCompat.ToHexString(sha.Hash!);
                            }
                        }
                        // 截断防护（断点续传引入后从弱点升格为必修）：实收字节必须与 Content-Length
                        // 声明精确一致——声明 10MB 实收 5MB 的截断请求（连接半途 EOF）不得被当
                        // 完整文件落盘。残缺 tmp 保留（续传资产），返回 400 促客户端重试/续传
                        if (ctx.Request.ContentLength64 is long declared && received != declared)
                        {
                            ctx.Response.StatusCode = 400;
                            ctx.Response.ContentType = "application/json";
                            var tmsg = System.Text.Encoding.UTF8.GetBytes(
                                $"{{\"error\":\"请求体不完整（声明 {declared} 字节实收 {received}），半成品已保留供断点续传\"}}");
                            await StreamCompat.WriteAsync(ctx.Response.OutputStream, tmsg);
                            ctx.Response.Close();
                            break;
                        }
                        if (actualSha is not null && !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                        {
                            // 内容校验失败：保留半成品（续传资产——下次 PUT 仍可从 tmp 断点续传）+ 400。
                            // 旧版本文件不受影响（Move 未执行）；失败重试由客户端既有批次机制承担
                            ctx.Response.StatusCode = 400;
                            ctx.Response.ContentType = "application/json";
                            var msg = System.Text.Encoding.UTF8.GetBytes("{\"error\":\"SHA256 校验失败（半成品已保留供断点续传）\"}");
                            await StreamCompat.WriteAsync(ctx.Response.OutputStream, msg);
                            ctx.Response.Close();
                            break;
                        }
                        FileCompat.MoveWithOverwrite(tmp, path);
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
                        // 半成品保留（续传资产；异常中断恰是续传的目标场景——删了就白传）
                        throw; // 交外层统一 500
                    }
                    break;
                }

                case "GET /hotha/partstat":
                {
                    // 断点续传探测：返回 PUT 半成品 tmp 的长度与头部 1MB 哈希——
                    // 客户端匹配「本地文件前 1MB 哈希」后从 size 续传（防 tmp 属于另一文件/损坏前缀）。
                    // 404=tmp 不存在或对端为旧版本（无本端点）——两种情况客户端统一回退整传，天然兼容
                    var partTmp = path + ".hotha.tmp";
                    if (!File.Exists(partTmp)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
                    try
                    {
                        string headSha;
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                        using (var fs = File.OpenRead(partTmp))
                        {
                            var buf = new byte[IoChunkBytes];
                            long remaining = Math.Min(fs.Length, IoChunkBytes);
                            while (remaining > 0)
                            {
                                var r = await fs.ReadAsync(buf, 0, (int)Math.Min(buf.Length, remaining), _cts.Token);
                                if (r <= 0) break;
                                sha.TransformBlock(buf, 0, r, null, 0);
                                remaining -= r;
                            }
                            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            headSha = HexCompat.ToHexString(sha.Hash!);
                        }
                        await WriteJsonAsync(ctx, new { size = new FileInfo(partTmp).Length, headSha256 = headSha });
                    }
                    catch
                    {
                        // tmp 读取竞态（恰被 move/删除）：按无半成品处理
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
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
                        var recursive = string.Equals(QueryParam(ctx.Request, "recurse"), "1", StringComparison.Ordinal);
                        if (recursive)
                        {
                            // 防误删闸门：目标必须严格位于调用方申报的受管根（=任务 DestDir）之下且非卷根。
                            // 通用文件通道不知道 job 布局，信任边界只能由「调用方申报 + 服务端校验」共同构成；
                            // 不带 root 或越界一律拒绝（400）
                            var root = Sanitize(QueryParam(ctx.Request, "root") ?? "").TrimEnd('\\');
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
            // 排障刚需：把服务端异常写到响应体（客户端 StatusErrorAsync 会带出），并尽力设 500。
            // 状态码必须先于正文写入（原实现只写 body 未设 500 → 客户端把异常响应当 200 成功，
            // 断点续传实测暴露的既有缺陷：服务端炸了客户端还报推送 OK）
            try
            {
                ctx.Response.StatusCode = 500;
                ctx.Response.ContentType = "application/json";
                var msg = System.Text.Encoding.UTF8.GetBytes($"{{\"serverError\":\"{ex.GetType().Name}: {ex.Message}\"}}");
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(msg, 0, msg.Length);
            }
            catch { /* 已写一半的响应只能放弃 */ }
            try { ctx.Response.Close(); } catch { /* 已关闭 */ }
        }
    }

    /// <summary>
    /// 从原始查询串取单参数（UTF-8 语义）。net4x 的 HttpListenerRequest.QueryString 按
    /// 系统 ANSI 代码页（如 zh-CN 的 GBK）解码 %XX，中文路径参数直接变乱码
    /// （实测 %E4%B8%AD%E6%96%87 → 涓枃.bin，PUT 目标名错乱）；统一改从
    /// Url.Query 的原始转义自行解码，net10 行为不变。
    /// </summary>
    private static string? QueryParam(HttpListenerRequest request, string name)
    {
        var query = request.Url?.Query;
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var pair in query.TrimStart('?').Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0 || pair.Substring(0, eq) != name) continue;
            return Uri.UnescapeDataString(pair.Substring(eq + 1));
        }
        return null;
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
        await StreamCompat.WriteAsync(ctx.Response.OutputStream, bytes);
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

/// <summary>传输/对端命令客户端（指向对端节点；多地址支持换路）。</summary>
public sealed class TransferClient : ISyncTransfer, IEnhancedSyncTransfer
{
    private readonly string[] _baseUrls; // 多地址：[0]=首选，其余为备选（TransferAddresses）
    private int _activeIdx; // 当前粘住的下标（连接失败轮转，成功即粘住）
    private readonly HttpClient _http;
    /// <summary>多地址换路统计（观测/测试用）：连接层失败后轮转到备选地址的次数。</summary>
    public long AddressRotations;

    public TransferClient(string peerAddress, int port, string token)
        : this(new[] { peerAddress }, port, token) { }

    /// <param name="peerAddresses">对端地址列表（首选在前）；单元素行为与旧构造完全一致。</param>
    public TransferClient(IReadOnlyList<string> peerAddresses, int port, string token)
    {
        _baseUrls = peerAddresses
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(a => $"http://{a}:{port}/hotha")
            .ToArray();
        if (_baseUrls.Length == 0) throw new ArgumentException("至少需要一个对端地址", nameof(peerAddresses));
        // 超时=无限，取消职责移交调用方 CancellationToken（所有请求都带 ct）：
        // 分块限速推送下，大文件+低速率的总时长远超任何固定超时（100GB@8Mbps≈27h），固定 30min 会误杀合法慢传输
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-HotHA-Token", token);
    }

    /// <summary>
    /// 多地址换路（复制连接 IP 列表+优先级）：连接层失败（HttpRequestException——
    /// 拒连/不可达/DNS）时轮转到下一地址。retryInline=true（幂等轻量操作 GET/DELETE/POST）轮转后
    /// 立即重试；false（PUT 流式推送——StreamContent 被消费后不可重发）只轮转并抛出，由调用方的
    /// 既有重试机制（批次退避/全量比对）用新地址重发。全地址各试一遍仍失败则抛最后异常。
    /// TaskCanceledException=调用方取消（无限超时下仅 ct 触发），不换路。
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        Func<string, Task<HttpResponseMessage>> send, bool retryInline)
    {
        for (var attempt = 0; ; attempt++)
        {
            var i = Volatile.Read(ref _activeIdx);
            try
            {
                return await send(_baseUrls[i]);
            }
            catch (HttpRequestException) when (_baseUrls.Length > 1)
            {
                var next = (i + 1) % _baseUrls.Length;
                Interlocked.CompareExchange(ref _activeIdx, next, i);
                Interlocked.Increment(ref AddressRotations);
                if (!retryInline || attempt >= _baseUrls.Length - 1) throw;
            }
        }
    }

    private Task<HttpResponseMessage> GetAsync(string pathAndQuery, CancellationToken ct) =>
        SendAsync(u => _http.GetAsync(u + pathAndQuery, ct), retryInline: true);

    private Task<HttpResponseMessage> GetAsync(string pathAndQuery, HttpCompletionOption completion, CancellationToken ct) =>
        SendAsync(u => _http.GetAsync(u + pathAndQuery, completion, ct), retryInline: true);

    private Task<HttpResponseMessage> DeleteAsync(string pathAndQuery, CancellationToken ct) =>
        SendAsync(u => _http.DeleteAsync(u + pathAndQuery, ct), retryInline: true);

    private Task<HttpResponseMessage> PostAsync(string pathAndQuery, CancellationToken ct) =>
        SendAsync(u => _http.PostAsync(u + pathAndQuery, content: null, ct), retryInline: true);

    /// <summary>PUT 流式推送的换路（只轮转不内联重试，见 SendAsync 注释）。</summary>
    private Task<HttpResponseMessage> PutAsync(string pathAndQuery, System.Net.Http.HttpContent content, CancellationToken ct) =>
        SendAsync(u => _http.PutAsync(u + pathAndQuery, content, ct), retryInline: false);

    private static string Q(string s) => Uri.EscapeDataString(s);

    public async Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
    {
        var resp = await GetAsync($"/file?path={Q(remotePath)}", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        // net4x 无带 ct 重载：取消职责已由发起请求的 GetAsync(ct) 承担，正文流式读取不再重复取消
        return await resp.Content.ReadAsStreamAsync();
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
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom = 0)
    {
        using var fs = File.OpenRead(localPath); // FileStream 可 Seek：先流式算哈希再 seek 回起点重发（一遍打开两遍用）
        if (resumeFrom < 0 || resumeFrom >= fs.Length)
            resumeFrom = 0; // 非法偏移/整文件已存在 → 回退整传（服务端按全量覆盖语义处理）
        string? shaHex = null;
        if (sendChecksum)
        {
            fs.Position = 0;
            using var sha = System.Security.Cryptography.SHA256.Create();
            var buf = new byte[1024 * 1024];
            int n;
            while ((n = await StreamCompat.ReadAsync(fs, buf, ct)) > 0)
                sha.TransformBlock(buf, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            shaHex = HexCompat.ToHexString(sha.Hash!);
            fs.Position = 0; // seek 回起点发送
        }

        Stream body = chunkGate is null || chunkBytes <= 0
            ? fs
            : new ChunkGatedStream(fs, chunkBytes, chunkGate);
        long sendLength = fs.Length - resumeFrom;
        if (resumeFrom > 0)
            fs.Seek(resumeFrom, SeekOrigin.Begin); // 跳过已在对端半成品中的前缀；ChunkGatedStream 包装的正是 fs，起点随 Position 生效
        using var content = new StreamContent(body);
        // 必须显式 Content-Type：HttpListener 对无类型 PUT 体在部分系统返回 400
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = sendLength; // 已知长度：免 chunked 分帧，服务端按长度收
        if (shaHex is not null)
            content.Headers.Add("Content-SHA256", shaHex); // 服务端落盘校验：不匹配删半成品 + 400
        if (sourceMtimeUtc.HasValue)
            content.Headers.Add("X-HotHA-MTime", sourceMtimeUtc.Value.Ticks.ToString()); // 对端落盘保留源 mtime

        var query = $"/file?path={Q(remotePath)}" + (resumeFrom > 0 ? $"&resume={resumeFrom}" : "");
        using var resp = await PutAsync(query, content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            // net4x 无带 ct 重载；错误正文经 TruncateBody 截断，取消语义丢失可接受
            var respBody = await resp.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"PUT {resp.StatusCode}: {TruncateBody(respBody)}");
        }
    }

    public async Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await GetAsync($"/partstat?path={Q(remotePath)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET partstat", resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<PartStatResult>(cancellationToken: ct);
        return body is null ? null : new PeerPartStat(body.Size, body.HeadSha256 ?? "");
    }

    public async Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct)
    {
        using var resp = await GetAsync($"/hash?path={Q(remotePath)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET hash", resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<HashResult>(cancellationToken: ct);
        return body?.Sha256;
    }

    public async Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct)
    {
        // recurse=1 + root 申报：服务端校验目标严格位于受管根内才执行递归删除（防误删闸门）
        using var resp = await DeleteAsync($"/file?path={Q(remotePath)}&recurse=1&root={Q(managedRoot)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("DELETE dir", resp, ct);
    }

    private static string TruncateBody(string s) => s.Length <= 200 ? s : s[..200];

    public async Task<Ha.Core.Contracts.RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await GetAsync($"/stat?path={Q(remotePath)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET stat", resp, ct);
        return await resp.Content.ReadFromJsonAsync<Ha.Core.Contracts.RemoteFileInfo>(cancellationToken: ct);
    }

    public async Task<List<Ha.Core.Contracts.RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        using var resp = await GetAsync($"/list?dir={Q(remoteDir)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET list", resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Ha.Core.Contracts.RemoteFileInfo>>(cancellationToken: ct)
               ?? new List<Ha.Core.Contracts.RemoteFileInfo>();
    }

    public async Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
    {
        using var resp = await DeleteAsync($"/file?path={Q(remotePath)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("DELETE file", resp, ct);
    }

    public async Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        using var resp = await PostAsync($"/mkdir?dir={Q(remoteDir)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("POST mkdir", resp, ct);
    }

    /// <summary>统一状态码异常（带端点名与响应体，实测排障刚需）。</summary>
    private static async Task<Exception> StatusErrorAsync(string op, HttpResponseMessage resp, CancellationToken ct)
    {
        // net4x 无带 ct 重载；错误正文经 TruncateBody 截断，取消语义丢失可接受
        var body = await resp.Content.ReadAsStringAsync();
        return new InvalidOperationException($"{op} {resp.StatusCode}: {TruncateBody(body)}");
    }

    /// <summary>
    /// 向导「加入现有集群」：向主节点 POST /hotha/pair 提交一次性配对码，换取本机视角的镜像配置
    /// （含 PairingToken，加入方采纳后双机 Token 一致）。静态方法 + 独立 HttpClient——此刻本机尚未
    /// 持有集群 Token（配对的目的正是取得它），不能走实例的 X-HotHA-Token 默认头。
    /// 语义化状态码：403=码无效；404=对端版本过旧（无配对端点）；超时/拒连=网络或服务未运行。
    /// </summary>
    public static async Task<(bool Ok, Ha.Core.Models.ClusterConfig? Config, string? Error)> JoinClusterAsync(
        string peerAddress, int port, string code, int timeoutMs = 8000)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var content = new StringContent(JsonSerializer.Serialize(new { code }),
                System.Text.Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync($"http://{peerAddress}:{port}/hotha/pair", content);
            if (resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, null, "配对码无效或已过期（一次性、30 分钟内有效，错误 5 次作废；请到主节点向导重新生成）");
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (false, null, "对端不支持在线配对（HotHA 版本过旧），请改用主节点向导的「导出对端配置文件」离线方式");
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"对端响应 {(int)resp.StatusCode}");
            var cfg = await resp.Content.ReadFromJsonAsync<Ha.Core.Models.ClusterConfig>();
            return cfg is null ? (false, null, "对端返回数据格式异常（版本不匹配？）") : (true, cfg, null);
        }
        catch (TaskCanceledException)
        {
            return (false, null, "连接对端超时（检查 IP/端口、对端 HotHA 服务是否运行、防火墙是否放行 5391/TCP）");
        }
        catch (Exception ex)
        {
            return (false, null, $"无法连接对端：{ex.InnerException?.Message ?? ex.Message}");
        }
    }

    /// <summary>命令对端立即升主（手动倒换协调）。返回 null=成功。</summary>
    public async Task<string?> PeerTakeoverAsync(CancellationToken ct)
    {
        using var resp = await PostAsync("/peer/takeover", ct);
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct);
        return body?.Error;
    }

    /// <summary>命令对端降级。返回 null=成功。</summary>
    public async Task<string?> PeerDemoteAsync(CancellationToken ct)
    {
        using var resp = await PostAsync("/peer/demote", ct);
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct);
        return body?.Error;
    }

    private sealed record PeerCmdResult(bool Ok, string? Error);

    private sealed record HashResult(string? Sha256);

    private sealed record PartStatResult(long Size, string? HeadSha256);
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
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>限速核心逻辑落在本重载：net4x 的 Stream 没有 ReadAsync(Memory) 虚方法可 override。</summary>
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (_leftInChunk == 0)
        {
            var leftInFile = _inner.Length - _inner.Position;
            if (leftInFile <= 0) return 0;
            var chunk = (int)Math.Min(_chunkBytes, leftInFile); // 文件小于块大小 → 一次等待一次发完
            await _gate(chunk, cancellationToken);               // 先过令牌桶，再放行这一块
            _leftInChunk = chunk;
        }
        var toRead = (int)Math.Min(count, _leftInChunk);
        var n = await _inner.ReadAsync(buffer, offset, toRead, cancellationToken);
        _leftInChunk -= n;
        return n;
    }

#if NET10_0_OR_GREATER
    /// <summary>net10 客户端（StreamContent）走 Memory 重载：经数组中转委托给 byte[] 核心，
    /// 与其共享同一限速逻辑（一次块级拷贝，1MB 块粒度下可忽略）。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var rent = buffer.ToArray();
        var n = await ReadAsync(rent, 0, rent.Length, cancellationToken);
        rent.AsSpan(0, n).CopyTo(buffer.Span);
        return n;
    }
#endif
}
