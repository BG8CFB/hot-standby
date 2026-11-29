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
        var lastError = "";
        var lastErrorLoggedUtc = DateTime.MinValue;
        var suppressed = 0;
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
                // 管道名被占（同名服务在跑）等持续失败每 500ms 重试一次：失败本身要可见，但同类失败
                // 不加节流会把文件日志/事件日志/告警邮件按每秒 2 条刷爆（SEC-07）——同类失败 1 分钟至多
                // 一条 ERROR，期间累计条数随下一条一起报出；失败原因变化立即上报
                var now = DateTime.UtcNow;
                if (ex.Message == lastError && now - lastErrorLoggedUtc < TimeSpan.FromMinutes(1))
                    suppressed++;
                else
                {
                    var tail = suppressed > 0 ? $"（此前同类失败已静默 {suppressed} 次）" : "";
                    _log.Error($"控制管道异常: {ex.Message}{tail}");
                    suppressed = 0;
                    lastError = ex.Message;
                    lastErrorLoggedUtc = now;
                }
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

    /// <summary>op 分发（统一入口，Token 鉴权先行）。当前共 26 个操作（与 switch 分支一一对应，新增 op 时同步本清单）：
    /// ① status ② logs ③ config.get ④ config.save ⑤ engine.start ⑥ engine.stop ⑦ failover（手动倒换）
    /// ⑧ probe.net ⑨ takeover（强制本机升主）⑩ job.status ⑪ maintenance.on ⑫ maintenance.off
    /// ⑬ probe.db ⑭ probe.ports ⑮ pause ⑯ resume ⑰ diag.collect ⑱ pair.code（向导签发一次性配对码）
    /// ⑲ pair.current（只读查看当前配对码）⑳ elect.source ㉑ job.resync（单任务完全镜像）㉒ job.verify
    /// ㉓ job.verify.stop ㉔ takeover.guarded（备机侧协调接管）㉕ config.clear ㉖ stats（资源监控）。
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
                    // 基线校验（AGT-16）：客户端打开编辑界面所基于的修订号与磁盘不一致，说明对端或另一个
                    // 控制台期间更新过配置——整份回写会删掉别处刚新建的任务。GUI 直写配置文件的旁路已拆除
                    //（ServerPropertiesDialog 只走本管道），磁盘修订号即真实基线
                    var onDisk = ConfigStore.TryLoad();
                    var baseConflict = Engine.ConfigSyncService.CheckBaseRevision(onDisk, req.BaseRevision);
                    if (baseConflict is not null)
                        return new ControlResponse { Ok = false, Error = baseConflict,
                            ConfigSave = new ConfigSaveResultDto { Errors = { new FieldErrorDto("", baseConflict) } } };
                    // 统一校验（AGT-04）：与 /config-sync、pair import 同一套规则（NormalizeAndValidate +
                    // ExtraRuleErrors + Provider 级跨任务校验），字段级原因填进 ConfigSave.Errors 供界面定位。
                    // 端口口径以 ConfigValidator 为准（1~65535）：Windows 无「<1024 需特权」概念，服务以
                    // SYSTEM 运行可绑任意端口；低端口与常见服务的冲突由向导 probe.ports 预检暴露
                    var (normalized, errors) = ConfigValidator.NormalizeAndValidate(req.Config);
                    var allErrors = new List<string>(errors);
                    allErrors.AddRange(Engine.ConfigSyncService.ExtraRuleErrors(normalized));
                    allErrors.AddRange(_configSync?.ValidateJobSet(normalized) ?? Array.Empty<string>());
                    if (allErrors.Count > 0)
                    {
                        var rejected = new ConfigSaveResultDto();
                        foreach (var e in allErrors) rejected.Errors.Add(new FieldErrorDto("", e));
                        return new ControlResponse
                        {
                            Ok = false,
                            Error = $"配置未通过校验（共 {allErrors.Count} 项）：{allErrors[0]}",
                            ConfigSave = rejected,
                        };
                    }
                    // 修订号推进（P1#8 配置跨节点同步）：以本机落盘文件为权威基准，不信任管道来值——
                    // 防止旧 GUI/回放帧把修订号拉回去触发对端旧配置覆盖新配置
                    normalized.ConfigRevision = Engine.ConfigSyncService.NextRevision(onDisk, normalized.ConfigRevision);
                    ConfigStore.Save(normalized);
                    // 分级生效（AGT-09）：不再无条件重启引擎——只改任务/集群级字段时原地或热应用，VIP 与心跳不受影响
                    var dto = await ApplySavedConfigAsync(normalized);
                    if (dto.Errors.Count > 0)
                    {
                        // 已落盘但未生效（引擎正忙于角色切换 / 后台重启未完成）：如实报告让界面提示重试，
                        // 不能应答成功让运维以为已生效
                        _log.Error($"配置已落盘（revision {normalized.ConfigRevision}）但未能生效：{dto.Errors[0].Message}");
                        return new ControlResponse { Ok = false, Error = $"配置已保存到磁盘，但未能生效：{dto.Errors[0].Message}", ConfigSave = dto };
                    }
                    // 推送到对端（fire-and-forget：对端离线由周期重推兜底）
                    _configSync?.NotifyLocalSaved();
                    return new ControlResponse { Ok = true, ConfigSave = dto };
                }

                case "engine.start":
                {
                    if (_holder.Engine is not null && _holder.Engine.IsRunning) return ControlResponse.OkObj();
                    // 首次失败即应答失败并说明后台重试（AGT-05）：不再让请求路径等 10s×30 的重试循环——
                    // GUI 超时误报、CLI 30s 预算小于服务端窗口会「报失败后引擎又起来」
                    var startError = await _holder.StartEngineAsync();
                    return startError is null ? ControlResponse.OkObj() : ControlResponse.Fail(startError);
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
                    // 此后不再被对端的配置同步自动拉回集群，直到本机重新有了配置。
                    // 标记写失败必须如实上报（R3C-17）：文件已删而标记缺失时，对端的周期推送会把节点
                    // 拉回刚退出的集群——不能应答「已清除」让运维以为退出完成
                    if (!Engine.ConfigSyncService.MarkCleared())
                    {
                        _log.Error("集群配置文件已删除，但「已清除」标记写入失败（磁盘满或目录只读）："
                            + "对端的配置同步可能把本机拉回集群。请修复配置目录后重新执行清除，或先停止对端服务");
                        return ControlResponse.Fail("配置已删除，但未能写下「退出集群」标记（磁盘满或目录只读）——"
                            + "对端可能把本机拉回集群；请修复配置目录后重新清除");
                    }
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

                case "pair.current":
                {
                    // 只读查看当前已签发的配对码（GUIS-08）：不签发、不作废、不计次——向导重开「显示配对码」
                    // 窗口时回显用（重新 pair.code 会作废对端正输入到一半的码）。无可用码时 Pairing 为 null
                    var active = _pairing.PeekActiveCode();
                    return new ControlResponse
                    {
                        Ok = true,
                        Pairing = active is null ? null : new PairingCodeDto
                        {
                            Code = active.Code, ExpiresUtc = active.ExpiresUtc, RemainingAttempts = active.RemainingAttempts,
                        },
                    };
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
    /// 只认「本地地址列」（第 2 列）的精确 host:port：任意列子串匹配会先命中 ESTABLISHED 行的
    /// 远程地址列（本机某客户端连着对端 5391 时，会把客户端进程误报成端口占用人，R3C-13）。
    /// UDP 行 4 列（无状态列）、TCP 行 5 列（LISTENING），末列均为 PID；TCP 只统计 LISTENING 行。
    /// PID 4 = http.sys 内核监听：HttpListener 型服务（含本服务传输端口）由内核代理、
    /// 进程归属不可见，标注形态供调用方区分，勿当普通 System 进程冲突处理。</summary>
    private static string? GetPortOwner(string proto, int port)
    {
        var isUdp = proto.Equals("UDP", StringComparison.OrdinalIgnoreCase);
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
                var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var minCols = isUdp ? 4 : 5;
                if (parts.Length < minCols || !int.TryParse(parts[^1], out var pid)) continue;
                if (!isUdp && !string.Equals(parts[3], "LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                var local = parts[1];
                var colon = local.LastIndexOf(':');
                if (colon < 0 || local[(colon + 1)..] != port.ToString()) continue;
                if (pid == 4)
                    return "PID 4（http.sys 内核监听：HttpListener 服务端口属正常形态，netsh http show servicestate 可查注册方）";
                var name = "?";
                try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName; } catch { }
                return $"PID {pid}（{name}）";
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

    /// <summary>
    /// 已落盘配置的分级生效（AGT-09 / R3C-07③）。按 <see cref="ClusterEngine.PlanConfigReload"/> 分级：
    /// 只改任务或集群级字段（JobsOnly / HotApply / None）且本机有可热应用的引擎时，交引擎原地/热应用——
    /// 引擎不重启、VIP 与心跳不受影响；动了网络通道 / VIP / 端口 / 集群名、或本机没有运行中的引擎时停旧起新。
    /// 返回应答 DTO（EngineReloaded / ProvidersReloadedOnly / RestartRequired 如实填写）；
    /// Errors 非空表示「已落盘但未生效」，原因见 Message（调用方据此拒绝应答成功）。
    /// </summary>
    private async Task<ConfigSaveResultDto> ApplySavedConfigAsync(ClusterConfig cfg)
    {
        var dto = new ConfigSaveResultDto { ConfigRevision = cfg.ConfigRevision };
        var engine = _holder.Engine;
        var tier = engine is not null ? ClusterEngine.PlanConfigReload(engine.CurrentConfig, cfg).Tier
            : ConfigReloadTier.EngineRestart;
        var hotApplicable = engine is not null && engine.IsRunning && !engine.IsPendingPair
            && tier is ConfigReloadTier.None or ConfigReloadTier.JobsOnly or ConfigReloadTier.HotApply;
        if (hotApplicable)
        {
            var applied = await engine!.ApplyConfigAsync(cfg);
            if (applied.Errors.Count == 0)
            {
                dto.ProvidersReloadedOnly = applied.ProvidersReloadedOnly;
                _log.Info(applied.ProvidersReloadedOnly
                    ? $"配置已保存并原地重载任务（revision {cfg.ConfigRevision}；引擎未重启，VIP 与心跳不受影响）"
                    : $"配置已保存并热应用（revision {cfg.ConfigRevision}；引擎未重启）");
                return dto;
            }
            // 引擎此刻应用不了（角色切换进行中 / 启动协商未落定）：磁盘已新、运行时还旧——如实带回错误，
            // 调用方按「已保存未生效」应答，运维重试一次保存即可触发重新应用
            dto.Errors.AddRange(applied.Errors);
            return dto;
        }
        // 需要重建引擎（地址 / VIP / 端口 / 集群名）或本机没有可热应用的引擎：停旧起新。
        // StartEngineAsync 首次失败不在请求路径里等重试循环（AGT-05）——转后台重试，此处按「未生效」如实应答
        await _holder.ReloadAsync();
        if (_holder.Engine is { IsRunning: true })
        {
            dto.EngineReloaded = true;
            dto.RestartRequired = tier == ConfigReloadTier.ServiceRestart; // 传输端口属服务级资源：重启 HotHA 服务才完全生效
            _log.Info($"配置已保存，引擎已按新配置重启（revision {cfg.ConfigRevision}"
                      + (dto.RestartRequired ? "；传输端口变更须重启 HotHA 服务才完全生效" : "") + "）");
            return dto;
        }
        dto.Errors.Add(new FieldErrorDto("", "引擎按新配置重启尚未完成（启动失败，正在后台每 10s 重试，详见服务日志；期间执行 engine.stop 可取消重试）"));
        return dto;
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
    private readonly object _retryGate = new();
    private CancellationTokenSource? _startRetryCts;
    private Task? _startRetryTask;

    /// <param name="onReloaded">热重载完成后回调（Program.cs 注入 SyncRuntime 刷新：对端地址/Token 可能已变）。</param>
    public ClusterEngineHolder(RingEventLog log, Func<ClusterEngine> engineFactory, Action? onReloaded = null)
    {
        _log = log;
        _engineFactory = engineFactory;
        _onReloaded = onReloaded;
    }

    /// <summary>
    /// 启动引擎。返回 null=已运行；非 null=未启动的人可读原因。
    /// 首次失败不在调用方（管道请求路径）里等待重试（AGT-05：此前 10s×30 的重试循环会把 config.save /
    /// engine.start 的请求占住最长 5 分钟——GUI 超时误报「未保存」，CLI 30s 预算小于服务端窗口，
    /// 报「调用失败」后引擎又自己起来了）。瞬态失败（开机期端口占用 / 文件锁）的余下重试转入后台单飞任务
    /// （每 10s、累计 5 分钟窗口），engine.stop / 服务停止会取消它；「无集群配置」不重试——那是人工待办。
    /// </summary>
    public async Task<string?> StartEngineAsync()
    {
        var (error, retryable) = await TryStartOnceAsync().ConfigureAwait(false);
        if (error is null) return null;
        if (!retryable) return error;
        BeginBackgroundStartRetry(error);
        return $"{error}——服务将在后台每 10s 重试（最长 5 分钟），期间执行 engine.stop 可取消重试";
    }

    /// <summary>单次启动尝试（持 _sem，与角色变更串行）。错误为 null=已运行或本次成功。</summary>
    private async Task<(string? Error, bool Retryable)> TryStartOnceAsync()
    {
        await _sem.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Engine is not null && Engine.IsRunning) return (null, false);
            var cfg = ConfigStore.TryLoad();
            if (cfg is null)
            {
                _log.Error("无集群配置，引擎不启动（请先完成向导）");
                return ("无集群配置，引擎不启动（请先完成向导）", false);
            }
            var engine = _engineFactory();
            try
            {
                await engine.StartAsync(CancellationToken.None).ConfigureAwait(false);
                Engine = engine;
                return (null, false);
            }
            catch (Exception ex)
            {
                try { await engine.DisposeAsync().ConfigureAwait(false); } catch { /* 半初始化实例尽力释放 */ }
                return (ex.Message, true);
            }
        }
        finally { _sem.Release(); }
    }

    /// <summary>后台重试循环（单飞：已有循环在跑时不叠第二层）。</summary>
    private void BeginBackgroundStartRetry(string firstError)
    {
        lock (_retryGate)
        {
            if (_startRetryTask is not null && !_startRetryTask.IsCompleted) return;
            _startRetryCts = new CancellationTokenSource();
            var cts = _startRetryCts;
            _startRetryTask = Task.Run(() => RetryStartLoopAsync(cts.Token));
        }
        _log.Warn($"引擎启动失败：{firstError}——转后台每 10s 重试（最长 5 分钟），期间 engine.stop 可取消");
    }

    /// <summary>
    /// 重试节拍：实测（矩阵 r20）服务快速重启时老进程的 UDP/TCP 套接字可残留 ~20-30s，短暂重试撞窗后放弃
    /// 会让本节点引擎长期死亡（对端宕机时无接管）。5 分钟内每 10s 重试覆盖老进程最坏退出时长；
    /// 仍失败才放弃（下次热重载 / SCM 重启再试）。异常不上抛（fire-and-forget 任务）。
    /// </summary>
    private async Task RetryStartLoopAsync(CancellationToken ct)
    {
        for (var attempt = 2; attempt <= 30; attempt++)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (TaskCanceledException) { return; }
            if (ct.IsCancellationRequested) return;
            var (error, _) = await TryStartOnceAsync().ConfigureAwait(false);
            if (error is null) { _log.Info("引擎已在后台重试中启动成功"); return; }
            if (attempt == 30) _log.Error($"引擎启动失败（已重试 {attempt} 次，放弃本次）: {error}");
            else _log.Warn($"引擎启动失败，10s 后重试（{attempt}/30）: {error}");
        }
    }

    public async Task StopEngineAsync()
    {
        // 先取消后台启动重试并等它退出，再停引擎：重试的每次尝试都要过 _sem，持有 _sem 等它会死锁；
        // 「引擎没起来」也不等于「重试已停」——只看 Engine is null 就返回，停机中的服务会被重试循环
        // 再把引擎拉起来（AGT-05：engine.stop 必须能取消重试）
        Task? retry;
        lock (_retryGate)
        {
            _startRetryCts?.Cancel();
            retry = _startRetryTask;
            _startRetryTask = null;
            _startRetryCts = null;
        }
        if (retry is not null) { try { await retry.ConfigureAwait(false); } catch { /* 后台循环异常不阻断停止 */ } }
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
