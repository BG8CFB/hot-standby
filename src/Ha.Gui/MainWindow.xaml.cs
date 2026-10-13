using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Gui.Pages;
using Ha.Gui.Services;

namespace Ha.Gui;

/// <summary>主窗口：壳 + 侧边导航 + 2s 轮询调度。页面内容在三个 Page 控件间切换。</summary>
public partial class MainWindow : Window
{
    private readonly DashboardPage _dashboard = new();
    private readonly WizardPage _wizard = new();
    private readonly LogsPage _logs = new();
    private readonly System.Windows.Threading.DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromSeconds(2)
    };

    private Button? _activeNav;
    private bool _serviceDown;
    private bool _polling;   // 管道轮询在飞标记：超时/卡顿时跳过下一轮，避免 Task 堆积

    public MainWindow()
    {
        InitializeComponent();
        Title = $"HotHA 双机热备管理平台 - {Environment.MachineName}";
        // 侧栏版本随程序集元数据走（Directory.Build.props 统一 1.2.1），不再硬编码
        SidebarVersion.Text = $"HotHA v{AppInfo.DisplayVersion} · 免费开源";

        _dashboard.StatusRefreshed += OnStatusRefreshed;
        _timer.Tick += (_, _) => PollOnce();

        SelectNav(NavDashboard);
        Loaded += (_, _) =>
        {
            // 首次运行（无配置文件）自动进入向导；服务未运行时向导仍可用（本地读写 ConfigStore）
            if (ConfigStore.TryLoad() is null)
            {
                GuiLocalLog.Info("未检测到集群配置，自动进入配置向导");
                SelectNav(NavWizard);
            }
            _timer.Start();
            PollOnce();
        };
    }

    /// <summary>
    /// 统一状态轮询入口：驱动首页 + 顶栏灯 + 服务横幅 + 日志页。
    /// 管道调用放 Task.Run（命名管道握手 + JSON 解析最长可达 2s 超时，同步调会冻结 UI 线程造成整窗卡顿）；
    /// await 回到 UI 线程后再更新控件。上一轮未返回时跳过本轮，防止慢管道下任务堆积。
    /// </summary>
    private async void PollOnce()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var (ok, snap, err) = await Task.Run(GuiPipe.GetStatus);

            if (ok && snap is not null)
            {
                _serviceDown = false;
                UpdateEngineTop(snap.EngineRunning, snap.EngineState, ok: true);
                _dashboard.ApplyStatus(snap);
                _logs.OnPoll(ok: true, err);
            }
            else
            {
                _serviceDown = true;
                UpdateEngineTop(false, "Stopped", ok: false);
                _dashboard.ApplyOffline(err);
                _logs.OnPoll(ok: false, err);
            }

            var cfg = ConfigStore.TryLoad();
            TopClusterName.Text = cfg is null ? "未配置集群" : cfg.Name;
            ServiceBanner.Visibility = _serviceDown ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _polling = false;
        }
    }

    private void OnStatusRefreshed(ClusterStatusSnapshot snap) =>
        UpdateEngineTop(snap.EngineRunning, snap.EngineState, ok: true);

    private void UpdateEngineTop(bool running, string state, bool ok)
    {
        if (!ok)
        {
            EngineDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            EngineStateText.Text = "服务未运行";
            return;
        }
        if (!running)
        {
            EngineDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            EngineStateText.Text = $"引擎{Zh.EngineState(state)}";
        }
        else
        {
            EngineDot.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
            EngineStateText.Text = $"引擎{Zh.EngineState(state)}";
        }
    }

    // ============ 导航 ============

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        SelectNav(btn);
    }

    private void SelectNav(Button target)
    {
        const string activeBg = "#1D355E";
        foreach (var b in new[] { NavDashboard, NavWizard, NavLogs })
        {
            bool sel = ReferenceEquals(b, target);
            b.Background = sel
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(activeBg))
                : Brushes.Transparent;
            b.Foreground = sel ? Brushes.White : (Brush)FindResource("BrushSidebarText");
            b.FontWeight = sel ? FontWeights.Bold : FontWeights.Normal;
        }
        _activeNav = target;

        PageHost.Child = ReferenceEquals(target, NavDashboard) ? _dashboard
            : ReferenceEquals(target, NavWizard) ? _wizard
            : _logs;
        _logs.OnShown(!ReferenceEquals(target, NavLogs));
    }

    // ============ 顶栏 ============

    private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppPaths.ConfigDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开目录：{ex.Message}", "HotHA", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnAbout_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        $"HotHA 双机热备管理平台 v{AppInfo.DisplayVersion}\n免费开源的 Windows 双机热备方案\n\n" +
        "· 虚拟 IP 漂移 + 免费 ARP 秒级切换\n· 心跳 + 网关见证防脑裂\n· MySQL / SQL Server / 文件目录同步\n\n" +
        $"配置目录：{AppPaths.ConfigDir}",
        "关于 HotHA", MessageBoxButton.OK, MessageBoxImage.Information);

    private void BtnExit_Click(object sender, RoutedEventArgs e) => Close();

    // ============ 服务横幅 ============

    private void BtnBannerWizard_Click(object sender, RoutedEventArgs e) => SelectNav(NavWizard);

    private void BtnBannerRetry_Click(object sender, RoutedEventArgs e) => PollOnce();
}
