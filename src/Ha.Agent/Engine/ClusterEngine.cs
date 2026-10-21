using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Agent.Engine;

/// <summary>
/// 集群引擎：心跳收发 → 对端死亡判定 → 仲裁投票 → VIP 漂移 → Provider 角色流转 → 受控服务检查。
/// 这是整个双机热备的大脑，所有异常都在此兜底，绝不允许 Engine 循环被未处理异常杀死。
///
/// 状态机（与主流双机集群软件同构）：
///   Init → (Negotiate) → Primary | Standby
///   Standby + PeerDead + WitnessOK → Takeover（升主）
///
/// 防脑裂（行业标准）：两节点 + 网关见证。备机升主前必须同时满足：
///   1) 心跳连续 DeadThreshold 次丢失
///   2) ping 见证可达（证明自己网络没瘫）
///   3) ping 对端 IP 不通（对端整机死亡才切；仅 Agent 挂死不切，强切会脑裂）
///   见证不可达时：「无仲裁降级」，保持 Standby 不动作（宁可暂不接管也不脑裂，行业标准共识）。
/// </summary>
public sealed class ClusterEngine : IAsyncDisposable
{
    private readonly ClusterConfig _cfg;
    private readonly RingEventLog _log;
    private readonly ISyncProviderHost _providerHost;
    private readonly Func<string, Task>? _onBecomePrimary;
    private readonly Func<string, Task>? _onBecomeStandby;
    /// <summary>对端升主命令通道：(peerAddress, timeoutMs) → 错误或 null。协调式倒换用。</summary>
    private readonly Func<string, int, Task<string?>>? _peerTakeover;

    private readonly List<HeartbeatChannel> _hbChannels = new(); // 主链路 + ExtraLinks（双链路冗余）
    private VipManager? _vip;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>对端降级命令通道：(peerAddress, timeoutMs) → 错误或 null。自动回切的组合指令用
    /// （本机先升主、再命令对端降级；服务端处理=TransferServer POST /peer/demote）。</summary>
    private readonly Func<string, int, Task<string?>>? _peerDemote;

    // ---- 运行态：_stateLock 保护 ----
    private readonly object _stateLock = new();
    private NodeRole _role = NodeRole.Unknown;
    private long _epoch;
    private DateTime _peerLastSeenUtc = DateTime.MinValue;
    private DateTime _peerFirstSeenUtc = DateTime.MinValue;
    private NodeRole _lastPeerRole = NodeRole.Unknown;
    private int _peerMissedBeats;
    private bool _peerAlive;
    private bool? _witnessReachable;
    private string? _lastFailoverInfo;
    // 切换归因：与 _lastFailoverInfo 同时点写入，快照透出给 GUI/CLI
    private Ha.Core.Models.FailoverReason _lastFailoverReason = Ha.Core.Models.FailoverReason.None;
    private readonly System.Net.NetworkInformation.Ping _ping = new();
    private bool _running;
    /// <summary>待配对态：对端地址为空（向导「稍后添加对端」形态）。引擎只提供快照不跑主循环——
    /// 不发心跳、不协商、不绑 VIP；对端凭配对码加入（/pair 回写对端地址并热重载）后进入正常双机运行。</summary>
    private bool _pendingPair;
    private int _witnessOkCount;
    private DateTime _lastArpRefreshUtc = DateTime.MinValue;
    private DateTime _lastTimeSkewCheckUtc = DateTime.MinValue;
    private long _lastTimeSkewAlertHour = -1;
    // 自动回切门控状态（循环线程独占）
    private DateTime? _failbackPeerStableSince;
    private DateTime? _failbackGateSince;
    private DateTime _maintenanceUntil = DateTime.MinValue;
    // 自动回切防抖（循环线程独占）：对端未响应/失败时 30s 内不重复发起，避免请求风暴
    private DateTime _lastFailbackAttemptUtc = DateTime.MinValue;
    // 心跳判死节流（缺陷修复）：每经过一个完整 IntervalMs 才允许 missed++ 一次，否则 250ms 轮询会在
    // 一个心跳周期内重复计数（实测 2.2~4 倍提前判死）。收到心跳时与 _peerLastSeenUtc 同步重置。
    private DateTime _lastMissCountUtc = DateTime.MinValue;
    // 对端心跳观测（缺陷修复）：最近 epoch；丢包统计 per-来源链路（双链路下两条独立 Seq 流，
    // 单一窗口会把另一链路正常到达的包误算成丢包——按来源 IP 分窗，展示取最差值）
    private sealed class SeqLossTracker
    {
        public long LastSeq = -1; // -1=尚无样本
        public readonly Queue<long> Window = new();
    }
    private readonly Dictionary<string, SeqLossTracker> _peerLossBySource = new(StringComparer.OrdinalIgnoreCase);
    private long _lastPeerEpoch;
    private double _peerPacketLoss = -1; // -1=未知（尚无统计样本），Snapshot 原样透出（多链路=最差链路值）
    private DateTime _lastPktLossWarnUtc = DateTime.MinValue; // 丢包告警限频（60s 一次）
    // 自感知健康（缺陷修复：原快照硬编码 Online）：VIP 绑定失败置 _vipBindFailed；周期评估全部任务 Error → Degraded
    private NodeHealth _health = NodeHealth.Online;
    private bool _vipBindFailed;
    private DateTime _lastHealthEvalUtc = DateTime.MinValue;
    // VIP 持有缓存（缺陷修复：Snapshot 里 IsHeld() 要枚举全部网卡，移出 _stateLock；绑定/解绑时更新）
    private bool _vipHeldCache;
    // reconcile 周期（缺陷修复：Primary 每 60s 补推 InitialSyncDone=false 的任务）
    private DateTime _lastReconcileUtc = DateTime.MinValue;
    // 引擎本次启动时刻（从未见过对端的判死基准，见 NeverSeenGraceMs）
    private DateTime _engineStartUtc = DateTime.MinValue;
    private bool _neverSeenDeadLogged;
    // 隔离停止态（StopAppsWhenIsolated）：已因「对端+见证双不可达」停服务/释放 VIP，等待恢复
    private bool _isolationStopped;
    // 接管被阻断（数据副本未就绪）后的重试节流与告警限频（循环线程独占）：避免 250ms 轮询反复
    // 触发 WaitBuilt/CatchUp 的重预算重试，也避免同一阻断原因刷屏日志
    private DateTime _nextTakeoverAttemptUtc = DateTime.MinValue;
    private DateTime _lastTakeoverBlockedLogUtc = DateTime.MinValue;
    // 滞后门控「检测不可用」告警限频（60s 一次；可用性优先放行但必须留痕）
    private DateTime _lastLagUnknownWarnUtc = DateTime.MinValue;
    // 隔离恢复防抖（proxysql shun 恢复三条件对标）：恢复需连续 N 个
    // 见证检查窗（2s）观测对端在线/见证可达，防见证闪断导致受控服务反复启停与 VIP 反复绑解
    private int _isolationRecoveryOkCount;
    private DateTime _lastIsolationEvalUtc = DateTime.MinValue;
    private const int IsolationRecoveryConfirm = 3;
    // 事件外部钩子（repmgr event notification 对标）：null=未注入（测试/旧调用方），触发点全部判空
    private readonly Ha.Core.Support.EventHookRunner? _hooks;
    // 活动网卡故障检测：主节点持有 VIP 的
    // 网卡 down 持续 NicErrorDelayMs 后动作（迁备用网卡/让位切换）；窗口内恢复自动复位
    private DateTime? _nicErrorSinceUtc;
    private DateTime _lastNicCheckUtc = DateTime.MinValue;
    // 双备收敛（P0-1 配套）：对端明确降级（心跳携带 Standby）且本机也 Standby 持续超阈值 →
    // 升主。双主有 Epoch 仲裁，双备此前无对称收敛——本机让位后若心跳走独立链路仍在线，
    // 对端永不满足「判死接管」条件，集群死锁在双备态无人服务
    private DateTime _bothStandbySinceUtc = DateTime.MinValue;
    // 让位抑制窗：本机刚让位后 30s 内不参与双备收敛接管——优先让对端接管，对端失效再由本机兜底
    private DateTime _relinquishUntilUtc = DateTime.MinValue;
    // 让位在效（网卡故障/应用反复故障触发过让位）：阻断自动回切——Failback=Auto 会在 120s 后把
    // 主角色切回故障主机 → 再让位 → 无限振荡；下次健康任期自动清除。手动倒换不受此限
    private bool _relinquishActive;
    // 受控服务巡检（AppMonitor）：per-service 拉起时间滑窗 + 巡检节流
    private readonly Dictionary<string, Queue<DateTime>> _appRestartEvents = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastAppCheckUtc = DateTime.MinValue;
    // VIP 持有期自愈：检测节流 10s；回绑失败退避 30s（防 netsh 反复失败风暴）
    private DateTime _lastVipHealCheckUtc = DateTime.MinValue;
    private DateTime _nextVipHealAttemptUtc = DateTime.MinValue;
    // 网卡故障探测注入点（测试）：返回故障描述或 null；生产走 VipManager.HoldingAdapterError
    private Func<string?>? _nicErrorProbeOverride;
    /// <summary>「从未见过对端」的判死宽限：协商窗 10s + 2s 余量。启动超过该时长仍一包未收，
    /// 按与正常丢包相同的节流节奏累计 miss（否则「对端先死、本机后启动」的备机永远判不出对端死亡）。</summary>
    private const int NeverSeenGraceMs = 12_000;

    /// <summary>双机时间偏差检查（HTTP GET /hotha/info 拿对端 serverTimeUtc；只告警不阻断）。
    /// >5s 警告一次；>60s 每小时 Error 一次（附 w32tm 修复指引）。</summary>
    private async Task CheckTimeSkewAsync()
    {
        try
        {
            // Token 统一经 NodeStateStore.GetOrCreateToken 解析（缺陷修复：不再回落公开默认值）
            var token = Ha.Core.Support.NodeStateStore.GetOrCreateToken().Token;
            var peer = _cfg.Peer.PeerAddress;
            var port = _cfg.PeerTransferPort ?? _cfg.TransferPort;
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.Add("X-HotHA-Token", token);
            var t0 = DateTime.UtcNow;
            using var resp = await http.GetAsync($"http://{peer}:{port}/hotha/info");
            if (!resp.IsSuccessStatusCode) return;
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("serverTimeUtc", out var peerTimeEl)) return;
            var peerTime = peerTimeEl.GetDateTime();
            var rtt = DateTime.UtcNow - t0;
            // 偏差 = 对端时间 - 本地时间，扣除单程 RTT 一半（粗补偿足够告警精度）
            var skew = peerTime - (t0 + TimeSpan.FromTicks(rtt.Ticks / 2));
            var abs = Math.Abs(skew.TotalSeconds);
            if (abs > 60)
            {
                var hour = DateTime.UtcNow.Ticks / TimeSpan.TicksPerHour;
                if (Interlocked.Exchange(ref _lastTimeSkewAlertHour, hour) != hour)
                    _log.Error($"双机时间偏差 {abs:0}s 超过 60s——影响 binlog/WAL 一致性判断与证书校验。"
                        + "请在两节点执行: w32tm /resync（或配置同一 NTP 源: w32tm /config /manualpeerlist:pool.ntp.org /syncfromflags:manual /update）");
            }
            else if (abs > 5)
            {
                _log.Warn($"双机时间偏差 {abs:0.0}s（>5s）。建议检查 NTP 同步（w32tm /query /status）");
            }
        }
        catch { /* 对端不可达时不告警（心跳通道已覆盖可达性告警） */ }
    }

    /// <summary>全部同步任务是否追平（无任务视为已追平）。</summary>
    private bool AllJobsCaughtUp()
    {
        var jobs = _providerHost.GetAllStatuses();
        return jobs.All(j => j.State == "CaughtUp");
    }

    /// <summary>维护模式：到时自动退出；维护期内禁自动接管与自动回切（手动倒换仍允许）。</summary>
    public void EnterMaintenance(TimeSpan duration)
    {
        _maintenanceUntil = DateTime.UtcNow + duration;
        _log.Warn($"§ 进入维护模式 {duration.TotalMinutes:0} 分钟（自动接管与自动回切暂停；手动操作不受限）");
    }

    public void ExitMaintenance()
    {
        _maintenanceUntil = DateTime.MinValue;
        _log.Info("§ 退出维护模式");
    }

    public bool InMaintenance => DateTime.UtcNow < _maintenanceUntil;

    /// <summary>暂停同步任务（Files 停消费不停 Watcher——长暂停靠周期全量收敛；DB 置 Paused 状态抑制告警，不动原生复制通道）。</summary>
    public async Task<string?> PauseSyncAsync()
    {
        await _providerHost.PauseAllAsync();
        _log.Warn("‖ 同步任务已暂停（文件变更仍在记录，恢复后统一补同步）");
        return null;
    }

    /// <summary>恢复同步任务（按当前角色重启）。</summary>
    public async Task<string?> ResumeSyncAsync()
    {
        NodeRole role;
        lock (_stateLock) role = _role;
        await _providerHost.ResumeAllAsync(role);
        _log.Info($"▶ 同步任务已恢复（角色 {RoleName(role)}）");
        return null;
    }

    /// <summary>暂停/恢复单个任务（数据菜单 per-JobId 语义）。返回错误或 null。</summary>
    public Task<string?> PauseJobAsync(string jobId) => _providerHost.PauseJobAsync(jobId);

    public async Task<string?> ResumeJobAsync(string jobId)
    {
        NodeRole role;
        lock (_stateLock) role = _role;
        return await _providerHost.ResumeJobAsync(jobId, role);
    }

    public ClusterEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost providerHost,
        Func<string, Task>? onBecomePrimary = null, Func<string, Task>? onBecomeStandby = null,
        Func<string, int, Task<string?>>? peerTakeover = null,
        Func<string, int, Task<string?>>? peerDemote = null,
        Ha.Core.Support.EventHookRunner? hooks = null)
    {
        _cfg = cfg;
        _log = log;
        _providerHost = providerHost;
        _onBecomePrimary = onBecomePrimary;
        _onBecomeStandby = onBecomeStandby;
        _peerTakeover = peerTakeover;
        _peerDemote = peerDemote;
        _hooks = hooks;
        _vip = new VipManager(cfg.Vip.Ip, cfg.Vip.PrefixLength, cfg.Vip.AdapterName, s => _log.Info(s),
            cfg.Vip.FailoverAdapterName);
        // 缺陷修复（Epoch 恢复）：从本机持久化状态读回 LastEpoch 作起点——否则重启后 epoch 从 0 重新计数，
        // 双主仲裁「Epoch 高者胜（更近的角色变更）」在重启侧永远偏低，可能让位给角色变更更陈旧的对端
        _epoch = Ha.Core.Support.NodeStateStore.Load().LastEpoch;
    }

    public bool IsRunning { get { lock (_stateLock) return _running; } }

    /// <summary>状态快照（GUI 用）。</summary>
    public ClusterStatusSnapshot Snapshot()
    {
        lock (_stateLock)
        {
            return new ClusterStatusSnapshot
            {
                MyRole = _role,
                MyHealth = _health, // 缺陷修复：真实自感知健康（原硬编码 Online；来源见 _health 注释）
                PeerAlive = _peerAlive,
                PeerLastSeenLocal = _peerLastSeenUtc == DateTime.MinValue ? null : _peerLastSeenUtc.ToLocalTime(),
                // 缺陷修复：IsHeld() 枚举全部网卡较慢且可能触网络栈，不该在 _stateLock 内做——改用缓存值
                VipHeld = _vipHeldCache,
                Vip = _cfg.Vip.Ip,
                WitnessReachable = _witnessReachable,
                EngineRunning = _running,
                EngineState = !_running ? "Stopped"
                    : _pendingPair ? "PendingPair"
                    : _role == NodeRole.Primary ? "Primary"
                    : _role == NodeRole.Standby ? "Standby" : "Negotiating",
                Jobs = _providerHost.GetAllStatuses(),
                LastFailoverInfo = _lastFailoverInfo,
                LastFailoverReason = _lastFailoverReason == Ha.Core.Models.FailoverReason.None
                    ? null : _lastFailoverReason.ToString(),
                InMaintenance = DateTime.UtcNow < _maintenanceUntil, // GUI 按钮状态对齐（真实值）
                PeerPacketLoss = _peerPacketLoss // 心跳 Seq 间隙统计；-1=尚无样本（对端未发/刚启动）
            };
        }
    }

    public async Task StartAsync(CancellationToken external)
    {
        if (IsRunning) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        lock (_stateLock) _running = true;

        // 待配对形态（行业标准时序：本机先配置并启动服务，对端后加入——同 kubeadm join 范式）：
        // 对端地址为空时无从发心跳/协商，只挂快照等 /pair 回写后热重载进正常双机循环
        if (string.IsNullOrWhiteSpace(_cfg.Peer.PeerAddress))
        {
            lock (_stateLock) _pendingPair = true;
            _log.Info($"引擎待配对：本机 {_cfg.Self.Name}（{_cfg.Self.LocalAddress}）已就绪，对端地址未配置——"
                + "等待对端凭配对码加入（管理控制台「添加对端」签码；加入后对端地址自动回写并热重载）");
            return;
        }
        lock (_stateLock) _pendingPair = false;
        _engineStartUtc = DateTime.UtcNow;

        var listenAddr = string.IsNullOrEmpty(_cfg.Self.LocalAddress) ? "*" : _cfg.Self.LocalAddress;
        // 心跳报文 HMAC（缺陷修复）：密钥与传输层同源（NodeStateStore 统一解析 Token）。
        // 审计缺陷 C2 修复：expectedPeerAddress 启用来源白名单——内网第三机无法伪造对端心跳
        // 抑制接管或迫使在任主让位；HMAC 拒收无校验码报文（V1 无旧版对端，不存在兼容负担）
        var (hbToken, _) = Ha.Core.Support.NodeStateStore.GetOrCreateToken();
        var primary = new HeartbeatChannel(_cfg.Self.Name, listenAddr, _cfg.Heartbeat.Port, hbToken,
            msg => _log.Debug(msg), _cfg.Peer.PeerAddress, _cfg.Name);
        _hbChannels.Add(primary);
        // 心跳发送线程化（bench run10/11 实测缺陷修复）：发送原挂在引擎主循环（线程池任务），
        // 大库初始种子推送把线程池打满后发送断流 >60s → 对端误判死亡 → 假故障切换（备机空库升主）。
        // 现由通道专属线程按 IntervalMs 独立发送，与引擎循环/线程池健康完全解耦；
        // 协商期本机角色尚为 Unknown，发送线程自然携带 Unknown（与原「协商期发 Unknown 心跳」语义一致）。
        // VipHeld 取绑定/解绑点维护的缓存而非实时枚举网卡：枚举较慢且不应进发送线程；该字段仅作旁证。
        primary.OnHeartbeat += OnPeerHeartbeat;
        primary.StartSender(_cfg.Peer.PeerAddress, _cfg.Heartbeat.PeerPort, _cfg.Heartbeat.IntervalMs,
            () => { lock (_stateLock) return ((int)_role, (int)_health, _vipHeldCache, _epoch); });

        // 附加心跳链路（双链路冗余）：独立 socket 收发，任一链路收到心跳即判对端在线——
        // 单网卡/单交换机故障不再误判死亡。链路有效条件：本机监听地址与主链路可区分（同地址同端口
        // 无法二次绑定，跳过并告警）；对端地址必填。来源白名单/HMAC/集群名校验与主链路同规则。
        foreach (var link in _cfg.Heartbeat.ExtraLinks)
        {
            if (string.IsNullOrWhiteSpace(link.PeerAddress)) continue;
            var linkLocal = string.IsNullOrEmpty(link.LocalAddress) ? listenAddr : link.LocalAddress;
            var linkPort = link.Port ?? _cfg.Heartbeat.Port;
            if (linkLocal == listenAddr && linkPort == _cfg.Heartbeat.Port)
            {
                _log.Warn($"附加心跳链路（对端 {link.PeerAddress}）与主链路监听地址/端口完全相同，无法二次绑定——已跳过"
                    + "（请为该链路配置独立 LocalAddress 或 Port）");
                continue;
            }
            try
            {
                var ch = new HeartbeatChannel(_cfg.Self.Name, linkLocal, linkPort, hbToken,
                    msg => _log.Debug(msg), link.PeerAddress, _cfg.Name);
                ch.OnHeartbeat += OnPeerHeartbeat;
                _hbChannels.Add(ch);
                ch.StartSender(link.PeerAddress, linkPort, _cfg.Heartbeat.IntervalMs,
                    () => { lock (_stateLock) return ((int)_role, (int)_health, _vipHeldCache, _epoch); });
                _log.Info($"附加心跳链路已启动：本机 {linkLocal}:{linkPort} ↔ 对端 {link.PeerAddress}:{linkPort}");
            }
            catch (Exception ex)
            {
                _log.Warn($"附加心跳链路（{linkLocal}:{linkPort}）启动失败: {ex.Message}——按单链路运行（冗余缺失告警，判活不受影响）");
            }
        }

        _log.Info($"引擎启动：本机 {_cfg.Self.Name}，对端 {_cfg.Peer.Name} ({_cfg.Peer.PeerAddress})"
            + $"，心跳链路 {_hbChannels.Count} 条，VIP {_cfg.Vip.Ip}/{_cfg.Vip.PrefixLength}");
        _loop = Task.Run(() => EngineLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        lock (_stateLock) _running = false;
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop; } catch { /* 停止路径 */ } }
        foreach (var ch in _hbChannels)
        {
            try
            {
                ch.OnHeartbeat -= OnPeerHeartbeat;
                await ch.DisposeAsync();
            }
            catch { /* 单通道停机异常不阻断其余通道回收 */ }
        }
        _hbChannels.Clear();
        lock (_stateLock) _peerLossBySource.Clear(); // 丢包窗口随链路重建（重启后 Seq 空间作废）
        // P1 修复：停引擎必须停 Provider（否则 Watcher/监控循环残留占用资源、甚至继续推送文件）
        try { await _providerHost.StopAllAsync(); }
        catch (Exception ex) { _log.Warn($"停止同步任务异常: {ex.Message}"); }
        _providersBuilt = false;
        // 停止即释放 VIP：不释放则引擎/服务停止后 VIP 残留本机，对端接管时双机同答一 IP（脑裂面）；
        // 热重载换 VIP 时旧地址更会永久残留。热重载场景摘绑后新引擎立即回绑（毫秒级，ARP 缓存未过期）
        if (_vip is not null && _vip.IsHeld())
        {
            try { await _vip.UnbindAsync(); }
            catch (Exception ex) { _log.Warn($"停止时释放 VIP 异常: {ex.Message}"); }
        }
        _log.Info("引擎已停止");
    }

    /// <summary>收到对端心跳：更新存活与观测统计（Seq 丢包率/对端 epoch）；双主冲突按 Epoch+名字序收敛。</summary>
    private void OnPeerHeartbeat(HeartbeatMessage msg, System.Net.IPEndPoint from)
    {
        bool warnLoss = false;
        double lossForLog = 0;
        int windowForLog = 0;
        lock (_stateLock)
        {
            if (_peerLastSeenUtc == DateTime.MinValue)
                _peerFirstSeenUtc = DateTime.UtcNow; // 协商 v2 的样本新鲜度基准
            _peerLastSeenUtc = DateTime.UtcNow;
            _lastMissCountUtc = DateTime.UtcNow; // 缺陷修复（判死节流）：收到心跳即重置 miss 计数节流基准
            _lastPeerRole = (NodeRole)msg.Role;
            _lastPeerEpoch = msg.Epoch; // 自动回切 epoch 抬升的依据
            _peerMissedBeats = 0;
            if (!_peerAlive)
            {
                // 判死告警必须有对应的恢复留痕（否则运维只见故障不见自愈）；仅状态翻转时记一次
                _log.Info($"对端 {_cfg.Peer.Name} 心跳恢复，重新在线");
            }
            _peerAlive = true;

            // 缺陷修复（丢包统计）：与上次收到 Seq 比对，间隙-1 即丢包数；滚动窗口（最近 100 包）算丢包率。
            // 多链路：各链路 Seq 流独立，按来源 IP 分窗统计，展示取最差链路（如实反映劣化面）。
            // 对端 Seq 回退视为对端重启（序号从 1 重新计数），窗口作废重建，避免负间隙污染统计。
            var srcKey = from.Address.ToString();
            if (!_peerLossBySource.TryGetValue(srcKey, out var tracker))
                tracker = _peerLossBySource[srcKey] = new SeqLossTracker();
            if (tracker.LastSeq >= 0)
            {
                if (msg.Seq > tracker.LastSeq + 1) tracker.Window.Enqueue(msg.Seq - tracker.LastSeq - 1);
                else if (msg.Seq == tracker.LastSeq + 1) tracker.Window.Enqueue(0);
                else tracker.Window.Clear();
            }
            tracker.LastSeq = msg.Seq;
            while (tracker.Window.Count > 100) tracker.Window.Dequeue();

            double worstLoss = 0;
            int worstWindow = 0;
            foreach (var t in _peerLossBySource.Values)
            {
                if (t.Window.Count == 0) continue;
                long lost = 0;
                foreach (var l in t.Window) lost += l;
                var loss = (double)lost / (lost + t.Window.Count);
                if (loss >= worstLoss) { worstLoss = loss; worstWindow = t.Window.Count; }
            }
            _peerPacketLoss = _peerLossBySource.Count > 0 ? worstLoss : -1;
            if (worstLoss > 0.20 && DateTime.UtcNow - _lastPktLossWarnUtc >= TimeSpan.FromSeconds(60))
            {
                _lastPktLossWarnUtc = DateTime.UtcNow;
                warnLoss = true;
                lossForLog = worstLoss;
                windowForLog = worstWindow;
            }

            // 缺陷修复（双主判定）：对端 Role=Primary 即参与仲裁——VipHeld 仅是旁证（VIP 绑定可能因
            // 网段/权限失败），作为前置条件会在「对端已升主但 VIP 没绑上」时放过真双主并存。
            // 与协商路径「在任者优先」语义一致。
            if (_role == NodeRole.Primary && (NodeRole)msg.Role == NodeRole.Primary)
            {
                // 双主收敛仲裁：Epoch 高者胜（更近的角色变更），同 Epoch 名字小者胜（确定性平局裁决）
                bool peerWins = msg.Epoch > _epoch
                             || (msg.Epoch == _epoch && string.Compare(msg.Node, _cfg.Self.Name, StringComparison.Ordinal) < 0);
                if (peerWins)
                {
                    _ = DemoteSelfAsync($"双主冲突（对端 epoch={msg.Epoch} 本机 epoch={_epoch}），让位于 {_cfg.Peer.Name}");
                }
            }
        }
        // 日志在锁外发（RingEventLog 有自己的并发结构，这里只为缩短 _stateLock 临界区）
        if (warnLoss)
            _log.Warn($"对端心跳丢包率 {lossForLog:P1}（最近 {windowForLog} 包）——心跳网络质量劣化，检查链路/交换机");
    }

    private async Task EngineLoopAsync(CancellationToken ct)
    {
        await NegotiateAsync(ct);

        var lastWitnessCheck = DateTime.MinValue;
        var lastStatusLog = DateTime.MinValue;
        var lastPeerAliveLog = DateTime.MinValue; // 「对端 ping 通不接管」30s 节流（曾 250ms 刷屏）

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;

                // 1) 心跳发送已移至 HeartbeatChannel 专属线程（StartAsync 启动，见类注释）——
                //    引擎循环被线程池饿死/卡顿不再影响心跳节拍（bench run10/11 假切换根因）

                // 2) 对端存活判定
                bool peerDead;
                lock (_stateLock)
                {
                    // 缺陷修复（判死 2.2 倍偏差）：循环 250ms 一轮，原「距上次心跳>IntervalMs 就 missed++」
                    // 会在一个心跳周期内重复计数。改为按 IntervalMs 节流：每经过一个完整 IntervalMs 才允许计一次
                    if (_peerAlive && (now - _peerLastSeenUtc).TotalMilliseconds > _cfg.Heartbeat.IntervalMs
                        && (now - _lastMissCountUtc).TotalMilliseconds >= _cfg.Heartbeat.IntervalMs)
                    {
                        _peerMissedBeats++;
                        _lastMissCountUtc = now;
                    }
                    // 缺陷修复（从未见过对端的判死）：miss 原来只在 _peerAlive=true 后累计——「对端先死、
                    // 本机后启动」的备机 peerDead 永远为 false，FailOnHeartbeatOnly/仲裁接管全部失效。
                    // 启动超过协商窗+宽限仍一包未收，视为对端死亡开始计 miss（节流与正常丢包一致）
                    else if (_peerLastSeenUtc == DateTime.MinValue
                        && (now - _engineStartUtc).TotalMilliseconds >= NeverSeenGraceMs
                        && (now - _lastMissCountUtc).TotalMilliseconds >= _cfg.Heartbeat.IntervalMs)
                    {
                        _peerMissedBeats++;
                        _lastMissCountUtc = now;
                    }
                    peerDead = _peerMissedBeats >= _cfg.Heartbeat.DeadThreshold;
                    if (peerDead && _peerAlive)
                    {
                        _peerAlive = false;
                        _log.Warn($"对端 {_cfg.Peer.Name} 心跳丢失 {_cfg.Heartbeat.DeadThreshold} 次，判定不可用");
                    }
                    else if (peerDead && _peerLastSeenUtc == DateTime.MinValue && !_neverSeenDeadLogged)
                    {
                        _neverSeenDeadLogged = true;
                        _log.Warn($"对端 {_cfg.Peer.Name} 启动后从未收到心跳（已超协商窗口 {NeverSeenGraceMs / 1000}s），判定不可用");
                    }
                    if (!_peerAlive && _peerMissedBeats == 0 && (now - _peerLastSeenUtc).TotalMilliseconds < _cfg.Heartbeat.IntervalMs * 2)
                        _peerAlive = true; // 心跳恢复（日志留痕在 OnPeerHeartbeat 收包路径，状态翻转时记一次）
                }

                // 3) 见证检查（备机接管前 / 主机隔离检测，每 2s 一次；配了见证才检查）
                // P1 修复：仅配置附加见证（WitnessAddresses）而无主见证时同样视为「已配置见证」——
                // 否则备机落入弱仲裁分支（对端 ping 不通即接管），附加见证的仲裁价值被整体跳过
                var witnessConfigured = _cfg.Heartbeat.WitnessAddress is not null
                    || _cfg.Heartbeat.WitnessAddresses?.Count > 0;
                if (witnessConfigured && peerDead
                    && (_role == NodeRole.Standby || _role == NodeRole.Primary)
                    && (now - lastWitnessCheck).TotalMilliseconds >= 2000)
                {
                    lastWitnessCheck = now;
                    // 多见证：主见证 + 附加列表逐一探测，任一可达=有仲裁；
                    // 失败集合不细分（当前Witness/附加在快照中同口径上报）
                    var ok = _cfg.Heartbeat.WitnessAddress is not null
                        && await PingOnceAsync(_cfg.Heartbeat.WitnessAddress);
                    if (!ok)
                    {
                        foreach (var extra in _cfg.Heartbeat.WitnessAddresses)
                        {
                            if (await PingOnceAsync(extra)) { ok = true; break; }
                        }
                    }
                    _witnessReachable = ok;
                    // 衰减式计数（Hyper-V 矩阵实测教训）：原「失败即清零」把单次 ICMP 瞬断当成
                    // 见证失联，已积累的确认被一笔勾销 → 接管被无谓推迟甚至卡死整个判死窗口。
                    // 行业语义（仲裁可达性=多数窗口）：瞬断只衰减一格，持续不可达 3 个检查窗内归零
                    if (ok) _witnessOkCount++;
                    else _witnessOkCount = Math.Max(0, _witnessOkCount - 1);
                }

                // 3b) 主机隔离检测（可选）：
                // 主节点判死对端且见证持续不可达（确认计数衰减归零）——本机可能被网络隔离、
                // 对端正凭见证接管；继续服务=脑裂双写。StopAppsWhenIsolated=true 时主动停受控
                // 服务并释放 VIP（宁停不裂）；网络恢复（对端回来或见证可达）自动恢复服务。
                if (_role == NodeRole.Primary && peerDead && witnessConfigured
                    && _cfg.Heartbeat.StopAppsWhenIsolated)
                {
                    if (!_isolationStopped && _witnessReachable == false && _witnessOkCount == 0)
                    {
                        _isolationStopped = true;
                        _isolationRecoveryOkCount = 0;
                        _log.Error("隔离检测：对端与见证均不可达——本机可能已被隔离（对端或正接管）。"
                            + "已按 StopAppsWhenIsolated 停止受控服务并释放 VIP（宁停不脑裂）");
                        foreach (var svc in _cfg.GuardedServices)
                        {
                            var svcErr = await ServiceGuard.EnsureStoppedAsync(svc);
                            if (svcErr is not null) _log.Warn($"受控服务 [{svc}]: {svcErr}");
                        }
                        var unbindErr = await _vip!.UnbindAsync();
                        if (unbindErr is not null) _log.Warn($"隔离释放 VIP: {unbindErr}");
                        lock (_stateLock)
                        {
                            _vipHeldCache = false;
                            _health = NodeHealth.Degraded;
                        }
                        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.IsolationStop,
                            _cfg.Self.Name, RoleName(NodeRole.Primary), "对端与见证均不可达，已停止服务并释放 VIP");
                    }
                    else if (_isolationStopped)
                    {
                        // 恢复防抖（proxysql shun 恢复三条件对标）：按见证检查节拍（2s）计数——
                        // 主循环 250ms 一轮，若按轮计数则见证状态刷新间隙（~2s 恒 true）即可凑满确认，
                        // 防抖形同虚设。连续 IsolationRecoveryConfirm 窗观测「对端在线或见证可达」，
                        // 任一窗失败清零；确认期满才执行恢复动作
                        var healthy = _peerAlive || _witnessReachable == true;
                        if ((now - _lastIsolationEvalUtc).TotalMilliseconds >= 2000)
                        {
                            _lastIsolationEvalUtc = now;
                            _isolationRecoveryOkCount = healthy ? _isolationRecoveryOkCount + 1 : 0;
                        }
                        if (_isolationRecoveryOkCount >= IsolationRecoveryConfirm)
                        {
                            _isolationStopped = false;
                            _isolationRecoveryOkCount = 0;
                            // 隔离解除：心跳回来或见证恢复可达——恢复服务并回绑 VIP（若本机仍是主角色；
                            // 若对端已接管，随后的双主 Epoch 仲裁会把本机打回备机，服务/角色由该路径收敛）
                            _log.Warn($"隔离解除（连续 {IsolationRecoveryConfirm} 窗确认对端在线/见证可达）");
                            await RecoverFromIsolationAsync("连续确认对端在线/见证可达");
                        }
                    }
                }
                else if (_isolationStopped && (_peerAlive || !peerDead))
                {
                    // 配置关掉开关或对端判死撤销：立即解除（操作者意图/对端实测在线，无需防抖确认）。
                    // 恢复动作必须就地执行——外层 3b 条件（peerDead/开关）已不满足，等下轮不会再进
                    _isolationStopped = false;
                    _isolationRecoveryOkCount = 0;
                    _log.Warn("隔离停止态解除（配置关闭或对端判死撤销），恢复受控服务并回绑 VIP");
                    await RecoverFromIsolationAsync("配置关闭或对端判死撤销");
                }

                // 4) 备机接管决策（维护模式下暂停自动接管——业务计划内停机不许备机抢班；
                //    上次接管被阻断（副本未就绪）后按 30s 节流重试，见 TakeoverAsync 守卫）
                if (_role == NodeRole.Standby && peerDead && now >= _maintenanceUntil && now >= _nextTakeoverAttemptUtc)
                {
                    if (_cfg.Heartbeat.FailOnHeartbeatOnly)
                    {
                        var err = await TakeoverAsync("对端心跳超时（心跳超时即切换模式）",
                            reasonKind: Ha.Core.Models.FailoverReason.HeartbeatTimeout);
                        if (err is not null) DeferTakeoverRetry(now, err);
                    }
                    else if (!witnessConfigured)
                    {
                        var peerPingNoWitness = await PingOnceAsync(_cfg.Peer.PeerAddress, isWitness: false);
                        if (peerPingNoWitness)
                            _log.Warn("对端心跳丢失但其 IP 仍 ping 通（可能仅 Agent 挂死）。无见证配置下为防脑裂暂不接管。");
                        else
                        {
                            _log.Warn("未配置见证地址，按「对端 IP 不通」弱仲裁执行接管（建议配置网关见证）");
                            var err = await TakeoverAsync("对端主机不可达（无见证弱仲裁）",
                                reasonKind: Ha.Core.Models.FailoverReason.WeakArbitration);
                            if (err is not null) DeferTakeoverRetry(now, err);
                        }
                    }
                    else if (_witnessOkCount >= _cfg.Heartbeat.WitnessConfirmCount)
                    {
                        var peerPing = await PingOnceAsync(_cfg.Peer.PeerAddress, isWitness: false);
                        if (!peerPing)
                        {
                            var err = await TakeoverAsync($"对端主机死亡（见证 {_cfg.Heartbeat.WitnessAddress ?? "附加见证"} 可达已确认）",
                                reasonKind: Ha.Core.Models.FailoverReason.WitnessArbitration);
                            if (err is not null) DeferTakeoverRetry(now, err);
                        }
                        else if ((now - lastPeerAliveLog).TotalSeconds >= 30)
                        {
                            lastPeerAliveLog = now;
                            _log.Warn("心跳全丢但对端 IP 仍 ping 通（仅 Agent 进程死亡），不接管；等待人工处理");
                        }
                    }
                    else if ((now - lastStatusLog).TotalSeconds >= 30)
                    {
                        lastStatusLog = now;
                        // 区分「真不可达」与「确认计数尚在积累」：探针刚起 6s 内计数不满是正常节奏，
                        // 笼统报「见证不可达」会误导排障（矩阵实测：诊断时见证 0% 丢包却满屏此日志）
                        if (_witnessReachable == false)
                            _log.Error("对端死亡判定成立，但见证不可达——无仲裁，拒绝接管（防脑裂）。请检查网络。");
                        else
                            _log.Warn($"对端死亡判定成立，见证可达性确认中（{_witnessOkCount}/{_cfg.Heartbeat.WitnessConfirmCount}）…");
                    }
                }

                // 4b) 双备收敛（P0-1 配套）：双方都在线却都是备机（本机让位/对端异常降级后，
                //     心跳仍在线的对端永远不满足「判死接管」前提）——持续双备超门槛后本机接管。
                //     门槛 20s > 协商窗 12s：正常协商 12s 内必出一主，持续 20s 双备只能是运行期异常。
                //     让位后 30s 抑制窗内不参与（优先对端接管；对端失效再由本机兜底接管）。
                if (_role == NodeRole.Standby && _peerAlive && _lastPeerRole == NodeRole.Standby)
                {
                    if (_bothStandbySinceUtc == DateTime.MinValue) _bothStandbySinceUtc = now;
                    else if ((now - _bothStandbySinceUtc).TotalSeconds >= 20
                             && now >= _maintenanceUntil && now >= _relinquishUntilUtc
                             && now >= _nextTakeoverAttemptUtc)
                    {
                        _bothStandbySinceUtc = DateTime.MinValue;
                        var err = await TakeoverAsync("双备收敛：双方均在线且均为备机（对端已让位或异常降级）",
                            reasonKind: Ha.Core.Models.FailoverReason.PeerDirected);
                        if (err is not null) DeferTakeoverRetry(now, err);
                    }
                }
                else _bothStandbySinceUtc = DateTime.MinValue;

                // 5) 周期状态日志（每 60s）
                if ((now - lastStatusLog).TotalSeconds >= 60 && _role != NodeRole.Standby)
                {
                    lastStatusLog = now;
                    _log.Info($"运行中：角色={RoleName(_role)}，对端{(_peerAlive ? "在线" : "离线")}，VIP={(_vip?.IsHeld() == true ? "本机持有" : "不在本机")}");
                }

                // 6) 自动回切门控（M3：Failback.Policy=Auto 时，本机为「接管中的备机」且原主已恢复并追平 → 协调倒换回去）
                if (_role == NodeRole.Standby && _peerAlive && _cfg.PreferPrimary
                    && !_relinquishActive
                    && _cfg.Failback.IsAutoEffective(_cfg.Vip)
                    && _lastPeerRole == NodeRole.Primary
                    && now >= _maintenanceUntil)
                {
                    if (_failbackPeerStableSince == null) _failbackPeerStableSince = now;
                    var peerStable = now - _failbackPeerStableSince >= TimeSpan.FromSeconds(_cfg.Failback.PeerStableSec);
                    var allCaughtUp = AllJobsCaughtUp();

                    if (peerStable && allCaughtUp)
                    {
                        if (_failbackGateSince == null) _failbackGateSince = now;
                        // 防抖（缺陷修复）：对端未响应/上次失败后 30s 内不重复发起（避免对请求对端造成指令风暴）
                        if (now - _failbackGateSince >= TimeSpan.FromSeconds(_cfg.Failback.ResyncGateSec)
                            && (now - _lastFailbackAttemptUtc).TotalSeconds >= 30)
                        {
                            string? dvErr = null;
                            // 回切偏差校验：追平门控只保证「权威侧数据
                            // 已到达被动侧」，本检查再验证反方向——被动侧没有权威侧缺失的更新/多余文件。
                            // 超阈值（默认 0=零容忍）或检测不可用时阻断自动回切（宁可不切也不赌数据），
                            // 差异样本进日志供人工裁决（兜底=人工对齐后自动放行）
                            if (_cfg.Failback.VerifyBeforeSwitch)
                                dvErr = await CheckSwitchDivergenceAsync("自动回切");
                            if (dvErr is not null)
                            {
                                _log.Error($"自动回切被偏差校验阻断: {dvErr}（保持当前主继续服务，差异消除后自动放行）");
                                _failbackGateSince = null; // 重新计时（差异消除需至少一个比对周期）
                                _lastFailbackAttemptUtc = now;
                            }
                            else
                            {
                                _log.Info("↩ 自动回切：请求对端发起协调倒换");
                                _lastFailbackAttemptUtc = now;
                                string? fbErr;
                                try { fbErr = await CoordinatedFailbackAsync(); }
                                catch (Exception ex) { fbErr = ex.Message; }
                                if (fbErr is not null) _log.Warn($"自动回切未完成: {fbErr}");
                                _failbackGateSince = null;
                                _failbackPeerStableSince = null;
                            }
                        }
                    }
                    else
                    {
                        _failbackGateSince = null; // 门控条件破坏，重新计时
                        if (!allCaughtUp && (now - lastStatusLog).TotalSeconds >= 60)
                        {
                            lastStatusLog = now;
                            _log.Info("自动回切等待中：数据尚未完全追平（保持当前主继续服务，不中断业务）");
                        }
                    }
                }
                else
                {
                    _failbackPeerStableSince = null;
                    _failbackGateSince = null;
                }

                // 7) VIP 持有期周期免费 ARP 刷新（M4 调研吸收：部分交换机不转发/老化 GARP——KB244331 场景，
                //    每 45s 重播一次保证邻居 ARP 表始终新鲜；仅本机实际持有 VIP 时执行）
                if (_role == NodeRole.Primary && _vip?.IsHeld() == true
                    && (now - _lastArpRefreshUtc).TotalSeconds >= 45)
                {
                    _lastArpRefreshUtc = now;
                    _vip.BroadcastGratuitousArp(1); // 单次轻量刷新
                }

                // 7b) 活动网卡故障检测：
                //     心跳走独立链路时 BIZ 网卡 down 不引发心跳判死，业务中断却无人切换。
                //     检测默认启用（2s 周期）；NicErrorDelayMs 防抖——驱动重置/网卡重启的瞬时 down
                //     在窗口内复位不动作。动作优先级：迁备用网卡（服务不中断）> 让位切换
                //     （停服务/解绑 VIP/降备，对端接管——对端凭判死+仲裁或双备收敛接管）。
                if (_role == NodeRole.Primary
                    && (_nicErrorProbeOverride is not null || _vip?.IsHeld() == true) // 注入态豁免 IsHeld：非提权测试环境绑不了 VIP 是环境限制，非被测逻辑
                    && (now - _lastNicCheckUtc).TotalMilliseconds >= 2000)
                {
                    _lastNicCheckUtc = now;
                    var nicErr = _nicErrorProbeOverride is not null ? _nicErrorProbeOverride() : _vip.HoldingAdapterError();
                    if (nicErr is not null)
                    {
                        var delayMs = _cfg.Vip.NicErrorDelayMs;
                        if (_nicErrorSinceUtc is null)
                        {
                            _nicErrorSinceUtc = now;
                            if (delayMs > 0) _log.Warn($"活动网卡故障：{nicErr}（防抖观察 {delayMs}ms）");
                        }
                        else if ((now - _nicErrorSinceUtc.Value).TotalMilliseconds >= delayMs)
                        {
                            var migrated = false;
                            if (!string.IsNullOrWhiteSpace(_cfg.Vip.FailoverAdapterName))
                            {
                                var migErr = await _vip.MigrateToFailoverAdapterAsync();
                                if (migErr is null)
                                {
                                    migrated = true;
                                    _nicErrorSinceUtc = null; // 迁移成功：服务不中断，检测状态复位
                                }
                                else _log.Warn($"VIP 迁移备用网卡失败: {migErr}，转入让位切换");
                            }
                            if (!migrated)
                            {
                                _nicErrorSinceUtc = null;
                                await RelinquishPrimaryAsync($"活动网卡故障持续 {delayMs}ms（{nicErr}）",
                                    Ha.Core.Models.FailoverReason.NicError);
                            }
                        }
                    }
                    else if (_nicErrorSinceUtc is not null)
                    {
                        _nicErrorSinceUtc = null;
                        _log.Info("活动网卡已恢复（防抖窗口内复位或故障消除）");
                    }
                    if (_relinquishActive && nicErr is null)
                    {
                        _relinquishActive = false; // 健康任期：恢复自动回切资格
                        _log.Info("活动网卡健康，恢复自动回切资格");
                    }
                }

                // 7c) VIP 持有期自愈：持有期间 VIP 被外部删除
                //     （误操作 / 网卡驱动复位清空附加地址）→ 周期检测回绑 + 重播 GARP；失败退避重试。
                //     状态缓存与 _vipBindFailed 同步更新，健康评估与快照反映真实持有情况。
                if (_role == NodeRole.Primary && _vip is not null
                    && (now - _lastVipHealCheckUtc).TotalSeconds >= 10)
                {
                    _lastVipHealCheckUtc = now;
                    if (!_vip.IsHeld() && now >= _nextVipHealAttemptUtc)
                    {
                        var healErr = await _vip.BindAsync();
                        if (healErr is null)
                        {
                            _vip.BroadcastGratuitousArp(_cfg.Vip.GratuitousArpCount > 0 ? _cfg.Vip.GratuitousArpCount : 5);
                            lock (_stateLock)
                            {
                                _vipHeldCache = true;
                                _vipBindFailed = false;
                            }
                            _log.Warn("VIP 持有期丢失自愈：已重新绑定并广播免费 ARP");
                        }
                        else
                        {
                            lock (_stateLock) _vipBindFailed = true; // 健康评估置 Degraded（与升主绑定失败同口径）
                            _nextVipHealAttemptUtc = now.AddSeconds(30);
                            _log.Error($"VIP 持有期丢失，回绑失败（30s 后重试）: {healErr}");
                        }
                    }
                }

                // 7d) 受控服务健康巡检：
                //     应用被杀/崩溃不能只等角色切换兜底——主节点周期巡检 GuardedServices，非 Running
                //     自动拉起；滑窗内单服务拉起超 RestartLimit = 本机重启无效，让位对端接管
                //     （备机不巡检：备机受控服务本应停止，拉起反而制造双写风险）
                if (_role == NodeRole.Primary && _cfg.AppMonitor.Enabled && _cfg.GuardedServices.Count > 0
                    && (now - _lastAppCheckUtc).TotalSeconds >= Math.Max(5, _cfg.AppMonitor.IntervalSec))
                {
                    _lastAppCheckUtc = now;
                    var window = TimeSpan.FromSeconds(_cfg.AppMonitor.WindowSec > 0 ? _cfg.AppMonitor.WindowSec : 600);
                    var limit = _cfg.AppMonitor.RestartLimit > 0 ? _cfg.AppMonitor.RestartLimit : 3;
                    foreach (var svc in _cfg.GuardedServices)
                    {
                        if (ServiceGuard.IsRunning(svc)) continue;
                        _log.Warn($"受控服务 [{svc}] 未运行，巡检自动拉起");
                        var startErr = await ServiceGuard.EnsureRunningAsync(svc);
                        if (startErr is not null) _log.Warn($"受控服务 [{svc}] 拉起: {startErr}");
                        // 拉起尝试入滑窗（成功失败都计——「拉起成功又秒崩」正是该切换的信号）
                        if (!_appRestartEvents.TryGetValue(svc, out var q))
                        {
                            q = new Queue<DateTime>();
                            _appRestartEvents[svc] = q;
                        }
                        q.Enqueue(now);
                        while (q.Count > 0 && now - q.Peek() > window) q.Dequeue();
                        if (q.Count > limit)
                        {
                            await RelinquishPrimaryAsync(
                                $"受控服务 [{svc}] 在 {window.TotalSeconds:0}s 内拉起 {q.Count} 次仍反复故障（本机重启无效）",
                                Ha.Core.Models.FailoverReason.AppFailure);
                            break; // 已让位（角色已变），本轮不再巡检后续服务
                        }
                    }
                }

                // 8) 双机时间偏差自检（每 10 分钟；GET /hotha/info 由 TransferServer 提供对端时钟）
                if ((now - _lastTimeSkewCheckUtc).TotalMinutes >= 10)
                {
                    _lastTimeSkewCheckUtc = now;
                    _ = Task.Run(() => CheckTimeSkewAsync());
                }

                // 9) 周期健康自评估（每 5s；缺陷修复：MyHealth/心跳 health 真实化）。
                //    规则：全部同步任务 Error（存在任务且无一健康）或 VIP 绑定失败 → Degraded；恢复正常 → Online。
                //    与外部观测（GUI/心跳）的口径一致：Degraded=还能跑但有必须人工关注的降级问题。
                if ((now - _lastHealthEvalUtc).TotalSeconds >= 5)
                {
                    _lastHealthEvalUtc = now;
                    try
                    {
                        var jobs = _providerHost.GetAllStatuses();
                        var allError = jobs.Count > 0 && jobs.All(j => j.State == "Error");
                        NodeHealth newHealth;
                        lock (_stateLock)
                            newHealth = (_vipBindFailed || allError) ? NodeHealth.Degraded : NodeHealth.Online;
                        if (newHealth != _health)
                        {
                            _health = newHealth;
                            var cause = _vipBindFailed ? "VIP 绑定失败" : "全部同步任务 Error";
                            if (newHealth == NodeHealth.Degraded) _log.Warn($"节点健康降级为 Degraded（{cause}）");
                            else _log.Info("节点健康恢复为 Online");
                        }
                    }
                    catch (Exception ex) { _log.Warn($"健康评估异常: {ex.Message}"); }
                }

                // 10) reconcile（每 60s，仅 Primary；缺陷修复：InitialSyncDone 被回置 false 的任务
                //     此前永远无人重推——PG rewind 失败回退/对端死亡期 Validate 失败未启动，对端复活后靠这里恢复）
                if ((now - _lastReconcileUtc).TotalSeconds >= 60)
                {
                    _lastReconcileUtc = now;
                    // 对端心跳离线时整拍跳过（Hyper-V 矩阵实测缺陷）：对端整机离线期间 reconcile
                    // 每 60s 触发一次全量种子生成（PG=pg_basebackup ~40s CPU/IO），连续空转十几分钟
                    // 把测试 VM 推到长期高负载；且产物注定无人消费，对端复活后再推不迟
                    var peerOnline = (now - _peerLastSeenUtc).TotalSeconds < 10;
                    if (_role == NodeRole.Primary && _providersBuilt && peerOnline)
                    {
                        try { await _providerHost.ReconcileAsync(_cfg, NodeRole.Primary); }
                        catch (Exception ex) { _log.Warn($"reconcile 异常: {ex.Message}"); }
                    }
                }

                await Task.Delay(250, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.Error($"引擎循环异常（已兜底继续）: {ex.Message}");
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// 启动协商 v2（实测教训：旧主 PreferPrimary=true 复活时直接抢主，把已接管的新主打回备机=数据回退灾难）。
    /// 优先级：
    ///   1) 双方在线且对端已是「持有 VIP 的主」→ 我无条件做备（不管 PreferPrimary/名字序——在任者优先，行业标准）
    ///   2) 双方在线且对端非主 → 按互斥配置决定（PreferPrimary），双 true 异常配置用名字序收敛
    ///   3) 对端不在线 → 按 PreferPrimary 单机起
    /// </summary>
    private async Task NegotiateAsync(CancellationToken ct)
    {
        _peerAlive = false;
        // 启动协商的角色决出也计入归因（本机经协商成为主/备——区别于故障切换/人工指令）
        _lastFailoverReason = Ha.Core.Models.FailoverReason.StartupNegotiation;
        var lastPeerRole = NodeRole.Unknown;
        var sawPeer = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // 协商期心跳由通道专属发送线程承担（引擎角色在决出前为 Unknown，发送自然携带 Unknown，
            // 对端在协商窗内即可观测到「本机在线」——原实现心跳只在协商后发送导致互相盲等的缺陷已由
            // 「协商期发 Unknown 心跳」修复，线程化后该语义保持不变）
            lock (_stateLock)
            {
                if (_peerAlive && _peerLastSeenUtc > DateTime.UtcNow - TimeSpan.FromSeconds(3))
                {
                    sawPeer = true;
                    lastPeerRole = _lastPeerRole;
                    // 观察两个心跳周期再决策（角色字段需要新鲜样本，避免首包旧值）
                    if (DateTime.UtcNow - _peerFirstSeenUtc > TimeSpan.FromSeconds(2))
                    {
                        // 在任者判定：对端 Role=Primary 即让位（VipHeld 仅作旁证——
                        // VIP 绑定可能因网段/权限失败，不代表对端不是主；实测 TEST-NET 场景即如此）
                        if (lastPeerRole == NodeRole.Primary)
                        {
                            _ = BecomeStandbyAsync("启动协商：对端已是主节点（在任者优先），本机以备节点回归");
                            return;
                        }
                        var iAmPrimary = DecidePrimary(_cfg.Self.Name, _cfg.PreferPrimary, _cfg.Peer.Name);
                        _ = iAmPrimary ? BecomePrimaryAsync("启动协商：按优先级当选") : BecomeStandbyAsync("启动协商：对端优先");
                        return;
                    }
                }
            }
            await Task.Delay(500, ct);
        }
        if (sawPeer)
        {
            // 见过对端但样本不足——按最后已知对端角色保守决策。
            // 缺陷修复：原先要求 Role==Primary 且 VipHeld 同时成立——与上面充分样本路径「Role 单独判定、
            // VipHeld 仅旁证」的语义自相矛盾，对端「已升主但 VIP 绑定失败」时会被误判为可抢主
            if (lastPeerRole == NodeRole.Primary)
                _ = BecomeStandbyAsync("启动协商：对端为主（保守判定），本机待命");
            else if (_cfg.PreferPrimary)
                _ = BecomePrimaryAsync("启动协商：按优先级当选");
            else
                _ = BecomeStandbyAsync("启动协商：对端优先");
        }
        else if (_cfg.PreferPrimary)
            _ = BecomePrimaryAsync("对端不在线，单机模式成为主节点");
        else
            _ = BecomeStandbyAsync("对端不在线，按配置待命");
    }

    // ---------------- 角色迁移合法性表（pacemaker controld_matrix 对标）----------------

    // 行=from（Unknown/Primary/Standby），列=to。合法迁移：协商/接管/倒换/让位/降级的全部既有路径。
    // 对角线 true（BecomePrimary/BecomeStandby 幂等重入存在）；非法仅「迁往 Unknown」——角色只会
    // 在 Primary/Standby 间流转。表外迁移=代码缺陷：EnsureRoleTransition 记录 Error 后仍执行
    // （拒绝角色迁移会卡死集群，可用性优先）——表的目的是全部迁移路径可静态审计 + 回归测试锚点。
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

    // internal（非 private）：FailbackPolicyTests 直测本真实实现（经 InternalsVisibleTo）——
    // 此前测试侧用逐字复制的镜像，引擎改动时镜像会漂移成「测替身」；镜像已删除
    internal static bool DecidePrimary(string selfName, bool selfPrefer, string peerName)
    {
        // T4 矩阵修复（实测暴露：旧逻辑 name<peer || prefer 在「我名字小 + 对端 prefer」时两侧都返回
        // true=双主分歧）。语义：peerPrefer 取互斥假设（向导保证 prefer 互斥；心跳协议不携带对端
        // prefer，本函数无法判明「双方同答」的异常配置），互斥时 prefer=true 方胜。
        // 名字序兜底行仅在「显式传入与本机相同的 peer prefer」的调用形态下可达（当前无此调用方，
        // 本签名的 peerPrefer 恒为 !selfPrefer），保留作纯函数完备性。
        // 诚实边界：双 true 异常配置两侧都返回 true——由在任者优先 + 双主 Epoch 仲裁收敛
        // （见 ClusterEngineIntegrationTests 双主仲裁用例）；双 false 两侧都返回 false——无自动
        // 收敛层，依赖向导端互斥约束（FailbackPolicyTests 披露该边界）。
        var peerPrefer = !selfPrefer; // 互斥假设（向导保证）
        if (selfPrefer != peerPrefer) return selfPrefer;
        return string.Compare(selfName, peerName, StringComparison.Ordinal) < 0;
    }

    // ---------------- 角色切换 ----------------

    /// <summary>Provider 运行时是否已随角色构建（首启后台 Rebuild 中可能未完成）。</summary>
    private bool _providersBuilt;

    private void StartProvidersInBackground(NodeRole role, string context)
    {
        // P0 断链①修复：成为某角色后必须构建 Provider 运行时（否则同步任务永不启动）。
        // 后台执行：大库 InitialSync 可达小时级，绝不阻塞心跳循环（心跳停摆=对端误判死亡）。
        if (_providersBuilt)
        {
            // 角色未变时（如重复 BecomePrimary）不重复构建
            return;
        }
        _providersBuilt = true;
        _ = Task.Run(async () =>
        {
            try
            {
                _log.Info($"开始构建同步任务运行时（{context}）…");
                await _providerHost.RebuildAsync(_cfg, role, CancellationToken.None);
                _log.Info($"同步任务运行时构建完成（{context}）");
            }
            catch (Exception ex)
            {
                _log.Error($"同步任务构建失败（{context}）: {ex.Message}");
            }
        });
    }

    private async Task BecomePrimaryAsync(string reason)
    {
        NodeRole fromRole;
        lock (_stateLock) fromRole = _role; // 先取快照再校验（日志在锁外发，与 OnPeerHeartbeat 同惯例）
        EnsureRoleTransition(fromRole, NodeRole.Primary, reason);
        _epoch++;
        lock (_stateLock) _role = NodeRole.Primary;
        Ha.Core.Support.NodeStateStore.SetLastRole("Primary", _epoch); // 回归协商仲裁依据
        _log.Info($"◆ 成为主节点（{reason}）epoch={_epoch}");

        // 顺序（行业标准）：① VIP 先漂（客户端路径最先恢复）② Provider 升主（DB 可写）③ 受控服务拉起
        var err = await _vip!.BindAsync();
        if (err is not null)
        {
            // 缺陷修复（健康真实化）：VIP 绑定失败=本机无法对外服务，立即降级为 Degraded（日志+快照+心跳可见）
            _log.Error($"绑定 VIP 失败: {err}");
            lock (_stateLock) { _vipBindFailed = true; _health = NodeHealth.Degraded; }
        }
        else
        {
            lock (_stateLock) { _vipBindFailed = false; _vipHeldCache = true; } // 缓存更新（Snapshot 不再实时枚举网卡）
            _vip.BroadcastGratuitousArp(_cfg.Vip.GratuitousArpCount > 0 ? _cfg.Vip.GratuitousArpCount : 5);
        }
        await _providerHost.PromoteAllAsync();
        StartProvidersInBackground(NodeRole.Primary, reason);

        // 受控服务真启停（M3）：失败告警不回滚——可用性优先
        foreach (var svc in _cfg.GuardedServices)
        {
            var svcErr = await ServiceGuard.EnsureRunningAsync(svc);
            if (svcErr is not null) _log.Warn($"受控服务 [{svc}]: {svcErr}");
            else _log.Info($"受控服务 [{svc}] 已运行");
        }

        if (_onBecomePrimary is not null) await _onBecomePrimary(reason);
    }

    private async Task BecomeStandbyAsync(string reason)
    {
        NodeRole fromRole;
        lock (_stateLock) fromRole = _role;
        EnsureRoleTransition(fromRole, NodeRole.Standby, reason);
        _epoch++;
        lock (_stateLock) _role = NodeRole.Standby;
        Ha.Core.Support.NodeStateStore.SetLastRole("Standby", _epoch);
        _log.Info($"◇ 成为备节点（{reason}）epoch={_epoch}");

        // 顺序（M3）：① 逆序停业务服务（防降级中继续写本地库）② VIP 解绑 ③ Provider 降级
        for (var i = _cfg.GuardedServices.Count - 1; i >= 0; i--)
        {
            var svc = _cfg.GuardedServices[i];
            var svcErr = await ServiceGuard.EnsureStoppedAsync(svc);
            if (svcErr is not null) _log.Warn($"受控服务 [{svc}]: {svcErr}");
            else _log.Info($"受控服务 [{svc}] 已停止");
        }

        var err = await _vip!.UnbindAsync();
        if (err is not null) _log.Warn($"解绑 VIP: {err}");
        lock (_stateLock)
        {
            _vipHeldCache = false;           // 缓存更新（Snapshot 用）
            _vipBindFailed = false;          // 备节点不持有 VIP，「绑定失败」标记随之失效；健康交由周期评估重建
        }

        await _providerHost.DemoteAllAsync(_cfg.Peer.PeerAddress);
        StartProvidersInBackground(NodeRole.Standby, reason);
        if (_onBecomeStandby is not null) await _onBecomeStandby(reason);
        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.Demote,
            _cfg.Self.Name, RoleName(NodeRole.Standby), reason);
    }

    /// <summary>隔离解除的恢复动作（回绑 VIP + 拉起受控服务 + IsolationRecovery 钩子）。
    /// 两处调用：3b 防抖确认后 / 配置关闭与判死撤销的立即解除路径。</summary>
    private async Task RecoverFromIsolationAsync(string cause)
    {
        _log.Warn($"恢复受控服务并回绑 VIP（{cause}）");
        var bindErr = await _vip!.BindAsync();
        if (bindErr is not null) _log.Error($"隔离恢复回绑 VIP 失败: {bindErr}");
        else
        {
            _vip.BroadcastGratuitousArp(_cfg.Vip.GratuitousArpCount > 0 ? _cfg.Vip.GratuitousArpCount : 5);
            lock (_stateLock) _vipHeldCache = true;
        }
        foreach (var svc in _cfg.GuardedServices)
        {
            var svcErr = await ServiceGuard.EnsureRunningAsync(svc);
            if (svcErr is not null) _log.Warn($"受控服务 [{svc}]: {svcErr}");
        }
        lock (_stateLock) _health = NodeHealth.Online; // 交由周期健康评估后续校正
        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.IsolationRecovery,
            _cfg.Self.Name, RoleName(NodeRole.Primary), $"隔离解除（{cause}），已恢复服务并回绑 VIP");
    }

    private async Task DemoteSelfAsync(string reason)
    {
        if (_role != NodeRole.Primary) return;
        _log.Warn($"双主冲突仲裁: {reason}");
        _lastFailoverReason = Ha.Core.Models.FailoverReason.DualPrimaryResolution;
        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.DualPrimaryLose,
            _cfg.Self.Name, RoleName(NodeRole.Primary), reason);
        await BecomeStandbyAsync(reason);
    }

    /// <summary>让位切换（网卡故障 / 应用反复故障共用）：置归因与 30s 双备收敛抑制窗（优先对端接管）、
    /// 阻断自动回切（防 Failback=Auto 把主角色切回故障主机形成振荡；手动倒换不受限），
    /// 然后停受控服务/解绑 VIP/降备（BecomeStandbyAsync 全套）。</summary>
    private async Task RelinquishPrimaryAsync(string reason, Ha.Core.Models.FailoverReason reasonKind)
    {
        _log.Error($"{reason}：释放 VIP 并让位，等待对端接管");
        _lastFailoverReason = reasonKind;
        _relinquishUntilUtc = DateTime.UtcNow.AddSeconds(30);
        _relinquishActive = true;
        await BecomeStandbyAsync(reason);
    }

    /// <summary>接管被数据副本守卫阻断后的重试节流：30s 后再试，30s 限频记一次 Error（不刷屏）。</summary>
    private void DeferTakeoverRetry(DateTime nowUtc, string reason)
    {
        _nextTakeoverAttemptUtc = nowUtc.AddSeconds(30);
        if (nowUtc - _lastTakeoverBlockedLogUtc >= TimeSpan.FromSeconds(30))
        {
            _lastTakeoverBlockedLogUtc = nowUtc;
            _log.Error($"自动接管暂缓（30s 后重检）: {reason}");
        }
    }

    /// <summary>
    /// 执行接管（升主）。返回 null=已完成；否则=阻断原因（未升主，角色保持 Standby）。
    /// 数据副本守卫（bench run10/11 实测缺陷修复）：requireReplicaReady=true 时，任一任务的本侧
    /// 副本未就绪（从未种子/重种子中/翻转后未重新挂载）则拒绝升主——空库或陈旧库对外服务是
    /// 数据丢失级风险，与脑裂同属「宁可暂不接管」的行业共识。人工「强制接管」传 false 越过守卫
    /// （操作者自担数据面风险，此时PromoteAsync 自身仍会因库不可写而失败兜底）。
    /// 数据新鲜度门控（patroni maximum_lag_on_failover 对标）：requireReplicaReady 且配置了
    /// MaxReplicaLagSec&gt;0 时，任一任务滞后超阈值/明确陈旧则同样阻断（与副本守卫同路径同语义）；
    /// 检测不可用按可用性优先放行并限频告警（三条件仲裁已独立保证无脑裂，本门控只管新鲜度）。
    /// 追平再切（patroni graceful demote 对标）：requireCaughtUp=true（计划内切换：协调倒换/回切/
    /// 手动接管协调路径）时，WaitForCatchUpOnFailover 任务未追平则取消升主并返回错误——命令方
    /// 收到错误即取消自身降级，服务连续且 RPO=0；故障接管路径（默认 false）追平尽力而为。
    /// </summary>
    private async Task<string?> TakeoverAsync(string reason, bool requireReplicaReady = true,
        Ha.Core.Models.FailoverReason reasonKind = Ha.Core.Models.FailoverReason.None,
        bool requireCaughtUp = false)
    {
        if (reasonKind != Ha.Core.Models.FailoverReason.None) _lastFailoverReason = reasonKind;
        // 等待 Provider 运行时构建完成（备侧首启在后台构建中；≤10s 超时继续，可用性优先）。
        // 守卫放在等待之后：备侧运行时（各 Provider 的就绪信号载体）在 Rebuild 里创建。
        if (!_providerHost.IsBuilt)
        {
            _log.Info("等待同步任务就绪（最多 10s）…");
            var built = await _providerHost.WaitBuiltAsync(TimeSpan.FromSeconds(10));
            if (!built) _log.Warn("同步任务未就绪即接管（可用性优先，同步将在接管后继续追赶）");
        }

        if (requireReplicaReady)
        {
            var unready = _providerHost.ReplicaUnready();
            if (unready.Count > 0)
            {
                var detail = string.Join("；", unready.Select(u => $"[{u.JobName}] {u.Reason}"));
                _log.Error($"接管被阻断：本机数据副本未就绪——{detail}。"
                    + "此刻升主将以空库/陈旧数据对外服务（数据丢失风险），已保持备节点等待同步完成；"
                    + "确认要冒险切换请使用「强制接管」");
                lock (_stateLock)
                    _lastFailoverInfo = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 接管被阻断：数据副本未就绪（{unready.Count} 个任务），保持备节点";
                return $"数据副本未就绪——{detail}";
            }

            var lagErr = CheckReplicaLagGate();
            if (lagErr is not null)
            {
                _log.Error($"接管被阻断：数据副本滞后超限——{lagErr}。已保持备节点（副本追平后自动重试）；"
                    + "确认要冒险切换请使用「强制接管」");
                lock (_stateLock)
                    _lastFailoverInfo = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 接管被阻断：副本滞后超限，保持备节点";
                return $"数据副本滞后超限——{lagErr}";
            }
        }

        _log.Warn($"▶ 故障切换开始: {reason}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var notCaughtUp = await _providerHost.CatchUpAllAsync(TimeSpan.FromSeconds(30));
        if (requireCaughtUp && notCaughtUp.Count > 0)
        {
            var detail = string.Join("、", notCaughtUp);
            _log.Error($"升主已取消：以下任务未能在预算内追平（{detail}）——计划内切换坚持 RPO=0，"
                + "命令方将取消降级保持服务连续；稍后重试或检查任务同步状态");
            return $"数据未能追平（{detail}），已取消升主";
        }
        await BecomePrimaryAsync(reason);

        sw.Stop();
        _lastFailoverInfo = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {reason}（耗时 {sw.ElapsedMilliseconds}ms）";
        _log.Info($"▶ 故障切换完成，总耗时 {sw.ElapsedMilliseconds}ms");
        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.Takeover,
            _cfg.Self.Name, RoleName(NodeRole.Primary), reason);
        return null;
    }

    /// <summary>
    /// 数据新鲜度门控判定（Heartbeat.MaxReplicaLagSec&gt;0 时启用）：聚合各任务滞后状态，
    /// 返回 null=放行；否则=阻断原因（超阈值/明确陈旧/检测异常）。「检测不可用」（主死前未送达量
    /// 任何方案不可知）放行但 60s 限频告警留痕。
    /// </summary>
    private string? CheckReplicaLagGate()
    {
        var maxLagSec = _cfg.Heartbeat.MaxReplicaLagSec;
        if (maxLagSec <= 0) return null;
        var maxLag = TimeSpan.FromSeconds(maxLagSec);
        var blocked = new List<string>();
        var hasUnknown = false;
        foreach (var s in _providerHost.GetReplicaLags())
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
        return blocked.Count > 0 ? string.Join("；", blocked) : null;
    }

    /// <summary>人工手动倒换（GUI 触发）：协调式——先命令对端升主，成功后本机降级。
    /// 这是行业标准做法：避免两边同时无主或同时抢主。
    /// 审计缺陷 C7 闭环：降级前必须亲自观测到对端「Primary 且 epoch 严格高于本机发起时刻」的心跳——
    /// 对端升主侧虽有 epoch 对齐（AcceptPeerDirectedTakeoverAsync），但其对齐样本可能落后一个心跳
    /// 间隔（本机刚发生过角色变更时尤甚）；若本机按命令确认盲降级，对端可能已被双主仲裁打回备机
    /// → 双备死锁。带确认的降级保证任何对齐偏差下终态恒为一主一备。
    /// 回切偏差校验：force=false 时，被动侧（对端）存在
    /// 本机（权威侧）没有的多余/更新文件超过 Failback.DeviationFiles 阈值 → 拒绝倒换并给出差异样本
    /// （倒换会让对端的旧写入升正、本机在任期间的写入被覆盖）；force=true（CLI --force）越过校验。</summary>
    public async Task<string?> ManualFailoverAsync(bool force = false)
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role != NodeRole.Primary) return "本机不是主节点，无需倒换";
        }

        if (!force && _cfg.Failback.VerifyBeforeSwitch)
        {
            var dvErr = await CheckSwitchDivergenceAsync("手动倒换");
            if (dvErr is not null) return dvErr;
        }

        // 对端命令通道由 Program.cs 注入（TransferClient.PeerTakeoverAsync）
        var peerCmd = _peerTakeover;
        if (peerCmd is not null)
        {
            _log.Info("手动倒换：命令对端升主…");
            // 命令预算（缺陷修复 C5）：对端 TakeoverAsync 内部含 WaitBuilt 10s + CatchUp 30s 两段
            // 预算，15s 会在慢但正常的追平上把 HttpClient 等到超时——本机误报「对端升主失败」而
            // 对端实际仍在后台完成升主。60s = 内部预算之和 + 升主余量；外层 GUI/CLI 管道预算
            //（GuiServices.FailoverTimeoutMs / CLI DoFailover）须 ≥ 本值 + 观测窗口 + 本机降级耗时
            var err = await peerCmd(_cfg.Peer.PeerAddress, 60_000);
            if (err is not null)
            {
                _log.Warn($"对端升主失败: {err}，取消本机降级（保持服务连续）");
                return $"对端升主失败: {err}";
            }

            // 等待对端升主的可观测证据：角色=Primary 且 epoch 严格高于本机发起时刻的 epoch。
            // 预算 = 3 个心跳周期 + 2s（命令返回时对端 epoch 已定型，最多再等一个心跳周期即可
            // 观测到；下限 5s 防心跳间隔配置过小）。
            long epochAtCommand;
            lock (_stateLock) epochAtCommand = _epoch;
            var waitDeadline = DateTime.UtcNow
                + TimeSpan.FromMilliseconds(Math.Max(5_000, _cfg.Heartbeat.IntervalMs * 3 + 2_000));
            var peerPrimaryObserved = false;
            while (DateTime.UtcNow < waitDeadline)
            {
                lock (_stateLock)
                {
                    if (_lastPeerRole == NodeRole.Primary && _lastPeerEpoch > epochAtCommand)
                    {
                        peerPrimaryObserved = true;
                        break;
                    }
                }
                await Task.Delay(200);
            }
            if (!peerPrimaryObserved)
            {
                lock (_stateLock)
                {
                    if (_role == NodeRole.Standby) return null; // 双主仲裁已先行让位（名字序平局），终态正确
                }
                _log.Warn("手动倒换：未观测到对端更高 epoch 的主节点心跳，取消本机降级（保持服务连续，可稍后重试）");
                return "对端升主确认超时（未观测到更高 epoch 的主节点心跳），已取消本机降级；请检查心跳链路后重试";
            }
            _log.Info("对端已确认升主（epoch 优势已验证），本机开始降级");
            _lastFailoverReason = Ha.Core.Models.FailoverReason.ManualCommand;
            await BecomeStandbyAsync("手动倒换（对端已升主）");
            return null;
        }

        _log.Warn("对端命令通道不可用，走非协调降级");
        _lastFailoverReason = Ha.Core.Models.FailoverReason.ManualCommand;
        await BecomeStandbyAsync("手动倒换（非协调）");
        return null;
    }

    /// <summary>
    /// 回切/倒换偏差校验：
    /// 逐任务询问 Provider 被动侧相对权威侧的多余/更新文件；任一任务超过 Failback.DeviationFiles
    /// 阈值（默认 0=零容忍）或检测不可用（null=对端扫描失败等）→ 返回中文阻断原因（含差异样本前 5 条）。
    /// 返回 null=校验通过可切换。只读操作，不写状态、不动数据。
    /// </summary>
    private async Task<string?> CheckSwitchDivergenceAsync(string actionName)
    {
        try
        {
            var report = await _providerHost.GetSwitchDivergenceAsync();
            if (report.Count == 0) return null;
            var threshold = _cfg.Failback.DeviationFiles;
            var samples = new List<string>();
            var total = 0;
            var unknown = false;
            foreach (var (jobName, files) in report)
            {
                if (files is null)
                {
                    unknown = true;
                    samples.Add($"[{jobName}] 检测不可用（对端扫描失败或任务未运行）");
                    continue;
                }
                total += files.Count;
                if (files.Count > 0)
                    samples.Add($"[{jobName}] {files.Count} 个: {string.Join("、", files.Take(3))}{(files.Count > 3 ? " 等" : "")}");
            }
            if (unknown)
                return $"{actionName}前偏差检测不可用（{string.Join("；", samples)}）——按「宁可不切也不赌数据」阻断，请检查对端状态后重试";
            if (total > threshold)
                return $"被动侧存在偏差——{total} 个多余/更新文件（阈值 {threshold}）: {string.Join("；", samples)}。"
                    + "倒换会让这些旧写入升正、覆盖本机在任期间的写入——请先人工对齐（删除被动侧多余文件或确认以被动侧为准后用 --force 强制倒换）";
            return null;
        }
        catch (Exception ex)
        {
            return $"{actionName}前偏差检测异常: {ex.Message}（保守阻断）";
        }
    }

    /// <summary>
    /// 自动回切的执行体（备侧发起的协调倒换）。缺陷修复（blocker）：原实现直接调 ManualFailoverAsync，
    /// 而该方法要求「调用方是 Primary」，备机调用必被拒 → 门控满足后永远空转死循环。
    /// 正确语义等价于让对端（现主）执行它的 ManualFailoverAsync：新主先升、旧主确认后降级。
    /// 对端方法无法跨进程直调，用既有对端指令组合出同等语义（TransferChannel.cs 不在改动范围，故复用
    /// POST /peer/demote——其服务端处理已存在：TransferServer → Program.cs onPeerDemote → AcceptPeerDirectedDemoteAsync）：
    ///   ① 本机升主，并把 epoch 抬到不低于对端最新已知值（升主会再 +1 → 严格高于）。升主成功到对端降级
    ///      之间存在短暂双主重叠（与 ManualFailoverAsync 相同的行业惯例），epoch 必胜保证重叠窗口内的
    ///      双主仲裁确定性收敛于本机（而不是被对端打回备机、甚至双双降级）；
    ///   ② 命令对端降级；若指令送达失败（网络抖动），① 的 epoch 优势会让对端收到本机心跳后自行仲裁降级，
    ///      最终收敛不变。
    /// 调用方（EngineLoop 第 6 步）另有 30s 防抖，本方法不做时间维度的重复保护。
    /// </summary>
    /// <summary>
    /// 人工选择数据源：脑裂残留/数据分叉后，
    /// 管理员裁决**本机**数据为权威端。语义：本机成为主节点 + 全部任务标记未初始化 → reconcile
    /// 全量重推覆盖对端（对端数据被本机数据覆盖，成为热备，本机成为新的活动主机）。
    /// 安全闸门：对端心跳必须离线——对端在线时强改权威端会双主竞写；在线场景请用手动倒换。
    /// 返回 null=已执行（覆盖经 reconcile 后台进行，进度见事件日志与任务状态）。
    /// </summary>
    public async Task<string?> ElectSourceAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_peerAlive)
                return "对端心跳仍在线——选择数据源要求对端先停机/下线（在线强改权威端会双主竞写；在线切换请用手动倒换）";
        }
        if (_role != NodeRole.Primary)
        {
            // 越过仲裁的接管：操作者已人工裁决本机为权威
            var takeoverErr = await TakeoverAsync("人工选择数据源：本机数据为权威端", requireReplicaReady: false,
                reasonKind: Ha.Core.Models.FailoverReason.ForceCommand);
            if (takeoverErr is not null) return takeoverErr;
        }
        var enabledJobs = _cfg.SyncJobs.Where(j => j.Enabled).ToList();
        foreach (var job in enabledJobs)
            Ha.Core.Support.NodeStateStore.SetInitialSyncDone(job.Id, false, "elect-source");
        try
        {
            // 立即触发一次 reconcile（不等 60s 周期）：全量重推马上开始，覆盖进度可即时观测
            await _providerHost.ReconcileAsync(_cfg, NodeRole.Primary);
        }
        catch (Exception ex)
        {
            _log.Warn($"选择数据源：立即重推未启动（{ex.Message}）——下一 reconcile 周期（≤60s）自动重试");
        }
        _lastFailoverInfo = $"人工选择数据源：本机为权威端，{enabledJobs.Count} 个任务将全量覆盖对端";
        _log.Warn($"人工选择数据源：本机数据为权威端，{enabledJobs.Count} 个同步任务将全量重推覆盖对端（操作者裁决，对端数据将被覆盖）");
        return null;
    }

    /// <summary>
    /// 单任务手动完全镜像（即数据重同步）：置该任务 InitialSyncDone=false 后
    /// 立即 reconcile 全量重推（对端该任务数据被覆盖）。仅主节点可发起——种子推送只能由权威端执行
    /// （备机执行=以陈旧数据覆盖权威端，数据丢失级风险）。
    /// 返回 null=已启动（进度经事件日志与任务状态观测）。
    /// </summary>
    public async Task<string?> ResyncJobAsync(string jobId)
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role != NodeRole.Primary) return "仅主节点可执行完全镜像（备机数据将被权威端覆盖；备机侧请使用「切换/接管」）";
        }
        var job = _cfg.SyncJobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) return $"任务不存在: {jobId}";
        Ha.Core.Support.NodeStateStore.SetInitialSyncDone(jobId, false, "manual-resync");
        _log.Warn($"完全镜像：任务 [{job.Name}] 已置为待重同步，立即全量推送（对端该任务数据将被覆盖）");
        try
        {
            await _providerHost.ReconcileAsync(_cfg, NodeRole.Primary);
        }
        catch (Exception ex)
        {
            _log.Warn($"完全镜像启动未完成: {ex.Message}——下一 reconcile 周期（≤60s）自动重试");
        }
        return null;
    }

    /// <summary>单任务手动校验：差异比对/水位检查委托 ProviderHost，结果经事件日志透出。</summary>
    public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct) =>
        _providerHost.VerifyJobAsync(jobId, ct);

    /// <summary>
    /// 备机侧手动接管（备机操作者主动把活动服务抢到本机）。
    /// 与 takeover（强制启动=绕过仲裁与副本守卫）的区别：本方法是协调式——对端在线时先命令对端
    /// 降级（停受控服务/解绑 VIP），观测到对端 Standby 心跳（epoch 抬升=真实发生了角色变更）后
    /// 再带数据副本守卫接管；对端离线时直接带守卫接管（对端不在线无竞写面，仲裁前提由操作者指令替代，
    /// 副本未就绪守卫仍然生效）。返回 null=接管已执行。
    /// </summary>
    public async Task<string?> ManualTakeoverAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role == NodeRole.Primary) return "本机已是主节点，无需接管";
        }
        var peerDemote = _peerDemote;
        if (peerDemote is not null && _peerAlive)
        {
            // 对端在线：协调式。epoch 基准取「对端最后观测 epoch」（对端计数器与本机独立，
            // 与本机 epoch 比较无意义）；对端降级会自增其 epoch，观测到「Standby 且 epoch 严格
            // 抬升」即降级完成的可信证据（镜像 ManualFailoverAsync 的确认观测模式）
            long peerEpochAtCommand;
            lock (_stateLock) peerEpochAtCommand = _lastPeerEpoch;
            _log.Info("手动接管：命令对端降级（停受控服务并让出 VIP）…");
            var err = await peerDemote(_cfg.Peer.PeerAddress, 60_000);
            if (err is not null)
                _log.Warn($"手动接管：对端降级指令未确认（{err}），按观测窗口等待对端 Standby 心跳（epoch 仲裁兜底）");
            var waitDeadline = DateTime.UtcNow
                + TimeSpan.FromMilliseconds(Math.Max(10_000, _cfg.Heartbeat.IntervalMs * 5 + 2_000));
            var peerStandbyObserved = false;
            while (DateTime.UtcNow < waitDeadline)
            {
                lock (_stateLock)
                {
                    if (_lastPeerRole == NodeRole.Standby && _lastPeerEpoch > peerEpochAtCommand)
                    {
                        peerStandbyObserved = true;
                        break;
                    }
                }
                await Task.Delay(200);
            }
            if (!peerStandbyObserved)
            {
                lock (_stateLock)
                {
                    // 对端仍发 Primary 心跳=降级未发生（拒绝继续，防双主竞写）；已 Standby 但样本
                    // 未达「epoch 抬升」判据（如双备收敛场景本就无角色变更）则继续接管
                    if (_lastPeerRole == NodeRole.Primary)
                        return "未观测到对端降级完成（对端仍为主节点心跳）——已取消接管，请检查对端状态后重试";
                }
            }
            // 协调路径坚持追平再切：对端已降级、无竞写面，追平失败取消接管（RPO=0 优先）
            return await TakeoverAsync("备机手动接管（对端已降级）",
                reasonKind: Ha.Core.Models.FailoverReason.ManualCommand, requireCaughtUp: true);
        }
        return await TakeoverAsync("备机手动接管（对端离线）",
            reasonKind: Ha.Core.Models.FailoverReason.ManualCommand);
    }

    private async Task<string?> CoordinatedFailbackAsync()
    {
        var peerDemote = _peerDemote;
        if (peerDemote is null) return "对端命令通道不可用（未注入 peerDemote），无法协调倒换";

        lock (_stateLock)
        {
            if (_epoch <= _lastPeerEpoch) _epoch = _lastPeerEpoch; // BecomePrimaryAsync 随后 +1 → 严格高于对端
        }
        var takeoverErr = await TakeoverAsync("自动回切：原主已恢复且数据追平，协调倒换回原主",
            reasonKind: Ha.Core.Models.FailoverReason.AutoFailback, requireCaughtUp: true);
        if (takeoverErr is not null) return $"自动回切被阻断: {takeoverErr}";
        _log.Info("自动回切：本机已升主，命令对端降级（对端协调倒换确认阶段）");
        // 60s 与手动倒换的 peerTakeover 同口径：对端 BecomeStandby 逐个停受控服务（每个 ≤30s 超时），
        // 15s 在多服务/慢停场景会误判「未确认」——虽有 epoch 仲裁兜底收敛，确认路径更优
        var err = await peerDemote(_cfg.Peer.PeerAddress, 60_000);
        if (err is not null)
            _log.Warn($"自动回切：对端降级指令未确认（{err}），依赖双主仲裁（本机 epoch 更高）等对端自行降级");
        _hooks?.Fire(_cfg.EventHooks, Ha.Core.Support.EventTriggers.Failback,
            _cfg.Self.Name, RoleName(NodeRole.Primary), "自动回切完成（协调倒换回原主）");
        return err;
    }

    /// <summary>强制本机升主（人工兜底 op=takeover；绕过仲裁——操作者需自行确认对端已停，防脑裂责任在操作者）。
    /// 同样越过数据副本守卫（强制接管=操作者明示承担数据面风险），但未就绪任务逐条告警留痕。</summary>
    public async Task<string?> ForceTakeoverAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role == NodeRole.Primary) return null; // 已是主，幂等
        }
        if (_peerAlive) return "对端心跳仍在线——为防脑裂拒绝强制接管（请先停止对端 HotHA 服务，或使用手动倒换）";
        var unready = _providerHost.ReplicaUnready();
        if (unready.Count > 0)
            _log.Warn($"强制接管越过数据副本守卫，以下任务的本侧副本未就绪（升主后可能是空库/陈旧数据）: "
                + string.Join("；", unready.Select(u => $"[{u.JobName}] {u.Reason}")));
        await TakeoverAsync("人工强制接管（操作者已确认对端停机）", requireReplicaReady: false,
            reasonKind: Ha.Core.Models.FailoverReason.ForceCommand);
        return null;
    }

    /// <summary>对端协调倒换时被叫起来升主（本机当前是备）。</summary>
    public async Task<string?> AcceptPeerDirectedTakeoverAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role == NodeRole.Primary) return null; // 已是主，幂等成功
            // 审计缺陷 C7（epoch 对齐）：本地 epoch 只基于自身历史递增，可能不高于在任主（命令方）
            // ——本机曾长期当主后让位、对端多次接管的场景。不对齐时升主后 epoch ≤ 对端，
            // 双主仲裁会把刚被命令升主的本机立刻打回备机，而命令方已在确认后降级 → 双备死锁。
            // 对齐到「不低于对端最后观测 epoch」再 +1：过渡窗口内任何双主仲裁都与协调意图一致
            if (_epoch <= _lastPeerEpoch) _epoch = _lastPeerEpoch;
        }
        // 数据副本守卫对协调倒换同样生效：命令方收到错误后取消自身降级、保持服务连续
        //（手动倒换到空库与自动接管到空库是同一种数据丢失，只是触发者不同）。
        // 计划内切换坚持追平再切（requireCaughtUp）：未追平则取消升主并回报错误——
        // 命令方（在任主）取消降级，服务连续且 RPO=0（patroni graceful demote 对标）
        return await TakeoverAsync("对端协调倒换指令",
            reasonKind: Ha.Core.Models.FailoverReason.PeerDirected, requireCaughtUp: true);
    }

    /// <summary>被对端要求降级（双主收敛场景兜底）。</summary>
    public async Task<string?> AcceptPeerDirectedDemoteAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role != NodeRole.Primary) return null;
        }
        _lastFailoverReason = Ha.Core.Models.FailoverReason.PeerDirected;
        await BecomeStandbyAsync("对端指令降级");
        return null;
    }

    /// <summary>探活（见证/对端可达性判定）：WitnessProbeMode=Tcp 时走 TCP 连接探测
    /// （06 兼容矩阵行动项：禁 ICMP 的虚拟化/云环境；ConnectionRefused 也算可达——RST 应答
    /// 即证明路由与主机存活）；默认 Icmp。isWitness 决定 TCP 模式端口（见证=WitnessTcpPort，
    /// 对端=PeerTransferPort ?? TransferPort——对端 Agent 监听本集群传输端口，存活则连接建立
    /// 或被拒，主机不响应才超时。P0 修复前对端误用 WitnessTcpPort，探的是见证端口而非对端）。</summary>
    private async Task<bool> PingOnceAsync(string? ip, bool isWitness = true)
    {
        if (string.IsNullOrEmpty(ip)) return false;
        // 可测性注入点（审计缺陷 C9 测试）：见证/对端 IP 的可达性判定可被替换——
        // 单机双进程拓扑里 127.0.0.1 恒可达，无法复现「对端 IP 不通 + 见证可达」的接管前提
        if (_pingOverride is not null) return await _pingOverride(ip);
        var timeout = _cfg.Heartbeat.ProbeTimeoutMs > 0 ? _cfg.Heartbeat.ProbeTimeoutMs : 2000;
        try
        {
            if (string.Equals(_cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase))
            {
                var port = isWitness ? _cfg.Heartbeat.WitnessTcpPort : (_cfg.PeerTransferPort ?? _cfg.TransferPort);
                if (_probeOverride is not null) return await _probeOverride(ip, port, isWitness);
                return await TcpProbeAsync(ip, port, timeout);
            }
            // ICMP 超时（Hyper-V 矩阵实测：1s 在虚拟化软中断窗口下偶发超时误判，见证/对端探针都受累）
            var reply = await _ping.SendPingAsync(ip, timeout);
            return reply.Status == System.Net.NetworkInformation.IPStatus.Success;
        }
        catch { return false; }
    }

    /// <summary>TCP 探活（禁 ICMP 环境替代）：SYN 超时=不可达；连接建立或被 RST 拒绝（主机应答）=可达。
    /// net4x 无 ConnectAsync(CancellationToken)，用 Task.WhenAny 实现超时；TcpClient 主动 Dispose 中断在途连接。</summary>
    private static async Task<bool> TcpProbeAsync(string ip, int port, int timeoutMs)
    {
        var client = new System.Net.Sockets.TcpClient();
        try
        {
            var connect = client.ConnectAsync(ip, port);
            var done = await Task.WhenAny(connect, Task.Delay(timeoutMs));
            if (done != connect) return false; // 超时（无 SYN-ACK 也无 RST）= 路由不通或主机不响应
            await connect; // 已完成：成功抛出=失败细分，正常完成即 Connected
            return client.Connected;
        }
        catch (System.Net.Sockets.SocketException sx)
        {
            // ConnectionRefused：主机明确回了 RST——路由与主机存活，仅端口无监听。这是 TCP 见证
            // 探活的核心语义（网关/三层设备通常不开 80，但拒绝应答本身就是「活着」的证据）
            return sx.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused;
        }
        catch { return false; }
        finally { client.Dispose(); }
    }

    /// <summary>测试注入点（见 PingOnceAsync）；生产路径恒为 null。语义：入参 ip → 是否可达。</summary>
    internal Func<string, Task<bool>>? PingOverride
    {
        get => _pingOverride;
        set => _pingOverride = value;
    }

    private Func<string, Task<bool>>? _pingOverride;

    /// <summary>TCP 探活专用注入点（仅 WitnessProbeMode=Tcp 分支生效；生产恒 null）：
    /// (ip, port, isWitness) → 是否可达。与 PingOverride 互不干扰——后者按 IP 短路全部探测
    /// （含 ICMP），本注入点额外暴露端口选择结果，供测试断言「对端探测用传输端口而非见证端口」。</summary>
    internal Func<string, int, bool, Task<bool>>? ProbeOverride
    {
        get => _probeOverride;
        set => _probeOverride = value;
    }

    private Func<string, int, bool, Task<bool>>? _probeOverride;

    /// <summary>网卡故障探测注入点（仅 Primary 网卡检测路径生效；生产恒 null）：
    /// () → 故障描述（null=健康）。测试专用——单测环境无法真实弄 down 网卡，
    /// 迁移/让位决策链须靠注入驱动验证。</summary>
    internal Func<string?>? NicErrorProbeOverride
    {
        get => _nicErrorProbeOverride;
        set => _nicErrorProbeOverride = value;
    }

    private static string RoleName(NodeRole r) => r switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => "未决"
    };

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _ping.Dispose();
        _vip?.Dispose();
        _vip = null;
    }
}
