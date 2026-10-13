using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Control;

/// <summary>
/// 控制管道服务端：GUI/CLI ↔ Agent。命名管道 hotha-control，JSON 行（4 字节长度前缀）。
/// 对端联动指令（POST /hotha/peer/takeover、/peer/demote）不走本管道——带 Token 鉴权走 HTTP
/// （TransferServer，见 Ha.Net/TransferChannel.cs），服务端处理由 Program.cs 注入回调到
/// ClusterEngine.AcceptPeerDirectedTakeover/DemoteAsync（自动回切复用 /peer/demote，见 CoordinatedFailbackAsync）。
/// </summary>
public sealed class ControlServer : IAsyncDisposable
{
    private readonly ClusterEngineHolder _holder;
    private readonly RingEventLog _log;
    private CancellationTokenSource? _cts;
    private Task? _accept;
    public const string PipeName = "hotha-control";

    public ControlServer(ClusterEngineHolder holder, RingEventLog log)
    {
        _holder = holder;
        _log = log;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _accept = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log.Info("控制管道已监听（hotha-control）");
    }

    /// <summary>
    /// 管道 DACL：LocalSystem（读写+续建实例）、本机 Administrators 组（读写）、创建进程用户（读写）。
    /// 为什么不用 PipeOptions.CurrentUserOnly（审计缺陷 C1）：服务以 LocalSystem 运行（sc create 默认），
    /// 而管理控制台 GUI 是登录管理员用户的进程——CurrentUserOnly 校验「同一用户」会把 GUI 连接全部拒绝，
    /// 交付形态「GUI 是唯一常用入口」整体失效。
    /// 各形态可达性：服务态（LocalSystem 创建）→ 提权 GUI 经 Administrators 分支连入；控制台直跑态
    /// （e2e/开发）→ 创建用户即当前用户，同用户客户端连入（等价原 CurrentUserOnly 能力）。
    /// 注意 UAC：非提权进程的 Token 中 Administrators 为 deny-only，服务态管道必须提权 GUI 才能连。
    /// </summary>
    private static PipeSecurity BuildPipeSecurity()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return ps;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, BuildPipeSecurity());
                await pipe.WaitForConnectionAsync(ct);

                _ = Task.Run(() => HandleClientAsync(pipe, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.Error($"控制管道异常: {ex.Message}");
                try { pipe?.Dispose(); } catch { /* 关闭路径 */ }
                await Task.Delay(500, ct).ContinueWith(_ => { });
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            while (pipe.IsConnected && !ct.IsCancellationRequested)
            {
                var lenBuf = new byte[4];
                if (!await ReadExactAsync(pipe, lenBuf, ct)) break;
                int total = BitConverter.ToInt32(lenBuf, 0);
                if (total is < 0 or > 16 * 1024 * 1024) break;
                var body = new byte[total];
                if (!await ReadExactAsync(pipe, body, ct)) break;

                var req = JsonSerializer.Deserialize<ControlRequest>(body, JsonOpts) ?? new ControlRequest { Op = "?" };
                // Token 鉴权门（审计缺陷 C8）：DACL 之外的第二道闸。与传输端点不同源防护——
                // DACL 挡非管理员进程，Token 挡持凭据泄露后的任意本机进程重放
                if (!TokenMatches(req.Token))
                {
                    _log.Warn("控制管道请求被拒：Token 鉴权失败");
                    var denied = new ControlResponse { Ok = false, Error = "Token 鉴权失败（本机 Token 与 Agent 不一致）" };
                    var deniedBytes = JsonSerializer.SerializeToUtf8Bytes(denied, JsonOpts);
                    await pipe.WriteAsync(BitConverter.GetBytes((uint)deniedBytes.Length), ct);
                    await pipe.WriteAsync(deniedBytes, ct);
                    await pipe.FlushAsync(ct);
                    continue;
                }
                var resp = await DispatchAsync(req, ct);

                var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, JsonOpts);
                await pipe.WriteAsync(BitConverter.GetBytes((uint)bytes.Length), ct);
                await pipe.WriteAsync(bytes, ct);
                await pipe.FlushAsync(ct);
            }
        }
        catch { /* 客户端断开 */ }
        finally { try { pipe.Dispose(); } catch { /* 关闭路径 */ } }
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>管道请求 Token 校验：与本机 NodeStateStore Token 常量时间比对。</summary>
    private static bool TokenMatches(string? presented) =>
        !string.IsNullOrEmpty(presented)
        && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(presented),
            System.Text.Encoding.UTF8.GetBytes(NodeStateStore.GetOrCreateToken().Token));

    /// <summary>op 分发。当前共 17 个操作（与 switch 分支一一对应，新增 op 时同步本清单）：
    /// ① status ② logs ③ config.get ④ config.save ⑤ engine.start ⑥ engine.stop ⑦ failover（手动倒换）
    /// ⑧ probe.net ⑨ takeover（强制本机升主）⑩ job.status ⑪ maintenance.on ⑫ maintenance.off
    /// ⑬ probe.db ⑭ probe.ports ⑮ pause ⑯ resume ⑰ diag.collect。
    /// 对端协调倒换指令不在此列（peer.takeover / peer.demote 走 HTTP，见类注释）。</summary>
    private async Task<ControlResponse> DispatchAsync(ControlRequest req, CancellationToken ct)
    {
        try
        {
            switch (req.Op)
            {
                case "status":
                {
                    var engine = _holder.Engine;
                    if (engine is null) return new ControlResponse { Ok = true, Status = new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" } };
                    return new ControlResponse { Ok = true, Status = engine.Snapshot() };
                }

                case "logs":
                {
                    var tail = req.Tail <= 0 ? 200 : req.Tail;
                    var events = _log.Snapshot().TakeLast(tail)
                        .Select(e => new EventLineDto(e.Time, e.Level, e.Message))
                        .ToList();
                    return new ControlResponse { Ok = true, Events = events };
                }

                case "config.get":
                {
                    var cfg = ConfigStore.TryLoad();
                    return new ControlResponse { Ok = cfg is not null, Config = cfg, Error = cfg is null ? "配置不存在（未初始化）" : null };
                }

                case "config.save":
                {
                    if (req.Config is null) return ControlResponse.Fail("缺少配置体");
                    // 基本校验
                    var verr = ValidateConfig(req.Config);
                    if (verr is not null) return ControlResponse.Fail(verr);
                    ConfigStore.Save(req.Config);
                    _log.Info("配置已保存并热加载");
                    // 热重载引擎
                    await _holder.ReloadAsync();
                    return ControlResponse.OkObj();
                }

                case "engine.start":
                {
                    if (_holder.Engine is not null && _holder.Engine.IsRunning) return ControlResponse.OkObj();
                    await _holder.StartEngineAsync();
                    return ControlResponse.OkObj();
                }

                case "engine.stop":
                {
                    await _holder.StopEngineAsync();
                    return ControlResponse.OkObj();
                }

                case "failover":
                {
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var err = await engine.ManualFailoverAsync();
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "probe.net":
                {
                    var ips = NetHelper.EnumerateIPv4().Select(i => new Dictionary<string, string>
                    {
                        ["adapter"] = i.Adapter, ["ip"] = i.Ip, ["prefix"] = i.Prefix.ToString()
                    }).ToList();
                    var gw = GetDefaultGateway();
                    if (gw is not null) ips.Add(new() { ["adapter"] = "网关", ["ip"] = gw, ["prefix"] = "" });
                    return new ControlResponse { Ok = true, ProbeResult = ips };
                }

                case "takeover":
                {
                    // 强制本机升主（人工兜底：确认对端已停时使用；绕过仲裁，操作者自担脑裂风险）
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var err = await engine.ForceTakeoverAsync();
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "job.status":
                {
                    var engine = _holder.Engine;
                    var jobs = engine?.Snapshot().Jobs ?? new List<SyncJobStatus>();
                    return new ControlResponse
                    {
                        Ok = true,
                        Status = new ClusterStatusSnapshot { EngineRunning = engine?.IsRunning ?? false, Jobs = jobs }
                    };
                }

                case "maintenance.on":
                {
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var minutes = req.Tail > 0 ? req.Tail : 60;
                    engine.EnterMaintenance(TimeSpan.FromMinutes(minutes));
                    return ControlResponse.OkObj();
                }

                case "maintenance.off":
                {
                    var engine = _holder.Engine;
                    engine?.ExitMaintenance();
                    return ControlResponse.OkObj();
                }

                case "probe.db":
                {
                    // 数据库实例自动扫描（服务名模式 + 端口探测；向导「自动扫描实例」按钮）
                    if (req.Probe is null || !req.Probe.TryGetValue("kind", out var kind))
                        return ControlResponse.Fail("缺少 probe.kind");
                    var found = DbProbe.Scan(kind);
                    return new ControlResponse { Ok = true, ProbeResult = found };
                }

                case "probe.ports":
                {
                    // 端口占用检测（向导预检页）：UDP 心跳/TCP 传输试绑定；被占时给出占用人 PID/进程名
                    var cfg = ConfigStore.TryLoad();
                    var hbPort = cfg?.Heartbeat.Port ?? 5390;
                    var tpPort = cfg?.TransferPort ?? 5391;
                    var rows = new List<Dictionary<string, string>>();
                    rows.Add(PortProbe("UDP", hbPort));
                    rows.Add(PortProbe("TCP", tpPort));
                    return new ControlResponse { Ok = true, ProbeResult = rows };
                }

                case "pause":
                {
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    await engine.PauseSyncAsync();
                    return ControlResponse.OkObj();
                }

                case "resume":
                {
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    await engine.ResumeSyncAsync();
                    return ControlResponse.OkObj();
                }

                case "diag.collect":
                {
                    var engine = _holder.Engine;
                    var zip = Ha.Core.Support.DiagCollector.Collect("GUI 一键诊断",
                        () => engine?.Snapshot());
                    _log.Info($"诊断包已生成: {zip}");
                    return new ControlResponse { Ok = true, Error = zip }; // Error 字段复用携带路径（GUI 弹窗展示）
                }

                default:
                    return ControlResponse.Fail($"未知操作: {req.Op}");
            }
        }
        catch (Exception ex)
        {
            return ControlResponse.Fail(ex.Message);
        }
    }

    /// <summary>单端口探测：试绑定判断占用；占用时 netstat 找 PID/进程名（中文提示）。</summary>
    private static Dictionary<string, string> PortProbe(string proto, int port)
    {
        var row = new Dictionary<string, string> { ["proto"] = proto, ["port"] = port.ToString() };
        try
        {
            if (proto == "UDP")
            {
                using var udp = new System.Net.Sockets.UdpClient(port);
                row["status"] = "free";
                return row;
            }
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            row["status"] = "free";
            return row;
        }
        catch (Exception)
        {
            row["status"] = "occupied";
            row["owner"] = GetPortOwner(proto, port);
            return row;
        }
    }

    private static string GetPortOwner(string proto, int port)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("netstat", $"-ano -p {proto.ToLowerInvariant()}")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var line in output.Split('\n'))
            {
                if (!line.Contains($":{port} ")) continue;
                var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5 && int.TryParse(parts[^1], out var pid))
                {
                    var name = "?";
                    try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { }
                    return $"PID {pid}（{name}）";
                }
            }
            return "未知进程（netstat 未见监听，可能是权限）";
        }
        catch { return "未知"; }
    }

    private static string? ValidateConfig(ClusterConfig cfg)
    {
        if (!System.Net.IPAddress.TryParse(cfg.Vip.Ip, out _)) return "虚拟 IP 格式无效";
        if (cfg.Vip.PrefixLength is < 8 or > 32) return "子网前缀长度须在 8~32";
        if (!System.Net.IPAddress.TryParse(cfg.Peer.PeerAddress, out _)) return "对端地址格式无效";
        if (cfg.Heartbeat.Port is < 1024 or > 65535) return "心跳端口须在 1024~65535";
        if (string.IsNullOrWhiteSpace(cfg.Self.Name)) return "本机节点名无效";
        return null;
    }

    private static string? GetDefaultGateway()
    {
        try
        {
            var nic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().GatewayAddresses)
                .FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            return nic?.Address.ToString();
        }
        catch { return null; }
    }

    private static async Task<bool> ReadExactAsync(PipeStream s, byte[] buf, CancellationToken ct)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(off), ct);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        try { if (_accept is not null) await _accept; } catch { /* 关闭路径 */ }
        _cts?.Dispose();
    }
}

/// <summary>引擎持有器：Service 生命周期与 ControlServer 共享同一引擎实例。</summary>
public sealed class ClusterEngineHolder
{
    private readonly RingEventLog _log;
    private readonly Func<ClusterEngine> _engineFactory;
    public ClusterEngine? Engine { get; private set; }
    private readonly SemaphoreSlim _sem = new(1, 1);

    public ClusterEngineHolder(RingEventLog log, Func<ClusterEngine> engineFactory)
    {
        _log = log;
        _engineFactory = engineFactory;
    }

    public async Task StartEngineAsync()
    {
        await _sem.WaitAsync();
        try
        {
            if (Engine is not null && Engine.IsRunning) return;
            var cfg = ConfigStore.TryLoad();
            if (cfg is null) { _log.Error("无集群配置，引擎不启动（请先完成向导）"); return; }
            var engine = _engineFactory();
            Engine = engine;
            await engine.StartAsync(CancellationToken.None);
        }
        finally { _sem.Release(); }
    }

    public async Task StopEngineAsync()
    {
        await _sem.WaitAsync();
        try
    {
            if (Engine is null) return;
            await Engine.StopAsync();
            await Engine.DisposeAsync();
            Engine = null;
        }
        finally { _sem.Release(); }
    }

    /// <summary>配置变更后热重载：停旧引擎起新引擎。</summary>
    public async Task ReloadAsync()
    {
        await StopEngineAsync();
        await StartEngineAsync();
    }
}
