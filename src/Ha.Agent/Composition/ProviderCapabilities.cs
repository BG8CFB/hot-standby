using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Agent.Composition;

/// <summary>
/// Provider 的可选能力解析：先看 Provider 是否声明了 Ha.Core 里的能力接口；尚未声明、但方法已经具备的 Provider
/// （能力契约与 Provider 实现分属不同波次）按具体类型桥接。对具体 Provider 类型的认知集中在本文件（组合根），
/// 引擎层只拿到委托。Provider 声明对应接口后，同名的具体类型分支即成为死代码，应删除。
/// </summary>
internal static class ProviderCapabilities
{
    /// <summary>人工完全镜像；null=该 Provider 不支持。</summary>
    public static Func<SyncJobDefinition, CancellationToken, Task<string?>>? FullMirror(ISyncProvider provider)
    {
        if (provider is IManualResync declared) return declared.FullMirrorAsync;
        if (provider is Ha.Sync.Files.FileSyncProvider files) return files.FullMirrorAsync;
        return null;
    }

    /// <summary>人工校验用的双向差异报告；null=该 Provider 不支持。</summary>
    public static Func<SyncJobDefinition, CancellationToken, Task<IReadOnlyList<string>?>>? VerifyDifferences(ISyncProvider provider)
    {
        if (provider is IVerifyDifferences declared) return declared.GetVerifyDifferencesAsync;
        if (provider is Ha.Sync.Files.FileSyncProvider files) return files.GetVerifyDifferencesAsync;
        return null;
    }

    /// <summary>Provider 级跨任务联合校验；null=该 Provider 不支持。</summary>
    public static Func<IEnumerable<SyncJobDefinition>, IReadOnlyList<string>>? JobSetValidator(ISyncProvider provider)
    {
        if (provider is IJobSetValidator declared) return declared.ValidateJobSet;
        if (provider is Ha.Sync.Files.FileSyncProvider) return Ha.Sync.Files.FileSyncProvider.ValidateJobSet;
        return null;
    }
}
