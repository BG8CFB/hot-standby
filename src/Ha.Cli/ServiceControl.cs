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

    /// <summary>等待进入指定状态；超时返回 false，不抛。等待期间服务被删除（或本就不存在）同样返回 false。</summary>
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
    private readonly Func<string, (int ExitCode, string Output)> _runSc;
    private readonly string _name;
    private bool _notInstalled;

    public WindowsServiceController(string serviceName, Func<string, (int ExitCode, string Output)> runSc)
    {
        _sc = new ServiceController(serviceName);
        _runSc = runSc;
        // 服务名构造时缓存：ServiceName getter 对不存在的服务会重开句柄并抛 InvalidOperationException，
        // 失败路径上不能碰它
        _name = serviceName;
    }

    public string ServiceName => _name;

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
            // 以 SCM 里是否确有该服务来区分，不能把「查不了」当成「未安装」
            if (_notInstalled || !IsRegistered())
            {
                _notInstalled = true;
                return SvcState.NotInstalled;
            }
            throw new InvalidOperationException($"读取服务 {ServiceName} 状态失败", ex);
        }
    }

    /// <summary>服务是否注册在 SCM。用 sc.exe query 判定：0=存在、1060=不存在，其余退出码是「查不了」
    /// （权限不足、SCM 忙等），如实抛出而不是当成未安装——把查不了当未安装会越过「服务须停止」的闸门。</summary>
    private bool IsRegistered()
    {
        var (code, output) = _runSc("query " + ServiceName);
        if (code == 0) return true;
        if (code == 1060) return false;
        throw new InvalidOperationException($"sc.exe query {ServiceName} 返回 {code}，无法判定服务是否安装：{output}");
    }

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
        catch (InvalidOperationException)
        {
            // 等待期间服务被删除（含标记延迟删除）时 WaitForStatus 抛同族异常；按「未到达」处理，
            // 由调用方输出「未进入目标状态」的现场，不在这里冒泡成未预期异常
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
    public IServiceController Open(string serviceName) => new WindowsServiceController(serviceName, RunSc);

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
