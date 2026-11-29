using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>任务编辑器（规格 2/2 §5.1）的逻辑缺陷回归：UX-28、GUI-22、GUI-23、GUI-36、UX-25、GUI-18、字段级错误定位。</summary>
public class DialogTaskEditorTests
{
    private static T F<T>(object target, string name) => Dlg.Field<T>(target, name);

    /// <summary>让场景里的服务在线并刷新一轮：对话框据此判断「测试连接」可用。</summary>
    private static void Online(DialogScenario scenario, ClusterStatusSnapshot snapshot)
    {
        scenario.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(snapshot);
        Dlg.Run(() => scenario.Window.RefreshNowAsync());
    }

    private static TaskEditorDialog MysqlEditor(TaskEditorDialog dlg)
    {
        F<RadioButton>(dlg, "KindMySql").IsChecked = true;
        F<TextBox>(dlg, "MyHost").Text = "192.168.1.10";
        F<TextBox>(dlg, "MyUser").Text = "syncuser";
        F<PasswordBox>(dlg, "MyPassword").Password = "pw";
        return dlg;
    }

    private static string Messages(TaskEditorDialog dlg) =>
        string.Join(" | ", dlg.VisibleErrors.Select(e => e.Key + "=" + e.Message));

    // ============ UX-28：打开时不带着报错；默认值自己能过校验 ============

    [Theory]
    [InlineData(SyncKind.Files)]
    [InlineData(SyncKind.MySql)]
    [InlineData(SyncKind.PostgreSql)]
    [InlineData(SyncKind.SqlServer)]
    public void 四种类型打开时都不带报错_默认值里没有本机不存在的路径(SyncKind kind)
    {
        var (openedClean, paths, defaultNames, valid, messages) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog(new SyncJobPrefill(kind));
            var openedClean = dlg.VisibleErrors.Count == 0 && dlg.TopErrorValue == "";
            var paths = new[] { F<TextBox>(dlg, "FileSource").Text, F<TextBox>(dlg, "SqlBackupDir").Text, F<TextBox>(dlg, "MyBinDir").Text, F<TextBox>(dlg, "PgBinDir").Text }
                .Where(p => p.Length > 0).ToList();
            // 只补必填项、不动带出的默认值：默认值必须自己就能过校验
            if (kind == SyncKind.Files) F<TextBox>(dlg, "FileSource").Text = Environment.SystemDirectory;
            if (kind == SyncKind.MySql || kind == SyncKind.PostgreSql) F<PasswordBox>(dlg, kind == SyncKind.MySql ? "MyPassword" : "PgPassword").Password = "pw";
            if (kind == SyncKind.SqlServer)
            {
                F<TextBox>(dlg, "SqlInstance").Text = @"127.0.0.1\SQLEXPRESS";
                F<TextBox>(dlg, "SqlDatabase").Text = "appdb";
                F<TextBox>(dlg, "SqlBackupDir").Text = Environment.SystemDirectory;
            }
            var names = new[] { F<NumberBox>(dlg, "FileRate").Text, F<NumberBox>(dlg, "FileScanInterval").Text, F<TextBox>(dlg, "PgSlot").Text, F<TextBox>(dlg, "MyPort").Text, F<TextBox>(dlg, "PgPort").Text };
            var valid = await dlg.ValidateAllAsync();
            return (openedClean, paths, names, valid, Messages(dlg));
        });
        Assert.True(openedClean, kind + "：打开即带报错");
        // 默认带出的目录必须在本机真实存在（不存在的路径不能当默认值：一打开就过不了校验）
        Assert.All(paths, p => Assert.True(Directory.Exists(p), p));
        Assert.Contains("300", defaultNames);     // 兜底扫描间隔默认 300 秒
        Assert.Contains("hotha_slot", defaultNames);
        Assert.True(valid, messages);
    }

    [Fact]
    public void 新建文件任务_目标目录默认跟随源目录_保存时两端相同()
    {
        var (followed, ok, job) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog();
            F<TextBox>(dlg, "TbName").Text = "dir-link";
            F<TextBox>(dlg, "FileSource").Text = Environment.SystemDirectory;
            // 源目录改了，目标目录跟着变（GUI-22）
            var followed = F<TextBox>(dlg, "FileTarget").Text == Environment.SystemDirectory;
            var ok = await dlg.ValidateAllAsync();
            return (followed, ok, (SyncJobDefinition)Dlg.Call(dlg, "BuildResult")!);
        });
        Assert.True(followed, "目标目录没有跟随源目录");
        Assert.True(ok);
        Assert.Equal(Environment.SystemDirectory, job.Settings["targetDir"]);
        Assert.Equal(Environment.SystemDirectory, job.Settings["sourceDir"]);
    }

    [Fact]
    public void 取消两端相同后_目标目录必填且必须是完整路径()
    {
        var (empty, relative, valid, messages) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog();
            F<TextBox>(dlg, "TbName").Text = "dir-target";
            F<TextBox>(dlg, "FileSource").Text = Environment.SystemDirectory;
            F<CheckBox>(dlg, "ChkSameTarget").IsChecked = false;
            F<TextBox>(dlg, "FileTarget").Text = "";
            var empty = (await dlg.ValidateAllAsync(), Messages(dlg));
            F<TextBox>(dlg, "FileTarget").Text = "data";
            var relative = (await dlg.ValidateAllAsync(), Messages(dlg));
            F<TextBox>(dlg, "FileTarget").Text = @"D:\data\recv";
            var valid = await dlg.ValidateAllAsync();
            return (empty, relative, valid, Messages(dlg));
        });
        Assert.False(empty.Item1);
        Assert.Contains("Files.Target", empty.Item2);
        Assert.False(relative.Item1, "相对路径不能放行（引擎启动后才报错）");
        Assert.Contains("完整的绝对路径", relative.Item2);
        Assert.True(valid, messages);
    }

    // ============ 名称 ============

    [Theory]
    [InlineData("", "请输入名称")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefg", "名称不能超过 31 个字符")]
    [InlineData("有 空格", "名称不能包含空格")]
    public void 名称规则_逐条给出原因(string name, string expected)
    {
        Assert.Equal(expected, TaskEditorRules.NameError(name, new[] { "别的" }, null));
    }

    [Fact]
    public void 名称重名报错_修改态保留原名不算重名()
    {
        Assert.Equal("已经有同名的任务", TaskEditorRules.NameError("MySQL同步", new[] { "MySQL同步" }, null));
        Assert.Null(TaskEditorRules.NameError("MySQL同步", new[] { "MySQL同步" }, "MySQL同步"));
    }

    [Fact]
    public void 默认名与现有任务重名时自动编号_默认名不含空格()
    {
        Assert.Equal("文件目录同步", TaskEditorRules.SuggestName(SyncKind.Files, new[] { "MySQL同步" }));
        Assert.Equal("文件目录同步2", TaskEditorRules.SuggestName(SyncKind.Files, new[] { "文件目录同步" }));
        Assert.Equal("文件目录同步3", TaskEditorRules.SuggestName(SyncKind.Files, new[] { "文件目录同步", "文件目录同步2" }));
        foreach (var kind in new[] { SyncKind.Files, SyncKind.MySql, SyncKind.PostgreSql, SyncKind.SqlServer })
        {
            var name = TaskEditorRules.DefaultName(kind);
            Assert.DoesNotContain(" ", name);   // 默认名必须过自家「不含空格」的规则
            Assert.True(TaskEditorRules.NameError(name, Array.Empty<string>(), null) is null);
        }
    }

    [Fact]
    public void 名称输入停顿后校验_名称里有空格就报在名称下面()
    {
        var (early, later) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog();
            F<TextBox>(dlg, "TbName").Text = "有 空格";
            var early = dlg.VisibleErrors.ToList();     // 停顿 400 毫秒之前不报，不在每个字符上打断输入
            await Task.Delay(700);                       // 泵消息期间 400 毫秒的停顿计时器到点
            return (early, dlg.VisibleErrors.ToList());
        });
        Assert.Empty(early);
        Assert.Single(later);
        Assert.Equal((TaskField.Name, "名称不能包含空格"), (later[0].Key, later[0].Message));
    }

    // ============ 行内校验：错误定位到字段、焦点落在第一个出错字段 ============

    [Fact]
    public void 行内校验_错误落在对应字段_提交时焦点落在第一个出错字段()
    {
        var (ok, errors, focused) = Dlg.Run(async () =>
        {
            var dlg = MysqlEditor(new TaskEditorDialog());
            Dlg.Show(dlg);
            F<TextBox>(dlg, "MyPort").Text = "70000";
            F<TextBox>(dlg, "PgSlot").Text = "UPPER";
            return (await dlg.ValidateAllAsync(), dlg.VisibleErrors.ToList(), dlg.FocusedFieldKey);
        });
        Assert.False(ok);
        // 当前类型是 MySQL：别的类型的字段（哪怕填了非法值）不参与校验
        Assert.Single(errors);
        Assert.Equal(TaskField.MySqlPort, errors[0].Key);
        Assert.Equal("请输入 1 到 65535 之间的端口", errors[0].Message);
        Assert.Equal(TaskField.MySqlPort, focused);
    }

    [Fact]
    public void 修正后错误立即消失_输入过程中只做格式检查()
    {
        var (shown, cleared) = Dlg.Run(async () =>
        {
            var dlg = MysqlEditor(new TaskEditorDialog());
            F<TextBox>(dlg, "MyPort").Text = "abc";
            await dlg.ValidateAllAsync();
            var shown = dlg.VisibleErrors.Count;
            F<TextBox>(dlg, "MyPort").Text = "3307";
            StaContext.Pump();
            return (shown, dlg.VisibleErrors.Count);
        });
        Assert.Equal(1, shown);
        Assert.Equal(0, cleared);
    }

    [Fact]
    public void 目录存在性不在界面线程上同步做_填一个不存在主机的共享路径输入不卡()
    {
        var (elapsed, errorAfterFocus) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog();
            F<TextBox>(dlg, "TbName").Text = "unc-path";
            var box = F<TextBox>(dlg, "FileSource");
            // 敲进一个解析不到的 UNC 路径并立刻失焦：任何磁盘 / 网络访问都不该在这段同步代码里发生（GUI-23）
            var watch = System.Diagnostics.Stopwatch.StartNew();
            box.Text = @"\\hotha-no-such-host.invalid\share";
            box.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, box));
            watch.Stop();
            var errorAfterFocus = dlg.VisibleErrors.ToList();
            await Task.Delay(150);
            return (watch.ElapsedMilliseconds, errorAfterFocus);
        });
        Assert.True(elapsed < 200, $"界面线程被目录检查阻塞了 {elapsed} 毫秒");
        // 这个路径格式合法：格式检查当场不报错；存在性在后台查
        Assert.DoesNotContain(errorAfterFocus, e => e.Key == TaskField.FileSource);
    }

    // ============ GUI-36：切换类型不残留旧值 ============

    [Fact]
    public void 切换类型_别的类型的字段与时段不会写进结果()
    {
        var (files, mysql) = Dlg.Run(() =>
        {
            var dlg = new TaskEditorDialog();
            F<CheckBox>(dlg, "ChkUseSyncWindow").IsChecked = true;
            F<TextBox>(dlg, "TbSyncWindow").Text = "22:00-06:00";
            F<PasswordBox>(dlg, "MyPassword").Password = "should-not-leak";
            var files = (SyncJobDefinition)Dlg.Call(dlg, "BuildResult")!;   // 仍是文件任务：MySQL 的密码不该进去
            F<RadioButton>(dlg, "KindMySql").IsChecked = true;             // 切到没有「时段」的类型
            var mysql = (SyncJobDefinition)Dlg.Call(dlg, "BuildResult")!;
            return (files, mysql);
        });
        Assert.Equal(SyncKind.Files, files.Kind);
        Assert.DoesNotContain(files.Settings, kv => kv.Value == "should-not-leak");
        Assert.Equal("22:00-06:00", files.Settings["InitialSyncWindow"]);
        Assert.Equal(SyncKind.MySql, mysql.Kind);
        Assert.DoesNotContain("InitialSyncWindow", mysql.Settings.Keys);   // 隐藏起来的旧时段不带走
        Assert.DoesNotContain("sourceDir", mysql.Settings.Keys);           // 文件任务的目录不进去
    }

    [Fact]
    public void SQLServer选账号认证时密码必填()
    {
        var (noPassword, good) = Dlg.Run(async () =>
        {
            var dlg = new TaskEditorDialog(new SyncJobPrefill(SyncKind.SqlServer, InstanceName: @"127.0.0.1\SQLEXPRESS"));
            F<TextBox>(dlg, "SqlDatabase").Text = "appdb";
            F<ComboBox>(dlg, "SqlAuth").SelectedIndex = 1;   // SQL Server 账号
            F<TextBox>(dlg, "SqlBackupDir").Text = Environment.SystemDirectory;
            var noPassword = (await dlg.ValidateAllAsync(), Messages(dlg));
            F<PasswordBox>(dlg, "SqlPassword").Password = "sapw";
            var good = (await dlg.ValidateAllAsync(), Messages(dlg));
            return (noPassword, good);
        });
        Assert.False(noPassword.Item1);
        Assert.Contains(TaskField.SqlPassword, noPassword.Item2);
        Assert.True(good.Item1, good.Item2);
    }

    // ============ 保存：经保存通道、带修订号、字段级错误 ============

    [Fact]
    public void 从任务页新建_保存走保存通道并带打开时的修订号()
    {
        using var scenario = new DialogScenario();
        var cfg = scenario.WriteConfig(Samples.Config(jobs: false));
        scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { ProvidersReloadedOnly = true });
        var (closed, request) = Dlg.Run(async () =>
        {
            var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>());
            MysqlEditor(dlg);
            F<TextBox>(dlg, "MyPort").Text = "3307";
            var closed = await dlg.SaveOrCloseAsync();
            return (closed, scenario.Service.RequestsOf(Ops.ConfigSave).Single());
        });
        Assert.True(closed);
        // 修订号以磁盘上读出来的为准（读取时存量配置会被迁移成修订号 1）
        Assert.Equal(ConfigStore.TryLoad()!.ConfigRevision, request.BaseRevision);
        var job = request.Config!.SyncJobs.Single();
        Assert.Equal(SyncKind.MySql, job.Kind);
        Assert.Equal("3307", job.Settings["Port"]);
        Assert.Equal("pw", job.Settings["Password"]);
        Assert.Equal("192.168.1.10", job.Settings["Host"]);
        Assert.True(job.Enabled && job.WaitForCatchUpOnFailover);   // 新任务默认启用、默认等待数据追平
        Assert.Contains(OperationLog.Snapshot(), r => r.Action.StartsWith("添加同步任务「") && r.Success);
    }

    [Fact]
    public void 修改任务_在原任务上合并_保留未暴露的调优键()
    {
        using var scenario = new DialogScenario();
        var cfg = Samples.Config(jobs: false);
        cfg.SyncJobs.Add(new SyncJobDefinition
        {
            Id = "keep-me", Kind = SyncKind.PostgreSql, Name = "pg", WaitForCatchUpOnFailover = false,
            Settings = new Dictionary<string, string> { ["host"] = "10.0.0.5", ["port"] = "5432", ["user"] = "repl", ["password"] = "old", ["slotName"] = "hotha_slot", ["Databases"] = "appdb" },
        });
        scenario.WriteConfig(cfg);
        scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { ProvidersReloadedOnly = true });
        var (closed, request) = Dlg.Run(async () =>
        {
            var dlg = TaskEditorDialog.ForEdit(scenario.Window, cfg.SyncJobs[0], new[] { "pg" });
            F<PasswordBox>(dlg, "PgPassword").Password = "new";
            Assert.True(dlg.NameReadOnly, "修改态名称锁定");
            var closed = await dlg.SaveOrCloseAsync();
            return (closed, scenario.Service.RequestsOf(Ops.ConfigSave).Single());
        });
        Assert.True(closed);
        var job = request.Config!.SyncJobs.Single();
        Assert.Equal("keep-me", job.Id);
        Assert.Equal("new", job.Settings["password"]);
        Assert.Equal("appdb", job.Settings["Databases"]);       // 未暴露的键原样保留
        Assert.False(job.WaitForCatchUpOnFailover);               // 原值不被默认值盖掉
        Assert.Equal(ConfigStore.TryLoad()!.ConfigRevision, request.BaseRevision);
    }

    [Fact]
    public void 服务端拒绝_字段级原因显示到对应字段_窗口不关()
    {
        using var scenario = new DialogScenario();
        scenario.WriteConfig(Samples.Config(jobs: false));
        scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(
            new PipeFailure(PipeFailureKind.Rejected, "端口与心跳端口相同", null), new ControlResponse
            {
                Ok = false, Error = "端口与心跳端口相同",
                ConfigSave = new ConfigSaveResultDto
                {
                    Errors = new List<FieldErrorDto> { new("SyncJobs[0].Settings[Port]", "端口与心跳端口相同"), new("SyncJobs[1].Name", "别的任务的错") },
                },
            });
        var (closed, errors, top) = Dlg.Run(async () =>
        {
            var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>());
            MysqlEditor(dlg);
            var closed = await dlg.SaveOrCloseAsync();
            return (closed, dlg.VisibleErrors.ToList(), dlg.TopErrorValue);
        });
        Assert.False(closed, "被拒绝了窗口不能关");
        Assert.Contains(errors, e => e.Key == TaskField.MySqlPort && e.Message == "端口与心跳端口相同");
        // 别的任务的错不往这个表单的字段上贴，显示在顶部
        Assert.Contains("别的任务的错", top);
        Assert.Contains(OperationLog.Snapshot(), r => !r.Success && r.Action.StartsWith("添加同步任务"));
    }

    [Fact]
    public void 字段路径映射_按任务在配置里的下标对应()
    {
        var (mapped, unmapped) = FieldPathMapper.MapForJob(new[]
        {
            new FieldErrorDto("SyncJobs[2].Settings[sourceDir]", "目录重叠"), new FieldErrorDto("SyncJobs[0].Name", "别人的"),
            new FieldErrorDto("SyncJobs.Name", "不带下标也算本任务"), new FieldErrorDto("Vip.Ip", "虚拟 IP"),
        }, 2, TaskField.ServerPathMap(SyncKind.Files));
        Assert.Equal(TaskField.FileSource, mapped[0].Key);
        Assert.Equal(TaskField.Name, mapped[1].Key);
        Assert.Equal(new[] { "别人的", "虚拟 IP" }, unmapped.Select(u => u.Message).ToArray());
    }

    // ============ 保存超时（GUI-18）：不说成「服务端拒绝」 ============

    [Fact]
    public void 保存超时不会显示成服务端拒绝_如实告知可能仍在保存()
    {
        using var scenario = new DialogScenario();
        var cfg = scenario.WriteConfig(Samples.Config(jobs: false));
        scenario.Service.OnSave = (_, _) => PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待回应超时", null));
        scenario.Service.ConfigGet = PipeResult<ClusterConfig?>.Success(cfg);   // 回读到的还是旧配置
        using var answered = new Answered();
        Dlg.Run(async () =>
        {
            var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>());
            MysqlEditor(dlg);
            return await dlg.SaveOrCloseAsync();
        });
        Assert.False(answered.Shown.Any(b => (b.Instruction + b.Supplement).Contains("没有接受")), "超时不能说成服务端拒绝");
        var box = answered.Shown.Single();
        Assert.Contains("超时", box.Instruction);
        Assert.Contains("不要重复保存", box.Supplement);
        Assert.Contains(OperationLog.Snapshot(), r => !r.Success && r.Detail.Contains("超时"));
    }

    // ============ 测试连接（UX-25） ============

    [Fact]
    public void 测试连接_用当前填写的账号实际连一次_结果写在按钮右侧()
    {
        using var scenario = new DialogScenario();
        scenario.WriteConfig(Samples.Config());
        Online(scenario, Samples.Protecting());
        scenario.Service.OnDbTest = (_, _) => new DbTestResult(true, true, "连接成功（版本 8.0.46）", "8.0.46");
        var (text, sent) = Dlg.Run(async () =>
        {
            var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>());
            MysqlEditor(dlg);
            F<TextBox>(dlg, "MyPort").Text = "3307";
            await dlg.TestConnectionAsync();
            return (dlg.TestResultText, scenario.Service.DbTests.Single());
        });
        Assert.Equal("连接成功（版本 8.0.46）", text);
        Assert.Equal("3307", sent["Port"]);
        Assert.Equal("syncuser", sent["User"]);
        Assert.Equal("pw", sent["Password"]);
        DbTestCapability.Reset();
    }

    [Fact]
    public void 当前版本的服务不支持连接测试_按钮置灰并写明原因_不做假成功()
    {
        using var scenario = new DialogScenario();
        scenario.WriteConfig(Samples.Config());
        Online(scenario, Samples.Protecting());
        // OnDbTest 为 null：按真实旧版服务的行为回答——应答里没有连接结果
        try
        {
            var (first, enabledAfter, reason, second) = Dlg.Run(async () =>
            {
                var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.PostgreSql), Array.Empty<string>());
                F<PasswordBox>(dlg, "PgPassword").Password = "pw";
                Assert.True(dlg.TestButtonEnabled);
                await dlg.TestConnectionAsync();
                var first = dlg.TestResultText;
                // 再打开一个编辑器：不必白试，按钮直接置灰并写明原因
                var again = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.SqlServer), Array.Empty<string>());
                return (first, dlg.TestButtonEnabled, Dlg.Field<CommandButton>(again, "BtnTest").DisabledReason, again.TestButtonEnabled);
            });
            Assert.Equal("当前版本的 HotHA 服务不支持连接测试", first);
            Assert.False(enabledAfter);
            Assert.Equal("当前版本的 HotHA 服务不支持连接测试", reason);
            Assert.False(second);
        }
        finally
        {
            DbTestCapability.Reset();
        }
    }

    [Fact]
    public void 表单改动后测试结果清空_服务没有运行时按钮置灰并说明原因()
    {
        using var scenario = new DialogScenario();
        scenario.WriteConfig(Samples.Config());
        // 服务没有运行：先刷新一轮，编辑器据此把「测试连接」置灰并写明原因
        Dlg.Run(() => scenario.Window.RefreshNowAsync());
        var offlineReason = Dlg.Run(() =>
        {
            var dlg = TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>());
            return Dlg.Field<CommandButton>(dlg, "BtnTest").DisabledReason;
        });
        Assert.Equal("HotHA 服务没有运行，暂时不能测试连接", offlineReason);

        Online(scenario, Samples.Protecting());
        scenario.Service.OnDbTest = (_, _) => new DbTestResult(true, false, "连接被拒绝：账号或密码不正确。请确认该账号有复制权限。", null);
        var (shown, cleared) = Dlg.Run(async () =>
        {
            var dlg = MysqlEditor(TaskEditorDialog.ForAdd(scenario.Window, new SyncJobPrefill(SyncKind.MySql), Array.Empty<string>()));
            await dlg.TestConnectionAsync();
            var shown = dlg.TestResultText;
            F<TextBox>(dlg, "MyUser").Text = "other";
            return (shown, dlg.TestResultText);
        });
        Assert.Contains("连接被拒绝", shown);
        Assert.Null(cleared);
        DbTestCapability.Reset();
    }

    // ============ 只收集定义的用法（配置向导） ============

    [Fact]
    public void 只收集定义的用法_保存只交出任务定义_不碰保存通道()
    {
        using var scenario = new DialogScenario();
        var (closed, result, saves) = Dlg.Run(async () =>
        {
            var dlg = MysqlEditor(new TaskEditorDialog(new SyncJobPrefill(SyncKind.MySql), new[] { "MySQL同步" }));
            var closed = await dlg.SaveOrCloseAsync();
            return (closed, dlg.Result, scenario.Service.CountOf(Ops.ConfigSave));
        });
        Assert.True(closed);
        Assert.NotNull(result);
        Assert.Equal("MySQL同步2", result!.Name);     // 与现有任务重名时自动编号
        Assert.Equal(0, saves);
    }

    [Fact]
    public void 没有接入服务时_测试连接按钮显示但不可点并说明原因()
    {
        var (enabled, reason) = Dlg.Run(() =>
        {
            var dlg = new TaskEditorDialog(new SyncJobPrefill(SyncKind.MySql));
            return (dlg.TestButtonEnabled, Dlg.Field<CommandButton>(dlg, "BtnTest").DisabledReason);
        });
        Assert.False(enabled);
        Assert.Contains("「编辑」", reason);
    }
}
