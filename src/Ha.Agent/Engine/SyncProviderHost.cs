using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Agent.Composition;

namespace Ha.Agent.Engine;

/// <summary>
/// Provider 托管器：加载所有 SyncJob 对应的 Provider，统一驱动生命周期。
/// 模块化核心：引擎不认识 MySQL/SQLServer/文件，只认识 ISyncProvider。
/// </summary>
public interface ISyncProviderHost
{
    /// <summary>按配置重建任务运行时（引擎启动或 config.save 热加载时调用）。</summary>
    Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct);

    /// <summary>所有任务升主。</summary>
    Task PromoteAllAsync();

    /// <summary>所有任务降级（参数=新主地址）。</summary>
    Task DemoteAllAsync(string newPrimaryAddress);

    /// <summary>故障接管前的尽力追平（只等 WaitForCatchUpOnFailover=true 的任务）。
    /// 返回未能在预算内追平的任务名清单（空=全部追平/无任务需等待）——故障接管按可用性优先忽略该结果。</summary>
    Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget);

    /// <summary>暂停所有任务（暂停/维护模式用）。</summary>
    Task PauseAllAsync();

    /// <summary>恢复所有任务。</summary>
    Task ResumeAllAsync(NodeRole role);

    /// <summary>Provider 运行时是否已构建完成（引擎协商后异步构建，切换前需等待）。</summary>
    bool IsBuilt { get; }

    /// <summary>
    /// 周期 reconcile（双职责）：① 主侧种子复核/重推（InitialSyncDone=false 或对端无副本——
    /// IPeerReplicaProbe；对端离线时整段跳过防空转）；② 双角色自愈——构建期瞬态校验失败
    /// （如 MySQL 未就绪）而从未 StartAsync 的任务重试启动。幂等：DB 重新种子 / Files 全量比对天然幂等。
    /// </summary>
    Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline = true);

    /// <summary>等待 Provider 构建完成（首次 Rebuild 在后台执行，大库 InitialSync 可达小时级）；超时返回 false（可用性优先，切换继续）。</summary>
    Task<bool> WaitBuiltAsync(TimeSpan timeout);

    /// <summary>
    /// 接管前置校验（引擎阻断空库升主用）：逐任务询问 Provider「本侧数据副本是否就绪可升主」，
    /// 返回未就绪的 (任务名, 原因) 列表；空列表=全部就绪。配置中启用却没有运行时的任务同样报未就绪
    /// （无可用 Provider / 运行时尚未构建完成）——「没有运行时」不等于「无数据可丢」。
    /// </summary>
    IReadOnlyList<(string JobName, string Reason)> ReplicaUnready();

    /// <summary>
    /// 回切/倒换前偏差检测：逐任务收集被动侧相对权威侧的
    /// 偏差文件清单。DivergentFiles=null 表示该任务检测不可用（引擎按「未知=阻断」处理）；
    /// 未实现 ISwitchDivergenceProbe 的任务（数据库类——收敛由水位门控表达）记 0。
    /// </summary>
    Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default);

    Task StopAllAsync();

    List<SyncJobStatus> GetAllStatuses();

    /// <summary>暂停单个任务（数据菜单「完全镜像▶暂停」per-JobId 语义）。返回错误或 null（任务不存在/暂停异常）。</summary>
    Task<string?> PauseJobAsync(string jobId);

    /// <summary>恢复单个任务（按当前角色重启）。返回错误或 null。</summary>
    Task<string?> ResumeJobAsync(string jobId, NodeRole role);

    /// <summary>
    /// 接管数据新鲜度聚合查询（patroni maximum_lag_on_failover 对标）：逐任务调用实现了
    /// IReplicaLagProbe 的 Provider 取滞后状态；未实现该能力的任务返回 Implemented=false（引擎跳过）。
    /// 查询异常按「检测异常」返回（引擎按阻断处理——宁可不接管也不赌数据面，与 ReplicaUnready 同口径）。
    /// </summary>
    IReadOnlyList<ReplicaLagState> GetReplicaLags();

    /// <summary>
    /// 手动校验单个任务：支持 IVerifyDifferences 的任务给出双向差异报告；
    /// 只支持 ISwitchDivergenceProbe 的任务比对被动侧差异文件；数据库任务走 GetStatus 水位/副本状态检查。
    /// 结果行经事件日志透出给 GUI 在线消息。支持 ct 取消（job.verify.stop）。
    /// </summary>
    Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct);
}

/// <summary>
/// 宿主的扩展能力（计划内切换、任务原地热重载、可取消的 reconcile）。独立成接口而不是加在
/// <see cref="ISyncProviderHost"/> 上，是为了不破坏既有实现与测试替身；引擎按能力探测：
/// 未实现本接口的宿主被视为「无需静默」（排空直接成功，引擎在事件日志里注明），追平与 reconcile 走旧入口。
/// </summary>
public interface ISyncProviderHostEx : ISyncProviderHost
{
    /// <summary>
    /// 计划内切换的预排空（冻结之前、应用仍在写）：对全部任务做一次尽力追赶。返回没能在预算内追平的任务名——
    /// 只是信息，调用方不因此回滚（这一段的目的就是把滞后压小，让随后停业务后的终排空只剩几秒）。
    /// </summary>
    Task<IReadOnlyList<string>> PreDrainAllAsync(TimeSpan budget, CancellationToken ct);

    /// <summary>计划内切换第一步：冻结本机写入（实现了 IPlannedSwitchoverHook 的任务）。返回冻结失败的任务名。</summary>
    Task<IReadOnlyList<string>> FreezeAllAsync(CancellationToken ct);

    /// <summary>计划内切换：把截至当前的本机变更全部送达对端并确认（整体预算，各任务共享同一截止时刻）。返回未排空的任务名。</summary>
    Task<IReadOnlyList<string>> DrainAllAsync(TimeSpan totalBudget, CancellationToken ct);

    /// <summary>
    /// 所有任务升主，并把升主失败的任务名回报给调用方（<see cref="ISyncProviderHost.PromoteAllAsync"/> 只记日志）：
    /// 单个任务升主失败时节点带着「某任务不可写 / 方向未翻转」对外服务，必须进快照与健康评估。
    /// </summary>
    Task<IReadOnlyList<string>> PromoteAllReportingFailuresAsync();

    /// <summary>解除冻结（切换中止回滚，或切换完成后的收尾）。返回解除失败的任务名。</summary>
    Task<IReadOnlyList<string>> UnfreezeAllAsync(CancellationToken ct);

    /// <summary>计划内切换升主前的最终追平：全部任务（不看 WaitForCatchUpOnFailover 开关），整体预算并行分配。
    /// 返回未追平的任务名。</summary>
    Task<IReadOnlyList<string>> CatchUpAllForSwitchoverAsync(TimeSpan budget, CancellationToken ct);

    /// <summary>可取消的 reconcile：ct 取消（引擎停止 / 热重载）时立即返回，不等待在途的种子。</summary>
    Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline, CancellationToken ct);

    /// <summary>
    /// 只改了同步任务时的原地重载：停掉被删除 / 被禁用 / 定义变了的任务，启动新增的；角色不变，
    /// 定义未变的任务运行时不被打断（VIP 与心跳不受影响）。
    /// </summary>
    Task ReloadJobsAsync(ClusterConfig cfg, NodeRole role, CancellationToken ct);

    /// <summary>处于用户暂停态的任务 Id（快照标出「以下任务处于暂停」）。</summary>
    IReadOnlyList<string> PausedJobIds();

    /// <summary>Provider 级的跨任务联合校验（如文件任务目标目录重叠而源目录不同）。返回冲突说明；空=通过。</summary>
    IReadOnlyList<string> ValidateJobSet(ClusterConfig cfg);

    /// <summary>异步的滞后聚合（语义同 <see cref="ISyncProviderHost.GetReplicaLags"/>，不在调用线程上同步等待 Provider）。</summary>
    Task<IReadOnlyList<ReplicaLagState>> GetReplicaLagsAsync(CancellationToken ct);

    /// <summary>
    /// 人工「完全镜像」：Provider 支持时以本机为准全量推送并清除来历不明条目，Handled=true；
    /// 否则 Handled=false（引擎回退到「置待重种子 + reconcile」）。Error=null 表示已执行。
    /// </summary>
    Task<(bool Handled, string? Error)> FullMirrorAsync(string jobId, CancellationToken ct);
}

/// <summary>接管数据新鲜度门控的单任务滞后状态（引擎按 ISyncProviderHost.GetReplicaLags 聚合消费）。
/// Implemented=false=Provider 无 IReplicaLagProbe 能力（不参与门控）；三值语义见 IReplicaLagProbe 注释。</summary>
public sealed record ReplicaLagState(string JobName, bool Implemented, TimeSpan? Lag, string? BlockReason);

/// <summary>手动校验结果。Error=null 表示校验已执行；Ok=无差异/水位健康；Lines=报告行（逐行进事件日志）。</summary>
public sealed class JobVerifyResult
{
    public string? Error { get; set; }
    public string JobName { get; set; } = "";
    public bool Ok { get; set; }
    public List<string> Lines { get; set; } = new();
}

/// <summary>默认实现：一 job 一 runtime，工厂来自 DI（Ha.Agent 组合根注册三种 Provider）。</summary>
public sealed class SyncProviderHost : ISyncProviderHostEx
{
    private readonly ISyncProviderFactory _factory;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> _runtimes = new();
    /// <summary>最近一次构建所依据的任务定义（「配置中启用却无运行时」的判定与原地热重载的比对基准）。</summary>
    private List<SyncJobDefinition> _cfgJobs = new();
    /// <summary>已成功 StartAsync 的任务 Id（构建期清空；reconcile 双角色自愈用它识别「构建期瞬态失败、至今未启动」的任务）。</summary>
    private readonly HashSet<string> _startedIds = new(StringComparer.Ordinal);
    /// <summary>主角色下「该做种子而没做成」（构建期种子失败或尚未执行）的任务：自愈分支不得把它们以主角色直接启动成「已追平」。</summary>
    private readonly HashSet<string> _seedPendingIds = new(StringComparer.Ordinal);
    /// <summary>用户暂停态（跨引擎热重载在宿主实例内保持）。</summary>
    private readonly HashSet<string> _pausedIds = new(StringComparer.Ordinal);
    private bool _pauseAll;
    /// <summary>构建完成信号，按构建代次重建：每次 Rebuild 换一个新的，WaitBuiltAsync 等待当前代次。</summary>
    private TaskCompletionSource<bool> _built = NewSignal();
    /// <summary>同一时刻只允许一次 Rebuild / ReloadJobs（后台构建与热重载撞车时后到者排队）。</summary>
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private int _started; // 0=未启动过 1=进行中 2=完成
    private readonly Dictionary<string, (string Message, DateTime LoggedUtc)> _pendingSeedLogs = new(StringComparer.Ordinal);

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously); // net4x 无非泛型 TCS；Task 仅作完成信号，bool 占位

    public bool IsBuilt => Volatile.Read(ref _started) == 2;

    public SyncProviderHost(ISyncProviderFactory factory, Action<string> log)
    {
        _factory = factory;
        _log = log;
    }

    /// <summary>等待当前构建代次完成。每次 Rebuild 都会换一个新的完成信号——热重载中的重建同样可等，
    /// 不再出现「首次构建之后的等待立即返回」。超时返回 false。</summary>
    public async Task<bool> WaitBuiltAsync(TimeSpan timeout)
    {
        var signal = Volatile.Read(ref _built).Task;
        if (signal.IsCompleted) return true;
        var done = await Task.WhenAny(signal, Task.Delay(timeout)).ConfigureAwait(false);
        return done == signal;
    }

    public async Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct)
    {
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _started, 1);
            Volatile.Write(ref _built, NewSignal());
            try
            {
                await StopAllAsync().ConfigureAwait(false);
                lock (_lock)
                {
                    _startedIds.Clear();
                    _seedPendingIds.Clear();
                }
                var enabled = cfg.SyncJobs.Where(j => j.Enabled).ToList();
                var list = new List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)>();
                foreach (var job in enabled)
                {
                    var provider = _factory.Resolve(job.Kind);
                    if (provider is null)
                    {
                        _log($"同步任务 [{job.Name}] 类型 {job.Kind} 无可用 Provider，跳过——该任务的数据不会被同步，接管守卫将按未就绪阻断");
                        continue;
                    }
                    list.Add((job, provider, new CancellationTokenSource()));
                }
                lock (_lock)
                {
                    _runtimes = list;
                    _cfgJobs = enabled;
                }

                foreach (var (job, provider, cts) in list)
                {
                    try
                    {
                        var verr = provider.ValidateSettings(job, currentRole == NodeRole.Primary);
                        if (verr is not null)
                        {
                            _log($"同步任务 [{job.Name}] 配置校验失败: {verr}");
                            await EnterStandbySafeStateAsync(provider, job, currentRole, cts.Token).ConfigureAwait(false);
                            continue;
                        }
                        if (currentRole == NodeRole.Primary)
                        {
                            // 主节点：先做种子（若未做过）再开增量
                            var st = provider.GetStatus(job.Id);
                            if (!st.InitialSyncDone)
                            {
                                _log($"同步任务 [{job.Name}] 开始初始全量同步…");
                                var err = await provider.InitialSyncAsync(job, NodeRole.Primary, cts.Token).ConfigureAwait(false);
                                if (IsInitialSyncPending(provider, job, err))
                                {
                                    // 已排期 / 进行中（如文件任务等低峰窗口）：由 Provider 的运行时自行完成，不算失败
                                    LogPendingSeed(job.Name, err!);
                                }
                                else if (err is not null)
                                {
                                    _log($"同步任务 [{job.Name}] 初始同步失败: {err}");
                                    lock (_lock) _seedPendingIds.Add(job.Id);
                                    continue;
                                }
                                else _log($"同步任务 [{job.Name}] 初始全量同步完成");
                            }
                        }
                        await provider.StartAsync(job, currentRole, cts.Token).ConfigureAwait(false);
                        lock (_lock) _startedIds.Add(job.Id);
                        _log($"同步任务 [{job.Name}] 已启动（角色 {currentRole}）");
                        if (IsUserPaused(job.Id))
                        {
                            await provider.StopAsync(job).ConfigureAwait(false); // 暂停态跨热重载保持
                            lock (_lock) _startedIds.Remove(job.Id);
                            _log($"任务 [{job.Name}] 处于用户暂停状态，未随重建启动");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log($"同步任务 [{job.Name}] 启动异常: {ex.Message}");
                    }
                }
                Volatile.Write(ref _started, 2);
            }
            finally
            {
                Volatile.Read(ref _built).TrySetResult(true); // 构建失败也放行等待者（切换可用性优先）
            }
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    /// <summary>
    /// InitialSyncAsync 返回非 null 时区分「失败」与「已排期 / 进行中」：Provider 没有报 Error 状态、也没有记录错误文本，
    /// 说明这一轮只是没到执行时机（如文件任务的业务低峰窗口）或正在后台执行——引擎不得当失败去重试或告警。
    /// </summary>
    private static bool IsInitialSyncPending(ISyncProvider provider, SyncJobDefinition job, string? err)
    {
        if (err is null) return false;
        try
        {
            var st = provider.GetStatus(job.Id);
            return st.State != "Error" && string.IsNullOrEmpty(st.LastError);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>「已排期 / 进行中」只在不同文案或间隔 10 分钟以上时记一次，避免每轮 reconcile 刷同一条。</summary>
    private void LogPendingSeed(string jobName, string message)
    {
        var now = DateTime.UtcNow;
        string? toLog;
        lock (_lock)
        {
            toLog = _pendingSeedLogs.TryGetValue(jobName, out var last) && last.Message == message
                    && now - last.LoggedUtc < TimeSpan.FromMinutes(10)
                ? null
                : message;
            if (toLog is not null) _pendingSeedLogs[jobName] = (message, now);
        }
        if (toLog is not null) _log($"同步任务 [{jobName}] 初始全量同步已排期或进行中: {toLog}");
    }

    /// <summary>DBM-11：备机角色下校验不过的任务不会被启动，副本可能仍可写——Provider 提供了收敛能力时把实例收敛为只读。</summary>
    private static async Task EnterStandbySafeStateAsync(ISyncProvider provider, SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role == NodeRole.Primary || provider is not IStandbySafeState safe) return;
        try
        {
            await safe.EnterStandbySafeStateAsync(job, ct).ConfigureAwait(false);
        }
        catch
        {
            // 尽力而为：收敛失败只留痕给 Provider 自己，不得让整个构建中断
        }
    }

    private bool IsUserPaused(string jobId)
    {
        lock (_lock) return _pauseAll || _pausedIds.Contains(jobId);
    }

    /// <summary>
    /// 所有任务升主 = PromoteAsync + StartAsync(Primary)。
    /// 第二步是方向翻转的关键：Files Provider 依赖 StartAsync(role) 重启推送方向，
    /// DB Provider 依赖它重启监控循环（实测教训：漏掉此步 → 接管后新主文件任务永不推送）。
    /// </summary>
    public async Task PromoteAllAsync() => await PromoteAllReportingFailuresAsync().ConfigureAwait(false);

    /// <summary>所有任务升主；单个任务的失败（PromoteAsync 报错或抛异常）记入返回清单，任务仍按主角色启动——
    /// 返回清单交给引擎进快照与健康评估，不再只有一行日志。</summary>
    public async Task<IReadOnlyList<string>> PromoteAllReportingFailuresAsync()
    {
        var failed = new List<string>();
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                var err = await provider.PromoteAsync(job).ConfigureAwait(false);
                if (err is not null)
                {
                    failed.Add(job.Name);
                    _log($"任务 [{job.Name}] 升主失败: {err}");
                }
                await provider.StartAsync(job, NodeRole.Primary, cts.Token).ConfigureAwait(false);
                _log($"任务 [{job.Name}] 已以主角色重启");
            }
            catch (Exception ex)
            {
                failed.Add(job.Name);
                _log($"任务 [{job.Name}] Promote 异常: {ex.Message}");
            }
        }
        return failed;
    }

    /// <summary>所有任务降级 = DemoteAsync + StartAsync(Standby)（原因同 PromoteAllAsync）。</summary>
    public async Task DemoteAllAsync(string newPrimaryAddress)
    {
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                var err = await provider.DemoteAsync(job, newPrimaryAddress).ConfigureAwait(false);
                if (err is not null) _log($"任务 [{job.Name}] 降级失败: {err}");
                await provider.StartAsync(job, NodeRole.Standby, cts.Token).ConfigureAwait(false);
                _log($"任务 [{job.Name}] 已以备角色重启");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] Demote 异常: {ex.Message}"); }
        }
    }

    // ---------------- 计划内切换钩子 ----------------

    /// <summary>对每个任务执行计划内切换的冻结 / 解冻钩子。未实现 IPlannedSwitchoverHook 的 Provider 视为「无需静默」，静默跳过。
    /// 返回失败的任务名。</summary>
    private async Task<IReadOnlyList<string>> ForEachHookAsync(
        Func<SyncJobDefinition, IPlannedSwitchoverHook, Task<string?>> action, string what)
    {
        var failed = new List<string>();
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            try
            {
                if (provider is not IPlannedSwitchoverHook hook) continue;
                var err = await action(job, hook).ConfigureAwait(false);
                if (err is not null)
                {
                    failed.Add(job.Name);
                    _log($"任务 [{job.Name}]{what}失败: {err}");
                }
            }
            catch (OperationCanceledException)
            {
                failed.Add(job.Name);
            }
            catch (Exception ex)
            {
                failed.Add(job.Name);
                _log($"任务 [{job.Name}] {what}异常: {ex.Message}");
            }
        }
        return failed;
    }

    public Task<IReadOnlyList<string>> FreezeAllAsync(CancellationToken ct) =>
        ForEachHookAsync((job, hook) => hook.FreezeWritesAsync(job, ct), "冻结写入");

    /// <summary>
    /// 预排空（应用不停）：全部任务并行做一次尽力追赶，共享同一截止时刻。没追平只回报，不算失败。
    /// 未实现 IPlannedSwitchoverHook 的 Provider 没有「追赶」动作可做（它的常规同步本来就在跑），跳过。
    /// </summary>
    public Task<IReadOnlyList<string>> PreDrainAllAsync(TimeSpan budget, CancellationToken ct) =>
        DrainAsync(budget, ct, preDrain: true);

    /// <summary>终排空（已冻结、已停业务）：全部任务并行排空，共享同一截止时刻——N 个任务的总耗时仍是 budget，不是 N×budget。</summary>
    public Task<IReadOnlyList<string>> DrainAllAsync(TimeSpan totalBudget, CancellationToken ct) =>
        DrainAsync(totalBudget, ct, preDrain: false);

    private async Task<IReadOnlyList<string>> DrainAsync(TimeSpan budget, CancellationToken ct, bool preDrain)
    {
        if (budget <= TimeSpan.Zero) return Array.Empty<string>();
        var runtimes = SnapshotRuntimes();
        var targets = new List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)>();
        foreach (var rt in runtimes)
        {
            if (rt.Provider is IPlannedSwitchoverHook)
            {
                targets.Add(rt);
                continue;
            }
            // 未实现钩子的 Provider 视为「无需静默」：终排空时必须注明切换可能丢失最后一批变更（预排空只是尽力追赶，不必再说）
            if (!preDrain)
                _log($"任务 [{rt.Job.Name}] 的 Provider 不支持排空，切换可能丢失最后一批变更（该任务按无需静默处理）");
        }
        var notDrained = new List<string>();
        if (targets.Count == 0) return notDrained;
        var deadline = DateTime.UtcNow + budget;
        await Task.WhenAll(targets.Select(async rt =>
        {
            // 各任务同时起跑，每个拿到的是「此刻到截止时刻」的剩余预算：整体耗时以 budget 封顶
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                lock (notDrained) notDrained.Add(rt.Job.Name);
                return;
            }
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
                var err = await ((IPlannedSwitchoverHook)rt.Provider).DrainToPeerAsync(rt.Job, remaining, linked.Token).ConfigureAwait(false);
                if (err is null) return;
                lock (notDrained) notDrained.Add(rt.Job.Name);
                _log(preDrain
                    ? $"任务 [{rt.Job.Name}] 预排空：{budget.TotalSeconds:0}s 内未追平（{err}）——业务未中断，继续切换流程"
                    : $"任务 [{rt.Job.Name}] 排空失败: {err}");
            }
            catch (OperationCanceledException)
            {
                lock (notDrained) notDrained.Add(rt.Job.Name);
            }
            catch (Exception ex)
            {
                lock (notDrained) notDrained.Add(rt.Job.Name);
                _log($"任务 [{rt.Job.Name}] {(preDrain ? "预排空" : "排空")}异常: {ex.Message}");
            }
        })).ConfigureAwait(false);
        return notDrained;
    }

    public Task<IReadOnlyList<string>> UnfreezeAllAsync(CancellationToken ct) =>
        ForEachHookAsync((job, hook) => hook.UnfreezeWritesAsync(job, ct), "解除冻结");

    /// <summary>暂停所有任务（Files 停消费不停 Watcher；DB 置 Paused 状态抑制告警——不动原生复制通道，诚实边界见设计文档）。</summary>
    public async Task PauseAllAsync()
    {
        lock (_lock) _pauseAll = true;
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            try
            {
                await provider.StopAsync(job).ConfigureAwait(false);
                lock (_lock)
                {
                    _pausedIds.Add(job.Id);
                    _startedIds.Remove(job.Id);
                }
                _log($"任务 [{job.Name}] 已暂停");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] 暂停异常: {ex.Message}"); }
        }
    }

    /// <summary>恢复所有任务（按当前角色重新 StartAsync）；清除全部暂停标记。
    /// 未处于暂停态的任务跳过——「PauseAll → ResumeJob(X) → ResumeAll」这类序列里 X 已被单独恢复，
    /// 再次 StartAsync 会给它起第二个监控循环（StartAsync 不要求可重入，与 ResumeJobAsync 同一防护）。</summary>
    public async Task ResumeAllAsync(NodeRole role)
    {
        lock (_lock)
        {
            _pauseAll = false;
            _pausedIds.Clear();
        }
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            lock (_lock)
            {
                if (_startedIds.Contains(job.Id)) continue;
            }
            try
            {
                await provider.StartAsync(job, role, cts.Token).ConfigureAwait(false);
                lock (_lock) _startedIds.Add(job.Id);
                _log($"任务 [{job.Name}] 已恢复（角色 {role}）");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] 恢复异常: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 周期 reconcile 实现（引擎每 60s 在后台调用；ct 取消即返回）。
    /// 主侧：对 InitialSyncDone=false 的任务 Validate → InitialSync → StartAsync；InitialSyncDone=true 的任务经
    /// IPeerReplicaProbe 复核对端是否真有副本。补 StartAsync 是必须的：这些任务在 Rebuild 时因 Validate/InitialSync
    /// 失败被 continue 跳过、从未启动；而运行中把标记回置 false 的任务（如 SQL 链断洞）重新种子后也需要按主角色重启。
    /// 双角色自愈：只启动「主角色下已有完成种子标记」或「备角色」的未启动任务——主角色下种子没做成的任务
    /// 若在此以主角色启动，会以「已追平」示人而其实一份副本都没推过。
    /// </summary>
    public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline = true) =>
        ReconcileAsync(cfg, role, peerOnline, CancellationToken.None);

    public async Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline, CancellationToken ct)
    {
        // 主侧种子复核/重推（仅主角色且对端在线——种子产物注定要给对端消费，对端离线期空转只烧 CPU/IO）
        if (role == NodeRole.Primary && peerOnline)
        {
            foreach (var (job, provider, cts) in SnapshotRuntimes())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (Ha.Core.Support.NodeStateStore.GetInitialSyncDone(job.Id))
                    {
                        // 复核（Hyper-V 矩阵实测缺陷）：主侧自身标记=true 不代表对端有副本——
                        // failover 后新主标记为真，而空手归队的新备既无种子可等也无 rewind 时机，
                        // 只看自身标记会让新备永久停在无副本状态（守卫随之永久阻断其接管）。
                        // 实现了 IPeerReplicaProbe 的 Provider（PG/MySQL）据实探测对端，无副本即重推种子。
                        if (provider is not IPeerReplicaProbe probe) continue;
                        bool peerHas;
                        try { peerHas = await probe.PeerHasReplicaAsync(job, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception pex)
                        {
                            // 探测自身异常：宁可不重种子也不误触发全量推送（2026-10-24 实测教训：
                            // 静默吞掉会把「探测链路故障」伪装成「对端无副本」，掩盖真实异常）
                            _log($"任务 {job.Name} 对端副本探测异常（本轮跳过种子复核）: {pex.Message}");
                            continue;
                        }
                        if (peerHas) continue;
                        _log($"检测到任务 {job.Name} 对端无副本挂载，重新推送种子");
                    }
                    else _log($"检测到任务 {job.Name} 需要重新种子，执行 reconcile");

                    var verr = provider.ValidateSettings(job, onPrimary: true);
                    if (verr is not null)
                    {
                        _log($"任务 [{job.Name}] reconcile 校验失败: {verr}（下轮重试）");
                        continue;
                    }
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
                    var err = await provider.InitialSyncAsync(job, NodeRole.Primary, linked.Token).ConfigureAwait(false);
                    if (IsInitialSyncPending(provider, job, err))
                    {
                        LogPendingSeed(job.Name, err!);
                        continue; // 未执行：不启动、不清待种子标记，窗口到达后由 Provider 运行时自行完成
                    }
                    if (err is not null)
                    {
                        _log($"任务 [{job.Name}] reconcile 初始同步失败: {err}（下轮重试）");
                        lock (_lock) _seedPendingIds.Add(job.Id);
                        continue;
                    }
                    await provider.StartAsync(job, NodeRole.Primary, linked.Token).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _startedIds.Add(job.Id);
                        _seedPendingIds.Remove(job.Id);
                    }
                    // InitialSyncAsync 返回 null 不等于「实际推送了种子」——Provider 内部的去重门（同任务种子
                    // 已在跑 / 已完成）也返回 null。完成文案只声称确定发生的事（任务已启动），种子是否实际
                    // 推送留给 Provider 自己的日志，排障时不会把「去重跳过」误读成「重新种子完成」
                    _log($"任务 [{job.Name}] reconcile 完成（任务已按主角色启动；种子由 Provider 按需执行或去重跳过）");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { _log($"任务 [{job.Name}] reconcile 异常: {ex.Message}"); }
            }
        }

        // 双角色自愈（2026-10-24 第四轮实测缺陷）：引擎启动撞上瞬态校验失败（如 MySQL 服务
        // 未就绪的「主机名解析失败」）的任务，StartAsync 从未执行而 reconcile 原仅主侧——
        // 备侧任务永久 Idle、复制永不挂载。此处对未启动任务重试（60s 节拍自然兜底，成功入 _startedIds 防重复启动）
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_startedIds.Contains(job.Id) || _pauseAll || _pausedIds.Contains(job.Id)) continue;
                // 主角色下种子没做成的任务只能由上面的种子路径启动
                if (role == NodeRole.Primary && (_seedPendingIds.Contains(job.Id) || !Ha.Core.Support.NodeStateStore.GetInitialSyncDone(job.Id))) continue;
            }
            try
            {
                var verr = provider.ValidateSettings(job, onPrimary: role == NodeRole.Primary);
                if (verr is not null) continue;
                await provider.StartAsync(job, role, cts.Token).ConfigureAwait(false);
                lock (_lock) _startedIds.Add(job.Id);
                _log($"同步任务 [{job.Name}] 自愈启动成功（角色 {role}；此前为构建期瞬态失败）");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log($"同步任务 [{job.Name}] 自愈启动异常: {ex.Message}"); }
        }
    }

    /// <summary>故障接管前的尽力追平：只等 WaitForCatchUpOnFailover 的任务；整体预算并行分配（多任务不再逐个叠加）。</summary>
    public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) =>
        CatchUpAsync(budget, onlyFlagged: true, CancellationToken.None);

    public Task<IReadOnlyList<string>> CatchUpAllForSwitchoverAsync(TimeSpan budget, CancellationToken ct) =>
        CatchUpAsync(budget, onlyFlagged: false, ct);

    /// <summary>
    /// 追平：所有目标任务并行等待，共享一份预算（单一截止时刻）。被取消（引擎停止 / 热重载）时把尚未完成的任务
    /// 按未追平返回并如实说明，不混同为「数据没追上」。
    /// </summary>
    private async Task<IReadOnlyList<string>> CatchUpAsync(TimeSpan budget, bool onlyFlagged, CancellationToken ct)
    {
        var runtimes = SnapshotRuntimes().Where(r => !onlyFlagged || r.Job.WaitForCatchUpOnFailover).ToList();
        if (runtimes.Count == 0) return Array.Empty<string>();
        var notCaughtUp = new List<string>();
        var cancelled = false;
        try
        {
            await Task.WhenAll(runtimes.Select(async rt =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
                    var ok = await rt.Provider.CatchUpAsync(rt.Job, budget, linked.Token).ConfigureAwait(false);
                    if (!ok)
                    {
                        lock (notCaughtUp) notCaughtUp.Add(rt.Job.Name);
                        _log($"任务 [{rt.Job.Name}] 接管前未能在 {budget.TotalSeconds:0}s 内追平");
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (notCaughtUp) notCaughtUp.Add(rt.Job.Name);
                }
                catch (Exception ex)
                {
                    lock (notCaughtUp) notCaughtUp.Add(rt.Job.Name);
                    _log($"任务 [{rt.Job.Name}] CatchUp 异常: {ex.Message}");
                }
            })).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        if (cancelled || ct.IsCancellationRequested)
            _log("追平等待已被取消（引擎停止或热重载）——未完成的任务按未追平返回");
        return notCaughtUp;
    }

    /// <summary>滞后聚合（接口语义见 ISyncProviderHost.GetReplicaLags）。异常按「检测异常」BlockReason 返回。</summary>
    public IReadOnlyList<ReplicaLagState> GetReplicaLags() =>
        GetReplicaLagsAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async Task<IReadOnlyList<ReplicaLagState>> GetReplicaLagsAsync(CancellationToken ct)
    {
        var runtimes = SnapshotRuntimes();
        var states = new ReplicaLagState[runtimes.Count];
        await Task.WhenAll(runtimes.Select((rt, index) => FillLagAsync(rt.Job, rt.Provider, states, index, ct))).ConfigureAwait(false);
        return states; // 与运行时顺序一致（调用方按任务名定位）
    }

    private static async Task FillLagAsync(SyncJobDefinition job, ISyncProvider provider, ReplicaLagState[] states, int index, CancellationToken ct)
    {
        if (provider is not IReplicaLagProbe probe)
        {
            states[index] = new ReplicaLagState(job.Name, Implemented: false, Lag: null, BlockReason: null);
            return;
        }
        try
        {
            // 异步等待：不在引擎调用线程上同步阻塞（线程池被种子打满时同步等待会把调用方一起卡住）
            var (lag, reason) = await probe.GetReplicaLagAsync(job, ct).ConfigureAwait(false);
            states[index] = new ReplicaLagState(job.Name, Implemented: true, lag, reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            states[index] = new ReplicaLagState(job.Name, Implemented: true, Lag: null, BlockReason: "滞后检测已被取消");
        }
        catch (Exception ex)
        {
            states[index] = new ReplicaLagState(job.Name, Implemented: true, Lag: null, BlockReason: $"滞后检测异常: {ex.Message}");
        }
    }

    /// <summary>停止全部任务的总预算：服务停止约 30 秒上限（SCM），留给引擎其余停止步骤足够的余量。</summary>
    internal static readonly TimeSpan StopAllBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 停止全部任务：各任务并行停，整体以 <see cref="StopAllBudget"/> 封顶——此前逐个同步等待且无超时，
    /// 一个卡住的 Provider 就能让引擎停止超过 SCM 的服务停止上限。超时未停的任务记日志，停止流程照常继续。
    /// </summary>
    public async Task StopAllAsync()
    {
        List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> old;
        lock (_lock)
        {
            old = _runtimes;
            _runtimes = new();
        }
        if (old.Count == 0) return;
        var stops = old.Select(async rt =>
        {
            try
            {
                rt.Cts.Cancel();
                var stop = rt.Provider.StopAsync(rt.Job);
                var done = await Task.WhenAny(stop, Task.Delay(StopAllBudget)).ConfigureAwait(false);
                if (done != stop)
                {
                    Observe(stop);
                    _log($"任务 [{rt.Job.Name}] 停止超过 {StopAllBudget.TotalSeconds:0}s 仍未返回，停止流程不再等待它");
                    return;
                }
                await stop.ConfigureAwait(false);
            }
            catch (Exception ex) { _log($"任务 [{rt.Job.Name}] 停止异常: {ex.Message}"); }
        }).ToList();
        await Task.WhenAll(stops).ConfigureAwait(false);
        foreach (var (_, _, cts) in old)
        {
            try { cts.Dispose(); } catch { /* 已释放 */ }
        }
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    public List<SyncJobStatus> GetAllStatuses()
    {
        var result = new List<SyncJobStatus>();
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            try { result.Add(provider.GetStatus(job.Id)); }
            catch { result.Add(new SyncJobStatus { JobId = job.Id, State = "Error", LastError = "状态读取失败" }); }
        }
        return result;
    }

    public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready()
    {
        var result = new List<(string, string)>();
        List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> runtimes;
        List<SyncJobDefinition> cfgJobs;
        lock (_lock)
        {
            runtimes = _runtimes;
            cfgJobs = _cfgJobs;
        }
        if (!IsBuilt)
        {
            // 「从未构建」与「构建中」是两种结论：前者说明引擎协商后没有触发构建（接管方应先补建），
            // 后者只是大库种子 / 启动还没跑完（等它）。同一句话会让两种情况都只能干等
            var state = Volatile.Read(ref _started);
            result.Add(("同步任务运行时", state == 0
                ? "同步任务运行时从未构建（引擎协商落定后应随后台构建启动）——接管前须先构建，否则无从判断副本是否就绪"
                : "同步任务运行时构建中（大库初始同步或启动中），此刻升主无从判断副本是否就绪"));
            return result;
        }
        var runtimeIds = new HashSet<string>(runtimes.Select(r => r.Job.Id), StringComparer.Ordinal);
        foreach (var job in cfgJobs.Where(j => !runtimeIds.Contains(j.Id)))
            result.Add((job.Name, "无可用 Provider，本任务的数据没有被同步"));
        foreach (var (job, provider, _) in runtimes)
        {
            try
            {
                var reason = provider.ReplicaReady(job);
                if (reason is not null) result.Add((job.Name, reason));
            }
            catch (Exception ex)
            {
                // 判定异常按未就绪处理（宁可暂不接管也不赌数据面）
                result.Add((job.Name, $"就绪检查异常: {ex.Message}"));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
    {
        var result = new List<(string, List<string>?)>();
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            if (provider is not ISwitchDivergenceProbe probe)
            {
                result.Add((job.Name, new List<string>())); // 无该能力的任务（DB 类）：偏差由水位门控表达
                continue;
            }
            try
            {
                var files = await probe.GetSwitchDivergentFilesAsync(job, ct).ConfigureAwait(false);
                result.Add((job.Name, files));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log($"任务 [{job.Name}] 回切偏差检测异常: {ex.Message}");
                result.Add((job.Name, null)); // 异常=未知（阻断语义由引擎决定）
            }
        }
        return result;
    }

    private List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> SnapshotRuntimes()
    {
        lock (_lock) return _runtimes.ToList();
    }

    public IReadOnlyList<string> PausedJobIds()
    {
        lock (_lock) return _pausedIds.OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    public async Task<string?> PauseJobAsync(string jobId)
    {
        var rt = SnapshotRuntimes().FirstOrDefault(r => r.Item1.Id == jobId);
        if (rt == default) return $"任务不存在: {jobId}";
        var (job, provider, _) = rt;
        try
        {
            await provider.StopAsync(job).ConfigureAwait(false);
            lock (_lock)
            {
                _pausedIds.Add(job.Id);
                _startedIds.Remove(job.Id);
            }
            _log($"任务 [{job.Name}] 已暂停");
        }
        catch (Exception ex) { return $"暂停异常: {ex.Message}"; }
        return null;
    }

    public async Task<string?> ResumeJobAsync(string jobId, NodeRole role)
    {
        var rt = SnapshotRuntimes().FirstOrDefault(r => r.Item1.Id == jobId);
        if (rt == default) return $"任务不存在: {jobId}";
        var (job, provider, cts) = rt;
        lock (_lock)
        {
            // 对未暂停的任务直接「恢复」会再次 StartAsync：契约不要求 StartAsync 可重入，DB 任务可能起第二个监控循环
            if (!_pausedIds.Contains(jobId) && !_pauseAll) return $"任务 [{job.Name}] 未处于暂停状态，无需恢复";
            _pausedIds.Remove(jobId);
        }
        try
        {
            await provider.StartAsync(job, role, cts.Token).ConfigureAwait(false);
            lock (_lock) _startedIds.Add(job.Id);
            _log($"任务 [{job.Name}] 已恢复（角色 {role}）");
        }
        catch (Exception ex) { return $"恢复异常: {ex.Message}"; }
        return null;
    }

    /// <summary>
    /// 只改了同步任务时的原地重载：定义未变的任务运行时原样保留；被删除 / 被禁用 / 定义变了的停掉，
    /// 新增与变更的重新解析、校验、（主角色）按需种子后启动。单个任务的异常不影响其余任务。
    /// 运行时列表只在「旧任务已停妥」之后才切换，中途被取消时列表里是「保留的 + 已启动的」，与实际一致。
    /// </summary>
    public async Task ReloadJobsAsync(ClusterConfig cfg, NodeRole role, CancellationToken ct)
    {
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var enabled = cfg.SyncJobs.Where(j => j.Enabled).ToList();
            var desired = enabled.ToDictionary(j => j.Id, j => JobSignature(j), StringComparer.Ordinal);
            var current = SnapshotRuntimes();
            var kept = new List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)>();
            var removedIds = new List<string>();
            foreach (var rt in current)
            {
                var (job, provider, cts) = rt;
                if (desired.TryGetValue(job.Id, out var sig) && sig == JobSignature(job))
                {
                    kept.Add(rt);
                    continue;
                }
                try { cts.Cancel(); provider.StopAsync(job).GetAwaiter().GetResult(); }
                catch (Exception ex) { _log($"任务 [{job.Name}] 停止异常: {ex.Message}"); }
                finally { cts.Dispose(); }
                removedIds.Add(job.Id);
                _log($"任务 [{job.Name}] 的定义已变更或已被删除 / 禁用，运行时已停止");
            }
            lock (_lock)
            {
                _runtimes = kept;
                _cfgJobs = enabled;
                foreach (var id in removedIds)
                {
                    _startedIds.Remove(id);
                    _seedPendingIds.Remove(id);
                }
            }

            foreach (var job in enabled.Where(j => kept.All(k => k.Item1.Id != j.Id)))
            {
                ct.ThrowIfCancellationRequested();
                var provider = _factory.Resolve(job.Kind);
                if (provider is null)
                {
                    _log($"同步任务 [{job.Name}] 类型 {job.Kind} 无可用 Provider，跳过");
                    continue;
                }
                var cts = new CancellationTokenSource();
                try
                {
                    var verr = provider.ValidateSettings(job, role == NodeRole.Primary);
                    if (verr is not null)
                    {
                        _log($"同步任务 [{job.Name}] 配置校验失败: {verr}");
                        cts.Dispose();
                        continue;
                    }
                    if (role == NodeRole.Primary && !provider.GetStatus(job.Id).InitialSyncDone)
                    {
                        // 种子与启动都挂在「引擎的取消令牌 + 任务自己的」上：安全动作打断、引擎停止都能中断在途种子
                        // （可达小时级），不然执行器被它占住期间隔离自停与双主收敛都排不上队
                        using var seedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
                        var err = await provider.InitialSyncAsync(job, NodeRole.Primary, seedCts.Token).ConfigureAwait(false);
                        if (IsInitialSyncPending(provider, job, err)) LogPendingSeed(job.Name, err!);
                        else if (err is not null)
                        {
                            _log($"同步任务 [{job.Name}] 初始同步失败: {err}");
                            lock (_lock) _seedPendingIds.Add(job.Id);
                            cts.Dispose();
                            continue;
                        }
                    }
                    lock (_lock) _runtimes.Add((job, provider, cts));
                    if (IsUserPaused(job.Id))
                    {
                        _log($"任务 [{job.Name}] 处于用户暂停状态，未随热重载启动");
                        continue;
                    }
                    using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
                    await provider.StartAsync(job, role, startCts.Token).ConfigureAwait(false);
                    lock (_lock) _startedIds.Add(job.Id);
                    _log($"同步任务 [{job.Name}] 已启动（角色 {role}）");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log($"同步任务 [{job.Name}] 启动异常: {ex.Message}");
                }
            }
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    /// <summary>任务定义的内容签名（原地重载据此判断「定义变了没」）。</summary>
    private static string JobSignature(SyncJobDefinition job) =>
        string.Join("\u0001", new[]
        {
            job.Id, ((int)job.Kind).ToString(), job.Name, job.Enabled ? "1" : "0", job.WaitForCatchUpOnFailover ? "1" : "0",
            string.Join("\u0002", (job.Settings ?? new Dictionary<string, string>()).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "=" + kv.Value)),
        });

    /// <summary>Provider 级的跨任务联合校验：每种 Provider 对整份任务清单跑一次。</summary>
    public IReadOnlyList<string> ValidateJobSet(ClusterConfig cfg)
    {
        var errors = new List<string>();
        var seenProviders = new HashSet<ISyncProvider>();
        foreach (var kind in cfg.SyncJobs.Select(j => j.Kind).Distinct())
        {
            var provider = _factory.Resolve(kind);
            if (provider is null || !seenProviders.Add(provider)) continue;
            var validate = ProviderCapabilities.JobSetValidator(provider);
            if (validate is null) continue;
            try { errors.AddRange(validate(cfg.SyncJobs)); }
            catch (Exception ex) { errors.Add($"同步任务联合校验异常（{kind}）: {ex.Message}"); }
        }
        return errors;
    }

    public async Task<(bool Handled, string? Error)> FullMirrorAsync(string jobId, CancellationToken ct)
    {
        var rt = SnapshotRuntimes().FirstOrDefault(r => r.Item1.Id == jobId);
        if (rt == default) return (false, null); // 运行时尚未建立：交给「置待重种子 + reconcile」的通用路径
        var (job, provider, _) = rt;
        var fullMirror = ProviderCapabilities.FullMirror(provider);
        if (fullMirror is null) return (false, null);
        try
        {
            var err = await fullMirror(job, ct).ConfigureAwait(false);
            if (err is null) lock (_lock) _seedPendingIds.Remove(job.Id);
            return (true, err);
        }
        catch (OperationCanceledException) { return (true, "完全镜像已被取消"); }
        catch (Exception ex) { return (true, $"完全镜像异常: {ex.Message}"); }
    }

    public async Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
    {
        var rt = SnapshotRuntimes().FirstOrDefault(r => r.Item1.Id == jobId);
        if (rt == default) return new JobVerifyResult { Error = $"任务不存在: {jobId}" };
        var (job, provider, _) = rt;
        var result = new JobVerifyResult { JobName = job.Name };
        ct.ThrowIfCancellationRequested();
        try
        {
            var differences = ProviderCapabilities.VerifyDifferences(provider);
            if (differences is not null)
            {
                // 文件任务：双向差异报告（权威侧缺失 / 被动侧多余或更新 / 待同步）——只报「被动侧多余」会让备机缺一千个文件也显示通过
                var lines = await differences(job, ct).ConfigureAwait(false);
                if (lines is null)
                {
                    result.Ok = false;
                    result.Lines.Add("差异比对不可用（对端扫描失败或任务未运行），无结论");
                    return result;
                }
                result.Ok = lines.Count == 0;
                result.Lines.Add(result.Ok
                    ? "校验通过：两侧无差异"
                    : $"发现 {lines.Count} 处差异");
                foreach (var f in lines.Take(50)) result.Lines.Add("  " + f);
                if (lines.Count > 50) result.Lines.Add($"  …共 {lines.Count} 处，仅列出前 50 处");
            }
            else if (provider is ISwitchDivergenceProbe probe)
            {
                // 只具备回切偏差检测能力的任务：被动侧相对权威侧的多余/更新文件（只读不动数据）
                var files = await probe.GetSwitchDivergentFilesAsync(job, ct).ConfigureAwait(false);
                if (files is null)
                {
                    result.Ok = false;
                    result.Lines.Add("差异比对不可用（对端扫描失败或任务未运行），无结论");
                    return result;
                }
                result.Ok = files.Count == 0;
                result.Lines.Add(result.Ok
                    ? "校验通过：被动侧与权威侧无差异文件"
                    : $"发现 {files.Count} 个差异文件（被动侧多余/更新——权威侧缺失对应数据）");
                foreach (var f in files.Take(50)) result.Lines.Add("  " + f);
                if (files.Count > 50) result.Lines.Add($"  …共 {files.Count} 个，仅列出前 50 个");
            }
            else
            {
                // 数据库任务：差异由水位/追平门控表达——校验=副本状态与延迟水位检查
                var st = provider.GetStatus(job.Id);
                var lagDesc = !string.IsNullOrEmpty(st.Lag) ? st.Lag
                    : st.LagSeconds is not null ? $"落后 {st.LagSeconds}s" : "无水位数据";
                result.Lines.Add($"状态: {st.State}；初始同步: {(st.InitialSyncDone ? "已完成" : "未完成")}；延迟: {lagDesc}");
                if (st.QueueDepth is not null) result.Lines.Add($"队列积压: {st.QueueDepth}");
                if (!string.IsNullOrEmpty(st.LastError)) result.Lines.Add($"最近错误: {st.LastError}");
                if (st.State == "Syncing") result.Lines.Add("尚在追赶中（实时复制滞后属正常水位，非差异）");
                result.Ok = st.InitialSyncDone && st.State != "Error" && st.State != "Idle";
            }
        }
        catch (OperationCanceledException)
        {
            result.Error = "校验已取消";
        }
        catch (Exception ex)
        {
            result.Error = $"校验异常: {ex.Message}";
        }
        return result;
    }
}
