using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 主窗口与服务层的行为回归：快捷键门控（GUI-30）、隐藏后不重绘（GUI-37）、配置读失败的防抖（GUI-42）、
/// 单飞与关窗取消、切换前按最新快照核对（GUI-43）、保存配置的分级提示（GUI-18、GUI-DECISIONS 2.1）、
/// 操作记录进事件页、清除显示的水位（GUI-32）、不可用按钮的原因提示。
/// </summary>
public class MainWindowBehaviorTests
{
    private static T Field<T>(object obj, string name)
    {
        var f = obj.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {name} 不存在");
        return (T)(f.GetValue(obj) ?? throw new InvalidOperationException($"字段 {name} 为 null"));
    }

    /// <summary>把场景摆到指定状态、按给定尺寸上屏布局，再交给检查函数。</summary>
    private static void With(string state, double width, double height, Action<Scenario> body)
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, state);
            Tree.Layout(scenario.Window, width, height);
            body(scenario);
        });
    }

    private static void SetHidden(MainWindow window, bool hidden) =>
        typeof(MainWindow).GetField("_hidden", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(window, hidden);

    // ============ GUI-30 ============

    [Theory]
    [InlineData("服务未运行")]
    [InlineData("引擎已停止")]
    [InlineData("尚未接管")]
    [InlineData("未配置")]
    [InlineData("协商中")]
    [InlineData("等待对端加入")]
    public void 切换不可用时Ctrl加S被拦下_不弹确认框也不下发操作(string state)
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: true);
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, state);
            var window = scenario.Window;
            // 同一个判断点：命令本身不可用 ⇔ 快捷键被拦下 ⇔ 工具提示里有原因
            Assert.False(window.Commands.Switch!.CanExecute(null), $"{state}：切换命令不应可用（{window.View?.BadgeText}）");
            var reason = window.UnavailableReason(window.Commands.Switch, null);
            Assert.False(string.IsNullOrWhiteSpace(reason), $"{state}：没有写出不可用原因");

            Assert.True(window.TryShortcut(ModifierKeys.Control, Key.S));
            window.TryShortcut(ModifierKeys.None, Key.F5);
            Assert.Empty(answered.Shown);
            Assert.Empty(scenario.UnexpectedBoxes);
            Assert.Equal(0, scenario.Service.Calls.Count(c => c.Op != Ops.Status && c.Op != Ops.Logs && c.Op != Ops.Stats));
        });
    }

    [Theory]
    [InlineData("服务未运行")]
    [InlineData("引擎已停止")]
    public void 维护模式不可用时Ctrl加I与Ctrl加O被拦下(string state)
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: true);
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, state);
            var window = scenario.Window;
            Assert.False(window.Commands.ToggleMaintenance!.CanExecute(null));
            window.TryShortcut(ModifierKeys.Control, Key.I);
            window.TryShortcut(ModifierKeys.Control, Key.O);
            Assert.Empty(answered.Shown);
            Assert.Empty(scenario.UnexpectedBoxes);
            Assert.Equal(0, scenario.Service.Calls.Count(c => c.Op is Ops.MaintenanceOn or Ops.MaintenanceOff));
        });
    }

    [Fact]
    // 规格 §5.8：维护期间手动切换不受影响
    public void 维护模式不拦手动切换()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: false);
        StaContext.InvokeAsync(() =>
        {
            States.Apply(scenario, "维护模式");
            StaContext.Invoke(() => scenario.Window.TryShortcut(ModifierKeys.Control, Key.S));
            return Task.CompletedTask;
        });
        var box = answered.Shown.Single();
        Assert.Equal("接管", box.Title);
    }

    [Fact]
    public void 主节点按Ctrl加S_走与按钮相同的切换确认()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: false);
        StaContext.InvokeAsync(() =>
        {
            States.Apply(scenario, "保护中");
            StaContext.Invoke(() => scenario.Window.TryShortcut(ModifierKeys.Control, Key.S));
            return Task.CompletedTask;
        });
        var shown = answered.Shown.Single();
        Assert.Equal("切换", shown.Title);
        Assert.Equal("确定要切换到另一台服务器吗？", shown.Instruction);
        Assert.Contains("等待数据同步追平", shown.Supplement);   // 计划内切换先排空数据，耗时随数据滞后变化，不再写固定的「3 到 10 秒」
        Assert.Equal(0, scenario.Service.CountOf(Ops.Failover));   // 用户点了取消
    }

    // ============ GUI-37 ============

    [Fact]
    public void 隐藏到通知区域后轮询只拉状态不重绘页面()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, "保护中");
            var window = scenario.Window;
            var overview = Field<OverviewPage>(window, "_overview");
            var roleBefore = overview.SelfCard.Current!.RoleText;
            var statusCalls = scenario.Service.CountOf(Ops.Status);
            var logsCalls = scenario.Service.CountOf(Ops.Logs);

            SetHidden(window, true);
            // 状态变了：本机成了备节点。窗口不可见，页面不该重绘
            var standby = Samples.Protecting(primary: false);
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(standby);
            StaContext.InvokeAsync(() => window.RefreshNowAsync());
            Assert.Equal(statusCalls + 1, scenario.Service.CountOf(Ops.Status));   // 托盘提示要的只是状态
            Assert.Equal(logsCalls, scenario.Service.CountOf(Ops.Logs));           // 不拉事件
            Assert.Equal(roleBefore, overview.SelfCard.Current!.RoleText);

            // 重新显示后补上
            SetHidden(window, false);
            StaContext.InvokeAsync(() => window.RefreshNowAsync());
            Assert.Equal("备节点", overview.SelfCard.Current!.RoleText);
            Assert.Equal(logsCalls + 1, scenario.Service.CountOf(Ops.Logs));
        });
    }

    // ============ GUI-42 ============

    [Fact]
    public void 配置文件瞬时读不到时保留上一轮配置_连续失败才按未配置处理()
    {
        using var scenario = new Scenario();
        StaContext.InvokeAsync(async () =>
        {
            States.Apply(scenario, "保护中");
            var window = scenario.Window;
            var path = ConfigStore.DefaultPath;
            var backup = await File.ReadAllTextAsync(path);

            // 服务端替换配置文件的一瞬间文件缺失
            File.Delete(path);
            await window.RefreshNowAsync();
            await window.RefreshNowAsync();
            Assert.NotNull(window.Config);
            Assert.Equal("保护中", window.View!.BadgeText);
            Assert.DoesNotContain(window.View.Alerts, a => a.What == "读取集群配置失败");

            await window.RefreshNowAsync();
            Assert.Null(window.Config);
            Assert.Equal("未配置", window.View.BadgeText);

            // 文件在但读不出来：保留上一轮配置并标注读取失败
            await File.WriteAllTextAsync(path, backup);
            await window.RefreshNowAsync();
            Assert.Equal("保护中", window.View.BadgeText);
            await File.WriteAllTextAsync(path, "{ 这不是一份合法的配置");
            await window.RefreshNowAsync();
            Assert.Equal("保护中", window.View.BadgeText);                            // 不闪「未配置」
            Assert.Contains(Tree.Texts(Field<AlertBar>(window, "AlertBar")), t => t.Contains("读取集群配置失败"));   // 如实标注在告警条
        });
    }

    // ============ 单飞 / 取消 ============

    [Fact]
    public void 同一命令单飞_执行中再次触发不下发第二次()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: true);
        StaContext.InvokeAsync(async () =>
        {
            States.Apply(scenario, "保护中");
            var window = scenario.Window;
            scenario.Service.LatencyMs = 400;
            scenario.Service.OnRun = (op, req) => PipeResult<bool>.Success(true);

            window.Commands.Switch!.Execute(null);
            Assert.Contains(scenario.Service.Calls, c => c.Op == Ops.Status);   // 先拉了最新状态
            var statusAfterFirst = scenario.Service.CountOf(Ops.Status);
            // 第一笔还在等状态：从这一刻起同一入口就不可用，再次触发什么都不做
            Assert.False(window.Commands.Switch.CanExecute(null));
            Assert.NotNull(window.UnavailableReason(window.Commands.Switch, null));
            window.Commands.Switch.Execute(null);
            window.TryShortcut(ModifierKeys.Control, Key.S);
            Assert.False(window.Commands.ToggleMaintenance!.CanExecute(null));
            Assert.False(window.Commands.ForceTakeover!.CanExecute(null));
            // 确认框还没回答：不显示「正在切换」
            Assert.Equal(Visibility.Collapsed, Field<Controls.BusyBar>(window, "BusyBar").Visibility);
            Assert.Empty(answered.Shown);

            // 等到确认框出现（服务模拟 400ms 延迟）
            for (var i = 0; i < 20 && answered.Shown.Count == 0; i++) await Task.Delay(100);
            Assert.Single(answered.Shown);
            await Task.Delay(100);
            // 已确认、指令在途：提示条说明在做什么与大约多久，同一入口保持不可用
            var busy = Field<Controls.BusyBar>(window, "BusyBar");
            Assert.Equal(Visibility.Visible, busy.Visibility);
            Assert.Contains("正在切换", Tree.Texts(busy).Single());
            Assert.Contains("请勿重复操作", Tree.Texts(busy).Single());
            Assert.False(window.Commands.Switch.CanExecute(null));
            window.Commands.Switch.Execute(null);

            for (var i = 0; i < 30 && scenario.Service.CountOf(Ops.Failover) == 0; i++) await Task.Delay(100);
            for (var i = 0; i < 30 && busy.Visibility == Visibility.Visible; i++) await Task.Delay(100);
            Assert.Equal(statusAfterFirst + 1, scenario.Service.CountOf(Ops.Status));   // 第二次触发连状态都没再拉；+1 是收尾的那轮刷新
            Assert.Equal(1, scenario.Service.CountOf(Ops.Failover));
            Assert.True(window.Commands.Switch.CanExecute(null));                // 结束后恢复
            Assert.Equal(Visibility.Collapsed, busy.Visibility);
        });
        Assert.Single(answered.Shown);
        Assert.Empty(scenario.UnexpectedBoxes);
        Assert.Contains(OperationLog.Snapshot(), r => r.Action == "切换" && r.Success);
    }

    [Fact]
    public void 关窗即取消在途调用()
    {
        using var scenario = new Scenario();
        StaContext.InvokeAsync(async () =>
        {
            States.Apply(scenario, "保护中");
            scenario.Service.LatencyMs = 300;
            var refreshing = scenario.Window.RefreshNowAsync();
            scenario.Window.Close();
            await refreshing;   // 不抛、不挂
        });
    }

    // ============ 切换 / 强制切换 ============

    [Fact]
    public void 切换入口按最新快照核对角色_备节点视角是接管()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: true);
        StaContext.InvokeAsync(() =>
        {
            States.Apply(scenario, "保护中");                 // 界面还是主节点
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(Samples.Protecting(primary: false));   // 最新：已是备节点
            scenario.Service.OnRun = (op, req) => PipeResult<bool>.Success(true);
            scenario.Window.Commands.Switch!.Execute(null);
            return Task.CompletedTask;
        });
        Assert.Equal("确定要让本机接管吗？", answered.Shown.Single().Instruction);
        Assert.Equal(0, scenario.Service.CountOf(Ops.Failover));
        Assert.Equal(1, scenario.Service.CountOf(Ops.TakeoverGuarded));
    }

    [Fact]
    public void 切换被数据一致性检查阻断时_给出仍然切换的危险确认()
    {
        using var scenario = new Scenario();
        using var answered = new Answered(answer: true);
        StaContext.InvokeAsync(() =>
        {
            States.Apply(scenario, "保护中");
            scenario.Service.OnRun = (op, req) => req.Force
                ? PipeResult<bool>.Success(true)
                : PipeResult<bool>.Fail(new PipeFailure(PipeFailureKind.Rejected,
                    "被动侧存在偏差——3 个多余/更新文件（阈值 0）: [文件目录同步] 3 个: a.txt。倒换会让这些旧写入升正", null));
            scenario.Window.Commands.Switch!.Execute(null);
            return Task.CompletedTask;
        });
        var danger = answered.Dangers.Single();
        Assert.Equal("仍然切换", danger.ConfirmWord);
        Assert.Contains(danger.Consequences, c => c.Contains("被本机数据覆盖"));
        Assert.Contains("被覆盖的对端数据无法恢复", danger.Irreversible);
        var failovers = scenario.Service.RequestsOf(Ops.Failover).ToList();
        Assert.Equal(2, failovers.Count);
        Assert.False(failovers[0].Force);
        Assert.True(failovers[1].Force);
        Assert.Contains(OperationLog.Snapshot(), r => r.Action == "强制切换" && r.Success);
    }

    [Fact]
    public void 备节点且对端失联时强制接管可用_其余情形置灰并写原因()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            var window = scenario.Window;
            States.Apply(scenario, "保护中");
            Assert.False(window.Commands.ForceTakeover!.CanExecute(null));
            var reason = window.UnavailableReason(window.Commands.ForceTakeover, null);
            Assert.Contains("只有本机是备节点", reason);
            Assert.Contains("强制接管", reason!);

            States.Apply(scenario, "备节点");
            reason = window.UnavailableReason(window.Commands.ForceTakeover, null)!;
            Assert.Contains("在线场景请用「切换」", reason);

            States.Apply(scenario, "尚未接管");
            Assert.True(window.Commands.ForceTakeover.CanExecute(null));
            Assert.Null(window.UnavailableReason(window.Commands.ForceTakeover, null));
        });
    }

    // ============ 保存配置（GUI-18 / GUI-DECISIONS 2.1） ============

    private static void PrepareSave(Scenario scenario, long revision = 7)
    {
        StaContext.InvokeAsync(() =>
        {
            var cfg = Samples.Config();
            cfg.ConfigRevision = revision;
            scenario.WriteConfig(cfg);
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(Samples.Protecting());
            return scenario.Window.RefreshNowAsync();
        });
    }

    [Fact]
    public void 只改任务时提示已保存并生效_不弹窗_并带上修订号()
    {
        using var scenario = new Scenario();
        using var answered = new Answered();
        PrepareSave(scenario);
        var results = new List<ConfigSaveResultDto?>();
        scenario.Service.OnSave = (cfg, baseRev) =>
        {
            results.Add(new ConfigSaveResultDto { ProvidersReloadedOnly = true });
            return PipeResult<ConfigSaveResultDto?>.Success(results[^1]);
        };
        var (toastVisible, toastText) = StaContext.Invoke(() =>
        {
            scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz");
            var toast = Field<TextBlock>(scenario.Window, "ToastText");
            return (toast.Visibility, toast.Text);
        });

        Assert.Empty(answered.Shown);
        Assert.Equal(Visibility.Visible, toastVisible);
        Assert.Equal("已保存并生效", toastText);
        var save = scenario.Service.RequestsOf(Ops.ConfigSave).Single();
        Assert.Equal(7, save.BaseRevision);                                           // 带上编辑所基于的修订号
        Assert.False(save.Config!.SyncJobs.First(j => j.Id == "files-biz").Enabled);   // 只套用了这一处改动
        Assert.Equal(3, save.Config.SyncJobs.Count);
    }

    [Fact]
    public void 改了集群参数时提示集群已重新加载()
    {
        using var scenario = new Scenario();
        using var answered = new Answered();
        PrepareSave(scenario);
        scenario.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true });
        var toastText = StaContext.Invoke(() =>
        {
            scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz");
            return Field<TextBlock>(scenario.Window, "ToastText").Text;
        });
        Assert.Empty(answered.Shown);
        Assert.Equal("已保存，集群已重新加载", toastText);
    }

    [Fact]
    public void 需重启服务的修改询问立即重启还是稍后()
    {
        using var scenario = new Scenario();
        using (var answered = new Answered(answer: false))
        {
            PrepareSave(scenario);
            scenario.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { RestartRequired = true });
            StaContext.Invoke(() => scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz"));
            var box = answered.Shown.Single();
            Assert.Contains("要重启 HotHA 服务才完全生效", box.Instruction);
            Assert.Contains(box.Buttons!, b => b.Text == "立即重启" && b.Affirm);
            Assert.Contains(box.Buttons!, b => b.Text == "稍后" && b.IsCancel);
        }
    }

    [Fact]
    public void 服务端拒绝时显示字段级原因而不是笼统的请修正后重试()
    {
        using var scenario = new Scenario();
        using var answered = new Answered();
        PrepareSave(scenario);
        scenario.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Rejected, "配置校验未通过",
            "Vip.Ip：必须与本机心跳地址同网段"), new ControlResponse
        {
            Ok = false,
            Error = "配置校验未通过",
            ConfigSave = new ConfigSaveResultDto { Errors = new List<FieldErrorDto> { new("Vip.Ip", "必须与本机心跳地址同网段") } },
        });
        StaContext.Invoke(() => scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz"));
        var box = answered.Shown.Single();
        Assert.Equal(MsgBoxTone.Error, box.Tone);
        Assert.Equal("配置没有保存：服务没有接受这次修改。", box.Instruction);
        Assert.Contains("必须与本机心跳地址同网段", box.Supplement);
        Assert.Contains("Vip.Ip：", box.Detail);   // 字段路径只进详细信息
        Assert.Contains(OperationLog.Snapshot(), r => !r.Success && r.Action.StartsWith("停用同步任务"));
    }

    [Fact]
    public void 保存超时不再说成服务端拒绝_回读确认后如实告知()
    {
        using var scenario = new Scenario();
        using (var answered = new Answered())
        {
            PrepareSave(scenario, revision: 7);
            scenario.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 15000ms 超时", "timeout"));
            // 回读：修订号已经前进 → 确认已保存
            var current = Samples.Config();
            current.ConfigRevision = 8;
            scenario.Service.ConfigGet = PipeResult<ClusterConfig?>.Success(current);
            StaContext.Invoke(() => scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz"));
            var box = answered.Shown.Single();
            Assert.Equal("配置已经保存。", box.Instruction);
            Assert.DoesNotContain("拒绝", box.Instruction + box.Supplement);
            Assert.Contains(OperationLog.Snapshot(), r => r.Action.StartsWith("停用同步任务") && r.Success && r.Detail.Contains("回读确认"));
        }

        using var second = new Scenario();
        using var answered2 = new Answered();
        PrepareSave(second, revision: 7);
        second.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 15000ms 超时", "timeout"));
        second.Service.ConfigGet = PipeResult<ClusterConfig?>.Success(Samples.Config());   // 修订号没动
        StaContext.Invoke(() => second.Window.Commands.ToggleJobEnabled!.Execute("files-biz"));
        var box2 = answered2.Shown.Single();
        Assert.Contains("等待服务回应超时", box2.Instruction);
        Assert.Contains("不要重复保存", box2.Supplement);
        Assert.DoesNotContain("修正后重试", box2.Instruction + box2.Supplement);   // GUI-18 的旧文案
    }

    [Fact]
    public void 服务连不上时只写本机配置并明示未生效()
    {
        using var scenario = new Scenario();
        using var answered = new Answered();
        PrepareSave(scenario);
        scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Fail(
            new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
        StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
        StaContext.Invoke(() => scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz"));
        var box = answered.Shown.Single();
        Assert.Equal("已保存到本机，还没有生效。", box.Instruction);
        Assert.Contains("服务启动后自动生效", box.Supplement);
        Assert.False(ConfigStore.TryLoad()!.SyncJobs.First(j => j.Id == "files-biz").Enabled);
    }

    // ============ 操作记录 / 事件页 ============

    [Fact]
    public void 写操作在事件页留下操作记录_含时间用户操作与结果()
    {
        using var scenario = new Scenario();
        PrepareSave(scenario);
        scenario.Service.OnSave = (cfg, b) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { ProvidersReloadedOnly = true });
        StaContext.InvokeAsync(async () =>
        {
            scenario.Window.Commands.ToggleJobEnabled!.Execute("files-biz");
            // 命令链的收尾刷新含一次真正的异步跳转（配置读取在线程池上，R3G-10）：泵到它落地，
            // 再做一次显式刷新让事件页并入操作记录（期间 _polling 守卫会让紧跟着的刷新空跑）
            var deadline = DateTime.Now + TimeSpan.FromSeconds(5);
            while (Field<bool>(scenario.Window, "_polling") && DateTime.Now < deadline) StaContext.Pump();
            await scenario.Window.RefreshNowAsync();
        });
        var (record, trace) = StaContext.Invoke(() =>
        {
            var events = Field<EventsPage>(scenario.Window, "_events");
            var all = string.Join(" || ", events.VisibleItems().Select(e => $"[{e.Kind}/{e.Source}]{e.Message}"));
            var found = events.VisibleItems().FirstOrDefault(e => e.Kind == EventKind.Operation && e.Message.Contains("停用同步任务"));
            return (found, $"count={events.Count} ops={string.Join(";", scenario.Service.Calls.Select(c => c.Op))} log={scenario.Dump()} boxes={scenario.UnexpectedBoxes.Count} events={all}");
        });
        Assert.True(record is not null, trace);
        Assert.Empty(scenario.UnexpectedBoxes);
        Assert.Contains(OperationLog.UserName, record.Message);
        Assert.Contains("成功", record.Message);
        Assert.Contains("已保存并生效", record.Message);
        Assert.Equal(EventSource.Console, record.Source);
        Assert.Contains(OperationLog.Snapshot(), r => r.Action == "停用同步任务「文件目录同步」" && r.Success && r.User == OperationLog.UserName);
    }

    [Fact]
    public void 事件页清除显示后旧事件不再回来()
    {
        using var scenario = new Scenario();
        PrepareSave(scenario);
        scenario.Service.Events = PipeResult<IReadOnlyList<EventLineDto>>.Success(Samples.Events().ToList());
        StaContext.InvokeAsync(async () =>
        {
            await scenario.Window.RefreshNowAsync();
            var events = Field<EventsPage>(scenario.Window, "_events");
            Assert.True(events.Count > 0, scenario.Dump());
            Field<CommandButton>(events, "BtnClear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, events.Count);

            // 下一轮轮询服务端又把同样的尾段送来
            await scenario.Window.RefreshNowAsync();
            await scenario.Window.RefreshNowAsync();
            Assert.Equal(0, events.Count);
        });
    }

    // ============ 防呆 ============

    [Fact]
    public void 不可用的入口置灰并在工具提示里写出原因()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, "未配置");
            var window = scenario.Window;
            window.Navigate(PageKind.Tasks);
            window.UpdateLayout();
            var tasks = Field<TasksPage>(window, "_tasks");
            var add = Field<DropDownButton>(tasks, "AddButton");
            Assert.False(add.IsEnabled);
            Assert.StartsWith("还没有配置集群", add.ToolTip as string);
            var scan = Field<CommandButton>(tasks, "ScanButton");
            Assert.StartsWith("还没有配置集群", scan.DisabledReason);

            var force = Field<ContextMenu>(window, "_switchMenu").Items.OfType<MenuItem>().First();
            Assert.False(force.IsEnabled);
            Assert.False(string.IsNullOrEmpty(force.ToolTip as string), "dump=" + scenario.Dump() + " boxes=" + scenario.UnexpectedBoxes.Count);

            // 维护模式按钮在引擎停止时置灰、原因写引擎
            States.Apply(scenario, "引擎已停止");
            var maint = Field<CommandButton>(window, "_btnMaint");
            Assert.False(maint.IsEnabled);
            Assert.Equal("集群引擎没有运行", maint.DisabledReason);
        });
    }

    [Fact]
    public void 设置页没有配置时依赖配置的分组置灰_控制台与备份仍可用()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, "未配置");
            var window = scenario.Window;
            Tree.Layout(window, 1366, 728);
            window.Navigate(PageKind.Settings);
            window.UpdateLayout();
            StaContext.Pump();
            var list = Field<ListBox>(Field<SettingsPage>(window, "_settings"), "GroupList");
            var containers = Enumerable.Range(0, list.Items.Count)
                .Select(i => (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(i)).ToList();
            Assert.False(containers[0].IsEnabled);   // 心跳与网络
            Assert.StartsWith("还没有配置集群", containers[0].ToolTip as string);
            Assert.Equal("控制台", ((SettingsGroup)list.Items[7]).Name);
            Assert.Equal("备份与危险操作", ((SettingsGroup)list.Items[8]).Name);
            Assert.True(containers[7].IsEnabled);    // 控制台
            Assert.True(containers[8].IsEnabled);    // 备份与危险操作
            Assert.Contains(Tree.Texts(window), t => t == "控制台");   // 自动退到第一个可用分组
        });
    }

    [Fact]
    public void 事件页默认显示后台服务事件_最新在上()
    {
        // 回归：时间范围「全部时间」的 Tag 曾被当成 0 分钟，事件页默认什么都筛不出来
        With("保护中", 1366, 728, scenario =>
        {
            var window = scenario.Window;
            window.Navigate(PageKind.Events);
            window.UpdateLayout();
            StaContext.Pump();
            var events = Field<EventsPage>(window, "_events");
            var visible = events.VisibleItems();
            Assert.True(visible.Count >= 4, string.Join(" || ", visible.Select(e => $"[{e.Kind}/{e.Source}]{e.TimeText} {e.Message}")));
            // 控制台自己的本地事件是进程级的（别的用例留下的也在这里），这里只核对后台服务的四条
            visible = visible.Where(e => e.Source == EventSource.Service).ToList();
            Assert.True(visible.Count == 4, string.Join(" || ", visible.Select(e => $"[{e.Kind}/{e.Source}]{e.TimeText} {e.Message}")) +
                " || tail=" + string.Join(" || ", scenario.Service.Events.Value!.Select(e => $"{e.Time:HH:mm:ss} {e.Message}")) +
                " || log=" + scenario.Dump());
            Assert.Equal("心跳正常：对端 192.168.1.205 在线，丢包 0.0%", visible[0].Message);
            Assert.Equal("数据库复制正常：延迟 0 秒", visible[^1].Message);
            Assert.Null(events.Filter.MaxAge);
            Assert.Equal(events.VisibleItems().Count, Tree.Of<ListBoxItem>(window).Count());
            Assert.Contains(Tree.Texts(window), t => t == "后台服务");
        });
    }

    [Fact]
    public void 概览页最近事件随刷新出现()
    {
        With("保护中", 1366, 728, scenario =>
        {
            var overview = Field<OverviewPage>(scenario.Window, "_overview");
            Assert.Contains(Tree.Texts(Field<System.Windows.Controls.StackPanel>(overview, "RecentList")), t => t.Contains("心跳正常：对端"));
        });
    }

    [Fact]
    public void 待配对时告警条给出出示配对码的入口()
    {
        using var scenario = new Scenario();
        StaContext.Invoke(() =>
        {
            States.Apply(scenario, "等待对端加入");
            var bar = Field<AlertBar>(scenario.Window, "AlertBar");
            Assert.Contains(Tree.Of<Button>(bar).Select(b => b.Content as string), t => t == "出示配对码");
            Assert.Contains(Tree.Texts(bar), t => t.Contains("等待另一台服务器加入"));
        });
    }
}
