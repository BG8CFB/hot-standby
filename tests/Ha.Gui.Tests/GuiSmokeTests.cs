using System.IO;
using System.Reflection;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;
using Ha.Gui;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Settings;
using Ha.Gui.Wizard;

using static Ha.Gui.Tests.WizardThread;

namespace Ha.Gui.Tests;

/// <summary>
/// GUI 冒烟测试：在 STA 宿主上构造主窗口与全部对话框（对话框族 P1 重构后的形态），
/// 拦截「构造即崩」级缺陷（如 XAML 加载期事件触发时末段元素未接线导致的 NullReferenceException）。
/// 不做交互/业务逻辑深测——那些由引擎侧单测与 e2e 覆盖。
/// </summary>
public class GuiSmokeTests
{
    private static T Field<T>(object obj, string name)
    {
        var f = obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"字段 {name} 不存在（XAML 与 code-behind 是否同步改名？）");
        return (T)(f.GetValue(obj) ?? throw new InvalidOperationException($"字段 {name} 为 null"));
    }

    /// <summary>主窗口经假的管道通道构造（重设计后的主窗口）：标题与状态栏版本号。</summary>
    [Fact]
    public void MainWindow_构造不崩溃_且标题与版本正确()
    {
        using var scenario = new Scenario();
        var (title, version) = StaContext.Invoke(() =>
            (scenario.Window.Title, Field<TextBlock>(scenario.Window, "SbVersion").Text));
        Assert.Contains("HotHA 控制中心", title); // 主窗口称呼沿用（规格 1/2 §2.1）
        Assert.Contains(AppInfo.DisplayVersion, version); // 版本唯一事实源落状态栏
    }

    /// <summary>服务器属性对话框冒烟：写一份带特征值的配置后构造（ctor 即 LoadFromConfig），
    /// 网络页控件值与配置一致、手动回切模式下门控时长置灰（原 PolicyPage 冒烟的 P1 承接）。
    /// HOTHA_CONFIG_DIR 指向临时目录——不依赖 %ProgramData% 是否已有 cluster.json。</summary>
    [Fact]
    public void SettingsForms_有配置时加载值一致_手动模式门控置灰()
    {
        using var scenario = new Scenario();
        scenario.WriteConfig(new ClusterConfig
        {
            Name = "gui-props-test",
            Failback = new FailbackConfig { Policy = "Manual", PeerStableSec = 111, ResyncGateSec = 222, VerifyBeforeSwitch = false, DeviationFiles = 7 },
            Heartbeat = new HeartbeatConfig { WitnessAddress = "192.0.2.9", WitnessAddresses = new List<string> { "192.0.2.10" }, ProbeTimeoutMs = 1500, IntervalMs = 1500 },
        });
        var (manual, peerStable, verify, deviation, witness, extras, gateEnabled, intervalText, intervalErrors) = StaContext.Invoke(() =>
        {
            var cfg = Ha.Core.Support.ConfigStore.TryLoad()!;
            var witnessForm = new WitnessSettings(scenario.Window);
            var failbackForm = new FailbackSettings(scenario.Window);
            var networkForm = new NetworkSettings(scenario.Window);
            witnessForm.LoadFrom(cfg);
            failbackForm.LoadFrom(cfg);
            networkForm.LoadFrom(cfg);
            return (((bool?)Field<RadioButton>(failbackForm, "RbManual").IsChecked) == true,
                Field<Ha.Gui.Dialogs.NumberBox>(failbackForm, "NumStable").Text,
                Field<System.Windows.Controls.CheckBox>(failbackForm, "ChkVerify").IsChecked == true,
                Field<Ha.Gui.Dialogs.NumberBox>(failbackForm, "NumDeviation").Text,
                Field<TextBox>(witnessForm, "TbWitness").Text,
                Field<TextBox>(witnessForm, "TbWitnesses").Text,
                Field<Grid>(failbackForm, "AutoGates").IsEnabled,
                Field<Ha.Gui.Dialogs.NumberBox>(networkForm, "NumInterval").Text,
                networkForm.Validate().Count);
        });
        Assert.True(manual);                    // 手动回切
        Assert.Equal("111", peerStable);
        Assert.False(verify);
        Assert.Equal("7", deviation);
        Assert.Equal("192.0.2.9", witness);
        Assert.Equal("192.0.2.10", extras);
        Assert.False(gateEnabled);             // 手动模式下门控时长无意义 → 置灰
        Assert.Equal("1.5", intervalText);     // 1500 毫秒按一位小数回填，不再存不回去
        Assert.Equal(0, intervalErrors);
    }

    [Fact]
    public void TaskEditor_默认构造不崩溃_初始态为不可提交()
    {
        var (openedClean, okEnabled, name, valid, errors) = StaContext.InvokeAsync(async () =>
        {
            var dlg = new TaskEditorDialog();
            var clean = dlg.VisibleErrors.Count == 0 && dlg.TopErrorValue == "";
            var enabled = Field<Button>(dlg, "BtnOk").IsEnabled;
            var defaultName = dlg.NameValue;
            var ok = await dlg.ValidateAllAsync();
            return (clean, enabled, defaultName, ok, dlg.VisibleErrors.ToList());
        });
        Assert.True(openedClean, "打开就带着报错");
        Assert.True(okEnabled);
        Assert.Equal("文件目录同步", name);     // 默认名与现有任务重名时自动编号
        Assert.False(valid);                    // 源目录没填 → 校验必须拦截
        Assert.Contains(errors, e => e.Key == TaskField.FileSource && e.Message == "请选择要同步的源目录");
    }

    [Fact]
    public void TaskEditor_补全必填项后_校验放行且按钮启用()
    {
        var (valid, okEnabled, errors) = StaContext.InvokeAsync(async () =>
        {
            var dlg = new TaskEditorDialog();
            Field<TextBox>(dlg, "TbName").Text = "冒烟任务";
            Field<TextBox>(dlg, "FileSource").Text = Environment.SystemDirectory; // 必然存在的目录
            var ok = await dlg.ValidateAllAsync();
            return (ok, Field<Button>(dlg, "BtnOk").IsEnabled, dlg.VisibleErrors.ToList());
        });
        Assert.True(valid);
        Assert.True(okEnabled);
        Assert.Empty(errors);
    }

    /// <summary>MySQL bin 目录「留空=按 PATH 自动探测」的表单语义（2026-10-25 修复）：
    /// 留空不得拦截建任务（曾因预填猜测路径+无条件存在性校验，新建即卡死）；
    /// 填了才校验存在；三个目录类字段（MySQL bin / SQL 备份 / PG bin）的浏览按钮必须就位。</summary>
    [Fact]
    public void TaskEditor_MySqlBinDir_留空放行_填不存在路径拦截_三浏览按钮就位()
    {
        var (nameOk, emptyOk, badPath, goodPath, browseButtons, badErrors) = StaContext.InvokeAsync(async () =>
        {
            var dlg = new TaskEditorDialog();
            // 切到 MySQL 类型。回归点①：切完类型自动填的默认名必须过自家名称校验（规则：不含空格）
            Field<RadioButton>(dlg, "KindMySql").IsChecked = true;
            var defaultNameValid = TaskEditorRules.NameError(dlg.NameValue, Array.Empty<string>(), null) is null && dlg.VisibleErrors.Count == 0;

            // 赋值须与控件默认值不同才会触发 TextChanged（WPF 同值赋值无事件）
            Field<TextBox>(dlg, "MyHost").Text = "192.168.1.10";
            Field<TextBox>(dlg, "MyUser").Text = "syncuser";
            Field<PasswordBox>(dlg, "MyPassword").Password = "pw";

            Field<TextBox>(dlg, "MyBinDir").Text = @"C:\hotha-definitely\not-exist\bin";
            var ok2 = await dlg.ValidateAllAsync();
            var badErrors = dlg.VisibleErrors.ToList();

            Field<TextBox>(dlg, "MyBinDir").Text = ""; // 非空→空：留空 = 自动查找，不得拦截
            var ok1 = await dlg.ValidateAllAsync();

            Field<TextBox>(dlg, "MyBinDir").Text = Environment.SystemDirectory;
            var ok3 = await dlg.ValidateAllAsync();

            var btns = dlg.FindName("BtnBrowseMyBin") is Button
                    && dlg.FindName("BtnBrowseSqlBackup") is Button
                    && dlg.FindName("BtnBrowsePgBin") is Button
                    && dlg.FindName("BtnBrowseSource") is Button
                    && dlg.FindName("BtnBrowseTarget") is Button;
            return (defaultNameValid, ok1, ok2, ok3, btns, badErrors);
        });
        Assert.True(nameOk, "切类型的默认名必须通过名称校验");
        Assert.True(emptyOk, "留空 = 自动查找，不得拦截");
        Assert.False(badPath);  // 显式填写时的存在性校验保留
        Assert.Contains(badErrors, e => e.Key == TaskField.MySqlBinDir && e.Message.Contains("不存在"));
        Assert.True(goodPath);
        Assert.True(browseButtons);
    }

    [Fact]
    public void Maintenance_构造不崩溃_时长校验生效()
    {
        // 回归：曾因 Style 引用不存在的 TxtBox 键，构造即 XamlParseException（未实例化窗口 = 测试盲区）
        var (initOk, zero, huge, restored, errorShown, errorCleared) = StaContext.Invoke(() =>
        {
            var dlg = new MaintenanceDialog();
            var ok = dlg.Submit();
            Field<RadioButton>(dlg, "RbCustom").IsChecked = true;
            Field<Ha.Gui.Dialogs.NumberBox>(dlg, "NumMinutes").Text = "0";
            var bad1 = dlg.Submit();
            var shown = dlg.MinutesError;
            Field<Ha.Gui.Dialogs.NumberBox>(dlg, "NumMinutes").Text = "9999";
            var bad2 = dlg.Submit();
            Field<Ha.Gui.Dialogs.NumberBox>(dlg, "NumMinutes").Text = "720";
            var good = dlg.Submit();
            var cleared = dlg.MinutesError;
            return (ok, bad1, bad2, good, shown, cleared);
        });
        Assert.Equal(60, initOk);   // 默认 1 小时 → 可提交
        Assert.Null(zero);          // 0 越界拦截
        Assert.Null(huge);          // 1440 以上拦截
        Assert.Equal(720, restored);
        Assert.Contains("请输入 1 到 1440", errorShown);
        Assert.Equal("", errorCleared);
    }

    [Fact]
    public void MainWindow_OnClosing_无托盘时不拦截关闭()
    {
        // 托盘常驻后关闭按钮=隐藏；但托盘不可用（测试宿主无 Ha.Gui.App / 生产中创建失败）
        // 必须退回「关闭即退出」，否则窗口隐藏后无处唤起。测试宿主构造的 Application 非
        // Ha.Gui.App → _tray 为 null → OnClosing 不得 Cancel。
        using var scenario = new Scenario();
        var canceled = StaContext.Invoke(() =>
        {
            var args = new System.ComponentModel.CancelEventArgs();
            typeof(MainWindow).GetMethod("OnClosing",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(scenario.Window, new object[] { args });
            return args.Cancel;
        });
        Assert.False(canceled);
    }

    [Fact]
    public void TrayIcon_图标资源可解析()
    {
        // 托盘创建失败是静默降级（IsAlive=false → 关闭即退出形态），URI 错了 GUI 不会报错
        // 只是无托盘——用资源解析断言把这条无声失败路径锁死在单测层
        var ok = StaContext.Invoke(() =>
            System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/HotHA.Gui;component/Assets/hotha.ico")) is not null);
        Assert.True(ok);
    }

    [Fact]
    public void TaskEditor_修改合并_保留引擎调优键并归一小写旧键()
    {
        // 2026-10-24 修复回归：旧 GUI 写小写键（引擎大小写敏感读取丢配置）+ 修改态曾整体重建
        // Settings 丢弃对话框未暴露的调优键（PeerHost/Databases 等）
        var res = StaContext.Invoke(() =>
        {
            var job = new SyncJobDefinition
            {
                Id = "j1", Kind = SyncKind.MySql, Name = "legacyjob",
                Settings = new Dictionary<string, string>
                {
                    ["host"] = "127.0.0.1", ["port"] = "3306", ["user"] = "repl",
                    ["password"] = "oldpw", ["rootPassword"] = "oldroot",
                    ["binDir"] = Environment.SystemDirectory,
                    ["PeerHost"] = "192.168.129.12", ["Databases"] = "appdb",
                }
            };
            var dlg = TaskEditorDialog.ForModify(job, Array.Empty<string>());
            return (SyncJobDefinition)typeof(TaskEditorDialog)
                .GetMethod("BuildResult", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(dlg, Array.Empty<object>())!;
        });
        var s = res.Settings;
        Assert.Equal("192.168.129.12", s["PeerHost"]);            // 未暴露键原样保留
        Assert.Equal("appdb", s["Databases"]);
        Assert.Equal("j1", res.Id);                                // 修改保留 Id
        // 引擎规范键读到旧小写键的值（合并字典大小写不敏感，值的实际键拼写可能仍是旧拼写）
        Assert.Equal("oldpw", s["Password"]);
        Assert.Equal("oldroot", s["RootPassword"]);
        Assert.Equal("127.0.0.1", s["Host"]);
        Assert.Equal(Environment.SystemDirectory, s["BinDir"]);
    }

    [Fact]
    public void TaskEditor_SqlServer认证映射为引擎键_清除authMode旧键()
    {
        var s = StaContext.Invoke(() =>
        {
            var job = new SyncJobDefinition
            {
                Id = "j2", Kind = SyncKind.SqlServer, Name = "legacysql",
                Settings = new Dictionary<string, string>
                {
                    ["instance"] = "127.0.0.1\\SQLEXPRESS", ["database"] = "appdb",
                    ["authMode"] = "Sql", ["user"] = "sa", ["password"] = "sapw",
                    ["backupDir"] = "C:\\HotHA\\sqlbackup", ["RetentionHours"] = "48",
                }
            };
            var dlg = TaskEditorDialog.ForModify(job, Array.Empty<string>());
            return ((SyncJobDefinition)typeof(TaskEditorDialog)
                .GetMethod("BuildResult", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(dlg, Array.Empty<object>())!).Settings;
        });
        Assert.Equal("sapw", s["SaPassword"]);                     // 认证方式映射为引擎键
        Assert.False(s.ContainsKey("IntegratedSecurity"));
        Assert.Equal("127.0.0.1\\SQLEXPRESS", s["Instance"]);
        Assert.Equal("appdb", s["Database"]);
        Assert.Equal("C:\\HotHA\\sqlbackup", s["BackupDir"]);
        Assert.Equal("48", s["RetentionHours"]);                   // 调优键保留
        Assert.False(s.ContainsKey("authMode"));                   // 引擎不认识的旧键清除
        Assert.False(s.ContainsKey("user"));
    }

    [Theory]
    [InlineData("MySql")]
    [InlineData("SqlServer")]
    [InlineData("PostgreSql")]
    [InlineData("Files")]
    public void TaskEditor_向导预填构造不崩溃(string kindName)
    {
        var kind = Enum.Parse<SyncKind>(kindName);
        StaContext.Invoke(() =>
        {
            var dlg = new TaskEditorDialog(new SyncJobPrefill(kind, "192.168.1.10", "3307", "SQLEXPRESS"));
            Assert.NotNull(dlg);
        });
    }

    /// <summary>三态冒烟（创建/修改/查看）：查看态三面板只读、确定钮变「关闭」；
    /// 修改态名称与类型锁定（集群内身份标识不得漂移）。</summary>
    [Fact]
    public void TaskEditor_三态_查看只读_修改锁名与类型()
    {
        var job = new SyncJobDefinition
        {
            Id = "smoke-job",
            Kind = SyncKind.MySql,
            Name = "smoke",
            Settings = new Dictionary<string, string> { ["host"] = "127.0.0.1", ["port"] = "3306" },
        };
        StaContext.Invoke(() =>
        {
            var view = TaskEditorDialog.ForView(job);
            Assert.Equal("关闭", Field<Button>(view, "BtnOk").Content as string);
            Assert.Equal(System.Windows.Visibility.Collapsed, Field<Button>(view, "BtnCancel").Visibility);
            Assert.True(Field<TextBox>(view, "TbName").IsReadOnly);
            Assert.True(Field<TextBox>(view, "MyHost").IsReadOnly);
            Assert.True(Field<Button>(view, "BtnOk").IsEnabled); // 查看态恒可关
            Assert.False(Field<Ha.Gui.Controls.CommandButton>(view, "BtnTest").IsEnabled); // 只读，不能测试连接

            var mod = TaskEditorDialog.ForModify(job, new[] { "other" });
            Assert.True(Field<TextBox>(mod, "TbName").IsReadOnly);
            Assert.Equal(System.Windows.Visibility.Visible, Field<Ha.Gui.Controls.Icon>(mod, "NameLock").Visibility);
            Assert.False(Field<RadioButton>(mod, "KindMySql").IsEnabled);
            Assert.False(Field<RadioButton>(mod, "KindFiles").IsEnabled);
            // 不能再点，但选中的那一张仍然高亮（修改态要能看出是哪种类型）
            Assert.True(Field<RadioButton>(mod, "KindMySql").IsChecked);
            Assert.False(Field<RadioButton>(mod, "KindFiles").IsChecked);
        });
    }

    /// <summary>
    /// 配置向导创建支「心跳网络」步。原用例断言「只配本机、不得出现对端 IP 输入、步骤栏只列到当前步」；
    /// 主控裁决 1（GUI-DECISIONS §1 / §2.2）取消了「创建向导不收集对端」的硬限制，改为可选的「对端心跳地址」
    /// 与「测试连通」按钮；规格 1/2 §4.0 规定步骤栏始终列出全部步骤。所以本用例改为断言：旧版必填的对端 IP
    /// 输入框及其依赖的两个按钮没有回来；可选的对端地址与「测试连通」在；本机侧三件套（心跳地址 / 端口 / 见证）在；
    /// 默认选中已连接的有线网卡；步骤栏在第 3 步时列出全部 7 步。
    /// </summary>
    [Fact]
    public Task Wizard_创建支心跳网络步_可选对端地址_步骤栏列出全部步骤() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var win = sc.Window;
        Assert.Null(win.FindName("TbPeerIp"));
        Assert.Null(win.FindName("BtnPingPeer"));
        Assert.Null(win.FindName("BtnPeerEnvCheck"));

        win.GoTo(WizardStep.Heartbeat);
        await win.EnterCurrentAsync();
        var page = win.Page<HeartbeatStep>();
        Assert.Equal(WizardStep.Heartbeat, sc.Step);

        // 本机侧控件与可选的对端地址就位
        Assert.NotNull(WizardTree.Get<ComboBox>(page, "CbHeartbeat"));
        Assert.NotNull(WizardTree.Get<TextBox>(page, "TbHeartbeatPort"));
        Assert.NotNull(WizardTree.Get<TextBox>(page, "TbWitness"));
        Assert.NotNull(WizardTree.Get<TextBox>(page, "TbPeer"));
        Assert.NotNull(WizardTree.Get<CommandButton>(page, "BtnTestPeer"));
        var combo = WizardTree.Get<ComboBox>(page, "CbHeartbeat");
        Assert.Equal("192.168.1.204/24 · 以太网", WizardTree.TextOf(((ComboBoxItem)combo.SelectedItem).Content));
        Assert.Equal("5390", WizardTree.Get<TextBox>(page, "TbHeartbeatPort").Text);

        // 步骤栏始终列出全部步骤：创建支共 7 步，第 3 步时前两步已完成、当前是第 3 步
        Assert.Equal(7, win.RailTitles.Count);
        Assert.Equal(new[] { "已完成", "已完成", "当前", "未到", "未到", "未到", "未到" }, win.RailStates);

        // 对端地址是选填项：标签写明「可选」，不再有必填的对端机器 IP
        var texts = WizardTree.Texts(page);
        Assert.DoesNotContain(texts, t => t.Contains("对端机器 IP"));
        Assert.Contains("对端心跳地址（可选）", texts);
    });

    /// <summary>
    /// 加入模式：原用例断言「步骤栏 5 步制、加入面板在第 4 步可见、VIP 页不再出现」；规格 1/2 §4.0 / §4.2
    /// 改为 4 步（角色 → 环境检查 → 连接主节点 → 确认并加入）。本用例断言：从角色页选「加入现有集群」后步骤栏切为
    /// 4 步、连接主节点页就位、确认并加入页就位，创建支的 VIP 页不在加入支里。
    /// </summary>
    [Fact]
    public Task Wizard_加入支四步制_连接主节点页就位() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var win = sc.Window;
        WizardTree.Get<RadioButton>(win.Page<RoleStep>(), "CardJoin").IsChecked = true;
        Assert.Equal(4, win.RailTitles.Count);
        Assert.Equal(new[] { "角色", "环境检查", "连接主节点", "确认并加入" }, win.RailTitles);

        win.GoTo(WizardStep.JoinConnect);
        await win.EnterCurrentAsync();
        Assert.Same(win.Page<JoinConnectStep>(), WizardTree.CurrentPage(win));
        Assert.Equal(4, win.RailTitles.Count);
        Assert.NotNull(WizardTree.Get<TextBox>(win.Page<JoinConnectStep>(), "TbJoinAddress"));

        sc.Window.State.JoinGrant = Samples.Config();
        win.GoTo(WizardStep.JoinConfirm);
        await win.EnterCurrentAsync();
        Assert.Same(win.Page<JoinConfirmStep>(), WizardTree.CurrentPage(win));
        Assert.Equal(4, win.RailTitles.Count);
        Assert.Equal("加入集群", win.PrimaryText);
        // 虚拟 IP / 任务由主节点下发：加入支里没有这两个页面
        Assert.DoesNotContain("虚拟 IP", win.RailTitles);
        Assert.DoesNotContain("同步任务", win.RailTitles);
    });

    /// <summary>MainWindow 进程内 RTB 渲染存证（2026-10-20 视觉仲裁）：dist 单文件 GUI 在本机
    /// 呈现白窗（CopyFromScreen 与 UIA 均空）而源码态构造正常——RTB 是唯一可信渲染证据
    /// （memory：MPO 捕获失明教训）。截图存 %TEMP%\hotha-rtb-main.png 供视觉核查。</summary>
    [Fact]
    public void MainWindow_RTB渲染存证()
    {
        // 保护中（本机主节点）的真实代码渲染：假的管道通道给状态与事件，窗口自身的刷新逻辑出画面
        var path = StaContext.Invoke(() =>
        {
            using var scenario = new Scenario();
            scenario.WriteConfig(Samples.Config());
            scenario.Service.Status = PipeResult<Ha.Core.Contracts.ClusterStatusSnapshot>.Success(Samples.Protecting());
            scenario.Service.Events = PipeResult<IReadOnlyList<EventLineDto>>.Success(Samples.Events().ToList());
            StaContext.InvokeAsync(() => scenario.Window.RefreshNowAsync());
            var win = scenario.Window;
            win.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
            win.Left = -20000;
            win.Top = -20000;
            win.ShowInTaskbar = false;
            win.ShowActivated = false;
            win.Show();
            StaContext.Pump();
            win.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => { }));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)win.ActualWidth, (int)win.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(win);
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hotha-rtb-main.png");
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = System.IO.File.Create(path)) enc.Save(fs);
            return path;
        });
        Assert.True(System.IO.File.Exists(path), "RTB 截图未落盘");
        Assert.True(new System.IO.FileInfo(path).Length > 10_000, "RTB 截图过小（疑似空白渲染）");
    }

    /// <summary>节点卡：本机画出 status 上的占用率，绑定了但本机没有的网卡写「缺失」；
    /// 对端没有占用率时写「未上报」，在线且心跳自报主节点时徽章是「主节点」（原用例「主机」按术语表改为「主节点」）。</summary>
    [Fact]
    public void NodeCard_占用率与网卡行_对端不把在线写成备节点()
    {
        var (selfText, peerRole, peerText) = StaContext.Invoke(() =>
        {
            var cfg = new ClusterConfig
            {
                Self = new NodeInfo { LocalAddress = "192.0.2.1" },
                Peer = new NodeInfo { PeerAddress = "192.0.2.2" },
                Vip = new VipConfig { Ip = "192.0.2.10", AdapterName = "不存在的网卡" }
            };
            var selfSnap = new Ha.Core.Contracts.ClusterStatusSnapshot
            {
                EngineRunning = true,
                EngineState = "PendingPair",
                MyRole = NodeRole.Unknown,
                CpuPercent = 12,
                MemPercent = 34,
                DiskPercent = 56,
                DiskFreeGb = 10.5,
                Vip = "192.0.2.10"
            };
            var peerSnap = new Ha.Core.Contracts.ClusterStatusSnapshot
            {
                EngineRunning = true,
                EngineState = "Primary",
                PeerAlive = true,
                PeerRole = NodeRole.Primary,
                PeerHealth = NodeHealth.Online,
                Vip = "192.0.2.10",
                PeerVipHeld = true
            };
            var nics = new NicSnapshot(NetProbe.EnumIps().Select(e => new NicFact(e.Adapter, e.Ip, e.Prefix, true, false)).ToList(), DateTime.UtcNow);
            var selfView = ClusterStatusMapper.Map(selfSnap, cfg, null, nics, DateTime.Now, Environment.MachineName);
            var peerView = ClusterStatusMapper.Map(peerSnap, cfg, null, nics, DateTime.Now, Environment.MachineName);
            var self = new Ha.Gui.Controls.NodeCard(isSelf: true);
            self.Apply(selfView.Self);
            var peer = new Ha.Gui.Controls.NodeCard(isSelf: false);
            peer.Apply(peerView.Peer);
            // 网卡清单在「详情」里：展开后再读文字（收起的折叠区没有参与布局，不在可视化树里）
            self.ShowDetails(true);
            peer.ShowDetails(true);

            var host = new System.Windows.Window
            {
                Width = 520, Height = 820,
                Content = new StackPanel { Children = { self, peer } }
            };
            host.Show();
            StaContext.Pump();
            host.UpdateLayout();
            var a = Tree.Texts(self);
            var b = Tree.Texts(peer);
            var role = Field<Ha.Gui.Controls.StatusBadge>(peer, "RoleBadge").Text;
            host.Close();
            StaContext.Pump();
            return (a, role, b);
        });

        Assert.Contains(selfText, t => t.Contains("12%"));
        Assert.Contains(selfText, t => t.Contains("34%"));
        Assert.Contains(selfText, t => t.Contains("56%"));
        Assert.Contains(selfText, t => t.Contains("剩余 10.5"));
        Assert.Contains(selfText, t => t == "缺失");
        Assert.Contains(selfText, t => t == "不存在的网卡");
        if (NetProbe.EnumIps().Count > 0)
            Assert.Contains(selfText, t => t == "其他");
        Assert.Equal("主节点", peerRole);
        Assert.Contains(peerText, t => t == "未上报");
        Assert.DoesNotContain(peerText, t => t == "备机");
        Assert.DoesNotContain(peerText, t => t == "备节点");
    }
}
