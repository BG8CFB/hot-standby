using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 配置集群向导（规格 1/2 第 4 节）。创建支 7 步：角色 → 环境检查 → 心跳网络 → 虚拟 IP → 同步任务 → 切换设置 → 确认并启动；
/// 加入支 4 步：角色 → 环境检查 → 连接主节点 → 确认并加入。不设欢迎页，第 1 步就是选择。
/// 本窗口只负责骨架（步骤栏、内容区、按钮栏、关闭行为）；各步骤的逻辑在同目录下一步一个页面。
/// 保存一律经服务端 config.save（带修订号），执行期间不可关闭、完成后不可重复执行。
/// </summary>
public partial class WizardWindow : Window
{
    private const string ExecutingHint = "正在应用配置，请稍候（约 10 秒）";

    private readonly IControlService _service;
    private readonly JoinCall? _join;
    private readonly Func<string?, (bool Adopted, string? Reason)> _adoptToken;
    private readonly Func<string> _tokenProvider;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly OperationRunner _ops = new();
    private readonly Dictionary<WizardStep, WizardPage> _pages = new();
    private WizardStep _current = WizardStep.Role;
    private bool _initialized;

    /// <summary>已走到结果页：配置已经保存，关窗不再询问是否放弃。</summary>
    private bool _applied;

    /// <summary>点过「完成」：之后主按钮再被触发也不会回到执行流程。</summary>
    private bool _closing;

    public WizardWindow() : this(null)
    {
    }

    /// <summary>
    /// service、probes、join、adoptToken、tokenProvider 都可注入：测试与截图工具用假的通道与固定的探测结果，
    /// 不连接真实管道，也不改本机的集群密钥文件。
    /// </summary>
    public WizardWindow(IControlService? service, WizardProbes? probes = null, JoinCall? join = null,
        Func<string?, (bool Adopted, string? Reason)>? adoptToken = null, Func<string>? tokenProvider = null)
    {
        _service = service ?? new ControlService();
        Probes = probes ?? new WizardProbes();
        _join = join;
        _adoptToken = adoptToken ?? NodeStateStore.AdoptPairingToken;
        _tokenProvider = tokenProvider ?? PeerConfigExport.LocalToken;
        InitializeComponent();
        // 低逻辑分辨率（1366×768@150%）下把 MinHeight 压进工作区，底部按钮栏才不会被挤出屏幕（R3G-09）
        DialogSizing.FitToWorkArea(this);

        foreach (var page in new WizardPage[]
                 {
                     new RoleStep(), new PreflightStep(), new HeartbeatStep(), new VipStep(), new JobsStep(), new SwitchStep(),
                     new ConfirmStep(), new JoinConnectStep(), new JoinConfirmStep(),
                 })
        {
            page.Attach(this);
            page.PhaseChanged += RefreshBar;
            _pages[page.Step] = page;
        }
        _ops.BusyChanged += text =>
        {
            if (IsExecuting) FooterHint.Text = text ?? ExecutingHint;
        };
        PageHost.Content = _pages[_current];
        BuildRail();
        RefreshBar();
        Loaded += Window_Loaded;
    }

    // ============ 页面用到的入口 ============

    internal IControlService Service => _service;
    internal WizardProbes Probes { get; }
    internal OperationRunner Operations => _ops;
    internal CancellationToken Lifetime => _lifetime.Token;
    internal WizardState State { get; } = new();

    /// <summary>提交配对码的底层调用；null = 调 Ha.Net 的在线配对。</summary>
    internal JoinCall? Join => _join;

    /// <summary>采纳主节点下发的集群密钥。</summary>
    internal Func<string?, (bool Adopted, string? Reason)> AdoptToken => _adoptToken;

    /// <summary>导出对端配置文件时放进文件的本机集群密钥。</summary>
    internal Func<string> TokenProvider => _tokenProvider;

    internal void MarkDirty() => State.Modified = true;

    internal WizardStep Current => _current;

    /// <summary>当前页正在执行（保存、应用、启动）：期间不可关窗、不可重复触发。</summary>
    internal bool IsExecuting => _pages[_current].Phase == WizardPagePhase.Executing;

    /// <summary>已走到结果页（配置已保存，或已明确告知没有保存）。</summary>
    internal bool Completed => _applied;

    internal T Page<T>() where T : WizardPage => _pages.Values.OfType<T>().First();

    /// <summary>等待当前页的进入流程跑完（测试用；界面线程上由 GoTo 触发，不等待）。</summary>
    internal async Task EnterCurrentAsync()
    {
        // 刚换进来的页面先完成一轮布局（否则它还不在可视化树里）
        UpdateLayout();
        await _pages[_current].EnterAsync();
    }

    /// <summary>把异步操作包起来：出错时弹三段式提示而不是让窗口崩掉。</summary>
    internal async Task GuardAsync(Func<Task> work, string what)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // 窗口关闭：没有界面要更新
        }
        catch (Exception ex)
        {
            GuiLocalLog.Error(what + "没有完成：" + ex.Message);
            if (IsLoaded && !_closing)
                MessageBoxEx.Error(this, what, what + "没有完成。", "请重试；持续出现时请查看事件页。", ex.ToString());
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await GuardAsync(InitializeAsync, "读取当前配置");

    /// <summary>
    /// 读入磁盘上的现有配置（编辑模式带入当前值，GUI-03）。读不出来时提示将被覆盖，不把「配置损坏」当成「未配置」。
    /// </summary>
    internal async Task InitializeAsync()
    {
        if (_initialized) return;
        var load = await Task.Run(() => ConfigStore.Load());
        if (load.Config is { } cfg)
        {
            State.LoadFrom(cfg);
            EditBannerText.Text = "检测到已有配置，已带入当前值。完成向导后会更新并重新应用配置。";
        }
        else if (load.Path.Length > 0 && (load.FileExists || load.RecoveredFromTemp))
        {
            EditBannerText.Text = "当前的配置文件读不出来。完成向导后会用新的配置覆盖它，原文件会先备份。";
        }
        EditBanner.Visibility = EditBannerText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _initialized = true;
        GoTo(WizardStep.Role);
    }

    // ============ 导航 ============

    /// <summary>切到某一步（不做校验；「上一步」与自动跳转用）。执行中的页面不会被切走。</summary>
    internal void GoTo(WizardStep step)
    {
        if (!_pages.TryGetValue(step, out var page)) return;
        var current = _pages[_current];
        if (!ReferenceEquals(current, page))
        {
            if (current.Phase == WizardPagePhase.Executing) return;
            current.Leave();
            _current = step;
            PageHost.Content = page;
            BuildRail();
            RefreshBar();
        }
        // 页面第一次显示要跑进入流程（初始化时停在第 1 步也是第一次显示）；之后每次切换都会跑
        if (_entered.Add(step)) _ = GuardAsync(page.EnterAsync, "加载向导步骤");
    }

    private readonly HashSet<WizardStep> _entered = new();

    private (WizardStep Step, string Title)[] Branch => WizardSteps.Of(State.JoinMode);

    private int CurrentIndex => Array.FindIndex(Branch, s => s.Step == _current);

    /// <summary>角色页选了另一条分支：步骤栏整体切换。</summary>
    internal void SwitchBranch()
    {
        BuildRail();
        RefreshBar();
    }

    private enum RailState { Done, Current, Pending }

    /// <summary>左侧步骤栏始终列出全部步骤：已完成 = 绿色圆 + 白色 ✓，当前 = 蓝色圆 + 序号 + 粗体，未到 = 灰色圆 + 序号。</summary>
    private void BuildRail()
    {
        StepRail.Children.Clear();
        var branch = Branch;
        var current = CurrentIndex;
        _railStates.Clear();
        for (var i = 0; i < branch.Length; i++)
        {
            var state = i < current ? RailState.Done : i == current ? RailState.Current : RailState.Pending;
            _railStates.Add(state == RailState.Done ? "已完成" : state == RailState.Current ? "当前" : "未到");
            StepRail.Children.Add(RailItem(branch[i].Title, i + 1, state));
        }
    }

    private static FrameworkElement RailItem(string title, int number, RailState state)
    {
        var grid = new Grid { Height = 36 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());

        FrameworkElement dot;
        if (state == RailState.Done)
        {
            dot = new StatusIcon { Tone = StatusTone.Success, Glyph = StatusGlyph.Check, Diameter = 20, HorizontalAlignment = HorizontalAlignment.Left };
        }
        else
        {
            var circle = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = state == RailState.Current ? StaticBrushes.Primary : StaticBrushes.Track,
            };
            circle.Child = new TextBlock
            {
                Text = number.ToString(),
                FontSize = Tokens.FontCaption,
                FontWeight = FontWeights.SemiBold,
                Foreground = state == RailState.Current ? Brushes.White : StaticBrushes.TextSecondary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            dot = circle;
        }
        dot.VerticalAlignment = VerticalAlignment.Center;
        var label = new TextBlock
        {
            Text = title,
            FontSize = Tokens.FontBody,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Foreground = state == RailState.Pending ? StaticBrushes.TextSecondary : StaticBrushes.Text,
            FontWeight = state == RailState.Current ? FontWeights.SemiBold : FontWeights.Normal,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(dot);
        grid.Children.Add(label);
        return grid;
    }

    /// <summary>步骤栏当前显示的标题（测试读取）。</summary>
    internal IReadOnlyList<string> RailTitles => Branch.Select(s => s.Title).ToList();

    /// <summary>步骤栏各项的状态（测试读取）：已完成 / 当前 / 未到。</summary>
    internal IReadOnlyList<string> RailStates => _railStates;

    private readonly List<string> _railStates = new();

    /// <summary>主按钮当前文字（测试读取）。</summary>
    internal string PrimaryText => BtnPrimary.Content as string ?? "";

    /// <summary>编辑模式提示条（测试读取）。</summary>
    internal bool EditBannerVisible => EditBanner.Visibility == Visibility.Visible;
    internal string EditBannerTextValue => EditBannerText.Text;

    /// <summary>底部三个按钮当前是否可点（测试读取）。</summary>
    internal (bool Prev, bool Cancel, bool Primary) ButtonsEnabled => (BtnPrev.IsEnabled, BtnCancel.IsEnabled, BtnPrimary.IsEnabled);

    /// <summary>按页面阶段刷新底部按钮栏：每页只有一个主色按钮；执行中「上一步」「取消」不可用；完成后只有「完成」。</summary>
    internal void RefreshBar()
    {
        if (BtnPrimary is null) return; // 构造期 XAML 里的初值触发的事件
        var page = _pages[_current];
        // 走到结果页：配置已经保存，之后关窗不必再问「要放弃吗」
        if (page.Phase == WizardPagePhase.Done) _applied = true;
        switch (page.Phase)
        {
            case WizardPagePhase.Executing:
                BtnPrev.Visibility = Visibility.Visible;
                BtnCancel.Visibility = Visibility.Visible;
                BtnPrev.IsEnabled = false;
                BtnCancel.IsEnabled = false;
                BtnPrimary.IsEnabled = false;
                BtnPrimary.Content = page.PrimaryText ?? "正在应用…";
                FooterHint.Text = ExecutingHint;
                break;
            case WizardPagePhase.Done:
                BtnPrev.Visibility = Visibility.Collapsed;
                BtnCancel.Visibility = Visibility.Collapsed;
                BtnPrimary.IsEnabled = true;
                BtnPrimary.Content = page.PrimaryText ?? "完成";
                FooterHint.Text = "";
                break;
            case WizardPagePhase.Failed:
                BtnPrev.Visibility = Visibility.Visible;
                BtnCancel.Visibility = Visibility.Visible;
                BtnPrev.IsEnabled = true;
                BtnCancel.IsEnabled = true;
                BtnPrimary.IsEnabled = true;
                BtnPrimary.Content = page.PrimaryText ?? "重试";
                FooterHint.Text = "";
                break;
            default:
                BtnPrev.Visibility = Visibility.Visible;
                BtnCancel.Visibility = Visibility.Visible;
                BtnPrev.IsEnabled = CurrentIndex > 0 && !page.IsBusy;
                BtnCancel.IsEnabled = true;
                BtnPrimary.IsEnabled = !page.IsBusy;
                BtnPrimary.Content = page.PrimaryText ?? "下一步";
                FooterHint.Text = page.IsBusy ? page.BusyHint : "";
                break;
        }
    }

    /// <summary>
    /// 主按钮：普通步骤做全量校验后进入下一步；最后一步执行；执行完成后关闭窗口。
    /// 执行中再触发什么也不做（GUI-02：不得重复执行）；完成后的按钮只负责关窗，不会再次执行。
    /// </summary>
    internal async Task<bool> PrimaryAsync()
    {
        if (IsExecuting || _closing) return false;
        var page = _pages[_current];
        if (page.Phase == WizardPagePhase.Done)
        {
            CloseAfterDone();
            return false;
        }
        if (page.Phase == WizardPagePhase.Editing && page.IsBusy) return false;
        var advance = await page.AdvanceAsync();
        if (!advance || IsExecuting || _applied || _closing) return false;
        var index = CurrentIndex + 1;
        if (index >= Branch.Length) return false;
        GoTo(Branch[index].Step);
        return true;
    }

    private async void BtnPrimary_Click(object sender, RoutedEventArgs e) => await GuardAsync(PrimaryAsync, "执行向导");

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (IsExecuting) return;
        var index = CurrentIndex - 1;
        if (index >= 0) GoTo(Branch[index].Step);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (IsExecuting) return;
        Close();
    }

    /// <summary>
    /// 服务端拒绝保存时，把字段级原因送回对应的步骤页；返回没有页面接住的那些（显示在结果区的「详细信息」里），
    /// 并跳到第一个出错的步骤。
    /// </summary>
    internal IReadOnlyList<FieldErrorDto> ShowServerErrors(IReadOnlyList<FieldErrorDto> errors)
    {
        var remaining = new List<FieldErrorDto>();
        var byStep = new Dictionary<WizardStep, List<FieldErrorDto>>();
        foreach (var error in errors)
        {
            if (StepOf(error.Field) is not { } step)
            {
                remaining.Add(error);
                continue;
            }
            if (!byStep.TryGetValue(step, out var list)) byStep[step] = list = new List<FieldErrorDto>();
            list.Add(error);
        }
        foreach (var pair in byStep)
        {
            if (_pages[pair.Key].ShowServerErrors(pair.Value)) continue;
            remaining.AddRange(pair.Value);
        }
        if (byStep.Count > 0) GoTo(byStep.Keys.First());
        return remaining;
    }

    private static WizardStep? StepOf(string field)
    {
        var root = field.Split('.')[0];
        if (root is "Heartbeat" or "Self" or "Peer") return WizardStep.Heartbeat;
        if (root == "Vip") return WizardStep.Vip;
        if (root == "SyncJobs") return WizardStep.Jobs;
        if (root is "Failback" or "GuardedServices") return WizardStep.Switch;
        if (root == "Name") return WizardStep.Confirm;
        return null;
    }

    // ============ 关闭 ============

    /// <summary>走到结果页后点「完成」：此时页面已不在执行态，直接关窗（先解除忙碌、再关闭，GUI-02）。</summary>
    private void CloseAfterDone()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    /// <summary>
    /// 关闭规则（规格 1/2 §4.4）：执行中不可关；第 1 步或没有改过字段直接关；改过要确认，
    /// 「继续配置」是默认焦点。已经走到结果页（配置已保存）时直接放行。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (IsExecuting)
        {
            e.Cancel = true;
            return;
        }
        if (!_applied && State.Modified)
        {
            var abandon = MessageBoxEx.Show(this, new MsgBoxOptions("放弃配置", "要放弃本次配置吗？")
            {
                Supplement = "已填写的内容不会保存。",
                Tone = MsgBoxTone.Warning,
                Buttons = new[]
                {
                    new MsgBoxButton("继续配置", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                    new MsgBoxButton("放弃", true, MsgBoxButtonStyle.Primary),
                },
            });
            if (!abandon)
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        base.OnClosed(e);
    }
}
