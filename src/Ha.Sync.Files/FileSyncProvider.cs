using System.Collections.Concurrent;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.Files;

/// <summary>
/// 文件目录镜像 Provider（Id="files"）：主节点 SourceDir 实时镜像到备节点 DestDir。
/// 机制：FileSystemWatcher（64KB 缓冲，Changed/Created/Deleted/Renamed）→ ChangeAccumulator 逐路径防抖
/// （最后一次事件后静默 3 秒出队，热文件至多滞留 10 秒）→ 经 ISyncTransfer 推送到对端；
/// 周期性（ScanIntervalSec，默认 300s）、目录重命名与传输恢复触发的全量比对兜底。
/// 方向模型：StartAsync(role) 决定方向——Primary=主动推送（SourceDir→对端 DestDir），
/// Standby=被动接收（HTTP 接收端由引擎的 TransferServer 承担）+ 周期轻量对账给出真实状态 + CatchUp 时从对端拉取补齐。
/// 一个 Provider 实例管理多个 job（Dictionary），运行时状态与传输操作均串行化（每 job 一个信号量）。
/// 传输特性：HTTP 通道（IEnhancedSyncTransfer）下分块流式限速（1MB/块过令牌桶）、PUT 保留源 mtime、
/// 内容 SHA256 校验（端到端，verifyChecksum 开关再加全量比对复核）、大文件断点续传、受管根内目录递归删除。
/// 推送前先把源文件落到本机快照（见 FileSnapshot）：业务正在读写的文件也能读到一份确定的内容，哈希与发送用同一份数据。
/// 数据安全三条铁律：
///  ① 任一侧目录扫描不完整（权限/IO/列举失败）时禁用镜像删除并把告警写入状态（审计缺陷 C11/C12）；
///  ② 镜像删除只删本任务同步过的路径——目标端有、源端没有、台账里也没有的文件是「来历不明」的文件，只告警不删，
///     用户明确发起的完全镜像才清除（FIL-07：备机上与任务无关的数据曾被递归删除）；
///  ③ 覆盖/删除对端文件前先比台账：对端那一版在上次同步之后被改过（原主任期内没来得及同步出去的写入）就先隔离到
///     目标目录下的 _HotHA_冲突文件\<时间>\<相对路径>，再写本机版本，绝不静默丢失（FIL-06）。
/// 失败韧性：传输层失败（对端不可达）→ 任务级退避 5s→60s；单个文件推不动（被占用/读到一半被改写/对端拒收）→
/// 只让该文件指数退避 5s→300s，同任务其他文件照常同步（FIL-05）。对端不可达时先做 3 秒轻量探测快速失败（FIL-03）。
/// 业务影响控制：初始全量可配置低峰窗口（InitialSyncWindow）；窗口外不阻塞调用方，由运行时到窗口自动执行；
/// 扫描/推送/哈希全部跑在后台模式（Very Low IO 优先级）的专用泵线程上（见 StartActiveLoops 注释）。
/// 注意：本模块属应用层，async 方法一律不 ConfigureAwait(false)——低优先级泵依赖同步上下文流转。
/// </summary>
public sealed partial class FileSyncProvider : ISyncProvider, ISwitchDivergenceProbe, IPlannedSwitchoverHook
{
    public string Id => "files";
    public string DisplayName => "文件目录镜像同步";
    public IReadOnlyList<string> SupportedVersions { get; } = new[] { "NTFS", "ReFS", "SMB 目录" };

    /// <summary>分块流式推送的块大小（1MB）：每块独立过令牌桶，限速均匀；文件小于块退化为一次。</summary>
    private const long PushChunkBytes = 1024 * 1024;

    /// <summary>LagSeconds 告警阈值（秒）：距上次成功同步超过该值发告警事件并标注状态（任务书第五章第 5 条）。</summary>
    internal const int LagAlertThresholdSec = 300;

    /// <summary>
    /// 批量推送并发度（rclone transfers=4 对标）：网络等待并行、本地盘 IO 仍受低优先级泵约束。
    /// 海量小文件首同步/追平时间约除以 N；限速令牌桶全局共享不受影响（并发的是等待不是带宽）。
    /// </summary>
    private const int PushConcurrency = 4;

    /// <summary>
    /// 事件风暴上卷阈值（syncthing watchaggregator maxFiles=512 对标）：待处理变更积压超过该值即放弃逐条传播，
    /// 丢弃积压并请求全量比对（对账幂等收敛）。删除事件例外——MirrorDeletes 关闭时全量比对不会删它们，必须保留。
    /// </summary>
    internal static int PendingStormThreshold = 1000; // static 而非 const：测试用小阈值复现风暴

    /// <summary>一轮里连续这么多条传输层失败即熔断本轮（对端在比对中途掉线时不必把每个文件都等一遍连接超时）。</summary>
    private const int TransportFailCircuitThreshold = 3;

    /// <summary>对端连通性探测的硬超时：对端断电时 TCP 连接要约 21 秒才失败，探测不能等那么久。</summary>
    internal static readonly TimeSpan PeerProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>目录重命名/Watcher Error 触发的即时全量比对的最小间隔：应用频繁重命名目录时不至于每秒两次全盘扫描。</summary>
    private static readonly TimeSpan RescanMinInterval = TimeSpan.FromSeconds(5);

    /// <summary>告警类事件的限频间隔（与各数据库 Provider 的滞后/持续错误告警同口径）。</summary>
    private static readonly TimeSpan AlertInterval = TimeSpan.FromMinutes(5);

    internal const string StateSyncing = "Syncing";
    internal const string StateCaughtUp = "CaughtUp";
    internal const string StateError = "Error";
    internal const string StateIdle = "Idle";

    private readonly object _lock = new();
    private readonly Dictionary<string, JobRuntime> _jobs = new(StringComparer.Ordinal);
    /// <summary>指纹目录（null=配置目录缺省解析；测试传入隔离目录，不得写宿主机真实 ProgramData）。</summary>
    private readonly string? _fingerprintBaseDir;

    public FileSyncProvider(string? fingerprintBaseDir = null) => _fingerprintBaseDir = fingerprintBaseDir;

    // ---------- 校验 ----------

    /// <summary>
    /// 配置校验：结构（路径形态、危险目录、源目标自嵌套、限速取值、窗口格式）+ 数值项 + 主节点上源目录必须存在。
    /// 只看得到单个任务：与其他任务的目标目录重叠由 ValidateJobSet（配置校验入口）和运行时的 RuntimeProblem 兜底。
    /// 返回人可读的错误（null=通过）。禁止在此写任何状态。
    /// </summary>
    public string? ValidateSettings(SyncJobDefinition job, bool onPrimary)
    {
        var idProblem = JobIdProblem(job.Id);
        if (idProblem is not null) return idProblem;
        var s = job.Settings;
        var structural = FileSyncSettings.Validate(s);
        if (structural is not null) return structural;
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
        try
        {
            var cfg = FileSyncSettings.FromJob(job);
            if (onPrimary && !Directory.Exists(cfg.SourceDir))
                return $"SourceDir 目录不存在：{cfg.SourceDir}（请在主节点上先创建该目录）";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        return null;
    }

    /// <summary>
    /// 多任务联合校验：同一集群内两个文件任务的目标目录相同或互相包含而源目录不同时拒绝——两任务的比对会互相删对方
    /// 推送的文件。ValidateSettings 只看得到单个任务，配置保存/引擎应对本 Provider 的全部任务调用本方法。
    /// 返回每条冲突的中文说明（空=无冲突）。
    /// </summary>
    public static IReadOnlyList<string> ValidateJobSet(IEnumerable<SyncJobDefinition> jobs)
    {
        var problems = new List<string>();
        foreach (var job in jobs.Where(j => j.Kind == SyncKind.Files))
        {
            if (JobIdProblem(job.Id) is { } idProblem) problems.Add(idProblem);
        }
        problems.AddRange(PathSafety.CrossJobDestOverlap(jobs.Where(j => j.Kind == SyncKind.Files)).Select(c => c.Reason));
        return problems;
    }

    /// <summary>
    /// 任务 Id 的合法性：它被拼进台账与校验日志的文件名（filesync\{id}.fp.json、logs\verify-{id}.log）——
    /// 含路径分隔符、`..` 或冒号（NTFS 备用数据流）的 Id 会让台账越出 filesync 目录、写到别处或恒写失败且静默。
    /// 默认生成的 Id 是 12 位十六进制；手改配置里的其它写法在这里被明确拒绝，而不是悄悄写到意想不到的地方。
    /// 返回 null=合法。
    /// </summary>
    internal static string? JobIdProblem(string? jobId)
    {
        var id = (jobId ?? "").Trim();
        if (id.Length == 0 || id.Length > 64 || id is "." or "..") return $"任务 Id「{jobId}」不合法：长度须为 1~64，且不能是「.」或「..」";
        foreach (var c in id)
        {
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
            if (!ok)
                return $"任务 Id「{jobId}」不合法：只能由字母、数字、下划线、连字符、点组成（它被用作台账与校验日志文件名的一部分）";
        }
        return null;
    }

    private static bool IsBoolish(string v) =>
        bool.TryParse(v, out _) || v.Trim() is "1" or "0";

    // ---------- 生命周期 ----------

    /// <summary>
    /// 全量初始同步 = 一次完整比对。Primary 视角执行（补建目录、补推缺失/过旧文件、按保护规则删除对端多余项）；
    /// Standby 调用时直接返回成功——方向由引擎控制，Standby 只被动接收（PUT 端点写 DestDir）。
    /// 不阻塞调用方（FIL-02）：配置了低峰窗口且当前不在窗口内时立即返回「已排期」说明，窗口开启后由运行时自动执行，
    /// 状态实时显示「等待业务低峰窗口」；窗口内则把比对投递到低优先级泵并在它结束时返回其结果——
    /// 全程可被调用方 CancellationToken 与 StopAsync 打断（每个目录、每批文件检查一次）。
    /// 返回语义：null=这一轮初始比对已执行且无失败；非 null=未执行（已排期/正在进行）或执行了但有失败项的原因。
    /// 「已执行且有失败项」时 InitialSyncDone 标记照样落盘：残留的个别文件由运行时按单文件退避重试，
    /// 不落盘会让引擎的 reconcile 每分钟在线程上内联重跑一遍全量比对。
    /// </summary>
    public async Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role != NodeRole.Primary) return null;

        JobRuntime rt;
        try { rt = GetOrCreate(job, pushMode: true); }
        catch (InvalidOperationException ex) { return ex.Message; }
        var problem = RuntimeProblem(rt);
        if (problem is not null)
        {
            rt.Status.SetError(problem);
            return problem;
        }

        if (rt.Cfg.HasInitialSyncWindow && !rt.Cfg.IsInInitialSyncWindow(DateTime.Now))
        {
            rt.InitialSyncPending = true;
            StartActiveLoops(rt); // 后台到窗口自动执行；期间 Watcher 的增量变更照常同步
            ShowWaitingForWindow(rt);
            return $"初始全量同步尚未执行：当前不在业务低峰窗口 {rt.Cfg.InitialSyncWindow} 内，约 {FormatWait(rt.Cfg.DelayUntilWindowStart(DateTime.Now))} 后自动开始";
        }

        if (rt.Transfer is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return "传输通道未就绪";
        }
        return await RunInitialSyncAsync(rt, ct);
    }

    /// <summary>执行（或确认正在进行）初始全量比对：整轮执行完毕即落盘 InitialSyncDone 标记。</summary>
    private static async Task<string?> RunInitialSyncAsync(JobRuntime rt, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref rt.InitialSyncRunning, 1, 0) == 1)
            return "初始全量同步正在进行中（由运行时后台执行，无需重复触发）";
        try
        {
            StartActiveLoops(rt);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
            var outcome = await RunOnPumpAsync(rt, token => RunCompareAsync(rt, new CompareOptions(CompareReason.Initial, forceRetry: true), token), linked.Token);
            if (outcome.Completed)
            {
                rt.InitialSyncPending = false;
                // 标记落盘（Hyper-V 矩阵实测缺陷）：不持久化时引擎 reconcile（按 NodeStateStore 判断）
                // 每分钟都重做一次全量比对——日志刷屏且无谓 IO；比对本身幂等但结果必须可查
                NodeStateStore.SetInitialSyncDone(rt.Job.Id, true);
            }
            return outcome.Error;
        }
        finally
        {
            Interlocked.Exchange(ref rt.InitialSyncRunning, 0);
        }
    }

    private static void ShowWaitingForWindow(JobRuntime rt)
    {
        var wait = rt.Cfg.DelayUntilWindowStart(DateTime.Now);
        rt.Status.SetState(StateSyncing,
            $"等待业务低峰窗口 {rt.Cfg.InitialSyncWindow}（约 {FormatWait(wait)} 后开始初始全量同步；期间只同步运行中的增量变更）");
    }

    /// <summary>等待时长的人话描述（向上取整到分钟；1 分钟内直接说 1 分钟内）。</summary>
    private static string FormatWait(TimeSpan wait)
    {
        var mins = (int)Math.Ceiling(wait.TotalMinutes);
        if (mins <= 1) return "1 分钟内";
        return mins < 60 ? $"{mins} 分钟" : $"{mins / 60} 小时 {mins % 60} 分钟";
    }

    /// <summary>
    /// Primary：启动 Watcher（UseWatcher=true 时）+ 监控循环（防抖批处理 + 周期全量比对，ct 取消时全部停止）。
    /// Standby：建立接收运行时——DestDir 上的接收 Watcher 记录最近接收时间与计数，周期轻量对账给出
    /// 「与主端一致 / 落后 N 项 / 同步中断」的真实状态（被动方不再一启动就写死「已追平」）。
    /// </summary>
    public Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct)
    {
        if (role == NodeRole.Primary)
        {
            var rt = GetOrCreate(job, pushMode: true);
            var problem = RuntimeProblem(rt);
            if (problem is not null)
            {
                rt.Status.SetError(problem);
                FileEventSink.Error($"任务 [{job.Name}] 未启动：{problem}");
                return Task.CompletedTask;
            }
            StartActiveLoops(rt);
        }
        else
        {
            // 被动方：替换为 Standby 运行时（CatchUp 时会用到 LocalRoot=DestDir / RemoteRoot=SourceDir 做拉取补齐）
            StopAndRemove(job.Id);
            var rt = new JobRuntime(job, pushMode: false, _fingerprintBaseDir);
            lock (_lock) _jobs[job.Id] = rt;
            var problem = RuntimeProblem(rt);
            if (problem is not null)
            {
                rt.Status.SetError(problem);
                FileEventSink.Error($"任务 [{job.Name}] 未启动：{problem}");
                return Task.CompletedTask;
            }
            StartStandbyLoops(rt);
        }
        return Task.CompletedTask;
    }

    /// <summary>停止同步：停 Watcher 与监控循环，移除运行时（GetStatus 回落为 Idle 快照）。正在执行的比对在下一个检查点以取消结束。</summary>
    public Task StopAsync(SyncJobDefinition job)
    {
        StopAndRemove(job.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 升主：幂等无副作用。方向不在本方法内切换——引擎升主后会以新角色重新调用 StartAsync(role)，
    /// 由 role 参数决定方向（Primary=以本机数据为准推送）。
    /// </summary>
    public Task<string?> PromoteAsync(SyncJobDefinition job) => Task.FromResult<string?>(null);

    /// <summary>
    /// 降级（主→备）：停止 Watcher 与循环、解除冻结、清 InitialSyncDone；返回 null。
    /// 之后引擎会调用 StartAsync(role=Standby) 以新角色重启（本节点变为被动接收方，等待新主的推送）。
    /// </summary>
    public Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(job.Id, out rt);
        if (rt is not null)
        {
            rt.Frozen = false;
            StopActiveLoops(rt);
            rt.Status.Set(StateIdle, "", null, initialDone: false);
        }
        return Task.FromResult<string?>(null);
    }

    public SyncJobStatus GetStatus(string jobId)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var rt)) return rt.Status.Snapshot();
        }
        return new SyncJobStatus { JobId = jobId, State = StateIdle };
    }

    /// <summary>接管前置校验：文件任务以「备侧接收运行时已建立」为就绪信号——文件同步无种子屏障概念
    /// （接收方全量收敛靠周期比对与拉取补齐，接管后差异可继续收敛），就绪=被动接收运行时在线。
    /// 数据丢失风险主战场在数据库任务（DB Provider 有严格判据），此处只挡「任务尚未以备角色启动」。</summary>
    public string? ReplicaReady(SyncJobDefinition job)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(job.Id, out rt);
        return ReadinessReason(rt is not null && !rt.PushMode);
    }

    // ---------- 测试观测点（InternalsVisibleTo Ha.Tests；生产代码不调用） ----------

    /// <summary>任务退避与积压的内部计数：任务级退避秒数、单文件退避条目数、被扣住的变更数、累积器待处理数。</summary>
    internal (int RetryBackoffSec, int BackoffItems, int Deferred, int Pending) InternalsForTests(string jobId)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(jobId, out rt);
        return rt is null
            ? (0, 0, 0, 0)
            : (rt.RetryBackoffSec, rt.ItemBackoff.Count, rt.DeferredCount, rt.Accumulator.PendingCount);
    }

    /// <summary>测试注入一条增量变更（不经 Watcher）：增量路径里有些分支只在「变更事件恰好长成某个形状」时
    /// 可达（如仅大小写改名且丢失了删除事件），真实 Watcher 无法确定性地构造——直接往累积器里记。</summary>
    internal void RecordChangeForTests(string jobId, string relativePath, ChangeKind kind)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(jobId, out rt);
        rt?.Accumulator.Record(relativePath, kind);
    }

    /// <summary>泵线程的结束任务（停机韧性用例据此确认线程自行退出）。泵未启动过时返回已完成的任务。</summary>
    internal Task PumpCompletionForTests(string jobId)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(jobId, out rt);
        return rt?.Pump?.Completion ?? Task.CompletedTask;
    }

    /// <summary>泵线程进入后台模式后的 IO 优先级（0=Very Low，2=Normal）；尚未启动为 null。</summary>
    internal int? PumpIoPriorityForTests(string jobId)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(jobId, out rt);
        return rt?.Pump?.IoPriority;
    }

    // internal：直测真实实现（InternalsVisibleTo Ha.Tests）；纯判定逻辑
    internal static string? ReadinessReason(bool standbyRuntimeUp) =>
        standbyRuntimeUp ? null : "文件同步任务尚未以备角色运行（初始启动未完成）";

    /// <summary>
    /// 回切偏差检测（ISwitchDivergenceProbe）：
    /// 按当前运行时视角扫描两侧清单，报告被动侧相对权威侧的「多余+更新」文件。
    /// 主视角（PushMode）：权威=本地 SourceDir，被动=对端 DestDir（手动倒换前由主侧调用）。
    /// 备视角（被动接收）：权威=对端 SourceDir，被动=本地 DestDir（自动回切门控在备侧调用）。
    /// 返回 null=检测不可用（传输通道未就绪/运行时未建/扫描异常/任一侧清单不完整）——调用方按「未知=阻断」处理，
    /// 与「宁可暂不回切也不赌数据」的守卫语义一致。清单不完整时被动侧可能整层消失，不能当成零偏差放行。
    /// </summary>
    public async Task<List<string>?> GetSwitchDivergentFilesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        JobRuntime? rt;
        lock (_lock) _jobs.TryGetValue(job.Id, out rt);
        if (rt is null) return null;
        var t = rt.Transfer; // 申报受管根：对端读取前的重解析点防线
        if (t is null) return null;
        try
        {
            if (rt.PushMode)
            {
                var (active, localComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct);
                var peer = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive);
                if (!localComplete || !peer.Complete) return null;
                return MirrorScanner.SwitchDivergentFiles(active, peer.Items, rt.RemoteRoot);
            }
            var activeRemote = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive);
            var (passiveLocal, passiveComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct);
            if (!passiveComplete || !activeRemote.Complete) return null;
            return MirrorScanner.SwitchDivergentFiles(activeRemote.Items, passiveLocal, rt.RemoteRoot);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return null; // 扫描/传输异常=未知（与审计缺陷 C12 同款保守取向：宁可不切也不赌清单完整）
        }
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

    /// <summary>
    /// 本任务与其他已登记任务的目标目录是否相同或互相包含而源目录不同——两任务的比对会互相删对方推送的文件。
    /// ValidateSettings 看不到别的任务，运行时登记时再拦一次：命中则本任务不启动、状态置 Error。
    /// </summary>
    private string? RuntimeProblem(JobRuntime rt)
    {
        List<JobRuntime> others;
        lock (_lock) others = _jobs.Values.Where(o => !ReferenceEquals(o, rt)).ToList();
        foreach (var o in others)
        {
            if (PathSafety.TrimEndingSeparator(o.Cfg.SourceDir).Equals(PathSafety.TrimEndingSeparator(rt.Cfg.SourceDir), StringComparison.OrdinalIgnoreCase))
                continue; // 同源同目标=重复任务，无互删风险
            if (PathSafety.IsSameOrUnder(rt.Cfg.DestDir, o.Cfg.DestDir) || PathSafety.IsSameOrUnder(o.Cfg.DestDir, rt.Cfg.DestDir))
                return $"任务 [{rt.Job.Name}] 的目标目录（{rt.Cfg.DestDir}）与任务 [{o.Job.Name}] 的目标目录（{o.Cfg.DestDir}）相同或互相包含而源目录不同：两任务的比对会互相删除对方推送的文件，本任务未启动";
        }
        return null;
    }

    private static void StartActiveLoops(JobRuntime rt)
    {
        if (rt.Monitor is not null) { EnsureLimiter(rt); return; } // 已在运行（幂等）：热更新限速仍即时生效
        rt.Cts = new CancellationTokenSource();
        EnsureLimiter(rt); // 兜底热更新场景（新运行时的构造已按 Cfg 生效）
        InstallWatcher(rt);
        WarnSuspiciousRules(rt);

        // IO 优先级（业务影响控制）：扫描/推送/哈希全链路跑在专用 Lowest 优先级线程，并让该线程进入后台模式
        // （Very Low IO 优先级 + 低内存优先级）。线程 IO 优先级只在后台模式下才降——Lowest 的磁盘 IO 仍是 Normal，
        // 百万文件的元数据扫描、大文件哈希照旧和业务抢磁盘。
        // 为什么自带单线程泵而不是 Task.Run+改优先级：async 循环的 await 延续默认回线程池，
        // 池线程被复用、改了优先级会泄漏到无关工作（心跳/引擎循环同池）；泵把全部延续固定回本线程，
        // 低优先级才对整条扫描-传输-哈希链路全程生效。
        // 为什么不用进程级 PROCESS_MODE_BACKGROUND（SetProcessInformation）：它会把整个 Agent 进程
        // （含心跳收发、仲裁、控制通道）一起降为后台 IO 优先级——集群大脑被降级会拖慢故障检测，得不偿失。
        var pump = StartPump(rt);
        rt.Monitor = pump.Completion;
    }

    /// <summary>
    /// 规则写法提示：模式里带逗号/竖线的（用户把它当成了分隔符）永远不会命中，且没有任何报错。
    /// 任务运行时建立时经事件出口提示一次；不改变匹配行为。
    /// </summary>
    private static void WarnSuspiciousRules(JobRuntime rt)
    {
        if (rt.RulesWarned) return;
        rt.RulesWarned = true;
        foreach (var note in GlobMatcher.DescribeSuspicious(rt.Cfg.Exclusions).Concat(GlobMatcher.DescribeSuspicious(rt.Cfg.Includes)))
            FileEventSink.Warn($"任务 [{rt.Job.Name}] {note}");
    }

    private static LowPriorityPump StartPump(JobRuntime rt)
    {
        var pump = new LowPriorityPump($"hotha-files-sync-{rt.Job.Id}");
        rt.Pump = pump;
        pump.Start(() =>
        {
            var loop = rt.PushMode ? MonitorLoopAsync(rt) : StandbyLoopAsync(rt);
            _ = loop.ContinueWith(_ => pump.RequestStop(), TaskScheduler.Default); // 循环退出（ct 取消）→ 关泵结束线程
        });
        return pump;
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
            IncludeSubdirectories = rt.Cfg.Recursive, // 递归开关：false=仅监听源目录顶层
            InternalBufferSize = 64 * 1024, // 64KB：任务约定值；太小在突发写入时易溢出（有兜底全量比对）
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                           NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };

        w.Created += (_, e) => SafeRecord(rt, e.FullPath, ClassifyCreated(e.FullPath));
        w.Changed += (_, e) => { if (File.Exists(e.FullPath)) SafeRecord(rt, e.FullPath, ChangeKind.Upsert); };
        w.Deleted += (_, e) => SafeRecord(rt, e.FullPath, ChangeKind.Delete);
        w.Renamed += (_, e) =>
        {
            // 重命名 = 删旧名 + 传新名。旧名的删除事件入队后不会丢：断线期间它留在累积器里，
            // 恢复后先删后传；对端同路径若已是目录/文件互换的旧条目，由「先行删除」清掉。
            if (Directory.Exists(e.FullPath))
            {
                // 目录重命名展开：Watcher 对目录内子项不会逐个报事件，只能记「删旧树 + 建新目录」，
                // 新树内容靠紧随的全量比对收敛——mtime/台账保证未变文件不会被重推，代价只是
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

    /// <summary>
    /// Watcher 事件入口。过滤：根之外/等于根、协议临时文件、镜像根下的保留管理目录、排除规则、重解析点。
    /// 重解析点用带 TTL 的目录级缓存判定：热目录每秒上千个事件，不能每个事件都逐级读属性。
    /// </summary>
    private static void SafeRecord(JobRuntime rt, string fullPath, ChangeKind kind)
    {
        try
        {
            if (PathSafety.EscapesManagedRootCached(rt.LocalRoot, fullPath, rt.PathCheckCache)) return;
            var rel = Relativize(rt.LocalRoot, fullPath);
            if (string.IsNullOrEmpty(rel)) return;
            if (MirrorScanner.IsProtocolTempFile(rel)) return; // 角色翻转后源目录里留有做备时收下的半成品：不是业务数据
            if (rel.IndexOf('\\') < 0 && FileSyncSettings.IsReservedEntry(rel)) return;
            if (GlobMatcher.IsExcluded(rel, rt.Cfg.Exclusions)) return; // 排除项不进同步管道（目录命中即整棵子树）
            if (!GlobMatcher.IsIncluded(rel, rt.Cfg.Includes)) return;  // include 白名单外的也不进（空名单=全含）
            rt.Accumulator.Record(rel, kind);
            rt.Status.SetLag($"待同步 {rt.Accumulator.PendingCount} 个文件", rt.Accumulator.PendingCount);
        }
        catch
        {
            // Watcher 回调绝不能抛（会中断订阅）；异常路径靠周期全量比对兜底
        }
    }

    /// <summary>fullPath 相对 root 的路径（'\' 分隔）。前缀剥离失败时回退 PathCompat.GetRelativePath。</summary>
    private static string Relativize(string root, string fullPath)
    {
        var r = PathSafety.TrimEndingSeparator(root);
        if (fullPath.Length > r.Length + 1 &&
            fullPath.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
            return fullPath.Substring(r.Length + 1);
        return PathCompat.GetRelativePath(root, fullPath).Replace('/', '\\');
    }

    // ---------- 监控循环（主视角） ----------

    private static async Task MonitorLoopAsync(JobRuntime rt)
    {
        var ct = rt.Cts.Token;
        var lastFullUtc = rt.LastCompareUtc; // 初始全量刚做完：不必紧接着再来一轮全盘扫描
        var lastRescanUtc = DateTime.MinValue;
        var waitingShownUtc = DateTime.MinValue;
        // 一拍里的增量处理：防抖出队 → 风暴上卷 → 退避到期的变更回队 → 逐条处理。等低峰窗口期间同样要走（只是不做全量）
        async Task<List<PendingChange>> ProcessIncrementsAsync(DateTime nowUtc)
        {
            var batch = rt.Accumulator.FlushIfQuiet();
            if (rt.Accumulator.PendingCount >= PendingStormThreshold)
            {
                // 事件风暴上卷：放弃逐条传播，丢弃积压并请求全量比对（对账幂等收敛）。
                // 删除事件直接随本批处理而不是丢给比对：MirrorDeletes 关闭时全量比对不做删除，丢了就是对端文件复活
                foreach (var ch in rt.Accumulator.ForceFlush())
                {
                    if (ch.Kind == ChangeKind.Delete || ch.PriorDelete) batch.Add(ch);
                }
                rt.RescanRequested = true;
                rt.Status.SetState(StateSyncing,
                    $"变更积压达 {PendingStormThreshold}，转为全量比对对账（逐条传播在高事件量下低效且可能撑爆 Watcher 缓冲）");
            }
            AddDueDeferred(rt, batch, nowUtc);
            if (batch.Count > 0) await ProcessBatchAsync(rt, batch, ct);
            return batch;
        }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, ct);
                var now = DateTime.UtcNow;
                // 初始全量在后台与本循环并行启动：循环首拍拿到的可能还是「从未比对」。初始全量（或排空、备侧对账）
                // 之后运行时里已有更新的比对时间，不跟上的话 500ms 后会原样再扫一遍整棵目录，IO 翻倍
                if (rt.LastCompareUtc > lastFullUtc) lastFullUtc = rt.LastCompareUtc;
                if (rt.Frozen)
                {
                    ShowFrozen(rt);
                    continue; // 计划内切换冻结期：只记录不发送（排空由 DrainToPeerAsync 显式执行）
                }
                if (now < rt.NextRetryAfterUtc)
                {
                    AlertIfLagging(rt, now);
                    continue; // 传输失败退避中：未到下次尝试时间不消费积压（避免 500ms 空转重击对端）
                }

                if (rt.InitialSyncPending)
                {
                    if (!rt.Cfg.IsInInitialSyncWindow(DateTime.Now))
                    {
                        // 窗口外只推迟初始全量与周期比对：运行中的增量变更照常同步（备机早一分钟拿到新文件没有坏处——
                        // 接管门控看的是 InitialSyncDone 标记，不因增量而放行）。此前这里直接跳过整拍，
                        // 等待期的十几个小时里一个文件都不推，状态却写着「期间只同步运行中的增量变更」
                        var waiting = await ProcessIncrementsAsync(now);
                        // 增量推完仍显示「等待窗口」：状态不能停在「已追平」——初始全量还没做，InitialSyncDone 为假
                        if (waiting.Count > 0 || now - waitingShownUtc > TimeSpan.FromSeconds(10))
                        {
                            ShowWaitingForWindow(rt);
                            waitingShownUtc = now;
                        }
                        continue;
                    }
                    await RunInitialSyncAsync(rt, ct); // 窗口开启：后台自动执行
                    lastFullUtc = rt.LastCompareUtc;
                    lastRescanUtc = now;
                    continue;
                }

                if (rt.RescanRequested && now - lastRescanUtc >= RescanMinInterval)
                {
                    rt.RescanRequested = false;
                    lastRescanUtc = now;
                    await RunCompareAsync(rt, new CompareOptions(CompareReason.Rescan), ct);
                    lastFullUtc = rt.LastCompareUtc;
                    continue;
                }

                var batch = await ProcessIncrementsAsync(now);
                if (batch.Count > 0 && rt.RescanWhenRecovered && rt.RetryBackoffSec == 0)
                {
                    // 传输恢复后补一次快速全量比对，收敛失败期间的缺口（受最小间隔约束）
                    if (now - lastRescanUtc >= RescanMinInterval)
                    {
                        rt.RescanWhenRecovered = false;
                        rt.RescanRequested = true;
                    }
                }

                if (rt.LastCompareUtc > lastFullUtc) lastFullUtc = rt.LastCompareUtc; // 初始全量可能刚在等闸门期间结束
                if (lastFullUtc == DateTime.MinValue || now - lastFullUtc >= TimeSpan.FromSeconds(rt.Cfg.ScanIntervalSec))
                {
                    // 闸门空闲（CurrentCount>0；==0 是「正被持有」）且没有已投递的比对（初始全量/排空/完全镜像经
                    // RunOnPumpAsync 投递，入队即计数——只看闸门挡不住「已入队还没轮到」的那次：监控先行发起会在它
                    // 结束后原样再扫一遍整棵目录）才发起周期比对；否则跳过本拍，下一拍按它记下的比对时间重新决定
                    if (rt.Gate.CurrentCount > 0 && Volatile.Read(ref rt.PumpWorkPending) == 0)
                    {
                        await RunCompareAsync(rt, new CompareOptions(CompareReason.Periodic), ct);
                        lastFullUtc = rt.LastCompareUtc;
                    }
                }
                AlertIfLagging(rt, now);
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

    private static void ShowFrozen(JobRuntime rt)
    {
        var pending = rt.Accumulator.PendingCount + rt.DeferredCount;
        rt.Status.SetState(StateSyncing,
            pending > 0
                ? $"已冻结（计划内切换）：只记录不发送，{pending} 个文件的变更待排空"
                : "已冻结（计划内切换）：无待同步变更");
    }

    /// <summary>
    /// 把被扣住的变更放回批处理：单文件退避到期的；以及因传输层失败整批扣住的（它们没有单文件退避记录），
    /// 任务级退避一过就全部重试——断线期间记下的「删旧名 + 传新名」靠这里在恢复后成对重放。
    /// </summary>
    private static void AddDueDeferred(JobRuntime rt, List<PendingChange> batch, DateTime nowUtc)
    {
        var due = new HashSet<string>(rt.ItemBackoff.TakeDue(nowUtc), StringComparer.OrdinalIgnoreCase);
        foreach (var kv in rt.Deferred)
        {
            if (due.Contains(kv.Key) || !rt.ItemBackoff.Contains(kv.Key))
            {
                if (rt.Deferred.TryRemove(kv.Key, out var item)) batch.Add(item.Change);
            }
        }
    }

    /// <summary>
    /// 滞后与持续异常告警（任务书第五章第 5 条）：距上次成功同步超过阈值、或状态长期 Error，经事件出口限频上报
    /// （进入即报一次，之后每 AlertInterval 一次），恢复后清除限频记忆。状态文案里的括号提示只够 GUI 看，事件才进告警链。
    /// </summary>
    private static void AlertIfLagging(JobRuntime rt, DateTime nowUtc)
    {
        var st = rt.Status.Snapshot();
        if (st.State == StateError && !string.IsNullOrEmpty(st.LastError))
        {
            FileEventSink.ErrorThrottled("err:" + rt.Job.Id, $"任务 [{rt.Job.Name}] 同步持续异常：{st.LastError}", AlertInterval);
            FileEventSink.Reset("lag:" + rt.Job.Id);
            return;
        }
        FileEventSink.Reset("err:" + rt.Job.Id);
        if (st.LagSeconds is int lag && lag > LagAlertThresholdSec)
            FileEventSink.WarnThrottled("lag:" + rt.Job.Id,
                $"任务 [{rt.Job.Name}] 同步滞后 {lag}s，超过告警阈值 {LagAlertThresholdSec}s（待同步 {rt.Accumulator.PendingCount + rt.DeferredCount} 个文件）",
                AlertInterval);
        else
            FileEventSink.Reset("lag:" + rt.Job.Id);
    }

    // ---------- 比对入口 ----------

    /// <summary>
    /// 一次比对的入口（经 Gate 与批处理/其他比对串行化）。先做 3 秒轻量探测：对端不可达立即以明确错误结束本轮并
    /// 进入任务级退避，不把整棵树列为待推再逐项等连接超时（FIL-03/FIL-26）。
    /// Transfer 为 null（无引擎环境）→ 状态置 Error，错误「传输通道未就绪」。
    /// </summary>
    private static async Task<CompareOutcome> RunCompareAsync(JobRuntime rt, CompareOptions opt, CancellationToken ct)
    {
        var transfer = rt.Transfer; // 申报受管根：对端落盘前的重解析点防线
        if (transfer is null)
        {
            rt.Status.SetError("传输通道未就绪");
            return CompareOutcome.Aborted("传输通道未就绪");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
        var token = linked.Token;
        await rt.Gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var probeError = await ProbePeerAsync(transfer, rt, token);
            if (probeError is not null)
            {
                var msg = DescribePeerFailure(rt, probeError);
                NoteTransportFailure(rt, msg);
                return CompareOutcome.Aborted(msg);
            }
            var outcome = rt.PushMode
                ? await FullComparePushAsync(rt, transfer, opt, token)
                : await FullComparePullAsync(rt, transfer, opt, token);
            if (outcome.Completed && outcome.Failed == 0) ClearTransportFailure(rt);
            return outcome;
        }
        catch (OperationCanceledException) { throw; }
        catch (PeerUnreachableException ex)
        {
            // 外层消息写明了是哪个目录为什么列不出来（内层只是传输层的一句异常）
            var msg = DescribePeerFailure(rt, ex);
            NoteTransportFailure(rt, msg);
            return CompareOutcome.Aborted(msg);
        }
        catch (Exception ex)
        {
            var msg = $"全量比对失败：{ex.Message}";
            rt.Status.SetError(msg);
            return CompareOutcome.Aborted(msg);
        }
        finally
        {
            rt.LastCompareUtc = DateTime.UtcNow;
            ReleaseGate(rt);
        }
    }

    /// <summary>对端连通性探测：一次极小的 stat 请求，硬超时 PeerProbeTimeout。返回 null=可达。</summary>
    private static async Task<Exception?> ProbePeerAsync(ISyncTransfer transfer, JobRuntime rt, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(PeerProbeTimeout);
            var probe = transfer.StatOnPeerAsync(rt.RemoteRoot, probeCts.Token);
            // 外层硬超时：预算用尽即判定，不等不尊重取消令牌的传输（探测任务被放弃，自行结束后丢弃结果）
            if (await Task.WhenAny(probe, Task.Delay(PeerProbeTimeout, ct)) != probe)
            {
                _ = probe.ContinueWith(p => _ = p.Exception, TaskContinuationOptions.OnlyOnFaulted); // 被放弃的探测：观察它的异常
                return new TimeoutException($"对端 {SyncRuntime.PeerAddress ?? "节点"} 在 {PeerProbeTimeout.TotalSeconds:0#} 秒内未应答");
            }
            await probe; // 传输层异常原样抛给调用方归类
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new TimeoutException($"对端 {SyncRuntime.PeerAddress ?? "节点"} 在 {PeerProbeTimeout.TotalSeconds:0#} 秒内未应答");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static string DescribePeerFailure(JobRuntime rt, Exception ex) =>
        $"对端不可达，本轮同步中止：{ex.Message}（目标 {rt.RemoteRoot}；检查对端 HotHA 服务、网络与 5391/TCP 放行）";

    private static void NoteTransportFailure(JobRuntime rt, string msg)
    {
        rt.RetryBackoffSec = rt.RetryBackoffSec <= 0 ? 5 : Math.Min(rt.RetryBackoffSec * 2, 60);
        rt.NextRetryAfterUtc = DateTime.UtcNow.AddSeconds(rt.RetryBackoffSec);
        rt.RescanWhenRecovered = true; // 传输恢复后补一次快速比对，收敛失败期间的缺口
        rt.Status.SetError($"{msg}；{rt.RetryBackoffSec} 秒后自动重试");
    }

    private static void ClearTransportFailure(JobRuntime rt)
    {
        rt.RetryBackoffSec = 0;
        rt.NextRetryAfterUtc = DateTime.MinValue;
    }

    private static void ReleaseGate(JobRuntime rt)
    {
        try { rt.Gate.Release(); }
        catch (ObjectDisposedException) { /* 运行时已停止：闸门随之作废 */ }
        catch (SemaphoreFullException) { /* 防御：不重复释放 */ }
    }

    /// <summary>把工作投递到低优先级泵执行并等待结果；泵未运行（已停/从未启动）时就地执行。
    /// 入队前先登记在途（PumpWorkPending）：监控循环据此避免与「已投递但尚未轮到执行」的比对撞车——
    /// 闸门只能挡住已在执行的比对，挡不住还在队列里的（初始全量/排空/完全镜像都是经本方法投递的比对）。</summary>
    private static async Task<T> RunOnPumpAsync<T>(JobRuntime rt, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        Interlocked.Increment(ref rt.PumpWorkPending);
        try
        {
            var pump = rt.Pump;
            if (pump is null || pump.IsCompleted) return await work(ct);
            return await pump.RunAsync(() => work(ct));
        }
        finally
        {
            Interlocked.Decrement(ref rt.PumpWorkPending);
        }
    }

    private static Task RunOnPumpAsync(JobRuntime rt, Func<CancellationToken, Task> work, CancellationToken ct) =>
        RunOnPumpAsync<object?>(rt, async token => { await work(token); return null; }, ct);

    // ---------- 停止 ----------

    private void StopActiveLoops(JobRuntime rt)
    {
        rt.Cts.Cancel();
        StopWatcher(rt);
        rt.Pump?.Dispose(); // 通知关泵并最多等 2 秒；未退出的比对在下一个检查点以取消结束（队列由泵线程自己释放）
        rt.Pump = null;
        rt.Monitor = null; // 允许后续 StartActiveLoops 重启
        rt.Frozen = false;
        rt.Fingerprints.Flush(); // 停止时兜底落盘台账（限频落盘可能落后于内存）
    }

    private void StopAndRemove(string jobId)
    {
        JobRuntime? rt;
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out rt)) return;
            _jobs.Remove(jobId);
        }
        StopActiveLoops(rt);
        rt.Dispose();
    }

    // ---------- 运行时 ----------

    /// <summary>
    /// 单 job 运行时：方向、Watcher、监控循环、状态盒。
    /// 闸门与取消源在运行时销毁后不再释放：StopAsync 之后仍在执行的比对要到下一个检查点才观察到取消，
    /// 那时它还会碰闸门/令牌——提前 Dispose 会把一次正常的取消变成 ObjectDisposedException 抛到引擎线程。
    /// 两者都是纯托管对象，留给 GC 回收。
    /// </summary>
    private sealed partial class JobRuntime : IDisposable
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
        /// <summary>同步台账（持久化）：相对路径 → 本任务同步过的那一版 (Size+mtime) 与对端版本基线；目录集。</summary>
        public readonly FingerprintStore Fingerprints;
        /// <summary>任务级退避（秒，0=无退避）：只用于传输层失败（对端不可达），5/10/20…60 封顶，一次成功即清零。</summary>
        public int RetryBackoffSec;
        /// <summary>任务级退避生效期：当前时间早于该时刻不发起任何对端请求。</summary>
        public DateTime NextRetryAfterUtc = DateTime.MinValue;
        /// <summary>传输恢复后补一次快速全量比对（不等周期）。</summary>
        public bool RescanWhenRecovered;
        /// <summary>Watcher Error 重建退避（秒）与重建中标志（防重入）。</summary>
        public int WatcherRebuildBackoffSec;
        public int WatcherRebuilding;
        /// <summary>低优先级监控线程泵（扫描/传输/哈希的承载线程）。</summary>
        public LowPriorityPump? Pump;
        /// <summary>校验日志/台账等持久化基目录（null=缺省解析 %ProgramData%\HotHA）。</summary>
        public readonly string? BaseDir;
        /// <summary>计划内切换冻结：只记录不发送（Watcher 继续记录变更）。</summary>
        public volatile bool Frozen;
        /// <summary>初始全量尚未执行（低峰窗口外被排期），窗口开启后由监控循环自动执行。</summary>
        public volatile bool InitialSyncPending;
        /// <summary>初始全量正在执行的互斥标志（Interlocked）。</summary>
        public int InitialSyncRunning;
        /// <summary>最近一次比对结束的时刻：监控循环据此避免初始全量刚结束就再来一轮全盘扫描。</summary>
        public DateTime LastCompareUtc = DateTime.MinValue;
        /// <summary>经 RunOnPumpAsync 投递（含排队中与执行中）的工作数：监控循环据此跳过周期比对，
        /// 防止与「初始全量/排空/完全镜像」的比对重复扫整棵目录。</summary>
        public int PumpWorkPending;
        /// <summary>单文件退避表（FIL-05）：推不动的文件各自重试，不拖累整任务。</summary>
        public readonly PerItemBackoff ItemBackoff = new();
        /// <summary>被单文件退避扣住的变更（相对路径 → 变更与失败时的文件版本）。</summary>
        public readonly ConcurrentDictionary<string, DeferredItem> Deferred = new(StringComparer.OrdinalIgnoreCase);
        public int DeferredCount => Deferred.Count;
        /// <summary>重解析点检查的目录级缓存（路径 → 上次确认安全的时刻）。</summary>
        public readonly ConcurrentDictionary<string, DateTime> PathCheckCache = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>上一次发出来历不明告警时的条目数（数量没变不重复发事件）。</summary>
        public int UnknownReported;
        /// <summary>规则写法提示已发过（每个运行时一次）。</summary>
        public bool RulesWarned;
        /// <summary>增量路径上因来历不明而未执行的删除（批量上报后清空；访问加锁）。</summary>
        public readonly List<string> UnknownPending = new();
        // ---- 备节点（被动接收）运行时状态，见 FileSyncProvider.Standby.cs ----
        /// <summary>本次运行以来目标目录上的写入/接收计数。</summary>
        public long ReceivedCount;
        public DateTime LastReceiveUtc = DateTime.MinValue;
        /// <summary>最近一次「与主端一致」对账的时刻；从未一致过为 MinValue。</summary>
        public DateTime LastGoodReconcileUtc = DateTime.MinValue;
        /// <summary>备侧运行时启动时刻：从未「与主端一致」过时，延迟从它起算（此刻起就处于落后/中断）。</summary>
        public readonly DateTime StartedUtc = DateTime.UtcNow;
        /// <summary>收到变更后请求做一次对账（停歇 ReceiveQuietDelay 后执行）。</summary>
        public volatile bool ReconcileRequested;

        public string LocalRoot => PushMode ? Cfg.SourceDir : Cfg.DestDir;
        /// <summary>限速桶：构造即按 Cfg 生效——引擎流程 InitialSyncAsync 先于 StartAsync，初始全量同样受限速约束。</summary>
        public RateLimiter Limiter { get; }
        public string RemoteRoot => PushMode ? Cfg.DestDir : Cfg.SourceDir;

        private ISyncTransfer? _rootedTransfer;

        /// <summary>本任务访问对端用的通道：每个请求都申报受管根（对端目录），让对端落盘 / 读取前的重解析点防线
        /// 真正生效——备机同步目录里被低权账户放置的目录联接，不能让主推写穿到同步根之外（见 ManagedRootTransfer）。
        /// 通道未就绪（无引擎环境）时返回 null。</summary>
        public ISyncTransfer? Transfer
        {
            get
            {
                var raw = SyncRuntime.Transfer;
                if (raw is null) return null;
                lock (this) return _rootedTransfer ??= new Ha.Net.Transfer.ManagedRootTransfer(raw, RemoteRoot);
            }
        }

        public JobRuntime(SyncJobDefinition job, bool pushMode, string? fingerprintBaseDir)
        {
            Job = job;
            PushMode = pushMode;
            BaseDir = fingerprintBaseDir;
            Cfg = FileSyncSettings.FromJob(job);
            Limiter = new RateLimiter(Cfg.RateLimitMbps);
            Fingerprints = new FingerprintStore(job.Id, Cfg.SourceDir, fingerprintBaseDir);
            Status = new StatusBox(job.Id);
            // 滞后只对「有待处理变更」有意义：空闲任务距上次比对的时长是比对周期的长度，不是延迟
            Status.PendingWork = () => Accumulator.PendingCount + DeferredCount + ItemBackoff.Count;
        }

        public void Dispose()
        {
            Cts.Cancel();
            Fingerprints.Flush(); // 销毁兜底（StopActiveLoops 已 Flush 过，此处幂等跳过）
        }
    }

    internal sealed record DeferredItem(PendingChange Change, long Size, DateTime MtimeUtc);

    /// <summary>
    /// 单线程泵：一个低优先级专用线程 + 同步上下文，把 async 监控循环与投递来的比对工作的全部延续固定在该线程执行。
    /// 线程进入后台模式（Very Low IO 优先级）。Start 投递首个工作项并启动线程；async 延续经 PumpContext.Post 回队；
    /// RequestStop 停止收单，线程排空队列后在 finally 里自己释放队列——Dispose 不碰队列，杜绝「队列已释放、
    /// 仍在执行的同步段回来 Post 时抛 ObjectDisposedException」把 Agent 进程带崩。
    /// 泵已停止收单后到达的延续改投线程池：停机时运行中的工作必须能把取消传给等待它的调用方，丢了会让
    /// InitialSync/CatchUp 的调用方永久挂起。
    /// </summary>
    internal sealed class LowPriorityPump : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        // 非泛型 TaskCompletionSource 为 net5+ 类型，net4x 轨用 bool 占位（Result 无人消费）
        private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>泵线程进入后台模式后的 IO 优先级（0=Very Low）；设置/查询失败为 null。诊断与测试用。</summary>
        public int? IoPriority { get; private set; }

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
        public bool IsCompleted => _completion.Task.IsCompleted;

        public void Start(Action first)
        {
            _queue.Add(first);
            _thread.Start();
        }

        /// <summary>把工作排入泵并返回其结果；工作抛 OperationCanceledException 时结果任务以取消结束。</summary>
        public Task<T> RunAsync<T>(Func<Task<T>> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() => _ = CompleteAsync(tcs, work));
            return tcs.Task;
        }

        private static async Task CompleteAsync<T>(TaskCompletionSource<T> tcs, Func<Task<T>> work)
        {
            try { tcs.TrySetResult(await work()); }
            catch (OperationCanceledException oce) { tcs.TrySetCanceled(oce.CancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }

        public void RequestStop()
        {
            try { _queue.CompleteAdding(); }
            catch (ObjectDisposedException) { /* 线程已排空退出 */ }
            catch (InvalidOperationException) { /* 已请求过 */ }
        }

        /// <summary>等待泵线程退出（最多 timeout）。</summary>
        public bool WaitExited(TimeSpan timeout)
        {
            try { return _completion.Task.Wait(timeout); }
            catch (AggregateException) { return true; }
        }

        private void Run()
        {
            IoPriority = FileIo.TryEnterBackgroundMode();
            try
            {
                SynchronizationContext.SetSynchronizationContext(new PumpContext(this));
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    try { action(); }
                    catch (Exception ex)
                    {
                        // 单个工作项抛出不能终止泵：它后面排着的延续都指望这个线程继续转
                        FileEventSink.Error($"文件同步后台任务异常：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                FileEventSink.Error($"文件同步后台线程异常退出：{ex.Message}");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
                try { _queue.Dispose(); } catch (Exception) { /* 防御 */ }
                _completion.TrySetResult(true);
            }
        }

        public void Dispose()
        {
            RequestStop();
            WaitExited(TimeSpan.FromSeconds(2)); // 不按期退出不强杀：后台线程在下一个取消检查点自行结束
        }

        private void Post(Action action)
        {
            try
            {
                _queue.Add(action);
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ObjectDisposedException)
            {
                // 泵已停止收单：改投线程池
            }
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try { action(); }
                catch (Exception) { /* 停机竞态窗口的孤立延续：无处上报，不能让它击穿进程 */ }
            }, null);
        }

        private sealed class PumpContext : SynchronizationContext
        {
            private readonly LowPriorityPump _pump;

            public PumpContext(LowPriorityPump pump) => _pump = pump;

            public override void Post(SendOrPostCallback d, object? state) => _pump.Post(() => d(state));
        }
    }

    /// <summary>线程安全的状态盒：所有状态流转集中在此，GetStatus 取快照。</summary>
    private sealed class StatusBox
    {
        private readonly object _lock = new();
        private readonly SyncJobStatus _st;
        private int? _queueDepth;
        /// <summary>被动方（备节点）的滞后无法按「距上次成功同步」量化：由对账循环显式给出（一致=null，落后/中断=距上次一致对账的秒数）。</summary>
        private int? _lagSecondsOverride;
        /// <summary>当前待处理变更数（主视角）：为 0 时延迟按 0 计。</summary>
        public Func<int>? PendingWork;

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
            lock (_lock) { _st.State = StateError; _st.LastError = error; }
        }

        public void SetLagSecondsOverride(int? seconds)
        {
            lock (_lock) _lagSecondsOverride = seconds;
        }

        public SyncJobStatus Snapshot()
        {
            lock (_lock)
            {
                // 结构化延迟语义：主视角 LagSeconds=当前时间-最后成功同步时间（供 Dashboard 徽章与回切门控消费）；
                // 超过告警阈值时在展示文案中标注（事件告警见 AlertIfLagging）
                int? lagSeconds = _lagSecondsOverride;
                var lagText = _st.Lag;
                if (lagSeconds is null && _st.LastSyncUtc.HasValue)
                {
                    var pending = PendingWork?.Invoke() ?? 0;
                    lagSeconds = pending > 0 ? Math.Max(0, (int)(DateTime.UtcNow - _st.LastSyncUtc.Value).TotalSeconds) : 0;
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
