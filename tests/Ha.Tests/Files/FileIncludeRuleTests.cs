using Ha.Core.Models;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 文件同步包含规则与递归开关：
/// Includes 白名单（空=全含，向后兼容）、Recursive=false 仅顶层、include∩exclude 交集语义。
/// 纯文件系统逻辑测试（MirrorScanner/GlobMatcher/FileSyncSettings 解析），不驱动引擎与固定端口。
/// </summary>
public class FileIncludeRuleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hotha-inc-{Guid.NewGuid():N}");

    public FileIncludeRuleTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* 尽力清理 */ }
    }

    private void Touch(string rel, string content = "x")
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    /// <summary>include 白名单：仅 *.db（含子目录中的）进清单，其余不进。</summary>
    [Fact]
    public void Include白名单_仅命中文件进清单()
    {
        Touch("a.db");
        Touch("b.txt");
        Touch("sub\\c.db");
        Touch("sub\\d.log");

        var (items, complete) = MirrorScanner.ScanLocal(_root, Array.Empty<string>(), new[] { "*.db" });
        Assert.True(complete);
        var files = items.Where(i => !i.IsDirectory).Select(i => i.RelativePath).ToList();
        Assert.Contains("a.db", files);
        Assert.Contains("sub\\c.db", files); // 文件名模式命中子目录文件（对齐 exclude 的按名匹配语义）
        Assert.DoesNotContain("b.txt", files);
        Assert.DoesNotContain("sub\\d.log", files);
    }

    /// <summary>include∩exclude 交集：include *.db 后 exclude 再剔除子目录中的（路径模式）。</summary>
    [Fact]
    public void Include与Exclude交集_先选入再剔除()
    {
        Touch("a.db");
        Touch("sub\\c.db");

        var (items, _) = MirrorScanner.ScanLocal(_root, new[] { "sub/*" }, new[] { "*.db" });
        var files = items.Where(i => !i.IsDirectory).Select(i => i.RelativePath).ToList();
        Assert.Contains("a.db", files);
        Assert.DoesNotContain("sub\\c.db", files); // include 选中但被 exclude 剔除
    }

    /// <summary>非递归开关：recursive=false 仅顶层，子目录条目本身保留但不展开。</summary>
    [Fact]
    public void 非递归_仅扫顶层()
    {
        Touch("top.txt");
        Touch("sub\\deep.txt");

        var (items, _) = MirrorScanner.ScanLocal(_root, Array.Empty<string>(), null, recursive: false);
        var paths = items.Select(i => i.RelativePath).ToList();
        Assert.Contains("top.txt", paths);
        Assert.Contains("sub", paths);          // 子目录条目本身在顶层清单（推送时会建目录）
        Assert.DoesNotContain("sub\\deep.txt", paths); // 但不展开
    }

    /// <summary>空 include = 全部包含（未配置时的既有语义，向后兼容）。</summary>
    [Fact]
    public void 空Include_全部包含_兼容旧行为()
    {
        Touch("a.txt");
        Touch("sub\\b.log");

        var (items, _) = MirrorScanner.ScanLocal(_root, Array.Empty<string>());
        Assert.Equal(3, items.Count); // a.txt + sub + sub\b.log
    }

    /// <summary>Settings 解析：Includes/Recursive 双键名（PascalCase/camelCase）与默认值。</summary>
    [Fact]
    public void Settings解析_包含与递归_双键名与默认值()
    {
        var s1 = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Kind = SyncKind.Files,
            Settings = new Dictionary<string, string>
            {
                ["SourceDir"] = _root,
                ["Includes"] = "*.db;*.bak",
                ["Recursive"] = "false"
            }
        });
        Assert.Equal(new[] { "*.db", "*.bak" }, s1.Includes);
        Assert.False(s1.Recursive);

        // camelCase 别名与缺省（不写=全含+递归，既有配置零影响）
        var s2 = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Kind = SyncKind.Files,
            Settings = new Dictionary<string, string>
            {
                ["sourceDir"] = _root,
                ["include"] = "*.db"
            }
        });
        Assert.Equal(new[] { "*.db" }, s2.Includes);
        Assert.True(s2.Recursive);

        var s3 = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Kind = SyncKind.Files,
            Settings = new Dictionary<string, string> { ["SourceDir"] = _root }
        });
        Assert.Empty(s3.Includes);
        Assert.True(s3.Recursive);
    }
}
