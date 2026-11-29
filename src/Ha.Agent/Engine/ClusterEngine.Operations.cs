using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Agent.Engine;

/// <summary>
/// 操作入口（人工操作走控制管道线程、对端指令走 HTTP 线程）：只做前置判定并向执行器提交意图，
/// 等执行器给出结果。同一时刻只接受一个变更——执行器忙时后到的操作被明确拒绝并得到原因。
/// 维护模式不拦人工与对端指令；自动决策的暂停在判定器里。
/// </summary>
public sealed partial class ClusterEngine
{
    /// <summary>角色变更类操作的前置：引擎在运行、不在待配对态（待配对时升主会绑出一个没有集群的 VIP）。</summary>
    private string? OpPreflight()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_pendingPair) return "待配对态不可执行此操作（尚无对端地址，请先完成配对）";
        }
        return null;
    }

    /// <summary>人工操作到达时，若执行器里正在收尾的是一个自动变更（协商成备、自动接管之后的几步），最多等它这么久再提交。
    /// 角色翻转发生在变更的倒数第二步，之后还有几毫秒收尾；此刻到达的操作不该吃一个「进行中」的拒绝。
    /// 正在执行的是另一个人工 / 对端指令时不等——同一时刻只接受一个变更。</summary>
    private static readonly TimeSpan AutomaticTransitionGrace = TimeSpan.FromSeconds(5);

    /// <summary>把意图交给执行器并等结果。被拒绝（执行器忙 / 引擎已停止）时原样返回原因。</summary>
    private async Task<string?> SubmitAsync(TransitionRequest request)
    {
        var executor = _executor;
        if (executor is null) return "引擎未运行";
        var rejected = executor.Submit(request, out var result);
        // 等待期间一旦执行器里换成人工 / 对端指令发起的变更就不再等（BusyWithUserInitiated），所以不会出现两个人工操作先后都被受理
        if (rejected is not null && executor.IsBusy && !executor.BusyWithUserInitiated && !request.Automatic)
        {
            var deadline = DateTime.UtcNow + AutomaticTransitionGrace;
            while (DateTime.UtcNow < deadline && executor.IsBusy && !executor.BusyWithUserInitiated)
                await Task.Delay(50).ConfigureAwait(false);
            if (!executor.IsBusy)
                rejected = executor.Submit(request, out result);
        }
        if (rejected is not null || result is null)
        {
            _log.Warn($"操作未执行：{rejected}");
            return rejected ?? "引擎未运行";
        }
        return await result.ConfigureAwait(false);
    }

    /// <summary>对端指令专用的提交：未被受理（执行器忙 / 引擎已停止 / 退出）时返回带
    /// <see cref="PeerCommandResult.BusySentinel"/> 的错误——发起侧据此把「忙」按「状态未知、可能正在升主」
    /// 的等待语义处理，而不是当作明确拒绝立即收回主角色强绑 VIP。</summary>
    private async Task<string?> SubmitPeerCommandAsync(TransitionRequest request)
    {
        var executor = _executor;
        if (executor is null) return PeerCommandResult.BusySentinel + "引擎未运行";
        var rejected = executor.Submit(request, out var result);
        if (rejected is not null || result is null)
        {
            _log.Warn($"对端指令未被受理：{rejected}");
            return PeerCommandResult.BusySentinel + (rejected ?? "引擎未运行");
        }
        return await result.ConfigureAwait(false);
    }

    /// <summary>两节点协议版本不一致（滚动升级中途）时拒绝计划内切换；非计划接管不受影响。</summary>
    private string? ProtocolMismatchError(string action)
    {
        if (ProtocolCompatible != false) return null;
        return $"两节点 HotHA 版本不一致，无法执行{action}（本机协议版本 {HeartbeatProtocol.Version}，对端为 {PeerProtocol()}）。"
            + "请先完成两节点升级；非计划的故障接管不受影响";
    }

    /// <summary>
    /// 人工手动倒换（主机侧发起的计划内切换，DESIGN §4.3）：预排空、静默本机、终排空、释放 VIP 并降备 → 对端升主。
    /// 对端升不起来（副本未就绪等）时本机收回主角色，服务恢复——不再出现「对端先升主、本机后降级」的双主与丢写窗口。
    /// force=true（CLI --force）越过回切偏差校验与 VIP 冲突探测。返回 null=成功，否则中文原因。
    /// </summary>
    public async Task<string?> ManualFailoverAsync(bool force = false)
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        bool peerAlive;
        lock (_stateLock)
        {
            role = _role;
            peerAlive = _obs.PeerAlive;
        }
        if (role != NodeRole.Primary) return "本机不是主节点，无需倒换";

        // 回切偏差校验：被动侧存在本机没有的多余 / 更新文件超过阈值时拒绝倒换
        if (!force && _cfg.Failback.VerifyBeforeSwitch)
        {
            var dvErr = await CheckSwitchDivergenceAsync("手动倒换").ConfigureAwait(false);
            if (dvErr is not null) return dvErr;
        }
        // 对端离线就不开始：让出之后没人接管，排空也送不出去，白付一次停服再收回
        if (!peerAlive) return "对端不在线，无法执行计划内切换（对端恢复在线后重试；确需让出请先恢复对端）";
        var mismatch = ProtocolMismatchError("计划内切换");
        if (mismatch is not null) return mismatch;

        if (_peerTakeover is null && _peerPromote is null)
        {
            // 没有命令对端的通道：无法协调，直接降备，由对端凭判死或双备收敛接管
            _log.Warn("对端命令通道不可用，走非协调降级");
            return await SubmitAsync(new TransitionRequest
            {
                Kind = TransitionKind.Demote,
                Reason = "手动倒换（非协调）",
                ReasonKind = FailoverReason.ManualCommand,
                FromRole = role,
            }).ConfigureAwait(false);
        }

        var session = Guid.NewGuid().ToString("N");
        _log.Info("手动倒换：先预排空、再静默本机并把数据终排空到对端，最后命令对端升主…");
        return await SubmitAsync(new TransitionRequest
        {
            Kind = TransitionKind.SwitchoverOut,
            Reason = "手动倒换",
            ReasonKind = FailoverReason.ManualCommand,
            FromRole = role,
            SessionId = session,
            Force = force,
            RequireCatchUp = true,
            CatchUpBudget = DrainBudget,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 备机侧手动接管。对端在线时走计划内切换（备机侧发起，DESIGN §4.3）：
    /// 先请求对端预排空、静默、终排空并让出主角色，对端到达不可逆点后本机做最终追平再升主（升主前互锁复核对端确已让出）；
    /// 对端不在线时直接带守卫接管。与强制接管的区别：协调式，对端仍为主时不抢。返回 null=接管已执行。
    /// </summary>
    public async Task<string?> ManualTakeoverAsync()
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        bool peerAlive, isolated;
        lock (_stateLock)
        {
            role = _role;
            peerAlive = _obs.PeerAlive;
            isolated = _obs.Isolated;
        }
        if (role == NodeRole.Unknown) return "引擎尚未完成启动协商，请稍后重试";
        if (role == NodeRole.Primary)
        {
            // 隔离自停不改角色：仍是主节点却已停服、无 VIP。协调式接管在这里没有意义（没有「在任主」可请求），
            // 恢复服务的入口是强制接管
            return isolated
                ? "本机处于隔离自停态（角色仍是主节点，但受控服务已停、虚拟 IP 已释放）：请使用「强制接管」恢复服务"
                : "本机已是主节点，无需接管";
        }

        var hasSwitchoverChannel = _peerSwitchover is not null || _peerDemote is not null;
        if (!peerAlive || !hasSwitchoverChannel)
        {
            // 对端离线：无竞写面，仲裁前提由操作者指令替代，副本守卫仍然生效
            return await SubmitAsync(new TransitionRequest
            {
                Kind = TransitionKind.Promote,
                Reason = !hasSwitchoverChannel && peerAlive ? "备机手动接管（无协调通道）" : "备机手动接管（对端离线）",
                ReasonKind = FailoverReason.ManualCommand,
                FromRole = role,
            }).ConfigureAwait(false);
        }

        var mismatch = ProtocolMismatchError("计划内切换");
        if (mismatch is not null) return mismatch;
        return await CoordinatedTakeoverAsync("备机手动接管（对端已让出）", FailoverReason.ManualCommand, automatic: false).ConfigureAwait(false);
    }

    /// <summary>
    /// 协调式接管（DESIGN §4.3 备机侧发起）：请求现任主机让出 → 观测窗 → 提交 SwitchoverIn（升主前再互锁复核）。
    /// 手动接管与自动回切共用这一入口。会话标识从发出让出请求起就随心跳携带、直到升主完成：现任主机据此知道
    /// 本机正在为升主干活，不在本机升主途中收回主角色。返回 null=本机已升主；否则为原因。
    /// </summary>
    private async Task<string?> CoordinatedTakeoverAsync(string reason, FailoverReason reasonKind, bool automatic)
    {
        var session = Guid.NewGuid().ToString("N");
        var drainBudget = DrainBudget;
        var preDrainBudget = PreDrainBudget;
        // 请求超时 = 预排空 + 终排空 + 停服务预算 + 余量：覆盖对端到达不可逆点之前的最长合法耗时，不让请求方
        // 在对端仍在排空时报「已取消」而主机照常让出
        var timeoutMs = (int)(preDrainBudget + drainBudget + ServiceGuard.RoleChangeBudget + TimeSpan.FromSeconds(15)).TotalMilliseconds;
        long peerEpochAtCommand;
        NodeRole role;
        lock (_stateLock)
        {
            peerEpochAtCommand = _obs.LastPeerEpoch;
            role = _role;
        }
        if (role != NodeRole.Standby) return "本机角色已变化，取消协调接管";
        if (_peerSwitchover is null && _peerDemote is null)
            return "没有可用的对端命令通道，无法请求现任主机让出——本机保持备节点";

        // 自动回切前的偏差校验：被动侧有本机没有的多余 / 更新文件时阻断，
        // 让在任主继续服务。必须在请求现任主机让出之前做：先叫对端让出再发现自己回不去，集群要白经历一次收回
        if (reasonKind == FailoverReason.AutoFailback && _cfg.Failback.VerifyBeforeSwitch)
        {
            var dvErr = await CheckSwitchDivergenceAsync("自动回切").ConfigureAwait(false);
            if (dvErr is not null)
            {
                _log.Error($"自动回切被偏差校验阻断: {dvErr}（保持当前主继续服务，差异消除后自动放行）");
                lock (_stateLock)
                {
                    _obs.LastFailbackError = $"偏差校验阻断：{dvErr}";
                    _obs.LastFailbackErrorUtc = NowUtc;
                    _obs.GateSinceUtc = null; // 重新计时（差异消除需至少一个比对周期）
                }
                return dvErr;
            }
        }

        BeginSession(TransitionKind.SwitchoverIn, session);
        try
        {
            _log.Info($"{(reasonKind == FailoverReason.AutoFailback ? "自动回切" : "手动接管")}：请求对端预排空、静默并让出主角色…");
            string? channelErr;
            DateTime? ackedUtc = null;
            try
            {
                channelErr = _peerSwitchover is not null
                    ? await _peerSwitchover(_cfg.Peer.PeerAddress, session, (int)drainBudget.TotalMilliseconds, timeoutMs).ConfigureAwait(false)
                    : await _peerDemote!(_cfg.Peer.PeerAddress, timeoutMs).ConfigureAwait(false);
                if (channelErr is null) ackedUtc = NowUtc;
            }
            catch (Exception ex) { channelErr = ex.Message; }
            if (channelErr is not null)
                _log.Warn($"{(reasonKind == FailoverReason.AutoFailback ? "自动回切" : "手动接管")}：对端让出指令未确认（{channelErr}），按观测窗口等待对端降为备节点");

            // 观测窗：对端「备节点心跳且代次抬升」是降级真实发生的可信证据
            var waitBudget = TimeSpan.FromMilliseconds(Math.Max(10_000, _cfg.Heartbeat.IntervalMs * 5 + 2_000));
            var deadline = NowUtc + waitBudget;
            while (channelErr is not null && ackedUtc is null && NowUtc < deadline)
            {
                lock (_stateLock)
                {
                    if (_obs.PeerAlive && _obs.LastPeerRole == NodeRole.Standby && _obs.LastPeerEpoch > peerEpochAtCommand)
                        ackedUtc = NowUtc;
                }
                if (ackedUtc is null) await Task.Delay(200).ConfigureAwait(false);
            }
            if (channelErr is not null && ackedUtc is null)
            {
                lock (_stateLock)
                {
                    // 对端仍发主节点心跳=降级未发生（拒绝继续，防双主竞写）；已备但样本未达「代次抬升」则继续接管
                    if (_obs.PeerAlive && _obs.LastPeerRole == NodeRole.Primary)
                        return "未观测到对端降级完成（对端仍为主节点心跳）——已取消接管，请检查对端状态后重试";
                    if (_obs.PeerAlive && _obs.LastPeerRole == NodeRole.Standby) ackedUtc = NowUtc;
                }
                if (ackedUtc is null) return "未观测到对端降级完成（对端心跳不可达）——已取消接管，请检查对端状态后重试";
            }

            // 请求期间本机角色可能已变（对端中途宕机、接管仲裁先行升主）
            lock (_stateLock) role = _role;
            if (role != NodeRole.Standby)
            {
                _log.Info($"本机角色已变为 {RoleName(role)}，不再需要协调升主");
                return null;
            }
            // 协调路径坚持追平再切：对端已让出，最终追平失败也会在变更过程中如实告警
            var err = await SubmitAsync(new TransitionRequest
            {
                Kind = TransitionKind.SwitchoverIn,
                Reason = reason,
                ReasonKind = reasonKind,
                FromRole = role,
                SessionId = session,
                RequestPeerFirst = false,
                RequireCatchUp = true,
                PeerReleasedSinceUtc = ackedUtc,
                Automatic = automatic,
            }).ConfigureAwait(false);
            if (err is not null && reasonKind == FailoverReason.AutoFailback)
            {
                lock (_stateLock)
                {
                    _obs.LastFailbackError = err;
                    _obs.LastFailbackErrorUtc = NowUtc;
                }
            }
            return err;
        }
        finally
        {
            // SwitchoverIn 自己管会话标识（它的 finally 也会清）；没走到提交这一步时在这里清
            EndSession();
        }
    }

    /// <summary>
    /// 强制本机升主（人工兜底 op=takeover）：绕过仲裁与数据副本守卫（操作者需自行确认对端已停，
    /// 防脑裂责任在操作者），未就绪任务逐条告警留痕。成功后对端心跳再次出现之前不再自动隔离自停
    /// （操作者的明确决定优先）。对端心跳仍在线时拒绝。隔离自停态下走「恢复服务」：回绑 VIP、重启受控服务。
    /// </summary>
    public async Task<string?> ForceTakeoverAsync()
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        bool peerAlive, isolated;
        lock (_stateLock)
        {
            role = _role;
            peerAlive = _obs.PeerAlive;
            isolated = _obs.Isolated;
        }
        if (role == NodeRole.Unknown) return "引擎尚未完成启动协商，请稍后重试";
        if (peerAlive) return "对端心跳仍在线——为防脑裂拒绝强制接管（请先停止对端 HotHA 服务，或使用手动倒换）";
        if (role == NodeRole.Primary && !isolated) return null; // 已是主且在服务，幂等
        if (isolated)
        {
            // 隔离自停后的恢复入口：对端不可达且操作者确认由本机继续服务
            return await SubmitAsync(new TransitionRequest
            {
                Kind = TransitionKind.Recover,
                Reason = "人工强制接管（隔离自停态恢复服务，操作者已确认对端停机）",
                ReasonKind = FailoverReason.ForceCommand,
                FromRole = role,
                Force = true,
            }).ConfigureAwait(false);
        }
        return await SubmitAsync(new TransitionRequest
        {
            Kind = TransitionKind.Promote,
            Reason = "人工强制接管（操作者已确认对端停机）",
            ReasonKind = FailoverReason.ForceCommand,
            FromRole = role,
            Force = true,
            SkipCatchUp = true,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 人工选择数据源：脑裂残留 / 数据分叉后，管理员裁决本机数据为权威端。
    /// 本机成为主节点，全部启用任务请求重种子 → reconcile 全量重推覆盖对端。
    /// 安全闸门：对端心跳必须离线——在线强改权威端会双主竞写；在线场景请用手动倒换。
    /// 返回 null=已执行（覆盖经 reconcile 后台进行，进度见事件日志与任务状态）。
    /// </summary>
    public async Task<string?> ElectSourceAsync()
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        bool peerAlive;
        lock (_stateLock)
        {
            role = _role;
            peerAlive = _obs.PeerAlive;
        }
        if (peerAlive)
            return "对端心跳仍在线——选择数据源要求对端先停机/下线（在线强改权威端会双主竞写；在线切换请用手动倒换）";
        if (role == NodeRole.Unknown) return "引擎尚未完成启动协商，请稍后重试";
        if (role != NodeRole.Primary)
        {
            // 越过仲裁的接管：操作者已人工裁决本机为权威
            var takeoverErr = await SubmitAsync(new TransitionRequest
            {
                Kind = TransitionKind.Promote,
                Reason = "人工选择数据源：本机数据为权威端",
                ReasonKind = FailoverReason.ForceCommand,
                FromRole = role,
                Force = true,
                SkipCatchUp = true,
            }).ConfigureAwait(false);
            if (takeoverErr is not null) return takeoverErr;
        }
        var enabledJobs = _cfg.SyncJobs.Where(j => j.Enabled).ToList();
        foreach (var job in enabledJobs)
            NodeStateStore.RequestReseed(job.Id, "选择数据源（人工裁决本机为权威端）");
        await ReconcileNowAsync().ConfigureAwait(false);
        SetLastFailoverInfo($"人工选择数据源：本机为权威端，{enabledJobs.Count} 个任务将全量覆盖对端");
        _log.Warn($"人工选择数据源：本机数据为权威端，{enabledJobs.Count} 个同步任务将全量重推覆盖对端（操作者裁决，对端数据将被覆盖）");
        return null;
    }

    /// <summary>
    /// 单任务手动完全镜像（即数据重同步）。Provider 支持完全镜像时以本机为准全量推送并清除
    /// 目标端来历不明的条目；否则置该任务待重种子后立即 reconcile 全量重推。仅主节点可发起。
    /// 返回 null=已启动（进度经事件日志与任务状态观测）。
    /// </summary>
    public async Task<string?> ResyncJobAsync(string jobId)
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        lock (_stateLock) role = _role;
        if (role != NodeRole.Primary) return "仅主节点可执行完全镜像（备机数据将被权威端覆盖；备机侧请使用「切换/接管」）";
        var job = _cfg.SyncJobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) return $"任务不存在: {jobId}";

        if (_providerHost is ISyncProviderHostEx ex)
        {
            var (handled, err) = await ex.FullMirrorAsync(jobId, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            if (handled)
            {
                if (err is null)
                {
                    _log.Warn($"完全镜像：任务 [{job.Name}] 已以本机为准全量推送，并清除了目标端的来历不明条目");
                    SetLastFailoverInfo($"完全镜像：任务 [{job.Name}] 已完成");
                }
                else _log.Error($"完全镜像：任务 [{job.Name}] 未完成: {err}");
                return err;
            }
        }
        NodeStateStore.RequestReseed(jobId, "完全镜像（人工）");
        _log.Warn($"完全镜像：任务 [{job.Name}] 已置为待重同步，立即全量推送（对端该任务数据将被覆盖）");
        await ReconcileNowAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>不等 60s 周期，立即触发一次 reconcile（人工操作后的即时反馈；失败由下一周期兜底）。</summary>
    private async Task ReconcileNowAsync()
    {
        var cfg = _cfg;
        try
        {
            if (_providerHost is ISyncProviderHostEx ex)
                await ex.ReconcileAsync(cfg, NodeRole.Primary, peerOnline: true, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
            else
                await _providerHost.ReconcileAsync(cfg, NodeRole.Primary).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* 停止 */ }
        catch (Exception ex)
        {
            _log.Warn($"立即 reconcile 未完成（{ex.Message}）——下一 reconcile 周期（≤60s）自动重试");
        }
    }

    /// <summary>单任务手动校验：差异比对 / 水位检查委托 ProviderHost，结果经事件日志透出。</summary>
    public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct) =>
        _providerHost.VerifyJobAsync(jobId, ct);

    /// <summary>
    /// 回切 / 倒换偏差校验：逐任务询问 Provider 被动侧相对权威侧的多余 / 更新文件；
    /// 超过 Failback.DeviationFiles 阈值（默认 0=零容忍）或检测不可用 → 返回中文阻断原因（含差异样本）。
    /// 返回 null=校验通过。只读操作。
    /// </summary>
    private async Task<string?> CheckSwitchDivergenceAsync(string actionName)
    {
        try
        {
            var report = await _providerHost.GetSwitchDivergenceAsync().ConfigureAwait(false);
            if (report.Count == 0) return null;
            var threshold = _cfg.Failback.DeviationFiles;
            var samples = new List<string>();
            var total = 0;
            var unknown = false;
            foreach (var (jobName, files) in report)
            {
                if (files is null)
                {
                    unknown = true;
                    samples.Add($"[{jobName}] 检测不可用（对端扫描失败或任务未运行）");
                    continue;
                }
                total += files.Count;
                if (files.Count > 0)
                    samples.Add($"[{jobName}] {files.Count} 个: {string.Join("、", files.Take(3))}{(files.Count > 3 ? " 等" : "")}");
            }
            if (unknown)
                return $"{actionName}前偏差检测不可用（{string.Join("；", samples)}）——按「宁可不切也不赌数据」阻断，请检查对端状态后重试";
            if (total > threshold)
                return $"被动侧存在偏差——{total} 个多余/更新文件（阈值 {threshold}）: {string.Join("；", samples)}。"
                    + "倒换会让这些旧写入升正、覆盖本机在任期间的写入——请先人工对齐（删除被动侧多余文件或确认以被动侧为准后用 --force 强制倒换）";
            return null;
        }
        catch (Exception ex)
        {
            return $"{actionName}前偏差检测异常: {ex.Message}（保守阻断）";
        }
    }

    // ---------------- 对端指令（HTTP 线程） ----------------

    /// <summary>
    /// 旧式受令升主（POST /peer/takeover，滚动升级窗口里旧版本对端发来的指令）：带守卫与追平（RPO=0）升主，
    /// 代次对齐到对端下限——升主后的过渡窗口内对端仍在发主节点心跳，本机不会被他打回备机。
    /// </summary>
    public Task<string?> AcceptPeerDirectedTakeoverAsync() => AcceptPeerDirectedTakeoverAsync(null);

    /// <summary>
    /// 计划内切换的升主侧（POST /peer/promote，带会话 id）：对端已让出主角色，本机做最终追平后升主（升主前互锁复核）。
    /// 本机升不起来时返回原因——对端据此收回主角色。返回 null=已升主；已是主节点时幂等成功。
    /// 本机处于隔离自停态（角色仍是主、服务已停、无 VIP）时先恢复服务再应答。
    /// </summary>
    public async Task<string?> AcceptPeerDirectedTakeoverAsync(string? sessionId)
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        bool isolated;
        lock (_stateLock)
        {
            role = _role;
            isolated = _obs.Isolated;
        }
        if (role == NodeRole.Primary && !isolated) return null; // 已是主，幂等成功
        if (role == NodeRole.Unknown) return "引擎尚未完成启动协商，暂不能升主";

        if (isolated)
        {
            // 隔离自停态：对端已让出、叫本机接管——恢复服务（回绑 VIP、起受控服务）就是对端的「升主」
            return await SubmitPeerCommandAsync(new TransitionRequest
            {
                Kind = TransitionKind.Recover,
                Reason = "对端发起的计划内切换（本机自隔离态恢复服务）",
                ReasonKind = FailoverReason.PeerDirected,
                FromRole = role,
                SessionId = sessionId,
                RequireCatchUp = sessionId is not null,
                Automatic = true,
            }).ConfigureAwait(false);
        }
        if (sessionId is null)
        {
            return await SubmitPeerCommandAsync(new TransitionRequest
            {
                Kind = TransitionKind.Promote,
                Reason = "对端协调倒换指令",
                ReasonKind = FailoverReason.PeerDirected,
                FromRole = role,
                RequireCatchUp = true,
                CatchUpBudget = TakeoverCatchUpBudget,
                Automatic = true,
            }).ConfigureAwait(false);
        }

        // 带会话的升主：会话标识随心跳携带直到升主完成，对端据此不在本机升主途中收回主角色
        var receivedUtc = NowUtc;
        BeginSession(TransitionKind.SwitchoverIn, sessionId);
        try
        {
            return await SubmitPeerCommandAsync(new TransitionRequest
            {
                Kind = TransitionKind.SwitchoverIn,
                Reason = "对端发起的计划内切换（本机升主）",
                ReasonKind = FailoverReason.PeerDirected,
                FromRole = role,
                SessionId = sessionId,
                RequireCatchUp = true,
                PeerReleasedSinceUtc = receivedUtc,
                Automatic = true,
            }).ConfigureAwait(false);
        }
        finally
        {
            EndSession();
        }
    }

    /// <summary>
    /// 旧式受令降级（POST /peer/demote）：按新流程让出——静默、排空、释放 VIP 并降备；排空不成则保持主并返回原因
    /// （旧版本的命令方同样按「本机是否仍是主」决定后续）。本机已是备节点时幂等成功。
    /// </summary>
    public async Task<string?> AcceptPeerDirectedDemoteAsync()
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        lock (_stateLock) role = _role;
        if (role != NodeRole.Primary) return null;
        return await SubmitAsync(new TransitionRequest
        {
            Kind = TransitionKind.SwitchoverOut,
            Reason = "对端指令降级",
            ReasonKind = FailoverReason.PeerDirected,
            FromRole = role,
            SessionId = Guid.NewGuid().ToString("N"),
            RequestPeerFirst = true,
            RequireCatchUp = true,
            Automatic = true,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 对端发起的计划内切换（POST /peer/switchover {sessionId, budgetMs}）：本机（当前主机）预排空、静默、终排空，
    /// 到达不可逆点（已释放 VIP 并降备）即返回 null——其后的收尾在后台继续，请求方此刻可以升主。
    /// 不可逆点之前失败（排空未成、受控服务停不下来、请求方掉线、执行器忙）返回原因，本机仍是主节点。
    /// 之后若请求方没在期限内升主（且不在升主会话内），本机收回主角色。budgetMs ≤0 时用本机配置的终排空预算。
    /// </summary>
    public async Task<string?> AcceptPeerSwitchoverAsync(string? sessionId, int budgetMs = 0)
    {
        var pre = OpPreflight();
        if (pre is not null) return pre;
        NodeRole role;
        lock (_stateLock) role = _role;
        if (role == NodeRole.Standby) return null; // 已是备，让出无需再做
        if (role == NodeRole.Unknown) return "引擎尚未完成启动协商，暂不能处理切换请求";
        var executor = _executor;
        if (executor is null) return "引擎未运行";
        var irreversible = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new TransitionRequest
        {
            Kind = TransitionKind.SwitchoverOut,
            Reason = "对端发起的计划内切换（本机让出）",
            ReasonKind = FailoverReason.PeerDirected,
            FromRole = role,
            SessionId = sessionId ?? Guid.NewGuid().ToString("N"),
            RequestPeerFirst = true,
            RequireCatchUp = true,
            CatchUpBudget = budgetMs > 0 ? TimeSpan.FromMilliseconds(budgetMs) : DrainBudget,
            Automatic = true,
            Irreversible = irreversible,
        };
        var rejected = executor.Submit(request, out var result);
        if (rejected is not null || result is null) return rejected ?? "引擎未运行";
        var done = await Task.WhenAny(irreversible.Task, result).ConfigureAwait(false);
        return done == irreversible.Task ? null : await result.ConfigureAwait(false);
    }
}
