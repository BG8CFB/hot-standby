using System.IO;
using System.ServiceProcess;
using Ha.Core.Contracts;

namespace Ha.Gui.Services;

/// <summary>
/// 操作单飞与长操作提示：同一 key 的操作执行中，再触发（按钮 / 快捷键 / 右键菜单）直接被拒绝，
/// 不重复下发；窗口上的入口按 IsBusy 置灰。长操作开始 / 结束时发出 BusyChanged，由窗口显示提示条。
/// 所有成员只在界面线程调用（命令的 CanExecute 与事件处理器都在这里）。
/// 用法：await ops.RunExclusiveAsync("switch", "正在切换…", ct => service.RunAsync(Ops.Failover, null, ct));
/// </summary>
public sealed class OperationRunner
{
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private string? _busyText;

    /// <summary>某个 key 是否正在执行。</summary>
    public bool IsBusy(string key) => _running.Contains(key);

    /// <summary>是否有任何操作在执行（长操作期间所有入口一并失效，规格 2/2 §7.4）。</summary>
    public bool AnyBusy => _running.Count > 0;

    public IReadOnlyCollection<string> Running => _running.ToList();

    /// <summary>忙碌状态变化（开始 / 结束）：界面据此刷新命令的可用性与置灰原因。</summary>
    public event Action? Changed;

    /// <summary>长操作提示条：参数为提示文字，null = 收起。</summary>
    public event Action<string?>? BusyChanged;

    /// <summary>
    /// 操作进行中再显示提示条：用于「先确认、后执行」的操作——确认框还没回答时不该显示「正在切换」。
    /// 只在确有操作在执行时生效；该操作结束时提示条随 BusyChanged(null) 收起。
    /// </summary>
    public void Announce(string busyText)
    {
        if (_running.Count == 0) return;
        _busyText = busyText;
        BusyChanged?.Invoke(busyText);
    }

    /// <summary>
    /// 独占执行一个操作。busyText 非空时在执行期间显示提示条（说明在做什么、大约多久、不要重复操作）。
    /// 同一 key 已在执行时立即返回失败，不调用 work。
    /// </summary>
    public async Task<PipeResult<T>> RunExclusiveAsync<T>(string key, string? busyText,
        Func<CancellationToken, Task<PipeResult<T>>> work, CancellationToken ct)
    {
        if (!_running.Add(key))
            return PipeResult<T>.Fail(new PipeFailure(PipeFailureKind.Rejected, "同样的操作正在进行中，请等它结束", null));
        Changed?.Invoke();
        if (!string.IsNullOrEmpty(busyText))
        {
            _busyText = busyText;
            BusyChanged?.Invoke(busyText);
        }
        try
        {
            return await work(ct);
        }
        finally
        {
            _running.Remove(key);
            // 嵌套的操作（同一把键里再起操作）结束时提示条仍归外层；只有最外层结束才收起
            if (_busyText is not null && _running.Count == 0)
            {
                _busyText = null;
                BusyChanged?.Invoke(null);
            }
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// 操作记录（规格 2/2 §10「所有写操作完成后在事件页写一条操作记录」）：
/// 时间 / Windows 用户 / 操作 / 结果。内存环形队列 + 本地文件留痕（跨重启可查），
/// 文件按行追加 JSON，超过 1 MB 轮转一次。detail 不得写入密码等敏感内容。
/// 文件 IO（追加、首次读取、轮转改名）全部在线程池上串行执行：界面线程只写内存队列、只读内存快照（GUIS-07）。
/// </summary>
public sealed record OperationRecord(DateTime Time, string User, string Action, bool Success, string Detail);

public static class OperationLog
{
    public const int Capacity = 500;
    private const long RotateBytes = 1024 * 1024;

    private static readonly object Gate = new();
    private static Queue<OperationRecord> Queue = new();
    private static bool _loaded;

    /// <summary>文件操作链：每次追加接在上一次后面，后台单消费者逐个执行。</summary>
    private static Task _tail = Task.CompletedTask;

    /// <summary>事件页订阅：有新记录时刷新。</summary>
    public static event Action? Changed;

    /// <summary>当前 Windows 用户（域\用户名）。</summary>
    public static string UserName
    {
        get
        {
            var domain = Environment.UserDomainName;
            return string.IsNullOrEmpty(domain) ? Environment.UserName : domain + "\\" + Environment.UserName;
        }
    }

    private static string? _directoryOverride;

    private static string LogPath => Path.Combine(
        _directoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HotHA"),
        "operations.log");

    /// <summary>
    /// 测试用：把留痕文件指到别的目录并清空内存队列（不让测试写使用者的真实记录、也不读进既有记录）。
    /// 传 null 恢复默认目录。之前已排队的追加仍写到记录时的那个目录，不会因为换了目录而错投。
    /// </summary>
    internal static void UseDirectory(string? directory)
    {
        lock (Gate)
        {
            _directoryOverride = directory;
            Queue = new Queue<OperationRecord>();
            _loaded = false;
        }
    }

    /// <summary>记录一次写操作的结果：立刻进内存队列（事件页马上可见），文件追加在后台进行。</summary>
    public static void Record(string action, bool success, string detail = "")
    {
        var record = new OperationRecord(DateTime.Now, UserName, action, success, detail ?? "");
        lock (Gate)
        {
            // 目录在记录时就定下来：测试场景结束后切回默认目录，排队中的记录不会写到使用者的真实位置
            var directory = _directoryOverride;
            Queue.Enqueue(record);
            while (Queue.Count > Capacity) Queue.Dequeue();
            _tail = Enqueue(_tail, () =>
            {
                if (!string.Equals(directory, _directoryOverride, StringComparison.Ordinal)) return;
                EnsureLoadedLocked();
                AppendLocked(record);
            });
        }
        Changed?.Invoke();
    }

    /// <summary>全部记录（时间正序，旧 → 新）。</summary>
    public static IReadOnlyList<OperationRecord> Snapshot()
    {
        lock (Gate)
        {
            // 还没读过留痕文件（刚启动）：在后台读进来，这一轮先给内存里的
            if (!_loaded) _tail = Enqueue(_tail, EnsureLoadedLocked);
            return Queue.ToList();
        }
    }

    /// <summary>等排队的文件操作写完（退出前调用，限时）。</summary>
    public static Task FlushAsync(TimeSpan timeout)
    {
        Task tail;
        lock (Gate) tail = _tail;
        return Task.WhenAny(tail, Task.Delay(timeout));
    }

    /// <summary>把一段文件操作接在链尾：等上一次结束后在线程池上执行。</summary>
    private static Task Enqueue(Task previous, Action work) => Task.Run(async () =>
    {
        try { await previous.ConfigureAwait(false); } catch { /* 上一次的失败不挡这一次 */ }
        try
        {
            lock (Gate) work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 留痕文件写不了 / 读不了：内存记录仍在，事件页照常显示
        }
    });

    /// <summary>第一次用到留痕文件时把它读进来（只做一次）：文件里的旧记录排在内存里新记录的前面。</summary>
    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;
        var fromFile = new List<OperationRecord>();
        try
        {
            if (File.Exists(LogPath))
            {
                foreach (var line in File.ReadAllLines(LogPath))
                {
                    if (line.Length == 0) continue;
                    try
                    {
                        var r = System.Text.Json.JsonSerializer.Deserialize<OperationRecord>(line);
                        if (r is not null && !string.IsNullOrEmpty(r.Action)) fromFile.Add(r);
                    }
                    catch (System.Text.Json.JsonException) { /* 半截行：跳过 */ }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 留痕文件读不了不影响使用：从内存里已有的记录开始
        }
        if (fromFile.Count == 0) return;
        var merged = new Queue<OperationRecord>(fromFile);
        foreach (var record in Queue) merged.Enqueue(record);
        while (merged.Count > Capacity) merged.Dequeue();   // 超出上限时丢最旧的
        Queue = merged;
    }

    private static void AppendLocked(OperationRecord record)
    {
        try
        {
            var path = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > RotateBytes)
            {
                var backup = path + ".1";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(path, backup);
            }
            File.AppendAllText(path, System.Text.Json.JsonSerializer.Serialize(record) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 留痕文件写不了：内存记录仍在，事件页照常显示
        }
    }
}

/// <summary>
/// HotHA Windows 服务的启停（控制台以管理员身份运行，有权限）。
/// 用在「保存了要重启才生效的修改 → 立即重启」。会改变系统状态，测试与截图工具不得触发。
/// </summary>
public static class HotHaService
{
    /// <summary>服务状态；null = 本机没有安装 HotHA 服务。</summary>
    public static ServiceControllerStatus? Status() => ServiceStateProbe.QueryServiceStatus();

    /// <summary>重启 HotHA 服务，等到服务重新处于运行状态；返回 null = 成功，否则中文原因。</summary>
    public static async Task<string?> RestartAsync(TimeSpan timeout, CancellationToken ct)
    {
        return await Task.Run(async () =>
        {
            try
            {
                using var sc = new ServiceController(ControlService.ServiceName);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.StartPending)
                {
                    var waitStart = await WaitStatus(sc, ServiceControllerStatus.Running, timeout);
                    if (waitStart is not null) return waitStart;
                    sc.Refresh();
                }
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    var canStop = true;
                    try { canStop = sc.CanStop; } catch (InvalidOperationException) { return "本机没有安装 HotHA 服务"; }
                    if (!canStop) return "HotHA 服务当前不能停止（正在启动中），请稍后再试";
                    sc.Stop();
                    var stopErr = await WaitStatus(sc, ServiceControllerStatus.Stopped, timeout);
                    if (stopErr is not null) return stopErr;
                }
                ct.ThrowIfCancellationRequested();
                sc.Refresh();
                sc.Start();
                return await WaitStatus(sc, ServiceControllerStatus.Running, timeout);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return "已停止等待";
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message.Contains("1060", StringComparison.Ordinal) || ex.Message.Contains("未安装", StringComparison.Ordinal)
                    ? "本机没有安装 HotHA 服务" : "服务没有响应启停请求：" + ClusterStatusMapper.FirstSentence(ex.Message, 120);
            }
            catch (Exception ex)
            {
                return "重启 HotHA 服务没有完成：" + ClusterStatusMapper.FirstSentence(ex.Message, 120);
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task<string?> WaitStatus(ServiceController sc, ServiceControllerStatus target, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            sc.Refresh();
            if (sc.Status == target) return null;
            await Task.Delay(500);
        }
        return target == ServiceControllerStatus.Running ? "等待 HotHA 服务启动超时" : "等待 HotHA 服务停止超时";
    }
}
