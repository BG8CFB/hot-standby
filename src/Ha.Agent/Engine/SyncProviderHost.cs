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

    /// <summary>接管前追平（WaitForCatchUpOnFailover=true 的任务）。</summary>
    Task CatchUpAllAsync(TimeSpan budget);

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

    Task StopAllAsync();

    List<SyncJobStatus> GetAllStatuses();
}

/// <summary>默认实现：一 job 一 runtime，工厂来自 DI（Ha.Agent 组合根注册三种 Provider）。</summary>
public sealed class SyncProviderHost : ISyncProviderHost
{
    private readonly ISyncProviderFactory _factory;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private List<(SyncJobDefinition Job, ISyncProvider Provider, CancellationTokenSource Cts)> _runtimes = new();
    private readonly TaskCompletionSource _built = new();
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
            _built.TrySetResult();
        }
        catch
        {
            // 构建失败也要放行等待者（切换可用性优先），但保持 _started=1 下次可重试
            _built.TrySetResult();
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
                if (Ha.Core.Support.NodeStateStore.GetInitialSyncDone(job.Id)) continue;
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

    public async Task CatchUpAllAsync(TimeSpan budget)
    {
        foreach (var (job, provider, cts) in SnapshotRuntimes())
        {
            if (!job.WaitForCatchUpOnFailover) continue;
            try
            {
                var ok = await provider.CatchUpAsync(job, budget, cts.Token);
                if (!ok) _log($"任务 [{job.Name}] 接管前未能在 {budget.TotalSeconds:0}s 内追平（继续切换，可用性优先）");
            }
            catch (Exception ex) { _log($"任务 [{job.Name}] CatchUp 异常: {ex.Message}"); }
        }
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

    private List<(SyncJobDefinition, ISyncProvider, CancellationTokenSource)> SnapshotRuntimes()
    {
        lock (_lock) return _runtimes.ToList();
    }
}
