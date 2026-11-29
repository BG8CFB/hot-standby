using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;

namespace UxShots;

/// <summary>
/// 配置向导（创建支 / 加入支）与配对码窗口的截图：固定的示例数据、假的管道通道、固定的本机探测结果。
/// 每张图走窗口自己的进入流程与按钮逻辑，只在需要摆出某个状态时直接设输入框或探测结果。
/// 150% 档用 --scale 1.5 再跑一遍本分段（文件名带 -x1.5）。
/// </summary>
internal static partial class Program
{
    private const string ShotSelfIp = "192.168.1.204";
    private const string ShotPeerIp = "192.168.1.205";
    private const string ShotVip = "192.168.1.250";

    /// <summary>示例网卡：两块有线网卡在前，一块虚拟网卡在后。</summary>
    private static readonly IReadOnlyList<WizardNic> ShotNics = new List<WizardNic>
    {
        new("以太网", ShotSelfIp, 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        new("以太网 3", "192.168.1.206", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        new("vEthernet (Default Switch)", "172.20.0.5", 20, 10_000_000_000, null, Virtual: true),
    };

    /// <summary>示例探测：只有默认网关有响应；数据库客户端工具只找到 MySQL（环境检查留一条警告）。</summary>
    private static WizardProbes ShotProbes() => new()
    {
        Ping = (ip, _) => new PingOutcome(ip == "192.168.1.1", 2),
        IsAdmin = () => true,
        OsVersion = () => new Version(10, 0, 26100),
        Is64Bit = () => true,
        TotalMemoryGb = () => 31.9,
        SystemDriveFreeGb = () => 118.4,
        FrameworkVersion = () => WizardProbes.RealFrameworkVersion(),
        TimeSync = () => TimeSyncState.Running,
        DbClientTools = () => new List<string> { "MySQL" },
        FirewallRulesPresent = () => true,
        CaptureNics = () => ShotNics,
        LocalAddresses = () => new List<string> { ShotSelfIp, "192.168.1.206", "172.20.0.5", "192.168.1.222" },
        LocalPortProbe = (heartbeat, transfer) => new List<PortProbeRow>
        {
            new("UDP", heartbeat, true, "", false), new("TCP", transfer, true, "", false),
        },
    };

    /// <summary>端口探测的三种结果：HotHA 自己在用（通过）/ 空闲 / 被别的程序占用（阻断）。</summary>
    private static readonly PipeResult<IReadOnlyList<PortProbeRow>> SelfOccupiedPorts = PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
    {
        new("UDP", 5390, Free: false, Owner: "PID 4820（Ha.Agent）", Self: false),
        new("TCP", 5391, Free: false, Owner: "PID 4（http.sys 内核监听：HttpListener 服务端口属正常形态，netsh http show servicestate 可查注册方）", Self: false),
    });

    private static ClusterStatusSnapshot Engine(string state, bool peerAlive = false) => new()
    {
        EngineRunning = true, EngineState = state, MyRole = NodeRole.Unknown, PeerAlive = peerAlive, Vip = ShotVip,
    };

    /// <summary>集群引擎还没启动：首次配置时环境检查所见的正常状态。</summary>
    private static PipeResult<ClusterStatusSnapshot> EngineStopped() =>
        PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" });

    /// <summary>编辑模式的示例配置：已配对、四个任务、两个受控服务。</summary>
    private static ClusterConfig ExistingConfig(bool peer = true, bool jobs = true)
    {
        return new ClusterConfig
        {
            Name = "ha-cluster",
            Self = new NodeInfo { Name = "HA-A", LocalAddress = ShotSelfIp, PeerAddress = peer ? ShotPeerIp : "", HeartbeatPort = 5390 },
            Peer = new NodeInfo { Name = peer ? "HA-B" : "", PeerAddress = peer ? ShotPeerIp : "", LocalAddress = peer ? ShotPeerIp : "", HeartbeatPort = 5390 },
            Heartbeat = new HeartbeatConfig { Port = 5390, WitnessAddress = "192.168.1.1", StopAppsWhenIsolated = true },
            Vip = new VipConfig { Ip = ShotVip, PrefixLength = 24, AdapterName = "以太网" },
            Failback = new FailbackConfig { Policy = "Manual" },
            GuardedServices = new List<string> { "MSSQLSERVER", "W3SVC" },
            SyncJobs = jobs ? new List<SyncJobDefinition>
            {
                new() { Id = "files-biz", Kind = SyncKind.Files, Name = "业务数据目录", Settings = new Dictionary<string, string> { ["sourceDir"] = @"D:\bizdata", ["targetDir"] = "" } },
                new() { Id = "mysql-biz", Kind = SyncKind.MySql, Name = "订单库同步", Settings = new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["Port"] = "3306", ["User"] = "repl", ["Password"] = "replpass" } },
                new() { Id = "sql-biz", Kind = SyncKind.SqlServer, Name = "SQL Server业务库", Settings = new Dictionary<string, string> { ["Instance"] = @"SQLSERVER\SQLEXPRESS", ["Database"] = "appdb", ["IntegratedSecurity"] = "true" } },
                new() { Id = "pg-biz", Kind = SyncKind.PostgreSql, Name = "PostgreSQL数据同步", Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1", ["port"] = "5432", ["slotName"] = "hotha_slot" } },
            } : new(),
        };
    }

    /// <summary>假的管道通道：应答可逐张图设置；保存与写操作可以设延迟，用来拍执行中的画面。</summary>
    private sealed class ShotService : IControlService
    {
        public PipeResult<ClusterStatusSnapshot> Status { get; set; } = Down();
        public PipeResult<IReadOnlyList<PortProbeRow>> Ports { get; set; } = SelfOccupiedPorts;
        public Func<ClusterConfig, long?, PipeResult<ConfigSaveResultDto?>>? OnSave { get; set; }
        public Func<string, PipeResult<bool>>? OnRun { get; set; }
        public Func<string, int, PipeResult<int>>? ProbeTcp { get; set; }
        public Func<PipeResult<string>>? PairCode { get; set; }
        public (bool Ok, ClusterConfig? Config, string? Error)? JoinResult { get; set; }
        public int LatencyMs { get; set; }

        public static PipeResult<ClusterStatusSnapshot> Down() =>
            PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));

        private async Task Delay()
        {
            if (LatencyMs > 0) await Task.Delay(LatencyMs);
        }

        public async Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default) { await Delay(); return Status; }
        public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default) => Task.FromResult(PipeResult<IReadOnlyList<EventLineDto>>.Success(new List<EventLineDto>()));
        public Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<ResourceStatsDto>.Fail(new PipeFailure(PipeFailureKind.Rejected, "截图工具不提供", null)));
        public Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<ClusterConfig?>.Success(ConfigStore.TryLoad()));
        public async Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default) { await Delay(); return OnSave?.Invoke(cfg, baseRevision) ?? PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped())); }
        public async Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default) { await Delay(); return OnRun?.Invoke(op) ?? PipeResult<bool>.Fail(new PipeFailure(PipeFailureKind.Rejected, "测试里没有为这个操作设定应答", null)); }
        public async Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default) { await Delay(); return Ports; }
        public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) => Task.FromResult(PipeResult<DbTestResult>.Success(new DbTestResult(true, true, "连接成功（版本 8.0.46）", "8.0.46")));
        public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<IReadOnlyList<DbInstanceRow>>.Success(new List<DbInstanceRow>
        {
            new("mysql", "MySQL80", 3306, "8.0.46", "服务名"), new("sqlserver", "SQLEXPRESS", 1433, "15.0.4420.2", "服务名"),
        }));
        public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) => Task.FromResult(PairCode?.Invoke() ?? PipeResult<string>.Success("KB7Q2M9D"));
        public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<string>.Success("diag.zip"));
        public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default) => Task.FromResult(ProbeTcp?.Invoke(host, port) ?? PipeResult<int>.Success(0));
    }

    // ---------------- 驱动向导的小工具 ----------------

    private static WizardWindow NewWizard(ShotService service, WizardProbes? probes = null, ClusterConfig? config = null)
    {
        var path = Path.Combine(CfgDir, "cluster.json");
        if (File.Exists(path)) File.Delete(path);
        if (config is not null) ConfigStore.Save(config);
        var win = new WizardWindow(service, probes ?? ShotProbes(),
            join: (address, port, code) => Task.FromResult(service.JoinResult ?? (false, null, "配对码无效或已过期（一次性、30 分钟内有效，错误 5 次作废）")),
            adoptToken: _ => (true, null),
            tokenProvider: () => "shot-token-0123456789abcdef0123456789abcdef")
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        Show(win);
        win.Width = 880;
        win.Height = 600;
        Drain();
        RunAsync(() => win.InitializeAsync());
        return win;
    }

    /// <summary>切到某步并（默认）等它的进入流程跑完。</summary>
    private static void Step(WizardWindow win, WizardStep step, bool wait = true)
    {
        win.GoTo(step);
        Drain();
        if (wait) RunAsync(() => win.EnterCurrentAsync());
        Drain();
        Pump(250);
    }

    /// <summary>按指定尺寸出一张图，出完恢复 880×600。</summary>
    private static void ShotAt(Window win, double width, double height, string name, string desc)
    {
        win.Width = width;
        win.Height = height;
        Drain();
        Pump(300);
        Shot(win, name, desc);
        win.Width = 880;
        win.Height = 600;
        Drain();
        Pump(150);
    }

    private static void WaitPreflight(WizardWindow win)
    {
        var page = win.Page<PreflightStep>();
        for (var i = 0; i < 400 && (page.IsChecking || !page.Completed); i++) Pump(25);
    }

    /// <summary>像用户一样从角色页一路走到确认页（每一步等进入流程跑完）。</summary>
    private static void WalkToConfirm(WizardWindow win)
    {
        RunAsync(() => win.PrimaryAsync());
        WaitPreflight(win);
        RunAsync(() => win.PrimaryAsync());
        foreach (var step in new[] { WizardStep.Heartbeat, WizardStep.Vip, WizardStep.Jobs, WizardStep.Switch })
        {
            RunAsync(() => win.EnterCurrentAsync());
            RunAsync(() => win.PrimaryAsync());
        }
        RunAsync(() => win.EnterCurrentAsync());
        Pump(150);
        if (win.Current != WizardStep.Confirm) throw new InvalidOperationException("没有走到确认页，停在了 " + win.Current);
    }

    private static T Control<T>(FrameworkElement page, string name) where T : class =>
        page.FindName(name) as T ?? throw new InvalidOperationException($"页面上没有 {name}");

    private static void Type(FrameworkElement page, string name, string text) => Control<TextBox>(page, name).Text = text;

    private static void CloseWizard(WizardWindow win)
    {
        try
        {
            if (win.IsExecuting) Pump(4000);
            if (win.IsVisible) win.Close();
        }
        catch (Exception ex) { Log("OBS 关闭向导：" + Unwrap(ex).Message); }
        Drain();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // ---------------- 分段入口 ----------------

    static void WizardShots()
    {
        Try("wizard", () =>
        {
            // 消息框只记录不弹出：向导的放弃确认、保存流程的结果告知都不该挡住截图
            MessageBoxEx.AutoAnswer = options =>
            {
                Log($"OBS 消息框「{options.Title}」：{options.Instruction} / {options.Supplement}");
                return options.Title == "放弃配置";
            };
            try
            {
                CreateFirst();
                EditMode();
                JoinBranch();
                PairDialogs();
            }
            finally
            {
                MessageBoxEx.AutoAnswer = null;
            }
        });
    }

    /// <summary>创建支：首次配置从头走到结果 A。</summary>
    private static void CreateFirst()
    {
        var service = new ShotService { Status = EngineStopped() };
        var probes = ShotProbes();
        var win = NewWizard(service, probes);
        try
        {
            Shot(win, "wiz-create-01-role", "创建支 ① 角色（首次配置，默认选中主节点）");

            // 环境检查：检查中 → 通过（HotHA 自己占用的端口不算冲突）→ 有阻断项
            service.LatencyMs = 1500;
            Step(win, WizardStep.Preflight, wait: false);
            Pump(450);
            Shot(win, "wiz-create-02-preflight-checking", "创建支 ② 环境检查（检查中）");
            WaitPreflight(win);
            service.LatencyMs = 0;
            RunAsync(() => win.EnterCurrentAsync());
            Shot(win, "wiz-create-02b-preflight-pass", "创建支 ② 环境检查（没有阻断项，有警告项）");

            service.Status = ShotService.Down();
            // 服务没有运行时端口走本机自查：传输端口被别的程序占着
            probes.LocalPortProbe = (heartbeat, transfer) => new List<PortProbeRow>
            {
                new("UDP", heartbeat, Free: true, Owner: "", Self: false),
                new("TCP", transfer, Free: false, Owner: "PID 7304（mysql）", Self: false),
            };
            probes.FirewallRulesPresent = () => null;
            RunAsync(() => win.Page<PreflightStep>().RunCheckAsync());
            Shot(win, "wiz-create-02c-preflight-blocked", "创建支 ② 环境检查（有 2 项阻断、2 项警告）");
            RunAsync(() => win.PrimaryAsync()); // 有阻断项：状态行变成红条，不跳转
            Shot(win, "wiz-create-02d-preflight-blocked-bar", "创建支 ② 环境检查（有阻断项时点「下一步」后的红条）");
            service.Status = EngineStopped();
            probes.LocalPortProbe = ShotProbes().LocalPortProbe;
            probes.FirewallRulesPresent = () => true;
            RunAsync(() => win.Page<PreflightStep>().RunCheckAsync());

            // 心跳网络
            Step(win, WizardStep.Heartbeat);
            var heartbeat = win.Page<HeartbeatStep>();
            Type(heartbeat, "TbPeer", ShotPeerIp);
            probes.Ping = (ip, _) => new PingOutcome(ip is "192.168.1.1" or ShotPeerIp, 2);
            RunAsync(() => heartbeat.TestWitnessAsync());
            RunAsync(() => heartbeat.TestPeerAsync());
            probes.Ping = (ip, _) => new PingOutcome(ip == "192.168.1.1", 2);
            Shot(win, "wiz-create-03-heartbeat", "创建支 ③ 心跳网络（默认值、见证地址测试、对端连通测试）");
            ShotAt(win, 800, 560, "wiz-create-03c-heartbeat-min", "创建支 ③ 心跳网络（最小尺寸 800×560）");
            Type(heartbeat, "TbHeartbeatPort", "70000");
            Type(heartbeat, "TbWitness", "999.1.1.1");
            Type(heartbeat, "TbPeer", "192.168.1");
            heartbeat.ValidateAll();
            Shot(win, "wiz-create-03b-heartbeat-errors", "创建支 ③ 心跳网络（三个字段同时出错）");
            ShotAt(win, 800, 560, "wiz-create-03d-heartbeat-errors-min", "创建支 ③ 心跳网络（三个字段同时出错，800×560）");
            Type(heartbeat, "TbHeartbeatPort", "5390");
            Type(heartbeat, "TbWitness", "192.168.1.1");
            Type(heartbeat, "TbPeer", ShotPeerIp);
            heartbeat.ValidateAll();
            // R3G-09：1366×768@150% 的逻辑工作区（约 911×480）：最小高度压进工作区、内容区滚动、底部按钮可达
            DialogSizing.Fit(win, 911, 520);
            ShotAt(win, 895, 440, "wiz-create-03e-heartbeat-lowwork", "创建支 ③ 心跳网络（911×480 工作区：内容区滚动、按钮可达）");
            win.MinWidth = 800;
            win.MinHeight = 560;
            win.MaxWidth = double.PositiveInfinity;
            win.MaxHeight = double.PositiveInfinity;

            // 虚拟 IP
            Step(win, WizardStep.Vip);
            Shot(win, "wiz-create-04-vip", "创建支 ④ 虚拟 IP（默认建议值，占用检查通过）");
            var vip = win.Page<VipStep>();
            probes.Ping = (ip, _) => new PingOutcome(ip is "192.168.1.1" or ShotVip, 1);
            Type(vip, "TbVip", ShotVip);
            RunAsync(() => vip.CheckAsync());
            Shot(win, "wiz-create-04b-vip-occupied", "创建支 ④ 虚拟 IP（已被其他设备占用）");
            Type(vip, "TbVip", "10.1.2.250");
            vip.ValidateAll();
            ShotAt(win, 800, 560, "wiz-create-04c-vip-error-min", "创建支 ④ 虚拟 IP（与心跳地址不同网段，800×560）");
            probes.Ping = (ip, _) => new PingOutcome(ip == "192.168.1.1", 2);
            Type(vip, "TbVip", ShotVip);
            RunAsync(() => vip.CheckAsync());

            // 同步任务 / 切换设置 / 确认
            Step(win, WizardStep.Jobs);
            Shot(win, "wiz-create-05-jobs-empty", "创建支 ⑤ 同步任务（空状态）");
            Step(win, WizardStep.Switch);
            Shot(win, "wiz-create-06-switch", "创建支 ⑥ 切换设置（默认：手动回切、网络隔离时停止受控服务）");
            Step(win, WizardStep.Confirm);
            Shot(win, "wiz-create-07-confirm", "创建支 ⑦ 确认并启动（摘要）");

            // 拒绝且无字段清单：服务端原话透出到结果区的「详细信息」（R3G-02）
            service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
                new PipeFailure(PipeFailureKind.Rejected, "心跳端口须在 1024~65535", null));
            RunAsync(() => win.PrimaryAsync());
            var rejected = win.Page<ConfirmStep>();
            (rejected.FindName("DetailFold") as System.Windows.Controls.Expander)!.IsExpanded = true;
            Pump(200);
            Shot(win, "wiz-create-07e-confirm-rejected", "创建支 ⑦ 保存被拒（无字段清单）：结果区给出服务端原因");

            // 执行中 → 结果 A：保存之后集群引擎在运行、等待对端加入
            service.OnSave = (_, _) =>
            {
                service.Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("PendingPair"));
                return PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true });
            };
            service.OnRun = _ => PipeResult<bool>.Success(true);
            service.LatencyMs = 1500;
            var running = win.PrimaryAsync();
            Pump(600);
            Shot(win, "wiz-create-07b-confirm-executing", "创建支 ⑦ 正在应用配置");
            RunAsync(() => running);
            service.LatencyMs = 0;
            var confirm = win.Page<ConfirmStep>();
            Expect(confirm.Phase == WizardPagePhase.Done, "首次配置没有走到结果页：" + confirm.ResultText);
            Shot(win, "wiz-create-07c-confirm-result-a", "创建支 ⑦ 结果 A：配置已生效，出示配对码");
            ShotAt(win, 800, 560, "wiz-create-07d-confirm-result-a-min", "创建支 ⑦ 结果 A（最小尺寸 800×560）");
        }
        finally
        {
            CloseWizard(win);
        }
    }

    /// <summary>编辑模式：已有配置时重跑向导（顶部提示条、带入当前值），以及结果 C 与结果 B。</summary>
    private static void EditMode()
    {
        var probes = ShotProbes();
        var service = new ShotService
        {
            Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("Primary", peerAlive: true)),
            OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true }),
            OnRun = _ => PipeResult<bool>.Success(true),
        };
        var win = NewWizard(service, probes, ExistingConfig());
        try
        {
            Shot(win, "wiz-edit-01-role", "编辑模式 ① 角色（顶部提示已带入当前配置）");
            Step(win, WizardStep.Preflight);
            Shot(win, "wiz-edit-02-preflight", "编辑模式 ② 环境检查（带「与对端的连通性」，共 14 项）");
            ShotAt(win, 800, 560, "wiz-edit-02b-preflight-min", "编辑模式 ② 环境检查（14 项，最小尺寸 800×560）");
            Step(win, WizardStep.Heartbeat);
            Shot(win, "wiz-edit-03-heartbeat", "编辑模式 ③ 心跳网络（对端心跳地址已带入）");
            Step(win, WizardStep.Vip);
            Shot(win, "wiz-edit-04-vip-cluster", "编辑模式 ④ 虚拟 IP（集群正在使用的虚拟 IP，由另一台服务器持有）");
            Step(win, WizardStep.Jobs);
            Shot(win, "wiz-edit-05-jobs-list", "编辑模式 ⑤ 同步任务（四个任务）");
            RunAsync(() => win.Page<JobsStep>().ScanAsync());
            Shot(win, "wiz-edit-05b-jobs-scan", "编辑模式 ⑤ 同步任务（自动扫描的结果）");
            Step(win, WizardStep.Switch);
            Shot(win, "wiz-edit-06-switch", "编辑模式 ⑥ 切换设置（两个受控服务）");
            ShotAt(win, 800, 560, "wiz-edit-06b-switch-min", "编辑模式 ⑥ 切换设置（最小尺寸 800×560）");
            Step(win, WizardStep.Confirm);
            Shot(win, "wiz-edit-07-confirm", "编辑模式 ⑦ 确认并启动（与当前配置相同）");

            // 结果 C：保存成功、启动指令应答成功，但引擎实际没有起来
            service.Status = PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot
            {
                EngineRunning = false, EngineState = "Stopped", TransitionError = "心跳端口 5390 被其他程序占用",
            });
            win.Page<ConfirmStep>().EngineWaitSeconds = 0;
            RunAsync(() => win.PrimaryAsync());
            Expect(win.Page<ConfirmStep>().Phase == WizardPagePhase.Failed, "没有走到结果 C：" + win.Page<ConfirmStep>().ResultText);
            Control<Expander>(win.Page<ConfirmStep>(), "DetailFold").IsExpanded = true;
            Drain();
            Pump(200);
            Shot(win, "wiz-edit-07b-confirm-result-c", "编辑模式 ⑦ 结果 C：应用配置失败，展开详细信息");
        }
        finally
        {
            CloseWizard(win);
        }

        // 结果 B：预检之后服务停了，配置只保存到本机
        service = new ShotService { Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("Primary", peerAlive: true)) };
        win = NewWizard(service, ShotProbes(), ExistingConfig(peer: false, jobs: false));
        try
        {
            WalkToConfirm(win);
            service.Status = ShotService.Down();
            RunAsync(() => win.PrimaryAsync());
            Expect(win.Page<ConfirmStep>().Phase == WizardPagePhase.Done, "没有走到结果 B：" + win.Page<ConfirmStep>().ResultText);
            Shot(win, "wiz-edit-07c-confirm-result-b", "结果 B：配置已保存，但 HotHA 服务没有运行");
        }
        finally
        {
            CloseWizard(win);
        }

        // 已配置的心跳地址不在本机已连接的网卡上
        var missing = ExistingConfig(peer: false, jobs: false);
        missing.Self.LocalAddress = "10.0.0.9";
        win = NewWizard(new ShotService(), ShotProbes(), missing);
        try
        {
            Step(win, WizardStep.Heartbeat);
            win.Page<HeartbeatStep>().ValidateAll();
            Shot(win, "wiz-edit-03b-heartbeat-missing", "编辑模式 ③ 心跳网络（原心跳地址不在本机已连接的网卡上）");
        }
        finally
        {
            CloseWizard(win);
        }
    }

    /// <summary>加入支：连接主节点的三种结果，确认并加入的等待与结果。</summary>
    private static void JoinBranch()
    {
        var grant = PeerConfigExporter.BuildPeer(ExistingConfig());
        grant.PairingToken = "peer-token-0123456789abcdef0123456789abcdef";
        var service = new ShotService
        {
            Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("Standby")),
            OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true }),
            OnRun = _ => PipeResult<bool>.Success(true),
        };
        var win = NewWizard(service);
        try
        {
            Control<RadioButton>(win.Page<RoleStep>(), "CardJoin").IsChecked = true;
            Pump(150);
            Shot(win, "wiz-join-01-role", "加入支 ① 角色（选中「加入现有集群」，步骤栏切为 4 步）");
            Step(win, WizardStep.Preflight);
            WaitPreflight(win);
            RunAsync(() => win.EnterCurrentAsync());
            Shot(win, "wiz-join-02-preflight", "加入支 ② 环境检查");

            Step(win, WizardStep.JoinConnect);
            var connect = win.Page<JoinConnectStep>();
            Shot(win, "wiz-join-03-connect-empty", "加入支 ③ 连接主节点（还没填）");
            Type(connect, "TbJoinAddress", "192.168.300.1");
            Type(connect, "TbJoinCode", "KB7Q");
            connect.ValidateAll();
            Shot(win, "wiz-join-03e-connect-errors", "加入支 ③ 连接主节点（字段出错）");
            ShotAt(win, 800, 560, "wiz-join-03f-connect-errors-min", "加入支 ③ 连接主节点（字段出错，800×560）");
            Type(connect, "TbJoinAddress", ShotPeerIp);
            Type(connect, "TbJoinCode", "KB7Q2M9D");
            connect.ValidateAll();

            service.JoinResult = (false, null, "配对码无效或已过期（一次性、30 分钟内有效，错误 5 次作废）");
            RunAsync(() => connect.ConnectAsync());
            Shot(win, "wiz-join-03c-connect-rejected", "加入支 ③ 连接主节点（主节点没有接受）");

            service.ProbeTcp = (_, _) => PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 3 秒没有连上", null));
            RunAsync(() => connect.ConnectAsync());
            service.ProbeTcp = null;
            Shot(win, "wiz-join-03d-connect-unreachable", "加入支 ③ 连接主节点（连不上）");

            service.JoinResult = (true, grant, null);
            RunAsync(() => connect.ConnectAsync());
            Shot(win, "wiz-join-03b-connect-ok", "加入支 ③ 连接主节点（已连接）");
            RunAsync(() => win.PrimaryAsync());
            Expect(win.Current == WizardStep.JoinConfirm, "没有进入确认并加入");
            RunAsync(() => win.EnterCurrentAsync());
            Shot(win, "wiz-join-04-confirm", "加入支 ④ 确认并加入");
            ShotAt(win, 800, 560, "wiz-join-04e-confirm-min", "加入支 ④ 确认并加入（最小尺寸 800×560）");

            // 等待主节点心跳（没等到）
            service.LatencyMs = 600;
            var confirm = win.Page<JoinConfirmStep>();
            confirm.PeerWaitSeconds = 8;
            var running = win.PrimaryAsync();
            Pump(3400);
            service.LatencyMs = 0;
            Shot(win, "wiz-join-04b-confirm-waiting", "加入支 ④ 等待主节点心跳");
            RunAsync(() => running);
            Shot(win, "wiz-join-04c-confirm-heartbeat-missing", "加入支 ④ 没有等到主节点心跳");
        }
        finally
        {
            CloseWizard(win);
        }

        // 等到了主节点心跳
        service = new ShotService
        {
            Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("Standby")),
            OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true }),
            OnRun = _ => PipeResult<bool>.Success(true),
            JoinResult = (true, grant, null),
        };
        win = NewWizard(service);
        try
        {
            Control<RadioButton>(win.Page<RoleStep>(), "CardJoin").IsChecked = true;
            RunAsync(() => win.PrimaryAsync());
            WaitPreflight(win);
            RunAsync(() => win.PrimaryAsync());
            RunAsync(() => win.EnterCurrentAsync());
            var connect = win.Page<JoinConnectStep>();
            Type(connect, "TbJoinAddress", ShotPeerIp);
            Type(connect, "TbJoinCode", "KB7Q2M9D");
            connect.ValidateAll();
            RunAsync(() => connect.ConnectAsync());
            RunAsync(() => win.PrimaryAsync());
            RunAsync(() => win.EnterCurrentAsync());
            service.Status = PipeResult<ClusterStatusSnapshot>.Success(Engine("Standby", peerAlive: true));
            RunAsync(() => win.PrimaryAsync());
            Expect(win.Page<JoinConfirmStep>().Phase == WizardPagePhase.Done, "加入没有走到结果页：" + win.Page<JoinConfirmStep>().ResultText);
            Shot(win, "wiz-join-04d-confirm-success", "加入支 ④ 已加入集群，与主节点心跳互通");
        }
        finally
        {
            CloseWizard(win);
        }
    }

    /// <summary>「出示配对码」窗口。</summary>
    private static void PairDialogs()
    {
        var service = new ShotService();
        ConfigStore.Save(ExistingConfig(peer: false, jobs: false));
        var dialog = new PairCodeDialog(service) { LocalIp = ShotSelfIp };
        try
        {
            Show(dialog);
            Pump(300);
            var panel = Control<PairCodePanel>(dialog, "Panel");
            RunAsync(() => panel.RefreshAsync());
            Shot(dialog, "pair-dialog-code", "出示配对码（配对码有效）");
            RunAsync(() => panel.RefreshAsync(regenerate: true));
            Shot(dialog, "pair-dialog-regenerated", "出示配对码（重新生成后的提示）");
            panel.ExpireForTest();
            panel.TickNow();
            Shot(dialog, "pair-dialog-expired", "出示配对码（配对码已过期）");
        }
        finally
        {
            try { dialog.Close(); } catch { /* 已关闭 */ }
            Drain();
        }

        service = new ShotService
        {
            PairCode = () => PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled())),
        };
        dialog = new PairCodeDialog(service) { LocalIp = ShotSelfIp };
        try
        {
            Show(dialog);
            Pump(300);
            Shot(dialog, "pair-dialog-service-down", "出示配对码（本机没有安装 HotHA 服务）");
        }
        finally
        {
            try { dialog.Close(); } catch { /* 已关闭 */ }
            Drain();
        }

        service = new ShotService
        {
            PairCode = () => PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 6 秒没有回应", null)),
        };
        dialog = new PairCodeDialog(service) { LocalIp = ShotSelfIp };
        try
        {
            Show(dialog);
            Pump(300);
            Shot(dialog, "pair-dialog-timeout", "出示配对码（等待服务回应超时）");
        }
        finally
        {
            try { dialog.Close(); } catch { /* 已关闭 */ }
            Drain();
        }
    }
}
