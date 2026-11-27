using System.IO.Pipes;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 控制管道客户端回归（第一轮代码审查 NET-24）：超时路径抛出的异常类型不确定——
/// CancelAfter 先于外层 Task.Delay 触发且底层及时响应取消时抛 TaskCanceledException，否则才是 TimeoutException；
/// 类注释只承诺 IOException / TimeoutException。超时必须统一为 TimeoutException。
/// 挂 EnvSensitive：管道名 hotha-control 全机唯一；本机 HotHA 服务须处于停止/未安装状态。
/// </summary>
[Collection("EnvSensitive")]
public class NetControlClientRegressTests
{
    private static async Task ReadExactAsync(PipeStream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await StreamCompat.ReadAsync(s, buf.AsMemory(off));
            if (n <= 0) throw new EndOfStreamException("管道提前关闭");
            off += n;
        }
    }

    /// <summary>假服务端：接受连接、读走请求帧，然后不应答（模拟服务端处理挂死）。</summary>
    private static async Task RunStalledServerAsync(CancellationToken ct)
    {
        using var server = new NamedPipeServerStream(ControlClient.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await PipeCompat.WaitForConnectionAsync(server, ct);
        var len = new byte[4];
        await ReadExactAsync(server, len);
        await ReadExactAsync(server, new byte[BitConverter.ToInt32(len, 0)]);
        try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { /* 测试收尾 */ }
    }

    /// <summary>服务端接受连接后不应答：客户端超时必须抛 TimeoutException（而不是 TaskCanceledException），
    /// 且耗时与请求的超时预算相当。</summary>
    [Fact]
    public async Task NET24_服务端不应答_超时统一抛TimeoutException()
    {
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(() => RunStalledServerAsync(cts.Token));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 显式带 Token：避免 NodeStateStore 的取或建落盘（与本用例无关）
        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => ControlClient.CallAsync(new ControlRequest { Op = "status", Token = "any-token" }, 800));
        sw.Stop();

        Assert.Contains("800", ex.Message);
        Assert.True(sw.ElapsedMilliseconds >= 700 && sw.ElapsedMilliseconds < 6000,
            $"超时耗时 {sw.ElapsedMilliseconds}ms 与 800ms 预算不符");
        cts.Cancel();
        try { await serverTask; } catch { /* 收尾 */ }
    }

    /// <summary>调用方主动取消仍抛 OperationCanceledException（不得被包装成超时）。</summary>
    [Fact]
    public async Task NET24_调用方取消_仍抛OperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(() => RunStalledServerAsync(cts.Token));

        using var callerCts = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ControlClient.CallAsync(new ControlRequest { Op = "status", Token = "any-token" }, 15_000, callerCts.Token));
        cts.Cancel();
        try { await serverTask; } catch { /* 收尾 */ }
    }
}
