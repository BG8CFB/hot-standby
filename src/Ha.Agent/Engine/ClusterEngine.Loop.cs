using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 引擎主循环（每个节拍 250ms）：维护观测（判死、计时器）、调度探测、调用判定器、跑周期事务。
/// 节拍内不做任何可能阻塞的事：探测与慢事务（网卡枚举、netsh、服务启停、reconcile、状态汇总）各自在后台
/// 单飞执行（同一事务上一次没跑完不再起第二次），主循环只读它们写回观测的结果。
/// </summary>
public sealed partial class ClusterEngine
{
    private bool _peerDead;
    private DateTime _lastStatusLogUtc = DateTime.MinValue;
    private DateTime _lastArpRefreshUtc = DateTime.MinValue;
    private DateTime _lastVipChoreUtc = DateTime.MinValue;
    private DateTime _nextVipHealAttemptUtc = DateTime.MinValue;
    private DateTime _lastNicCheckUtc = DateTime.MinValue;
    private DateTime _lastAppCheckUtc = DateTime.MinValue;
    private DateTime _lastPeerInfoUtc = DateTime.MinValue;
    private long _lastTimeSkewAlertHour = -1;
    private bool _peerInfoFormatWarned;
    private DateTime _lastHealthEvalUtc = DateTime.MinValue;
    private DateTime _lastDiskCheckUtc = DateTime.MinValue;
    private long _lastSelfDiskWarnHour = -1, _lastPeerDiskWarnHour = -1;
    private bool _selfDiskWarnActive, _peerDiskWarnActive;
    private DateTime _lastReconcileUtc = DateTime.MinValue;
    private DateTime _lastMaintenanceAppLogUtc = DateTime.MinValue;
    private readonly Dictionary<string, Queue<DateTime>> _appRestartEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _chores = new(StringComparer.Ordinal);
    private readonly object _choreLock = new();

    /// <summary>观测快照的构造（状态锁内调用）：把引擎状态、观测状态与当前配置拷成一份不可变视图。</summary>
    private ObservationView BuildViewLocked(DateTime now, IReadOnlyList<SyncJobStatus> jobs)
    {
        var cfg = _cfg;
        return new ObservationView
        {
            NowUtc = now,
            Role = _role,
            Epoch = _epoch,
            VipHeld = _vipHeldCache,
            ExecutorBusy = _executor?.IsBusy == true,
            PeerStateSeen = _obs.PeerStateSeen,
            PeerAlive = _obs.PeerAlive,
            PeerLastSeenUtc = _obs.PeerLastSeenUtc,
            PeerRole = _obs.LastPeerRole,
            PeerEpoch = _obs.LastPeerEpoch,
            PeerEpochFloor = _obs.LastPeerEpochFloor,
            PeerTransition = _obs.LastPeerTransition,
            PeerProtocolVersion = _peerProtocolVersion ?? _peerInfoProtocolVersion,
            PeerDead = _peerDead,
            PeerNameInHeartbeat = _obs.LastPeerNodeName,
            WitnessConfigured = cfg.Heartbeat.WitnessAddress is not null || (cfg.Heartbeat.WitnessAddresses?.Count ?? 0) > 0,
            WitnessAddress = cfg.Heartbeat.WitnessAddress,
            WitnessReachable = _obs.WitnessReachable,
            WitnessOkCount = _obs.WitnessOkCount,
            WitnessFailStreak = _obs.WitnessFailStreak,
            WitnessConfirmCount = cfg.Heartbeat.WitnessConfirmCount,
            PeerProbeDone = _obs.PeerProbeDone,
            PeerHostReachable = _obs.PeerHostReachable,
            PeerAgentAlive = _obs.PeerAgentAlive,
            PeerDownStreak = _obs.PeerDownStreak,
            PeerConfirmCount = RolePlanner.DefaultPeerConfirmCount,
            Isolated = _obs.Isolated,
            IsolationRecoveryOkCount = _obs.IsolationRecoveryOkCount,
            ManualOverrideActive = _obs.ManualOverrideActive,
            InMaintenance = DateTime.UtcNow < _obs.MaintenanceUntilUtc, // 维护窗是持久化的墙钟截止时刻，只与墙钟比
            InSession = _obs.InSession,
            Handoff = _obs.Handoff,
            PromoteExemptUntilUtc = _obs.PromoteExemptUntilUtc,
            BothStandbySinceUtc = _obs.BothStandbySinceUtc == DateTime.MinValue ? null : _obs.BothStandbySinceUtc,
            PeerStableSinceUtc = _obs.PeerStableSinceUtc,
            GateSinceUtc = _obs.GateSinceUtc,
            LastFailbackAttemptUtc = _obs.LastFailbackAttemptUtc,
            LastFailbackError = _obs.LastFailbackError,
            LastFailbackErrorUtc = _obs.LastFailbackErrorUtc,
            RelinquishUntilUtc = _obs.RelinquishUntilUtc,
            RelinquishActive = _obs.RelinquishActive,
            RelinquishReason = _obs.RelinquishReason,
            RelinquishFaultPresent = _obs.RelinquishFaultPresent,
            RelinquishHealthySinceUtc = _obs.RelinquishHealthySinceUtc,
            NextTakeoverAttemptUtc = _obs.NextTakeoverAttemptUtc,
            NicError = _obs.NicError,
            NicErrorSinceUtc = _obs.NicErrorSinceUtc,
            AppFailureRelinquishPending = _obs.AppFailureRelinquishPending,
            AppFailureReason = _obs.AppFailureReason,
            FailOnHeartbeatOnly = cfg.Heartbeat.FailOnHeartbeatOnly,
            StopAppsWhenIsolated = cfg.Heartbeat.StopAppsWhenIsolated,
            FailbackAuto = cfg.Failback.IsAutoEffective(cfg.Vip),
            PreferPrimary = cfg.PreferPrimary,
            PeerStableSec = cfg.Failback.PeerStableSec,
            ResyncGateSec = cfg.Failback.ResyncGateSec,
            NicErrorDelayMs = cfg.Vip.NicErrorDelayMs,
            HeartbeatIntervalMs = cfg.Heartbeat.IntervalMs,
            CatchUpBudget = EffectiveCatchUpBudget,
            SelfName = cfg.Self.Name,
            PeerName = cfg.Peer.Name,
            Jobs = jobs,
        };
    }

    private async Task EngineLoopAsync(CancellationToken ct)
    {
        try
        {
            await NegotiateAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var now = NowUtc;
                    TickObservation(now);
                    ScheduleProbeRound(now, ct);
                    TryPlan(now);
                    RunChores(now, ct);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log.Error($"引擎循环异常（已兜底继续）: {ex.Message}");
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 停止 / 热重载
        }
        catch (Exception ex)
        {
            // 主循环整体退出（不是单轮异常）：进程还在、心跳照发，但已不再判死与接管——必须可见
            lock (_stateLock)
            {
                _running = false;
                _health = NodeHealth.Degraded;
            }
            _log.Error($"引擎主循环异常退出: {ex.Message}");
            _log.Error("引擎主循环已退出：本节点不再判定对端存活、不再自动接管或回切——请重启 HotHA 服务");
        }
    }

    /// <summary>每个节拍的观测维护：判死计数、各计时器、交接完成、维护到期、让位在效的解除。</summary>
    private void TickObservation(DateTime now)
    {
        var cfg = _cfg;
        var dead = _obs.TrackDead(now, cfg.Heartbeat.IntervalMs, cfg.Heartbeat.DeadThreshold, _engineStartUtc, NeverSeenGraceMs);
        bool maintenanceExpired, relinquishCleared, handoffDone, inMaintenance;
        lock (_stateLock)
        {
            _peerDead = dead.PeerDead;
            if (dead.JustDied) _obs.LastProbeRoundUtc = DateTime.MinValue; // 新的判死 episode：探测立刻开始，不等上一轮的节拍

            // 双备计时：双方都是备机即累计；对端抖动（短暂判死）不清零，否则永远凑不满收敛门槛
            var bothStandby = _role == NodeRole.Standby && _obs.PeerStateSeen && _obs.LastPeerRole == NodeRole.Standby;
            if (bothStandby)
            {
                if (_obs.BothStandbySinceUtc == DateTime.MinValue) _obs.BothStandbySinceUtc = now;
            }
            else _obs.BothStandbySinceUtc = DateTime.MinValue;

            // 自动回切门控计时：前提成立才累计「对端稳定」与「数据追平保持」时长
            inMaintenance = DateTime.UtcNow < _obs.MaintenanceUntilUtc;
            var gatePreconditions = _role == NodeRole.Standby && _obs.PeerAlive && cfg.Failback.IsAutoEffective(cfg.Vip)
                                    && cfg.PreferPrimary && !_obs.RelinquishActive && _obs.LastPeerRole == NodeRole.Primary
                                    && !inMaintenance && _obs.Handoff is null;
            if (!gatePreconditions)
            {
                _obs.PeerStableSinceUtc = null;
                _obs.GateSinceUtc = null;
            }
            else
            {
                if (_obs.PeerStableSinceUtc is null) _obs.PeerStableSinceUtc = now;
                if (now - _obs.PeerStableSinceUtc.Value >= TimeSpan.FromSeconds(cfg.Failback.PeerStableSec)
                    && RolePlanner.AllJobsCaughtUp(_jobStatusCache))
                {
                    if (_obs.GateSinceUtc is null) _obs.GateSinceUtc = now;
                }
                else _obs.GateSinceUtc = null;
            }

            // 计划内交接完成：对端以主节点心跳出现
            handoffDone = false;
            if (_obs.Handoff is not null && _obs.PeerAlive && _obs.LastPeerRole == NodeRole.Primary)
            {
                handoffDone = true;
                _obs.Handoff = null;
            }
            // 对端发来「正在本会话的 SwitchoverIn 里」的心跳：它还在为升主干活，交接时限自这一包重新起算
            if (_obs.Handoff is not null && _obs.PeerAlive
                && RolePlanner.PeerInSession(_obs.LastPeerTransition, TransitionKind.SwitchoverIn, _obs.Handoff.SessionId))
                _obs.Handoff = _obs.Handoff with { SessionSeenUtc = now };
            // 等待超过 T2 后的对端会话超限留痕（60s 限频）：正常升主 T2 内应完成，迟迟不落定说明对端升主流程
            // 异常缓慢或已挂死（豁免到绝对上限后本机会收回）——这一段不能无声
            if (_obs.Handoff is { } waiting && now - waiting.StartedUtc >= RolePlanner.HandoffWait(EffectiveCatchUpBudget, cfg.Heartbeat.IntervalMs)
                && now - _lastHandoffLongWaitLogUtc >= TimeSpan.FromSeconds(60))
            {
                _lastHandoffLongWaitLogUtc = now;
                _log.Warn($"对端在升主会话内已 {(int)(now - waiting.StartedUtc).TotalSeconds}s（交接时限 {RolePlanner.HandoffWait(EffectiveCatchUpBudget, cfg.Heartbeat.IntervalMs).TotalSeconds:0}s），等待其完成；超过豁免上限后将收回主角色");
            }

            // 维护到期
            maintenanceExpired = !inMaintenance && _obs.MaintenanceUntilUtc != DateTime.MinValue;
            if (maintenanceExpired)
            {
                _obs.MaintenanceUntilUtc = DateTime.MinValue;
                _obs.MaintenanceExpiryLogged = true;
            }

            // 让位在效的自动解除：故障已消除并连续健康足够久（升入健康任期时也会立即清除）
            relinquishCleared = false;
            if (_obs.RelinquishActive && !_obs.RelinquishFaultPresent)
            {
                if (_obs.RelinquishHealthySinceUtc is null) _obs.RelinquishHealthySinceUtc = now;
                else if (now - _obs.RelinquishHealthySinceUtc.Value >= RolePlanner.RelinquishClearAfter)
                {
                    _obs.RelinquishActive = false;
                    _obs.RelinquishHealthySinceUtc = null;
                    relinquishCleared = true;
                }
            }
            else _obs.RelinquishHealthySinceUtc = null;
        }
        _obs.TrackIsolationRecovery(now);

        // 心跳回调里只置了标志的代次对齐：落盘是跨进程互斥的文件写（最长可等一个互斥窗），移到后台单飞——
        // 留在节拍里会把整个主循环（判死、TryPlan、VIP 事务）卡住。chore 单飞期间新的对齐请求先回到 pending
        if (Interlocked.Exchange(ref _epochAlignPending, 0) != 0) RunChore("epochalign", DrainEpochAlign);
        if (dead.JustDied)
            _log.Warn($"对端 {cfg.Peer.Name} 心跳丢失 {cfg.Heartbeat.DeadThreshold} 次，判定不可用");
        if (dead.NeverSeenDead)
            _log.Warn($"对端 {cfg.Peer.Name} 启动后从未收到心跳（已超协商窗口 {NeverSeenGraceMs / 1000}s），判定不可用");
        if (handoffDone)
            _log.Info($"计划内切换完成：对端 {cfg.Peer.Name} 已升主，本机以备节点运行");
        if (maintenanceExpired)
        {
            // 维护窗清除同样写节点状态文件：不在节拍内同步等互斥
            RunChore("mntclear", () => Task.Run(() =>
            {
                NodeStateStore.SetMaintenance(null);
                _log.Info("§ 维护模式已到期：自动接管、自动回切与自动让位恢复");
            }));
        }
        if (relinquishCleared)
            _log.Info($"本机故障已消除并连续健康 {RolePlanner.RelinquishClearAfter.TotalMinutes:0} 分钟，恢复自动回切资格");
    }

    /// <summary>调度一轮探测（见证可达、对端主机可达、对端 Agent 端口）：对端判死期间每 2s 一轮，后台单飞、各自带硬超时。</summary>
    private void ScheduleProbeRound(DateTime now, CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (!_peerDead) return;
            if (now - _obs.LastProbeRoundUtc < TimeSpan.FromMilliseconds(2000)) return;
            _obs.LastProbeRoundUtc = now;
        }
        RunChore("probe", () => ProbeRoundAsync(ct));
    }

    /// <summary>调用判定器：执行器空闲时才把自动决策入队；不接管的原因限频留痕。
    /// 执行器忙时只有安全动作（隔离自停、双主收敛败者降级）才继续——它们可以打断在途的可中断变更；
    /// 其余决策照旧丢弃，等下一节拍按最新事实重算。</summary>
    private void TryPlan(DateTime now)
    {
        var executor = _executor;
        if (executor is null) return;
        ObservationView view;
        IReadOnlyList<SyncJobStatus> jobs;
        lock (_stateLock)
        {
            jobs = _jobStatusCache;
            view = BuildViewLocked(now, jobs);
        }
        if (view.Role == NodeRole.Unknown) return;
        if (executor.IsBusy)
        {
            var safety = RolePlanner.Plan(view with { ExecutorBusy = false });
            if (safety is null || !RolePlanner.IsSafetyAction(safety)) return;
            executor.Preempt(ToRequest(safety, view), out _);
            return;
        }
        var decision = RolePlanner.Plan(view);
        if (decision is null)
        {
            LogStandbyHoldReasons(now, view);
            return;
        }
        // 这里不记「判定」日志：每个变更过程自己的日志都带着原因（成为主 / 备节点、故障切换开始 / 完成、
        // 隔离检测…），而动作早于日志完成之前，一条带原因的前置日志会让人把「刚判定」读成「已执行」
        if (decision.Basis == DecisionBasis.AutoFailback)
        {
            // 自动回切与手动接管走同一入口：先请求现任主机让出，确认让出后再提交升主。这段含网络请求，
            // 放后台单飞、不占主循环；发起即计入防抖：无论成否，30s 内不再发起
            lock (_stateLock) _obs.LastFailbackAttemptUtc = now;
            RunChore("failback", () => CoordinatedTakeoverAsync(decision.Reason, decision.ReasonKind, automatic: true));
            return;
        }
        executor.Submit(ToRequest(decision, view), out _);
    }

    private static TransitionRequest ToRequest(RoleDecision decision, ObservationView view) => new()
    {
        Kind = decision.Kind,
        Reason = decision.Reason,
        ReasonKind = decision.ReasonKind,
        Basis = decision.Basis,
        FromRole = view.Role,
        RelinquishForNic = decision.RelinquishForNic,
        Automatic = true,
    };

    /// <summary>
    /// 备机此刻不动作的原因留痕（快照里另有结构化字段）：对端判死而不接管时按原因分别 30s 限频——
    /// 「探测中」的说明不能把随后更重要的「见证不可达」压掉；自动回切等数据时 60s 记一次。
    /// </summary>
    private void LogStandbyHoldReasons(DateTime now, ObservationView view)
    {
        // 隔离中的主机、对端仍判死、但恢复服务的仲裁不成立：原因必须可见（30s 限频），否则只看到「一直隔离」
        if (view.Isolated && view.PeerDead && view.IsolationRecoveryOkCount >= RolePlanner.IsolationRecoveryConfirm)
        {
            var hold = RolePlanner.EvaluateTakeoverArbitration(view)?.BlockedReason;
            if (hold is null) return;
            if (_holdReasonLogs.TryGetValue(hold, out var lastHold) && now - lastHold < TimeSpan.FromSeconds(30)) return;
            _holdReasonLogs[hold] = now;
            _log.Warn($"隔离恢复暂缓：对端主机可达性未满足接管仲裁（{hold}）——不回绑虚拟 IP，仲裁成立后自动恢复服务");
            return;
        }
        if (view.Role != NodeRole.Standby) return;
        if (view.PeerDead)
        {
            // 守卫阻断的原因在阻断时已记录（并有 30s 重试节流）；这里只管仲裁不成立的说明
            if (now < view.NextTakeoverAttemptUtc) return;
            var verdict = RolePlanner.EvaluateAutoTakeover(view);
            if (verdict is null || verdict.Granted || verdict.BlockedReason is null) return;
            if (_holdReasonLogs.TryGetValue(verdict.BlockedReason, out var last) && now - last < TimeSpan.FromSeconds(30)) return;
            _holdReasonLogs[verdict.BlockedReason] = now;
            // 见证不可达=无仲裁，是必须人工关注的事件；其余是确认节奏或对端仍可达的说明
            if (verdict.BlockedReason.Contains("见证不可达")) _log.Error(verdict.BlockedReason);
            else _log.Warn(verdict.BlockedReason);
            return;
        }
        if (view.PeerAlive && view.PeerRole == NodeRole.Primary && view.FailbackAuto && view.PreferPrimary
            && now - _lastFailbackWaitLogUtc >= TimeSpan.FromSeconds(60))
        {
            var gate = RolePlanner.DescribeFailbackGate(view);
            if (gate is not null && gate.StartsWith("等待数据追平", StringComparison.Ordinal))
            {
                _lastFailbackWaitLogUtc = now;
                _log.Info($"自动回切等待中：数据尚未完全追平（{gate}；保持当前主继续服务，不中断业务）");
            }
        }
    }

    private readonly Dictionary<string, DateTime> _holdReasonLogs = new(StringComparer.Ordinal);
    private DateTime _lastFailbackWaitLogUtc = DateTime.MinValue;
    private DateTime _lastHandoffLongWaitLogUtc = DateTime.MinValue;

    /// <summary>后台消费代次对齐的落盘请求：chore 单飞与置位之间有竞态窗口（循环刚查完 pending、chore 尚未
    /// 结束时新请求会被 RunChore 丢弃），靠完成前再查一次 pending 兜底——即便仍漏一次，对齐幂等，
    /// 对端的下一包心跳会再次触发。</summary>
    private Task DrainEpochAlign()
    {
        while (Interlocked.Exchange(ref _epochAlignPending, 0) != 0) PersistAlignedEpoch();
        return Task.CompletedTask;
    }

    /// <summary>后台单飞执行一段慢事务：同名事务上一次没结束就不再起第二次，结果只经观测状态影响主循环。</summary>
    private void RunChore(string name, Func<Task> work)
    {
        lock (_choreLock)
        {
            if (_chores.TryGetValue(name, out var running) && !running.IsCompleted) return;
            _chores[name] = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                catch (OperationCanceledException) { /* 停止 */ }
                catch (Exception ex) { _log.Warn($"后台事务[{name}]异常（已兜底继续）: {ex.Message}"); }
            });
        }
    }

    /// <summary>周期事务的调度：只判断「到没到点」，真正的动作都在后台单飞。</summary>
    private void RunChores(DateTime now, CancellationToken ct)
    {
        var cfg = _cfg;
        NodeRole role;
        bool relinquisForNic;
        lock (_stateLock)
        {
            role = _role;
            relinquisForNic = _obs.RelinquishActive && _obs.RelinquishIsNic;
        }

        if (_executor is { Faulted: true })
        {
            if (!_loopFaultLogged)
            {
                _loopFaultLogged = true;
                _log.Error("角色变更执行器已退出（线程异常）：本节点一度不再执行任何升主 / 降备——已重建执行器；请检查日志里的执行器异常并反馈");
            }
            // 自愈：换一个新的执行器。旧执行器的线程已死，在途变更的结果任务已以失败完成，不会再动引擎。
            // Degraded 保持到下一次成功的角色变更（与未预期异常同一口径）
            lock (_stateLock)
            {
                _health = NodeHealth.Degraded;
                _transitionFaulted = true;
            }
            _executor = NewExecutor();
            _loopFaultLogged = false;
            _log.Warn("角色变更执行器已重建");
        }

        // 1) 周期状态日志（每 60s）
        if ((now - _lastStatusLogUtc).TotalSeconds >= 60 && role != NodeRole.Standby)
        {
            _lastStatusLogUtc = now;
            bool vipHeld, peerAlive;
            lock (_stateLock)
            {
                vipHeld = _vipHeldCache;
                peerAlive = _obs.PeerAlive;
            }
            _log.Info($"运行中：角色={RoleName(role)}，对端{(peerAlive ? "在线" : "离线")}，VIP={(vipHeld ? "本机持有" : "不在本机")}");
        }

        // 2) VIP：持有期免费 ARP 刷新与丢失自愈（主机，每 10s）；残留地址周期重试解绑（备机，每 30s）
        if (role == NodeRole.Primary && (now - _lastVipChoreUtc).TotalSeconds >= 10)
        {
            _lastVipChoreUtc = now;
            RunChore("vip", () => PrimaryVipChoreAsync(now, ct));
        }
        else if (role == NodeRole.Standby && (now - _lastVipChoreUtc).TotalSeconds >= 30)
        {
            _lastVipChoreUtc = now;
            RunChore("vip", () => StandbyVipResidualAsync(ct));
        }

        // 2b) 受控服务没停下来时的周期重试（降备 / 隔离后仍有服务在跑：每 30s 再停一次，直到停妥）
        bool stopPending, isolated;
        lock (_stateLock)
        {
            stopPending = _servicesStopPending;
            isolated = _obs.Isolated;
        }
        if (stopPending && (role == NodeRole.Standby || isolated) && (now - _lastStopRetryUtc).TotalSeconds >= 30)
        {
            _lastStopRetryUtc = now;
            RunChore("stopretry", () => RetryStopGuardedServicesAsync(ct));
        }

        // 3) 活动网卡故障探测（主机每 2s；备机仅在网卡故障让位后每 5s 复查故障是否消除）
        if (role == NodeRole.Primary && (now - _lastNicCheckUtc).TotalMilliseconds >= 2000)
        {
            _lastNicCheckUtc = now;
            RunChore("nic", () => NicProbeAsync(isPrimary: true, ct));
        }
        else if (role == NodeRole.Standby && relinquisForNic && (now - _lastNicCheckUtc).TotalSeconds >= 5)
        {
            _lastNicCheckUtc = now;
            RunChore("nic", () => NicProbeAsync(isPrimary: false, ct));
        }

        // 4) 受控服务健康巡检：应用被杀 / 崩溃不能只等角色切换兜底
        if (role == NodeRole.Primary && cfg.AppMonitor.Enabled && cfg.GuardedServices.Count > 0
            && (now - _lastAppCheckUtc).TotalSeconds >= Math.Max(5, cfg.AppMonitor.IntervalSec))
        {
            _lastAppCheckUtc = now;
            RunChore("app", () => AppMonitorAsync(now, ct));
        }

        // 5) 对端信息与双机时间偏差（对端协议版本未知时 30s 一次，得知后每 10 分钟）
        var peerInfoDue = PeerProtocol() is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(10);
        if (now - _lastPeerInfoUtc >= peerInfoDue)
        {
            _lastPeerInfoUtc = now;
            RunChore("peerinfo", () => ProbePeerInfoAsync(ct));
        }

        // 6) 周期健康自评估（每 5s）与任务状态缓存刷新（每 3s，回切门控读缓存，不逐拍询问 Provider）
        if ((now - _lastHealthEvalUtc).TotalSeconds >= 3)
        {
            _lastHealthEvalUtc = now;
            RunChore("health", () => HealthEvalAsync());
        }

        // 7) 系统盘水位检查（30s；本机走采样器，对端走心跳带回的值）
        if (cfg.DiskWarnPercent > 0 && (now - _lastDiskCheckUtc).TotalSeconds >= 30)
        {
            _lastDiskCheckUtc = now;
            CheckDiskWatermark(now);
        }

        // 8) reconcile（每 60s；后台单飞、可取消——大库种子在途时不再拖住主循环）
        if ((now - _lastReconcileUtc).TotalSeconds >= 60)
        {
            _lastReconcileUtc = now;
            bool built, peerAlive;
            lock (_stateLock)
            {
                built = _providersBuilt;
                peerAlive = _obs.PeerAlive;
            }
            if (built)
            {
                // 对端心跳离线时主侧种子流程跳过（Hyper-V 矩阵实测缺陷）：离线期全量种子空转只烧 CPU/IO 且产物注定无人消费
                RunChore("reconcile", () => ReconcileOnceAsync(peerAlive, ct));
            }
        }
    }

    private async Task PrimaryVipChoreAsync(DateTime now, CancellationToken ct)
    {
        var vip = _vip;
        if (vip is null) return;
        // 动作前在锁内复核：角色仍是主、且没有角色变更在途——调度时的角色可能已被一次降备改掉
        if (!VipChoreMayAct(NodeRole.Primary)) return;
        if (!vip.IsHeld())
        {
            if (now < _nextVipHealAttemptUtc) return;
            var healErr = await vip.BindAsync().ConfigureAwait(false);
            if (healErr is null)
            {
                vip.BroadcastGratuitousArp(_cfg.Vip.GratuitousArpCount > 0 ? _cfg.Vip.GratuitousArpCount : 5);
                lock (_stateLock)
                {
                    if (_role == NodeRole.Primary)
                    {
                        _vipHeldCache = true;
                        _vipBindFailed = false;
                    }
                }
                _log.Warn("VIP 持有期丢失自愈：已重新绑定并广播免费 ARP");
            }
            else
            {
                lock (_stateLock) _vipBindFailed = true; // 健康评估置 Degraded（与升主绑定失败同口径）
                _nextVipHealAttemptUtc = now.AddSeconds(30);
                _log.Error($"VIP 持有期丢失，回绑失败（30s 后重试）: {healErr}");
            }
            return;
        }
        // VIP 持有期周期免费 ARP 刷新（M4 调研吸收：部分交换机不转发 / 老化 GARP——KB244331 场景，每 45s 重播）
        if (now - _lastArpRefreshUtc >= TimeSpan.FromSeconds(45))
        {
            _lastArpRefreshUtc = now;
            vip.BroadcastGratuitousArp(1); // 单次轻量刷新
        }
    }

    /// <summary>备机不该持有 VIP：解绑失败或残留的地址周期重试（与主机侧的自愈对称），每轮复核。
    /// 动作前在锁内复核角色与在途变更：备机的残留清理若落在升主绑定之后，会把新主刚绑的 VIP 解掉。</summary>
    private async Task StandbyVipResidualAsync(CancellationToken ct)
    {
        var vip = _vip;
        if (vip is null || !vip.IsHeld()) return;
        if (!VipChoreMayAct(NodeRole.Standby)) return;
        var err = await vip.UnbindAsync().ConfigureAwait(false);
        if (err is not null) _log.Warn($"备机仍持有 VIP，解绑未成功（30s 后重试）: {err}");
        else _log.Warn("备机发现本机残留 VIP，已解绑");
        lock (_stateLock)
        {
            if (_role == NodeRole.Standby) _vipHeldCache = false;
        }
    }

    /// <summary>VIP 周期事务的动作许可：当前角色与调度时一致、不处于隔离自停态、没有角色变更在途
    /// （变更自己管它的 VIP）。隔离自停不改角色、却已释放 VIP——主机的丢失自愈若不看隔离态，会在 10s 内把
    /// 刚为防脑裂释放的 VIP 绑回来。</summary>
    private bool VipChoreMayAct(NodeRole expectedRole)
    {
        lock (_stateLock)
        {
            if (_role != expectedRole || _obs.InSession || _obs.Isolated) return false;
        }
        return _executor?.IsBusy != true;
    }

    /// <summary>受控服务没停下来时的周期重试（降备 / 隔离之后）：停妥即清除标记与它写下的 TransitionError，
    /// 健康评估随之恢复。</summary>
    private async Task RetryStopGuardedServicesAsync(CancellationToken ct)
    {
        List<string> names;
        lock (_stateLock) names = new List<string>(_servicesStopPendingNames);
        if (names.Count == 0) return;
        var err = await StopGuardedServicesAsync(CancellationToken.None, names).ConfigureAwait(false);
        if (err.Count == 0) ClearServicesStopPending("此前没能停下的受控服务已全部停止");
        else _log.Error($"受控服务仍未停止（30s 后重试）：{DescribeStopFailures(err)}");
    }

    /// <summary>活动网卡故障探测结果写回观测：首次发现记起点，防抖窗口内恢复即复位。
    /// 起点用引擎的单调时钟（NowUtc）：R9 门控读的也是它——墙钟被 NTP 校正或手工拨动时，混用两套时钟会让
    /// 「已持续多久」瞬间跳变（向后跳 = 无故障的主机立刻让位；向前跳 = 门控在跳变量时间内失明）。</summary>
    private Task NicProbeAsync(bool isPrimary, CancellationToken ct)
    {
        // 主机：注入优先；真实环境下持有 VIP 才看持有网卡的故障（非提权环境绑不上 VIP，无从探测）
        var err = _nicErrorProbeOverride is { } probe ? probe() : isPrimary
            ? (_vipHeldCache ? _vip?.HoldingAdapterError() : null)
            : LocalAdapterError();
        var now = NowUtc;
        bool logRecovered, logFound;
        string? nicError;
        lock (_stateLock)
        {
            _obs.RelinquishFaultPresent = _obs.RelinquishActive && _obs.RelinquishIsNic && err is not null;
            logFound = false;
            logRecovered = false;
            if (err is not null)
            {
                if (_obs.NicErrorSinceUtc is null)
                {
                    _obs.NicErrorSinceUtc = now;
                    _obs.NicError = err;
                    logFound = true;
                }
                else _obs.NicError = err;
            }
            else if (_obs.NicErrorSinceUtc is not null || _obs.NicError is not null)
            {
                _obs.NicErrorSinceUtc = null;
                _obs.NicError = null;
                logRecovered = true;
            }
            nicError = _obs.NicError;
        }
        if (logFound)
        {
            var delayMs = _cfg.Vip.NicErrorDelayMs;
            if (delayMs > 0) _log.Warn($"活动网卡故障：{nicError}（防抖观察 {delayMs}ms）");
        }
        if (logRecovered) _log.Info("活动网卡已恢复（防抖窗口内复位或故障消除）");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 本机网卡的健康状况（不依赖是否持有 VIP）：按配置的网卡名，或按与 VIP 同网段的本机地址找到网卡。
    /// 备机在网卡故障让位后靠它复查「故障是否消除」。判定不了（找不到网卡）返回 null。
    /// </summary>
    private string? LocalAdapterError()
    {
        try
        {
            var hint = _cfg.Vip.AdapterName;
            string? localIp = null;
            if (string.IsNullOrWhiteSpace(hint) && IPAddress.TryParse(_cfg.Vip.Ip, out _))
                localIp = NetHelper.FindLocalAddressInSameSubnet(_cfg.Vip.Ip);
            if (string.IsNullOrWhiteSpace(hint) && localIp is null) return null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var matched = !string.IsNullOrWhiteSpace(hint)
                    ? (nic.Name?.Contains(hint, StringComparison.OrdinalIgnoreCase) ?? false)
                      || (nic.Description?.Contains(hint, StringComparison.OrdinalIgnoreCase) ?? false)
                    : nic.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == localIp);
                if (!matched) continue;
                return nic.OperationalStatus == OperationalStatus.Up ? null : $"网卡 {nic.Name} 状态 {nic.OperationalStatus}";
            }
        }
        catch
        {
            // 网卡枚举失败：按健康处理（探测自身的不确定不应触发切换）
        }
        return null;
    }

    /// <summary>
    /// 受控服务巡检：主节点周期检查 GuardedServices，非 Running 自动拉起并计入滑窗；
    /// 滑窗内拉起超 RestartLimit = 本机重启无效，交给判定器让位对端接管。备机不巡检（备机受控服务本应停止）。
    /// 维护模式内只告警不标记让位（运维正是为了重启受控服务才进维护），滑窗同时清零，维护结束后重新计数。
    /// </summary>
    private async Task AppMonitorAsync(DateTime now, CancellationToken ct)
    {
        var cfg = _cfg;
        var window = TimeSpan.FromSeconds(cfg.AppMonitor.WindowSec > 0 ? cfg.AppMonitor.WindowSec : 600);
        var limit = cfg.AppMonitor.RestartLimit > 0 ? cfg.AppMonitor.RestartLimit : 3;
        foreach (var svc in cfg.GuardedServices)
        {
            if (ct.IsCancellationRequested) return;
            var controller = _serviceController ?? ServiceGuardController.Instance;
            if (controller.IsRunning(svc)) continue;
            _log.Warn($"受控服务 [{svc}] 未运行，巡检自动拉起");
            var startErr = await controller.EnsureAllRunningAsync(new[] { svc }, ServiceGuard.RoleChangeBudget, ct).ConfigureAwait(false);
            foreach (var failure in startErr) _log.Warn($"受控服务 [{failure.Service}] 拉起: {failure.Error}");
            // 拉起尝试入滑窗（成功失败都计——「拉起成功又秒崩」正是该切换的信号）
            bool overLimit, inMaintenance;
            lock (_stateLock)
            {
                if (!_appRestartEvents.TryGetValue(svc, out var q))
                {
                    q = new Queue<DateTime>();
                    _appRestartEvents[svc] = q;
                }
                var effectiveNow = DateTime.UtcNow;
                q.Enqueue(effectiveNow);
                while (q.Count > 0 && effectiveNow - q.Peek() > window) q.Dequeue();
                overLimit = q.Count > limit;
                inMaintenance = effectiveNow < _obs.MaintenanceUntilUtc;
                if (overLimit && inMaintenance)
                {
                    q.Clear();
                    overLimit = false;
                }
                else if (overLimit)
                {
                    _obs.AppFailureRelinquishPending = true;
                    _obs.AppFailureReason = $"受控服务 [{svc}] 在 {window.TotalSeconds:0}s 内拉起 {q.Count} 次仍反复故障（本机重启无效）";
                }
            }
            if (inMaintenance)
            {
                if (DateTime.UtcNow - _lastMaintenanceAppLogUtc >= TimeSpan.FromSeconds(60))
                {
                    _lastMaintenanceAppLogUtc = DateTime.UtcNow;
                    _log.Warn($"维护模式内：受控服务 [{svc}] 反复未运行，不自动让位（维护结束后恢复判定）");
                }
                continue;
            }
            if (overLimit) return; // 已标记让位，本轮不再巡检后续服务
        }
    }

    /// <summary>
    /// 向对端取 /hotha/info：对端时钟（时间偏差告警）与协议版本。HTTP 应答不带报文校验码，
    /// 是滚动升级期间得知「对端是否为新版本」的唯一不打扰对端的途径。
    /// </summary>
    private async Task ProbePeerInfoAsync(CancellationToken ct)
    {
        try
        {
            var cfg = _cfg;
            var token = NodeStateStore.GetOrCreateToken().Token;
            var port = cfg.PeerTransferPort ?? cfg.TransferPort;
            if (port <= 0)
            {
                if (!_peerInfoFormatWarned)
                {
                    _peerInfoFormatWarned = true;
                    _log.Warn($"对端传输端口配置非法（PeerTransferPort/TransferPort={port}），时间偏差检测与协议版本探测未执行");
                }
                return;
            }
            // 超时用 WhenAny 兜底：net4x 上 HttpClient 的取消与超时在连接挂起时不可靠
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.Add("X-HotHA-Token", token);
            var t0 = DateTime.UtcNow;
            var responseTask = http.GetAsync($"http://{cfg.Peer.PeerAddress}:{port}/hotha/info", ct);
            if (await Task.WhenAny(responseTask, Task.Delay(TimeSpan.FromSeconds(7), ct)).ConfigureAwait(false) != responseTask)
            {
                Observe(responseTask);
                return;
            }
            using var resp = await responseTask.ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("protocolVersion", out var versionEl) && versionEl.TryGetInt32(out var version))
            {
                lock (_stateLock) _peerInfoProtocolVersion = version;
            }
            if (!doc.RootElement.TryGetProperty("serverTimeUtc", out var peerTimeEl) || !peerTimeEl.TryGetDateTime(out var peerTime)) return;
            // 偏差 = 对端时间 - 本地时间，扣除单程 RTT 一半（粗补偿足够告警精度）
            var rtt = DateTime.UtcNow - t0;
            var skew = peerTime - (t0 + TimeSpan.FromTicks(rtt.Ticks / 2));
            ReportTimeSkew(Math.Abs(skew.TotalSeconds));
        }
        catch (OperationCanceledException) { /* 停止 */ }
        catch (Exception ex) when (ex is UriFormatException or FormatException or InvalidOperationException)
        {
            if (_peerInfoFormatWarned) return;
            _peerInfoFormatWarned = true;
            _log.Warn($"对端信息探测的地址 / 应答无法解析（{_cfg.Peer.PeerAddress}:{_cfg.PeerTransferPort ?? _cfg.TransferPort}）: {ex.Message}——时间偏差检测未执行");
        }
        catch
        {
            // 对端不可达时不告警（心跳通道已覆盖可达性告警）
        }
    }

    /// <summary>时间偏差告警：>60s 每小时 Error 一次（附修复指引），>5s 每小时 Warn 一次（持续偏差不刷屏）。</summary>
    private void ReportTimeSkew(double absSeconds)
    {
        if (absSeconds <= 5) return;
        var hour = DateTime.UtcNow.Ticks / TimeSpan.TicksPerHour;
        if (Interlocked.Exchange(ref _lastTimeSkewAlertHour, hour) == hour) return;
        if (absSeconds > 60)
        {
            _log.Error($"双机时间偏差 {absSeconds:0}s 超过 60s——影响 binlog/WAL 一致性判断与证书校验。"
                + "请在两节点执行: w32tm /resync（或配置同一 NTP 源: w32tm /config /manualpeerlist:pool.ntp.org /syncfromflags:manual /update）");
        }
        else _log.Warn($"双机时间偏差 {absSeconds:0.0}s（>5s）。建议检查 NTP 同步（w32tm /query /status）");
    }

    /// <summary>周期健康自评估：全部同步任务 Error（存在任务且无一健康）、VIP 绑定失败、隔离自停态、受控服务没停下来、
    /// 上次变更以未预期异常结束、执行器故障——任一成立 → Degraded；全部消除 → Online。
    /// 同时刷新任务状态缓存（回切门控与快照外的判定读它）。</summary>
    private async Task HealthEvalAsync()
    {
        try
        {
            var jobs = _providerHost.GetAllStatuses();
            var allError = jobs.Count > 0 && jobs.All(j => j.State == "Error");
            NodeHealth newHealth;
            string cause;
            lock (_stateLock)
            {
                _jobStatusCache = jobs;
                var degraded =
                    _vipBindFailed ? "VIP 绑定失败"
                    : allError ? "全部同步任务 Error"
                    : _obs.Isolated ? "隔离自停（服务已停止、VIP 已释放）"
                    : _servicesStopPending ? "受控服务没能停下来"
                    : _promoteFailed ? "有任务数据升主失败"
                    : _transitionFaulted ? "上次角色变更异常结束"
                    : null;
                newHealth = degraded is null ? NodeHealth.Online : NodeHealth.Degraded;
                cause = degraded ?? "";
            }
            NodeHealth old;
            lock (_stateLock)
            {
                old = _health;
                if (newHealth != _health) _health = newHealth;
            }
            if (newHealth == old) return;
            if (newHealth == NodeHealth.Degraded) _log.Warn($"节点健康降级为 Degraded（{cause}）");
            else _log.Info("节点健康恢复为 Online");
        }
        catch (Exception ex)
        {
            _log.Warn($"健康评估异常: {ex.Message}");
        }
    }

    /// <summary>系统盘水位检查：双角色都查（本机走采样器，对端走心跳带回的值）；告警 1/小时限频，回落沿留痕。</summary>
    private void CheckDiskWatermark(DateTime now)
    {
        try
        {
            var threshold = _cfg.DiskWarnPercent;
            var hour = now.Ticks / TimeSpan.TicksPerHour;
            int? selfDisk = null;
            try { selfDisk = OsSample?.Invoke().Disk; } catch { /* 采样失败按未上报 */ }
            if (selfDisk is int sd && sd >= threshold)
            {
                if (Interlocked.Exchange(ref _lastSelfDiskWarnHour, hour) != hour)
                    _log.Warn($"本机系统盘空间水位异常：已用 {sd}% ≥ 阈值 {threshold}%——日志/种子/临时文件可能写满系统盘，请清理");
                _selfDiskWarnActive = true;
            }
            else if (_selfDiskWarnActive)
            {
                _selfDiskWarnActive = false;
                _lastSelfDiskWarnHour = -1;
                _log.Info($"本机系统盘水位恢复（已用 {selfDisk ?? 0}%，阈值 {threshold}%）");
            }

            int? peerDisk;
            lock (_stateLock) peerDisk = _obs.PeerDisk;
            if (peerDisk is int pd && pd >= threshold)
            {
                if (Interlocked.Exchange(ref _lastPeerDiskWarnHour, hour) != hour)
                    _log.Warn($"对端系统盘空间水位异常：已用 {pd}% ≥ 阈值 {threshold}%（心跳上报值），请检查对端");
                _peerDiskWarnActive = true;
            }
            else if (_peerDiskWarnActive && peerDisk is not null)
            {
                _peerDiskWarnActive = false;
                _lastPeerDiskWarnHour = -1;
                _log.Info("对端系统盘水位恢复");
            }
        }
        catch
        {
            // 水位检查不得反噬引擎循环
        }
    }

    private async Task ReconcileOnceAsync(bool peerOnline, CancellationToken ct)
    {
        NodeRole role;
        lock (_stateLock) role = _role;
        var cfg = _cfg;
        try
        {
            if (_providerHost is ISyncProviderHostEx ex)
                await ex.ReconcileAsync(cfg, role, peerOnline, ct).ConfigureAwait(false);
            else
                await _providerHost.ReconcileAsync(cfg, role, peerOnline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* 停止 / 热重载 */ }
        catch (Exception ex) { _log.Warn($"reconcile 异常: {ex.Message}"); }
    }

    /// <summary>观察一个不再等待的任务的异常，免得它以「未观察任务异常」的形式在稍后浮出来。</summary>
    private static void Observe(Task task)
    {
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }
}
