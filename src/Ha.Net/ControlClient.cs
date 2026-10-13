using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Support;

namespace Ha.Net;

/// <summary>
/// GUI/CLI 侧控制管道客户端：连接 Agent 服务的 hotha-control 命名管道，JSON 行协议。
/// 用法：var resp = await ControlClient.CallAsync(new ControlRequest{ Op="status" });
/// 失败条件：服务未安装/未运行时抛 IOException/TimeoutException，调用方捕获后提示「服务未运行」。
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
        // 不用 CurrentUserOnly：服务端是 LocalSystem、客户端是登录管理员进程，用户不同
        //（服务端管道已用显式 DACL 限定 SYSTEM+Administrators，见 ControlServer.BuildPipeSecurity）
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        await pipe.ConnectAsync(cts.Token);

        var json = JsonSerializer.Serialize(req, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        var lenBuf = BitConverter.GetBytes((uint)bytes.Length);
        await pipe.WriteAsync(lenBuf, cts.Token);
        await pipe.WriteAsync(bytes, cts.Token);
        await pipe.FlushAsync(cts.Token);

        // 读应答：4 字节长度 + JSON
        var respLen = new byte[4];
        await ReadExactAsync(pipe, respLen, cts.Token);
        int total = BitConverter.ToInt32(respLen, 0);
        if (total is < 0 or > 64 * 1024 * 1024) throw new IOException("管道应答长度非法");
        var body = new byte[total];
        await ReadExactAsync(pipe, body, cts.Token);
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
            int n = await s.ReadAsync(buf.AsMemory(off), ct);
            if (n <= 0) throw new EndOfStreamException("管道提前关闭");
            off += n;
        }
    }
}

/// <summary>事件行（Agent → GUI 的日志推送，GUI 也可轮询 logs 拉取）。</summary>
public sealed record EventLine(DateTime Time, string Level, string Message);
