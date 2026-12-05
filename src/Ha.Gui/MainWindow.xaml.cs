using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;

namespace Ha.Gui;

/// <summary>
/// 主窗口（重设计规格 1/2 §2、§3）：命令栏 + 告警条 + 左侧导航 + 四个页面 + 状态栏。
/// 轮询驱动一切：每轮拉一次状态快照，经 ClusterStatusMapper 映射后分发给各页；事件流另拉一次日志尾段增量合并。
/// 全部管道调用经 IControlService（异步、带超时、失败分类）；写操作走 OperationRunner 单飞并在事件页留操作记录；
/// 窗口关闭即取消在途调用。隐藏到通知区域后只拉状态更新托盘提示，不重绘页面（GUI-37）。
/// </summary>
public partial class MainWindow : Window, IShell, ILifetimeSource
{
    /// <summary>切换 / 接管 / 强制接管 / 以本机数据为准共用的单飞键：同一时刻只能有一个角色类操作在进行。</summary>
    private const string RoleKey = "role";
    private const int EventTail = 300;
    private const int ConfigMissLimit = 3;
    private static readonly TimeSpan VerifyMemory = TimeSpan.FromMinutes(10);

    private readonly IControlService _service;
    private readonly OperationRunner _ops = new();
    private readonly NicCache _nics = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _toastTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ShellCommands _commands = new();
    private readonly Dictionary<ICommand, (Predicate<object?> Can, Func<object?, string> Reason)> _rules = new();
    private readonly HashSet<string> _verifying = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _verifyStartedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PageKind, RadioButton> _navButtons = new();
    private readonly ContextMenu _moreMenu = new();
    private readonly ContextMenu _switchMenu = new();

    private readonly OverviewPage _overview;
    private readonly TasksPage _tasks;
    private readonly EventsPage _events;
    private readonly SettingsPage _settings;

    private ClusterStatusSnapshot? _snap;
    private ClusterConfig? _cfg;
    private ClusterViewState? _view;
    private ServiceFailure? _failure;
    private int _cfgMisses;
    private bool _configReadFailed;
    /// <summary>配置文件在位却读不出来（损坏、访问被拒绝）时的原因；非空时界面不进入「未配置」态、不引导重跑配置向导。</summary>
    private string? _configError;
    private bool _hidden;
    private bool _polling;
    private int _statsTick;
    private long? _agentUptimeSec;

    private PageKind _page = PageKind.Overview;
    private bool _navReady;
    private int _eventLimit = EventFeed.DefaultLimit;
    private bool _compactCommands;

    private TrayIconService? _tray;   // null = 环境不支持，关闭按钮退回真退出
    private bool _reallyClose;        // 真退出标志：OnClosing 只放行 ExitForReal 触发的关闭
    private bool _hiddenHintShown;    // 首次隐藏到通知区域的一次性气泡提示
    private WizardWindow? _wizardWin;
    private HelpWindow? _helpWin;
    private LogViewerWindow? _logWin;
    private ResourceMonitorWindow? _resMonWin;

    // 命令栏控件
    private CommandButton _btnSwitch = null!, _btnMaint = null!, _btnPause = null!, _btnRefresh = null!;
    private CommandButton _btnDiag = null!, _btnRetry = null!;
    private DropDownButton _btnSwitchArrow = null!;
    private StackPanel _normalCommands = null!, _offlineCommands = null!;

    public MainWindow() : this(new ControlService())
    {
    }

    /// <summary>service 可注入：测试与截图工具用假的管道通道，不碰本机真实管道。</summary>
    public MainWindow(IControlService service)
    {
        _service = service;
        InitializeComponent();
        Title = $"HotHA 控制中心 - {Environment.MachineName}";

        var prefs = GuiSettings.Load();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(prefs.PollSeconds) };
        _timer.Tick += async (_, _) => await PollAsync();
        _toastTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastText.Visibility = Visibility.Collapsed; };
        _eventLimit = LimitOf(prefs.MessageLimit);

        // 命令必须先于各页面构造：页面构造期会把 Commands.X 的引用赋给控件（如「添加任务」菜单项的
        // Command），属性赋值是当时的值拷贝——晚于页面构造再建命令，那些控件会定格为 null Command，
        // 点击时 WPF 对 null command 静默不执行（菜单照关、无任何反应，2026-11-29 VM 实测踩坑）。
        BuildCommands();

        _overview = new OverviewPage(this);
        _tasks = new TasksPage(this);
        _events = new EventsPage(this);
        _settings = new SettingsPage(this);
        foreach (var page in new Control[] { _overview, _tasks, _events, _settings }) ContentHost.Children.Add(page);
        _events.SetLimit(_eventLimit);
        _settings.SetConsolePrefs(prefs.PollSeconds, _eventLimit);
        _settings.ConsolePrefsChanged += ApplyConsolePrefs;

        BuildCommandBar();
        BuildNav();
        BuildMoreMenu();

        _ops.BusyChanged += text =>
        {
            if (text is null) BusyBar.Hide();
            else BusyBar.Show(text);
            UpdateCompactMetrics();
        };
        _ops.Changed += () => _commands.RefreshAll();

        SbVersion.Text = $"HotHA {AppInfo.DisplayVersion}";
        ShowPage(PageKind.Overview);
        ApplyPlacement(prefs);

        Loaded += OnLoaded;
        SizeChanged += (_, _) => ApplyBreakpoints();
        IsVisibleChanged += (_, _) => { if (IsVisible && _hidden) { _hidden = false; _ = PollAsync(); } };
    }

    private static int LimitOf(int saved) => saved >= 10000 ? 0 : saved;

    // ============ IShell ============

    public IControlService Service => _service;
    public OperationRunner Operations => _ops;
    /// <summary>页面与对话框的在途操作随主窗口关闭而取消。</summary>
    public CancellationToken Lifetime => _lifetime.Token;
    public ClusterViewState? View => _view;
    public ClusterConfig? Config => _cfg;
    public ShellCommands Commands => _commands;
    public Window OwnerWindow => this;

    public bool IsVerifying(string jobId)
    {
        if (!_verifying.Contains(jobId)) return false;
        // 校验是服务端异步执行的，结果只进事件日志；发起方记 10 分钟后不再当作「进行中」
        if (_verifyStartedAt.TryGetValue(jobId, out var at) && DateTime.Now - at > VerifyMemory)
        {
            _verifying.Remove(jobId);
            _verifyStartedAt.Remove(jobId);
            return false;
        }
        return true;
    }

    public string? UnavailableReason(ICommand? command, object? parameter)
    {
        if (command is null || !_rules.TryGetValue(command, out var rule)) return null;
        return rule.Can(parameter) ? null : rule.Reason(parameter);
    }

    public void Navigate(PageKind page, string? jobId = null)
    {
        if (_navButtons.TryGetValue(page, out var button)) button.IsChecked = true;
        ShowPage(page);
        if (page == PageKind.Tasks && jobId is not null) _tasks.SelectJob(jobId);
    }

    public void ShowToast(string text)
    {
        ToastText.Text = text;
        ToastText.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public async Task AddJobFromScanAsync(DbInstanceRow instance)
    {
        var cfg = _cfg ?? ConfigStore.TryLoad();
        if (cfg is null) return;
        var prefill = instance.Kind.ToLowerInvariant() switch
        {
            "mysql" => new SyncJobPrefill(SyncKind.MySql, Host: "127.0.0.1", Port: instance.Port?.ToString() ?? ""),
            "sqlserver" => new SyncJobPrefill(SyncKind.SqlServer,
                InstanceName: instance.Name is "默认实例" or "MSSQLSERVER" ? "127.0.0.1" : $@"127.0.0.1\{instance.Name}"),
            "postgresql" or "postgres" => new SyncJobPrefill(SyncKind.PostgreSql, Host: "127.0.0.1", Port: instance.Port?.ToString() ?? ""),
            _ => null,
        };
        if (prefill is null) return;
        await AddJobAsync(prefill);
    }

    /// <summary>
    /// 设置页各分组的去处：心跳与网络 / 仲裁见证 / 虚拟 IP / 回切策略 / 受控服务 / 控制台现在都是设置页上的表单，
    /// 「对端节点」在心跳与网络分组里；配置目录在资源管理器里打开。服务离线时同样可以进设置页（GUI-31）。
    /// </summary>
    public void OpenSetting(string key)
    {
        switch (key)
        {
            case "configdir":
                OpenConfigDirectory();
                break;
            case "services":
                Navigate(PageKind.Settings);
                _settings.SelectGroup("services");
                break;
            case "console":
                Navigate(PageKind.Settings);
                _settings.SelectGroup("console");
                break;
            case "cluster":
            case "peer":
                Navigate(PageKind.Settings);
                _settings.SelectGroup("network");
                break;
        }
    }

    /// <summary>设置页「控制台」分组应用之后立即生效。</summary>
    private void ApplyConsolePrefs(int pollSeconds, int eventLimit)
    {
        _timer.Interval = TimeSpan.FromSeconds(pollSeconds);
        _eventLimit = eventLimit;
        _events.SetLimit(eventLimit);
        ShowToast("控制台设置已保存");
    }

    private void OpenConfigDirectory()
    {
        try
        {
            var dir = AppPaths.ConfigDir;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            MessageBoxEx.Error(this, "打开配置目录", "无法打开配置目录。", "请确认目录存在，或手动打开：" + AppPaths.ConfigDir, ex.Message);
        }
    }

    // ============ 生命周期 ============

    private void ApplyPlacement(GuiSettings prefs)
    {
        var wa = SystemParameters.WorkArea;
        var work = new WindowPlacement.WindowRect(wa.Left, wa.Top, wa.Width, wa.Height);
        var virt = new WindowPlacement.WindowRect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var rect = WindowPlacement.Restore(prefs.SavedWindow(), work, virt);
        (MinWidth, MinHeight) = WindowPlacement.EffectiveMinimum(work);
        Width = rect.Width;
        Height = rect.Height;
        Left = rect.Left;
        Top = rect.Top;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        // 仅真实应用进程建托盘（测试宿主的 Application 不是 Ha.Gui.App：NotifyIcon 会往真实任务栏塞幽灵图标）。
        // 创建失败（IsAlive=false）→ 退回「关闭即退出」。
        if (Application.Current is App)
        {
            _tray = new TrayIconService();
            if (!_tray.IsAlive)
            {
                _tray.Dispose();
                _tray = null;
            }
            else
            {
                _tray.ShowRequested += ShowFromTray;
                _tray.ExitRequested += () => RunSafely("退出", ExitAsync);
            }
        }
        if (!SuppressAutoStart)
        {
            // 只有确实没有配置文件才自动打开配置向导；配置文件损坏时由告警条说明，不自动打开（重跑会在保存时覆盖它）
            var loaded = ConfigStore.Load();
            if (!loaded.FileExists && loaded.Config is null && loaded.Error is null)
            {
                GuiLocalLog.Info("未检测到集群配置：请运行「配置集群」");
                OpenWizard();
            }
            _timer.Start();
        }
        _nics.RefreshIfNeeded();
        await PollAsync();
    }

    /// <summary>从通知区域恢复主窗口并立即刷新（隐藏期间不重绘）。</summary>
    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>真退出：OnClosing 放行 + 显式 Shutdown（ShutdownMode=OnExplicitShutdown）。「更多 ▸ 退出」、托盘菜单、会话结束共用。</summary>
    internal void ExitForReal()
    {
        _reallyClose = true;
        Close();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 关闭按钮 / Alt+F4 = 收起到通知区域继续后台运行；真退出走「更多 ▸ 退出」或托盘菜单，两处同一个确认框。
        // 托盘不可用（_tray=null）时退回「关闭即退出」，避免窗口隐藏后无处唤起。
        if (!_reallyClose && _tray is { IsAlive: true })
        {
            e.Cancel = true;
            _hidden = true;
            Hide();
            if (!_hiddenHintShown)
            {
                _hiddenHintShown = true;
                _tray.ShowHiddenHint(_view?.State == ClusterState.Protecting);
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        // 关窗即取消：在途的管道调用不再等应答，轮询停表，窗口位置与尺寸记下来
        _lifetime.Cancel();
        _timer.Stop();
        SavePlacement();
        _tray?.Dispose();
        _tray = null;
        base.OnClosed(e);
    }

    private void SavePlacement()
    {
        if (!PersistPlacement) return;
        if (WindowState != WindowState.Normal || double.IsNaN(Left) || double.IsNaN(Top) || ActualWidth <= 0) return;
        var prefs = GuiSettings.Load();
        prefs.WindowLeft = Left;
        prefs.WindowTop = Top;
        prefs.WindowWidth = ActualWidth;
        prefs.WindowHeight = ActualHeight;
        prefs.Save();
    }

    /// <summary>命令的统一入口：执行体自己捕获异常，不让任何异常冒到全局错误框。</summary>
    private async void RunSafely(string what, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            GuiLocalLog.Error($"{what}时控制台出现内部错误：{ex.Message}");
            MessageBoxEx.Error(this, what, $"{what}时控制台出现内部错误。", "可以稍后重试；如果反复出现，请重启控制台。", ex.ToString());
        }
    }

    // ============ 轮询 ============

    /// <summary>测试与截图工具用：立即按当前服务层的状态刷新一轮（与定时轮询走同一条路径）。</summary>
    internal Task RefreshNowAsync() => PollAsync();

    /// <summary>测试与截图工具用：false = 关窗时不把窗口位置写进使用者的偏好文件。</summary>
    internal bool PersistPlacement { get; set; } = true;

    /// <summary>测试与截图工具用：true = 首次显示时不自动打开配置向导、不启动定时轮询（由调用方逐轮刷新）。</summary>
    internal bool SuppressAutoStart { get; set; }

    /// <summary>测试用：true = 刷新过程中的异常直接抛出而不是记日志吞掉。</summary>
    internal bool RethrowRefreshErrors { get; set; }

    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var ct = _lifetime.Token;
            var statusTask = _service.GetStatusAsync(ct);
            var eventsTask = _hidden ? null : _service.GetEventsAsync(EventTail, ct);

            var status = await statusTask;
            if (ct.IsCancellationRequested) return;

            ServiceFailure? failure = null;
            if (!status.Ok)
            {
                if (status.Failure!.Kind == PipeFailureKind.Canceled) return;
                failure = status.Failure.Service ?? ServiceFailure.Unknown(status.Failure.Error);
            }
            var snap = status.Ok ? status.Value : null;
            var cfg = await ReadConfigAsync();
            _snap = snap;
            _cfg = cfg;
            _failure = failure;
            _nics.RefreshIfNeeded();
            if (snap is null) _verifying.Clear();   // 服务离线后校验早已不在进行

            var view = ClusterStatusMapper.Map(snap, cfg, failure, _nics.Current, DateTime.Now, Environment.MachineName);
            _view = view;

            if (_hidden)
            {
                // 窗口不可见：只更新托盘提示，不重绘页面
                _tray?.Update(view, failure);
                return;
            }

            ApplyView(view);

            if (eventsTask is not null)
            {
                var events = await eventsTask;
                if (ct.IsCancellationRequested) return;
                if (events.Ok) _events.Update(events.Value, true, null);
                else _events.Update(null, false, events.Failure?.Service?.Explain() ?? failure?.Explain() ?? "HotHA 服务没有运行");
            }
            _overview.SetRecent(_events.Recent(5), _events.Count);

            // 资源采样的运行时长低频刷新（约每 10 秒一次）
            if (snap is not null && ++_statsTick % 5 == 0) await RefreshUptimeAsync(ct);

            _tray?.Update(view, failure);
            if (snap?.LastFailoverInfo is { Length: > 0 } info)
                _tray?.NotifyFailover(info, ClusterStatusMapper.FailoverReasonText(snap.LastFailoverReason));
        }
        catch (Exception ex)
        {
            // 轮询绝不让异常冒到全局错误框；测试里改为抛出，定位起来更直接
            GuiLocalLog.Error("刷新状态时出现内部错误：" + ex);   // 带堆栈：这类错误被吞掉后只能从这里定位
            if (RethrowRefreshErrors) throw;
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task RefreshUptimeAsync(CancellationToken ct)
    {
        var stats = await _service.GetStatsAsync(ct);
        if (stats.Ok && stats.Value is not null) _agentUptimeSec = stats.Value.UptimeSec;
        if (_view is { ServiceUp: true } && _agentUptimeSec is { } up && _view is not null)
            SbUptime.Text = $"服务已运行 {ClusterStatusMapper.DurationText(up)}";
    }

    /// <summary>
    /// 刷新循环用的配置读取：ConfigStore.Load 要拿跨进程写锁（等待上限 30 秒），放到线程池上读，
    /// 持锁进程卡住时 UI 线程不跟着冻结（R3G-10）。防抖字段只在刷新串行路径里读写，无并发。
    /// </summary>
    private Task<ClusterConfig?> ReadConfigAsync() => Task.Run((Func<ClusterConfig?>)ReadConfig);

    /// <summary>
    /// 读集群配置并做防抖（GUI-42）：服务端原子替换配置文件时文件可能瞬时缺失或读不出，这一轮保留上一轮的配置；
    /// 连续几轮都读不到才按「未配置」处理。配置文件在位却读不出来（损坏、访问被拒绝）时走另一条路：
    /// 短暂失败沿用上一轮读到的配置，持续失败就记下原因、由告警条说明——不能当成「未配置」（GUIS-01）。
    /// </summary>
    private ClusterConfig? ReadConfig()
    {
        ConfigLoadResult loaded;
        try { loaded = ConfigStore.Load(); }
        catch (Exception) { return _cfg; }

        if (loaded.Config is { } config)
        {
            _cfgMisses = 0;
            _configReadFailed = false;
            _configError = null;
            return config;
        }

        if (loaded.Error is { } error)
        {
            // 有配置文件但读不出来：不是「没有配置」
            if (_cfg is not null)
            {
                _configReadFailed = true;
                return _cfg;
            }
            if (++_cfgMisses < ConfigMissLimit) return null;
            _cfgMisses = 0;
            _configError = error;
            return null;
        }

        // 没有配置文件
        if (_cfg is null) return null;
        if (++_cfgMisses < ConfigMissLimit) return _cfg;
        _cfgMisses = 0;
        _configReadFailed = false;
        return null;
    }

    // ============ 状态落地 ============

    private void ApplyView(ClusterViewState view)
    {
        UpdateCommandBar(view);
        UpdateAlertBar(view);
        UpdateStatusBar(view);

        _overview.Apply(view);
        _tasks.Apply(view, _cfg);
        _settings.Apply(view, _cfg);
        UpdateCompactMetrics();

        // 切换 / 接管进行中：提示条跟着后台服务报告的当前步骤走（新版服务才给这个字段）
        if (view.TransitionInProgress && _ops.IsBusy(RoleKey) && !string.IsNullOrEmpty(_snap?.Transition))
            BusyBar.Show("正在切换：" + _snap!.Transition + "。请勿重复操作。");

        foreach (var button in new[] { _btnSwitch, _btnMaint, _btnPause, _btnDiag, _btnRetry })
            button.DisabledReason = UnavailableReason(button.Command, button.CommandParameter) ?? "";
        _btnSwitchArrow.IsEnabled = _commands.Switch!.CanExecute(null) || _commands.ForceTakeover!.CanExecute(null);
        _btnSwitchArrow.ToolTip = _btnSwitchArrow.IsEnabled ? "更多切换方式" : UnavailableReason(_commands.Switch, null) ?? "";
        foreach (var item in _moreMenu.Items.OfType<MenuItem>())
            item.ToolTip = UnavailableReason(item.Command, item.CommandParameter);
        foreach (var item in _switchMenu.Items.OfType<MenuItem>())
            item.ToolTip = UnavailableReason(item.Command, item.CommandParameter) ?? item.Header?.ToString();

        _commands.RefreshAll();
    }

    private void UpdateCommandBar(ClusterViewState view)
    {
        CmdBadge.Text = view.BadgeText;
        CmdBadge.Tone = view.Tone;
        CmdBadge.Glyph = view.Glyph;
        CmdBadge.ToolTip = $"{view.BadgeText}：{view.Summary}";
        CmdSummary.Text = view.Summary;
        CmdSummary.ToolTip = view.Summary;
        if (_configError is not null)
        {
            // 配置文件读不出来：状态映射器只认得「没有配置」，这里如实改成「无法读取」
            CmdBadge.Text = "配置无法读取";
            CmdBadge.Tone = StatusTone.Danger;
            CmdBadge.Glyph = StatusGlyph.Close;
            CmdBadge.ToolTip = "配置无法读取：集群配置文件无法读取，没有加载任何配置";
            CmdSummary.Text = "集群配置文件无法读取，没有加载任何配置";
            CmdSummary.ToolTip = CmdSummary.Text;
        }

        var offline = !view.ServiceUp;
        _normalCommands.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        _offlineCommands.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        if (offline) return;

        // 备节点视角的切换按钮文字是「接管」；以最新的角色为准
        var standby = _snap?.MyRole == NodeRole.Standby;
        SetCommandContent(_btnSwitch, "GeoSwitch", standby ? "接管" : "切换", iconOnly: false);
        SetCommandContent(_btnMaint, "GeoWrench", view.InMaintenance ? "退出维护模式" : "进入维护模式", iconOnly: _compactCommands);
        SetCommandContent(_btnPause, view.Paused ? "GeoPlay" : "GeoPause", view.Paused ? "恢复同步" : "暂停同步", iconOnly: _compactCommands);
        SetCommandContent(_btnRefresh, "GeoRefresh", "刷新", iconOnly: true);

        _btnSwitch.Hint = standby ? "让本机接管，另一台服务器转为备节点（Ctrl+S）" : "把主节点切换到另一台服务器（Ctrl+S）";
        _btnMaint.Hint = view.InMaintenance ? "恢复自动接管与自动回切（Ctrl+I）" : "暂停自动接管与自动回切（Ctrl+O）";
        _btnPause.Hint = view.Paused ? "恢复全部同步任务" : "暂停全部同步任务";
        _btnRefresh.Hint = "刷新状态（F5）";
    }

    private static void SetCommandContent(CommandButton button, string iconKey, string text, bool iconOnly)
    {
        var icon = new Icon { Data = (Geometry?)button.TryFindResource(iconKey), Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        if (iconOnly)
        {
            button.Content = icon;
            return;
        }
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { icon, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) } },
        };
    }

    private void UpdateStatusBar(ClusterViewState view)
    {
        SbConnDot.Tone = view.ServiceUp ? StatusTone.Success : StatusTone.Danger;
        SbConnText.Text = view.ServiceUp ? "已连接本机服务" : "未连接本机 HotHA 服务";
        SbConnText.ToolTip = view.ServiceUp ? null : view.Failure?.Explain();
        var role = view.ServiceUp && _snap is { MyRole: NodeRole.Primary or NodeRole.Standby } ? $" · 本机{view.RoleText}" : "";
        SbEngine.Text = $"引擎 {view.EngineText}{role}";
        if (!view.ServiceUp) SbUptime.Text = "";
    }

    private void UpdateAlertBar(ClusterViewState view)
    {
        var items = new List<AlertItem>(view.Alerts);
        if (_configReadFailed)
            items.Add(new AlertItem(AlertLevel.Warning, "读取集群配置失败",
                "界面暂时沿用上一次读到的配置",
                "稍后会自动重试；持续出现请检查配置文件，或用「更多 ▸ 恢复配置」从备份恢复"));

        // 配置文件在位却读不出来：说清原因与出路，不引导重跑配置向导（重跑会在保存时覆盖它）
        if (_configError is { } configError)
        {
            AlertBar.Show(new AlertBarModel("集群配置文件无法读取", StatusTone.Danger, StatusGlyph.Close,
                new[] { new AlertItem(AlertLevel.Error, ClusterStatusMapper.FirstSentence(configError, 100), "集群配置没有加载，虚拟 IP 和数据同步都没有在运行",
                    "用「更多 ▸ 恢复配置」从备份恢复，或手工修复配置文件；不要直接重跑配置向导") }, 1),
                new[] { new AlertActionSpec("从备份恢复", _commands.Restore!, null, false) });
            return;
        }

        // 服务连不上：告警条换成错误色，写原因与办法；「诊断 / 重试」在命令栏里（规格 1/2 §3.1），这里不重复放
        if (!view.ServiceUp)
        {
            var f = view.Failure ?? ServiceFailure.Unknown();
            AlertBar.Show(new AlertBarModel("连不上 HotHA 服务", StatusTone.Danger, StatusGlyph.Close,
                new[] { new AlertItem(AlertLevel.Error, f.ReasonText, "", f.HowTo) }, 1));
            return;
        }

        var problems = items.Where(a => a.Level >= AlertLevel.Warning).ToList();
        var notices = items.Where(a => a.Level < AlertLevel.Warning).ToList();
        if (items.Count == 0)
        {
            AlertBar.Show(null);
            return;
        }

        string title;
        StatusTone tone;
        StatusGlyph glyph;
        List<AlertItem> ordered;
        if (view.State == ClusterState.Unconfigured)
        {
            title = view.BadgeText;
            tone = StatusTone.Unconfigured;
            glyph = StatusGlyph.Circle;
            ordered = items;
        }
        else if (view.State == ClusterState.Maintenance)
        {
            title = "维护模式";
            tone = StatusTone.Maintenance;
            glyph = StatusGlyph.Wrench;
            ordered = notices.Concat(problems).ToList();
        }
        else if (view.State == ClusterState.WaitingPeer)
        {
            // 对端还没加入是正常的过渡状态：标题用状态名，不用「需要注意」
            title = "等待对端加入";
            tone = StatusTone.Warning;
            glyph = StatusGlyph.Link;
            ordered = items;
        }
        else if (problems.Count > 0)
        {
            var top = problems[0];
            title = view.State is ClusterState.EngineStopped or ClusterState.NoVipHolder ? "未保护" : $"需要注意（{problems.Count} 项）";
            tone = top.Level == AlertLevel.Error ? StatusTone.Danger : StatusTone.Warning;
            glyph = top.Level == AlertLevel.Error ? StatusGlyph.Close : StatusGlyph.Alert;
            ordered = problems.Concat(notices).ToList();
        }
        else
        {
            var top = notices[0];
            title = top.What;
            (tone, glyph) = (StatusTone.Primary, StatusGlyph.Info);
            ordered = notices;
        }

        var actions = BuildAlertActions(view, ordered);
        AlertBar.Show(new AlertBarModel(title, tone, glyph, ordered.Take(3).ToList(), ordered.Count), actions);
    }

    /// <summary>告警条上的动作：状态级的建议操作 + 最严重一条告警自带的动作（最多两个；同一个命令只出现一次）。</summary>
    private List<AlertActionSpec> BuildAlertActions(ClusterViewState view, List<AlertItem> ordered)
    {
        var c = _commands;
        AlertActionSpec? stateAction = view.State switch
        {
            ClusterState.EngineStopped => new AlertActionSpec("启动引擎", c.StartEngine!, null, false),
            ClusterState.WaitingPeer => new AlertActionSpec("出示配对码", c.ShowPairCode!, null, false),
            ClusterState.Maintenance => new AlertActionSpec("退出维护模式", c.ToggleMaintenance!, null, false),
            ClusterState.Unconfigured => new AlertActionSpec("配置集群", c.Wizard!, null, false),
            _ => null,
        };
        var top = ordered.FirstOrDefault(a => a.Action != AlertAction.None && a.Level >= AlertLevel.Warning)
            ?? ordered.FirstOrDefault(a => a.Action != AlertAction.None);
        AlertActionSpec? alertAction = top is null ? null
            : top.Action == AlertAction.ForceTakeover ? new AlertActionSpec("强制接管", c.ForceTakeover!, null, true)
            : CommandOf(top.Action) is { } command ? new AlertActionSpec(top.ActionText, command, top.JobId, top.IsDangerousAction)
            : null;

        // 对端失联、虚拟 IP 无人持有：除了强制接管，告警条同时给「以本机数据为准」的入口（高危，规格 1/2 §2.3）
        var electAction = view.State == ClusterState.NoVipHolder && IsStandby && !PeerAlive
            ? new AlertActionSpec("以本机数据为准", c.ElectSource!, null, true)
            : null;

        var actions = new List<AlertActionSpec>();
        foreach (var candidate in new[] { stateAction, alertAction, electAction })
        {
            if (candidate is null) continue;
            if (actions.Any(a => ReferenceEquals(a.Command, candidate.Command) && Equals(a.CommandParameter, candidate.CommandParameter))) continue;
            actions.Add(candidate);
        }
        return actions;
    }

    private ICommand? CommandOf(AlertAction action) => action switch
    {
        AlertAction.ViewJob => _commands.Navigate,
        AlertAction.ExitMaintenance => _commands.ToggleMaintenance,
        AlertAction.ShowPairCode => _commands.ShowPairCode,
        AlertAction.StartEngine => _commands.StartEngine,
        AlertAction.Diagnose => _commands.Diagnose,
        AlertAction.RetryConnect => _commands.RetryConnect,
        AlertAction.OpenLogs => _commands.OpenLogs,
        AlertAction.RunSetup => _commands.Wizard,
        _ => null,
    };

    // ============ 命令栏 / 导航 / 更多菜单 ============

    private void BuildCommandBar()
    {
        _normalCommands = new StackPanel { Orientation = Orientation.Horizontal };
        _offlineCommands = new StackPanel { Orientation = Orientation.Horizontal };

        // 「切换 ▾」分体按钮：主按钮 + 箭头；箭头菜单里是强制接管（只在备节点且对端失联时可用）
        _btnSwitch = new CommandButton { Style = (Style)FindResource("BtnPrimary"), Command = _commands.Switch, Margin = new Thickness(0, 0, 2, 0) };
        var force = new MenuItem { Header = "强制接管", Command = _commands.ForceTakeover };
        ToolTipService.SetShowOnDisabled(force, true);
        _switchMenu.Items.Add(force);
        _btnSwitchArrow = new DropDownButton { Style = (Style)FindResource("BtnSplitArrow"), Menu = _switchMenu };
        _normalCommands.Children.Add(_btnSwitch);
        _normalCommands.Children.Add(_btnSwitchArrow);

        _btnMaint = new CommandButton { Style = (Style)FindResource("BtnSecondary"), Command = _commands.ToggleMaintenance, Margin = new Thickness(8, 0, 0, 0) };
        _btnPause = new CommandButton { Style = (Style)FindResource("BtnSecondary"), Command = _commands.PauseAll, Margin = new Thickness(8, 0, 0, 0) };
        _btnRefresh = new CommandButton { Style = (Style)FindResource("BtnIcon"), Command = _commands.Refresh, Margin = new Thickness(8, 0, 0, 0) };
        _normalCommands.Children.Add(_btnMaint);
        _normalCommands.Children.Add(_btnPause);
        _normalCommands.Children.Add(_btnRefresh);

        _btnDiag = new CommandButton { Style = (Style)FindResource("BtnSecondary"), Command = _commands.Diagnose, Content = "诊断" };
        _btnRetry = new CommandButton { Style = (Style)FindResource("BtnSecondary"), Command = _commands.RetryConnect, Content = "重试", Margin = new Thickness(8, 0, 0, 0) };
        _offlineCommands.Children.Add(_btnDiag);
        _offlineCommands.Children.Add(_btnRetry);

        CommandsHost.Children.Add(_normalCommands);
        CommandsHost.Children.Add(_offlineCommands);
    }

    private void BuildNav()
    {
        AddNav(PageKind.Overview, "概览", "GeoOverview", "集群当前状态、两台节点、最近事件");
        AddNav(PageKind.Tasks, "同步任务", "GeoTasks", "每个任务同步到哪了");
        AddNav(PageKind.Events, "事件", "GeoEvents", "后台服务与控制台的事件流、操作记录");
        AddNav(PageKind.Settings, "设置", "GeoSettings", "集群与控制台的参数");
        _navButtons[PageKind.Overview].IsChecked = true;
        _navReady = true;

        void AddNav(PageKind page, string name, string iconKey, string hint)
        {
            var button = new RadioButton
            {
                Content = name,
                Tag = FindResource(iconKey),
                Style = (Style)FindResource("NavRadio"),
                ToolTip = name + "：" + hint,   // 图标栏形态下名称只在这里可见
            };
            button.Checked += (_, _) => { if (_navReady && button.IsChecked == true) ShowPage(page); };
            _navButtons[page] = button;
            NavPanel.Children.Add(button);
        }
    }

    private void BuildMoreMenu()
    {
        var c = _commands;
        Add("配置集群", c.Wizard);
        Add("连接诊断", c.Diagnose);
        _moreMenu.Items.Add(new Separator());
        Add("日志查看器", c.OpenLogs);
        Add("资源监控", c.OpenResourceMonitor);
        Add("备份配置", c.Backup);
        Add("恢复配置", c.Restore);
        Add("以本机数据为准", c.ElectSource);   // 高危：只在备节点且对端失联时可用，原因写在工具提示里
        _moreMenu.Items.Add(new Separator());
        Add("帮助", c.Help);
        Add("关于 HotHA", c.About);
        _moreMenu.Items.Add(new Separator());
        Add("退出", c.Exit);
        MoreButton.Menu = _moreMenu;

        void Add(string header, ICommand? command)
        {
            var item = new MenuItem { Header = header, Command = command };
            ToolTipService.SetShowOnDisabled(item, true);
            _moreMenu.Items.Add(item);
        }
    }

    private void ShowPage(PageKind page)
    {
        _page = page;
        _overview.Visibility = page == PageKind.Overview ? Visibility.Visible : Visibility.Collapsed;
        _tasks.Visibility = page == PageKind.Tasks ? Visibility.Visible : Visibility.Collapsed;
        _events.Visibility = page == PageKind.Events ? Visibility.Visible : Visibility.Collapsed;
        _settings.Visibility = page == PageKind.Settings ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>当前显示的页面。</summary>
    public PageKind CurrentPage => _page;

    /// <summary>按窗口尺寸应用断点规则（规格 1/2 §3.3）。</summary>
    private void ApplyBreakpoints()
    {
        if (NavHost is null || ActualWidth <= 0) return;
        var rail = ActualWidth < Tokens.NavRailBreakpoint;
        NavRail.SetIsRail(NavHost, rail);
        NavHost.Width = rail ? Tokens.NavRailWidth : Tokens.NavWidth;
        if (rail != _compactCommands)
        {
            _compactCommands = rail;
            if (_view is { ServiceUp: true }) UpdateCommandBar(_view);
        }
        _tasks.SetDetailBelow(ActualWidth < 1200);
        UpdateCompactMetrics();
    }

    /// <summary>高度 ≤700，或告警条占位后内容区放不下「指标 + 节点 + 两行事件」时，指标卡压成单行。</summary>
    private void UpdateCompactMetrics()
    {
        var alert = AlertBar.Visibility == Visibility.Visible ? AlertBar.Height : 0;
        var busy = BusyBar.Visibility == Visibility.Visible ? BusyBar.ActualHeight : 0;
        var content = ActualHeight - Tokens.CommandBarHeight - Tokens.StatusBarHeight - alert - busy - 32;
        _overview.SetCompactMetrics(ActualHeight > 0 && (ActualHeight <= 700 || content < 472));
    }

    private void OpsLink_Click(object sender, MouseButtonEventArgs e) => Navigate(PageKind.Events);

    // ============ 快捷键：与按钮 / 菜单同源门控（GUI-30） ============

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (TryShortcut(Keyboard.Modifiers, e.Key)) e.Handled = true;
    }

    /// <summary>
    /// 快捷键分发：先过 CanExecute（与按钮、菜单同一个判断点），不可用的命令在这里被拦下，不会弹确认框（GUI-30）。
    /// 返回 true = 这个组合键已被处理。修饰键与键值由参数给出，便于测试。
    /// </summary>
    internal bool TryShortcut(ModifierKeys modifiers, Key key)
    {
        var c = _commands;
        if (modifiers == ModifierKeys.None && key == Key.F5)
        {
            TryRun(c.Refresh, null);
            return true;
        }
        if (modifiers != ModifierKeys.Control) return false;
        switch (key)
        {
            case Key.S: TryRun(c.Switch, null); break;
            case Key.I:
            case Key.O: TryRun(c.ToggleMaintenance, null); break;
            case Key.W: TryRun(c.Wizard, null); break;
            case Key.N:
                if (c.Navigate?.CanExecute(PageKind.Tasks) == true)
                {
                    c.Navigate.Execute(PageKind.Tasks);
                    _tasks.OpenAddMenu();
                }
                break;
            case Key.D1: TryRun(c.Navigate, PageKind.Overview); break;
            case Key.D2: TryRun(c.Navigate, PageKind.Tasks); break;
            case Key.D3: TryRun(c.Navigate, PageKind.Events); break;
            case Key.D4: TryRun(c.Navigate, PageKind.Settings); break;
            default: return false;
        }
        return true;
    }

    /// <summary>先问 CanExecute 再执行：不可用的命令在这里被拦下，不会弹确认框。</summary>
    private void TryRun(ICommand? command, object? parameter)
    {
        if (command is null || !command.CanExecute(parameter)) return;
        command.Execute(parameter);
    }

    // ============ 命令定义：可用性与原因写在一处 ============

    private bool Online => _view?.ServiceUp == true;
    private bool EngineOn => _view?.EngineRunning == true;
    private bool IsPrimary => _snap?.MyRole == NodeRole.Primary;
    private bool IsStandby => _snap?.MyRole == NodeRole.Standby;
    private bool PeerAlive => _view?.PeerAlive == true;
    private bool Transition => _view?.TransitionInProgress == true;
    private bool RoleBusy => _ops.IsBusy(RoleKey) || Transition;

    private string BusyReason => Transition
        ? "角色正在变更（" + (string.IsNullOrEmpty(_snap?.Transition) ? "进行中" : _snap!.Transition) + "），完成后再操作"
        : "同样的操作正在进行中，请等它结束";
    private string OfflineReason => "无法连接本机 HotHA 服务";
    private string EngineStoppedReason => "集群引擎没有运行";
    private string NoConfigReason => "还没有配置集群：先运行「配置集群」";

    private bool JobExists(object? id) => id is string s && _cfg?.SyncJobs.Any(j => j.Id == s) == true;

    private RelayCommand Cmd(Action<object?> run, Predicate<object?>? can, Func<object?, string> reason)
    {
        var command = new RelayCommand(run, can);
        _rules[command] = (can ?? (_ => true), reason);
        return command;
    }

    private void BuildCommands()
    {
        var c = _commands;
        c.Refresh = Cmd(p => _ = PollAsync(), null, _ => "");
        c.Switch = Cmd(_ => RunSafely("切换", SwitchAsync),
            _ => SwitchBlockReason() is null,
            _ => SwitchBlockReason() ?? "");
        c.ForceTakeover = Cmd(_ => RunSafely("强制接管", ForceTakeoverAsync),
            _ => Online && EngineOn && IsStandby && !PeerAlive && ClusterSettled() && !RoleBusy && !_ops.AnyBusy,
            _ => !Online ? OfflineReason
                : !EngineOn ? EngineStoppedReason
                : !IsStandby ? "只有本机是备节点、另一台服务器失联时才能强制接管"
                : PeerAlive ? "另一台服务器在线时不能强制接管；在线场景请用「切换」"
                : _view?.State == ClusterState.WaitingPeer ? "另一台服务器还没有加入"
                : Transition ? BusyReason
                : _ops.AnyBusy ? "有操作正在进行，请等它结束"
                : "");
        c.ToggleMaintenance = Cmd(_ => RunSafely("维护模式", ToggleMaintenanceAsync),
            _ => Online && EngineOn && !RoleBusy,
            _ => !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : Transition ? BusyReason : "同样的操作正在进行中，请等它结束");
        c.PauseAll = Cmd(_ => RunSafely("暂停同步", PauseAllAsync),
            _ => Online && EngineOn && !Transition && !_ops.AnyBusy,
            _ => !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : Transition ? BusyReason : "有操作正在进行，请等它结束");

        c.AddJob = Cmd(p => RunSafely("添加同步任务", () => AddJobAsync(new SyncJobPrefill((SyncKind)p!))),
            _ => _cfg is not null, _ => NoConfigReason);
        c.ScanDb = Cmd(_ => RunSafely("扫描数据库", ScanDbAsync),
            _ => Online && _cfg is not null,
            _ => !Online ? "自动扫描需要 HotHA 服务正在运行" : NoConfigReason);
        c.EditJob = Cmd(p => RunSafely("修改同步任务", () => EditJobAsync(p as string, readOnly: false)),
            p => JobExists(p), _ => "请先在列表里选中一个同步任务");
        c.DeleteJob = Cmd(p => RunSafely("删除同步任务", () => DeleteJobAsync(p as string)),
            p => JobExists(p) && !_ops.AnyBusy, p => !JobExists(p) ? "请先在列表里选中一个同步任务" : "有操作正在进行，请等它结束");
        c.ResyncJob = Cmd(p => RunSafely("完全重新同步", () => ResyncJobAsync(p as string)),
            p => JobExists(p) && Online && !_ops.AnyBusy,
            p => !JobExists(p) ? "请先在列表里选中一个同步任务" : !Online ? OfflineReason : "有操作正在进行，请等它结束");
        c.VerifyJob = Cmd(p => RunSafely("校验数据", () => VerifyJobAsync(p as string)),
            p => JobExists(p) && Online && EngineOn && p is string id && !IsVerifying(id),
            p => !JobExists(p) ? "请先在列表里选中一个同步任务" : !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : "这个任务已经在校验中");
        c.StopVerify = Cmd(_ => RunSafely("停止校验", StopVerifyAsync),
            _ => Online && EngineOn && _verifying.Count > 0,
            _ => !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : "当前没有正在进行的校验");
        c.PauseJob = Cmd(p => RunSafely("暂停任务", () => JobSyncAsync(p as string, pause: true)),
            p => JobExists(p) && Online && EngineOn && !Transition,
            p => !JobExists(p) ? "请先在列表里选中一个同步任务" : !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : BusyReason);
        c.ResumeJob = Cmd(p => RunSafely("恢复任务", () => JobSyncAsync(p as string, pause: false)),
            p => JobExists(p) && Online && EngineOn && !Transition,
            p => !JobExists(p) ? "请先在列表里选中一个同步任务" : !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : BusyReason);
        c.ToggleJobEnabled = Cmd(p => RunSafely("启用或停用任务", () => ToggleJobEnabledAsync(p as string)),
            p => JobExists(p) && !_ops.AnyBusy,
            p => !JobExists(p) ? "请先在列表里选中一个同步任务" : "有操作正在进行，请等它结束");

        c.ShowPairCode = Cmd(_ => RunSafely("出示配对码", ShowPairCodeAsync),
            _ => Online && EngineOn && !_ops.AnyBusy,
            p => !Online ? OfflineReason : !EngineOn ? EngineStoppedReason : "有操作正在进行，请等它结束");
        c.StartEngine = Cmd(_ => RunSafely("启动引擎", StartEngineAsync),
            _ => Online && !EngineOn && _cfg is not null,
            _ => !Online ? OfflineReason : EngineOn ? "集群引擎已经在运行" : NoConfigReason);
        c.ElectSource = Cmd(_ => RunSafely("以本机数据为准", ElectSourceAsync),
            _ => Online && EngineOn && IsStandby && !PeerAlive && ClusterSettled() && !RoleBusy && !_ops.AnyBusy && _snap?.Isolated != true,
            _ => !Online ? OfflineReason
                : !EngineOn ? EngineStoppedReason
                : PeerAlive ? "另一台服务器在线时不能以本机数据为准；在线场景请用「切换」"
                : !IsStandby ? "只有本机是备节点、另一台服务器失联时才需要指定以本机数据为准"
                : _snap?.Isolated == true ? "本机与另一台服务器、见证地址都失去了联系（网络隔离）：先恢复网络"
                : _view?.State == ClusterState.WaitingPeer ? "另一台服务器还没有加入"
                : Transition ? BusyReason
                : _ops.AnyBusy ? "有操作正在进行，请等它结束"
                : "");
        c.ClearConfig = Cmd(_ => RunSafely("清除配置", ClearConfigAsync),
            _ => Online && _cfg is not null && !_ops.AnyBusy,
            _ => !Online ? "清除配置需要 HotHA 服务在线" : _cfg is null ? "本机没有集群配置" : "有操作正在进行，请等它结束");

        c.Diagnose = Cmd(_ => RunSafely("连接诊断", DiagnoseAsync), _ => !_ops.IsBusy("diag"), _ => "诊断正在进行中");
        c.RetryConnect = Cmd(p => _ = PollAsync(), null, _ => "");
        c.Wizard = Cmd(_ => OpenWizard(), _ => !_ops.AnyBusy, _ => BusyReason);
        c.OpenLogs = Cmd(_ => OpenLogViewer(), null, _ => "");
        c.OpenResourceMonitor = Cmd(_ => OpenResourceMonitor(), null, _ => "");
        c.Backup = Cmd(_ => OpenBackup(), null, _ => "");
        c.Restore = Cmd(_ => RunSafely("恢复配置", () => OpenRestoreAsync()), null, _ => "");
        c.Help = Cmd(_ => OpenHelp(), null, _ => "");
        c.About = Cmd(_ => ShowAbout(), null, _ => "");
        c.Exit = Cmd(_ => RunSafely("退出", ExitAsync), null, _ => "");
        c.Navigate = Cmd(p => Navigate((PageKind)p!), null, _ => "");
    }

    /// <summary>切换命令当前为什么不可用；可用时返回 null。备节点且对端失联时提示走强制接管。</summary>
    private string? SwitchBlockReason()
    {
        if (_ops.AnyBusy && !_ops.IsBusy(RoleKey)) return "有操作正在进行，请等它结束";
        if (_ops.IsBusy(RoleKey)) return BusyReason;
        if (IsStandby && !PeerAlive && Online && EngineOn && !Transition)
            return "另一台服务器失联：确认它已经关机后，可以从「切换 ▾」里强制接管";
        return SwitchBlockReasonCore();
    }

    /// <summary>主备角色已确定且另一台服务器已加入（协商中 / 等待加入时没有可操作的角色）。</summary>
    private bool ClusterSettled() => _view?.State is not (ClusterState.Negotiating or ClusterState.WaitingPeer or ClusterState.Unconfigured);

    private string PeerDisplayName()
    {
        var n = _view?.Peer.Name;
        if (!string.IsNullOrEmpty(n) && n != "对端（未加入）") return n!;
        var addr = _cfg?.Peer?.PeerAddress;
        return string.IsNullOrEmpty(addr) ? "另一台服务器" : addr!;
    }

    // ============ 操作实现 ============

    /// <summary>
    /// 切换 / 接管：全程持有角色类的单飞键——从「拉最新状态」到确认框再到下发指令，
    /// 期间按钮、快捷键、右键菜单的同一入口一律不可用（规格 2/2 §7.4、§10）。
    /// </summary>
    private async Task SwitchAsync()
    {
        var outcome = await _ops.RunExclusiveAsync(RoleKey, null, async ct =>
        {
            // 入口按一个轮询周期前的快照判断角色：执行前拉一次最新状态重新核对（GUI-43）
            var fresh = await _service.GetStatusAsync(ct);
            if (!fresh.Ok || fresh.Value is null)
            {
                MessageBoxEx.Error(this, "切换", "现在不能切换：无法连接本机 HotHA 服务。", fresh.Failure?.Service?.HowTo, fresh.Failure?.Detail);
                return PipeResult<bool>.Success(false);
            }
            _snap = fresh.Value;
            _view = ClusterStatusMapper.Map(_snap, _cfg, null, _nics.Current, DateTime.Now, Environment.MachineName);
            var blocked = SwitchBlockReasonCore();
            if (blocked is not null)
            {
                MessageBoxEx.Show(this, MsgBoxOptions.Notice("切换", "现在不能切换。", blocked, null, MsgBoxTone.Warning));
                return PipeResult<bool>.Success(false);
            }

            var snap = _snap;
            var standby = snap.MyRole == NodeRole.Standby;
            var verb = standby ? "接管" : "切换";
            var vip = string.IsNullOrEmpty(snap.Vip) ? "虚拟 IP" : $"虚拟 IP {snap.Vip}";
            // 计划内切换先停止受控服务、等数据同步追平再让出角色：业务中断多久取决于数据延迟，不能再写一句固定的「3 到 10 秒」
            const string process = "切换会先停止受控服务并等待数据同步追平，业务通常中断十几秒到 1 分钟左右（数据延迟大时可能更久），期间界面会显示进度。";
            var supplement = (standby
                ? $"{vip} 会转到本机，另一台服务器转为备节点。"
                : $"{vip} 会转到 {PeerDisplayName()}。") + "切换前会先校验两端数据是否一致。" + process;
            if (!MessageBoxEx.ConfirmWarning(this, verb, standby ? "确定要让本机接管吗？" : "确定要切换到另一台服务器吗？", supplement, verb))
                return PipeResult<bool>.Success(false);

            // 确认之后才显示提示条：有副作用、不能中途取消，所以只写明请稍候
            _ops.Announce($"正在{verb}：先停止受控服务、再等待数据同步追平，通常十几秒到 1 分钟左右，最长约 2 分半。请勿重复操作。");
            var result = await _service.RunAsync(standby ? Ops.TakeoverGuarded : Ops.Failover, null, ct);
            await HandleSwitchResultAsync(result, standby, verb, vip, ct);
            return PipeResult<bool>.Success(true);
        }, _lifetime.Token);
        if (!outcome.Ok || !outcome.Value) return;   // 已有同样的操作在进行、用户取消，或窗口已关闭
        await PollAsync();
    }

    private async Task HandleSwitchResultAsync(PipeResult<bool> result, bool standby, string verb, string vip, CancellationToken ct)
    {
        if (result.Ok)
        {
            OperationLog.Record(verb, true, "指令已执行，角色变化以状态为准");
            ShowToast($"{verb}指令已执行");
            return;
        }
        var failure = result.Failure!;
        if (failure.Kind == PipeFailureKind.Rejected && !standby && IsDeviationBlock(failure.Error))
        {
            // 回切偏差校验阻断：就地给出「仍然切换」的危险确认（跳过校验，对端数据被本机覆盖）
            var peer = PeerDisplayName();
            var danger = new DangerConfirm("仍然切换", "切换被数据一致性检查阻断，仍然要切换吗？", "仍然切换", "仍然切换")
            {
                Supplement = "另一台服务器上有比本机更新或多出来的数据。请先在那一台上处理；仍然切换的话，这些数据会被本机数据覆盖。",
                Consequences = new[]
                {
                    $"{vip} 会转到 {peer}，业务会中断，时长取决于数据同步追平的快慢",
                    "不再等待数据一致性检查：对端上多出的或更新的文件会被本机数据覆盖",
                    "对端上还没同步过来的数据可能丢失",
                },
                Irreversible = "被覆盖的对端数据无法恢复。",
                Detail = failure.Error,
            };
            if (!MessageBoxEx.ConfirmDanger(this, danger))
            {
                OperationLog.Record("切换", false, "被数据一致性检查阻断，操作者放弃强制切换");
                return;
            }
            // 仍在同一个单飞键里：直接下发，不再经过 RunExclusiveAsync
            _ops.Announce("正在强制切换：同样要停止受控服务并等待数据同步追平，最长约 2 分半。请勿重复操作。");
            var forced = await _service.RunAsync(Ops.Failover, r => r.Force = true, ct);
            if (forced.Ok)
            {
                OperationLog.Record("强制切换", true, "跳过了数据一致性检查，指令已执行");
                ShowToast("强制切换指令已执行");
            }
            else
            {
                OperationLog.Record("强制切换", false, forced.Failure!.Error);
                MessageBoxEx.Error(this, "强制切换", "强制切换没有完成。", PipeMessage.Describe(forced.Failure, "强制切换没有完成"), PipeMessage.Detail(forced.Failure));
            }
            return;
        }
        OperationLog.Record(verb, false, failure.Kind == PipeFailureKind.Rejected ? failure.Error : ReasonText(failure));
        MessageBoxEx.Error(this, verb, $"{verb}没有完成。", PipeMessage.Describe(failure, $"{verb}没有完成"), PipeMessage.Detail(failure));
    }

    /// <summary>切换的前提条件（不含「有操作正在进行」）：命令的可用性判断与执行前的复核共用这一处。</summary>
    private string? SwitchBlockReasonCore()
    {
        if (!Online) return OfflineReason;
        if (!EngineOn) return EngineStoppedReason;
        if (_view?.State == ClusterState.WaitingPeer) return "另一台服务器还没有加入，暂时没有可以切换的对象";
        if (_view?.State == ClusterState.Negotiating) return "正在确定主备角色，稍后再切换";
        if (Transition) return BusyReason;
        if (!(IsPrimary || (IsStandby && PeerAlive)))
            return "本机现在不能切换：只有主节点，或另一台服务器在线时的备节点可以切换";
        return null;
    }

    /// <summary>
    /// 服务端把「被动侧存在偏差——N 个多余/更新文件」作为拒绝原因；检测不可用 / 异常的阻断不给强制入口。
    /// 占位说明（GUI-43 残留）：目前只能按错误文本含「存在偏差」识别——服务端应答没有结构化标记，
    /// 控制面波次给 failover/takeover 的拒绝应答加专用错误码或字段后，此处改为读标记，文本匹配降级为旧版兼容。
    /// </summary>
    internal static bool IsDeviationBlock(string? error) =>
        !string.IsNullOrEmpty(error) && error.Contains("存在偏差", StringComparison.Ordinal);

    private async Task ForceTakeoverAsync()
    {
        var seen = _snap?.PeerLastSeenLocal is { } s ? $"{s:yyyy-MM-dd HH:mm:ss}（{ClusterStatusMapper.AgoText(s, DateTime.Now)}）" : "从未收到";
        var vip = string.IsNullOrEmpty(_snap?.Vip) ? "虚拟 IP" : $"虚拟 IP {_snap!.Vip}";
        // 第一步：说明为什么通常不该这样做 + 三条风险，初始焦点在取消
        var first = MessageBoxEx.ConfirmWarning(this, "强制接管", "确定要强制接管吗？",
            "只应在另一台服务器确认已经关机时使用。强制接管会跳过数据检查，立即让本机成为主节点。它的最后一次心跳：" + seen + "。\n\n" +
            "· 另一台服务器其实还在运行时，会出现两台主节点，可能损坏数据一致性\n" +
            "· 本机数据可能落后，会以旧数据对外服务\n" +
            "· 所有自动防护都被跳过" +
            (string.IsNullOrEmpty(_snap?.TakeoverBlockedReason) ? "" : "\n\n此前自动接管没有发生的原因：" + _snap!.TakeoverBlockedReason),
            "继续");
        if (!first) return;

        // 第二步：危险确认（勾选 + 键入「强制接管」）
        var danger = new DangerConfirm("强制接管", $"另一台服务器最后一次心跳是 {seen}。确认它已经关机后，才继续。", "强制接管", "仍要强制接管")
        {
            Consequences = new[]
            {
                $"{vip} 立即转到本机，本机成为主节点",
                "跳过数据检查：本机数据可能落后于另一台服务器",
                "如果另一台服务器其实还在运行，两端会同时对外服务，数据可能损坏",
            },
            Irreversible = "由此造成的数据混乱无法自动恢复。",
        };
        if (!MessageBoxEx.ConfirmDanger(this, danger)) return;

        var result = await _ops.RunExclusiveAsync(RoleKey, "正在强制接管，通常需要 10 到 30 秒，最长约 1 分钟。请勿重复操作。",
            ct => _service.RunAsync(Ops.Takeover, null, ct), _lifetime.Token);
        if (result.Ok)
        {
            OperationLog.Record("强制接管", true, $"操作者确认对端已停机（最后心跳 {seen}），指令已执行");
            ShowToast("强制接管指令已执行");
        }
        else
        {
            OperationLog.Record("强制接管", false, result.Failure!.Error);
            MessageBoxEx.Error(this, "强制接管", "强制接管没有执行。", PipeMessage.Describe(result.Failure, "强制接管没有执行"), PipeMessage.Detail(result.Failure));
        }
        await PollAsync();
    }

    private async Task ToggleMaintenanceAsync()
    {
        if (_snap?.InMaintenance == true)
        {
            var ok = MessageBoxEx.Show(this, new MsgBoxOptions("退出维护模式", "要退出维护模式吗？")
            {
                Supplement = "退出维护模式后，自动接管与自动回切会立即恢复。",
                Tone = MsgBoxTone.Info,
                Buttons = new[]
                {
                    new MsgBoxButton("取消", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                    new MsgBoxButton("退出维护模式", true, MsgBoxButtonStyle.Primary),
                },
            });
            if (!ok) return;
            var result = await _ops.RunExclusiveAsync("maintenance", "正在退出维护模式…",
                ct => _service.RunAsync(Ops.MaintenanceOff, null, ct), _lifetime.Token);
            if (result.Ok) OperationLog.Record("退出维护模式", true, "自动接管与自动回切已恢复");
            else await ReportFailureAsync("退出维护模式", result.Failure!);
        }
        else
        {
            var dlg = Own(new MaintenanceDialog());
            if (dlg.ShowDialog() != true) return;
            // tail 字段被 maintenance.on 复用为分钟数；省略时协议默认 200，会变成 200 分钟维护
            var result = await _ops.RunExclusiveAsync("maintenance", "正在进入维护模式…",
                ct => _service.RunAsync(Ops.MaintenanceOn, r => r.Tail = dlg.Minutes, ct), _lifetime.Token);
            if (result.Ok) OperationLog.Record("进入维护模式", true, $"{dlg.Minutes} 分钟，自动接管与自动回切已暂停");
            else await ReportFailureAsync("进入维护模式", result.Failure!);
        }
        await PollAsync();
    }

    private async Task PauseAllAsync()
    {
        var paused = _view?.Paused == true;
        var what = paused ? "恢复同步" : "暂停同步";
        var result = await _ops.RunExclusiveAsync("sync", null, ct => _service.RunAsync(paused ? Ops.Resume : Ops.Pause, null, ct), _lifetime.Token);
        if (result.Ok)
        {
            OperationLog.Record(paused ? "恢复全部同步" : "暂停全部同步", true, "");
            ShowToast(paused ? "已恢复全部同步任务" : "已暂停全部同步任务");
        }
        else await ReportFailureAsync(what, result.Failure!);
        await PollAsync();
    }

    private async Task JobSyncAsync(string? jobId, bool pause)
    {
        if (jobId is null || !JobExists(jobId)) return;
        var name = ClusterStatusMapper.JobName(_cfg!.SyncJobs.First(j => j.Id == jobId));
        var what = pause ? $"暂停任务「{name}」" : $"恢复任务「{name}」";
        var result = await _ops.RunExclusiveAsync("sync:" + jobId, null, ct => _service.RunAsync(pause ? Ops.Pause : Ops.Resume, r => r.JobId = jobId, ct), _lifetime.Token);
        if (result.Ok) OperationLog.Record(what, true, "");
        else await ReportFailureAsync(what, result.Failure!);
        await PollAsync();
    }

    private async Task VerifyJobAsync(string? jobId)
    {
        if (jobId is null || !JobExists(jobId)) return;
        var result = await _ops.RunExclusiveAsync("verify", null, ct => _service.RunAsync(Ops.JobVerify, r => r.JobId = jobId, ct), _lifetime.Token);
        if (result.Ok)
        {
            _verifying.Add(jobId);
            _verifyStartedAt[jobId] = DateTime.Now;
            OperationLog.Record($"校验数据「{ClusterStatusMapper.JobName(_cfg!.SyncJobs.First(j => j.Id == jobId))}」", true, "结果会出现在事件页");
            ShowToast("校验已开始，结果会出现在事件页");
        }
        else await ReportFailureAsync("校验数据", result.Failure!);
        await PollAsync();
    }

    private async Task StopVerifyAsync()
    {
        var result = await _ops.RunExclusiveAsync("verify", null, ct => _service.RunAsync(Ops.JobVerifyStop, null, ct), _lifetime.Token);
        if (result.Ok)
        {
            _verifying.Clear();
            _verifyStartedAt.Clear();
            OperationLog.Record("停止校验", true, "");
        }
        else await ReportFailureAsync("停止校验", result.Failure!);
        await PollAsync();
    }

    private async Task ResyncJobAsync(string? jobId)
    {
        if (jobId is null || _cfg?.SyncJobs.FirstOrDefault(j => j.Id == jobId) is not { } job) return;
        var name = ClusterStatusMapper.JobName(job);
        var danger = JobNotes.ResyncConfirm(job, name);
        if (!MessageBoxEx.ConfirmDanger(this, danger)) return;
        var result = await _ops.RunExclusiveAsync("resync", "正在开始完全重新同步…",
            ct => _service.RunAsync(Ops.JobResync, r => r.JobId = jobId, ct), _lifetime.Token);
        if (result.Ok)
        {
            OperationLog.Record($"完全重新同步「{name}」", true, "已开始，进度在「同步任务」页查看");
            ShowToast("完全重新同步已开始");
        }
        else await ReportFailureAsync("完全重新同步", result.Failure!);
        await PollAsync();
    }

    private async Task ElectSourceAsync()
    {
        if (_snap is null) return;
        var dlg = Own(new ElectSourceDialog(() => _service.GetStatusAsync(_lifetime.Token), _cfg));
        if (dlg.ShowDialog() != true) return;
        var result = await _ops.RunExclusiveAsync(RoleKey, "正在以本机数据为准，全量覆盖另一台服务器。数据量大时需要几分钟，请勿重复操作。",
            ct => _service.RunAsync(Ops.ElectSource, null, ct), _lifetime.Token);
        if (result.Ok)
        {
            OperationLog.Record("以本机数据为准", true, "全部同步任务以本机数据全量覆盖对端");
            MessageBoxEx.Info(this, "以本机数据为准", "已开始用本机数据覆盖另一台服务器。", "进度可以在「同步任务」页查看。");
        }
        else await ReportFailureAsync("以本机数据为准", result.Failure!);
        await PollAsync();
    }

    private async Task StartEngineAsync()
    {
        var result = await _ops.RunExclusiveAsync("engine", "正在启动集群引擎…",
            ct => _service.RunAsync(Ops.EngineStart, null, ct), _lifetime.Token);
        if (result.Ok) OperationLog.Record("启动引擎", true, "");
        else await ReportFailureAsync("启动引擎", result.Failure!);
        await PollAsync();
    }

    private async Task ClearConfigAsync()
    {
        var danger = new DangerConfirm("清除配置", "确定要清除本机的集群配置吗？", "清除", "仍要清除")
        {
            Consequences = new[]
            {
                "集群引擎停止，虚拟 IP 和数据同步不再受保护",
                "本机的节点、心跳、虚拟 IP、同步任务与受控服务设置全部清空",
                "需要重新运行「配置集群」才能再次保护业务",
            },
            Irreversible = "配置无法恢复；已经同步的业务数据不受影响。",
        };
        if (!MessageBoxEx.ConfirmDanger(this, danger)) return;
        var result = await _ops.RunExclusiveAsync("config", "正在清除集群配置…",
            ct => _service.RunAsync(Ops.ConfigClear, null, ct), _lifetime.Token);
        if (result.Ok)
        {
            OperationLog.Record("清除本机集群配置", true, "");
            MessageBoxEx.Info(this, "清除配置", "本机的集群配置已清除。", "需要再次保护业务时，运行「更多 ▸ 配置集群」。");
        }
        else await ReportFailureAsync("清除配置", result.Failure!);
        await PollAsync();
    }

    /// <summary>操作失败的统一告知：三段式主指令 + 补充；原文进「详细信息」；留操作记录。</summary>
    private async Task ReportFailureAsync(string what, PipeFailure failure)
    {
        OperationLog.Record(what, false, failure.Kind == PipeFailureKind.Rejected ? failure.Error : ReasonText(failure));
        MessageBoxEx.Error(this, what, $"{what}没有完成。", PipeMessage.Describe(failure, $"{what}没有完成"), PipeMessage.Detail(failure));
        await Task.CompletedTask;
    }

    private static string ReasonText(PipeFailure failure) =>
        failure.Service?.ReasonText ?? failure.Error;

    // ============ 同步任务的增删改 ============

    private static IReadOnlyCollection<string> JobNames(ClusterConfig cfg) =>
        cfg.SyncJobs.Select(ClusterStatusMapper.JobName).ToList();

    private async Task AddJobAsync(SyncJobPrefill prefill)
    {
        var cfg = _cfg ?? ConfigStore.TryLoad();
        if (cfg is null)
        {
            MessageBoxEx.Error(this, "添加同步任务", "还没有配置集群。", "请先运行「更多 ▸ 配置集群」。", null);
            return;
        }
        var dlg = Own(TaskEditorDialog.ForAdd(this, prefill, JobNames(cfg)));
        dlg.ShowDialog();
        await PollAsync();
    }

    private async Task EditJobAsync(string? id, bool readOnly)
    {
        if (id is null || _cfg?.SyncJobs.FirstOrDefault(j => j.Id == id) is not { } job) return;
        if (readOnly)
        {
            var view = TaskEditorDialog.ForView(job);
            Own(view);
            view.ShowDialog();
            return;
        }
        var dlg = Own(TaskEditorDialog.ForEdit(this, job, JobNames(_cfg!)));
        dlg.ShowDialog();
        await PollAsync();
    }

    private async Task DeleteJobAsync(string? id)
    {
        if (id is null || _cfg?.SyncJobs.FirstOrDefault(j => j.Id == id) is not { } job) return;
        var name = ClusterStatusMapper.JobName(job);
        var ok = MessageBoxEx.ConfirmWarning(this, "删除", $"确定要删除任务「{name}」吗？",
            "任务定义会从集群配置中移除。已经同步的数据不受影响；需要时可以重新添加。", "删除");
        if (!ok) return;
        await CommitAsync($"删除同步任务「{name}」", latest => latest.SyncJobs.RemoveAll(j => j.Id == id) > 0);
    }

    private async Task ToggleJobEnabledAsync(string? id)
    {
        if (id is null || _cfg?.SyncJobs.FirstOrDefault(j => j.Id == id) is not { } job) return;
        var name = ClusterStatusMapper.JobName(job);
        var disable = job.Enabled;
        await CommitAsync($"{(disable ? "停用" : "启用")}同步任务「{name}」", latest =>
        {
            var target = latest.SyncJobs.FirstOrDefault(j => j.Id == id);
            if (target is null) return false;
            target.Enabled = !disable;
            return true;
        });
    }

    /// <summary>
    /// 把一次任务变更写进配置：以最新的配置为基底，只套用本次改动（对话框打开期间对端可能同步来了新任务，
    /// 整份旧副本回写会把它删掉），然后按分级结果提示。
    /// </summary>
    private async Task CommitAsync(string actionName, Func<ClusterConfig, bool> mutate)
    {
        var latest = ConfigStore.TryLoad() ?? _cfg;
        if (latest is null)
        {
            MessageBoxEx.Error(this, actionName, "还没有配置集群。", "请先运行「更多 ▸ 配置集群」。", null);
            return;
        }
        if (!mutate(latest)) return;
        await SaveConfigAsync(latest, latest.ConfigRevision, actionName);
        await PollAsync();
    }

    /// <summary>保存配置：统一流程见 ConfigSaveFlow（各设置对话框也走它）。提示条与轻提示经主窗口给出。</summary>
    private Task<ConfigSaveResult> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, string actionName) =>
        ConfigSaveFlow.RunAsync(_service, _ops, cfg, baseRevision, actionName, _lifetime.Token, ShowToast);

    // ============ 扫描数据库 / 配对码 / 诊断 ============

    private async Task ScanDbAsync()
    {
        var result = await _ops.RunExclusiveAsync("probe.db", "正在扫描本机的数据库实例…",
            ct => _service.ScanDbInstancesAsync(ct), _lifetime.Token);
        Navigate(PageKind.Tasks);
        if (result.Ok) _tasks.ShowScanResults(result.Value!, null);
        else
        {
            _tasks.ShowScanResults(Array.Empty<DbInstanceRow>(), null);
            await ReportFailureAsync("扫描数据库", result.Failure!);
        }
    }

    private Task ShowPairCodeAsync()
    {
        // 现有配对码窗口自己负责签发与重新生成（30 分钟内有效、一次性使用）
        var dlg = Own(new PairCodeDialog { LocalIp = _cfg?.Self?.LocalAddress ?? ""});
        dlg.ShowDialog();
        OperationLog.Record("打开配对码窗口", true, "");
        return Task.CompletedTask;
    }

    private async Task DiagnoseAsync()
    {
        var sb = new StringBuilder();
        var status = await _service.GetStatusAsync(_lifetime.Token);
        if (status.Ok && status.Value is not null)
        {
            var snap = status.Value;
            sb.AppendLine("· 控制通道：已连接本机 HotHA 服务");
            sb.AppendLine($"· 集群引擎：{(snap.EngineRunning ? "运行中" : "已停止")}，本机{ClusterStatusMapper.RoleText(snap.MyRole)}");
            sb.AppendLine(snap.PeerAlive
                ? $"· 另一台服务器：在线（最近心跳 {snap.PeerLastSeenLocal:HH:mm:ss}）"
                : string.IsNullOrEmpty(_cfg?.Peer?.PeerAddress) ? "· 另一台服务器：还没有加入"
                : $"· 另一台服务器：失联{(snap.PeerLastSeenLocal is { } s ? $"（最近心跳 {s:HH:mm:ss}，{ClusterStatusMapper.AgoText(s, DateTime.Now)}）" : "")}");
        }
        else
        {
            sb.AppendLine(status.Failure is null
                ? "· 控制通道：未连接"
                : $"· 控制通道：未连接（{status.Failure.Service?.ReasonText ?? status.Failure.Error}）");
        }

        sb.AppendLine("· HotHA 服务：" + (ServiceStateProbe.QueryServiceStatus() switch
        {
            null => "本机没有安装",
            ServiceControllerStatus.Running => "正在运行",
            ServiceControllerStatus.StartPending => "正在启动",
            ServiceControllerStatus.StopPending => "正在停止",
            _ => "没有运行",
        }));

        var ports = await _service.ProbePortsAsync(_lifetime.Token);
        if (ports.Ok && ports.Value!.Count > 0)
            sb.AppendLine("· 端口：" + string.Join("；", ports.Value.Select(p => p.Self
                ? $"{p.Proto} {p.Port} 由 HotHA 自己使用"
                : p.Free ? $"{p.Proto} {p.Port} 空闲" : $"{p.Proto} {p.Port} 被 {p.Owner} 占用")));
        else
        {
            var local = NetProbe.LocalPortProbe(_cfg?.Heartbeat.Port ?? 5390, _cfg?.TransferPort ?? 5391);
            sb.AppendLine("· 端口（本机自查）：" + string.Join("；", local.Select(p => p.Status == "free"
                ? $"{p.Proto} {p.Port} 空闲" : $"{p.Proto} {p.Port} 被 {p.Owner} 占用")));
        }

        sb.Append("· 管理员权限：" + (NetProbe.IsAdmin() ? "已以管理员身份运行" : "没有以管理员身份运行：连接服务会被拒绝，请关闭后右键选择\"以管理员身份运行\""));

        var healthy = status.Ok;
        MessageBoxEx.Show(this, MsgBoxOptions.Notice("连接诊断",
            healthy ? "控制台可以连接本机 HotHA 服务。" : "控制台连不上本机 HotHA 服务。",
            sb.ToString(), null, healthy ? MsgBoxTone.Info : MsgBoxTone.Warning));
    }

    // ============ 工具窗口 / 帮助 / 关于 / 退出 ============

    /// <summary>给对话框设属主：主窗口当前显示着才设。尚未显示（或隐藏在通知区域）的窗口不能当属主，WPF 会抛异常。</summary>
    private T Own<T>(T dialog) where T : Window
    {
        if (IsVisible) dialog.Owner = this;
        return dialog;
    }

    private void OpenWizard()
    {
        if (_configError is not null)
        {
            // 配置文件读不出来时重跑向导，保存会覆盖它（保存前原文件另存为 .corrupt-<时间> 备份）：先确认，初始焦点在取消
            if (!MessageBoxEx.ConfirmWarning(this, "配置集群", "集群配置文件损坏，无法读取。确定要重新配置吗？",
                    "重新配置会在保存时用新配置替换损坏的文件（原文件会先另存为备份）。如果只是想找回原来的配置，请用「更多 ▸ 恢复配置」。", "仍然配置"))
                return;
        }
        if (_wizardWin is null || !_wizardWin.IsLoaded)
        {
            _wizardWin = Own(new WizardWindow());
            _wizardWin.Closed += (_, _) => _ = PollAsync();
            _wizardWin.Show();
        }
        else _wizardWin.Activate();
    }

    private void OpenLogViewer()
    {
        if (_logWin is null || !_logWin.IsLoaded)
        {
            _logWin = Own(new LogViewerWindow(_service, (int)_timer.Interval.TotalSeconds));
            _logWin.Show();
        }
        else _logWin.Activate();
    }

    private void OpenResourceMonitor()
    {
        if (_resMonWin is null || !_resMonWin.IsLoaded)
        {
            _resMonWin = Own(new ResourceMonitorWindow(_service));
            _resMonWin.Show();
        }
        else _resMonWin.Activate();
    }

    private void OpenHelp()
    {
        // 帮助是非模态的：看帮助的同时可以操作控制台
        if (_helpWin is null || !_helpWin.IsLoaded)
        {
            _helpWin = Own(new HelpWindow());
            _helpWin.Show();
        }
        else _helpWin.Activate();
    }

    private void OpenBackup()
    {
        // 成功时不弹提示框：窗口关闭、事件页记一条、状态栏一句轻提示（规格 2/2 §5.3）
        var dlg = Own(new BackupConfigDialog());
        var succeeded = dlg.ShowDialog() == true && dlg.Succeeded;
        if (!succeeded) return;
        OperationLog.Record("备份配置", true, "文件：" + System.IO.Path.GetFileName(dlg.BackupPath));
        ShowToast("配置已备份");
    }

    private async Task OpenRestoreAsync()
    {
        // 恢复经保存通道：成功与失败的记录由保存流程留
        Own(new RestoreConfigDialog(this)).ShowDialog();
        await PollAsync();
    }

    private void ShowAbout()
    {
        MessageBoxEx.Show(this, new MsgBoxOptions("关于 HotHA", $"HotHA {AppInfo.DisplayVersion}")
        {
            Supplement = "Windows 双机热备：虚拟 IP 高可用，数据库同步（MySQL / SQL Server / PostgreSQL）与文件目录实时同步，不需要共享存储。\n\n" +
                "许可证：GPL-3.0（全文见安装目录下的 LICENSE.txt）\n" +
                "源码：https://github.com/BG8CFB/hot-standby\n\n" +
                "配置目录：" + AppPaths.ConfigDir,
            Tone = MsgBoxTone.Info,
        });
    }

    private Task ExitAsync()
    {
        var ok = MessageBoxEx.ConfirmWarning(this, "退出", "确定要退出 HotHA 管理控制台吗？",
            "退出后不再有通知区域图标；后台 HotHA 服务与集群保护不受影响。再次启动控制台即可重新打开。", "退出");
        if (ok) ExitForReal();
        return Task.CompletedTask;
    }
}
