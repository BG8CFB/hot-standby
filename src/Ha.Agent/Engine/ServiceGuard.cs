using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 受控服务的启停操作面（引擎只依赖它；生产实现是 <see cref="ServiceGuard"/>，测试注入替身模拟慢停 / 慢起）。
/// </summary>
internal interface IGuardedServiceController
{
    bool IsRunning(string serviceName);

    /// <summary>并行拉起全部服务，总耗时不超过 totalBudget；返回没能在预算内运行起来的服务与原因。</summary>
    Task<IReadOnlyList<(string Service, string Error)>> EnsureAllRunningAsync(IReadOnlyList<string> services,
        TimeSpan totalBudget, CancellationToken ct);

    /// <summary>并行停止全部服务（逆序 + 依赖闭包），总耗时不超过 totalBudget；返回没停下来的服务与原因。</summary>
    Task<IReadOnlyList<(string Service, string Error)>> EnsureAllStoppedAsync(IReadOnlyList<string> services,
        TimeSpan totalBudget, CancellationToken ct);
}

internal sealed class ServiceGuardController : IGuardedServiceController
{
    /// <summary>生产实现无状态，引擎与巡检共用一个实例。</summary>
    internal static readonly ServiceGuardController Instance = new();

    public bool IsRunning(string serviceName) => ServiceGuard.IsRunning(serviceName);

    public Task<IReadOnlyList<(string Service, string Error)>> EnsureAllRunningAsync(IReadOnlyList<string> services,
        TimeSpan totalBudget, CancellationToken ct) => ServiceGuard.EnsureAllRunningAsync(services, totalBudget, ct);

    public Task<IReadOnlyList<(string Service, string Error)>> EnsureAllStoppedAsync(IReadOnlyList<string> services,
        TimeSpan totalBudget, CancellationToken ct) => ServiceGuard.EnsureAllStoppedAsync(services, totalBudget, ct);
}

/// <summary>
/// 受控服务守护（System.ServiceProcess.ServiceController——状态枚举不受系统语言影响，替代 sc 文本解析）。
/// 成为主：VIP → Provider 升主 → 并行拉起受控服务（失败告警不回滚，可用性优先）；
/// 成为备：解绑 VIP → 并行停止受控服务（逆序 + 依赖闭包）→ Provider 降级。
/// 并行启停：先把指令全部发出再统一等待，升主 / 降备的总耗时由总预算封顶——单个服务的 30s 上限不再逐个叠加。
/// 三段式停止（优雅 stop → 超时 → 强杀进程树兜底）：
///   ① 递归停止依赖闭包（EnumDependentServices 语义——对「有运行中依赖方」的服务直接 Stop 会被 SCM 拒绝）；
///   ② 优雅 Stop + 轮询等待（超时上限内）；依赖方停止失败不跳过目标服务，目标服务照常尝试；
///   ③ 仍存活且已下发过停止指令的服务查 PID 强杀进程树——仅优雅路径超时后触发；不允许停止（CanStop=false）
///      的服务直接报明确错误，不强杀（强杀系统服务可能引发系统级副作用）。
/// EnsureRunning 对称恢复：目标启动后，拉起处于停止态的依赖方（故障切换停掉的 SQLServerAgent 等）。
/// 失败条件：服务不存在 / 启动或停止超时 / 不允许停止；调用方决定告警还是阻断（引擎只告警）。
/// </summary>
public static class ServiceGuard
{
    /// <summary>单个服务启动 / 优雅停止的默认上限。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>引擎升降角色时受控服务启停的总预算（全部服务并行，共享这一份）。</summary>
    public static readonly TimeSpan RoleChangeBudget = TimeSpan.FromSeconds(45);

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const int ServiceStatusProcessBytes = 36;

    // advapi32 的服务控制管理器接口：Windows 2000 起可用，net10 与 net4x 两轨同一声明（WMI 不可用时的 PID 后备途径）
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>确保服务 RUNNING：START + 轮询（已运行幂等成功），运行后拉起处于停止态的依赖闭包。</summary>
    public static async Task<string?> EnsureRunningAsync(string serviceName, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? DefaultTimeout;
        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                if (sc.Status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.Refresh();
                }
                var deadline = DateTime.UtcNow + limit;
                while (DateTime.UtcNow < deadline && sc.Status != ServiceControllerStatus.Running)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    try { sc.Refresh(); } catch { break; } // 服务被卸载等场景
                }
                if (sc.Status != ServiceControllerStatus.Running)
                    return $"服务 {serviceName} 启动超时（当前 {sc.Status}）";
            }

            foreach (var err in await StartStoppedDependentsAsync(serviceName, limit, ct).ConfigureAwait(false))
                Debug.WriteLine($"依赖服务启动: {err}"); // 单个依赖失败不阻断整体
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return DescribeControlFailure(serviceName, ex, "启动");
        }
    }

    /// <summary>服务是否 RUNNING（巡检用快速判定；不存在/权限异常返回 false，不抛出）。</summary>
    public static bool IsRunning(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch { return false; }
    }

    /// <summary>确保服务 STOPPED（三段式，见类注释）；已停止幂等成功。</summary>
    public static async Task<string?> EnsureStoppedAsync(string serviceName, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var errors = await EnsureAllStoppedAsync(new[] { serviceName }, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        return errors.Count == 0 ? null : string.Join("；", errors.Select(e => e.Error));
    }

    /// <summary>
    /// 并行拉起：先按配置顺序把启动指令全部发出（依赖序：排在前面的先发），再统一等待到总预算用尽；
    /// 已运行的服务用剩余预算拉起其停止态的依赖方。返回没能在预算内运行起来的服务与原因。
    /// 取消（引擎停止）时立即返回已知的错误，不再等待。
    /// </summary>
    public static async Task<IReadOnlyList<(string Service, string Error)>> EnsureAllRunningAsync(
        IReadOnlyList<string> services, TimeSpan totalBudget, CancellationToken ct)
    {
        var errors = new List<(string, string)>();
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (services.Count == 0) return errors;
        var deadline = DateTime.UtcNow + totalBudget;

        foreach (var svc in services)
        {
            try
            {
                using var sc = new ServiceController(svc);
                var status = sc.Status;
                if (status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.Refresh();
                }
                else if (status == ServiceControllerStatus.Paused || status == ServiceControllerStatus.PausePending)
                {
                    sc.Continue(); // 暂停态的服务对外不可用，等同于没在运行
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(svc);
                errors.Add((svc, DescribeControlFailure(svc, ex, "启动")));
            }
        }

        // 只等「启动指令已被接受」的服务：不存在 / 被拒绝的服务不会因为运行起来而多等一份预算
        await WaitUntilAsync(() => services.Where(s => !failed.Contains(s)).All(s => SafeStatus(s) == ServiceControllerStatus.Running), deadline, ct).ConfigureAwait(false);

        foreach (var svc in services)
        {
            if (failed.Contains(svc)) continue;
            var status = SafeStatus(svc);
            if (status != ServiceControllerStatus.Running)
            {
                errors.Add((svc, $"服务 {svc} 启动超时（当前 {status?.ToString() ?? "状态未知"}）"));
                continue;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            foreach (var err in await StartStoppedDependentsAsync(svc, remaining, ct).ConfigureAwait(false))
                errors.Add(err);
        }
        return errors;
    }

    /// <summary>
    /// 并行停止：按逆序展开「受控服务 + 其依赖闭包」（依赖它的一方先停），先把停止指令尽量全部发出，再统一等待；
    /// 有依赖方仍在运行而被 SCM 拒绝的服务在等待期间重发指令——某个依赖方停不下来不等于目标服务不处理。
    /// 预算用尽仍在运行且已下发过停止指令的服务走强杀；不允许停止的服务只报错。返回没停下来的服务与原因。
    /// </summary>
    public static async Task<IReadOnlyList<(string Service, string Error)>> EnsureAllStoppedAsync(
        IReadOnlyList<string> services, TimeSpan totalBudget, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (services.Count == 0) return Array.Empty<(string, string)>();
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var svc = services[i];
            try
            {
                using var sc = new ServiceController(svc);
                foreach (var dep in CollectDependentsDeep(sc))
                {
                    using (dep)
                    {
                        if (seen.Add(dep.ServiceName)) ordered.Add(dep.ServiceName);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors[svc] = DescribeControlFailure(svc, ex, "停止");
            }
            if (seen.Add(svc)) ordered.Add(svc);
        }

        var deadline = DateTime.UtcNow + totalBudget;
        var issued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cancelled = false;
        try
        {
            IssueStops(ordered, issued, errors);
            while (DateTime.UtcNow < deadline && ordered.Any(s => !errors.ContainsKey(s) && SafeStatus(s) != ServiceControllerStatus.Stopped))
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                IssueStops(ordered, issued, errors);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        foreach (var svc in ordered)
        {
            if (errors.ContainsKey(svc) || SafeStatus(svc) == ServiceControllerStatus.Stopped) continue;
            var graceful = $"服务 {svc} 停止超时（当前 {SafeStatus(svc)?.ToString() ?? "状态未知"}）";
            if (cancelled)
            {
                errors[svc] = graceful + "；等待已被取消";
                continue;
            }
            errors[svc] = issued.Contains(svc)
                ? await ForceKillAsync(svc, graceful).ConfigureAwait(false) ?? graceful
                : graceful;
        }
        return ordered.Where(errors.ContainsKey).Select(s => (s, errors[s])).ToList();
    }

    /// <summary>对尚未停止、还没成功下发停止指令的服务下发 Stop。已记录错误或不允许停止的不再尝试。</summary>
    private static void IssueStops(List<string> ordered, HashSet<string> issued, Dictionary<string, string> errors)
    {
        foreach (var svc in ordered)
        {
            if (issued.Contains(svc) || errors.ContainsKey(svc)) continue;
            try
            {
                using var sc = new ServiceController(svc);
                var status = sc.Status;
                if (status == ServiceControllerStatus.Stopped) { issued.Add(svc); continue; }
                if (status == ServiceControllerStatus.StopPending) { issued.Add(svc); continue; }
                if (status == ServiceControllerStatus.StartPending || status == ServiceControllerStatus.PausePending)
                    continue; // 状态切换中不接受停止：等它稳定后再发（不强杀一个正在启动的服务）
                if (!sc.CanStop)
                {
                    // 不接受停止的系统服务：强杀可能引发系统级副作用——直接报明确错误，不为它白等一份预算
                    errors[svc] = $"服务 {svc} 不允许停止（CanStop=false），未强杀——请把它从受控服务清单中移除";
                    continue;
                }
                sc.Stop(); // 依赖方仍在运行时被 SCM 拒绝（1051）：不记错误，下一轮重发
                issued.Add(svc);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (IsDependentsStillRunning(ex)) continue;
                errors[svc] = DescribeControlFailure(svc, ex, "停止");
            }
        }
    }

    /// <summary>轮询等待条件成立，直到期限或取消。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, DateTime deadline, CancellationToken ct)
    {
        try
        {
            while (DateTime.UtcNow < deadline && !condition())
                await Task.Delay(500, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 调用方取消：交由调用方按「未在预算内完成」处理
        }
    }

    /// <summary>服务状态；读不到（不存在 / 权限）为 null。</summary>
    private static ServiceControllerStatus? SafeStatus(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status;
        }
        catch { return null; }
    }

    /// <summary>目标服务运行后，拉起其依赖闭包里处于停止态的服务（深层在前即「子先于父」，启动须父先于子 → 逆序遍历）。</summary>
    private static async Task<IReadOnlyList<(string Service, string Error)>> StartStoppedDependentsAsync(
        string serviceName, TimeSpan budget, CancellationToken ct)
    {
        var errors = new List<(string, string)>();
        try
        {
            using var root = new ServiceController(serviceName);
            foreach (var dep in CollectDependentsDeep(root))
            {
                using (dep)
                {
                    if (dep.Status != ServiceControllerStatus.Stopped) continue;
                    // Disabled 的依赖无法启动——Start 抛异常即被下方捕获跳过（net48 无 StartType 属性，统一按「尝试+吞错」处理）
                    try
                    {
                        dep.Start();
                        dep.Refresh();
                        var depDeadline = DateTime.UtcNow + budget;
                        while (DateTime.UtcNow < depDeadline && dep.Status != ServiceControllerStatus.Running)
                        {
                            await Task.Delay(500, ct).ConfigureAwait(false);
                            try { dep.Refresh(); } catch { break; }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* 单个依赖失败不阻断整体 */ }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 依赖枚举失败（权限 / 服务已卸载竞态）不视为主目标失败 */ }
        return errors;
    }

    /// <summary>
    /// SCM 控制失败的人可读原因。InvalidOperationException 也是「有依赖未停 / 此刻不接受控制」的异常类型，
    /// 按内层 Win32 错误码区分，不再一律说成「服务不存在」：
    /// 1060=服务不存在；1051=依赖它的服务仍在运行；1061=此刻不接受该控制请求。
    /// </summary>
    private static string DescribeControlFailure(string serviceName, Exception ex, string action) =>
        ex.InnerException is Win32Exception w32 && w32.NativeErrorCode != 0
            ? w32.NativeErrorCode switch
            {
                1060 => $"服务 {serviceName} 不存在（请检查 GuardedServices 配置）",
                1051 => $"服务 {serviceName} 有依赖它的服务仍在运行，暂时无法停止",
                1061 => $"服务 {serviceName} 此刻不接受控制请求（状态切换中），稍后重试",
                _ => $"{action}服务 {serviceName} 失败: {w32.Message}（Win32 错误 {w32.NativeErrorCode}）",
            }
            : $"{action}服务 {serviceName} 失败: {ex.Message}";

    private static bool IsDependentsStillRunning(Exception ex) =>
        ex.InnerException is Win32Exception w32 && w32.NativeErrorCode == 1051;

    /// <summary>
    /// 强杀段：查服务 PID → KillEntireProcessTree（taskkill /T /F 等价，双轨兼容）→ 等 SCM 标记 Stopped。
    /// 只在优雅停止超时后调用（服务拒绝停 / 挂死时兜底，保证切换动作可继续）。
    /// </summary>
    private static async Task<string?> ForceKillAsync(string serviceName, string gracefulErr)
    {
        try
        {
            var pid = QueryServicePid(serviceName);
            if (pid <= 0)
            {
                // 进程与 SCM 状态不同步：状态尚未刷新不等于没停。等一小会儿再判，仍不是 Stopped 才报「查不到 PID」
                if (await WaitStoppedBrieflyAsync(serviceName).ConfigureAwait(false)) return null;
                return $"{gracefulErr}；强杀查询 PID 失败（服务可能已停止，SCM 状态未刷新）";
            }
            Process proc;
            try { proc = Process.GetProcessById((int)pid); }
            catch (ArgumentException) { return null; } // PID 已消失=进程已退，SCM 即将标记停止
            ProcessCompat.KillEntireProcessTree(proc);
            return await WaitStoppedBrieflyAsync(serviceName).ConfigureAwait(false)
                ? null
                : $"{gracefulErr}；强杀后 15s 仍未停止（PID {pid}），请人工检查";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"{gracefulErr}；强杀失败: {ex.Message}";
        }
    }

    private static async Task<bool> WaitStoppedBrieflyAsync(string serviceName)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (SafeStatus(serviceName) == ServiceControllerStatus.Stopped) return true;
            await Task.Delay(500).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>WMI 查询服务进程 PID；失败 / 未运行返回 0。服务名单引号转义防注入（cluster.json 由管理员配置，防御性处理）。</summary>
    private static uint QueryServicePidViaWmi(string serviceName)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId FROM Win32_Service WHERE Name = '{serviceName.Replace("'", "''")}'");
            foreach (ManagementObject mo in searcher.Get())
            {
                var v = mo["ProcessId"];
                if (v is not null && uint.TryParse(v.ToString(), out var pid)) return pid;
            }
        }
        catch { /* WMI 不可用（服务裁剪 / WMI 仓损坏）→ 0，调用方换后备途径 */ }
        return 0;
    }

    /// <summary>服务进程 PID：先 WMI（Win32_Service），不可用时经 QueryServiceStatusEx 直接问 SCM（Server 2008 起可用的 advapi32 接口）。</summary>
    private static uint QueryServicePid(string serviceName)
    {
        var pid = QueryServicePidViaWmi(serviceName);
        return pid > 0 ? pid : QueryServicePidViaScm(serviceName);
    }

    private static uint QueryServicePidViaScm(string serviceName)
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var service = OpenService(scm, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero) return 0;
            try
            {
                var buffer = new byte[ServiceStatusProcessBytes];
                if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, buffer.Length, out var needed) || needed < ServiceStatusProcessBytes)
                    return 0;
                // SERVICE_STATUS_PROCESS：7 个 DWORD 之后是 dwProcessId
                return BitConverter.ToUInt32(buffer, 28);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>
    /// 依赖闭包收集（EnumDependentServices 递归语义）：返回「直接+间接依赖本服务」的控制器列表，
    /// 顺序=最深层在前（停止顺序）；启动顺序为其逆序。调用方负责 Dispose 返回的控制器。
    /// 环防护：按服务名去重（服务依赖图理论无环，SCM 拒绝环形依赖，防御性处理）。
    /// </summary>
    private static List<ServiceController> CollectDependentsDeep(ServiceController sc, HashSet<string>? seen = null)
    {
        var result = new List<ServiceController>();
        seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (ServiceController dep in sc.DependentServices)
            {
                if (dep.ServiceName.Equals(sc.ServiceName, StringComparison.OrdinalIgnoreCase)
                    || !seen.Add(dep.ServiceName))
                    continue;
                result.AddRange(CollectDependentsDeep(dep, seen));
                result.Add(dep);
            }
        }
        catch
        {
            // 依赖枚举失败（权限 / 已卸载竞态）：空列表=按无依赖处理——目标服务若因依赖方在跑被 SCM 拒绝，
            // 上层按 1051 等待重发，不会误判成「不存在」
        }
        return result;
    }
}
