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
            + "接管=WITH RECOVERY，回切需全量重新种子（见 DemoteAsync 取舍说明）。")
    };
}
