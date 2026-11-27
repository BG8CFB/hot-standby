using System.Diagnostics;
using System.ServiceProcess;

namespace Ha.Cli;

/// <summary>服务状态。取值与名字和 ServiceControllerStatus 一一对应；多出 NotInstalled 表示 SCM 里没有该服务。</summary>
internal enum SvcState
{
    NotInstalled = 0,
    Stopped = 1,
    StartPending = 2,
    StopPending = 3,
    Running = 4,
    ContinuePending = 5,
    PausePending = 6,
    Paused = 7,
}

internal static class SvcStateExtensions
{
    /// <summary>过渡态： SCM 正在切换，此刻下发启停控制会落空或被拒。</summary>
    public static bool IsPending(this SvcState state) =>
        state is SvcState.StartPending or SvcState.StopPending or SvcState.ContinuePending or SvcState.PausePending;
}

/// <summary>一个 Windows 服务的控制面。每次 GetState 都向 SCM 重新查询，不缓存。</summary>
internal interface IServiceController : IDisposable
{
    string ServiceName { get; }

    /// <summary>当前状态；服务未注册返回 NotInstalled；无权查询抛 InvalidOperationException。</summary>
    SvcState GetState();

    void Start();

    void Stop();

    void Continue();

    /// <summary>等待进入指定状态；超时返回 false，不抛。</summary>
    bool WaitFor(SvcState state, TimeSpan timeout);
}

internal interface IServiceControllerFactory
{
    IServiceController Open(string serviceName);

    /// <summary>运行 sc.exe 并等待结束，返回退出码与合并输出。不抛异常；调用方据退出码判定（1060=服务不存在，1072=已标记删除）。</summary>
    (int ExitCode, string Output) RunSc(string arguments);
}

internal sealed class WindowsServiceController : IServiceController
{
    private readonly ServiceController _sc;
    private bool _notInstalled;

    public WindowsServiceController(string serviceName) => _sc = new ServiceController(serviceName);

    public string ServiceName => _sc.ServiceName;

    public SvcState GetState()
    {
        try
        {
            _sc.Refresh();
            return Map(_sc.Status);
        }
        catch (InvalidOperationException ex)
        {
            // 服务未注册时读 Status 抛 InvalidOperationException，但权限不足等失败也是同一异常类型——
            // 以服务列表里是否确有该服务来区分，不能把「查不了」当成「未安装」
            if (_notInstalled || !IsRegistered())
            {
                _notInstalled = true;
                return SvcState.NotInstalled;
            }
            throw new InvalidOperationException($"读取服务 {ServiceName} 状态失败", ex);
        }
    }

    private bool IsRegistered() => ServiceController.GetServices()
        .Any(s => string.Equals(s.ServiceName, ServiceName, StringComparison.OrdinalIgnoreCase));

    public void Start() => _sc.Start();

    public void Stop() => _sc.Stop();

    public void Continue() => _sc.Continue();

    public bool WaitFor(SvcState state, TimeSpan timeout)
    {
        try
        {
            _sc.WaitForStatus(Map(state), timeout);
            return true;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return false;
        }
    }

    public void Dispose() => _sc.Dispose();

    private static ServiceControllerStatus Map(SvcState state) => state switch
    {
        SvcState.Stopped => ServiceControllerStatus.Stopped,
        SvcState.StartPending => ServiceControllerStatus.StartPending,
        SvcState.StopPending => ServiceControllerStatus.StopPending,
        SvcState.Running => ServiceControllerStatus.Running,
        SvcState.ContinuePending => ServiceControllerStatus.ContinuePending,
        SvcState.PausePending => ServiceControllerStatus.PausePending,
        SvcState.Paused => ServiceControllerStatus.Paused,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static SvcState Map(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Stopped => SvcState.Stopped,
        ServiceControllerStatus.StartPending => SvcState.StartPending,
        ServiceControllerStatus.StopPending => SvcState.StopPending,
        ServiceControllerStatus.Running => SvcState.Running,
        ServiceControllerStatus.ContinuePending => SvcState.ContinuePending,
        ServiceControllerStatus.PausePending => SvcState.PausePending,
        ServiceControllerStatus.Paused => SvcState.Paused,
        _ => SvcState.NotInstalled,
    };
}

internal sealed class WindowsServiceFactory : IServiceControllerFactory
{
    public IServiceController Open(string serviceName) => new WindowsServiceController(serviceName);

    public (int ExitCode, string Output) RunSc(string arguments)
    {
        // sc 用 SystemDirectory 下的全路径：以管理员身份运行时裸名可能被当前目录 / PATH 里的同名程序顶替
        var psi = new ProcessStartInfo(Ha.Core.Support.ProcessCompat.SystemToolPath("sc.exe"), arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("sc 启动失败");
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }
}
