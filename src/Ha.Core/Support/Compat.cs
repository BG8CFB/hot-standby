#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ha.Core.Support;

/// <summary>
/// 三轨兼容层（net10.0-windows 现代轨 / net48 老系统轨 / net462·2008 SP2 轨）。
/// 用途：集中承载 net10-only API 在 .NET Framework 上的等价实现；业务代码只调本层，
/// 禁止在调用点散落 #if（同一差异只允许出现在这一处）。
/// 失败条件：net4x 分支依赖 taskkill/RtlGetVersion 等 2008 SP2 起即存在的系统设施，无已知失败条件；
/// StreamCompat 的取消语义为「放弃等待」而非「中断底层 IO」，与既有调用点的外层超时兜底配套使用。
/// </summary>
public static class ProcessCompat
{
    /// <summary>等价 Process.WaitForExitAsync(ct)。取消只放弃等待、不杀进程（两轨一致）；
    /// 调用方在超时路径上自行终止进程。</summary>
    public static Task WaitForExitAsync(this Process process, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return process.WaitForExitAsync(cancellationToken);
#else
        // 已启动的阻塞委托不会因取消转为 Canceled：以 TCS 显式响应取消，调用方的超时判定才触发得了
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                process.WaitForExit();
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                registration.Dispose();
            }
        }, null);
        return completion.Task;
#endif
    }

    /// <summary>等价 Process.Kill(entireProcessTree: true)。net4x 经 taskkill /T /F 兜底。</summary>
    public static void KillEntireProcessTree(Process process)
    {
#if NET10_0_OR_GREATER
        process.Kill(entireProcessTree: true);
#else
        var psi = new ProcessStartInfo(SystemToolPath("taskkill.exe"), "/PID " + process.Id + " /T /F")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var killer = Process.Start(psi);
        killer?.WaitForExit(5000);
#endif
    }

    /// <summary>
    /// 系统工具（netsh / taskkill / ping 等）的绝对路径：%SystemRoot%\System32（32 位进程为 SysWOW64）。
    /// 不以裸名经搜索路径解析：应用目录与当前目录排在搜索路径最前，安装到用户可写目录时会被同名程序顶替。
    /// </summary>
    public static string SystemToolPath(string fileName) => Path.Combine(Environment.SystemDirectory, fileName);

    private static readonly Lazy<Encoding> LazySystemToolEncoding = new(LoadSystemToolEncoding);

    /// <summary>系统工具的输出编码：OEM 代码页——控制台程序重定向到管道时按它输出（简中 936、英文 437）。
    /// 恒按 UTF-8 或 GBK 解码，非对应区域的系统上错误文案就是乱码。取不到时代码页时回落 UTF-8。</summary>
    public static Encoding SystemToolEncoding => LazySystemToolEncoding.Value;

    private static Encoding LoadSystemToolEncoding()
    {
        try
        {
            var oemCodePage = (int)GetOEMCP();
#if NET10_0_OR_GREATER
            return CodePagesEncodingProvider.Instance.GetEncoding(oemCodePage) ?? Encoding.UTF8;
#else
            // net4x 无 CodePagesEncodingProvider 类型（属 System.Text.Encoding.CodePages 包）；
            // 全功能框架自带全部 Windows 代码页，直接按代码页取
            return Encoding.GetEncoding(oemCodePage);
#endif
        }
        catch
        {
            return Encoding.UTF8; // 代码页表在裁剪过的运行时上可能缺失
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    /// <summary>等价 psi.ArgumentList 逐项填充；net4x 无 ArgumentList，回落为带引号的 Arguments 串。</summary>
    public static void SetArguments(ProcessStartInfo psi, IEnumerable<string> arguments)
    {
#if NET10_0_OR_GREATER
        psi.Arguments = string.Empty;
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
#else
        psi.Arguments = string.Join(" ", arguments.Select(QuoteArgument));
#endif
    }

    /// <summary>
    /// Windows 命令行参数引用，与 ProcessStartInfo.ArgumentList 逐字符一致（MSVCRT 解析规则的逆运算）：
    /// 无空白、无引号则原样；否则两端加引号，引号前的连续反斜杠加倍，结尾的连续反斜杠也加倍。
    /// 结尾反斜杠不加倍时，「"C:\Program Files\…\data\"」里的 \" 被解析成转义引号，引号不闭合，
    /// 后面的参数全被并进同一个参数。
    /// </summary>
    public static string QuoteArgument(string? argument)
    {
        argument ??= string.Empty;
        if (argument.Length == 0) return "\"\"";
        if (!argument.Any(c => char.IsWhiteSpace(c) || c == '"')) return argument;

        var builder = new System.Text.StringBuilder(argument.Length + 2);
        builder.Append('"');
        var index = 0;
        while (index < argument.Length)
        {
            var backslashes = 0;
            while (index < argument.Length && argument[index] == '\\')
            {
                index++;
                backslashes++;
            }
            if (index == argument.Length)
            {
                builder.Append('\\', backslashes * 2); // 结尾的连续反斜杠：不能被当成引号的转义前缀
                break;
            }
            var current = argument[index++];
            if (current == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(current);
            }
        }
        builder.Append('"');
        return builder.ToString();
    }
}

public static class HexCompat
{
    /// <summary>等价 Convert.ToHexString（小写输入容忍，输出大写）。</summary>
    public static string ToHexString(byte[] bytes)
    {
#if NET10_0_OR_GREATER
        return Convert.ToHexString(bytes);
#else
        return BitConverter.ToString(bytes).Replace("-", string.Empty);
#endif
    }

    /// <summary>等价 Convert.FromHexString；非法字符抛 FormatException（与 net10 行为一致）。</summary>
    public static byte[] FromHexString(string hex)
    {
#if NET10_0_OR_GREATER
        return Convert.FromHexString(hex);
#else
        if ((hex.Length & 1) == 1)
            throw new FormatException("The input string length must be even.");
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            var hi = ParseNibble(hex[i * 2]);
            var lo = ParseNibble(hex[i * 2 + 1]);
            bytes[i] = (byte)((hi << 4) | lo);
        }
        return bytes;
#endif
    }

#if !NET10_0_OR_GREATER
    private static int ParseNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => throw new FormatException("Invalid hexadecimal digit: " + c),
    };
#endif
}

public static class HashCompat
{
    /// <summary>等价 SHA256.HashData（一次性哈希，无流式状态）。</summary>
    public static byte[] Sha256HashData(byte[] data)
    {
#if NET10_0_OR_GREATER
        return SHA256.HashData(data);
#else
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
#endif
    }
}

public static class FileCompat
{
    private const uint MOVEFILE_REPLACE_EXISTING = 0x1;
    private const uint MOVEFILE_WRITE_THROUGH = 0x8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, uint dwFlags);

    /// <summary>
    /// 等价 File.Move(src, dst, overwrite: true)：同卷内原子替换——目标在任一时刻要么是旧版本、要么是新版本，
    /// 不存在「已删未移」的窗口（配置/状态落盘与数据面 PUT 落盘共用，断电或被杀都不会丢目标文件）。
    /// 失败条件：源文件不存在抛 FileNotFoundException；目标被其它进程以不共享删除的方式打开、只读等
    /// 原因被系统拒绝时抛 IOException / UnauthorizedAccessException（Win32 错误码按运行时规则映射）。
    /// </summary>
    public static void MoveWithOverwrite(string sourceFileName, string destFileName)
    {
#if NET10_0_OR_GREATER
        File.Move(sourceFileName, destFileName, overwrite: true);
#else
        if (!File.Exists(sourceFileName)) throw new FileNotFoundException(null, sourceFileName);
        // MOVEFILE_REPLACE_EXISTING：目标存在即覆盖（重命名语义，非「删后移」）；
        // MOVEFILE_WRITE_THROUGH：函数返回前完成落盘（跨卷拷贝场景下刷盘后再返回）
        if (!MoveFileEx(sourceFileName, destFileName, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
#endif
    }

    // ---- net4x 缺失的 File 异步静态方法等价（File 静态类无法扩展，调用点统一改 FileCompat. 前缀）----

    /// <summary>等价 File.ReadAllTextAsync。</summary>
    public static Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.ReadAllTextAsync(path, cancellationToken);
#else
        => Task.Run(() => File.ReadAllText(path), cancellationToken);
#endif

    /// <summary>等价 File.WriteAllTextAsync。</summary>
    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.WriteAllTextAsync(path, contents, cancellationToken);
#else
        => Task.Run(() => File.WriteAllText(path, contents), cancellationToken);
#endif

    /// <summary>等价 File.ReadAllLinesAsync。</summary>
    public static Task<string[]> ReadAllLinesAsync(string path, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.ReadAllLinesAsync(path, cancellationToken);
#else
        => Task.Run(() => File.ReadAllLines(path), cancellationToken);
#endif

    /// <summary>等价 File.WriteAllLinesAsync。</summary>
    public static Task WriteAllLinesAsync(string path, IEnumerable<string> lines, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.WriteAllLinesAsync(path, lines, cancellationToken);
#else
        => Task.Run(() => File.WriteAllLines(path, lines), cancellationToken);
#endif

    /// <summary>等价 File.ReadAllBytesAsync。</summary>
    public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.ReadAllBytesAsync(path, cancellationToken);
#else
        => Task.Run(() => File.ReadAllBytes(path), cancellationToken);
#endif

    /// <summary>等价 File.WriteAllBytesAsync。</summary>
    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
#if NET10_0_OR_GREATER
        => File.WriteAllBytesAsync(path, bytes, cancellationToken);
#else
        => Task.Run(() => File.WriteAllBytes(path, bytes), cancellationToken);
#endif
}

public static class FileSystemCompat
{
    /// <summary>
    /// 路径是否为「名字代理类」重解析点——目录联接、符号链接、DFS 名字空间这类会把路径重定向到别处的链接
    /// （IO_REPARSE_TAG_IS_NAME_SURROGATE）。数据去重、云文件占位等同样带 ReparsePoint 属性但不改变路径指向，
    /// 不算在内：去重卷上的备份目录是正常业务目录。
    /// 失败条件：路径不存在或无法打开（含超长路径在 net4x 上超出 MAX_PATH）时返回 false。
    /// </summary>
    public static bool IsNameSurrogateLink(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
#if NET10_0_OR_GREATER
        try
        {
            var info = Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch { return false; }
#else
        Win32FindData data;
        using (var handle = FindFirstFile(path, out data))
        {
            if (handle.IsInvalid) return false;
            return (data.dwFileAttributes & (int)FileAttributes.ReparsePoint) != 0
                   && (data.dwReserved0 & NameSurrogateTagBit) != 0;
        }
#endif
    }

#if !NET10_0_OR_GREATER
    // IO_REPARSE_TAG_IS_NAME_SURROGATE：重分析标记的第 29 位标识「名字代理」类链接
    private const uint NameSurrogateTagBit = 0x20000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public int dwFileAttributes;
        // FILETIME 是两个 DWORD、4 字节对齐：用 8 字节对齐的 long 会把其后的字段整体后移 4 字节
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public int nFileSizeHigh;
        public int nFileSizeLow;
        public uint dwReserved0; // 重解析标记（带 ReparsePoint 属性时有效）
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    /// <summary>FindFirstFile 句柄的包装（.NET Framework 自带的 SafeFindHandle 不可访问）。</summary>
    private sealed class SafeFindHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeFindHandle() : base(true) { }

        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFindHandle FindFirstFile(string lpFileName, out Win32FindData lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);
#endif
}

public static class PathCompat
{
    /// <summary>等价 Path.GetRelativePath；net4x 经 Uri.MakeRelativeUri 实现。
    /// 两者没有相对关系（不同盘符 / 不同 UNC 共享）时返回目标绝对路径——与 net10 的 Path.GetRelativePath 一致。</summary>
    public static string GetRelativePath(string relativeTo, string path)
    {
#if NET10_0_OR_GREATER
        return Path.GetRelativePath(relativeTo, path);
#else
        var from = Path.GetFullPath(relativeTo);
        var to = Path.GetFullPath(path);
        if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase)) return to;
        if (!from.EndsWith(Path.DirectorySeparatorChar))
            from += Path.DirectorySeparatorChar;
        var fromUri = new Uri(from);
        var toUri = new Uri(to);
        var relative = fromUri.MakeRelativeUri(toUri).ToString();
        return Uri.UnescapeDataString(relative).Replace('/', Path.DirectorySeparatorChar);
#endif
    }
}

public static class CryptoCompat
{
    /// <summary>等价 CryptographicOperations.FixedTimeEquals 的常量时间比较。</summary>
    public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
#if NET10_0_OR_GREATER
        return CryptographicOperations.FixedTimeEquals(left, right);
#else
        if (left.Length != right.Length)
            return false;
        var diff = 0;
        for (var i = 0; i < left.Length; i++)
            diff |= left[i] ^ right[i];
        return diff == 0;
#endif
    }

    /// <summary>等价 RandomNumberGenerator.GetBytes(int)：加密安全随机字节。</summary>
    public static byte[] SecureRandomBytes(int length)
    {
        var bytes = new byte[length];
#if NET10_0_OR_GREATER
        RandomNumberGenerator.Fill(bytes);
#else
        using var rng = new RNGCryptoServiceProvider();
        rng.GetBytes(bytes);
#endif
        return bytes;
    }

    /// <summary>等价 Random.Shared：进程内可复用的线程安全随机源。</summary>
    public static Random Shared
    {
        get
        {
#if NET10_0_OR_GREATER
            return Random.Shared;
#else
            _threadRandom ??= new Random(Environment.TickCount ^ Environment.CurrentManagedThreadId);
            return _threadRandom;
#endif
        }
    }

#if !NET10_0_OR_GREATER
    [ThreadStatic]
    private static Random? _threadRandom;
#endif
}

public static class StreamCompat
{
    /// <summary>
    /// 等价 Stream.ReadAsync(Memory&lt;byte&gt;, ct)。Memory 由数组承载时直接下传数组重载——零拷贝、零额外分配；
    /// 否则（自定义 MemoryManager 等）net4x 经临时数组中转。
    /// </summary>
    public static async Task<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
#else
        if (MemoryMarshal.TryGetArray<byte>(buffer, out var segment)) // net4x 的 System.Memory 只有 ReadOnlyMemory 重载，泛型实参须显式给出
            return await stream.ReadAsync(segment.Array!, segment.Offset, segment.Count, cancellationToken).ConfigureAwait(false);
        var rent = new byte[buffer.Length];
        var read = await stream.ReadAsync(rent, 0, rent.Length, cancellationToken).ConfigureAwait(false);
        rent.AsSpan(0, read).CopyTo(buffer.Span);
        return read;
#endif
    }

    /// <summary>
    /// 等价 Stream.WriteAsync(ReadOnlyMemory&lt;byte&gt;, ct)。ReadOnlyMemory 由数组承载时直接下传数组重载；
    /// 否则 net4x 经临时数组中转。
    /// </summary>
    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
#else
        if (MemoryMarshal.TryGetArray<byte>(buffer, out var segment))
        {
            await stream.WriteAsync(segment.Array!, segment.Offset, segment.Count, cancellationToken).ConfigureAwait(false);
            return;
        }
        var rent = buffer.ToArray();
        await stream.WriteAsync(rent, 0, rent.Length, cancellationToken).ConfigureAwait(false);
#endif
    }
}

public static class PipeCompat
{
    /// <summary>
    /// 创建带 DACL 的命名管道服务端。
    /// net10：NamedPipeServerStreamAcl.Create；net4x：带 PipeSecurity 的构造函数重载（net35+ 即有）。
    /// </summary>
    public static NamedPipeServerStream CreateServer(
        string pipeName,
        PipeDirection direction,
        int maxNumberOfServerInstances,
        PipeTransmissionMode transmissionMode,
        PipeOptions options,
        int inBufferSize,
        int outBufferSize,
        PipeSecurity? pipeSecurity)
    {
#if NET10_0_OR_GREATER
        return NamedPipeServerStreamAcl.Create(
            pipeName, direction, maxNumberOfServerInstances, transmissionMode,
            options, inBufferSize, outBufferSize, pipeSecurity);
#else
        return new NamedPipeServerStream(
            pipeName, direction, maxNumberOfServerInstances, transmissionMode,
            options, inBufferSize, outBufferSize, pipeSecurity);
#endif
    }

    /// <summary>
    /// 等价 NamedPipeClientStream.ConnectAsync(timeout, ct)。
    /// 已知 Win11 26100 上 ConnectAsync 可能永不返回（既有记忆），调用方保留 Task.WhenAny 硬超时兜底；
    /// net4x 分支为同步 Connect 包 Task.Run，天然可被外层 WhenAny 放弃。
    /// </summary>
    public static Task ConnectAsync(NamedPipeClientStream client, int timeout, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return client.ConnectAsync(timeout, cancellationToken);
#else
        return Task.Run(() => client.Connect(timeout), CancellationToken.None);
#endif
    }

    /// <summary>
    /// 等价 NamedPipeServerStream.WaitForConnectionAsync(ct)。
    /// net4x 分支：取消仅放弃等待线程（阻塞的 WaitForConnection 线程随进程终结，
    /// 仅服务停机路径会触发，可接受）；扩展形式在 net10 上被同名实例方法遮蔽。
    /// </summary>
    public static Task WaitForConnectionAsync(this NamedPipeServerStream server, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return server.WaitForConnectionAsync(cancellationToken);
#else
        return Task.Run(server.WaitForConnection, cancellationToken);
#endif
    }
}

public static class TaskCompat
{
    /// <summary>
    /// 等价 Task.WaitAsync(timeout, ct)：超时抛 TimeoutException，取消抛 OperationCanceledException（两轨一致）。
    /// 作为 Task 的扩展方法定义，net10 上被同名实例方法遮蔽（重载决议优先实例）。
    /// </summary>
    public static async Task WaitAsync(this Task task, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
#else
        var delay = Task.Delay(timeout, cancellationToken);
        var completed = await Task.WhenAny(task, delay).ConfigureAwait(false);
        if (completed != task)
        {
            cancellationToken.ThrowIfCancellationRequested(); // 调用方取消优先于超时
            throw new TimeoutException("The operation has timed out.");
        }
        await task.ConfigureAwait(false);
#endif
    }
}

public static class CharCompat
{
    /// <summary>等价 char.IsAsciiLetterOrDigit（netcore2+ 才有，net4x 手写区间判定）。</summary>
    public static bool IsAsciiLetterOrDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
}

public static class TextCompat
{
    /// <summary>等价 TextReader.ReadToEndAsync(ct)；net4x 分支忽略 ct（短读场景，取消语义丢失可接受）。
    /// 扩展方法形式：net10 上被同名实例方法遮蔽，原调用写法两轨均可编译。</summary>
    public static Task<string> ReadToEndAsync(this TextReader reader, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return reader.ReadToEndAsync(cancellationToken);
#else
        return reader.ReadToEndAsync();
#endif
    }

    /// <summary>等价 StreamReader.ReadAsync(Memory&lt;char&gt;, ct)；net4x 经 char[] 中转。
    /// 扩展方法形式：net10 上被同名实例方法遮蔽。</summary>
    public static async Task<int> ReadAsync(this StreamReader reader, Memory<char> buffer, CancellationToken cancellationToken = default)
    {
#if NET10_0_OR_GREATER
        return await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
#else
        var rent = new char[buffer.Length];
        var read = await reader.ReadAsync(rent, 0, rent.Length).ConfigureAwait(false);
        rent.AsSpan(0, read).CopyTo(buffer.Span);
        return read;
#endif
    }
}

public static class StringCompat
{
    // 以下扩展在 net10 上被同名实例方法遮蔽（重载决议优先实例方法），单源码两轨行为一致；
    // net4x 缺这些 char 重载，由此补齐。勿改成带 StringSplitOptions 的扩展——TrimEntries
    // 枚举值在 net4x 上不存在，调用点无法编译，拆分语义必须用下面的命名方法。

    /// <summary>等价 string.Contains(char)。</summary>
    public static bool Contains(this string self, char value) => self.IndexOf(value) >= 0;

    /// <summary>等价 string.StartsWith(char)。</summary>
    public static bool StartsWith(this string self, char value) =>
        self.Length > 0 && self[0] == value;

    /// <summary>等价 string.EndsWith(char)。</summary>
    public static bool EndsWith(this string self, char value) =>
        self.Length > 0 && self[self.Length - 1] == value;

    /// <summary>等价 Split(char, StringSplitOptions.TrimEntries)：先 Trim 再剔除空段。</summary>
    public static string[] SplitTrim(this string self, params char[] separators)
    {
        return self.Split(separators)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToArray();
    }
}

public static class OsCompat
{
    /// <summary>
    /// 取真实 OS 版本：经 ntdll!RtlGetVersion 直读（2000 起 stable，无 manifest 依赖，
    /// 不受 GetVersionEx 兼容性谎言影响——net4x 未声明 supportedOS GUID 时 Win8.1+ 会谎报 6.2.9200）。
    /// 失败回落 Environment.OSVersion。
    /// </summary>
    public static Version GetRealVersion()
    {
        try
        {
            var info = new OsVersionInfoExW();
            info.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OsVersionInfoExW));
            if (RtlGetVersion(ref info) == 0)
                return new Version(info.dwMajorVersion, info.dwMinorVersion, info.dwBuildNumber);
        }
        catch
        {
            // P/Invoke 通道异常时回落托管 API，不吞其它语义
        }
        return Environment.OSVersion.Version;
    }

    /// <summary>产品最低支持版本：Windows Server 2008 SP2（内核 6.0.6002，Vista 内核同代）。</summary>
    public static readonly Version MinimumSupported = new(6, 0, 6002);

    /// <summary>当前系统是否 ≥ 指定版本（含 SP 修订位）。</summary>
    public static bool IsAtLeast(int major, int minor, int build)
        => GetRealVersion() >= new Version(major, minor, build);

    /// <summary>等价 OperatingSystem.IsWindows()（net4x 无该类型；平台恒真性由环境判定保持）。</summary>
    public static bool IsWindows()
#if NET10_0_OR_GREATER
        => OperatingSystem.IsWindows();
#else
        => Environment.OSVersion.Platform == PlatformID.Win32NT;
#endif

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OsVersionInfoExW versionInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersionInfoExW
    {
        public int dwOSVersionInfoSize;
        public int dwMajorVersion;
        public int dwMinorVersion;
        public int dwBuildNumber;
        public int dwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szCSDVersion;
        public ushort wServicePackMajor;
        public ushort wServicePackMinor;
        public ushort wSuiteMask;
        public byte wProductType;
        public byte wReserved;
    }
}
