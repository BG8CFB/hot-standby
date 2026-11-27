using System.Windows.Input;

namespace Ha.Gui;

/// <summary>
/// 命令：主窗口的每个操作一个实例，命令栏按钮、右键菜单项、快捷键、告警条按钮全部绑定同一个对象，
/// 所以走同一段代码、同一套确认；可用性只在 CanExecute 一处判断（界面入口随之置灰）。
/// CanExecuteChanged 挂在 CommandManager 的重查询上：用户输入后自动刷新；状态轮询后再调 Refresh() 立即刷新。
/// 异步操作的写法：Execute 里调用会自己捕获异常的 async Task 方法（见 MainWindow.RunSafely）。
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    /// <summary>状态变化后立即让所有绑定处重新判断可用性（不必等下一次用户输入）。</summary>
    public void Refresh() => CommandManager.InvalidateRequerySuggested();
}
