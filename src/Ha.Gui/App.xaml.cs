using System.IO;
using System.Windows;
using System.Windows.Threading;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui;

/// <summary>
/// 应用入口：全局异常处理（三段式提示 + 落盘，不让控制台闪退）、单实例互斥与二次启动唤起、--tray 隐藏启动。
/// 单实例按登录会话（Local\）：托盘图标与桌面会话都是按会话隔离的，全机器范围（Global\）会让另一个会话
/// 的控制台打不开（GUI-25）。
/// </summary>
public partial class App : Application
{
    private const string InstanceMutexName = @"Local\HotHA.Gui.SingleInstance";
    private const string ShowSignalName = @"Local\HotHA.Gui.ShowSignal";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private Thread? _showWatcher;

    // ShutdownMode=OnExplicitShutdown（托盘常驻：主窗口隐藏/关闭都不结束进程），真退出走 MainWindow.ExitForReal
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandled;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
        // 注销/关机时显式退出（OnExplicitShutdown 不会自行结束）：先让主窗口按「真退出」收尾，
        // 否则 OnClosing 会把它当成关闭按钮——收起到通知区域并弹一次气泡。
        SessionEnding += (_, _) =>
        {
            if (MainWindow is MainWindow main) main.ExitForReal();
            else Shutdown();
        };
    }

    /// <summary>--tray 启动（开机自启任务用）：主窗口创建即隐藏，仅驻留托盘。</summary>
    internal static bool TrayStart { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var first = TryAcquireSingleInstance();
        if (!first)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        TrayStart = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);
        var win = new MainWindow { ShowActivated = !TrayStart };
        MainWindow = win;
        if (TrayStart)
        {
            // Show 再立即 Hide：Loaded（托盘创建所在）只在显示后触发，直接不 Show 会造成
            // 无窗口无托盘的僵尸进程；ShowActivated=false 已避免抢焦点
            win.Show();
            win.Hide();
        }
        else
        {
            win.Show();
        }
    }

    /// <summary>取得本会话的单实例互斥；返回 false = 本会话已有一个控制台在运行。</summary>
    private bool TryAcquireSingleInstance()
    {
        try
        {
            _instanceMutex = new Mutex(true, InstanceMutexName, out var first);
            if (!first) return false;
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
            _showWatcher = new Thread(WatchShowSignal) { IsBackground = true };
            _showWatcher.Start();
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 互斥量建不出来（极少见）：不因为单实例保护失败就不让控制台启动，只记一笔
            GuiLocalLog.Warn("单实例互斥不可用，控制台按非单实例启动：" + ex.Message);
            return true;
        }
    }

    /// <summary>二次启动：通知已在运行的那个实例把主窗口恢复到前台，本进程随即退出。</summary>
    private void SignalExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowSignalName, out var existing))
            {
                using (existing) existing.Set();
                return;
            }
            MessageBox.Show("HotHA 管理控制台已经在本会话运行。请在任务栏右下角的通知区域找到 HotHA 图标，双击打开主界面。",
                "HotHA 管理控制台");
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            MessageBox.Show("HotHA 管理控制台已经运行，但无法通知它显示窗口。请在任务栏右下角的通知区域找到 HotHA 图标，双击打开主界面。",
                "HotHA 管理控制台");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 操作记录的文件追加在后台排队：退出前给它们最多 1 秒写完，免得最后几条丢掉
        try { OperationLog.FlushAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); } catch { /* 写不完也不挡退出 */ }
        _showSignal?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>后台监听二次启动的唤起信号（AutoReset），把主窗口从托盘/最小化恢复到前台。</summary>
    private void WatchShowSignal()
    {
        while (_showSignal is { } sig)
        {
            try
            {
                if (!sig.WaitOne()) continue;
            }
            catch (ObjectDisposedException) { break; }   // 退出路径 Dispose 竞态，直接收尾
            catch (AbandonedMutexException) { continue; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainWindow is not { } w) return;
                w.Show();
                if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                w.Activate();
            }));
        }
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

    /// <summary>未处理异常的三段式提示：发生了什么 / 怎么办，异常原文与落盘位置进「详细信息」。</summary>
    private static void ShowError(Exception? ex)
    {
        string logPath;
        try { logPath = ex is null ? "（没有可记录的异常）" : WriteErrorLog(ex); }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { logPath = "（日志写入失败）"; }

        var reason = ex is null ? "发生了未知错误" : ClusterStatusMapper.FirstSentence(ex.Message, 120);
        var detail = ex?.ToString();
        try
        {
            MessageBoxEx.Show(null, MsgBoxOptions.Failure("HotHA 管理控制台",
                $"控制台遇到内部错误：{reason}。",
                "界面可以继续使用。如果反复出现，请重启控制台，并把详细信息发给技术支持。\n详细信息已保存到：" + logPath,
                detail));
            return;
        }
        catch (Exception) { /* 消息框自身出错时退回系统消息框 */ }

        try
        {
            MessageBox.Show($"控制台遇到内部错误：{reason}\n\n界面可以继续使用。如果反复出现，请重启控制台。\n详细信息：" + logPath,
                "HotHA 管理控制台", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { /* 关闭流程中不再抛 */ }
    }

    /// <summary>把完整异常链（含 InnerException 与堆栈）追加到 logs\gui-errors.log；
    /// ProgramData 不可写时退回 %TEMP%。返回实际写入路径。</summary>
    private static string WriteErrorLog(Exception ex)
    {
        var detail = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
        foreach (var dir in new[] { Path.Combine(AppPaths.ConfigDir, "logs"), Path.Combine(Path.GetTempPath(), "HotHA-logs") })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "gui-errors.log");
                File.AppendAllText(path, detail);
                return path;
            }
            catch (IOException) { /* 换下一个目录 */ }
            catch (UnauthorizedAccessException) { /* 换下一个目录 */ }
        }
        return "（日志写入失败）";
    }
}
