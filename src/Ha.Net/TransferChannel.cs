using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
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
///   DELETE /file?path=...[&amp;recurse=1&amp;root=受管根] → 文件删除（同名半成品一并清理）；目录需 recurse=1 且目标严格位于 root 内才递归删
///   POST   /mkdir?dir=...
///   POST   /peer/takeover      → 集群命令：本节点立即升主（手动倒换协调用）
///   POST   /peer/demote        → 集群命令：本节点降级（对端协调倒换用）
///   POST   /peer/switchover    → 计划内切换（对端发起）：本节点静默、排空并让出主角色，到达不可逆点即应答
///   POST   /peer/promote       → 计划内切换（对端已让出）：本节点带守卫升主，结果回传对端
///   POST   /config-sync        → 配置同步（P1#8：任务定义跨节点；修订号大者胜，防回环防回滚）
///   POST   /pair               → 向导配对（免集群 Token：一次性配对码鉴权，见 onPair）
/// 请求体上限：/pair 64KB、/config-sync 1MB（超限 413）——/pair 免鉴权，不限长即未认证的内存耗尽。
/// 查询参数约定：path / dir / root 在查询串里只做一次百分号解码（见 QueryParam），业务层不得再解码。
/// </summary>
public sealed class TransferServer : IAsyncDisposable
{
    private const int IoChunkBytes = 1024 * 1024; // 服务端流式 IO 块大小：内存占用与文件大小无关

    /// <summary>免鉴权配对端点的请求体上限：请求体只含一个配对码，KB 级。</summary>
    public const int MaxPairBodyBytes = 64 * 1024;

    /// <summary>配置同步请求体上限：配置为 KB 级，留百倍余量。</summary>
    public const int MaxConfigSyncBodyBytes = 1024 * 1024;

    /// <summary>计划内切换请求方可申报的排空预算上限（10 分钟）：预算由请求方给出，但停服多久由本机把关。</summary>
    public const int MaxSwitchoverBudgetMs = 600_000;

    private HttpListener _listener = new();
    private readonly Func<string> _token;
    private readonly List<string> _prefixes;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly Func<Task<string?>>? _onPeerTakeover;
    private readonly Func<Task<string?>>? _onPeerDemote;
    /// <summary>计划内切换回调（对端发起）：(sessionId, budgetMs) → 让出成功为 null，否则为未能让出的原因。
    /// 回调在本机到达不可逆点（已释放 VIP 并降备）时即返回，其后的收尾由引擎在后台完成。</summary>
    private readonly Func<string?, int, Task<string?>>? _onPeerSwitchover;
    /// <summary>计划内切换回调（对端已让出）：(sessionId) → 本节点升主成功为 null，否则为原因（对端据此收回主角色）。</summary>
    private readonly Func<string?, Task<string?>>? _onPeerPromote;
    /// <summary>配对授权回调：(code, sourceIp) → 镜像配置或 null(403)。sourceIp=加入请求的来源地址，
    /// Ha.Agent 侧据此回写本机对端地址（对端预填占位/留空的自动纠偏，见 GrantJoin）。</summary>
    private readonly Func<string?, string?, Ha.Core.Models.ClusterConfig?>? _onPair;
    /// <summary>配置同步回调（P1#8）：接收方视角的接纳/拒收决策与落盘热加载全部在 Ha.Agent
    /// （ConfigSyncService），服务端只做报文解析与应答回写。</summary>
    private readonly Func<Ha.Core.Contracts.ConfigSyncPayload, string?, Task<Ha.Core.Contracts.ConfigSyncResult>>? _onConfigSync;
    /// <summary>运行日志出口（监听范围降级等必须让运维看到的事件）；null=不输出。</summary>
    private readonly Action<string>? _log;

    /// <summary>宽容反序列化（配置同步报文）：PascalCase 为主、大小写不敏感兜底（对端旧版/手工拼包）。</summary>
    private static readonly System.Text.Json.JsonSerializerOptions JsonLoose =
        new() { PropertyNameCaseInsensitive = true };

    /// <summary>固定 Token 便捷构造（既有调用方/测试兼容）。热刷新场景用 Func 重载。</summary>
    public TransferServer(int port, string token,
        Func<Task<string?>>? onPeerTakeover = null,
        Func<Task<string?>>? onPeerDemote = null,
        Func<string?, string?, Ha.Core.Models.ClusterConfig?>? onPair = null,
        Func<Ha.Core.Contracts.ConfigSyncPayload, string?, Task<Ha.Core.Contracts.ConfigSyncResult>>? onConfigSync = null,
        Action<string>? log = null,
        Func<string?, int, Task<string?>>? onPeerSwitchover = null,
        Func<string?, Task<string?>>? onPeerPromote = null)
        : this(port, () => token, onPeerTakeover, onPeerDemote, onPair, onConfigSync, log, onPeerSwitchover, onPeerPromote)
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
        Func<string?, string?, Ha.Core.Models.ClusterConfig?>? onPair = null,
        Func<Ha.Core.Contracts.ConfigSyncPayload, string?, Task<Ha.Core.Contracts.ConfigSyncResult>>? onConfigSync = null,
        Action<string>? log = null,
        Func<string?, int, Task<string?>>? onPeerSwitchover = null,
        Func<string?, Task<string?>>? onPeerPromote = null)
    {
        _token = tokenProvider;
        _onPeerTakeover = onPeerTakeover;
        _onPeerDemote = onPeerDemote;
        _onPair = onPair;
        _onConfigSync = onConfigSync;
        _log = log;
        _onPeerSwitchover = onPeerSwitchover;
        _onPeerPromote = onPeerPromote;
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

    /// <summary>实际在听的前缀；未启动为空。强通配被拒后只有回环前缀——对端的全部传输都会被拒连，
    /// 状态快照应把它显示出来。</summary>
    public IReadOnlyList<string> EffectivePrefixes { get; private set; } = Array.Empty<string>();

    /// <summary>是否只监听回环（强通配注册被 URL ACL 或权限拒绝后的降级形态：本机可用、对端连不上）。</summary>
    public bool IsLoopbackOnly => EffectivePrefixes.Count > 0 && EffectivePrefixes.All(p => !p.Contains("://+:"));

    /// <summary>启动监听：先试强通配（LocalSystem 跨机可达），被 URL ACL 拒绝时降级双回环（同 listener 双前缀）。</summary>
    public void Start()
    {
        var attempts = new List<List<string>>
        {
            new() { _prefixes[0] },                 // ① 强通配
            _prefixes.Skip(1).ToList()               // ② 双回环（一组同挂）
        };
        var failures = new List<string>();
        foreach (var group in attempts)
        {
            if (group.Count == 0) continue;
            try
            {
                foreach (var p in group) _listener.Prefixes.Add(p);
                _listener.Start();
                EffectivePrefixes = group.ToList();
                if (ReferenceEquals(group, attempts[1]))
                {
                    // 回环降级成功不等于可用：对端的所有传输（推送/拉取/配对/集群命令）都会被拒连
                    _log?.Invoke($"错误：传输端口只能监听回环（{string.Join(", ", group)}），对端节点将无法连接本机——"
                                 + "强通配注册失败：" + failures.FirstOrDefault());
                }
                _loop = Task.Run(AcceptLoopAsync);
                return;
            }
            catch (HttpListenerException ex)
            {
                // 逐次记下错误码：32/183=端口或 URL 注册冲突，5=拒绝访问（URL ACL / 权限不足）。丢掉错误码就无从判断「端口被谁占了」
                failures.Add($"前缀 {string.Join(", ", group)} 监听失败（Win32 错误 {ex.ErrorCode}：{ex.Message}）");
                try { _listener.Close(); } catch { /* 已关 */ }
                _listener = new HttpListener();
            }
        }
        var portText = _prefixes[0].Split(':')[2].Split('/')[0];
        throw new InvalidOperationException(
            $"TransferServer 无法监听任何前缀: {string.Join(", ", _prefixes)}。" + string.Join("；", failures)
            + ListenHint(portText));
    }

    private static string ListenHint(string port) =>
        $" 排查：用「netstat -ano | findstr :{port}」确认端口占用者并停止或更换传输端口；"
        + $"错误 5 表示 URL 保留被拒或权限不足：确认服务以 LocalSystem 运行，并用「netsh http show urlacl」核对 {port} 端口上已有的保留。";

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
                var (ok, body) = await ReadBodyLimitedAsync(ctx, MaxPairBodyBytes);
                if (!ok) { await RejectTooLargeAsync(ctx, MaxPairBodyBytes); return; }
                string? code = null;
                try
                {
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

            if (!TokenMatches(ctx.Request.Headers["X-HotHA-Token"], _token()))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Close();
                return;
            }

            // QueryParam 已按 UTF-8 解码一次；Sanitize 只做规范化与合法性校验，不得再解码
            var rawPath = QueryParam(ctx.Request, "path");
            var path = Sanitize(rawPath ?? "");
            var dir = Sanitize(QueryParam(ctx.Request, "dir") ?? "");
            // 受管根（可选申报）：申报后启用重解析点防线（见 RejectReparseAsync）；递归删除必须申报
            var declaredRoot = Sanitize(QueryParam(ctx.Request, "root") ?? "");
            var op = $"{ctx.Request.HttpMethod} {ctx.Request.Url!.AbsolutePath}";

            switch (op)
            {
                case "GET /hotha/stat":
                    // 申报了受管根时，读取类端点同样过重解析点防线（写入 / 删除类已在下方各自检查）：对端同步目录里
                    // 被低权账户放置的目录联接，不能被当成同步数据读出来——读与写共用同一道闸门
                    if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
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
                    if (await RejectReparseAsync(ctx, dir, declaredRoot)) break;
                    // 「目录不存在」不能回成「空目录」：调用方（备拉比对）把空清单当成完整结果，会据此把本地
                    // 对应子树判为多余并删除。列举中途目录消失、对端路径超出交付轨的长路径能力，都走这里——
                    // 回 404 让调用方按「清单不完整」处理并停用本轮删除
                    if (!Directory.Exists(dir)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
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
                    if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
                    if (!File.Exists(path)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); break; }
                    ctx.Response.ContentType = "application/octet-stream";
                    // 显式 81920 缓冲=两轨 CopyToAsync 的默认缓冲（net4x 无 (Stream, ct) 两参重载）
                    using (var fs = File.OpenRead(path))
                        await fs.CopyToAsync(ctx.Response.OutputStream, 81920, _cts.Token);
                    ctx.Response.Close();
                    break;

                case "GET /hotha/hash":
                {
                    if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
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
                    if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp = path + ".hotha.tmp";
                    // 断点续传（syncthing .tmp 块复用对标）：resume=<offset> 且 tmp 存在
                    // 且长度精确吻合 → 追加续写；不吻合（残留属另一版本/被外部清理）→ 全量覆盖重写。
                    // 校验语义：Content-SHA256 恒为「完整文件」的哈希——续传时先把 tmp 既有前缀喂入哈希
                    // 再喂请求体，校验失败保留 tmp（下次续传的资产；孤儿由覆盖式 PUT / 删除传播 / 磁盘守卫收敛）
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
                    if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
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
                    // 同名半成品一并清理：源端文件已删除 / 已被覆盖时，遗留的 .hotha.tmp 不再是续传资产而是孤儿
                    // （轮转备份、临时大文件的孤儿会持续吃备机磁盘）；半成品正被另一个 PUT 写入时删除会失败，忽略即可
                    var orphanTmp = path + ".hotha.tmp";
                    if (Directory.Exists(path))
                    {
                        var recursive = string.Equals(QueryParam(ctx.Request, "recurse"), "1", StringComparison.Ordinal);
                        if (recursive)
                        {
                            // 防误删闸门：目标必须严格位于调用方申报的受管根（=任务 DestDir）之下且非卷根。
                            // 通用文件通道不知道 job 布局，信任边界只能由「调用方申报 + 服务端校验」共同构成；
                            // 不带 root 或越界一律拒绝（400）
                            var root = declaredRoot.TrimEnd('\\');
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
                            // 受管根之下不得有链接；目标自身是目录联接时只删联接本身，不进入联接指向的内容
                            if (await RejectReparseAsync(ctx, path, declaredRoot, checkLeaf: false)) break;
                            if (FileSystemCompat.IsNameSurrogateLink(path)) Directory.Delete(path, recursive: false);
                            else Directory.Delete(path, recursive: true);
                        }
                        // 非递归目录 DELETE：保持历史语义（静默无操作，空目录由镜像比对收敛）
                    }
                    else
                    {
                        // 文件删除；目标本身已不存在（源端已删文件的删除传播）时只清同名半成品
                        if (await RejectReparseAsync(ctx, path, declaredRoot)) break;
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                            TryDeleteFile(orphanTmp);
                        }
                        else TryDeleteFile(orphanTmp);
                    }
                    await WriteJsonAsync(ctx, new { ok = true });
                    break;
                }

                case "POST /hotha/mkdir":
                    if (await RejectReparseAsync(ctx, dir, declaredRoot)) break;
                    Directory.CreateDirectory(dir);
                    await WriteJsonAsync(ctx, new { ok = true });
                    break;

                case "GET /hotha/info":
                    // 双机时间偏差检测材料（对端时钟；Token 鉴权已过）。protocolVersion：本机心跳协议版本——
                    // HTTP 应答不带报文校验码，是对端得知「本节点是否为新版本」的途径；旧版本客户端忽略该字段
                    await WriteJsonAsync(ctx, new { serverTimeUtc = DateTime.UtcNow, node = Environment.MachineName, protocolVersion = HeartbeatProtocol.Version });
                    break;

                case "POST /hotha/config-sync":
                {
                    // 配置同步（P1#8 任务定义跨节点）：Token 门已过；接纳/拒收策略在 Agent 回调
                    if (_onConfigSync is null) { ctx.Response.StatusCode = 501; ctx.Response.Close(); break; }
                    var (ok, body) = await ReadBodyLimitedAsync(ctx, MaxConfigSyncBodyBytes);
                    if (!ok) { await RejectTooLargeAsync(ctx, MaxConfigSyncBodyBytes); return; }
                    Ha.Core.Contracts.ConfigSyncResult result;
                    try
                    {
                        var payload = (string.IsNullOrEmpty(body) ? null
                                : System.Text.Json.JsonSerializer.Deserialize<Ha.Core.Contracts.ConfigSyncPayload>(body, JsonLoose))
                            ?? new Ha.Core.Contracts.ConfigSyncPayload();
                        result = await _onConfigSync(payload, ctx.Request.RemoteEndPoint?.Address.ToString());
                    }
                    catch (Exception ex)
                    {
                        result = new Ha.Core.Contracts.ConfigSyncResult { Accepted = false, Reason = $"接收方处理异常: {ex.Message}" };
                    }
                    await WriteJsonAsync(ctx, result);
                    break;
                }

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

                case "POST /hotha/peer/switchover":
                {
                    // 计划内切换（对端发起）：请求体 {sessionId, budgetMs}。本机到达不可逆点即应答 {ok}，收尾在后台继续；
                    // 不可逆点之前失败则 {ok:false, error}，本机仍是主节点。请求体只有一个会话 id，沿用配对端点的上限
                    if (_onPeerSwitchover is null) { ctx.Response.StatusCode = 501; ctx.Response.Close(); break; }
                    var (ok, body) = await ReadBodyLimitedAsync(ctx, MaxPairBodyBytes);
                    if (!ok) { await RejectTooLargeAsync(ctx, MaxPairBodyBytes); return; }
                    string? sessionId = null;
                    var budgetMs = 0;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (doc.RootElement.TryGetProperty("sessionId", out var sid)) sessionId = sid.GetString();
                            if (doc.RootElement.TryGetProperty("budgetMs", out var ms) && ms.TryGetInt32(out var requested)) budgetMs = requested;
                        }
                    }
                    catch { /* 畸形请求体按无会话处理：引擎按旧式让出 */ }
                    // 排空预算由请求方给出，但上限由本机把关：不给对端一个让自己停服十分钟的参数
                    if (budgetMs < 0) budgetMs = 0;
                    if (budgetMs > MaxSwitchoverBudgetMs) budgetMs = MaxSwitchoverBudgetMs;
                    var err = await _onPeerSwitchover(sessionId, budgetMs);
                    await WriteJsonAsync(ctx, new { ok = err is null, error = err });
                    break;
                }

                case "POST /hotha/peer/promote":
                {
                    // 计划内切换（对端已让出）：请求体 {sessionId}。本机带守卫升主，结果原样回传——对端据此决定完成还是收回
                    if (_onPeerPromote is null) { ctx.Response.StatusCode = 501; ctx.Response.Close(); break; }
                    var (ok, body) = await ReadBodyLimitedAsync(ctx, MaxPairBodyBytes);
                    if (!ok) { await RejectTooLargeAsync(ctx, MaxPairBodyBytes); return; }
                    string? sessionId = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("sessionId", out var sid)) sessionId = sid.GetString();
                    }
                    catch { /* 畸形请求体按无会话处理 */ }
                    var err = await _onPeerPromote(sessionId);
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
                ctx.Response.OutputStream.Write(msg, 0, msg.Length);
            }
            catch { /* 已写一半的响应只能放弃 */ }
            try { ctx.Response.Close(); } catch { /* 已关闭 */ }
        }
    }

    /// <summary>Token 比较用常量时间（CryptoCompat.FixedTimeEquals）：长度不同直接为假。</summary>
    private static bool TokenMatches(string? presented, string expected)
    {
        if (presented is null || expected is null) return false;
        return CryptoCompat.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>
    /// 限长读取请求体。先看声明长度（超限直接拒绝，一个字节都不读）；没有声明长度或声明不实时以实收字节数兜底，
    /// 读取途中一旦越界即停。返回 (false, "") 表示超限。
    /// </summary>
    private async Task<(bool Ok, string Text)> ReadBodyLimitedAsync(HttpListenerContext ctx, int maxBytes)
    {
        if (ctx.Request.ContentLength64 > maxBytes) return (false, "");
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = await ctx.Request.InputStream.ReadAsync(chunk, 0, chunk.Length, _cts.Token)) > 0)
        {
            if (buffer.Length + n > maxBytes) return (false, "");
            buffer.Write(chunk, 0, n);
        }
        return (true, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    /// <summary>请求体超限：413 并关闭连接——请求体没读完，连接不能复用；回调不得被触发。</summary>
    private static async Task RejectTooLargeAsync(HttpListenerContext ctx, int maxBytes)
    {
        ctx.Response.StatusCode = 413;
        ctx.Response.KeepAlive = false;
        await WriteJsonAsync(ctx, new { error = $"请求体超过上限 {maxBytes / 1024}KB，已拒绝" });
    }

    /// <summary>
    /// 重解析点防线：调用方申报了受管根（root 参数）时，受管根「之下」的路径不得经过目录联接 / 符号链接——
    /// 对同步目录有写权限的低权用户可用 mklink /J（不需要特权）让服务把目录之外的内容当作同步数据来列举、
    /// 删除或写入。受管根及其之上由管理员掌控（受管根本身可以是联接），不在此列；未申报受管根时不校验
    /// （通用文件通道无从界定边界）。命中返回 true 并已回 400。
    /// </summary>
    private static async Task<bool> RejectReparseAsync(HttpListenerContext ctx, string fullPath, string declaredRoot, bool checkLeaf = true)
    {
        var hop = ReparseHop(fullPath, declaredRoot, checkLeaf);
        if (hop is null) return false;
        ctx.Response.StatusCode = 400;
        await WriteJsonAsync(ctx, new { ok = false, error = $"拒绝：路径经过重解析点（目录联接/符号链接）{hop}——同步目录内不允许存在链接" });
        return true;
    }

    /// <summary>从受管根往下逐级检查，返回第一个名字代理类重解析点（目录联接 / 符号链接）分量；没有返回 null。</summary>
    internal static string? ReparseHop(string fullPath, string declaredRoot, bool checkLeaf = true)
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(declaredRoot)) return null;
        var root = declaredRoot.TrimEnd('\\');
        if (fullPath.Length <= root.Length || !fullPath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return null; // 不在受管根之内
        for (var separator = fullPath.IndexOf('\\', root.Length + 1); separator > 0; separator = fullPath.IndexOf('\\', separator + 1))
        {
            var ancestor = fullPath.Substring(0, separator);
            if (FileSystemCompat.IsNameSurrogateLink(ancestor)) return ancestor;
        }
        return checkLeaf && FileSystemCompat.IsNameSurrogateLink(fullPath) ? fullPath : null;
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (IOException) { /* 半成品正被另一个 PUT 写入：留给那次 PUT 收尾 */ }
        catch (UnauthorizedAccessException) { /* 只读属性等：下次覆盖式 PUT 会重建 */ }
    }

    /// <summary>
    /// 从原始查询串取单参数（UTF-8 语义，且只解码这一次）。net4x 的 HttpListenerRequest.QueryString 按
    /// 系统 ANSI 代码页（如 zh-CN 的 GBK）解码 %XX，中文路径参数直接变乱码
    /// （实测 %E4%B8%AD%E6%96%87 → 涓枃.bin，PUT 目标名错乱）；统一改从
    /// Url.Query 的原始转义自行解码，net10 行为不变。
    /// 客户端用 Uri.EscapeDataString 只转义一次：这里解出来的就是最终路径，下游不得再解码——
    /// 名字含「%+两位十六进制」的文件（a%20b.txt、折扣%50）被二次解码后就成了别的路径。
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

    /// <summary>
    /// 路径合法性：入参已是解码后的绝对路径，只做规范化与校验，不再解码。必须是根路径，且不得是设备命名空间
    /// （\\.\ 与 \\?\GLOBALROOT…：有 Token 即可达，设备路径会绕过「文件系统里的文件」这一前提）。
    /// </summary>
    private static string Sanitize(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return p;
        var full = Path.GetFullPath(p);
        if (!Path.IsPathRooted(full)
            || full.StartsWith(@"\\.\", StringComparison.Ordinal)
            || full.StartsWith(@"\\?\", StringComparison.Ordinal))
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

/// <summary>
/// 传输/对端命令客户端（指向对端节点；多地址支持换路）。
/// 对端地址含 IPv6 字面量时，请求抛 NotSupportedException（当前版本仅支持 IPv4）。
/// </summary>
public sealed class TransferClient : ISyncTransfer, IEnhancedSyncTransfer
{
    /// <summary>
    /// .NET Framework 轨每对端并发连接数的下限。4.x 目标进程的 ServicePoint 默认不限连接数（实测 2147483647），
    /// 但 machine.config 的 connectionManagement 加固模板或旧运行时语义下每对端只有 2 条——
    /// 两个多 GB 的慢推送就能占满，倒换 / 降级 / 配置同步命令排不上队。只升不降，不削弱默认的不限。
    /// </summary>
    public const int MinConnectionLimit = 16;

    private readonly string[] _baseUrls; // 多地址：[0]=首选，其余为备选（TransferAddresses）
    private int _activeIdx; // 当前粘住的下标（连接失败轮转，成功即粘住）
    private readonly HttpClient _http;
    private readonly string? _unsupportedReason; // 对端地址含 IPv6 字面量：当前版本不支持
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
        var ipv6 = peerAddresses.FirstOrDefault(a => IPAddress.TryParse((a ?? "").Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6);
        if (ipv6 is not null)
            _unsupportedReason = $"当前版本不支持 IPv6 对端地址（{ipv6.Trim()}）：心跳、传输与虚拟 IP 仅支持 IPv4，请填写对端的 IPv4 地址";
        // 超时=无限，取消职责移交调用方 CancellationToken（所有请求都带 ct）：
        // 分块限速推送下，大文件+低速率的总时长远超任何固定超时（100GB@8Mbps≈27h），固定 30min 会误杀合法慢传输
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-HotHA-Token", token);
#if !NET10_0_OR_GREATER
        // net10 的 SocketsHttpHandler 默认不限每服务器连接数，无需干预；net4x 走 ServicePoint
        foreach (var baseUrl in _baseUrls)
        {
            try
            {
                var servicePoint = ServicePointManager.FindServicePoint(new Uri(baseUrl));
                if (servicePoint.ConnectionLimit < MinConnectionLimit) servicePoint.ConnectionLimit = MinConnectionLimit;
            }
            catch { /* 非法地址 / 主机名无法处理：请求时按原有方式报错，构造阶段不因此失败 */ }
        }
#endif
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
        if (_unsupportedReason is not null) throw new NotSupportedException(_unsupportedReason);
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

    private Task<HttpResponseMessage> PutAsync(string pathAndQuery, System.Net.Http.HttpContent content, CancellationToken ct) =>
        SendAsync(u => _http.PutAsync(u + pathAndQuery, content, ct), retryInline: false);

    private static string Q(string s) => Uri.EscapeDataString(s);

    public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) =>
        OpenReadUnderRootAsync(remotePath, managedRoot: null, ct);

    /// <summary>受管根（managedRoot）非空时随请求申报（root 查询参数），对端据此启用落盘 / 读取前的重解析点防线。
    /// 文件同步的每次对端访问都应带上——见 ManagedRootTransfer。</summary>
    private static string RootQuery(string? managedRoot) => string.IsNullOrEmpty(managedRoot) ? "" : "&root=" + Q(managedRoot);

    public async Task<Stream> OpenReadUnderRootAsync(string remotePath, string? managedRoot, CancellationToken ct)
    {
        var resp = await GetAsync($"/file?path={Q(remotePath)}{RootQuery(managedRoot)}", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        // net4x 无带 ct 重载：取消职责已由发起请求的 GetAsync(ct) 承担，正文流式读取不再重复取消
        return await resp.Content.ReadAsStreamAsync();
    }

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct) =>
        // 基础路径（SQL 种子等调用方）：同样保留源 mtime；不做内容校验（多 GB 备份文件多读一遍代价高，
        // 且种子路径的完整性由数据库还原校验兜底）
        PushStreamToPeerAsync(localPath, remotePath, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: File.GetLastWriteTimeUtc(localPath), sendChecksum: false, ct);

    public Task PushToPeerUnderRootAsync(string localPath, string remotePath, string? managedRoot, CancellationToken ct) =>
        PushStreamUnderRootAsync(localPath, remotePath, chunkBytes: 0, chunkGate: null,
            sourceMtimeUtc: File.GetLastWriteTimeUtc(localPath), sendChecksum: false, ct, resumeFrom: 0, managedRoot);

    /// <summary>
    /// 分块流式推送。注意：本方法刻意不 ConfigureAwait(false)——调用方（文件同步 Provider）可能运行在
    /// 低优先级泵线程上，保留同步上下文让「先算哈希再重发」的读取延续也保持低优先级（IO 优先级控制）。
    /// </summary>
    public Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom = 0) =>
        PushStreamUnderRootAsync(localPath, remotePath, chunkBytes, chunkGate, sourceMtimeUtc, sendChecksum, ct, resumeFrom, managedRoot: null);

    /// <summary>同 <see cref="PushStreamToPeerAsync"/>，并随请求申报受管根（见 <see cref="RootQuery"/>）。</summary>
    public async Task PushStreamUnderRootAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom, string? managedRoot)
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

        var query = $"/file?path={Q(remotePath)}" + (resumeFrom > 0 ? $"&resume={resumeFrom}" : "") + RootQuery(managedRoot);
        using var resp = await PutAsync(query, content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            // net4x 无带 ct 重载；错误正文经 TruncateBody 截断，取消语义丢失可接受
            var respBody = await resp.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"PUT {resp.StatusCode}: {TruncateBody(respBody)}");
        }
    }

    public Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct) =>
        GetPeerPartStatUnderRootAsync(remotePath, managedRoot: null, ct);

    public async Task<PeerPartStat?> GetPeerPartStatUnderRootAsync(string remotePath, string? managedRoot, CancellationToken ct)
    {
        using var resp = await GetAsync($"/partstat?path={Q(remotePath)}{RootQuery(managedRoot)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET partstat", resp, ct);
        var body = await resp.Content.ReadFromJsonAsync<PartStatResult>(cancellationToken: ct);
        return body is null ? null : new PeerPartStat(body.Size, body.HeadSha256 ?? "");
    }

    public Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct) =>
        GetPeerSha256UnderRootAsync(remotePath, managedRoot: null, ct);

    public async Task<string?> GetPeerSha256UnderRootAsync(string remotePath, string? managedRoot, CancellationToken ct)
    {
        using var resp = await GetAsync($"/hash?path={Q(remotePath)}{RootQuery(managedRoot)}", ct);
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

    private static string TruncateBody(string s) => s.Length <= 200 ? s : s.Substring(0, 200);

    public Task<Ha.Core.Contracts.RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct) =>
        StatUnderRootAsync(remotePath, managedRoot: null, ct);

    public async Task<Ha.Core.Contracts.RemoteFileInfo?> StatUnderRootAsync(string remotePath, string? managedRoot, CancellationToken ct)
    {
        using var resp = await GetAsync($"/stat?path={Q(remotePath)}{RootQuery(managedRoot)}", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET stat", resp, ct);
        return await resp.Content.ReadFromJsonAsync<Ha.Core.Contracts.RemoteFileInfo>(cancellationToken: ct);
    }

    public Task<List<Ha.Core.Contracts.RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) =>
        ListUnderRootAsync(remoteDir, managedRoot: null, ct);

    public async Task<List<Ha.Core.Contracts.RemoteFileInfo>> ListUnderRootAsync(string remoteDir, string? managedRoot, CancellationToken ct)
    {
        using var resp = await GetAsync($"/list?dir={Q(remoteDir)}{RootQuery(managedRoot)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("GET list", resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<Ha.Core.Contracts.RemoteFileInfo>>(cancellationToken: ct)
               ?? new List<Ha.Core.Contracts.RemoteFileInfo>();
    }

    public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct) =>
        DeleteUnderRootAsync(remotePath, managedRoot: null, ct);

    public async Task DeleteUnderRootAsync(string remotePath, string? managedRoot, CancellationToken ct)
    {
        using var resp = await DeleteAsync($"/file?path={Q(remotePath)}{RootQuery(managedRoot)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("DELETE file", resp, ct);
    }

    public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) =>
        MkdirUnderRootAsync(remoteDir, managedRoot: null, ct);

    public async Task MkdirUnderRootAsync(string remoteDir, string? managedRoot, CancellationToken ct)
    {
        using var resp = await PostAsync($"/mkdir?dir={Q(remoteDir)}{RootQuery(managedRoot)}", ct);
        if (!resp.IsSuccessStatusCode) throw await StatusErrorAsync("POST mkdir", resp, ct);
    }

    private Task<HttpResponseMessage> PostAsync(string pathAndQuery, CancellationToken ct) =>
        SendAsync(u => _http.PostAsync(u + pathAndQuery, content: null, ct), retryInline: true);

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
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                // 服务端带回了原因（如主节点配置未通过校验）就原样转述，比一个裸状态码有用
                var detail = TryReadErrorField(text);
                return (false, null, detail is null ? $"对端响应 {(int)resp.StatusCode}" : $"对端拒绝配对：{detail}");
            }
            var cfg = System.Text.Json.JsonSerializer.Deserialize<Ha.Core.Models.ClusterConfig>(text);
            if (cfg is null) return (false, null, "对端返回数据格式异常（版本不匹配？）");
            var invalid = ValidateGrant(cfg);
            if (invalid is not null) return (false, null, invalid);
            return (true, cfg, null);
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

    private static string? TryReadErrorField(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 配对下发物的校验（SEC-02）：配对走明文 HTTP，应答可能被中间人替换——非法的集群级配置（空虚拟 IP、越界端口、
    /// 重复任务 Id…）一旦落盘，两台引擎都起不来。落盘前过统一校验入口。
    /// 下发物里的 Self（节点名、监听地址）只是主节点所知的占位（待配对时甚至为空），加入方随后用本机信息覆盖，
    /// 所以校验时用本机自己的节点信息替换，只拦「会被原样采纳的集群级字段」的问题。
    /// 返回 null=可用；否则为拒绝原因。
    /// </summary>
    internal static string? ValidateGrant(Ha.Core.Models.ClusterConfig grant)
    {
        try
        {
            // 深拷贝一份再改：返回给调用方的仍是原样的下发物
            var copy = System.Text.Json.JsonSerializer.Deserialize<Ha.Core.Models.ClusterConfig>(
                System.Text.Json.JsonSerializer.Serialize(grant));
            if (copy is null) return "对端返回数据格式异常（版本不匹配？）";
            copy.Self = new Ha.Core.Models.NodeInfo { Name = Environment.MachineName, PeerAddress = copy.Peer?.PeerAddress ?? "" };
            var (_, errors) = Ha.Core.Support.ConfigValidator.NormalizeAndValidate(copy);
            return errors.Count == 0 ? null : $"对端下发的配置未通过校验，已拒绝采纳：" + string.Join("；", errors);
        }
        catch (Exception ex)
        {
            return $"对端下发的配置无法解析，已拒绝采纳：{ex.Message}";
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

    /// <summary>
    /// 计划内切换（对端发起）：请求对端（当前主机）静默、排空并让出主角色。对端到达不可逆点即返回——
    /// 返回 null=对端已让出，本机可以升主；否则为未能让出的原因（对端仍是主节点）。
    /// 对端是旧版本（没有该端点，404）时回退到旧式 /peer/demote：滚动升级窗口内的指令不会被 404 打断。
    /// </summary>
    public async Task<string?> PeerSwitchoverAsync(string sessionId, int budgetMs, CancellationToken ct)
    {
        using var content = new System.Net.Http.StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { sessionId, budgetMs }), System.Text.Encoding.UTF8, "application/json");
        using var resp = await SendAsync(u => _http.PostAsync(u + "/peer/switchover", content, ct), retryInline: false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
            return await PeerDemoteAsync(ct).ConfigureAwait(false); // 旧版本对端（404），或对端未挂该处理（501）
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct).ConfigureAwait(false);
        return body?.Error;
    }

    /// <summary>
    /// 计划内切换（对端已让出）：命令对端带守卫升主。返回 null=对端已升主；否则为原因（本机据此收回主角色）。
    /// 对端是旧版本（404）时回退到旧式 /peer/takeover。
    /// </summary>
    public async Task<string?> PeerPromoteAsync(string sessionId, CancellationToken ct)
    {
        using var content = new System.Net.Http.StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { sessionId }), System.Text.Encoding.UTF8, "application/json");
        using var resp = await SendAsync(u => _http.PostAsync(u + "/peer/promote", content, ct), retryInline: false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
            return await PeerTakeoverAsync(ct).ConfigureAwait(false); // 旧版本对端（404），或对端未挂该处理（501）
        if (!resp.IsSuccessStatusCode) return $"对端响应 {(int)resp.StatusCode}";
        var body = await resp.Content.ReadFromJsonAsync<PeerCmdResult>(cancellationToken: ct).ConfigureAwait(false);
        return body?.Error;
    }

    /// <summary>配置同步推送（P1#8）：POST 完整配置 JSON 到对端。返回 null=连接层失败（对端离线，
    /// 调用方记待重试）；协议应答体反序列化为 ConfigSyncResult（Accepted=false 携带拒因）。
    /// 不内联换路重试（StringContent 一次性）：失败交给调用方的周期重推兜底。</summary>
    public async Task<Ha.Core.Contracts.ConfigSyncResult?> ConfigSyncToPeerAsync(
        Ha.Core.Contracts.ConfigSyncPayload payload, CancellationToken ct)
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(payload);
            using var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var resp = await SendAsync(u => _http.PostAsync(u + "/config-sync", content, ct), retryInline: false);
            resp.EnsureSuccessStatusCode();
            var text = await resp.Content.ReadAsStringAsync();
            return System.Text.Json.JsonSerializer.Deserialize<Ha.Core.Contracts.ConfigSyncResult>(text)
                ?? new Ha.Core.Contracts.ConfigSyncResult { Accepted = false, Reason = "对端应答不可解析" };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return null; // 对端不可达/超时：由调用方周期重推
        }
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
