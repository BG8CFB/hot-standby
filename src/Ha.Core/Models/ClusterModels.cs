using System.Text.Json.Serialization;

namespace Ha.Core.Models;

/// <summary>节点角色。Primary 持有虚拟 IP 并对外提供服务；Standby 同步数据并待命。</summary>
public enum NodeRole
{
    /// <summary>未决（刚启动，尚未选出主备）。</summary>
    Unknown = 0,
    /// <summary>主节点：持有 VIP、运行业务、接收写流量。</summary>
    Primary = 1,
    /// <summary>备节点：同步数据、监控主节点、随时可接管。</summary>
    Standby = 2
}

/// <summary>节点运行状态（自感知健康度）。</summary>
public enum NodeHealth
{
    /// <summary>节点进程存活且自检通过。</summary>
    Online = 0,
    /// <summary>进程存活但存在降级问题（如某同步任务失败、VIP 添加失败）。</summary>
    Degraded = 1,
    /// <summary>节点不可用。</summary>
    Offline = 2
}

/// <summary>集群内一个节点的静态描述。</summary>
public sealed class NodeInfo
{
    /// <summary>节点名，默认取机器名，集群内唯一。</summary>
    public string Name { get; set; } = Environment.MachineName;

    /// <summary>对端心跳地址（业务网或专用心跳网均可）。</summary>
    public string PeerAddress { get; set; } = "";

    /// <summary>本机心跳监听地址；空则自动探测与 PeerAddress 同网段的地址。</summary>
    public string LocalAddress { get; set; } = "";

    /// <summary>心跳 UDP 端口（双端一致）。</summary>
    public int HeartbeatPort { get; set; } = 5390;

    public override string ToString() => $"{Name}({PeerAddress})";
}

/// <summary>心跳通道配置。行业通行做法：多通道冗余，1s 间隔，连续 N 次未收到判死。</summary>
public sealed class HeartbeatConfig
{
    /// <summary>心跳发送间隔（毫秒），默认 1000。行业惯例 1~3s。</summary>
    public int IntervalMs { get; set; } = 1000;

    /// <summary>连续丢失多少个心跳判对端死亡，默认 5（即约 5s 检出，兼容 1 次网络抖动）。</summary>
    public int DeadThreshold { get; set; } = 5;

    /// <summary>UDP 心跳监听端口，双端一致；单机自测可用 PeerPort 区分。</summary>
    public int Port { get; set; } = 5390;

    /// <summary>对端心跳端口（默认 null=与 Port 相同）。仅单机双进程测试需要不同值。</summary>
    public int? PeerPort { get; set; }

    /// <summary>仲裁见证地址（通常为默认网关）。双机无共享存储时用于防脑裂，行业标准做法。</summary>
    public string? WitnessAddress { get; set; }

    /// <summary>节点判定自身与集群失联后、强制持有 VIP 前需 ping 通见证且对端 ping 不通的确认次数。</summary>
    public int WitnessConfirmCount { get; set; } = 3;

    /// <summary>
    /// 心跳超时即切换模式（默认 false）。
    /// true：心跳丢失达阈值立即接管，不做见证/对端 ping 二次确认——适用 ICMP 被禁的封闭网络，
    /// 也是商业软件常见的「心跳超时切换」选项；脑裂风险由专用心跳网兜底。
    /// </summary>
    public bool FailOnHeartbeatOnly { get; set; }
}

/// <summary>虚拟 IP（浮动 IP）配置。主节点把它作为附加 IP 绑定到网卡，切换时漂移并广播免费 ARP。</summary>
public sealed class VipConfig
{
    /// <summary>浮动 IP，例如 192.168.1.3。</summary>
    public string Ip { get; set; } = "";

    /// <summary>子网前缀长度，如 24。</summary>
    public int PrefixLength { get; set; } = 24;

    /// <summary>绑定网卡名（NetConnectionID，如 "以太网"）。空 = 自动选择与心跳同网段网卡。</summary>
    public string? AdapterName { get; set; }

    /// <summary>漂移后免费 ARP 广播次数。默认 5 次（RFC 5227 惯例，交换机 ARP 表老化通常需多次）。</summary>
    public int GratuitousArpCount { get; set; } = 5;

    /// <summary>是否在故障恢复后禁止备机自动回切（默认 true：手工回切，避免业务反复抖动，行业默认）。
    /// 兼容字段：新配置请改用 Failback.Policy；本字段为 true 时 Policy 强制 Manual（读取侧归一）。</summary>
    public bool PreventAutoFallback { get; set; } = true;
}

/// <summary>
/// 回切策略（主机恢复后是否/何时把主角色切回原主）。业界主流做法：默认手动回切，
/// 主流双机软件可配自动回切。默认 Manual——自动回切意味着一次额外的业务中断，必须显式选择。
/// </summary>
public sealed class FailbackConfig
{
    /// <summary>Manual=原主恢复后保持备机在任，GUI 提示可手动回切；Auto=满足门控后自动回切。</summary>
    public string Policy { get; set; } = "Manual";

    /// <summary>Auto 模式门控①：对端（原主）心跳稳定持续时长（秒），默认 120。</summary>
    public int PeerStableSec { get; set; } = 120;

    /// <summary>Auto 模式门控②：全部同步任务追平（CaughtUp 且 Lag≤5s）持续时长（秒），默认 300。</summary>
    public int ResyncGateSec { get; set; } = 300;

    /// <summary>归一化后的策略（兼容旧 PreventAutoFallback=false → Auto）。</summary>
    public bool IsAutoEffective(VipConfig vip)
        => IsAuto || (vip is not null && !vip.PreventAutoFallback);

    public bool IsAuto => Policy.Equals("Auto", StringComparison.OrdinalIgnoreCase);
}

/// <summary>集群总配置。两节点对等，各自持有同一份配置副本。</summary>
public sealed class ClusterConfig
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>向导配对 Token（审计缺陷 C3）：仅存在于向导「导出对端配置」产生的文件中，
    /// 对端 Agent 加载时采纳为本机 Token（AdoptPairingToken）后即清空回写——保证默认部署
    /// 双机 Token 自动一致（否则各自随机生成 → HTTP 互 401、心跳 HMAC 互拒）。
    /// 常规运行中的本机 cluster.json 不携带此字段。</summary>
    public string? PairingToken { get; set; }

    /// <summary>集群名。</summary>
    public string Name { get; set; } = "ha-cluster";

    /// <summary>本机节点配置（对方节点视角相反）。</summary>
    public NodeInfo Self { get; set; } = new();

    /// <summary>对端节点配置。</summary>
    public NodeInfo Peer { get; set; } = new();

    /// <summary>本机初始角色。true = 优先做主。两台都设 true 时以 NodeName 字典序小者优先，保证唯一。</summary>
    public bool PreferPrimary { get; set; } = true;

    public HeartbeatConfig Heartbeat { get; set; } = new();

    public VipConfig Vip { get; set; } = new();

    /// <summary>回切策略（默认手动；详见 FailbackConfig 注释）。</summary>
    public FailbackConfig Failback { get; set; } = new();

    /// <summary>切换后拉起/接管的 Windows 服务名列表（依赖序：先数组前面的）。</summary>
    public List<string> GuardedServices { get; set; } = new();

    /// <summary>跨节点数据传输监听端口（HTTP+Token），默认 5391。</summary>
    public int TransferPort { get; set; } = 5391;

    /// <summary>对端传输端口（默认 null=与 TransferPort 相同）。</summary>
    public int? PeerTransferPort { get; set; }

    /// <summary>同步任务定义（数据库/文件）。</summary>
    public List<SyncJobDefinition> SyncJobs { get; set; } = new();

    [JsonIgnore]
    public string ConfigPath { get; set; } = "";
}
