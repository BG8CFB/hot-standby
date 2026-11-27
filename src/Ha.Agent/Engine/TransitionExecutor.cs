using Ha.Core.Models;

namespace Ha.Agent.Engine;

/// <summary>
/// 一次角色变更请求。由三类入口产生：人工操作（控制管道线程）、对端指令（HTTP 线程）、RolePlanner 的自动决策
/// （引擎主循环）。入口只负责填这张单子并交给 <see cref="TransitionExecutor"/>，自己不执行任何角色动作。
/// </summary>
internal sealed class TransitionRequest
{
    public TransitionKind Kind { get; init; }
    /// <summary>触发原因（进事件日志与切换记录）。</summary>
    public string Reason { get; init; } = "";
    /// <summary>切换归因；None=本次变更不更新归因。</summary>
    public FailoverReason ReasonKind { get; init; } = FailoverReason.None;
    /// <summary>自动决策所依据的前提（不可逆点之前复核）。</summary>
    public DecisionBasis Basis { get; init; } = DecisionBasis.Commanded;
    /// <summary>请求发起时本机的角色（切换日志的 FromRole）。</summary>
    public NodeRole FromRole { get; init; } = NodeRole.Unknown;

    /// <summary>人工强制：越过副本守卫、滞后门控与 VIP 冲突探测（操作者自担数据面风险）。</summary>
    public bool Force { get; init; }
    /// <summary>不做接管守卫（协商当选、收回主角色、降备：此刻没有「在任主」可比对）。</summary>
    public bool SkipGuards { get; init; }
    /// <summary>不等追平（强制接管 / 收回主角色：本机数据即最新）。</summary>
    public bool SkipCatchUp { get; init; }
    /// <summary>追平失败即取消升主（计划内切换坚持 RPO=0）。</summary>
    public bool RequireCatchUp { get; init; }
    public TimeSpan? CatchUpBudget { get; init; }

    /// <summary>计划内切换的会话 id；null=非会话变更。</summary>
    public string? SessionId { get; init; }
    /// <summary>计划内切换——备机侧发起：先请求主机让出，到达不可逆点后本机再升主。</summary>
    public bool RequestPeerFirst { get; init; }
    /// <summary>旧式受令升主（无会话的对端指令）：代次对齐到对端下限，升主后的过渡窗口内仲裁与协调意图一致。</summary>
    public bool LegacyPeerDirected { get; init; }
    public bool RelinquishForNic { get; init; }
    /// <summary>来自对端指令或自动决策（维护模式不拒绝）；人工操作入口自行在维护规则外。</summary>
    public bool Automatic { get; init; }

    /// <summary>请求方需要在不可逆点就被通知（对端发起的切换：主机到达不可逆点即应答）。
    /// 变更体在让出主角色之后置位；在此之前变更失败则不会被置位。</summary>
    public TaskCompletionSource<bool>? Irreversible { get; init; }

    /// <summary>配置应用（<see cref="TransitionKind.ApplyConfig"/>）要生效的新配置与分级结论。</summary>
    public ClusterConfig? Config { get; init; }
    public ConfigReloadPlan? Plan { get; init; }

    public static string ActionName(TransitionKind kind) => kind switch
    {
        TransitionKind.Promote => "升主",
        TransitionKind.Demote => "降备",
        TransitionKind.SwitchoverOut => "计划内切换",
        TransitionKind.SwitchoverIn => "计划内切换",
        TransitionKind.Isolate => "隔离自停",
        TransitionKind.Recover => "恢复服务",
        TransitionKind.Relinquish => "让位",
        TransitionKind.Reclaim => "收回主角色",
        TransitionKind.ApplyConfig => "应用配置",
        _ => "角色变更",
    };

    /// <summary>该变更的目标角色（切换日志的 ToRole）。</summary>
    public NodeRole ToRole => Kind switch
    {
        TransitionKind.Promote or TransitionKind.SwitchoverIn or TransitionKind.Reclaim or TransitionKind.Recover => NodeRole.Primary,
        TransitionKind.Demote or TransitionKind.SwitchoverOut or TransitionKind.Relinquish => NodeRole.Standby,
        _ => FromRole, // 隔离自停不改角色
    };
}

/// <summary>
/// 一次变更的执行上下文：执行器在变更开始时创建，变更过程只经由它读取消令牌、申报步骤进度。
/// 步骤进度同时写切换日志（崩溃后可知做到哪一步）并更新快照里的 Transition 描述。
/// </summary>
internal sealed class TransitionContext
{
    private readonly TransitionJournal _journal;
    private readonly Action<string?> _setDescription;
    private string[] _steps = Array.Empty<string>();

    internal TransitionContext(TransitionRequest request, CancellationToken token, TransitionJournal journal,
        Action<string?> setDescription)
    {
        Request = request;
        Token = token;
        _journal = journal;
        _setDescription = setDescription;
    }

    public TransitionRequest Request { get; }
    /// <summary>引擎停止（含热重载）时取消。不可逆点之后不再响应它——变更必须做完。</summary>
    public CancellationToken Token { get; }

    /// <summary>引擎正在停止：可中断的等待应立即结束，且不得再做「回滚到原角色」的副作用。</summary>
    public bool Stopping => Token.IsCancellationRequested;

    /// <summary>申报本次变更的步骤名（按执行顺序）。</summary>
    public void DeclareSteps(params string[] steps)
    {
        _steps = steps;
        Describe(0, "");
    }

    /// <summary>进入第 step（从 1 起）步：写切换日志并更新快照描述。</summary>
    public void Advance(int step, long? epoch = null)
    {
        var name = step >= 1 && step <= _steps.Length ? _steps[step - 1] : "";
        _journal.Update(string.IsNullOrEmpty(name) ? $"Step{step}" : name, epoch);
        Describe(step, name);
    }

    /// <summary>步骤序列之外的过程说明（回滚、收回主角色等）。</summary>
    public void Note(string journalStep, string description)
    {
        _journal.Update(journalStep);
        _setDescription(description);
    }

    private void Describe(int step, string name)
    {
        _setDescription(_steps.Length == 0
            ? $"{TransitionRequest.ActionName(Request.Kind)}中"
            : $"{TransitionRequest.ActionName(Request.Kind)}中：第 {step}/{_steps.Length} 步 {name}".TrimEnd());
    }
}

/// <summary>一次变更的结束通知：请求与结果（null=成功）。</summary>
internal sealed class TransitionCompletedEventArgs : EventArgs
{
    public TransitionCompletedEventArgs(TransitionRequest request, string? error, bool unexpected)
    {
        Request = request;
        Error = error;
        Unexpected = unexpected;
    }

    public TransitionRequest Request { get; }
    public string? Error { get; }
    /// <summary>以未预期异常结束（变更体没有把系统带回确定状态）。</summary>
    public bool Unexpected { get; }
}

/// <summary>
/// 串行执行器：任何时刻至多一个角色变更在执行。单消费者跑在专属长驻线程上（不占线程池）——
/// 队列的唤醒与出队不受线程池饱和影响；变更体内各个 await 的续体仍在线程池上运行。
/// 提交策略：自动决策在忙时直接丢弃（决策是电平触发的，下一节拍会重新判定）；人工 / 对端指令在忙时被明确拒绝
/// （同一时刻只接受一个变更），后来的操作者得到可读原因。全程兜底 try/catch：未预期异常必须进事件日志并把
/// 节点置 Degraded，快照透出 TransitionError；执行器线程因故障退出时同样可见（<see cref="Faulted"/>）。
/// </summary>
internal sealed class TransitionExecutor : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly Thread _thread;
    private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<TransitionContext, Task<string?>> _handler;
    private readonly Action<TransitionCompletedEventArgs> _onCompleted;
    private readonly Action<string> _logError;
    private readonly TransitionJournal _journal;
    private readonly CancellationToken _stopToken;

    private TransitionRequest? _pending;
    private TaskCompletionSource<string?>? _pendingResult;
    private CancellationTokenSource? _currentCts;
    private TransitionRequest? _current;
    private string? _description;
    private volatile bool _stopping;
    private int _busy;

    internal TransitionExecutor(Func<TransitionContext, Task<string?>> handler, TransitionJournal journal,
        Action<TransitionCompletedEventArgs> onCompleted, Action<string> logError, CancellationToken stopToken)
    {
        _handler = handler;
        _journal = journal;
        _onCompleted = onCompleted;
        _logError = logError;
        _stopToken = stopToken;
        _thread = new Thread(Loop) { IsBackground = true, Name = "hotha-transition" };
        _thread.Start();
    }

    /// <summary>有变更在执行或已排队。</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _busy == 1 || _pending is not null; }
    }

    /// <summary>正在执行的是一个由人（操作者 / 对端指令）发起的变更。为真时别的人工操作不得插入，
    /// 立即拒绝；为假而忙（协商、自动接管之类的自动变更在收尾）时调用方可以等它一小会儿。</summary>
    public bool BusyWithUserInitiated
    {
        get { lock (_gate) return _busy == 1 && _current is not null && !_current.Automatic; }
    }

    /// <summary>正在执行的变更的人可读进度；空闲为 null。</summary>
    public string? CurrentDescription
    {
        get { lock (_gate) return _description; }
    }

    /// <summary>执行器线程已退出（引擎停止或故障）。停止流程之外退出即故障，引擎据此告警。</summary>
    public bool Faulted => _exited.Task.IsCompleted && !_stopping;

    /// <summary>
    /// 提交一个变更。返回 null=已受理；否则=未受理的原因（执行器忙 / 引擎已停止）。
    /// 需要结果的调用方传 result（变更结束时完成，结果为 null=成功或中文原因）。
    /// </summary>
    internal string? Submit(TransitionRequest request, out Task<string?>? result)
    {
        lock (_gate)
        {
            result = null;
            if (_stopping) return "引擎已停止，变更未执行";
            if (_busy == 1 || _pending is not null)
            {
                var doing = _description ?? $"正在排队的{_pending?.Kind.ToString() ?? "变更"}";
                return $"已有角色变更进行中（{doing}），本次操作未执行，请稍后重试";
            }

            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = request;
            _pendingResult = tcs;
            result = tcs.Task;
            _wake.Release();
            return null;
        }
    }

    /// <summary>
    /// 停止：取消在途变更并等它结束（宽限 grace 内；超时不强杀线程，停止流程照常继续做清理）。
    /// 已排队未开始的变更以「引擎已停止」结束。
    /// </summary>
    internal async Task StopAsync(TimeSpan grace)
    {
        lock (_gate)
        {
            if (!_stopping)
            {
                _stopping = true;
                var queued = _pendingResult;
                _pending = null;
                _pendingResult = null;
                if (queued is not null) queued.TrySetResult("引擎已停止，变更未执行");
                var cts = _currentCts;
                if (cts is not null) { try { cts.Cancel(); } catch { /* 已释放 */ } }
                _wake.Release();
            }
        }
        if (_exited.Task.IsCompleted) return;
        var timeout = Task.Delay(grace);
        if (await Task.WhenAny(_exited.Task, timeout).ConfigureAwait(false) != _exited.Task)
            _logError($"角色变更执行器在 {grace.TotalSeconds:0}s 宽限内未结束（在途变更卡在某一步），停止流程不再等待");
    }

    private void Loop()
    {
        try
        {
            while (true)
            {
                _wake.Wait();
                TransitionRequest request;
                TaskCompletionSource<string?>? result;
                CancellationTokenSource cts;
                lock (_gate)
                {
                    while (_wake.CurrentCount > 0) _wake.Wait(0); // 合并多次唤醒
                    if (_pending is null)
                    {
                        if (_stopping) return;
                        continue;
                    }
                    request = _pending;
                    result = _pendingResult;
                    _pending = null;
                    _pendingResult = null;
                    cts = _currentCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
                    _current = request;
                    _busy = 1;
                    _description = $"{TransitionRequest.ActionName(request.Kind)}中";
                }

                string? outcome;
                var unexpected = false;
                try
                {
                    var id = request.SessionId ?? Guid.NewGuid().ToString("N");
                    _journal.Begin(new TransitionJournalEntry
                    {
                        Id = id,
                        Kind = request.Kind.ToString(),
                        FromRole = request.FromRole.ToString(),
                        ToRole = request.ToRole.ToString(),
                    });
                    var ctx = new TransitionContext(request, cts.Token, _journal, d =>
                    {
                        lock (_gate) _description = d;
                    });
                    outcome = _handler(ctx).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    outcome = "变更已被取消（引擎停止或热重载）";
                }
                catch (Exception ex)
                {
                    unexpected = true;
                    outcome = $"角色变更执行异常（{request.Kind}）: {ex.Message}";
                    _logError($"{outcome}——节点置 Degraded，请检查日志；切换日志保留至下一次成功变更或重启清理。{ex}");
                }
                finally
                {
                    lock (_gate)
                    {
                        if (!unexpected) _journal.Clear(); // 成功或已回滚；未预期异常保留日志供重启时收敛
                        _currentCts = null;
                        _current = null;
                        cts.Dispose();
                        _busy = 0;
                        _description = null;
                    }
                }

                result?.TrySetResult(outcome);
                try { _onCompleted(new TransitionCompletedEventArgs(request, outcome, unexpected)); }
                catch (Exception ex) { _logError($"变更结束回调异常: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            // 执行器线程自身故障（不应发生）：必须可见。引擎主循环据 Faulted 告警并Degraded
            _logError($"角色变更执行器线程异常退出: {ex}——本节点不再执行任何角色变更，请重启 HotHA 服务");
        }
        finally
        {
            lock (_gate)
            {
                _pendingResult?.TrySetResult("引擎已停止，变更未执行");
                _pending = null;
                _busy = 0;
            }
            _exited.TrySetResult(true);
        }
    }

    /// <summary>无托管资源需要释放；信号量刻意不释放——宽限超时后仍在途的变更返回时，执行器线程还会回到等待，
    /// 释放会让它抛 ObjectDisposedException 并被误报为「执行器故障」。</summary>
    public void Dispose()
    {
    }
}
