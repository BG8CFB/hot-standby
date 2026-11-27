using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ha.Gui.Tests;

/// <summary>
/// GUI 测试共享的 STA 宿主：一个长驻 STA Dispatcher 线程上创建 Application（含主题资源字典），
/// 所有 WPF 对象的构造与访问统一经它串行执行——规避 xunit 线程池 MTA 与 Application 单例的线程亲和冲突。
/// 资源字典经 Application.LoadComponent 从已编译的程序集资源加载（pack URI）：Themes/Styles.xaml 引用了
/// 本程序集里的类型，按源文件路径加载时解析不到。
/// </summary>
internal static class StaContext
{
    private static readonly Lazy<Dispatcher> _dispatcher = new(StartStaThread);

    private static Dispatcher StartStaThread()
    {
        Dispatcher? d = null;
        var thread = new Thread(() =>
        {
            d = Dispatcher.CurrentDispatcher;
            // 异步测试的延续要回到本线程：await 之后的代码仍在这条 STA 线程上跑
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(d));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var name in new[] { "Styles.xaml", "Icons.xaml" })
                app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                    new Uri($"/HotHA.Gui;component/Themes/{name}", UriKind.Relative)));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        while (d is null) Thread.Sleep(10);
        return d;
    }

    /// <summary>向上逐级找仓库根（以 Directory.Build.props 为标志）。</summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent!;
        return dir?.FullName ?? throw new InvalidOperationException("未找到仓库根（Directory.Build.props）");
    }

    public static T Invoke<T>(Func<T> func)
    {
        T result = default!;
        _dispatcher.Value.Invoke(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(_dispatcher.Value));
            result = func();
        });
        return result;
    }

    public static void Invoke(Action action) => Invoke<object?>(() => { action(); return null; });

    /// <summary>在 STA 线程上启动一段异步流程并泵消息直到它结束（界面上的 async 命令路径靠它跑完）；异常原样抛给测试。</summary>
    public static T InvokeAsync<T>(Func<Task<T>> func) => Invoke(() =>
    {
        var frame = new DispatcherFrame();
        T result = default!;
        Exception? error = null;
        var task = func();
        // 同步跑完就出错的流程：任务已完成时延续还没来得及跑，直接按任务自身的状态处理
        if (task.IsCompleted)
        {
            if (task.IsFaulted) throw task.Exception!.GetBaseException();
            return task.Result;
        }
        task.ContinueWith(t =>
        {
            if (t.IsFaulted) error = t.Exception!.GetBaseException();
            else result = t.Result;
            frame.Continue = false;
        }, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        if (error is not null) throw error;
        return result;
    });

    public static void InvokeAsync(Func<Task> func) => InvokeAsync<object?>(async () => { await func(); return null; });

    /// <summary>排空 Dispatcher 队列（让 background 优先级的绑定/回调跑完）。</summary>
    public static void Pump() => _dispatcher.Value.Invoke(() => { }, DispatcherPriority.Background);
}
