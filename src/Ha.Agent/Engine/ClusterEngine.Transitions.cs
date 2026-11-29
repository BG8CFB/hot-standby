using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 角色变更的过程本体——只由 <see cref="TransitionExecutor"/> 在它的串行线程上调用，是全引擎唯一改写角色的地方。
/// 每个过程：申报步骤（同时写切换日志与快照进度）→ 按 DESIGN §4 的顺序执行 → 返回 null（成功）或中文原因。
/// 不可逆点之前失败：把系统带回原状再返回原因；不可逆点之后：做完为止，只响应「收回主角色」这类既定补救。
/// 停止（含热重载）通过取消令牌打断可中断的等待；不可逆点之前被取消时不做回滚副作用（停止流程会统一收尾）。
/// 安全动作的打断（<see cref="TransitionContext.Preempted"/>）只落在没有回滚副作用的变更上。
/// </summary>
public sealed partial class ClusterEngine
{
    private DateTime _lastLagUnknownWarnUtc = DateTime.MinValue;
    /// <summary>数据升主失败的任务尚未被下一次成功的升 / 降了结：健康评估据此保持 Degraded。</summary>
    private bool _promoteFailed;

    private ISyncProviderHostEx? ExHost => _providerHost as ISyncProviderHostEx;

    /// <summary>
    /// 成为某角色后构建 Provider 运行时（断链修复：否则同步任务永不启动）。
    /// 后台执行：大库 InitialSync 可达小时级，绝不阻塞执行器——执行器被占住会让安全动作（隔离自停、双主收敛）排队。
    /// 同一引擎实例只构建一次；之后的角色变化由 PromoteAll / DemoteAll 以新角色重启各任务。
    /// 协商落定后不论主备都构建：备机零运行时就不接收复制，接管守卫也会因「从未构建」永久阻断。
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

    /// <summary>变更结束：成功清掉上一次的错误，失败把它透出到快照；未预期异常立即把节点置 Degraded（不等周期评估）。
    /// 升主过程里「某任务数据升主失败」在变更成功结束之后仍然成立（见 <see cref="NotePromoteFailures"/>），不被成功清掉，
    /// 也不被变更收尾的错误文本覆盖——它描述的是节点当前的真实缺陷，比「已收回主角色」这类过程结论更重要。
    /// 「受控服务没能停下来」同理（见 <see cref="MarkServicesStopPending"/>）：服务实际还在跑，这个描述在
    /// 下一次状态变化（重试停妥 / 角色变更把服务重新拉起）之前都成立。</summary>
    private void OnTransitionCompleted(TransitionCompletedEventArgs e)
    {
        lock (_stateLock)
        {
            if (!_promoteFailed && !_servicesStopPending) _transitionError = e.Error;
            if (e.Unexpected)
            {
                _transitionFaulted = true;
                _health = NodeHealth.Degraded;
            }
            else if (e.Error is null) _transitionFaulted = false;
        }
        if (!e.Request.Resumed || e.Request.Kind != TransitionKind.ApplyConfig) return;
        var result = new ConfigSaveResultDto { ConfigRevision = e.Request.Config?.ConfigRevision ?? 0 };
        if (e.Error is not null) result.Errors.Add(new FieldErrorDto("", e.Error));
        else result.ProvidersReloadedOnly = e.Request.Plan?.Tier == ConfigReloadTier.JobsOnly;
        LastConfigApply = result;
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
        TransitionKind.SyncControl => SyncControlTransitionAsync(ctx),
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
    /// 心跳里的「代次下限」只在这项落盘成功时才抬高：声称一个没写进去的代次，对端据它抬升的代次在重启后就丢了。
    /// </summary>
    private void FlipRole(NodeRole to, long epoch, string reason)
    {
        NodeRole from;
        lock (_stateLock) from = _role;
        EnsureRoleTransition(from, to, reason);
        Volatile.Write(ref _rolePersistFailed, 0);
        NodeStateStore.SetLastRole(to == NodeRole.Primary ? "Primary" : "Standby", epoch);
        if (Volatile.Read(ref _rolePersistFailed) == 0) _epochFloorPersisted = epoch;
        else _log.Error($"节点角色代次 {epoch} 未能写入节点状态文件：心跳携带的代次下限停留在 {_epochFloorPersisted}——"
            + "请检查配置目录所在磁盘的空间与权限");
        _log.Info(to == NodeRole.Primary
            ? $"◆ 成为主节点（{reason}）epoch={epoch}"
            : $"◇ 成为备节点（{reason}）epoch={epoch}");
        lock (_stateLock)
        {
            _epoch = epoch;
            _role = to;
        }
    }

    /// <summary>心跳回调里只置了标志的代次对齐在这里落盘：状态文件损坏后对齐到对端下限，本机不至于在仲裁里永远劣势。</summary>
    private void PersistAlignedEpoch()
    {
        NodeRole role;
        long epoch;
        lock (_stateLock)
        {
            role = _role;
            epoch = _epoch;
            _nodeStateCorrupt = false;
        }
        NodeStateStore.SetLastRole(role == NodeRole.Standby ? "Standby" : "Unknown", epoch);
        _log.Warn($"节点状态曾损坏，本机代次已对齐到对端下限 {epoch}");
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
            if (failure.Service is not null && !ServiceGuard.IsServiceNotFound(failure.Error))
                _log.Warn($"受控服务 [{svc}]: {failure.Error}");
            else if (failure.Service is not null)
                _log.Warn($"受控服务 [{svc}] 不存在：按无此服务可起处理（请检查 GuardedServices 配置）");
            else _log.Info($"受控服务 [{svc}] 已运行");
        }
        if (errors.All(e => ServiceGuard.IsServiceNotFound(e.Error)))
            ClearServicesStopPending("受控服务已重新启动");
    }

    /// <summary>停止受控服务（全部，或只停指定的）。返回没停下来的服务；空=全部停止。
    /// 名单里不存在的服务（SCM 1060，配置笔误）按「无此服务可停」处理：WARN 后跳过，不算停服失败——
    /// 否则一个拼写错误会让全部计划内切换与隔离自停永久失败。</summary>
    private async Task<IReadOnlyList<(string Service, string Error)>> StopGuardedServicesAsync(CancellationToken ct, IReadOnlyList<string>? only = null)
    {
        var services = only ?? _cfg.GuardedServices ?? new List<string>();
        if (services.Count == 0) return Array.Empty<(string, string)>();
        var errors = await (_serviceController ?? ServiceGuardController.Instance)
            .EnsureAllStoppedAsync(services, ServiceGuard.RoleChangeBudget, ct).ConfigureAwait(false);
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var svc = services[i];
            var failure = errors.FirstOrDefault(e => string.Equals(e.Service, svc, StringComparison.OrdinalIgnoreCase));
            if (failure.Service is null) _log.Info($"受控服务 [{svc}] 已停止");
            else if (ServiceGuard.IsServiceNotFound(failure.Error))
                _log.Warn($"受控服务 [{svc}] 不存在：按无此服务可停处理（请检查 GuardedServices 配置）");
            else _log.Warn($"受控服务 [{svc}]: {failure.Error}");
        }
        return errors.Where(e => !ServiceGuard.IsServiceNotFound(e.Error)).ToList();
    }

    private static string DescribeStopFailures(IReadOnlyList<(string Service, string Error)> failures) =>
        string.Join("；", failures.Select(f => $"[{f.Service}] {f.Error}"));

    /// <summary>受控服务没停下来：节点置 Degraded，备机 / 隔离态下每 30s 重试停止，直到停妥。
    /// 同一应用两台同跑是分叉的源头，不能只记一行告警。</summary>
    private void MarkServicesStopPending(IReadOnlyList<(string Service, string Error)> failures)
    {
        var text = $"受控服务没能停下来：{DescribeStopFailures(failures)}";
        _log.Error($"{text}——节点置 Degraded，每 30s 重试停止直到停妥");
        lock (_stateLock)
        {
            _servicesStopPending = true;
            _servicesStopPendingText = text;
            foreach (var f in failures)
                if (!_servicesStopPendingNames.Contains(f.Service, StringComparer.OrdinalIgnoreCase)) _servicesStopPendingNames.Add(f.Service);
            _health = NodeHealth.Degraded;
            _transitionError = text;
        }
    }

    /// <summary>停服未妥的标记解除（周期重试停妥、或角色变更把服务全部重新拉起）：标记、名单与它留在
    /// 快照里的 TransitionError 一并清掉——状态描述要与实际一致，健康评估随后自然摘掉 Degraded。</summary>
    private void ClearServicesStopPending(string reason)
    {
        lock (_stateLock)
        {
            if (!_servicesStopPending) return;
            _servicesStopPending = false;
            _servicesStopPendingNames.Clear();
            // 只清停服未妥写下的那条：期间若发生了别的失败（数据升主失败等），它的归因不属于本标记
            if (_transitionError is not null && _transitionError == _servicesStopPendingText) _transitionError = null;
            _servicesStopPendingText = null;
        }
        _log.Info($"{reason}：停服未妥标记已解除");
    }

    /// <summary>数据升主失败的任务：进快照、健康评估与事件日志，不再只是一行日志。</summary>
    private void NotePromoteFailures(IReadOnlyList<string> failed)
    {
        var detail = string.Join("、", failed);
        _log.Error($"以下任务数据升主失败，节点以 Degraded 运行（该任务可能不可写或同步方向未翻转）: {detail}");
        lock (_stateLock)
        {
            _promoteFailed = true;
            _transitionError = $"数据升主失败：{detail}";
            _health = NodeHealth.Degraded;
        }
    }

    /// <summary>数据升主全部成功、或节点已不再以主节点运行：升主失败标记与它留在快照里的原因一并清除。</summary>
    private void ClearPromoteFailures()
    {
        lock (_stateLock)
        {
            if (!_promoteFailed) return;
            _promoteFailed = false;
            _transitionError = null;
        }
    }

    private static string PromotionDoneText(TransitionRequest req) => req.Kind switch
    {
        TransitionKind.Reclaim => "收回主角色完成",
        _ when req.Basis == DecisionBasis.AutoFailback => "自动回切完成",
        TransitionKind.SwitchoverIn => "计划内切换完成（本机已升主）",
        _ when req.Basis == DecisionBasis.DualStandby => "双备收敛升主完成",
        _ when req.ReasonKind == FailoverReason.StartupNegotiation => "启动协商当选完成",
        _ => "故障切换完成",
    };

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
            if (_providerHost is ISyncProviderHostEx ex)
            {
                // 滞后探测与最终追平同一份预算：Provider 卡死（连接挂起、监控循环死锁）不能把接管守卫无限
                // 占住——预算内没有结论就按「检测不可用且不可放行」阻断（与检测异常同一口径，宁可不切）
                var lagBudget = EffectiveCatchUpBudget;
                var lagTask = ex.GetReplicaLagsAsync(ctx.Token);
                if (await Task.WhenAny(lagTask, Task.Delay(lagBudget, ctx.Token)).ConfigureAwait(false) != lagTask)
                    lags = new[] { new ReplicaLagState("滞后检测", true, null, $"滞后检测在 {lagBudget.TotalSeconds:0}s 预算内未返回（Provider 可能挂死）") };
                else lags = await lagTask.ConfigureAwait(false);
            }
            else
            {
                lags = _providerHost.GetReplicaLags();
            }
        }
        catch (OperationCanceledException) when (ctx.Stopping || ctx.Preempted)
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

    /// <summary>自动接管 / 双备收敛被守卫阻断后的重试节流：30s 后再试，30s 限频记一次 Error（不刷屏）。</summary>
    private void DeferTakeoverRetry(string reason)
    {
        var now = NowUtc;
        bool logNow;
        lock (_stateLock)
        {
            _obs.NextTakeoverAttemptUtc = now.AddSeconds(RolePlanner.TakeoverBlockedRetrySec);
            logNow = now - _obs.LastTakeoverBlockedLogUtc >= TimeSpan.FromSeconds(RolePlanner.TakeoverBlockedRetrySec);
            if (logNow) _obs.LastTakeoverBlockedLogUtc = now;
        }
        if (logNow) _log.Error($"自动升主暂缓（{RolePlanner.TakeoverBlockedRetrySec}s 后重检）: {reason}");
    }

    // ---------------- 对端是否占着主角色（互锁复核） ----------------

    /// <summary>
    /// 对端此刻是否占着主角色：以主节点身份发心跳，或正处于指定种类的切换会话。只认新鲜样本（一个心跳新鲜度窗口内）。
    /// 返回 null=对端不占主（是备节点 / 不可达 / 没有新鲜样本）；否则为原因。收回主角色、隔离恢复、升主之前都复核它：
    /// 决策到执行之间对端可能已经升主，或正走在升主的路上。
    /// </summary>
    internal string? PeerOccupiesPrimary(TransitionKind sessionKind, string? sessionId = null) =>
        PeerOccupiesPrimary(sessionKind, sessionId, out _);

    /// <summary>
    /// 同上，并区分「null 的原因」：peerDead=true 表示返回 null 是因为对端已判死（心跳收不到、样本必然不新鲜）——
    /// 对端占不占主不可知，调用方（收回 / 恢复 / 升主）须转由接管仲裁裁决，而不是把 null 当「对端不占主」放行；
    /// peerDead=false 的 null 才是「对端在线且不是主 / 不在会话」的可信结论（长心跳间隔下样本短暂过旧同样落这里，
    /// 但在线本身排除了「对端已持主却无人知晓」的脑裂面）。
    /// </summary>
    internal string? PeerOccupiesPrimary(TransitionKind sessionKind, string? sessionId, out bool peerDead)
    {
        lock (_stateLock)
        {
            peerDead = !_obs.PeerAlive;
            if (!_obs.PeerSampleFresh(NowUtc)) return null;
            if (_obs.LastPeerRole == NodeRole.Primary) return $"对端 {_cfg.Peer.Name} 正以主节点身份运行";
            if (RolePlanner.PeerInSession(_obs.LastPeerTransition, sessionKind, sessionId)
                && !SessionExemptExceededLocked()) // 对端挂死在会话里超过绝对上限：会话不再构成「它占着主」的证据
                return $"对端 {_cfg.Peer.Name} 正在{TransitionRequest.ActionName(sessionKind)}会话内";
            return null;
        }
    }

    /// <summary>本机交接等待的会话豁免是否已过绝对上限（与 <see cref="RolePlanner.SessionExemptExceeded"/> 同一口径，
    /// 供锁内的互锁复核直接读观测字段）。本机没有交接等待（Handoff 为空）时永不超限——此时对端会话互锁维持原语义。</summary>
    private bool SessionExemptExceededLocked()
    {
        var handoff = _obs.Handoff;
        if (handoff is null) return false;
        return NowUtc - handoff.StartedUtc >= RolePlanner.HandoffSessionExemptCap(EffectiveCatchUpBudget, _cfg.Heartbeat.IntervalMs);
    }

    /// <summary>
    /// 接管仲裁复核（升主 / 收回主角色前的第二道，判定与执行之间前提可能已变）：对端在线返回 null（无须仲裁）；
    /// 对端判死且仲裁成立返回 null；否则返回「暂不升主 / 收回」的原因（探测中 / 确认未满 / 对端仍可达）。
    /// </summary>
    private string? TakeoverArbitrationBlocked()
    {
        ObservationView view;
        lock (_stateLock) view = BuildViewLocked(NowUtc, _jobStatusCache);
        if (!view.PeerDead) return null;
        var verdict = RolePlanner.EvaluateTakeoverArbitration(view);
        return verdict.Granted ? null : verdict.BlockedReason;
    }

    /// <summary>
    /// 计划内切换升主前的互锁：只信「让出被确认之后至少一个心跳间隔」采到的对端样本——让出之前采的样本还带着主节点身份。
    /// 样本说对端是备节点 → 放行；样本仍说对端是主节点 → 不升主。
    /// 对端已判死 → 放行前先过接管仲裁：心跳单向丢失（对端主机活着、甚至已升主）时升主即双主；仲裁不成立在预算内
    /// 周期复查（探测中 / 确认未满是暂态），预算耗尽仍不成立才取消。
    /// 等不到可信样本（对端既不判死也不再发心跳）→ 不升主。返回 null=放行。
    /// 预算与判定侧交接时限（T2）同源再加两个心跳间隔（可信样本的到达余量），只在上限 5 分钟处封顶——
    /// 旧的 60s 封顶在心跳间隔 &gt;30s 的合法配置下会让「等可信样本」必然赶不上预算，协调式接管确定性失败。
    /// </summary>
    internal async Task<string?> WaitForPeerReleaseAsync(DateTime sinceUtc, CancellationToken ct)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, _cfg.Heartbeat.IntervalMs));
        var trustAfter = sinceUtc + interval;
        var budget = RolePlanner.HandoffWait(EffectiveCatchUpBudget, _cfg.Heartbeat.IntervalMs) + interval + interval;
        if (budget < TimeSpan.FromSeconds(60)) budget = TimeSpan.FromSeconds(60);
        if (budget > TimeSpan.FromMinutes(5)) budget = TimeSpan.FromMinutes(5);
        var deadline = NowUtc + budget;
        while (true)
        {
            bool peerAlive;
            lock (_stateLock)
            {
                peerAlive = _obs.PeerAlive;
                if (peerAlive && _obs.PeerLastSeenUtc >= trustAfter)
                {
                    return _obs.LastPeerRole == NodeRole.Primary
                        ? $"对端 {_cfg.Peer.Name} 仍以主节点身份运行（让出未发生或已回滚），取消升主"
                        : null;
                }
            }
            if (!peerAlive)
            {
                var blocked = TakeoverArbitrationBlocked();
                if (blocked is not null)
                {
                    if (NowUtc >= deadline)
                        return $"对端 {_cfg.Peer.Name} 心跳丢失且接管仲裁不成立（{blocked}），取消升主";
                    try { await Task.Delay(200, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return "引擎已停止，升主未执行"; }
                    continue;
                }
                return null; // 对端判死且仲裁成立（主机确认不可达）：无竞写面，放行
            }
            if (NowUtc >= deadline)
                return $"无法确认对端 {_cfg.Peer.Name} 是否已让出主角色（{(int)budget.TotalSeconds}s 内没有新的心跳），取消升主";
            try { await Task.Delay(200, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return "引擎已停止，升主未执行"; }
        }
    }

    // ---------------- 升主（非计划接管 / 收回主角色） ----------------

    private async Task<string?> PromoteAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var reclaim = req.Kind == TransitionKind.Reclaim;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        var sw = Stopwatch.StartNew();
        var firstStep = 3;
        // 交接等待不在升主入口清除，而是等升主真正走到角色翻转（FinishPromotionAsync）再了结：
        // 收回被互锁 / 仲裁拒绝而失败结束时 Handoff 必须保留——判定器的 H 规则据此在下一拍重提，
        // 入口先清会让「对端在会话内」的一次拒绝变成永久放弃（集群停在无主）
        if (reclaim)
        {
            ctx.DeclareSteps("数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务", "解除冻结");
            // 互锁：决策到执行之间对端可能已经升主、或正走在升主的路上——那就把主角色留给它，本次不收回
            var peerBusy = PeerOccupiesPrimary(TransitionKind.SwitchoverIn);
            if (peerBusy is not null)
            {
                _log.Warn($"暂不收回主角色：{peerBusy}");
                return $"暂不收回主角色：{peerBusy}";
            }
            // 对端判死时收回 = 强绑 VIP，与接管同属脑裂面（心跳可能只是单向丢失）：仲裁不成立则不收回。
            // 变更以失败结束即可——判定器的 H 规则下一拍会按最新仲裁结论重提（周期复查）
            var arbitrationBlocked = TakeoverArbitrationBlocked();
            if (arbitrationBlocked is not null)
            {
                _log.Error($"暂不收回主角色：对端 {_cfg.Peer.Name} 心跳丢失但仍可达（{arbitrationBlocked}）——防脑裂，仲裁成立后自动收回");
                SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 暂不收回主角色：{arbitrationBlocked}");
                return $"暂不收回主角色：对端 {_cfg.Peer.Name} 心跳丢失但仍可达（{arbitrationBlocked}）";
            }
            firstStep = 1;
        }
        else
        {
            ctx.DeclareSteps("校验接管守卫", "追平数据", "数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务");
            ctx.Advance(1);
            // 只有接管才等任务运行时构建：协商当选与收回主角色不依赖它（此刻没有「在任主」的副本可比对）。
            // 从未触发过构建（不该发生）就先以备角色补建：没有运行时守卫必然阻断，干等 10s 也不会有结果
            if (!req.SkipGuards)
            {
                lock (_stateLock)
                {
                    if (!_providersBuilt) StartProvidersInBackground(NodeRole.Standby, "接管前补建");
                }
                if (!_providerHost.IsBuilt)
                {
                    _log.Info("等待同步任务就绪（最多 10s）…");
                    var built = await _providerHost.WaitBuiltAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    if (!built) _log.Warn("同步任务运行时未在 10s 内构建完成——没有运行时就无法判断副本是否就绪，由下方守卫如实阻断");
                }
            }
            var blocked = await TakeoverGuardsAsync(ctx).ConfigureAwait(false);
            if (blocked is not null)
            {
                // 守卫阻断的重试节流对两种自动升主都适用：双备收敛被阻断后若不节流，下一拍即重提、每秒数条阻断告警
                if (req.Automatic && req.Basis is DecisionBasis.PeerDead or DecisionBasis.DualStandby) DeferTakeoverRetry(blocked);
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
        ctx.MarkIrreversible(); // 数据升主之后没有回头路：安全动作也只能等本变更做完
        IReadOnlyList<string> promoteFailed;
        if (ExHost is { } ex) promoteFailed = await ex.PromoteAllReportingFailuresAsync().ConfigureAwait(false);
        else
        {
            await _providerHost.PromoteAllAsync().ConfigureAwait(false);
            promoteFailed = Array.Empty<string>();
        }
        StartProvidersInBackground(NodeRole.Primary, req.Reason);
        if (promoteFailed.Count > 0) NotePromoteFailures(promoteFailed);
        else ClearPromoteFailures();
        ctx.Advance(firstStep + 1);
        // 绑定前做冲突探测（Force 越过）；失败 → Degraded + 告警，不回滚角色
        await BindVipAsync(req.Force || req.Kind == TransitionKind.Reclaim);
        var epoch = NextPromotionEpoch();
        ctx.Advance(firstStep + 2, epoch);
        FlipRole(NodeRole.Primary, epoch, req.Reason);
        lock (_stateLock) _obs.Handoff = null; // 升主走到角色翻转：任何来源的交接等待就此了结
        ctx.Advance(firstStep + 3);
        await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);

        var exempt = TimeSpan.FromMilliseconds(Math.Max(50, _cfg.Heartbeat.IntervalMs) * RolePlanner.PromoteExemptBeats);
        lock (_stateLock)
        {
            // 刚升主后的豁免期：不把对端过时的主节点心跳当成双主冲突
            _obs.PromoteExemptUntilUtc = NowUtc + exempt;
            _obs.TakeoverBlockedReason = null;
            if (req.Force) _obs.ManualOverrideActive = true; // 人工强制接管：对端心跳再次出现前不再自动隔离自停
        }
        ClearRelinquishOnHealthyTerm();

        sw.Stop();
        SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {req.Reason}（耗时 {sw.ElapsedMilliseconds}ms）");
        _log.Info($"▶ {PromotionDoneText(req)}，总耗时 {sw.ElapsedMilliseconds}ms");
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
    /// 受控服务停不下来不阻断让位（让位的目的是让出 VIP 与主角色），但节点置 Degraded 并周期重试停止。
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
        var stopFailures = await StopGuardedServicesAsync(ctx.Token).ConfigureAwait(false);
        if (stopFailures.Count > 0) MarkServicesStopPending(stopFailures);
        ctx.Advance(3);
        await UnbindVipAsync().ConfigureAwait(false);
        ctx.Advance(4, selfEpoch + 1);
        FlipRole(NodeRole.Standby, selfEpoch + 1, req.Reason);
        ctx.Advance(5);
        await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress).ConfigureAwait(false);
        if (wasPrimary && ExHost is { } unfreezeHost)
            await unfreezeHost.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_stateLock) _obs.Isolated = false;
        ClearPromoteFailures(); // 已不是主节点，「某任务升主失败」不再描述现状
        StartProvidersInBackground(NodeRole.Standby, req.Reason);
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
        var now = NowUtc;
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
        var stopFailures = await StopGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
        ctx.Advance(3);
        await UnbindVipAsync().ConfigureAwait(false);
        lock (_stateLock)
        {
            _obs.Isolated = true;
            _obs.IsolationRecoveryOkCount = 0;
            _health = NodeHealth.Degraded;
        }
        if (stopFailures.Count > 0)
        {
            MarkServicesStopPending(stopFailures);
            _log.Error("隔离检测：对端与见证均不可达——本机可能已被隔离（对端或正接管），已冻结写入并释放虚拟 IP，"
                + $"但以下受控服务没能停下来：{DescribeStopFailures(stopFailures)}（将每 30s 重试停止）。"
                + "建议操作：检查本机网卡 / 交换机与到见证的链路；若确认对端未接管且需要本机继续服务，使用「强制接管」恢复");
        }
        else
        {
            _log.Error("隔离检测：对端与见证均不可达——本机可能已被隔离（对端或正接管），为防脑裂已停止受控服务并释放虚拟 IP（宁停不脑裂）。"
                + "建议操作：检查本机网卡 / 交换机与到见证的链路；若确认对端未接管且需要本机继续服务，使用「强制接管」恢复");
        }
        _hooks?.Fire(_cfg.EventHooks, EventTriggers.IsolationStop, _cfg.Self.Name, RoleName(NodeRole.Primary),
            "对端与见证均不可达，已停止服务并释放 VIP");
        return null;
    }

    /// <summary>隔离解除且对端不是主：数据升主 → 绑 VIP → 起服务（恢复前已连续多窗确认）。
    /// 人工强制接管（Force）走同一过程：越过「对端是否占主」的自动复核，VIP 强绑。</summary>
    private async Task<string?> RecoverAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        ctx.DeclareSteps(req.RequireCatchUp ? "确认追平" : "数据升主", "绑定虚拟 IP", "启动受控服务", "解除冻结");
        var cause = req.Reason;
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind); // 人工强制接管 / 对端发起：归因如实
        if (!req.Force)
        {
            // 互锁：决策到执行之间对端可能已经升主、或正走在升主的路上——回绑 VIP 就是双主
            var peerBusy = PeerOccupiesPrimary(TransitionKind.SwitchoverIn, null, out var peerDead);
            if (peerBusy is not null)
            {
                _log.Warn($"暂不恢复服务：{peerBusy}——保持隔离态等待");
                return $"暂不恢复服务：{peerBusy}";
            }
            // 自动判定（R4）的恢复是环境驱动：确认窗之后对端心跳又单向丢失时，恢复回绑与接管同属脑裂面——
            // 对齐收回 / 交接收回两处，先过接管仲裁，不成立保持隔离态（变更以失败结束，判定器下一拍按最新
            // 仲裁结论与确认窗重提）。对端发起的恢复不在此列：它刚通过指令叫本机接管、已让出并在等应答，
            // 此刻的心跳判死是它切换流程中的陈旧观测，拦它只会两边互等（与 RevalidateBasis 豁免指令同构）
            if (req.ReasonKind != FailoverReason.PeerDirected && peerDead
                && TakeoverArbitrationBlocked() is { } blocked)
            {
                _log.Error($"暂不恢复服务：对端 {_cfg.Peer.Name} 心跳丢失但仍可达（{blocked}）——保持隔离态等待，防脑裂");
                return $"暂不恢复服务：对端 {_cfg.Peer.Name} 心跳丢失但仍可达（{blocked}）";
            }
        }
        lock (_stateLock)
        {
            _obs.Isolated = false;
            _obs.IsolationRecoveryOkCount = 0;
        }
        _log.Warn($"隔离解除（连续 {RolePlanner.IsolationRecoveryConfirm} 窗确认对端在线/见证可达）");
        ctx.Advance(1);
        if (req.RequireCatchUp && ExHost is { } catchUpHost)
        {
            // 对端发起的切换：对端已冻结排空并让出，这里只做最终确认；它已过不可逆点，追平不成也升主（集群此刻无主）
            var notCaughtUp = await catchUpHost.CatchUpAllForSwitchoverAsync(req.CatchUpBudget ?? SwitchoverCatchUpBudget, ctx.Token).ConfigureAwait(false);
            if (notCaughtUp.Count > 0)
                _log.Warn($"对端已让出主角色，但以下任务未能在预算内追平（{string.Join("、", notCaughtUp)}）：按可用性优先升主，请事后校验");
        }
        ctx.MarkIrreversible();
        // 防御性角色对齐：进入本过程时角色不是主（隔离残留把备机带进了 Recover 之类的场景），说明引擎角色与
        // 即将恢复的服务状态脱节——服务马上就要以主口径（可写、持 VIP）运行，角色与代次必须同步对齐，
        // 否则心跳自称备节点却持 VIP，R5 双主收敛对它失明
        NodeRole roleAtEntry;
        lock (_stateLock) roleAtEntry = _role;
        if (roleAtEntry != NodeRole.Primary)
            FlipRole(NodeRole.Primary, NextPromotionEpoch(), $"{cause}（隔离恢复，角色与实际状态对齐）");
        if (ExHost is { } ex)
        {
            var promoteFailed = await ex.PromoteAllReportingFailuresAsync().ConfigureAwait(false);
            if (promoteFailed.Count > 0) NotePromoteFailures(promoteFailed);
            else ClearPromoteFailures();
        }
        else await _providerHost.PromoteAllAsync().ConfigureAwait(false);
        StartProvidersInBackground(NodeRole.Primary, cause);
        ctx.Advance(2);
        var bindErr = await BindVipAsync(req.Force).ConfigureAwait(false);
        if (bindErr is not null) _log.Error($"隔离恢复回绑 VIP 失败: {bindErr}");
        ctx.Advance(3);
        _log.Warn($"恢复受控服务并回绑 VIP（{cause}）");
        await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
        ctx.Advance(4);
        if (ExHost is { } unfreezeHost) await unfreezeHost.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_stateLock)
        {
            _health = NodeHealth.Online; // 交由周期健康评估后续校正
            if (req.Force) _obs.ManualOverrideActive = true; // 操作者的明确决定：对端心跳再次出现前不再自动隔离自停
        }
        SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 隔离解除（{cause}），已恢复服务并回绑 VIP");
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

    /// <summary>
    /// 不可逆点之前失败（排空未成、受控服务停不下来、请求方掉线、被安全动作…）：把本机带回原状——重启受控服务、解除冻结。
    /// 隔离自停态下不恢复：本机是因为对端与见证都不可达才停的服务，不能借一次回滚把它们拉起来。
    /// </summary>
    private async Task<string> RollbackBeforeIrreversibleAsync(ISyncProviderHostEx? ex, string reason)
    {
        bool isolated;
        lock (_stateLock) isolated = _obs.Isolated;
        if (isolated)
        {
            _log.Warn($"{reason}——本机处于隔离自停态，保持冻结与停服，不恢复服务");
            return reason;
        }
        await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
        if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
        return reason;
    }

    /// <summary>
    /// 计划内切换——主机侧（DESIGN §4.3 + §10.5）：预排空（业务不停）→ 冻结 → 停受控服务 → 终排空 →
    /// 【不可逆点】释放 VIP 并降备 → 对端升主 → 本机数据降级。
    /// 两种发起方向共用：本机发起时自己叫对端升主并对失败负责（收回主角色）；对端发起时到达不可逆点即通知请求方。
    /// </summary>
    private async Task<string?> SwitchoverOutAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var reason = req.Reason;
        var session = req.SessionId ?? Guid.NewGuid().ToString("N");
        if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
        var ex = ExHost;
        var drainBudget = req.CatchUpBudget ?? DrainBudget;
        var preDrainBudget = PreDrainBudget;
        var services = _cfg.GuardedServices ?? new List<string>();
        BeginSession(TransitionKind.SwitchoverOut, session);
        // 对端发起时请求方掉线（心跳判死满 15s）即中止：不能停在「服务停了、没人接管」。不可逆点之后不再看它
        using var gone = new CancellationTokenSource();
        using var goneStop = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
        var watcher = req.RequestPeerFirst ? WatchRequesterAsync(gone, goneStop.Token) : null;
        ctx.DeclareSteps("预排空数据（业务未中断）", "冻结写入", "停止受控服务", "终排空数据（业务已停止）", "解绑虚拟 IP", "角色生效", "对端升主确认", "数据降级");
        try
        {
            if (services.Count == 0)
                _log.Warn("未配置受控服务：切换期间请暂停业务写入（排空只能保证到排空结束那一刻的变更已送达对端）");

            // ① 预排空：应用仍在写，这一段只求把滞后压到很小；预算内没追平也继续，不回滚——业务没有中断，没什么可回滚
            ctx.Advance(1);
            if (ex is null)
            {
                _log.Warn("宿主不支持计划内切换的静默与排空：本次切换按「无需静默」处理，不保证切换窗口内的最后一批变更已送达对端");
            }
            else if (preDrainBudget > TimeSpan.Zero)
            {
                var lagging = await DrainStepAsync(ex.PreDrainAllAsync(preDrainBudget, gone.Token), gone).ConfigureAwait(false);
                if (lagging is null) _log.Warn("预排空被中止：请求方已离线");
                else if (lagging.Count > 0)
                    _log.Info($"预排空：{lagging.Count} 个任务在 {preDrainBudget.TotalSeconds:0}s 内未完全追平（{string.Join("、", lagging)}）——业务未中断，继续冻结与终排空");
                else
                    _log.Info("预排空完成：全部任务已追平（业务未中断）");
            }
            if (ctx.Stopping) return "引擎已停止，切换中止";
            if (gone.IsCancellationRequested) return await RollbackBeforeIrreversibleAsync(ex, "请求方已离线，切换中止").ConfigureAwait(false);

            // ② 冻结
            ctx.Advance(2);
            if (ex is not null)
            {
                var frozenFailed = await ex.FreezeAllAsync(ctx.Token).ConfigureAwait(false);
                if (frozenFailed.Count > 0)
                {
                    await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                    return $"冻结写入失败（{string.Join("、", frozenFailed)}），已取消本次切换（服务未受影响）";
                }
            }
            if (ctx.Stopping) return "引擎已停止，切换中止";
            if (gone.IsCancellationRequested) return await RollbackBeforeIrreversibleAsync(ex, "请求方已离线，切换中止").ConfigureAwait(false);

            // ③ 停受控服务——停不下来就不越过不可逆点：同一应用两台同跑是分叉的源头
            ctx.Advance(3);
            var stopFailures = await StopGuardedServicesAsync(ctx.Token).ConfigureAwait(false);
            if (ctx.Stopping) return "引擎已停止，切换中止";
            if (stopFailures.Count > 0)
            {
                var stopReason = $"受控服务没能停下来（{DescribeStopFailures(stopFailures)}），已取消本次切换并恢复服务";
                ctx.Note("Rollback", "计划内切换：受控服务停不下来，正在恢复本机服务");
                var rolledBack = await RollbackBeforeIrreversibleAsync(ex, stopReason).ConfigureAwait(false);
                _log.Error($"{rolledBack}——对端不会被叫升主");
                return rolledBack;
            }
            if (gone.IsCancellationRequested) return await RollbackBeforeIrreversibleAsync(ex, "请求方已离线，切换中止").ConfigureAwait(false);

            // ④ 终排空：业务已停，只剩预排空之后最后一小段
            ctx.Advance(4);
            var notDrained = await DrainForSwitchoverAsync(ctx, drainBudget, gone.Token).ConfigureAwait(false)
                ?? new List<string>();
            if (ctx.Stopping) return "引擎已停止，切换中止";
            if (gone.IsCancellationRequested)
                return await RollbackBeforeIrreversibleAsync(ex, "请求方已离线，切换中止").ConfigureAwait(false);
            if (notDrained.Count > 0)
            {
                // 不可逆点之前失败：解除冻结、重启受控服务，VIP 从未解绑——服务连续，RPO=0 优先
                var detail = string.Join("、", notDrained);
                ctx.Note("Rollback", "计划内切换：排空未完成，正在恢复本机服务");
                var drainReason = $"数据未能排空到对端（{detail}），已取消本机降级";
                var rolledBack = await RollbackBeforeIrreversibleAsync(ex, drainReason).ConfigureAwait(false);
                _log.Warn($"{rolledBack}（RPO=0 优先，服务连续）");
                return rolledBack;
            }

            // 【不可逆点】从此不再响应停止取消与请求方掉线：变更必须做完
            goneStop.Cancel();
            ctx.MarkIrreversible();
            ctx.Advance(5);
            await UnbindVipAsync().ConfigureAwait(false);
            ctx.Advance(6);
            FlipRole(NodeRole.Standby, NextDemotionEpoch(), reason);
            // 让出已不可逆：交接等待自此刻起算（本就属于「本机已让出、等对端升主」的状态）；隔离标记同时清除——
            // 服务已停、VIP 已放，正是隔离想要的安全态，是否恢复交给 R4 / 接管仲裁。二者都放在收尾（DemoteAll）
            // 之前：收尾挂死时回收判定不因「Handoff 未记录」失效，隔离残留也不会跟着降备进入备机角色
            lock (_stateLock)
            {
                _obs.Handoff = new SwitchoverHandoff
                {
                    SessionId = session,
                    StartedUtc = NowUtc,
                    PeerName = _cfg.Peer.Name,
                };
                _obs.Isolated = false;
            }
            req.Irreversible?.TrySetResult(true);

            if (req.RequestPeerFirst)
            {
                // 对端发起：本机只负责让出；之后由判定器盯交接时限（对端未在期限内升主则收回，对端在升主会话内则等）
                ctx.Advance(8);
                await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress).ConfigureAwait(false);
                if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                EndSession();
                await AnnounceDemotionAsync(req).ConfigureAwait(false);
                return null;
            }

            ctx.Advance(7);
            var (peerErr, answered) = await RequestPeerPromoteAsync(session).ConfigureAwait(false);
            var promoteObserved = peerErr is null;
            if (!promoteObserved && !answered)
            {
                // 指令没有得到对端的答复（超时 / 连接异常 / 对端执行器忙）：对端可能仍在升主的会话里（带守卫、等追平）。
                // 它还在干就等它，它已放弃（或掉线）才收回——对端升主与本机收回之间由此互锁
                promoteObserved = await WaitForPeerPromotionAsync(HandoffPeerWait()).ConfigureAwait(false);
            }
            if (!promoteObserved)
            {
                // 强绑前的最后一道互锁：对端在任意升主会话内或已以主身份运行（含忙类拒绝后「状态未知」的情形）
                // → 不强绑，改等；对端判死 → 过接管仲裁（心跳单向丢失时收回即双主不自愈），不成立也不强绑
                var peerBusy = PeerOccupiesPrimary(TransitionKind.SwitchoverIn, null, out var peerDead);
                if (peerBusy is not null)
                    promoteObserved = await WaitForPeerPromotionAsync(HandoffPeerWait()).ConfigureAwait(false);
                else if (peerDead && TakeoverArbitrationBlocked() is { } blocked)
                {
                    // 本机已让出（不可逆）、对端没升起来且可达性仲裁不成立：不能强绑。交接等待已在上面记录，
                    // 判定器的 H 规则会按最新仲裁结论周期复查、仲裁成立后收回——集群恢复不受本变更结束影响
                    EndSession();
                    var held = $"对端升主失败: {peerErr ?? "指令未得到答复且未观测到对端升主"}，且其对端主机仍可达（{blocked}）——暂不收回主角色，本机保持备节点，仲裁成立后自动收回";
                    _log.Error(held);
                    return held;
                }
            }
            if (!promoteObserved)
            {
                // 对端明确拒绝了（守卫阻断等）或始终没有升起来：集群此刻无主——收回主角色，服务恢复
                ctx.Note("Reclaim", "计划内切换：对端升主失败，正在收回主角色");
                ctx.ThrowIfAbandoned();
                IReadOnlyList<string> promoteFailed = ex is { } pex
                    ? await pex.PromoteAllReportingFailuresAsync().ConfigureAwait(false)
                    : Array.Empty<string>();
                if (promoteFailed.Count > 0) NotePromoteFailures(promoteFailed);
                else ClearPromoteFailures();
                ctx.ThrowIfAbandoned();
                var bindErr = await BindVipAsync(force: true).ConfigureAwait(false);
                ctx.ThrowIfAbandoned();
                await StartGuardedServicesAsync(CancellationToken.None).ConfigureAwait(false);
                if (ex is not null) await ex.UnfreezeAllAsync(CancellationToken.None).ConfigureAwait(false);
                ctx.ThrowIfAbandoned();
                FlipRole(NodeRole.Primary, NextPromotionEpoch(), "收回主角色（对端升主失败）");
                EndSession();
                if (bindErr is null)
                {
                    _log.Error($"对端升主失败: {peerErr ?? "指令未得到答复且未观测到对端升主"}，取消本机降级并收回主角色（Reclaim）");
                    return $"对端升主失败: {peerErr ?? "指令未得到答复且未观测到对端升主"}，已取消本机降级并收回主角色";
                }
                // 角色确已收回（服务恢复），只是 VIP 绑定失败（Degraded + 告警）：文案仍以「取消降级并收回」为主干，
                // 绑定失败如实附在后面——操作者据此知道数据面已回主、只剩 VIP 一层问题
                _log.Error($"对端升主失败: {peerErr ?? "指令未得到答复且未观测到对端升主"}，取消本机降级并收回主角色，但绑定虚拟 IP 失败: {bindErr}");
                return $"对端升主失败: {peerErr ?? "指令未得到答复且未观测到对端升主"}，已取消本机降级并收回主角色，但绑定虚拟 IP 失败: {bindErr}";
            }
            if (peerErr is not null)
                _log.Warn($"对端升主指令未确认（{peerErr}），但已观测到对端升主：按切换完成处理");

            // 对端已升主：提前记录的交接等待在此了结（不等主心跳到达后的节拍清除——T2 恰在此窗口过期的误收回不可接受）
            lock (_stateLock) _obs.Handoff = null;
            ctx.Advance(8);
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
        catch (Exception unex) when (!ctx.Stopping && !ctx.IrreversibleReached)
        {
            // 冻结 / 停服之后的未预期异常：把本机带回可服务状态（重启受控服务、解除冻结）——
            // 否则 DB 实例持续只读、界面停留在「已冻结」，直到下一次角色变更才被偶然解除。
            // 不可逆点之后不回滚：变更必须做完为止（那里的异常由执行器兜底记录）
            var rolled = await RollbackBeforeIrreversibleAsync(ExHost, $"计划内切换异常: {unex.Message}").ConfigureAwait(false);
            _log.Error($"{rolled}（未预期异常已回滚）");
            return rolled;
        }
        finally
        {
            goneStop.Cancel();
            EndSession();
        }
    }

    /// <summary>对端升主最长可能花的时间（最终追平 + 角色翻转 + 首包主心跳）：指令未确认时至少等这么久再判失败。</summary>
    private TimeSpan HandoffPeerWait() =>
        RolePlanner.HandoffWait(EffectiveCatchUpBudget, _cfg.Heartbeat.IntervalMs) + ServiceGuard.RoleChangeBudget;

    /// <summary>对端发起的切换：请求方的心跳停了满一个交接下限（判死之后再等 15s）即取消排空令牌——它不会来接管了。</summary>
    private async Task WatchRequesterAsync(CancellationTokenSource gone, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                bool offline;
                lock (_stateLock)
                    offline = !_obs.PeerAlive
                              && _obs.PeerLastSeenUtc != DateTime.MinValue
                              && NowUtc - _obs.PeerLastSeenUtc >= TimeSpan.FromSeconds(RolePlanner.HandoffPromoteWaitMinSec);
                if (offline)
                {
                    gone.Cancel();
                    return;
                }
                await Task.Delay(500, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* 到达不可逆点或引擎停止 */ }
    }

    private long NextDemotionEpoch()
    {
        lock (_stateLock) return _epoch + 1;
    }

    /// <summary>终排空一步。宿主可能以取消异常返回（请求方掉线 / 引擎停止打断）：请求方掉线 → null（调用方回滚）；
    /// 引擎停止 → 空清单（调用方的停止分支处理）；其它异常原样抛出。</summary>
    private async Task<IReadOnlyList<string>?> DrainForSwitchoverAsync(TransitionContext ctx, TimeSpan budget, CancellationToken ct)
    {
        if (ExHost is not { } ex) return Array.Empty<string>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token, ct);
        try { return await ex.DrainAllAsync(budget, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ctx.Stopping) { return Array.Empty<string>(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    /// <summary>预排空一步：请求方掉线时宿主可能以取消异常返回 → null（调用方回滚）；引擎停止的取消原样抛出。</summary>
    private static async Task<IReadOnlyList<string>?> DrainStepAsync(Task<IReadOnlyList<string>> drain, CancellationTokenSource requester)
    {
        try { return await drain.ConfigureAwait(false); }
        catch (OperationCanceledException) when (requester.IsCancellationRequested) { return null; }
    }

    /// <summary>命令对端升主。返回 (错误, 对端是否给出了答复)：Answered=false 表示指令没送到对端、对端没应答
    /// （超时 / 连接异常）或对端忙类拒绝（执行器忙、指令未被受理——应答带 <see cref="PeerCommandResult.BusySentinel"/>），
    /// 这三种情形下对端的状态未知、可能正在升主，发起侧一律按等待语义处理；Answered=true 且 Error 非 null 才是
    /// 对端明确拒绝（守卫阻断等）。</summary>
    private async Task<(string? Error, bool Answered)> RequestPeerPromoteAsync(string session)
    {
        // 优先走带会话 id 的新通道；旧接线 / 测试直连回调只有不带会话的通道时退回使用
        try
        {
            if (_peerPromote is not null)
            {
                var err = await _peerPromote(_cfg.Peer.PeerAddress, session, (int)PeerCommandTimeout.TotalMilliseconds).ConfigureAwait(false);
                return (err, !PeerCommandResult.IsBusy(err));
            }
            if (_peerTakeover is not null)
            {
                var err = await _peerTakeover(_cfg.Peer.PeerAddress, (int)PeerCommandTimeout.TotalMilliseconds).ConfigureAwait(false);
                return (err, !PeerCommandResult.IsBusy(err));
            }
            return ("对端升主命令通道不可用", true);
        }
        catch (Exception ex)
        {
            _log.Warn($"对端升主指令未得到答复: {ex.Message}");
            return ($"对端升主命令异常: {ex.Message}", false);
        }
    }

    /// <summary>观测窗：对端是否已以主节点心跳出现。</summary>
    private async Task<bool> WaitForPeerPrimaryAsync(TimeSpan budget)
    {
        var deadline = NowUtc + budget;
        while (NowUtc < deadline)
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
    /// 等对端完成升主（升主指令未确认 / 被忙拒 / 对端在别的升主会话里时用）：对端以主节点心跳出现 → true；
    /// 对端已不在任何 SwitchoverIn 会话里（放弃 / 被阻断 / 掉线）且持续了两个心跳间隔 → false；对端一直在会话里
    /// 则等到预算用尽（false）。会话匹配不限定本次会话 id——「对端正在为某个升主干活」与本次指令未确认是同一
    /// 互锁前提（它可能正在响应更早到达的指令）。留两个间隔是给对端的第一包会话内心跳留出到达时间。
    /// </summary>
    private async Task<bool> WaitForPeerPromotionAsync(TimeSpan budget)
    {
        var deadline = NowUtc + budget;
        var idleGrace = TimeSpan.FromMilliseconds(Math.Max(50, _cfg.Heartbeat.IntervalMs) * 2L) + TimeSpan.FromSeconds(1);
        DateTime? idleSince = null;
        while (NowUtc < deadline)
        {
            lock (_stateLock)
            {
                if (_obs.PeerAlive && _obs.LastPeerRole == NodeRole.Primary) return true;
                if (_obs.PeerAlive && RolePlanner.PeerInSession(_obs.LastPeerTransition, TransitionKind.SwitchoverIn))
                    idleSince = null;
                else
                    idleSince ??= NowUtc;
            }
            if (idleSince is DateTime since && NowUtc - since >= idleGrace) return false;
            await Task.Delay(200).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>
    /// 计划内切换——备机侧：对端已让出主角色（或在观测窗内确认已降备）之后，做最后一次追平确认，再带守卫升主。
    /// 数据升主之前互锁复核：对端确为备节点或不可达才升主——现任主机还在以主节点身份运行就不升。
    /// 最终追平失败而对端已让出：集群此刻无主，按可用性优先升主并告警。
    /// </summary>
    private async Task<string?> SwitchoverInAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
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
                    _obs.LastFailbackErrorUtc = NowUtc;
                    _obs.GateSinceUtc = null; // 重新计时（差异消除需至少一个比对周期）
                }
                return dvErr;
            }
        }
        BeginSession(TransitionKind.SwitchoverIn, req.SessionId ?? Guid.NewGuid().ToString("N"));
        try
        {
            ctx.DeclareSteps("确认追平", "校验升主守卫", "复核对端已让出", "数据升主", "绑定虚拟 IP", "角色生效", "启动受控服务");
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
                // 本机升不起来：对端（已让出）会在交接时限后收回主角色，服务由它恢复
                _log.Error($"计划内切换：本机升主被阻断（{blocked}）——对端将在交接时限后收回主角色");
                return blocked;
            }
            ctx.Advance(3);
            string? notReleased;
            if (req.PeerReleasedSinceUtc is DateTime since)
                notReleased = await WaitForPeerReleaseAsync(since, ctx.Token).ConfigureAwait(false);
            else
                notReleased = PeerOccupiesPrimary(TransitionKind.SwitchoverOut);
            if (notReleased is not null)
            {
                _log.Error($"计划内切换：{notReleased}——本机保持备节点（现任主机继续服务或将收回主角色）");
                SetLastFailoverInfo($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 升主已取消：{notReleased}");
                if (req.Basis == DecisionBasis.AutoFailback)
                {
                    lock (_stateLock)
                    {
                        _obs.LastFailbackError = notReleased;
                        _obs.LastFailbackErrorUtc = NowUtc;
                    }
                }
                return notReleased;
            }
            // 归因只在确已走上升主之后才记：被偏差校验 / 守卫 / 让出复核取消的尝试不改写「最近一次切换」的归因
            if (req.ReasonKind != FailoverReason.None) SetFailoverReason(req.ReasonKind);
            var sw = Stopwatch.StartNew();
            return await FinishPromotionAsync(ctx, sw, 4).ConfigureAwait(false);
        }
        finally
        {
            EndSession();
        }
    }

    // ---------------- 同步任务的暂停 / 恢复（经执行器串行） ----------------

    private async Task<string?> SyncControlTransitionAsync(TransitionContext ctx)
    {
        var req = ctx.Request;
        var action = req.SyncAction switch
        {
            SyncControlAction.PauseAll => "暂停全部同步任务",
            SyncControlAction.ResumeAll => "恢复全部同步任务",
            SyncControlAction.PauseJob => $"暂停同步任务 [{req.JobId}]",
            _ => $"恢复同步任务 [{req.JobId}]",
        };
        ctx.DeclareSteps(action);
        ctx.Advance(1);
        NodeRole role;
        lock (_stateLock) role = _role;
        try
        {
            switch (req.SyncAction)
            {
                case SyncControlAction.PauseAll:
                    await _providerHost.PauseAllAsync().ConfigureAwait(false);
                    _log.Warn("‖ 同步任务已暂停（文件变更仍在记录，恢复后统一补同步）");
                    return null;
                case SyncControlAction.ResumeAll:
                    await _providerHost.ResumeAllAsync(role).ConfigureAwait(false);
                    _log.Info($"▶ 同步任务已恢复（角色 {RoleName(role)}）");
                    return null;
                case SyncControlAction.PauseJob:
                    return await _providerHost.PauseJobAsync(req.JobId ?? "").ConfigureAwait(false);
                default:
                    return await _providerHost.ResumeJobAsync(req.JobId ?? "", role).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            return $"{action}异常: {ex.Message}";
        }
    }
}
