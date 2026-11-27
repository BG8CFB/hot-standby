using System.Windows;
using System.Windows.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 控制中心属性（系统▸选项）：轮询间隔 + 在线消息保留条数。
/// 确定后写 GuiSettings 持久化并回传当前值（调用方即时应用到定时器/消息区）。
/// </summary>
public partial class OptionsDialog : Window
{
    /// <summary>确定后的轮询间隔（秒）；取消时无意义。</summary>
    public int PollSeconds { get; private set; }

    /// <summary>确定后的消息保留条数（0=不限制）；取消时无意义。</summary>
    public int MessageLimit { get; private set; }

    /// <summary>currentSeconds=当前生效值（回显），messageLimit=当前生效保留条数。</summary>
    public OptionsDialog(int currentSeconds, int messageLimit = 200)
    {
        InitializeComponent();
        TbSeconds.Text = Math.Max(1, Math.Min(10, currentSeconds)).ToString();
        CbMessageLimit.SelectedIndex = messageLimit switch
        {
            <= 0 => 4,       // 不限制
            <= 50 => 0,
            <= 200 => 1,
            <= 500 => 2,
            _ => 3,
        };
        ChkAutoStart.IsChecked = AutostartTask.Exists();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbSeconds.Text.Trim(), out var sec) || sec is < 1 or > 10)
        {
            TbError.Text = "刷新间隔需为 1~10 的整数秒";
            return;
        }
        var limit = ((CbMessageLimit.SelectedItem as ComboBoxItem)?.Content as string) switch
        {
            "50" => 50,
            "200" => 200,
            "500" => 500,
            "1000" => 1000,
            _ => 0, // 不限制
        };

        // 开机自启：计划任务本体为事实源，勾选态差异才动 schtasks（GUI 是提权进程，可直接建 HIGHEST 任务）
        var wantAuto = ChkAutoStart.IsChecked == true;
        if (wantAuto != AutostartTask.Exists())
        {
            var err = wantAuto ? AutostartTask.Create() : AutostartTask.Delete();
            if (err is not null)
            {
                TbError.Text = "开机自启设置失败：" + err;
                return;
            }
        }

        PollSeconds = sec;
        MessageLimit = limit;
        var s = GuiSettings.Load();
        s.PollSeconds = sec;
        s.MessageLimit = limit == 0 ? 10000 : limit; // 「不限制」落盘为大上限（环形队列防内存失控）
        s.Save();
        DialogResult = true;
        Close();
    }
}
