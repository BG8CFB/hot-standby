using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL Server 同步 Provider 工厂：把 SyncKind.SqlServer / providerId "sqlserver" 解析到共享单例实现。
/// 注册点：引擎装配时 new 本工厂加入工厂列表即可，其他模块零改动。
/// </summary>
public sealed class SqlServerSyncProviderFactory : ISyncProviderFactory
{
    private readonly SqlServerSyncProvider _provider = new();

    public ISyncProvider? Resolve(SyncKind kind) =>
        kind == SyncKind.SqlServer ? _provider : null;

    public ISyncProvider? ResolveById(string providerId) =>
        providerId.Equals(_provider.Id, StringComparison.OrdinalIgnoreCase) ? _provider : null;

    public IReadOnlyList<EngineDescriptor> DescribeAll() => new[]
    {
        new EngineDescriptor(
            _provider.Id,
            _provider.DisplayName,
            _provider.SupportedVersions,
            "托管原生日志传送：主节点 BACKUP LOG 推送、备节点按 LSN 顺序 RESTORE WITH NORECOVERY；"
            + "兼容 SQL Server 2012~2022 全版本（不依赖镜像/AG 的版本与许可证限制）；"
            + "接管=WITH RECOVERY，回切需全量重新种子（见 DemoteAsync 取舍说明）。"
            + "前提：同步期间本库不得有其它非 COPY_ONLY 的日志备份（维护计划/备份软件/手工 BACKUP LOG 会截断同一段日志，"
            + "备端将反复断链）；备节点 SQL Server 版本不得低于主节点；BACKUP LOG 失败时主库事务日志无法截断，备份盘剩余空间受监视并告警。")
    };
}
