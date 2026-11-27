using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Ha.Core.Support;

/// <summary>
/// 配置类小文件（集群配置 / 节点状态 / 集群 Token / 对端配置导出）的原子落盘，AGT-07。
/// 三个保证：
///  - 临时文件名带进程号与随机后缀——GUI、CLI、服务多进程同时保存同一目标时不会踩同一个 .tmp；
///  - 跨进程命名互斥 Global\HotHA.ConfigWrite 串行化「写临时文件 → 替换正式文件」，替换期间读者不会撞上
///    目标暂缺的窗口，两次保存也不会互相覆盖对方的半成品。互斥对象不可用（无权打开等）时退化为进程内互斥；
///  - 关闭写入流前刷盘：仅关句柄不保证数据已落盘，随后的重命名在断电时仍可能留下尾部为零的文件。
/// 写入中断（进程被杀 / 断电）时遗留的临时文件由 TryRecoverText 找回：主文件缺失而某个临时文件完整可解析
/// 时回退读取，不让一次中断演变成「配置丢失」。
/// 失败条件：目标目录不可写、写锁等待超时抛 IOException；任何失败都会清掉本次的临时文件。
/// </summary>
public static class AtomicFile
{
    /// <summary>跨进程写锁名。Global 前缀：服务（会话 0）与桌面进程（交互会话）看到同一个内核对象。</summary>
    public const string WriteMutexName = @"Global\HotHA.ConfigWrite";
    /// <summary>等待其他写入方释放的上限。持有方崩溃时内核自动释放互斥，正常不会有进程持有这么久。</summary>
    public static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<string, object> ProcessLocalLocks = new(StringComparer.Ordinal);
    private static int _pid = -1;

    private static int Pid
    {
        get
        {
            if (_pid < 0) _pid = Process.GetCurrentProcess().Id;
            return _pid;
        }
    }

    /// <summary>本次写入专用的临时文件路径：&lt;目标&gt;.&lt;pid&gt;.&lt;随机 8 位十六进制&gt;.tmp。</summary>
    public static string NewTempPath(string path) =>
        $"{path}.{Pid}.{HexCompat.ToHexString(CryptoCompat.SecureRandomBytes(4)).ToLowerInvariant()}.tmp";

    /// <summary>取跨进程写锁；用 using 持有。锁内再调 WriteUnderLock。</summary>
    public static WriteLockLease AcquireWriteLock() => AcquireWriteLock(WriteMutexName);

    internal static WriteLockLease AcquireWriteLock(string name)
    {
        Mutex? mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // 命名互斥不可用（已存在但 DACL 拒绝当前身份打开等）：进程内互斥兜底，至少保证本进程各写入方不互踩
            return AcquireProcessLocal(name);
        }
        try
        {
            // 等锁超时直接上抛，不降级：降级后各进程各写各的，等于没有互斥
            WaitIgnoringAbandonment(mutex, LockWaitTimeout);
            return new WriteLockLease(mutex, null);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private static WriteLockLease AcquireProcessLocal(string name)
    {
        // Monitor 对同一线程可重入：与内核互斥语义一致（Save 在外层已持锁时可再取）
        var gate = ProcessLocalLocks.GetOrAdd(name, _ => new object());
        if (!Monitor.TryEnter(gate, LockWaitTimeout))
            throw new IOException($"等待配置写入锁超时（{LockWaitTimeout.TotalSeconds:0}s），本进程其他线程正持有");
        return new WriteLockLease(null, gate);
    }

    private static void WaitIgnoringAbandonment(Mutex mutex, TimeSpan timeout)
    {
        bool acquired;
        try { acquired = mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { acquired = true; } // 持有方崩溃：互斥已归本线程
        if (!acquired)
            throw new IOException($"等待配置写入锁超时（{timeout.TotalSeconds:0}s），其他进程正持有配置写入锁");
    }

    /// <summary>写临时文件并替换目标（不加锁）。调用方须已持有 AcquireWriteLock 的写锁。
    /// protect=true 时文件以受保护 DACL 落地（见 SecureDirectory.ProtectFile）；收紧失败不阻断写入——
    /// 无 ACL 概念的介质（FAT/exFAT U 盘）上导出配置是既有用法。</summary>
    internal static void WriteUnderLock(string path, byte[] bytes, bool protect)
    {
        var tmp = NewTempPath(path);
        try
        {
            WriteTemp(tmp, bytes, protect);
            FileCompat.MoveWithOverwrite(tmp, path);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理尽力而为 */ }
            throw;
        }
    }

    /// <summary>加锁原子写：取写锁 → 写临时文件（刷盘）→ 替换目标。</summary>
    public static void Write(string path, string content, bool protect) =>
        Write(path, Encoding.UTF8.GetBytes(content), protect);

    public static void Write(string path, byte[] bytes, bool protect)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (AcquireWriteLock())
            WriteUnderLock(path, bytes, protect);
    }

    private static void WriteTemp(string tmp, byte[] bytes, bool protect)
    {
        // 先建空文件再收紧权限、最后才写入内容：敏感内容落地时文件已不可被宽泛主体读取
        if (protect)
        {
            using (new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { }
            try { SecureDirectory.ProtectFile(tmp); }
            catch (Exception)
            {
                // 收紧失败（介质不支持 ACL 等）：按原权限继续写，可用性优先
            }
        }
        using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(true);
    }

    /// <summary>主文件缺失时，在写入中断遗留的临时文件里找最新的一个「完整可解析」的内容。
    /// 同时认新旧两种临时文件命名（&lt;目标&gt;.&lt;pid&gt;.&lt;rand&gt;.tmp 与早期的 &lt;目标&gt;.tmp）。
    /// 返回 false 表示没有可用的临时文件。</summary>
    public static bool TryRecoverText(string path, Func<string, bool> isComplete, out string text, out string sourcePath)
    {
        text = "";
        sourcePath = "";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            var candidates = Directory.GetFiles(dir, Path.GetFileName(path) + ".*.tmp").ToList();
            var legacy = path + ".tmp";
            if (File.Exists(legacy)) candidates.Add(legacy);
            foreach (var candidate in candidates.OrderByDescending(f => File.GetLastWriteTimeUtc(f)))
            {
                string candidateText;
                try { candidateText = File.ReadAllText(candidate); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!isComplete(candidateText)) continue;
                text = candidateText;
                sourcePath = candidate;
                return true;
            }
        }
        catch
        {
            // 目录不可读等：没有可回退的内容
        }
        return false;
    }

    /// <summary>跨进程写锁的持有凭证。内核互斥必须由加锁的同一线程释放，本凭证只应在同步代码里用 using 持有。</summary>
    public sealed class WriteLockLease : IDisposable
    {
        private readonly Mutex? _mutex;
        private readonly object? _processLocalGate;

        internal WriteLockLease(Mutex? mutex, object? processLocalGate)
        {
            _mutex = mutex;
            _processLocalGate = processLocalGate;
        }

        public void Dispose()
        {
            try
            {
                if (_mutex is not null) _mutex.ReleaseMutex();
                else if (_processLocalGate is not null) Monitor.Exit(_processLocalGate);
            }
            catch (Exception)
            {
                // 释放失败（线程不符等）不反噬调用点；内核互斥随线程结束自然释放
            }
            finally
            {
                _mutex?.Dispose();
            }
        }
    }
}
