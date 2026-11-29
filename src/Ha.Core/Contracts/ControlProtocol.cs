using Ha.Core.Models;

namespace Ha.Core.Contracts;

/// <summary>GUI/CLI ↔ Agent(Windows 服务) 控制协议（命名管道 hotha-control，JSON 行）。</summary>
public sealed class ControlRequest
{
    /// <summary>status | logs | config.get | config.save | engine.start | engine.stop | failover | takeover |
    /// job.status | maintenance.on | maintenance.off | probe.net | probe.db | probe.ports | pause | resume | diag.collect |
    /// pair.code（向导签发一次性配对码，应答 Error 字段承载码原文）| pair.current（只读查看当前已签发的配对码，
    /// 不签发新码也不影响既有码的有效性，应答 Pairing 字段承载快照）|
    /// job.resync | job.verify | job.verify.stop | takeover.guarded | config.clear | stats（见 ControlServer op 清单）</summary>
    public string Op { get; set; } = "status";

    /// <summary>管道鉴权（审计缺陷 C8）：与本机 NodeStateStore Token 比对，不匹配拒绝执行。
    /// ControlClient 自动注入，GUI/CLI 无需手工传。</summary>
    public string? Token { get; set; }

    /// <summary>failover 专用：true=跳过回切偏差校验强制倒换（CLI --force；操作者自担数据面风险）。</summary>
    public bool Force { get; set; }

    /// <summary>pause/resume/job.resync/job.verify 的目标任务 Id；null/空 = 全部任务（pause/resume 旧语义）。</summary>
    public string? JobId { get; set; }

    public ClusterConfig? Config { get; set; }

    /// <summary>probe.db 的探测目标参数（provider id + 连接信息）。</summary>
    public Dictionary<string, string>? Probe { get; set; }

    public int Tail { get; set; } = 200;

    /// <summary>config.save 专用：客户端打开编辑界面时所基于的配置修订号（乐观并发控制）。
    /// 与服务端磁盘上的修订号不一致，说明对端或另一个控制台期间更新过配置——服务端应拒绝本次保存并提示重新打开，
    /// 防止旧副本整份回写、删掉别处刚新建的任务。null=客户端未提供（旧版 GUI/CLI），不做该项校验。</summary>
    public long? BaseRevision { get; set; }
}

/// <summary>集群整体状态快照（GUI 主界面数据源）。</summary>
public sealed class ClusterStatusSnapshot
{
    public NodeRole MyRole { get; set; } = NodeRole.Unknown;
    public NodeHealth MyHealth { get; set; } = NodeHealth.Online;

    /// <summary>Peer 是否可达。</summary>
    public bool PeerAlive { get; set; }

    /// <summary>对端最后心跳时间（本机时区）。</summary>
    public DateTime? PeerLastSeenLocal { get; set; }

    /// <summary>VIP 是否在本机。</summary>
    public bool VipHeld { get; set; }

    public string Vip { get; set; } = "";

    /// <summary>见证（网关）是否可达；null=未配置。</summary>
    public bool? WitnessReachable { get; set; }

    /// <summary>引擎是否在运行。</summary>
    public bool EngineRunning { get; set; }

    public string EngineState { get; set; } = "Stopped";

    public List<SyncJobStatus> Jobs { get; set; } = new();

    /// <summary>最近一次切换记录。</summary>
    public string? LastFailoverInfo { get; set; }

    /// <summary>最近一次切换归因（FailoverReason 枚举名字符串；可解释的切换原因枚举，
    /// GUI/CLI 据此显示「为什么切」）。null/空=尚未发生切换。</summary>
    public string? LastFailoverReason { get; set; }

    /// <summary>本机是否处于维护模式（GUI 按钮状态对齐用，防本地记忆漂移）。</summary>
    public bool InMaintenance { get; set; }

    /// <summary>对端心跳丢包率估计（0~1，-1=未知）。按心跳序列号间隙统计；GUI 健康提示用。</summary>
    public double PeerPacketLoss { get; set; } = -1;

    /// <summary>对端最近一次心跳自报的角色。从未收到心跳时为 Unknown（不要把「在线」当成备机）。</summary>
    public NodeRole PeerRole { get; set; } = NodeRole.Unknown;

    /// <summary>对端最近一次心跳自报的健康。null=从未收到心跳。</summary>
    public NodeHealth? PeerHealth { get; set; }

    /// <summary>对端最近一次心跳自报是否持有 VIP。null=从未收到心跳。</summary>
    public bool? PeerVipHeld { get; set; }

    /// <summary>本机 CPU 占用（0~100）。null=采样器尚无样本。由 status 应答填入，不进引擎快照。</summary>
    public int? CpuPercent { get; set; }

    /// <summary>本机内存占用（0~100）。null=采样器尚无样本。</summary>
    public int? MemPercent { get; set; }

    /// <summary>本机系统盘已用百分比（0~100，与资源监控窗口同一口径）。null=盘符不可读。</summary>
    public int? DiskPercent { get; set; }

    /// <summary>本机系统盘剩余容量（GB）。null=盘符不可读。只本机有，心跳不携带。</summary>
    public double? DiskFreeGb { get; set; }

    /// <summary>对端 CPU 占用（心跳带回）。null=对端未上报（旧版报文或尚未收到）。不是 0%。</summary>
    public int? PeerCpuPercent { get; set; }

    /// <summary>对端内存占用（心跳带回）。null=未上报。</summary>
    public int? PeerMemPercent { get; set; }

    /// <summary>对端系统盘已用百分比（心跳带回）。null=未上报。</summary>
    public int? PeerDiskPercent { get; set; }

    // ---- 以下为角色协调器重设计新增（只增不删）----
    // 旧版服务不填这些字段：GUI 必须容忍缺省值（null / false），不得据此判定状态。

    /// <summary>正在进行中的角色变更的人可读描述（如「升主中：第 3/6 步 绑定虚拟 IP」）；null=空闲。</summary>
    public string? Transition { get; set; }

    /// <summary>最近一次角色变更失败的中文原因；null=无。GUI 在告警条里展示，并给出建议操作。</summary>
    public string? TransitionError { get; set; }

    /// <summary>自动接管被数据副本守卫 / 滞后门控阻断的中文原因；null=当前没有被阻断。</summary>
    public string? TakeoverBlockedReason { get; set; }

    /// <summary>自动回切当前卡在哪个门控（如「等待数据追平：MySQL同步 滞后 12 秒」）；null=不适用或已满足。</summary>
    public string? FailbackGate { get; set; }

    /// <summary>本机处于「隔离自停」态：对端与见证均不可达，为防脑裂已停止受控服务并释放虚拟 IP。</summary>
    public bool Isolated { get; set; }

    /// <summary>两节点心跳协议版本是否一致（不一致时计划内切换被拒绝）。null=尚未收到对端心跳。</summary>
    public bool? ProtocolCompatible { get; set; }

    /// <summary>本机维护模式的到期时刻（本机时区）；null=不在维护模式。</summary>
    public DateTime? InMaintenanceUntilLocal { get; set; }

    /// <summary>对端是否处于维护模式（心跳带回）；null=未知。</summary>
    public bool? PeerInMaintenance { get; set; }

    /// <summary>本机节点名（配置里的 Self.Name）。</summary>
    public string? SelfName { get; set; }

    /// <summary>对端节点名（配置里的 Peer.Name）。</summary>
    public string? PeerName { get; set; }

    /// <summary>见证地址（主见证）；null=未配置。</summary>
    public string? WitnessAddress { get; set; }

    /// <summary>受控服务的当前状态（只读展示；切换时随角色启停的 Windows 服务）。</summary>
    public List<GuardedServiceStatusDto> GuardedServices { get; set; } = new();

    // ---- 心跳通道与任务暂停的可观测项（只增不删）。旧版服务不填：全部为 0 / null / 空列表。 ----

    /// <summary>处于用户暂停态的任务 Id。暂停不影响备机自动升主的资格，但升主前照常做副本就绪判定——界面据此标出「以下任务处于暂停」。</summary>
    public List<string> PausedJobs { get; set; } = new();

    /// <summary>心跳发送失败的累计次数（全部链路之和）。配合 LastSendError 区分「发不出去」与「收不到」。</summary>
    public long HeartbeatSendErrors { get; set; }

    /// <summary>心跳接收循环的异常次数。</summary>
    public long HeartbeatReceiveErrors { get; set; }

    /// <summary>心跳报文校验码不符被丢弃的次数（两节点 Token 不一致）。</summary>
    public long HeartbeatHmacRejects { get; set; }

    /// <summary>最近一次心跳发送失败的描述；无失败为 null。</summary>
    public string? HeartbeatLastSendError { get; set; }

    /// <summary>最近一次心跳接收异常的描述；无异常为 null。</summary>
    public string? HeartbeatLastReceiveError { get; set; }

    /// <summary>跨节点传输端口是否只监听回环地址（强通配前缀注册失败时的降级形态）：
    /// 此时另一台服务器连不上本机，文件同步、配对与集群指令全部不通。null=未知（宿主未注入或传输服务未启动）。</summary>
    public bool? TransferLoopbackOnly { get; set; }
}

/// <summary>受控服务状态行（快照里只读展示）。</summary>
public sealed record GuardedServiceStatusDto(string ServiceName, string DisplayName, string Status);

/// <summary>config.save 的结构化应答：界面据此提示「已生效 / 需重启服务 / 哪个字段有错」，不必去猜。</summary>
public sealed class ConfigSaveResultDto
{
    /// <summary>保存成功后服务端实际做了什么：</summary>
    /// <remarks>
    /// ProvidersReloadedOnly=true：只改了同步任务，已原地重载任务运行时，集群引擎没有重启，虚拟 IP 不受影响；
    /// EngineReloaded=true：改动了集群级参数，引擎已重启；
    /// RestartRequired=true：改动了传输 / 心跳端口这类服务级资源，要重启 HotHA 服务才完全生效。
    /// </remarks>
    public bool ProvidersReloadedOnly { get; set; }
    public bool EngineReloaded { get; set; }
    public bool RestartRequired { get; set; }

    /// <summary>保存后的配置修订号。</summary>
    public long ConfigRevision { get; set; }

    /// <summary>保存被拒绝时的字段级错误（空=保存成功）。</summary>
    public List<FieldErrorDto> Errors { get; set; } = new();
}

/// <summary>字段级校验错误：Field 是界面能定位的字段标识（配置路径，如 "Vip.Ip"、"SyncJobs[2].Name"），Message 是给人看的中文原因与改法。</summary>
public sealed record FieldErrorDto(string Field, string Message);

/// <summary>数据库 / 对端「测试连接」的结果（probe.db 的应答体）。</summary>
public sealed class DbTestResultDto
{
    public bool Ok { get; set; }

    /// <summary>人可读结果：成功时如「连接成功（版本 8.0.46）」；失败时三段式「发生了什么：原因。怎么办。」。</summary>
    public string? Message { get; set; }

    /// <summary>对端软件版本号（如 8.0.46、16.3、15.0.4420.2）；探测不到时为 null。</summary>
    public string? Version { get; set; }
}

/// <summary>事件行 DTO（System.Text.Json 无法序列化 ValueTuple，协议层统一用本类型）。</summary>
public sealed record EventLineDto(DateTime Time, string Level, string Message);

/// <summary>pair.current 的应答体：当前一次性配对码的只读快照（GUIS-08）。查询本身不签发、不作废、不计次——
/// 「用后即焚」语义只由真正的配对消费（POST /hotha/pair）触发。null=当前没有可用码（从未签发 / 已过期 /
/// 已被使用 / 输错次数耗尽）。经管道 Token 鉴权门内暴露，与 pair.code 同一防护层级。</summary>
public sealed class PairingCodeDto
{
    /// <summary>码原文（大写 8 字符，Crockford Base32）。</summary>
    public string Code { get; set; } = "";

    /// <summary>过期时刻（UTC）。剩余有效期 = ExpiresUtc - 当前时刻。</summary>
    public DateTime ExpiresUtc { get; set; }

    /// <summary>剩余可输错次数（防在线爆破闸门，签发时 5 次；耗尽即作废）。</summary>
    public int RemainingAttempts { get; set; }
}

/// <summary>配置同步推送报文（POST /hotha/config-sync，Token 鉴权门内）。
/// Revision=发送方的 ConfigRevision；Sender=发送方节点名（自回声检测与并发决胜）；
/// Config=发送方视角的完整配置，接收方经 PeerConfigExporter.BuildPeer 互换视角后落盘。</summary>
public sealed class ConfigSyncPayload
{
    public long Revision { get; set; }
    public string Sender { get; set; } = "";
    public ClusterConfig? Config { get; set; }
}

/// <summary>配置同步应答。Accepted=false 时 Reason 说明拒因（过期修订/并发决胜败方/畸形报文）；
/// LocalRevision 供发送方判断「对端是否已见过不落后于本机的修订」从而停止重推。</summary>
public sealed class ConfigSyncResult
{
    public bool Accepted { get; set; }
    public string? Reason { get; set; }
    public long LocalRevision { get; set; }
    public bool Reloaded { get; set; }
}

/// <summary>资源监控采样点（stats op；GUI 实时曲线用）。Cpu/Mem=百分比整数；Disk=系统盘「剩余」百分比。
/// 网络与磁盘四项为 0 表示该采样点尚无数据（旧版服务不采样时不填，取值为 0——GUI 只在整段历史都非零时才画对应曲线）。</summary>
public sealed record StatsPoint(string TimeLocal, int Cpu, int Mem, int Disk,
    int NetSendKbps = 0, int NetRecvKbps = 0, int DiskReadKbps = 0, int DiskWriteKbps = 0);

/// <summary>stats op 应答体：当前值 + 环形历史点（Agent 侧 2s 采样、约 1 小时窗口）。</summary>
public sealed class ResourceStatsDto
{
    public int CpuPercent { get; set; }
    public int MemPercent { get; set; }
    public double DiskFreeGb { get; set; }
    public double DiskTotalGb { get; set; }

    /// <summary>Agent 进程工作集（MB）。</summary>
    public double AgentMemMb { get; set; }

    /// <summary>Agent 进程本次运行时长（秒）。</summary>
    public long UptimeSec { get; set; }

    /// <summary>本机网卡发送 / 接收速率（Kbps，全部物理网卡之和）与系统盘读写速率（KB/s）。null=本机取不到。</summary>
    public int? NetSendKbps { get; set; }
    public int? NetRecvKbps { get; set; }
    public int? DiskReadKbps { get; set; }
    public int? DiskWriteKbps { get; set; }

    public List<StatsPoint> Points { get; set; } = new();
}

/// <summary>控制管道统一应答。</summary>
public sealed class ControlResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    public ClusterStatusSnapshot? Status { get; set; }

    public ClusterConfig? Config { get; set; }

    public List<EventLineDto>? Events { get; set; }

    public List<Dictionary<string, string>>? ProbeResult { get; set; }

    /// <summary>stats op 专用应答体。</summary>
    public ResourceStatsDto? Stats { get; set; }

    /// <summary>config.save 专用应答体（Ok=true 时给出实际生效方式；Ok=false 时 Errors 给出字段级原因）。</summary>
    public ConfigSaveResultDto? ConfigSave { get; set; }

    /// <summary>probe.db（测试连接）专用应答体。</summary>
    public DbTestResultDto? DbTest { get; set; }

    /// <summary>pair.current（只读查看当前配对码）专用应答体；null=当前没有可用的配对码。</summary>
    public PairingCodeDto? Pairing { get; set; }

    public static ControlResponse OkObj() => new() { Ok = true };
    public static ControlResponse Fail(string err) => new() { Ok = false, Error = err };
}
