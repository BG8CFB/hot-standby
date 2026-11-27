using System.Collections.Concurrent;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Gui.Services;

/// <summary>程序集版本信息（状态栏与「关于」共用）。唯一权威是程序集元数据（Directory.Build.props 注入），禁止在界面硬编码版本号。</summary>
public static class AppInfo
{
    private static readonly Lazy<string> _display = new(() =>
    {
        var asm = typeof(AppInfo).Assembly;
        // InformationalVersion 缺省跟随 &lt;Version&gt;；带 SourceLink 时可能带 "+commit" 后缀，展示层截断
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            var value = info!;
            var plus = value.IndexOf('+');
            return (plus > 0 ? value[..plus] : value).Trim();
        }
        return asm.GetName().Version?.ToString(3) ?? "1.0";
    });

    /// <summary>展示用版本号（如 "1.2.1"）。</summary>
    public static string DisplayVersion => _display.Value;
}

/// <summary>
/// 枚举 / 状态的中文映射——给尚未重整的旧对话框用的兼容层。新主窗口一律走 ClusterStatusMapper。
/// 英文枚举名在这里换成中文，未知值显示「状态未知」，不把 Primary / Standby / Negotiating 原样透到界面（UX-08、GUI-28）。
/// </summary>
public static class Zh
{
    public static string Role(NodeRole r) => r switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => "角色未知"
    };

    public static string Health(NodeHealth h) => h switch
    {
        NodeHealth.Online => "正常",
        NodeHealth.Degraded => "降级",
        _ => "失联"
    };

    public static string EngineState(string? state) => state?.ToLowerInvariant() switch
    {
        "running" => "运行中",
        "stopped" => "已停止",
        "pendingpair" => "等待对端加入",
        "negotiating" => "协商中",
        "primary" => "主节点",
        "standby" => "备节点",
        "paused" => "已暂停",
        "starting" => "启动中",
        "stopping" => "停止中",
        _ => "状态未知"
    };

    public static string Kind(SyncKind k) => ClusterStatusMapper.KindText(k);

    public static string JobState(string? s) => s?.ToLowerInvariant() switch
    {
        "idle" => "已同步",
        "syncing" => "同步中",
        "caughtup" => "已同步",
        "error" => "同步中断",
        "paused" => "已暂停",
        _ => "状态未知"
    };

    /// <summary>扫描结果 kind 字段（mysql/postgresql/sqlserver）转中文类型名。</summary>
    public static string KindName(string? kind) => kind?.ToLowerInvariant() switch
    {
        "mysql" => "MySQL",
        "postgresql" or "postgres" => "PostgreSQL",
        "sqlserver" => "SQL Server",
        _ => "未知类型"
    };

    /// <summary>切换归因（FailoverReason 枚举名字符串）转中文。</summary>
    public static string FailoverReason(string? r) => ClusterStatusMapper.FailoverReasonText(r);
}

/// <summary>
/// 开机自启（控制台最小化到托盘）：注册表 Run 键对 requireAdministrator 程序每次登录弹 UAC，不可用；
/// 改用计划任务 ONLOGON + /RL HIGHEST + /IT（省略 /RU//RP：任务绑定当前提权用户，由任务计划服务
/// 以完整令牌触发，免密免 UAC——提权进程注册是前置条件，GUI/安装器均满足）。
/// 任务 /TR 带 --tray 参数：启动即最小化到托盘（见 App.OnStartup）。卸载时随安装器移除。
/// </summary>
public static class AutostartTask
{
    private const string TaskName = "HotHA.GuiAutostart";

    /// <summary>任务是否已注册（事实源，非 GuiSettings 偏好）。</summary>
    public static bool Exists() => Run("schtasks.exe", "/Query /TN " + TaskName).exit == 0;

    /// <summary>注册/覆盖任务。返回 null=成功，否则错误文本。</summary>
    public static string? Create()
    {
        var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrEmpty(exe)) return "无法定位程序路径";
        var (_, _, err) = Run("schtasks.exe",
            $"/Create /F /TN {TaskName} /TR \"\\\"{exe}\\\" --tray\" /SC ONLOGON /RL HIGHEST /IT");
        return err is null ? null : $"计划任务创建失败（退出码 {err}）";
    }

    /// <summary>移除任务。返回 null=成功（含任务本就不存在），否则错误文本。</summary>
    public static string? Delete()
    {
        var (exit, _, _) = Run("schtasks.exe", "/Delete /F /TN " + TaskName);
        return exit is 0 or 16 ? null : "计划任务删除失败（退出码 " + exit + "）"; // 16=任务不存在，幂等通过
    }

    private static (int exit, string _, string? err) Run(string fileName, string arguments)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit(10000);
            return (p.HasExited ? p.ExitCode : -1, "", p.HasExited && p.ExitCode != 0 ? p.ExitCode.ToString() : null);
        }
        catch (Exception ex) { return (-1, "", ex.Message); }
    }
}

/// <summary>
/// Dictionary 取值兜底：net48/net462 无 CollectionExtensions.GetValueOrDefault，且兼容层
/// 不能加同名扩展（net10 上与系统扩展产生 CS0121 歧义），故按程序集内 helper 落地。
/// fallback 缺省 ""：对既有调用点（行填充/插值/IsNullOrWhiteSpace）与 null 语义等价。
/// </summary>
internal static class DictVal
{
    public static string Get(IReadOnlyDictionary<string, string> dict, string key, string fallback = "") =>
        dict.TryGetValue(key, out var v) && v is not null ? v : fallback;
}

/// <summary>
/// 旧对话框仍在用的同步管道门面。新代码不要再用它：一律经 IControlService（异步、带超时、失败分类）。
/// 每个成员都是「在线程池线程上同步等 ControlService」的薄包装——调用方必须已在后台线程
/// （向导 / 对话框都用 Task.Run 包着）；在界面线程上直接调用会冻结界面，旧向导预检里的那处归向导批次处理。
/// Err 文案按失败种类区分：被拒绝给服务端原因，超时明示「可能仍在后台进行」，连不上给未安装 / 已停止 / 无权限的真实原因。
/// </summary>
public static class GuiPipe
{
    private static readonly IControlService Service = new ControlService();

    /// <summary>状态快照。ok=false 时 err 为中文原因。预算 2s：这是 2s 轮询路径，超时必须小于轮询间隔。</summary>
    public static (bool Ok, ClusterStatusSnapshot? Status, string Err) GetStatus()
    {
        var r = Wait(Service.GetStatusAsync(CancellationToken.None));
        return r.Ok ? (true, r.Value, "") : (false, null, ErrOf(r.Failure!));
    }

    /// <summary>服务是否在线：管道可达且应答 Ok（Token 鉴权失败不算在线）。</summary>
    public static bool IsServiceUp()
    {
        try
        {
            var resp = ControlClient.GetStatusAsync(1500).GetAwaiter().GetResult();
            return resp is { Ok: true, Status: not null };
        }
        catch { return false; }
    }

    /// <summary>端口占用探测（服务未运行返回 null 由调用方走本地探测）。</summary>
    public static List<PortRow>? ProbePorts()
    {
        var r = Wait(Service.ProbePortsAsync());
        if (!r.Ok) return null;
        return r.Value!.Select(p => new PortRow
        {
            Proto = p.Proto,
            Port = p.Port.ToString(),
            Status = p.Free ? "free" : "occupied",
            Owner = p.Owner
        }).ToList();
    }

    /// <summary>数据库实例扫描（服务未运行返回 null）。</summary>
    public static List<DbRow>? ProbeDb(string kind)
    {
        if (!string.Equals(kind, "all", StringComparison.OrdinalIgnoreCase))
        {
            // 旧调用方按单一类型扫描：沿用原始应答形态
            try
            {
                var resp = ControlClient.CallAsync(new ControlRequest { Op = Ops.ProbeDb, Probe = new Dictionary<string, string> { ["kind"] = kind } },
                    OpBudget.ProbeDb).GetAwaiter().GetResult();
                return resp is { Ok: true, ProbeResult: not null }
                    ? resp.ProbeResult.Select(ToDbRow).ToList()
                    : null;
            }
            catch { return null; }
        }
        var r = Wait(Service.ScanDbInstancesAsync());
        return r.Ok ? r.Value!.Select(x => new DbRow(x.Kind, x.Name, x.Port?.ToString() ?? "", x.Version, x.Source)).ToList() : null;
    }

    private static DbRow ToDbRow(Dictionary<string, string> d) => new(
        DictVal.Get(d, "kind"), DictVal.Get(d, "name"), DictVal.Get(d, "port"), DictVal.Get(d, "version"), DictVal.Get(d, "source"));

    /// <summary>通用 Op 调用（维护模式等；rawJson 直传）。</summary>
    public static Task<(bool Ok, string Err)> RawOpAsync(string rawJson)
    {
        return Task.Run(() =>
        {
            try
            {
                var req = System.Text.Json.JsonSerializer.Deserialize<ControlRequest>(rawJson,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new ControlRequest { Op = Ops.Status };
                var r = Wait(Service.RunAsync(req.Op, request =>
                {
                    request.Tail = req.Tail;
                    request.JobId = req.JobId;
                    request.Force = req.Force;
                }));
                return r.Ok ? (true, "") : (false, ErrOf(r.Failure!));
            }
            catch (Exception ex) { return (false, Friendly(ex)); }
        });
    }

    public sealed record PortRow(string Proto = "", string Port = "", string Status = "", string Owner = "");
    public sealed record DbRow(string Kind = "", string Name = "", string Port = "", string Version = "", string Source = "");

    /// <summary>签发一次性配对码。服务未运行返回 ok=false。</summary>
    public static (bool Ok, string Code, string Err) PairCode()
    {
        var r = Wait(Service.IssuePairCodeAsync());
        return r.Ok ? (true, r.Value!, "") : (false, "", ErrOf(r.Failure!));
    }

    /// <summary>保存配置并让服务加载（服务未运行时 ok=false）。超时与被拒绝分别措辞（GUI-18）。</summary>
    public static (bool Ok, string Err) SaveConfig(ClusterConfig cfg)
    {
        var r = Wait(Service.SaveConfigAsync(cfg, cfg.ConfigRevision));
        if (r.Ok) return (true, "");
        var f = r.Failure!;
        return (false, f.Kind == PipeFailureKind.Rejected ? f.Error : ErrOf(f));
    }

    /// <summary>启动 / 暂停引擎。</summary>
    public static (bool Ok, string Err) SetEngine(bool start) => Simple(start ? Ops.EngineStart : Ops.EngineStop);

    /// <summary>暂停全部同步任务。全局粒度——文件任务停消费不停监视（变更仍在记录），数据库任务置为已暂停。</summary>
    public static (bool Ok, string Err) PauseSync() => Simple(Ops.Pause);

    /// <summary>恢复全部同步任务。</summary>
    public static (bool Ok, string Err) ResumeSync() => Simple(Ops.Resume);

    /// <summary>手动切换超时预算（毫秒）。文案秒数由此常量换算，禁止单独改数字造成文案漂移。</summary>
    public const int FailoverTimeoutMs = OpBudget.Failover;

    /// <summary>手动切换（超时文案明示「可能仍在后台进行」）。</summary>
    public static (bool Ok, string Err) Failover() => Failover(false);

    /// <summary>手动切换（force=true：回切偏差校验被阻断后强制切换）。</summary>
    public static (bool Ok, string Err) Failover(bool force) => Simple(Ops.Failover, r => r.Force = force);

    /// <summary>拉事件日志（Op=logs Tail=N）。服务不可达返回中文原因。</summary>
    public static (bool Ok, List<EventLineDto> Rows, string Err) GetLogs(int tail = 200)
    {
        var r = Wait(Service.GetEventsAsync(tail));
        return r.Ok ? (true, r.Value!.ToList(), "") : (false, new(), ErrOf(r.Failure!));
    }

    /// <summary>强制本机升主（人工兜底，越过仲裁与副本守卫；引擎拒绝「对端心跳仍在线」的情形）。</summary>
    public static (bool Ok, string Err) Takeover() => Simple(Ops.Takeover);

    /// <summary>以本机数据为准（对端必须离线；拒绝原因原样透出）。</summary>
    public static (bool Ok, string Err) ElectSource() => Simple(Ops.ElectSource);

    /// <summary>暂停单个任务。</summary>
    public static (bool Ok, string Err) PauseSync(string jobId) => Simple(Ops.Pause, r => r.JobId = jobId);

    /// <summary>恢复单个任务。</summary>
    public static (bool Ok, string Err) ResumeSync(string jobId) => Simple(Ops.Resume, r => r.JobId = jobId);

    /// <summary>单任务完全重新同步（对端该任务数据将被覆盖，调用前必须用户确认）。应答只表达「已启动」。</summary>
    public static (bool Ok, string Err) ResyncJob(string jobId) => Simple(Ops.JobResync, r => r.JobId = jobId);

    /// <summary>启动手动校验（异步执行，结果经事件日志透出）。</summary>
    public static (bool Ok, string Err) VerifyJob(string jobId) => Simple(Ops.JobVerify, r => r.JobId = jobId);

    /// <summary>停止手动校验。</summary>
    public static (bool Ok, string Err) VerifyJobStop() => Simple(Ops.JobVerifyStop);

    /// <summary>备机侧协调接管（对端在线时命令其降级后接管）。</summary>
    public static (bool Ok, string Err) GuardedTakeover() => Simple(Ops.TakeoverGuarded);

    /// <summary>清除本机集群配置（调用前必须两段确认）。</summary>
    public static (bool Ok, string Err) ClearConfig() => Simple(Ops.ConfigClear);

    /// <summary>资源监控快照。</summary>
    public static (bool Ok, ResourceStatsDto? Stats, string Err) GetStats()
    {
        var r = Wait(Service.GetStatsAsync());
        return r.Ok ? (true, r.Value, "") : (false, null, ErrOf(r.Failure!));
    }

    private static (bool Ok, string Err) Simple(string op, Action<ControlRequest>? fill = null)
    {
        var r = Wait(Service.RunAsync(op, fill));
        if (r.Ok) return (true, "");
        var f = r.Failure!;
        // 旧调用方把 Err 直接拼进「xx失败：…」：被拒绝只给服务端原因，其余给完整的一句
        return (false, f.Kind == PipeFailureKind.Rejected ? f.Error : ErrOf(f));
    }

    private static PipeResult<T> Wait<T>(Task<PipeResult<T>> task)
    {
        try { return task.GetAwaiter().GetResult(); }
        catch (Exception ex) { return PipeResult<T>.Fail(new PipeFailure(PipeFailureKind.Unreachable, ex.Message, ex.Message)); }
    }

    /// <summary>失败 → 给旧调用方的中文一句话。</summary>
    public static string ErrOf(PipeFailure f) => f.Kind switch
    {
        PipeFailureKind.Timeout => "等待服务回应超时，操作可能仍在后台进行，请稍后查看状态，不要重复操作",
        PipeFailureKind.Unreachable or PipeFailureKind.AccessDenied => f.Service?.ReasonText ?? f.Error,
        _ => f.Error
    };

    /// <summary>管道异常 → 面向网管的中文提示（不区分服务未安装 / 已停止的粗粒度版本；精确分类见 ServiceStateProbe）。</summary>
    public static string Friendly(Exception ex) => ex switch
    {
        TimeoutException => "等待 HotHA 服务回应超时",
        OperationCanceledException => "等待 HotHA 服务回应超时",
        EndOfStreamException => "与 HotHA 服务的连接中断",
        System.Text.Json.JsonException => "HotHA 服务返回的数据无法识别（版本不匹配）",
        IOException => "HotHA 服务没有运行（未安装或未启动）",
        SocketException => "HotHA 服务没有运行（未安装或未启动）",
        UnauthorizedAccessException => "没有权限连接 HotHA 服务，请以管理员身份运行控制台",
        _ => ex.Message
    };
}

/// <summary>网络探测：向导自动填表用。独立于 Ha.Core.NetHelper，面向 UI 展示格式。</summary>
public static class NetProbe
{
    public sealed record IpEntry(string Adapter, string Ip, int Prefix);

    /// <summary>本机全部 IPv4 地址（含网卡名与掩码长度），供向导下拉。</summary>
    public static List<IpEntry> EnumIps()
    {
        var list = new List<IpEntry>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (a.Address.ToString().StartsWith("169.254.")) continue; // APIPA 自动私有地址不展示
                    list.Add(new IpEntry(nic.Name, a.Address.ToString(), a.PrefixLength));
                }
            }
        }
        catch { /* 网卡枚举失败时向导退化为手填 */ }
        return list;
    }

    /// <summary>指定 IP 所在网卡的默认网关；找不到时返回任意一个默认网关（见证地址默认值）。</summary>
    public static string? DefaultGatewayFor(string? localIp)
    {
        try
        {
            string? fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var props = nic.GetIPProperties();
                var gateways = props.GatewayAddresses
                    .Select(g => g.Address?.ToString())
                    .Where(g => !string.IsNullOrEmpty(g) && g!.IndexOf('.') > 0)
                    .ToList();
                if (gateways.Count == 0) continue;
                if (localIp is not null &&
                    props.UnicastAddresses.Any(u => u.Address.ToString() == localIp))
                    return gateways[0];
                fallback ??= gateways[0];
            }
            return fallback;
        }
        catch { return null; }
    }

    /// <summary>ping 一次（默认 1200ms 超时）。</summary>
    public static bool Ping(string ip, int timeoutMs = 1200)
    {
        try
        {
            using var p = new Ping();
            var r = p.Send(ip, timeoutMs);
            return r.Status == IPStatus.Success;
        }
        catch { return false; }
    }

    /// <summary>当前进程是否管理员（向导预检红绿灯项）。</summary>
    public static bool IsAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>物理内存 GB（WMI 查询；失败返回 -1 显示为未知）。</summary>
    public static double TotalMemoryGb()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem");
            foreach (var mo in searcher.Get())
                return Convert.ToDouble(mo["TotalVisibleMemorySize"]) / 1024 / 1024;
            return -1;
        }
        catch { return -1; }
    }

    /// <summary>本地端口探测兜底（服务未运行时向导预检用）。
    /// netstat 行匹配先行、试绑定降为兜底：UDP 试绑定绑的是通配 0.0.0.0，Windows 允许
    /// 通配与特定地址共存绑定——已有人监听时试绑仍成功，报「空闲」是假阴性（见 ControlServer 同款修复）。</summary>
    public static List<GuiPipe.PortRow> LocalPortProbe(int heartbeatPort, int transferPort)
    {
        var rows = new List<GuiPipe.PortRow>();
        rows.Add(ProbeOne("UDP", heartbeatPort));
        rows.Add(ProbeOne("TCP", transferPort));
        return rows;
    }

    private static GuiPipe.PortRow ProbeOne(string proto, int port)
    {
        var owner = GetPortOwner(proto, port);
        if (owner is not null)
            return new GuiPipe.PortRow(proto, port.ToString(), "occupied", owner);
        try
        {
            if (proto == "UDP")
            {
                using var udp = new UdpClient(port);
                return new GuiPipe.PortRow(proto, port.ToString(), "free", "");
            }
            var l = new TcpListener(System.Net.IPAddress.Any, port);
            l.Start(); l.Stop();
            return new GuiPipe.PortRow(proto, port.ToString(), "free", "");
        }
        catch
        {
            return new GuiPipe.PortRow(proto, port.ToString(), "occupied",
                "未知进程（试绑定被拒但 netstat 未见监听，可能是权限不足）");
        }
    }

    /// <summary>netstat 找端口监听行，返回 "PID x（进程名）"；null=未见监听。
    /// UDP 行 4 列（无状态列）、TCP 行 5 列（含 LISTENING），末列均为 PID。
    /// PID 4 = http.sys 内核监听：HttpListener 型服务端口由内核代理、进程归属不可见。</summary>
    private static string? GetPortOwner(string proto, int port)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("netstat", $"-ano -p {proto.ToLowerInvariant()}")
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var line in output.Split('\n'))
            {
                if (!line.Contains($":{port} ")) continue;
                var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var minCols = proto.Equals("UDP", StringComparison.OrdinalIgnoreCase) ? 4 : 5;
                if (parts.Length >= minCols && int.TryParse(parts[^1], out var pid))
                {
                    if (pid == 4)
                        return "PID 4（http.sys 内核监听：HttpListener 服务端口属正常形态，netsh http show servicestate 可查注册方）";
                    var name = "?";
                    try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { }
                    return $"PID {pid}（{name}）";
                }
            }
            return null;
        }
        catch { return null; }
    }

    public static bool IsIPv4(string text) =>
        System.Net.IPAddress.TryParse(text, out var ip) &&
        ip.AddressFamily == AddressFamily.InterNetwork &&
        text.Split('.').Length == 4;
}

/// <summary>控制台自己的事件（管道不可用时的日志兜底 + 界面操作留痕）。线程安全。</summary>
public static class GuiLocalLog
{
    private static readonly ConcurrentQueue<(DateTime Time, string Level, string Message)> Queue = new();
    public const int Capacity = 500;

    public static event Action? Changed;

    public static void Info(string msg) => Append("INFO", msg);
    public static void Warn(string msg) => Append("WARN", msg);
    public static void Error(string msg) => Append("ERROR", msg);

    private static void Append(string level, string msg)
    {
        Queue.Enqueue((DateTime.Now, level, msg));
        while (Queue.Count > Capacity && Queue.TryDequeue(out _)) { }
        Changed?.Invoke();
    }

    public static List<(DateTime Time, string Level, string Message)> Snapshot() => Queue.ToList();
}

/// <summary>配置文件目录（ProgramData\HotHA），「打开配置目录」用。</summary>
public static class AppPaths
{
    public static string ConfigDir => Path.GetDirectoryName(ConfigStore.DefaultPath)!;
    public static string ConfigFile => ConfigStore.DefaultPath;
}
