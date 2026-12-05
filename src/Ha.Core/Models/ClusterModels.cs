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

/// <summary>
/// 附加心跳链路（业务网+直连/独立网卡各一条，
/// 任一路存活即在线——单网卡/单交换机故障不误判死亡）。端口双端一致；默认 null=与主链路同端口。
/// </summary>
public sealed class HeartbeatLink
{
    /// <summary>本机该链路监听地址（如直连网卡的 IP）；空=复用主链路监听地址。</summary>
    public string LocalAddress { get; set; } = "";

    /// <summary>对端该链路地址。</summary>
    public string PeerAddress { get; set; } = "";

    /// <summary>链路端口（双端一致）；null=与 Heartbeat.Port 相同。</summary>
    public int? Port { get; set; }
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

    /// <summary>附加见证地址列表（多探测点）：主见证之外的备选仲裁参考，
    /// 任一可达即视为有仲裁——单网关故障不再阻断接管。空列表=仅用 WitnessAddress。</summary>
    public List<string> WitnessAddresses { get; set; } = new();

    /// <summary>见证/对端 ping 探测超时（毫秒），默认 2000（Hyper-V 矩阵实测：1s 在虚拟化
    /// 软中断窗口下偶发超时误判）。</summary>
    public int ProbeTimeoutMs { get; set; } = 2000;

    /// <summary>
    /// 隔离检测时停止本机应用（宁停不脑裂）：主节点心跳判死对端且见证也不可达
    /// （可能已被网络隔离、对端正在接管）时，停止受控服务并释放 VIP——宁可主动停机也不脑裂双写。
    /// 默认 false（保持服务，接受隔离窗口风险——旧版本行为）。需配置见证地址才生效。
    /// 网络恢复（对端心跳回来或见证可达）后自动重启受控服务并回绑 VIP。
    /// </summary>
    public bool StopAppsWhenIsolated { get; set; }

    /// <summary>节点判定自身与集群失联后、强制持有 VIP 前需 ping 通见证且对端 ping 不通的确认次数。</summary>
    public int WitnessConfirmCount { get; set; } = 3;

    /// <summary>
    /// 心跳超时即切换模式（默认 false）。
    /// true：心跳丢失达阈值立即接管，不做见证/对端 ping 二次确认——适用 ICMP 被禁的封闭网络，
    /// 也是商业软件常见的「心跳超时切换」选项；脑裂风险由专用心跳网兜底。
    /// </summary>
    public bool FailOnHeartbeatOnly { get; set; }

    /// <summary>附加心跳链路（双链路冗余）：每条独立 socket 收发，任一链路收到心跳即判对端在线。
    /// 空列表=单链路（既有行为）。</summary>
    public List<HeartbeatLink> ExtraLinks { get; set; } = new();

    /// <summary>见证探活方式（06 兼容矩阵行动项）：Icmp（默认）=ping；Tcp=TCP 连接探测
    /// （ConnectionRefused 也算可达——主机应答 RST 即证明路由与主机存活，适用禁 ICMP 的虚拟化/云环境）。</summary>
    public string WitnessProbeMode { get; set; } = "Icmp";

    /// <summary>见证 TCP 探测端口（WitnessProbeMode=Tcp 时使用；默认 80——网关/三层设备普遍可应答或拒绝）。</summary>
    public int WitnessTcpPort { get; set; } = 80;

    /// <summary>
    /// 接管数据新鲜度门控（patroni maximum_lag_on_failover 对标）：自动接管前各任务副本滞后超过
    /// 该秒数则阻断接管（30s 节流重试，与副本守卫同路径），防「复制断开数小时后主死、备机以陈旧数据
    /// 对外服务」。默认 0=关闭（既有行为）。实现了 IReplicaLagProbe 的任务参与门控；检测不可用
    /// （如备机已重放完全部已接收数据——主死前未送达量任何方案不可知）按可用性优先放行并告警。
    /// 强制接管（op=takeover）不受此门控限制。
    /// </summary>
    public int MaxReplicaLagSec { get; set; }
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

    /// <summary>备用绑定网卡（主网卡故障/缺失/DHCP 时 VIP 改挂备用网卡，
    /// 不立即放弃）。空 = 无备用（既有行为）。两块网卡须与 VIP 同网段且静态 IP。</summary>
    public string? FailoverAdapterName { get; set; }

    /// <summary>漂移后免费 ARP 广播次数。默认 5 次（RFC 5227 惯例，交换机 ARP 表老化通常需多次）。</summary>
    public int GratuitousArpCount { get; set; } = 5;

    /// <summary>是否在故障恢复后禁止备机自动回切（默认 true：手工回切，避免业务反复抖动，行业默认）。
    /// 兼容字段：新配置请改用 Failback.Policy；本字段为 true 时 Policy 强制 Manual（读取侧归一）。</summary>
    public bool PreventAutoFallback { get; set; } = true;

    /// <summary>活动网卡故障防抖：主节点持有
    /// VIP 的网卡 down 后持续该毫秒数才认定真故障并动作（迁移备用网卡/让位切换）。默认 0=立即。
    /// 驱动重置/网卡重启的瞬时 down 在窗口内自动复位不触发切换；检测本身默认启用
    /// （心跳走独立链路时 BIZ 网卡 down 不会引发心跳判死，须靠本检测兜底切换）。</summary>
    public int NicErrorDelayMs { get; set; }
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

    /// <summary>回切/倒换前偏差校验（默认开启）：true=回切前检测被动侧
    /// 相对权威侧的多余/更新文件，超过 DeviationFiles 阈值即阻断（自动回切停止、
    /// 手动倒换返回错误），防止被动侧的旧写入在回切后覆盖权威侧接管期间的写入（数据丢失级风险）。
    /// false=跳过检测（大目录扫描慢、且接受风险时）。默认 true。</summary>
    public bool VerifyBeforeSwitch { get; set; } = true;

    /// <summary>偏差阈值：允许「直切」的最大偏差文件数，超过则阻断
    /// 回切并要求人工处理（删除/对齐被动侧文件后自动放行）。默认 0=零容忍。</summary>
    public int DeviationFiles { get; set; }

    /// <summary>归一化后的策略（兼容旧 PreventAutoFallback=false → Auto）。</summary>
    public bool IsAutoEffective(VipConfig vip)
        => IsAuto || (vip is not null && !vip.PreventAutoFallback);

    public bool IsAuto => Policy.Equals("Auto", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 切换归因（切换原因枚举：ipdown/probedown/switchback…）。
/// 价值：运维从事件/快照直接看到「为什么切」，而不只是「切了」——排障与告警归类的第一入口。
/// 序列化口径：快照/GUI 用 ToString() 字符串透出，枚举值新增只追加不改既有值（JSON 兼容）。
/// </summary>
public enum FailoverReason
{
    /// <summary>尚未发生任何角色切换。</summary>
    None = 0,
    /// <summary>启动协商当选（双方在线按优先级/名字序，或对端不在线单机起）。</summary>
    StartupNegotiation = 1,
    /// <summary>心跳超时即切换模式（FailOnHeartbeatOnly=true，无二次确认）。</summary>
    HeartbeatTimeout = 2,
    /// <summary>无见证弱仲裁：心跳丢满且对端 IP ping 不通（未配置见证地址）。</summary>
    WeakArbitration = 3,
    /// <summary>见证确认仲裁：心跳丢满 + 见证可达确认 + 对端 IP 不通（标准防脑裂路径）。</summary>
    WitnessArbitration = 4,
    /// <summary>人工手动倒换（GUI/CLI failover）。</summary>
    ManualCommand = 5,
    /// <summary>人工强制接管（CLI takeover，越过仲裁与副本守卫）。</summary>
    ForceCommand = 6,
    /// <summary>自动回切（Failback.Policy=Auto 且门控满足，协调倒换回原主）。</summary>
    AutoFailback = 7,
    /// <summary>对端指令（协调倒换中被叫升主/被叫降级）。</summary>
    PeerDirected = 8,
    /// <summary>双主冲突仲裁收敛（Epoch 代次 + 节点名字典序，败者让位）。</summary>
    DualPrimaryResolution = 9,
    /// <summary>活动网卡故障（持有 VIP 的网卡 down 持续超 NicErrorDelayMs：迁备用网卡失败或未配 → 让位）。</summary>
    NicError = 10,
    /// <summary>受控服务反复故障（AppMonitor 滑窗内拉起超 RestartLimit：本机重启无效 → 让位对端接管）。</summary>
    AppFailure = 11
}

/// <summary>
/// 受控服务健康巡检：
/// 应用进程被杀/崩溃时不能只等下一次角色切换——主节点周期巡检 GuardedServices，
/// 非 Running 自动拉起；滑动窗口内拉起超限（本机重启无效）触发切换让对端接管。
/// 默认关闭（false=仅角色切换时启停的旧行为）——巡检拉起服务须显式选择。
/// </summary>
public sealed class AppMonitorConfig
{
    /// <summary>是否启用受控服务周期健康巡检。</summary>
    public bool Enabled { get; set; }

    /// <summary>巡检周期（秒），默认 30。</summary>
    public int IntervalSec { get; set; } = 30;

    /// <summary>单个受控服务在滑窗内允许的最大拉起次数，超过触发切换。默认 3。</summary>
    public int RestartLimit { get; set; } = 3;

    /// <summary>拉起计数滑动窗口（秒，窗口外的拉起不计数——业务自身定期重启不算故障）。默认 600。</summary>
    public int WindowSec { get; set; } = 600;
}

/// <summary>
/// 事件外部钩子（repmgr event notification 对标）：集群关键事件
/// （接管/降级/隔离停止/隔离恢复/双主收敛）触发时执行用户自定义命令——发短信/接工单/联动审计的
/// 运维闭环出口。命令经 shell 执行（Windows=cmd /c；后续多平台时可在此切换解释器），
/// 环境变量携带事件上下文：HOTHA_EVENT（触发器名）、HOTHA_NODE、HOTHA_ROLE、HOTHA_DETAIL。
/// 安全边界：命令来自本机 cluster.json（管理员控制面），与配置文件同权限级，不构成提权面。
/// </summary>
public sealed class EventHookConfig
{
    /// <summary>触发器：Takeover（升主）/ Demote（降级）/ IsolationStop（隔离停止）/
    /// IsolationRecovery（隔离恢复）/ DualPrimaryLose（双主仲裁让位）/ Failback（自动回切）。</summary>
    public string Trigger { get; set; } = "";

    /// <summary>命令行（经 shell 执行；路径含空格请自行加引号）。</summary>
    public string Command { get; set; } = "";

    /// <summary>执行超时（秒），超时强杀并告警。默认 30。</summary>
    public int TimeoutSec { get; set; } = 30;
}

/// <summary>
/// 计划内切换（手动倒换 / 手动接管 / 自动回切）的排空参数。排空分两段：冻结之前先预排空一次（应用不停、
/// 业务不中断，只求把滞后压到很小），冻结并停止受控服务之后再终排空（此时通常只需几秒）。
/// 业务中断时间 ≈ 终排空耗时 + 对端升主耗时。两节点共享同一份配置，所以请求方与让出方对预算的预期一致。
/// </summary>
public sealed class SwitchoverConfig
{
    /// <summary>预排空预算（秒），默认 30；0=跳过预排空。预算内没追平也继续往下走，不回滚。</summary>
    public int PreDrainBudgetSec { get; set; } = 30;

    /// <summary>终排空预算（秒，全部任务共享），默认 60。未排空则取消本次切换并恢复服务（RPO=0 优先）。</summary>
    public int DrainBudgetSec { get; set; } = 60;
}

/// <summary>集群总配置。两节点对等，各自持有同一份配置副本。</summary>
public sealed class ClusterConfig
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>配置修订号（2026-10-24 第三轮 P1#8：任务定义跨节点自动同步）。本机每次
    /// config.save 保存 +1（服务端权威赋值，不信任管道来值）；对端按「修订号大者胜」决定是否
    /// 采纳推送（防回环/回滚：旧修订一律拒绝；同号并发编辑按节点名字典序决胜）。接收采纳不递增
    /// （无回声）。0=尚未参与同步的存量配置，ConfigMigrator 会把真实配置基线化为 1。</summary>
    public long ConfigRevision { get; set; }

    /// <summary>向导配对 Token（审计缺陷 C3）：仅存在于向导「导出对端配置文件」产生的文件中，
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

    /// <summary>计划内切换的排空预算（详见 SwitchoverConfig 注释）。集群级字段，随配置同步到对端。</summary>
    public SwitchoverConfig Switchover { get; set; } = new();

    /// <summary>受控服务健康巡检（默认关闭；详见 AppMonitorConfig 注释）。</summary>
    public AppMonitorConfig AppMonitor { get; set; } = new();

    /// <summary>切换后拉起/接管的 Windows 服务名列表（依赖序：先数组前面的）。</summary>
    public List<string> GuardedServices { get; set; } = new();

    /// <summary>跨节点数据传输监听端口（HTTP+Token），默认 5391。</summary>
    public int TransferPort { get; set; } = 5391;

    /// <summary>系统盘已用百分比运行期告警阈值（第三轮 D-6 修复：备机系统盘写满零告警）。
    /// 双节点各自自查 + 对端心跳值互查（本机视角的对端盘水位）；默认 90，0=禁用。
    /// 达阈值 WARN（每小时限频）并进入 Alerter 告警链；回落沿 INFO 留痕。</summary>
    public int DiskWarnPercent { get; set; } = 90;

    /// <summary>对端传输端口（默认 null=与 TransferPort 相同）。</summary>
    public int? PeerTransferPort { get; set; }

    /// <summary>附加数据传输地址（复制连接多地址换路）：主地址
    /// （Peer.PeerAddress）连接失败时按序切换到备选（如直连网卡 IP）——数据链路单网卡故障
    /// 不再中断同步直至人工干预（多地址优先级换路）。空列表=仅主地址。</summary>
    public List<string> TransferAddresses { get; set; } = new();

    /// <summary>同步任务定义（数据库/文件）。</summary>
    public List<SyncJobDefinition> SyncJobs { get; set; } = new();

    /// <summary>事件外部钩子（默认空=不触发任何外部命令；见 EventHookConfig）。</summary>
    public List<EventHookConfig> EventHooks { get; set; } = new();

    [JsonIgnore]
    public string ConfigPath { get; set; } = "";
}
