using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 假的管道通道：按测试的设定返回状态 / 事件 / 保存结果，并记下每一次调用。
/// 主窗口的全部管道访问都经 IControlService，测试因此不碰本机真实管道，也不改宿主机任何状态。
/// </summary>
internal sealed class FakeControlService : IControlService
{
    public PipeResult<ClusterStatusSnapshot> Status { get; set; } =
        PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()));

    public PipeResult<IReadOnlyList<EventLineDto>> Events { get; set; } =
        PipeResult<IReadOnlyList<EventLineDto>>.Success(new List<EventLineDto>());

    public PipeResult<ResourceStatsDto> Stats { get; set; } =
        PipeResult<ResourceStatsDto>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()));

    /// <summary>保存配置的应答；null = 服务连不上。</summary>
    public Func<ClusterConfig, long?, PipeResult<ConfigSaveResultDto?>>? OnSave { get; set; }

    /// <summary>写操作的应答；null = 一律拒绝。</summary>
    public Func<string, ControlRequest, PipeResult<bool>>? OnRun { get; set; }

    /// <summary>每次调用的额外延迟（模拟慢服务，验证单飞与超时文案）。</summary>
    public int LatencyMs { get; set; }

    public PipeResult<ClusterConfig?> ConfigGet { get; set; } = PipeResult<ClusterConfig?>.Success(null);

    public PipeResult<IReadOnlyList<PortProbeRow>> Ports { get; set; } =
        PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>());

    public PipeResult<IReadOnlyList<DbInstanceRow>> Scan { get; set; } =
        PipeResult<IReadOnlyList<DbInstanceRow>>.Success(new List<DbInstanceRow>());

    private readonly List<(string Op, ControlRequest? Request)> _calls = new();
    private readonly object _gate = new();

    /// <summary>全部调用（op 名 + 请求）。</summary>
    public IReadOnlyList<(string Op, ControlRequest? Request)> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    private void Record(string op, ControlRequest? req)
    {
        lock (_gate) _calls.Add((op, req));
    }

    public IEnumerable<ControlRequest> RequestsOf(string op) => Calls.Where(c => c.Op == op).Select(c => c.Request!);

    public int CountOf(string op) => Calls.Count(c => c.Op == op);

    private async Task Delay()
    {
        if (LatencyMs > 0) await Task.Delay(LatencyMs);
    }

    public async Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default)
    {
        Record(Ops.Status, null);
        await Delay();
        return Status;
    }

    public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default)
    {
        Record(Ops.Logs, new ControlRequest { Op = Ops.Logs, Tail = tail });
        return Task.FromResult(Events);
    }

    public async Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default)
    {
        Record(Ops.Stats, null);
        await Delay();
        return Stats;
    }

    public async Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default)
    {
        Record(Ops.ConfigGet, null);
        await Delay();
        return ConfigGet;
    }

    public async Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default)
    {
        var req = new ControlRequest { Op = Ops.ConfigSave, Config = cfg, BaseRevision = baseRevision };
        Record(Ops.ConfigSave, req);
        await Delay();
        return OnSave?.Invoke(cfg, baseRevision) ?? PipeResult<ConfigSaveResultDto?>.Fail(
            new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
    }

    public async Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default)
    {
        var req = new ControlRequest { Op = op };
        fill?.Invoke(req);
        Record(op, req);
        await Delay();
        return OnRun?.Invoke(op, req) ?? PipeResult<bool>.Fail(new PipeFailure(PipeFailureKind.Rejected, "测试里没有为这个操作设定应答", null));
    }

    public Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default)
    {
        Record(Ops.ProbePorts, null);
        return Task.FromResult(Ports);
    }

    public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) =>
        Task.FromResult(PipeResult<DbTestResult>.Success(new DbTestResult(false, false, "测试里没有为连接测试设定应答", null)));

    public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default)
    {
        Record(Ops.ProbeDb, null);
        return Task.FromResult(Scan);
    }

    public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) =>
        Task.FromResult(PipeResult<string>.Success("ABCD1234"));

    public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) =>
        Task.FromResult(PipeResult<string>.Success("diag.zip"));

    public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default) =>
        Task.FromResult(PipeResult<int>.Success(0));
}

/// <summary>一个测试场景：隔离的配置目录与操作记录目录 + 假通道 + 主窗口 + 拦截全部消息框（测试里永不弹模态框）。</summary>
internal sealed class Scenario : IDisposable
{
    public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "hotha-gui-a-" + Guid.NewGuid().ToString("N")[..8]);
    public FakeControlService Service { get; } = new();
    public MainWindow Window { get; }
    private readonly string? _oldCfgDir;

    /// <summary>场景期间出现、又没有被测试自己的 <see cref="Answered"/> 接手的消息框（按「取消」回答并记录）。</summary>
    public List<MsgBoxOptions> UnexpectedBoxes { get; } = new();

    public List<DangerConfirm> UnexpectedDangers { get; } = new();

    public Scenario(Func<MainWindow, MainWindow>? configure = null)
    {
        Directory.CreateDirectory(ConfigDir);
        _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", ConfigDir);
        OperationLog.UseDirectory(Path.Combine(ConfigDir, "operations"));
        MessageBoxEx.AutoAnswer = options => { UnexpectedBoxes.Add(options); return false; };
        MessageBoxEx.AutoAnswerDanger = danger => { UnexpectedDangers.Add(danger); return false; };
        try
        {
            Window = StaContext.Invoke(() =>
            {
                var window = new MainWindow(Service) { PersistPlacement = false, SuppressAutoStart = true, RethrowRefreshErrors = true };
                return configure?.Invoke(window) ?? window;
            });
        }
        catch
        {
            RestoreGlobals();
            throw;
        }
    }

    /// <summary>写一份集群配置并让服务层回到在线：下一步刷新后界面就是已配置状态。</summary>
    public ClusterConfig WriteConfig(ClusterConfig cfg)
    {
        ConfigStore.Save(cfg);
        return cfg;
    }

    public void Dispose()
    {
        StaContext.Invoke(() =>
        {
            try { Window.Close(); } catch { /* 已关闭 */ }
            StaContext.Pump();
        });
        RestoreGlobals();
        try { Directory.Delete(ConfigDir, true); } catch { /* 尽力清理 */ }
    }

    private void RestoreGlobals()
    {
        MessageBoxEx.AutoAnswer = null;
        MessageBoxEx.AutoAnswerDanger = null;
        OperationLog.UseDirectory(null);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldCfgDir);
    }

    /// <summary>排错用：控制台本地事件与操作记录的快照（放进断言消息里）。</summary>
    public string Dump() => string.Join(" | ", GuiLocalLog.Snapshot().Select(l => $"[{l.Level}]{l.Message}")
        .Concat(OperationLog.Snapshot().Select(r => $"[操作]{r.Action}:{r.Detail}")));
}

/// <summary>测试用的示例数据：状态快照、事件行，取值与规格线框图同构。</summary>
internal static class Samples
{
    public const string SelfIp = "192.168.1.204";
    public const string PeerIp = "192.168.1.205";
    public const string Vip = "192.168.1.250";

    public static ClusterConfig Config(bool peer = true, bool jobs = true) => new()
    {
        Name = "ha-cluster",
        Self = new NodeInfo { Name = "HA-A", LocalAddress = SelfIp, PeerAddress = peer ? PeerIp : "", HeartbeatPort = 5390 },
        Peer = new NodeInfo { Name = peer ? "HA-B" : "", PeerAddress = peer ? PeerIp : "", HeartbeatPort = 5390 },
        Heartbeat = new HeartbeatConfig { Port = 5390, WitnessAddress = "192.168.1.1" },
        Vip = new VipConfig { Ip = Vip, PrefixLength = 24, AdapterName = "不存在的网卡" },
        TransferPort = 5391,
        GuardedServices = new List<string> { "MSSQLSERVER", "W3SVC" },
        SyncJobs = jobs ? new List<SyncJobDefinition>
        {
            new() { Id = "files-biz", Kind = SyncKind.Files, Name = "文件目录同步", Settings = new Dictionary<string, string> { ["sourceDir"] = @"C:\HotHA\data", ["targetDir"] = @"C:\HotHA\data" } },
            new() { Id = "mysql-biz", Kind = SyncKind.MySql, Name = "MySQL数据同步", Settings = new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["Port"] = "3306", ["User"] = "repl", ["Password"] = "replpass" } },
            new() { Id = "pg-biz", Kind = SyncKind.PostgreSql, Name = "PostgreSQL数据同步", Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1", ["port"] = "5432" } },
        } : new(),
    };

    /// <summary>保护中（本机主节点，对端在线，任务已追平）。</summary>
    public static ClusterStatusSnapshot Protecting(bool primary = true, bool peerAlive = true, string engineState = "Primary")
    {
        return new ClusterStatusSnapshot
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
            EngineState = engineState,
            PeerRole = primary ? NodeRole.Standby : NodeRole.Primary,
            PeerHealth = peerAlive ? NodeHealth.Online : null,
            PeerName = "HA-B",
            SelfName = "HA-A",
            CpuPercent = 23, MemPercent = 47, DiskPercent = 61, DiskFreeGb = 118.4,
            PeerCpuPercent = peerAlive ? 18 : null, PeerMemPercent = peerAlive ? 52 : null, PeerDiskPercent = peerAlive ? 44 : null,
            PeerPacketLoss = peerAlive ? 0.004 : 1.0,
            Jobs = new List<SyncJobStatus>
            {
                new() { JobId = "files-biz", State = "CaughtUp", InitialSyncDone = true, QueueDepth = 0, LastSyncUtc = DateTime.UtcNow.AddSeconds(-4) },
                new() { JobId = "mysql-biz", State = "CaughtUp", LagSeconds = 0, InitialSyncDone = true, LastSyncUtc = DateTime.UtcNow.AddSeconds(-1) },
                new() { JobId = "pg-biz", State = "CaughtUp", LagSeconds = 3, InitialSyncDone = true, LastSyncUtc = DateTime.UtcNow.AddSeconds(-2) },
            },
        };
    }

    public static ClusterStatusSnapshot Attention()
    {
        var snap = Protecting();
        snap.MyHealth = NodeHealth.Degraded;
        snap.WitnessReachable = false;
        snap.Jobs.RemoveAll(j => j.JobId == "mysql-biz");
        snap.Jobs.Add(new SyncJobStatus
        {
            JobId = "mysql-biz", State = "Error", InitialSyncDone = true,
            LastError = "复制线程异常停止：无法在表 appdb.orders 上执行写入事件。",
        });
        return snap;
    }

    public static EventLineDto[] Events() => new[]
    {
        new EventLineDto(DateTime.Now.AddSeconds(-6), "INFO", "心跳正常：对端 192.168.1.205 在线，丢包 0.0%"),
        new EventLineDto(DateTime.Now.AddSeconds(-62), "INFO", "文件同步完成：本次 3 个文件，队列剩余 0"),
        new EventLineDto(DateTime.Now.AddSeconds(-125), "WARN", "系统盘使用率 91%，超过阈值 90%"),
        new EventLineDto(DateTime.Now.AddSeconds(-640), "INFO", "数据库复制正常：延迟 0 秒"),
    };
}

/// <summary>主窗口的十种状态：每种状态给出配置文件与服务层应答，窗口按真实刷新路径渲染。</summary>
internal static class States
{
    public static readonly string[] All =
    {
        "未配置", "服务未运行", "引擎已停止", "等待对端加入", "协商中",
        "保护中", "需要注意", "维护模式", "备节点", "尚未接管",
    };

    /// <summary>三种显示配置（规格 1/2 §3.3 / §11 #1）：1024×768@100%、1366×768@100%、1280×720 逻辑@150%，取扣掉任务栏后的窗口尺寸。</summary>
    public static readonly (string Name, double Width, double Height)[] Displays =
    {
        ("1024x768-at-100", 1024, 728),
        ("1366x768-at-100", 1366, 728),
        ("1280x720-logical-at-150", 1280, 720),
    };

    /// <summary>把场景摆到指定状态并让窗口刷新一轮。</summary>
    public static void Apply(Scenario scenario, string state)
    {
        var service = scenario.Service;
        service.Events = PipeResult<IReadOnlyList<EventLineDto>>.Success(Samples.Events().ToList());
        ClusterStatusSnapshot? snap;
        ClusterConfig? cfg = null;
        PipeFailure? failure = null;
        switch (state)
        {
            case "未配置":
                snap = new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" };
                break;
            case "服务未运行":
                cfg = Samples.Config();
                snap = null;
                failure = new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled());
                break;
            case "引擎已停止":
                cfg = Samples.Config();
                snap = new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" };
                break;
            case "等待对端加入":
                cfg = Samples.Config(peer: false, jobs: false);
                snap = new ClusterStatusSnapshot
                {
                    EngineRunning = true, EngineState = "PendingPair", MyRole = NodeRole.Unknown,
                    VipHeld = false, Vip = Samples.Vip, PeerRole = NodeRole.Unknown, PeerPacketLoss = -1,
                };
                break;
            case "协商中":
                cfg = Samples.Config();
                snap = Samples.Protecting();
                snap.EngineState = "Negotiating";
                snap.MyRole = NodeRole.Unknown;
                snap.VipHeld = false;
                snap.PeerRole = NodeRole.Unknown;
                snap.PeerVipHeld = null;
                break;
            case "保护中":
                cfg = Samples.Config();
                snap = Samples.Protecting();
                break;
            case "需要注意":
                cfg = Samples.Config();
                snap = Samples.Attention();
                break;
            case "维护模式":
                cfg = Samples.Config();
                snap = Samples.Protecting(primary: false);
                snap.InMaintenance = true;
                snap.InMaintenanceUntilLocal = DateTime.Now.AddMinutes(57);
                break;
            case "备节点":
                cfg = Samples.Config();
                snap = Samples.Protecting(primary: false);
                break;
            case "尚未接管":
                cfg = Samples.Config();
                snap = Samples.Protecting(primary: false, peerAlive: false);
                snap.PeerLastSeenLocal = DateTime.Now.AddMinutes(-3);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }
        if (cfg is not null) scenario.WriteConfig(cfg);
        service.Status = snap is null
            ? PipeResult<ClusterStatusSnapshot>.Fail(failure!)
            : PipeResult<ClusterStatusSnapshot>.Success(snap);
        StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
    }
}

/// <summary>接管场景里的消息框拦截：记录弹出过的内容并直接回答（测试自己的回答规则，覆盖场景的默认拦截）。</summary>
internal sealed class Answered : IDisposable
{
    private readonly Func<MsgBoxOptions, bool?>? _oldAnswer;
    private readonly Func<DangerConfirm, bool?>? _oldDanger;

    public Answered(bool answer = true, bool? dangerAnswer = null)
    {
        _oldAnswer = MessageBoxEx.AutoAnswer;
        _oldDanger = MessageBoxEx.AutoAnswerDanger;
        Answer = answer;
        DangerAnswer = dangerAnswer ?? answer;
        MessageBoxEx.AutoAnswer = options => { Shown.Add(options); return Answer; };
        MessageBoxEx.AutoAnswerDanger = danger => { Dangers.Add(danger); return DangerAnswer; };
    }

    public bool Answer { get; set; }
    public bool DangerAnswer { get; set; }
    public List<MsgBoxOptions> Shown { get; } = new();
    public List<DangerConfirm> Dangers { get; } = new();

    public void Dispose()
    {
        MessageBoxEx.AutoAnswer = _oldAnswer;
        MessageBoxEx.AutoAnswerDanger = _oldDanger;
    }
}

/// <summary>可视化树工具。</summary>
internal static class Tree
{
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    public static IEnumerable<T> Of<T>(DependencyObject root) where T : DependencyObject => Descendants(root).OfType<T>();

    public static List<string> Texts(DependencyObject root) =>
        Of<TextBlock>(root).Select(t => t.Text ?? "").Where(t => t.Length > 0).ToList();

    public static bool IsPrimarySolid(Button button)
    {
        var brush = button.Background as SolidColorBrush;
        return brush is not null && brush.Color == (Color)ColorConverter.ConvertFromString("#0A6CFF");
    }

    public static int PrimarySolidButtonCount(DependencyObject root) => Of<Button>(root).Count(IsPrimarySolid);

    /// <summary>
    /// 按给定的逻辑尺寸把窗口摆到屏幕外并完成布局（窗口的尺寸断点依赖真实的 SizeChanged，
    /// 只做 Measure / Arrange 不会触发），跑完 Loaded 与数据绑定。
    /// </summary>
    public static void Layout(Window window, double width, double height)
    {
        if (!window.IsVisible)
        {
            window.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();
        }
        window.Width = width;
        window.Height = height;
        window.UpdateLayout();
        StaContext.Pump();
        window.UpdateLayout();
        StaContext.Pump();
    }

    /// <summary>主窗口里所有滚动区的横向可滚动量（验收项 #1 要求全部为 0）。</summary>
    public static List<double> ScrollableWidths(Window window) =>
        Of<ScrollViewer>(window).Select(s => s.ScrollableWidth).ToList();
}
