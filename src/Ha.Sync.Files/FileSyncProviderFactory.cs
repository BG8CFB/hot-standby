using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.Files;

/// <summary>文件同步模块工厂（组合根通过反射发现）。</summary>
public sealed class FileSyncProviderFactory : ISyncProviderFactory
{
    private readonly FileSyncProvider _provider = new();

    public ISyncProvider? Resolve(SyncKind kind) => kind == SyncKind.Files ? _provider : null;

    public ISyncProvider? ResolveById(string providerId) =>
        string.Equals(providerId, _provider.Id, StringComparison.OrdinalIgnoreCase) ? _provider : null;

    public IReadOnlyList<EngineDescriptor> DescribeAll() => new[]
    {
        new EngineDescriptor(_provider.Id, _provider.DisplayName, _provider.SupportedVersions,
            "目录实时镜像：Watcher 防抖增量推送 + 周期全量比对兜底；中文路径全程字面量处理")
    };
}
