using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace UxShots;

/// <summary>
/// HotHA 管理控制台的离屏截图工具（开发用）：进程内 RenderTargetBitmap 把各窗口渲染成 PNG，供视觉验收。
/// 全部状态经假的管道通道注入、走主窗口自身的刷新路径出画面，不连接真实 HotHA 服务、不改宿主机任何状态；
/// 窗口一律建在屏幕外，不启动产品 exe。用法见同目录 README.md。
/// </summary>
internal static partial class Program
{
    const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;

    static string RepoRoot = "", OutDir = "", CfgDir = "";
    static readonly StringBuilder LogSb = new();
    static readonly StringBuilder Manifest = new();
    static readonly object Gate = new();
    static double _rootScale = 1.0;
    /// <summary>--scale 指定的放大倍数：宿主显示器不在该缩放档时，用它按同样倍率光栅化（布局仍按逻辑尺寸，等价于高 DPI 下的画面，只差像素对齐）。</summary>
    static double _forcedScale = 1.0;

    /// <summary>主窗口的十种状态（名称即文件名里的状态段）。</summary>
    static readonly string[] States =
    {
        "unconfigured", "service-down", "engine-stopped", "waiting-peer", "negotiating",
        "protecting", "attention", "maintenance", "standby", "not-taken-over",
    };

    /// <summary>三种显示配置（规格 2/2 §11 #1）：1024×768@100%、1366×768@100%、1280×720 逻辑@150%（取扣掉任务栏后的窗口尺寸）。</summary>
    static readonly (string Name, double Width, double Height)[] Displays =
    {
        ("1024x768-at-100", 1024, 728),
        ("1366x768-at-100", 1366, 728),
        ("1280x720-at-150", 1280, 720),
    };

    static readonly string[] Pages = { "overview", "tasks", "events", "settings" };

    [STAThread]
    static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex) { Log("FATAL " + ex); Flush(); return 2; }
    }

    static int Run(string[] args)
    {
        RepoRoot = FindRepoRoot();
        OutDir = Path.GetFullPath(args.Length > 0 && !args[0].StartsWith("--") ? args[0] : Path.Combine(RepoRoot, ".ai_temp", "ux-shots"));
        CfgDir = Path.Combine(RepoRoot, ".ai_temp", "ux-cfg");
        Directory.CreateDirectory(OutDir);
        Directory.CreateDirectory(CfgDir);
        // 配置目录与操作记录都指到工作区临时目录：不读不写 %ProgramData% 与 %LocalAppData%
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", CfgDir);
        OperationLog.UseDirectory(Path.Combine(CfgDir, "operations"));
        if (File.Exists(Path.Combine(CfgDir, "cluster.json"))) File.Delete(Path.Combine(CfgDir, "cluster.json"));

        var sections = ParseOption(args, "--sections", "main,icons,menus,msgbox,dialogs").Split(',');
        var stateFilter = ParseOption(args, "--states", "all");
        var displayFilter = ParseOption(args, "--displays", "all");
        var pageFilter = ParseOption(args, "--pages", "all");
        _forcedScale = ParseOption(args, "--scale", "1") is { Length: > 0 } scaleText && double.TryParse(scaleText, out var sc) && sc > 0 ? sc : 1.0;

        var watchdog = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMinutes(15));
            Log("WATCHDOG KILL（某个窗口挂起未关闭）");
            Flush();
            Environment.Exit(3);
        }) { IsBackground = true };
        watchdog.Start();

        _rootScale = VisualTreeHelper.GetDpi(new System.Windows.Shapes.Rectangle()).DpiScaleX;
        Log($"repo={RepoRoot}");
        Log($"out={OutDir} 根 DPI={_rootScale:0.###}（1.0 = 100% 不感知进程；1.5 = PerMonitorV2 宿主缩放）" +
            (_forcedScale != 1.0 ? $"，--scale={_forcedScale:0.###}（按该倍率光栅化）" : ""));
        Log($"workarea={SystemParameters.WorkArea} virtual={SystemParameters.VirtualScreenWidth}x{SystemParameters.VirtualScreenHeight}");

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Main 直接调用时没有同步上下文：async void 处理器的 await 延续会跑到线程池再碰界面，与 Application.Run 下的真实宿主不一致
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        // 控制台宿主里 pack URI 走 WebRequest 会失败：从已编译的程序集资源加载两份资源字典
        foreach (var name in new[] { "Styles.xaml", "Icons.xaml" })
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                new Uri($"/HotHA.Gui;component/Themes/{name}", UriKind.Relative)));
        app.DispatcherUnhandledException += (_, e) => { Log("UNHANDLED " + e.Exception); e.Handled = true; };

        foreach (var section in sections)
        {
            var name = section.Trim();
            if (name.Length == 0) continue;
            Run(name, () =>
            {
                switch (name)
                {
                    case "icons": Icons(); break;
                    case "main": MainStates(stateFilter, displayFilter, pageFilter); break;
                    case "menus": Menus(); break;
                    case "msgbox": MsgBoxes(); break;
                    case "dialogs": Dialogs(); break;
                    case "wizard": WizardShots(); break;
                    default: Log($"未知分段：{name}（可选 main / icons / menus / msgbox / dialogs / wizard）"); break;
                }
            });
        }

        if (File.Exists(Path.Combine(CfgDir, "cluster.json"))) File.Delete(Path.Combine(CfgDir, "cluster.json"));
        app.Shutdown();
        Flush();
        return 0;
    }

    static string ParseOption(string[] args, string name, string fallback)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent!;
        return dir?.FullName ?? throw new InvalidOperationException("未找到仓库根（Directory.Build.props）");
    }

    // =====================================================================
    // 基础设施
    // =====================================================================

    static void Log(string s)
    {
        lock (Gate) LogSb.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");
    }

    static void Flush()
    {
        lock (Gate)
        {
            var effective = Math.Max(_rootScale, _forcedScale);
            var suffix = Math.Abs(effective - 1.0) > 0.001 ? $"-x{effective:0.###}" : "";
            File.WriteAllText(Path.Combine(OutDir, "_log" + suffix + ".txt"), LogSb.ToString());
            File.WriteAllText(Path.Combine(OutDir, "manifest" + suffix + ".txt"), Manifest.ToString());
        }
    }

    static void Run(string name, Action a)
    {
        Log($"=== {name} ===");
        try { a(); }
        catch (Exception ex) { Log($"FAIL section {name}: {Unwrap(ex)}"); }
        Flush();
    }

    static void Try(string name, Action a)
    {
        try { a(); }
        catch (Exception ex) { Log($"FAIL {name}: {Unwrap(ex)}"); }
        Flush();
    }

    static Exception Unwrap(Exception e) => e is TargetInvocationException t && t.InnerException is not null ? t.InnerException : e;

    /// <summary>排空 Dispatcher 队列到 ContextIdle（布局 / 绑定 / Loaded 都在其之前）。</summary>
    static void Drain() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));

    /// <summary>在嵌套帧里泵指定毫秒（让 async 延续、定时器回调跑完）。</summary>
    static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>在 STA 线程上跑一段异步流程并泵到它结束。</summary>
    static void RunAsync(Func<Task> work)
    {
        var frame = new DispatcherFrame();
        Exception? error = null;
        work().ContinueWith(t =>
        {
            if (t.IsFaulted) error = t.Exception!.GetBaseException();
            frame.Continue = false;
        }, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        if (error is not null) throw error;
    }

    static T F<T>(object o, string n) => (T)(o.GetType().GetField(n, NP)?.GetValue(o) ?? throw new MissingFieldException(o.GetType().Name, n));

    static void Call(object o, string m, params object?[] a)
    {
        try { o.GetType().GetMethod(m, NP | BindingFlags.Public)?.Invoke(o, a); }
        catch (TargetInvocationException e) { throw Unwrap(e); }
    }

    static IEnumerable<T> Descendants<T>(DependencyObject d) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var g in Descendants<T>(c)) yield return g;
        }
    }

    // ---------------- 渲染 ----------------

    static void SaveBitmap(BitmapSource bmp, string name, string desc)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(OutDir, name + ".png"));
        enc.Save(fs);
        var line = $"{name}.png\t{bmp.PixelWidth}x{bmp.PixelHeight}\t{desc}";
        Manifest.AppendLine(line);
        Log("OK   " + line);
    }

    /// <summary>按窗口根视觉的实际 DPI 渲染（100% 档 = 1.0；150% 档 = 宿主缩放，物理像素随之放大）。</summary>
    static void Shot(FrameworkElement el, string name, string desc)
    {
        Drain();
        Pump(250);
        Drain();
        if (!(el.ActualWidth > 1)) throw new InvalidOperationException("ActualWidth=0（未布局）：" + name);
        var visual = VisualTreeHelper.GetDpi(el).DpiScaleX;
        var s = Math.Max(visual, _forcedScale);
        var pw = Math.Max(1, (int)Math.Ceiling(el.ActualWidth * s));
        var ph = Math.Max(1, (int)Math.Ceiling(el.ActualHeight * s));
        var rtb = new RenderTargetBitmap(pw, ph, 96 * s, 96 * s, PixelFormats.Pbgra32);
        rtb.Render(el);
        var title = el is Window w ? w.Title : Window.GetWindow(el)?.Title;
        SaveBitmap(rtb, name, (string.IsNullOrEmpty(title) ? "" : $"[{title}] ") + desc +
            (Math.Abs(s - 1.0) > 0.001 ? $"（{s:0.##}x：逻辑 {el.ActualWidth:0}x{el.ActualHeight:0}，物理 {pw}x{ph}{(Math.Abs(visual - s) > 0.001 ? "，--scale 光栅化" : "")}）" : ""));
    }

    static void Show(Window w)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -20000;
        w.Top = -20000;
        w.ShowInTaskbar = false;
        w.ShowActivated = false;
        w.Show();
        Drain();
        Pump(200);
    }

    /// <summary>弹出面板（菜单 / 右键菜单）单独渲染：PopupRoot 在 .NET 版 WPF 里非公开类型，按类型名找当前仍打开的那个。</summary>
    static void ShotOpenPopup(string name, string desc)
    {
        Pump(350);
        foreach (PresentationSource source in PresentationSource.CurrentSources)
        {
            if (source.RootVisual is not FrameworkElement fe || fe.GetType().Name != "PopupRoot" || !(fe.ActualWidth > 1)) continue;
            if (fe is not Visual v) continue;
            var s = Math.Max(_rootScale, _forcedScale);
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(fe.ActualWidth * s), (int)Math.Ceiling(fe.ActualHeight * s), 96 * s, 96 * s, PixelFormats.Pbgra32);
            rtb.Render(v);
            SaveBitmap(rtb, name, desc);
            return;
        }
        Log($"OBS 没有打开的弹出面板：{name}");
    }

    /// <summary>把菜单摆到屏幕外打开、截图、关闭；顺带记下每一项的可用性，便于核对门控。</summary>
    static void OpenOffScreen(ContextMenu menu, string name, string desc)
    {
        menu.Placement = PlacementMode.Absolute;
        menu.HorizontalOffset = -19000;
        menu.VerticalOffset = -19000;
        menu.IsOpen = true;
        try
        {
            ShotOpenPopup(name, desc);
            foreach (var item in menu.Items.OfType<MenuItem>())
                Log($"OBS 菜单项「{item.Header}」可用={item.IsEnabled} 提示={item.ToolTip}");
        }
        finally
        {
            menu.IsOpen = false;
        }
    }

    /// <summary>关掉当前所有打开的弹出面板（菜单）。</summary>
    static void ClosePopups()
    {
        foreach (var menu in ActiveWindows().SelectMany(w => Descendants<MenuItem>(w)).Where(m => m.IsSubmenuOpen))
            menu.IsSubmenuOpen = false;
        Drain();
        Pump(150);
    }

    static List<Window> ActiveWindows()
    {
        var list = new List<Window>();
        foreach (Window w in Application.Current.Windows) list.Add(w);
        return list;
    }

    // =====================================================================
    // 示例数据（IP 取本机在线网卡，其余为示例值）
    // =====================================================================

    static string SelfIp = "192.168.1.204";
    static string PeerIp = "192.168.1.205";
    static string Vip = "192.168.1.250";
    static string NicName = "以太网";

    /// <summary>示例网卡：优先在线、非虚拟、有线的真实网卡，让节点卡的网卡行落在真实存在的网卡上。</summary>
    static void PickNic()
    {
        try
        {
            var best = NicCache.Capture().Facts.Where(f => f.Up && !f.Virtual).OrderBy(f => f.Adapter).FirstOrDefault();
            if (best is null) return;
            SelfIp = best.Ip;
            NicName = best.Adapter;
            var p = SelfIp.Split('.');
            if (p.Length == 4 && int.TryParse(p[3], out var last))
            {
                p[3] = last >= 254 ? "1" : (last + 1).ToString();
                PeerIp = string.Join(".", p);
            }
            p[3] = "250";
            Vip = string.Join(".", p);
        }
        catch { /* 保持默认示例值 */ }
    }

    static ClusterConfig MakeConfig(bool peer = true, bool jobs = true)
    {
        var cfg = new ClusterConfig
        {
            Name = "ha-cluster",
            Self = new NodeInfo { Name = "HA-A", LocalAddress = SelfIp, PeerAddress = peer ? PeerIp : "", HeartbeatPort = 5390 },
            Peer = new NodeInfo { Name = peer ? "HA-B" : "", PeerAddress = peer ? PeerIp : "", HeartbeatPort = 5390 },
            Heartbeat = new HeartbeatConfig { Port = 5390, WitnessAddress = "192.168.1.1" },
            Vip = new VipConfig { Ip = Vip, PrefixLength = 24, AdapterName = NicName },
            Failback = new FailbackConfig { Policy = "Manual" },
            TransferPort = 5391,
            GuardedServices = new List<string> { "MSSQLSERVER", "W3SVC" },
            SyncJobs = jobs ? new List<SyncJobDefinition>
            {
                new() { Id = "files-biz", Kind = SyncKind.Files, Name = "文件目录同步", Settings = new Dictionary<string, string> { ["sourceDir"] = @"C:\HotHA\data", ["targetDir"] = @"C:\HotHA\data", ["ScanIntervalSec"] = "300" } },
                new() { Id = "mysql-biz", Kind = SyncKind.MySql, Name = "MySQL数据同步", Settings = new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["Port"] = "3306", ["User"] = "repl", ["Password"] = "replpass" } },
                new() { Id = "pg-biz", Kind = SyncKind.PostgreSql, Name = "PostgreSQL数据同步", Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1", ["port"] = "5432", ["slotName"] = "hotha_slot" } },
            } : new(),
        };
        return cfg;
    }

    static SyncJobStatus J(string id, string state, int? lag = null, int? q = null, string? err = null, int agoSec = 2, bool done = true) => new()
    {
        JobId = id, State = state, LagSeconds = lag, QueueDepth = q, LastError = err, InitialSyncDone = done, LastSyncUtc = DateTime.UtcNow.AddSeconds(-agoSec),
    };

    /// <summary>一个任务还没做初始全量同步（链路带「待同步」中间态，R3G-03 的截图数据）。</summary>
    static ClusterStatusSnapshot PendingJobs()
    {
        var snap = Protecting();
        snap.Jobs[0] = J("files-biz", "Idle", null, 0, null, 4, done: false);
        return snap;
    }

    /// <summary>一个任务正在同步（链路带「同步中」中间态，R3G-03 的截图数据）。</summary>
    static ClusterStatusSnapshot SyncingJobs()
    {
        var snap = Protecting();
        snap.Jobs[0] = J("files-biz", "Syncing", null, 12, null, 5);
        return snap;
    }

    static ClusterStatusSnapshot Protecting(bool primary = true, bool peerAlive = true)
    {
        var snap = new ClusterStatusSnapshot
        {
            MyRole = primary ? NodeRole.Primary : NodeRole.Standby,
            MyHealth = NodeHealth.Online,
            PeerAlive = peerAlive,
            PeerLastSeenLocal = DateTime.Now.AddSeconds(-1),
            VipHeld = primary,
            Vip = Vip,
            PeerVipHeld = !primary,
            WitnessReachable = true,
            WitnessAddress = "192.168.1.1",
            EngineRunning = true,
            EngineState = "Primary",
            PeerRole = primary ? NodeRole.Standby : NodeRole.Primary,
            PeerHealth = peerAlive ? NodeHealth.Online : null,
            PeerName = "HA-B",
            SelfName = "HA-A",
            CpuPercent = 23, MemPercent = 47, DiskPercent = 61, DiskFreeGb = 118.4,
            PeerCpuPercent = peerAlive ? 18 : null, PeerMemPercent = peerAlive ? 52 : null, PeerDiskPercent = peerAlive ? 44 : null,
            PeerPacketLoss = peerAlive ? 0.004 : 1.0,
            GuardedServices = new List<GuardedServiceStatusDto> { new("MSSQLSERVER", "SQL Server (MSSQLSERVER)", "Running"), new("W3SVC", "World Wide Web Publishing Service", "Stopped") },
            Jobs = new List<SyncJobStatus>
            {
                J("files-biz", "CaughtUp", null, 0, null, 4),
                J("mysql-biz", "CaughtUp", 0, null, null, 1),
                J("pg-biz", "CaughtUp", 3, null, null, 2),
            },
        };
        return snap;
    }

    static ClusterStatusSnapshot SnapshotOf(string state, out ClusterConfig? cfg, out ServiceFailure? failure)
    {
        cfg = null;
        failure = null;
        switch (state)
        {
            case "unconfigured":
                return new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" };
            case "service-down":
                cfg = MakeConfig();
                failure = ServiceFailure.NotInstalled();
                return null!;
            case "engine-stopped":
                cfg = MakeConfig();
                return new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped", Vip = Vip };
            case "waiting-peer":
                cfg = MakeConfig(peer: false, jobs: false);
                return new ClusterStatusSnapshot
                {
                    EngineRunning = true, EngineState = "PendingPair", MyRole = NodeRole.Unknown, VipHeld = false, Vip = Vip, PeerRole = NodeRole.Unknown, PeerPacketLoss = -1,
                };
            case "negotiating":
                cfg = MakeConfig();
                return new ClusterStatusSnapshot
                {
                    EngineRunning = true, EngineState = "Negotiating", MyRole = NodeRole.Unknown, VipHeld = false, Vip = Vip, PeerAlive = true,
                    PeerRole = NodeRole.Unknown, PeerVipHeld = null, PeerLastSeenLocal = DateTime.Now.AddSeconds(-1), WitnessReachable = true, WitnessAddress = "192.168.1.1",
                };
            case "protecting":
                cfg = MakeConfig();
                return Protecting();
            case "attention":
                cfg = MakeConfig();
                return Attention();
            case "maintenance":
                cfg = MakeConfig();
                return Maintenance();
            case "standby":
                cfg = MakeConfig();
                return Protecting(primary: false);
            case "not-taken-over":
                cfg = MakeConfig();
                return NotTakenOver();
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }
    }

    static ClusterStatusSnapshot Attention()
    {
        var snap = Protecting();
        snap.MyHealth = NodeHealth.Degraded;
        snap.WitnessReachable = false;
        snap.Jobs.Clear();
        snap.Jobs.Add(J("files-biz", "Syncing", null, 12, null, 5, done: true));
        snap.Jobs.Add(J("mysql-biz", "Error", null, null, "复制线程异常停止：无法在表 appdb.orders 上执行写入事件（从库 SQL 线程已停止）。", 1860));
        snap.Jobs.Add(J("pg-biz", "CaughtUp", 47, 3, null, 47));
        return snap;
    }

    static ClusterStatusSnapshot Maintenance()
    {
        var snap = Protecting(primary: false);
        snap.InMaintenance = true;
        snap.InMaintenanceUntilLocal = DateTime.Now.AddMinutes(57);
        return snap;
    }

    static ClusterStatusSnapshot NotTakenOver()
    {
        var snap = Protecting(primary: false, peerAlive: false);
        snap.PeerLastSeenLocal = DateTime.Now.AddMinutes(-3);
        snap.TakeoverBlockedReason = "副本滞后 47 秒，超过接管前允许的数据滞后上限 30 秒";
        return snap;
    }

    static List<EventLineDto> _sampleEvents = new();

    /// <summary>示例事件在一个状态的生命周期内保持不变：每轮轮询重拉的是同一批（时间戳变了会被当成新事件堆积）。</summary>
    static List<EventLineDto> SampleEvents() => _sampleEvents;

    static void FreshSampleEvents(bool withWarning = true)
    {
        var t = DateTime.Now;
        _sampleEvents = new();
        if (withWarning)
            _sampleEvents.Add(new EventLineDto(t.AddSeconds(-8), "WARN", "MySQL数据同步 同步中断，30 秒后自动重试"));
        _sampleEvents.AddRange(new[]
        {
            new EventLineDto(t.AddSeconds(-62), "INFO", "文件目录同步 已同步 3 个文件"),
            new(t.AddSeconds(-125), "INFO", "PostgreSQL数据同步 流复制正常，延迟 3 秒"),
            new EventLineDto(t.AddSeconds(-640), "INFO", "心跳正常：对端 192.168.1.205 在线，丢包 0.0%"),
            new EventLineDto(t.AddSeconds(-1500), "INFO", "已启动集群引擎"),
        });
    }

    // =====================================================================
    // 分段：图标表
    // =====================================================================

    static void Icons()
    {
        Try("icons", () =>
        {
            var dict = (ResourceDictionary)Application.LoadComponent(new Uri("/HotHA.Gui;component/Themes/Icons.xaml", UriKind.Relative));
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var key in dict.Keys.OfType<string>().OrderBy(k => k))
            {
                if (dict[key] is not Geometry geo) continue;
                var cell = new StackPanel { Margin = new Thickness(12), Orientation = Orientation.Vertical };
                cell.Children.Add(new Icon { Data = geo, Width = 32, Height = 32, Stroke = Brushes.Black });
                cell.Children.Add(new Icon { Data = geo, Width = 16, Height = 16, Stroke = Brushes.Black, Margin = new Thickness(0, 4, 0, 0) });
                cell.Children.Add(new TextBlock { Text = key, FontSize = 11, Foreground = Brushes.DimGray });
                panel.Children.Add(cell);
            }
            var win = new Window { Width = 1100, Height = 560, Content = new ScrollViewer { Content = panel }, Title = "图标表", Background = Brushes.White };
            Show(win);
            Shot(win, "icons-sheet", "Icons.xaml 全部矢量图标（32px 与 16px 两档）");
            win.Close();
            Drain();

            // 状态图标与徽标
            var grid = new WrapPanel();
            foreach (StatusTone tone in Enum.GetValues<StatusTone>())
            foreach (StatusGlyph glyph in Enum.GetValues<StatusGlyph>())
            {
                var cell = new StackPanel { Margin = new Thickness(10), Orientation = Orientation.Horizontal };
                cell.Children.Add(new StatusIcon { Tone = tone, Glyph = glyph, Diameter = 32, Margin = new Thickness(0, 0, 8, 0) });
                cell.Children.Add(new StatusIcon { Tone = tone, Glyph = glyph, Diameter = 16, Margin = new Thickness(0, 0, 8, 0) });
                cell.Children.Add(new StatusBadge { Tone = tone, Glyph = glyph, Text = tone.ToString() });
                grid.Children.Add(cell);
            }
            var win2 = new Window { Width = 1100, Height = 520, Content = grid, Title = "状态图标与徽标", Background = Brushes.White };
            Show(win2);
            Shot(win2, "icons-status", "状态色调 × 符号（32 / 16 徽标）");
            win2.Close();
            Drain();
        });
    }

    // =====================================================================
    // 分段：主窗口各状态 × 三种显示配置 × 四个页面
    // =====================================================================

    static void MainStates(string stateFilter, string displayFilter, string pageFilter)
    {
        var states = stateFilter == "all" ? States : stateFilter.Split(',');
        var displays = displayFilter == "all" ? Displays : Displays.Where(d => displayFilter.Split(',').Any(f => d.Name.Contains(f))).ToArray();
        var pages = pageFilter == "all" ? Pages : pageFilter.Split(',');
        PickNic();
        Log($"示例网卡 {NicName}/{SelfIp}，对端 {PeerIp}，虚拟 IP {Vip}");

        foreach (var state in states)
        {
            Try("main-" + state, () =>
            {
                if (File.Exists(Path.Combine(CfgDir, "cluster.json"))) File.Delete(Path.Combine(CfgDir, "cluster.json"));
                var snap = SnapshotOf(state, out var cfg, out var failure);
                if (cfg is not null) ConfigStore.Save(cfg);
                FreshSampleEvents(withWarning: state is "attention" or "not-taken-over");
                var service = new FakeService
                {
                    Status = snap is null
                        ? Fail<ClusterStatusSnapshot>(new PipeFailure(PipeFailureKind.Unreachable, "", "", failure))
                        : PipeResult<ClusterStatusSnapshot>.Success(snap),
                };
                var win = new MainWindow(service) { SuppressAutoStart = true, PersistPlacement = false };
                Show(win);
                RunAsync(() => win.RefreshNowAsync());
                Pump(200);
                RunAsync(() => win.RefreshNowAsync());

                foreach (var display in displays)
                foreach (var page in pages)
                {
                    win.Navigate(PageOf(page));
                    win.Width = display.Width;
                    win.Height = display.Height;
                    Drain();
                    Pump(200);
                    Drain();
                    Shot(win, $"main-{state}-{display.Name}-{page}", $"主窗口 / {state} / {page} / {display.Name}");
                    Log($"OBS 滚动区横向可滚动量：{string.Join(",", Descendants<ScrollViewer>(win).Select(s => s.ScrollableWidth.ToString("0")))}");
                }
                win.Close();
                Drain();
            });
        }
    }

    static PageKind PageOf(string page) => page switch
    {
        "tasks" => PageKind.Tasks,
        "events" => PageKind.Events,
        "settings" => PageKind.Settings,
        _ => PageKind.Overview,
    };

    /// <summary>假的管道通道：按设定的快照应答，记录事件取示例数据；不连接真实服务。</summary>
    sealed class FakeService : IControlService
    {
        public PipeResult<ClusterStatusSnapshot> Status { get; set; } = PipeResult<ClusterStatusSnapshot>.Fail(
            new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()));

        public Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(Status);

        public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default) =>
            Task.FromResult(Status.Ok ? PipeResult<IReadOnlyList<EventLineDto>>.Success(SampleEvents()) : Fail<IReadOnlyList<EventLineDto>>(Status.Failure!));

        public Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default) =>
            Task.FromResult(Status.Ok
                ? PipeResult<ResourceStatsDto>.Success(new ResourceStatsDto { UptimeSec = 3 * 86400 + 2 * 3600 + 14 * 60, AgentMemMb = 86 })
                : Fail<ResourceStatsDto>(Status.Failure!));

        public Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<ClusterConfig?>.Success(null));

        public Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default) =>
            Task.FromResult(PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { ProvidersReloadedOnly = true }));

        public Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default) =>
            Task.FromResult(PipeResult<bool>.Success(true));

        public Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default) =>
            Task.FromResult(PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
            {
                new("UDP", 5390, true, "", false), new("TCP", 5391, true, "HotHA", true),
            }));

        public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) =>
            Task.FromResult(PipeResult<DbTestResult>.Success(new DbTestResult(true, true, "连接成功（版本 8.0.46）", "8.0.46")));

        public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default) =>
            Task.FromResult(PipeResult<IReadOnlyList<DbInstanceRow>>.Success(new List<DbInstanceRow>
            {
                new("mysql", "MySQL80", 3306, "8.0.46", "服务名"),
            }));

        public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<string>.Success("KB7Q2M9D"));

        public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<string>.Success("diag.zip"));

        public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default) => Task.FromResult(PipeResult<int>.Success(0));
    }

    static PipeResult<T> Fail<T>(PipeFailure failure) => PipeResult<T>.Fail(failure);

    // =====================================================================
    // 分段：菜单
    // =====================================================================

    static void Menus()
    {
        Try("menus", () =>
        {
            PickNic();
            var cfg = MakeConfig();
            ConfigStore.Save(cfg);
            var win = new MainWindow(new FakeService { Status = PipeResult<ClusterStatusSnapshot>.Success(Protecting()) })
            {
                SuppressAutoStart = true,
                PersistPlacement = false,
            };
            FreshSampleEvents(withWarning: false);   // 保护中不该带着告警事件
            Show(win);
            win.Width = Displays[1].Width;
            win.Height = Displays[1].Height;
            RunAsync(() => win.RefreshNowAsync());
            Pump(200);

            // 「更多」下拉：窗口在屏幕外，弹出面板按绝对坐标摆到屏幕外再截（面板单独渲染）
            var more = F<DropDownButton>(win, "MoreButton");
            more.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            OpenOffScreen(more.Menu!, "menu-more", "导航栏底部「更多」下拉");
            ClosePopups();

            // 「切换 ▾」箭头的菜单
            var arrow = F<DropDownButton>(win, "_btnSwitchArrow");
            arrow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            OpenOffScreen(arrow.Menu!, "menu-switch-arrow", "命令栏「切换 ▾」箭头菜单（主节点视角：强制接管置灰并带原因）");
            ClosePopups();

            // 任务行右键：切到同步任务页并选中一行
            win.Navigate(PageKind.Tasks);
            Drain();
            Pump(200);
            var tasks = F<TasksPage>(win, "_tasks");
            Call(tasks, "SelectJob", "mysql-biz");
            Drain();
            Pump(200);
            // 选中一个出错的任务：详情面板（状态 / 延迟 / 队列 / 最后同步 / 最后错误 / 参数 / 操作）
            Call(tasks, "SelectJob", "mysql-biz");
            Drain();
            Pump(250);
            var list = F<ListBox>(tasks, "TaskList");
            Shot(win, "main-protecting-1366x768-at-100-tasks-selected", "主窗口 / protecting / 同步任务 / 选中任务后的详情面板");
            OpenOffScreen(list.ContextMenu!, "menu-task-row", "任务行右键菜单");
            Pump(150);

            // 本机节点卡右键
            win.Navigate(PageKind.Overview);
            Drain();
            Pump(200);
            var overview = F<OverviewPage>(win, "_overview");
            OpenOffScreen(overview.SelfCard.ContextMenu!, "menu-node-card", "本机节点卡右键菜单");

            // 节点详情展开后的概览
            overview.SelfCard.ShowDetails(true);
            overview.PeerCard.ShowDetails(true);
            Drain();
            Pump(200);
            Shot(win, "main-protecting-1366x768-at-100-overview-details", "主窗口 / protecting / 概览 / 两张节点卡的「详情」展开");
            win.Close();
            Drain();
        });
    }

    // =====================================================================
    // 分段：消息框
    // =====================================================================

    static void MsgBoxes()
    {
        Try("msgbox", () =>
        {
            One(() => new MessageBoxExWindow(MsgBoxOptions.Notice("备份配置", "配置已备份。", "文件保存在桌面。", null, MsgBoxTone.Info)), "msgbox-info", "信息：单「知道了」");
            One(() => new MessageBoxExWindow(MsgBoxOptions.Notice("接管", "接管指令已执行。", null, null, MsgBoxTone.Success)), "msgbox-success", "成功");
            One(() => new MessageBoxExWindow(MsgBoxOptions.Warning("切换", "确定要切换到另一台服务器吗？",
                "虚拟 IP 192.168.1.250 会转到 HA-B。业务会中断 3 到 10 秒。切换前会先校验两端数据是否一致。", "切换")), "msgbox-warning-confirm", "警告确认：取消 | 切换");
            One(() => new MessageBoxExWindow(MsgBoxOptions.Failure("保存配置", "配置没有保存：服务没有接受这次修改。", "虚拟 IP 必须和心跳地址在同一个网段。", "Vip.Ip：必须与本机心跳地址同网段")), "msgbox-error", "错误：关闭 + 详细信息");
            One(() => new MessageBoxExWindow(MsgBoxOptions.Failure("连接服务", "无法连接本机 HotHA 服务：等待 15 秒没有收到回应。", "操作可能仍在后台进行，请稍后查看状态，不要重复操作。", null, offerRetry: true)), "msgbox-error-retry", "错误：关闭 | 重试");
            One(() => new MessageBoxExWindow(new DangerConfirm("强制接管", "另一台服务器最后一次心跳是 10:28:02（3 分钟前）。确认它已经关机后，才继续。", "强制接管", "仍要强制接管")
            {
                Consequences = new[] { "虚拟 IP 192.168.1.250 立即转到本机，本机成为主节点", "跳过数据检查：本机数据可能落后于另一台服务器", "如果另一台服务器其实还在运行，两端会同时对外服务，数据可能损坏" },
                Irreversible = "由此造成的数据混乱无法自动恢复。",
            }), "msgbox-danger", "危险确认：勾选 + 键入确认词");
            One(() => new MessageBoxExWindow(new DangerConfirm("完全重新同步", "用「文件目录同步」在本机的数据覆盖另一台服务器，确定继续吗？", "重新同步", "仍要重新同步")
            {
                Consequences = new[] { "另一台服务器上「文件目录同步」的目录会被本机数据全部替换", "另一台服务器上多出来的或更新的数据会丢失", "数据量大时需要较长时间，期间以本机数据为准" },
                Irreversible = "被覆盖的数据无法恢复。",
                Detail = "job.resync files-biz",
            }), "msgbox-danger-resync", "危险确认（完全重新同步）");
            One(() => new MessageBoxExWindow(MsgBoxOptions.Notice("清除配置",
                "确定要清除本机的全部集群配置吗？此操作会立即停止集群引擎并释放虚拟地址，同时清空本机的节点信息、心跳网络参数、虚拟地址绑定、全部同步任务与受控服务列表，清除之后必须重新运行配置向导才能再次保护业务，已经同步的业务数据不会受到影响。",
                null, null, MsgBoxTone.Warning)), "msgbox-long-80", "80 个汉字的单句：必须完整折行");
            Drain();
        });

        static void One(Func<MessageBoxExWindow> factory, string name, string desc)
        {
            var win = factory();
            Show(win);
            Shot(win, name, desc);
            win.Close();
            Drain();
        }
    }

    // =====================================================================
    // 分段：对话框与设置页各分组（全局样式或对话框改动后的回归：逐个出图，确认没有打开即崩、没有控件被裁）
    // =====================================================================

    static void Dialogs()
    {
        Try("dialogs", () =>
        {
            PickNic();
            var cfg = MakeConfig();
            ConfigStore.Save(cfg);
            var live = new FakeService { Status = PipeResult<ClusterStatusSnapshot>.Success(Protecting()) };
            var owner = new MainWindow(live) { SuppressAutoStart = true, PersistPlacement = false };
            owner.Width = Displays[1].Width;
            owner.Height = Displays[1].Height;
            Show(owner);   // 多数对话框设了属主才能居中
            RunAsync(() => owner.RefreshNowAsync());   // 配置与状态各读一轮，设置页的表单才有内容

            void ShotDialog(Window dlg, string name, string desc, int pumpMs = 500)
            {
                dlg.WindowStartupLocation = WindowStartupLocation.Manual;
                if (double.IsNaN(dlg.Left)) dlg.Left = -20000;
                if (double.IsNaN(dlg.Top)) dlg.Top = -20000;
                dlg.ShowInTaskbar = false;
                dlg.Show();
                Drain();
                Pump(pumpMs);
                Shot(dlg, name, desc);
                dlg.Close();
                Drain();
                Pump(100);
            }

            void Safe(string name, string desc, Func<Window> factory, int pumpMs = 500) =>
                Try(name, () => ShotDialog(factory(), name, desc, pumpMs));

            // 设置页各分组（规格 2/2 §5.2）：表单是设置页上的 UserControl，选中分组后截主窗口
            var settings = (SettingsPage)typeof(MainWindow).GetField("_settings", NP)!.GetValue(owner)!;
            owner.Navigate(PageKind.Settings);
            foreach (var (id, title) in new[]
                     {
                         ("network", "心跳与网络"), ("witness", "仲裁见证"), ("vip", "虚拟 IP"), ("failback", "回切策略"),
                         ("services", "受控服务"), ("schedule", "同步限速与调度"), ("alert", "告警通知"), ("console", "控制台"),
                         ("backup", "备份与危险操作"),
                     })
            {
                settings.SelectGroup(id);
                Drain();
                Pump(400);
                Shot(owner, "dlg-settings-" + id, "设置页 / " + title);
            }
            owner.Navigate(PageKind.Overview);

            // R3G-03：链路带中间态——待同步 / 同步中黄色，只有全部追平才绿
            live.Status = PipeResult<ClusterStatusSnapshot>.Success(PendingJobs());
            RunAsync(() => owner.RefreshNowAsync());
            Shot(owner, "main-linkband-pending", "概览 / 链路带：任务待同步（黄色中间态，不再显示绿色「数据已同步」）");
            live.Status = PipeResult<ClusterStatusSnapshot>.Success(SyncingJobs());
            RunAsync(() => owner.RefreshNowAsync());
            Shot(owner, "main-linkband-syncing", "概览 / 链路带：任务同步中（黄色中间态）");
            live.Status = PipeResult<ClusterStatusSnapshot>.Success(Protecting());
            RunAsync(() => owner.RefreshNowAsync());

            Safe("dlg-task-editor-create", "添加同步任务（默认：文件目录）", () => new TaskEditorDialog { Owner = owner });
            Safe("dlg-task-editor-mysql", "添加同步任务（MySQL）", () => new TaskEditorDialog(new SyncJobPrefill(SyncKind.MySql, "127.0.0.1", "3306")) { Owner = owner });
            Safe("dlg-task-editor-edit", "编辑同步任务（MySQL，名称只读）", () =>
            {
                var edit = TaskEditorDialog.ForModify(cfg.SyncJobs[1], cfg.SyncJobs.Select(j => j.Name ?? "").ToList());
                edit.Owner = owner;
                return edit;
            });
            Safe("dlg-task-editor-view", "查看同步任务", () =>
            {
                var view = TaskEditorDialog.ForView(cfg.SyncJobs[1]);
                view.Owner = owner;
                return view;
            });
            // R3G-09：1366×768@150% 的逻辑工作区（约 911×480）：最小高度压进工作区、内容区滚动、按钮可达
            Safe("dlg-task-editor-lowwork", "添加同步任务（911×480 工作区：内容区滚动、按钮可达）", () =>
            {
                var dlg = new TaskEditorDialog { Owner = owner };
                DialogSizing.Fit(dlg, 911, 520);
                return dlg;
            });
            Safe("dlg-maintenance", "进入维护模式（时长）", () => new MaintenanceDialog { Owner = owner });
            Safe("dlg-backup", "备份配置", () => new BackupConfigDialog { Owner = owner });
            Safe("dlg-restore", "恢复配置（未选文件）", () => new RestoreConfigDialog(owner) { Owner = owner });
            // 选好一份有效备份后的摘要与警告条：备份文件就是不含集群密钥的配置文件
            var backupPath = Path.Combine(CfgDir, "HotHA-backup-sample.json");
            ConfigStore.Save(cfg, backupPath);
            Safe("dlg-restore-file", "恢复配置（已选有效备份）", () =>
            {
                var restore = new RestoreConfigDialog(owner) { Owner = owner };
                if (restore.FindName("TbPath") is TextBox path) path.Text = backupPath;   // 路径变化后停顿片刻才读文件
                return restore;
            }, pumpMs: 2000);
            Safe("dlg-select-service", "选择服务", () => new SelectServiceDialog(cfg.GuardedServices) { Owner = owner }, pumpMs: 2500);
            // 以本机数据为准：前置条件自动检查要取一次状态，给「备节点、对端失联、未被隔离」的快照
            var standbyPeerDead = PipeResult<ClusterStatusSnapshot>.Success(NotTakenOver());
            Safe("dlg-elect-source", "以本机数据为准（备节点、对端失联）", () =>
                new ElectSourceDialog(() => Task.FromResult(standbyPeerDead), cfg) { Owner = owner });
            Safe("dlg-pair-code", "出示配对码窗口", () => new PairCodeDialog(live) { Owner = owner, LocalIp = SelfIp }, pumpMs: 2500);
            Safe("dlg-help", "帮助", () => new HelpWindow { Owner = owner });
            Safe("dlg-log-viewer", "日志查看器（服务在线）", () => new LogViewerWindow(live, 2) { Owner = owner }, pumpMs: 2500);
            Safe("dlg-resource-monitor", "资源监控（服务在线）", () => new ResourceMonitorWindow(live) { Owner = owner }, pumpMs: 2500);
            // 服务未运行的真实路径：空状态说明
            var down = new FakeService
            {
                Status = PipeResult<ClusterStatusSnapshot>.Fail(
                    new PipeFailure(PipeFailureKind.Unreachable, "无法连接本机 HotHA 服务", null, ServiceFailure.NotInstalled())),
            };
            Safe("dlg-log-viewer-down", "日志查看器（服务未运行）", () => new LogViewerWindow(down, 2) { Owner = owner }, pumpMs: 2500);
            Safe("dlg-resource-monitor-down", "资源监控（服务未运行）", () => new ResourceMonitorWindow(down) { Owner = owner }, pumpMs: 2500);

            // 配置向导各步的图在 wizard 分段出（WizardShots.cs）
            owner.Close();
            Drain();
        });
    }
}
