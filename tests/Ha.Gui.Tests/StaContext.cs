using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Ha.Gui.Tests;

/// <summary>
/// GUI 冒烟测试共享的 STA 宿主：一个长驻 STA Dispatcher 线程上创建 Application（含 Themes/Styles.xaml 资源），
/// 所有 WPF 对象的构造与访问统一经它串行执行——规避 xunit 线程池 MTA 与 Application 单例的线程亲和冲突。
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
            var app = new Application();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                // 控制台/测试宿主下 pack URI 会走 WebRequest 失败（publish 后无源 XAML 也如此），用源文件路径加载
                Source = new Uri(Path.Combine(FindRepoRoot(), "src", "Ha.Gui", "Themes", "Styles.xaml"), UriKind.Absolute)
            });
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

    public static T Invoke<T>(Func<T> func) => _dispatcher.Value.Invoke(func);

    public static void Invoke(Action action) => _dispatcher.Value.Invoke(action);

    /// <summary>排空 Dispatcher 队列（让 background 优先级的绑定/回调跑完）。</summary>
    public static void Pump() => _dispatcher.Value.Invoke(() => { }, DispatcherPriority.Background);
}
