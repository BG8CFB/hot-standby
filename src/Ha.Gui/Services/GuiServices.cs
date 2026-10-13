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
}

/// <summary>GUI 侧管道调用的安全包装：所有方法吞异常并返回结果 + 中文错误说明，绝不让 UI 崩溃。</summary>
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
                Proto = r.GetValueOrDefault("proto", ""),
                Port = r.GetValueOrDefault("port", ""),
                Status = r.GetValueOrDefault("status", ""),
                Owner = r.GetValueOrDefault("owner", "")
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
                Kind = r.GetValueOrDefault("kind", ""),
                Name = r.GetValueOrDefault("name", ""),
                Port = r.GetValueOrDefault("port", ""),
                Version = r.GetValueOrDefault("version", ""),
                Source = r.GetValueOrDefault("source", "")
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

    /// <summary>手动切换（主备倒换）。
    /// 超时预算（审计缺陷 C5）：服务端链路 = 对端升主命令 15s + 对端追平等待（WaitBuilt 10s +
    /// CatchUp 30s）+ 本机停服务与解绑 VIP——15s 管道超时会在慢但正常的倒换上误报失败而倒换仍在
    /// 后台完成（状态界面随后自相矛盾）。预算对齐 CLI 的 60s 再加追平余量 = 120s；
    /// 超时文案明示「可能仍在后台进行」。</summary>
    public static (bool Ok, string Err) Failover()
    {
        try
        {
            var resp = ControlClient.CallAsync(new ControlRequest { Op = "failover" }, 120_000).GetAwaiter().GetResult();
            return resp is { Ok: true } ? (true, "") : (false, resp?.Error ?? "切换被服务拒绝");
        }
        catch (TimeoutException)
        {
            return (false, "切换等待超时（120 秒）。倒换可能仍在后台进行，请稍后查看主页状态，勿重复点击。");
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

    /// <summary>本地端口探测兜底（服务未运行时向导预检用；UDP/TCP 试绑定+netstat 找占用者）。</summary>
    public static List<GuiPipe.PortRow> LocalPortProbe(int heartbeatPort, int transferPort)
    {
        var rows = new List<GuiPipe.PortRow>();
        rows.Add(ProbeOne("UDP", heartbeatPort));
        rows.Add(ProbeOne("TCP", transferPort));
        return rows;
    }

    private static GuiPipe.PortRow ProbeOne(string proto, int port)
    {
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
            var owner = "?";
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("netstat", $"-ano -p {proto.ToLowerInvariant()}")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using var p = System.Diagnostics.Process.Start(psi)!;
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(4000);
                foreach (var line in output.Split('\n'))
                {
                    if (!line.Contains($":{port} ")) continue;
                    var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5 && int.TryParse(parts[^1], out var pid))
                    {
                        var name = "?";
                        try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { }
                        owner = $"PID {pid}（{name}）";
                        break;
                    }
                }
            }
            catch { }
            return new GuiPipe.PortRow(proto, port.ToString(), "occupied", owner);
        }
    }

    public static bool IsIPv4(string text) =>
        System.Net.IPAddress.TryParse(text, out var ip) &&
        ip.AddressFamily == AddressFamily.InterNetwork &&
        text.Split('.').Length == 4;

    /// <summary>
    /// 对端时间偏差探测：GET http://{ip}:{port}/hotha/info 读 serverTimeUtc（与引擎 CheckTimeSkewAsync 同协议同 Token）。
    /// 返回 ok=false 时 err 为中文原因（对端未装 HotHA / 传输端口不通 / Token 不符等）。同步阻塞（含 5s HTTP 超时），调用方应放 Task.Run。
    /// </summary>
    public static (bool Ok, double SkewSeconds, string Err) PeerTimeSkew(string ip, int port = 5391)
    {
        try
        {
            // Token 与引擎同源解析（HOTHA_TOKEN > 配置目录 token.txt > 生成）：两节点配对后共享同一 Token，
            // 本机 Token 即对端 Token；绝不回落公开默认值（那等于拆掉对端鉴权，会被 401 拒收）
            var token = NodeStateStore.GetOrCreateToken().Token;
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var req = new System.Net.Http.HttpRequestMessage(
                System.Net.Http.HttpMethod.Get, $"http://{ip}:{port}/hotha/info");
            req.Headers.Add("X-HotHA-Token", token);
            var t0 = DateTime.UtcNow;
            using var resp = http.Send(req);
            if (!resp.IsSuccessStatusCode)
                return (false, 0, $"对端 HTTP 状态 {(int)resp.StatusCode}（Token 不符或版本过旧）");
            using var doc = System.Text.Json.JsonDocument.Parse(resp.Content.ReadAsStream());
            if (!doc.RootElement.TryGetProperty("serverTimeUtc", out var el))
                return (false, 0, "对端响应缺少 serverTimeUtc 字段");
            var peerTime = el.GetDateTime();
            var rtt = DateTime.UtcNow - t0;
            // 与引擎一致：偏差 = 对端时间 - 本地时间，扣单程 RTT 一半（告警精度足够）
            var skew = peerTime - (t0 + TimeSpan.FromTicks(rtt.Ticks / 2));
            return (true, skew.TotalSeconds, "");
        }
        catch (TimeoutException) { return (false, 0, "对端 5 秒内未响应"); }
        // HttpClient 同步超时实际抛 TaskCanceledException（OperationCanceledException 派生），单列避免英文原文案
        catch (OperationCanceledException) { return (false, 0, "对端 5 秒内未响应"); }
        catch (Exception ex) { return (false, 0, ex.Message); }
    }

    /// <summary>本地路径所在盘剩余空间（GB）。known=false 表示路径非本地盘（网络路径/无法解析），由调用方决定提示方式。</summary>
    public static (bool Known, double FreeGb, string Root) LocalDriveFreeGb(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || path.StartsWith(@"\\"))
                return (false, 0, "");
            var root = Path.GetPathRoot(Path.GetFullPath(path))!;
            var di = new DriveInfo(root);
            return (true, di.TotalFreeSpace / 1024.0 / 1024 / 1024, root);
        }
        catch { return (false, 0, ""); }
    }
}

/// <summary>对端配置导出：把本机视角的配置镜像成对端视角（Self/Peer 互换、角色取反）。</summary>
public static class PeerConfigExporter
{
    /// <summary>生成对端机器使用的等价配置。两台机器各跑一次向导、或对端直接导入此文件，结果一致。</summary>
    public static ClusterConfig BuildPeer(ClusterConfig cfg)
    {
        var local = cfg.Self;
        var peer = cfg.Peer;
        return new ClusterConfig
        {
            Version = cfg.Version,
            Name = cfg.Name,
            // 对端的"自己"= 本机的对端节点描述；地址语义互换
            Self = new NodeInfo
            {
                Name = peer.Name,
                LocalAddress = peer.LocalAddress,
                PeerAddress = local.LocalAddress,
                HeartbeatPort = peer.HeartbeatPort
            },
            Peer = new NodeInfo
            {
                Name = local.Name,
                LocalAddress = local.LocalAddress,
                PeerAddress = peer.LocalAddress,
                HeartbeatPort = local.HeartbeatPort
            },
            PreferPrimary = !cfg.PreferPrimary,
            Heartbeat = cfg.Heartbeat,
            Vip = cfg.Vip,
            GuardedServices = new List<string>(cfg.GuardedServices),
            SyncJobs = cfg.SyncJobs.Select(j => new SyncJobDefinition
            {
                Id = j.Id,
                Kind = j.Kind,
                Name = j.Name,
                Enabled = j.Enabled,
                Settings = new Dictionary<string, string>(j.Settings),
                WaitForCatchUpOnFailover = j.WaitForCatchUpOnFailover
            }).ToList()
        };
    }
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
