using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;

using static Ha.Gui.Tests.WizardThread;

namespace Ha.Gui.Tests;

/// <summary>
/// 配置集群向导（创建支）：骨架、每一步的校验与默认值、保存走服务端、编辑模式不清空配置、
/// 结果如实呈现、关闭行为。全部经假的管道通道与固定的探测结果，不碰本机服务与网卡。
/// </summary>
public class WizardTests
{
    private const string SelfIp = "192.168.1.204";
    private const string Vip = "192.168.1.250";

    private static ClusterConfig PairedConfig(bool peer = true, bool jobs = true)
    {
        var cfg = Samples.Config(peer, jobs);
        cfg.Vip.AdapterName = "以太网";
        return cfg;
    }

    // ============ 骨架 ============

    [Fact]
    public Task 创建支七步_不设欢迎页_步骤栏始终列出全部步骤() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var win = sc.Window;
        Assert.Equal("配置集群", win.Title);
        Assert.Equal(880, win.Width);
        Assert.Equal(600, win.Height);
        Assert.Equal(800, win.MinWidth);
        Assert.Equal(560, win.MinHeight);
        Assert.Equal(new[] { "角色", "环境检查", "心跳网络", "虚拟 IP", "同步任务", "切换设置", "确认并启动" }, win.RailTitles);
        Assert.Equal(WizardStep.Role, sc.Step); // 第 1 步就是选择
        Assert.Equal("当前", win.RailStates[0]);
        Assert.Equal("未到", win.RailStates[6]);
        Assert.False(win.ButtonsEnabled.Prev); // 第 1 步「上一步」不可用

        win.GoTo(WizardStep.Vip);
        await win.EnterCurrentAsync();
        // 走到第 4 步：前三步标已完成、后面三步标未到，总数不变
        Assert.Equal(7, win.RailTitles.Count);
        Assert.Equal(new[] { "已完成", "已完成", "已完成", "当前", "未到", "未到", "未到" }, win.RailStates);
        Assert.True(win.ButtonsEnabled.Prev);
        });

    [Fact]
    public Task 角色页默认选中主节点_选加入现有集群后步骤栏切为加入支四步() => OnUi(() =>
    {
        using var sc = WizardScenario.Create();
        var role = sc.Window.Page<RoleStep>();
        Assert.True(WizardTree.Get<RadioButton>(role, "CardPrimary").IsChecked);
        Assert.False(WizardTree.Get<RadioButton>(role, "CardJoin").IsChecked);

        WizardTree.Get<RadioButton>(role, "CardJoin").IsChecked = true;
        Assert.Equal(new[] { "角色", "环境检查", "连接主节点", "确认并加入" }, sc.Window.RailTitles);
        Assert.True(sc.Window.State.JoinMode);

        WizardTree.Get<RadioButton>(role, "CardStandby").IsChecked = true;
        Assert.Equal(7, sc.Window.RailTitles.Count);
        Assert.False(sc.Window.State.PreferPrimary);
        return Task.CompletedTask;
    });

    // ============ 完成后关闭、只执行一次（GUI-02 / UX-05） ============

    [Fact]
    public Task 向导完成后窗口关闭_且只执行一次() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig(peer: false, jobs: false)).Show();
        await sc.WalkToConfirmAsync();
        sc.ServiceRunning();
        sc.SaveSucceeds();
        var win = sc.Window;
        var confirm = win.Page<ConfirmStep>();

        Assert.Equal("开始保护", win.PrimaryText);
        var running = win.PrimaryAsync();
        Assert.True(win.IsExecuting);
        Assert.Equal("正在应用…", win.PrimaryText);
        Assert.Equal((false, false, false), win.ButtonsEnabled); // 执行中三个按钮都不可用
        Assert.True(sc.ClosingIsCanceled());                      // 执行中关闭被拦下
        Assert.False(await win.PrimaryAsync());                   // 执行中再点主按钮：不重复执行
        Assert.False(await running);

        Assert.Equal(WizardPagePhase.Done, confirm.Phase);
        Assert.Equal("完成", win.PrimaryText);
        Assert.Equal(1, sc.Service.CountOf(Ops.ConfigSave));
        Assert.Equal(1, sc.Service.CountOf(Ops.EngineStart));
        Assert.Equal("配置已生效，集群已启动，正在等待另一台服务器加入。", confirm.ResultText);
        Assert.Equal("ABCD1234", WizardTree.Get<PairCodePanel>(confirm, "PairPanel").CurrentCode);
        Assert.Empty(sc.Boxes);
        Assert.False(sc.ClosingIsCanceled()); // 配置已保存：关窗不再询问

        // 再按主按钮（「完成」）：窗口关闭；之后无论再触发多少次都不会重新执行
        await win.PrimaryAsync();
        Assert.False(win.IsVisible);
        Assert.False(await win.PrimaryAsync());
        Assert.Equal(1, sc.Service.CountOf(Ops.ConfigSave));
        Assert.Equal(1, sc.Service.CountOf(Ops.EngineStart));
        Assert.True(WizardTree.Get<PairCodePanel>(confirm, "PairPanel").HasValidCode); // 假通道不记录签发次数，以面板拿到有效码为准
        });

    [Fact]
    public Task 重试失败后再次执行会重新保存() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig()).Show();
        await sc.WalkToConfirmAsync();
        sc.ServiceRunning();
        sc.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Rejected, "测试：第一次拒绝", null));
        var confirm = sc.Window.Page<ConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);
        Assert.Equal("重试", sc.Window.PrimaryText);
        Assert.Equal((true, true, true), sc.Window.ButtonsEnabled);
        Assert.Equal(1, sc.Service.CountOf(Ops.ConfigSave));

        // 这一步失败：点「重试」重新执行；这次服务接受了
        sc.SaveSucceeds();
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(2, sc.Service.CountOf(Ops.ConfigSave));
        Assert.Equal(WizardPagePhase.Done, confirm.Phase);
        });

    [Fact]
    public Task 服务端拒绝且没有字段清单时_结果区透出服务端的原因() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig(peer: false, jobs: false)).Show();
        await sc.WalkToConfirmAsync();
        sc.ServiceRunning();
        // 拒绝应答只有一句话原因、没有 FieldErrorDto 清单（ControlServer.ValidateConfig 的拒绝形态）
        sc.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
            new PipeFailure(PipeFailureKind.Rejected, "心跳端口须在 1024~65535", null));
        var confirm = sc.Window.Page<ConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);   // 被拒绝：退出执行态，可改字段后重试
        // 服务端的原因进结果区的「详细信息」，不能只剩一句「配置没有保存」（R3G-02）
        Assert.Contains("心跳端口须在 1024~65535", WizardTree.Get<System.Windows.Controls.TextBlock>(confirm, "DetailText").Text);
        // 没有字段级提示时，补救说明不再指向「输入框下方的提示」
        Assert.DoesNotContain("输入框下方", WizardTree.Get<ResultBanner>(confirm, "Banner").Detail);
        });

    // ============ 保存走服务端、带修订号（GUI-04）；编辑模式不清空配置（GUI-03） ============

    [Fact]
    public Task 编辑模式只覆盖向导涉及的字段_其余原样保留_并带上修订号() => OnUi(async () =>
    {
        var cfg = PairedConfig();
        cfg.ConfigRevision = 7;
        cfg.TransferPort = 15491;
        cfg.PeerTransferPort = 15492;
        cfg.TransferAddresses = new List<string> { "10.0.0.5" };
        cfg.Heartbeat.ExtraLinks = new List<HeartbeatLink> { new() { PeerAddress = "10.0.0.5", Port = 5395 } }; // 本机监听地址留空 = 复用主链路
        cfg.Heartbeat.IntervalMs = 1500;
        cfg.Heartbeat.DeadThreshold = 7;
        cfg.Heartbeat.ProbeTimeoutMs = 2500;
        cfg.Heartbeat.WitnessConfirmCount = 4;
        cfg.Heartbeat.WitnessAddresses = new List<string> { "10.0.0.1" };
        cfg.Heartbeat.MaxReplicaLagSec = 30;
        cfg.Heartbeat.FailOnHeartbeatOnly = true;
        cfg.Heartbeat.StopAppsWhenIsolated = false;
        cfg.Heartbeat.WitnessProbeMode = "Tcp";
        cfg.Failback.VerifyBeforeSwitch = false;
        cfg.Failback.DeviationFiles = 7;
        cfg.Failback.PeerStableSec = 111;
        cfg.Failback.ResyncGateSec = 222;
        cfg.Vip.FailoverAdapterName = "以太网 3";
        cfg.Vip.GratuitousArpCount = 9;
        cfg.Vip.NicErrorDelayMs = 3000;
        cfg.Vip.PreventAutoFallback = false;
        cfg.AppMonitor.Enabled = true;
        cfg.AppMonitor.IntervalSec = 77;
        cfg.DiskWarnPercent = 85;
        cfg.EventHooks = new List<EventHookConfig> { new() { Trigger = "Takeover", Command = "cmd /c hook.bat", TimeoutSec = 9 } };
        cfg.Self.Name = "PROD-A";
        using var sc = WizardScenario.Create(cfg).Show();
        await sc.WalkToConfirmAsync();

        sc.ServiceRunning("Primary");
        ClusterConfig? saved = null;
        long? baseRevision = null;
        sc.SaveSucceeds((c, revision) => { saved = c; baseRevision = revision; });
        var confirm = sc.Window.Page<ConfirmStep>();
        WizardTree.Get<TextBox>(confirm, "TbClusterName").Text = "prod-ha";
        await sc.Window.PrimaryAsync();
        Assert.Equal(WizardPagePhase.Done, confirm.Phase);

        Assert.NotNull(saved);
        var request = sc.Service.RequestsOf(Ops.ConfigSave).Single();
        Assert.Equal(7, baseRevision);                // 带上打开时的修订号
        Assert.Equal(7, request.BaseRevision);
        Assert.Equal(7, saved!.ConfigRevision);       // 不归零：修订号由服务端递增

        // 向导明确编辑的字段：按输入写入
        Assert.Equal("prod-ha", saved.Name);
        Assert.Equal(SelfIp, saved.Self.LocalAddress);
        Assert.Equal(5390, saved.Heartbeat.Port);
        Assert.Equal(Vip, saved.Vip.Ip);
        Assert.Equal(24, saved.Vip.PrefixLength);
        Assert.Equal("以太网", saved.Vip.AdapterName);

        // 向导没有覆盖的配置项：原样保留（GUI-03 清单）
        Assert.Equal(15491, saved.TransferPort);
        Assert.Equal(15492, saved.PeerTransferPort);
        Assert.Equal(new[] { "10.0.0.5" }, saved.TransferAddresses);
        Assert.Single(saved.Heartbeat.ExtraLinks);
        Assert.Equal("", saved.Heartbeat.ExtraLinks[0].LocalAddress);
        Assert.Equal(5395, saved.Heartbeat.ExtraLinks[0].Port);
        Assert.Equal(1500, saved.Heartbeat.IntervalMs);
        Assert.Equal(7, saved.Heartbeat.DeadThreshold);
        Assert.Equal(2500, saved.Heartbeat.ProbeTimeoutMs);
        Assert.Equal(4, saved.Heartbeat.WitnessConfirmCount);
        Assert.Equal(new[] { "10.0.0.1" }, saved.Heartbeat.WitnessAddresses);
        Assert.Equal(30, saved.Heartbeat.MaxReplicaLagSec);
        Assert.True(saved.Heartbeat.FailOnHeartbeatOnly);
        Assert.Equal("Tcp", saved.Heartbeat.WitnessProbeMode);
        Assert.Equal("192.168.1.1", saved.Heartbeat.WitnessAddress);
        Assert.False(saved.Failback.VerifyBeforeSwitch);
        Assert.Equal(7, saved.Failback.DeviationFiles);
        Assert.Equal(111, saved.Failback.PeerStableSec);
        Assert.Equal(222, saved.Failback.ResyncGateSec);
        Assert.Equal("以太网 3", saved.Vip.FailoverAdapterName);
        Assert.Equal(9, saved.Vip.GratuitousArpCount);
        Assert.Equal(3000, saved.Vip.NicErrorDelayMs);
        Assert.True(saved.AppMonitor.Enabled);
        Assert.Equal(77, saved.AppMonitor.IntervalSec);
        Assert.Equal(85, saved.DiskWarnPercent);
        Assert.Single(saved.EventHooks);
        Assert.Equal("cmd /c hook.bat", saved.EventHooks[0].Command);
        Assert.Equal("PROD-A", saved.Self.Name);
        Assert.Equal("192.168.1.205", saved.Peer.PeerAddress);
        Assert.Equal("HA-B", saved.Peer.Name);
        Assert.Equal(3, saved.SyncJobs.Count);
        Assert.Equal("replpass", saved.SyncJobs[1].Settings["Password"]);
        Assert.Null(saved.PairingToken);
        Assert.Equal("配置已更新并生效。", confirm.ResultText);
        Assert.Equal(Visibility.Collapsed, WizardTree.Get<PairCodePanel>(confirm, "PairPanel").Visibility);
        });

    [Fact]
    public Task 编辑模式顶部说明已带入当前配置_并列出将更新的项目() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig());
        var win = sc.Window;
        Assert.True(win.EditBannerVisible);
        Assert.Contains("已带入当前值", win.EditBannerTextValue);

        await sc.WalkToConfirmAsync();
        var confirm = win.Page<ConfirmStep>();
        Assert.Equal("与当前配置相同，没有需要更新的项目。", WizardTree.Get<TextBlock>(confirm, "ChangedAreas").Text);

        // 改了虚拟 IP：摘要页列出这次会改掉的部分
        win.GoTo(WizardStep.Vip);
        await win.EnterCurrentAsync();
        var vip = win.Page<VipStep>();
        WizardTree.Get<TextBox>(vip, "TbVip").Text = "192.168.1.251";
        await vip.CheckAsync();
        Assert.True(await win.PrimaryAsync()); // 虚拟 IP → 同步任务
        Assert.True(await win.PrimaryAsync()); // 同步任务 → 切换设置
        await win.EnterCurrentAsync();
        Assert.True(await win.PrimaryAsync()); // 切换设置 → 确认并启动
        await win.EnterCurrentAsync();
        Assert.Equal("与当前配置相比，将更新：虚拟 IP", WizardTree.Get<TextBlock>(confirm, "ChangedAreas").Text);
        });

    [Fact]
    public Task 新配置默认网络隔离时停止受控服务_存量显式关闭的保持不变() => OnUi(async () =>
    {
        // 新配置：默认勾选
        using (var sc = WizardScenario.Create())
        {
            await sc.WalkToConfirmAsync();
            Assert.True(WizardTree.Get<CheckBox>(sc.Window.Page<SwitchStep>(), "ChkIsolated").IsChecked);
            sc.ServiceRunning();
            ClusterConfig? saved = null;
            sc.SaveSucceeds((c, _) => saved = c);
            await sc.Window.PrimaryAsync();
            Assert.True(saved!.Heartbeat.StopAppsWhenIsolated);
            Assert.Equal(0, sc.Service.RequestsOf(Ops.ConfigSave).Single().BaseRevision); // 首次配置：没有修订号
            Assert.Equal(0, saved.ConfigRevision);
        }
        // 已有配置里显式写了 false：保持不变
        var existing = PairedConfig();
        existing.Heartbeat.StopAppsWhenIsolated = false;
        using (var sc = WizardScenario.Create(existing))
        {
            await sc.WalkToConfirmAsync();
            Assert.False(WizardTree.Get<CheckBox>(sc.Window.Page<SwitchStep>(), "ChkIsolated").IsChecked);
        }
        });

    [Fact]
    public Task 任务清单按差异套用_保留向导打开期间从对端同步来的任务() => OnUi(async () =>
    {
        var existing = PairedConfig(jobs: false);
        existing.SyncJobs = new List<SyncJobDefinition>
        {
            new() { Id = "keep", Kind = SyncKind.Files, Name = "保留", Settings = new Dictionary<string, string> { ["sourceDir"] = @"C:\a" } },
            new() { Id = "remove", Kind = SyncKind.Files, Name = "移除", Settings = new Dictionary<string, string> { ["sourceDir"] = @"C:\b" } },
        };
        using var sc = WizardScenario.Create(existing);
        await sc.WalkToConfirmAsync();
        var state = sc.Window.State;
        state.Jobs.RemoveAll(j => j.Id == "remove");
        state.Jobs.Add(new SyncJobDefinition { Id = "added", Kind = SyncKind.MySql, Name = "新增", Settings = new Dictionary<string, string> { ["Host"] = "127.0.0.1" } });

        // 向导打开期间，对端同步来了一个新任务：保存时以磁盘上的最新配置为基底
        var onDisk = ConfigStore.TryLoad()!;
        onDisk.SyncJobs.Add(new SyncJobDefinition { Id = "from-peer", Kind = SyncKind.PostgreSql, Name = "对端同步来的", Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1" } });
        ConfigStore.Save(onDisk);
        var revisionOnDisk = ConfigStore.TryLoad()!.ConfigRevision;

        sc.ServiceRunning();
        ClusterConfig? saved = null;
        sc.SaveSucceeds((c, _) => saved = c);
        await sc.Window.PrimaryAsync();
        Assert.Equal(new[] { "keep", "from-peer", "added" }, saved!.SyncJobs.Select(j => j.Id));
        Assert.Equal(revisionOnDisk, sc.Service.RequestsOf(Ops.ConfigSave).Single().BaseRevision);
        });

    // ============ 网卡与心跳地址（GUI-07 / UX-14） ============

    [Fact]
    public Task 编辑模式按已配置的心跳地址选中网卡_原地址不在本机时醒目标注() => OnUi(async () =>
    {
        var nics = new List<WizardNic>
        {
            new("以太网", SelfIp, 24, 1_000_000_000, "192.168.1.1", Virtual: false),
            new("以太网 3", "192.168.1.206", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        };
        var cfg = PairedConfig();
        cfg.Self.LocalAddress = "192.168.1.206";
        using (var sc = WizardScenario.Create(cfg, nics))
        {
            sc.Window.GoTo(WizardStep.Heartbeat);
            await sc.Window.EnterCurrentAsync();
            var page = sc.Window.Page<HeartbeatStep>();
            var combo = WizardTree.Get<ComboBox>(page, "CbHeartbeat");
            Assert.Equal(1, combo.SelectedIndex); // 不是枚举到的第一块
            Assert.Contains("192.168.1.206", WizardTree.TextOf(((ComboBoxItem)combo.SelectedItem).Content));
            Assert.Equal("192.168.1.206", sc.Window.State.HeartbeatIp);
            Assert.Contains("1 Gbps", WizardTree.Get<TextBlock>(page, "HeartbeatStatus").Text);
        }

        cfg.Self.LocalAddress = "10.0.0.9"; // 这块网卡已经不在本机
        using (var sc = WizardScenario.Create(cfg, nics))
        {
            sc.Window.GoTo(WizardStep.Heartbeat);
            await sc.Window.EnterCurrentAsync();
            var page = sc.Window.Page<HeartbeatStep>();
            Assert.Equal(-1, WizardTree.Get<ComboBox>(page, "CbHeartbeat").SelectedIndex);
            Assert.Contains("不在本机已连接的网卡上", WizardTree.Get<TextBlock>(page, "HeartbeatStatus").Text);
            Assert.Equal("10.0.0.9", sc.Window.State.HeartbeatIp); // 不静默换成别的网卡
            Assert.False(await sc.Window.PrimaryAsync());
            Assert.Equal(WizardStep.Heartbeat, sc.Step);
            Assert.Equal("请选择心跳地址", WizardTree.Get<FieldHint>(page, "HeartbeatError").Error);
        }
        });

    [Fact]
    public void 断开的网卡不列出_有线在前虚拟网卡在后()
    {
        var raw = new List<RawNic>
        {
            new("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", true, new List<(string, int)> { ("172.20.0.5", 20) }, null, 10_000_000_000),
            new("以太网 2", "Intel(R) Ethernet Connection", false, new List<(string, int)> { ("192.168.1.222", 24) }, "192.168.1.1", 1_000_000_000),
            new("以太网", "Intel(R) I219-LM", true, new List<(string, int)> { ("192.168.1.204", 24), ("169.254.10.20", 16) }, "192.168.1.1", 1_000_000_000),
            new("Loopback Pseudo-Interface 1", "", true, new List<(string, int)> { ("127.0.0.1", 8) }, null, -1),
        };
        var selected = WizardNics.Select(raw);
        Assert.Equal(new[] { SelfIp, "172.20.0.5" }, selected.Select(n => n.Ip));
        Assert.False(selected[0].Virtual);
        Assert.True(selected[1].Virtual);
        Assert.Equal("已连接 · 1 Gbps", selected[0].StatusText);
    }

    [Fact]
    public Task 虚拟IP绑定网卡默认跟随心跳网卡_已配置的网卡仍在本机时保留() => OnUi(async () =>
    {
        var nics = new List<WizardNic>
        {
            new("以太网", SelfIp, 24, 1_000_000_000, "192.168.1.1", Virtual: false),
            new("以太网 3", "192.168.1.206", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        };
        using (var sc = WizardScenario.Create(nics: nics))
        {
            sc.Window.GoTo(WizardStep.Heartbeat);
            await sc.Window.EnterCurrentAsync();
            sc.Window.GoTo(WizardStep.Vip);
            await sc.Window.EnterCurrentAsync();
            Assert.Equal("以太网", WizardTree.TextOf(WizardTree.Get<ComboBox>(sc.Window.Page<VipStep>(), "CbVipAdapter").SelectedItem));
        }
        var cfg = PairedConfig();
        cfg.Vip.AdapterName = "以太网 3";
        using (var sc = WizardScenario.Create(cfg, nics))
        {
            sc.Window.GoTo(WizardStep.Heartbeat);
            await sc.Window.EnterCurrentAsync();
            sc.Window.GoTo(WizardStep.Vip);
            await sc.Window.EnterCurrentAsync();
            Assert.Equal("以太网 3", WizardTree.TextOf(WizardTree.Get<ComboBox>(sc.Window.Page<VipStep>(), "CbVipAdapter").SelectedItem));
        }
        });

    [Fact]
    public Task 见证地址默认取所选网卡的网关_测试结果写在字段下方() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(ping: ip => new PingOutcome(ip == "192.168.1.1", 12));
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<HeartbeatStep>();
        var witness = WizardTree.Get<TextBox>(page, "TbWitness");
        Assert.Equal("192.168.1.1", witness.Text);

        await page.TestWitnessAsync();
        var result = WizardTree.Get<InlineResult>(page, "WitnessResult");
        Assert.Equal("可达（12 毫秒）", result.Text);

        witness.Text = "10.9.9.9";
        await page.TestWitnessAsync();
        Assert.Contains("没有响应", WizardTree.Get<InlineResult>(page, "WitnessResult").Text);
        });

    [Fact]
    public Task 可选的对端心跳地址_测试连通按先ping后连端口出结论_并写入对端地址() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(ping: ip => new PingOutcome(ip == "192.168.1.205", 1));
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<HeartbeatStep>();
        var peer = WizardTree.Get<TextBox>(page, "TbPeer");
        var result = WizardTree.Get<InlineResult>(page, "PeerResult");

        peer.Text = "192.168.1.205";
        Assert.Empty(result.Text); // 改了地址，上次的结果作废
        await page.TestPeerAsync();
        Assert.Equal("可达（HotHA 已响应）", result.Text);

        peer.Text = SelfIp;
        page.ValidateAll();
        Assert.False(page.IsValid());
        Assert.Equal("对端心跳地址不能是本机地址", WizardTree.Get<FieldHint>(page, "PeerError").Error);
        peer.Text = "192.168.1.205";

        Assert.True(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.Vip, sc.Step);
        Assert.Equal("192.168.1.205", sc.Window.State.PeerHeartbeatAddress);
        });

    // ============ 虚拟 IP（GUI-05 / GUI-06） ============

    [Fact]
    public Task 虚拟IP等于本机网卡地址被拒_默认建议值避开本机地址() => OnUi(async () =>
    {
        // 本机网卡地址末位恰好是 .250：建议值不能是 .250，也不能是本机任何一块网卡的地址
        var nics = new List<WizardNic>
        {
            new("以太网", "192.168.1.250", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
            new("以太网 3", "192.168.1.207", 24, 1_000_000_000, "192.168.1.1", Virtual: false),
        };
        var local = new List<string> { "192.168.1.250", "192.168.1.207", "192.168.1.222" };
        using var sc = WizardScenario.Create(nics: nics, localAddresses: local).Show();
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        sc.Window.GoTo(WizardStep.Vip);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<VipStep>();
        var box = WizardTree.Get<TextBox>(page, "TbVip");
        Assert.Equal("192.168.1.251", box.Text);
        Assert.True(page.CheckPassed);

        box.Text = "192.168.1.250"; // 既是心跳地址，也是本机网卡的地址
        Assert.False(page.ValidateAll());
        Assert.Equal("虚拟 IP 不能和心跳地址相同", WizardTree.Get<FieldHint>(page, "VipError").Error);
        foreach (var mine in new[] { "192.168.1.207", "192.168.1.222" }) // 另一块网卡的地址、已断开的网卡仍持有的地址
        {
            box.Text = mine;
            Assert.False(page.ValidateAll());
            Assert.Equal("虚拟 IP 不能与本机网卡地址相同", WizardTree.Get<FieldHint>(page, "VipError").Error);
        }
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.Vip, sc.Step);
        });

    [Fact]
    public Task 虚拟IP不得等于心跳地址或对端地址_且须与心跳同网段() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        sc.Window.GoTo(WizardStep.Vip);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<VipStep>();
        var box = WizardTree.Get<TextBox>(page, "TbVip");
        var error = WizardTree.Get<FieldHint>(page, "VipError");

        box.Text = SelfIp;
        page.ValidateAll();
        Assert.Equal("虚拟 IP 不能和心跳地址相同", error.Error);

        sc.Window.State.PeerHeartbeatAddress = "192.168.1.205";
        box.Text = "192.168.1.205";
        page.ValidateAll();
        Assert.Equal("虚拟 IP 不能和对端地址相同", error.Error);

        box.Text = "10.1.2.250";
        page.ValidateAll();
        Assert.Equal("虚拟 IP 必须和心跳地址在同一个网段（当前心跳地址 192.168.1.204/24）", error.Error);

        box.Text = "300.1.1.1";
        page.ValidateAll();
        Assert.Equal("请输入 IPv4 地址，例如 192.168.1.250", error.Error);

        var prefix = WizardTree.Get<TextBox>(page, "TbVipPrefix");
        prefix.Text = "7";
        page.ValidateAll();
        Assert.Equal("请输入 8 到 32 之间的前缀长度，通常是 24", WizardTree.Get<FieldHint>(page, "PrefixError").Error);
        });

    [Fact]
    public Task 运行中的集群重跑向导_占用检查不阻断() => OnUi(async () =>
    {
        // 备节点重跑向导：虚拟 IP 正是集群在用的那个，由对端持有（ping 有响应）
        // 集群的虚拟 IP 与另一个有人应答的地址 .253 都能 ping 通
        using var sc = WizardScenario.Create(PairedConfig(), ping: ip => new PingOutcome(ip == Vip || ip == "192.168.1.253", 1)).Show();
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        sc.Window.GoTo(WizardStep.Vip);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<VipStep>();
        Assert.True(page.CheckPassed);
        Assert.Contains("集群正在使用的虚拟 IP", page.ResultText);
        Assert.True(await sc.Window.PrimaryAsync()); // 不被占用检查卡住

        // 换成另一个有人应答的地址：仍算被占用
        sc.Window.GoTo(WizardStep.Vip);
        WizardTree.Get<TextBox>(page, "TbVip").Text = "192.168.1.253";
        await page.CheckAsync();
        Assert.False(page.CheckPassed);
        Assert.Equal("已被其他设备占用，请换一个地址", page.ResultText);
        });

    [Fact]
    public Task 本机持有虚拟IP时显示已配置在本机网卡上() => OnUi(async () =>
    {
        var local = new List<string> { SelfIp, "192.168.1.222", Vip };
        using var sc = WizardScenario.Create(PairedConfig(), localAddresses: local, ping: _ => new PingOutcome(true, 1));
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        sc.Window.GoTo(WizardStep.Vip);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<VipStep>();
        Assert.True(page.CheckPassed);
        Assert.Equal("已经配置在本机网卡上，可以继续使用", page.ResultText);
        });

    // ============ 环境检查（GUI-26 / UX-41） ============

    [Fact]
    public Task 环境检查十三项_HotHA自己占用的端口判为通过() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(ping: ip => new PingOutcome(ip == "192.168.1.1", 2));
        sc.Probes.DbClientTools = () => new List<string> { "MySQL", "PostgreSQL" }; // 13 项全部通过的干净机器
        sc.Service.Ports = PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
        {
            // 旧版服务不带 self 标记：按属主是本服务 / 传输端口的属主是 PID 4 判为自身占用
            new("UDP", 5390, Free: false, Owner: "PID 4321（Ha.Agent）", Self: false),
            new("TCP", 5391, Free: false, Owner: "PID 4（http.sys 内核监听：HttpListener 服务端口属正常形态，netsh http show servicestate 可查注册方）", Self: false),
        });
        sc.Window.GoTo(WizardStep.Preflight);
        await sc.WaitPreflightAsync();
        var page = sc.Window.Page<PreflightStep>();
        var items = page.Items;
        Assert.Equal(13, items.Count);
        Assert.Equal(0, page.BlockerCount);
        Assert.Contains(items, i => i!.Name == "心跳端口 UDP 5390" && i.Level == PreflightLevel.Pass);
        Assert.Contains(items, i => i!.Name == "传输端口 TCP 5391" && i.Level == PreflightLevel.Pass && i.Detail == "由 HotHA 自己使用，不算冲突");
        Assert.Contains(items, i => i!.Name == "HotHA 后台服务" && i.Level == PreflightLevel.Pass);
        Assert.Contains(items, i => i!.Name == ".NET Framework" && i.Level == PreflightLevel.Pass && i.Detail.Length > 0);
        Assert.Contains("13 项检查全部通过", WizardTree.Texts(page));
        Assert.True(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.Heartbeat, sc.Step);
        });

    [Fact]
    public Task 环境检查有阻断项时不进入下一步_红条说明还有几项_重新检查后放行() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        sc.Service.Ports = PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
        {
            new("UDP", 5390, Free: true, Owner: "", Self: false),
            new("TCP", 5391, Free: false, Owner: "PID 3030（mysql）", Self: false),
        });
        sc.Window.GoTo(WizardStep.Preflight);
        await sc.WaitPreflightAsync();
        var page = sc.Window.Page<PreflightStep>();
        Assert.Equal(1, page.BlockerCount);
        var blocked = page.Items.Single(i => i!.IsBlocker)!;
        Assert.Equal("被 mysql 占用。请停用该程序，或换一个传输端口。", blocked.Detail); // 说明列一行以内放得下
        Assert.Contains(WizardTree.Texts(page), t => t.StartsWith("13 项检查完成：1 项必须解决", StringComparison.Ordinal));

        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.Preflight, sc.Step);
        Assert.Contains("还有 1 项必须解决，请按说明处理后重新检查。", WizardTree.Texts(page));

        sc.Service.Ports = PipeResult<IReadOnlyList<PortProbeRow>>.Success(new List<PortProbeRow>
        {
            new("UDP", 5390, Free: true, Owner: "", Self: false),
            new("TCP", 5391, Free: true, Owner: "", Self: false),
        });
        await page.RunCheckAsync();
        Assert.Equal(0, page.BlockerCount);
        Assert.True(await sc.Window.PrimaryAsync());
        });

    [Fact]
    public Task 服务没有运行是阻断项_并写明原因与办法() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(serviceUp: false);
        sc.Window.GoTo(WizardStep.Preflight);
        await sc.WaitPreflightAsync();
        var page = sc.Window.Page<PreflightStep>();
        var service = page.Items.Single(i => i!.Name == "HotHA 后台服务")!;
        Assert.Equal(PreflightLevel.Block, service.Level);
        Assert.Contains("HotHA 服务没有运行", service.Detail);
        Assert.Contains("启动", service.Detail);
        Assert.False(await sc.Window.PrimaryAsync());
        });

    [Fact]
    public Task 填了对端地址时环境检查追加与对端的连通性() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(ping: ip => new PingOutcome(ip == "192.168.1.205", 2));
        sc.Window.State.PeerHeartbeatAddress = "192.168.1.205";
        sc.Window.GoTo(WizardStep.Preflight);
        await sc.WaitPreflightAsync();
        var page = sc.Window.Page<PreflightStep>();
        Assert.Equal(14, page.Items.Count);
        var peer = page.Items.Single(i => i!.Name == "与对端的连通性")!;
        Assert.Equal(PreflightLevel.Pass, peer.Level);
        Assert.Equal("可达（HotHA 已响应）", peer.Detail);

        // 对端 ping 不通：警告，不阻断
        sc.Probes.Ping = (_, _) => new PingOutcome(false, 0);
        await page.RunCheckAsync();
        peer = page.Items.Single(i => i!.Name == "与对端的连通性")!;
        Assert.Equal(PreflightLevel.Warn, peer.Level);
        Assert.Equal(0, page.BlockerCount);
        });

    [Fact]
    public void 端口占用判定的边界()
    {
        Assert.True(WizardRules.IsSelfOccupied(new PortProbeRow("UDP", 5390, false, "", true), 5391));
        Assert.True(WizardRules.IsSelfOccupied(new PortProbeRow("UDP", 5390, false, "PID 4321（Ha.Agent）", false), 5391));
        Assert.True(WizardRules.IsSelfOccupied(new PortProbeRow("TCP", 5391, false, "PID 4（http.sys …）", false), 5391));
        Assert.False(WizardRules.IsSelfOccupied(new PortProbeRow("TCP", 5392, false, "PID 4（http.sys …）", false), 5391));
        Assert.False(WizardRules.IsSelfOccupied(new PortProbeRow("UDP", 5391, false, "PID 4（http.sys …）", false), 5391));
        Assert.False(WizardRules.IsSelfOccupied(new PortProbeRow("TCP", 5391, false, "PID 3030（mysql）", false), 5391));

        Assert.Equal(PreflightLevel.Warn, WizardPreflight.PortItem("传输端口 TCP 5391", false, null, 5391).Level);
        var blocked = WizardPreflight.PortItem("心跳端口 UDP 5390", true,
            new PortProbeRow("UDP", 5390, false, "未知进程（试绑定被拒但 netstat 未见监听，可能是权限不足）", false), 5391);
        Assert.Equal(PreflightLevel.Block, blocked.Level);
        Assert.Contains("其他程序", blocked.Detail);
    }

    // ============ 行内校验（UX-15 / GUI-17） ============

    [Fact]
    public Task 端口校验范围与服务端一致() => OnUi(() =>
    {
        foreach (var ok in new[] { "1", "1023", "1024", "500", "5390", "65535", " 5390 " })
            Assert.Null(WizardRules.PortError(ok)); // 首尾空白不算内容
        foreach (var bad in new[] { "", "0", "65536", "70000", "-1", "abc", "5 390", "1.5" })
            Assert.NotNull(WizardRules.PortError(bad));
        Assert.Equal("请输入 1 到 65535 之间的端口", WizardRules.PortError("0"));
        return Task.CompletedTask;
    });

    [Fact]
    public Task 校验错误显示在字段下方_提交时焦点落在第一个出错字段() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        sc.Window.GoTo(WizardStep.Heartbeat);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<HeartbeatStep>();
        var port = WizardTree.Get<TextBox>(page, "TbHeartbeatPort");
        var witness = WizardTree.Get<TextBox>(page, "TbWitness");
        port.Text = "70000";
        witness.Text = "999.1.1.1";

        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.Heartbeat, sc.Step);
        Assert.Equal("请输入 1 到 65535 之间的端口", WizardTree.Get<FieldHint>(page, "PortError").Error);
        Assert.Equal("请输入 IPv4 地址（例如 192.168.1.1），或留空", WizardTree.Get<FieldHint>(page, "WitnessError").Error);
        Assert.True(WizardTree.Get<FieldHint>(page, "PortError").Visibility == Visibility.Visible);
        Assert.True(WizardTree.Get<TextBox>(page, "TbHeartbeatPort").IsVisible);
        Assert.Same(port, FocusManager.GetFocusedElement(sc.Window)); // 两个字段同时出错：焦点在第一个
        // 修正后立即消失
        port.Text = "5390";
        page.ValidateAll();
        Assert.Equal("", WizardTree.Get<FieldHint>(page, "PortError").Error);

        // 心跳端口 500 与服务端口范围一致，放行（GUI-17：不再比服务端宽或窄）
        witness.Text = "192.168.1.1";
        port.Text = "500";
        Assert.True(page.IsValid());
        });

    [Fact]
    public Task 输入停顿后做格式检查_配对码自动转大写并分组() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        sc.Window.State.JoinMode = true;
        sc.Window.GoTo(WizardStep.JoinConnect);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<JoinConnectStep>();
        var code = WizardTree.Get<TextBox>(page, "TbJoinCode");
        code.Text = "kb7q";
        StaContext.Pump();
        Assert.Equal("KB7Q", code.Text);
        code.Text = "kb7q-2m9d";
        Assert.Equal("KB7Q-2M9D", code.Text);
        Assert.Equal("KB7Q2M9D", sc.Window.State.JoinCode);
        Assert.Null(WizardRules.PairCodeError(code.Text));
        code.Text = "KB7Q-2M9";
        Assert.Equal("请输入主节点显示的 8 位配对码", WizardRules.PairCodeError(code.Text));
        });

    [Fact]
    public void 文本规则()
    {
        Assert.Equal("ABCD-EFGH", WizardRules.FormatPairCode("ABCDEFGH"));
        WizardRules.FormatPairCodeInput("KB7Q-2M9", 5, out var caret);
        Assert.Equal(4, caret); // 连字符之后的位置映射到第四个字符之后：接着输入的字符排在连字符前面
        Assert.Equal("KB7Q", WizardRules.FormatPairCodeInput("kb7q", 4, out _));
        Assert.Null(WizardRules.ClusterNameError("prod-ha-01"));
        Assert.Equal("请输入集群名", WizardRules.ClusterNameError(" "));
        Assert.Equal("集群名只能包含字母、数字和连字符，32 个字符以内", WizardRules.ClusterNameError("prod ha"));
        Assert.Equal("集群名只能包含字母、数字和连字符，32 个字符以内", WizardRules.ClusterNameError("集群"));
        Assert.NotNull(WizardRules.ClusterNameError(new string('a', 33)));

        Assert.Equal(new[] { "192.168.1.250", "192.168.1.251", "192.168.1.252" }, WizardRules.SuggestVips("192.168.1.204", 24));
        Assert.Equal(new[] { "192.168.1.251", "192.168.1.252" }, WizardRules.SuggestVips("192.168.1.250", 24));
        Assert.Equal(new[] { "10.0.0.250", "10.0.0.251", "10.0.0.252" }, WizardRules.SuggestVips("10.0.4.20", 8)); // 网段 10.0.0.0/8，主机位 250
        Assert.Equal(new[] { "192.168.1.126" }, WizardRules.SuggestVips("192.168.1.65", 25));
        Assert.Empty(WizardRules.SuggestVips("bad", 24));
    }

    // ============ 结果如实呈现（GUI-15） ============

    [Fact]
    public Task 引擎没有启动时如实报告失败_不说已启动() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig()).Show();
        await sc.WalkToConfirmAsync();
        sc.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot
        {
            EngineRunning = false, EngineState = "Stopped", TransitionError = "心跳端口 5390 被其他程序占用",
        });
        sc.Service.OnRun = (_, _) => PipeResult<bool>.Success(true); // 启动指令应答成功，但引擎实际没起来
        sc.SaveSucceeds();
        var confirm = sc.Window.Page<ConfirmStep>();
        confirm.EngineWaitSeconds = 0;
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);
        Assert.Equal("应用配置失败：集群引擎没有启动。", confirm.ResultText);
        Assert.Contains("心跳端口 5390 被其他程序占用。", WizardTree.Get<ResultBanner>(confirm, "Banner").Detail);
        Assert.Contains("日志目录：", WizardTree.Get<TextBlock>(confirm, "DetailText").Text);
        Assert.DoesNotContain(WizardTree.Texts(confirm), t => t.Contains("集群已启动") || t.Contains("配置已生效"));
        Assert.Equal(Visibility.Collapsed, WizardTree.Get<PairCodePanel>(confirm, "PairPanel").Visibility);
        Assert.Null(WizardTree.Get<PairCodePanel>(confirm, "PairPanel").CurrentCode); // 不出示配对码
        Assert.Equal("重试", sc.Window.PrimaryText);
        });

    [Fact]
    public Task 服务没有运行时如实报告只保存到本机_不出示配对码() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig(peer: false, jobs: false)).Show();
        await sc.WalkToConfirmAsync();
        // 预检之后服务停了：保存连不上，只写本机文件
        sc.Service.Status = PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
        sc.Service.OnSave = null;
        var confirm = sc.Window.Page<ConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardPagePhase.Done, confirm.Phase);
        Assert.Equal("配置已保存，但 HotHA 服务没有运行，保护还没有开始。", confirm.ResultText);
        Assert.Equal(Visibility.Visible, WizardTree.Get<StackPanel>(confirm, "ResultActions").Visibility);
        Assert.Equal(Visibility.Collapsed, WizardTree.Get<PairCodePanel>(confirm, "PairPanel").Visibility);
        Assert.Equal(0, sc.Service.CountOf(Ops.EngineStart));
        Assert.Null(WizardTree.Get<PairCodePanel>(confirm, "PairPanel").CurrentCode);
        // 保存流程对向导是静默的：结论只在向导的结果区呈现一次，不再另弹消息框
        Assert.Empty(sc.Boxes);
        Assert.Contains(WizardTree.Texts(confirm), t => t.Contains("HotHA 服务没有运行"));
        Assert.DoesNotContain(WizardTree.Texts(confirm), t => t.Contains("集群已启动"));
        Assert.NotNull(ConfigStore.TryLoad()); // 本机文件确实写进去了
        });

    [Fact]
    public Task 保存超时如实说可能仍在保存_不说成服务端拒绝() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig()).Show();
        await sc.WalkToConfirmAsync();
        sc.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 15 秒没有回应", null));
        sc.Service.ConfigGet = PipeResult<ClusterConfig?>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
        var confirm = sc.Window.Page<ConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);
        Assert.Equal("配置有没有保存还不能确认。", confirm.ResultText);
        Assert.Contains("不要重复操作", WizardTree.Get<ResultBanner>(confirm, "Banner").Detail);
        var texts = WizardTree.Texts(confirm);
        Assert.DoesNotContain(texts, t => t.Contains("服务没有接受") || t.Contains("拒绝"));
        Assert.Contains(texts, t => t.Contains("尚未确认是否已保存"));
        Assert.Equal(0, sc.Service.CountOf(Ops.EngineStart));
        });

    [Fact]
    public Task 保存被拒绝时字段级原因回到对应输入框下方() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig()).Show();
        await sc.WalkToConfirmAsync();
        // 服务端拒绝并给出字段级原因（新版服务的结构化应答）
        sc.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
            new PipeFailure(PipeFailureKind.Rejected, "配置没有通过校验", "Heartbeat.Port：心跳端口须在 1024~65535"),
            new ControlResponse
            {
                Ok = false,
                Error = "配置没有通过校验",
                ConfigSave = new ConfigSaveResultDto
                {
                    Errors = new List<FieldErrorDto>
                    {
                        new("Heartbeat.Port", "心跳端口须在 1024~65535"), new("Vip.Ip", "虚拟 IP 不可用"), new("TransferPort", "传输端口与另一台不一致"),
                    },
                },
            });
        var confirm = sc.Window.Page<ConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardStep.Heartbeat, sc.Step); // 回到出错的步骤
        var heartbeat = sc.Window.Page<HeartbeatStep>();
        Assert.Equal("心跳端口须在 1024~65535", WizardTree.Get<FieldHint>(heartbeat, "PortError").Error);
        Assert.Equal("虚拟 IP 不可用", WizardTree.Get<FieldHint>(sc.Window.Page<VipStep>(), "VipError").Error);
        // 定位不到的字段留在结果区
        Assert.Contains("传输端口与另一台不一致", WizardTree.Get<TextBlock>(confirm, "DetailText").Text);
        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);
        });

    // ============ 关闭行为（规格 1/2 §4.4） ============

    [Fact]
    public Task 没改过字段直接关闭_改过要确认且继续配置是默认() => OnUi(async () =>
    {
        using (var sc = WizardScenario.Create().Show())
        {
            sc.Window.Close();
            Assert.False(sc.Window.IsVisible);
            Assert.Empty(sc.Boxes);
        }

        using var modified = WizardScenario.Create().Show();
        modified.Window.GoTo(WizardStep.Heartbeat);
        await modified.Window.EnterCurrentAsync();
        WizardTree.Get<TextBox>(modified.Window.Page<HeartbeatStep>(), "TbHeartbeatPort").Text = "5391";
        modified.Window.Close();
        Assert.True(modified.Window.IsVisible); // 选了「继续配置」：不关
        var box = Assert.Single(modified.Boxes);
        Assert.Equal("要放弃本次配置吗？", box.Instruction);
        Assert.Equal(new[] { "继续配置", "放弃" }, box.Buttons!.Select(b => b.Text));
        Assert.True(box.Buttons![0].IsCancel); // Esc / 默认焦点在「继续配置」
        Assert.Equal(MsgBoxButtonStyle.Primary, box.Buttons[1].Style);

        modified.Answer = true;
        modified.Window.Close();
        Assert.False(modified.Window.IsVisible);
        });

    [Fact]
    public Task 上一步返回后已填内容保留() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        await sc.WalkToConfirmAsync();
        sc.Window.GoTo(WizardStep.Switch);
        await sc.Window.EnterCurrentAsync();
        WizardTree.Get<CheckBox>(sc.Window.Page<SwitchStep>(), "ChkIsolated").IsChecked = false;
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.Window.EnterCurrentAsync();

        // 「上一步」回到切换设置：勾选状态还在
        Assert.True(WizardTree.Get<Button>(sc.Window, "BtnPrev").IsEnabled);
        WizardTree.Get<Button>(sc.Window, "BtnPrev").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await sc.Window.EnterCurrentAsync();
        Assert.Equal(WizardStep.Switch, sc.Step);
        Assert.False(WizardTree.Get<CheckBox>(sc.Window.Page<SwitchStep>(), "ChkIsolated").IsChecked);
        Assert.False(sc.Window.State.StopWhenIsolated);
        });

    // ============ 任务表（UX-13） ============

    [Fact]
    public Task 任务目标列对数据库任务有内容_不出现冒号斜杠占位() => OnUi(async () =>
    {
        var cfg = PairedConfig(jobs: false);
        cfg.SyncJobs = new List<SyncJobDefinition>
        {
            new() { Id = "f", Kind = SyncKind.Files, Name = "文件", Settings = new Dictionary<string, string> { ["sourceDir"] = @"C:\HotHA\data", ["targetDir"] = "" } },
            new() { Id = "m", Kind = SyncKind.MySql, Name = "库", Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1", ["port"] = "3306" } },
            new() { Id = "s", Kind = SyncKind.SqlServer, Name = "实例", Settings = new Dictionary<string, string> { ["Instance"] = @"SERVER\SQLEXPRESS", ["Database"] = "appdb" } },
            new() { Id = "p", Kind = SyncKind.PostgreSql, Name = "PG", Settings = new Dictionary<string, string> { ["host"] = "10.0.0.9", ["port"] = "5433" } },
        };
        using var sc = WizardScenario.Create(cfg).Show();
        sc.Window.GoTo(WizardStep.Jobs);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<JobsStep>();
        Assert.Equal(new[] { @"C:\HotHA\data（两端同路径）", "127.0.0.1:3306", @"SERVER\SQLEXPRESS · appdb", "10.0.0.9:5433" }, page.Targets);
        var texts = WizardTree.Texts(WizardTree.Get<ListBox>(page, "JobList"));
        Assert.Contains("SERVER\\SQLEXPRESS · appdb", texts);
        Assert.DoesNotContain(texts, t => t is ":" or "/" or "、、");
        Assert.Equal(4, texts.Count(t => t == "待启动")); // 状态列恒为「待启动」
        });

    [Fact]
    public Task 自动扫描在服务没有运行时如实说明() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        sc.Window.GoTo(WizardStep.Jobs);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<JobsStep>();
        sc.Service.Scan = PipeResult<IReadOnlyList<DbInstanceRow>>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
        await page.ScanAsync();
        Assert.Equal("自动扫描需要 HotHA 服务正在运行。可以先手动添加。", WizardTree.Get<InlineResult>(page, "ScanResult").Text);

        sc.Service.Scan = PipeResult<IReadOnlyList<DbInstanceRow>>.Success(new List<DbInstanceRow> { new("mysql", "MySQL80", 3306, "8.0.46", "服务名") });
        await page.ScanAsync();
        Assert.Contains("发现 1 个数据库实例", WizardTree.Get<InlineResult>(page, "ScanResult").Text);
        Assert.Contains("MySQL · MySQL80（端口 3306） · 版本 8.0.46", WizardTree.Texts(page));
        });

    // ============ 界面文字与布局（验收项 #1 #5 #15 #16） ============

    [Fact]
    public Task 向导各步不出现内部名词与禁用说法_每页最多一个主色按钮_无横向滚动条() => OnUi(async () =>
    {
        string[] banned =
        {
            "Primary", "Standby", "Negotiating", "cluster.json", "hotha-control", "Token", "一次性码",
            "群集", "主机", "备机", "活动 IP", "浮动 IP", "倒换", "升主", "切回", "切返", "job.", "config.save",
            "engine.start", "镜像", "仲裁", "安装向导",
        };
        using var sc = WizardScenario.Create(PairedConfig()).Show(800, 560);
        var win = sc.Window;
        foreach (var step in new[] { WizardStep.Role, WizardStep.Preflight, WizardStep.Heartbeat, WizardStep.Vip, WizardStep.Jobs, WizardStep.Switch, WizardStep.Confirm })
        {
            win.GoTo(step);
            await win.EnterCurrentAsync();
            if (step == WizardStep.Preflight) await sc.WaitPreflightAsync();
            StaContext.Pump();
            var page = WizardTree.CurrentPage(win);
            var texts = WizardTree.Texts(win);
            foreach (var word in banned)
                Assert.False(texts.Any(t => t.Contains(word)), $"{step}：界面出现了「{word}」：{string.Join(" | ", texts.Where(t => t.Contains(word)))}");
            Assert.InRange(Tree.PrimarySolidButtonCount(page), 0, 1);
            Assert.True(Tree.Of<ScrollViewer>(page).All(s => s.ScrollableWidth == 0), $"{step}：出现了横向滚动条");
        }
        // 需要改字段才有的错误文案也不含禁用词
        var rules = new[]
        {
            WizardRules.PortError("x")!, WizardRules.PrefixError("x")!, WizardRules.ClusterNameError("x x")!,
            WizardRules.PairCodeError("x")!, WizardRules.JobTarget(new SyncJobDefinition()),
        };
        foreach (var text in rules)
            foreach (var word in banned)
                Assert.False(text.Contains(word), $"{text} 含「{word}」");
        });

    [Fact]
    public Task 默认尺寸与最小尺寸下内容不被裁出窗口() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create(PairedConfig()).Show(880, 600);
        var win = sc.Window;
        foreach (var size in new[] { (880.0, 600.0), (800.0, 560.0) })
        {
            StaContext.Invoke(() => Tree.Layout(win, size.Item1, size.Item2));
            foreach (var step in new[] { WizardStep.Role, WizardStep.Preflight, WizardStep.Heartbeat, WizardStep.Vip, WizardStep.Jobs, WizardStep.Switch, WizardStep.Confirm })
            {
                win.GoTo(step);
                await win.EnterCurrentAsync();
                StaContext.Pump();
                // 底部按钮栏整行在窗口内、可点
                var primary = WizardTree.Get<Button>(win, "BtnPrimary");
                var bounds = primary.TransformToAncestor(win).TransformBounds(new Rect(new Size(primary.ActualWidth, primary.ActualHeight)));
                Assert.True(bounds.Bottom <= win.ActualHeight && bounds.Right <= win.ActualWidth, $"{size} {step}：主按钮被裁出窗口");
                Assert.True(win.ButtonsEnabled.Primary || win.Page<PreflightStep>().IsBusy);
            }
        }
        });
}
