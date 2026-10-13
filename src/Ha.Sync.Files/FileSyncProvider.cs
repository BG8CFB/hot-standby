using System.Collections.Concurrent;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.Files;

/// <summary>
/// 文件目录镜像 Provider（Id="files"）：主节点 SourceDir 实时镜像到备节点 DestDir。
/// 机制：FileSystemWatcher（64KB 缓冲，Changed/Created/Deleted/Renamed）→ ChangeAccumulator 防抖
/// （同路径折叠上限 500ms + 3s 静默批处理）→ 经 ISyncTransfer 推送到对端；
/// 周期性（ScanIntervalSec，默认 300s）、Watcher 缓冲溢出与传输恢复触发的全量比对兜底。
/// 方向模型：StartAsync(role) 决定方向——Primary=主动推送（SourceDir→对端 DestDir），
/// Standby=被动接收（HTTP 接收端由引擎的 TransferServer 承担）+ CatchUp 时从对端 SourceDir 拉取补齐。
/// 一个 Provider 实例管理多个 job（Dictionary），运行时状态与传输操作均串行化（每 job 一个信号量）。
/// 传输特性：HTTP 通道（IEnhancedSyncTransfer）下分块流式限速（1MB/块过令牌桶，消除先长等后突发）、
/// PUT 保留源 mtime、内容 SHA256 校验（端到端，verifyChecksum 开关再加全量比对复核）、受管根内目录递归删除；
/// 推送指纹持久化到配置目录（服务重启后已同步文件不重推）。
/// IO 优先级：监控循环（扫描/推送/哈希）固定在 Lowest 优先级专用线程（单线程泵，见 StartActiveLoops 注释）。
/// 失败韧性：批次推送失败不丢事件（重新入队 + 指数退避 5s→60s 封顶），恢复后立即快速比对；
/// Watcher Error 后指数退避重建监听。中文路径全程按路径字面量处理，不做任何编码/ASCII 假设。
/// 注意：本模块属应用层，async 方法一律不 ConfigureAwait(false)——低优先级泵依赖同步上下文流转。
/// </summary>
public sealed class FileSyncProvider : ISyncProvider
{
    public string Id => "files";
    public string DisplayName => "文件目录镜像同步";
    public IReadOnlyList<string> SupportedVersions { get; } = new[] { "NTFS", "ReFS", "SMB 目录" };

    /// <summary>分块流式推送的块大小（1MB）：每块独立过令牌桶，限速均匀；文件小于块退化为一次。</summary>
    private const long PushChunkBytes = 1024 * 1024;

    /// <summary>LagSeconds 告警阈值（秒）：距上次成功同步超过该值在状态中标注（事件日志告警需组合根注入日志通道）。</summary>
    private const int LagAlertThresholdSec = 300;

    private readonly object _lock = new();
    private readonly Dictionary<string, JobRuntime> _jobs = new(StringComparer.Ordinal);
    /// <summary>指纹持久化根目录（null=配置目录缺省解析；测试传入隔离目录）。</summary>
    private readonly string? _fingerprintBaseDir;

    public FileSyncProvider(string? fingerprintBaseDir = null) => _fingerprintBaseDir = fingerprintBaseDir;

    // ---------- 校验 ----------

    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
    {
        var s = job.Settings;
        var src = s.Get(FileSyncSettings.KeySourceDir).Length > 0
            ? s.Get(FileSyncSettings.KeySourceDir)
            : s.Get(FileSyncSettings.KeySourceDirAlias);
        if (string.IsNullOrWhiteSpace(src))
            return "缺少源目录：请填写主节点上要镜像的目录（如 D:\\AppFiles）";
        if (!Path.IsPathRooted(src))
            return "源目录必须是绝对路径（如 D:\\AppFiles）";
        var dst = s.Get(FileSyncSettings.KeyDestDir).Length > 0
            ? s.Get(FileSyncSettings.KeyDestDir)
            : s.Get(FileSyncSettings.KeyTargetDirAlias);
        if (!string.IsNullOrWhiteSpace(dst) && !Path.IsPathRooted(dst))
            return "目标目录必须是绝对路径，或留空（留空=与源目录同路径）";
        var sc = s.Get(FileSyncSettings.KeyScanIntervalSec);
        if (sc.Length > 0 && (!int.TryParse(sc, out var n) || n <= 0))
            return "ScanIntervalSec 必须是正整数（秒）";
        var uw = s.Get(FileSyncSettings.KeyUseWatcher);
        if (uw.Length > 0 && !IsBoolish(uw))
            return "UseWatcher 只能是 true/false（或 1/0）";
        var md = s.Get(FileSyncSettings.KeyMirrorDeletes);
        if (md.Length > 0 && !IsBoolish(md))
            return "MirrorDeletes 只能是 true/false（或 1/0）";
        var vc = s.Get(FileSyncSettings.KeyVerifyChecksum);
        if (vc.Length > 0 && !IsBoolish(vc))
            return "VerifyChecksum 只能是 true/false（或 1/0）";
        if (onPrimary && !Directory.Exists(src))
            return $"SourceDir 目录不存在：{src}（请在主节点上先创建该目录）";
        return null;
    }

    private static bool IsBoolish(string v) =>
        bool.TryParse(v, out _) || v.Trim() is "1" or "0";

    // ---------- 生命周期 ----------

    /// <summary>
    /// 全量初始同步 = 一次完整比对。Primary 视角执行（补推缺失/过旧文件、补建目录、按配置删除对端多余项）；
    /// Standby 调用时直接返回成功——方向由引擎控制，Standby 只被动接收（PUT 端点写 DestDir）。
    /// 限速在运行时构造时即按 Cfg 生效（引擎流程 InitialSyncAsync 先于 StartAsync，此前存在
    /// 「限速在 StartActiveLoops 才 Configure、初始全量阶段不限速」的缺陷）。
    /// 返回中文错误或 null。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role != NodeRole.Primary) return null;

        var rt = GetOrCreate(job, pushMode: true);
        var err = await RunFullCompareAsync(rt, ct);
        return err;
    }

    /// <summary>
    /// Primary：启动 Watcher（UseWatcher=true 时）+ 监控循环（防抖批处理 + 周期全量比对，ct 取消时全部停止）。
    /// Standby：只标记 CaughtUp——被动方不启动任何本地循环，文件由引擎的 TransferServer HTTP 端接收写入 DestDir。
    /// </summary>
    public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role == NodeRole.Primary)
        {
            var rt = GetOrCreate(job, pushMode: true);
            StartActiveLoops(rt);
        }
        else
        {
            // 被动方：替换为 Standby 运行时（CatchUp 时会用到 LocalRoot=DestDir / RemoteRoot=SourceDir 做拉取补齐）
            StopAndRemove(job.Id);
            var rt = new JobRuntime(job, pushMode: false, _fingerprintBaseDir);
            lock (_lock) _jobs[job.Id] = rt;
            rt.Status.Set("CaughtUp", "待同步 0 个文件", null, initialDone: true, lastSyncUtc: DateTime.UtcNow, depth: 0);
        }
        return Task.CompletedTask;
    }

    /// <summary>停止同步：停 Watcher 与监控循环，移除运行时（GetStatus 回落为 Idle 快照）。</summary>
    public Task StopAsync(SyncJobDefinition job)
    {
        StopAndRemove(job.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 接管前追平：触发一次全量比对并等待完成（budget 超时返回 false）。
    /// Primary 运行时→推送比对；Standby 运行时→从对端 SourceDir 拉取补齐本地 DestDir（对端仍存活的手动倒换场景）。
    /// 追平判定：比对完成后状态非 Error。
    /// </summary>
    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(job.Id, out rt);
        if (rt is null) return true; // 未启动的任务无追平语义（引擎只对 WaitForCatchUp 任务调用）

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(budget);
        try
        {
            await RunFullCompareAsync(rt, budgetCts.Token);
            return rt.Status.Snapshot().State != "Error";
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// 升主：幂等无副作用。方向不在本方法内切换——引擎升主后会以新角色重新调用 StartAsync(role)，
    /// 由 role 参数决定方向（Primary=以本机数据为准推送）。这里只保证不再残留主动循环由 Demote/Stop 负责。
    /// </summary>
    public Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// 降级（主→备）：停止 Watcher 与循环、清 InitialSyncDone；返回 null。
    /// 之后引擎会调用 StartAsync(role=Standby) 以新角色重启（方向由该调用的 role 参数决定，
    /// 本节点变为被动接收方，等待新主的推送）。
    /// </summary>
    public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(job.Id, out rt);
        if (rt is not null)
        {
            StopActiveLoops(rt);
            rt.Status.Set("Idle", "", null, initialDone: false);
        }
        return Task.FromResult<string?>(null);
    }

    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var rt)) return rt.Status.Snapshot();
        }
        return new SyncJobStatus { JobId = jobId, State = "Idle" };
    }

    // ---------- 运行时管理 ----------

    private JobRuntime GetOrCreate(SyncJobDefinition job, bool pushMode)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(job.Id, out var existing) && existing.PushMode == pushMode)
            {
                existing.Job = job; // 热加载：定义可能更新（Settings 变化以最新为准）
                existing.Cfg = FileSyncSettings.FromJob(job);
                EnsureLimiter(existing); // 限速热更新：不限↔限速或值变化即时重设令牌桶
                return existing;
            }
            if (_jobs.TryGetValue(job.Id, out var old))
            {
                StopActiveLoops(old);
                old.Dispose();
            }
            var rt = new JobRuntime(job, pushMode, _fingerprintBaseDir);
            _jobs[job.Id] = rt;
            return rt;
        }
    }

    /// <summary>限速热更新：值变化才重设（新值→令牌桶即刻按新速率补充；0=恢复不限速）。新运行时在构造时已生效。</summary>
    private static void EnsureLimiter(JobRuntime rt)
    {
        if (rt.Limiter.ConfiguredMbps != rt.Cfg.RateLimitMbps)
            rt.Limiter.Configure(rt.Cfg.RateLimitMbps);
    }

    private void StartActiveLoops(JobRuntime rt)
    {
        if (rt.Monitor is not null) { EnsureLimiter(rt); return; } // 已在运行（幂等）：热更新限速仍即时生效
        rt.Cts = new CancellationTokenSource();
        EnsureLimiter(rt); // 兜底热更新场景（新运行时的构造已按 Cfg 生效）
        InstallWatcher(rt);

        // IO 优先级（业务影响控制）：扫描/推送/哈希全链路跑在专用 Lowest 优先级线程。
        // 为什么自带单线程泵而不是 Task.Run+改优先级：async 循环的 await 延续默认回线程池，
        // 池线程被复用、改了优先级会泄漏到无关工作（心跳/引擎循环同池）；泵把全部延续固定回本线程，
        // Lowest 才对整条扫描-传输-哈希链路全程生效。
        // 为什么不用进程级 PROCESS_MODE_BACKGROUND（SetProcessInformation）：它会把整个 Agent 进程
        // （含心跳收发、仲裁、控制通道）一起降为后台 IO 优先级——集群大脑被降级会拖慢故障检测，得不偿失。
        // 取舍备注：初始全量（InitialSyncAsync）运行在引擎的构建线程上，线程归属引擎，本模块不改其优先级。
        var pump = new LowPriorityPump($"hotha-files-sync-{rt.Job.Id}");
        rt.Pump = pump;
        pump.Start(() =>
        {
            var loop = MonitorLoopAsync(rt);
            _ = loop.ContinueWith(_ => pump.Shutdown()); // 循环退出（ct 取消）→ 关泵结束线程
        });
        rt.Monitor = pump.Completion;
    }

    private static void InstallWatcher(JobRuntime rt)
    {
        if (!rt.Cfg.UseWatcher) return;
        if (!Directory.Exists(rt.LocalRoot))
        {
            try { Directory.CreateDirectory(rt.LocalRoot); } catch { /* 稍后全量比对会再报错 */ }
        }

        StopWatcher(rt); // 重建场景先释放旧实例（Error 后重建与首次安装共用本入口）

        var w = new FileSystemWatcher(rt.LocalRoot)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024, // 64KB：任务约定值；太小在突发写入时易溢出（有兜底全量比对）
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                           NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };

        w.Created += (_, e) => SafeRecord(rt, e.FullPath, ClassifyCreated(e.FullPath));
        w.Changed += (_, e) => { if (File.Exists(e.FullPath)) SafeRecord(rt, e.FullPath, ChangeKind.Upsert); };
        w.Deleted += (_, e) => SafeRecord(rt, e.FullPath, ChangeKind.Delete);
        w.Renamed += (_, e) =>
        {
            if (Directory.Exists(e.FullPath))
            {
                // 目录重命名展开：Watcher 对目录内子项不会逐个报事件，只能记「删旧树 + 建新目录」，
                // 新树内容靠紧随的全量比对收敛——mtime/指纹保证未变文件不会被重推，代价只是
                // 一次比对带宽。未选「对端逐子项移动」方案：需要跨两端的两阶段移动状态机，
                // 复杂度与收益不匹配（内网带宽下整树重推更简单可靠）
                SafeRecord(rt, e.OldFullPath, ChangeKind.Delete);
                SafeRecord(rt, e.FullPath, ChangeKind.Mkdir);
                rt.RescanRequested = true; // 立即触发快速比对收敛子项（不等周期）
            }
            else
            {
                SafeRecord(rt, e.OldFullPath, ChangeKind.Delete);
                SafeRecord(rt, e.FullPath, ClassifyCreated(e.FullPath));
            }
        };
        w.Error += (_, e) =>
        {
            // 缓冲溢出等：丢事件不可恢复 → 全量比对兜底 + 指数退避重建 Watcher（MonitorLoop 消费 RescanRequested）
            rt.RescanRequested = true;
            rt.Status.SetError($"文件监听异常，将重建监听并触发全量比对：{e.GetException().Message}");
            RebuildWatcherLater(rt);
        };
        w.EnableRaisingEvents = true;
        rt.Watcher = w;
    }

    private static void StopWatcher(JobRuntime rt)
    {
        rt.Watcher?.Dispose();
        rt.Watcher = null;
    }

    /// <summary>Watcher Error 后指数退避重建（1s→2s→…60s 封顶，重建成功即重置）。防重入：同一时刻至多一个重建循环。</summary>
    private static void RebuildWatcherLater(JobRuntime rt)
    {
        if (!rt.Cfg.UseWatcher) return;
        if (Interlocked.Exchange(ref rt.WatcherRebuilding, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!rt.Cts.IsCancellationRequested)
                {
                    rt.WatcherRebuildBackoffSec = rt.WatcherRebuildBackoffSec <= 0
                        ? 1
                        : Math.Min(rt.WatcherRebuildBackoffSec * 2, 60);
                    try { await Task.Delay(TimeSpan.FromSeconds(rt.WatcherRebuildBackoffSec), rt.Cts.Token); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        InstallWatcher(rt);
                        rt.WatcherRebuildBackoffSec = 0; // 成功重置：下次 Error 从 1s 重新起步
                        return;
                    }
                    catch { /* 重建失败继续退避重试（目录暂不可用等） */ }
                }
            }
            finally
            {
                rt.WatcherRebuilding = 0;
            }
        });
    }

    private static ChangeKind ClassifyCreated(string fullPath) =>
        Directory.Exists(fullPath) ? ChangeKind.Mkdir : ChangeKind.Upsert;

    private static void SafeRecord(JobRuntime rt, string fullPath, ChangeKind kind)
    {
        try
        {
            var rel = Relativize(rt.LocalRoot, fullPath);
            if (string.IsNullOrEmpty(rel)) return;
            if (GlobMatcher.IsExcluded(rel, rt.Cfg.Exclusions)) return; // 排除项不进同步管道
            rt.Accumulator.Record(rel, kind);
            rt.Status.SetLag($"待同步 {rt.Accumulator.PendingCount} 个文件", rt.Accumulator.PendingCount);
        }
        catch
        {
            // Watcher 回调绝不能抛（会中断订阅）；异常路径靠周期全量比对兜底
        }
    }

    /// <summary>fullPath 相对 root 的路径（'\' 分隔）。前缀剥离失败时回退 Path.GetRelativePath。</summary>
    private static string Relativize(string root, string fullPath)
    {
        var r = root.TrimEnd('\\');
        if (fullPath.Length > r.Length + 1 &&
            fullPath.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
            return fullPath[(r.Length + 1)..];
        return Path.GetRelativePath(root, fullPath).Replace('/', '\\');
    }

    private static async Task MonitorLoopAsync(JobRuntime rt)
    {
        var ct = rt.Cts.Token;
        var lastFullUtc = DateTime.MinValue;
        var first = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, ct);

                // 传输失败退避中：未到下次尝试时间不消费积压（避免 500ms 空转重击对端）
                if (DateTime.UtcNow < rt.NextRetryAfterUtc) continue;

                if (rt.RescanRequested)
                {
                    rt.RescanRequested = false;
                    await RunFullCompareAsync(rt, ct);
                    lastFullUtc = DateTime.UtcNow;
                    continue;
                }

                var batch = rt.Accumulator.FlushIfQuiet();
                if (batch.Count > 0)
                {
                    var failed = await ProcessBatchAsync(rt, batch, ct);
                    if (failed.Count > 0)
                    {
                        // 批次推送失败：事件不丢弃，全部重新入队 + 指数退避（5s/10s/20s…60s 封顶）
                        foreach (var ch in failed)
                            rt.Accumulator.Record(ch.RelativePath, ch.Kind);
                        rt.RetryBackoffSec = rt.RetryBackoffSec <= 0 ? 5 : Math.Min(rt.RetryBackoffSec * 2, 60);
                        rt.NextRetryAfterUtc = DateTime.UtcNow.AddSeconds(rt.RetryBackoffSec);
                        rt.RescanWhenRecovered = true; // 传输恢复后补一次快速比对，收敛失败期间的缺口
                    }
                    else if (rt.RetryBackoffSec > 0)
                    {
                        // 一次成功批次 = 传输恢复：清退避，并立即做一次快速全量比对（不等周期）
                        rt.RetryBackoffSec = 0;
                        rt.NextRetryAfterUtc = DateTime.MinValue;
                        if (rt.RescanWhenRecovered)
                        {
                            rt.RescanWhenRecovered = false;
                            rt.RescanRequested = true;
                        }
                    }
                }

                if (first || DateTime.UtcNow - lastFullUtc >= TimeSpan.FromSeconds(rt.Cfg.ScanIntervalSec))
                {
                    first = false;
                    await RunFullCompareAsync(rt, ct);
                    lastFullUtc = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                rt.Status.SetError($"同步循环异常：{ex.Message}");
                try { await Task.Delay(2000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // ---------- 全量比对 ----------

    /// <summary>
    /// 一次全量比对（经 Gate 与批处理/其他比对串行化）。返回中文错误或 null。
    /// Transfer 为 null（无引擎环境）→ 状态置 Error，错误「传输通道未就绪」。
    /// </summary>
    private static async Task<string?> RunFullCompareAsync(JobRuntime rt, CancellationToken ct)
    {
        var transfer = SyncRuntime.Transfer;
        if (transfer is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return "传输通道未就绪";
        }

        await rt.Gate.WaitAsync(ct);
        try
        {
            return rt.PushMode
                ? await FullComparePushAsync(rt, transfer, ct)
                : await FullComparePullAsync(rt, transfer, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var msg = $"全量比对失败：{ex.Message}";
            rt.Status.SetError(msg);
            return msg;
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    /// <summary>主视角全量比对：补建目录 → 补推缺失/过旧文件 → 删除对端多余项（MirrorDeletes）。</summary>
    private static async Task<string?> FullComparePushAsync(JobRuntime rt, ISyncTransfer t, CancellationToken ct)
    {
        rt.Status.SetState("Syncing", "全量比对中…");

        List<LocalFileInfo> local;
        bool localComplete;
        try { (local, localComplete) = MirrorScanner.ScanLocal(rt.Cfg.SourceDir, rt.Cfg.Exclusions); }
        catch (Exception ex)
        {
            rt.Status.SetError($"扫描本地目录失败：{ex.Message}");
            return $"扫描本地目录失败：{ex.Message}";
        }

        var (remote, remoteComplete) = await MirrorScanner.ScanPeerAsync(t, rt.Cfg.DestDir, rt.Cfg.Exclusions, ct);

        // 保守铁律：任一侧扫描不完整时禁用镜像删除——「本地/对端没有」可能是枚举失败而非真删除，
        // 基于残缺清单删除会把对端整棵子树误删（审计缺陷 C12）。推送方向不受影响（缺失重推幂等无害）
        var mirrorDeletes = rt.Cfg.MirrorDeletes && localComplete && remoteComplete;
        if (rt.Cfg.MirrorDeletes && !mirrorDeletes)
            rt.Status.SetState("Syncing", $"扫描不完整（本周期跳过镜像删除：{(localComplete ? "对端" : "本地")}列举失败）");

        var diff = MirrorScanner.ComputeDiff(local, remote, rt.Cfg.DestDir, mirrorDeletes, rt.Fingerprints.View);

        var failures = 0;
        string? firstErr = null;

        // 内容校验（VerifyChecksum=true）：Size+mtime 一致的文件再比 SHA256（防位腐烂/绕过通道的改动）。
        // 两侧都分块流式（本地 ComputeFileSha256 / 对端 /hash 端点），大文件不进内存。
        // 逐文件远端调用有代价，因此做成开关（默认关），只在追求强一致的任务上开启
        if (rt.Cfg.VerifyChecksum && t is IEnhancedSyncTransfer enhanced)
        {
            var pushRels = diff.PushFiles.Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remoteFiles = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in remote)
            {
                if (r.IsDirectory) continue;
                var rel = MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath);
                if (rel.Length > 0) remoteFiles[rel] = r;
            }
            foreach (var l in local)
            {
                if (l.IsDirectory || pushRels.Contains(l.RelativePath)) continue; // 已判定要推的不必复核
                if (!remoteFiles.TryGetValue(l.RelativePath, out var rf)) continue; // 远端缺失 → 本来就要推
                try
                {
                    var peerSha = await enhanced.GetPeerSha256Async(rf.FullPath, ct);
                    if (peerSha is null) { diff.PushFiles.Add(l); continue; } // 校验中文件消失 → 重推由推送路径处理
                    var localSha = MirrorScanner.ComputeFileSha256(Path.Combine(rt.Cfg.SourceDir, l.RelativePath));
                    if (!string.Equals(localSha, peerSha, StringComparison.OrdinalIgnoreCase))
                        diff.PushFiles.Add(l); // 元数据一致但内容不同 → 重推（推送自身还带落盘校验双保险）
                }
                catch (Exception ex) { failures++; firstErr ??= $"校验 {l.RelativePath}: {ex.Message}"; }
            }
        }

        foreach (var relDir in diff.Mkdirs)
        {
            try { await t.MkdirOnPeerAsync(rt.Cfg.ToRemotePath(relDir), ct); }
            catch (Exception ex) { failures++; firstErr ??= $"建目录 {relDir}: {ex.Message}"; }
        }

        var pushed = 0;
        foreach (var f in diff.PushFiles)
        {
            try
            {
                await PushOneAsync(rt, t, f.RelativePath, ct);
                pushed++;
            }
            catch (Exception ex) { failures++; firstErr ??= $"推送 {f.RelativePath}: {ex.Message}"; }
        }

        // 删除按深度降序：子项先于父目录；目录条目在其下已无本地存活项时走受管根内递归删除，
        // 否则只摘条目（防误删本地仍存在、恰在被删目录下的存活文件——删目录又立刻重建的竞态窗口）
        var remoteDirSet = new HashSet<string>(
            remote.Where(r => r.IsDirectory).Select(r => MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath)),
            StringComparer.OrdinalIgnoreCase);
        var localRels = new HashSet<string>(local.Select(l => l.RelativePath), StringComparer.OrdinalIgnoreCase);

        var deleted = 0;
        foreach (var rel in diff.DeleteRelPaths.OrderByDescending(x => x.Length))
        {
            try
            {
                var remotePath = rt.Cfg.ToRemotePath(rel);
                if (remoteDirSet.Contains(rel))
                {
                    var hasLocalUnder = localRels.Any(p => p.StartsWith(rel + "\\", StringComparison.OrdinalIgnoreCase));
                    if (!hasLocalUnder && t is IEnhancedSyncTransfer enhancedDel)
                        await enhancedDel.DeleteDirOnPeerAsync(remotePath, rt.Cfg.DestDir, ct); // 整树递归删（服务端有防误删闸门）
                    else
                        await t.DeleteOnPeerAsync(remotePath, ct); // 退化：仅文件级删除，空目录残留由后续比对收敛
                }
                else
                {
                    await t.DeleteOnPeerAsync(remotePath, ct);
                }
                deleted++;
            }
            catch (Exception ex) { failures++; firstErr ??= $"删除对端 {rel}: {ex.Message}"; }
        }

        if (failures > 0)
        {
            var msg = $"{failures} 项同步失败（{firstErr}）";
            rt.Status.SetError(msg);
            return msg;
        }

        rt.Status.Set("CaughtUp", $"待同步 {rt.Accumulator.PendingCount} 个文件", null,
            initialDone: true, lastSyncUtc: DateTime.UtcNow, depth: rt.Accumulator.PendingCount);
        return null;
    }

    /// <summary>
    /// 推送单个文件（含竞态处理），分块流式限速：1MB 一块，每块先过令牌桶再写入请求流——
    /// 消除「先等足整文件配额再全速突发」的限速语义缺陷（大文件长等后挤占业务带宽）；
    /// 文件小于块大小自然退化为一次等待一次发送。成功后记录推送指纹（Size+截秒 mtime，持久化）。
    /// </summary>
    private static async Task PushOneAsync(JobRuntime rt, ISyncTransfer t, string relPath, CancellationToken ct)
    {
        var localPath = Path.Combine(rt.Cfg.SourceDir, relPath);
        var remotePath = rt.Cfg.ToRemotePath(relPath);

        if (!File.Exists(localPath))
        {
            // 快照后文件又被删：直接把删除传播过去，保持镜像一致
            await PropagateDeleteAsync(rt, t, remotePath, relPath, ct);
            return;
        }

        // 对端父目录保障（PUT 端也会建父目录，这里显式建一次符合"目录创建→Mkdir"约定）
        var parent = Path.GetDirectoryName(relPath);
        if (!string.IsNullOrEmpty(parent))
            await t.MkdirOnPeerAsync(rt.Cfg.ToRemotePath(parent), ct);

        var fi = new FileInfo(localPath);
        if (t is IEnhancedSyncTransfer http)
        {
            // HTTP 通道：分块流式（逐块限速）+ 保留源 mtime + 内容 SHA256（服务端校验失败删半成品返 400，
            // 失败重试由批次/比对机制承担）
            await http.PushStreamToPeerAsync(localPath, remotePath, PushChunkBytes,
                (bytes, token) => rt.Limiter.WaitAsync(bytes, token),
                fi.LastWriteTimeUtc, sendChecksum: true, ct);
        }
        else
        {
            // 非 HTTP 通道（测试假件等）：退回整文件路径，限速只能发送前整文件等待（语义弱化但行为正确）
            await rt.Limiter.WaitAsync(fi.Length, ct);
            await t.PushToPeerAsync(localPath, remotePath, ct);
        }
        rt.Fingerprints.Set(relPath, fi.Length, fi.LastWriteTimeUtc); // 推送成功 → 记指纹（限频持久化）
    }

    /// <summary>
    /// 传播删除：对端是目录时递归删（受管根校验在服务端），文件则普通删除；本地指纹同步移除。
    /// 目录删除事件意味着本地整棵子树已消失，直接递归删对端同目录；若期间有本地重建竞态，
    /// 后续全量比对会把存活项补回（事件流与比对兜底共同收敛）。
    /// </summary>
    private static async Task PropagateDeleteAsync(JobRuntime rt, ISyncTransfer t, string remotePath, string relPath, CancellationToken ct)
    {
        RemoteFileInfo? rf = null;
        try { rf = await t.StatOnPeerAsync(remotePath, ct); }
        catch { /* stat 失败仍尝试删除（对端可能恰好已不存在） */ }

        if (rf?.IsDirectory == true && t is IEnhancedSyncTransfer http)
            await http.DeleteDirOnPeerAsync(remotePath, rt.Cfg.DestDir, ct);
        else
            await t.DeleteOnPeerAsync(remotePath, ct);

        rt.Fingerprints.Remove(relPath);
    }

    /// <summary>
    /// 备视角全量比对（CatchUp 拉取）：对端 SourceDir 为准，补齐本地 DestDir。
    /// 关键点：写入本地后把 LastWriteTimeUtc 设回对端值——否则本地 mtime=写入时刻，
    /// 与对端永不相等，每次比对都会重复拉取。
    /// </summary>
    private static async Task<string?> FullComparePullAsync(JobRuntime rt, ISyncTransfer t, CancellationToken ct)
    {
        rt.Status.SetState("Syncing", "全量比对中…");
        try { Directory.CreateDirectory(rt.LocalRoot); }
        catch (Exception ex)
        {
            rt.Status.SetError($"创建本地目录失败：{ex.Message}");
            return $"创建本地目录失败：{ex.Message}";
        }

        var (remote, remoteComplete) = await MirrorScanner.ScanPeerAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct);
        var (local, localComplete) = MirrorScanner.ScanLocal(rt.LocalRoot, rt.Cfg.Exclusions);
        var localFiles = local.Where(l => !l.IsDirectory)
            .ToDictionary(l => l.RelativePath, l => l, StringComparer.OrdinalIgnoreCase);
        var localDirs = local.Where(l => l.IsDirectory)
            .Select(l => l.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remoteRelFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var failures = 0;
        string? firstErr = null;

        foreach (var r in remote)
        {
            var rel = MirrorScanner.ToRelative(rt.RemoteRoot, r.FullPath);
            if (string.IsNullOrEmpty(rel)) continue;
            if (r.IsDirectory)
            {
                if (!localDirs.Contains(rel))
                {
                    try { Directory.CreateDirectory(Path.Combine(rt.LocalRoot, rel)); }
                    catch (Exception ex) { failures++; firstErr ??= $"建目录 {rel}: {ex.Message}"; }
                }
                continue;
            }
            remoteRelFiles.Add(rel);
            var target = Path.Combine(rt.LocalRoot, rel);
            var needPull = true;
            if (localFiles.TryGetValue(rel, out var lf))
            {
                // 增量判定：Size+LastWriteTimeUtc（截断到秒）一致则跳过
                needPull = lf.Size != r.Size ||
                           MirrorScanner.TruncateToSecond(lf.LastWriteTimeUtc) != MirrorScanner.TruncateToSecond(r.LastWriteTimeUtc);
            }
            if (!needPull) continue;

            try
            {
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = target + ".hotha.pull.tmp";
                await using (var src = await t.OpenReadFromPeerAsync(r.FullPath, ct))
                await using (var dst = File.Create(tmp))
                {
                    await src.CopyToAsync(dst, ct);
                }
                File.Move(tmp, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, r.LastWriteTimeUtc); // 保留源时间戳，保证下次比对幂等
            }
            catch (Exception ex) { failures++; firstErr ??= $"拉取 {rel}: {ex.Message}"; }
        }

        // 本地多余项（对端已删）：MirrorDeletes 时镜像删除。
        // 保守铁律：任一侧扫描不完整即跳过并计为失败——「对端没有」可能是列举失败而非真删除，
        // 基于残缺清单删除会把本地整层数据删光（审计缺陷 C11）；计失败同时阻断下方 CaughtUp 误报
        var deleted = 0;
        var scanSafe = remoteComplete && localComplete;
        if (rt.Cfg.MirrorDeletes && !scanSafe)
        {
            failures++;
            var incompleteMsg = $"{(remoteComplete ? "本地目录扫描" : "对端目录列举")}不完整，本周期跳过本地镜像删除（防误删）";
            rt.Status.SetState("Syncing", incompleteMsg);
            firstErr ??= incompleteMsg;
        }
        if (rt.Cfg.MirrorDeletes && scanSafe)
        {
            foreach (var lf in localFiles.Values)
            {
                if (remoteRelFiles.Contains(lf.RelativePath)) continue;
                try { File.Delete(Path.Combine(rt.LocalRoot, lf.RelativePath)); deleted++; }
                catch (Exception ex) { failures++; firstErr ??= $"删除本地 {lf.RelativePath}: {ex.Message}"; }
            }
            foreach (var d in localDirs.OrderByDescending(x => x.Length)) // 深度优先：子目录先清才可能删掉父目录
            {
                if (remote.Any(r => r.IsDirectory && MirrorScanner.ToRelative(rt.RemoteRoot, r.FullPath)
                        .Equals(d, StringComparison.OrdinalIgnoreCase))) continue;
                try { Directory.Delete(Path.Combine(rt.LocalRoot, d), false); deleted++; }
                catch { /* 非空目录跳过（其中有未删净的文件时属正常竞态） */ }
            }
        }

        if (failures > 0)
        {
            var msg = $"{failures} 项拉取失败（{firstErr}）";
            rt.Status.SetError(msg);
            return msg;
        }

        rt.Status.Set("CaughtUp", $"待同步 0 个文件", null,
            initialDone: true, lastSyncUtc: DateTime.UtcNow, depth: 0);
        return null;
    }

    // ---------- 增量批处理 ----------

    /// <summary>
    /// 处理防抖后的一批变更：Mkdir → Delete → Upsert（StatOnPeer 相等跳过，否则推送）。
    /// 返回失败项（不抛）：上层把它们重新入队并按指数退避重试——事件不因传输故障而丢失。
    /// </summary>
    private static async Task<List<PendingChange>> ProcessBatchAsync(JobRuntime rt, List<PendingChange> batch, CancellationToken ct)
    {
        var t = SyncRuntime.Transfer;
        if (t is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return batch; // 全批失败：退回重试队列
        }

        await rt.Gate.WaitAsync(ct);
        try
        {
            rt.Status.SetState("Syncing", $"待同步 {rt.Accumulator.PendingCount + batch.Count} 个文件",
                depth: rt.Accumulator.PendingCount + batch.Count);
            var failed = new List<PendingChange>();
            string? firstErr = null;

            foreach (var ch in batch)
            {
                var remotePath = rt.Cfg.ToRemotePath(ch.RelativePath);
                try
                {
                    switch (ch.Kind)
                    {
                        case ChangeKind.Mkdir:
                            await t.MkdirOnPeerAsync(remotePath, ct);
                            break;

                        case ChangeKind.Delete:
                            // 目录/文件统一走传播删除（对端目录形态时递归删，见 PropagateDeleteAsync 注释）
                            await PropagateDeleteAsync(rt, t, remotePath, ch.RelativePath, ct);
                            break;

                        case ChangeKind.Upsert:
                        {
                            var localPath = Path.Combine(rt.Cfg.SourceDir, ch.RelativePath);
                            if (!File.Exists(localPath))
                            {
                                // 事件排队期间文件又被删：按删除传播
                                await PropagateDeleteAsync(rt, t, remotePath, ch.RelativePath, ct);
                                break;
                            }
                            var localFi = new FileInfo(localPath);
                            var remoteFi = await t.StatOnPeerAsync(remotePath, ct);

                            if (remoteFi is not null && !MirrorScanner.NeedsPush(
                                    new LocalFileInfo(ch.RelativePath, false, localFi.Length, localFi.LastWriteTimeUtc),
                                    remoteFi, rt.Fingerprints.View))
                            {
                                break; // 增量判定：Size+LastWriteTimeUtc(截秒) 一致（或命中推送指纹）→ 跳过
                            }
                            await PushOneAsync(rt, t, ch.RelativePath, ct);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failed.Add(ch); firstErr ??= $"{ch.RelativePath}: {ex.Message}"; }
            }

            if (failed.Count > 0)
                rt.Status.SetError($"{failed.Count} 个文件同步失败（{firstErr}），已重新排队按退避重试");
            else
                rt.Status.Set("CaughtUp", $"待同步 {rt.Accumulator.PendingCount} 个文件", null,
                    lastSyncUtc: DateTime.UtcNow, depth: rt.Accumulator.PendingCount);
            return failed;
        }
        finally
        {
            rt.Gate.Release();
        }
    }

    // ---------- 停止 ----------

    private void StopActiveLoops(JobRuntime rt)
    {
        rt.Cts.Cancel();
        StopWatcher(rt);
        rt.Pump?.Dispose(); // 关泵：等低优先级线程退出（≤5s；监控 500ms tick 会及时观察到取消）
        rt.Pump = null;
        rt.Monitor = null; // 允许后续 StartActiveLoops 重启
        rt.Fingerprints.Flush(); // 停止时兜底落盘指纹（限频落盘可能落后于内存）
    }

    private void StopAndRemove(string jobId)
    {
        JobRuntime? rt;
        lock (_lock)
        {
            if (!_jobs.Remove(jobId, out rt)) return;
        }
        StopActiveLoops(rt);
        rt.Dispose();
    }

    // ---------- 运行时 ----------

    /// <summary>单 job 运行时：方向、Watcher、监控循环、状态盒。PushMode 决定 LocalRoot/RemoteRoot。</summary>
    private sealed class JobRuntime : IDisposable
    {
        public SyncJobDefinition Job;
        public readonly bool PushMode;
        public FileSyncSettings Cfg;
        public readonly ChangeAccumulator Accumulator = new();
        public FileSystemWatcher? Watcher;
        public CancellationTokenSource Cts = new();
        public Task? Monitor;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile bool RescanRequested;
        public readonly StatusBox Status;
        /// <summary>推送指纹（持久化仓库）：相对路径 → 推送成功时的 Size+mtime。重启后仍有效，防周期比对整库重推。</summary>
        public readonly FingerprintStore Fingerprints;
        /// <summary>批次失败重试退避（秒，0=无退避）：5/10/20…60 封顶，一次成功批次即清零。</summary>
        public int RetryBackoffSec;
        /// <summary>退避生效期：当前时间早于该时刻不消费积压批。</summary>
        public DateTime NextRetryAfterUtc = DateTime.MinValue;
        /// <summary>传输恢复（一次成功批次）后补一次快速全量比对（不等周期）。</summary>
        public bool RescanWhenRecovered;
        /// <summary>Watcher Error 重建退避（秒）与重建中标志（防重入）。</summary>
        public int WatcherRebuildBackoffSec;
        public int WatcherRebuilding;
        /// <summary>低优先级监控线程泵（扫描/传输/哈希的承载线程）。</summary>
        public LowPriorityPump? Pump;

        public string LocalRoot => PushMode ? Cfg.SourceDir : Cfg.DestDir;
        /// <summary>限速桶：构造即按 Cfg 生效——引擎流程 InitialSyncAsync 先于 StartAsync，初始全量同样受限速约束。</summary>
        public RateLimiter Limiter { get; }
        public string RemoteRoot => PushMode ? Cfg.DestDir : Cfg.SourceDir;

        public JobRuntime(SyncJobDefinition job, bool pushMode, string? fingerprintBaseDir)
        {
            Job = job;
            PushMode = pushMode;
            Cfg = FileSyncSettings.FromJob(job);
            Limiter = new RateLimiter(Cfg.RateLimitMbps);
            Fingerprints = new FingerprintStore(job.Id, Cfg.SourceDir, fingerprintBaseDir);
            Status = new StatusBox(job.Id);
        }

        public void Dispose()
        {
            Cts.Cancel();
            Cts.Dispose();
            Gate.Dispose();
            Fingerprints.Flush(); // 销毁兜底（StopActiveLoops 已 Flush 过，此处幂等跳过）
        }
    }

    /// <summary>
    /// 单线程泵：一个 Lowest 优先级专用线程 + 同步上下文，把 async 监控循环的全部延续固定在该线程执行。
    /// Start 投递首个工作项并启动线程；async 延续经 PumpContext.Post 回队；Shutdown 停止收单，线程排空后退出。
    /// </summary>
    private sealed class LowPriorityPump : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LowPriorityPump(string threadName)
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Priority = ThreadPriority.Lowest, // 文件同步的扫描/传输/哈希不与业务和心跳抢 CPU/磁盘
                Name = threadName
            };
        }

        public Task Completion => _completion.Task;

        public void Start(Action first)
        {
            _queue.Add(first);
            _thread.Start();
        }

        public void Shutdown() => _queue.CompleteAdding();

        private void Run()
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new PumpContext(this));
                foreach (var action in _queue.GetConsumingEnumerable())
                    action();
            }
            finally
            {
                _completion.TrySetResult();
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            try { _completion.Task.Wait(TimeSpan.FromSeconds(5)); } catch { /* 未按期退出不强杀（后台线程随进程终止） */ }
            _queue.Dispose();
        }

        private sealed class PumpContext : SynchronizationContext
        {
            private readonly LowPriorityPump _pump;

            public PumpContext(LowPriorityPump pump) => _pump = pump;

            public override void Post(SendOrPostCallback d, object? state)
            {
                try { _pump._queue.Add(() => d(state)); }
                catch (InvalidOperationException) { /* 泵已停：丢弃延续（仅停机竞态窗口出现） */ }
            }
        }
    }

    /// <summary>线程安全的状态盒：所有状态流转集中在此，GetStatus 取快照。</summary>
    private sealed class StatusBox
    {
        private readonly object _lock = new();
        private readonly SyncJobStatus _st;
        private int? _queueDepth;

        public StatusBox(string jobId) => _st = new SyncJobStatus { JobId = jobId };

        public void Set(string state, string lag, string? error, bool? initialDone = null,
            DateTime? lastSyncUtc = null, int? depth = null)
        {
            lock (_lock)
            {
                _st.State = state;
                _st.Lag = lag;
                _st.LastError = error;
                if (initialDone.HasValue) _st.InitialSyncDone = initialDone.Value;
                if (lastSyncUtc.HasValue) _st.LastSyncUtc = lastSyncUtc.Value;
                if (depth.HasValue) _queueDepth = depth.Value;
            }
        }

        public void SetState(string state, string lag, int? depth = null)
        {
            lock (_lock) { _st.State = state; _st.Lag = lag; if (depth.HasValue) _queueDepth = depth.Value; }
        }

        public void SetLag(string lag, int? depth = null)
        {
            lock (_lock) { _st.Lag = lag; if (depth.HasValue) _queueDepth = depth.Value; }
        }

        public void SetError(string error)
        {
            lock (_lock) { _st.State = "Error"; _st.LastError = error; }
        }

        public SyncJobStatus Snapshot()
        {
            lock (_lock)
            {
                // 结构化延迟语义：LagSeconds=当前时间-最后成功同步时间（供 Dashboard 徽章与回切门控消费）；
                // 超过告警阈值时在展示文案中标注——事件日志/邮件告警链路需组合根注入日志通道（Provider 无 RingEventLog），
                // 引擎侧消费 LagSeconds 写 RingEventLog.Warn 即可命中 Alerter 关键字告警
                int? lagSeconds = null;
                var lagText = _st.Lag;
                if (_st.LastSyncUtc.HasValue)
                {
                    lagSeconds = Math.Max(0, (int)(DateTime.UtcNow - _st.LastSyncUtc.Value).TotalSeconds);
                    if (lagSeconds > LagAlertThresholdSec)
                        lagText = $"距上次成功同步 {lagSeconds}s（超过 {LagAlertThresholdSec} 秒告警阈值）";
                }
                return new SyncJobStatus
                {
                    JobId = _st.JobId,
                    State = _st.State,
                    Lag = lagText,
                    LastError = _st.LastError,
                    LastSyncUtc = _st.LastSyncUtc,
                    InitialSyncDone = _st.InitialSyncDone,
                    LagSeconds = lagSeconds,
                    QueueDepth = _queueDepth
                };
            }
        }
    }
}
