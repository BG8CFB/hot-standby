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
    private readonly PairingService _pairing;
    private CancellationTokenSource? _cts;
    private Task? _accept;
    public const string PipeName = "hotha-control";

    // 手动校验单飞控制（job.verify / job.verify.stop）：同一时刻只允许一个校验在跑，
    // 结果经事件日志异步透出（GUI 在线消息轮询可见，管道应答只表达「已启动」）
    private readonly object _verifyLock = new();
    private CancellationTokenSource? _verifyCts;

    // stats op 数据源（构造即起 2s 采样循环）。生产与引擎心跳共用同一实例；
    // 测试未传入时自建，Dispose 时释放（共享实例的 Dispose 幂等，宿主再释放一次无害）
    private readonly ResourceSampler _sampler;

    /// <summary>传输端口是否退化成只听回环（强通配前缀注册失败时的降级形态：对端节点将无法连接本机）。
    /// null=未知（宿主未注入或传输服务尚未启动）。由宿主在传输服务启动后注入；status 应答带回，界面与 hotha doctor 据此告警。</summary>
    public Func<bool?>? TransferLoopbackOnlyProbe { get; set; }

    public ControlServer(ClusterEngineHolder holder, RingEventLog log, PairingService? pairing = null,
        ResourceSampler? sampler = null, Engine.ConfigSyncService? configSync = null)
    {
        _holder = holder;
        _log = log;
        // 允许 null（旧测试构造与「无配对」形态）：null 时 pair.code 拒绝而不是崩
        _pairing = pairing ?? new PairingService();
        _sampler = sampler ?? new ResourceSampler();
        _configSync = configSync;
    }

    private readonly Engine.ConfigSyncService? _configSync;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _accept = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log.Info("控制管道已监听（hotha-control）");
    }

    /// <summary>
    /// 管道 DACL：LocalSystem（读写+续建实例）、本机 Administrators 组（读写+续建实例）、创建进程用户（读写+续建实例）。
    /// 为什么不用 PipeOptions.CurrentUserOnly（审计缺陷 C1）：服务以 LocalSystem 运行（sc create 默认），
    /// 而管理控制台 GUI 是登录管理员用户的进程——CurrentUserOnly 校验「同一用户」会把 GUI 连接全部拒绝，
    /// 交付形态「GUI 是唯一常用入口」整体失效。
    /// 各形态可达性：服务态（LocalSystem 创建）→ 提权 GUI 经 Administrators 分支连入；控制台直跑态
    /// （e2e/开发）→ 创建用户即当前用户，同用户客户端连入（等价原 CurrentUserOnly 能力）。
    /// 续建实例权（e2e 实测缺陷）：AcceptLoop 每受理一连接即续建下一实例——当另一同权进程已持有
    /// 等待实例时（单机双 Agent 的 e2e 拓扑），续建属「向既有管道对象加实例」，按 DACL 需
    /// CreateNewInstance 权；三个主体统一授予（跨用户威胁面不变：同用户/管理员本就可读写管道，
    /// C8 的 Token 门才是操作鉴权层）。
    /// 注意 UAC：非提权进程的 Token 中 Administrators 为 deny-only，服务态管道必须提权 GUI 才能连。
    /// internal 可见性：ControlPipeAuthTests 直接断言 ACE 组成（防止未来无声放宽成 Everyone 等）。
    /// </summary>
    internal static PipeSecurity BuildPipeSecurity()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        return ps;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = PipeCompat.CreateServer(PipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, BuildPipeSecurity());
                await pipe.WaitForConnectionAsync(ct);

                _ = Task.Run(() => HandleClientAsync(pipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                // 取消时必须释放未接线的实例句柄：泄漏实例仍处于可连接状态但无人应答，
                // 客户端连上后读应答会永久挂起（热重载后的 GUI / 单测实测死等根因）
                try { pipe?.Dispose(); } catch { /* 关闭路径 */ }
                break;
            }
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
                var resp = await DispatchAsync(req, ct);

                var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, JsonOpts);
                await StreamCompat.WriteAsync(pipe, BitConverter.GetBytes((uint)bytes.Length), ct);
                await StreamCompat.WriteAsync(pipe, bytes, ct);
                await pipe.FlushAsync();
            }
        }
        catch { /* 客户端断开 */ }
        finally { try { pipe.Dispose(); } catch { /* 关闭路径 */ } }
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>管道请求 Token 校验：与本机 NodeStateStore Token 常量时间比对。</summary>
    private static bool TokenMatches(string? presented) =>
        !string.IsNullOrEmpty(presented)
        && CryptoCompat.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(presented),
            System.Text.Encoding.UTF8.GetBytes(NodeStateStore.GetOrCreateToken().Token));

    /// <summary>op 分发（统一入口，Token 鉴权先行）。当前共 25 个操作（与 switch 分支一一对应，新增 op 时同步本清单）：
    /// ① status ② logs ③ config.get ④ config.save ⑤ engine.start ⑥ engine.stop ⑦ failover（手动倒换）
    /// ⑧ probe.net ⑨ takeover（强制本机升主）⑩ job.status ⑪ maintenance.on ⑫ maintenance.off
    /// ⑬ probe.db ⑭ probe.ports ⑮ pause ⑯ resume ⑰ diag.collect ⑱ pair.code（向导签发一次性配对码）
    /// ⑲ elect.source ⑳ job.resync（单任务完全镜像）㉑ job.verify ㉒ job.verify.stop
    /// ㉓ takeover.guarded（备机侧协调接管）㉔ config.clear ㉕ stats（资源监控）。
    /// pause/resume 带 JobId 时为单任务定向（数据菜单 per-Job 语义），不带=全部任务（旧语义）。
    /// 对端协调倒换指令不在此列（peer.takeover / peer.demote 走 HTTP，见类注释）。</summary>
    private async Task<ControlResponse> DispatchAsync(ControlRequest req, CancellationToken ct)
    {
        try
        {
            // Token 鉴权门（审计缺陷 C8）：所有 op 的统一入口校验，先于任何分发逻辑执行——
            // 与传输端点的防护不同源：DACL 挡非管理员进程，Token 挡已提权但未持本机 Token 的
            // 请求（旧版客户端/手拼帧/凭据泄露后的重放）。拒绝仅作用于本帧：不拆连接、无 op 副作用。
            if (!TokenMatches(req.Token))
            {
                _log.Warn("控制管道请求被拒：Token 鉴权失败");
                return ControlResponse.Fail("Token 鉴权失败（本机 Token 与 Agent 不一致）");
            }
            switch (req.Op)
            {
                case "status":
                {
                    var engine = _holder.Engine;
                    var snap = engine?.Snapshot()
                        ?? new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" };
                    var os = _sampler.Current();
                    snap.CpuPercent = os.Cpu;
                    snap.MemPercent = os.Mem;
                    snap.DiskPercent = os.DiskUsed;
                    snap.DiskFreeGb = os.DiskFreeGb;
                    snap.TransferLoopbackOnly = TransferLoopbackOnlyProbe?.Invoke();
                    return new ControlResponse { Ok = true, Status = snap };
                }

                case "logs":
                {
                    var tail = req.Tail <= 0 ? 200 : req.Tail;
                    // TakeLast 为 netcore 专属；IReadOnlyList 有 Count，Skip 等价取尾段（两轨同源）
                    var all = _log.Snapshot();
                    var events = all.Skip(Math.Max(0, all.Count - tail))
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
                    // 修订号推进（P1#8 配置跨节点同步）：以本机落盘文件为权威基准，不信任管道来值——
                    // 防止旧 GUI/回放帧把修订号拉回去触发对端旧配置覆盖新配置
                    req.Config.ConfigRevision = Engine.ConfigSyncService.NextRevision(ConfigStore.TryLoad(), req.Config.ConfigRevision);
                    ConfigStore.Save(req.Config);
                    _log.Info($"配置已保存并热加载（revision {req.Config.ConfigRevision}）");
                    // 热重载引擎
                    await _holder.ReloadAsync();
                    // 推送到对端（fire-and-forget：对端离线由周期重推兜底）
                    _configSync?.NotifyLocalSaved();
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
                    var err = await engine.ManualFailoverAsync(req.Force);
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
                case "elect.source":
                {
                    // 人工选择数据源：本机数据为权威端，全量覆盖对端。
                    // 前置：对端心跳必须离线（防双主竞写）
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var err = await engine.ElectSourceAsync();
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
                    var err = string.IsNullOrWhiteSpace(req.JobId)
                        ? await engine.PauseSyncAsync()
                        : await engine.PauseJobAsync(req.JobId);
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "resume":
                {
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var err = string.IsNullOrWhiteSpace(req.JobId)
                        ? await engine.ResumeSyncAsync()
                        : await engine.ResumeJobAsync(req.JobId);
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "job.resync":
                {
                    // 单任务完全镜像：主节点置该任务待重同步并立即全量重推。
                    // R3 语义由 GUI 两段确认（目标端数据将被覆盖）把关；服务端按角色/存在性硬校验
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    if (string.IsNullOrWhiteSpace(req.JobId)) return ControlResponse.Fail("缺少 JobId");
                    var err = await engine.ResyncJobAsync(req.JobId);
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "job.verify":
                {
                    // 手动校验：异步执行，结果逐行进事件日志；应答只表达「已启动」
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    if (string.IsNullOrWhiteSpace(req.JobId)) return ControlResponse.Fail("缺少 JobId");
                    lock (_verifyLock)
                    {
                        if (_verifyCts is not null)
                            return ControlResponse.Fail("校验正在进行中（可用「校验▶停止」停止后再启动）");
                        _verifyCts = new CancellationTokenSource();
                    }
                    var jobId = req.JobId;
                    var cts = _verifyCts;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            _log.Info($"手动校验已启动（任务 {jobId}）：差异比对/水位检查进行中…");
                            var r = await engine.VerifyJobAsync(jobId, cts.Token);
                            if (r.Lines.Count > 0)
                                foreach (var line in r.Lines) _log.Info($"[校验] {r.JobName}: {line}");
                            _log.Info(r.Error is not null
                                ? $"[校验] {r.JobName}: 校验失败——{r.Error}"
                                : $"[校验] {r.JobName}: 校验完成（{(r.Ok ? "通过" : "存在差异/未追平，见上方明细")}）");
                        }
                        catch (Exception ex) { _log.Warn($"[校验] 执行异常: {ex.Message}"); }
                        finally
                        {
                            lock (_verifyLock)
                            {
                                _verifyCts = null;
                                cts.Dispose();
                            }
                        }
                    }, CancellationToken.None);
                    return ControlResponse.OkObj();
                }

                case "job.verify.stop":
                {
                    lock (_verifyLock) { _verifyCts?.Cancel(); }
                    return ControlResponse.OkObj();
                }

                case "takeover.guarded":
                {
                    // 备机侧手动接管：对端在线=协调式（命令对端降级后接管），
                    // 对端离线=带数据副本守卫接管——与 takeover（强制启动，绕过守卫）相对
                    var engine = _holder.Engine;
                    if (engine is null || !engine.IsRunning) return ControlResponse.Fail("引擎未运行");
                    var err = await engine.ManualTakeoverAsync();
                    return err is null ? ControlResponse.OkObj() : ControlResponse.Fail(err);
                }

                case "config.clear":
                {
                    // 清除本机集群配置（GUI「清除配置」R3 级两段确认后到达）：停引擎 + 删配置与节点状态。
                    // token.txt 保留——清配置不应顺带废掉管道鉴权（GUI 立即失联）；重跑向导可复用 Token。
                    // 配置与状态的落盘残留必须一并清掉：写入中断遗留的临时文件会被下次读取当成「最后一次保存」
                    // 恢复出来，等于把刚清掉的配置和节点状态复活；损坏备份、未完成的切换日志同理。
                    await _holder.StopEngineAsync();
                    var cfgDir = Path.GetDirectoryName(ConfigStore.DefaultPath)
                        ?? throw new InvalidOperationException("无法解析配置目录");
                    var removed = new List<string>();
                    foreach (var stem in new[] { "cluster.json", "node-state.json", TransitionJournal.FileName })
                    {
                        foreach (var p in Directory.GetFiles(cfgDir, stem + "*"))
                        {
                            if (!IsStateArtifact(Path.GetFileName(p), stem)) continue;
                            File.Delete(p);
                            removed.Add(Path.GetFileName(p));
                        }
                    }
                    // 此后不再被对端的配置同步自动拉回集群，直到本机重新有了配置
                    Engine.ConfigSyncService.MarkCleared();
                    _log.Warn(removed.Count == 0
                        ? "集群配置已清除（无配置文件可删）；Token 保留，重跑配置向导可重新配置"
                        : $"集群配置已清除（{string.Join("、", removed)}）；Token 保留，重跑配置向导可重新配置");
                    return ControlResponse.OkObj();
                }

                case "stats":
                {
                    // 资源监控（工具栏 J / 工具菜单）：当前值 + 环形历史点
                    return new ControlResponse { Ok = true, Stats = _sampler.Snapshot() };
                }

                case "diag.collect":
                {
                    var engine = _holder.Engine;
                    var zip = Ha.Core.Support.DiagCollector.Collect("GUI 一键诊断",
                        () => engine?.Snapshot());
                    _log.Info($"诊断包已生成: {zip}");
                    return new ControlResponse { Ok = true, Error = zip }; // Error 字段复用携带路径（GUI 弹窗展示）
                }

                case "pair.code":
                {
                    // 向导「一端创建、一端加入」：主节点完成向导后签发一次性配对码，对端向导经
                    // POST /hotha/pair（TransferServer，免集群 Token）校验换取镜像配置+Token
                    var code = _pairing.IssueCode();
                    _log.Info("向导签发一次性配对码（30 分钟内有效、单次使用、错误 5 次作废；对端向导选「加入现有集群」输入即可）");
                    return new ControlResponse { Ok = true, Error = code }; // Error 字段复用携带正文（diag.collect 同例）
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

    /// <summary>单端口探测：netstat 行匹配先行（占用即取 owner），未见行再试绑定兜底。
    /// 不能只靠试绑定：UDP 通配地址与特定地址在 Windows 上可共存绑定（绑 0.0.0.0:p 成功
    /// 不代表 p 空闲——本机心跳口实测假阴性）；netstat 见监听行才是占用的事实判据。</summary>
    private static Dictionary<string, string> PortProbe(string proto, int port)
    {
        var row = new Dictionary<string, string> { ["proto"] = proto, ["port"] = port.ToString() };
        var owner = GetPortOwner(proto, port);
        if (owner is not null)
        {
            row["status"] = "occupied";
            row["owner"] = owner;
            return row;
        }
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
            row["owner"] = "未知进程（试绑定被拒但 netstat 未见监听，可能是权限不足）";
            return row;
        }
    }

    /// <summary>netstat 找端口监听行，返回 "PID x（进程名）"；null=未见监听。
    /// UDP 行 4 列（无状态列）、TCP 行 5 列（含 LISTENING），末列均为 PID。
    /// PID 4 = http.sys 内核监听：HttpListener 型服务（含本服务传输端口）由内核代理、
    /// 进程归属不可见，标注形态供调用方区分，勿当普通 System 进程冲突处理。</summary>
    private static string? GetPortOwner(string proto, int port)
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

    /// <summary>
    /// 清除配置时随主文件一并删除的落盘残留：主文件本身、写入中断遗留的临时文件
    /// （&lt;主文件&gt;.&lt;pid&gt;.&lt;随机&gt;.tmp 与早期的 &lt;主文件&gt;.tmp）、保存前留下的损坏备份（.corrupt-&lt;时间戳&gt;）。
    /// 临时文件留着会被下次读取当成「最后一次保存」恢复出来；安装器的升级备份（.bak-prev / .bak-oldN）不在此列——
    /// 没有任何代码会自动读它们，留作误清除后的找回途径。
    /// </summary>
    internal static bool IsStateArtifact(string fileName, string stem)
    {
        if (fileName.Equals(stem, StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.Equals(stem + ".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        if (!fileName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) return false;
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".corrupt-", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ValidateConfig(ClusterConfig cfg)
    {
        if (!System.Net.IPAddress.TryParse(cfg.Vip.Ip, out _)) return "虚拟 IP 格式无效";
        if (cfg.Vip.PrefixLength is < 8 or > 32) return "子网前缀长度须在 8~32";
        // 对端地址允许为空=「待配对」形态（向导「稍后添加对端」）：引擎进入 PendingPair 态，
        // 对端凭配对码加入时由 /pair 按加入来源地址回写（同 k8s 节点自报地址的语义）
        if (!string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress) &&
            !System.Net.IPAddress.TryParse(cfg.Peer.PeerAddress, out _)) return "对端地址格式无效";
        if (cfg.Heartbeat.Port is < 1024 or > 65535) return "心跳端口须在 1024~65535";
        // P1 修复：心跳参数此前无校验——DeadThreshold=0 会让引擎恒判死对端（误接管风暴），
        // IntervalMs≤0 则心跳发送退化为忙循环。范围取实际有意义的界（行规 1~3s、3~10 次）
        if (cfg.Heartbeat.IntervalMs is < 100 or > 60000) return "心跳间隔须在 100ms~60s";
        if (cfg.Heartbeat.DeadThreshold is < 1 or > 60) return "心跳判死阈值须在 1~60";
        if (cfg.TransferPort is < 1024 or > 65535) return "传输端口须在 1024~65535";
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
            int n = await StreamCompat.ReadAsync(s, buf.AsMemory(off), ct);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        // 幂等防重：HaAgentService.StopAsync 先释放一次，Host.Run 返回后 DI 容器再释放一次——
        // 第二次进来说明 _cts 已 Dispose（实测 FATAL ObjectDisposedException 退出根因），交换置 null 后空操作
        var cts = System.Threading.Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* 竞态兜底：已被释放 */ }
        try { if (_accept is not null) await _accept; } catch { /* 关闭路径 */ }
        cts?.Dispose();
        // 在跑的校验一并取消（Token 门之后的资源回收；结果任务的 finally 自行清理 _verifyCts）
        lock (_verifyLock) { try { _verifyCts?.Cancel(); } catch (ObjectDisposedException) { } }
        _sampler.Dispose();
    }
}

/// <summary>引擎持有器：Service 生命周期与 ControlServer 共享同一引擎实例。</summary>
public sealed class ClusterEngineHolder
{
    private readonly RingEventLog _log;
    private readonly Func<ClusterEngine> _engineFactory;
    private readonly Action? _onReloaded;
    public ClusterEngine? Engine { get; private set; }
    private readonly SemaphoreSlim _sem = new(1, 1);

    /// <param name="onReloaded">热重载完成后回调（Program.cs 注入 SyncRuntime 刷新：对端地址/Token 可能已变）。</param>
    public ClusterEngineHolder(RingEventLog log, Func<ClusterEngine> engineFactory, Action? onReloaded = null)
    {
        _log = log;
        _engineFactory = engineFactory;
        _onReloaded = onReloaded;
    }

    public async Task StartEngineAsync()
    {
        // 启动失败不得静默（Hyper-V 矩阵实测缺陷）：调用点为 fire-and-forget（_ = StartEngineAsync()），
        // 异常会被吞——服务呈现「运行中」而引擎已死，备机长期蛰伏、对端误判其重入列失败。
        // 开机期端口占用/文件锁等瞬态原因重试 3 次；持续失败大声上报（下次热重载/SCM 重启再试）
        for (var attempt = 1; ; attempt++)
        {
            await _sem.WaitAsync();
            try
            {
                if (Engine is not null && Engine.IsRunning) return;
                var cfg = ConfigStore.TryLoad();
                if (cfg is null) { _log.Error("无集群配置，引擎不启动（请先完成向导）"); return; }
                var engine = _engineFactory();
                try
                {
                    await engine.StartAsync(CancellationToken.None);
                    Engine = engine;
                    return;
                }
                catch (Exception ex)
                {
                    try { await engine.DisposeAsync(); } catch { /* 半初始化实例尽力释放 */ }
                    // 实测（矩阵 r20）：服务快速重启时老进程的 UDP/TCP 套接字可残留 ~20-30s，
                    // 3×10s 撞窗后放弃会让本节点引擎长期死亡（对端宕机时无接管）。拉长到 5 分钟内
                    // 每 10s 重试——覆盖老进程最坏退出时长；仍失败才放弃（下次热重载/SCM 重启再试）
                    if (attempt >= 30)
                    {
                        _log.Error($"引擎启动失败（已试 {attempt} 次，放弃本次）: {ex.Message}");
                        return;
                    }
                    _log.Warn($"引擎启动失败，10s 后重试（{attempt}/30）: {ex.Message}");
                }
            }
            finally { _sem.Release(); }
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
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

    /// <summary>配置变更后热重载：停旧引擎起新引擎，完成后回调 SyncRuntime 刷新（见构造器注释）。</summary>
    public async Task ReloadAsync()
    {
        await StopEngineAsync();
        await StartEngineAsync();
        try { _onReloaded?.Invoke(); } catch { /* 刷新失败不回滚引擎，下次重载自愈 */ }
    }
}
