using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 恢复配置（规格 2/2 §5.3）。写入走服务端的保存通道：修订号由服务推进并同步到另一台服务器（GUI-08），服务端的校验照样生效。
/// 备份里是另一台服务器视角的配置时先换到本机视角；本机的节点名、心跳地址、网卡这类节点本地字段保留当前值。
/// 是否要重启服务由保存的应答决定：只有改了端口这类服务级设置才重启，没改就如实标「已跳过」。
/// 读文件放在后台、输入停顿后再读（GUI-35）；执行进行中不能关窗。
/// </summary>
public partial class RestoreConfigDialog : Window
{
    private static readonly TimeSpan ReadDebounce = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);

    private readonly IShell _shell;
    private readonly CancellationToken _token;
    private readonly DispatcherTimer _readTimer;
    private readonly string[] _stepTexts = new string[3];
    private ClusterConfig? _backup;
    private int _readVersion;
    private bool _busy;
    private bool _closed;
    private bool _done;

    public RestoreConfigDialog(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        _token = shell.OwnerWindow is ILifetimeSource source ? source.Lifetime : CancellationToken.None;
        DialogSizing.FitToWorkArea(this);
        _readTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = ReadDebounce };
        _readTimer.Tick += async (_, _) =>
        {
            _readTimer.Stop();
            await ReadBackupAsync();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Closed += (_, _) => _closed = true;
    }

    /// <summary>恢复已完成（配置已写入；服务是否已就绪见步骤列表）。</summary>
    public bool Restored => _done;

    internal bool Busy => _busy;

    /// <summary>当前识别出的备份摘要；文件无效或还没读出来为 null。</summary>
    internal BackupSummary? Summary { get; private set; }

    internal string PathError => PathHint.Error;

    /// <summary>读备份时出的错原文（只进「详细信息」）。</summary>
    internal string? PathErrorDetail { get; private set; }

    /// <summary>摘要卡下面的一句说明（如「这份备份是在另一台服务器上做的…」）。</summary>
    internal string SummaryNoteText => SummaryNote.Visibility == Visibility.Visible ? SummaryNote.Text : "";

    /// <summary>三个步骤当前的状态文字（测试与截图用）。</summary>
    internal IReadOnlyList<string> StepTexts => Array.AsReadOnly(_stepTexts);

    internal string FailureText => FailBar.Visibility == Visibility.Visible ? FailText.Text : "";

    private void TbPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        // 不在每次按键时读文件：停顿 400 毫秒后在后台读
        _backup = null;
        Summary = null;
        PathHint.Error = "";
        PathErrorDetail = null;
        SummaryRows.Children.Clear();
        SummaryNote.Visibility = Visibility.Collapsed;
        WarnBar.Visibility = Visibility.Collapsed;
        _readTimer.Stop();
        _readTimer.Start();
    }

    /// <summary>读备份文件并显示摘要；返回是否读到了有效的配置。</summary>
    private async Task<bool> ReadBackupAsync()
    {
        var path = TbPath.Text.Trim();
        var version = ++_readVersion;
        if (path.Length == 0) return false;
        var result = await Task.Run(() => BackupFiles.Read(path));
        // 等待期间用户又改了路径：这一回的结果作废
        if (_closed || version != _readVersion) return false;
        if (result.Config is not { } config)
        {
            PathHint.Error = result.Error ?? "无法读取这个文件";
            PathErrorDetail = result.Detail;
            SummaryRows.Children.Clear();
            SummaryNote.Visibility = Visibility.Collapsed;
            WarnBar.Visibility = Visibility.Collapsed;
            return false;
        }
        _backup = config;
        ShowSummary(BackupFiles.Describe(config));
        WarnBar.Visibility = Visibility.Visible;
        return true;
    }

    private void ShowSummary(BackupSummary summary)
    {
        Summary = summary;
        SummaryRows.Children.Clear();
        foreach (var row in summary.Rows)
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock { Text = row.Name, FontSize = Tokens.FontBody, Foreground = StaticBrushes.TextSecondary, TextWrapping = TextWrapping.Wrap });
            var value = new TextBlock { Text = row.Value, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            SummaryRows.Children.Add(grid);
        }
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择备份文件",
            Filter = "HotHA 配置备份 (*.json)|*.json|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true) TbPath.Text = dialog.FileName;
    }

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RestoreAsync();
        }
        catch (Exception ex)
        {
            // 处理器自身出到的异常不能让窗口挂着不动：按失败收尾并留痕
            GuiLocalLog.Error("恢复配置时出现内部错误：" + ex);
            if (!_closed && _busy)
            {
                _busy = false;
                SetControls();
            }
        }
    }

    /// <summary>
    /// 「恢复…」的完整流程：读文件 → 危险确认 → 经保存通道写入 → 重启服务（按应答）→ 等服务就绪。
    /// 返回是否恢复完成；用户取消或写入没有完成时为 false。
    /// </summary>
    internal async Task<bool> RestoreAsync()
    {
        if (_busy) return _done;
        if (_done)
        {
            Close();
            return true;
        }
        // 还没有有效的备份就先把文件读一遍，原因显示在文件框下面（不靠置灰按钮拦）
        if (_backup is null && !await ReadBackupAsync())
        {
            if (PathHint.Error.Length == 0) PathHint.Error = "请选择一个 HotHA 的配置备份文件";
            TbPath.Focus();
            return false;
        }

        var danger = new DangerConfirm("恢复配置", "确定要用这份备份替换当前配置吗？", "恢复", "仍要恢复")
        {
            Consequences = new[]
            {
                "当前配置被整份替换：备份之后新建或修改的同步任务和设置都会回到备份时的样子",
                "HotHA 服务可能重启，期间约 1 分钟没有保护",
                "另一台服务器在线时，可能因此触发一次切换",
            },
            Irreversible = "被替换掉的当前配置无法找回；需要的话先去「备份配置」存一份。",
        };
        if (!MessageBoxEx.ConfirmDanger(this, danger)) return false;

        var local = ConfigStore.TryLoad();
        var plan = BackupFiles.RestorePlan(local, _backup!);
        ShowSummary(plan.Summary);
        SummaryNote.Text = plan.Note ?? "";
        SummaryNote.Visibility = plan.Note is null ? Visibility.Collapsed : Visibility.Visible;

        // 执行期间：步骤列表替换警告条，窗口不能关
        _busy = true;
        SetControls();
        Steps.Visibility = Visibility.Visible;
        WarnBar.Visibility = Visibility.Collapsed;
        FailBar.Visibility = Visibility.Collapsed;
        Steps.SetSteps("写入配置", "重启服务", "等待服务就绪");
        Steps.Reset();
        SetStep(0, StepState.Running, "正在经后台服务写入…");

        FormSaveResult result;
        try
        {
            // 重启服务的许可已在危险确认里给过：保存流程问「立即重启」时不再问第二遍
            result = await FormSaveFlow.SaveAsync(_shell.Service, _shell.Operations, plan.Config, local?.ConfigRevision,
                "恢复配置", this, _token, _shell.ShowToast, askBeforeRestart: false);
        }
        catch (Exception ex)
        {
            GuiLocalLog.Error("恢复配置时出现内部错误：" + ex);
            result = new FormSaveResult(ConfigSaveOutcome.Failed, "恢复没有完成", new List<FieldErrorDto>(), ex.Message);
        }
        if (_closed) return false;

        if (!result.Saved)
        {
            SetStep(0, StepState.Failed, result.Rejected ? "没有写入：后台服务没有接受这份配置" : "没有写入");
            SetStep(1, StepState.Skipped, "前一步没有完成");
            SetStep(2, StepState.Skipped, "前一步没有完成");
            ShowFailure(result);
            _busy = false;
            SetControls();
            return false;
        }

        SetStep(0, StepState.Done, "已写入");
        switch (result.Outcome)
        {
            case ConfigSaveOutcome.Restarted:
                SetStep(1, StepState.Done, "HotHA 服务已重新启动");
                await WaitReadyAsync();
                break;
            case ConfigSaveOutcome.SavedLocally:
                // 服务没有运行：配置只写进了本机文件
                SetStep(1, StepState.Skipped, "HotHA 服务没有运行，启动服务后生效");
                SetStep(2, StepState.Skipped, "服务启动后自动就绪");
                break;
            case ConfigSaveOutcome.NeedsRestart:
                // 保存流程试过重启服务但没有成功（它已经弹过说明）
                SetStep(1, StepState.Failed, "HotHA 服务没有重新启动，请稍后手动重启");
                SetStep(2, StepState.Skipped, "服务重启后新配置才完全生效");
                break;
            default:
                // 走到这里说明这次恢复没有改动端口这类需要重启的设置
                SetStep(1, StepState.Skipped, "没有改动需要重启服务的设置");
                SetStep(2, StepState.Done, "新配置已生效");
                break;
        }
        if (_closed) return false;
        _done = true;
        _busy = false;
        SetControls();
        return true;
    }

    private void SetStep(int index, StepState state, string text)
    {
        _stepTexts[index] = text;
        Steps.SetState(index, state, text);
    }

    /// <summary>等服务重新回应状态（服务刚重启，监听器要几秒才回来）；超时不算失败，如实写明。</summary>
    private async Task WaitReadyAsync()
    {
        SetStep(2, StepState.Running, "等待服务重新回应…");
        var deadline = DateTime.UtcNow + ReadyTimeout;
        while (DateTime.UtcNow < deadline && !_closed)
        {
            var status = await _shell.Service.GetStatusAsync(_token);
            if (status.Ok && status.Value is not null)
            {
                SetStep(2, StepState.Done, "服务已就绪");
                return;
            }
            try
            {
                await Task.Delay(1000, _token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        if (_closed) return;
        SetStep(2, StepState.Failed, $"{(int)ReadyTimeout.TotalSeconds} 秒内服务没有回应：请稍后打开「服务」确认 HotHA 正在运行");
    }

    private void ShowFailure(FormSaveResult result)
    {
        FailText.Text = result.Outcome switch
        {
            ConfigSaveOutcome.Rejected => "配置没有写入：后台服务没有接受这份备份，当前配置没有被改动。",
            ConfigSaveOutcome.TimeoutConfirmed => "等待服务回应超时，但读到的配置已经是备份的内容。",
            ConfigSaveOutcome.TimeoutUnconfirmed => "等待服务回应超时，配置可能仍在写入：请稍后查看状态，不要重复操作。",
            ConfigSaveOutcome.Canceled => "已停止等待保存结果。",
            _ => "配置没有写入：无法写进配置文件。",
        };
        var errors = string.Join("\n", result.Errors.Select(e => $"{e.Field}：{e.Message}"));
        FailDetail.Text = errors.Length > 0 ? errors : result.Error;
        FailBar.Visibility = Visibility.Visible;
    }

    private void SetControls()
    {
        var locked = _busy;
        TbPath.IsEnabled = !locked && !_done;
        BtnBrowse.IsEnabled = !locked && !_done;
        BtnOk.IsEnabled = !locked;
        BtnCancel.IsEnabled = !locked;
        BtnCancel.Visibility = _done ? Visibility.Collapsed : Visibility.Visible;
        BtnOk.Content = _done ? "完成" : "恢复…";
        BusyText.Text = "正在恢复配置，大约需要 1 到 2 分钟。请勿重复操作。";
        BusyText.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 写入、重启进行中关窗：既看不到结果，也可能重复恢复
        if (_busy) e.Cancel = true;
        base.OnClosing(e);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
