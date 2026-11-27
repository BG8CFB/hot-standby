using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;

namespace Ha.Gui.Tests;

/// <summary>
/// 向导与配对码面板的测试场景：隔离的配置目录与操作记录目录、假的管道通道、固定的本机探测结果，
/// 以及记下每一次加入调用、密钥采纳与消息框。不连接真实管道，不读本机网卡，不改宿主机任何状态。
/// </summary>
internal sealed class WizardScenario : IDisposable
{
    public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "hotha-gui-b-" + Guid.NewGuid().ToString("N")[..8]);
    public FakeControlService Service { get; } = new();
    public WizardProbes Probes { get; }
    public WizardWindow Window { get; }
    public List<string?> AdoptedTokens { get; } = new();
    public List<(string Address, int Port, string Code)> JoinCalls { get; } = new();
    public List<string> Pings { get; } = new();

    /// <summary>在线配对的应答；null = 一律「主节点没有返回配置」。</summary>
    public Func<string, int, string, (bool Ok, ClusterConfig? Config, string? Error)>? OnJoin { get; set; }

    /// <summary>到对端的 TCP 探测结果；null = 一律连得上。</summary>
    public Func<string, int, PipeResult<int>>? ProbeTcpResult { get; set; }

    /// <summary>场景期间弹出的消息框（已被自动回答）。</summary>
    public List<MsgBoxOptions> Boxes { get; } = new();

    /// <summary>消息框的自动回答：true = 点了肯定按钮。</summary>
    public bool Answer { get; set; } = false;

    private readonly string? _oldCfgDir;

    private WizardScenario(ClusterConfig? config, IReadOnlyList<WizardNic>? nics, IReadOnlyCollection<string>? localAddresses,
        Func<string, PingOutcome>? ping, bool serviceUp)
    {
        Directory.CreateDirectory(ConfigDir);
        _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", ConfigDir);
        OperationLog.UseDirectory(Path.Combine(ConfigDir, "operations"));
        MessageBoxEx.AutoAnswer = options => { Boxes.Add(options); return Answer; };
        MessageBoxEx.AutoAnswerDanger = _ => Answer;
        if (config is not null) ConfigStore.Save(config);

        Probes = WizardProbes.Detached();
        Probes.CaptureNics = () => nics ?? DefaultNics;
        Probes.LocalAddresses = () => localAddresses ?? DefaultLocalAddresses;
        Probes.Ping = (ip, _) =>
        {
            Pings.Add(ip);
            return ping?.Invoke(ip) ?? new PingOutcome(false, 0);
        };
        Service.Status = serviceUp
            ? PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot { EngineRunning = true, EngineState = "PendingPair" })
            : PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
        Service.Ports = PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
        {
            new("UDP", 5390, true, "", false), new("TCP", 5391, true, "", false),
        });

        Window = StaContext.Invoke(() => new WizardWindow(
            new ServiceOverride(Service, probe: (host, port) => ProbeTcpResult?.Invoke(host, port) ?? PipeResult<int>.Success(0)),
            Probes,
            join: (address, port, code) =>
            {
                JoinCalls.Add((address, port, code));
                return Task.FromResult(OnJoin?.Invoke(address, port, code) ?? (false, null, "测试里没有为加入设定应答"));
            },
            adoptToken: token =>
            {
                AdoptedTokens.Add(token);
                return (true, null);
            },
            tokenProvider: () => "unit-test-token-0123456789abcdef0123456789"));
        StaContext.InvokeAsync(() => Window.InitializeAsync());
        // 窗口一律摆到屏幕外显示：未显示的窗口不会生成可视化树，按控件找文字的断言会落空
        StaContext.Invoke(() => Tree.Layout(Window, 880, 600));
    }

    /// <summary>默认网卡：一块有线网卡 .204/24（网关 .1）在前，一块虚拟网卡在后。</summary>
    public static readonly IReadOnlyList<WizardNic> DefaultNics = new List<WizardNic>
    {
        new("以太网", "192.168.1.204", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        new("vEthernet (Default Switch)", "172.20.0.5", 20, 10_000_000_000, null, Virtual: true),
    };

    /// <summary>默认本机地址：两块已连接网卡的地址，外加一块已断开的网卡仍持有的 .222。</summary>
    public static readonly IReadOnlyCollection<string> DefaultLocalAddresses = new List<string>
    {
        "192.168.1.204", "172.20.0.5", "192.168.1.222",
    };

    public static WizardScenario Create(ClusterConfig? config = null, IReadOnlyList<WizardNic>? nics = null,
        IReadOnlyCollection<string>? localAddresses = null, Func<string, PingOutcome>? ping = null, bool serviceUp = true) =>
        new(config, nics, localAddresses, ping, serviceUp);

    /// <summary>把窗口摆到屏幕外并完成布局（关闭、可见性等断言需要窗口真的显示过）。</summary>
    public WizardScenario Show(double width = 880, double height = 600)
    {
        StaContext.Invoke(() => Tree.Layout(Window, width, height));
        return this;
    }

    public void Dispose()
    {
        StaContext.Invoke(() =>
        {
            if (Window.IsVisible)
            {
                Answer = true;
                try { Window.Close(); } catch { /* 已关闭 */ }
            }
            StaContext.Pump();
        });
        MessageBoxEx.AutoAnswer = null;
        MessageBoxEx.AutoAnswerDanger = null;
        OperationLog.UseDirectory(null);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldCfgDir);
        try { Directory.Delete(ConfigDir, true); } catch { /* 尽力清理 */ }
    }

    public WizardStep Step => Window.Current;

    /// <summary>像用户一样从角色页一路点「下一步」走到确认页，每一步等进入流程跑完。</summary>
    public async Task WalkToConfirmAsync()
    {
        Assert.True(await Window.PrimaryAsync(), "角色 → 环境检查");
        await WaitPreflightAsync();
        Assert.True(await Window.PrimaryAsync(), "环境检查 → 心跳网络");
        await Window.EnterCurrentAsync();
        Assert.True(await Window.PrimaryAsync(), "心跳网络 → 虚拟 IP");
        await Window.EnterCurrentAsync();
        Assert.True(await Window.PrimaryAsync(), "虚拟 IP → 同步任务");
        Assert.True(await Window.PrimaryAsync(), "同步任务 → 切换设置");
        await Window.EnterCurrentAsync();
        Assert.True(await Window.PrimaryAsync(), "切换设置 → 确认并启动");
        await Window.EnterCurrentAsync();
        Assert.Equal(WizardStep.Confirm, Step);
    }

    public async Task WaitPreflightAsync()
    {
        var page = Window.Page<PreflightStep>();
        for (var i = 0; i < 400 && (page.IsChecking || !page.Completed); i++) await Task.Delay(25);
        Assert.True(page.Completed, "环境检查没有在预期时间内完成");
    }

    /// <summary>直接调用 OnClosing（窗口关闭前的把关）。</summary>
    public bool ClosingIsCanceled()
    {
        var args = new CancelEventArgs();
        typeof(WizardWindow).GetMethod("OnClosing", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(Window, new object[] { args });
        return args.Cancel;
    }

    /// <summary>让服务在线、引擎待配对：确认页执行到 A 所需的状态。</summary>
    public void ServiceRunning(string engineState = "PendingPair")
    {
        Service.Status = PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot { EngineRunning = true, EngineState = engineState });
        Service.OnRun = (_, _) => PipeResult<bool>.Success(true);
    }

    /// <summary>保存成功的默认应答（引擎已重新加载），并记下保存的配置与修订号。</summary>
    public void SaveSucceeds(Action<ClusterConfig, long?>? capture = null)
    {
        Service.OnSave = (cfg, revision) =>
        {
            capture?.Invoke(cfg, revision);
            return PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true });
        };
    }
}

/// <summary>把一段测试流程放到界面线程上跑并泵到它结束（向导的窗口与页面只能在创建它们的线程上访问）。</summary>
internal static class WizardThread
{
    public static Task OnUi(Func<Task> body)
    {
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 流程在界面线程上启动；它内部的 await 由 STA 线程常驻的消息循环驱动，结束后把结果交还给测试线程
        StaContext.Invoke(() =>
        {
            body().ContinueWith(task =>
            {
                if (task.IsFaulted) completion.TrySetException(task.Exception!.GetBaseException());
                else completion.TrySetResult(null);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        });
        return completion.Task;
    }
}

/// <summary>向导测试用的可视化树与渲染工具。</summary>
internal static class WizardTree
{
    /// <summary>按 x:Name 取控件（页面内的字段是 internal 的）。</summary>
    public static T Get<T>(DependencyObject root, string name) where T : class =>
        root is FrameworkElement fe && fe.FindName(name) is T found
            ? found
            : throw new InvalidOperationException($"没有名为 {name} 的 {typeof(T).Name}");

    /// <summary>下拉项、按钮内容这类对象的文字（空对象给空串，断言时类型明确）。</summary>
    public static string TextOf(object? value) => value?.ToString() ?? "";

    /// <summary>窗口里全部文字（含折叠区）；先完成一轮布局，刚切换的页面才会进可视化树。</summary>
    public static List<string> Texts(DependencyObject root)
    {
        // 刚换进内容区的页面要经过一轮布局才进可视化树：UpdateLayout 作用于当前线程上全部待布局的元素
        (root as UIElement)?.UpdateLayout();
        return Tree.Of<TextBlock>(root).Select(TextOfInline).ToList();
    }

    /// <summary>TextBlock 的文字：内容是行内元素（Run / 换行 / 链接）时 Text 属性为空，要逐段拼出来。</summary>
    public static string TextOfInline(TextBlock block)
    {
        if (block.Inlines.Count == 0) return block.Text ?? "";
        var text = new StringBuilder();
        foreach (var inline in block.Inlines)
        {
            if (inline is System.Windows.Documents.Run run) text.Append(run.Text);
            else if (inline is System.Windows.Documents.LineBreak) text.Append('\n');
            else text.Append(inline.ContentStart.GetTextInRun(System.Windows.Documents.LogicalDirection.Forward));
        }
        return text.ToString();
    }

    /// <summary>当前页面（内容区正在显示的那一个）。</summary>
    public static WizardPage CurrentPage(WizardWindow window) => (WizardPage)Get<ContentPresenter>(window, "PageHost").Content;

    public static bool IsOnScreen(FrameworkElement element) => element.IsVisible;

    /// <summary>
    /// 把元素按指定倍率光栅化，统计目标矩形上半与下半里「有墨」的行数：
    /// 两半都大于 0 说明这段文字的上半与下半都画出来了（没有被裁切）。
    /// </summary>
    public static (int TopInkRows, int BottomInkRows) InkRows(FrameworkElement root, FrameworkElement target, double scale)
    {
        root.UpdateLayout();
        var bounds = target.TransformToAncestor(root).TransformBounds(new Rect(new Size(target.ActualWidth, target.ActualHeight)));
        var width = (int)Math.Ceiling(root.ActualWidth * scale);
        var height = (int)Math.Ceiling(root.ActualHeight * scale);
        var rtb = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(root);
        var pixels = new byte[width * height * 4];
        rtb.CopyPixels(pixels, width * 4, 0);

        int InkInBand(double from, double to)
        {
            var rows = 0;
            var y0 = Math.Max(0, (int)Math.Ceiling((bounds.Top + bounds.Height * from) * scale));
            var y1 = Math.Min(height - 1, (int)Math.Floor((bounds.Top + bounds.Height * to) * scale) - (to >= 1 ? 1 : 0));
            var x0 = Math.Max(0, (int)Math.Ceiling(bounds.Left * scale));
            var x1 = Math.Min(width - 1, (int)Math.Floor(bounds.Right * scale) - 1);
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    var i = (y * width + x) * 4;
                    // 背景是浅色；字形是深色
                    if (pixels[i] < 128 && pixels[i + 1] < 128 && pixels[i + 2] < 128) { rows++; break; }
                }
            }
            return rows;
        }
        return (InkInBand(0.0, 0.5), InkInBand(0.5, 1.0));
    }
}
