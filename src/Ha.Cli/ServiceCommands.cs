using Ha.Core.Support;

namespace Ha.Cli;

/// <summary>本机服务命令：install / uninstall / start / stop。</summary>
internal static class ServiceCommands
{
    /// <summary>sc create / sc config 的服务定义部分；{0} 是 Ha.Agent.exe 的绝对路径。</summary>
    private const string ServiceDefinition = "binPath= \"{0}\" start= auto DisplayName= \"HotHA 双机热备服务\"";

    /// <summary>心跳 / 传输端口（与集群配置缺省值一致；安装期放行，引擎启动另有幂等自愈）。</summary>
    private const int HeartbeatPort = 5390;

    private const int TransferPort = 5391;

    /// <summary>
    /// 安装或升级服务。幂等：服务已存在（覆盖升级）时停服后用 sc config 刷新定义再重启，服务总是运行本次安装的二进制；
    /// 全新安装时若创建后的任一步失败（含服务启动不到 Running），回滚成未安装状态并返回失败。
    /// binPath 规范成绝对路径：服务进程的当前目录是 System32，相对路径注册后启动时找不到程序。
    /// </summary>
    public static int Install(CliDeps deps, string? binPath)
    {
        var con = deps.Console;
        var svc = deps.ServiceName;
        var exe = binPath is null
            ? Path.Combine(AppContext.BaseDirectory, "Ha.Agent.exe")
            : CommandLine.PathArg.ToFullPath(binPath);
        if (!File.Exists(exe))
        {
            con.WriteLine($"找不到服务程序: {exe}");
            con.WriteLine($"用法: {Usages.Install}");
            return ExitCodes.Usage;
        }

        using var sc = deps.Services.Open(svc);
        var upgraded = sc.GetState() != SvcState.NotInstalled;
        var created = false;
        int Fail(string reason, bool restartable)
        {
            if (created)
            {
                // 服务是本次新建的：留着一条注册了却起不来的服务没有意义，删掉回到安装前
                RollbackCreate(deps);
                con.WriteLine($"安装失败，已回滚（服务 {svc} 已删除）: {reason}");
            }
            else if (upgraded)
            {
                // 升级：服务是既有的，不能删；被本次流程停下时尽量拉起来，不让节点停在无服务状态
                if (restartable && ServiceLifecycle.TryStart(sc, deps.ServiceWait, deps.ServicePoll) is null)
                    con.WriteLine($"{reason}；升级未完成，服务已恢复运行");
                else
                    con.WriteLine($"升级未完成: {reason}，请处理后执行 hotha start");
            }
            else
            {
                con.WriteLine($"安装失败: {reason}");
            }
            return ExitCodes.Failure;
        }

        if (upgraded)
        {
            // 旧进程退出前文件仍被占用，不等真正停止就刷新定义、重启都会失败
            if (ServiceLifecycle.TryStop(sc, deps.ServiceWait, deps.ServicePoll) is { } stopError)
                return Fail($"旧服务未停止，无法刷新服务定义（{stopError}），程序文件仍被占用", restartable: false);
            var config = deps.Services.RunSc($"config {svc} " + string.Format(ServiceDefinition, exe));
            if (config.ExitCode != 0) return Fail(ScFailure("config", config), restartable: true);
        }
        else
        {
            var create = deps.Services.RunSc($"create {svc} " + string.Format(ServiceDefinition, exe));
            if (create.ExitCode != 0) return Fail(ScFailure("create", create), restartable: false);
            created = true;
        }

        var description = deps.Services.RunSc(
            $"description {svc} \"HotHA 高可用集群引擎（双机热备：虚拟IP漂移+数据同步）\"");
        if (description.ExitCode != 0) return Fail(ScFailure("description", description), restartable: true);

        // 看门狗：崩溃自动重启（5s/10s/60s 递退，24h 重置计数）——配 Agent 侧 Environment.Exit(1) 联动
        var failure = deps.Services.RunSc($"failure {svc} reset= 86400 actions= restart/5000/restart/10000/restart/60000");
        if (failure.ExitCode != 0) return Fail(ScFailure("failure", failure), restartable: true);

        // 防火墙：安装期主放行；失败不阻断安装（引擎启动还有幂等自愈兜底）
        foreach (var e in deps.Firewall.EnsureAll(HeartbeatPort, TransferPort)) con.WriteLine($"防火墙提示: {e}");

        // 起不来就不报「安装完成」
        if (ServiceLifecycle.TryStart(sc, deps.ServiceWait, deps.ServicePoll) is { } startError)
            return Fail($"服务启动失败（{startError}）", restartable: false);

        con.WriteLine(upgraded
            ? $"服务 {svc} 已更新到本次安装的程序并重启（升级完成）"
            : $"服务 {svc} 安装完成（开机自启 + 崩溃自动重启）");
        con.WriteLine($"{svc} 服务已启动");
        return ExitCodes.Success;
    }

    /// <summary>卸载服务。幂等：服务本就不存在也算成功（只顺手清理防火墙规则）。</summary>
    public static int Uninstall(CliDeps deps)
    {
        var con = deps.Console;
        var svc = deps.ServiceName;
        using var sc = deps.Services.Open(svc);
        if (sc.GetState() == SvcState.NotInstalled)
        {
            RemoveFirewallRules(deps);
            con.WriteLine($"服务 {svc} 未安装，无需卸载");
            return ExitCodes.Success;
        }

        // 运行中直接 sc delete 只是标记延迟删除、进程会继续存活——先等真正停止再删
        if (ServiceLifecycle.TryStop(sc, deps.ServiceWait, deps.ServicePoll) is { } stopError)
        {
            con.WriteLine($"错误: {svc} 服务未能停止，未删除（{stopError}）");
            return ExitCodes.Failure;
        }
        var (exitCode, output) = deps.Services.RunSc($"delete {svc}");
        if (!IsGone(exitCode))
        {
            con.WriteLine($"错误: sc delete 失败（返回 {exitCode}）: {output.Trim()}");
            return ExitCodes.Failure;
        }
        RemoveFirewallRules(deps);
        con.WriteLine(exitCode == 0
            ? $"服务 {svc} 已卸载"
            : $"服务 {svc} 已卸载（SCM 返回 {exitCode}：服务已不存在或已标记删除）");
        return ExitCodes.Success;
    }

    public static int Start(CliDeps deps)
    {
        using var sc = deps.Services.Open(deps.ServiceName);
        if (ServiceLifecycle.TryStart(sc, deps.ServiceWait, deps.ServicePoll) is { } error)
        {
            deps.Console.WriteLine($"错误: {error}");
            return ExitCodes.Failure;
        }
        deps.Console.WriteLine($"{deps.ServiceName} 服务已启动");
        return ExitCodes.Success;
    }

    /// <summary>停止服务：等到服务真正 Stopped 才报成功，脚本里的 `hotha stop &amp;&amp; hotha start` 才不会撞上停止中的服务。</summary>
    public static int Stop(CliDeps deps)
    {
        using var sc = deps.Services.Open(deps.ServiceName);
        if (ServiceLifecycle.TryStop(sc, deps.ServiceWait, deps.ServicePoll) is { } error)
        {
            deps.Console.WriteLine($"错误: {error}");
            return ExitCodes.Failure;
        }
        deps.Console.WriteLine($"{deps.ServiceName} 服务已停止");
        return ExitCodes.Success;
    }

    private static string ScFailure(string step, (int ExitCode, string Output) result) =>
        $"sc {step} 失败（返回 {result.ExitCode}）: {result.Output.Trim()}";

    /// <summary>sc delete 的「服务行将消失」结果：0=已删除，1060=服务不存在，1072=已标记延迟删除。</summary>
    private static bool IsGone(int exitCode) => exitCode == 0 || exitCode == 1060 || exitCode == 1072;

    /// <summary>移除 HotHA 的全部防火墙规则。按名称逐条删除会漏掉附加心跳链路的 HotHA-Heartbeat-Extra-*，
    /// 卸载后它们留在系统里继续放行端口——所以一律走「全部移除」。</summary>
    private static void RemoveFirewallRules(CliDeps deps)
    {
        foreach (var e in deps.Firewall.RemoveAll()) deps.Console.WriteLine($"防火墙规则未能移除: {e}");
    }

    /// <summary>删除本次安装新建的服务：先停再删。停不下也要继续删——sc delete 对运行中的服务返回成功并标记延迟删除，
    /// 进程退出后服务即消失。本次安装放行的防火墙规则一并撤掉，不在系统里留下没有主人的放行规则。</summary>
    private static void RollbackCreate(CliDeps deps)
    {
        using var sc = deps.Services.Open(deps.ServiceName);
        // 停不下也要继续删：sc delete 对运行中的服务返回成功并标记延迟删除，进程退出后服务即消失
        ServiceLifecycle.TryStop(sc, deps.RollbackWait, deps.ServicePoll);
        var (exitCode, output) = deps.Services.RunSc($"delete {deps.ServiceName}");
        if (!IsGone(exitCode))
            deps.Console.WriteLine(
                $"回滚删除服务失败（sc delete 返回 {exitCode}）: {output.Trim()}；请手动执行 sc delete {deps.ServiceName}");
        RemoveFirewallRules(deps);
    }
}
