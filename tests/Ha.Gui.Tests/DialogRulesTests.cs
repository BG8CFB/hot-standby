using System.IO;
using System.Windows;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Core.Models;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 对话框族与设置页背后的纯逻辑（不碰界面、不碰本机状态）：各分组的校验与读写、附加心跳链路规则、分页锚点、
/// 备份文件读写与恢复方案、字段路径映射、任务说明、数字字段。
/// </summary>
public class DialogRulesTests
{
    // ================= 心跳与网络 =================

    [Fact]
    public void 心跳与网络_回填与写回一致_修改后能看出不同()
    {
        var cfg = Samples.Config();
        cfg.Heartbeat.IntervalMs = 1500;
        cfg.Heartbeat.PeerPort = null;
        var input = NetworkInput.From(cfg);
        Assert.Equal("1.5", input.IntervalSec);
        Assert.Empty(input.Validate());
        Assert.True(input.SameAs(cfg));
        var roundTrip = new ClusterConfig();
        input.ApplyTo(roundTrip);
        Assert.Equal(1500, roundTrip.Heartbeat.IntervalMs);
        Assert.Equal(cfg.Name, roundTrip.Name);
        Assert.Equal(cfg.Peer.PeerAddress, roundTrip.Peer.PeerAddress);
        Assert.Equal(cfg.Self.PeerAddress, roundTrip.Self.PeerAddress);     // 对端地址的两份副本保持一致
        Assert.Null(roundTrip.Heartbeat.PeerPort);
        input.ClusterName = "changed";
        Assert.False(input.SameAs(cfg));
    }

    [Fact]
    public void 心跳与网络_端口相同与地址格式不对都拦下_留空的对端端口表示同本机()
    {
        var input = new NetworkInput
        {
            HeartbeatPort = "5391", TransferPort = "5391", PeerAddress = "999.1.1.1",
            PeerPort = "abc", PeerTransferPort = "",
            TransferAddresses = "192.168.1.2;not-ip",
        };
        var errors = input.Validate();
        Assert.Contains(errors, e => e.Key == SettingsField.TransferPort && e.Message == "传输端口不能与心跳端口相同");
        Assert.Contains(errors, e => e.Key == SettingsField.PeerAddress);
        Assert.Contains(errors, e => e.Key == SettingsField.PeerPort);
        Assert.Contains(errors, e => e.Key == SettingsField.TransferAddresses);
        Assert.DoesNotContain(errors, e => e.Key == SettingsField.PeerTransferPort);   // 留空合法
        var cfg = new ClusterConfig();
        input.ClusterName = "c";
        input.HeartbeatPort = "5390";
        input.PeerAddress = "";
        input.PeerPort = "";
        input.TransferAddresses = "";
        input.ApplyTo(cfg);
        Assert.Null(cfg.Heartbeat.PeerPort);
        Assert.Null(cfg.PeerTransferPort);
        Assert.Empty(cfg.TransferAddresses);
        Assert.Equal("", cfg.Peer.PeerAddress);
    }

    [Fact]
    public void 端口下界与统一校验器和向导一致_1024以下不比配置校验更严()   // GUI-17 / R3G-14
    {
        // 界面口径 = ConfigValidator / 向导（1~65535）：离线保存、对端同步采纳的存量配置可以有 1024 以下的端口，
        // 界面拦在 1024 会让这类合法配置无法应用本组的任何修改。服务端 config.save 的 1024 预检是后端遗留的
        // 更严口径（待后端波次对齐），真被它拒绝时原因经结果区/消息框透出（R3G-02）
        Assert.Empty(new NetworkInput { ClusterName = "c", HeartbeatPort = "500", TransferPort = "1023" }.Validate());
        Assert.Contains(new NetworkInput { HeartbeatPort = "0" }.Validate(), e => e.Key == SettingsField.HeartbeatPort);
        Assert.Contains(new NetworkInput { TransferPort = "65536" }.Validate(), e => e.Key == SettingsField.TransferPort);
    }

    [Fact]
    public void 附加心跳链路_地址端口规则_与主心跳或已有链路相同都拦下()
    {
        var main = new HeartbeatLink { LocalAddress = "192.168.1.204", PeerAddress = "192.168.1.205", Port = 5390 };
        var existing = new HeartbeatLink { LocalAddress = "10.0.0.1", PeerAddress = "10.0.0.2", Port = 5390 };
        Assert.Empty(HeartbeatLinkRules.Validate("", "10.0.0.9", "", new[] { existing, main }, 5390, "192.168.1.204", "192.168.1.205"));
        Assert.Contains(HeartbeatLinkRules.Validate("x", "10.0.0.9", "", new[] { existing }, 5390, "", "").Select(e => e.Key), k => k == "Local");
        Assert.Contains(HeartbeatLinkRules.Validate("", "10.0.0.9", "70000", new[] { existing }, 5390, "", "").Select(e => e.Key), k => k == "Port");
        // 与已有链路完全相同（端口留空 = 同主心跳端口）
        Assert.Contains(HeartbeatLinkRules.Validate("", "10.0.0.9", "5391", new[] { new HeartbeatLink { PeerAddress = "10.0.0.9", Port = 5391 } }, 5390, "192.168.1.204", "")
            .Select(e => e.Message), m => m.Contains("已经有一条相同"));
        // 与主心跳完全相同
        Assert.Contains(HeartbeatLinkRules.Validate("192.168.1.204", "192.168.1.205", "5390", Array.Empty<HeartbeatLink>(), 5390, "192.168.1.204", "192.168.1.205")
            .Select(e => e.Message), m => m.Contains("与主心跳完全相同"));
        var link = HeartbeatLinkRules.Build(" 10.0.0.1 ", " 10.0.0.2 ", "");
        Assert.Equal("10.0.0.1", link.LocalAddress);
        Assert.Null(link.Port);
    }

    // ================= 仲裁见证 =================

    [Fact]
    public void 仲裁见证_勾选框存的是反面_留空的延迟上限表示不限制()
    {
        var cfg = Samples.Config();
        cfg.Heartbeat.FailOnHeartbeatOnly = true;
        cfg.Heartbeat.MaxReplicaLagSec = 30;
        cfg.Heartbeat.WitnessProbeMode = "Tcp";
        var input = WitnessInput.From(cfg);
        Assert.False(input.ConfirmBeforeTakeover);
        Assert.Equal("30", input.MaxReplicaLagSec);
        Assert.True(input.UseTcp);
        Assert.Empty(input.Validate());
        var roundTrip = new ClusterConfig();
        input.WitnessAddress = "192.0.2.1";
        input.ApplyTo(roundTrip);
        Assert.True(roundTrip.Heartbeat.FailOnHeartbeatOnly);
        Assert.Equal(30, roundTrip.Heartbeat.MaxReplicaLagSec);
        Assert.Equal("Tcp", roundTrip.Heartbeat.WitnessProbeMode);
        input.MaxReplicaLagSec = "";
        input.ApplyTo(roundTrip);
        Assert.Equal(0, roundTrip.Heartbeat.MaxReplicaLagSec);
        Assert.Contains(new WitnessInput { WitnessAddress = "http://x y", MaxReplicaLagSec = "90000", ConfirmCount = "0" }.Validate(),
            e => e.Key == SettingsField.WitnessAddress);
        Assert.Contains(new WitnessInput { MaxReplicaLagSec = "90000" }.Validate(), e => e.Key == SettingsField.MaxReplicaLagSec);
    }

    // ================= 虚拟 IP / 回切 / 受控服务 / 告警 =================

    [Fact]
    public void 虚拟IP_绑定网卡必须是本机有的_备用网卡不能与绑定网卡相同()
    {
        var known = new[] { "以太网", "以太网 2" };
        Assert.Empty(new VipInput { Ip = "192.168.1.250", AdapterName = "以太网", FailoverAdapterName = "以太网 2" }.Validate(known));
        Assert.Contains(new VipInput { Ip = "192.168.1.250", AdapterName = "不存在的网卡" }.Validate(known), e => e.Key == SettingsField.VipAdapter);
        Assert.Contains(new VipInput { Ip = "192.168.1.250", FailoverAdapterName = "拼错的" }.Validate(known), e => e.Key == SettingsField.VipFailoverAdapter);
        Assert.Contains(new VipInput { Ip = "192.168.1.250", AdapterName = "以太网", FailoverAdapterName = "以太网" }.Validate(known),
            e => e.Message.Contains("不能与绑定网卡是同一块"));
        Assert.Contains(new VipInput { Ip = "x", PrefixLength = "40" }.Validate(known), e => e.Key == SettingsField.VipPrefix);
        Assert.Empty(new VipInput { Ip = "192.168.1.250" }.Validate(Array.Empty<string>()));   // 自动选择 / 没有备用网卡
    }

    [Fact]
    public void 回切策略_手动回切时两个时长不校验_自动时才校验_旧布尔位同步()
    {
        var manual = new FailbackInput { Auto = false, PeerStableSec = "0", ResyncGateSec = "0" };
        Assert.Empty(manual.Validate());      // 手动回切：两个时长不参与判断
        var auto = new FailbackInput { Auto = true, PeerStableSec = "0", ResyncGateSec = "0" };
        Assert.Contains(auto.Validate(), e => e.Key == SettingsField.PeerStableSec);
        Assert.Contains(auto.Validate(), e => e.Key == SettingsField.ResyncGateSec);
        var cfg = new ClusterConfig();
        auto.ApplyTo(cfg);
        Assert.Equal("Auto", cfg.Failback.Policy);
        Assert.False(cfg.Vip.PreventAutoFallback);
        manual.ApplyTo(cfg);
        Assert.Equal("Manual", cfg.Failback.Policy);
        Assert.True(cfg.Vip.PreventAutoFallback);
    }

    [Fact]
    public void 回切口径_读取按引擎双通道_保存时两个字段一起写()
    {
        // 引擎口径（ClusterModels.IsAutoEffective）：Failback.Policy=Auto 或 Vip.PreventAutoFallback=false 都算自动回切。
        // 存量配置可能只带旧布尔位（Policy=Manual + PreventAutoFallback=false）：界面读它必须显示「自动」，
        // 否则用户看到手动、引擎却在自动回切（R3G-01）
        static ClusterConfig Clone(ClusterConfig cfg) =>
            System.Text.Json.JsonSerializer.Deserialize<ClusterConfig>(System.Text.Json.JsonSerializer.Serialize(cfg))!;
        var legacyAuto = Samples.Config();
        legacyAuto.Failback.Policy = "Manual";
        legacyAuto.Vip.PreventAutoFallback = false;

        Assert.True(FailbackInput.From(legacyAuto).Auto, "设置页读取要按引擎的有效口径");
        var state = new WizardState();
        state.LoadFrom(legacyAuto);
        Assert.True(state.AutoFailback, "向导读取要按引擎的有效口径");

        // 向导保存：两个字段一起写。存量自动改成手动后，引擎 IsAutoEffective 必须归 false
        state.AutoFailback = false;
        var manual = WizardRules.BuildConfig(state, Clone(legacyAuto), "HA-A");
        Assert.Equal("Manual", manual.Failback.Policy);
        Assert.True(manual.Vip.PreventAutoFallback);
        Assert.False(manual.Failback.IsAutoEffective(manual.Vip));

        // 改成自动同样双写
        state.AutoFailback = true;
        var auto = WizardRules.BuildConfig(state, Clone(legacyAuto), "HA-A");
        Assert.Equal("Auto", auto.Failback.Policy);
        Assert.False(auto.Vip.PreventAutoFallback);
        Assert.True(auto.Failback.IsAutoEffective(auto.Vip));

        // 确认页「将更新的项目」按有效口径比较：这次保存确实会改掉引擎行为，要列出「回切策略」
        Assert.Contains(WizardRules.ChangedAreas(legacyAuto, manual), a => a == "回切策略");
        // 两个口径本来一致的配置：不误报
        var consistent = Samples.Config();
        Assert.DoesNotContain(WizardRules.ChangedAreas(consistent, Clone(consistent)), a => a == "回切策略");
    }

    [Fact]
    public void 首次配置_对端名不得默认成本机名_否则过不了两节点同名校验()
    {
        // NodeInfo.Name 的默认值是 Environment.MachineName：new ClusterConfig() 的 Peer.Name
        // 因此等于本机名，而向导「本机做主节点」没有对端名输入框——首配（latest 为 null）必须
        // 把 Peer.Name 换成对端地址占位（未填对端地址时为空，即待配对态），不能带着默认污染
        // 落到「两节点不能同名」的校验上（VM 实测 2026-11-29：主节点首配保存必现失败）
        var state = new WizardState();
        state.LoadFrom(Samples.Config());
        state.PeerHeartbeatAddress = "";

        var first = WizardRules.BuildConfig(state, null, "HA-A");
        Assert.Equal("HA-A", first.Self.Name);
        Assert.NotEqual("HA-A", first.Peer.Name);
        Assert.Equal("", first.Peer.Name);

        // 填了对端地址：占位名跟着地址走（既有语义）
        state.PeerHeartbeatAddress = "192.168.129.12";
        var withAddr = WizardRules.BuildConfig(state, null, "HA-A");
        Assert.Equal("192.168.129.12", withAddr.Peer.Name);

        // 已配置存量（latest 非 null）：Peer.Name 是对端自报的真实机器名，不因首配规则被覆盖
        var paired = Samples.Config();
        paired.Peer.Name = "HA-B";
        paired.Peer.PeerAddress = "192.168.129.12";
        state.PeerHeartbeatAddress = "192.168.129.12";
        var merged = WizardRules.BuildConfig(state, paired, "HA-A");
        Assert.Equal("HA-B", merged.Peer.Name);
    }

    [Fact]
    public void 受控服务自愈与告警阈值_范围校验()
    {
        Assert.Empty(new ServicesInput().Validate());     // 没启用巡检：参数不校验
        var on = new ServicesInput { MonitorEnabled = true, IntervalSec = "5", RestartLimit = "0", WindowSec = "10" };
        Assert.Equal(3, on.Validate().Count);
        Assert.Contains(new AlertInput { DiskWarnPercent = "101" }.Validate(), e => e.Key == SettingsField.DiskWarnPercent);
        Assert.Empty(new AlertInput { DiskWarnPercent = "0" }.Validate());     // 0 = 关闭
    }

    // ================= 数字字段 =================

    [Fact]
    public void 数字字段_整数小数端口与地址清单()
    {
        Assert.Equal(5, NumberField.Int(" 5 ", 1, 10));
        Assert.Null(NumberField.Int("0", 1, 10));
        Assert.Equal(1.5m, NumberField.Decimal("1.5", 0.1m, 60m));
        Assert.Null(NumberField.Decimal("abc", 0.1m, 60m));
        // 端口下界与 ConfigValidator / 向导同一口径（1~65535，GUI-17）：1024 以下不比服务端校验更严
        Assert.Null(NumberField.PortError("80"));
        Assert.NotNull(NumberField.PortError("0"));
        Assert.NotNull(NumberField.PortError("65536"));
        Assert.Null(NumberField.OptionalPortError(""));
        Assert.Equal(new[] { "192.168.1.2", "192.168.1.3" }, NumberField.SplitList("192.168.1.2；192.168.1.3,"));
        Assert.Equal("a;b", NumberField.JoinList(new[] { "a", "", "b" }));
    }

    // ================= 分页锚点（GUI-39） =================

    [Fact]
    public void 日志分页_翻过页后贴着本页第一条_首页永远最新()
    {
        var pager = new LogPager(10);
        string Key(string row) => row;
        var page1 = pager.Slice(Enumerable.Range(0, 35).Select(i => "r" + i).ToList(), Key);
        Assert.Equal(10, page1.Count);
        Assert.Equal("r0", page1[0]);
        Assert.Equal(1, pager.PageNo);
        Assert.Equal(4, pager.PageCount);

        pager.Next();
        var page2 = pager.Slice(Enumerable.Range(0, 35).Select(i => "r" + i).ToList(), Key);
        Assert.Equal("r10", page2[0]);
        Assert.Equal(2, pager.PageNo);

        // 新来了 3 条（插在最前面）：第二页仍然从 r10 开始
        var withNew = new[] { "n1", "n2", "n3" }.Concat(Enumerable.Range(0, 35).Select(i => "r" + i)).ToList();
        var anchored = pager.Slice(withNew, Key);
        Assert.Equal("r10", anchored[0]);
        Assert.Equal(10, anchored.Count);

        // 首页永远显示最新
        pager.First();
        Assert.Equal("n1", pager.Slice(withNew, Key)[0]);

        // 锚点那一行被清掉：退回到按起点切，不丢内容
        pager.Next();
        pager.Slice(withNew, Key);
        var trimmed = withNew.Where(r => r != "r10" && r != "n1").ToList();
        var fallback = pager.Slice(trimmed, Key);
        Assert.Equal(10, fallback.Count);
        Assert.True(trimmed.IndexOf(fallback[0]) is >= 9 and <= 13);

        pager.First();
        var rows35 = Enumerable.Range(0, 35).Select(i => "r" + i).ToList();
        pager.Slice(rows35, Key);
        pager.Last();
        var last = pager.Slice(rows35, Key);
        Assert.Equal(5, last.Count);          // 35 = 3×10 + 5
        Assert.Equal("r30", last[0]);
        Assert.Equal(4, pager.PageNo);
        Assert.False(pager.GoToPage(9));      // 超出范围
        Assert.True(pager.GoToPage(2));
        Assert.Equal("r10", pager.Slice(rows35, Key)[0]);
    }

    [Fact]
    public void 日志分页_改每页条数后仍以当前页第一条开头()
    {
        var pager = new LogPager(10);
        var rows = Enumerable.Range(0, 50).Select(i => "r" + i).ToList();
        pager.Slice(rows, r => r);
        pager.GoToPage(3);                    // 从 r20 开始
        pager.Slice(rows, r => r);
        pager.Resize(25);
        var page = pager.Slice(rows, r => r);
        Assert.Equal("r20", page[0]);
        Assert.Equal(25, page.Count);
    }

    // ================= 备份文件与恢复方案 =================

    [Fact]
    public void 备份文件名与目标路径检查()
    {
        Assert.Equal("HotHA-配置备份-20261126.json", BackupFiles.FileName(new DateTime(2026, 11, 26)));
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), BackupFiles.DefaultPath());
        Assert.Equal("请填写备份文件的完整路径", BackupFiles.TargetError(" "));
        Assert.NotNull(BackupFiles.TargetError(@"C:\bad|name"));
        Assert.NotNull(BackupFiles.TargetError("relative.json"));
        Assert.Null(BackupFiles.TargetError(@"D:\x\y.json"));
    }

    [Fact]
    public void 读备份_不存在_损坏_不是配置_合法各给一句人话()
    {
        using var temp = new TempDir();
        var missing = BackupFiles.Read(Path.Combine(temp.Path, "nope.json"));
        Assert.Null(missing.Config);
        Assert.Equal("无法读取这个文件", missing.Error);

        var corrupt = Path.Combine(temp.Path, "corrupt.json");
        File.WriteAllText(corrupt, "{ 'n': 1 }");
        var bad = BackupFiles.Read(corrupt);
        Assert.Equal("无法读取这个文件：不是 HotHA 的配置文件。", bad.Error);
        Assert.Contains("invalid", bad.Detail);

        var notConfig = Path.Combine(temp.Path, "other.json");
        File.WriteAllText(notConfig, "{\"hello\":1}");
        var other = BackupFiles.Read(notConfig);
        Assert.Equal("这份配置不能用于恢复。", other.Error);

        var good = Path.Combine(temp.Path, "good.json");
        ConfigStore.SaveSecretFile(Samples.Config(), good);
        var ok = BackupFiles.Read(good);
        Assert.NotNull(ok.Config);
        Assert.Null(ok.Error);
        Assert.Equal(3, BackupFiles.Describe(ok.Config!).JobCount);
        Assert.Null(ok.Config!.PairingToken);
    }

    // ================= 字段路径映射 =================

    [Fact]
    public void 字段路径归一后按配置路径对应_对应不上的留在清单里()
    {
        Assert.Equal("syncjobs.2.settings.sourcedir", FieldPathMapper.Normalize("SyncJobs[2].Settings[sourceDir]"));
        Assert.Equal("syncjobs.2.settings.port", FieldPathMapper.Normalize("syncjobs.2.settings[Port]"));
        var (mapped, unmapped) = FieldPathMapper.MapToKeys(new[]
        {
            new FieldErrorDto("Heartbeat.Port", "端口"), new FieldErrorDto("vip.ip", "地址"), new FieldErrorDto("Unknown.Field", "别的"),
        }, new[] { SettingsField.HeartbeatPort, SettingsField.VipIp });
        Assert.Equal(new[] { (SettingsField.HeartbeatPort, "端口"), (SettingsField.VipIp, "地址") }, mapped.Select(m => (m.Key, m.Message)).ToArray());
        Assert.Single(unmapped);
    }

    // ================= 任务说明 =================

    [Fact]
    public void 任务说明_识别来历不明的文件与冲突文件夹()
    {
        Assert.Equal(3, JobNotes.UnknownCount("与主端一致（告警：对端有 3 个来历不明的条目未删除——…）"));
        Assert.Null(JobNotes.UnknownCount("与主端一致（最近接收 10:28:01）"));
        var files = Samples.Config().SyncJobs[0];
        var notes = JobNotes.NotesFor(files, "已追平（告警：对端有 2 个来历不明的条目未删除）");
        Assert.Single(notes);
        Assert.Contains("2 个来历不明的文件", notes[0]);
        Assert.Contains("默认不会被删除", notes[0]);
        var conflict = JobNotes.NotesFor(files, "已追平，冲突隔离 1 个，放在 _HotHA_冲突文件 下");
        Assert.Single(conflict);
        Assert.Contains("冲突文件夹", conflict[0]);
        Assert.Single(JobNotes.NotesFor(files, "等待业务低峰窗口 22:00-06:00（约 3 小时 后开始）"));
        Assert.Empty(JobNotes.NotesFor(Samples.Config().SyncJobs[1], "对端有 3 个来历不明的条目"));   // 数据库任务不做这种解释
        Assert.Empty(JobNotes.NotesFor(files, null));
    }

    [Fact]
    public void 状态文字的显示口径_旧说法换成统一的词()
    {
        Assert.Equal("x 完全重新同步 y", JobNotes.DisplayStatus("x 完全镜像 y"));
        Assert.Equal("与主端一致（最近接收 10:28:01）", JobNotes.DisplayStatus("与主端一致（最近接收 10:28:01）"));
        Assert.Equal("", JobNotes.DisplayStatus(null));
    }

    // ================= 维护 / 以本机数据为准 =================

    [Fact]
    public void 维护时长_快捷选项与自定义范围()
    {
        Assert.Equal(new[] { 30, 60, 240 }, MaintenanceRules.Presets.Select(p => p.Minutes).ToList());
        Assert.Equal(1440, MaintenanceRules.ParseCustom(" 1440 "));
        Assert.Null(MaintenanceRules.ParseCustom("1441"));
        Assert.Null(MaintenanceRules.ParseCustom("0"));
        Assert.Equal("请输入 1 到 1440 之间的分钟数", MaintenanceRules.CustomError("x"));
    }

    [Fact]
    public void 以本机数据为准的前置检查_逐项给出通过与原因()
    {
        var dead = Samples.Protecting(primary: false, peerAlive: false);
        dead.PeerLastSeenLocal = DateTime.Now.AddMinutes(-3);
        var items = ElectSourceRules.Precheck(dead, DateTime.Now);
        Assert.All(items, i => Assert.True(i.Passed, i.Title));
        Assert.Contains("3 分钟前", items[0].Detail);
        Assert.Null(ElectSourceRules.BlockReason(items));

        var alive = Samples.Protecting(primary: false, peerAlive: true);
        Assert.Equal("对端仍在线，现在不能执行", ElectSourceRules.BlockReason(ElectSourceRules.Precheck(alive, DateTime.Now)));
        var primary = Samples.Protecting(peerAlive: false);
        Assert.Equal("本机是主节点，不需要指定以本机数据为准", ElectSourceRules.BlockReason(ElectSourceRules.Precheck(primary, DateTime.Now)));
        Assert.Contains(ElectSourceRules.Precheck(null, DateTime.Now), i => !i.Passed && i.Detail == "读不到集群状态");
    }

    // ================= 连接测试能力 / 探测文案 =================

    [Fact]
    public void 连接测试按钮不可用的原因_按先后给出()
    {
        DbTestCapability.Reset();
        Assert.Equal("保存任务后，可以在「同步任务」页的「编辑」里测试连接", DbTestCapability.DisabledReason(true, false));
        Assert.Equal("HotHA 服务没有运行，暂时不能测试连接", DbTestCapability.DisabledReason(false, true));
        Assert.Null(DbTestCapability.DisabledReason(true, true));
        DbTestCapability.Note(false);
        Assert.Equal("当前版本的 HotHA 服务不支持连接测试", DbTestCapability.DisabledReason(true, true));
        DbTestCapability.Reset();
    }

    [Fact]
    public void 对端探测文案_可达带毫秒_连不上给办法()
    {
        Assert.Equal("可达（8 毫秒）", PeerProbe.Describe(PipeResult<int>.Success(0), 8).Text);
        var failed = PeerProbe.Describe(PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 3 秒没有连上", "timeout")), 3000);
        Assert.False(failed.Reached);
        Assert.Equal("连不上：请检查对端地址、端口与防火墙", failed.Text);
        Assert.Equal("timeout", failed.Detail);
    }

    [Fact]
    public void 资源监控曲线的纵轴上限取整()
    {
        Assert.Equal(1, LineChart.Nice(0));
        Assert.Equal(0.5, LineChart.Nice(0.4));
        Assert.Equal(2, LineChart.Nice(1.2));
        Assert.Equal(5, LineChart.Nice(3.3));
        Assert.Equal(10, LineChart.Nice(7.5));
        Assert.Equal(5000, LineChart.Nice(4200));
    }

    [Fact]
    public void 日志行的级别来源与图标()
    {
        var warning = new LogRow(DateTime.Now, LogKind.Warning, true, "x");
        Assert.Equal("警告", warning.LevelText);
        Assert.Equal("后台服务", warning.SourceText);
        Assert.Equal(StatusTone.Warning, warning.Tone);
        var operation = new LogRow(DateTime.Now, LogKind.Operation, false, "y");
        Assert.Equal("操作", operation.LevelText);
        Assert.Equal("控制台", operation.SourceText);
        Assert.Equal(Visibility.Collapsed, operation.IconVisibility);   // 颜色必须配图标或文字：操作记录不画无意义的图标
        Assert.Equal("调试", new LogRow(DateTime.Now, LogKind.Debug, false, "z").LevelText);
    }

    [Fact]
    public void 帮助内容每个主题都有正文()
    {
        Assert.All(HelpContent.Topics, topic => Assert.NotEmpty(topic.Blocks));
        Assert.All(HelpContent.Topics.SelectMany(t => t.Blocks).OfType<HelpList>(), list => Assert.NotEmpty(list.Items));
        Assert.NotEmpty(HelpContent.Topics.SelectMany(t => t.Blocks).OfType<HelpTerms>().SelectMany(t => t.Rows));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hotha-gui-rules-" + Guid.NewGuid().ToString("N")[..8]);

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch { /* 尽力清理 */ }
        }
    }
}
