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
