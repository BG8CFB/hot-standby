using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>按天日志保留期清理：过期删除、期内保留、非本产品文件不动。</summary>
public class LogJanitorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"hotha-janitor-{Guid.NewGuid():N}");

    public LogJanitorTests() { Directory.CreateDirectory(_dir); }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    private void Touch(string name, DateTime mtime)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "x");
        File.SetLastWriteTime(p, mtime);
    }

    [Fact]
    public void 过期文件删除_期内保留_他文件不动()
    {
        var old = DateTime.Now.AddDays(-30);
        var fresh = DateTime.Now.AddDays(-2);
        Touch("hotha-20260101.log", old);          // 过期：删
        Touch("events-20260101.jsonl", old);        // 过期：删
        Touch("hotha-20991231.log", fresh);         // 文件名是未来日期但按名解析期内：保留
        Touch("hotha-today.log", fresh);            // 名字无日期：不动
        Touch("unrelated-20260101.log", old);       // 非本产品前缀：不动
        Touch("app-notes.txt", old);                // 非日志：不动

        var removed = LogJanitor.Cleanup(_dir, retainDays: 14);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(Path.Combine(_dir, "hotha-20260101.log")));
        Assert.False(File.Exists(Path.Combine(_dir, "events-20260101.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "hotha-today.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "unrelated-20260101.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "app-notes.txt")));
    }

    [Fact]
    public void 保留天数非正或目录不存在_零操作()
    {
        Touch("hotha-20260101.log", DateTime.Now.AddDays(-400));
        Assert.Equal(0, LogJanitor.Cleanup(_dir, 0));
        Assert.True(File.Exists(Path.Combine(_dir, "hotha-20260101.log")));
        Assert.Equal(0, LogJanitor.Cleanup(Path.Combine(_dir, "no-such"), 14));
    }
}
