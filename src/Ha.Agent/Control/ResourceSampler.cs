using System.Diagnostics;
using System.Runtime.InteropServices;
using Ha.Core.Contracts;

namespace Ha.Agent.Control;

/// <summary>
/// 资源采样器（stats op 数据源 / GUI 实时资源监控曲线）：
/// 2s 周期采样 CPU/内存/磁盘，环形保留 1800 点（≈1 小时）。
/// CPU 用 GetSystemTimes 差分、内存用 GlobalMemoryStatusEx——均为 P/Invoke，
/// 不经 WMI/System.Management（net4x 轨免补包引用；服务态无 WMI 权限坑；采样不产生子进程）。
/// 磁盘取系统盘（任务数据盘千差万别，趋势监控统一用系统盘口径）。
/// 线程安全：采样在 Timer 线程、读取在管道线程，全部经 _lock；Snapshot() 返回深拷贝。
/// </summary>
public sealed class ResourceSampler : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    private const int Capacity = 1800;
    private static readonly double Gb = 1024.0 * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Queue<StatsPoint> _points = new();
    private readonly System.Threading.Timer _timer; // 全限定：防 System.Timers.Timer 撞名（CS0104 实测坑）
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    // 差分基准（首次采样为 0 → CPU 记 0，第二个周期起有值）
    private long _lastIdle, _lastKernel, _lastUser;
    private int _cpuPercent;
    private int _memPercent;
    private double _diskFreeGb;
    private double _diskTotalGb;
    private double _agentMemMb;
    private bool _cpuValid;
    private bool _memValid;

    public ResourceSampler()
    {
        Tick(); // 立即采首样：stats op 首次调用即有当前值（CPU 首样为差分基准，下一周期起有效）
        _timer = new System.Threading.Timer(_ => Tick(), null,
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void Tick()
    {
        try
        {
            GetSystemTimes(out var idleFt, out var kernelFt, out var userFt);
            long idle = ((long)idleFt.dwHighDateTime << 32) | idleFt.dwLowDateTime;
            long kernel = ((long)kernelFt.dwHighDateTime << 32) | kernelFt.dwLowDateTime;
            long user = ((long)userFt.dwHighDateTime << 32) | userFt.dwLowDateTime;
            var dTotal = (kernel + user) - (_lastKernel + _lastUser);
            var dIdle = idle - _lastIdle;
            _lastIdle = idle;
            _lastKernel = kernel;
            _lastUser = user;
            int? cpu = dTotal > 0
                ? Math.Max(0, Math.Min(100, (int)(100 - 100.0 * dIdle / dTotal)))
                : null;

            var memStat = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            int? mem = GlobalMemoryStatusEx(ref memStat) ? (int)memStat.dwMemoryLoad : null;

            double? freeGb = null, totalGb = null;
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    freeGb = drive.TotalFreeSpace / Gb;
                    totalGb = drive.TotalSize / Gb;
                }
            }
            catch { /* 光驱等极端场景：保持旧值 */ }

            var agentMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024);
            lock (_lock)
            {
                if (cpu is int c) { _cpuPercent = c; _cpuValid = true; }
                if (mem is int m) { _memPercent = m; _memValid = true; }
                if (freeGb is double f && totalGb is double t) { _diskFreeGb = f; _diskTotalGb = t; }
                _agentMemMb = agentMb;
                // 历史点的 Disk 仍是「剩余」百分比（资源监控曲线的既有口径）
                var diskFreePct = _diskTotalGb > 0 ? (int)Math.Round(100.0 * _diskFreeGb / _diskTotalGb) : 0;
                _points.Enqueue(new StatsPoint(DateTime.Now.ToString("HH:mm:ss"), _cpuPercent, _memPercent, diskFreePct));
                while (_points.Count > Capacity) _points.Dequeue();
            }
        }
        catch { /* 采样失败保持旧值，绝不反噬 Timer 线程 */ }
    }

    /// <summary>当前占用率，不含历史点。心跳发送线程与 status 应答用；null=该项尚无成功样本。</summary>
    public readonly record struct OsReading(int? Cpu, int? Mem, int? DiskUsed, double? DiskFreeGb);

    /// <summary>锁内只读三个百分比和剩余容量，不拷贝环形历史。</summary>
    public OsReading Current()
    {
        lock (_lock)
        {
            int? disk = _diskTotalGb > 0
                ? (int)Math.Round(100.0 * (_diskTotalGb - _diskFreeGb) / _diskTotalGb)
                : null;
            return new OsReading(
                _cpuValid ? _cpuPercent : null,
                _memValid ? _memPercent : null,
                disk,
                _diskTotalGb > 0 ? _diskFreeGb : null);
        }
    }

    /// <summary>当前值 + 历史点深拷贝（管道序列化用）。</summary>
    public ResourceStatsDto Snapshot()
    {
        lock (_lock)
        {
            return new ResourceStatsDto
            {
                CpuPercent = _cpuPercent,
                MemPercent = _memPercent,
                DiskFreeGb = _diskFreeGb,
                DiskTotalGb = _diskTotalGb,
                AgentMemMb = _agentMemMb,
                UptimeSec = (long)(DateTime.UtcNow - _startedUtc).TotalSeconds,
                Points = _points.ToList()
            };
        }
    }

    private int _disposed;

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _timer.Dispose();
        lock (_lock) _points.Clear();
    }
}
