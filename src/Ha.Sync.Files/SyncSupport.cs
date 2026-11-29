using System.Runtime.InteropServices;

namespace Ha.Sync.Files;

/// <summary>
/// 单文件退避表：某个文件推不动（被业务独占、读到一半被改写、对端拒收）时，只让这一个路径按指数退避重试
/// （5s→10s→20s→40s→80s→160s→300s 封顶，带 ±15% 抖动），同任务其他文件照常同步。
/// 此前任一条目失败都触发任务级退避（最长 60s），退避期整任务不消费积压——目录里一个常开写入的日志文件
/// 就能把其他所有文件的同步从秒级拖成分钟级。成功即清除；条目数超上限时整表清空（全部回到立即可试）。
/// 线程安全。时间一律用 UTC（调用方传入，便于测试）。
/// </summary>
public sealed class PerItemBackoff
{
    public const int MaxDelaySec = 300;
    private const int BaseDelaySec = 5;
    private const int MaxTracked = 100_000;

    private readonly object _lock = new();
    private readonly Dictionary<string, (int Attempt, DateTime DueUtc)> _items = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastError;

    /// <summary>待重试的路径数。</summary>
    public int Count { get { lock (_lock) return _items.Count; } }

    /// <summary>最早的一个到期时刻（无待重试项时为 null）。</summary>
    public DateTime? NextDueUtc
    {
        get
        {
            lock (_lock)
            {
                DateTime? min = null;
                foreach (var kv in _items.Values)
                    if (min is null || kv.DueUtc < min) min = kv.DueUtc;
                return min;
            }
        }
    }

    /// <summary>最近一次失败的说明（状态文案用）。</summary>
    public string? LastError { get { lock (_lock) return _lastError; } set { lock (_lock) _lastError = value; } }

    /// <summary>该路径此刻是否可以尝试（没有退避记录，或已到期）。</summary>
    public bool IsDue(string relativePath, DateTime nowUtc)
    {
        lock (_lock)
        {
            return !_items.TryGetValue(relativePath, out var it) || nowUtc >= it.DueUtc;
        }
    }

    /// <summary>第 attempt 次失败后的退避时长（纯函数：5s 起步翻倍，300s 封顶）。</summary>
    public static TimeSpan DelayFor(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(BaseDelaySec * (1L << Math.Min(attempt - 1, 20)), MaxDelaySec));

    /// <summary>记录一次失败并排定下次重试时刻。</summary>
    public void RecordFailure(string relativePath, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (_items.Count >= MaxTracked && !_items.ContainsKey(relativePath)) _items.Clear();
            _items.TryGetValue(relativePath, out var cur);
            var attempt = cur.Attempt + 1;
            // 抖动：一批同时失败的文件（如对端短暂不可达）不会在同一毫秒一起重试
            var jitter = 0.85 + ((relativePath.GetHashCode() & 0x7FFF) % 3001) / 10000.0;
            var delay = TimeSpan.FromMilliseconds(DelayFor(attempt).TotalMilliseconds * jitter);
            _items[relativePath] = (attempt, nowUtc + delay);
        }
    }

    /// <summary>成功即清除；返回是否清掉了一条退避记录。</summary>
    public bool Clear(string relativePath)
    {
        lock (_lock) return _items.Remove(relativePath);
    }

    public bool Contains(string relativePath)
    {
        lock (_lock) return _items.ContainsKey(relativePath);
    }

    /// <summary>已到期的路径（调用方按此把被扣住的变更放回批处理）。</summary>
    public List<string> TakeDue(DateTime nowUtc)
    {
        lock (_lock)
        {
            List<string>? due = null;
            foreach (var kv in _items)
                if (nowUtc >= kv.Value.DueUtc) (due ??= new List<string>()).Add(kv.Key);
            return due ?? new List<string>();
        }
    }

    /// <summary>当前全部待重试路径的快照。</summary>
    public List<string> Paths()
    {
        lock (_lock) return _items.Keys.ToList();
    }
}

/// <summary>
/// 同步失败的分类：决定用任务级退避还是单文件退避。连接层异常（拒连/不可达/DNS/超时、对端根目录列举失败）
/// 是「对端整体不可用」——重试任何文件都没用，整任务退避并等待恢复；其余（共享冲突、读到一半被改写、
/// 对端 400/500 拒收单个文件、权限）只与这一个文件有关——只让它自己退避重试，同任务其他文件照常同步。
/// 按异常链逐层看：传输客户端把 socket 错误包在 InnerException 里。
/// </summary>
internal static class SyncFailure
{
    public static bool IsTransport(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is PeerUnreachableException || e is System.Net.Http.HttpRequestException
                || e is System.Net.Sockets.SocketException || e is TimeoutException)
                return true;
        }
        return false;
    }
}

/// <summary>
/// 文件系统原语（本模块私用）：原子替换与线程后台模式。
/// 原子替换：net4x 轨 File.Move(overwrite) 不存在，Ha.Core 的 FileCompat.MoveWithOverwrite 走「先删后移」——
/// 删除与移动之间进程被杀或断电，业务数据文件就没了；目标只读或被占用时 Delete 抛错，整次拉取在最后一步失败。
/// 这里直接 P/Invoke MoveFileEx(REPLACE_EXISTING | WRITE_THROUGH)：同卷内改名替换是原子的，断电后要么旧要么新。
/// </summary>
internal static class FileIo
{
    private const int MOVEFILE_REPLACE_EXISTING = 0x1;
    private const int MOVEFILE_WRITE_THROUGH = 0x8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

    /// <summary>用 source 原子替换 dest（dest 只读时先清只读位）。失败抛 IOException（带 Win32 错误码）。</summary>
    public static void ReplaceFile(string source, string dest)
    {
        try
        {
            var attrs = File.GetAttributes(dest);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(dest, attrs & ~FileAttributes.ReadOnly);
        }
        catch (FileNotFoundException) { /* dest 不存在：直接改名即可 */ }
        catch (DirectoryNotFoundException) { /* 同上 */ }

#if NET10_0_OR_GREATER
        if (File.Exists(dest))
        {
            // 同卷改名替换；目标被占用时 Windows 的替换语义会失败，交给异常路径
            try { File.Move(source, dest, overwrite: true); return; }
            catch (IOException) { /* 回落到 MoveFileEx（对只读/属性差异更宽容） */ }
        }
        else
        {
            File.Move(source, dest);
            return;
        }
#endif
        if (!MoveFileEx(source, dest, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
            throw new IOException($"原子替换失败：{source} → {dest}（Win32 错误 {Marshal.GetLastWin32Error()}）");
    }

    /// <summary>路径所在磁盘的可用字节；取不到（UNC/盘未就绪）返回 null。</summary>
    public static long? TryGetFreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- 线程后台模式（低 IO 优先级） ----
    private const int ThreadModeBackgroundBegin = 0x10000;
    private const int ThreadIoPriority = 33;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out byte info, int size, out int returnLength);

    /// <summary>
    /// 让当前线程进入后台模式（Very Low IO 优先级 + 低内存优先级）。返回进入后的 IO 优先级（0=Very Low…），
    /// 查询或设置失败返回 null。
    /// 为什么不是 ThreadPriority.Lowest：线程的 IO 优先级只在后台模式或 Idle 基优先级下才降，Lowest 的磁盘 IO
    /// 仍是 Normal——百万文件的元数据扫描、大文件哈希照旧和业务抢磁盘。只动文件同步自己的泵线程，
    /// 不动进程（进程级后台模式会把心跳、仲裁、控制通道一起降级）。Vista/Server 2008 起可用。
    /// </summary>
    public static int? TryEnterBackgroundMode()
    {
        try
        {
            var thread = GetCurrentThread();
            var inBackground = SetThreadPriority(thread, ThreadModeBackgroundBegin);
            // IO 优先级在内核里是一个字节（IO_PRIORITY_HINT）：按 4 字节去读，高 3 个字节是没被写过的栈内存
            byte ioPriority;
            var status = NtQueryInformationThread(thread, ThreadIoPriority, out ioPriority, sizeof(byte), out _);
            return status == 0 ? ioPriority : (inBackground ? 0 : (int?)null);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
