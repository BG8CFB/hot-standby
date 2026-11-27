using System.Windows;
using System.Windows.Input;
using Ha.Core.Models;

namespace Ha.Gui.Services;

/// <summary>主窗口的四个页面。</summary>
public enum PageKind { Overview, Tasks, Events, Settings }

/// <summary>
/// 主窗口的全部命令。页面、命令栏、右键菜单、告警条、快捷键都绑定这里的同一个对象，
/// 因此走同一段代码、同一套确认；CanExecute 是该操作可用性的唯一判断点。由 MainWindow 填充。
/// </summary>
public sealed class ShellCommands
{
    public ICommand? Refresh { get; set; }
    public ICommand? Switch { get; set; }
    public ICommand? ForceTakeover { get; set; }
    public ICommand? ToggleMaintenance { get; set; }
    public ICommand? PauseAll { get; set; }
    public ICommand? AddJob { get; set; }
    public ICommand? ScanDb { get; set; }
    public ICommand? EditJob { get; set; }
    public ICommand? DeleteJob { get; set; }
    public ICommand? ResyncJob { get; set; }
    public ICommand? VerifyJob { get; set; }
    public ICommand? StopVerify { get; set; }
    public ICommand? PauseJob { get; set; }
    public ICommand? ResumeJob { get; set; }
    public ICommand? ToggleJobEnabled { get; set; }
    public ICommand? ShowPairCode { get; set; }
    public ICommand? StartEngine { get; set; }
    public ICommand? ElectSource { get; set; }
    public ICommand? ClearConfig { get; set; }
    public ICommand? Diagnose { get; set; }
    public ICommand? RetryConnect { get; set; }
    public ICommand? Wizard { get; set; }
    public ICommand? OpenLogs { get; set; }
    public ICommand? OpenResourceMonitor { get; set; }
    public ICommand? Backup { get; set; }
    public ICommand? Restore { get; set; }
    public ICommand? Help { get; set; }
    public ICommand? About { get; set; }
    public ICommand? Exit { get; set; }
    public ICommand? Navigate { get; set; }

    /// <summary>立即重新判断全部命令的可用性。</summary>
    public void RefreshAll() => CommandManager.InvalidateRequerySuggested();
}

/// <summary>
/// 页面与主窗口之间的接口：页面只经由它读状态、调用命令、请求跳转，不直接碰管道与对话框。
/// </summary>
public interface IShell
{
    IControlService Service { get; }
    OperationRunner Operations { get; }
    ClusterViewState? View { get; }
    ClusterConfig? Config { get; }
    ShellCommands Commands { get; }
    Window OwnerWindow { get; }

    /// <summary>当前选中、正在做手动校验的任务 Id（校验是异步的，服务端不回报进度，只能由发起方记着）。</summary>
    bool IsVerifying(string jobId);

    /// <summary>跳到某页；jobId 非空时在同步任务页选中它。</summary>
    void Navigate(PageKind page, string? jobId = null);

    /// <summary>状态栏轻提示（3 秒后消失）。</summary>
    void ShowToast(string text);

    /// <summary>按扫描到的实例新建任务：打开任务编辑器并带出连接参数，保存后写进配置。</summary>
    Task AddJobFromScanAsync(DbInstanceRow instance);

    /// <summary>
    /// 命令当前为什么不可用（与 CanExecute 同一处判断）：页面用它给置灰的按钮 / 菜单项写工具提示。
    /// 可用时返回 null。
    /// </summary>
    string? UnavailableReason(System.Windows.Input.ICommand? command, object? parameter);

    /// <summary>打开设置页各分组的既有对话框：cluster = 集群参数（服务器属性），services = 受控服务页，
    /// peer = 对端节点，console = 控制台设置，configdir = 在资源管理器里打开配置目录。</summary>
    void OpenSetting(string key);
}
