using System.Windows;
using System.Windows.Threading;

namespace Ha.Gui;

/// <summary>应用入口：注册全局异常处理，任何未捕获异常弹中文错误框而不是闪退。</summary>
public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandled;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
    }

    private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ShowError(e.Exception);
    }

    private void OnDomainUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        try { ShowError(e.ExceptionObject as Exception); } catch { /* 关闭流程中不再抛 */ }
    }

    private void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // 后台任务吞掉的异常只标记已观察，不打断 UI
        e.SetObserved();
    }

    private static void ShowError(Exception? ex)
    {
        var msg = ex is null
            ? "发生未知错误。"
            : $"{ex.Message}\r\n\r\n{ex.GetType().Name}\r\n{ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}";
        MessageBox.Show(msg, "HotHA 管理平台 - 错误", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
