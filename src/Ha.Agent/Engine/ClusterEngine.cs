using System.Diagnostics;
using System.Net;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Agent.Engine;

/// <summary>
/// 集群引擎：观测（心跳收发、判死、见证与对端探测）→ 纯函数判定（<see cref="RolePlanner"/>）→ 串行执行
/// （<see cref="TransitionExecutor"/>）→ 持久化切换日志（<see cref="TransitionJournal"/>）。
/// 角色变更只发生在执行器里：心跳回调、协商、主循环、人工操作、对端指令、隔离恢复、网卡故障、应用巡检
/// 这些入口只写意图 / 只做判定。观测永不因执行而停摆——心跳收发在专属线程上，探测各自带硬超时，
/// 主循环每个节拍只读探测结果、不等待它们。
///
/// 状态机（与主流双机集群软件同构）：
///   Init → (Negotiate) → Primary | Standby
///   Standby + PeerDead + 仲裁成立 → Takeover（升主）
///
/// 防脑裂（行业标准）：两节点 + 网关见证。备机升主前必须同时满足：
///   1) 心跳连续 DeadThreshold 次丢失
///   2) ping 见证可达（证明自己网络没瘫）
///   3) ping 对端 IP 不通（对端整机死亡才切；仅 Agent 挂死不切，强切会脑裂）
///   见证不可达时：「无仲裁降级」，保持 Standby 不动作（宁可暂不接管也不脑裂，行业标准共识）。
/// </summary>
public sealed partial class ClusterEngine : IAsyncDisposable
{
    /// <summary>「从未见过对端」的判死宽限：协商窗 10s + 2s 余量。启动超过该时长仍一包未收，
    /// 按与正常丢包相同的节流节奏累计 miss（否则「对端先死、本机后启动」的备机永远判不出对端死亡）。</summary>
    internal const int NeverSeenGraceMs = 12_000;

    /// <summary>启动协商窗：这段时间内没见到对端心跳，就按「对端不在线」决出角色。</summary>
    internal const int NegotiationWindowMs = 10_000;

    /// <summary>计划内切换「排空」预算的缺省值（秒）：配置里没写 Switchover 节时的取值，全部任务共享。</summary>
    public const int DefaultDrainBudgetSec = 60;

    /// <summary>计划内切换「预排空」预算的缺省值（秒）：冻结之前、应用不停的那一段。</summary>
    public const int DefaultPreDrainBudgetSec = 30;

    /// <summary>计划内切换升主前的最终追平预算。</summary>
    internal static readonly TimeSpan SwitchoverCatchUpBudget = TimeSpan.FromSeconds(30);

    /// <summary>故障接管前尽力追平的预算。</summary>
    internal static readonly TimeSpan TakeoverCatchUpBudget = TimeSpan.FromSeconds(30);

    /// <summary>命令对端升主的指令超时：对端的升主流程含最终追平（30s）、让出确认与受控服务启动（45s），须覆盖它们的和。</summary>
    internal static readonly TimeSpan PeerCommandTimeout = TimeSpan.FromSeconds(120);

    /// <summary>停止时等在途变更到达安全点的宽限；超时后停止流程照常继续清理。</summary>
    internal static readonly TimeSpan ExecutorStopGrace = TimeSpan.FromSeconds(12);

    /// <summary>维护时长上限（24 小时）。</summary>
    internal const int MaintenanceMaxMinutes = 1440;

    private readonly RingEventLog _log;
    private readonly ISyncProviderHost _providerHost;
    private readonly Func<string, Task>? _onBecomePrimary;
    private readonly Func<string, Task>? _onBecomeStandby;
    /// <summary>命令对端升主：(peerAddress, timeoutMs) → 错误或 null。计划内切换主机侧在让出之后调用。</summary>
    private readonly Func<string, int, Task<string?>>? _peerTakeover;
    /// <summary>请求对端让出主角色：(peerAddress, timeoutMs) → 错误或 null。备机侧发起的计划内切换先调用它。</summary>
    private readonly Func<string, int, Task<string?>>? _peerDemote;
    /// <summary>计划内切换、带会话 id 的两个通道（会话 id 随指令送达对端，双方据此在心跳里标识切换会话）：
    /// 请求对端让出 (peerAddress, sessionId, 终排空预算 ms, 请求超时 ms) → 错误或 null；
    /// 命令对端升主 (peerAddress, sessionId, timeoutMs) → 错误或 null。
    /// 让出通道缺省为 null 时退回到不带会话的旧通道（测试直连回调与旧接线兼容）。</summary>
    private readonly Func<string, string, int, int, Task<string?>>? _peerSwitchover;
    private readonly Func<string, string, int, Task<string?>>? _peerPromote;
    private readonly EventHookRunner? _hooks;

    // ---- 状态锁：保护引擎自身状态与观测状态（同一临界区内拷出一致快照） ----
    private readonly object _stateLock = new();
    private readonly EngineObservation _obs;
    private volatile ClusterConfig _cfg;
    private NodeRole _role = NodeRole.Unknown;
    private long _epoch;
    private NodeHealth _health = NodeHealth.Online;
    private bool _vipBindFailed;
    /// <summary>VIP 持有缓存：IsHeld() 要枚举全部网卡，快照与心跳采样只读缓存，绑定 / 解绑时更新。</summary>
    private bool _vipHeldCache;
    private bool _running;
    private bool _stopped = true;
    private bool _pendingPair;
    private string? _lastFailoverInfo;
    private FailoverReason _lastFailoverReason = FailoverReason.None;
    private string? _transitionError;
    private bool _providersBuilt;
    private bool _loopFaultLogged;
    private DateTime _engineStartUtc = DateTime.MinValue;
    private int? _peerProtocolVersion;
    private int? _peerInfoProtocolVersion;
    private bool _nodeStateCorrupt;
    private IReadOnlyList<SyncJobStatus> _jobStatusCache = Array.Empty<SyncJobStatus>();
    /// <summary>已成功持久化的代次（心跳里的「代次下限」取它）：与 <see cref="_epoch"/> 分开记，落盘失败时下限不抬高。</summary>
    private long _epochFloorPersisted;
    /// <summary>最近一次节点角色落盘是否失败（NodeStateStore.PersistenceFailure 在 SetLastRole 返回前同步触发）。</summary>
    private int _rolePersistFailed;
    private int _epochAlignPending;
    /// <summary>未预期异常结束的变更尚未被下一次成功变更了结：健康评估据此保持 Degraded。</summary>
    private bool _transitionFaulted;
    /// <summary>受控服务没停下来（降备 / 隔离之后仍有服务在跑）：健康置 Degraded，备机 / 隔离态周期重试停服。</summary>
    private bool _servicesStopPending;
    /// <summary>停服未妥时写进快照 TransitionError 的原文（解除标记时精确清掉它，不动别的归因）。</summary>
    private string? _servicesStopPendingText;
    private DateTime _lastStopRetryUtc = DateTime.MinValue;
    private readonly List<string> _servicesStopPendingNames = new();

    // ---- 时长门控用的单调时钟：墙钟（DateTime.UtcNow）被 NTP 校正或手工拨动时会整体跳变，
    //      交接回收、双备收敛、让位解除这类「持续了多久」的判定不能跟着跳。NowUtc = 起点墙钟 + 单调流逝；
    //      持久化的截止时刻（维护窗）与日志时间戳仍用墙钟，两者只在各自内部比较。 ----
    private readonly Stopwatch _mono = Stopwatch.StartNew();
    private DateTime _monoOriginUtc = DateTime.UtcNow;
    private DateTime NowUtc => ClockOverrideForTest?.Invoke() ?? _monoOriginUtc + _mono.Elapsed;

    /// <summary>测试专用：替换时长门控读的时钟（生产恒 null）。用来证明门控只读这一个时钟、不读墙钟。</summary>
    internal Func<DateTime>? ClockOverrideForTest { get; set; }

    /// <summary>测试专用：替换计划内切换的最终追平预算（生产恒 null，取 <see cref="SwitchoverCatchUpBudget"/>）。
    /// 交接回收的时限随它伸缩，测试把它压小以免等满半分钟。</summary>
    internal TimeSpan? CatchUpBudgetOverrideForTest { get; set; }

    private TimeSpan EffectiveCatchUpBudget => CatchUpBudgetOverrideForTest ?? SwitchoverCatchUpBudget;

    private readonly List<HeartbeatChannel> _hbChannels = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IVipController? _vip;
    private TransitionExecutor? _executor;
    private readonly TransitionJournal _journal;
    private readonly System.Net.NetworkInformation.Ping _ping = new();

    /// <summary>计划内切换终排空预算（全部任务共享）。</summary>
    private TimeSpan DrainBudget => TimeSpan.FromSeconds(_cfg.Switchover is { DrainBudgetSec: var s } && s > 0 ? s : DefaultDrainBudgetSec);

    /// <summary>计划内切换预排空预算；0=跳过预排空。</summary>
    private TimeSpan PreDrainBudget => TimeSpan.FromSeconds(_cfg.Switchover is { PreDrainBudgetSec: var s } && s > 0 ? s : 0);

    /// <summary>心跳发送线程读取的本机占用率（CPU%、内存%、系统盘已用%）。
    /// null=不携带。委托只许读采样器当前整数，不得做 WMI、不得拷贝历史；抛错按未上报。</summary>
    public Func<(int? Cpu, int? Mem, int? Disk)>? OsSample { get; set; }

    public ClusterEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost providerHost,
        Func<string, Task>? onBecomePrimary = null, Func<string, Task>? onBecomeStandby = null,
        Func<string, int, Task<string?>>? peerTakeover = null,
        Func<string, int, Task<string?>>? peerDemote = null,
        Ha.Core.Support.EventHookRunner? hooks = null,
        Func<string, string, int, int, Task<string?>>? peerSwitchover = null,
        Func<string, string, int, Task<string?>>? peerPromote = null)
    {
        _cfg = cfg;
        _log = log;
        _providerHost = providerHost;
        _onBecomePrimary = onBecomePrimary;
        _onBecomeStandby = onBecomeStandby;
        _peerTakeover = peerTakeover;
        _peerDemote = peerDemote;
        _peerSwitchover = peerSwitchover;
        _peerPromote = peerPromote;
        _hooks = hooks;
        _obs = new EngineObservation(_stateLock);
        _journal = new TransitionJournal(msg => _log.Error(msg));
        // 代次恢复：从本机持久化状态读回 LastEpoch 作起点——否则重启后 epoch 从 0 重新计数，
        // 双主仲裁「Epoch 高者胜（更近的角色变更）」在重启侧永远偏低。状态文件损坏时 LastEpoch 已丢失，
        // 启动时告警并在收到对端首包心跳时对齐其代次下限。
        var (state, corrupt) = NodeStateStore.LoadDetailed();
        _nodeStateCorrupt = corrupt;
        _epoch = state.LastEpoch;
        _epochFloorPersisted = state.LastEpoch;
        _maintenanceUntilUtc = state.MaintenanceUntilUtc;
        NodeStateStore.PersistenceFailure += OnStatePersistenceFailure;
    }

    /// <summary>节点状态落盘失败的通知：只认「节点角色」这一操作——代次没写进去，心跳就不能声称它已持久化。</summary>
    private void OnStatePersistenceFailure(string operation, Exception ex)
    {
        if (string.Equals(operation, "节点角色", StringComparison.Ordinal)) Volatile.Write(ref _rolePersistFailed, 1);
    }

    /// <summary>启动时从节点状态里读回的维护窗截止时刻（墙钟）；引擎启动后仍在有效期内的恢复进观测。</summary>
    private DateTime? _maintenanceUntilUtc;

    public bool IsRunning { get { lock (_stateLock) return _running; } }

    /// <summary>引擎当前生效的配置（热应用后随之更新）。配置同步与控制面据此与新配置做分级比较。</summary>
    public ClusterConfig CurrentConfig => _cfg;

    /// <summary>是否处于待配对态（对端地址为空）：只提供快照，不做协商，角色变更类操作一律拒绝。</summary>
    public bool IsPendingPair { get { lock (_stateLock) return _pendingPair; } }

    /// <summary>两节点心跳协议版本是否一致：true=一致；false=已知不一致；null=尚未得知（未收到带版本的心跳、也未取到对端 /info）。</summary>
    internal bool? ProtocolCompatible => PeerProtocol() is int v ? v == HeartbeatProtocol.Version : null;

    private int? PeerProtocol()
    {
        lock (_stateLock) return _peerProtocolVersion ?? _peerInfoProtocolVersion;
    }

    /// <summary>
    /// 维护模式：到时自动退出；维护期内暂停自动接管、自动回切、双备收敛与自动让位（隔离自停与双主收敛是安全动作，
    /// 不暂停；人工与对端指令照常）。时长限定在 5 秒～24 小时，超出范围的不生效并留痕。维护状态记在节点状态里，
    /// 跨引擎热重载保持。
    /// </summary>
    public void EnterMaintenance(TimeSpan duration)
    {
        var err = TryEnterMaintenance(duration);
        if (err is not null) _log.Warn($"维护模式未生效：{err}");
    }

    /// <summary>进入维护模式；返回 null=已生效，否则为不生效的原因（时长非法）。</summary>
    public string? TryEnterMaintenance(TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(5) || duration > TimeSpan.FromMinutes(MaintenanceMaxMinutes))
            return $"维护时长须在 5 秒到 {MaintenanceMaxMinutes / 60} 小时之间（当前 {duration.TotalMinutes:0.#} 分钟）";
        var until = DateTime.UtcNow + duration;
        lock (_stateLock)
        {
            _obs.MaintenanceUntilUtc = until;
            _obs.MaintenanceExpiryLogged = false;
        }
        NodeStateStore.SetMaintenance(until);
        _log.Warn($"§ 进入维护模式 {duration.TotalMinutes:0} 分钟（自动接管、自动回切与自动让位暂停；手动操作不受限）");
        return null;
    }

    public void ExitMaintenance()
    {
        lock (_stateLock)
        {
            _obs.MaintenanceUntilUtc = DateTime.MinValue;
            _obs.MaintenanceExpiryLogged = true;
        }
        NodeStateStore.SetMaintenance(null);
        _log.Info("§ 退出维护模式");
    }

    public bool InMaintenance
    {
        get { lock (_stateLock) return DateTime.UtcNow < _obs.MaintenanceUntilUtc; }
    }

    /// <summary>暂停同步任务（Files 停消费不停 Watcher——长暂停靠周期全量收敛；DB 置 Paused 状态抑制告警，不动原生复制通道）。
    /// 暂停不影响备机自动升主的资格（可用性优先）：已暂停的任务在升主前照常做副本就绪判定，快照里标出。
    /// 经执行器与角色变更串行：升主途中的 PromoteAll 与这里的 StartAsync 并发会重复启动任务（StartAsync 不要求可重入）。</summary>
    public Task<string?> PauseSyncAsync() => SubmitSyncControl(SyncControlAction.PauseAll, null);

    /// <summary>恢复同步任务（按当前角色重启）。经执行器串行（见 <see cref="PauseSyncAsync"/>）。</summary>
    public Task<string?> ResumeSyncAsync() => SubmitSyncControl(SyncControlAction.ResumeAll, null);

    /// <summary>暂停/恢复单个任务（数据菜单 per-JobId 语义）。返回错误或 null。经执行器串行。</summary>
    public Task<string?> PauseJobAsync(string jobId) => SubmitSyncControl(SyncControlAction.PauseJob, jobId);

    public Task<string?> ResumeJobAsync(string jobId) => SubmitSyncControl(SyncControlAction.ResumeJob, jobId);

    /// <summary>同步任务控制只在执行器不忙时受理：忙时立即返回原因，不让控制管道线程挂在一个长变更上。</summary>
    private async Task<string?> SubmitSyncControl(SyncControlAction action, string? jobId)
    {
        var executor = _executor;
        if (executor is null) return "引擎未运行";
        NodeRole role;
        lock (_stateLock) role = _role;
        var rejected = executor.Submit(new TransitionRequest
        {
            Kind = TransitionKind.SyncControl,
            Reason = "同步任务控制",
            FromRole = role,
            SyncAction = action,
            JobId = jobId,
        }, out var result);
        if (rejected is not null || result is null) return rejected ?? "引擎未运行";
        return await result.ConfigureAwait(false);
    }

    /// <summary>状态快照（GUI 用）。Provider 状态与暂停清单在锁外先行取得，锁内只做字段拷贝——
    /// 慢的 GetStatus 不会占住状态锁、卡住心跳采样。</summary>
    public ClusterStatusSnapshot Snapshot()
    {
        List<SyncJobStatus> jobs;
        try { jobs = _providerHost.GetAllStatuses(); }
        catch { jobs = new List<SyncJobStatus>(); }
        var paused = PausedJobIds();
        lock (_stateLock)
        {
            var now = DateTime.UtcNow;
            var inMaintenance = now < _obs.MaintenanceUntilUtc; // 维护窗是墙钟截止时刻
            var gateNow = NowUtc;                               // 各门控的计时是单调时钟
            var peerSeen = _obs.PeerStateSeen;
            return new ClusterStatusSnapshot
            {
                MyRole = _role,
                MyHealth = _health,
                PeerAlive = _obs.PeerAlive,
                PeerLastSeenLocal = _obs.PeerLastSeenUtc == DateTime.MinValue ? null : _obs.PeerLastSeenUtc.ToLocalTime(),
                VipHeld = _vipHeldCache,
                Vip = _cfg.Vip.Ip,
                WitnessReachable = _obs.WitnessReachable,
                EngineRunning = _running,
                EngineState = !_running ? "Stopped"
                    : _pendingPair ? "PendingPair"
                    : _role == NodeRole.Primary ? "Primary"
                    : _role == NodeRole.Standby ? "Standby" : "Negotiating",
                Jobs = jobs,
                LastFailoverInfo = _lastFailoverInfo,
                LastFailoverReason = _lastFailoverReason == FailoverReason.None ? null : _lastFailoverReason.ToString(),
                InMaintenance = inMaintenance,
                PeerPacketLoss = _obs.PeerPacketLoss,
                PeerRole = peerSeen ? _obs.LastPeerRole : NodeRole.Unknown,
                PeerHealth = peerSeen ? _obs.LastPeerHealth : null,
                PeerVipHeld = peerSeen ? _obs.LastPeerVipHeld : null,
                PeerCpuPercent = _obs.PeerCpu,
                PeerMemPercent = _obs.PeerMem,
                PeerDiskPercent = _obs.PeerDisk,
                Transition = _executor?.CurrentDescription,
                TransitionError = _transitionError,
                TakeoverBlockedReason = DescribeTakeoverBlockedLocked(gateNow),
                FailbackGate = RolePlanner.DescribeFailbackGate(BuildViewLocked(gateNow, _jobStatusCache)),
                Isolated = _obs.Isolated,
                ProtocolCompatible = (_peerProtocolVersion ?? _peerInfoProtocolVersion) is int v ? v == HeartbeatProtocol.Version : null,
                InMaintenanceUntilLocal = inMaintenance ? _obs.MaintenanceUntilUtc.ToLocalTime() : null,
                PeerInMaintenance = _obs.LastPeerInMaintenance,
                SelfName = _cfg.Self.Name,
                PeerName = _cfg.Peer.Name,
                WitnessAddress = _cfg.Heartbeat.WitnessAddress,
                PausedJobs = paused,
                HeartbeatSendErrors = _hbChannels.Sum(c => c.SendErrorCount),
                HeartbeatReceiveErrors = _hbChannels.Sum(c => c.ReceiveErrorCount),
                HeartbeatHmacRejects = _hbChannels.Sum(c => c.HmacRejectCount),
                HeartbeatLastSendError = _hbChannels.Select(c => c.LastSendError).FirstOrDefault(e => e is not null),
                HeartbeatLastReceiveError = _hbChannels.Select(c => c.LastReceiveError).FirstOrDefault(e => e is not null),
            };
        }
    }

    /// <summary>接管被阻断的当前原因：守卫阻断在 30s 重试期内有效；其后再看此刻的仲裁结论。</summary>
    private string? DescribeTakeoverBlockedLocked(DateTime now)
    {
        if (_role != NodeRole.Standby || !_peerDead) return null;
        if (_obs.TakeoverBlockedReason is string guard && now < _obs.NextTakeoverAttemptUtc) return guard;
        var view = BuildViewLocked(now, _jobStatusCache);
        return RolePlanner.EvaluateTakeoverArbitration(view)?.BlockedReason;
    }

    private List<string> PausedJobIds() =>
        _providerHost is ISyncProviderHostEx ex ? ex.PausedJobIds().ToList() : new List<string>();

    /// <summary>
    /// 启动：读切换日志与节点状态 → 解绑残留 VIP → 起心跳 → 协商 → 主循环。
    /// 任何一步失败都把已申请的资源收回再抛出，调用方（引擎持有器）按启动失败重试。
    /// 重入安全：已在运行直接返回；待配对形态只挂快照、不绑端口、不起循环。
    /// </summary>
    public async Task StartAsync(CancellationToken external)
    {
        if (IsRunning) return;
        lock (_stateLock)
        {
            if (_running) return;
            _running = true;
            _stopped = false;
        }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        try
        {
            var cfg = _cfg;
            _journal.Reopen();
            InspectPersistentState();
            if (_nodeStateCorrupt)
            {
                _log.Error("节点状态文件 node-state.json 损坏或读不出来：代次（epoch）与各任务的初始同步标记已丢失，"
                    + "将重做全量同步；收到对端心跳后本机代次对齐到对端下限");
            }

            // 待配对形态（行业标准时序：本机先配置并启动服务，对端后加入——同 kubeadm join 范式）：
            // 对端地址为空时无从发心跳 / 协商，只挂快照等 /pair 回写后热重载进正常双机循环
            if (string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress))
            {
                lock (_stateLock) _pendingPair = true;
                _log.Info($"引擎待配对：本机 {cfg.Self.Name}（{cfg.Self.LocalAddress}）已就绪，对端地址未配置——"
                    + "等待对端凭配对码加入（管理控制台「出示配对码」签码；加入后对端地址自动回写并热重载）");
                return;
            }

            _vip ??= VipController ?? CreateVipController(cfg);
            // 上次变更中途崩溃会残留 VIP：先于一切角色判定解绑——要当主会在协商后重新绑定并发免费 ARP
            await ReleaseResidualVipAsync();
            RestoreMaintenanceWindow();

            var listenAddr = string.IsNullOrEmpty(cfg.Self.LocalAddress) ? "*" : cfg.Self.LocalAddress;
            // 心跳报文 HMAC：密钥与传输层同源（NodeStateStore 统一解析 Token）。
            // 来源白名单（审计缺陷 C2）：内网第三机无法伪造对端心跳抑制接管或迫使在任主让位
            var (hbToken, _) = NodeStateStore.GetOrCreateToken();
            lock (_stateLock) _peerIsLocalAddress = IsLocalPeerAddress(cfg);
            var primary = new HeartbeatChannel(cfg.Self.Name, listenAddr, cfg.Heartbeat.Port, hbToken,
                msg => _log.Warn(msg), cfg.Peer.PeerAddress, cfg.Name);
            primary.OnHeartbeat += OnPeerHeartbeat;
            lock (_stateLock) _hbChannels.Add(primary);
            // 心跳发送线程化（bench run10/11 实测缺陷修复）：发送不挂在引擎主循环（线程池任务）上，
            // 大库初始种子推送把线程池打满后发送断流 >60s → 对端误判死亡 → 假故障切换。
            // 通道专属线程按 IntervalMs 独立发送，与引擎循环 / 线程池健康完全解耦；协商期本机角色为 Unknown，
            // 发送线程自然携带 Unknown。报文的扩展字段（代次下限、切换会话、维护标记）由 ExtensionProvider 提供。
            primary.ExtensionProvider = ExtendedHeartbeat;
            primary.StartSender(cfg.Peer.PeerAddress, cfg.Heartbeat.PeerPort, cfg.Heartbeat.IntervalMs, SampleHeartbeat);

            // 附加心跳链路（双链路冗余）：独立 socket 收发，任一链路收到心跳即判对端在线——
            // 单网卡 / 单交换机故障不再误判死亡。来源白名单 / HMAC / 集群名校验与主链路同规则。
            foreach (var link in cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>())
            {
                if (string.IsNullOrWhiteSpace(link.PeerAddress)) continue;
                var linkLocal = string.IsNullOrEmpty(link.LocalAddress) ? listenAddr : link.LocalAddress;
                var linkPort = link.Port ?? cfg.Heartbeat.Port;
                if (linkLocal == listenAddr && linkPort == cfg.Heartbeat.Port)
                {
                    _log.Warn($"附加心跳链路（对端 {link.PeerAddress}）与主链路监听地址/端口完全相同，无法二次绑定——已跳过"
                        + "（请为该链路配置独立 LocalAddress 或 Port）");
                    continue;
                }
                try
                {
                    var ch = new HeartbeatChannel(cfg.Self.Name, linkLocal, linkPort, hbToken,
                        msg => _log.Warn(msg), link.PeerAddress, cfg.Name);
                    ch.OnHeartbeat += OnPeerHeartbeat;
                    lock (_stateLock) _hbChannels.Add(ch);
                    ch.ExtensionProvider = ExtendedHeartbeat;
                    ch.StartSender(link.PeerAddress, linkPort, cfg.Heartbeat.IntervalMs, SampleHeartbeat);
                    _log.Info($"附加心跳链路已启动：本机 {linkLocal}:{linkPort} ↔ 对端 {link.PeerAddress}:{linkPort}");
                }
                catch (Exception ex)
                {
                    _log.Warn($"附加心跳链路（{linkLocal}:{linkPort}）启动失败: {ex.Message}——按单链路运行（冗余缺失告警，判活不受影响）");
                }
            }

            _log.Info($"引擎启动：本机 {cfg.Self.Name}，对端 {cfg.Peer.Name} ({cfg.Peer.PeerAddress})"
                + $"，心跳链路 {_hbChannels.Count} 条，VIP {cfg.Vip.Ip}/{cfg.Vip.PrefixLength}");
            _executor = NewExecutor();
            _engineStartUtc = DateTime.UtcNow;
            _loop = Task.Run(() => EngineLoopAsync(_cts.Token));
        }
        catch
        {
            await TearDownChannelsAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                _running = false;
                _stopped = true;
            }
            _cts.Dispose();
            _cts = null;
            throw;
        }
    }

    /// <summary>构造执行器（启动与执行器故障自愈共用）：变更体、切换日志、结束回调与看门狗通知都指向本引擎。</summary>
    private TransitionExecutor? NewExecutor()
    {
        var cts = _cts;
        if (cts is null) return null;
        var executor = new TransitionExecutor(RunTransitionAsync, _journal, OnTransitionCompleted, _log.Error, cts.Token);
        executor.OnStalled = () =>
        {
            lock (_stateLock)
            {
                _health = NodeHealth.Degraded;
                _transitionFaulted = true;
            }
        };
        return executor;
    }

    /// <summary>构造 VIP 控制器：注入集群地址上下文，让「VIP 不得等于本机 / 对端节点地址」的校验生效
    /// （不注入时该项校验不生效）。</summary>
    private IVipController CreateVipController(ClusterConfig cfg)
    {
        var self = new[] { cfg.Self.LocalAddress }
            .Concat((cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>()).Select(l => l.LocalAddress))
            .Where(UsableAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var peer = new[] { cfg.Peer.PeerAddress, cfg.Peer.LocalAddress }
            .Concat((cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>()).Select(l => l.PeerAddress))
            .Concat(cfg.TransferAddresses ?? new List<string>())
            .Where(UsableAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new VipControllerAdapter(new VipManager(cfg.Vip.Ip, cfg.Vip.PrefixLength, cfg.Vip.AdapterName,
            s => _log.Info(s), cfg.Vip.FailoverAdapterName,
            new VipClusterAddresses { Self = self, Peer = peer }));
    }

    private static bool UsableAddress(string? address) =>
        !string.IsNullOrWhiteSpace(address) && address.Trim() != "*";

    /// <summary>启动时读切换日志与节点状态里的持久化事实，留痕「上次变更未完成」。</summary>
    private void InspectPersistentState()
    {
        var (entry, corrupt) = _journal.Read();
        if (corrupt)
        {
            _log.Error("切换日志 transition.json 存在但读不出来（半截 / 被独占）：按「上次角色变更未完成」处理——"
                + "先解绑本机残留 VIP，再进入协商（在任者优先）");
        }
        else if (entry is not null)
        {
            _log.Error($"检测到上次角色变更未完成（{entry.Kind}，进行到「{entry.Step}」，开始于 {entry.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}）："
                + "进程可能在切换中途崩溃——先解绑本机残留 VIP，再进入协商（在任者优先）");
        }
    }

    private async Task ReleaseResidualVipAsync()
    {
        var vip = _vip;
        if (vip is null || !vip.IsHeld()) return;
        var err = await vip.UnbindAsync().ConfigureAwait(false);
        if (err is not null) _log.Error($"启动时发现本机残留 VIP 但解绑失败: {err}——对端绑定时会双机同答一个 IP，请手工检查网卡地址");
        else _log.Warn("启动时发现本机残留 VIP，已解绑（成为主节点后重新绑定）");
        lock (_stateLock) _vipHeldCache = false;
    }

    /// <summary>恢复仍在有效期内的维护窗（记在节点状态里、跨引擎热重载保持）；过期的陈旧值清掉。
    /// 不恢复的话，热重载或服务重启之后运维以为还在维护窗内，自动接管 / 回切却已经恢复。</summary>
    private void RestoreMaintenanceWindow()
    {
        var until = _maintenanceUntilUtc;
        _maintenanceUntilUtc = null;
        if (until is null) return;
        if (until.Value <= DateTime.UtcNow)
        {
            NodeStateStore.SetMaintenance(null);
            _log.Info("节点状态里残留已过期的维护窗，已清除");
            return;
        }
        lock (_stateLock)
        {
            _obs.MaintenanceUntilUtc = until.Value;
            _obs.MaintenanceExpiryLogged = false;
        }
        _log.Warn($"§ 维护模式仍然有效（至 {until.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}，自节点状态恢复）："
            + "自动接管、自动回切与自动让位暂停；手动操作不受限");
    }

    /// <summary>
    /// 停止：先让在途变更到达安全点并解绑 VIP，再冻结写入、停 Provider、停心跳。
    /// 解绑 VIP 排在等待之前单独做一次：Windows 服务停止约 30 秒上限，进程被 SCM 强杀时 VIP 也已释放；
    /// 等在途变更结束后再复核一次（升主流程末尾的绑定可能与停止竞争）。幂等：重复调用不重复走流程。
    /// 不停受控服务：热重载会紧接着起新引擎，由新引擎按协商出的角色决定受控服务的启停。
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        TransitionExecutor? executor;
        lock (_stateLock)
        {
            if (_stopped) return;
            _stopped = true;
            _running = false;
            cts = _cts;
            executor = _executor;
        }
        if (cts is null)
        {
            _log.Info("引擎已停止");
            return;
        }
        try { cts.Cancel(); } catch { /* 已释放 */ }

        // ① VIP 先解绑，不等主循环与在途变更
        await UnbindVipForStopAsync();
        // ② 等主循环退出（有界）
        var loop = _loop;
        if (loop is not null)
        {
            try { await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false); }
            catch { /* 停止路径 */ }
        }
        // ③ 在途变更到达安全点（不可逆点之前的中止、之后的做完）并等执行器退出
        if (executor is not null) await executor.StopAsync(ExecutorStopGrace).ConfigureAwait(false);
        // ④ 复核：升主流程末尾的绑定可能与 ① 竞争
        await UnbindVipForStopAsync();

        // ⑤ 冻结写入 → 停 Provider → 停心跳
        await FreezeProvidersForStopAsync();
        try { await _providerHost.StopAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn($"停止同步任务异常: {ex.Message}"); }
        lock (_stateLock) _providersBuilt = false;
        await TearDownChannelsAsync().ConfigureAwait(false);
        lock (_stateLock) _obs.PeerLossBySource.Clear(); // 丢包窗口随链路重建（重启后 Seq 空间作废）
        _log.Info("引擎已停止");
    }

    private async Task UnbindVipForStopAsync()
    {
        var vip = _vip;
        if (vip is null || !vip.IsHeld()) return;
        // 停止即释放 VIP：不释放则引擎 / 服务停止后 VIP 残留本机，对端接管时双机同答一 IP（脑裂面）；
        // 热重载换 VIP 时旧地址更会永久残留
        try { await vip.UnbindAsync().ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn($"停止时释放 VIP 异常: {ex.Message}"); }
        lock (_stateLock)
        {
            _vipHeldCache = false;
            _vipBindFailed = false;
        }
    }

    private async Task FreezeProvidersForStopAsync()
    {
        if (_providerHost is not ISyncProviderHostEx ex) return;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var failed = await ex.FreezeAllAsync(budget.Token).ConfigureAwait(false);
            if (failed.Count > 0) _log.Warn($"停止时冻结写入失败（{string.Join("、", failed)}）——新引擎升主时会重新收敛写入状态");
        }
        catch (Exception failure) { _log.Warn($"停止时冻结写入异常: {failure.Message}"); }
    }

    private async Task TearDownChannelsAsync()
    {
        List<HeartbeatChannel> channels;
        lock (_stateLock)
        {
            channels = new List<HeartbeatChannel>(_hbChannels);
            _hbChannels.Clear();
        }
        foreach (var ch in channels)
        {
            try
            {
                ch.OnHeartbeat -= OnPeerHeartbeat;
                await ch.DisposeAsync().ConfigureAwait(false);
            }
            catch { /* 单通道停机异常不阻断其余通道回收 */ }
        }
    }

    /// <summary>
    /// 模拟进程崩溃（测试专用）：只停心跳与主循环，不走停止流程——VIP、切换日志、Provider 运行时原样留在那里，
    /// 用来验证「切换中途崩溃后重启」的收敛。
    /// </summary>
    internal async Task AbandonForTestAsync()
    {
        lock (_stateLock)
        {
            _stopped = true;
            _running = false;
        }
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
        await TearDownChannelsAsync().ConfigureAwait(false);
    }

    /// <summary>心跳发送线程的采样：占用率在锁外读（采样器自有锁，避免与状态锁嵌套），角色四元组在锁内取一致快照。
    /// 采样抛错时这三项留空，发送继续。</summary>
    private HeartbeatSampleValue SampleHeartbeat()
    {
        int? cpu = null, mem = null, disk = null;
        try
        {
            if (OsSample is { } read) (cpu, mem, disk) = read();
        }
        catch { /* 占用率读失败：本包不携带，下一拍再试 */ }
        lock (_stateLock)
            return new HeartbeatSampleValue((int)_role, (int)_health, _vipHeldCache, _epoch, cpu, mem, disk);
    }

    /// <summary>
    /// 心跳报文的扩展字段：已持久化的代次下限、进行中的切换会话、维护标记。
    /// 返回 null=按旧格式发（不带任何新字段）——旧版本节点重算报文校验码时会被未知字段改变字节而拒收，
    /// 所以只有在得知对端与本机同协议版本之后才携带扩展字段。
    /// </summary>
    private HeartbeatExtension? ExtendedHeartbeat()
    {
        if (ProtocolCompatible != true) return null;
        lock (_stateLock)
        {
            return new HeartbeatExtension
            {
                EpochFloor = _epochFloorPersisted,
                Transition = _obs.InSession ? _activeSessionTransition : null,
                InMaintenance = DateTime.UtcNow < _obs.MaintenanceUntilUtc,
            };
        }
    }

    /// <summary>进行中的计划内切换在心跳里的标识（「SwitchoverOut:会话id」或「SwitchoverIn:会话id」）；无会话为 null。</summary>
    private string? _activeSessionTransition;

    /// <summary>收到对端心跳：只更新观测（存活、角色、丢包统计），不触发任何角色动作——双主冲突由判定器在下一节拍裁决。
    /// 回调里不做任何文件 I/O：状态文件损坏后的代次对齐要落盘（跨进程互斥，最长等 30s），交给主循环去做。</summary>
    private void OnPeerHeartbeat(HeartbeatMessage msg, IPEndPoint from)
    {
        HeartbeatOutcome outcome;
        lock (_stateLock)
        {
            outcome = _obs.RecordHeartbeat(msg, from, NowUtc);
            if (msg.ProtocolVersion is int v) _peerProtocolVersion = v;
            // 状态文件损坏后代次从 0 起算：对齐到对端已持久化的下限，本机不至于在之后的双主仲裁里永远劣势
            if (_nodeStateCorrupt && _role != NodeRole.Primary && _obs.LastPeerEpochFloor is long floor && floor > _epoch)
            {
                _epoch = floor;
                Volatile.Write(ref _epochAlignPending, 1);
            }
        }
        if (outcome.ManualOverrideCleared)
            _log.Info("对端心跳重新出现：人工强制接管期间的隔离抑制解除");
        if (outcome.RestoredAlive)
            _log.Info($"对端 {_cfg.Peer.Name} 心跳恢复，重新在线");
        // 日志在锁外发（缩短状态锁临界区）
        if (outcome.WarnLoss)
            _log.Warn($"对端心跳丢包率 {outcome.LossForLog:P1}（最近 {outcome.WindowForLog} 包）——心跳网络质量劣化，检查链路/交换机");
    }

    // ---------------- 角色迁移合法性表（pacemaker controld_matrix 对标）----------------

    // 行=from（Unknown/Primary/Standby），列=to。合法迁移：协商/接管/倒换/让位/降级的全部既有路径。
    // 对角线 true（幂等重入存在）；非法仅「迁往 Unknown」——角色只会在 Primary/Standby 间流转。
    // 表外迁移=代码缺陷：EnsureRoleTransition 记录 Error 后仍执行（拒绝角色迁移会卡死集群，可用性优先）
    // ——表的目的是全部迁移路径可静态审计 + 回归测试锚点。
    private static readonly bool[,] RoleTransitionTable =
    {
        // to: Unknown, Primary, Standby
        /* from Unknown */ { true,  true,  true  },
        /* from Primary */ { false, true,  true  },
        /* from Standby */ { false, true,  true  },
    };

    /// <summary>角色迁移是否合法（internal 供测试直测全组合）。</summary>
    internal static bool IsValidRoleTransition(NodeRole from, NodeRole to) =>
        RoleTransitionTable[(int)from, (int)to];

    /// <summary>迁移入口守卫：非法迁移记录 Error（含触发原因，供排障定位）但不拒绝执行。</summary>
    private void EnsureRoleTransition(NodeRole from, NodeRole to, string reason)
    {
        if (!IsValidRoleTransition(from, to))
            _log.Error($"角色迁移 {from}→{to} 不在合法迁移表内（触发: {reason}）——按缺陷兜底继续执行，请反馈该日志");
    }

    // internal（非 private）：FailbackPolicyTests 直测本真实实现（经 InternalsVisibleTo）
    internal static bool DecidePrimary(string selfName, bool selfPrefer, string peerName)
    {
        // T4 矩阵修复（实测暴露：旧逻辑 name<peer || prefer 在「我名字小 + 对端 prefer」时两侧都返回
        // true=双主分歧）。语义：peerPrefer 取互斥假设（向导保证 prefer 互斥；心跳协议不携带对端
        // prefer，本函数无法判明「双方同答」的异常配置），互斥时 prefer=true 方胜。
        // 名字序兜底行仅在「显式传入与本机相同的 peer prefer」的调用形态下可达（当前无此调用方，
        // 本签名的 peerPrefer 恒为 !selfPrefer），保留作纯函数完备性。
        // 诚实边界：双 true 异常配置两侧都返回 true——由在任者优先 + 双主代次仲裁收敛；
        // 双 false 两侧都返回 false——无自动收敛层，依赖向导端互斥约束。
        var peerPrefer = !selfPrefer; // 互斥假设（向导保证）
        if (selfPrefer != peerPrefer) return selfPrefer;
        return string.Compare(selfName, peerName, StringComparison.Ordinal) < 0;
    }

    /// <summary>网卡故障探测注入点（仅主节点网卡检测路径生效；生产恒 null）：
    /// () → 故障描述（null=健康）。测试专用——单测环境无法真实弄 down 网卡。</summary>
    internal Func<string?>? NicErrorProbeOverride
    {
        get => _nicErrorProbeOverride;
        set => _nicErrorProbeOverride = value;
    }

    private Func<string?>? _nicErrorProbeOverride;
    private bool _peerIsLocalAddress;
    private bool _peerLocalLogged;

    internal static string RoleName(NodeRole r) => r switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => "未决"
    };

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        NodeStateStore.PersistenceFailure -= OnStatePersistenceFailure;
        _ping.Dispose();
        // 不把 _vip 置 null：停止流程之后仍可能有迟到的续体读它，置 null 只会把它们变成空引用异常
        _vip?.Dispose();
    }
}
