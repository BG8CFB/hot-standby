using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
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
//   hotha takeover [--yes]       强制本机升主（对端确认已停机的人工兜底，两段确认）
//   hotha elect-source [--yes]   选择本机为数据权威端（脑裂分叉后裁决；对端须离线，对端数据将被覆盖）
//   hotha pause                  暂停全部同步任务（引擎继续运行）
//   hotha resume                 恢复已暂停的同步任务
//   hotha pair export [路径]     导出对端配置（镜像视角+配对 Token，拷到对端导入即配对）
//   hotha pair import <文件>     导入对端导出的配置（采纳配对 Token 并落为本机 cluster.json）
//   hotha probe net              网络探测（本机 IP/网关）
//   hotha selftest               本机自检（不依赖服务运行）
//   hotha vip add|del <ip>/<len> 手工加/删虚拟 IP（测试用）
//   hotha tls12 [enable]        查看/开启 TLS 1.2（Server 2008/2008 R2 的 SChannel 默认关闭，
//                                采集端连 HTTPS / 数据库驱动 TLS 握手会失败时先跑本命令）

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
        case "failover": await DoFailover(args.Contains("--yes") || args.Contains("-y"), args.Contains("--force")); break;
        case "takeover": await DoTakeover(args.Contains("--yes") || args.Contains("-y")); break;
        case "elect-source": await DoElectSource(args.Contains("--yes") || args.Contains("-y")); break;
        case "pause": await DoPauseResume(pause: true); break;
        case "resume": await DoPauseResume(pause: false); break;
        case "pair": PairOp(args.Skip(1).ToArray()); break;
        case "probe": await ProbeNet(); break;
        case "doctor": Environment.ExitCode = await Doctor(); break;
        case "tls12": Tls12(args.Skip(1).ToArray()); break;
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
                joined = string.Join(" ", jsonArgs).Trim();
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
        hotha failover [--yes] [--force]  手动主备倒换（--yes 跳过确认；--force 跳过回切偏差校验强切）
        hotha takeover [--yes]           强制本机升主（对端确认已停机时的人工兜底）
        hotha elect-source [--yes]       选择本机为数据权威端（脑裂分叉裁决，对端数据将被覆盖）
        hotha pause                  暂停全部同步任务（引擎继续运行）
        hotha resume                 恢复已暂停的同步任务
        hotha pair export [路径]     导出对端配置文件（含配对 Token，对端导入即配对）
        hotha pair import <文件>     导入对端导出的配置（写入本机 cluster.json）
        hotha probe net              网络探测
        hotha doctor                 集群健康一键自检（环境/引擎/端口/对端连通；FAIL 时退出码 1）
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

/// <summary>手动倒换。交互确认（y）；--yes/-y 供脚本/无人值守跳过（e2e 矩阵实测教训：
/// 非交互管道下 ReadLine 立即 EOF，倒换从未发出且无报错，外部只看到超时）。
/// --force：跳过回切偏差校验（被动侧存在多余/更新文件时仍强切，操作者自担数据面风险）。</summary>
static async Task DoFailover(bool assumeYes, bool force = false)
{
    if (!assumeYes)
    {
        Console.Write(force ? "确认强制倒换（跳过偏差校验）？(y/N) " : "确认手动倒换？(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
    }
    // 预算对齐 GuiServices.FailoverTimeoutMs（150s）：覆盖对端升主命令 60s + epoch 观测 + 本机降级最坏和
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "failover", Force = force }, 150000);
    Console.WriteLine(resp.Ok ? "倒换指令已执行" : $"失败: {resp.Error}");
}

/// <summary>强制本机升主。两段确认（后果分级）；
/// 引擎侧仍会拒绝对端心跳在线的请求（双重防护）。服务端预算 60s（对端存活检查+升主）。</summary>
static async Task DoTakeover(bool assumeYes)
{
    if (!assumeYes)
    {
        Console.Write("确认强制接管？（跳过仲裁与副本校验；对端若实际在线会双主）(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
        Console.Write("最后确认：对端已确认停机、接受数据面风险？(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
    }
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "takeover" }, 60000);
    Console.WriteLine(resp.Ok ? "强制接管已执行（VIP 与服务切到本机，观察 hotha status）" : $"失败: {resp.Error}");
}

/// <summary>人工选择数据源：
/// 裁决本机数据为权威端——本机升主 + 全部任务全量重推覆盖对端。对端须离线（防双主竞写）。
/// 最危险操作：对端独有/更新的数据将被覆盖丢失，两段确认。</summary>
static async Task DoElectSource(bool assumeYes)
{
    if (!assumeYes)
    {
        Console.WriteLine("即将选择【本机】为数据权威端：");
        Console.WriteLine("  · 本机成为主节点，全部同步任务全量重推");
        Console.WriteLine("  · 对端（备机）数据将被本机数据【覆盖】，对端独有/更新的写入将丢失");
        Console.WriteLine("  · 前提：对端已停机/离线（在线时本命令会被拒绝）");
        Console.Write("确认继续？(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
        Console.Write("最后确认：已核对过分叉现场、以本机为准？此操作不可撤销。(y/N) ");
        if (!string.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase)) return;
    }
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "elect.source" }, 60000);
    Console.WriteLine(resp.Ok
        ? "已选择本机为权威端：全量覆盖在后台进行（hotha status / hotha logs 观察进度）"
        : $"失败: {resp.Error}");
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

/// <summary>双机配对（审计缺陷 C3 的 CLI 入口，与向导「导出对端配置」同源同变换）。
/// export——把本机配置镜像成对端视角（Self/Peer 互换、角色取反）并注入本机 Token；
/// import——采纳文件携带的 Token 为本机 Token（用后即清，不长期留存于配置文件），并落为本机
/// cluster.json。导出文件含集群通信 Token（敏感凭据），经手注意保管，勿放入共享目录。</summary>
static void PairOp(string[] rest)
{
    var sub = rest.FirstOrDefault()?.ToLowerInvariant();
    var pathArg = rest.Skip(1).FirstOrDefault();
    switch (sub)
    {
        case "export":
        {
            var cfg = ConfigStore.TryLoad();
            if (cfg is null)
            {
                Console.WriteLine("本机尚未配置集群（cluster.json 不存在）。请先运行向导完成本机配置，再导出对端配置。");
                Environment.ExitCode = 1;
                return;
            }
            var path = pathArg ?? Path.Combine(Environment.CurrentDirectory, $"cluster-peer-{DateTime.Now:yyyyMMdd}.json");
            var peerCfg = PeerConfigExporter.BuildPeer(cfg);
            peerCfg.PairingToken = NodeStateStore.GetOrCreateToken().Token;
            ConfigStore.Save(peerCfg, path);
            Console.WriteLine($"已导出对端配置: {path}");
            Console.WriteLine($"拷贝到对端机器 {Path.GetDirectoryName(ConfigStore.DefaultPath)} 目录并重命名为 cluster.json，");
            Console.WriteLine("或在对端执行 hotha pair import <该文件>，即可完成双机配对。");
            Console.WriteLine("文件内含集群通信 Token，请妥善保管，勿放入共享目录。");
            break;
        }
        case "import":
        {
            if (pathArg is null || !File.Exists(pathArg))
            {
                Console.WriteLine("用法: hotha pair import <对端导出的配置文件>");
                Environment.ExitCode = 1;
                return;
            }
            var cfg = ConfigStore.TryLoad(pathArg);
            if (cfg is null)
            {
                Console.WriteLine("文件不是有效的集群配置（读取/解析失败）");
                Environment.ExitCode = 1;
                return;
            }
            if (!string.IsNullOrWhiteSpace(cfg.PairingToken))
            {
                var (adopted, reason) = NodeStateStore.AdoptPairingToken(cfg.PairingToken);
                if (adopted) Console.WriteLine("已采纳文件携带的配对 Token（双机通信凭据已一致）");
                else if (!string.IsNullOrEmpty(reason)) Console.WriteLine($"配对 Token 未采纳: {reason}");
            }
            else
            {
                Console.WriteLine("注意: 文件未携带配对 Token（应使用向导或 hotha pair export 导出的文件）。");
                Console.WriteLine("双机 Token 需手工同步 token.txt，或统一设置 HOTHA_TOKEN 环境变量。");
            }
            cfg.PairingToken = null; // 与 Agent 启动侧同款「用后即清」：Token 只保留在 token.txt，不随配置文件扩散
            ConfigStore.Save(cfg);
            Console.WriteLine($"已写入本机配置: {ConfigStore.DefaultPath}");
            Console.WriteLine("提示: 服务正在运行时执行 hotha stop && hotha start 使新配置生效。");
            break;
        }
        default:
            Console.WriteLine("用法: hotha pair export [输出路径] | hotha pair import <文件>");
            break;
    }
}

static async Task ProbeNet()
{
    var resp = await ControlClient.CallAsync(new ControlRequest { Op = "probe.net" });
    if (resp.ProbeResult is null) { Console.WriteLine(resp.Error ?? "探测失败"); return; }
    foreach (var row in resp.ProbeResult)
        Console.WriteLine($"{RowVal(row, "adapter")}: {RowVal(row, "ip")}/{RowVal(row, "prefix")}");
}

// ============ doctor：一键自检（07 Top10 #10；聚合既有只读 API，不启停组件、不改配置） ============

/// <summary>集群健康一键自检：本机环境（权限/服务/配置/防火墙）→ 引擎实时状态（角色/VIP/对端/见证/
/// 任务错误）→ 端口占用（probe.ports，HotHA 自身占用不算冲突）→ 对端传输口 TCP 连通。
/// FAIL 退出码=1（脚本可判定），WARN 不影响退出码（提示性事项）。</summary>
static async Task<int> Doctor()
{
    var fails = 0;
    var warns = 0;
    void Mark(bool ok, string name, string detail, bool warnOnly = false)
    {
        if (ok) Console.WriteLine($"  [OK]   {name}: {detail}");
        else if (warnOnly) { warns++; Console.WriteLine($"  [WARN] {name}: {detail}"); }
        else { fails++; Console.WriteLine($"  [FAIL] {name}: {detail}"); }
    }

    Console.WriteLine("== 本机环境 ==");
    Mark(IsAdmin(), "管理员权限", IsAdmin() ? "已提权" : "非提权（VIP/服务/防火墙操作需提权）", warnOnly: true);
    try
    {
        using var sc = new ServiceController("HotHA");
        Mark(sc.Status == ServiceControllerStatus.Running, "HotHA 服务", $"{sc.Status}");
    }
    catch { Mark(false, "HotHA 服务", "未安装（hotha install）"); }

    var cfg = ConfigStore.TryLoad();
    Mark(cfg is not null, "集群配置",
        cfg is null ? "未配置（%ProgramData%\\HotHA\\cluster.json）"
                    : $"{cfg.Name}（本机 {cfg.Self.Name}，{(string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress) ? "对端待配对" : $"对端 {cfg.Peer.PeerAddress}")}）");
    if (cfg is not null)
    {
        Mark(System.Net.IPAddress.TryParse(cfg.Vip.Ip, out _), "VIP 格式", cfg.Vip.Ip);
        Mark(cfg.Heartbeat.Port is >= 1024 and <= 65535 && cfg.TransferPort is >= 1024 and <= 65535,
            "端口范围", $"心跳 {cfg.Heartbeat.Port} / 传输 {cfg.TransferPort}");
        Mark(Ha.Core.Support.FirewallHelper.RuleExists(Ha.Core.Support.FirewallHelper.RuleHeartbeat)
             && Ha.Core.Support.FirewallHelper.RuleExists(Ha.Core.Support.FirewallHelper.RuleTransfer),
            "防火墙规则", "HotHA-Heartbeat / HotHA-Transfer（缺失时服务启动会自愈补建）", warnOnly: true);
    }

    // 引擎/端口两段都走控制管道。不用服务状态做闸门：控制台形态 Agent（调试/单机双进程 e2e）
    // 服务列表显示 Stopped 但管道在听——以管道连通事实为准；短超时让服务真停的场景 2s 内出结果
    Console.WriteLine("== 引擎状态 ==");
    try
    {
        var resp = await ControlClient.GetStatusAsync(2000);
        if (resp.Status is null)
        {
            Mark(false, "控制管道", "服务响应异常（引擎未启动？hotha engine start）");
        }
        else
        {
            var s = resp.Status;
            Mark(s.EngineRunning, "引擎", s.EngineRunning ? $"运行中（{s.EngineState}）" : "已停止");
            Mark(true, "本机角色", RoleName(s.MyRole));
            if (s.MyRole == Ha.Core.Models.NodeRole.Primary)
                Mark(s.VipHeld, "VIP 持有", s.VipHeld ? $"{s.Vip} ★ 本机持有" : "主节点未持有 VIP（丢失自愈应已介入，请复查网卡）");
            Mark(s.PeerAlive, "对端心跳", s.PeerAlive ? "在线" : "离线（判死窗口内或链路故障）", warnOnly: true);
            if (s.WitnessReachable is bool w)
                Mark(w, "见证可达", w ? "有仲裁" : "不可达（无仲裁时拒绝接管，防脑裂）", warnOnly: true);
            var errJobs = s.Jobs.Where(j => j.State == "Error").ToList();
            Mark(errJobs.Count == 0, "同步任务",
                errJobs.Count == 0 ? $"{s.Jobs.Count} 个任务无错误"
                                   : $"{errJobs.Count} 个错误: {string.Join(", ", errJobs.Select(j => j.JobId))}", warnOnly: true);
        }

        Console.WriteLine("== 端口占用 ==");
        var probe = await ControlClient.CallAsync(new ControlRequest { Op = "probe.ports" }, 5000);
        if (probe.ProbeResult is null)
            Mark(false, "端口探测", probe.Error ?? "探测失败", warnOnly: true);
        else
            foreach (var row in probe.ProbeResult)
            {
                var desc = $"{RowVal(row, "proto")} {RowVal(row, "port")}";
                if (RowVal(row, "status") == "free") Mark(true, "端口", $"{desc} 空闲（本机服务未监听时正常）");
                else
                {
                    var owner = RowVal(row, "owner");
                    // HotHA 自身占用=正常监听；http.sys（PID 4）多半是本服务 HttpListener 的内核代理
                    // （归属不可见，WARN 提示确认）；其余进程占用=冲突（换端口或停占用人）
                    if (owner.Contains("HotHA") || owner.Contains("Ha.Agent"))
                        Mark(true, "端口", $"{desc} 本服务监听中");
                    else if (owner.Contains("http.sys"))
                        Mark(false, "端口", $"{desc} 由 {owner}", warnOnly: true);
                    else
                        Mark(false, "端口冲突", $"{desc} 被 {owner} 占用");
                }
            }
    }
    catch (Exception ex)
    {
        Mark(false, "控制管道", $"无法连接服务: {ex.Message}（服务未运行时 hotha start）");
    }

    if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress))
    {
        Console.WriteLine("== 对端连通 ==");
        var peerPort = cfg.PeerTransferPort ?? cfg.TransferPort;
        Mark(await TcpProbeAsync(cfg.Peer.PeerAddress, peerPort, 2000), "对端传输口",
            $"TCP {cfg.Peer.PeerAddress}:{peerPort}（不通=对端 Agent 未运行或链路故障）", warnOnly: true);
    }

    Console.WriteLine(fails == 0 && warns == 0 ? "结论: 全部通过"
        : $"结论: {(fails == 0 ? "无阻断项" : $"{fails} 项 FAIL（需处理）")}{(warns > 0 ? $"，{warns} 项 WARN（提示）" : "")}");
    return fails == 0 ? 0 : 1;
}

/// <summary>TCP 连通探测（doctor 用）：连接建立即通；超时/拒绝均不通。net4x 无 ConnectAsync(ct)，WhenAny 兜底。</summary>
static async Task<bool> TcpProbeAsync(string host, int port, int timeoutMs)
{
    try
    {
        using var c = new System.Net.Sockets.TcpClient();
        var connect = c.ConnectAsync(host, port);
        var done = await Task.WhenAny(connect, Task.Delay(timeoutMs));
        if (done != connect) return false;
        await connect;
        return c.Connected;
    }
    catch { return false; }
}

/// <summary>字典行取值（net4x 无 GetValueOrDefault，缺键视同空串）。</summary>
static string RowVal(Dictionary<string, string> row, string key) =>
    row.TryGetValue(key, out var v) ? v : "";

// ============ TLS 1.2 检测/开启（老系统轨专用；modern/net48 轨由 .NET 自带 TLS1.2，无需本命令） ============

/// <summary>
/// 为什么需要：Server 2008 SP2 / 2008 R2 的 SChannel 装了 TLS 1.2 但默认禁用
/// （DisabledByDefault=1），Win8/Server 2012 起才默认启用。未显式开启时：
/// .NET 4.6.2 轨的 SslStream（数据库驱动、对端 HTTPS）按 OS 默认走 TLS 1.0，
/// 连现代端点直接握手失败。写入 SChannel 协议键对新连接立即生效，无需重启；
/// .NET 强加密键同时落 32/64 位两个注册表视图，兼容任意位数进程读取。
/// </summary>
static void Tls12(string[] args)
{
    var enable = args.FirstOrDefault()?.Equals("enable", StringComparison.OrdinalIgnoreCase) == true;
    if (args.Length > 0 && !enable)
    {
        Console.WriteLine("用法: hotha tls12 [enable]  — 查看/开启 TLS 1.2（SChannel + .NET 强加密）");
        return;
    }
    Console.WriteLine("TLS 1.2 现状（SChannel，未配置 = 按 OS 默认，2008/2008 R2 默认关闭）：");
    ReportTlsSide("Client");
    ReportTlsSide("Server");
    ReportNetFxStrongCrypto();
    if (!enable) { Console.WriteLine("（只读查看；hotha tls12 enable 执行开启）"); return; }
    if (!IsAdmin()) { Console.WriteLine("✗ 修改注册表需要管理员权限（请提权后重试）"); return; }
    EnableTlsSide("Client");
    EnableTlsSide("Server");
    EnableNetFxStrongCrypto();
    Console.WriteLine("✓ 已开启 TLS 1.2：对新连接立即生效；长期驻留进程（数据库/服务）建议重启后生效");
}

static string TlsKeyPath(string side) =>
    @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\" + side;

static void ReportTlsSide(string side)
{
    using var key = Registry.LocalMachine.OpenSubKey(TlsKeyPath(side));
    var enabled = key?.GetValue("Enabled") ?? "未配置";
    var disabledByDefault = key?.GetValue("DisabledByDefault") ?? "未配置";
    Console.WriteLine($"  {side,-6} Enabled={enabled}  DisabledByDefault={disabledByDefault}");
}

static void ReportNetFxStrongCrypto()
{
    using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\.NETFramework\v4.0.30319");
    var strong = key?.GetValue("SchUseStrongCrypto") ?? "未配置";
    var sysDefault = key?.GetValue("SystemDefaultTlsVersions") ?? "未配置";
    Console.WriteLine($"  .NET4x  SchUseStrongCrypto={strong}  SystemDefaultTlsVersions={sysDefault}");
}

static void EnableTlsSide(string side)
{
    using var key = Registry.LocalMachine.CreateSubKey(TlsKeyPath(side));
    key.SetValue("Enabled", 1, RegistryValueKind.DWord);
    key.SetValue("DisabledByDefault", 0, RegistryValueKind.DWord);
}

static void EnableNetFxStrongCrypto()
{
    if (!Environment.Is64BitOperatingSystem) { WriteNetFxStrongCrypto(RegistryView.Default); return; }
    // 32 位进程读到的是 Wow6432Node 视图，两个视图都写，进程位数才不影响取值
    WriteNetFxStrongCrypto(RegistryView.Registry64);
    WriteNetFxStrongCrypto(RegistryView.Registry32);
}

static void WriteNetFxStrongCrypto(RegistryView view)
{
    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
    using var key = baseKey.CreateSubKey(@"SOFTWARE\Microsoft\.NETFramework\v4.0.30319");
    key.SetValue("SchUseStrongCrypto", 1, RegistryValueKind.DWord);
    key.SetValue("SystemDefaultTlsVersions", 1, RegistryValueKind.DWord);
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
