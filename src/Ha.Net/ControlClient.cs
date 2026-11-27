using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Support;

namespace Ha.Net;

/// <summary>
/// GUI/CLI 侧控制管道客户端：连接 Agent 服务的 hotha-control 命名管道，JSON 行协议。
/// 用法：var resp = await ControlClient.CallAsync(new ControlRequest{ Op="status" });
/// 失败条件：服务未安装/未运行时抛 IOException；超出 timeoutMs 预算抛 TimeoutException（调用方传入的
/// CancellationToken 被取消则抛 OperationCanceledException）。调用方捕获后提示「服务未运行 / 响应超时」。
/// </summary>
public static class ControlClient
{
    public const string PipeName = "hotha-control";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static async Task<ControlResponse> CallAsync(ControlRequest req, int timeoutMs = 15000, CancellationToken ct = default)
    {
        // 管道 Token 鉴权（审计缺陷 C8）：自动携带本机 Token（与 Agent 服务共享同一配置目录文件，
        // 取或建语义保证两侧一致），服务端不匹配即拒绝执行
        req.Token ??= NodeStateStore.GetOrCreateToken().Token;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        // NamedPipe 的 ConnectAsync/ReadAsync 在 Windows 上对 CancellationToken 的取消不可靠：
        // token 触发后底层等待仍可能不返回（实测 Win11 26100：GUI 预检 IsServiceUp 卡死 8 分钟+，
        // 线程栈证实在 ConnectAsync 内）。连接经 PipeCompat 传超时（与外层总限同值），
        // 并保留外层 WhenAny 硬超时兜底：超时后放弃底层任务，pipe 句柄由其 using + GC 终结器延迟回收。
        var io = CoreAsync(req, timeoutMs, cts.Token);
        var budget = Task.Delay(timeoutMs, CancellationToken.None);
        // 调用方取消单独参与竞赛：net4x 的管道读不响应取消令牌，否则要等满超时预算才把「调用方取消」报成「超时」
        var callerCancel = Task.Delay(Timeout.InfiniteTimeSpan, ct);
        var winner = await Task.WhenAny(io, budget, callerCancel).ConfigureAwait(false);
        if (winner != io)
        {
            cts.Cancel();
            // 调用方取消优先于超时：由调用方的令牌决定异常类型
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"控制管道调用 {timeoutMs}ms 超时");
        }
        try
        {
            return await io.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // 底层操作及时响应了 CancelAfter：先完成的仍是 io，直接 await 抛出的是取消异常。
            // 这次取消来自本方法的超时预算而非调用方——超时路径对外统一为 TimeoutException
            throw new TimeoutException($"控制管道调用 {timeoutMs}ms 超时", ex);
        }
    }

    private static async Task<ControlResponse> CoreAsync(ControlRequest req, int connectTimeoutMs, CancellationToken ct)
    {
        // 不用 CurrentUserOnly：服务端是 LocalSystem、客户端是登录管理员进程，用户不同
        //（服务端管道已用显式 DACL 限定 SYSTEM+Administrators，见 ControlServer.BuildPipeSecurity）
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        // 本类全链路 ConfigureAwait(false)：控制面库无线程亲和，而 UI 线程一旦同步 GetResult() 等待，
        // 捕获 Dispatcher 上下文的 continuation 会 Post 回被阻塞的队列——WhenAny 硬超时的
        // continuation 同样需要 Dispatcher，救不了，形成永久死锁（向导 Finish 实测冻结根因）。
        await PipeCompat.ConnectAsync(pipe, connectTimeoutMs, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(req, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        var lenBuf = BitConverter.GetBytes((uint)bytes.Length);
        await StreamCompat.WriteAsync(pipe, lenBuf, ct).ConfigureAwait(false);
        await StreamCompat.WriteAsync(pipe, bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync().ConfigureAwait(false); // net4x 无带 ct 重载，取消语义丢失可接受（外层 WhenAny 兜底）

        // 读应答：4 字节长度 + JSON
        var respLen = new byte[4];
        await ReadExactAsync(pipe, respLen, ct).ConfigureAwait(false);
        int total = BitConverter.ToInt32(respLen, 0);
        if (total is < 0 or > 64 * 1024 * 1024) throw new IOException("管道应答长度非法");
        var body = new byte[total];
        await ReadExactAsync(pipe, body, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ControlResponse>(body, JsonOpts) ?? new ControlResponse { Ok = false, Error = "应答解析失败" };
    }

    /// <summary>便捷：拉一次状态快照。</summary>
    public static Task<ControlResponse> GetStatusAsync(int timeoutMs = 5000) =>
        CallAsync(new ControlRequest { Op = "status" }, timeoutMs);

    private static async Task ReadExactAsync(PipeStream s, byte[] buf, CancellationToken ct)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await StreamCompat.ReadAsync(s, buf.AsMemory(off), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("管道提前关闭");
            off += n;
        }
    }
}

/// <summary>事件行（Agent → GUI 的日志推送，GUI 也可轮询 logs 拉取）。</summary>
public sealed record EventLine(DateTime Time, string Level, string Message);
