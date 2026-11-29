using System.Windows;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>
/// 设置 ▸ 控制台。控制台自己的偏好不走集群配置：应用时直接写偏好文件并立即生效。
/// 开机自动启动的事实源是计划任务本身，勾选态与它不同才去改；失败原因（计划任务工具的原话）显示在字段下面。
/// </summary>
public partial class ConsoleSettings : SettingsForm
{
    /// <summary>事件页保留条数的选项；0 = 不限制。</summary>
    private static readonly (int Value, string Text)[] Limits =
    {
        (50, "50 条"), (200, "200 条"), (500, "500 条"), (1000, "1000 条"), (0, "不限制"),
    };

    public ConsoleSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map("Console.PollSeconds", NumPoll, PollHint);
        Fields.Map("Console.Autostart", ChkAutoStart, AutoStartHint);
        foreach (var (value, text) in Limits) CbLimit.Items.Add(new ComboBoxItem { Content = text, Tag = value.ToString() });
        CbLimit.SelectedIndex = 1;
        TrackChanges();
        _ = LoadAutostartStateAsync();
    }

    /// <summary>应用成功：新的刷新间隔（秒）与事件保留条数（0 = 不限制）。页面转给主窗口立即生效。</summary>
    public event Action<int, int>? PrefsApplied;

    public override void LoadFrom(ClusterConfig cfg)
    {
        // 控制台偏好不随集群配置变；这里只把状态复位（别处更新了集群配置时页面会调它）
        BeginLoad();
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg)
    {
    }

    public override bool SameAs(ClusterConfig cfg) => true;

    public override List<FieldError> Validate() =>
        NumberField.Int(NumPoll.Text, 1, 10) is null
            ? new List<FieldError> { new("Console.PollSeconds", "请输入 1 到 10 之间的秒数") }
            : new List<FieldError>();

    /// <summary>主窗口把当前生效的偏好交给表单显示（构造后与每次应用后各调一次）。</summary>
    public void LoadPrefs(int pollSeconds, int eventLimit)
    {
        var index = Array.FindIndex(Limits, l => l.Value == eventLimit);
        SuppressTracking(() =>
        {
            NumPoll.Text = Math.Max(1, Math.Min(10, pollSeconds)).ToString();
            CbLimit.SelectedIndex = index >= 0 ? index : 1;
        });
        MarkApplied(null);
        AutoStartHint.Error = "";
    }

    private async Task LoadAutostartStateAsync()
    {
        var exists = await ConsoleAutostart.ExistsAsync();
        SuppressTracking(() => ChkAutoStart.IsChecked = exists);
        MarkApplied(null);
    }

    public override async Task<bool> ApplyAsync(ClusterConfig latest, Func<ClusterConfig, long?, Task<FormSaveResult>> save)
    {
        if (Busy) return false;
        var errors = Validate();
        Fields.ShowErrors(errors);
        if (errors.Count > 0)
        {
            Fields.FocusFirst(errors);
            return false;
        }
        var seconds = NumberField.Int(NumPoll.Text, 1, 10)!.Value;
        var limit = int.Parse(((CbLimit.SelectedItem as ComboBoxItem)?.Tag as string) ?? "200");

        SetBusy(true);
        try
        {
            // 先改开机自启：它可能失败（权限、路径），失败就停在原地，刷新间隔也不写——两样要么都生效要么都不动
            var wantAutoStart = ChkAutoStart.IsChecked == true;
            if (wantAutoStart != await ConsoleAutostart.ExistsAsync())
            {
                var error = await ConsoleAutostart.SetAsync(wantAutoStart);
                if (error is not null)
                {
                    AutoStartHint.Error = error;
                    Fields.Focus("Console.Autostart");
                    return false;
                }
            }
            AutoStartHint.Error = "";

            var prefs = GuiSettings.Load();
            prefs.PollSeconds = seconds;
            // 「不限制」落盘成一个大上限：环形队列不能真的没有上限
            prefs.MessageLimit = limit == 0 ? 10000 : limit;
            prefs.Save();

            OperationLog.Record("修改控制台设置", true, $"刷新间隔 {seconds} 秒，事件保留 {(limit == 0 ? "不限制" : limit + " 条")}");
            PrefsApplied?.Invoke(seconds, limit);
            MarkApplied("已保存并生效");
            return true;
        }
        finally
        {
            SetBusy(false);
        }
    }
}
