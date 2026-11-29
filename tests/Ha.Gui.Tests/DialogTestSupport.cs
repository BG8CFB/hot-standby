using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 对话框与设置页测试用的假管道通道：在第一批的 FakeControlService 之上增加可注入的连接测试与 TCP 探测的应答，
/// 并记下每一次调用。不碰本机真实管道，不改宿主机任何状态。
/// </summary>
internal sealed class DialogFakeService : IControlService
{
    public PipeResult<ClusterStatusSnapshot> Status { get; set; } =
        PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()));

    public PipeResult<IReadOnlyList<EventLineDto>> Events { get; set; } =
        PipeResult<IReadOnlyList<EventLineDto>>.Success(new List<EventLineDto>());

    public PipeResult<ResourceStatsDto> Stats { get; set; } =
        PipeResult<ResourceStatsDto>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()));

    public PipeResult<ClusterConfig?> ConfigGet { get; set; } = PipeResult<ClusterConfig?>.Success(null);

    public Func<ClusterConfig, long?, PipeResult<ConfigSaveResultDto?>>? OnSave { get; set; }

    public Func<string, ControlRequest, PipeResult<bool>>? OnRun { get; set; }

    /// <summary>「测试连接」的应答；null = 一律按「当前版本不支持」回答（与真实服务旧版本的行为一致）。</summary>
    public Func<SyncKind, Dictionary<string, string>, DbTestResult>? OnDbTest { get; set; }

    public Func<string, int, PipeResult<int>>? OnTcp { get; set; }

    public int LatencyMs { get; set; }

    public List<Dictionary<string, string>> DbTests { get; } = new();
    public List<(string Host, int Port)> TcpProbes { get; } = new();

    private readonly List<(string Op, ControlRequest? Request)> _calls = new();

    public IReadOnlyList<(string Op, ControlRequest? Request)> Calls => _calls.ToList();

    public IEnumerable<ControlRequest> RequestsOf(string op) => _calls.Where(c => c.Op == op).Select(c => c.Request!);

    public int CountOf(string op) => _calls.Count(c => c.Op == op);

    private async Task Delay()
    {
        if (LatencyMs > 0) await Task.Delay(LatencyMs);
    }

    public async Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default)
    {
        _calls.Add((Ops.Status, null));
        await Delay();
        return Status;
    }

    public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default) =>
        Task.FromResult(Events);

    public async Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default)
    {
        _calls.Add((Ops.Stats, null));
        await Delay();
        return Stats;
    }

    public async Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default)
    {
        _calls.Add((Ops.ConfigGet, null));
        await Delay();
        return ConfigGet;
    }

    public async Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default)
    {
        var request = new ControlRequest { Op = Ops.ConfigSave, Config = cfg, BaseRevision = baseRevision };
        _calls.Add((Ops.ConfigSave, request));
        await Delay();
        return OnSave?.Invoke(cfg, baseRevision) ?? PipeResult<ConfigSaveResultDto?>.Fail(
            new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
    }

    public async Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default)
    {
        var request = new ControlRequest { Op = op };
        fill?.Invoke(request);
        _calls.Add((op, request));
        await Delay();
        return OnRun?.Invoke(op, request) ?? PipeResult<bool>.Fail(new PipeFailure(PipeFailureKind.Rejected, "测试里没有为这个操作设定应答", null));
    }

    public Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default) =>
        Task.FromResult(PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>()));

    public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default)
    {
        var copy = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
        DbTests.Add(copy);
        return Task.FromResult(PipeResult<DbTestResult>.Success(OnDbTest?.Invoke(kind, copy)
            ?? new DbTestResult(false, false, "当前版本的 HotHA 服务不支持连接测试", null)));
    }

    public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default) =>
        Task.FromResult(PipeResult<IReadOnlyList<DbInstanceRow>>.Success(new List<DbInstanceRow>()));

    public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<string>.Success("ABCD1234"));

    public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) => Task.FromResult(PipeResult<string>.Success("diag.zip"));

    public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default)
    {
        TcpProbes.Add((host, port));
        return Task.FromResult(OnTcp?.Invoke(host, port) ?? PipeResult<int>.Success(0));
    }
}

/// <summary>
/// 对话框测试的场景：隔离的配置目录与操作记录目录 + 可注入的假通道 + 主窗口（它就是 IShell）+ 拦截全部消息框。
/// 与第一批的 Scenario 同一套隔离方式，区别是通道类型可以注入连接测试的应答。
/// </summary>
internal sealed class DialogScenario : IDisposable
{
    public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "hotha-gui-c-" + Guid.NewGuid().ToString("N")[..8]);
    public DialogFakeService Service { get; } = new();
    public MainWindow Window { get; }
    private readonly string? _oldCfgDir;

    public DialogScenario()
    {
        Directory.CreateDirectory(ConfigDir);
        _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", ConfigDir);
        OperationLog.UseDirectory(Path.Combine(ConfigDir, "operations"));
        MessageBoxEx.AutoAnswer = _ => false;
        MessageBoxEx.AutoAnswerDanger = _ => false;
        try
        {
            Window = StaContext.Invoke(() => new MainWindow(Service)
            {
                PersistPlacement = false, SuppressAutoStart = true, RethrowRefreshErrors = true,
            });
        }
        catch
        {
            RestoreGlobals();
            throw;
        }
    }

    /// <summary>写一份集群配置。下一步刷新后界面就是已配置状态。</summary>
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
}

/// <summary>对话框测试的小工具：按名字取字段、调私有方法、在界面线程上跑异步流程、把窗口摆到屏幕外完成布局。</summary>
internal static class Dlg
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    public static T Field<T>(object target, string name) =>
        (T)(target.GetType().GetField(name, Private)?.GetValue(target)
            ?? throw new InvalidOperationException($"字段 {name} 不存在（XAML 与 code-behind 是否同步改名？）"));

    public static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"控件 {name} 不存在");

    public static object? Call(object target, string method, params object?[] args)
    {
        try
        {
            return target.GetType().GetMethod(method, Private | BindingFlags.Public)?.Invoke(target, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }

    /// <summary>在界面线程上启动一段异步流程并泵消息直到它结束；await 之后的代码仍回到界面线程。</summary>
    public static T Run<T>(Func<Task<T>> work) => StaContext.InvokeAsync(work);

    public static void Run(Func<Task> work) => StaContext.InvokeAsync(work);

    /// <summary>在界面线程上同步执行一段代码。</summary>
    public static T Run<T>(Func<T> work) => StaContext.Invoke(work);

    /// <summary>把窗口摆到屏幕外、显示并完成布局（断点与触发器依赖真实的尺寸变化）。</summary>
    public static void Show(Window window, double width = 0, double height = 0)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Show();
        if (width > 0) window.Width = width;
        if (height > 0) window.Height = height;
        window.UpdateLayout();
        StaContext.Pump();
        window.UpdateLayout();
        StaContext.Pump();
    }

    /// <summary>窗口里所有文本块的文字。</summary>
    public static List<string> Texts(DependencyObject root) =>
        Tree.Of<TextBlock>(root).Select(t => t.Text ?? "").Where(t => t.Length > 0).ToList();
}
