using System.IO;
using System.Windows;
using System.Windows.Threading;
using Ha.Gui.Services;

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
        if (ex is null)
        {
            MessageBox.Show("发生未知错误。", "HotHA 管理平台 - 错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        // 完整异常链落盘：XamlParseException 的 Message 不含根因，根因在 InnerException 与行号里
        var logPath = WriteErrorLog(ex);
        var inner = ex.InnerException;
        var msg = $"{ex.Message}\r\n\r\n{ex.GetType().Name}\r\n{ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}";
        if (inner is not null)
        {
            msg += $"\r\n\r\n内部异常：{inner.Message}\r\n（完整详情已写入 {logPath}）";
        }
        MessageBox.Show(msg, "HotHA 管理平台 - 错误", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>把完整异常链（含 InnerException 与堆栈）追加到 logs\gui-errors.log；
    /// ProgramData 不可写时退回 %TEMP%。返回实际写入路径。</summary>
    private static string WriteErrorLog(Exception ex)
    {
        var detail = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
        foreach (var dir in new[] { System.IO.Path.Combine(AppPaths.ConfigDir, "logs"), System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HotHA-logs") })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, "gui-errors.log");
                File.AppendAllText(path, detail);
                return path;
            }
            catch (IOException) { /* 换下一个目录 */ }
            catch (UnauthorizedAccessException) { /* 换下一个目录 */ }
        }
        return "（日志写入失败）";
    }
}
