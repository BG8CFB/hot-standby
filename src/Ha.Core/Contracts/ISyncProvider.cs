using Ha.Core.Models;

namespace Ha.Core.Contracts;

/// <summary>
/// 同步 Provider 插件接口：一种数据源（MySQL / SQL Server / 文件目录）一个实现。
/// 生命周期：Discover（安装期）→ CreateJob → Start/Stop（主备角色变化时由引擎调用）→ 轮询 GetStatus。
/// 失败条件：所有方法都可能抛异常，引擎捕获后降级，绝不让 Provider 异常杀死集群引擎。
/// </summary>
public interface ISyncProvider
{
    /// <summary>Provider 唯一 ID，如 "mysql"、"sqlserver"、"files"。</summary>
    string Id { get; }

    /// <summary>中文展示名，如 "MySQL 数据同步"。</summary>
    string DisplayName { get; }

    /// <summary>支持的引擎大版本（探测用），如 ["5.7","8.0"]。</summary>
    IReadOnlyList<string> SupportedVersions { get; }

    /// <summary>安装向导验证设置：返回人可读的错误（null=通过）。禁止在此写任何状态。</summary>
    string? ValidateSettings(SyncJobDefinition job, bool onPrimary);

    /// <summary>全量初始同步（主节点调用：导出→传输→备节点导入）。返回错误或 null。</summary>
    Task<string?> InitialSyncAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct);

    /// <summary>进入某角色后启动增量同步（主=分发/记录，备=接收/重放）。</summary>
    Task StartAsync(SyncJobDefinition job, NodeRole role, CancellationToken ct);

    /// <summary>停止同步（角色切换或服务停止）。</summary>
    Task StopAsync(SyncJobDefinition job);

    /// <summary>备节点在接管前调用：等待增量追平到最近 N 秒内。返回是否追平。</summary>
    Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct);

    /// <summary>
    /// 角色提升（备→主）：本节点即将持有 VIP。MySQL=停复制+关只读；SQLServer=确认副本可写；文件=反转同步方向。
    /// 必须幂等：重复调用无副作用。返回错误或 null。
    /// </summary>
    Task<string?> PromoteAsync(SyncJobDefinition job);

    /// <summary>
    /// 接管前置校验（bench run10/11 实测缺陷的修复）：本节点该任务的数据副本是否已就绪、
    /// 可安全升主对外服务。返回 null=就绪；否则返回人可读的未就绪原因（含运维指引）。
    /// 语义边界：从未完成初始同步的备机（空库）或方向翻转后尚未重新挂载的节点必须报未就绪——
    /// 此时升主=以空库/陈旧库对外服务（数据丢失级风险）。引擎据此阻断自动接管（强制接管可越过）。
    /// 幂等只读，不得写状态。
    /// </summary>
    string? ReplicaReady(SyncJobDefinition job);

    /// <summary>角色降级（主→备）：本节点让出 VIP 后恢复为数据接收方（如 MySQL 重新指向新主）。幂等。</summary>
    Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress);

    /// <summary>当前任务状态快照。</summary>
    SyncJobStatus GetStatus(string jobId);
}

/// <summary>Provider 工厂：按 Kind/Id 解析实现。模块注册点，未来加 Oracle/PG 只加实现+注册。</summary>
public interface ISyncProviderFactory
{

    ISyncProvider? Resolve(SyncKind kind);
    ISyncProvider? ResolveById(string providerId);
    IReadOnlyList<EngineDescriptor> DescribeAll();
}

/// <summary>
/// 可选能力接口：主节点探测「对端是否实际挂载了本任务的副本」。实现者（如 PG 流复制）参与
/// 引擎 reconcile 的复核——主侧自身 InitialSyncDone=true 但对端无副本时（failover 后新备机空手
/// 归队、而新主标记已真），仍需重新推送种子；不实现者维持仅按自身标记判断的原行为。
/// 语义：true=对端有健康副本（或探测失败，宁可不重种子也不误触发全量推送）；false=对端确无副本。
/// </summary>
public interface IPeerReplicaProbe
{
    Task<bool> PeerHasReplicaAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 可选能力接口：回切/倒换前偏差检测（检测被动侧相对权威侧的多余/更新文件），
/// 实现者向引擎报告「被动侧存在权威侧没有的更新状态」的文件清单——
/// 这些文件在回切后会让被动侧的旧写入覆盖权威侧在接管期间的写入（数据丢失级风险），
/// 引擎据此在回切门控中阻断（Failback.DeviationFiles 阈值）。
/// 返回 null=检测不可用（对端不可达/运行时未建等），由调用方按「未知=阻断」处理；
/// 空清单=零偏差。数据库类任务的收敛由水位/追平门控表达，无需实现本接口。
/// </summary>
public interface ISwitchDivergenceProbe
{
    Task<List<string>?> GetSwitchDivergentFilesAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 可选能力接口：接管数据新鲜度门控（patroni maximum_lag_on_failover 对标）。
/// 引擎在自动接管前询问 Provider「本侧副本此刻有多陈旧」，超过 Heartbeat.MaxReplicaLagSec 阈值则
/// 阻断接管（与 ReplicaUnready 同路径）——防「复制断开数小时后主死，备机照常接管对外提供陈旧数据」。
/// 三值语义（引擎侧判定规则，实现者须遵守）：
///  - Lag 非 null：当前滞后时长（引擎与阈值比较；≤阈值放行）。
///  - Lag null 且 BlockReason 非 null：滞后无法量化但确定存在（如复制通道断开且中继未重放完）——阻断。
///  - 两者均 null：检测不可用（引擎告警放行——连通性三条件已独立保证无脑裂，本门控只管数据新鲜度；
///    典型如「备机已重放完全部已接收数据，主死前未送达的量任何方案都不可知」，patroni 靠 DCS 最后快照
///    近似，双机无 DCS 场景按可用性优先放行）。
/// 只读查询，不得写状态、不得抛出（异常由调用方按「检测异常=阻断」处理）。
/// </summary>
public interface IReplicaLagProbe
{
    Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 计划内切换钩子（引擎在「静默 → 排空」阶段调用，只在当前主机上执行）。
/// 语义：让本机不再产生新的业务变更，并把截至当前的全部变更送到对端、确认对端已应用，
/// 使切换时刻不存在「旧主有、新主没有」的数据（RPO=0）。
/// 三个方法都必须幂等、可被 CancellationToken 打断，且在 .NET Framework 4.8 上可用。
/// 未实现本接口的 Provider 视为「无需静默」——引擎会在事件日志里注明该任务不支持排空。
/// </summary>
public interface IPlannedSwitchoverHook
{
    /// <summary>冻结本机写入（如数据库置只读、文件任务进入只记录不发送态）。返回 null=成功；否则为人可读的失败原因。</summary>
    Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct);

    /// <summary>排空：把截至当前的本机变更全部送达对端并确认已应用。budget 内完成返回 null；
    /// 超预算或失败返回未排空原因（中文，含还差多少）。</summary>
    Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct);

    /// <summary>解除冻结（切换中止回滚、或排空后被要求恢复时调用）。返回 null=成功；否则为人可读的失败原因。</summary>
    Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 可选能力：人工「完全镜像」（job.resync）。与 InitialSyncAsync 的区别在于它会清除目标端
/// 来历不明的条目（周期比对按保护规则不动它们）——只有用户明确发起完全镜像时才这样做。
/// 返回 null=已执行；否则为原因。引擎的 ResyncJobAsync 优先调用本能力，未实现者回退到「置待重种子 + reconcile」。
/// </summary>
public interface IManualResync
{
    Task<string?> FullMirrorAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 可选能力：人工「校验」用的双向差异报告（只读不动数据）——权威侧缺失 / 被动侧多余或更新 / 其余待同步。
/// 返回 null=检测不可用（通道未就绪 / 任务未运行 / 任一侧清单不完整）；空清单=无差异。
/// 与 ISwitchDivergenceProbe（回切门控用的单向「被动侧多余/更新」）不同：备机缺文件时后者会显示通过。
/// </summary>
public interface IVerifyDifferences
{
    Task<IReadOnlyList<string>?> GetVerifyDifferencesAsync(SyncJobDefinition job, CancellationToken ct);
}

/// <summary>
/// 可选能力：Provider 级的跨任务联合校验——单任务的 ValidateSettings 看不到任务之间的冲突
/// （如两个文件任务目标目录重叠而源目录不同，会互相删掉对方推送的文件）。配置保存与对端配置采纳时调用。
/// </summary>
public interface IJobSetValidator
{
    IReadOnlyList<string> ValidateJobSet(IEnumerable<SyncJobDefinition> jobs);
}

/// <summary>
/// 可选能力：备机侧的安全收敛。配置校验不过的任务不会被启动（契约禁止 ValidateSettings 写状态），其数据库
/// 实例可能仍是可写的——引擎在「备机角色 ∧ 校验失败」时调用本入口，由 Provider 把实例收敛为只读等安全态。
/// </summary>
public interface IStandbySafeState
{
    Task EnterStandbySafeStateAsync(SyncJobDefinition job, CancellationToken ct);
}
