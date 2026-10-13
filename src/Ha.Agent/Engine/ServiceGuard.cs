using System.ServiceProcess;

namespace Ha.Agent.Engine;

/// <summary>
/// 受控服务守护（System.ServiceProcess.ServiceController——状态枚举不受系统语言影响，替代 sc 文本解析）。
/// BecomePrimary 顺序：VIP → Provider 升主 → 逐个 EnsureRunning（失败告警不回滚，可用性优先）；
/// BecomeStandby 顺序：逆序 EnsureStopped（先停业务防降级中继续写本地库）→ VIP 解绑 → Provider 降级。
/// 失败条件：服务不存在/启动超时（30s）；调用方决定告警还是阻断（本设计只告警）。
/// </summary>
public static class ServiceGuard
{
    /// <summary>确保服务 RUNNING：START + 轮询（500ms×60=30s 上限）；已运行幂等成功。</summary>
    public static async Task<string?> EnsureRunningAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status == ServiceControllerStatus.Running) return null;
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
            return sc.Status == ServiceControllerStatus.Running
                ? null
                : $"服务 {serviceName} 启动超时（当前 {sc.Status}）";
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

    /// <summary>确保服务 STOPPED：STOP + 轮询（500ms×60=30s 上限）；已停止幂等成功。</summary>
    public static async Task<string?> EnsureStoppedAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        try
        {
            using var sc = new ServiceController(serviceName);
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
                : $"服务 {serviceName} 停止超时（当前 {sc.Status}）";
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
}
