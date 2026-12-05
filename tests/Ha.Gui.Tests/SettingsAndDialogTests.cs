using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Settings;

namespace Ha.Gui.Tests;

/// <summary>
/// 设置页、备份与恢复、其余窗口、防呆与真实呈现的回归：UX-19/20/24/25/26/27/29/30/31/37/38/40、GUI-08/16/19/20/27/34/35/39、
/// 新快照字段、任务详情里的来历不明文件、每个窗口最多一个主按钮、危险确认的初始焦点、禁用词扫描。
/// </summary>
public class SettingsAndDialogTests
{
    private static T F<T>(object target, string name) => Dlg.Field<T>(target, name);

    /// <summary>整条用例在界面线程上执行并泵消息到结束：await 之后的代码仍回到界面线程。</summary>
    private static void OnUi(Func<Task> body) => StaContext.InvokeAsync(body);

    private static SettingsPage Page(MainWindow window) => F<SettingsPage>(window, "_settings");

    /// <summary>写配置、刷新一轮、切到设置页并选中某个分组：分组里的表单已按配置载入。</summary>
    private static SettingsForm OpenGroup(DialogScenario scenario, ClusterConfig cfg, string groupId)
    {
        scenario.WriteConfig(cfg);
        Dlg.Run(() => scenario.Window.RefreshNowAsync());
        scenario.Window.Navigate(PageKind.Settings);
        var page = Page(scenario.Window);
        page.SelectGroup(groupId);
        var form = page.FormOf(groupId);
        Assert.NotNull(form);
        return form!;
    }

    private static void Saved(DialogScenario scenario, ConfigSaveResultDto? dto) =>
        scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(dto);

    // ================= 设置页：经保存通道、带修订号、只提交本组 =================

    [Fact]
    public void 设置页_心跳与网络_应用走保存通道带修订号_只提交本组字段_提示按应答分级()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var form = (NetworkSettings)OpenGroup(scenario, cfg, "network");
            Saved(scenario, new ConfigSaveResultDto { EngineReloaded = true });
            var (saved, request, status) = Dlg.Run(async () =>
            {
                F<TextBox>(form, "TbClusterName").Text = "renamed";
                F<NumberBox>(form, "NumDead").Text = "9";
                var saved = await Page(scenario.Window).ApplyAsync();
                return (saved, scenario.Service.RequestsOf(Ops.ConfigSave).Single(), Page(scenario.Window).FooterStatus);
            });
            Assert.True(saved);
                        Assert.Equal(ConfigStore.Load().Config!.ConfigRevision, request.BaseRevision);
                Assert.Equal("renamed", request.Config!.Name);
            Assert.Equal(9, request.Config.Heartbeat.DeadThreshold);
            // 只动本组的字段：别的分组的值原样不动
            Assert.Equal(cfg.Heartbeat.WitnessAddress, request.Config.Heartbeat.WitnessAddress);
            Assert.Equal(cfg.Failback.PeerStableSec, request.Config.Failback.PeerStableSec);
            Assert.Equal(cfg.SyncJobs.Count, request.Config.SyncJobs.Count);
            // GUI-27：改的是集群级参数，提示不能说「已保存并生效」
            Assert.Equal("已保存，集群已重新加载", status);
            Assert.False(Page(scenario.Window).FormDirty);
        });
    }

    [Fact]
    public void 设置页_改了传输端口而服务是旧版_按事实补上需重启服务_不会说已生效()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var form = (NetworkSettings)OpenGroup(scenario, cfg, "network");
            // 旧版服务保存成功时不带结构化应答
            Saved(scenario, null);
            using var answered = new Answered(answer: false);   // 「稍后」：不重启服务
            var (saved, box, status) = Dlg.Run(async () =>
            {
                F<NumberBox>(form, "NumTransferPort").Text = "5392";
                var saved = await Page(scenario.Window).ApplyAsync();
                return (saved, answered.Shown.SingleOrDefault(), Page(scenario.Window).FooterStatus);
            });
            Assert.True(saved);
            Assert.NotNull(box);
            Assert.Equal("需要重启服务", box!.Title);
            Assert.Contains("重启 HotHA 服务才完全生效", box.Instruction);
            Assert.Contains("重启", status);
            Assert.DoesNotContain("已保存并生效", status);
        });
    }

    [Fact]
    public void 设置页_服务端拒绝_原因显示到对应字段_焦点落在出错字段()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            OpenGroup(scenario, Samples.Config(), "network");
            scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
                new PipeFailure(PipeFailureKind.Rejected, "心跳端口被占用", null), new ControlResponse
                {
                    Ok = false, Error = "心跳端口被占用",
                    ConfigSave = new ConfigSaveResultDto { Errors = new List<FieldErrorDto> { new("Heartbeat.Port", "心跳端口被占用") } },
                });
            var (saved, errors, focused) = Dlg.Run(async () =>
            {
                var page = Page(scenario.Window);
                var form = page.FormOf("network")!;
                F<TextBox>(form, "TbClusterName").Text = "x";
                Dlg.Show(scenario.Window, 1366, 728);
                var saved = await page.ApplyAsync();
                return (saved, form.VisibleErrors.ToList(), form.FocusedField);
            });
            Assert.False(saved);
            Assert.Contains(errors, e => e.Key == SettingsField.HeartbeatPort && e.Message == "心跳端口被占用");
            Assert.Equal(SettingsField.HeartbeatPort, focused);
        });
    }

    [Fact]
    public void 设置页_格式有错时不提交_一次列出全部错误_焦点落在第一个出错字段()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var form = (NetworkSettings)OpenGroup(scenario, cfg, "network");
            Dlg.Show(scenario.Window, 1366, 728);
            var (saved, errors, focused, requests) = Dlg.Run(async () =>
            {
                F<NumberBox>(form, "NumHbPort").Text = "0";
                F<TextBox>(form, "TbPeerAddr").Text = "not-an-ip";
                var saved = await Page(scenario.Window).ApplyAsync();
                return (saved, form.VisibleErrors.Select(e => e.Key).ToList(), form.FocusedField, scenario.Service.CountOf(Ops.ConfigSave));
            });
            Assert.False(saved);
            Assert.Equal(0, requests);
            Assert.Contains(SettingsField.HeartbeatPort, errors);
            Assert.Contains(SettingsField.PeerAddress, errors);
            Assert.Equal(SettingsField.HeartbeatPort, focused);
        });
    }

    [Fact]
    public void 设置页_应用是单飞_重复点击只提交一次()   // GUI-16
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var form = (WitnessSettings)OpenGroup(scenario, cfg, "witness");
            scenario.Service.LatencyMs = 300;
            Saved(scenario, new ConfigSaveResultDto { EngineReloaded = true });
            var (first, second, requests) = Dlg.Run(async () =>
            {
                F<TextBox>(form, "TbWitness").Text = "192.0.2.1";
                var page = Page(scenario.Window);
                var first = page.ApplyAsync();
                var second = page.ApplyAsync();
                await Task.WhenAll(first, second);
                return (first.Result, second.Result, scenario.Service.CountOf(Ops.ConfigSave));
            });
            Assert.True(first);
            Assert.False(second, "保存进行中再次触发不能重复提交");
            Assert.Equal(1, requests);
        });
    }

    [Fact]
    public void 设置页_表单输入不被轮询打断_别处更新配置时有未应用修改就如实提示_还原后载入最新值()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
                        var cfg = Samples.Config();
                cfg.ConfigRevision = 5;
                var form = (FailbackSettings)OpenGroup(scenario, cfg, "failback");
                var (typed, staleStatus, reverted) = Dlg.Run(async () =>
            {
                F<NumberBox>(form, "NumDeviation").Text = "12";
                // 对端同步来了一份新配置（修订号 +1、集群名变了）
                var elsewhere = Samples.Config();
                elsewhere.Name = "changed-elsewhere";
                                elsewhere.ConfigRevision = cfg.ConfigRevision + 1;   // 6：与表单载入时的修订号不同
                scenario.WriteConfig(elsewhere);
                await scenario.Window.RefreshNowAsync();
                var page = Page(scenario.Window);
                var typed = F<NumberBox>(form, "NumDeviation").Text;
                var stale = page.FooterStatus;
                Dlg.Call(page, "BtnRevert_Click", F<Button>(page, "BtnRevert"), new RoutedEventArgs(Button.ClickEvent));
                return (typed, stale, page.FormDirty);
            });
            Assert.Equal("12", typed);      // 用户没应用的修改原样保留
            Assert.Contains("配置在别处更新过", staleStatus);
            Assert.False(reverted);         // 还原之后不再是「有未应用的修改」
            Assert.Equal(((FailbackInput.From(Samples.Config())).DeviationFiles), F<NumberBox>(form, "NumDeviation").Text);
        });
    }

    [Fact]
    public void 设置页_服务在线离线翻转与来回切换分组_未应用的修改不被清掉()   // R3G-05
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(Samples.Protecting());
            var form = (NetworkSettings)OpenGroup(scenario, cfg, "network");
            var (afterFlip, dirtyAfterFlip, afterSwitch, dirtyAfterSwitch) = Dlg.Run(async () =>
            {
                F<TextBox>(form, "TbClusterName").Text = "typed-not-saved";
                var page = Page(scenario.Window);
                // 服务重启一次：在线 → 离线 → 在线，两轮刷新后输入还在
                scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Fail(
                    new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
                await scenario.Window.RefreshNowAsync();
                scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(Samples.Protecting());
                await scenario.Window.RefreshNowAsync();
                var afterFlip = F<TextBox>(form, "TbClusterName").Text;
                var dirtyAfterFlip = page.FormDirty;
                // 切去别的分组再切回来：表单是缓存的同一实例，未应用的修改原样保留
                page.SelectGroup("witness");
                page.SelectGroup("network");
                var afterSwitch = F<TextBox>(form, "TbClusterName").Text;
                return (afterFlip, dirtyAfterFlip, afterSwitch, page.FormDirty);
            });
            Assert.Equal("typed-not-saved", afterFlip);
            Assert.True(dirtyAfterFlip, "服务状态翻转不应重填表单");
            Assert.Equal("typed-not-saved", afterSwitch);
            Assert.True(dirtyAfterSwitch, "来回切换分组不应重填表单");
        });
    }

    [Fact]
    public void 设置页_受控服务清单是工作副本_应用才写进配置()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var form = (ServicesSettings)OpenGroup(scenario, cfg, "services");
            Saved(scenario, new ConfigSaveResultDto { EngineReloaded = true });
            var (before, order) = Dlg.Run(async () =>
            {
                form.AddServices(new[] { "SvcA", "SvcB" });
                var before = ConfigStore.TryLoad()!.GuardedServices.ToList();   // 还没应用：磁盘上不变
                var list = F<ListBox>(form, "ServiceList");
                list.SelectedIndex = 2;
                Dlg.Call(form, "BtnDown_Click", F<Button>(form, "BtnDown"), new RoutedEventArgs(Button.ClickEvent));
                F<CheckBox>(form, "ChkMonitor").IsChecked = true;
                F<NumberBox>(form, "NumInterval").Text = "45";
                await Page(scenario.Window).ApplyAsync();
                return (before, scenario.Service.RequestsOf(Ops.ConfigSave).Single().Config!.GuardedServices.ToList());
            });
            Assert.Equal(cfg.GuardedServices, before);
            Assert.Equal(new[] { "MSSQLSERVER", "W3SVC", "SvcB", "SvcA" }, order);
            var saved = scenario.Service.RequestsOf(Ops.ConfigSave).Single().Config!;
            Assert.True(saved.AppMonitor.Enabled);
            Assert.Equal(45, saved.AppMonitor.IntervalSec);
        });
    }

    [Fact]
    public void 设置页_对端节点的测试连接发向对端传输端口_结果写在按钮右侧()   // UX-25
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            cfg.PeerTransferPort = 6000;
            var form = (NetworkSettings)OpenGroup(scenario, cfg, "network");
            scenario.Service.OnTcp = (_, _) => PipeResult<int>.Success(0);
            var (reached, probe) = Dlg.Run(async () =>
            {
                await form.TestPeerAsync();
                return (F<TextBlock>(form, "PeerTestText").Text, scenario.Service.TcpProbes.Single());
            });
            Assert.Equal((Samples.PeerIp, 6000), probe);
            Assert.StartsWith("可达（", reached);
            Assert.EndsWith("毫秒）", reached);

            scenario.Service.OnTcp = (_, _) => PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Timeout, "超时", null));
            var refused = Dlg.Run(async () =>
            {
                await form.TestPeerAsync();
                return F<TextBlock>(form, "PeerTestText").Text;
            });
            Assert.Equal("连不上：请检查对端地址、端口与防火墙", refused);

            scenario.Service.TcpProbes.Clear();
            var (probes, error) = Dlg.Run(async () =>
            {
                F<TextBox>(form, "TbPeerAddr").Text = "abc";
                await form.TestPeerAsync();
                return (scenario.Service.TcpProbes.Count, F<Ha.Gui.Controls.ValidationHint>(form, "PeerAddrHint").Error);
            });
            Assert.Equal(0, probes);     // 地址格式不对就不发探测
            Assert.Equal("请输入对端的 IPv4 地址，或留空表示还没有加入", error);
        });
    }

    [Fact]
    public void 见证的测试按钮按探测方式实际探测_端口未开放也算主机可达()
    {
        OnUi(async () =>
        {
            var result = Dlg.Run(async () =>
            {
                // 本机回环上一个刚关掉的端口：连接被拒 = 主机有应答
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return await WitnessProbe.TestAsync("127.0.0.1", tcp: true, port: port, timeoutMs: 5000, CancellationToken.None);
            });
            Assert.True(result.Reached);
            Assert.Contains("主机有应答", result.Text);
        });
    }

    [Fact]
    public void 控制台设置_开机自启失败时原因可见_失败时不动刷新间隔()   // GUI-34
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            scenario.WriteConfig(Samples.Config(jobs: false));
            Dlg.Run(() => scenario.Window.RefreshNowAsync());
            scenario.Window.Navigate(PageKind.Settings);
            var page = Page(scenario.Window);
            page.SelectGroup("console");
            var form = (ConsoleSettings)page.FormOf("console")!;
            form.LoadPrefs(2, 200);
            ConsoleAutostart.ExePath = () => @"C:\HotHA\HotHA.Gui.exe";
            ConsoleAutostart.Runner = _ => (1, "错误: 拒绝访问。", true);
            try
            {
                var (applied, error, prefs) = Dlg.Run(async () =>
                {
                    F<CheckBox>(form, "ChkAutoStart").IsChecked = true;
                    F<NumberBox>(form, "NumPoll").Text = "5";
                    var applied = await page.ApplyAsync();
                    return (applied, F<Ha.Gui.Controls.ValidationHint>(form, "AutoStartHint").Error, GuiSettings.Load().PollSeconds);
                });
                Assert.False(applied);
                Assert.Contains("拒绝访问", error);      // 计划任务工具的原话不能丢（不能只剩「退出码非零」）
                Assert.NotEqual(5, prefs);              // 自启没改成，刷新间隔也不写：两样要么都生效要么都不动

                ConsoleAutostart.Runner = _ => (-1, "", false);
                var timeout = Dlg.Run(async () =>
                {
                    var applied = await page.ApplyAsync();
                    return (applied, F<Ha.Gui.Controls.ValidationHint>(form, "AutoStartHint").Error);
                });
                Assert.False(timeout.applied);
                Assert.Contains("10 秒内没有返回", timeout.Item2);   // 工具没退出不能当成成功
            }
            finally
            {
                ConsoleAutostart.Runner = null;
                ConsoleAutostart.ExePath = null;
            }
        });
    }

    [Theory]
    [InlineData(@"C:\Program Files\HotHA\HotHA.Gui.exe")]
    [InlineData(@"C:\热备 HA 测试\HotHA.Gui.exe")]
    [InlineData(@"C:\HotHA\HotHA.Gui.exe")]
    public void 开机自启_程序路径的引号以转义形式交给schtasks(string exe)   // 安装目录带空格时计划任务也要建得出来
    {
        string? seen = null;
        ConsoleAutostart.Runner = args => { seen = args; return (0, "", true); };
        try
        {
            Assert.Null(ConsoleAutostart.Enable(exe));
        }
        finally
        {
            ConsoleAutostart.Runner = null;
        }
        // schtasks 只认 \" 为 /TR 值里的引号：整条命令收成一个参数，任务里 Command 是带引号的路径、Arguments 是 --tray。
        // 期望值用拼接写（外层普通引号包住 /TR 的值，路径自身的引号各带一个反斜杠），不照抄产品里的转义写法
        Assert.Equal("/Create /F /TN HotHA.GuiAutostart /TR \"" + "\\\"" + exe + "\\\"" + " --tray\" /SC ONLOGON /RL HIGHEST /IT", seen);
    }

    [Fact]
    public void 设置页只有规格列出的分组_连接设置里的开发者信息已移除()   // UX-24 / UX-27
    {
        OnUi(async () =>
        {
            var ids = SettingsPage.Groups.Select(g => g.Id).ToList();
            Assert.Equal(new[] { "network", "witness", "vip", "failback", "services", "schedule", "alert", "console", "backup" }, ids);
            Assert.DoesNotContain(SettingsPage.Groups, g => g.Name == "高级");
        });
    }

    // ================= 备份与恢复 =================

    [Fact]
    public void 备份配置_没有集群配置时说明原因并置灰_路径不合法时原因在字段下面()   // UX-19 / UX-38
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var (enabled, reason, notice) = Dlg.Run(() =>
            {
                var dlg = new BackupConfigDialog();
                Dlg.Show(dlg);
                return (dlg.BackupEnabled, dlg.BackupDisabledReason, dlg.NoConfigNoticeText);
            });
            Assert.False(enabled);
            Assert.Contains("还没有集群配置", reason);
            Assert.Contains("请先运行「配置集群」", notice);

            scenario.WriteConfig(Samples.Config());
            var (applied, error) = Dlg.Run(async () =>
            {
                var dlg = new BackupConfigDialog();
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = "relative.json";
                var applied = await dlg.BackupAsync();
                return (applied, F<Ha.Gui.Controls.ValidationHint>(dlg, "PathHint").Error);
            });
            Assert.False(applied);
            Assert.Equal("请输入完整的路径（例如桌面上的一个 .json 文件）", error);
        });
    }

    [Fact]
    public void 备份配置_成功后不弹提示框_文件不含集群密钥但能读回()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            cfg.PairingToken = "secret-token";
            scenario.WriteConfig(cfg);
            using var answered = new Answered();
            var (applied, path) = Dlg.Run(async () =>
            {
                var dlg = new BackupConfigDialog();
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = Path.Combine(scenario.ConfigDir, "backup.json");
                var applied = await dlg.BackupAsync();
                return (applied, dlg.BackupPath);
            });
            Assert.True(applied);
            Assert.Empty(answered.Shown);                      // 成功不弹框
            var read = BackupFiles.Read(path!);
            Assert.NotNull(read.Config);
            Assert.Null(read.Config!.PairingToken);            // 不含集群密钥
            Assert.Equal(cfg.SyncJobs.Count, read.Config.SyncJobs.Count);
            Assert.Equal("replpass", read.Config.SyncJobs[1].Settings["Password"]);   // 数据库密码在备份里：对话框已如实说明
        });
    }

    [Fact]
    public void 恢复配置_经服务端保存通道_带修订号_保留本机节点字段_不直接写盘()   // GUI-08
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var current = Samples.Config(jobs: false);
            current.Name = "now";
            current.ConfigRevision = 5;
            scenario.WriteConfig(current);
            var backup = Samples.Config();
            backup.Name = "from-backup";
            backup.ConfigRevision = 2;
            backup.PreferPrimary = false;
            backup.PairingToken = "must-not-come-back";
            var path = Path.Combine(scenario.ConfigDir, "backup.json");
            ConfigStore.SaveSecretFile(backup, path);
            Saved(scenario, new ConfigSaveResultDto { EngineReloaded = true });
            using var answered = new Answered(dangerAnswer: true);

            var (summary, warning, error) = Dlg.Run(async () =>
            {
                var dlg = new RestoreConfigDialog(scenario.Window);
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = path;
                await (Task<bool>)Dlg.Call(dlg, "ReadBackupAsync")!;
                return (dlg.Summary!.Rows.Select(r => r.Name + "=" + r.Value).ToList(),
                    F<Border>(dlg, "WarnBar").Visibility, dlg.PathError);
            });
            Assert.Equal("", error);
            Assert.Contains(summary, s => s == "集群名=from-backup");
            Assert.Contains(summary, s => s == "本机角色=优先作为备节点");
            Assert.Contains(summary, s => s == "同步任务=3 个");
            Assert.Equal(Visibility.Visible, warning);   // 警告条：会覆盖当前配置并重启服务、对端在线时可能触发一次切换

            string? nameOnDiskWhenAsked = null;
            scenario.Service.OnSave = (config, revision) =>
            {
                nameOnDiskWhenAsked = ConfigStore.TryLoad()!.Name;   // 保存通道被调用时，磁盘上的还是当前配置
                return PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { EngineReloaded = true });
            };
            var (restored, request, steps) = Dlg.Run(async () =>
            {
                var dlg = new RestoreConfigDialog(scenario.Window);
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = path;
                var restored = await dlg.RestoreAsync();
                return (restored, scenario.Service.RequestsOf(Ops.ConfigSave).Single(), dlg.StepTexts.ToList());
            });
            Assert.True(restored);
            Assert.Equal("now", nameOnDiskWhenAsked);            // 对话框没有自己先写盘
            Assert.Equal(5, request.BaseRevision);               // 带当前修订号：服务端推进并同步到对端
            var config = request.Config!;
            Assert.Equal("from-backup", config.Name);
            Assert.Equal(current.Self.Name, config.Self.Name);   // 本机的节点名、心跳地址保留当前值
            Assert.Equal(current.Self.LocalAddress, config.Self.LocalAddress);
            Assert.Equal(current.PreferPrimary, config.PreferPrimary);
            Assert.Equal(3, config.SyncJobs.Count);              // 集群级设置与任务来自备份
            Assert.Null(config.PairingToken);
            Assert.Equal(backup.Failback.Policy, config.Failback.Policy);   // 集群级策略来自备份
            Assert.Equal(backup.Vip.Ip, config.Vip.Ip);
            // 没有改动端口：重启服务如实标「已跳过」，不假装重启过
            Assert.Equal(new[] { "已写入", "没有改动需要重启服务的设置", "新配置已生效" }, steps);
            Assert.Contains(OperationLog.Snapshot(), r => r.Action == "恢复配置" && r.Success);
        });
    }

    [Fact]
    public void 恢复配置_服务端拒绝_当前配置不动_步骤标失败并给出原因_不绕过校验()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var current = Samples.Config(jobs: false);
            scenario.WriteConfig(current);
            var backup = Samples.Config();
            var path = Path.Combine(scenario.ConfigDir, "backup.json");
            ConfigStore.SaveSecretFile(backup, path);
            scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
                new PipeFailure(PipeFailureKind.Rejected, "心跳端口须在 1024~65535", null), new ControlResponse
                {
                    Ok = false, Error = "心跳端口须在 1024~65535",
                    ConfigSave = new ConfigSaveResultDto { Errors = new List<FieldErrorDto> { new("Heartbeat.Port", "心跳端口须在 1024~65535") } },
                });
            using var answered = new Answered(dangerAnswer: true);
            var (restored, steps, failure, detail) = Dlg.Run(async () =>
            {
                var dlg = new RestoreConfigDialog(scenario.Window);
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = path;
                var restored = await dlg.RestoreAsync();
                return (restored, dlg.StepTexts.ToList(), dlg.FailureText, F<TextBox>(dlg, "FailDetail").Text);
            });
            Assert.False(restored);
            Assert.Contains("没有写入", steps[0]);
            Assert.Contains("当前配置没有被改动", failure);
            Assert.Contains("心跳端口", detail);
            Assert.Equal(current.Name, ConfigStore.TryLoad()!.Name);
        });
    }

    [Fact]
    public void 恢复配置_文件不存在或不是配置文件时给出人话_原文只在详细信息里()   // UX-38
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var (missing, corrupt, corruptDetail, valid) = Dlg.Run(async () =>
            {
                var dlg = new RestoreConfigDialog(scenario.Window);
                Dlg.Show(dlg);
                F<TextBox>(dlg, "TbPath").Text = Path.Combine(scenario.ConfigDir, "nope.json");
                var missing = await (Task<bool>)Dlg.Call(dlg, "ReadBackupAsync")!;
                var missingError = dlg.PathError;
                var bad = Path.Combine(scenario.ConfigDir, "bad.json");
                await File.WriteAllTextAsync(bad, "{ not json");
                F<TextBox>(dlg, "TbPath").Text = bad;
                var corrupt = await (Task<bool>)Dlg.Call(dlg, "ReadBackupAsync")!;
                var corruptError = dlg.PathError;
                var corruptDetail = dlg.PathErrorDetail ?? "";
                var good = Path.Combine(scenario.ConfigDir, "good.json");
                ConfigStore.SaveSecretFile(Samples.Config(jobs: false), good);
                F<TextBox>(dlg, "TbPath").Text = good;
                var valid = await (Task<bool>)Dlg.Call(dlg, "ReadBackupAsync")!;
                return (missingError, corruptError, corruptDetail, valid);
            });
            Assert.Equal("无法读取这个文件", missing);
            Assert.Equal("无法读取这个文件：不是 HotHA 的配置文件。", corrupt);
            Assert.Contains("invalid", corruptDetail);          // 英文原文只在详细信息里，不在字段下面
            Assert.True(valid);
        });
    }

    [Fact]
    public void 恢复配置_写入进行中不能关窗_空闲时可以关()   // GUI-35
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var current = Samples.Config(jobs: false);
            scenario.WriteConfig(current);
            var path = Path.Combine(scenario.ConfigDir, "backup.json");
            ConfigStore.SaveSecretFile(Samples.Config(), path);
            using var answered = new Answered(dangerAnswer: true);
            scenario.Service.LatencyMs = 400;
            Saved(scenario, new ConfigSaveResultDto { EngineReloaded = true });
            var (idleCancel, busyCancel, busy) = Dlg.Run(async () =>
            {
                var dlg = new RestoreConfigDialog(scenario.Window);
                Dlg.Show(dlg);
                var idle = new System.ComponentModel.CancelEventArgs();
                Dlg.Call(dlg, "OnClosing", idle);
                F<TextBox>(dlg, "TbPath").Text = path;
                var restoring = dlg.RestoreAsync();
                await Task.Delay(150);                                     // 已进入「写入配置」步骤
                var busyArgs = new System.ComponentModel.CancelEventArgs();
                Dlg.Call(dlg, "OnClosing", busyArgs);
                var busy = dlg.Busy;
                var cancel = busyArgs.Cancel;
                await restoring;
                return (idle.Cancel, cancel, busy);
            });
            Assert.False(idleCancel);     // 空闲时关窗放行
            Assert.True(busy);
            Assert.True(busyCancel);      // 写入进行中关窗被拦下
        });
    }

    [Fact]
    public void 备份是在另一台服务器上做的时候按本机视角转换_节点本地字段保留本机的()
    {
        OnUi(async () =>
        {
            var current = Samples.Config(jobs: false);
            // 这份备份是在另一台服务器（HA-B）上做的：它的「本机」是 HA-B，「对端」是本机
            var fromPeer = Samples.Config(jobs: false);
            fromPeer.Self = new NodeInfo { Name = "HA-B", LocalAddress = Samples.PeerIp, PeerAddress = Samples.SelfIp, HeartbeatPort = 5390 };
            fromPeer.Peer = new NodeInfo { Name = "HA-A", LocalAddress = Samples.SelfIp, PeerAddress = Samples.SelfIp, HeartbeatPort = 5390 };
            fromPeer.Name = "made-on-peer";
            var (config, _, note) = BackupFiles.RestorePlan(current, fromPeer);
            Assert.Equal(current.Self.Name, config.Self.Name);     // 节点本地字段保留本机的
            Assert.Equal(current.Self.LocalAddress, config.Self.LocalAddress);
            Assert.Equal(current.PreferPrimary, config.PreferPrimary);
            Assert.Equal(Samples.PeerIp, config.Peer.PeerAddress); // 对端的地址来自备份（换成对端自己的）
            Assert.Equal("made-on-peer", config.Name);              // 集群级设置来自备份
            Assert.Contains("另一台服务器", note);
            // 备份就是本机自己做的：节点本地字段同样保留当前值（比如向导之后改过心跳地址）
            var (own, _, ownNote) = BackupFiles.RestorePlan(current, Samples.Config());
            Assert.Null(ownNote);
            Assert.Equal(current.Self.LocalAddress, own.Self.LocalAddress);
        });
    }

    // ================= 其余窗口 =================

    /// <summary>示例服务事件：时间放在一小时之后（下标越大越旧），这样进程里其它测试留下的控制台记录（都是更早的时间）全部排在后面。</summary>
    private static List<EventLineDto> Events(int count, int offsetSeconds = 3600) =>
        Enumerable.Range(0, count).Select(i => new EventLineDto(DateTime.Now.AddSeconds(offsetSeconds - i * 0.1), i % 40 == 0 ? "WARN" : "INFO", $"事件 {i}")).ToList();

    [Fact]
    public void 日志查看器_翻到第二页后新事件到达不顶走当前页_首页永远显示最新()   // GUI-39
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var viewer = new LogViewerWindow(scenario.Service);
            Dlg.Show(viewer, 960, 600);
            var (second, after, pageNoAfter, newest) = Dlg.Run(() =>
            {
                var older = Events(450);
                viewer.ShowAsync(PipeResult<IReadOnlyList<EventLineDto>>.Success(older)).Wait(5000);
                Assert.Equal(200, viewer.Page.Count);
                Assert.Equal(older[0].Time, viewer.Page[0].Time);
                Dlg.Call(viewer, "BtnNext_Click", null!, new RoutedEventArgs());
                var second = viewer.Page[0].Key;
                Assert.Equal(2, viewer.PageNo);
                // 来了 10 条更新的事件
                var newer = Enumerable.Range(0, 10).Select(i => new EventLineDto(DateTime.Now.AddHours(2).AddSeconds(-i), "INFO", $"新事件 {i}")).ToList();
                            viewer.ShowAsync(PipeResult<IReadOnlyList<EventLineDto>>.Success(newer.Concat(older).ToList()), keepPage: true).Wait(5000);
                var after = viewer.Page[0].Key;
                var pageNoAfter = viewer.PageNo;
                Dlg.Call(viewer, "BtnFirst_Click", null!, new RoutedEventArgs());
                var firstRowTime = viewer.Page[0].Time;
                return (second, after, pageNoAfter, firstRowTime == newer[0].Time ? "newest" : "stale " + firstRowTime);
            });
            Assert.Equal(second, after);          // 第二页的第一条没有被顶走
            Assert.Equal(2, pageNoAfter);
            Assert.Equal("newest", newest);       // 首页永远显示最新
            viewer.Close();
        });
    }

    [Fact]
    public void 日志查看器_服务没有运行时显示说明_只列控制台自己的记录_警告级别用深琥珀()   // UX-26
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            OperationLog.Record("测试操作", true, "留痕");
            var viewer = new LogViewerWindow(scenario.Service);
            Dlg.Show(viewer, 960, 600);
            var (note, page) = Dlg.Run(() =>
            {
                viewer.ShowAsync(PipeResult<IReadOnlyList<EventLineDto>>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.NotInstalled()))).Wait(5000);
                return (viewer.OfflineNote, viewer.Page.ToList());
            });
            Assert.Contains("无法读取后台服务的日志", note);
            Assert.Contains("本机没有安装 HotHA 服务", note);
            Assert.Contains("这里只显示控制台自己的操作记录", note);
            Assert.Contains(page, r => r.Message.Contains("测试操作") && !r.FromService);
            Assert.Equal(StaticBrushes.WarningText, new LogRow(DateTime.Now, LogKind.Warning, true, "x").LevelBrush);
            Assert.Equal(Color.FromRgb(0x8A, 0x5A, 0x00), ((SolidColorBrush)StaticBrushes.WarningText).Color);
            viewer.Close();
        });
    }

    [Fact]
    public void 资源监控_运行时长带天数_网络与磁盘曲线只在后台服务给了采样时显示()   // UX-40 / GUI-43
    {
        OnUi(async () =>
        {
            Assert.Equal(("3 天", "已运行 2 小时 14 分"), ResourceMonitorWindow.UptimeText(3 * 86400 + 2 * 3600 + 14 * 60));
            Assert.Equal("1 小时 2 分", ResourceMonitorWindow.UptimeText(3725).Value);

            using var scenario = new DialogScenario();
            var plain = new ResourceStatsDto
            {
                CpuPercent = 23, MemPercent = 47, DiskFreeGb = 118.4, DiskTotalGb = 300, AgentMemMb = 86, UptimeSec = 3 * 86400 + 2 * 3600 + 14 * 60,
                Points = Enumerable.Range(0, 20).Select(i => new StatsPoint("10:00:" + i.ToString("00"), 10 + i, 20, 40)).ToList(),
            };
            scenario.Service.Stats = PipeResult<ResourceStatsDto>.Success(plain);
            var window = new ResourceMonitorWindow(scenario.Service);
            Dlg.Show(window, 920, 560);
            Assert.False(window.NetworkChartVisible);
            Assert.False(window.IoChartVisible);
            Assert.Equal("3 天", Dlg.Field<MetricCard>(window, "CardUptime").Value);
            Assert.Equal("61%", Dlg.Field<MetricCard>(window, "CardDisk").Value);     // 已用 = (300-118.4)/300
            Assert.Equal("23%", Dlg.Field<MetricCard>(window, "CardCpu").Value);
            Assert.Contains("118", Dlg.Field<MetricCard>(window, "CardDisk").Sub);
            window.Close();

            var sampled = new ResourceStatsDto
            {
                CpuPercent = 5, MemPercent = 10, DiskFreeGb = 50, DiskTotalGb = 100, UptimeSec = 60,
                Points = Enumerable.Range(0, 20).Select(i => new StatsPoint("10:00:" + i.ToString("00"), 5, 10, 50, 512, 100, 0, 0)).ToList(),
            };
            scenario.Service.Stats = PipeResult<ResourceStatsDto>.Success(sampled);
            window = new ResourceMonitorWindow(scenario.Service);
            Dlg.Show(window, 920, 560);
            Assert.True(window.NetworkChartVisible);
            Assert.False(window.IoChartVisible);           // 磁盘读写全是 0：不放空图
            window.Close();

            scenario.Service.Stats = PipeResult<ResourceStatsDto>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
            window = new ResourceMonitorWindow(scenario.Service);
            Dlg.Show(window, 920, 560);
            Assert.True(window.IsOffline);
            window.Close();
        });
    }

    [Fact]
    public void 选择服务_已添加的置灰不可再选_没有选中时给出行内提示_筛不到时说明()
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var dialog = new SelectServiceDialog(new[] { "EventLog" });
            Dlg.Show(dialog, 640, 480);
            Dlg.Run(async () =>
            {
                for (var i = 0; i < 100 && dialog.All.Count == 0; i++) await Task.Delay(100);
            });
            Assert.NotEmpty(dialog.All);
            var (guarded, added) = Dlg.Run(() =>
            {
                            var guarded = dialog.All.First(r => r.Name == "EventLog");
                    F<TextBox>(dialog, "TbFilter").Text = guarded.DisplayName;   // 只剩它自己，一定会被 realize
            dialog.UpdateLayout();                                        // 行容器随布局生成
            StaContext.Pump();
                    var item = Tree.Of<ListBoxItem>(dialog).First(i => SelectServiceDialog.RowOf(i)?.Name == "EventLog");
                return (item.IsEnabled, Dlg.Texts(item).Contains("已添加"));
            });
            Assert.False(guarded);
            Assert.True(added);
            var (result, hint) = Dlg.Run(() =>
            {
                Dlg.Call(dialog, "BtnOk_Click", dialog, new RoutedEventArgs());
                return (dialog.Result, dialog.Hint);
            });
            Assert.Null(result);
            Assert.Equal("请先选择一个服务", hint);
            Assert.True(Dlg.Field<Button>(dialog, "BtnOk").IsEnabled);   // 不靠置灰拦
            var empty = Dlg.Run(() =>
            {
                F<TextBox>(dialog, "TbFilter").Text = "zz-no-such-service-";
                return dialog.EmptyTitle;
            });
            Assert.Equal("没有匹配的服务", empty);
            dialog.Close();
        });
    }

    [Fact]
    public void 维护模式_直到手动退出在本版本不可用并写明原因_标题与按钮文字一致()   // UX-20 / UX-30
    {
        OnUi(async () =>
        {
            var (title, button, available, reason) = Dlg.Run(() =>
            {
                var dlg = new MaintenanceDialog();
                return (dlg.Title, F<Button>(dlg, "BtnOk").Content as string, dlg.IndefiniteAvailable, F<RadioButton>(dlg, "RbIndefinite").ToolTip as string);
            });
            Assert.Equal("进入维护模式", title);
            Assert.Equal(title, button);
            Assert.False(available);
            Assert.Equal(MaintenanceRules.IndefiniteReason, reason);
            Assert.Contains("到期后自动退出", reason);
        });
    }

    [Fact]
    public void 以本机数据为准_两个门槛没满足不能执行_原因写在按钮左侧_初始焦点在取消()   // 规格 5.7 / 7.2
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var dead = Samples.Protecting(primary: false, peerAlive: false);
            var alive = Samples.Protecting(primary: false, peerAlive: true);
            PipeResult<ClusterStatusSnapshot> current() => PipeResult<ClusterStatusSnapshot>.Success(dead);
            var dialog = new ElectSourceDialog(() => Task.FromResult(current()), cfg);
            Dlg.Show(dialog, 640, 480);
            var (items, initialFocus, enabled0, reason0) = Dlg.Run(() =>
            {
                StaContext.Pump();
                return (dialog.Items.ToList(), dialog.InitialFocusButton.Content as string, dialog.ConfirmEnabled, dialog.GateReason);
            });
            Assert.Contains(items, i => i.Title == "另一台服务器已关机或断网" && i.Passed);
            Assert.Contains(items, i => i.Title == "本机是备节点" && i.Passed);
            Assert.Equal("取消", initialFocus);
            Assert.False(enabled0);
            Assert.Equal("请先勾选确认", reason0);

            var (reason1, enabled1, reason2, enabled2, typedOk) = Dlg.Run(() =>
            {
                F<CheckBox>(dialog, "ChkAck").IsChecked = true;
                var r1 = dialog.GateReason;
                var e1 = dialog.ConfirmEnabled;
                F<TextBox>(dialog, "TbWord").Text = "覆盖";
                var r2 = dialog.GateReason;
                var e2 = dialog.ConfirmEnabled;
                return (r1, e1, r2, e2, e2);
            });
            Assert.False(enabled1);
            Assert.Equal("请输入“覆盖”", reason1);
            Assert.True(typedOk);
            Assert.Equal("", reason2);

            // 确认之前再取一次状态：另一台服务器回来了就不能执行
            var (confirmed, stillOpen, reason3) = Dlg.Run(async () =>
            {
                var dlg = new ElectSourceDialog(() => Task.FromResult(PipeResult<ClusterStatusSnapshot>.Success(alive)), cfg);
                Dlg.Show(dlg, 640, 480);
                F<CheckBox>(dlg, "ChkAck").IsChecked = true;
                F<TextBox>(dlg, "TbWord").Text = "覆盖";
                var confirmed = await dlg.ConfirmAsync();
                return (confirmed, dlg.IsVisible, dlg.GateReason);
            });
            Assert.False(confirmed);
            Assert.True(stillOpen);
            Assert.Equal("对端仍在线，现在不能执行", reason3);
            dialog.Close();
        });
    }

    [Fact]
    public void 隔离态下以本机数据为准的前置检查不通过()   // Isolated
    {
        OnUi(async () =>
        {
            var isolated = Samples.Protecting(primary: false, peerAlive: false);
            isolated.Isolated = true;
            var items = ElectSourceRules.Precheck(isolated, DateTime.Now);
            Assert.Contains(items, i => i.Title == "本机没有被网络隔离" && !i.Passed);
            Assert.Contains("先恢复网络", ElectSourceRules.BlockReason(items));
            Assert.Equal(3, ElectSourceRules.Impact(Samples.Config()).Count);
            Assert.Contains(ElectSourceRules.Impact(Samples.Config()), t => t.Contains(@"C:\HotHA\data"));
        });
    }

    [Fact]
    public void 帮助是非模态的_主题齐全_不含失实的说法()   // GUI-20 / UX-37
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var window = new HelpWindow();
            Dlg.Show(window, 800, 560);
            Assert.Equal("快速上手", window.CurrentTopic);
            Assert.True(window.Owner is null);
            window.Close();
            Assert.Equal(new[] { "快速上手", "日常操作", "状态含义", "常见问题", "术语表" }, HelpContent.Topics.Select(t => t.Title).ToList());

            string TextOf(HelpBlock block) => block switch
            {
                HelpParagraph p => p.Text,
                HelpHeading h => h.Text,
                HelpList l => string.Join("\n", l.Items),
                HelpTerms t => string.Join("\n", t.Rows.Select(r => r.Meaning)),
                _ => "",
            };
            var prose = string.Join("\n", HelpContent.Topics.SelectMany(t => t.Blocks).Select(TextOf));
            // 不得声称手改配置文件后自动热加载（服务没有文件监听）
            Assert.DoesNotContain("热加载", prose);
            Assert.DoesNotContain("自动加载", prose);
                        Assert.Contains("同样要重启 HotHA 服务才生效", prose);
            // 没有多余的产品对比说明，也没有向导里不存在的步骤
            Assert.DoesNotContain("差异", prose);
            Assert.DoesNotContain("对端 IP", prose);
            Assert.DoesNotContain("优先作为主机", prose);
            Assert.DoesNotContain("首页", prose);
        });
    }

    // ================= 每个窗口最多一个主色实心按钮 =================

    [Fact]
    public void 每个窗口最多一个主色实心按钮()   // 规格 11 #16
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            scenario.WriteConfig(Samples.Config(jobs: true));
            Dlg.Run(() => scenario.Window.RefreshNowAsync());
            var dead = Samples.Protecting(primary: false, peerAlive: false);
            var windows = new (string Name, Window Window, int Expected)[]
            {
                ("task-create", new TaskEditorDialog(new SyncJobPrefill(SyncKind.MySql)), 1),
                ("task-view", TaskEditorDialog.ForView(Samples.Config().SyncJobs[1]), 1),
                ("backup", new BackupConfigDialog(), 1),
                ("restore", new RestoreConfigDialog(scenario.Window), 1),
                ("maintenance", new MaintenanceDialog(), 1),
                ("elect-source", new ElectSourceDialog(() => Task.FromResult(PipeResult<ClusterStatusSnapshot>.Success(dead)), Samples.Config()), 0),
                ("select-service", new SelectServiceDialog(Array.Empty<string>()), 1),
                ("help", new HelpWindow(), 0),
                ("log-viewer", new LogViewerWindow(scenario.Service), 0),
                ("resource-monitor", new ResourceMonitorWindow(scenario.Service), 0),
            };
            try
            {
                foreach (var (name, window, expected) in windows)
                {
                    Dlg.Show(window);
                    var count = Tree.PrimarySolidButtonCount(window);
                    Assert.True(count == expected, $"{name}：主色实心按钮有 {count} 个（应为 {expected}）");
                }
            }
            finally
            {
                foreach (var (_, window, _) in windows)
                {
                    try { window.Close(); } catch { /* 已关闭 */ }
                }
            }

            // 设置页的每个分组：主窗口里只有命令栏那一个
            Dlg.Show(scenario.Window, 1366, 728);
            scenario.Window.Navigate(PageKind.Settings);
            foreach (var group in SettingsPage.Groups)
            {
                Page(scenario.Window).SelectGroup(group.Id);
                scenario.Window.UpdateLayout();
                StaContext.Pump();
                var count = Tree.PrimarySolidButtonCount(scenario.Window);
                Assert.True(count <= 1, $"设置 ▸ {group.Name}：主色实心按钮有 {count} 个");
            }
        });
    }

    // ================= 任务详情与新快照字段 =================

    [Fact]
    public void 任务详情_来历不明的文件有提示_完整状态文字原文显示()   // files 组的呈现要求
    {
        OnUi(async () =>
        {
            using var scenario = new DialogScenario();
            var cfg = Samples.Config();
            var snap = Samples.Protecting();
            var job = snap.Jobs.First(j => j.JobId == "files-biz");
            var status = "与主端一致（最近接收 10:28:01，本次运行已接收 12 个文件）（告警：对端有 3 个来历不明的条目未删除——目标端有、源端没有、且不是本任务同步来的，为防误删已保留；确认源端为权威后执行「完全镜像」清除）";
            job.State = "CaughtUp";
            job.Lag = status;
            scenario.WriteConfig(cfg);
            scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(snap);
            Dlg.Show(scenario.Window, 1366, 728);
            Dlg.Run(() => scenario.Window.RefreshNowAsync());
            scenario.Window.Navigate(PageKind.Tasks);
            var tasks = F<TasksPage>(scenario.Window, "_tasks");
            tasks.SelectJob("files-biz");
            scenario.Window.UpdateLayout();
            StaContext.Pump();
            var notes = Dlg.Texts(F<StackPanel>(tasks, "NotesList"));
            Assert.Contains(notes, n => n.Contains("3 个来历不明的文件") && n.Contains("默认不会被删除") && n.Contains("完全重新同步"));
            // 服务端的旧说法按规格换成统一的词，原文在悬停提示里
            Assert.Equal("后台服务报告：" + status.Replace("完全镜像", "完全重新同步"), Dlg.Texts(tasks).Single(t => t.StartsWith("后台服务报告：")));
            Assert.Equal(status, F<TextBlock>(tasks, "JobStatus").ToolTip);
            Assert.Empty(Dlg.Texts(tasks).Where(t => t.Contains("完全镜像")));
        });
    }

    [Fact]
    public void 完全重新同步的确认_文件任务写明会清除来历不明的文件()
    {
        OnUi(async () =>
        {
            var files = Samples.Config().SyncJobs[0];
            var danger = JobNotes.ResyncConfirm(files, "文件目录同步");
            Assert.Equal("重新同步", danger.ConfirmWord);
            Assert.Contains(danger.Consequences, c => c.Contains(@"C:\HotHA\data") && c.Contains("另一台服务器"));
            Assert.Contains(danger.Consequences, c => c.Contains("来历不明的文件") && c.Contains("清除"));
            var mysql = JobNotes.ResyncConfirm(Samples.Config().SyncJobs[1], "MySQL同步");
            Assert.Contains(mysql.Consequences, c => c.Contains("MySQL") && c.Contains("127.0.0.1:3306"));
            Assert.DoesNotContain(mysql.Consequences, c => c.Contains("来历不明"));
        });
    }

    [Fact]
    public void 角色变更进行中_入口置灰的原因带着当前步骤()   // Transition
    {
        OnUi(async () =>
        {
            using var scenario = new Scenario();
            StaContext.Invoke(() =>
            {
                States.Apply(scenario, "保护中");
                var snap = Samples.Protecting();
                snap.Transition = "切换前排空数据…";
                scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(snap);
                StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
                var c = scenario.Window.Commands;
                Assert.False(c.Switch!.CanExecute(null));
                Assert.Contains("切换前排空数据", scenario.Window.UnavailableReason(c.Switch, null));
                Assert.False(c.ToggleMaintenance!.CanExecute(null));
            });
        });
    }

    [Fact]
    public void 强制接管的第一步确认里显示自动接管被阻断的原因()   // TakeoverBlockedReason
    {
        OnUi(async () =>
        {
            using var scenario = new Scenario();
            using var answered = new Answered(answer: false);
            StaContext.Invoke(() =>
            {
                States.Apply(scenario, "尚未接管");
                var snap = Samples.Protecting(primary: false, peerAlive: false);
                snap.TakeoverBlockedReason = "数据落后 12 秒";
                scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(snap);
                StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
                scenario.Window.Commands.ForceTakeover!.Execute(null);
                StaContext.Pump();
                var box = answered.Shown.Single();
                Assert.Contains("数据落后 12 秒", box.Supplement);
                Assert.Contains("最后", box.Supplement);
            });
        });
    }

    [Fact]
    public void 网络隔离时以本机数据为准不可用并说明原因()   // Isolated
    {
        OnUi(async () =>
        {
            using var scenario = new Scenario();
            StaContext.Invoke(() =>
            {
                States.Apply(scenario, "尚未接管");
                var snap = Samples.Protecting(primary: false, peerAlive: false);
                snap.Isolated = true;
                scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(snap);
                StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
                var c = scenario.Window.Commands;
                Assert.False(c.ElectSource!.CanExecute(null));
                Assert.Contains("网络隔离", scenario.Window.UnavailableReason(c.ElectSource, null));
                Assert.Contains("先恢复网络", scenario.Window.UnavailableReason(c.ElectSource, null));
            });
        });
    }


    // ================= 禁用词扫描 =================

    private static readonly string[] Banned =
    {
        "Primary", "Standby", "Negotiating", "PendingPair", "CaughtUp", "Idle", "Paused", "Syncing",
        "job.", "WaitFor", "hotha-control", "cluster.json",
        "带入", "带出", "主备倒换", "应用服务", "私有网", "完全镜像", "选择数据源", "数据源选择", "群集", "备机",
        "NT服务", "NT 服务", "在线日志", "详细属性", "未决", "已追平", "首页",
        "切回", "切返", "升主", "夺取", "浮动 IP", "活动 IP", "全量重推", "重新镜像", "传输暂停", "滞后", "待处理项",
        "ping 见证", "见证服务器", "安装向导", "一次性码", "仲裁服务器", "磁贴", "作业",
    };

    private static IEnumerable<(string File, string Text)> VisibleText()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../src/Ha.Gui"));
        var files = new List<string>();
        files.AddRange(Directory.GetFiles(Path.Combine(root, "Dialogs")).Where(f => !Path.GetFileName(f).StartsWith("WizardWindow") && !Path.GetFileName(f).StartsWith("PairCodeDialog") && !Path.GetFileName(f).StartsWith("MessageBoxEx")));
        files.AddRange(Directory.GetFiles(Path.Combine(root, "Settings")));
        files.AddRange(new[] { Path.Combine(root, "Controls", "SettingsPage.xaml"), Path.Combine(root, "Controls", "SettingsPage.xaml.cs"), Path.Combine(root, "Controls", "TasksPage.xaml"), Path.Combine(root, "Controls", "TasksPage.xaml.cs") });
        files.AddRange(new[] { Path.Combine(root, "Services", "GuiServices.Dialogs.cs"), Path.Combine(root, "Services", "GuiServices.Settings.cs") });
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            string visible;
            if (file.EndsWith(".xaml"))
            {
                text = Regex.Replace(text, @"<!--.*?-->", "", RegexOptions.Singleline);
                // 属性值（文字、标题、提示）与标签之间的文本
                visible = string.Join("\n", Regex.Matches(text, @"\b(?:Text|Header|Title|Content|ToolTip|Hint|Placeholder\.Text|DisabledReason)=""([^""]*)""").Select(m => m.Groups[1].Value)
                    .Concat(Regex.Matches(text, @">\s*([^<>{}]+?)\s*<").Select(m => m.Groups[1].Value)));
            }
            else
            {
                text = Regex.Replace(text, @"^\s*//.*$", "", RegexOptions.Multiline);   // 注释不是界面文字
                text = Regex.Replace(text, "#region 旧说法映射.*?#endregion", "", RegexOptions.Singleline);
                // 帮助的术语表按规格注明「又称…」，是唯一允许出现旧说法的地方
                var lines = text.Split('\n').Where(l => !l.Contains("又称"));
                // 字符串字面量；插值字符串里花括号中的代码不是界面文字
                visible = string.Join("\n", lines.SelectMany(l => Regex.Matches(l, @"""((?:[^""\\]|\\.)*)""")
                    .Select(m => Regex.Replace(m.Groups[1].Value, @"\{[^{}]*\}", ""))));
            }
            yield return (Path.GetRelativePath(root, file), visible);
        }
    }

    [Fact]
    public void 界面文字不出现规格第9节停用的说法与内部名词()   // 规格 11 #5 / #15
    {
        OnUi(async () =>
        {
            var hits = new List<string>();
            foreach (var (file, text) in VisibleText())
            {
                foreach (var word in Banned)
                {
                    if (word is "Primary" or "Standby" or "Negotiating" or "PendingPair" or "CaughtUp" or "Idle" or "Paused" or "Syncing")
                    {
                        if (Regex.IsMatch(text, @"\b" + word + @"\b")) hits.Add($"{file}：{word}");
                    }
                    else if (text.Contains(word, StringComparison.Ordinal))
                    {
                        hits.Add($"{file}：{word}");
                    }
                }
                // 「仲裁」只允许出现在分组名「仲裁见证」里
                var arbitration = Regex.Replace(text, "仲裁见证", "");
                if (arbitration.Contains("仲裁")) hits.Add($"{file}：仲裁");
                // 「主机」只用于「原主机」（回切语境）与「主机故障」
                var host = Regex.Replace(text, "原主机", "");
                            host = Regex.Replace(host, "主机故障", "");
                    host = Regex.Replace(host, "主机名", "");
                    host = Regex.Replace(host, "主机有应答", "");
                if (host.Contains("主机")) hits.Add($"{file}：主机");
            }
            Assert.Empty(hits);
        });
    }
}
