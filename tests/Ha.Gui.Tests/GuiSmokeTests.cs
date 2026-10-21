using System.IO;
using System.Reflection;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Gui.Services;
using Ha.Gui;
using Ha.Gui.Dialogs;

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

    [Fact]
    public void MainWindow_构造不崩溃_且标题与版本正确()
    {
        var (title, version) = StaContext.Invoke(() =>
        {
            var win = new MainWindow();
            return (win.Title, Field<TextBlock>(win, "SbVersion").Text);
        });
        Assert.Contains("HotHA 控制中心", title); // 主窗口称呼
        Assert.Contains(AppInfo.DisplayVersion, version); // 版本唯一事实源落状态栏
    }

    /// <summary>服务器属性对话框冒烟：写一份带特征值的配置后构造（ctor 即 LoadFromConfig），
    /// 网络页控件值与配置一致、手动回切模式下门控时长置灰（原 PolicyPage 冒烟的 P1 承接）。
    /// HOTHA_CONFIG_DIR 指向临时目录——不依赖 %ProgramData% 是否已有 cluster.json。</summary>
    [Fact]
    public void ServerProperties_有配置时加载值一致_手动模式门控置灰()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-gui-props-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", dir);
        try
        {
            Ha.Core.Support.ConfigStore.Save(new ClusterConfig
            {
                Name = "gui-props-test",
                Failback = new FailbackConfig { Policy = "Manual", PeerStableSec = 111, ResyncGateSec = 222, VerifyBeforeSwitch = false, DeviationFiles = 7 },
                Heartbeat = new HeartbeatConfig { WitnessAddress = "192.0.2.9", WitnessAddresses = new List<string> { "192.0.2.10" }, ProbeTimeoutMs = 1500 }
            });
            var (sel, peerStable, verify, deviation, witness, extras, gateEnabled) = StaContext.Invoke(() =>
            {
                var dlg = new ServerPropertiesDialog(new Ha.Core.Contracts.ClusterStatusSnapshot());
                return (((ComboBoxItem)Field<ComboBox>(dlg, "CbFailbackPolicy").SelectedItem).Tag.ToString(),
                    Field<TextBox>(dlg, "TbPeerStableSec").Text,
                    Field<System.Windows.Controls.CheckBox>(dlg, "ChkVerifyBeforeSwitch").IsChecked == true,
                    Field<TextBox>(dlg, "TbDeviationFiles").Text,
                    Field<TextBox>(dlg, "TbWitnessAddress").Text,
                    Field<TextBox>(dlg, "TbWitnessAddresses").Text,
                    Field<TextBox>(dlg, "TbPeerStableSec").IsEnabled);
            });
            Assert.Equal("Manual", sel);
            Assert.Equal("111", peerStable);
            Assert.False(verify);
            Assert.Equal("7", deviation);
            Assert.Equal("192.0.2.9", witness);
            Assert.Equal("192.0.2.10", extras);
            Assert.False(gateEnabled);   // 手动模式下门控时长无意义 → 置灰
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", oldCfgDir);
            try { Directory.Delete(dir, true); } catch { /* 尽力清理 */ }
        }
    }

    [Fact]
    public void TaskEditor_默认构造不崩溃_初始态为不可提交()
    {
        var (formValid, btnEnabled) = StaContext.Invoke(() =>
        {
            var dlg = new TaskEditorDialog();
            return ((bool)Field<object>(dlg, "_formValid"), Field<Button>(dlg, "BtnOk").IsEnabled);
        });
        // 任务名为空 → 校验必须拦截（同时证明 Validate 在初始化完成后正常工作）
        Assert.False(formValid);
        Assert.False(btnEnabled);
    }

    [Fact]
    public void TaskEditor_补全必填项后_校验放行且按钮启用()
    {
        var (formValid, btnEnabled) = StaContext.Invoke(() =>
        {
            var dlg = new TaskEditorDialog();
            Field<TextBox>(dlg, "TbName").Text = "冒烟任务";
            Field<TextBox>(dlg, "FileSource").Text = Environment.SystemDirectory; // 必然存在的目录
            StaContext.Pump();
            return ((bool)Field<object>(dlg, "_formValid"), Field<Button>(dlg, "BtnOk").IsEnabled);
        });
        Assert.True(formValid);
        Assert.True(btnEnabled);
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
            Assert.Equal("关闭(C)", Field<Button>(view, "BtnOk").Content as string);
            Assert.False(Field<StackPanel>(view, "GeneralPanel").IsEnabled);
            Assert.False(Field<StackPanel>(view, "DataPanel").IsEnabled);
            Assert.True(Field<Button>(view, "BtnOk").IsEnabled); // 查看态恒可关

            var mod = TaskEditorDialog.ForModify(job, new[] { "other" });
            Assert.True(Field<TextBox>(mod, "TbName").IsReadOnly);
            Assert.False(Field<Button>(mod, "KindMySql").IsEnabled);
            Assert.False(Field<Button>(mod, "KindFiles").IsEnabled);
        });
    }

    /// <summary>创建向导「本机网络」步只配本机（用户决定，同「对端凭配对码加入、地址自动回写」的通行做法）：
    /// 不得出现对端 IP 输入与依赖它的连通性/环境检查按钮；本机侧三件套（心跳 IP/端口/见证）必须在；
    /// 左步骤栏只列到当前步。新向导中该步为第 4 步（欢迎/预检/角色在前）。</summary>
    [Fact]
    public void Wizard_创建模式本机网络步_只配本机_左栏只列到当前步()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-gui-wiz-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", dir); // 与 %ProgramData% 真实配置隔离
        try
        {
            StaContext.Invoke(() =>
            {
                var win = new WizardWindow();
                var go = win.GetType().GetMethod("Go", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(go);
                go!.Invoke(win, new object[] { 4 });
                StaContext.Pump();

                // 对端 IP 输入与依赖它的按钮已随「向导只配本机」移除（FindName 找不到即 XAML 已删净）
                Assert.Null(win.FindName("TbPeerIp"));
                Assert.Null(win.FindName("BtnPingPeer"));
                Assert.Null(win.FindName("BtnPeerEnvCheck"));

                // 本机侧控件与面板就位
                Assert.NotNull(win.FindName("CbLocalIp"));
                Assert.NotNull(win.FindName("TbHeartbeatPort"));
                Assert.NotNull(win.FindName("TbWitness"));
                Assert.Equal(System.Windows.Visibility.Visible,
                    ((StackPanel)win.FindName("PgNet")!).Visibility);
                Assert.Equal(System.Windows.Visibility.Collapsed,
                    ((StackPanel)win.FindName("PgJoinNet")!).Visibility);

                // 左步骤栏只列到当前步：创建模式共 8 步，第 4 步时只显示 4 项
                Assert.Equal(4, Field<StackPanel>(win, "StepList").Children.Count);

                // 本机网络步不再出现对端 IP 输入标签（说明性文字允许提及对端如何加入）
                var texts = new List<string>();
                CollectText((StackPanel)win.FindName("PgNet")!, texts);
                Assert.DoesNotContain(texts, t => t.Contains("对端机器 IP"));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", oldCfgDir);
            try { Directory.Delete(dir, true); } catch { /* 尽力清理 */ }
        }
    }

    /// <summary>加入模式：步骤栏切为 5 步制、加入面板在第 4 步可见、创建模式面板（VIP/任务）不再出现。</summary>
    [Fact]
    public void Wizard_加入模式_步骤栏五步制_加入面板就位()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-gui-wizjoin-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", dir);
        try
        {
            StaContext.Invoke(() =>
            {
                var win = new WizardWindow();
                var joinMode = win.GetType().GetField("_joinMode", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(joinMode);
                joinMode!.SetValue(win, true);
                var go = win.GetType().GetMethod("Go", BindingFlags.NonPublic | BindingFlags.Instance);
                go!.Invoke(win, new object[] { 4 });
                StaContext.Pump();

                Assert.Equal(System.Windows.Visibility.Visible,
                    ((StackPanel)win.FindName("PgJoinNet")!).Visibility);
                Assert.Equal(System.Windows.Visibility.Collapsed,
                    ((StackPanel)win.FindName("PgVip")!).Visibility);   // VIP/任务由主节点下发，对备机隐藏
                Assert.Equal(4, Field<StackPanel>(win, "StepList").Children.Count);

                go!.Invoke(win, new object[] { 5 });
                StaContext.Pump();
                Assert.Equal(5, Field<StackPanel>(win, "StepList").Children.Count); // 加入模式全 5 步
                Assert.Equal(System.Windows.Visibility.Visible,
                    ((Grid)win.FindName("PgJoinConfirm")!).Visibility);
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", oldCfgDir);
            try { Directory.Delete(dir, true); } catch { /* 尽力清理 */ }
        }
    }

    /// <summary>MainWindow 进程内 RTB 渲染存证（2026-10-20 视觉仲裁）：dist 单文件 GUI 在本机
    /// 呈现白窗（CopyFromScreen 与 UIA 均空）而源码态构造正常——RTB 是唯一可信渲染证据
    /// （memory：MPO 捕获失明教训）。截图存 %TEMP%\hotha-rtb-main.png 供视觉核查。</summary>
    [Fact]
    public void MainWindow_RTB渲染存证()
    {
        var path = StaContext.Invoke(() =>
        {
            var win = new MainWindow();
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
            win.Close();
            StaContext.Pump();
            return path;
        });
        Assert.True(System.IO.File.Exists(path), "RTB 截图未落盘");
        Assert.True(new System.IO.FileInfo(path).Length > 10_000, "RTB 截图过小（疑似空白渲染）");
    }

    private static void CollectText(System.Windows.DependencyObject node, List<string> texts)
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
            if (child is TextBlock tb) texts.Add(tb.Text ?? "");
            else CollectText(child, texts);
        }
    }
}
