using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>
/// 文件镜像 Provider 的计划内切换钩子（IPlannedSwitchoverHook）、追平与人工操作部分。
/// 语义：让本机不再产生新的外发、把截至当前的变更
/// 全部送达对端并确认已应用，使切换时刻不存在「旧主有、新主没有」的数据。
/// 排空判定是「循环排空直到静止」：重复比对，直到连续两轮既无动作又无待处理变更；预算用尽如实返回未排空。
/// 此前追平只拉一次快照——快照之后到应用停止之间的写入，会被新主升主后的首轮比对当成「对端多余/过旧」
/// 静默回灌覆盖或删除（FIL-01）。
/// </summary>
public sealed partial class FileSyncProvider
{
    /// <summary>排空循环两轮之间的停顿：让尚未落地的 Watcher 事件进入累积器。</summary>
    private static readonly TimeSpan DrainRoundGap = TimeSpan.FromMilliseconds(150);

    private bool TryGetRuntime(string jobId, out JobRuntime rt)
    {
        lock (_lock) _jobs.TryGetValue(jobId, out rt!);
        return rt is not null;
    }

    // ---------- IPlannedSwitchoverHook ----------

    /// <summary>
    /// 冻结本机写入：进入「只记录不发送」态——Watcher 继续把变更记进累积器，监控循环不再推送。
    /// 幂等：重复调用无副作用。本机不是该任务的发送方（备节点/未启动）时无物可冻，同样返回成功。
    /// </summary>
    public Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        if (TryGetRuntime(job.Id, out var rt) && rt.PushMode)
        {
            rt.Frozen = true;
            ShowFrozen(rt);
        }
        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// 排空：无视冻结把截至当前的变更全部送到对端——每轮先全量比对（含增量批次），连续两轮「无动作且无待处理变更」
    /// 才算排空；预算内没到就返回未排空原因（中文，含还差多少）。冻结态保持不变，期间新到的变更由下一轮比对接住。
    /// 可被 ct 打断：取消时立即返回未排空原因，不抛。幂等：排空后再调用一轮即静止。
    /// </summary>
    public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        if (!TryGetRuntime(job.Id, out var rt) || !rt.PushMode) return null; // 本机不是发送方：没有东西要排
        var reason = await DrainUntilQuietAsync(rt, budget, QuietRoundsRequired, ct);
        return reason is null ? null : $"任务 [{job.Name}] {reason}";
    }

    /// <summary>解除冻结（切换中止回滚、或排空后被要求恢复时调用）：监控循环恢复消费积压。幂等。</summary>
    public Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        if (TryGetRuntime(job.Id, out var rt))
        {
            rt.Frozen = false;
            if (rt.PushMode) rt.Status.SetLag($"待同步 {rt.Accumulator.PendingCount} 个文件", rt.Accumulator.PendingCount);
        }
        return Task.FromResult<string?>(null);
    }

    // ---------- 追平 ----------

    /// <summary>
    /// 接管前追平：循环比对直到静止——连续 QuietRoundsRequired 轮「无动作且无待处理变更」才算追平，预算用尽返回 false。
    /// Primary 运行时→推送比对；Standby 运行时→从对端 SourceDir 拉取补齐本地 DestDir（对端仍存活的手动倒换场景）。
    /// 对端不可达时 3 秒探测即返回 false，不等 TCP 连接超时。
    /// </summary>
    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        if (!TryGetRuntime(job.Id, out var rt)) return true; // 未启动的任务无追平语义（引擎只对 WaitForCatchUp 任务调用）
        if (rt.Transfer is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return false;
        }
        return await DrainUntilQuietAsync(rt, budget, QuietRoundsRequired, ct) is null;
    }

    /// <summary>「排空/追平」要求连续静止的轮数：单轮无差异可能只是上一轮的变更还没被 Watcher 记到。</summary>
    internal const int QuietRoundsRequired = 2;

    /// <summary>没有失败条目的轮次共用的空集（避免每轮分配）。</summary>
    private static readonly HashSet<string> NoFailures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>待处理变更总量：累积器里的、单文件退避扣住的。</summary>
    private static int PendingWork(JobRuntime rt) => rt.Accumulator.PendingCount + rt.DeferredCount + rt.ItemBackoff.Count;

    private static string UndrainedReason(JobRuntime rt)
    {
        var pending = PendingWork(rt);
        return pending > 0
            ? $"未排空：还有 {pending} 个文件未送达对端（{rt.ItemBackoff.LastError ?? "变更仍在到达或传输尚未完成"}）"
            : "未排空：比对未能在预算内达到静止（变更仍在到达）";
    }

    /// <summary>排空/追平主循环。返回 null=已静止；否则为未排空原因。</summary>
    private static async Task<string?> DrainUntilQuietAsync(JobRuntime rt, TimeSpan budget, int quietRounds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var quiet = 0;
        var retriedIncomplete = false; // 备拉向的瞬时「清单不完整」只重试一轮
        // 「上一轮失败」的条目（相对路径）：排空循环据此区分「第一次失败、退避后重试可能成功」与「重试仍失败」，
        // 并决定这一轮是否无视单文件退避强制重试。
        // 排空开始时已在单文件退避中的条目（排空前被应用占用、读到一半被改写、对端拒收）同样算「上一轮失败」：
        // 冻结期间监控循环不消费退避（见 MonitorLoopAsync 的 Frozen 分支），不强制重试就只能等它到期——退避可达 300 秒，
        // 排空预算必然耗尽，源目录里有常驻退避文件时每次计划内切换都会回滚。它们被强制重试后仍失败且本轮没有进展，
        // 就是「重试仍失败」，不必再等一轮退避
        var previousFailures = rt.ItemBackoff.Count > 0
            ? new HashSet<string>(rt.ItemBackoff.Paths(), StringComparer.OrdinalIgnoreCase)
            : NoFailures;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
        budgetCts.CancelAfter(budget);
        var token = budgetCts.Token;
        try
        {
            while (true)
            {
                var remaining0 = budget - sw.Elapsed;
                if (remaining0 <= TimeSpan.Zero) break;
                // 外层硬超时：预算用尽即返回，不等无视取消令牌的传输（对端失联时 TCP 连接要 20 多秒才失败）。
                // 上一轮有条目失败：这一轮无视单文件退避强制重试——重试是否仍失败由排空循环自己确认，
                // 不取决于监控循环是否恰好抢先重试过（抢先重试会把退避时长再翻倍，排空就只能空等到预算耗尽）
                var forceRetry = previousFailures.Count > 0;
                var roundStarted = sw.Elapsed;
                var round = RunOnPumpAsync(rt, tk => RunCompareAsync(rt, new CompareOptions(CompareReason.Drain, forceRetry), tk), token);
                if (await Task.WhenAny(round, Task.Delay(remaining0, token)) != round) break;
                var outcome = await round;
                var roundDuration = sw.Elapsed - roundStarted;
                if (!outcome.Completed)
                    return $"未排空：{outcome.Error}";
                if (outcome.ScanIncomplete)
                {
                    // 备拉向的「清单不完整」可能只是一轮内的瞬时失败：主端在扫描期间创建又删除了一个临时目录，
                    // 父层列举看到它、子层列举时已不在（404）。这不是重试改变不了的状态——隔一拍再试一轮，仍不完整才返回。
                    // 推送向的同款情形只是暂停删除，不走到这里
                    if (!rt.PushMode && !retriedIncomplete)
                    {
                        retriedIncomplete = true;
                        await Task.Delay(DrainRoundGap, token);
                        continue;
                    }
                    return $"未排空：{outcome.Error}"; // 对端清单不完整：重试改变不了的状态
                }
                retriedIncomplete = false;
                // 本轮失败的条目上一轮就失败过（退避到期重试仍失败），且本轮没有任何进展 = 条目持续失败：
                // 重试改变不了的状态，如实返回，不把预算耗完。
                // 第一次失败的条目不算：仅剩的那个文件可能此刻正在被写——快照读到一半被改写而放弃本轮（见 FileSnapshot），
                // 它已被排进单文件退避，退避到期重试就能成功；计划内切换排空时业务未必已停，这种一过性失败是常态。
                // 之后等单文件退避到期（见下方 ItemBackoff.NextDueUtc）再进下一轮
                var failed = outcome.FailedPaths;
                var failedNow = failed is null || failed.Count == 0
                    ? NoFailures
                    : new HashSet<string>(failed, StringComparer.OrdinalIgnoreCase);
                if (failedNow.Count > 0 && outcome.Actions == 0 && failedNow.IsSubsetOf(previousFailures))
                    return $"未排空：{outcome.Error}";
                previousFailures = failedNow;
                if (rt.PushMode && rt.Accumulator.PendingCount > 0)
                {
                    // 比对期间新到的 Watcher 事件：按增量推掉（已一致的 StatOnPeer 短路，不重传）
                    var batch = rt.Accumulator.ForceFlush();
                    if (batch.Count > 0)
                        await RunOnPumpAsync(rt, tk => ProcessBatchAsync(rt, batch, tk), token);
                }
                quiet = outcome.Quiet && PendingWork(rt) == 0 ? quiet + 1 : 0;
                if (quiet >= quietRounds) return null;
                var remaining = budget - sw.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                // 轻量静止确认：第一轮全量比对已静止，但剩余预算放不下再跑一轮全量（大目录单轮全量比对可达数十秒，
                // 按原规则两轮全量永远到不了，计划内切换恒回滚）。两轮之间的全量比对只为接住「尚未被 Watcher 记到」的变更——
                // 这部分用一个防抖窗口覆盖即可：等满窗口后仍无待处理变更即判静止；有新变更则回到循环，照常再做全量。
                // 它唯一的依据是「累积器为空」，只在有 Watcher 往累积器里记变更时成立。三种情况下它是空检查，必须回到全量：
                // UseWatcher=false（没人记）；Watcher 缓冲溢出只置 RescanRequested（丢的事件要靠全量接住）；备拉向（备侧从不写累积器）
                // （TimeSpan 乘 double 在 net4x 不可用，按 Tick 换算）
                if (quiet == 1 && rt.PushMode && rt.Cfg.UseWatcher && !rt.RescanRequested
                    && rt.Accumulator.PendingCount == 0
                    && remaining < TimeSpan.FromTicks((long)(roundDuration.Ticks * 1.2)))
                {
                    var lightWait = rt.Accumulator.QuietWindow;
                    if (lightWait >= remaining) break;
                    await Task.Delay(lightWait, token);
                    if (PendingWork(rt) == 0) return null;
                }
                if (rt.NextRetryAfterUtc > DateTime.UtcNow)
                    break; // 对端不可达已进入任务级退避：预算内等不到恢复
                // 单文件退避中的文件：等到它到期再试一轮。预算内等不到它的下一次重试，排空的结果就已定
                // （冻结期间没有别的路径会重试它，退避表非空就到不了「静止」），不必耗完预算再报
                var wait = rt.ItemBackoff.NextDueUtc is DateTime due ? due - DateTime.UtcNow : DrainRoundGap;
                if (wait > remaining) break;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 预算用尽或被调用方/StopAsync 取消
        }
        return UndrainedReason(rt);
    }

    // ---------- 人工操作 ----------

    /// <summary>
    /// 手动「校验」用的双向差异报告（只读不动数据）：权威侧有而被动侧无=缺失、被动侧有而权威侧无=多余、
    /// 被动侧更新、其余内容待同步。返回 null=检测不可用（通道未就绪/任务未运行/任一侧清单不完整/扫描异常）。
    /// 引擎的 job.verify 对文件任务应调用本方法，而不是只报「被动侧多余/更新」的回切偏差检测——
    /// 后者是回切门控的语义，备机缺 1000 个文件也会显示「校验通过」。
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetVerifyDifferencesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        if (!TryGetRuntime(job.Id, out var rt)) return null;
        var t = rt.Transfer; // 申报受管根：对端读取前的重解析点防线
        if (t is null) return null;
        try
        {
            if (rt.PushMode)
            {
                var (active, localComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct);
                var peer = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive);
                if (!localComplete || !peer.Complete) return null;
                return MirrorScanner.VerifyDifferences(active, peer.Items, rt.RemoteRoot);
            }
            var activeRemote = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive);
            var (passiveLocal, passiveComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct);
            if (!passiveComplete || !activeRemote.Complete) return null;
            return MirrorScanner.VerifyDifferences(activeRemote.Items, passiveLocal, rt.RemoteRoot);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 完全镜像（用户明确发起，对应 job.resync）：以本机为准全量推送到对端，
    /// 并清除周期比对不碰的来历不明条目——目标端有、源端没有、且不是本任务同步来的文件。
    /// 来历不明文件不是直接删：回切场景下它正是原主故障前没来得及推出去的新文件——先移进对端的冲突隔离目录
    /// （与分叉隔离同一通道）再清除，隔离了哪些文件、移到哪经事件与任务状态列出。
    /// 保护仍在：来历不明目录下面不动（它可能是目录联接，递归删除会顺着删到同步根之外），只告警请人工处理；
    /// 本任务同步过、但在对端被改过的文件先隔离再覆盖。仅主节点（推送运行时）可执行。
    /// 返回 null=已执行；否则为原因。引擎的 ResyncJobAsync 应调用本方法（接口声明待加到 Ha.Core 契约）。
    /// </summary>
    public async Task<string?> FullMirrorAsync(SyncJobDefinition job, CancellationToken ct)
    {
        if (TryGetRuntime(job.Id, out var existing) && !existing.PushMode)
            return "仅主节点可执行完全镜像（备机数据将被权威端覆盖；备机侧请使用「切换/接管」）";
        JobRuntime rt;
        try { rt = GetOrCreate(job, pushMode: true); }
        catch (InvalidOperationException ex) { return ex.Message; }
        var problem = RuntimeProblem(rt);
        if (problem is not null)
        {
            rt.Status.SetError(problem);
            return problem;
        }
        if (rt.Transfer is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return "传输通道未就绪";
        }
        rt.InitialSyncPending = false; // 人工完全镜像即初始全量：不再等低峰窗口
        StartActiveLoops(rt);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
        var outcome = await RunOnPumpAsync(rt,
            token => RunCompareAsync(rt, new CompareOptions(CompareReason.Manual, forceRetry: true, fullMirror: true), token), linked.Token);
        if (outcome.Completed) NodeStateStore.SetInitialSyncDone(job.Id, true);
        return outcome.Error;
    }
}
