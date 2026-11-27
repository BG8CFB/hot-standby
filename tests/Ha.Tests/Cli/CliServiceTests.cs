using Ha.Cli;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 服务命令：start / stop 的状态机（AGT-03）、install 的路径规范化与失败回滚、uninstall 的幂等。
/// SCM 用 FakeService 建模（控制只在本该被接受的状态下才被接受），不装卸真实服务。
/// </summary>
public class CliServiceTests
{
    /// <summary>在进程当前目录下建放 Ha.Agent.exe 的临时目录：相对路径按当前目录展开，同盘才有相对路径可言。</summary>
    private static string NewAgentDir()
    {
        var dir = Path.Combine(Environment.CurrentDirectory, "cli-svc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------- AGT-03：stop 等到真正停止，start 处理过渡态 ----------------

    [Fact]
    public async Task stop后start_连续十次_每次等到状态到位再动作_最终Running()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Running;
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(ExitCodes.Success, await rig.RunAsync("stop"));
            Assert.Equal(SvcState.Stopped, rig.Services.Service.State);
            Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
            Assert.Equal(SvcState.Running, rig.Services.Service.State);
        }

        var o = rig.Console.Output;
        Assert.Equal(10, CliTest.Count(o, "HotHA 服务已停止"));
        Assert.Equal(10, CliTest.Count(o, "HotHA 服务已启动"));
        // 每一轮恰好一停一起：没有在过渡态上多发控制，也没有一次被 SCM 拒绝
        Assert.Equal(Enumerable.Range(0, 10).SelectMany(_ => new[] { "Stop", "Start" }), rig.Services.Service.Accepted);
        Assert.Empty(rig.Services.Service.Rejected);
    }

    [Fact]
    public async Task stop_服务正在停止_StopPending_不再下发停止_等到Stopped才报成功()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.StopPending;
        rig.Services.Service.PendingPolls = 3;
        rig.Services.Service.SettlesTo = SvcState.Stopped;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("stop"));
        Assert.Contains("HotHA 服务已停止", rig.Console.Output);
        Assert.Empty(rig.Services.Service.Accepted);
        Assert.Equal(SvcState.Stopped, rig.Services.Service.State);
    }

    [Fact]
    public async Task stop_服务正在启动_StartPending_先等它落定_运行后再停()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.StartPending;
        rig.Services.Service.PendingPolls = 2;
        rig.Services.Service.SettlesTo = SvcState.Running;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("stop"));
        Assert.Equal(new[] { "Stop" }, rig.Services.Service.Accepted);
        Assert.Equal(SvcState.Stopped, rig.Services.Service.State);
    }

    [Fact]
    public async Task stop_停不下来_返回1且不报已停止()
    {
        var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
        rig.Services.Service.State = SvcState.StopPending;
        rig.Services.Service.PendingPolls = int.MaxValue;
        rig.Services.Service.SettlesTo = SvcState.Stopped;
        rig.Services.Service.NeverReaches.Add(SvcState.Stopped);

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("stop"));
        Assert.Contains("秒内未停止", rig.Console.Output);
        Assert.DoesNotContain("HotHA 服务已停止", rig.Console.Output);
        Assert.Equal(SvcState.StopPending, rig.Services.Service.State);
    }

    [Fact]
    public async Task start_服务正在停止_StopPending_等落定后只启动一次()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.StopPending;
        rig.Services.Service.PendingPolls = 4;
        rig.Services.Service.SettlesTo = SvcState.Stopped;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
        Assert.Equal(new[] { "Start" }, rig.Services.Service.Accepted);
        Assert.Equal(SvcState.Running, rig.Services.Service.State);
        Assert.Contains("HotHA 服务已启动", rig.Console.Output);
    }

    [Fact]
    public async Task start_服务已在启动中_StartPending_不重复下发_等到Running()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.StartPending;
        rig.Services.Service.PendingPolls = 2;
        rig.Services.Service.SettlesTo = SvcState.Running;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
        Assert.Empty(rig.Services.Service.Accepted);
        Assert.Equal(SvcState.Running, rig.Services.Service.State);
    }

    [Fact]
    public async Task start_上一次启动失败回落Stopped_重新拉起()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.StartPending;
        rig.Services.Service.PendingPolls = 2;
        rig.Services.Service.SettlesTo = SvcState.Stopped;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
        Assert.Equal(new[] { "Start" }, rig.Services.Service.Accepted);
        Assert.Equal(SvcState.Running, rig.Services.Service.State);
    }

    [Fact]
    public async Task start_过渡态迟迟不落定_返回1且不下发控制()
    {
        var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
        rig.Services.Service.State = SvcState.StopPending;
        rig.Services.Service.PendingPolls = int.MaxValue;
        rig.Services.Service.SettlesTo = SvcState.Stopped;

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("start"));
        Assert.Contains("秒内未落定（当前 StopPending）", rig.Console.Output);
        Assert.Empty(rig.Services.Service.Accepted);
    }

    [Fact]
    public async Task start_超时进不了Running_返回1且不报已启动()
    {
        var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
        rig.Services.Service.NeverReaches.Add(SvcState.Running);

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("start"));
        Assert.Contains("HotHA 服务 0 秒内未进入运行状态", rig.Console.Output);
        Assert.DoesNotContain("HotHA 服务已启动", rig.Console.Output);
    }

    [Fact]
    public async Task start_服务处于Paused_走恢复而不是重新启动()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Paused;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("start"));
        Assert.Equal(new[] { "Continue" }, rig.Services.Service.Accepted);
    }

    [Fact]
    public async Task start与stop_服务未安装_返回1并提示安装()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.NotInstalled;

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("start"));
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("stop"));
        Assert.Contains("HotHA 服务未安装（先执行 hotha install）", rig.Console.Output);
        Assert.Empty(rig.Services.Service.Accepted);
    }

    [Fact]
    public async Task start_被SCM拒绝_返回1并带出内层原因()
    {
        var rig = new CliRig();
        rig.Services.Service.DenyControl = true;

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("start"));
        Assert.Contains("错误: HotHA 服务启动失败", rig.Console.Output);
        Assert.Contains("拒绝访问", rig.Console.Output);
    }

    // ---------------- install ----------------

    [Fact]
    public async Task install_全新安装_按序下发sc_放行防火墙_拉起服务()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.GetFullPath(Path.Combine(dir, "Ha.Agent.exe"));
            File.WriteAllText(exe, "");
            var rig = new CliRig();
            rig.Services.Service.State = SvcState.NotInstalled;

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("install", exe));

            var sc = rig.Services.ScCalls;
            Assert.Equal(3, sc.Count);
            Assert.StartsWith("create HotHA binPath= \"" + exe + "\" start= auto DisplayName=", sc[0]);
            Assert.StartsWith("description HotHA ", sc[1]);
            Assert.StartsWith("failure HotHA reset= 86400 actions= restart/5000/restart/10000/restart/60000", sc[2]);
            Assert.Equal((5390, 5391), Assert.Single(rig.Firewall.Ensured));
            Assert.Equal(new[] { "Start" }, rig.Services.Service.Accepted);
            Assert.Contains("服务 HotHA 安装完成（开机自启 + 崩溃自动重启）", rig.Console.Output);
            Assert.Contains("HotHA 服务已启动", rig.Console.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_相对路径与残留外层引号_都规范成绝对路径再注册()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.GetFullPath(Path.Combine(dir, "Ha.Agent.exe"));
            File.WriteAllText(exe, "");
            var relative = PathCompat.GetRelativePath(Environment.CurrentDirectory, exe);
            Assert.StartsWith("cli-svc-", relative);

            foreach (var arg in new[] { relative, "\"" + exe + "\"" })
            {
                var rig = new CliRig();
                rig.Services.Service.State = SvcState.NotInstalled;
                Assert.Equal(ExitCodes.Success, await rig.RunAsync("install", arg));
                Assert.StartsWith("create HotHA binPath= \"" + exe + "\"", Assert.Single(rig.Services.ScCalls, c => c.StartsWith("create ")));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_覆盖升级_先停旧服务再用sc_config刷新定义_不重新create()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig();
            rig.Services.Service.State = SvcState.Running;

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("install", exe));

            var sc = rig.Services.ScCalls;
            Assert.StartsWith("config HotHA binPath= \"" + Path.GetFullPath(exe) + "\"", sc[0]);
            Assert.DoesNotContain(sc, c => c.StartsWith("create "));
            Assert.Equal(new[] { "Stop", "Start" }, rig.Services.Service.Accepted);
            Assert.Contains("服务 HotHA 已更新到本次安装的程序并重启（升级完成）", rig.Console.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_不带参数_默认注册CLI同目录的HaAgent()
    {
        // 测试宿主目录随 Ha.Agent 工程引用带着 Ha.Agent.exe，正是「当前 exe 同目录」的形态
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.NotInstalled;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("install"));

        var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Ha.Agent.exe"));
        Assert.StartsWith("create HotHA binPath= \"" + expected + "\"", Assert.Single(rig.Services.ScCalls, c => c.StartsWith("create ")));
    }

    [Theory]
    [InlineData("install", @"C:\no-such-dir\Ha.Agent.exe", "")]
    [InlineData("install", "a", "b")]
    public async Task install_找不到服务程序或参数不合法_返回2_不碰服务(string a, string b, string c)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c)));
        Assert.Contains("用法: hotha install [Ha.Agent.exe 路径]", rig.Console.Output);
        Assert.Empty(rig.Services.ScCalls);
        Assert.Empty(rig.Services.Service.Accepted);
    }

    [Fact]
    public async Task install_sc_create被拒_返回1_没有东西需要回滚()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig();
            rig.Services.Service.State = SvcState.NotInstalled;
            rig.Services.OnSc = a => a.StartsWith("create ", StringComparison.Ordinal) ? (5, "Access is denied.") : null;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));
            Assert.Contains("sc create 失败（返回 5）: Access is denied.", rig.Console.Output);
            Assert.Contains("安装失败", rig.Console.Output);
            Assert.DoesNotContain(rig.Services.ScCalls, c => c.StartsWith("delete "));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_全新安装服务起不来_回滚删除服务并返回1()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
            rig.Services.Service.State = SvcState.NotInstalled;
            rig.Services.Service.NeverReaches.Add(SvcState.Running);

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));

            Assert.Contains("delete HotHA", rig.Services.ScCalls);
            Assert.Contains("安装失败，已回滚（服务 HotHA 已删除）", rig.Console.Output);
            Assert.DoesNotContain("安装完成", rig.Console.Output);
            Assert.Equal(SvcState.NotInstalled, rig.Services.Service.State);
            // 回滚也要撤掉本次安装放行的防火墙规则，不在系统里留下没有主人的放行规则
            Assert.Equal(1, rig.Firewall.RemoveAllCalls);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_全新安装后续步骤失败_同样回滚()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig();
            rig.Services.Service.State = SvcState.NotInstalled;
            rig.Services.OnSc = a => a.StartsWith("description ", StringComparison.Ordinal) ? (5, "denied") : null;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));
            Assert.Contains("sc description 失败（返回 5）: denied", rig.Console.Output);
            Assert.Contains("delete HotHA", rig.Services.ScCalls);
            Assert.Equal(SvcState.NotInstalled, rig.Services.Service.State);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_覆盖升级服务起不来_保留既有服务_返回1()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
            rig.Services.Service.State = SvcState.Running;
            rig.Services.Service.NeverReaches.Add(SvcState.Running);

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));

            Assert.DoesNotContain(rig.Services.ScCalls, c => c.StartsWith("delete "));
            Assert.Contains("升级未完成: 服务启动失败", rig.Console.Output);
            Assert.DoesNotContain("升级完成）", rig.Console.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_覆盖升级中途失败_把被停掉的服务重新拉起()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig();
            rig.Services.Service.State = SvcState.Running;
            rig.Services.OnSc = a => a.StartsWith("failure ", StringComparison.Ordinal) ? (5, "denied") : null;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));

            Assert.Equal(new[] { "Stop", "Start" }, rig.Services.Service.Accepted);
            Assert.Equal(SvcState.Running, rig.Services.Service.State);
            Assert.Contains("sc failure 失败（返回 5）: denied；升级未完成，服务已恢复运行", rig.Console.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task install_覆盖升级旧服务停不下来_不刷新定义_返回1()
    {
        var dir = NewAgentDir();
        try
        {
            var exe = Path.Combine(dir, "Ha.Agent.exe");
            File.WriteAllText(exe, "");
            var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
            rig.Services.Service.State = SvcState.Running;
            rig.Services.Service.NeverReaches.Add(SvcState.Stopped);

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("install", exe));

            Assert.Empty(rig.Services.ScCalls);
            Assert.Equal(new[] { "Stop" }, rig.Services.Service.Accepted);
            Assert.Contains("旧服务未停止，无法刷新服务定义", rig.Console.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------- uninstall ----------------

    [Fact]
    public async Task uninstall_先等停止再删除_移除防火墙规则()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Running;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("uninstall"));

        Assert.Equal(new[] { "Stop" }, rig.Services.Service.Accepted);
        Assert.Equal("delete HotHA", Assert.Single(rig.Services.ScCalls));
        // 按「全部移除」清规则：逐条删固定名称会漏掉附加心跳链路的 HotHA-Heartbeat-Extra-*
        Assert.Equal(1, rig.Firewall.RemoveAllCalls);
        Assert.Empty(rig.Firewall.Removed);
        Assert.Contains("服务 HotHA 已卸载", rig.Console.Output);
        Assert.Equal(SvcState.NotInstalled, rig.Services.Service.State);
    }

    [Fact]
    public async Task uninstall_服务本就不存在_也算成功_仍清理防火墙规则()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.NotInstalled;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("uninstall"));

        Assert.Contains("服务 HotHA 未安装，无需卸载", rig.Console.Output);
        Assert.Empty(rig.Services.ScCalls);
        Assert.Equal(1, rig.Firewall.RemoveAllCalls);
    }

    [Theory]
    [InlineData(1072, "已标记删除")]
    [InlineData(1060, "服务已不存在")]
    public async Task uninstall_服务已标记删除或已不存在_按成功处理(int code, string note)
    {
        var rig = new CliRig();
        rig.Services.OnSc = _ => (code, "done");
        rig.Services.Service.State = SvcState.Stopped;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("uninstall"));
        Assert.Contains("服务 HotHA 已卸载（SCM 返回 " + code, rig.Console.Output);
        Assert.Contains(note, rig.Console.Output);
    }

    [Fact]
    public async Task uninstall_删除被拒_返回1()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Stopped;
        rig.Services.OnSc = _ => (5, "Access is denied.");

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("uninstall"));
        Assert.Contains("sc delete 失败（返回 5）: Access is denied.", rig.Console.Output);
        Assert.DoesNotContain("已卸载", rig.Console.Output);
    }

    [Fact]
    public async Task uninstall_服务停不下来_不删除_返回1()
    {
        var rig = new CliRig { ServiceWait = TimeSpan.FromMilliseconds(60) };
        rig.Services.Service.State = SvcState.Running;
        rig.Services.Service.NeverReaches.Add(SvcState.Stopped);

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("uninstall"));
        Assert.Empty(rig.Services.ScCalls);
        Assert.Contains("未能停止，未删除", rig.Console.Output);
    }
}
