using Ha.Agent.Composition;
using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>组合根反射发现的回归测试（缺陷修复：全可选参构造曾被 GetConstructor(EmptyTypes)
/// 静默跳过——Files Provider 在发布产物里不可见，所有文件同步任务报「无可用 Provider」；
/// 单测因直接 new Provider 从未暴露，e2e-files 实测断链后补）。</summary>
public class CompositeProviderFactoryTests
{
    [Fact]
    public void Resolve_FindsAllFourProviders_IncludingAllOptionalCtorTypes()
    {
        var factory = new CompositeProviderFactory();
        Assert.NotNull(factory.Resolve(SyncKind.Files));
        Assert.NotNull(factory.Resolve(SyncKind.MySql));
        Assert.NotNull(factory.Resolve(SyncKind.SqlServer));
        Assert.NotNull(factory.Resolve(SyncKind.PostgreSql));
    }

    [Fact]
    public void DescribeAll_ListsAllFourEngineIds()
    {
        var ids = new CompositeProviderFactory().DescribeAll().Select(d => d.ProviderId.ToLowerInvariant()).ToHashSet();
        Assert.Superset(new HashSet<string> { "files", "mysql", "sqlserver", "postgresql" }, ids);
    }
}
