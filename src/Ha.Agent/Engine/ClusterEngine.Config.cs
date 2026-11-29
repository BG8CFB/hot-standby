using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>配置变更的处理级别（DESIGN §10.1）。</summary>
public enum ConfigReloadTier
{
    /// <summary>配置没有需要处理的变化。</summary>
    None = 0,
    /// <summary>只改了同步任务：原地重载任务运行时，引擎不重启，VIP 与心跳不受影响。</summary>
    JobsOnly = 1,
    /// <summary>改了不需要重建网络通道的集群级字段（见证、回切策略、受控服务、巡检、钩子、磁盘阈值等）：引擎热应用，不重启。</summary>
    HotApply = 2,
    /// <summary>改了心跳 / 传输地址、VIP、集群名：重启引擎（现有行为）。</summary>
    EngineRestart = 3,
    /// <summary>改了传输端口（服务级资源）：引擎重启之外还要重启 HotHA 服务才完全生效。</summary>
    ServiceRestart = 4,
}

/// <summary>配置变更的分级结论：要做哪一种处理，以及是哪些字段决定的。</summary>
public sealed class ConfigReloadPlan
{
    public ConfigReloadTier Tier { get; init; }
    /// <summary>导致该级别的字段说明（进事件日志与应答）。</summary>
    public List<string> Reasons { get; init; } = new();

    /// <summary>引擎需要重启（EngineRestart / ServiceRestart）。</summary>
    public bool NeedsEngineRestart => Tier is ConfigReloadTier.EngineRestart or ConfigReloadTier.ServiceRestart;
}

/// <summary>
/// 配置热重载的分级执行。此前任何一次保存（哪怕只是加一个同步任务）都重启整个引擎，VIP 解绑再回绑、服务中断数秒；
/// 现在只动了任务就原地重载，动了集群级字段就热应用，只有动了网络通道 / VIP / 集群名才重启引擎。
/// </summary>
public sealed partial class ClusterEngine
{
    /// <summary>最近一次配置应用的真实结果（供控制面在 status 里查询：界面不必从「保存成功」去猜生效方式）。</summary>
    public ConfigSaveResultDto? LastConfigApply { get; private set; }

    private static readonly JsonSerializerOptions PlanJson = new() { WriteIndented = false };

    /// <summary>
    /// 比较当前配置与新配置，给出处理级别。两侧先归一（去空白、剔空项）再比，格式上的无谓差异不触发重载。
    /// 判定顺序：传输端口变了 → 服务重启；心跳 / 地址 / VIP / 集群名变了 → 引擎重启；其余集群级字段变了 → 热应用；
    /// 只剩同步任务不同（或完全没变）→ 只重载任务。
    /// </summary>
    public static ConfigReloadPlan PlanConfigReload(ClusterConfig current, ClusterConfig next)
    {
        var a = Clone(current);
        var b = Clone(next);
        ConfigValidator.Normalize(a);
        ConfigValidator.Normalize(b);
        // 修订号与配对 Token 每次保存都会变，不代表行为变化
        a.ConfigRevision = b.ConfigRevision = 0;
        a.PairingToken = b.PairingToken = null;
        a.ConfigPath = b.ConfigPath = "";

        var jobsA = a.SyncJobs;
        var jobsB = b.SyncJobs;
        a.SyncJobs = new List<SyncJobDefinition>();
        b.SyncJobs = new List<SyncJobDefinition>();
        var clusterChanged = Json(a) != Json(b);
        var jobsChanged = Json(jobsA) != Json(jobsB);
        if (!clusterChanged)
        {
            return new ConfigReloadPlan
            {
                Tier = jobsChanged ? ConfigReloadTier.JobsOnly : ConfigReloadTier.None,
                Reasons = jobsChanged ? new List<string> { "同步任务清单有变化" } : new List<string>(),
            };
        }

        if (a.TransferPort != b.TransferPort || a.PeerTransferPort != b.PeerTransferPort)
        {
            return new ConfigReloadPlan
            {
                Tier = ConfigReloadTier.ServiceRestart,
                Reasons = new List<string> { "传输端口变更（服务级资源，传输监听与防火墙规则需重启 HotHA 服务才完全生效）" },
            };
        }
        var channelReasons = DescribeChannelChanges(a, b);
        if (channelReasons.Count > 0)
        {
            return new ConfigReloadPlan { Tier = ConfigReloadTier.EngineRestart, Reasons = channelReasons };
        }
        return new ConfigReloadPlan { Tier = ConfigReloadTier.HotApply, Reasons = DescribeClusterChanges(a, b) };
    }

    private static List<string> DescribeChannelChanges(ClusterConfig a, ClusterConfig b)
    {
        var reasons = new List<string>();
        if (a.Name != b.Name) reasons.Add("集群名");
        if (Json(a.Self) != Json(b.Self)) reasons.Add("本机节点信息（名称 / 地址）");
        if (Json(a.Peer) != Json(b.Peer)) reasons.Add("对端节点地址");
        if (a.Heartbeat.Port != b.Heartbeat.Port || a.Heartbeat.PeerPort != b.Heartbeat.PeerPort) reasons.Add("心跳端口");
        if (a.Heartbeat.IntervalMs != b.Heartbeat.IntervalMs) reasons.Add("心跳间隔（发送节拍由心跳通道的专属线程按启动时的间隔运行，须重建通道）");
        if (Json(a.Heartbeat.ExtraLinks) != Json(b.Heartbeat.ExtraLinks)) reasons.Add("附加心跳链路");
        if (a.Vip.Ip != b.Vip.Ip || a.Vip.PrefixLength != b.Vip.PrefixLength) reasons.Add("虚拟 IP");
        if (a.Vip.AdapterName != b.Vip.AdapterName || a.Vip.FailoverAdapterName != b.Vip.FailoverAdapterName) reasons.Add("VIP 绑定网卡");
        if (Json(a.TransferAddresses) != Json(b.TransferAddresses)) reasons.Add("附加传输地址");
        return reasons;
    }

    private static List<string> DescribeClusterChanges(ClusterConfig a, ClusterConfig b)
    {
        var reasons = new List<string>();
        if (Json(a.Heartbeat) != Json(b.Heartbeat)) reasons.Add("心跳与仲裁参数");
        if (a.Vip.PreventAutoFallback != b.Vip.PreventAutoFallback || a.Vip.NicErrorDelayMs != b.Vip.NicErrorDelayMs
            || a.Vip.GratuitousArpCount != b.Vip.GratuitousArpCount) reasons.Add("VIP 行为参数");
        if (Json(a.Failback) != Json(b.Failback)) reasons.Add("回切策略");
        if (Json(a.Switchover) != Json(b.Switchover)) reasons.Add("计划内切换排空预算");
        if (Json(a.GuardedServices) != Json(b.GuardedServices)) reasons.Add("受控服务");
        if (Json(a.AppMonitor) != Json(b.AppMonitor)) reasons.Add("受控服务巡检");
        if (Json(a.EventHooks) != Json(b.EventHooks)) reasons.Add("事件钩子");
        if (a.DiskWarnPercent != b.DiskWarnPercent) reasons.Add("系统盘告警阈值");
        if (a.PreferPrimary != b.PreferPrimary) reasons.Add("本机优先主设置（下次协商生效）");
        return reasons;
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, PlanJson);

    private static ClusterConfig Clone(ClusterConfig cfg) =>
        JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(cfg)) ?? new ClusterConfig();

    /// <summary>
    /// 应用一份已通过控制面校验的新配置，按分级执行并如实返回做了哪一种。调用方（控制面的 config.save、
    /// 配置同步的采纳）据此决定是否还要重启引擎：<see cref="ConfigReloadPlan.NeedsEngineRestart"/> 为真时本方法不应用，
    /// 只把结论带回。本机不在运行或处于待配对态时同样只带回结论——由调用方按重启路径处理。
    /// 返回的 Errors 非空表示被拒绝、未应用：配置未过统一校验，或任务之间存在跨任务冲突。
    /// </summary>
    public async Task<ConfigSaveResultDto> ApplyConfigAsync(ClusterConfig next, CancellationToken ct = default)
    {
        var result = new ConfigSaveResultDto { ConfigRevision = next.ConfigRevision };
        var (normalized, errors) = ConfigValidator.NormalizeAndValidate(Clone(next));
        result.ConfigRevision = normalized.ConfigRevision;
        foreach (var error in errors) result.Errors.Add(new FieldErrorDto("", error));
        if (result.Errors.Count > 0)
        {
            LastConfigApply = result;
            return result;
        }
        if (_providerHost is ISyncProviderHostEx jobValidator)
        {
            foreach (var conflict in jobValidator.ValidateJobSet(normalized))
                result.Errors.Add(new FieldErrorDto("SyncJobs", conflict));
            if (result.Errors.Count > 0)
            {
                LastConfigApply = result;
                return result;
            }
        }

        ClusterConfig current;
        NodeRole role;
        bool pendingPair;
        lock (_stateLock)
        {
            current = _cfg;
            role = _role;
            pendingPair = _pendingPair;
        }
        var plan = PlanConfigReload(current, normalized);
        if (plan.Tier == ConfigReloadTier.None)
        {
            // 行为没变（如只推进了修订号）：仍要记住新配置，之后的比较以它为基准
            _cfg = normalized;
            LastConfigApply = result;
            return result;
        }
        if (plan.NeedsEngineRestart || !IsRunning || pendingPair)
        {
            // 需要重建引擎（或本机此刻没有可热应用的引擎）：本方法未应用，由调用方走重启路径。
            // 用一条错误说明「未生效」——不应答里三个标志全 false 被误读成已热应用
            result.RestartRequired = plan.Tier == ConfigReloadTier.ServiceRestart;
            result.Errors.Add(new FieldErrorDto("", plan.NeedsEngineRestart
                ? $"该变更需要重启引擎才能生效（{string.Join("、", plan.Reasons)}）：本方法未应用，请经引擎重载路径处理"
                : "本机没有可热应用的引擎（未运行或待配对）：请经引擎启动路径生效"));
            LastConfigApply = result;
            return result;
        }

        // 启动协商还没落定（角色 Unknown）：任务运行时要以角色启动，此刻重载会让它们以「未决」角色起来。
        // 等协商落定再提交——协商窗 10s，加上协商出的首个变更收尾的余量
        if (!await WaitForNegotiationAsync().ConfigureAwait(false))
        {
            result.Errors.Add(new FieldErrorDto("", "引擎仍在启动协商中，配置暂未应用——请稍后重试（或等配置同步的重推）"));
            LastConfigApply = result;
            return result;
        }

        lock (_stateLock) role = _role; // 协商落定后角色可能已变
        var applyError = await SubmitAsync(new TransitionRequest
        {
            Kind = TransitionKind.ApplyConfig,
            Reason = plan.Tier == ConfigReloadTier.JobsOnly ? "同步任务变更（原地重载）" : "集群级配置热应用",
            FromRole = role,
            Config = normalized,
            Plan = plan,
        }).ConfigureAwait(false);
        if (applyError is not null) result.Errors.Add(new FieldErrorDto("", applyError));
        else
        {
            result.ProvidersReloadedOnly = plan.Tier == ConfigReloadTier.JobsOnly;
            result.EngineReloaded = false;
        }
        LastConfigApply = result;
        return result;
    }

    /// <summary>等启动协商落定（角色不再 Unknown）或引擎停止；超时返回 false。</summary>
    private async Task<bool> WaitForNegotiationAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(NegotiationWindowMs + 15_000);
        while (DateTime.UtcNow < deadline)
        {
            lock (_stateLock)
            {
                if (_role != NodeRole.Unknown) return true;
                if (!_running) return false;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>执行器上执行配置应用：与角色变更串行，任务运行时的重载不会撞上升主 / 降备对同一批运行时的操作。</summary>
    private async Task<string?> ApplyConfigTransitionAsync(TransitionContext ctx)
    {
        var next = ctx.Request.Config ?? throw new InvalidOperationException("配置应用请求缺少配置");
        var plan = ctx.Request.Plan ?? PlanConfigReload(_cfg, next);
        var jobsOnly = plan.Tier == ConfigReloadTier.JobsOnly;
        ctx.DeclareSteps(jobsOnly ? "应用配置" : "应用集群级配置", "重载任务运行时", "对齐受控服务");
        NodeRole role;
        lock (_stateLock) role = _role;
        ctx.Advance(1);
        _cfg = next; // 引用替换：各处按当前配置读的字段下一拍生效；也是之后分级比较的基准
        if (!jobsOnly)
            _log.Info($"集群级配置已热应用（{string.Join("、", plan.Reasons)}），引擎未重启、虚拟 IP 与心跳不受影响");
        ctx.Advance(2);
        if (_providerHost is ISyncProviderHostEx ex)
        {
            await ex.ReloadJobsAsync(next, role, ctx.Token).ConfigureAwait(false);
        }
        else
        {
            // 宿主不支持原地重载：退回到整份重建（运行中的任务会被短暂打断）
            lock (_stateLock) _providersBuilt = false;
            StartProvidersInBackground(role, "配置热应用");
        }
        ctx.Advance(3);
        if (role == NodeRole.Primary && !jobsOnly)
        {
            // 主机上新增的受控服务立即纳入管理（已在运行的是空操作）；被移出清单的服务不再受管，不去动它。
            // 这一步尊重变更令牌：热应用是可打断变更，安全动作（双主收敛 / 隔离自停）Preempt 时这里不能
            // 拖着 45s 的服务启动不放（打断后 ApplyConfig 会自动重跑、再次对齐），否则安全动作被白拖延一回
            await StartGuardedServicesAsync(ctx.Token).ConfigureAwait(false);
        }
        return null;
    }
}
