using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 备份配置（规格 2/2 §5.3）。写文件在线程池上做；进行中不能关窗。
/// 成功后不弹提示框：窗口关闭、事件页记一条「配置已备份」，主窗口给一句轻提示（Succeeded 为 true 时由调用方提示）。
/// 没有集群配置时如实说明并把「备份」置灰（原因在工具提示里），不弹错误框。
/// </summary>
public partial class BackupConfigDialog : Window
{
    private bool _busy;
    private bool _closed;

    public BackupConfigDialog()
    {
        InitializeComponent();
        DialogSizing.FitToWorkArea(this);
        TbPath.Text = BackupFiles.DefaultPath();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Closed += (_, _) => _closed = true;
        Loaded += (_, _) => CheckConfig();
    }

    /// <summary>备份成功（文件已写出）。</summary>
    public bool Succeeded { get; private set; }

    /// <summary>写出的备份文件路径；Succeeded 为 true 时有意义。</summary>
    public string? BackupPath { get; private set; }

    /// <summary>进行中：保存 / 关窗都被拦住。</summary>
    internal bool Busy => _busy;

    internal bool BackupEnabled => BtnOk.IsEnabled;

    internal string BackupDisabledReason => BtnOk.ToolTip as string ?? "";

    internal string NoConfigNoticeText => NoConfigNotice.Visibility == Visibility.Visible ? NoConfigText.Text : "";

    private void CheckConfig()
    {
        var loaded = ConfigStore.Load();
        if (loaded.Config is not null) return;
        NoConfigNotice.Visibility = Visibility.Visible;
        NoConfigText.Text = loaded.Error is { } error
            ? "集群配置文件无法读取，没有可以备份的内容：" + ClusterStatusMapper.FirstSentence(error, 120)
            : "本机还没有集群配置，没有可以备份的内容。请先运行「配置集群」。";
        BtnOk.IsEnabled = false;
        ToolTipService.SetShowOnDisabled(BtnOk, true);
        BtnOk.ToolTip = "本机还没有集群配置";
    }

    private void TbPath_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        PathHint.Error = "";
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "备份集群配置",
            Filter = "HotHA 配置 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = string.IsNullOrEmpty(TbPath.Text.Trim()) ? BackupFiles.FileName(DateTime.Now) : System.IO.Path.GetFileName(TbPath.Text.Trim()),
        };
        if (dialog.ShowDialog(this) == true) TbPath.Text = dialog.FileName;
    }

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await BackupAsync();
        }
        catch (Exception ex)
        {
            // 写文件之外出的异常：窗口留着并留痕
            GuiLocalLog.Error("备份配置时出现内部错误：" + ex);
            if (!_closed && _busy) SetBusy(false, null);
        }
    }

    /// <summary>「备份」：检查路径 → 覆盖确认 → 在后台写文件。返回是否已写出（用户取消或失败为 false）。</summary>
    internal async Task<bool> BackupAsync()
    {
        if (_busy) return false;
        var path = TbPath.Text.Trim();
        var error = BackupFiles.TargetError(path);
        PathHint.Error = error ?? "";
        if (error is not null)
        {
            TbPath.Focus();
            return false;
        }
        var cfg = ConfigStore.TryLoad();
        if (cfg is null)
        {
            CheckConfig();
            return false;
        }
        if (System.IO.File.Exists(path))
        {
            var replace = MessageBoxEx.ConfirmWarning(this, "备份配置", $"「{System.IO.Path.GetFileName(path)}」已经存在，要覆盖它吗？",
                "原来的那个文件会被这次的备份替换。", "覆盖");
            if (!replace) return false;
        }

        SetBusy(true, "正在写备份文件…");
        string? failure;
        try
        {
            failure = await BackupFiles.WriteAsync(cfg, path);
        }
        finally
        {
            if (!_closed) SetBusy(false, null);
        }
        if (_closed) return false;
        if (failure is not null)
        {
            PathHint.Error = failure;
            return false;
        }
        Succeeded = true;
        BackupPath = path;
        DialogCloser.CloseDialog(this, true);
        return true;
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        TbPath.IsEnabled = !busy;
        BtnBrowse.IsEnabled = !busy;
        BtnOk.IsEnabled = !busy && ConfigStore.TryLoad() is not null;
        BtnCancel.IsEnabled = !busy;
        BusyText.Text = text ?? "";
        BusyText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 写文件进行中关窗会留下半个文件，也看不到结果
        if (_busy) e.Cancel = true;
        base.OnClosing(e);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
