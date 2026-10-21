using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 受控服务守护（System.ServiceProcess.ServiceController——状态枚举不受系统语言影响，替代 sc 文本解析）。
/// BecomePrimary 顺序：VIP → Provider 升主 → 逐个 EnsureRunning（失败告警不回滚，可用性优先）；
/// BecomeStandby 顺序：逆序 EnsureStopped（先停业务防降级中继续写本地库）→ VIP 解绑 → Provider 降级。
/// 三段式停止（优雅 stop → 超时 → 强杀进程树兜底）：
///   ① 递归停止依赖闭包（EnumDependentServices 语义——对「有运行中依赖方」的服务直接 Stop 会被 SCM 拒绝）；
///   ② 优雅 Stop + 轮询等待（超时上限内）；
///   ③ 仍存活则查 PID（WMI Win32_Service）并 KillEntireProcessTree 强杀——仅优雅路径超时后触发。
/// EnsureRunning 对称恢复：目标启动后，拉起处于停止态的依赖方（故障切换停掉的 SQLServerAgent 等）。
/// 失败条件：服务不存在/启动超时（30s）；调用方决定告警还是阻断（本设计只告警）。
/// </summary>
public static class ServiceGuard
{
    /// <summary>确保服务 RUNNING：START + 轮询（500ms×60=30s 上限）；已运行幂等成功。
    /// 运行后拉起处于停止态的依赖闭包（浅层优先——与停止的深层次序互逆）。</summary>
    public static async Task<string?> EnsureRunningAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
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
                    await Task.Delay(500);
                    try { sc.Refresh(); } catch { break; } // 服务被卸载等场景
                }
                if (sc.Status != ServiceControllerStatus.Running)
                    return $"服务 {serviceName} 启动超时（当前 {sc.Status}）";
            }

            // 依赖方恢复（对齐停止路径的依赖闭包）：目标运行后把停止态的依赖服务依次拉起。
            // Disabled 的依赖无法启动（跳过不算失败——它本就不会随系统/本流程运行）
            var deps = CollectDependentsDeep(sc);
            try
            {
                foreach (var dep in deps) // 深度优先收集顺序即「深层在前」，启动需父先于子 → 逆序遍历
                {
                    using (dep)
                    {
                        if (dep.Status != ServiceControllerStatus.Stopped) continue;
                        // Disabled 的依赖无法启动——Start 抛异常即被下方捕获跳过（net48 无 StartType 属性，
                        // 不做前置判定，统一按「尝试+吞错」处理，单个依赖失败不阻断整体）
                        try
                        {
                            dep.Start();
                            dep.Refresh();
                            var depDeadline = DateTime.UtcNow + limit;
                            while (DateTime.UtcNow < depDeadline && dep.Status != ServiceControllerStatus.Running)
                            {
                                await Task.Delay(500);
                                try { dep.Refresh(); } catch { break; }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"依赖服务 {dep.ServiceName} 启动失败: {ex.Message}"); // 单个依赖失败不阻断整体
                        }
                    }
                }
            }
            catch
            {
                // 依赖枚举失败不视为主目标失败（权限/服务卸载竞态）
            }
            return null;
        }
        catch (InvalidOperationException)
        {
            return $"服务 {serviceName} 不存在（请检查 GuardedServices 配置）";
        }
        catch (Exception ex)
        {
            return $"启动服务 {serviceName} 失败: {ex.Message}";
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
    public static async Task<string?> EnsureStoppedAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        try
        {
            // ① 依赖闭包逆序停止（对「有运行中依赖方」的服务直接 Stop 会失败——先停依赖它的一方）
            using (var root = new ServiceController(serviceName))
            {
                var deps = CollectDependentsDeep(root);
                foreach (var dep in deps) // 深层在前：依赖链末端先停
                {
                    using (dep)
                    {
                        var depErr = await StopOneAsync(dep, limit);
                        if (depErr is not null) return depErr;
                    }
                }
            }

            using var sc = new ServiceController(serviceName);
            if (sc.Status == ServiceControllerStatus.Stopped) return null;
            var gracefulErr = await StopOneAsync(sc, limit);
            if (gracefulErr is null) return null;

            // ③ 优雅停止超时 → 强杀进程树（PID 经 WMI 查询；杀完等 SCM 标记 Stopped）
            return await ForceKillAsync(serviceName, gracefulErr);
        }
        catch (InvalidOperationException)
        {
            return $"服务 {serviceName} 不存在（请检查 GuardedServices 配置）";
        }
        catch (Exception ex)
        {
            return $"停止服务 {serviceName} 失败: {ex.Message}";
        }
    }

    /// <summary>单个服务的优雅停止：STOP + 轮询；返回 null=已停，否则超时描述。</summary>
    private static async Task<string?> StopOneAsync(ServiceController sc, TimeSpan limit)
    {
        if (sc.Status == ServiceControllerStatus.Stopped) return null;
        if (sc.CanStop) sc.Stop();
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline && sc.Status != ServiceControllerStatus.Stopped)
        {
            await Task.Delay(500);
            try { sc.Refresh(); } catch { break; }
        }
        return sc.Status == ServiceControllerStatus.Stopped
            ? null
            : $"服务 {sc.ServiceName} 停止超时（当前 {sc.Status}）";
    }

    /// <summary>
    /// 强杀段：WMI 查服务 PID → KillEntireProcessTree（taskkill /T /F 等价，双轨兼容）→ 等 SCM 标记 Stopped。
    /// 只在优雅停止超时后由 EnsureStoppedAsync 调用（服务拒绝停/挂死时兜底，保证切换动作可继续）。
    /// </summary>
    private static async Task<string?> ForceKillAsync(string serviceName, string gracefulErr)
    {
        try
        {
            var pid = QueryServicePid(serviceName);
            if (pid <= 0)
                return $"{gracefulErr}；强杀查询 PID 失败（服务可能已停止，SCM 状态未刷新）";
            Process proc;
            try { proc = Process.GetProcessById((int)pid); }
            catch (ArgumentException) { return null; } // PID 已消失=进程已退，SCM 即将标记停止
            ProcessCompat.KillEntireProcessTree(proc);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (IsServiceStopped(serviceName)) return null;
                await Task.Delay(500);
            }
            return IsServiceStopped(serviceName)
                ? null
                : $"{gracefulErr}；强杀后 15s 仍未停止（PID {pid}），请人工检查";
        }
        catch (Exception ex)
        {
            return $"{gracefulErr}；强杀失败: {ex.Message}";
        }
    }

    /// <summary>WMI 查询服务进程 PID；失败/未运行返回 0（停止路径据此给出可读错误而非崩溃）。
    /// 服务名单引号转义防注入（cluster.json 由管理员配置，防御性处理）。</summary>
    private static uint QueryServicePid(string serviceName)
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
        catch { /* WMI 不可用（服务裁剪/WMI 仓损坏）→ 0，调用方走错误文案 */ }
        return 0;
    }

    private static bool IsServiceStopped(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status == ServiceControllerStatus.Stopped;
        }
        catch { return false; }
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
            // 依赖枚举失败（权限/已卸载竞态）：空列表=按无依赖处理，本体路径不受影响
        }
        return result;
    }
}
