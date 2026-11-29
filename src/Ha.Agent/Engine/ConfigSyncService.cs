using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>
/// 配置跨节点同步（2026-10-24 第三轮 P1#8：此前 GUI 任务增删改只落本机，备侧无任务运行时，
/// DB 类任务种子推送后无人消费、复制永不挂载）。方案=保存时推送 + 周期自愈重推：
/// - 推送：本机 config.save 成功后立即推；此后每 30s 检查「本地修订号 vs 对端已确认修订号」，
///   落后即重推（覆盖「对端离线期间保存」的窗口）。推送进行中又保存了一次，当前推送结束后立即再推一轮。
/// - 接纳：修订号大者胜（同号并发编辑按节点名字典序决胜，双方收敛到同一胜者）；旧修订一律拒收（防回环 / 回滚）；
///   自回声忽略；本机已清除配置（退出集群）后拒收。采纳前合并本机的节点本地字段并过统一校验——
///   对端的非法配置不落盘，两台引擎不会一起起不来。
/// - 落盘：PeerConfigExporter.BuildPeer 互换视角后经 ConfigMirror.MergeIncoming 保留本机的 Self / PreferPrimary /
///   冗余链路 / 传输备选地址 / 网卡名，再按分级热应用（只改任务不重启引擎）。Token 走 token.txt 通道：
///   同步报文中的 PairingToken 强制清空，永不随配置扩散。
/// </summary>
public sealed class ConfigSyncService : IDisposable
{
    /// <summary>「本机已清除配置」的标记文件名（配置根目录下）。存在期间拒收对端的一切配置推送。</summary>
    public const string ClearedMarkerFileName = "cluster.cleared";

    private static readonly TimeSpan RejectLogInterval = TimeSpan.FromMinutes(5);

    private readonly RingEventLog _log;
    private readonly Func<Task> _reloadEngine;
    private readonly Func<ClusterConfig, Task<ConfigSaveResultDto?>>? _applyConfig;
    private readonly Func<ClusterConfig, IReadOnlyList<string>>? _validateJobSet;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;
    private long _lastAckedRevision = -1;   // -1=服务启动后至少推一次（存量分叉的收敛入口）
    private int _pushAgain;                 // 推送进行中又被要求推送：当前这一轮结束后立即再推
    private string? _lastRejectReason;
    private DateTime _lastRejectLogUtc = DateTime.MinValue;

    /// <param name="reloadEngine">整份重载（停旧引擎起新引擎）：分级结论为需要重启、或本机没有可热应用的引擎时使用。</param>
    /// <param name="applyConfig">分级应用：只改任务 / 集群级字段时原地生效；返回 null 表示已自行按重启路径处理。</param>
    /// <param name="validateJobSet">Provider 级的跨任务联合校验（如文件任务目标目录重叠）；null=不做。</param>
    public ConfigSyncService(RingEventLog log, Func<Task> reloadEngine,
        Func<ClusterConfig, Task<ConfigSaveResultDto?>>? applyConfig = null,
        Func<ClusterConfig, IReadOnlyList<string>>? validateJobSet = null)
    {
        _log = log;
        _reloadEngine = reloadEngine;
        _applyConfig = applyConfig;
        _validateJobSet = validateJobSet;
    }

    /// <summary>启动周期自愈推送（20s 首推，之后每 30s）。引擎未配对时推送自然失败，静默重试。</summary>
    public void Start()
    {
        _timer ??= new Timer(_ => _ = PushIfPendingAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
    }

    /// <summary>本机 config.save 成功后调用：立即推一次（不等周期）。正在推送时记下，当前这一轮结束后立即补推。</summary>
    public void NotifyLocalSaved() => _ = PushIfPendingAsync();

    private async Task PushIfPendingAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            // 上一轮还没推完（对端不可达时最多等 8s）：这一轮不丢，上一轮结束后立即补推
            Interlocked.Exchange(ref _pushAgain, 1);
            return;
        }
        try
        {
            var cfg = ConfigStore.TryLoad();
            var transfer = SyncRuntime.Transfer as Ha.Net.Transfer.TransferClient;
            if (cfg is null || transfer is null) return; // 未配对 / 引擎未起（或传输层尚未接线）：静默等下轮
            if (cfg.ConfigRevision == _lastAckedRevision) return; // 已收敛

            var payload = new ConfigSyncPayload { Revision = cfg.ConfigRevision, Sender = cfg.Self.Name, Config = cfg };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await transfer.ConfigSyncToPeerAsync(payload, cts.Token).ConfigureAwait(false);
            if (result is null)
            {
                _log.Warn("配置同步：对端不可达，待对端就绪后自动重推（本机配置已生效，不影响本机运行）");
                return;
            }
            if (result.Accepted)
            {
                _lastAckedRevision = payload.Revision;
                _log.Info($"配置已同步到对端并生效（revision {payload.Revision}，任务清单双端一致）");
            }
            else if (result.LocalRevision > payload.Revision)
            {
                // 对端更新：它会把自己的配置推过来，本机届时按修订号采纳
                _log.Info($"配置同步：本机配置落后于对端（本机 {payload.Revision} / 对端 {result.LocalRevision}），等待对端推送");
            }
            else if (IsTieBreakLoss(result.Reason))
            {
                // 同号并发编辑本机是败方：胜方的配置会推过来，本机未同步出去的编辑将被覆盖
                _log.Warn($"配置同步：并发编辑按节点名决胜，对端为胜方（revision {payload.Revision}）——本机未同步出去的编辑将被覆盖，等待对端推送");
            }
            else if (IsAppliedLater(result.Reason))
            {
                // 对端已落盘、只是此刻没能应用（执行器忙 / 被安全动作打断）：不推进已确认修订号，30s 后重推，
                // 对端收到同号同内容的推送会重新应用
                _log.Warn($"配置同步：对端已保存 revision {payload.Revision} 但尚未生效（{result.Reason}），稍后重推以使其生效");
            }
            else
            {
                _lastAckedRevision = payload.Revision; // 停止重推同一个被拒的修订；本机再次保存后修订号前进，自然重推
                LogRejected(result.Reason, payload.Revision);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"配置同步推送异常：{ex.Message}");
        }
        finally
        {
            _gate.Release();
            if (Interlocked.Exchange(ref _pushAgain, 0) == 1) _ = PushIfPendingAsync();
        }
    }

    private static bool IsTieBreakLoss(string? reason) =>
        reason is not null && reason.Contains("决胜", StringComparison.Ordinal);

    /// <summary>接收方的拒收原因是否属于「已落盘、待生效」（见 HandleIncomingAsync 的应用失败分支）：推送方要继续重推。</summary>
    internal static bool IsAppliedLater(string? reason) =>
        reason is not null && reason.Contains("未能应用", StringComparison.Ordinal);

    /// <summary>对端拒收不是收敛：原因必须让运维看到，但同一原因 5 分钟内不重复刷屏。</summary>
    private void LogRejected(string? reason, long revision)
    {
        var now = DateTime.UtcNow;
        if (reason == _lastRejectReason && now - _lastRejectLogUtc < RejectLogInterval) return;
        _lastRejectReason = reason;
        _lastRejectLogUtc = now;
        _log.Error($"配置同步被对端拒绝（revision {revision}）：{reason}——对端不会采用本机这次的变更，请按原因修正后在任一节点重新保存");
    }

    /// <summary>对端推送到达（TransferServer /hotha/config-sync 回调）。策略见类注释。</summary>
    public async Task<ConfigSyncResult> HandleIncomingAsync(ConfigSyncPayload p, string? sourceIp)
    {
        var local = ConfigStore.TryLoad();
        var selfName = local?.Self.Name ?? Environment.MachineName;
        var localRev = local?.ConfigRevision ?? 0;
        if (p.Config is null || string.IsNullOrWhiteSpace(p.Sender))
            return new ConfigSyncResult { Accepted = false, Reason = "报文缺配置体或发送方标识", LocalRevision = localRev };
        if (string.Equals(p.Sender, selfName, StringComparison.OrdinalIgnoreCase))
            return new ConfigSyncResult { Accepted = false, Reason = "自回声", LocalRevision = localRev };
        // 「已清除配置」标记只在本机确实没有配置时生效：本机一旦重新有了配置（向导、导入、保存），
        // 标记就是过期的——任何写入配置的路径都会让同步自然恢复，不需要各自记得去撤标记
        if (IsClearedLocally())
        {
            if (local is null)
            {
                var cleared = "本机已清除配置并退出集群，不采纳对端配置（重新完成配置向导后恢复同步）";
                _log.Warn($"已拒收对端 {p.Sender} 的配置推送：{cleared}");
                return new ConfigSyncResult { Accepted = false, Reason = cleared, LocalRevision = localRev };
            }
            ClearClearedMark();
        }

        if (p.Revision < localRev)
            return new ConfigSyncResult { Accepted = false, Reason = $"过期修订（本机 {localRev} > 对端 {p.Revision}）", LocalRevision = localRev };

        var incomingView = PeerConfigExporter.BuildPeer(p.Config); // 视角互换（与向导导出同一变换）
        incomingView.ConfigRevision = p.Revision;                   // 采纳不递增（无回声）
        incomingView.PairingToken = null;                           // Token 走 token.txt，永不随配置扩散
        // 集群级字段以对端为准，节点本地字段（Self / PreferPrimary / 冗余链路 / 传输备选地址 / 网卡名）保留本机自己的
        var merged = ConfigMirror.MergeIncoming(local, incomingView);
        merged.ConfigRevision = p.Revision;
        merged.PairingToken = null;
        var (normalized, errors) = ConfigValidator.NormalizeAndValidate(merged);
        var allErrors = new List<string>(errors);
        allErrors.AddRange(ExtraRuleErrors(normalized));
        if (allErrors.Count > 0)
        {
            var reason = "对端配置未通过校验，已拒收（本机配置未变）：" + string.Join("；", allErrors);
            _log.Error($"已拒收对端 {p.Sender} 同步的配置（revision {p.Revision}，来源 {sourceIp ?? "?"}）：{reason}");
            return new ConfigSyncResult { Accepted = false, Reason = reason, LocalRevision = localRev };
        }
        if (_validateJobSet is not null)
        {
            var conflicts = _validateJobSet(normalized);
            if (conflicts.Count > 0)
            {
                var reason = "对端配置的同步任务之间存在冲突，已拒收（本机配置未变）：" + string.Join("；", conflicts);
                _log.Error($"已拒收对端 {p.Sender} 同步的配置（revision {p.Revision}）：{reason}");
                return new ConfigSyncResult { Accepted = false, Reason = reason, LocalRevision = localRev };
            }
        }

        // 同号且内容相同不是撞号，是推送方在重推上一次「已落盘但没能应用」的修订——不必再落盘，但要重新应用
        var sameContent = p.Revision == localRev && SameClusterConfig(local, normalized);
        if (p.Revision == localRev && !sameContent)
        {
            // 双节点并发编辑撞号：节点名字典序决胜——双方按同一规则收敛到同一胜者。比较区分大小写：
            // 只差大小写的两个节点名各自得到相反的结论，不会双方都把自己判成败方而互相拒收
            var order = string.Compare(p.Sender, selfName, StringComparison.Ordinal);
            if (order == 0)
                return new ConfigSyncResult { Accepted = false, Reason = "对端节点名与本机相同（仅大小写不同），无法决胜", LocalRevision = localRev };
            if (order > 0)
                return new ConfigSyncResult { Accepted = false, Reason = "并发冲突按节点名决胜：对端为败方", LocalRevision = localRev };
            _log.Warn($"双节点并发编辑冲突（revision 同为 {p.Revision}）：按节点名决胜采纳 {p.Sender} 的配置，本节点未同步出去的编辑被丢弃");
        }

        if (!sameContent) ConfigStore.Save(normalized);
        var applied = await ApplyAsync(normalized).ConfigureAwait(false);
        if (applied is not null && applied.Errors.Count > 0)
        {
            // 磁盘上已是新配置，运行中的引擎与任务运行时还是旧的：不能应答「已生效」，也不推进已确认修订号——
            // 推送方据此重推，本机收到同号同内容的推送时重新应用（上面 SameClusterConfig 分支）
            var reason = "对端配置已落盘但未能应用（引擎稍后重试或由推送方重推）：" + string.Join("；", applied.Errors.Select(e => e.Message));
            _log.Error($"已采纳对端 {p.Sender} 同步的配置（revision {p.Revision}）但未生效：{reason}");
            return new ConfigSyncResult { Accepted = false, Reason = reason, LocalRevision = p.Revision };
        }
        _lastAckedRevision = p.Revision;
        _log.Info($"已采纳对端 {p.Sender} 同步的配置（revision {p.Revision}，来源 {sourceIp ?? "?"}）并生效；任务清单已与对端一致");
        return new ConfigSyncResult { Accepted = true, LocalRevision = p.Revision, Reloaded = true };
    }

    /// <summary>两份配置的集群级内容是否相同（归一后逐字段比较；修订号与配对 Token 不算）。同号同内容的推送是重推，不是并发撞号。</summary>
    internal static bool SameClusterConfig(ClusterConfig? a, ClusterConfig? b)
    {
        if (a is null || b is null) return false;
        var plan = ClusterEngine.PlanConfigReload(a, b);
        return plan.Tier == ConfigReloadTier.None;
    }

    /// <summary>应用采纳的配置。返回 null=已按整份重载生效；否则为分级应用的真实结果（Errors 非空表示未生效）。</summary>
    private async Task<ConfigSaveResultDto?> ApplyAsync(ClusterConfig cfg)
    {
        if (_applyConfig is not null) return await _applyConfig(cfg).ConfigureAwait(false);
        await _reloadEngine().ConfigureAwait(false);
        return null;
    }

    /// <summary>Provider 级的跨任务联合校验（文件任务目标目录重叠等），供 config.save 管道复用同一份注入
    /// （ISyncProviderHostEx.ValidateJobSet）；宿主未注入时返回空——单任务级校验已由 ConfigValidator 覆盖。</summary>
    public IReadOnlyList<string> ValidateJobSet(ClusterConfig cfg) =>
        _validateJobSet?.Invoke(cfg) ?? Array.Empty<string>();

    /// <summary>
    /// 统一校验入口之外的采纳规则（该入口不在本模块可改范围，这里叠加）：
    /// 两节点不能同名（含仅大小写不同——心跳、日志与仲裁都无法区分）；节点地址与虚拟 IP 只接受 IPv4
    /// （VIP 绑定、心跳监听、传输客户端都不支持 IPv6）。
    /// </summary>
    internal static IReadOnlyList<string> ExtraRuleErrors(ClusterConfig cfg)
    {
        var errors = new List<string>();
        if (cfg.Self.Name.Length > 0 && string.Equals(cfg.Self.Name, cfg.Peer.Name, StringComparison.OrdinalIgnoreCase))
            errors.Add($"两节点不能同名（Self.Name 与 Peer.Name 都是「{cfg.Self.Name}」）");
        if (cfg.Vip.Ip.Length > 0 && IsIPv6(cfg.Vip.Ip)) errors.Add($"虚拟 IP 不支持 IPv6（{cfg.Vip.Ip}）");
        if (IsIPv6(cfg.Self.LocalAddress)) errors.Add($"本机心跳监听地址不支持 IPv6（{cfg.Self.LocalAddress}）");
        if (IsIPv6(cfg.Peer.PeerAddress)) errors.Add($"对端地址不支持 IPv6（{cfg.Peer.PeerAddress}）");
        return errors;
    }

    private static bool IsIPv6(string address) =>
        address.Length > 0 && System.Net.IPAddress.TryParse(address, out var ip)
        && ip.AddressFamily != AddressFamily.InterNetwork;

    /// <summary>「已清除配置」标记：与 cluster.json 同目录。</summary>
    private static string ClearedMarkerPath => Path.Combine(NodeStateStore.ConfigDirectory, ClearedMarkerFileName);

    /// <summary>本机是否已声明「清除配置、退出集群」。清除配置后不再被对端的同步自动拉回集群。</summary>
    public static bool IsClearedLocally() => File.Exists(ClearedMarkerPath);

    /// <summary>写下「已清除配置」标记（config.clear 调用）。此后拒收对端推送，直到 <see cref="ClearClearedMark"/>。
    /// 返回是否写成功：磁盘满 / 目录只读时标记缺失，对端的周期推送会把节点拉回刚退出的集群
    ///（R3C-17）——调用方必须把失败如实带给操作者，不能只报「已清除」。</summary>
    public static bool MarkCleared()
    {
        try { File.WriteAllText(ClearedMarkerPath, DateTime.UtcNow.ToString("o")); return true; }
        catch { return false; }
    }

    /// <summary>撤下「已清除配置」标记（向导完成 / 本机重新保存配置时调用）。</summary>
    public static void ClearClearedMark()
    {
        try { if (File.Exists(ClearedMarkerPath)) File.Delete(ClearedMarkerPath); }
        catch { /* 尽力而为 */ }
    }

    /// <summary>config.save 保存前的修订号推进：本地落盘文件是唯一权威（管道来值可能来自
    /// GUI 的过期快照，一概不信），每次接受保存恰好 +1，天然单调。</summary>
    public static long NextRevision(ClusterConfig? localOnDisk, long incomingFromClient) =>
        (localOnDisk?.ConfigRevision ?? 0) + 1;

    /// <summary>
    /// 乐观并发校验（AGT-16）：客户端打开编辑界面时所基于的修订号与磁盘不一致，说明对端或另一个控制台
    /// 期间更新过配置——整份回写会删掉别处刚新建的任务。返回 null=基线一致或客户端未提供；否则为拒绝原因。
    /// </summary>
    public static string? CheckBaseRevision(ClusterConfig? localOnDisk, long? clientBaseRevision)
    {
        if (clientBaseRevision is null) return null;
        var onDisk = localOnDisk?.ConfigRevision ?? 0;
        return clientBaseRevision.Value == onDisk
            ? null
            : $"配置已被更新（你打开界面时是修订号 {clientBaseRevision.Value}，当前是 {onDisk}），请重新打开后再保存";
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null; // 置 null： Dispose 后再 Start 能重建定时器
    }
}
