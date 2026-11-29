using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ha.Core.Models;

namespace Ha.Agent.Engine;

/// <summary>
/// 可达性探测与启动协商。探测全部可被取消、各自带硬超时（net4x 上取消与超时在连接挂起时不可靠，
/// 一律用 Task.WhenAny 兜底），结果只写回观测状态，不在调用线程上阻塞主循环。
/// </summary>
public sealed partial class ClusterEngine
{
    /// <summary>可达性判定注入点（审计缺陷 C9 测试）：(ip) → 是否可达。生产恒为 null。
    /// 单机双进程拓扑里 127.0.0.1 恒可达，无法复现「对端 IP 不通 + 见证可达」的接管前提，测试据此注入。</summary>
    internal Func<string, Task<bool>>? PingOverride
    {
        get => _pingOverride;
        set => _pingOverride = value;
    }

    private Func<string, Task<bool>>? _pingOverride;

    /// <summary>见证 TCP 探活专用注入点（仅 WitnessProbeMode=Tcp 分支生效；生产恒 null）：
    /// (ip, port, isWitness) → 是否可达。与 PingOverride 互不干扰——后者按 IP 短路全部探测（含 ICMP），
    /// 本注入点额外暴露端口选择结果，供测试断言「对端探测用传输端口而非见证端口」。</summary>
    internal Func<string, int, bool, Task<bool>>? ProbeOverride
    {
        get => _probeOverride;
        set => _probeOverride = value;
    }

    private Func<string, int, bool, Task<bool>>? _probeOverride;

    /// <summary>对端 Agent 传输端口探活的注入点：(ip, port) → 主机是否存活（连接建立或被拒绝都算）。
    /// 生产恒为 null。测试据此模拟「对端 Agent 重启窗口：端口被拒绝」「主机不应答」。</summary>
    internal Func<string, int, Task<bool>>? PeerAgentProbeOverride
    {
        get => _peerAgentProbeOverride;
        set => _peerAgentProbeOverride = value;
    }

    private Func<string, int, Task<bool>>? _peerAgentProbeOverride;

    /// <summary>VIP 操作面的替身（测试在 StartAsync 之前设置）：记录绑定 / 解绑的调用与次序。</summary>
    internal IVipController? VipController { get; set; }

    /// <summary>受控服务启停的替身（测试注入慢停 / 慢起）。</summary>
    internal IGuardedServiceController? ServiceController
    {
        get => _serviceController;
        set => _serviceController = value;
    }

    private IGuardedServiceController? _serviceController;

    private readonly HashSet<string> _unparseableProbeWarned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>探测超时（毫秒）：配置为 0 或负数时取 2s（Hyper-V 矩阵实测 1s 在虚拟化软中断窗口下偶发超时误判）。</summary>
    private int ProbeTimeoutMs => _cfg.Heartbeat.ProbeTimeoutMs > 0 ? _cfg.Heartbeat.ProbeTimeoutMs : 2000;

    private int PeerAgentPort => _cfg.PeerTransferPort ?? _cfg.TransferPort;

    /// <summary>
    /// 对端地址是否就是本机：环回，或本机某块网卡上的地址，或与本机监听地址相同。单机双进程模拟双机时对端
    /// 就是环回——此时 ICMP 与 TCP 探活探到的都是本机，「对端主机是否活着」无从区分。这种拓扑下跳过主机存活
    /// 探测、只依据心跳判死，并留痕一次；真实双机部署里对端地址不可能是本机地址。
    /// </summary>
    private static bool IsLocalPeerAddress(ClusterConfig cfg)
    {
        var peer = cfg.Peer.PeerAddress?.Trim();
        if (string.IsNullOrEmpty(peer)) return false;
        if (IPAddress.TryParse(peer, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Any(a => a.Address.Equals(ip));
            }
            catch
            {
                return false; // 网卡枚举失败：按「不是本机」处理，探测照常
            }
        }
        var selfLocal = cfg.Self.LocalAddress?.Trim();
        return !string.IsNullOrEmpty(selfLocal) && string.Equals(selfLocal, peer, StringComparison.OrdinalIgnoreCase);
    }

    private void LogPeerIsLocalOnce()
    {
        if (_peerLocalLogged) return;
        _peerLocalLogged = true;
        _log.Warn($"对端地址 {_cfg.Peer.PeerAddress} 是本机地址（单机多进程拓扑）：主机存活探测（ICMP / Agent 端口）无区分度，已跳过——"
            + "接管只依据心跳判死，不设见证时等同「对端主机不可达」");
    }

    /// <summary>等一个任务，超时或取消即放弃等待（并观察它稍后的异常）；返回 null=没等到结果。</summary>
    private static async Task<T?> WithinAsync<T>(Task<T> task, TimeSpan budget, CancellationToken ct)
    {
        var done = await Task.WhenAny(task, Task.Delay(budget, ct)).ConfigureAwait(false);
        if (done != task)
        {
            Observe(task);
            ct.ThrowIfCancellationRequested();
            return default;
        }
        return await task.ConfigureAwait(false);
    }

    /// <summary>探活（见证 / 对端可达性判定）：WitnessProbeMode=Tcp 时走 TCP 连接探测
    /// （禁 ICMP 的虚拟化 / 云环境；连接被拒也算可达——RST 应答即证明路由与主机存活）。默认 Icmp。
    /// isWitness 决定 TCP 模式端口（见证 = WitnessTcpPort，对端 = PeerTransferPort ?? TransferPort）。</summary>
    private async Task<bool> PingOnceAsync(string? ip, bool isWitness = true, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(ip)) return false;
        try
        {
            if (_pingOverride is not null)
                return await WithinAsync(_pingOverride(ip), TimeSpan.FromMilliseconds(ProbeTimeoutMs + 1000), ct) == true;
            var timeoutMs = ProbeTimeoutMs;
            if (string.Equals(_cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase))
            {
                var port = isWitness ? _cfg.Heartbeat.WitnessTcpPort : PeerAgentPort;
                if (_probeOverride is not null)
                    return await WithinAsync(_probeOverride(ip, port, isWitness), TimeSpan.FromMilliseconds(timeoutMs + 1000), ct) == true;
                var probe = await TcpProbeAsync(ip, port, timeoutMs, ct).ConfigureAwait(false);
                return probe == TcpProbeResult.Connected || probe == TcpProbeResult.Refused;
            }
            var reply = await WithinAsync(_ping.SendPingAsync(ip, timeoutMs), TimeSpan.FromMilliseconds(timeoutMs + 1000), ct).ConfigureAwait(false);
            return reply is not null && reply.Status == IPStatus.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            WarnUnparseable(ip, ex);
            return false;
        }
    }

    /// <summary>地址不是合法 IP、也不是能解析的主机名时，探测每轮都会抛异常并被吞成「不可达」——
    /// 用户以为是网络问题。首次遇到时留一条 WARN 指出地址本身有问题。</summary>
    private void WarnUnparseable(string ip, Exception ex)
    {
        if (IPAddress.TryParse(ip, out _)) return;
        if (string.Equals(_cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase)) return; // TCP 模式的失败由端口与防火墙决定
        lock (_unparseableProbeWarned)
        {
            if (!_unparseableProbeWarned.Add(ip)) return;
        }
        _log.Warn($"探测地址「{ip}」无法解析（{ex.Message}）——该见证 / 对端地址格式有误或无法解析，探测将恒为不可达，请修正配置");
    }

    /// <summary>对端 Agent 传输端口是否应答：连接建立或被拒绝（RST）都是「主机活着」的证据。</summary>
    private async Task<bool?> PeerAgentAliveAsync(CancellationToken ct)
    {
        var ip = _cfg.Peer.PeerAddress;
        if (_peerAgentProbeOverride is not null)
        {
            try { return await WithinAsync(_peerAgentProbeOverride(ip, PeerAgentPort), TimeSpan.FromMilliseconds(ProbeTimeoutMs + 1000), ct); }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }
        var probe = await TcpProbeAsync(ip, PeerAgentPort, ProbeTimeoutMs, ct).ConfigureAwait(false);
        return probe == TcpProbeResult.Connected || probe == TcpProbeResult.Refused;
    }

    /// <summary>
    /// 一轮探测：见证可达性、对端主机可达性、对端 Agent 端口。结论「对端主机是否不可达」按仲裁分支取用：
    /// 心跳超时即切换看 Agent 端口；配了见证看对端 ping；未配见证两者都要不通。
    /// 对端地址是本机时全部跳过，按「不可达」计。
    /// </summary>
    private async Task ProbeRoundAsync(CancellationToken ct)
    {
        var cfg = _cfg;
        var hb = cfg.Heartbeat;
        var witnessConfigured = hb.WitnessAddress is not null || (hb.WitnessAddresses?.Count ?? 0) > 0;
        bool? witness = null;
        if (witnessConfigured)
            witness = await ProbeWitnessOnceAsync(ct).ConfigureAwait(false);

        bool? peerHost = null;
        bool? agentAlive = null;
        bool peerIsLocal;
        bool standby, isolated;
        lock (_stateLock)
        {
            peerIsLocal = _peerIsLocalAddress;
            standby = _role == NodeRole.Standby;
            isolated = _obs.Isolated;
        }
        // 有测试注入时一律走注入（否则对端是环回的单机拓扑里无法演练探测结论）；没有注入且对端就是本机才豁免
        var exempt = peerIsLocal && _peerAgentProbeOverride is null && _pingOverride is null;
        if (exempt)
        {
            peerHost = false;
            agentAlive = false;
            LogPeerIsLocalOnce();
        }
        else
        {
            // 对端主机 / Agent 的可达性用于备机的接管仲裁（见证分支要「对端 IP 不通」、弱仲裁两者都要、
            // 心跳超时即切换只要 Agent 端口），以及隔离中的主机恢复服务前的同一套仲裁
            var arbitrate = standby || isolated;
            var needPing = arbitrate && !hb.FailOnHeartbeatOnly;
            var needAgent = arbitrate && (hb.FailOnHeartbeatOnly || !witnessConfigured);
            var pingTask = needPing ? PingOnceAsync(cfg.Peer.PeerAddress, false, ct) : null;
            var agentTask = needAgent ? PeerAgentAliveAsync(ct) : null;
            if (pingTask is not null) peerHost = await pingTask.ConfigureAwait(false);
            if (agentTask is not null) agentAlive = await agentTask.ConfigureAwait(false);
        }

        var down = hb.FailOnHeartbeatOnly
            ? agentAlive != true
            : witnessConfigured
                ? peerHost != true
                : peerHost != true && agentAlive != true;
        _obs.RecordProbeRound(witness, peerHost, agentAlive, down, NowUtc);
    }

    /// <summary>见证探测一轮：多见证——主见证 + 附加列表逐一探测，任一可达 = 有仲裁。</summary>
    private async Task<bool> ProbeWitnessOnceAsync(CancellationToken ct)
    {
        var hb = _cfg.Heartbeat;
        if (hb.WitnessAddress is not null && await PingOnceAsync(hb.WitnessAddress, true, ct).ConfigureAwait(false)) return true;
        foreach (var extra in hb.WitnessAddresses ?? new List<string>())
        {
            if (await PingOnceAsync(extra, true, ct).ConfigureAwait(false)) return true;
        }
        return false;
    }

    /// <summary>协商期用：对端主机是否活着（ping 通，或 Agent 端口有应答）。</summary>
    private async Task<bool> ProbePeerHostAliveAsync(CancellationToken ct)
    {
        bool peerIsLocal;
        lock (_stateLock) peerIsLocal = _peerIsLocalAddress;
        if (peerIsLocal && _peerAgentProbeOverride is null && _pingOverride is null)
        {
            LogPeerIsLocalOnce();
            return false;
        }
        var cfg = _cfg;
        var pingTask = PingOnceAsync(cfg.Peer.PeerAddress, false, ct);
        var agentTask = PeerAgentAliveAsync(ct);
        var ping = await pingTask.ConfigureAwait(false);
        var agent = await agentTask.ConfigureAwait(false);
        return ping || agent == true;
    }

    /// <summary>TCP 探活的三态结论：连接建立 / 被拒绝（主机应答了 RST）/ 无应答（路由不通或主机不响应）。</summary>
    internal enum TcpProbeResult
    {
        Connected,
        Refused,
        Unreachable,
    }

    /// <summary>TCP 探活（禁 ICMP 环境替代）：SYN 超时=Unreachable；连接建立=Connected；被 RST 拒绝=Refused。
    /// net4x 无 ConnectAsync(CancellationToken)，用 Task.WhenAny 实现超时；超时后丢弃的在途连接任务会被观察，
    /// 不留「未观察任务异常」。</summary>
    internal static async Task<TcpProbeResult> TcpProbeAsync(string ip, int port, int timeoutMs, CancellationToken ct = default)
    {
        var client = new TcpClient();
        var connect = Task.CompletedTask;
        try
        {
            connect = client.ConnectAsync(ip, port);
            var done = await Task.WhenAny(connect, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (done != connect) return TcpProbeResult.Unreachable; // 无 SYN-ACK 也无 RST = 路由不通或主机不响应
            await connect.ConfigureAwait(false);
            return TcpProbeResult.Connected;
        }
        catch (SocketException sx)
        {
            // ConnectionRefused：主机明确回了 RST——路由与主机存活，仅端口无监听
            return sx.SocketErrorCode == SocketError.ConnectionRefused ? TcpProbeResult.Refused : TcpProbeResult.Unreachable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TcpProbeResult.Unreachable;
        }
        finally
        {
            // 关闭客户端中断在途连接；它的后续异常由 Observe 接住
            try { client.Dispose(); } catch { /* 已关 */ }
            Observe(connect);
        }
    }

    /// <summary>
    /// 启动协商 v2（实测教训：旧主 PreferPrimary=true 复活时直接抢主，把已接管的新主打回备机 = 数据回退灾难）。
    /// 优先级：
    ///   1) 双方在线且对端已是主（或对端正在升主的切换会话里）→ 我做备（在任者优先，不看 PreferPrimary / 名字序 / 本机代次）
    ///   2) 双方在线且对端非主 → 按互斥配置决定（PreferPrimary）
    ///   3) 对端不在线 → PreferPrimary 的一方单机起，但须见证可达（配了见证时；无仲裁不升主——与接管仲裁同一口径：
    ///      旧主重启时网卡未就绪、专用心跳链路单通都会让对端主机「探活不通」，而现任主正在对外服务）；
    ///      若对端主机本身可达（Agent 没起来），不以可能陈旧的数据升主，以备待命——对端心跳到了按在任者优先，
    ///      对端主机真死了由接管仲裁决定
    /// 结论作为「首个意图」交给执行器并等它落定，之后主循环才开始 R2～R10 的判定。
    /// </summary>
    private async Task NegotiateAsync(CancellationToken ct)
    {
        var cfg = _cfg;
        // 启动协商的角色决出也计入归因（本机经协商成为主 / 备——区别于故障切换 / 人工指令）
        lock (_stateLock) _lastFailoverReason = FailoverReason.StartupNegotiation;
        _log.Info($"启动协商：等待对端心跳以决出角色（最多 {NegotiationWindowMs / 1000}s）");
        var deadline = NowUtc + TimeSpan.FromMilliseconds(NegotiationWindowMs);
        NodeRole lastPeerRole = NodeRole.Unknown;
        var peerInSession = false;
        var sawPeer = false;
        var decided = false;
        Task<bool>? hostProbe = null;
        while (!decided)
        {
            if (ct.IsCancellationRequested) return;
            var now = NowUtc;
            if (now >= deadline) break;
            lock (_stateLock)
            {
                if (_obs.PeerSampleFresh(now))
                {
                    sawPeer = true;
                    lastPeerRole = _obs.LastPeerRole;
                    peerInSession = RolePlanner.PeerInSession(_obs.LastPeerTransition, TransitionKind.SwitchoverIn);
                    // 观察两个心跳周期再决策（角色字段需要新鲜样本，避免首包旧值）
                    if (now - _obs.PeerFirstSeenUtc > TimeSpan.FromSeconds(2)) decided = true;
                }
            }
            if (decided) break;
            // 对端可能一直不出现：在窗口末段提前探一次对端主机，决策时结果已就绪，不多等
            if (hostProbe is null && now > deadline - TimeSpan.FromSeconds(3)) hostProbe = ProbePeerHostAliveAsync(ct);
            try { await Task.Delay(500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        if (ct.IsCancellationRequested) return; // 停止中途退出：不得在正在停的引擎上升主

        TransitionRequest intent;
        if (sawPeer)
        {
            // 在任者判定：对端 Role=Primary 即让位（VipHeld 仅作旁证——绑定可能因网段 / 权限失败，不代表对端不是主）。
            // 对端正在升主的会话里（本机上次让出后进程重启、交接等待已随内存丢失）：同样让位，不与它的升主撞成双主
            if (lastPeerRole == NodeRole.Primary)
                intent = StandbyIntent("启动协商：对端已是主节点（在任者优先），本机以备节点回归");
            else if (peerInSession)
                intent = StandbyIntent("启动协商：对端正在升主的切换会话内（在任者优先），本机以备节点回归");
            else if (DecidePrimary(cfg.Self.Name, cfg.PreferPrimary, cfg.Peer.Name))
                intent = StartupPromoteIntent("启动协商：按优先级当选");
            else
                intent = StandbyIntent("启动协商：对端优先");
        }
        else
        {
            bool hostAlive;
            try { hostAlive = await (hostProbe ?? ProbePeerHostAliveAsync(ct)).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch { hostAlive = false; }
            if (cfg.PreferPrimary && !hostAlive && !await StartupWitnessReachableAsync(ct).ConfigureAwait(false))
            {
                intent = StandbyIntent("对端不在线但见证不可达——无仲裁，不以可能陈旧的数据升主（见证恢复且对端主机确不可达时由接管仲裁升主）");
            }
            else if (cfg.PreferPrimary && !hostAlive)
                intent = StartupPromoteIntent("对端不在线，单机模式成为主节点");
            else if (cfg.PreferPrimary)
                intent = StandbyIntent("对端主机可达但其 HotHA 无心跳：不以可能陈旧的数据升主，待命等待对端心跳");
            else
                intent = StandbyIntent("对端不在线，按配置待命");
        }
        _log.Info($"协商结论：{intent.Reason}");
        await SubmitIntentAsync(intent).ConfigureAwait(false);
    }

    /// <summary>
    /// 启动单机升主前的见证仲裁：配了见证（且不是「心跳超时即切换」模式）时要求见证连续满确认数的探测可达；
    /// 一次探测的丢包不算不可达，连续失败才判无仲裁。没配见证 / 心跳超时即切换模式时不设此门（沿用弱仲裁的既有口径）。
    /// </summary>
    private async Task<bool> StartupWitnessReachableAsync(CancellationToken ct)
    {
        var hb = _cfg.Heartbeat;
        var witnessConfigured = hb.WitnessAddress is not null || (hb.WitnessAddresses?.Count ?? 0) > 0;
        if (!witnessConfigured || hb.FailOnHeartbeatOnly) return true;
        var confirm = Math.Max(1, hb.WitnessConfirmCount);
        for (var i = 0; i < confirm; i++)
        {
            bool reachable;
            try { reachable = await ProbeWitnessOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { reachable = false; }
            if (!reachable) return false;
        }
        _log.Info($"启动单机升主：见证连续 {confirm} 次可达，有仲裁");
        return true;
    }

    private static TransitionRequest StandbyIntent(string reason) => new()
    {
        Kind = TransitionKind.Demote,
        Reason = reason,
        FromRole = NodeRole.Unknown,
        SkipGuards = true,
        Automatic = true, // 不是人发起的：人工操作到达时可以等它收尾，而不是被立即拒绝
    };

    /// <summary>协商当选：副本守卫不适用（此刻没有「在任主」可比对），也不做追平等待。</summary>
    private static TransitionRequest StartupPromoteIntent(string reason) => new()
    {
        Kind = TransitionKind.Promote,
        Reason = reason,
        ReasonKind = FailoverReason.StartupNegotiation,
        FromRole = NodeRole.Unknown,
        SkipGuards = true,
        SkipCatchUp = true,
        Automatic = true,
    };

    /// <summary>把协商结论交给执行器并等它落定（取消时随之结束）。执行器被别的变更占着（协商窗内到达的配置应用）
    /// 时等它做完再提交：协商结论一旦丢弃，引擎就永远停在 Unknown、所有角色操作都被拒。</summary>
    private async Task SubmitIntentAsync(TransitionRequest intent)
    {
        var executor = _executor;
        if (executor is null) return;
        while (true)
        {
            var rejected = executor.Submit(intent, out var result);
            if (rejected is null && result is not null)
            {
                try { await result.ConfigureAwait(false); }
                catch { /* 执行器保证结果任务正常完成 */ }
                return;
            }
            if (executor.Faulted || _cts?.IsCancellationRequested != false)
            {
                _log.Error($"协商结论未能执行：{rejected}");
                return;
            }
            _log.Warn($"协商结论暂未受理（{rejected}），等执行器空闲后重提");
            try { await Task.Delay(200, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }
}
