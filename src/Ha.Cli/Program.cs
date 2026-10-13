using System.Diagnostics;
using System.ServiceProcess;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;

// HotHA 命令行管理工具（全中文输出）
// 用法：
//   hotha status                 查看集群状态（连服务管道）
//   hotha logs [n]               最近 n 条事件（默认 50）
//   hotha install [binPath]      安装 Windows 服务（默认当前 exe 同目录 Ha.Agent.exe）
//   hotha uninstall              卸载服务
//   hotha purge-data [--yes]     清理 ProgramData\HotHA 配置与状态（卸载后彻底清除用）
//   hotha start / stop           启停服务
//   hotha engine start|stop      启停引擎（经管道）
//   hotha failover               手动倒换
//   hotha pause                  暂停全部同步任务（引擎继续运行）
//   hotha resume                 恢复已暂停的同步任务
//   hotha probe net              网络探测（本机 IP/网关）
//   hotha selftest               本机自检（不依赖服务运行）
//   hotha vip add|del <ip>/<len> 手工加/删虚拟 IP（测试用）

var cmd = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
var arg1 = args.Skip(1).FirstOrDefault();

try
{
    switch (cmd)
    {
        case "status": await ShowStatus(); break;
        case "logs": await ShowLogs(arg1); break;
        case "install": InstallService(arg1); break;
        case "uninstall": UninstallService(); break;
        case "purge-data": PurgeData(args.Skip(1)); break;
        case "start": ServiceAction("start"); break;
        case "stop": ServiceAction("stop"); break;
        case "engine":
            if (arg1 is not ("start" or "stop")) { Console.WriteLine("用法: hotha engine start|stop"); return; }
            await CallEngine(arg1); break;
        case "failover": await DoFailover(); break;
        case "pause": await DoPauseResume(pause: true); break;
        case "resume": await DoPauseResume(pause: false); break;
        case "probe": await ProbeNet(); break;
        case "selftest": SelfTest(); break;
        case "diag": Diag(); break;
        case "rawop":
        {
            // JSON 来源优先级：@文件 > argv 拼接 > stdin（PS 引号/BOM 地狱的三重出路）
            var jsonArgs = args.Skip(1).ToList();
            var joined = "";
            if (jsonArgs.Count == 1 && jsonArgs[0].StartsWith('@') && File.Exists(jsonArgs[0][1..]))
                joined = File.ReadAllText(jsonArgs[0][1..]).Trim();
            if (joined.Length == 0 && jsonArgs.Count > 0)
                joined = string.Join(' ', jsonArgs).Trim();
            if (joined.Length == 0)
            {
                var stdin = Console.In?.ReadToEnd()?.Trim('\r', '\n', ' ', '\0');
                // PS 5.1 管道 stdin 可能带 UTF-8 BOM（0xEF 0xBB 0xBF），STJ 不认——剥掉
                if (!string.IsNullOrEmpty(stdin) && stdin[0] == '\uFEFF') stdin = stdin[1..];
                if (!string.IsNullOrEmpty(stdin)) joined = stdin;
            }
            if (joined.Length == 0) { Console.WriteLine("用法: hotha rawop <json> / rawop @file / stdin 传入"); return; }
            // 还原被剥的键引号：{op:status} → {"op":"status"}（仅当无引号时粗修复）
            if (!joined.Contains('"'))
            {
                var fixed1 = new System.Text.StringBuilder(joined);
                fixed1.Replace("{ ", "{").Replace("{", "{\"").Replace(" :", "\":\"").Replace(": ", "\":\"")
                       .Replace(" }", "\"}").Replace("}", "\"}");
                joined = fixed1.ToString().Replace("\"\"}", "\"}");
            }
            RawOp(joined);
            break;
        }
        case "vip": VipOp(args.Skip(1).ToArray()); break;
        default: PrintHelp(); break;
    }
}
catch (Exception ex)
{
    Console.WriteLine($"错误: {ex.Message}");
    Environment.ExitCode = 1;
}

static void PrintHelp()
{
    Console.WriteLine("""
        HotHA 双机热备 命令行管理工具
        ------------------------------
        hotha status                 查看集群状态
        hotha logs [条数]            查看最近事件（默认 50）
        hotha install [路径]         安装 Windows 服务
        hotha uninstall              卸载服务
        hotha purge-data [--yes]     清理配置与状态数据（卸载后彻底清除；--yes 跳过确认）
        hotha start | stop           启动/停止服务
        hotha engine start|stop      启动/停止集群引擎
        hotha failover               手动主备倒换
        hotha pause                  暂停全部同步任务（引擎继续运行）
        hotha resume                 恢复已暂停的同步任务
        hotha probe net              网络探测
        hotha selftest               本机自检
        hotha vip add|del IP/长度    手工管理虚拟 IP（测试）
        """);
}

static async Task ShowStatus()
{
    try
    {
        var resp = await ControlClient.GetStatusAsync();
        if (resp.Status is null) { Console.WriteLine("服务未返回状态"); return; }
        var s = resp.Status;
        Console.WriteLine($"引擎: {(s.EngineRunning ? $"运行中（{s.EngineState}）" : "已停止")}");
        Console.WriteLine($"本机角色: {RoleName(s.MyRole)}");
        Console.WriteLine($"虚拟 IP: {s.Vip} → {(s.VipHeld ? "★ 本机持有" : "不在本机")}");
        Console.WriteLine($"对端: {(s.PeerAlive ? $"在线（最后心跳 {s.PeerLastSeenLocal:HH:mm:ss}）" : "离线")}");
        if (s.WitnessReachable is bool w) Console.WriteLine($"见证: {(w ? "可达" : "不可达")}");
        if (s.LastFailoverInfo is not null) Console.WriteLine($"最近切换: {s.LastFailoverInfo}");
        foreach (var j in s.Jobs)
            Console.WriteLine($"  任务[{j.JobId}] {j.State} {j.Lag} {(string.IsNullOrEmpty(j.LastError) ? "" : "错误:" + j.LastError)}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"无法连接 HotHA 服务: {ex.Message}");
        Console.WriteLine("（服务未安装或未运行时执行 hotha install && hotha start）");
    }
}

static string RoleName(Ha.Core.Models.NodeRole r) => r switch
{
    Ha.Core.Models.NodeRole.Primary => "主节点",
    Ha.Core.Models.NodeRole.Standby => "备节点",
    _ => "未决"
};

static async Task ShowLogs(string? countArg)
{
    int n = int.TryParse(countArg, out var v) ? v : 50;
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "logs", Tail = n });
    if (resp.Events is null) { Console.WriteLine(resp.Error ?? "无日志"); return; }
    foreach (var e in resp.Events)
        Console.WriteLine($"{e.Time:HH:mm:ss} [{e.Level,-5}] {e.Message}");
}

static void InstallService(string? binPath)
{
    var exe = binPath ?? Path.Combine(AppContext.BaseDirectory, "Ha.Agent.exe");
    if (!File.Exists(exe)) throw new FileNotFoundException($"找不到服务程序: {exe}");
    // 幂等（C20）：覆盖升级时服务已存在，sc create 会报错中断，改为停服 → sc config 刷新
    // binPath/start/DisplayName，随后照常重设看门狗/描述并重启——服务总是运行本次安装的新二进制
    var upgraded = ServiceExists();
    if (upgraded)
    {
        StopAndWait();
        RunSc($"config HotHA binPath= \"{exe}\" start= auto DisplayName= \"HotHA 双机热备服务\"");
    }
    else
    {
        RunSc($"create HotHA binPath= \"{exe}\" start= auto DisplayName= \"HotHA 双机热备服务\"");
    }
    RunSc("description HotHA \"HotHA 高可用集群引擎（双机热备：虚拟IP漂移+数据同步）\"");
    // M4 看门狗：崩溃自动重启（5s/10s/60s 递退，24h 重置计数）——配 Agent 侧 Environment.Exit(1) 联动
    RunSc("failure HotHA reset= 86400 actions= restart/5000/restart/10000/restart/60000");
    // M4 防火墙：安装期主放行（引擎启动还有幂等自愈兜底）
    var fwErrs = Ha.Core.Support.FirewallHelper.EnsureAll(5390, 5391);
    foreach (var e in fwErrs) Console.WriteLine($"防火墙提示: {e}");
    Console.WriteLine(upgraded
        ? "服务 HotHA 已更新到本次安装的程序并重启（升级完成）"
        : "服务 HotHA 安装完成（开机自启 + 崩溃自动重启）");
    ServiceAction("start");
}

/// <summary>判断 HotHA 服务是否已注册（未注册时 ServiceController 首次查属性抛 InvalidOperationException）。</summary>
static bool ServiceExists()
{
    try { using var sc = new ServiceController("HotHA"); _ = sc.Status; return true; }
    catch (InvalidOperationException) { return false; }
}

/// <summary>停止 HotHA 服务并等待真正退出：旧二进制进程退出前，覆盖文件与重启都会失败。</summary>
static void StopAndWait()
{
    using var sc = new ServiceController("HotHA");
    try
    {
        sc.Refresh();
        if (sc.Status == ServiceControllerStatus.Stopped) return;
        sc.Stop();
    }
    catch (InvalidOperationException) { return; /* 未安装，视为已停 */ }
    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
    catch (System.ServiceProcess.TimeoutException)
    { throw new InvalidOperationException("HotHA 服务 30 秒内未停止，旧程序文件仍被占用，无法完成升级"); }
}

static void UninstallService()
{
    // 运行中直接 sc delete 只标记延迟删除、进程会继续存活——先等真正停止再删
    StopAndWait();
    RunSc("delete HotHA");
    Ha.Core.Support.FirewallHelper.Remove(Ha.Core.Support.FirewallHelper.RuleHeartbeat);
    Ha.Core.Support.FirewallHelper.Remove(Ha.Core.Support.FirewallHelper.RuleTransfer);
    Console.WriteLine("服务 HotHA 已卸载");
}

/// <summary>
/// 清理 ProgramData\HotHA 下的全部配置与状态（cluster.json 及备份、node-state.json、事件日志、诊断包、种子目录）。
/// 供卸载后彻底清除残留用；--yes 供脚本/安装器无人值守调用，否则交互确认。
/// 只动 HOTHA_CONFIG_DIR（缺省 %ProgramData%\HotHA），绝不动安装目录程序文件。
/// </summary>
static void PurgeData(IEnumerable<string> rest)
{
    var assumeYes = rest.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
    var dir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

    if (!Directory.Exists(dir))
    {
        Console.WriteLine($"无需清理：{dir} 不存在");
        return;
    }

    if (!assumeYes)
    {
        Console.Write($"将删除 {dir} 下全部配置与状态（cluster.json、节点状态、事件日志、诊断包），不可恢复。确认？(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("已取消（卸载后想彻底清除可执行: hotha purge-data --yes）");
            return;
        }
    }

    var failed = 0;
    // 先物化再删：边枚举边删第一层条目虽通常可行，但个别文件系统会让枚举器失效，物化一次杜绝该竞态
    foreach (var entry in Directory.EnumerateFileSystemEntries(dir).ToList())
    {
        try
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine($"未能删除 {entry}: {ex.Message}");
        }
    }

    // 目录本身保留（服务运行账户为 users-full ACL，重装即用；删根目录在权限不足时只会多报一条错）
    try { Directory.Delete(dir, recursive: false); } catch { /* 非空或被占用：保留目录壳，无碍 */ }

    if (failed > 0)
    {
        Console.WriteLine($"清理完成，但 {failed} 项删除失败（多半是日志文件被运行中的服务占用——先 hotha stop 再试）");
        Environment.ExitCode = 1;
    }
    else
    {
        Console.WriteLine($"已清理 {dir}（配置与状态数据已全部删除）");
    }
}

static void ServiceAction(string action)
{
    using var sc = new ServiceController("HotHA");
    try
    {
        switch (action)
        {
            case "start":
                // C20：升级/安装链路的收尾——必须等真正 Running 才算启动成功（单文件自解压首启可能数秒）
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                else if (sc.Status == ServiceControllerStatus.Paused) sc.Continue();
                try { sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); }
                catch (System.ServiceProcess.TimeoutException)
                { throw new InvalidOperationException("HotHA 服务 30 秒内未进入运行状态（详见 %ProgramData%\\HotHA 日志）"); }
                Console.WriteLine("HotHA 服务已启动");
                break;
            case "stop":
                if (sc.Status != ServiceControllerStatus.Stopped) sc.Stop();
                Console.WriteLine("HotHA 服务已停止");
                break;
        }
    }
    finally { sc.Refresh(); }
}

static async Task CallEngine(string op)
{
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = $"engine.{op}" }, 30000);
    Console.WriteLine(resp.Ok ? "操作成功" : $"失败: {resp.Error}");
}

static async Task DoFailover()
{
    Console.Write("确认手动倒换？(y/N) ");
    if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "failover" }, 60000);
    Console.WriteLine(resp.Ok ? "倒换指令已执行" : $"失败: {resp.Error}");
}

/// <summary>暂停/恢复同步任务（审计缺陷 C19/C22 的 CLI 入口）。全局粒度——服务端 pause/resume
/// 不按任务区分：文件任务停消费不停监视（变更仍在记录），DB 任务置 Paused 不动原生复制通道。
/// 可逆操作，无需像 failover 那样交互确认。</summary>
static async Task DoPauseResume(bool pause)
{
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = pause ? "pause" : "resume" }, 30000);
    Console.WriteLine(resp.Ok
        ? (pause ? "同步任务已暂停（文件变更仍在记录，恢复后统一补同步）" : "同步任务已恢复")
        : $"失败: {resp.Error}");
}

static async Task ProbeNet()
{
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "probe.net" });
    if (resp.ProbeResult is null) { Console.WriteLine(resp.Error ?? "探测失败"); return; }
    foreach (var row in resp.ProbeResult)
        Console.WriteLine($"{row.GetValueOrDefault("adapter")}: {row.GetValueOrDefault("ip")}/{row.GetValueOrDefault("prefix")}");
}

static void SelfTest()
{
    Console.WriteLine($"机器名: {Environment.MachineName}");
    Console.WriteLine($"OS: {Environment.OSVersion}");
    Console.WriteLine($"管理员: {(IsAdmin() ? "是" : "否（管理 VIP/服务需要）")}");
    Console.WriteLine("IPv4 地址:");
    foreach (var (adapter, ip, prefix) in NetHelper.EnumerateIPv4())
        Console.WriteLine($"  {adapter}: {ip}/{prefix}");
    var cfg = ConfigStore.TryLoad();
    Console.WriteLine(cfg is null
        ? "集群配置: 未配置（%ProgramData%\\HotHA\\cluster.json 不存在）"
        : $"集群配置: {cfg.Name}（本机 {cfg.Self.Name} / 对端 {cfg.Peer.Name}，VIP {cfg.Vip.Ip}）");
    using (var sc = new ServiceController("HotHA"))
    {
        try { Console.WriteLine($"HotHA 服务: {sc.Status}"); }
        catch { Console.WriteLine("HotHA 服务: 未安装"); }
    }
}

/// <summary>rawop：把 JSON 直传控制管道并回显应答（联调/脚本通道，等价 GUI 的任意 Op 调用）。</summary>
static void RawOp(string json)
{
    try
    {
        var resp = Ha.Net.ControlClient.CallAsync(
            System.Text.Json.JsonSerializer.Deserialize<Ha.Core.Contracts.ControlRequest>(json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? new Ha.Core.Contracts.ControlRequest { Op = "status" }).GetAwaiter().GetResult();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(resp, new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"调用失败: {ex.Message}");
        Environment.ExitCode = 1;
    }
}

static bool IsAdmin()
{
    using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}

/// <summary>一键诊断包（M4）：请求 Agent 收集或本地直采（服务未运行时兜底走本地路径）。</summary>
static void Diag()
{
    var cfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");
    var diagDir = Path.Combine(cfgDir, "diagnostics");
    try { Directory.CreateDirectory(diagDir); } catch { /* 无权限由下方报告 */ }
    var zip = Path.Combine(diagDir, $"HotHA-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
    try
    {
        var collected = Ha.Core.Support.DiagCollector.Collect("hotha diag 命令行触发", null);
        Console.WriteLine($"诊断包已生成: {collected}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"诊断包生成失败: {ex.Message}（可检查 {diagDir} 目录权限）");
        Environment.ExitCode = 1;
    }
}

static void VipOp(string[] args)
{
    if (args.Length < 2) { Console.WriteLine("用法: hotha vip add|del 192.168.1.3/24"); return; }
    var op = args[0].ToLowerInvariant();
    var parts = args[1].Split('/');
    if (!System.Net.IPAddress.TryParse(parts[0], out var ip)) { Console.WriteLine("IP 格式错误"); return; }
    int prefix = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 24;
    var vip = new Ha.Net.VipManager(parts[0], prefix, null, m => Console.WriteLine(m));
    var task = op == "add" ? vip.BindAsync() : vip.UnbindAsync();
    var err = task.GetAwaiter().GetResult();
    Console.WriteLine(err is null ? $"VIP {parts[0]} {(op == "add" ? "已添加" : "已移除")}（IsHeld={vip.IsHeld()}）" : $"失败: {err}");
    if (op == "add" && err is null) vip.BroadcastGratuitousArp();
}

static void RunSc(string args)
{
    var psi = new ProcessStartInfo("sc", args)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    using var p = Process.Start(psi) ?? throw new InvalidOperationException("sc 启动失败");
    var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new InvalidOperationException($"sc {args} 失败: {output}");
}
