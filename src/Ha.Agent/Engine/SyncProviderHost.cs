using Ha.Core.Contracts;
using Ha.Core.Models;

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

    /// <summary>接管前追平（WaitForCatchUpOnFailover=true 的任务）。
    /// 返回未能在预算内追平的任务名清单（空=全部追平/无任务需等待）——计划内切换（协调倒换）
    /// 据此取消升主保证 RPO=0，故障接管按可用性优先忽略。</summary>
    Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget);

    /// <summary>暂停所有任务（暂停/维护模式用）。</summary>
    Task PauseAllAsync();

    /// <summary>恢复所有任务。</summary>
    Task ResumeAllAsync(NodeRole role);

    /// <summary>Provider 运行时是否已构建完成（引擎协商后异步构建，切换前需等待）。</summary>
    bool IsBuilt { get; }

    /// <summary>
    /// 主节点周期 reconcile（缺陷修复）：NodeStateStore 里 InitialSyncDone=false 的任务重新执行初始种子推送。
    /// 覆盖两个此前无人恢复的联合场景：① PG rewind 失败 / SQL 日志链断洞后 Provider 把标记回置 false，
    /// 但只有重启才会重做种子；② 对端死亡期间 Validate 失败的任务在 Rebuild 时被跳过未启动，对端复活后无人拉起。
    /// 幂等：DB 重新种子 / Files 全量比对天然幂等，成功后 Provider 自身把标记写回 true。
    /// </summary>
    Task ReconcileAsync(ClusterConfig cfg, NodeRole role);

    /// <summary>等待 Provider 构建完成（首次 Rebuild 在后台执行，大库 InitialSync 可达小时级）；超时返回 false（可用性优先，切换继续）。</summary>
    Task<bool> WaitBuiltAsync(TimeSpan timeout);

    /// <summary>
    /// 接管前置校验（引擎阻断空库升主用）：逐任务询问 Provider「本侧数据副本是否就绪可升主」，
    /// 返回未就绪的 (任务名, 原因) 列表；空列表=全部就绪。无任务视为就绪（无可保护数据则无丢失面）。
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
    /// 手动校验单个任务：Files 任务经 ISwitchDivergenceProbe 比对被动侧差异文件
    /// （只读，不镜像）；DB 任务走 GetStatus 水位/副本状态检查。结果行经事件日志透出给 GUI 在线消息。
    /// 支持 ct 取消（job.verify.stop）。
    /// </summary>
    Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct);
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
public sealed class SyncProviderHost : ISyncProviderHost
{
    private readonly ISyncProviderFactory _factory;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> _runtimes = new();
    private readonly TaskCompletionSource<bool> _built = new(); // net4x 无非泛型 TCS；Task 仅作完成信号，bool 占位
    private int _started; // 0=未启动过 1=进行中 2=完成

    public bool IsBuilt => Volatile.Read(ref _started) == 2;

    public Task<bool> WaitBuiltAsync(TimeSpan timeout) =>
        Task.WhenAny(_built.Task, Task.Delay(timeout)).ContinueWith(t => t.Result == _built.Task);

    public SyncProviderHost(ISyncProviderFactory factory, Action<string> log)
    {
        _factory = factory;
        _log = log;
    }

    public async Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct)
    {
        // 首次构建信号（引擎切换路径 WaitBuiltAsync 依赖；重复调用幂等完成）
        if (Interlocked.Exchange(ref _started, 1) == 2)
        {
            // 已构建过：允许重建（热加载），_built 已完成无需再设
        }
        try
        {
            await StopAllAsync();
            var list = new List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)>();
            foreach (var job in cfg.SyncJobs.Where(j => j.Enabled))
            {
                var provider = _factory.Resolve(job.Kind);
                if (provider is null)
                {
                    _log($"同步任务 [{job.Name}] 类型 {job.Kind} 无可用 Provider，跳过");
                    continue;
                }
                list.Add((job, provider, new CancellationTokenSource()));
            }
            lock (_lock) _runtimes = list;

            foreach (var (job, provider, cts) in list)
            {
                try
                {
                    var verr = provider.ValidateSettings(job, currentRole == NodeRole.Primary);
                    if (verr is not null)
                    {
                        _log($"同步任务 [{job.Name}] 配置校验失败: {verr}");
                        continue;
                    }
                    if (currentRole == NodeRole.Primary)
                    {
                        // 主节点：先做种子（若未做过）再开增量
                        var st = provider.GetStatus(job.Id);
                        if (!st.InitialSyncDone)
                        {
                            _log($"同步任务 [{job.Name}] 开始初始全量同步…");
                            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, cts.Token);
                            if (err is not null) { _log($"同步任务 [{job.Name}] 初始同步失败: {err}"); continue; }
                            _log($"同步任务 [{job.Name}] 初始全量同步完成");
                        }
                    }
                    await provider.StartAsync(job, currentRole, cts.Token);
                    _log($"同步任务 [{job.Name}] 已启动（角色 {currentRole}）");
                }
                catch (Exception ex)
                {
                    _log($"同步任务 [{job.Name}] 启动异常: {ex.Message}");
                }
            }
            Interlocked.Exchange(ref _started, 2);
            _built.TrySetResult(true);
        }
        catch
        {
            // 构建失败也要放行等待者（切换可用性优先），但保持 _started=1 下次可重试
            _built.TrySetResult(true);
            throw;
        }
    }

    /// <summary>
    /// 所有任务升主 = PromoteAsync + StartAsync(Primary)。
    /// 第二步是方向翻转的关键：Files Provider 依赖 StartAsync(role) 重启推送方向，
    /// DB Provider 依赖它重启监控循环（实测教训：漏掉此步 → 接管后新主文件任务永不推送）。
    /// </summary>
    public async Task PromoteAllAsync()
    {
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                var err = await provider.PromoteAsync(job);
                if (err is not null) _log($"任务 [{job.Name}] 升主失败: {err}");
                await provider.StartAsync(job, NodeRole.Primary, cts.Token);
                _log($"任务 [{job.Name}] 已以主角色重启");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] Promote 异常: {ex.Message}"); }
        }
    }

    /// <summary>所有任务降级 = DemoteAsync + StartAsync(Standby)（原因同 PromoteAllAsync）。</summary>
    public async Task DemoteAllAsync(string newPrimaryAddress)
    {
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                var err = await provider.DemoteAsync(job, newPrimaryAddress);
                if (err is not null) _log($"任务 [{job.Name}] 降级失败: {err}");
                await provider.StartAsync(job, NodeRole.Standby, cts.Token);
                _log($"任务 [{job.Name}] 已以备角色重启");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] Demote 异常: {ex.Message}"); }
        }
    }

    /// <summary>暂停所有任务（Files 停消费不停 Watcher；DB 置 Paused 状态抑制告警——不动原生复制通道，诚实边界见设计文档）。</summary>
    public async Task PauseAllAsync()
    {
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            try
            {
                await provider.StopAsync(job);
                _log($"任务 [{job.Name}] 已暂停");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] 暂停异常: {ex.Message}"); }
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// 主节点 reconcile 实现（引擎每 60s 调用；备机直接跳过——种子推送只能由主侧发起）。
    /// 对 InitialSyncDone=false 的任务：Validate → InitialSync → StartAsync。
    /// 补 StartAsync 是必须的：这些任务在 Rebuild 时因 Validate/InitialSync 失败被 continue 跳过、从未启动；
    /// 而运行中把标记回置 false 的任务（如 SQL 链断洞）重新种子后也需要按主角色重启（幂等，与 PromoteAllAsync 同款语义）。
    /// </summary>
    public async Task ReconcileAsync(ClusterConfig cfg, NodeRole role)
    {
        if (role != NodeRole.Primary) return; // 引擎侧已按角色过滤，这里双保险防误用
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                if (Ha.Core.Support.NodeStateStore.GetInitialSyncDone(job.Id))
                {
                    // 复核（Hyper-V 矩阵实测缺陷）：主侧自身标记=true 不代表对端有副本——
                    // failover 后新主标记为真，而空手归队的新备既无种子可等也无 rewind 时机，
                    // 只看自身标记会让新备永久停在无副本状态（守卫随之永久阻断其接管）。
                    // 实现了 IPeerReplicaProbe 的 Provider（PG 流复制）据实探测对端，无副本即重推种子。
                    if (provider is not Ha.Core.Contracts.IPeerReplicaProbe probe) continue;
                    bool peerHas;
                    try { peerHas = await probe.PeerHasReplicaAsync(job, cts.Token); }
                    catch { continue; } // 探测自身异常：宁可不重种子也不误触发全量推送
                    if (peerHas) continue;
                    _log($"检测到任务 {job.Name} 对端无副本挂载，重新推送种子");
                }
                else
                    _log($"检测到任务 {job.Name} 需要重新种子，执行 reconcile");
                var verr = provider.ValidateSettings(job, onPrimary: true);
                if (verr is not null)
                {
                    _log($"任务 [{job.Name}] reconcile 校验失败: {verr}（下轮重试）");
                    continue;
                }
                var err = await provider.InitialSyncAsync(job, NodeRole.Primary, cts.Token);
                if (err is not null)
                {
                    _log($"任务 [{job.Name}] reconcile 初始同步失败: {err}（下轮重试）");
                    continue;
                }
                await provider.StartAsync(job, NodeRole.Primary, cts.Token);
                _log($"任务 [{job.Name}] reconcile 完成（已重新种子并启动）");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] reconcile 异常: {ex.Message}"); }
        }
        await Task.CompletedTask;
    }

    /// <summary>恢复所有任务（按当前角色重新 StartAsync）。</summary>
    public async Task ResumeAllAsync(NodeRole role)
    {
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            try
            {
                await provider.StartAsync(job, role, cts.Token);
                _log($"任务 [{job.Name}] 已恢复（角色 {role}）");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] 恢复异常: {ex.Message}"); }
        }
    }

    /// <summary>接管前追平。返回未追平任务名清单（空=全部追平或无任务需等待）——
    /// 计划内切换（协调倒换/回切）据此取消升主保证 RPO=0（patroni graceful demote 对标）：
    /// 故障接管路径忽略该结果（可用性优先，既有语义）。</summary>
    public async Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget)
    {
        var notCaughtUp = new List<string>();
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            if (!job.WaitForCatchUpOnFailover) continue;
            try
            {
                var ok = await provider.CatchUpAsync(job, budget, cts.Token);
                if (!ok)
                {
                    notCaughtUp.Add(job.Name);
                    _log($"任务 [{job.Name}] 接管前未能在 {budget.TotalSeconds:0}s 内追平");
                }
            }
            catch (Exception ex)
            {
                notCaughtUp.Add(job.Name);
                _log($"任务 [{job.Name}] CatchUp 异常: {ex.Message}");
            }
        }
        return notCaughtUp;
    }

    /// <summary>滞后聚合（接口语义见 ISyncProviderHost.GetReplicaLags）。异常按「检测异常」BlockReason 返回。</summary>
    public IReadOnlyList<ReplicaLagState> GetReplicaLags()
    {
        var result = new List<ReplicaLagState>();
        foreach (var (job, provider, _) in SnapshotRuntimes())
        {
            if (provider is not Ha.Core.Contracts.IReplicaLagProbe probe)
            {
                result.Add(new ReplicaLagState(job.Name, Implemented: false, Lag: null, BlockReason: null));
                continue;
            }
            try
            {
                // 同步等待（Provider 内部是短查询；门控发生在接管路径，本就该串行拿全结果再决策）
                var (lag, reason) = probe.GetReplicaLagAsync(job, CancellationToken.None).GetAwaiter().GetResult();
                result.Add(new ReplicaLagState(job.Name, Implemented: true, lag, reason));
            }
            catch (Exception ex)
            {
                result.Add(new ReplicaLagState(job.Name, Implemented: true, Lag: null, BlockReason: $"滞后检测异常: {ex.Message}"));
            }
        }
        return result;
    }

    public Task StopAllAsync()
    {
        List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)> old;
        lock (_lock)
        {
            old = _runtimes;
            _runtimes = new();
        }
        foreach (var (job, provider, cts) in old)
        {
            try
            {
                cts.Cancel();
                provider.StopAsync(job).GetAwaiter().GetResult();
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] 停止异常: {ex.Message}"); }
            finally { cts.Dispose(); }
        }
        return Task.CompletedTask;
    }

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
        foreach (var (job, provider, _) in SnapshotRuntimes())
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
            if (provider is not Ha.Core.Contracts.ISwitchDivergenceProbe probe)
            {
                result.Add((job.Name, new List<string>())); // 无该能力的任务（DB 类）：偏差由水位门控表达
                continue;
            }
            try
            {
                var files = await probe.GetSwitchDivergentFilesAsync(job, ct);
                result.Add((job.Name, files));
            }
            catch (Exception ex)
            {
                _log($"任务 [{job.Name}] 回切偏差检测异常: {ex.Message}");
                result.Add((job.Name, null)); // 异常=未知（阻断语义由引擎决定）
            }
        }
        return result;
    }

    private List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)> SnapshotRuntimes()
    {
        lock (_lock) return _runtimes.ToList();
    }

    public async Task<string?> PauseJobAsync(string jobId)
    {
        var rt = SnapshotRuntimes().FirstOrDefault(r => r.Item1.Id == jobId);
        if (rt == default) return $"任务不存在: {jobId}";
        var (job, provider, _) = rt;
        try
        {
            await provider.StopAsync(job);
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
        try
        {
            await provider.StartAsync(job, role, cts.Token);
            _log($"任务 [{job.Name}] 已恢复（角色 {role}）");
        }
        catch (Exception ex) { return $"恢复异常: {ex.Message}"; }
        return null;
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
            if (provider is ISwitchDivergenceProbe probe)
            {
                // 文件任务：真实差异比对（被动侧相对权威侧的多余/更新文件；只读不动数据）
                var files = await probe.GetSwitchDivergentFilesAsync(job, ct);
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
