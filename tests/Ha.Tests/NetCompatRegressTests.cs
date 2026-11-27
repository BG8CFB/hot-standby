using System.Buffers;
using System.Runtime.InteropServices;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 兼容层回归（第一轮代码审查 NET-17 / NET-19 / NET-25）——双轨都跑：net10 轨为守卫（行为本就正确），
/// net48 轨（交付轨）为被修复对象。
///  - NET-19：FileCompat.MoveWithOverwrite 在 net4x 是「先删后移」，目标文件存在一个暂缺窗口；
///    交付轨每次 PUT 落盘都走它（ISyncTransfer 契约写的是原子替换）。
///  - NET-17：ProcessCompat.QuoteArgument 不处理结尾反斜杠——含空格且以 \ 结尾的路径参数把后续参数并包。
///  - NET-25：StreamCompat net4x 分支每次调用都 new 一个等长临时数组；TaskCompat.WaitAsync 取消语义两轨不一致；
///    PathCompat.GetRelativePath 跨盘符返回 file:\\\E:\… 形状的字符串。
/// </summary>
public class NetCompatRegressTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-compat-" + Guid.NewGuid().ToString("N"));

    public NetCompatRegressTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestTempCleanup.DeleteDirectory(_dir);

    // ========================= NET-19：原子替换 =========================

    /// <summary>并发「替换 + 观察」：观察方任何一次观察都不得看到目标缺失。
    /// 只用 File.Exists 观察（不开读句柄）：读句柄不带 FileShare.Delete 时原子替换本身会被拒绝，
    /// 那是另一个问题（调用方的文件共享方式），不是被测的原子性。先删后移的实现在窗口内 File.Exists 为假。</summary>
    [Fact]
    public async Task NET19_并发替换_观察方看不到目标缺失()
    {
        var dest = Path.Combine(_dir, "state.json");
        var tmp = Path.Combine(_dir, "state.json.tmp");
        File.WriteAllText(dest, "v0");

        var stop = 0;
        var misses = 0;
        var observer = Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                if (!File.Exists(dest)) Interlocked.Increment(ref misses);
            }
        });

        for (var i = 1; i <= 4000 && Volatile.Read(ref misses) == 0; i++)
        {
            // 本机安全软件可能在新文件上短暂持有不带共享删除的句柄（UnauthorizedAccess / 共享冲突）；
            // 那是外部扫描造成的偶发失败，与被测的原子性无关——稍等重试，不让它冒充被测缺陷
            ReplaceWithRetry(tmp, dest, "v" + i);
        }
        Volatile.Write(ref stop, 1);
        await observer; // 看门狗：观察线程只做 File.Exists 轮询，stop 置位后立即退出

        Assert.True(Volatile.Read(ref misses) == 0,
            $"替换期间目标文件出现缺失 {misses} 次（非原子替换：删与移之间存在窗口）");
        Assert.Equal("v4000", File.ReadAllText(dest));
        Assert.False(File.Exists(tmp));
    }

    private static void ReplaceWithRetry(string tmp, string dest, string content)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, content);
                FileCompat.MoveWithOverwrite(tmp, dest);
                return;
            }
            catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>替换语义：旧内容被整体覆盖、源文件消失、目标不存在时等价于普通移动、源不存在时抛异常。</summary>
    [Fact]
    public void NET19_替换语义_覆盖旧内容_源消失_目标缺失等价移动()
    {
        var a = Path.Combine(_dir, "a.tmp");
        var b = Path.Combine(_dir, "b.json");

        File.WriteAllText(a, "NEW-CONTENT-新内容");
        File.WriteAllText(b, "OLD"); // 目标存在：覆盖
        FileCompat.MoveWithOverwrite(a, b);
        Assert.Equal("NEW-CONTENT-新内容", File.ReadAllText(b));
        Assert.False(File.Exists(a));

        File.WriteAllText(a, "second"); // 目标不存在：等价移动
        File.Delete(b);
        FileCompat.MoveWithOverwrite(a, b);
        Assert.Equal("second", File.ReadAllText(b));

        File.Delete(b);
        Assert.Throws<FileNotFoundException>(() => FileCompat.MoveWithOverwrite(a, b)); // 源不存在：与 File.Move 一致
    }

    // ========================= NET-17：命令行参数引用 =========================

    /// <summary>期望值逐字符取自 .NET ProcessStartInfo.ArgumentList 的引用算法（MSVCRT 规则）：
    /// 引号前的反斜杠加倍、结尾的连续反斜杠加倍。</summary>
    [Theory]
    [InlineData("", "\"\"")]                                   // 空参数
    [InlineData("plain", "plain")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("a b\\", "\"a b\\\\\"")]                       // 含空格且以 \ 结尾：数据目录带尾反斜杠的典型形态
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]                   // 引号前有反斜杠
    [InlineData("a\"b", "\"a\\\"b\"")]                         // 内嵌引号
    [InlineData("C:\\Program Files\\PostgreSQL\\16\\data\\", "\"C:\\Program Files\\PostgreSQL\\16\\data\\\\\"")]
    [InlineData("a\\\\", "a\\\\")]                            // 无空白无引号：不包裹、不动反斜杠
    [InlineData("a\tb", "\"a\tb\"")]                          // 制表符也是空白
    [InlineData("a \"quoted\" b", "\"a \\\"quoted\\\" b\"")]
    public void NET17_QuoteArgument_符合MSVCRT引用规则(string input, string expected)
    {
        Assert.Equal(expected, ProcessCompat.QuoteArgument(input));
    }

    // ========================= NET-25：StreamCompat =========================

    /// <summary>数组承载的 Memory 直接下传给底层的数组重载（零拷贝）：net4x 分支曾每次 new 一个等长临时数组再拷回，
    /// 大应答下分配量随读取次数线性累加。断言底层读写用的就是调用方传入的那个数组实例与同一段区间。</summary>
    [Fact]
    public async Task NET25_数组承载的Memory_直接下传同一数组实例与区间()
    {
        var sink = new RecordingStream();
        var buf = new byte[300];
        var n = await StreamCompat.ReadAsync(sink, buf.AsMemory(10, 200));
        Assert.Equal(200, n);
        // 数据落在调用方数组的 [10, 210) 段
        for (var i = 0; i < 300; i++) Assert.Equal((byte)(i is >= 10 and < 210 ? (i - 10) : 0), buf[i]);
        Assert.True(ReferenceEquals(sink.LastReadArray, buf), "读取经了中转数组（net4x 的临时缓冲）");
        Assert.Equal((10, 200), sink.LastReadRange);

        for (var i = 0; i < 50; i++) buf[i] = (byte)i;
        await StreamCompat.WriteAsync(sink, (ReadOnlyMemory<byte>)buf.AsMemory(5, 20));
        Assert.True(ReferenceEquals(sink.LastWriteArray, buf), "写入经了中转数组");
        Assert.Equal((5, 20), sink.LastWriteRange);
        Assert.Equal(Enumerable.Range(5, 20).Select(i => (byte)i).ToArray(), sink.Written.ToArray());
    }

    /// <summary>非数组承载的 Memory（自定义 MemoryManager）仍正确往返——降级路径不得丢数据。</summary>
    [Fact]
    public async Task NET25_非数组承载的Memory_降级路径数据正确()
    {
        var data = Enumerable.Range(0, 40).Select(i => (byte)i).ToArray();
        using var owner = new NativeBufferOwner();
        owner.Fill(data);

        var ms = new MemoryStream();
        await StreamCompat.WriteAsync(ms, (ReadOnlyMemory<byte>)owner.Memory.Slice(7, 23));
        Assert.Equal(data.Skip(7).Take(23).ToArray(), ms.ToArray());

        using var reader = new MemoryStream(data);
        using var target = new NativeBufferOwner();
        var n = await StreamCompat.ReadAsync(reader, target.Memory.Slice(3, 40));
        Assert.Equal(40, n);
        Assert.Equal(data, target.Memory.Slice(3, 40).ToArray());
    }

    // ========================= NET-25：TaskCompat.WaitAsync =========================

    /// <summary>调用方取消 → OperationCanceledException（两轨一致；net4x 分支曾抛 TimeoutException）。</summary>
    [Fact]
    public async Task NET25_WaitAsync_调用方取消抛OperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var waiting = never.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    /// <summary>ProcessCompat.WaitForExitAsync：调用方取消时必须及时抛取消异常。net4x 分支曾要等到进程自然退出才返回——
    /// 依赖它的超时逻辑（如 VipManager 原 RunNetsh 的「15s 超时强杀」）在交付轨永不触发。</summary>
    [Fact]
    public async Task NET25_WaitForExitAsync_调用方取消及时抛取消异常()
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ProcessCompat.SystemToolPath("ping.exe"), "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        using var cts = new CancellationTokenSource(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.WaitForExitAsync(cts.Token));
            Assert.True(sw.ElapsedMilliseconds < 5000, $"取消后 {sw.ElapsedMilliseconds}ms 才返回（应随取消立即返回）");
        }
        finally
        {
            ProcessCompat.KillEntireProcessTree(p);
            p.WaitForExit(5000);
        }
    }

    /// <summary>超时 → TimeoutException；按时完成 → 返回结果并传播异常。</summary>
    [Fact]
    public async Task NET25_WaitAsync_超时抛TimeoutException_完成返回结果并传播异常()
    {
        var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        await Assert.ThrowsAsync<TimeoutException>(() => never.WaitAsync(TimeSpan.FromMilliseconds(200)));

        // net4x 上 TaskCompat.WaitAsync 扩展返回非泛型 Task（net10 上被泛型实例方法遮蔽），结果从源任务取
        var done = Task.FromResult(42);
        await done.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(42, await done);

        var faulted = Task.FromException<int>(new InvalidOperationException("boom"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => faulted.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("boom", ex.Message);
    }

    // ========================= NET-25：PathCompat.GetRelativePath =========================

    /// <summary>跨盘符：返回目标绝对路径（与 net10 的 Path.GetRelativePath 一致），而不是 file:\\\E:\… 形状的串。</summary>
    [Fact]
    public void NET25_GetRelativePath_跨盘符返回目标绝对路径()
    {
        Assert.Equal(@"E:\b\c", PathCompat.GetRelativePath(@"C:\a", @"E:\b\c"));
    }

    [Fact]
    public void NET25_GetRelativePath_同盘符返回相对路径()
    {
        Assert.Equal(@"b\c", PathCompat.GetRelativePath(@"C:\a", @"C:\a\b\c"));
    }

    // ---------- 测试替身 ----------

    /// <summary>记录底层被调用时拿到的是哪个数组实例与哪段区间。</summary>
    private sealed class RecordingStream : Stream
    {
        public byte[]? LastReadArray;
        public (int Offset, int Count)? LastReadRange;
        public byte[]? LastWriteArray;
        public (int Offset, int Count)? LastWriteRange;
        public List<byte> Written { get; } = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            LastReadArray = buffer;
            LastReadRange = (offset, count);
            for (var i = 0; i < count; i++) buffer[offset + i] = (byte)i;
            return Task.FromResult(count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            LastWriteArray = buffer;
            LastWriteRange = (offset, count);
            for (var i = 0; i < count; i++) Written.Add(buffer[offset + i]);
            return Task.CompletedTask;
        }

#if NET10_0_OR_GREATER
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (MemoryMarshal.TryGetArray<byte>(buffer, out var readSeg))
            {
                LastReadArray = readSeg.Array;
                LastReadRange = (readSeg.Offset, readSeg.Count);
            }
            for (var i = 0; i < buffer.Length; i++) buffer.Span[i] = (byte)i;
            return new ValueTask<int>(buffer.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (MemoryMarshal.TryGetArray<byte>(buffer, out var writeSeg))
            {
                LastWriteArray = writeSeg.Array;
                LastWriteRange = (writeSeg.Offset, writeSeg.Count);
            }
            foreach (var b in buffer.Span) Written.Add(b);
            return ValueTask.CompletedTask;
        }
#endif
    }

    /// <summary>非数组承载的 Memory：经 MemoryManager 暴露一段托管数组（TryGetArray 返回 false）。</summary>
    private sealed class NativeBufferOwner : MemoryManager<byte>
    {
        private readonly byte[] _buffer = new byte[64];

        public override Memory<byte> Memory => CreateMemory(_buffer.Length);

        public override Span<byte> GetSpan() => _buffer;

        // 被测路径不固定内存（仅经 Span 读写），无需真实 Pin；返回空句柄即可
        public override MemoryHandle Pin(int elementIndex = 0) => default;

        public override void Unpin() { }

        public void Fill(byte[] data)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            Array.Copy(data, _buffer, data.Length);
        }

        protected override void Dispose(bool disposing) { }
    }
}

/// <summary>
/// 测试临时目录的收尾清理（带重试）。Directory.Delete 在目录联接刚被移除、父目录仍短暂报「非空」，
/// 或被刚结束的请求遗留的句柄占用时会直接失败；逐次重试后才算尽力而为，不让每轮测试在 %TEMP% 留下残留。
/// </summary>
internal static class TestTempCleanup
{
    public static void DeleteDirectory(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
            catch { return; } // 不存在等：已清理
        }
    }
}
