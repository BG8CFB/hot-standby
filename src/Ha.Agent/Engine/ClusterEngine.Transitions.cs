using System.Diagnostics;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 角色变更的过程本体——只由 <see cref="TransitionExecutor"/> 在它的串行线程上调用，是全引擎唯一改写角色的地方。
/// 每个过程：申报步骤（同时写切换日志与快照进度）→ 按 DESIGN §4 的顺序执行 → 返回 null（成功）或中文原因。
/// 不可逆点之前失败：把系统带回原状再返回原因；不可逆点之后：做完为止，只响应「收回主角色」这类既定补救。
/// 停止（含热重载）通过取消令牌打断可中断的等待；不可逆点之前被取消时不做回滚副作用（停止流程会统一收尾）。
/// </summary>
public sealed partial class ClusterEngine
{
    private DateTime _lastLagUnknownWarnUtc = DateTime.MinValue;

    private ISyncProviderHostEx? ExHost => _providerHost as ISyncProviderHostEx;

    /// <summary>
    /// 成为某角色后构建 Provider 运行时（断链修复：否则同步任务永不启动）。
    /// 后台执行：大库 InitialSync 可达小时级，绝不阻塞执行器——执行器被占住会让安全动作（隔离自停、双主收敛）排队。
    /// 同一引擎实例只构建一次；之后的角色变化由 PromoteAll / DemoteAll 以新角色重启各任务。
    /// </summary>
    private void StartProvidersInBackground(NodeRole role, string context)
    {
        lock (_stateLock)
        {
            if (_providersBuilt) return;
            _providersBuilt = true;
        }
        var ct = _cts?.Token ?? CancellationToken.None;
        var cfg = _cfg;
        _ = Task.Run(async () =>
        {
            try
            {
                _log.Info($"开始构建同步任务运行时（{context}）…");
                await _providerHost.RebuildAsync(cfg, role, ct).ConfigureAwait(false);
                _log.Info($"同步任务运行时构建完成（{context}）");
            }
            catch (OperationCanceledException) { /* 停止 / 热重载 */ }
            catch (Exception ex)
            {
                lock (_stateLock) _providersBuilt = false; // 允许下一次角色变化重试构建
                _log.Error($"同步任务构建失败（{context}）: {ex.Message}");
            }
        });
    }

    /// <summary>变更结束：成功清掉上一次的错误，失败把它透出到快照。</summary>
    private void OnTransitionCompleted(TransitionCompletedEventArgs e)
    {
        lock (_stateLock) _transitionError = e.Error;
    }

    private Task<string?> RunTransitionAsync(TransitionContext ctx) => ctx.Request.Kind switch
    {
        TransitionKind.Promote => PromoteAsync(ctx),
        TransitionKind.Reclaim => PromoteAsync(ctx),
        TransitionKind.SwitchoverIn => SwitchoverInAsync(ctx),
        TransitionKind.Demote => DemoteAsync(ctx),
        TransitionKind.SwitchoverOut => SwitchoverOutAsync(ctx),
        TransitionKind.Isolate => IsolateAsync(ctx),
        TransitionKind.Recover => RecoverAsync(ctx),
        TransitionKind.Relinquish => RelinquishAsync(ctx),
        TransitionKind.ApplyConfig => ApplyConfigTransitionAsync(ctx),
        _ => Task.FromResult<string?>($"未知的变更种类 {ctx.Request.Kind}"),
    };

    private void SetFailoverReason(FailoverReason kind)
    {
        lock (_stateLock) _lastFailoverReason = kind;
    }

    private void SetLastFailoverInfo(string text)
    {
        lock (_stateLock) _lastFailoverInfo = text;
    }

    /// <summary>
    /// 升主后的代次：取「本机代次、对端最近心跳代次、对端已持久化代次下限」三者的最大值再加一。
    /// 对端样本最多旧一个心跳间隔——只按样本抬升在对端刚刚又发生过角色变更时可能不够高，下限补上这一段。
    /// </summary>
    private long NextPromotionEpoch()
    {
        lock (_stateLock)
        {
            var peer = _obs.LastPeerEpoch;
            var floor = _obs.LastPeerEpochFloor ?? peer;
            return Math.Max(_epoch, Math.Max(peer, floor)) + 1;
        }
    }

    /// <summary>
    /// 角色翻转：先持久化代次再生效（此刻崩溃，重启后读到的代次不低于对端已见到的值）；
    /// 「成为某角色」的日志先于角色可见——外部看到角色变化时，日志里必有对应的代次记录。
    /// </summary>
    private void FlipRole(NodeRole to, long epoch, string reason)
    {
        NodeRole from;
        lock (_stateLock) from = _role;
        EnsureRoleTransition(from, to, reason);
        NodeStateStore.SetLastRole(to == NodeRole.Primary ? "Primary" : "Standby", epoch);
        _log.Info(to == NodeRole.Primary
            ? $"◆ 成为主节点（{reason}）epoch={epoch}"
            : $"◇ 成为备节点（{reason}）epoch={epoch}");
        lock (_stateLock)
        {
            _epoch = epoch;
            _role = to;
        }
    }

    private int ArpCount => _cfg.Vip.GratuitousArpCount > 0 ? _cfg.Vip.GratuitousArpCount : 5;

    /// <summary>绑定 VIP 并广播免费 ARP。失败只降级健康、不回滚角色（引擎现有逻辑： Degraded + 告警）。</summary>
    private async Task<string?> BindVipAsync(bool force)
    {
        var vip = _vip;
        if (vip is null) return "VIP 控制器未初始化";
        var err = await vip.BindAsync(force).ConfigureAwait(false);
        if (err is null)
        {
            vip.BroadcastGratuitousArp(ArpCount);
            lock (_stateLock)
            {
                _vipBindFailed = false;
                _vipHeldCache = true;
            }
            return null;
        }
        _log.Error($"绑定 VIP 失败: {err}");
        lock (_stateLock)
        {
            _vipBindFailed = true;
            _health = NodeHealth.Degraded;
        }
        return err;
    }

    private async Task UnbindVipAsync()
    {
        var vip = _vip;
        if (vip is null) return;
        var err = await vip.UnbindAsync().ConfigureAwait(false);
        if (err is not null) _log.Warn($"解绑 VIP: {err}");
        lock (_stateLock)
        {
            _vipHeldCache = false;   // 缓存更新（快照用）
            _vipBindFailed = false;  // 备节点不持有 VIP，「绑定失败」标记随之失效；健康交由周期评估重建
        }
    }

    private async Task StartGuardedServicesAsync(CancellationToken ct)
    {
        var services = _cfg.GuardedServices ?? new List<string>();
        if (services.Count == 0)
        {
            _log.Info("未配置受控服务：切换期间请暂停业务写入（排空只能保证到排空结束那一刻的变更已送达对端）");
            return;
        }
        var errors = await (_serviceController ?? ServiceGuardController.Instance)
            .EnsureAllRunningAsync(services, ServiceGuard.RoleChangeBudget, ct).ConfigureAwait(false);
        foreach (var svc in services)
        {
            var failure = errors.FirstOrDefault(e => string.Equals(e.Service, svc, StringComparison.OrdinalIgnoreCase));
            if (failure.Service is not null) _log.Warn($"受控服务 [{svc}]: {failure.Error}");
            else _log.Info($"受控服务 [{svc}] 已运行");
        }
    }

    private async Task StopGuardedServicesAsync(CancellationToken ct)
    {
        var services = _cfg.GuardedServices ?? new List<string>();
        if (services.Count == 0) return;
        var errors = await (_serviceController ?? ServiceGuardController.Instance)
            .EnsureAllStoppedAsync(services, ServiceGuard.RoleChangeBudget, ct).ConfigureAwait(false);
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var svc = services[i];
            var failure = errors.FirstOrDefault(e => string.Equals(e.Service, svc, StringComparison.OrdinalIgnoreCase));
            if (failure.Service is not null) _log.Warn($"受控服务 [{svc}]: {failure.Error}");
            else _log.Info($"受控服务 [{svc}] 已停止");
        }
    }

    /// <summary>把变更结果通知人工操作的调用方之外的相关方：受控服务、钩子、构造回调。</summary>
    private async Task AnnouncePromotionAsync(TransitionRequest req)
    {
        _hooks?.Fire(_cfg.EventHooks, EventTriggers.Takeover, _cfg.Self.Name, RoleName(NodeRole.Primary), req.Reason);
        if (req.ReasonKind == FailoverReason.AutoFailback)
            _hooks?.Fire(_cfg.EventHooks, EventTriggers.Failback, _cfg.Self.Name, RoleName(NodeRole.Primary), "自动回切完成（协调倒换回原主）");
        if (_onBecomePrimary is null) return;
        try { await _onBecomePrimary(req.Reason).ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn($"成为主节点回调异常: {ex.Message}"); }
    }

    private async Task AnnounceDemotionAsync(TransitionRequest req)
    {
        try { if (_onBecomeStandby is not null) await _onBecomeStandby(req.Reason).ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn($"成为备节点回调异常: {ex.Message}"); }
        _hooks?.Fire(_cfg.EventHooks, EventTriggers.Demote, _cfg.Self.Name, RoleName(NodeRole.Standby), req.Reason);
    }

    // ---------------- 接管守卫 ----------------

    /// <summary>
    /// 接管前置守卫：任一任务的本侧副本未就绪、或滞后超过 MaxReplicaLagSec 则阻断（Force / SkipGuards 越过并留痕）。
    /// 返回 null=放行；否则为已记入日志与切换记录的阻断原因。
    /// </summary>
    private async Task<string?> TakeoverGuardsAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var unready = _providerHost.ReplicaUnready();
        if (unready.Count > 0)
        {
            var detail = string.Join("；", unready.Select(u => $"[{u.JobName}] {u.Reason}"));
            if (req.Force || req.SkipGuards)
            {
                _log.Warn("强制接管越过数据副本守卫，以下任务的本侧副本未就绪（升主后可能是空库/陈旧数据）: " + detail);
                return null;
            }
            _log.Error($"接管被阻断：本机数据副本未就绪——{detail}。"
                + "此刻升主将以空库/陈旧数据对外服务（数据丢失风险），已保持备节点等待同步完成；"
                + "确认要冒险切换请使用「强制接管」");
            SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 接管被阻断：数据副本未就绪（{unready.Count} 个任务），保持备节点");
            lock (_stateLock) _obs.TakeoverBlockedReason = $"数据副本未就绪——{detail}";
            return $"数据副本未就绪——{detail}";
        }

        var maxLagSec = _cfg.Heartbeat.MaxReplicaLagSec;
        if (maxLagSec <= 0 || req.Force || req.SkipGuards) return null;
        var maxLag = TimeSpan.FromSeconds(maxLagSec);
        var blocked = new List<string>();
        var hasUnknown = false;
        IReadOnlyList<ReplicaLagState> lags;
        try
        {
            lags = _providerHost is ISyncProviderHostEx ex
                ? await ex.GetReplicaLagsAsync(ctx.Token).ConfigureAwait(false)
                : _providerHost.GetReplicaLags();
        }
        catch (OperationCanceledException) when (ctx.Stopping)
        {
            throw;
        }
        catch (Exception ex)
        {
            lags = new[] { new ReplicaLagState("滞后检测", true, null, $"滞后检测异常: {ex.Message}") };
        }
        foreach (var s in lags)
        {
            if (!s.Implemented) continue;
            if (s.Lag is TimeSpan lag && lag > maxLag)
                blocked.Add($"[{s.JobName}] 滞后 {lag.TotalSeconds:0}s 超过 MaxReplicaLagSec={maxLagSec}s");
            else if (s.Lag is null && s.BlockReason is not null)
                blocked.Add($"[{s.JobName}] {s.BlockReason}");
            else if (s.Lag is null && s.BlockReason is null)
                hasUnknown = true; // 检测不可用：放行（可用性优先），下方限频告警
        }
        if (hasUnknown && DateTime.UtcNow - _lastLagUnknownWarnUtc >= TimeSpan.FromSeconds(60))
        {
            _lastLagUnknownWarnUtc = DateTime.UtcNow;
            _log.Warn("部分任务的副本滞后不可检测（如已重放完全部已接收数据——主死前未送达量不可知），"
                + "新鲜度门控按可用性优先放行");
        }
        if (blocked.Count == 0) return null;
        var lagDetail = string.Join("；", blocked);
        _log.Error($"接管被阻断：数据副本滞后超限——{lagDetail}。已保持备节点（副本追平后自动重试）；"
            + "确认要冒险切换请使用「强制接管」");
        SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 接管被阻断：副本滞后超限，保持备节点");
        lock (_stateLock) _obs.TakeoverBlockedReason = $"数据副本滞后超限——{lagDetail}";
        return $"数据副本滞后超限——{lagDetail}";
    }

    /// <summary>自动接管被守卫阻断后的重试节流：30s 后再试，30s 限频记一次 Error（不刷屏）。</summary>
    private void DeferTakeoverRetry(string reason)
    {
        var now = DateTime.UtcNow;
        bool logNow;
        lock (_stateLock)
        {
            _obs.NextTakeoverAttemptUtc = now.AddSeconds(RolePlanner.TakeoverBlockedRetrySec);
            logNow = now - _obs.LastTakeoverBlockedLogUtc >= TimeSpan.FromSeconds(RolePlanner.TakeoverBlockedRetrySec);
            if (logNow) _obs.LastTakeoverBlockedLogUtc = now;
        }
        if (logNow) _log.Error($"自动接管暂缓（{RolePlanner.TakeoverBlockedRetrySec}s 后重检）: {reason}");
    }

    // ---------------- 升主（非计划接管 / 收回主角色） ----------------

    private async Task<string?> PromoteAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var reclaim = req.Kind == TransitionKind.Reclaim;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        var sw = Stopwatch.StartNew();
        var firstStep = 3;
        if (reclaim)
        {
            ctx.DeclareSteps("数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务", "解除冻结");
            lock (_stateLock) _obs.Handoff = null;
            firstStep = 1;
        }
        else
        {
            ctx.DeclareSteps("校验接管守卫", "追平数据", "数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务");
            ctx.Advance(1);
            // 只有接管才等任务运行时构建：协商当选与收回主角色不依赖它（此刻没有「在任主」的副本可比对）
            if (!req.SkipGuards && !_providerHost.IsBuilt)
            {
                _log.Info("等待同步任务就绪（最多 10s）…");
                var built = await _providerHost.WaitBuiltAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (!built) _log.Warn("同步任务运行时未在 10s 内构建完成——没有运行时就无法判断副本是否就绪，由下方守卫如实阻断");
            }
            var blocked = await TakeoverGuardsAsync(ctx).ConfigureAwait(false);
            if (blocked is not null)
            {
                if (req.Automatic && req.Basis == DecisionBasis.PeerDead) DeferTakeoverRetry(blocked);
                return blocked;
            }
            ctx.Advance(2);
            var notCaughtUp = await CatchUpForPromoteAsync(ctx).ConfigureAwait(false);
            if (req.RequireCatchUp && notCaughtUp.Count > 0)
            {
                var detail = string.Join("、", notCaughtUp);
                _log.Error($"升主已取消：以下任务未能在预算内追平（{detail}）——计划内切换坚持 RPO=0，"
                    + "命令方将取消降级保持服务连续；稍后重试或检查任务同步状态");
                SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 升主已取消：数据未能追平（{detail}）");
                return $"数据未能追平（{detail}），已取消升主";
            }
            if (ctx.Stopping) return "引擎已停止，升主未执行";
            var premiseChanged = RevalidateBasis(req);
            if (premiseChanged is not null)
            {
                _log.Warn(premiseChanged);
                return premiseChanged;
            }
        }
        var err = await FinishPromotionAsync(ctx, sw, firstStep).ConfigureAwait(false);
        if (reclaim && err is null && ExHost is { } ex)
        {
            ctx.Advance(5);
            await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
        return err;
    }

    /// <summary>追平：故障接管只尽力等待「要求追平」的任务；计划内切换对全部任务等待且失败即取消。</summary>
    private async Task<IReadOnlyList<string>> CatchUpForPromoteAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        if (req.SkipCatchUp) return Array.Empty<string>();
        var budget = req.CatchUpBudget ?? (req.RequireCatchUp ? SwitchoverCatchUpBudget : TakeoverCatchUpBudget);
        if (!req.RequireCatchUp) _log.Warn($"▶ 故障切换开始: {req.Reason}");
        if (req.RequireCatchUp && _providerHost is ISyncProviderHostEx ex)
            return await ex.CatchUpAllForSwitchoverAsync(budget, ctx.Token).ConfigureAwait(false);
        return await _providerHost.CatchUpAllAsync(budget).ConfigureAwait(false);
    }

    /// <summary>
    /// 不可逆点之前复核决策前提：追平期间对端心跳恢复（对端「诈尸」）→ 取消本次升主（还没翻转角色，无副作用），
    /// 回到判定。只有基于环境前提的自动决策才复核；人工 / 对端指令 / 协商结论不适用。
    /// </summary>
    private string? RevalidateBasis(TransitionRequest req)
    {
        if (req.Basis == DecisionBasis.Commanded) return null;
        lock (_stateLock)
        {
            if (req.Basis == DecisionBasis.PeerDead && _obs.PeerAlive)
                return "对端心跳已恢复，取消本次升主（尚未翻转角色，无副作用），回到判定";
            if (req.Basis == DecisionBasis.DualStandby && (!_obs.PeerAlive || _obs.LastPeerRole != NodeRole.Standby))
                return "对端状态已变（不再是双备），取消本次升主，回到判定";
        }
        return null;
    }

    /// <summary>升主的共同后半段：数据升主 → 绑定 VIP → 角色翻转 → 并行启动受控服务。</summary>
    private async Task<string?> FinishPromotionAsync(TransitionContext ctx, Stopwatch sw, int firstStep)
    {
        var req = ctx.Request;
        ctx.Advance(firstStep);
        await _providerHost.PromoteAllAsync().ConfigureAwait(false);
        StartProvidersInBackground(NodeRole.Primary, req.Reason);
        ctx.Advance(firstStep + 1);
        // 绑定前做冲突探测（Force 越过）；失败 → Degraded + 告警，不回滚角色
        await BindVipAsync(req.Force || req.Kind == TransitionKind.Reclaim);
        var epoch = NextPromotionEpoch();
        ctx.Advance(firstStep + 2, epoch);
        FlipRole(NodeRole.Primary, epoch, req.Reason);
        ctx.Advance(firstStep + 3);
        await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);

        var exempt = TimeSpan.FromMilliseconds(Math.Max(50, _cfg.Heartbeat.IntervalMs) * RolePlanner.PromoteExemptBeats);
        lock (_stateLock)
        {
            // 刚升主后的豁免期：不把对端过时的主节点心跳当成双主冲突
            _obs.PromoteExemptUntilUtc = DateTime.UtcNow + exempt;
            _obs.TakeoverBlockedReason = null;
            if (req.Force) _obs.ManualOverrideActive = true; // 人工强制接管：对端心跳再次出现前不再自动隔离自停
        }
        ClearRelinquishOnHealthyTerm();

        sw.Stop();
        SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {req.Reason}（耗时 {sw.ElapsedMilliseconds}ms）");
        _log.Info($"▶ 故障切换完成，总耗时 {sw.ElapsedMilliseconds}ms");
        await AnnouncePromotionAsync(req).ConfigureAwait(false);
        return null;
    }

    /// <summary>让位在效的节点升入健康任期（网卡无故障）时清除让位标记，恢复自动回切资格。</summary>
    private void ClearRelinquishOnHealthyTerm()
    {
        bool active;
        lock (_stateLock) active = _obs.RelinquishActive;
        if (!active) return;
        var nicErr = _nicErrorProbeOverride is { } probe ? probe() : (_vipHeldCache ? _vip?.HoldingAdapterError() : null) ?? LocalAdapterError();
        if (nicErr is not null) return;
        lock (_stateLock)
        {
            _obs.RelinquishActive = false;
            _obs.RelinquishFaultPresent = false;
        }
        _log.Info("活动网卡健康，恢复自动回切资格");
    }

    // ---------------- 降备 ----------------

    /// <summary>
    /// 降备（DESIGN §4.2）：冻结写入 → 并行停受控服务 → 解绑 VIP → 角色置备（代次 +1 并先持久化）→ Provider 降级。
    /// 解绑 VIP 排在 Provider 降级之前：让位类降备的服务中断窗口由它决定。
    /// </summary>
    private Task<string?> DemoteAsync(TransitionContext ctx) => DemoteCoreAsync(ctx);

    private async Task<string?> DemoteCoreAsync(TransitionContext ctx, bool fromIsolation = false)
    {
        var req = ctx.Request;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        if (req.ReasonKind == FailoverReason.DualPrimaryResolution)
        {
            _log.Warn($"双主冲突仲裁: {req.Reason}");
            _hooks?.Fire(_cfg.EventHooks, EventTriggers.DualPrimaryLose, _cfg.Self.Name, RoleName(NodeRole.Primary), req.Reason);
        }
        ctx.DeclareSteps("冻结写入", "停止受控服务", "解绑虚拟 IP", "角色生效", "数据降级");
        bool wasPrimary;
        long selfEpoch;
        lock (_stateLock)
        {
            wasPrimary = _role == NodeRole.Primary;
            selfEpoch = _epoch;
        }
        ctx.Advance(1);
        if (wasPrimary && ExHost is { } freezeHost)
        {
            var frozenFailed = await freezeHost.FreezeAllAsync(ctx.Token).ConfigureAwait(false);
            if (frozenFailed.Count > 0) _log.Warn($"降备前冻结写入失败（{string.Join("、", frozenFailed)}）：继续降备");
        }
        ctx.Advance(2);
        await StopGuardedServicesAsync(ctx.Token).ConfigureAwait(false);
        ctx.Advance(3);
        await UnbindVipAsync().ConfigureAwait(false);
        ctx.Advance(4, selfEpoch + 1);
        FlipRole(NodeRole.Standby, selfEpoch + 1, req.Reason);
        ctx.Advance(5);
        await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress).ConfigureAwait(false);
        if (wasPrimary && ExHost is { } unfreezeHost)
            await unfreezeHost.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_stateLock) _obs.Isolated = false;
        await AnnounceDemotionAsync(req).ConfigureAwait(false);
        return null;
    }

    // ---------------- 让位（网卡故障 / 受控服务反复故障） ----------------

    private async Task<string?> RelinquishAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        if (req.RelinquishForNic && !string.IsNullOrWhiteSpace(_cfg.Vip.FailoverAdapterName) && _vip is not null)
        {
            ctx.DeclareSteps("迁移备用网卡");
            ctx.Advance(1);
            var migErr = await _vip.MigrateToFailoverAdapterAsync().ConfigureAwait(false);
            if (migErr is null)
            {
                // 迁移成功：服务不中断，检测状态复位，角色不变
                lock (_stateLock)
                {
                    _obs.NicErrorSinceUtc = null;
                    _obs.NicError = null;
                }
                _log.Warn($"活动网卡故障：VIP 已迁移到备用网卡 {_cfg.Vip.FailoverAdapterName}，服务不中断");
                return null;
            }
            _log.Warn($"VIP 迁移备用网卡失败: {migErr}，转入让位切换");
        }
        _log.Error($"{req.Reason}：释放 VIP 并让位，等待对端接管");
        var now = DateTime.UtcNow;
        lock (_stateLock)
        {
            // 先置抑制再降备：降备完成的下一拍判定器不会立刻把本机重新升回去
            _obs.RelinquishUntilUtc = now.AddSeconds(RolePlanner.RelinquishSuppressSec);
            _obs.RelinquishActive = true;
            _obs.RelinquishIsNic = req.RelinquishForNic;
            _obs.RelinquishReason = req.Reason;
            _obs.RelinquishHealthySinceUtc = null;
            if (!req.RelinquishForNic)
            {
                _obs.AppFailureRelinquishPending = false;
                _appRestartEvents.Clear();
            }
        }
        return await DemoteCoreAsync(ctx).ConfigureAwait(false);
    }

    // ---------------- 隔离自停 / 恢复 ----------------

    /// <summary>隔离自停（DESIGN §4.4）：冻结写入 → 停受控服务 → 解绑 VIP；角色不变，健康置 Degraded。</summary>
    private async Task<string?> IsolateAsync(TransitionContext ctx)
    {
        ctx.DeclareSteps("冻结写入", "停止受控服务", "解绑虚拟 IP");
        ctx.Advance(1);
        if (ExHost is { } freezeHost)
        {
            var frozenFailed = await freezeHost.FreezeAllAsync(ctx.Token).ConfigureAwait(false);
            if (frozenFailed.Count > 0) _log.Warn($"隔离自停前冻结写入失败（{string.Join("、", frozenFailed)}）：继续停服务");
        }
        ctx.Advance(2);
        await StopGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
        ctx.Advance(3);
        await UnbindVipAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            _obs.Isolated = true;
            _obs.IsolationRecoveryOkCount = 0;
            _health = NodeHealth.Degraded;
        }
        _log.Error("隔离检测：对端与见证均不可达——本机可能已被隔离（对端或正接管），为防脑裂已停止受控服务并释放虚拟 IP（宁停不脑裂）。"
            + "建议操作：检查本机网卡 / 交换机与到见证的链路；若确认对端未接管且需要本机继续服务，使用「强制接管」恢复");
        _hooks?.Fire(_cfg.EventHooks, EventTriggers.IsolationStop, _cfg.Self.Name, RoleName(NodeRole.Primary),
            "对端与见证均不可达，已停止服务并释放 VIP");
        return null;
    }

    /// <summary>隔离解除且对端不是主：数据升主 → 绑 VIP → 起服务（恢复前已连续多窗确认）。</summary>
    private async Task<string?> RecoverAsync(TransitionContext ctx)
    {
        ctx.DeclareSteps("数据升主", "绑定虚拟 IP", "启动受控服务", "解除冻结");
        var cause = ctx.Request.Reason;
        lock (_stateLock)
        {
            _obs.Isolated = false;
            _obs.IsolationRecoveryOkCount = 0;
        }
        _log.Warn($"隔离解除（连续 {RolePlanner.IsolationRecoveryConfirm} 窗确认对端在线/见证可达）");
        ctx.Advance(1);
        await _providerHost.PromoteAllAsync().ConfigureAwait(false);
        ctx.Advance(2);
        var bindErr = await BindVipAsync(force: false).ConfigureAwait(false);
        if (bindErr is not null) _log.Error($"隔离恢复回绑 VIP 失败: {bindErr}");
        ctx.Advance(3);
        _log.Warn($"恢复受控服务并回绑 VIP（{cause}）");
        await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
        ctx.Advance(4);
        if (ExHost is { } unfreezeHost) await unfreezeHost.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_stateLock) _health = NodeHealth.Online; // 交由周期健康评估后续校正
        _hooks?.Fire(_cfg.EventHooks, EventTriggers.IsolationRecovery,
            _cfg.Self.Name, RoleName(_role), $"隔离解除（{cause}），已恢复服务并回绑 VIP");
        return null;
    }

    // ---------------- 计划内切换 ----------------

    private void BeginSession(TransitionKind kind, string sessionId)
    {
        lock (_stateLock)
        {
            _obs.InSession = true;
            _activeSessionTransition = $"{kind}:{sessionId}";
        }
    }

    private void EndSession()
    {
        lock (_stateLock)
        {
            _obs.InSession = false;
            _activeSessionTransition = null;
        }
    }

    /// <summary>计划内切换——主机侧（DESIGN §4.3）：静默 → 排空 → 【不可逆点】释放 VIP 并降备 → 对端升主 → 本机数据降级。
    /// 两种发起方向共用：本机发起时自己叫对端升主并对失败负责（收回主角色）；对端发起时到达不可逆点即通知请求方。</summary>
    private async Task<string?> SwitchoverOutAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var reason = req.Reason;
        var session = req.SessionId ?? Guid.NewGuid().ToString("N");
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        BeginSession(TransitionKind.SwitchoverOut, session);
        ctx.DeclareSteps("冻结写入", "停止受控服务", "排空数据", "解绑虚拟 IP", "角色生效", "对端升主确认", "数据降级");
        try
        {
            ctx.Advance(1);
            var ex = ExHost;
            if (ex is null)
            {
                _log.Warn("宿主不支持计划内切换的静默与排空：本次切换按「无需静默」处理，不保证切换窗口内的最后一批变更已送达对端");
            }
            else
            {
                var frozenFailed = await ex.FreezeAllAsync(ctx.Token).ConfigureAwait(false);
                if (frozenFailed.Count > 0)
                {
                    await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                    return $"冻结写入失败（{string.Join("、", frozenFailed)}），已取消本次切换（服务未受影响）";
                }
            }
            ctx.Advance(2);
            await StopGuardedServicesAsync(ctx.Token).ConfigureAwait(false);
            if (ctx.Stopping) return "引擎已停止，切换中止";

            ctx.Advance(3);
            var notDrained = await DrainForSwitchoverAsync(ctx).ConfigureAwait(false);
            if (ctx.Stopping) return "引擎已停止，切换中止";
            if (notDrained.Count > 0)
            {
                // 不可逆点之前失败：解除冻结、重启受控服务，VIP 从未解绑——服务连续，RPO=0 优先
                var detail = string.Join("、", notDrained);
                ctx.Note("Rollback", "计划内切换：排空未完成，正在恢复本机服务");
                await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
                if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                _log.Warn($"排空未完成，取消本机降级并恢复服务（RPO=0 优先，服务连续）：{detail}");
                return $"数据未能排空到对端（{detail}），已取消本机降级";
            }

            // 【不可逆点】从此不再响应停止取消：变更必须做完
            ctx.Advance(4);
            await UnbindVipAsync().ConfigureAwait(false);
            ctx.Advance(5);
            FlipRole(NodeRole.Standby, NextDemotionEpoch(), reason);
            req.Irreversible?.TrySetResult(true);

            if (req.RequestPeerFirst)
            {
                // 对端发起：本机只负责让出；之后由判定器盯 T2（对端未在期限内升主则收回）
                ctx.Advance(7);
                await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress).ConfigureAwait(false);
                if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _obs.Handoff = new SwitchoverHandoff
                    {
                        SessionId = session,
                        DeadlineUtc = DateTime.UtcNow.AddSeconds(RolePlanner.HandoffPromoteWaitSec),
                        PeerName = _cfg.Peer.Name,
                    };
                }
                EndSession();
                await AnnounceDemotionAsync(req).ConfigureAwait(false);
                return null;
            }

            ctx.Advance(6);
            var peerErr = await RequestPeerPromoteAsync(session).ConfigureAwait(false);
            if (peerErr is not null)
            {
                var promoteObserved = await WaitForPeerPrimaryAsync(
                    TimeSpan.FromMilliseconds(Math.Max(5_000, _cfg.Heartbeat.IntervalMs * 3 + 2_000))).ConfigureAwait(false);
                if (!promoteObserved)
                {
                    // 对端没升起来（或其心跳仍是备）：集群此刻无主——收回主角色，服务恢复
                    ctx.Note("Reclaim", "计划内切换：对端升主失败，正在收回主角色");
                    await _providerHost.PromoteAllAsync().ConfigureAwait(false);
                    await BindVipAsync(force: true).ConfigureAwait(false);
                    await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
                    if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                    FlipRole(NodeRole.Primary, NextPromotionEpoch(), "收回主角色（对端升主失败）");
                    EndSession();
                    _log.Error($"对端升主失败: {peerErr}，取消本机降级并收回主角色（Reclaim）");
                    return $"对端升主失败: {peerErr}，已取消本机降级并收回主角色";
                }
                _log.Warn($"对端升主指令未确认（{peerErr}），但已观测到对端的主节点心跳：按切换完成处理");
            }

            ctx.Advance(7);
            await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress).ConfigureAwait(false);
            if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
            _log.Info($"{reason}：对端已升主并确认（会话 {session}），本机以备节点运行");
            EndSession();
            await AnnounceDemotionAsync(req).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (ctx.Stopping)
        {
            return "引擎已停止，切换中止";
        }
        finally
        {
            EndSession();
        }
    }

    private long NextDemotionEpoch()
    {
        lock (_stateLock) return _epoch + 1;
    }

    private async Task<IReadOnlyList<string>> DrainForSwitchoverAsync(TransitionContext ctx)
    {
        var budget = ctx.Request.CatchUpBudget ?? SwitchoverDrainBudget;
        if (ExHost is not { } ex) return Array.Empty<string>();
        try { return await ex.DrainAllAsync(budget, ctx.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ctx.Stopping) { return Array.Empty<string>(); }
    }

    private async Task<string?> RequestPeerPromoteAsync(string session)
    {
        // 优先走带会话 id 的新通道；旧接线 / 测试直连回调只有不带会话的通道时退回使用
        try
        {
            if (_peerPromote is not null)
                return await _peerPromote(_cfg.Peer.PeerAddress, session, (int)PeerCommandTimeout.TotalMilliseconds).ConfigureAwait(false);
            if (_peerTakeover is not null)
                return await _peerTakeover(_cfg.Peer.PeerAddress, (int)PeerCommandTimeout.TotalMilliseconds).ConfigureAwait(false);
            return "对端升主命令通道不可用";
        }
        catch (Exception ex)
        {
            return $"对端升主命令异常: {ex.Message}";
        }
    }

    /// <summary>观测窗：对端是否已以主节点心跳出现。</summary>
    private async Task<bool> WaitForPeerPrimaryAsync(TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            lock (_stateLock)
            {
                if (_obs.PeerAlive && _obs.LastPeerRole == NodeRole.Primary) return true;
            }
            await Task.Delay(200).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// 计划内切换——备机侧：对端已让出主角色（或在观测窗内确认已降备）之后，做最后一次追平确认，再带守卫升主。
    /// 最终追平失败而对端已让出：集群此刻无主，按可用性优先升主并告警。
    /// </summary>
    private async Task<string?> SwitchoverInAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        // 自动回切前的偏差校验：被动侧有本机没有的多余 / 更新文件时阻断，
        // 让在任主继续服务；人工接管不走这一步（操作者自己裁决）
        if (req.Basis == DecisionBasis.AutoFailback && _cfg.Failback.VerifyBeforeSwitch)
        {
            var dvErr = await CheckSwitchDivergenceAsync("自动回切").ConfigureAwait(false);
            if (dvErr is not null)
            {
                _log.Error($"自动回切被偏差校验阻断: {dvErr}（保持当前主继续服务，差异消除后自动放行）");
                lock (_stateLock)
                {
                    _obs.LastFailbackError = $"偏差校验阻断：{dvErr}";
                    _obs.LastFailbackErrorUtc = DateTime.UtcNow;
                    _obs.GateSinceUtc = null; // 重新计时（差异消除需至少一个比对周期）
                }
                return dvErr;
            }
        }
        BeginSession(TransitionKind.SwitchoverIn, req.SessionId ?? Guid.NewGuid().ToString("N"));
        try
        {
            ctx.DeclareSteps("确认追平", "校验升主守卫", "数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务");
            ctx.Advance(1);
            var budget = req.CatchUpBudget ?? SwitchoverCatchUpBudget;
            IReadOnlyList<string> notCaughtUp = ExHost is { } ex
                ? await ex.CatchUpAllForSwitchoverAsync(budget, ctx.Token).ConfigureAwait(false)
                : await _providerHost.CatchUpAllAsync(budget).ConfigureAwait(false);
            if (notCaughtUp.Count > 0)
            {
                _log.Warn($"对端已让出主角色，但以下任务未能在预算内追平（{string.Join("、", notCaughtUp)}）："
                    + "集群此刻无主，按可用性优先升主（切换窗口内的最后一批变更可能未送达，请事后校验）");
            }
            ctx.Advance(2);
            var blocked = await TakeoverGuardsAsync(ctx).ConfigureAwait(false);
            if (blocked is not null)
            {
                // 本机升不起来：对端（已让出）会在 T2 后收回主角色，服务由它恢复
                _log.Error($"计划内切换：本机升主被阻断（{blocked}）——对端将在 {RolePlanner.HandoffPromoteWaitSec}s 后收回主角色");
                return blocked;
            }
            var sw = Stopwatch.StartNew();
            return await FinishPromotionAsync(ctx, sw, 3).ConfigureAwait(false);
        }
        finally
        {
            EndSession();
        }
    }
}
