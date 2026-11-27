using Ha.Cli;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// CLI 回归：命令行解析规则、退出码约定、帮助文本，以及经控制管道的各命令的输出与退出码。
/// 外部依赖全部是内存替身（CliTestSupport），调用路径与进程入口相同（CliHost.RunAsync），不连真实管道。
/// 退出码约定：0 成功 / 1 失败 / 2 用法错误 / 3 交互确认未通过。
/// </summary>
public class CliRegressTests
{
    // ---------------- 帮助与顶层解析 ----------------

    [Fact]
    public async Task 无参数与help_打印帮助_返回0()
    {
        var variants = new[]
        {
            Array.Empty<string>(), new[] { "help" }, new[] { "--help" }, new[] { "-h" }, new[] { "/?" }
        };
        foreach (var args in variants)
        {
            var rig = new CliRig();
            Assert.Equal(ExitCodes.Success, await rig.RunAsync(args));
            Assert.Contains("HotHA 双机热备 命令行管理工具", rig.Console.Output);
        }
    }

    [Theory]
    [InlineData("hotha status")]
    [InlineData("hotha logs [条数]")]
    [InlineData("hotha install [路径]")]
    [InlineData("hotha uninstall")]
    [InlineData("hotha purge-data [--yes]")]
    [InlineData("hotha start | stop")]
    [InlineData("hotha engine start|stop")]
    [InlineData("hotha failover [--yes] [--force]")]
    [InlineData("hotha takeover [--yes]")]
    [InlineData("hotha elect-source [--yes]")]
    [InlineData("hotha pause")]
    [InlineData("hotha resume")]
    [InlineData("hotha pair export [路径]")]
    [InlineData("hotha pair import <文件>")]
    [InlineData("hotha probe net")]
    [InlineData("hotha doctor")]
    [InlineData("hotha selftest")]
    [InlineData("hotha vip add|del IP/长度")]
    [InlineData("hotha diag")]
    [InlineData("hotha tls12 [status|enable|disable]")]
    [InlineData("hotha rawop <json>|@文件")]
    [InlineData("hotha help")]
    public void 帮助文本列出每一条命令(string line)
    {
        var con = new TestConsole();
        HelpText.Print(con);
        Assert.Contains(line, con.Output);
    }

    [Fact]
    public void 帮助文本写明退出码约定()
    {
        var con = new TestConsole();
        HelpText.Print(con);
        Assert.Contains("退出码：0 成功", con.Output);
        Assert.Contains("1 失败", con.Output);
        Assert.Contains("2 用法错误", con.Output);
        Assert.Contains("3 交互确认未通过", con.Output);
    }

    [Fact]
    public async Task 未知命令_返回2_打印原因与帮助()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("statuz"));
        Assert.Contains("用法错误: 未知命令: statuz", rig.Console.Output);
        Assert.Contains("HotHA 双机热备 命令行管理工具", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Theory]
    [InlineData("status", "extra")]
    [InlineData("status", "--yes")]
    [InlineData("uninstall", "x")]
    [InlineData("start", "--yes")]
    [InlineData("stop", "x")]
    [InlineData("pause", "x")]
    [InlineData("resume", "--force")]
    [InlineData("doctor", "x")]
    [InlineData("selftest", "x")]
    [InlineData("diag", "x")]
    [InlineData("help", "x")]
    public async Task 无参数命令_多余参数或未知选项_返回2且不执行(string cmd, string extra)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(cmd, extra));
        Assert.Contains("用法错误:", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
        Assert.Empty(rig.Services.Service.Accepted);
    }

    [Fact]
    public async Task 命令与子命令不分大小写()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = true, Status = new ClusterStatusSnapshot() };
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("STATUS"));
        Assert.Equal("status", Assert.Single(rig.Control.Calls).Op);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("Engine", "START"));
        Assert.Equal("engine.start", rig.Control.Calls[1].Op);

        Assert.IsType<PairExportCommand>(Command("PAIR", "EXPORT"));
        Assert.Equal(Tls12Mode.Enable, Assert.IsType<Tls12Command>(Command("TLS12", "Enable")).Mode);
        Assert.Equal("add", Assert.IsType<VipCommand>(Command("VIP", "ADD", "10.0.0.1/24")).Op);
    }

    /// <summary>解析并取出命令本体（解析失败时直接让 IsType 失败并给出实际类型）。</summary>
    private static CliCommand Command(params string[] args) =>
        Assert.IsType<ParsedCommand>(CommandLine.Parse(args)).Command;

    // ---------------- status ----------------

    [Fact]
    public async Task status_正常_按字段打印状态快照()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse
        {
            Ok = true,
            Status = new ClusterStatusSnapshot
            {
                EngineRunning = true, EngineState = "Primary", MyRole = NodeRole.Primary,
                VipHeld = true, Vip = "192.168.1.100", PeerAlive = true,
                PeerLastSeenLocal = new DateTime(2026, 11, 26, 8, 30, 0), WitnessReachable = true,
                LastFailoverInfo = "手动倒换",
                Jobs = { new SyncJobStatus { JobId = "job1", State = "Running", Lag = "2s", LastError = "" } }
            }
        };
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("status"));

        var o = rig.Console.Output;
        Assert.Contains("引擎: 运行中（Primary）", o);
        Assert.Contains("本机角色: 主节点", o);
        Assert.Contains("虚拟 IP: 192.168.1.100 → ★ 本机持有", o);
        Assert.Contains("对端: 在线（最后心跳 08:30:00）", o);
        Assert.Contains("见证: 可达", o);
        Assert.Contains("最近切换: 手动倒换", o);
        Assert.Contains("任务[job1] Running 2s", o);
        Assert.Equal(5000, Assert.Single(rig.Control.Calls).TimeoutMs);
    }

    [Fact]
    public async Task status_连不上服务_打印原因并返回1()
    {
        var rig = new CliRig();
        rig.Control.Throw = new TimeoutException("控制管道调用 5000ms 超时");
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("status"));
        Assert.Contains("无法连接 HotHA 服务: 控制管道调用 5000ms 超时", rig.Console.Output);
        Assert.Contains("hotha install && hotha start", rig.Console.Output);
    }

    [Fact]
    public async Task status_服务返回失败_打印真实原因并返回1()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "Token 鉴权失败（本机 Token 与 Agent 不一致）" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("status"));
        Assert.Contains("Token 鉴权失败（本机 Token 与 Agent 不一致）", rig.Console.Output);
        Assert.DoesNotContain("服务未返回状态", rig.Console.Output);
    }

    [Fact]
    public async Task status_应答缺状态_返回1()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = true };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("status"));
        Assert.Contains("服务未返回状态", rig.Console.Output);
    }

    // ---------------- logs ----------------

    [Fact]
    public async Task logs_默认50条_指定条数透传为Tail()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse
        {
            Ok = true,
            Events = new List<EventLineDto> { new(DateTime.Today.AddHours(13).AddMinutes(5), "INFO", "引擎启动") }
        };
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("logs"));
        Assert.Equal(50, rig.Control.Calls[0].Tail);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("logs", "10"));
        Assert.Equal(("logs", 10), (rig.Control.Calls[1].Op, rig.Control.Calls[1].Tail));
        Assert.Contains("13:05:00 [INFO ] 引擎启动", rig.Console.Output);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task logs_条数非法_返回2且不发请求(string count)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("logs", count));
        Assert.Contains("用法: hotha logs [条数]", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Fact]
    public async Task logs_多余参数_返回2()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("logs", "10", "20"));
        Assert.Contains("多余参数: 20", rig.Console.Output);
    }

    [Fact]
    public async Task logs_服务失败_返回1_无事件_返回0()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "Token 鉴权失败" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("logs"));
        Assert.Contains("失败: Token 鉴权失败", rig.Console.Output);

        var rig2 = new CliRig();
        rig2.Control.OnCall = _ => new ControlResponse { Ok = true };
        Assert.Equal(ExitCodes.Success, await rig2.RunAsync("logs"));
        Assert.Contains("无日志", rig2.Console.Output);
    }

    [Fact]
    public async Task logs_连不上服务_异常兜底为错误行与退出码1()
    {
        var rig = new CliRig();
        rig.Control.Throw = new IOException("管道提前关闭");
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("logs"));
        Assert.Contains("错误: 管道提前关闭", rig.Console.Output);
    }

    // ---------------- engine / pause / resume ----------------

    [Fact]
    public async Task engine_start与stop_发出对应op并返回0()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("engine", "start"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("engine", "stop"));
        Assert.Equal(new[] { "engine.start", "engine.stop" }, rig.Control.Calls.Select(c => c.Op).ToArray());
        Assert.All(rig.Control.Calls, c => Assert.Equal(30000, c.TimeoutMs));
        Assert.Equal(2, CliTest.Count(rig.Console.Output, "操作成功"));
    }

    [Theory]
    [InlineData("engine", "", "")]
    [InlineData("engine", "restart", "")]
    [InlineData("engine", "start", "extra")]
    [InlineData("engine", "--start", "")]
    public async Task engine_子命令或参数不合法_返回2(string a, string b, string c)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c)));
        Assert.Contains("用法: hotha engine start|stop", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Fact]
    public async Task engine_pause_resume_服务返回失败_返回1并带出原因()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "引擎未运行" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("engine", "start"));
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("pause"));
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("resume"));
        Assert.Equal(new[] { "engine.start", "pause", "resume" }, rig.Control.Calls.Select(c => c.Op).ToArray());
        Assert.Equal(3, CliTest.Count(rig.Console.Output, "失败: 引擎未运行"));
    }

    [Fact]
    public async Task pause与resume_成功文案()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("pause"));
        Assert.Contains("同步任务已暂停（文件变更仍在记录，恢复后统一补同步）", rig.Console.Output);
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("resume"));
        Assert.Contains("同步任务已恢复", rig.Console.Output);
    }

    // ---------------- failover / takeover / elect-source ----------------

    [Fact]
    public async Task failover_交互确认通过_发出请求并返回0()
    {
        var rig = new CliRig();
        rig.Console.Feed("y");
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("failover"));
        var call = Assert.Single(rig.Control.Calls);
        Assert.Equal(("failover", false, 150000), (call.Op, call.Force, call.TimeoutMs));
        Assert.Contains("确认手动倒换？(y/N)", rig.Console.Output);
        Assert.Contains("倒换指令已执行", rig.Console.Output);
    }

    [Fact]
    public async Task failover_未确认或无人值守EOF_返回3且不发请求()
    {
        foreach (var answer in new string?[] { "n", "N", "", null })
        {
            var rig = new CliRig();
            if (answer is not null) rig.Console.Feed(answer);
            Assert.Equal(ExitCodes.Cancelled, await rig.RunAsync("failover"));
            Assert.Contains("已取消", rig.Console.Output);
            Assert.Empty(rig.Control.Calls);
        }
    }

    [Fact]
    public async Task failover_yes与force_跳过确认并透传Force()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("failover", "--yes", "--force"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("failover", "-y", "--force"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("failover", "--yes"));
        Assert.DoesNotContain("(y/N)", rig.Console.Output);
        Assert.Equal(new[] { true, true, false }, rig.Control.Calls.Select(c => c.Force).ToArray());
    }

    [Fact]
    public async Task 开关等号取值_true生效_false回落到交互确认()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("purge-data", "--yes=true"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("failover", "--yes=1"));
        Assert.DoesNotContain("(y/N)", rig.Console.Output);

        var parsed = Assert.IsType<FailoverCommand>(Command("failover", "--yes=false", "--force=1"));
        Assert.False(parsed.AssumeYes);
        Assert.True(parsed.Force);
        Assert.False(Assert.IsType<PurgeDataCommand>(Command("purge-data", "--yes=0")).AssumeYes);
    }

    [Theory]
    [InlineData("failover", "--yes=maybe", "")]
    [InlineData("failover", "--yes", "true")]
    [InlineData("failover", "--bogus", "")]
    [InlineData("purge-data", "--yes", "y")]
    [InlineData("purge-data", "--force", "")]
    [InlineData("takeover", "--yes", "extra")]
    [InlineData("elect-source", "--force", "")]
    public async Task 开关取值非法_布尔开关后跟裸词_未知选项_都返回2(string a, string b, string c)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c)));
        Assert.Contains("用法错误:", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Fact]
    public async Task failover_服务返回失败_返回1()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "回切偏差校验未通过" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("failover", "--yes"));
        Assert.Contains("失败: 回切偏差校验未通过", rig.Console.Output);
    }

    [Fact]
    public async Task takeover_两段确认_任一段未通过都不发请求并返回3()
    {
        var rig = new CliRig();
        rig.Console.Feed("n");
        Assert.Equal(ExitCodes.Cancelled, await rig.RunAsync("takeover"));
        Assert.Contains("确认强制接管？", rig.Console.Output);
        Assert.DoesNotContain("最后确认", rig.Console.Output);

        rig = new CliRig();
        rig.Console.Feed("y", "n");
        Assert.Equal(ExitCodes.Cancelled, await rig.RunAsync("takeover"));
        Assert.Contains("最后确认", rig.Console.Output);

        rig = new CliRig();
        rig.Console.Feed("y", "y");
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("takeover"));
        var call = Assert.Single(rig.Control.Calls);
        Assert.Equal(("takeover", 60000), (call.Op, call.TimeoutMs));
        Assert.Contains("强制接管已执行（VIP 与服务切到本机，观察 hotha status）", rig.Console.Output);
    }

    [Fact]
    public async Task elect_source_yes跳过两段确认_服务失败返回1()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("elect-source", "--yes"));
        Assert.Equal("elect.source", Assert.Single(rig.Control.Calls).Op);
        Assert.DoesNotContain("确认继续？", rig.Console.Output);
        Assert.Contains("已选择本机为权威端：全量覆盖在后台进行", rig.Console.Output);

        rig = new CliRig();
        rig.Console.Feed("y", "n");
        Assert.Equal(ExitCodes.Cancelled, await rig.RunAsync("elect-source"));
        Assert.Contains("对端独有/更新的写入将丢失", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);

        rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "对端仍在线" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("elect-source", "--yes"));
        Assert.Contains("失败: 对端仍在线", rig.Console.Output);
    }

    // ---------------- probe ----------------

    [Fact]
    public async Task probe_net_打印每行结果()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse
        {
            Ok = true,
            ProbeResult = new List<Dictionary<string, string>>
            {
                new() { ["adapter"] = "以太网", ["ip"] = "192.168.1.10", ["prefix"] = "24" },
                new() { ["adapter"] = "网关", ["ip"] = "192.168.1.1", ["prefix"] = "" }
            }
        };
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("probe", "net"));
        Assert.Equal("probe.net", Assert.Single(rig.Control.Calls).Op);
        Assert.Contains("以太网: 192.168.1.10/24", rig.Console.Output);
        Assert.Contains("网关: 192.168.1.1/", rig.Console.Output);
    }

    [Theory]
    [InlineData("probe", "", "")]
    [InlineData("probe", "db", "")]
    [InlineData("probe", "net", "extra")]
    public async Task probe_只接受net_其余返回2(string a, string b, string c)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c)));
        Assert.Contains("用法: hotha probe net", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Fact]
    public async Task probe_无结果_带出服务原因并返回1()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "探测失败：无可用网卡" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("probe", "net"));
        Assert.Contains("探测失败：无可用网卡", rig.Console.Output);

        rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = true };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("probe", "NET"));
        Assert.Contains("探测失败", rig.Console.Output);
    }

    [Theory]
    [InlineData("engine", "start")]
    [InlineData("pause", "")]
    [InlineData("resume", "")]
    [InlineData("probe", "net")]
    [InlineData("failover", "--yes")]
    [InlineData("takeover", "--yes")]
    [InlineData("elect-source", "--yes")]
    public async Task 管道类命令_连不上服务_兜底为错误行与退出码1(string a, string b)
    {
        var rig = new CliRig();
        rig.Control.Throw = new IOException("管道提前关闭");

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync(CliTest.Args(a, b)));

        Assert.Contains("错误: 管道提前关闭", rig.Console.Output);
        Assert.Single(rig.Control.Calls);
    }

    [Fact]
    public async Task rawop_连不上服务_保留原有的调用失败提示并返回1()
    {
        // rawop 是脚本通道，连接失败的提示文案「调用失败: …」沿用旧版，不走通用的「错误: …」兜底
        var rig = new CliRig();
        rig.Control.Throw = new IOException("管道提前关闭");

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("rawop", "{\"op\":\"status\"}"));

        Assert.Contains("调用失败: 管道提前关闭", rig.Console.Output);
    }

    // ---------------- rawop ----------------

    [Fact]
    public async Task rawop_argv带引号JSON_原样解析并回显应答()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = true, Error = "echo-body" };
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("rawop", "{\"op\":\"logs\",\"tail\":5}"));
        var call = Assert.Single(rig.Control.Calls);
        Assert.Equal(("logs", 5), (call.Op, call.Tail));
        Assert.Contains("\"Ok\":true", rig.Console.Output);
        Assert.Contains("\"Error\":\"echo-body\"", rig.Console.Output);
    }

    [Fact]
    public async Task rawop_服务返回Ok为false_回显JSON并返回1()
    {
        var rig = new CliRig();
        rig.Control.OnCall = _ => new ControlResponse { Ok = false, Error = "unknown-op" };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("rawop", "{\"op\":\"nope\"}"));
        Assert.Contains("\"Ok\":false", rig.Console.Output);
        Assert.Contains("\"Error\":\"unknown-op\"", rig.Console.Output);
    }

    [Fact]
    public async Task rawop_at文件优先_支持带空格的路径与残留的外层引号()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-cli-rawop-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "raw op", "req file.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            File.WriteAllText(file, "{\"op\":\"status\"}");
            var rig = new CliRig();
            Assert.Equal(ExitCodes.Success, await rig.RunAsync("rawop", "@" + file));
            Assert.Equal(ExitCodes.Success, await rig.RunAsync("rawop", "@\"" + file + "\""));
            Assert.Equal(new[] { "status", "status" }, rig.Control.Calls.Select(c => c.Op).ToArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task rawop_stdin_带UTF8BOM也能解析()
    {
        var rig = new CliRig();
        rig.Console.StdinText = "\uFEFF{\"op\":\"status\"}\r\n";
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("rawop"));
        Assert.Equal("status", Assert.Single(rig.Control.Calls).Op);
    }

    [Fact]
    public async Task rawop_单键无引号_还原键值引号()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("rawop", "{op: status}"));
        Assert.Equal("status", Assert.Single(rig.Control.Calls).Op);
    }

    [Fact]
    public async Task rawop_多键无引号_不做猜测修复_返回2并提示用文件()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rawop", "{op: status, tail: 5}"));
        Assert.Contains("无法可靠还原", rig.Console.Output);
        Assert.Contains("hotha rawop @文件", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    [Fact]
    public async Task rawop_非法JSON_文件不存在_无输入_返回2()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rawop", "[1,2"));
        Assert.Contains("JSON 无法解析", rig.Console.Output);

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rawop", "@" + Path.Combine(Path.GetTempPath(), "no-such-req.json")));
        Assert.Contains("输入文件不存在", rig.Console.Output);

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync("rawop"));
        Assert.Contains("用法: hotha rawop <json> / rawop @file / stdin 传入", rig.Console.Output);
        Assert.Empty(rig.Control.Calls);
    }

    // ---------------- doctor ----------------

    private static ClusterConfig SampleConfig(string vip = "192.168.1.100") => new()
    {
        Name = "cli-test",
        Self = new NodeInfo { Name = "A", LocalAddress = "10.0.0.1", PeerAddress = "10.0.0.2" },
        Peer = new NodeInfo { Name = "B", PeerAddress = "10.0.0.2" },
        Vip = new VipConfig { Ip = vip },
        TransferPort = 5391
    };

    private static ControlResponse HealthyStatus() => new()
    {
        Ok = true,
        Status = new ClusterStatusSnapshot
        {
            EngineRunning = true, EngineState = "Primary", MyRole = NodeRole.Primary, VipHeld = true,
            Vip = "192.168.1.100", PeerAlive = true, WitnessReachable = true
        }
    };

    private static ControlResponse PortRows() => new()
    {
        Ok = true,
        ProbeResult = new List<Dictionary<string, string>>
        {
            new() { ["proto"] = "TCP", ["port"] = "5391", ["status"] = "occupied", ["owner"] = "Ha.Agent (PID 4321)" },
            new() { ["proto"] = "UDP", ["port"] = "5390", ["status"] = "free", ["owner"] = "" }
        }
    };

    [Fact]
    public async Task doctor_全部正常_返回0()
    {
        var rig = new CliRig();
        rig.Local.Admin = true;
        rig.Services.Service.State = SvcState.Running;
        rig.Cluster.Local = SampleConfig();
        rig.Control.OnCall = r => r.Op == "status" ? HealthyStatus() : PortRows();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("doctor"));
        Assert.Contains("[OK]   HotHA 服务: Running", rig.Console.Output);
        Assert.Contains("TCP 5391 本服务监听中", rig.Console.Output);
        Assert.Contains("UDP 5390 空闲", rig.Console.Output);
        Assert.Contains("结论: 全部通过", rig.Console.Output);
        Assert.Equal(("10.0.0.2", 5391, 2000), Assert.Single(rig.Local.TcpProbes));
    }

    [Fact]
    public async Task doctor_只有WARN时返回0()
    {
        var rig = new CliRig();
        rig.Local.Admin = false;
        rig.Services.Service.State = SvcState.Running;
        rig.Cluster.Local = SampleConfig();
        var status = HealthyStatus();
        status.Status!.PeerAlive = false;
        status.Status.WitnessReachable = null;
        rig.Control.OnCall = r => r.Op == "status" ? status : PortRows();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("doctor"));
        Assert.Contains("[WARN] 管理员权限", rig.Console.Output);
        Assert.Contains("[WARN] 对端心跳", rig.Console.Output);
        Assert.Contains("结论: 无阻断项", rig.Console.Output);
    }

    [Theory]
    [InlineData(false, "Stopped")]
    [InlineData(true, "未安装（hotha install）")]
    public async Task doctor_服务未运行或未安装_FAIL返回1(bool notInstalled, string detail)
    {
        var rig = new CliRig();
        rig.Services.Service.State = notInstalled ? SvcState.NotInstalled : SvcState.Stopped;
        rig.Cluster.Local = SampleConfig();
        rig.Control.OnCall = r => r.Op == "status" ? HealthyStatus() : PortRows();
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("doctor"));
        Assert.Contains("[FAIL] HotHA 服务: " + detail, rig.Console.Output);
        Assert.Contains("项 FAIL（需处理）", rig.Console.Output);
    }

    [Fact]
    public async Task doctor_连不上服务_FAIL返回1()
    {
        var rig = new CliRig();
        rig.Control.Throw = new TimeoutException("控制管道调用 2000ms 超时");
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("doctor"));
        Assert.Contains("[FAIL] 控制管道: 无法连接服务: 控制管道调用 2000ms 超时", rig.Console.Output);
    }

    [Fact]
    public async Task doctor_VIP格式非法或端口被占_FAIL返回1()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Running;
        rig.Cluster.Local = SampleConfig(vip: "999.1.1.1");
        rig.Control.OnCall = r => r.Op == "status" ? HealthyStatus() : new ControlResponse
        {
            Ok = true,
            ProbeResult = new List<Dictionary<string, string>>
            {
                new() { ["proto"] = "TCP", ["port"] = "5391", ["status"] = "occupied", ["owner"] = "other.exe (PID 9)" }
            }
        };
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("doctor"));
        Assert.Contains("[FAIL] VIP 格式: 999.1.1.1", rig.Console.Output);
        Assert.Contains("[FAIL] 端口冲突: TCP 5391 被 other.exe (PID 9) 占用", rig.Console.Output);
    }
}
