using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Gui.Services;

/// <summary>服务不可达的原因（规格 2/2 §6.4：未安装 / 已停止 / 无权限 / 超时）。</summary>
public enum ServiceDownReason
{
    /// <summary>已安装但当前没有在运行。</summary>
    NotRunning,
    /// <summary>本机没有安装 HotHA 服务。</summary>
    NotInstalled,
    /// <summary>服务正在启动，控制通道还没有就绪。</summary>
    Starting,
    /// <summary>控制台没有权限连接（未以管理员身份运行）。</summary>
    AccessDenied,
    /// <summary>连接上了或等待应答超时：服务没有在规定时间内回应。</summary>
    Timeout,
    Unknown,
}

/// <summary>
/// 服务不可达的完整说明。ReasonText / HowTo 是三段式的后两段，界面主指令只写第一段
/// （「无法连接本机 HotHA 服务，保护状态未知」）；Detail 是异常原文，只进「详细信息」折叠区。
/// </summary>
public sealed record ServiceFailure(ServiceDownReason Reason, string ReasonText, string HowTo, string? Detail)
{
    /// <summary>「{原因}。{怎么办}。」</summary>
    public string Explain() => $"{ReasonText}。{HowTo}。";

    public static ServiceFailure NotInstalled(string? detail = null) => new(
        ServiceDownReason.NotInstalled, "本机没有安装 HotHA 服务",
        "请先安装 HotHA；安装后控制台会自动连上", detail);

    public static ServiceFailure Stopped(string? detail = null) => new(
        ServiceDownReason.NotRunning, "HotHA 服务没有运行",
        "打开「服务」找到 HotHA 并启动，启动后状态会自动恢复", detail);

    public static ServiceFailure Starting(string? detail = null) => new(
        ServiceDownReason.Starting, "HotHA 服务正在启动，还没有准备好",
        "稍等片刻状态会自动显示", detail);

    public static ServiceFailure Denied(string? detail = null) => new(
        ServiceDownReason.AccessDenied, "控制台没有权限连接 HotHA 服务",
        "请关闭控制台，右键选择\"以管理员身份运行\"后重试", detail);

    public static ServiceFailure TimedOut(int timeoutMs, string? detail = null) => new(
        ServiceDownReason.Timeout, $"等待 {Math.Max(1, (int)Math.Round(timeoutMs / 1000.0))} 秒没有收到 HotHA 服务的回应",
        "请确认 HotHA 服务正在运行；持续出现时重启 HotHA 服务", detail);

    public static ServiceFailure Unknown(string? detail = null) => new(
        ServiceDownReason.Unknown, "无法连接 HotHA 服务",
        "请确认 HotHA 服务正在运行；持续出现时重新安装 HotHA", detail);
}

/// <summary>集群总状态（规格 2/2 §6.1 的状态目录）。徽标文字由 StateStyle.BadgeText 给出，别处不得另拼。</summary>
public enum ClusterState
{
    /// <summary>保护中。</summary>
    Protecting,
    /// <summary>保护中·需要注意：保护正常，但有任务中断 / 延迟 / 对端或见证异常等。</summary>
    Attention,
    /// <summary>维护模式：自动接管与自动回切已暂停。</summary>
    Maintenance,
    /// <summary>等待对端加入：本机已配置完成，另一台服务器还没加入。</summary>
    WaitingPeer,
    /// <summary>协商中：集群已启动，正在确定主备角色。</summary>
    Negotiating,
    /// <summary>未保护·引擎已停止。</summary>
    EngineStopped,
    /// <summary>未保护·服务未运行：连不上本机 HotHA 服务，状态未知。</summary>
    ServiceDown,
    /// <summary>未保护：虚拟 IP 当前不在任何节点上（被隔离 / 接管尚未完成 / 绑定失败），徽标文字带原因。</summary>
    NoVipHolder,
    /// <summary>未配置：还没有配置集群。</summary>
    Unconfigured,
}

/// <summary>节点卡健康点（规格 2/2 §6.2）。</summary>
public enum NodeCondition { Normal, Degraded, Lost, Maintenance, Unknown }

/// <summary>任务状态（规格 2/2 §6.3）。</summary>
public enum JobCondition
{
    Synced,
    Syncing,
    LagWarning,
    Broken,
    Paused,
    /// <summary>对端还没有加入，暂不能同步。</summary>
    WaitingPeer,
    /// <summary>尚未完成初始全量同步。</summary>
    Pending,
    /// <summary>集群引擎没有运行，任务不在工作。</summary>
    Stopped,
    Unknown,
}

/// <summary>告警级别。Notice 是知情性提示（维护剩余时间、等待自动回切），不计入「需要注意」的项数。</summary>
public enum AlertLevel { Notice = 0, Info = 1, Warning = 2, Error = 3 }

/// <summary>告警条上可以提供的动作（主窗口据枚举绑定到同一个命令）。</summary>
public enum AlertAction
{
    None,
    ViewJob,
    ForceTakeover,
    ExitMaintenance,
    ShowPairCode,
    StartEngine,
    Diagnose,
    RetryConnect,
    OpenLogs,
    RunSetup,
}

/// <summary>
/// 一条告警的三段式文案（规格 2/2 §6.1：「{发生了什么} · {系统正在做什么} · {你可以做什么}」）。
/// Doing 只写快照里确有依据的事实，不编造「正在自动重试」这类拿不到的信息。
/// </summary>
public sealed record AlertItem(AlertLevel Level, string What, string Doing, string YouCan,
    AlertAction Action = AlertAction.None, string? JobId = null)
{
    /// <summary>按钮文字（Action ≠ None 时）。</summary>
    public string ActionText => Action switch
    {
        AlertAction.ViewJob => "查看任务",
        AlertAction.ForceTakeover => "强制接管",
        AlertAction.ExitMaintenance => "退出维护模式",
        AlertAction.ShowPairCode => "出示配对码",
        AlertAction.StartEngine => "启动引擎",
        AlertAction.Diagnose => "诊断",
        AlertAction.RetryConnect => "重试",
        AlertAction.OpenLogs => "打开日志",
        AlertAction.RunSetup => "配置集群",
        _ => "",
    };

    public bool IsDangerousAction => Action == AlertAction.ForceTakeover;

    /// <summary>级别对应的色调与符号（颜色必须配图标或文字）。</summary>
    public (StatusTone Tone, StatusGlyph Glyph) Visual => Level switch
    {
        AlertLevel.Error => (StatusTone.Danger, StatusGlyph.Close),
        AlertLevel.Warning => (StatusTone.Warning, StatusGlyph.Alert),
        _ => (StatusTone.Primary, StatusGlyph.Info),
    };

    /// <summary>单行合并文案：非空的三段用「 · 」连接（服务连不上时只有「发生了什么」与「怎么办」两段）。</summary>
    public string Text => string.Join(" · ", new[] { What, Doing, YouCan }.Where(part => !string.IsNullOrEmpty(part)));
}

/// <summary>节点卡「详情」里的一行只读属性。值允许折行。</summary>
public sealed record DetailRow(string Name, string Value);

/// <summary>一张网卡的本机事实（NicSnapshot 采集，映射器只读）。</summary>
public sealed record NicFact(string Adapter, string Ip, int Prefix, bool Up, bool Virtual);

/// <summary>本机网卡清单的只读快照。由后台线程定期采集并缓存（规格 GUI-37：网卡枚举不在界面线程做）。</summary>
public sealed class NicSnapshot
{
    public IReadOnlyList<NicFact> Facts { get; }
    public DateTime TakenAt { get; }

    public NicSnapshot(IReadOnlyList<NicFact> facts, DateTime takenAt)
    {
        Facts = facts;
        TakenAt = takenAt;
    }

    /// <summary>空清单（尚未采集或采集失败）。</summary>
    public static NicSnapshot Empty { get; } = new(Array.Empty<NicFact>(), DateTime.MinValue);

    /// <summary>地址所在网卡名；找不到返回 null。</summary>
    public string? AdapterOf(string? ip) => string.IsNullOrEmpty(ip)
        ? null
        : Facts.FirstOrDefault(f => string.Equals(f.Ip, ip, StringComparison.OrdinalIgnoreCase))?.Adapter;

    public NicFact? FindAdapter(string name) =>
        Facts.FirstOrDefault(f => string.Equals(f.Adapter, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>节点卡的展示模型：只陈述这台机器自己的事实，不写「本机 / 对端持有」这类相对说法（UX-03）。</summary>
public sealed record NodeView(
    bool IsSelf,
    string Name,
    bool RoleVisible,
    string RoleText,
    StatusTone RoleTone,
    NodeCondition Condition,
    string ConditionText,
    string VipText,
    bool VipHeld,
    int? Cpu,
    int? Mem,
    int? Disk,
    double? DiskFreeGb,
    /// <summary>没有占用率数据时的占位文字（本机「暂无采样」，对端「未上报」）。</summary>
    string MeterUnknownText,
    string NicLabel,
    string NicName,
    string NicState,
    bool NicAlert,
    string TaskSummary,
    bool Dim,
    IReadOnlyList<DetailRow> Details)
{
    public StatusTone ConditionTone => Condition switch
    {
        NodeCondition.Normal => StatusTone.Success,
        NodeCondition.Degraded => StatusTone.Warning,
        NodeCondition.Lost => StatusTone.Danger,
        NodeCondition.Maintenance => StatusTone.Maintenance,
        _ => StatusTone.Muted,
    };
}

/// <summary>同步任务在任务表 / 详情面板里的展示模型。</summary>
public sealed record JobView(
    string Id,
    string Name,
    SyncKind Kind,
    string KindText,
    bool Enabled,
    JobCondition Condition,
    string StatusText,
    string LagText,
    string QueueText,
    string LastSyncText,
    /// <summary>状态说明（规格 §6.3 的说明模板）。</summary>
    string DetailText,
    string? LastError,
    IReadOnlyList<DetailRow> Parameters,
    SyncJobDefinition Definition,
    SyncJobStatus? Raw)
{
    public StatusTone Tone => Condition switch
    {
        JobCondition.Synced => StatusTone.Success,
        JobCondition.Syncing => StatusTone.Primary,
        JobCondition.LagWarning => StatusTone.Warning,
        JobCondition.Broken => StatusTone.Danger,
        JobCondition.WaitingPeer => StatusTone.Muted,
        _ => StatusTone.Unconfigured,
    };

    public StatusGlyph Glyph => Condition switch
    {
        JobCondition.Synced => StatusGlyph.Check,
        JobCondition.Syncing => StatusGlyph.Spin,
        JobCondition.LagWarning => StatusGlyph.Alert,
        JobCondition.Broken => StatusGlyph.Close,
        JobCondition.WaitingPeer => StatusGlyph.Circle,
        _ => StatusGlyph.Pause,
    };
}

/// <summary>两张节点卡之间的链路带。</summary>
public sealed record LinkView(
    string HeartbeatText,
    string SyncText,
    /// <summary>连线（心跳）色调；Muted = 心跳没有建立，不画数据箭头。</summary>
    StatusTone Tone,
    /// <summary>true = 数据从本机流向对端（本机是主节点）。</summary>
    bool DataFromSelf,
    string Caption,
    /// <summary>同步状态文字的色调。</summary>
    StatusTone SyncTone);

/// <summary>集群总状态的展示模型：命令栏徽标 / 一句话状态 / 告警 / 两张节点卡 / 链路带 / 四个指标 / 任务表，全部由映射器一次算出。</summary>
public sealed record ClusterViewState(
    ClusterState State,
    string BadgeText,
    StatusTone Tone,
    StatusGlyph Glyph,
    string Summary,
    IReadOnlyList<AlertItem> Alerts,
    NodeView Self,
    NodeView Peer,
    LinkView Link,
    IReadOnlyList<MetricView> Metrics,
    IReadOnlyList<JobView> Jobs,
    string RoleText,
    string EngineText,
    bool ServiceUp,
    bool EngineRunning,
    bool PeerAlive,
    bool Paused,
    bool InMaintenance,
    bool TransitionInProgress,
    /// <summary>连不上服务时的原因与办法（三段式的后两段）；服务在线时为 null。</summary>
    ServiceFailure? Failure,
    /// <summary>受控服务的当前状态（新版服务在快照里给出；旧版不填时为空清单）。</summary>
    IReadOnlyList<GuardedServiceStatusDto> LiveServices)
{
    /// <summary>真正需要人处理或知情的告警（不含 Notice / Info）。</summary>
    public IReadOnlyList<AlertItem> Problems => Alerts.Where(a => a.Level >= AlertLevel.Warning).ToList();

    public SeverityKind Severity => State switch
    {
        ClusterState.ServiceDown or ClusterState.EngineStopped or ClusterState.NoVipHolder => SeverityKind.Unprotected,
        ClusterState.Attention => SeverityKind.Attention,
        ClusterState.Maintenance => SeverityKind.Maintenance,
        ClusterState.WaitingPeer => SeverityKind.WaitingPeer,
        ClusterState.Negotiating => SeverityKind.Negotiating,
        ClusterState.Protecting => SeverityKind.Protecting,
        _ => SeverityKind.Unconfigured,
    };
}

/// <summary>严重度分档（规格 §6.1：未保护 &gt; 需要注意 &gt; 维护模式 &gt; 等待对端加入 &gt; 协商中 &gt; 保护中 &gt; 未配置）。</summary>
public enum SeverityKind { Unprotected = 5, Attention = 4, Maintenance = 3, WaitingPeer = 2, Negotiating = 1, Protecting = 0, Unconfigured = -1 }

/// <summary>
/// 状态映射器（规格 2/2 §6.4）：把控制管道的快照 + 集群配置 + 连接结果映射成界面用的展示模型。
/// 纯函数集中在一处：英文枚举名（Primary / Standby / Negotiating / Error / CaughtUp …）在这里换成中文，
/// 未知值显示「状态未知」，不出界面。新增的快照字段（Transition、Isolated、PeerInMaintenance …）缺省为 null / false
/// 时按「没有这件事」处理，不据此把状态判成异常。界面线程外也可调用（无任何界面依赖）。
/// </summary>
public static class ClusterStatusMapper
{
    /// <summary>同步延迟的告警线（秒），与回切门控「追平」同一判据。</summary>
    public const int LagWarnSeconds = 5;

    /// <summary>
    /// 完整映射。
    /// snap=null 表示连不上服务（failure 给出原因）；cfg=null 表示本机没有集群配置。
    /// nics 为本机网卡清单（只影响本机卡的网卡行与详情），now 为取当前时间点（便于测试）。
    /// </summary>
    public static ClusterViewState Map(ClusterStatusSnapshot? snap, ClusterConfig? cfg, ServiceFailure? failure,
        NicSnapshot? nics, DateTime now, string machineName)
    {
        var serviceUp = snap is not null;
        var configured = cfg is not null;
        var jobs = MapJobs(snap, cfg, serviceUp, now);
        var alerts = new List<AlertItem>();

        ClusterState state;
        string badge;
        StatusTone tone;
        StatusGlyph glyph;
        string summary;

        var engineRunning = snap?.EngineRunning == true;
        var pendingPair = string.Equals(snap?.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase);
        var vipText = snap?.Vip ?? "";

        if (!configured)
        {
            state = ClusterState.Unconfigured;
            (badge, tone, glyph) = ("未配置", StatusTone.Unconfigured, StatusGlyph.Circle);
            summary = "还没有配置集群";
            alerts.Add(new AlertItem(AlertLevel.Notice, "还没有配置集群", "配置完成后 HotHA 才开始保护业务", "运行「配置集群」",
                AlertAction.RunSetup));
        }
        else if (snap is null)
        {
            state = ClusterState.ServiceDown;
            (badge, tone, glyph) = ("未保护·服务未运行", StatusTone.Danger, StatusGlyph.Close);
            summary = "无法连接本机 HotHA 服务，保护状态未知";
        }
        else if (!engineRunning)
        {
            state = ClusterState.EngineStopped;
            (badge, tone, glyph) = ("未保护·引擎已停止", StatusTone.Danger, StatusGlyph.Pause);
            summary = "集群引擎已停止，虚拟 IP 和数据同步都没有在保护";
            alerts.Add(new AlertItem(AlertLevel.Error, "集群引擎已停止", "虚拟 IP 和数据同步都没有在保护", "启动引擎后恢复",
                AlertAction.StartEngine));
        }
        else if (pendingPair)
        {
            state = ClusterState.WaitingPeer;
            (badge, tone, glyph) = ("等待对端加入", StatusTone.Warning, StatusGlyph.Link);
            summary = "本机已配置完成，等待另一台服务器加入 · 虚拟 IP 尚未对外提供";
            alerts.Add(new AlertItem(AlertLevel.Warning, "本机已配置完成，等待另一台服务器加入", "虚拟 IP 尚未对外提供",
                "在另一台服务器上运行 HotHA 控制台，选择「加入现有集群」", AlertAction.ShowPairCode));
        }
        else
        {
            var negotiating = string.Equals(snap.EngineState, "Negotiating", StringComparison.OrdinalIgnoreCase)
                || snap.MyRole == NodeRole.Unknown;
            if (negotiating)
            {
                state = ClusterState.Negotiating;
                (badge, tone, glyph) = ("协商中", StatusTone.Primary, StatusGlyph.Spin);
                summary = "集群已启动，正在确定主备角色…";
            }
            else
            {
                // 虚拟 IP 配置了却没有任何节点持有：业务此刻没有在保护（按引擎给出的持有情况判断）。
                // 对端失联后它最后一次自报的「持有」只是陈旧值——节点已经不在了，虚拟 IP 不可能还在它上面提供服务。
                var nobodyHoldsVip = !string.IsNullOrEmpty(vipText) && !snap.VipHeld && !(snap.PeerAlive && snap.PeerVipHeld == true);
                if (nobodyHoldsVip)
                {
                    state = ClusterState.NoVipHolder;
                    tone = StatusTone.Danger;
                    glyph = StatusGlyph.Alert;
                    badge = snap.Isolated ? "未保护·已被网络隔离"
                        : snap.MyRole == NodeRole.Standby ? "未保护·尚未接管"
                        : "未保护·虚拟 IP 未绑定";
                    summary = $"虚拟 IP {vipText} 当前不在任何节点上，业务没有在保护";
                }
                else
                {
                    // 问题清单先于结论：有 Warning 及以上的问题就是「需要注意」
                    state = ClusterState.Protecting;
                    (badge, tone, glyph) = ("保护中", StatusTone.Success, StatusGlyph.Check);
                    summary = ProtectingSummary(snap, cfg, machineName);
                }
            }
        }

        AddSnapshotAlerts(alerts, snap, cfg, state, now);

        // 「需要注意」取决于问题清单；维护模式叠加在保护中之上时徽标取维护模式（严重度更高）
        if (state == ClusterState.Protecting)
        {
            var problems = alerts.Count(a => a.Level >= AlertLevel.Warning);
            if (problems > 0)
            {
                state = ClusterState.Attention;
                (badge, tone, glyph) = ("保护中·需要注意", StatusTone.Warning, StatusGlyph.Alert);
                var top = alerts.Where(a => a.Level >= AlertLevel.Warning).OrderByDescending(a => (int)a.Level).First();
                summary = $"保护正常，但有 {problems} 项需要注意：{top.What}";
            }
        }
        if (snap is { InMaintenance: true } && (int)SeverityOf(state) < (int)SeverityKind.Maintenance)
        {
            state = ClusterState.Maintenance;
            (badge, tone, glyph) = ("维护模式", StatusTone.Maintenance, StatusGlyph.Wrench);
            summary = snap.InMaintenanceUntilLocal is { } until
                ? $"自动接管已暂停，{RemainingText(until, now)} · 其他功能正常"
                : "自动接管已暂停，直到手动退出 · 其他功能正常";
        }

        var self = MapSelf(snap, cfg, serviceUp, jobs, nics ?? NicSnapshot.Empty, machineName, now);
        var peer = MapPeer(snap, cfg, serviceUp, cfg?.SyncJobs?.Count(j => j.Enabled) ?? 0, now);

        return new ClusterViewState(
            State: state,
            BadgeText: badge,
            Tone: tone,
            Glyph: glyph,
            Summary: summary,
            Alerts: alerts.OrderByDescending(a => (int)a.Level).ToList(),
            Self: self,
            Peer: peer,
            Link: MapLink(snap, serviceUp, pendingPair, jobs),
            Metrics: MapMetrics(snap, cfg, serviceUp, jobs),
            Jobs: jobs,
            RoleText: RoleText(snap?.MyRole ?? NodeRole.Unknown, serviceUp),
            EngineText: engineRunning ? "运行中" : serviceUp ? "已停止" : "未知",
            ServiceUp: serviceUp,
            EngineRunning: engineRunning,
            PeerAlive: snap?.PeerAlive == true,
            Paused: jobs.Count > 0 && jobs.Where(j => j.Enabled).All(j => j.Condition == JobCondition.Paused),
            InMaintenance: snap?.InMaintenance == true,
            TransitionInProgress: !string.IsNullOrEmpty(snap?.Transition),
            Failure: snap is null ? failure : null,
            LiveServices: snap?.GuardedServices ?? new List<GuardedServiceStatusDto>());
    }

    // ============ 状态目录的取名 ============

    /// <summary>状态目录：徽标文字 / 色调 / 符号。验收项「徽标文字取自状态目录」以本表为准。</summary>
    public static IReadOnlyList<string> CatalogBadgeTexts { get; } = new[]
    {
        "保护中", "保护中·需要注意", "维护模式", "等待对端加入", "协商中",
        "未保护·引擎已停止", "未保护·服务未运行", "未配置",
    };

    public static string RoleText(NodeRole role, bool serviceUp = true) => role switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => serviceUp ? "角色未知" : "状态未知",
    };

    public static string HealthText(NodeHealth health) => health switch
    {
        NodeHealth.Online => "正常",
        NodeHealth.Degraded => "降级",
        _ => "失联",
    };

    /// <summary>回切原因（FailoverReason 枚举名）转中文；未知值原样返回（向前兼容新增枚举）。</summary>
    public static string FailoverReasonText(string? reason) => reason switch
    {
        null or "" => "切换",
        "StartupNegotiation" => "启动协商",
        "HeartbeatTimeout" => "心跳超时",
        "WeakArbitration" => "无见证接管",
        "WitnessArbitration" => "见证确认接管",
        "ManualCommand" => "手动切换",
        "ForceCommand" => "强制接管",
        "AutoFailback" => "自动回切",
        "PeerDirected" => "对端指令",
        "DualPrimaryResolution" => "双主收敛",
        "NicError" => "网卡故障",
        "AppFailure" => "受控服务反复故障",
        _ => reason,
    };

    public static string KindText(SyncKind kind) => kind switch
    {
        SyncKind.MySql => "MySQL",
        SyncKind.SqlServer => "SQL Server",
        SyncKind.PostgreSql => "PostgreSQL",
        SyncKind.Files => "文件目录",
        _ => "未知类型",
    };

    public static string JobName(SyncJobDefinition job) =>
        string.IsNullOrEmpty(job.Name) ? KindText(job.Kind) : job.Name;

    // ============ 文案工具 ============

    /// <summary>「刚刚 / N 分钟前 / N 小时前 / N 天前」。</summary>
    public static string AgoText(DateTime t, DateTime now)
    {
        var span = now - t;
        if (span.TotalSeconds < 60) return "刚刚";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        return $"{(int)span.TotalDays} 天前";
    }

    /// <summary>「剩余 N 小时 M 分钟」；已过期返回「即将到期」。</summary>
    public static string RemainingText(DateTime until, DateTime now)
    {
        var span = until - now;
        if (span.TotalSeconds <= 30) return "即将到期";
        if (span.TotalMinutes < 60) return $"剩余 {(int)Math.Ceiling(span.TotalMinutes)} 分钟";
        var h = (int)span.TotalHours;
        var m = span.Minutes;
        return m == 0 ? $"剩余 {h} 小时" : $"剩余 {h} 小时 {m} 分钟";
    }

    /// <summary>运行时长：「3 天 2 小时 14 分」。</summary>
    public static string DurationText(long totalSeconds)
    {
        if (totalSeconds < 0) totalSeconds = 0;
        var t = TimeSpan.FromSeconds(totalSeconds);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} 天 {t.Hours} 小时 {t.Minutes} 分";
        if (t.TotalHours >= 1) return $"{t.Hours} 小时 {t.Minutes} 分";
        return $"{t.Minutes} 分 {t.Seconds} 秒";
    }

    /// <summary>相对完整性判定用的首句：取到第一个句号 / 分号 / 换行为止，最多 80 字。</summary>
    public static string FirstSentence(string? text, int max = 80)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text!.Trim();
        var end = s.IndexOfAny(new[] { '。', '；', '\r', '\n' });
        if (end >= 0) s = s[..end];
        s = s.TrimEnd('，', ',', ';', ';');
        return s.Length <= max ? s : s[..max] + "…";
    }

    // ============ 内部：一句话状态 ============

    private static string ProtectingSummary(ClusterStatusSnapshot snap, ClusterConfig? cfg, string machineName)
    {
        var self = SelfName(snap, cfg, machineName);
        var peerLabel = snap.PeerAlive ? "对端在线" : "对端失联";
        if (snap.MyRole == NodeRole.Primary)
        {
            var vipPart = string.IsNullOrEmpty(snap.Vip) ? "虚拟 IP 未配置" : $"虚拟 IP {snap.Vip} 在本机";
            return $"主节点 {self} · {vipPart} · {peerLabel} · 同步正常";
        }
        var vip = snap.PeerVipHeld == true
            ? (string.IsNullOrEmpty(snap.Vip) ? "虚拟 IP 未配置" : $"虚拟 IP {snap.Vip} 在对端")
            : "虚拟 IP 状态未知";
        return $"备节点 {self} · {vip} · {peerLabel}";
    }

    private static string SelfName(ClusterStatusSnapshot? snap, ClusterConfig? cfg, string machineName)
    {
        var n = snap?.SelfName;
        if (string.IsNullOrWhiteSpace(n)) n = cfg?.Self?.Name;
        return string.IsNullOrWhiteSpace(n) ? machineName : n!;
    }

    private static string PeerName(ClusterStatusSnapshot? snap, ClusterConfig? cfg)
    {
        var n = snap?.PeerName;
        if (string.IsNullOrWhiteSpace(n)) n = cfg?.Peer?.Name;
        if (string.IsNullOrWhiteSpace(n)) n = cfg?.Peer?.PeerAddress;
        return n ?? "";
    }

    private static SeverityKind SeverityOf(ClusterState state) => state switch
    {
        ClusterState.ServiceDown or ClusterState.EngineStopped or ClusterState.NoVipHolder => SeverityKind.Unprotected,
        ClusterState.Attention => SeverityKind.Attention,
        ClusterState.WaitingPeer => SeverityKind.WaitingPeer,
        ClusterState.Negotiating => SeverityKind.Negotiating,
        ClusterState.Unconfigured => SeverityKind.Unconfigured,
        _ => SeverityKind.Protecting,
    };

    // ============ 内部：告警清单 ============

    private static void AddSnapshotAlerts(List<AlertItem> alerts, ClusterStatusSnapshot? snap, ClusterConfig? cfg,
        ClusterState state, DateTime now)
    {
        if (snap is null) return;
        var peer = PeerName(snap, cfg);
        var peerLabel = string.IsNullOrEmpty(peer) ? "另一台服务器" : peer;
        var pendingPair = state == ClusterState.WaitingPeer || string.Equals(snap.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase);

        // 隔离自停：最严重，排最前
        if (snap.Isolated)
            alerts.Add(new AlertItem(AlertLevel.Error, "本机可能已被网络隔离", "为防止两台服务器同时对外服务，本机已停止受控服务并释放虚拟 IP",
                "检查本机网线与交换机；网络恢复后会自动重新提供服务"));

        if (snap.EngineRunning && !snap.Isolated)
        {
            // 协商中（角色未定）的几秒里虚拟 IP 同样没人持有：这是过程的一部分，不当故障报
            var negotiating = snap.MyRole == NodeRole.Unknown;
            if (!snap.VipHeld && !(snap.PeerAlive && snap.PeerVipHeld == true) && !string.IsNullOrEmpty(snap.Vip) && !pendingPair && !negotiating)
            {
                alerts.Add(new AlertItem(AlertLevel.Error, $"虚拟 IP {snap.Vip} 当前不在任何节点上", "业务没有在保护",
                    snap.MyRole == NodeRole.Standby && !snap.PeerAlive ? "确认另一台服务器已关机后，可以强制接管" : "打开日志查看原因",
                    snap.MyRole == NodeRole.Standby && !snap.PeerAlive && string.IsNullOrEmpty(snap.Transition)
                        ? AlertAction.ForceTakeover : AlertAction.OpenLogs));
            }

            // 对端失联
            if (!snap.PeerAlive && !pendingPair)
            {
                var lastSeen = snap.PeerLastSeenLocal is { } seen ? $"（最近心跳 {seen:HH:mm:ss}，{AgoText(seen, now)}）" : "";
                if (snap.MyRole == NodeRole.Primary)
                {
                    var isolatedRisk = snap.WitnessReachable == false;
                    alerts.Add(new AlertItem(isolatedRisk ? AlertLevel.Error : AlertLevel.Warning,
                        $"与另一台服务器 {peerLabel} 的连接中断{lastSeen}",
                        isolatedRisk ? "见证地址也不可达，可能发生了网络隔离" : "本机继续作为主节点提供服务",
                        "检查另一台服务器与网络连接"));
                }
                else
                {
                    var doing = !string.IsNullOrEmpty(snap.Transition) ? snap.Transition!
                        : !string.IsNullOrEmpty(snap.TakeoverBlockedReason) ? $"自动接管暂缓：{snap.TakeoverBlockedReason!}"
                        : "本机还没有接管，正在确认是否满足接管条件";
                    alerts.Add(new AlertItem(AlertLevel.Error, $"另一台服务器 {peerLabel} 失联{lastSeen}", doing,
                        "确认它已关机或断网后，可以强制接管",
                        string.IsNullOrEmpty(snap.Transition) ? AlertAction.ForceTakeover : AlertAction.None));
                }
            }
            else if (!string.IsNullOrEmpty(snap.TakeoverBlockedReason))
            {
                alerts.Add(new AlertItem(AlertLevel.Warning, "自动接管被阻断", snap.TakeoverBlockedReason!, "按原因处理后会自动重试"));
            }

            if (!string.IsNullOrEmpty(snap.Transition))
                alerts.Add(new AlertItem(AlertLevel.Info, "正在变更角色", snap.Transition!, "变更完成前，切换与维护操作暂不可用"));

            if (!string.IsNullOrEmpty(snap.TransitionError))
                alerts.Add(new AlertItem(AlertLevel.Warning, "最近一次角色变更没有完成", snap.TransitionError!, "打开日志查看原因", AlertAction.OpenLogs));

            if (!string.IsNullOrEmpty(snap.FailbackGate))
                alerts.Add(new AlertItem(AlertLevel.Notice, "正在等待自动回切", snap.FailbackGate!, "条件满足后自动回切"));

            if (snap.ProtocolCompatible == false)
                alerts.Add(new AlertItem(AlertLevel.Warning, "两台服务器的 HotHA 版本不一致", "计划内切换已被拒绝", "请先把两台服务器升级到同一版本"));

            if (snap.PeerAlive && snap.WitnessReachable == false)
            {
                var addr = snap.WitnessAddress ?? cfg?.Heartbeat.WitnessAddress ?? "见证地址";
                alerts.Add(new AlertItem(AlertLevel.Warning, $"见证地址 {addr} 不可达", "发生心跳中断时无法确认是否可以接管，自动接管会被暂缓",
                    "检查见证地址是否可以 ping 通"));
            }

            if (snap.DiskPercent is int disk && (cfg?.DiskWarnPercent ?? 0) > 0 && disk >= cfg!.DiskWarnPercent)
                alerts.Add(new AlertItem(AlertLevel.Warning, $"本机系统盘已用 {disk}%", $"超过告警线 {cfg!.DiskWarnPercent}%，同步缓存可能写满", "清理系统盘空间"));
        }

        // 任务：中断（错误）在前，延迟告警（注意）在后
        var broken = snap.Jobs?.Where(j => string.Equals(j.State, "Error", StringComparison.OrdinalIgnoreCase)).ToList() ?? new();
        foreach (var j in broken)
        {
            var name = JobDisplayName(j, cfg);
            var reason = FirstSentence(j.LastError);
            alerts.Add(new AlertItem(AlertLevel.Error, $"{name} 同步中断",
                string.IsNullOrEmpty(reason) ? "任务已停止同步" : $"最近错误：{reason}",
                "查看任务详情", AlertAction.ViewJob, j.JobId));
        }
        var lagging = snap.Jobs?
            .Where(j => j.LagSeconds is int lag && lag > LagWarnSeconds
                && !string.Equals(j.State, "Error", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(j.State, "Paused", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new();
        foreach (var j in lagging)
        {
            var name = JobDisplayName(j, cfg);
            alerts.Add(new AlertItem(AlertLevel.Warning, $"{name} 同步延迟 {j.LagSeconds} 秒", $"超过 {LagWarnSeconds} 秒告警线",
                "查看任务详情", AlertAction.ViewJob, j.JobId));
        }

        if (snap.InMaintenance)
            alerts.Add(new AlertItem(AlertLevel.Notice, "维护模式：自动接管与自动回切已暂停",
                snap.InMaintenanceUntilLocal is { } until ? RemainingText(until, now) : "直到手动退出",
                "维护完成后手动退出", AlertAction.ExitMaintenance));
    }

    private static string JobDisplayName(SyncJobStatus status, ClusterConfig? cfg)
    {
        var def = cfg?.SyncJobs?.FirstOrDefault(j => j.Id == status.JobId);
        return def is null ? "同步任务" : JobName(def);
    }

    // ============ 内部：节点卡 ============

    private static NodeView MapSelf(ClusterStatusSnapshot? snap, ClusterConfig? cfg, bool serviceUp,
        IReadOnlyList<JobView> jobs, NicSnapshot nics, string machineName, DateTime now)
    {
        var details = new List<DetailRow>();
        var name = SelfName(snap, cfg, machineName);
        var role = snap?.MyRole ?? NodeRole.Unknown;
        var roleText = serviceUp ? RoleText(role) : "状态未知";
        var negotiating = serviceUp && snap!.EngineRunning
            && (string.Equals(snap.EngineState, "Negotiating", StringComparison.OrdinalIgnoreCase) || role == NodeRole.Unknown);
        // 连不上服务时快照为空：虚拟 IP 以配置为准并注明状态未知，不能说成「未配置」
        var vip = !string.IsNullOrEmpty(snap?.Vip) ? snap!.Vip : cfg?.Vip?.Ip ?? "";

        NodeCondition condition;
        string conditionText;
        if (!serviceUp) { condition = NodeCondition.Unknown; conditionText = "暂时读不到状态"; }
        else if (snap!.Isolated) { condition = NodeCondition.Degraded; conditionText = "已隔离：为防止脑裂已停止服务"; }
        else if (snap.InMaintenance)
        {
            condition = NodeCondition.Maintenance;
            conditionText = snap.InMaintenanceUntilLocal is { } until ? $"维护中，{RemainingText(until, now)}" : "维护中，直到手动退出";
        }
        else if (!snap.EngineRunning) { condition = NodeCondition.Unknown; conditionText = "未运行"; }
        else if (snap.MyHealth == NodeHealth.Degraded)
        {
            var errCount = jobs.Count(j => j.Condition == JobCondition.Broken);
            condition = NodeCondition.Degraded;
            conditionText = errCount > 0 ? $"降级：{errCount} 个任务同步失败"
                : snap.MyRole == NodeRole.Primary && !snap.VipHeld ? "降级：虚拟 IP 未绑定"
                : "降级：存在需要处理的告警";
        }
        else { condition = NodeCondition.Normal; conditionText = "正常"; }

        var vipHeld = snap?.VipHeld == true;
        var vipText = string.IsNullOrEmpty(vip) ? "未配置虚拟 IP"
            : snap is null ? $"虚拟 IP {vip}（状态未知）"
            : vipHeld ? $"持有虚拟 IP {vip}" : "未持有虚拟 IP";

        // 绑定的网卡：虚拟 IP 的主 / 备网卡 + 心跳地址所在网卡。本机卡只陈述这些网卡自己的状态。
        var bound = new List<string>();
        void AddBound(string? nicName)
        {
            if (string.IsNullOrWhiteSpace(nicName)) return;
            if (bound.Any(b => string.Equals(b, nicName, StringComparison.OrdinalIgnoreCase))) return;
            bound.Add(nicName!);
        }
        AddBound(cfg?.Vip?.AdapterName);
        AddBound(cfg?.Vip?.FailoverAdapterName);
        AddBound(nics.AdapterOf(cfg?.Self?.LocalAddress));
        foreach (var link in cfg?.Heartbeat?.ExtraLinks ?? new List<HeartbeatLink>()) AddBound(nics.AdapterOf(link.LocalAddress));

        string nicLabel = "网卡", nicName = "—", nicState = "";
        var nicAlert = false;
        var faceNic = cfg?.Vip?.AdapterName;
        if (string.IsNullOrWhiteSpace(faceNic)) faceNic = nics.AdapterOf(cfg?.Self?.LocalAddress);
        if (!string.IsNullOrWhiteSpace(faceNic))
        {
            nicName = faceNic!;
            var fact = nics.FindAdapter(nicName);
            nicState = fact is null ? "（缺失）" : fact.Up ? "（已连接）" : "（已断开）";
            nicAlert = fact is null || !fact.Up;
            nicLabel = string.Equals(cfg?.Vip?.AdapterName, nicName, StringComparison.OrdinalIgnoreCase) ? "虚拟 IP 网卡" : "心跳网卡";
        }

        foreach (var b in bound)
        {
            var fact = nics.FindAdapter(b);
            var state = fact is null ? "缺失" : fact.Up ? "已连接" : "已断开";
            details.Add(new DetailRow(b, state));
        }
        var others = nics.Facts.Select(f => f.Adapter).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(a => !bound.Any(b => string.Equals(b, a, StringComparison.OrdinalIgnoreCase))).ToList();
        if (others.Count > 0)
            details.Add(new DetailRow("其他", $"{string.Join("、", others)}（{others.Count} 张）"));

        details.InsertRange(0, new[]
        {
            new DetailRow("名称", name),
            new DetailRow("角色", roleText),
            new DetailRow("健康", conditionText),
            new DetailRow("引擎", snap is null ? "暂时读不到状态" : snap.EngineRunning ? "运行中" : "已停止"),
            new DetailRow("维护", snap?.InMaintenance == true
                ? (snap.InMaintenanceUntilLocal is { } u ? $"维护中，{RemainingText(u, now)}" : "维护中，直到手动退出")
                : "否"),
            new DetailRow("心跳地址", string.IsNullOrEmpty(cfg?.Self?.LocalAddress) ? "未配置" : $"{cfg!.Self.LocalAddress}:{cfg.Heartbeat.Port}"),
            new DetailRow("最近心跳", snap?.PeerLastSeenLocal is { } s ? $"{s:yyyy-MM-dd HH:mm:ss}（{AgoText(s, now)}）" : "还没有收到对端心跳"),
            new DetailRow("丢包率", snap is null || snap.PeerPacketLoss < 0 ? "未知" : snap.PeerPacketLoss.ToString("P1")),
            new DetailRow("虚拟 IP", string.IsNullOrEmpty(vip) ? "未配置" : vip),
        });
        details.Add(new DetailRow("CPU", snap?.CpuPercent is int c1 ? $"{c1}%" : "暂无采样"));
        details.Add(new DetailRow("内存", snap?.MemPercent is int m1 ? $"{m1}%" : "暂无采样"));
        details.Add(new DetailRow("系统盘", snap?.DiskPercent is int d1
            ? (snap!.DiskFreeGb is double free ? $"{d1}%（剩余 {free:F1} GB）" : $"{d1}%") : "暂无采样"));
        details.Add(new DetailRow("控制台版本", $"HotHA {AppInfo.DisplayVersion}"));

        var enabled = jobs.Where(j => j.Enabled).ToList();
        return new NodeView(
            IsSelf: true,
            Name: name,
            RoleVisible: serviceUp && snap?.EngineRunning == true,
            RoleText: negotiating ? "协商中" : roleText,
            RoleTone: negotiating ? StatusTone.Muted : role == NodeRole.Primary ? StatusTone.Primary : StatusTone.Maintenance,
            Condition: condition,
            ConditionText: conditionText,
            VipText: vipText,
            VipHeld: vipHeld,
            Cpu: snap?.CpuPercent,
            Mem: snap?.MemPercent,
            Disk: snap?.DiskPercent,
            DiskFreeGb: snap?.DiskFreeGb,
            MeterUnknownText: "暂无采样",
            NicLabel: nicLabel,
            NicName: nicName,
            NicState: nicState,
            NicAlert: nicAlert,
            TaskSummary: TaskSummary(enabled.Count, enabled, serviceUp),
            Dim: !serviceUp,
            Details: details);
    }

    private static NodeView MapPeer(ClusterStatusSnapshot? snap, ClusterConfig? cfg, bool serviceUp, int enabledJobCount, DateTime now)
    {
        var details = new List<DetailRow>();
        var addr = cfg?.Peer?.PeerAddress ?? "";
        var name = PeerName(snap, cfg);
        var joined = !string.IsNullOrEmpty(addr);
        if (string.IsNullOrEmpty(name)) name = "对端（未加入）";

        NodeCondition condition;
        string conditionText;
        var role = snap?.PeerRole ?? NodeRole.Unknown;
        var pendingPair = string.Equals(snap?.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase);
        var peerAlive = snap?.PeerAlive == true;
        if (!serviceUp) { condition = NodeCondition.Unknown; conditionText = "暂时读不到状态"; }
        else if (!joined || pendingPair) { condition = NodeCondition.Unknown; conditionText = "等待加入"; }
        else if (!snap!.EngineRunning) { condition = NodeCondition.Unknown; conditionText = "尚未探测"; }
        else if (!peerAlive) { condition = NodeCondition.Lost; conditionText = "失联"; }
        else if (snap.PeerInMaintenance == true) { condition = NodeCondition.Maintenance; conditionText = "维护中"; }
        else if (snap.PeerHealth == NodeHealth.Degraded) { condition = NodeCondition.Degraded; conditionText = "降级"; }
        else { condition = NodeCondition.Normal; conditionText = "正常"; }

        var vip = !string.IsNullOrEmpty(snap?.Vip) ? snap!.Vip : cfg?.Vip?.Ip ?? "";
        var peerVip = snap?.PeerVipHeld;
        // 失联的对端只保留「失联前」的自报：它最后一次说自己持有，不代表虚拟 IP 现在还在它上面
        var vipText = string.IsNullOrEmpty(vip) ? "未配置虚拟 IP"
            : snap is null ? $"虚拟 IP {vip}（状态未知）"
            : condition == NodeCondition.Unknown && (conditionText == "等待加入" || conditionText == "尚未探测") ? "未持有虚拟 IP"
            : peerVip == true ? (condition == NodeCondition.Lost ? $"失联前持有虚拟 IP {vip}" : $"持有虚拟 IP {vip}")
            : peerVip == false ? "未持有虚拟 IP"
            : snap?.VipHeld == true ? "未持有虚拟 IP" : "暂时读不到虚拟 IP 状态";

        var roleVisible = serviceUp && peerAlive && joined && !pendingPair;
        var lastSeen = snap?.PeerLastSeenLocal;
        // 失联的对端卡第二行补「最近心跳 …（n 分钟前）」
        if (condition == NodeCondition.Lost)
            vipText += lastSeen is { } lost ? $" · 最近心跳 {lost:HH:mm:ss}（{AgoText(lost, now)}）" : "";

        details.Add(new DetailRow("名称", joined ? name : "对端（未加入）"));
        details.Add(new DetailRow("角色", roleVisible
            ? (role == NodeRole.Unknown ? "协商中" : RoleText(role)) : "未知"));
        details.Add(new DetailRow("健康", conditionText));
        details.Add(new DetailRow("维护", snap?.PeerInMaintenance == null ? "未知" : snap.PeerInMaintenance == true ? "维护中" : "否"));
        details.Add(new DetailRow("心跳地址", joined ? $"{addr}:{cfg!.Peer.HeartbeatPort}" : "还没有加入集群"));
        details.Add(new DetailRow("最近心跳", lastSeen is { } s ? $"{s:yyyy-MM-dd HH:mm:ss}（{AgoText(s, now)}）" : "还没有收到对端心跳"));
        details.Add(new DetailRow("丢包率", snap is null || snap.PeerPacketLoss < 0 ? "未知" : snap.PeerPacketLoss.ToString("P1")));
        details.Add(new DetailRow("虚拟 IP", string.IsNullOrEmpty(vip) ? "未配置" : vip));
        details.Add(new DetailRow("CPU", peerAlive && snap?.PeerCpuPercent is int c ? $"{c}%" : "未上报"));
        details.Add(new DetailRow("内存", peerAlive && snap?.PeerMemPercent is int m ? $"{m}%" : "未上报"));
        details.Add(new DetailRow("系统盘", peerAlive && snap?.PeerDiskPercent is int d ? $"{d}%" : "未上报"));

        return new NodeView(
            IsSelf: false,
            Name: name,
            RoleVisible: roleVisible,
            RoleText: role == NodeRole.Unknown ? "协商中" : RoleText(role),
            RoleTone: role == NodeRole.Unknown ? StatusTone.Muted : role == NodeRole.Primary ? StatusTone.Primary : StatusTone.Maintenance,
            Condition: condition,
            ConditionText: conditionText,
            VipText: vipText,
            VipHeld: peerVip == true,
            // 对端失联后心跳停更，Peer* 是判死前的陈旧值：不再冒充实时占用率
            Cpu: peerAlive ? snap?.PeerCpuPercent : null,
            Mem: peerAlive ? snap?.PeerMemPercent : null,
            Disk: peerAlive ? snap?.PeerDiskPercent : null,
            DiskFreeGb: null,
            MeterUnknownText: "未上报",
            NicLabel: "网卡",
            NicName: "—",
            NicState: "",
            NicAlert: false,
            // 对端的任务运行状态不在快照里：只报集群配置里启用的任务数，不编造「已同步 n」
            TaskSummary: enabledJobCount > 0 ? $"任务 {enabledJobCount} 个" : "",
            Dim: serviceUp && snap?.EngineRunning == true && !peerAlive && joined && !pendingPair,
            Details: details);
    }

    /// <summary>「任务 4 个 · 已同步 3 · 同步中 1 · 中断 0」：只统计启用的任务，数量为 0 的项不显示；连不上服务时只报任务数。</summary>
    private static string TaskSummary(int total, IReadOnlyList<JobView> enabled, bool serviceUp)
    {
        if (total == 0) return "";
        if (!serviceUp) return $"任务 {total} 个（状态未知）";
        var parts = new List<string> { $"任务 {total} 个" };
        int Count(JobCondition c) => enabled.Count(j => j.Condition == c);
        var synced = Count(JobCondition.Synced);
        var syncing = Count(JobCondition.Syncing);
        var lagging = Count(JobCondition.LagWarning);
        var broken = Count(JobCondition.Broken);
        var paused = Count(JobCondition.Paused);
        var stopped = Count(JobCondition.Stopped);
        if (synced > 0) parts.Add($"已同步 {synced}");
        if (syncing > 0) parts.Add($"同步中 {syncing}");
        if (lagging > 0) parts.Add($"延迟告警 {lagging}");
        if (broken > 0) parts.Add($"中断 {broken}");
        if (paused > 0) parts.Add($"已暂停 {paused}");
        if (stopped > 0) parts.Add($"未运行 {stopped}");
        return string.Join(" · ", parts);
    }

    // ============ 内部：链路带 / 指标 / 任务 ============

    private static LinkView MapLink(ClusterStatusSnapshot? snap, bool serviceUp, bool pendingPair, IReadOnlyList<JobView> jobs)
    {
        var peerAlive = snap?.PeerAlive == true;
        var engineRunning = snap?.EngineRunning == true;
        string heartbeat;
        StatusTone tone;
        if (!serviceUp || pendingPair || !engineRunning)
        {
            heartbeat = !serviceUp ? "暂时读不到状态" : pendingPair ? "等待对端" : "心跳未建立";
            tone = StatusTone.Muted;
        }
        else if (peerAlive)
        {
            heartbeat = "心跳正常";
            tone = StatusTone.Success;
        }
        else
        {
            heartbeat = "心跳中断";
            tone = StatusTone.Danger;
        }

        var enabled = jobs.Where(j => j.Enabled).ToList();
        var peerLost = serviceUp && engineRunning && !pendingPair && !peerAlive;
        // 协商中角色未定：数据流向未知，不画箭头
        var negotiating = serviceUp && engineRunning && !pendingPair && snap?.MyRole == NodeRole.Unknown;
        var sync = !serviceUp ? ""   // 连不上服务时心跳一行已经写了「暂时读不到状态」，不重复
            : negotiating ? ""
            : peerLost ? "同步中断"
            : !engineRunning && !pendingPair ? "引擎已停止"
            : enabled.Count == 0 ? "没有同步任务"
            : enabled.Any(j => j.Condition == JobCondition.Broken) ? "同步中断"
            : enabled.Any(j => j.Condition == JobCondition.Syncing) ? "同步中"
            : enabled.All(j => j.Condition == JobCondition.Paused) ? "同步已暂停"
            : enabled.Any(j => j.Condition == JobCondition.WaitingPeer) ? "等待对端"
            : "数据已同步";
        var fromSelf = snap?.MyRole == NodeRole.Primary;
        var broken = enabled.Any(j => j.Condition == JobCondition.Broken);
        var syncing = enabled.Any(j => j.Condition == JobCondition.Syncing);
        return new LinkView(heartbeat, sync,
            tone == StatusTone.Muted || negotiating ? StatusTone.Muted : broken ? StatusTone.Danger : tone,
            fromSelf,
            $"数据 {(fromSelf ? "本机 → 对端" : "对端 → 本机")} · {sync}",
            tone == StatusTone.Muted || enabled.Count == 0 ? StatusTone.Muted
                : broken ? StatusTone.Danger
                : syncing ? StatusTone.Primary
                : StatusTone.Success);
    }

    private static IReadOnlyList<MetricView> MapMetrics(ClusterStatusSnapshot? snap, ClusterConfig? cfg, bool serviceUp, IReadOnlyList<JobView> jobs)
    {
        var metrics = new List<MetricView>();

        // 心跳
        string hbValue, hbSub;
        StatusTone hbTone;
        if (!serviceUp) { hbValue = "未知"; hbSub = "暂时读不到状态"; hbTone = StatusTone.Muted; }
        else if (snap!.PeerAlive)
        {
            hbValue = "正常";
            hbSub = snap.PeerPacketLoss >= 0 ? $"丢包 {snap.PeerPacketLoss:P1}" : "对端在线";
            hbTone = StatusTone.Success;
        }
        else if (string.Equals(snap!.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase) || !snap.EngineRunning)
        {
            hbValue = "未建立"; hbSub = snap.EngineRunning ? "等待对端加入" : "引擎已停止"; hbTone = StatusTone.Muted;
        }
        else
        {
            hbValue = "中断";
            hbSub = snap.PeerLastSeenLocal is { } s ? $"最近收到 {s:HH:mm:ss}" : "没有收到对端心跳";
            hbTone = StatusTone.Danger;
        }
        metrics.Add(new MetricView("心跳", hbValue, hbSub, hbTone, "GeoHeartbeat"));

        // 同步延迟：启用且未暂停任务里的最大延迟（文件任务没有时间维度延迟，不计）
        var lagJobs = jobs.Where(j => j.Enabled && j.Raw is { LagSeconds: not null }
            && j.Condition is not (JobCondition.Paused or JobCondition.Stopped or JobCondition.WaitingPeer)).ToList();
        var worstLag = lagJobs.OrderByDescending(j => j.Raw!.LagSeconds).FirstOrDefault();
        metrics.Add(new MetricView("同步延迟",
            worstLag is null ? "—" : $"{worstLag.Raw!.LagSeconds} 秒",
            worstLag is null
                ? !serviceUp ? "暂时读不到状态"
                : snap?.EngineRunning != true && !string.Equals(snap?.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase) ? "引擎已停止"
                : jobs.Count == 0 ? "没有同步任务" : "暂无延迟数据"
                : worstLag.Name,
            worstLag is null ? StatusTone.Muted
                : worstLag.Raw!.LagSeconds > LagWarnSeconds ? StatusTone.Warning : StatusTone.Success,
            "GeoClock"));

        // 队列积压：有队列深度的任务求和
        var queued = jobs.Where(j => j.Enabled && j.Raw is { QueueDepth: not null }).ToList();
        var totalQueue = queued.Sum(j => j.Raw!.QueueDepth ?? 0);
        var worstQueue = queued.OrderByDescending(j => j.Raw!.QueueDepth ?? 0).FirstOrDefault();
        var unit = queued.Count == 0 ? "项"
            : queued.All(j => j.Kind == SyncKind.Files) ? "个文件"
            : queued.All(j => j.Kind != SyncKind.Files) ? "项" : "项";
        metrics.Add(new MetricView("队列积压",
            queued.Count == 0 ? "—" : $"{totalQueue} {unit}",
            queued.Count == 0
                ? !serviceUp ? "暂时读不到状态"
                : snap?.EngineRunning != true && !string.Equals(snap?.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase) ? "引擎已停止"
                : jobs.Count == 0 ? "没有同步任务" : "任务不报告队列"
                : worstQueue!.Name,
            totalQueue > 0 ? StatusTone.Warning : StatusTone.Success,
            "GeoInbox"));

        // 见证
        var witness = snap?.WitnessAddress ?? cfg?.Heartbeat?.WitnessAddress
            ?? cfg?.Heartbeat?.WitnessAddresses?.FirstOrDefault() ?? "";
        string wValue, wSub;
        StatusTone wTone;
        if (string.IsNullOrEmpty(witness))
        {
            wValue = "未配置"; wSub = "心跳中断时无法区分宕机与断网"; wTone = StatusTone.Muted;
        }
        else if (!serviceUp || snap?.WitnessReachable is null)
        {
            wValue = "未知"; wSub = witness; wTone = StatusTone.Muted;
        }
        else if (snap!.WitnessReachable == true)
        {
            wValue = "可达"; wSub = witness; wTone = StatusTone.Success;
        }
        else
        {
            wValue = "不可达"; wSub = witness; wTone = StatusTone.Warning;
        }
        metrics.Add(new MetricView("见证", wValue, wSub, wTone, "GeoBroadcast"));
        return metrics;
    }

    public static IReadOnlyList<JobView> MapJobs(ClusterStatusSnapshot? snap, ClusterConfig? cfg, bool serviceUp, DateTime now) =>
        (cfg?.SyncJobs ?? new List<SyncJobDefinition>()).Select(d => MapJob(d, snap?.Jobs?.FirstOrDefault(j => j.JobId == d.Id), snap, serviceUp, now)).ToList();

    /// <summary>单个任务的展示模型。未知的状态字符串显示「状态未知」，不出英文枚举名。</summary>
    public static JobView MapJob(SyncJobDefinition def, SyncJobStatus? st, ClusterStatusSnapshot? snap, bool serviceUp, DateTime now)
    {
        var kindText = KindText(def.Kind);
        var state = st?.State ?? "";
        JobCondition condition;
        string statusText, detail;
        if (!serviceUp)
        {
            condition = JobCondition.Unknown; statusText = "状态未知"; detail = "暂时读不到状态";
        }
        else if (!def.Enabled)
        {
            condition = JobCondition.Stopped; statusText = "已停用"; detail = "任务已停用，不参与同步";
        }
        else if (string.Equals(snap?.EngineState, "PendingPair", StringComparison.OrdinalIgnoreCase))
        {
            condition = JobCondition.WaitingPeer; statusText = "等待对端"; detail = "对端还没有加入，暂不能同步";
        }
        else if (snap?.EngineRunning != true)
        {
            condition = JobCondition.Stopped; statusText = "未运行"; detail = "集群引擎已停止";
        }
        else
        {
            switch (state.ToLowerInvariant())
            {
                case "paused":
                    condition = JobCondition.Paused; statusText = "已暂停";
                    detail = def.Kind == SyncKind.Files ? "已暂停，文件变化仍在记录" : "已暂停";
                    break;
                case "error":
                    condition = JobCondition.Broken; statusText = "同步中断";
                    detail = string.IsNullOrEmpty(st?.LastError) ? "任务已停止同步，需要人工处理" : "需要人工处理";
                    break;
                case "syncing":
                    condition = JobCondition.Syncing; statusText = "同步中";
                    detail = st?.InitialSyncDone != true ? "正在同步：初始全量同步进行中"
                        : st?.QueueDepth is int q and > 0 ? $"正在同步：剩余 {(def.Kind == SyncKind.Files ? $"{q} 个文件" : $"{q} 项")}"
                        : "正在同步";
                    break;
                case "caughtup":
                case "idle":
                    if (st is { LagSeconds: int lag and > LagWarnSeconds })
                    {
                        condition = JobCondition.LagWarning; statusText = "延迟告警";
                        detail = $"延迟 {lag} 秒，超过 {LagWarnSeconds} 秒告警线";
                    }
                    else if (st?.InitialSyncDone == false && state.Equals("idle", StringComparison.OrdinalIgnoreCase))
                    {
                        condition = JobCondition.Pending; statusText = "待同步";
                        detail = "还没有完成初始全量同步";
                    }
                    else
                    {
                        // 已同步是常态：不再多写一句（最近同步时间已在详情面板的「延迟 · 队列 · 最后同步」一行里）
                        condition = JobCondition.Synced; statusText = "已同步";
                        detail = "";
                    }
                    break;
                default:
                    condition = JobCondition.Unknown; statusText = "状态未知"; detail = "服务返回了无法识别的任务状态";
                    break;
            }
        }

        var lagText = st?.LagSeconds is int lagSec ? $"{lagSec} 秒" : string.IsNullOrEmpty(st?.Lag) ? "—" : st!.Lag;
        var queueText = st?.QueueDepth is int qd ? qd.ToString() : "—";
        var lastSync = st?.LastSyncUtc is { } last ? ShortDateTime(last.ToLocalTime(), now) : "—";

        return new JobView(
            Id: def.Id,
            Name: JobName(def),
            Kind: def.Kind,
            KindText: kindText,
            Enabled: def.Enabled,
            Condition: condition,
            StatusText: statusText,
            LagText: lagText,
            QueueText: queueText,
            LastSyncText: lastSync,
            DetailText: detail,
            LastError: st?.LastError,
            Parameters: JobParameters(def),
            Definition: def,
            Raw: st);
    }

    /// <summary>任务参数的只读清单（标签用用户语言，不出现配置键名）。</summary>
    public static IReadOnlyList<DetailRow> JobParameters(SyncJobDefinition def)
    {
        var s = def.Settings;
        string Get(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (s.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v)) return v;
                var hit = s.FirstOrDefault(kv => string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(hit.Value)) return hit.Value;
            }
            return "";
        }
        List<DetailRow> rows = def.Kind switch
        {
            SyncKind.Files => new()
            {
                new DetailRow("源目录", Get("sourceDir")),
                new DetailRow("目标目录", string.IsNullOrEmpty(Get("targetDir")) || Get("targetDir") == Get("sourceDir") ? "与源目录相同" : Get("targetDir")),
                new DetailRow("排除规则", string.IsNullOrEmpty(Get("exclude")) ? "无" : Get("exclude")),
                new DetailRow("限速", Get("rateLimitMbps") is { Length: > 0 } r && r != "0" ? $"{r} Mbps" : "不限速"),
                new DetailRow("兜底扫描间隔", Get("ScanIntervalSec") is { Length: > 0 } scan ? $"{scan} 秒" : "默认"),
            },
            SyncKind.MySql => new()
            {
                new DetailRow("服务器", $"{Get("Host")}:{Get("Port")}"),
                new DetailRow("复制账号", Get("User")),
                new DetailRow("客户端安装目录", string.IsNullOrEmpty(Get("BinDir")) ? "自动查找" : Get("BinDir")),
            },
            SyncKind.PostgreSql => new()
            {
                new DetailRow("服务器", $"{Get("host")}:{Get("port")}"),
                new DetailRow("用户名", Get("user")),
                new DetailRow("复制槽", Get("slotName")),
                new DetailRow("客户端安装目录", string.IsNullOrEmpty(Get("binDir")) ? "自动查找" : Get("binDir")),
            },
            SyncKind.SqlServer => new()
            {
                new DetailRow("实例", Get("Instance")),
                new DetailRow("数据库", Get("Database")),
                new DetailRow("认证方式", Get("IntegratedSecurity").Equals("true", StringComparison.OrdinalIgnoreCase) ? "Windows 身份验证" : "SQL Server 账号"),
                new DetailRow("备份目录", Get("BackupDir")),
            },
            _ => new List<DetailRow>(),
        };
        var win = Get("InitialSyncWindow");
        if (win.Length > 0) rows.Add(new DetailRow("首次全量同步时段", win));
        return rows;
    }

    private static string ShortDateTime(DateTime t, DateTime now)
    {
        if (t.Date == now.Date) return $"今天 {t:HH:mm}";
        if (t.Date == now.Date.AddDays(-1)) return $"昨天 {t:HH:mm}";
        return t.Year == now.Year ? t.ToString("MM-dd HH:mm") : t.ToString("yyyy-MM-dd HH:mm");
    }
}

/// <summary>指标卡数据。</summary>
public sealed record MetricView(string Title, string Value, string Sub, StatusTone Tone, string IconKey);
