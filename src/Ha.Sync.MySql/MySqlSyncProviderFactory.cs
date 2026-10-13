using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.MySql;

/// <summary>
/// MySQL Provider 工厂：只注册 MySQL 一种引擎（Id="mysql"）。
/// 全局组合根 Ha.Agent.CompositeProviderFactory 会反射发现本类，无需修改引擎代码。
/// </summary>
public sealed class MySqlSyncProviderFactory : ISyncProviderFactory
{
    private readonly MySqlSyncProvider _provider = new();
    private readonly IReadOnlyList<EngineDescriptor> _describe;

    public MySqlSyncProviderFactory()
    {
        _describe = new[]
        {
            new EngineDescriptor(
                _provider.Id,
                _provider.DisplayName,
                _provider.SupportedVersions,
                "原生异步复制（GTID 优先，binlog 位点回退）；支持 MySQL 5.7 / 8.0"),
        };
    }

    public ISyncProvider? Resolve(SyncKind kind) => kind == SyncKind.MySql ? _provider : null;

    public ISyncProvider? ResolveById(string providerId) =>
        string.Equals(providerId, _provider.Id, StringComparison.OrdinalIgnoreCase) ? _provider : null;

    public IReadOnlyList<EngineDescriptor> DescribeAll() => _describe;
}
