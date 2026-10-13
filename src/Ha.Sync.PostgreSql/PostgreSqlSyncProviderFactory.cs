using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// PostgreSQL Provider 工厂：只注册 PostgreSQL 一种引擎（Id="postgresql"）。
/// 注册点：全局组合根 Ha.Agent.CompositeProviderFactory 反射发现本类，无需修改引擎代码。
/// </summary>
public sealed class PostgreSqlSyncProviderFactory : ISyncProviderFactory
{
    private readonly PostgreSqlSyncProvider _provider = new();
    private readonly IReadOnlyList<EngineDescriptor> _describe;

    public PostgreSqlSyncProviderFactory()
    {
        _describe = new[]
        {
            new EngineDescriptor(
                _provider.Id,
                _provider.DisplayName,
                _provider.SupportedVersions,
                "原生流复制托管（patroni/repmgr 同款内核机制）；物理复制槽 + pg_basebackup 种子 + standby.signal/recovery.conf；"
                + "支持 PostgreSQL 10~17 全版本；接管=pg_promote/pg_ctl promote，回切=pg_rewind（失败自动回退全量重种子）"),
        };
    }

    public ISyncProvider? Resolve(SyncKind kind) => kind == SyncKind.PostgreSql ? _provider : null;

    public ISyncProvider? ResolveById(string providerId) =>
        string.Equals(providerId, _provider.Id, StringComparison.OrdinalIgnoreCase) ? _provider : null;

    public IReadOnlyList<EngineDescriptor> DescribeAll() => _describe;
}
