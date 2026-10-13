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

    private HeartbeatChannel? _hb;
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
    private readonly System.Net.NetworkInformation.Ping _ping = new();
    private bool _running;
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
    // 对端心跳观测（缺陷修复）：最近 Seq / 最近 epoch；丢包滚动窗口（最近 100 包，每包记录间隙丢包数）
    private long _lastPeerSeq = -1; // -1=尚无样本
    private long _lastPeerEpoch;
    private readonly Queue<long> _peerLossWindow = new();
    private double _peerPacketLoss = -1; // -1=未知（尚无统计样本），Snapshot 原样透出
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
    public async Task PauseSyncAsync()
    {
        await _providerHost.PauseAllAsync();
        _log.Warn("‖ 同步任务已暂停（文件变更仍在记录，恢复后统一补同步）");
    }

    /// <summary>恢复同步任务（按当前角色重启）。</summary>
    public async Task ResumeSyncAsync()
    {
        NodeRole role;
        lock (_stateLock) role = _role;
        await _providerHost.ResumeAllAsync(role);
        _log.Info($"▶ 同步任务已恢复（角色 {RoleName(role)}）");
    }

    public ClusterEngine(ClusterConfig cfg, RingEventLog log, ISyncProviderHost providerHost,
        Func<string, Task>? onBecomePrimary = null, Func<string, Task>? onBecomeStandby = null,
        Func<string, int, Task<string?>>? peerTakeover = null,
        Func<string, int, Task<string?>>? peerDemote = null)
    {
        _cfg = cfg;
        _log = log;
        _providerHost = providerHost;
        _onBecomePrimary = onBecomePrimary;
        _onBecomeStandby = onBecomeStandby;
        _peerTakeover = peerTakeover;
        _peerDemote = peerDemote;
        _vip = new VipManager(cfg.Vip.Ip, cfg.Vip.PrefixLength, cfg.Vip.AdapterName, s => _log.Info(s));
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
                    : _role == NodeRole.Primary ? "Primary"
                    : _role == NodeRole.Standby ? "Standby" : "Negotiating",
                Jobs = _providerHost.GetAllStatuses(),
                LastFailoverInfo = _lastFailoverInfo,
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
        _engineStartUtc = DateTime.UtcNow;

        var listenAddr = string.IsNullOrEmpty(_cfg.Self.LocalAddress) ? "*" : _cfg.Self.LocalAddress;
        // 心跳报文 HMAC（缺陷修复）：密钥与传输层同源（NodeStateStore 统一解析 Token）。
        // 审计缺陷 C2 修复：expectedPeerAddress 启用来源白名单——内网第三机无法伪造对端心跳
        // 抑制接管或迫使在任主让位；HMAC 拒收无校验码报文（V1 无旧版对端，不存在兼容负担）
        var (hbToken, _) = Ha.Core.Support.NodeStateStore.GetOrCreateToken();
        _hb = new HeartbeatChannel(_cfg.Self.Name, listenAddr, _cfg.Heartbeat.Port, hbToken,
            msg => _log.Debug(msg), _cfg.Peer.PeerAddress);
        _hb.OnHeartbeat += OnPeerHeartbeat;

        _log.Info($"引擎启动：本机 {_cfg.Self.Name}，对端 {_cfg.Peer.Name} ({_cfg.Peer.PeerAddress})，VIP {_cfg.Vip.Ip}/{_cfg.Vip.PrefixLength}");
        _loop = Task.Run(() => EngineLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        lock (_stateLock) _running = false;
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop; } catch { /* 停止路径 */ } }
        if (_hb is not null)
        {
            _hb.OnHeartbeat -= OnPeerHeartbeat;
            await _hb.DisposeAsync();
        }
        _hb = null;
        // P1 修复：停引擎必须停 Provider（否则 Watcher/监控循环残留占用资源、甚至继续推送文件）
        try { await _providerHost.StopAllAsync(); }
        catch (Exception ex) { _log.Warn($"停止同步任务异常: {ex.Message}"); }
        _providersBuilt = false;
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
            _peerAlive = true;

            // 缺陷修复（丢包统计）：与上次收到 Seq 比对，间隙-1 即丢包数；滚动窗口（最近 100 包）算丢包率。
            // 对端 Seq 回退视为对端重启（序号从 1 重新计数），窗口作废重建，避免负间隙污染统计。
            if (_lastPeerSeq >= 0)
            {
                if (msg.Seq > _lastPeerSeq + 1) _peerLossWindow.Enqueue(msg.Seq - _lastPeerSeq - 1);
                else if (msg.Seq == _lastPeerSeq + 1) _peerLossWindow.Enqueue(0);
                else _peerLossWindow.Clear();
            }
            _lastPeerSeq = msg.Seq;
            while (_peerLossWindow.Count > 100) _peerLossWindow.Dequeue();
            if (_peerLossWindow.Count > 0)
            {
                long lost = 0;
                foreach (var l in _peerLossWindow) lost += l;
                _peerPacketLoss = (double)lost / (lost + _peerLossWindow.Count);
                if (_peerPacketLoss > 0.20 && DateTime.UtcNow - _lastPktLossWarnUtc >= TimeSpan.FromSeconds(60))
                {
                    _lastPktLossWarnUtc = DateTime.UtcNow;
                    warnLoss = true;
                    lossForLog = _peerPacketLoss;
                    windowForLog = _peerLossWindow.Count;
                }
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

        var lastHbSend = DateTime.MinValue;
        var lastWitnessCheck = DateTime.MinValue;
        var lastStatusLog = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;

                // 1) 发心跳（health 用周期自评估的真实值——缺陷修复：原硬编码 0/Online）
                if ((now - lastHbSend).TotalMilliseconds >= _cfg.Heartbeat.IntervalMs)
                {
                    lastHbSend = now;
                    bool vipHeld = _vip?.IsHeld() ?? false;
                    NodeRole roleHb; NodeHealth healthHb; long epochHb;
                    lock (_stateLock) { roleHb = _role; healthHb = _health; epochHb = _epoch; }
                    if (_hb is not null)
                        await _hb.SendAsync(_cfg.Peer.PeerAddress, (int)roleHb, (int)healthHb, vipHeld, epochHb, _cfg.Heartbeat.PeerPort);
                }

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
                        _peerAlive = true; // 心跳恢复
                }

                // 3) 见证检查（备机且对端判定死亡时，每 2s 一次）
                if (_role == NodeRole.Standby && peerDead && _cfg.Heartbeat.WitnessAddress is not null
                    && (now - lastWitnessCheck).TotalMilliseconds >= 2000)
                {
                    lastWitnessCheck = now;
                    var ok = await PingOnceAsync(_cfg.Heartbeat.WitnessAddress);
                    _witnessReachable = ok;
                    if (ok) _witnessOkCount++; else _witnessOkCount = 0;
                }

                // 4) 备机接管决策（维护模式下暂停自动接管——业务计划内停机不许备机抢班）
                if (_role == NodeRole.Standby && peerDead && now >= _maintenanceUntil)
                {
                    if (_cfg.Heartbeat.FailOnHeartbeatOnly)
                    {
                        await TakeoverAsync("对端心跳超时（心跳超时即切换模式）");
                    }
                    else if (_cfg.Heartbeat.WitnessAddress is null)
                    {
                        var peerPingNoWitness = await PingOnceAsync(_cfg.Peer.PeerAddress);
                        if (peerPingNoWitness)
                            _log.Warn("对端心跳丢失但其 IP 仍 ping 通（可能仅 Agent 挂死）。无见证配置下为防脑裂暂不接管。");
                        else
                        {
                            _log.Warn("未配置见证地址，按「对端 IP 不通」弱仲裁执行接管（建议配置网关见证）");
                            await TakeoverAsync("对端主机不可达（无见证弱仲裁）");
                        }
                    }
                    else if (_witnessOkCount >= _cfg.Heartbeat.WitnessConfirmCount)
                    {
                        var peerPing = await PingOnceAsync(_cfg.Peer.PeerAddress);
                        if (!peerPing)
                            await TakeoverAsync($"对端主机死亡（见证 {_cfg.Heartbeat.WitnessAddress} 可达已确认）");
                        else
                            _log.Warn("心跳全丢但对端 IP 仍 ping 通（仅 Agent 进程死亡），不接管；等待人工处理");
                    }
                    else if ((now - lastStatusLog).TotalSeconds >= 30)
                    {
                        lastStatusLog = now;
                        _log.Error("对端死亡判定成立，但见证不可达——无仲裁，拒绝接管（防脑裂）。请检查网络。");
                        _witnessReachable = false;
                    }
                }

                // 5) 周期状态日志（每 60s）
                if ((now - lastStatusLog).TotalSeconds >= 60 && _role != NodeRole.Standby)
                {
                    lastStatusLog = now;
                    _log.Info($"运行中：角色={RoleName(_role)}，对端{(_peerAlive ? "在线" : "离线")}，VIP={(_vip?.IsHeld() == true ? "本机持有" : "不在本机")}");
                }

                // 6) 自动回切门控（M3：Failback.Policy=Auto 时，本机为「接管中的备机」且原主已恢复并追平 → 协调倒换回去）
                if (_role == NodeRole.Standby && _peerAlive && _cfg.PreferPrimary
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
                    if (_role == NodeRole.Primary && _providersBuilt)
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
        var lastPeerRole = NodeRole.Unknown;
        var sawPeer = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        var lastNegSend = DateTime.MinValue;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // 协商期即发心跳（缺陷修复）：原实现心跳只在 NegotiateAsync 结束后才发——两机同时启动时
            // 协商窗内互相看不见，各自盲等满 10s 死线按缺省角色定夺。协商期以 Unknown 角色发包，
            // 让对端在协商窗内就能观测到「本机在线」，角色交换真正发生（实测：e2e 场景③因此失败）
            var nowNeg = DateTime.UtcNow;
            if (_hb is not null && (nowNeg - lastNegSend).TotalMilliseconds >= _cfg.Heartbeat.IntervalMs)
            {
                lastNegSend = nowNeg;
                await _hb.SendAsync(_cfg.Peer.PeerAddress, (int)NodeRole.Unknown, (int)_health, false, _epoch, _cfg.Heartbeat.PeerPort);
            }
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

    private static bool DecidePrimary(string selfName, bool selfPrefer, string peerName)
    {
        // T4 矩阵修复（实测暴露：旧逻辑 name<peer || prefer 在「我名字小 + 对端 prefer」时两侧都返回
        // true=双主分歧）。正确语义：prefer 互斥（一侧 true 一侧 false）时 true 方胜；
        // 双方 prefer 相同（双 true/双 false 异常配置）时名字字典序小者胜做确定性平局裁决。
        // 纯函数保证：任意 (self, peer) 组合两侧调用恰好一方为 true。
        var peerPrefer = !selfPrefer; // 互斥假设（向导保证）；对称调用下双方 prefer 恰好相反或相同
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
    }

    private async Task DemoteSelfAsync(string reason)
    {
        if (_role != NodeRole.Primary) return;
        _log.Warn($"双主冲突仲裁: {reason}");
        await BecomeStandbyAsync(reason);
    }

    private async Task TakeoverAsync(string reason)
    {
        _log.Warn($"▶ 故障切换开始: {reason}");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 等待 Provider 运行时构建完成（备侧首启在后台构建中；≤10s 超时继续，可用性优先）
        if (!_providerHost.IsBuilt)
        {
            _log.Info("等待同步任务就绪（最多 10s）…");
            var built = await _providerHost.WaitBuiltAsync(TimeSpan.FromSeconds(10));
            if (!built) _log.Warn("同步任务未就绪即接管（可用性优先，同步将在接管后继续追赶）");
        }
        await _providerHost.CatchUpAllAsync(TimeSpan.FromSeconds(30));
        await BecomePrimaryAsync(reason);

        sw.Stop();
        _lastFailoverInfo = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {reason}（耗时 {sw.ElapsedMilliseconds}ms）";
        _log.Info($"▶ 故障切换完成，总耗时 {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>人工手动倒换（GUI 触发）：协调式——先命令对端升主，成功后本机降级。
    /// 这是行业标准做法：避免两边同时无主或同时抢主。</summary>
    public async Task<string?> ManualFailoverAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role != NodeRole.Primary) return "本机不是主节点，无需倒换";
        }

        // 对端命令通道由 Program.cs 注入（TransferClient.PeerTakeoverAsync）
        var peerCmd = _peerTakeover;
        if (peerCmd is not null)
        {
            _log.Info("手动倒换：命令对端升主…");
            var err = await peerCmd(_cfg.Peer.PeerAddress, 15_000);
            if (err is not null)
            {
                _log.Warn($"对端升主失败: {err}，取消本机降级（保持服务连续）");
                return $"对端升主失败: {err}";
            }
            _log.Info("对端已确认升主，本机开始降级");
            await BecomeStandbyAsync("手动倒换（对端已升主）");
            return null;
        }

        _log.Warn("对端命令通道不可用，走非协调降级");
        await BecomeStandbyAsync("手动倒换（非协调）");
        return null;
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
    private async Task<string?> CoordinatedFailbackAsync()
    {
        var peerDemote = _peerDemote;
        if (peerDemote is null) return "对端命令通道不可用（未注入 peerDemote），无法协调倒换";

        lock (_stateLock)
        {
            if (_epoch <= _lastPeerEpoch) _epoch = _lastPeerEpoch; // BecomePrimaryAsync 随后 +1 → 严格高于对端
        }
        await TakeoverAsync("自动回切：原主已恢复且数据追平，协调倒换回原主");
        _log.Info("自动回切：本机已升主，命令对端降级（对端协调倒换确认阶段）");
        var err = await peerDemote(_cfg.Peer.PeerAddress, 15_000);
        if (err is not null)
            _log.Warn($"自动回切：对端降级指令未确认（{err}），依赖双主仲裁（本机 epoch 更高）等对端自行降级");
        return err;
    }

    /// <summary>强制本机升主（人工兜底 op=takeover；绕过仲裁——操作者需自行确认对端已停，防脑裂责任在操作者）。</summary>
    public async Task<string?> ForceTakeoverAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role == NodeRole.Primary) return null; // 已是主，幂等
        }
        if (_peerAlive) return "对端心跳仍在线——为防脑裂拒绝强制接管（请先停止对端 HotHA 服务，或使用手动倒换）";
        await TakeoverAsync("人工强制接管（操作者已确认对端停机）");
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
        await TakeoverAsync("对端协调倒换指令");
        return null;
    }

    /// <summary>被对端要求降级（双主收敛场景兜底）。</summary>
    public async Task<string?> AcceptPeerDirectedDemoteAsync()
    {
        if (!IsRunning) return "引擎未运行";
        lock (_stateLock)
        {
            if (_role != NodeRole.Primary) return null;
        }
        await BecomeStandbyAsync("对端指令降级");
        return null;
    }

    private async Task<bool> PingOnceAsync(string? ip)
    {
        if (string.IsNullOrEmpty(ip)) return false;
        // 可测性注入点（审计缺陷 C9 测试）：见证/对端 IP 的可达性判定可被替换——
        // 单机双进程拓扑里 127.0.0.1 恒可达，无法复现「对端 IP 不通 + 见证可达」的接管前提
        if (_pingOverride is not null) return await _pingOverride(ip);
        try
        {
            var reply = await _ping.SendPingAsync(ip, 1000);
            return reply.Status == System.Net.NetworkInformation.IPStatus.Success;
        }
        catch { return false; }
    }

    /// <summary>测试注入点（见 PingOnceAsync）；生产路径恒为 null。语义：入参 ip → 是否可达。</summary>
    internal Func<string, Task<bool>>? PingOverride
    {
        get => _pingOverride;
        set => _pingOverride = value;
    }

    private Func<string, Task<bool>>? _pingOverride;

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
