using System.Collections.Concurrent;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Gui.Services;

/// <summary>程序集版本信息（侧栏与「关于」弹窗共用）。唯一权威是程序集元数据（Directory.Build.props 注入），禁止在界面硬编码版本号。</summary>
public static class AppInfo
{
    private static readonly Lazy<string> _display = new(() =>
    {
        var asm = typeof(AppInfo).Assembly;
        // InformationalVersion 缺省跟随 &lt;Version&gt;；带 SourceLink 时可能带 "+commit" 后缀，展示层截断
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return (plus > 0 ? info[..plus] : info).Trim();
        }
        return asm.GetName().Version?.ToString(3) ?? "1.0";
    });

    /// <summary>展示用版本号（如 "1.2.1"）。</summary>
    public static string DisplayVersion => _display.Value;
}

/// <summary>枚举/状态的中文映射（界面展示层专用）。</summary>
public static class Zh
{
    public static string Role(NodeRole r) => r switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => "未决"
    };

    public static string Health(NodeHealth h) => h switch
    {
        NodeHealth.Online => "正常",
        NodeHealth.Degraded => "降级运行",
        _ => "离线"
    };

    public static string EngineState(string state) => state switch
    {
        "Running" => "运行中",
        "Stopped" => "已停止",
        "PendingPair" => "待配对",
        "Paused" => "已暂停",
        "Starting" => "启动中",
        "Stopping" => "停止中",
        _ => string.IsNullOrEmpty(state) ? "未知" : state
    };

    public static string Kind(SyncKind k) => k switch
    {
        SyncKind.MySql => "MySQL",
        SyncKind.SqlServer => "SQL Server",
        SyncKind.PostgreSql => "PostgreSQL",
        SyncKind.Files => "文件目录",
        _ => k.ToString()
    };

    public static string JobState(string s) => s switch
    {
        "Idle" => "空闲",
        "Syncing" => "同步中",
        "CaughtUp" => "已追平",
        "Error" => "错误",
        "Paused" => "已暂停",
        _ => string.IsNullOrEmpty(s) ? "未知" : s
    };

    /// <summary>扫描结果 kind 字段（mysql/postgresql/sqlserver）转中文类型名。</summary>
    public static string KindName(string kind) => kind?.ToLowerInvariant() switch
    {
        "mysql" => "MySQL",
        "postgresql" or "postgres" => "PostgreSQL",
        "sqlserver" => "SQL Server",
        _ => kind ?? "未知"
    };

    /// <summary>切换归因（FailoverReason 枚举名字符串）转中文；空/未知原样返回（向前兼容新增枚举）。</summary>
    public static string FailoverReason(string? r) => r switch
    {
        null or "" => "切换",
        "StartupNegotiation" => "启动协商",
        "HeartbeatTimeout" => "心跳超时",
        "WeakArbitration" => "弱仲裁接管",
        "WitnessArbitration" => "见证仲裁接管",
        "ManualCommand" => "手动倒换",
        "ForceCommand" => "强制接管",
        "AutoFailback" => "自动回切",
        "PeerDirected" => "对端指令",
        "DualPrimaryResolution" => "双主收敛",
        _ => r
    };
}

/// <summary>GUI 侧管道调用的安全包装：所有方法吞异常并返回结果 + 中文错误说明，绝不让 UI 崩溃。</summary>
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

public static class GuiPipe
{
    /// <summary>状态快照。ok=false 时 err 为中文原因。超时 2s：这是 2s 轮询路径，超时必须小于轮询间隔，避免 UI 线程排队堆积。</summary>
    public static (bool Ok, ClusterStatusSnapshot? Status, string Err) GetStatus()
    {
        try
        {
            var resp = ControlClient.GetStatusAsync(2000).GetAwaiter().GetResult();
            if (resp is { Ok: true, Status: not null }) return (true, resp.Status, "");
            return (false, null, resp?.Error ?? "服务返回错误");
        }
        catch (Exception ex) { return (false, null, Friendly(ex)); }
    }

    /// <summary>服务是否在线（管道可达即视为在线；UI 顶栏灯与向导预检共用）。</summary>
    public static bool IsServiceUp()
    {
        try
        {
            ControlClient.GetStatusAsync(2500).GetAwaiter().GetResult();
            return true;
        }
        catch { return false; }
    }

    /// <summary>端口占用探测（op=probe.ports；服务未运行返回 null 由调用方走本地探测）。</summary>
    public static List<PortRow>? ProbePorts()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "probe.ports" }, 6000).GetAwaiter().GetResult();
            if (resp is not { Ok: true, ProbeResult: not null }) return null;
            return resp.ProbeResult.Select(r => new PortRow
            {
                Proto = DictVal.Get(r, "proto"),
                Port = DictVal.Get(r, "port"),
                Status = DictVal.Get(r, "status"),
                Owner = DictVal.Get(r, "owner")
            }).ToList();
        }
        catch { return null; }
    }

    /// <summary>数据库实例扫描（op=probe.db；服务未运行返回 null）。</summary>
    public static List<DbRow>? ProbeDb(string kind)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest
            {
                Op = "probe.db",
                Probe = new Dictionary<string, string> { ["kind"] = kind }
            }, 10000).GetAwaiter().GetResult();
            if (resp is not { Ok: true, ProbeResult: not null }) return null;
            return resp.ProbeResult.Select(r => new DbRow
            {
                Kind = DictVal.Get(r, "kind"),
                Name = DictVal.Get(r, "name"),
                Port = DictVal.Get(r, "port"),
                Version = DictVal.Get(r, "version"),
                Source = DictVal.Get(r, "source")
            }).ToList();
        }
        catch { return null; }
    }

    /// <summary>通用 Op 调用（维护模式等；rawJson 直传）。</summary>
    public static Task<(bool Ok, string Err)> RawOpAsync(string rawJson)
    {
        return Task.Run(() =>
        {
            try
            {
                var req = System.Text.Json.JsonSerializer.Deserialize<ControlRequest>(rawJson,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new ControlRequest { Op = "status" };
                var resp = ControlClient.CallAsync(req, 15000).GetAwaiter().GetResult();
                return resp is { Ok: true } ? (true, resp.Error ?? "") : (false, resp?.Error ?? "服务拒绝");
            }
            catch (Exception ex) { return (false, Friendly(ex)); }
        });
    }
    public sealed record PortRow(string Proto = "", string Port = "", string Status = "", string Owner = "");
    public sealed record DbRow(string Kind = "", string Name = "", string Port = "", string Version = "", string Source = "");

    /// <summary>签发一次性配对码（op=pair.code；应答 Error 字段承载码原文，diag.collect 复用先例）。
    /// 服务未运行返回 ok=false——配对端点也随服务走，此时应引导用户用「导出配置文件」离线方式。</summary>
    public static (bool Ok, string Code, string Err) PairCode()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "pair.code" }, 6000).GetAwaiter().GetResult();
            return resp is { Ok: true, Error: not null and not "" }
                ? (true, resp.Error, "")
                : (false, "", resp?.Error ?? "服务拒绝签发配对码");
        }
        catch (Exception ex) { return (false, "", Friendly(ex)); }
    }

    /// <summary>保存配置并让服务热加载（服务未运行时 ok=false 但配置已落盘）。</summary>
    public static (bool Ok, string Err) SaveConfig(ClusterConfig cfg)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "config.save", Config = cfg }, 8000)
                .GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "服务拒绝配置");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>启动 / 暂停引擎。</summary>
    public static (bool Ok, string Err) SetEngine(bool start)
    {
        try
        {
            var resp = ControlClient.CallAsync(
                new ControlRequest { Op = start ? "engine.start" : "engine.stop" }, 10000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "操作被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>暂停全部同步任务（审计缺陷 C19/C22 的 GUI 入口）。全局粒度——服务端 pause op
    /// 不按任务区分：文件任务停消费不停监视（变更仍在记录），DB 任务置 Paused 不动原生复制通道。</summary>
    public static (bool Ok, string Err) PauseSync() => SyncOp("pause");

    /// <summary>恢复全部同步任务（resume op；服务端按当前角色重启各任务）。</summary>
    public static (bool Ok, string Err) ResumeSync() => SyncOp("resume");

    /// <summary>pause/resume 共用调用：DB 任务停启要等在途批处理循环收尾，预算对齐 engine.start/stop 的 10s。</summary>
    private static (bool Ok, string Err) SyncOp(string op)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = op }, 10000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "操作被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>手动切换超时预算（毫秒）。文案秒数由此常量换算，禁止单独改数字造成文案漂移。</summary>
    public const int FailoverTimeoutMs = 150_000;

    /// <summary>手动切换（主备倒换）。
    /// 超时预算（审计缺陷 C5）：服务端链路 = 对端升主命令 60s（覆盖其内部 WaitBuilt 10s +
    /// CatchUp 30s + 升主余量）+ 本机观测对端更高 epoch（≈5s）+ 本机降级（逐个停受控服务，
    /// 每个 ≤30s 超时 + 解绑 VIP）——预算须覆盖该最坏和 = 150s（CLI DoFailover 同步对齐）；
    /// 超时文案明示「可能仍在后台进行」。
    /// 注意超时异常形态：ControlClient 经 CancelAfter 到点取消，实际抛 OperationCanceledException
    /// （TaskCanceledException 为其子类），TimeoutException 仅按其类注释契约防御性兼收。</summary>
    public static (bool Ok, string Err) Failover()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "failover" }, FailoverTimeoutMs).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "切换被服务拒绝");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return (false, $"切换等待超时（{FailoverTimeoutMs / 1000} 秒）。倒换可能仍在后台进行，请稍后查看主页状态，勿重复点击。");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>拉事件日志（Op=logs Tail=N）。契约：Events 为 EventLineDto 列表，服务不可达返回中文原因。超时 2s 与状态轮询对齐（同为 2s 定时器路径，长超时会冻结轮询节奏）。</summary>
    public static (bool Ok, List<EventLineDto> Rows, string Err) GetLogs(int tail = 200)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "logs", Tail = tail }, 2000).GetAwaiter().GetResult();
            if (resp is { Ok: true })
                return (true, resp.Events ?? new(), "");
            return (false, new(), resp?.Error ?? "服务返回错误");
        }
        catch (Exception ex) { return (false, new(), Friendly(ex)); }
    }

    /// <summary>强制本机升主（Op=takeover，人工兜底）。引擎侧
    /// 拒绝「对端心跳仍在线」的强制接管（防脑裂责任在操作者），错误原样透出供确认框展示。
    /// 服务端链路：对端存活检查 + 副本未就绪告警 + TakeoverAsync（WaitBuilt 10s + CatchUp 30s）→ 预算 60s。</summary>
    public static (bool Ok, string Err) Takeover()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "takeover" }, 60_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "强制接管被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>手动切换（force=true：回切偏差校验被阻断后，操作者确认强制倒换）。</summary>
    public static (bool Ok, string Err) Failover(bool force)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "failover", Force = force }, FailoverTimeoutMs)
                .GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "切换被服务拒绝");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return (false, $"切换等待超时（{FailoverTimeoutMs / 1000} 秒）。倒换可能仍在后台进行，请稍后查看主页状态，勿重复点击。");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>数据源选择（Op=elect.source：本机声明为权威端升主 + 全部任务全量重推覆盖对端。
    /// 后端要求对端心跳离线（在线场景应走手动倒换），拒绝原因原样透出供弹窗展示。
    /// 重推链路长，预算 60s 与 CLI DoElectSource 对齐；超时明示「可能仍在后台进行」）。</summary>
    public static (bool Ok, string Err) ElectSource()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "elect.source" }, 60_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "操作被服务拒绝");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return (false, "数据源选择等待超时（60 秒）。全量重推可能仍在后台进行，请稍后在首页查看各任务状态。");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>暂停单个任务（per-JobId；数据菜单「完全镜像▶暂停」）。</summary>
    public static (bool Ok, string Err) PauseSync(string jobId) => SyncOp("pause", jobId);

    /// <summary>恢复单个任务（per-JobId；数据菜单「完全镜像▶恢复」）。</summary>
    public static (bool Ok, string Err) ResumeSync(string jobId) => SyncOp("resume", jobId);

    private static (bool Ok, string Err) SyncOp(string op, string jobId)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = op, JobId = jobId }, 10_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "操作被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>单任务完全镜像（op=job.resync；R3 语义：对端该任务数据将被覆盖，调用前必须用户确认）。
    /// 服务端链路：reconcile 立即重推（大库可达小时级）在后台进行，应答只表达「已启动」→ 预算 15s。</summary>
    public static (bool Ok, string Err) ResyncJob(string jobId)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "job.resync", JobId = jobId }, 15_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "完全镜像被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>启动手动校验（op=job.verify；异步执行，结果经事件日志透出到在线消息）。</summary>
    public static (bool Ok, string Err) VerifyJob(string jobId)
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "job.verify", JobId = jobId }, 6_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "校验启动被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>停止手动校验（op=job.verify.stop）。</summary>
    public static (bool Ok, string Err) VerifyJobStop()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "job.verify.stop" }, 6_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "停止校验被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>备机侧协调接管（op=takeover.guarded）。服务端链路 = 对端降级命令 60s
    /// + 观测窗 ≤10s + 带守卫接管（WaitBuilt 10s + CatchUp 30s + 升主停服务）→ 预算与手动切换同档 150s。</summary>
    public static (bool Ok, string Err) GuardedTakeover()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "takeover.guarded" }, FailoverTimeoutMs)
                .GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "接管被服务拒绝");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return (false, $"接管等待超时（{FailoverTimeoutMs / 1000} 秒）。接管可能仍在后台进行，请稍后查看主页状态，勿重复点击。");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>清除本机集群配置（op=config.clear；R3：调用前必须两段确认）。停引擎 + 删 cluster.json/node-state.json。</summary>
    public static (bool Ok, string Err) ClearConfig()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "config.clear" }, 15_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "清除配置被服务拒绝");
        }
        catch (Exception ex) { return (false, Friendly(ex)); }
    }

    /// <summary>资源监控快照（op=stats；2s 轮询路径，预算与状态轮询对齐）。</summary>
    public static (bool Ok, ResourceStatsDto? Stats, string Err) GetStats()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "stats" }, 2000).GetAwaiter().GetResult();
            if (resp is { Ok: true, Stats: not null }) return (true, resp.Stats, "");
            return (false, null, resp?.Error ?? "服务返回错误");
        }
        catch (Exception ex) { return (false, null, Friendly(ex)); }
    }

    /// <summary>管道异常 → 面向网管的中文提示。</summary>
    public static string Friendly(Exception ex) => ex switch
    {
        TimeoutException => "连接服务超时",
        OperationCanceledException => "连接服务超时",
        EndOfStreamException => "服务连接中断",
        JsonException => "服务通信数据格式异常（协议不匹配）",
        IOException => "服务未运行（未安装或未启动 HotHA Agent 服务）",
        SocketException => "服务未运行（未安装或未启动 HotHA Agent 服务）",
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
                using var udp = new System.Net.Sockets.UdpClient(port);
                return new GuiPipe.PortRow(proto, port.ToString(), "free", "");
            }
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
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
    /// PID 4 = http.sys 内核监听：HttpListener 型服务端口由内核代理、进程归属不可见，
    /// 标注形态供调用方区分，勿当普通 System 进程冲突处理。</summary>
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

/// <summary>GUI 本地事件（管道不可用时的日志兜底 + 界面操作留痕）。线程安全。</summary>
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

/// <summary>配置文件目录（ProgramData\HotHA），顶栏「打开配置文件目录」用。</summary>
public static class AppPaths
{
    public static string ConfigDir => Path.GetDirectoryName(ConfigStore.DefaultPath)!;
    public static string ConfigFile => ConfigStore.DefaultPath;
}
