using System.Reflection;
using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Agent.Composition;

/// <summary>
/// 组合根：反射发现所有 ISyncProvider 实现，聚合为一个工厂。
/// 模块化边界：引擎/Core 不引用具体 Provider；新增 Provider 只需新建项目+被 Ha.Agent 引用，此处零改动。
///
/// 程序集来源（两层，实测教训：单文件发布 bundle 不落 dll，AppDomain 已加载集合不含未触碰的 Ha.Sync.*）：
///  1) AppDomain 已加载程序集（框架程序集 + 已 JIT 触碰过的）
///  2) 单文件 bundle 内嵌程序集：按「Ha.Sync.」前缀逐个 Assembly.Load 触发（单文件 Host 会从 bundle 解出）
/// Provider 必须有无参构造；实例化失败仅丢弃该 Provider 不拖垮 Agent。
/// </summary>
public sealed class CompositeProviderFactory : ISyncProviderFactory
{
    private readonly List<ISyncProvider> _providers = new();
    private bool _initialized;

    public CompositeProviderFactory() => EnsureInitialized();

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        var scanned = new HashSet<Assembly>();

        // 1) 已加载程序集
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().ToList())
            ScanAssembly(asm, scanned);

        // 2) 单文件 bundle 内嵌的 Ha.Sync.* 程序集（未触碰不会出现在 GetAssemblies）
        foreach (var name in new[]
                 {
                     "Ha.Sync.Files", "Ha.Sync.MySql", "Ha.Sync.SqlServer", "Ha.Sync.PostgreSql"
                 })
        {
            try
            {
                var asm = Assembly.Load(new AssemblyName(name));
                ScanAssembly(asm, scanned);
            }
            catch
            {
                // 该 Provider 程序集缺失/损坏：跳过（多数据库适配的模块化本来就该允许缺省个别）
            }
        }
    }

    private void ScanAssembly(Assembly asm, HashSet<Assembly> scanned)
    {
        if (!scanned.Add(asm)) return;
        Type[] types;
        try { types = asm.GetTypes(); }
        catch { return; }

        foreach (var t in types)
        {
            if (t.IsAbstract || t.IsInterface) continue;
            if (!typeof(ISyncProvider).IsAssignableFrom(t)) continue;
            var ctor = FindDefaultCapableCtor(t);
            if (ctor is null) continue;
            try
            {
                if (_providers.Any(p => p.GetType() == t)) continue; // 双来源去重
                // 缺陷修复：原 GetConstructor(Type.EmptyTypes) 匹配不到「全可选参构造」（如
                // FileSyncProvider(string? = null)）→ Files Provider 在发布产物中被静默跳过，
                // 同步任务全部报「无可用 Provider」；单测直接 new Provider 从未暴露此断链。
                // 注意 Activator.CreateInstance(t, 空实参) 同样绑不上（默认 binder 要求精确
                // 匹配，实测抛 MissingMethodException），必须显式传默认值数组
                var args = ctor.GetParameters().Select(p => p.DefaultValue).ToArray();
                _providers.Add((ISyncProvider)ctor.Invoke(args)!);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Provider {t.Name} 实例化失败: {ex.Message}");
            }
        }
    }

    /// <summary>具备默认构造能力：真无参构造，或全部参数带默认值的构造（后者须显式传默认值调用）。</summary>
    private static ConstructorInfo? FindDefaultCapableCtor(Type t)
    {
        var parameterless = t.GetConstructor(Type.EmptyTypes);
        if (parameterless is not null) return parameterless;
        return t.GetConstructors().FirstOrDefault(c => c.GetParameters().All(p => p.HasDefaultValue));
    }

    public ISyncProvider? Resolve(SyncKind kind) => kind switch
    {
        SyncKind.MySql => ResolveById("mysql"),
        SyncKind.SqlServer => ResolveById("sqlserver"),
        SyncKind.Files => ResolveById("files"),
        SyncKind.PostgreSql => ResolveById("postgresql"),
        _ => null
    };

    public ISyncProvider? ResolveById(string providerId) =>
        _providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<EngineDescriptor> DescribeAll() =>
        _providers.Select(p => new EngineDescriptor(p.Id, p.DisplayName, p.SupportedVersions, "")).ToList();
}
