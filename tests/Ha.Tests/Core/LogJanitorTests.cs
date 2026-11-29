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

    /// <summary>GUI 的异常日志是单文件、文件名不带日期，须按最后写入时间纳入保留期清理（AGT-27）：
    /// 文件名不带日期，不在 hotha-/events- 按天命名的识别范围内，须单独按最后写入时间判定。</summary>
    [Fact]
    public void GUI错误日志_超过保留期删除_期内保留()
    {
        var oldDir = Path.Combine(_dir, "old");
        var freshDir = Path.Combine(_dir, "fresh");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(freshDir);
        var old = Path.Combine(oldDir, "gui-errors.log");
        var fresh = Path.Combine(freshDir, "gui-errors.log");
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-30));
        File.SetLastWriteTime(fresh, DateTime.Now.AddDays(-2));

        Assert.Equal(1, LogJanitor.Cleanup(oldDir, retainDays: 14));
        Assert.False(File.Exists(old));
        Assert.Equal(0, LogJanitor.Cleanup(freshDir, retainDays: 14));
        Assert.True(File.Exists(fresh));
    }

    /// <summary>周期调用入口（AGT-27）：常驻服务可把它挂在既有节拍上，同一目录 24 小时内至多真正清理一次。</summary>
    [Fact]
    public void 周期入口_同目录24小时内至多执行一次()
    {
        var start = DateTime.Now;
        var clock = start;
        LogJanitor.Now = () => clock;
        try
        {
            Touch("hotha-20260101.log", start.AddDays(-30));
            Assert.True(LogJanitor.CleanupIfDue(_dir, 14, out var removed));
            Assert.Equal(1, removed);

            Touch("hotha-20260102.log", start.AddDays(-30));
            clock = start.AddHours(23);
            Assert.False(LogJanitor.CleanupIfDue(_dir, 14, out removed)); // 未到下次清理时机：跳过
            Assert.Equal(0, removed);
            Assert.True(File.Exists(Path.Combine(_dir, "hotha-20260102.log")));

            clock = start.AddHours(25);
            Assert.True(LogJanitor.CleanupIfDue(_dir, 14, out removed));
            Assert.Equal(1, removed);
            Assert.False(File.Exists(Path.Combine(_dir, "hotha-20260102.log")));
        }
        finally
        {
            LogJanitor.Now = () => DateTime.Now;
        }
    }

    [Fact]
    public void 保留天数非正或目录不存在_零操作()
    {
        Touch("hotha-20260101.log", DateTime.Now.AddDays(-400));
        Assert.Equal(0, LogJanitor.Cleanup(_dir, 0));
        Assert.True(File.Exists(Path.Combine(_dir, "hotha-20260101.log")));
        Assert.Equal(0, LogJanitor.Cleanup(Path.Combine(_dir, "no-such"), 14));
    }

    /// <summary>宿主接线守卫（AGT-27）：CleanupIfDue 此前写了没有任何调用方——只在启动时 Cleanup 一次，
    /// 常驻服务连续运行数月等于长期不清。HaAgentService 必须存在周期调用点（源码检索守卫，
    /// 防止接线被无声删掉回到「写了没接线」）。</summary>
    [Fact]
    public void 宿主存在周期清理接线_源码守卫()
    {
        // 从测试程序集向上找仓库根（HotHA.slnx 为标记），测试始终在仓库内运行
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotHA.slnx")))
            dir = dir.Parent!;
        Assert.NotNull(dir);
        var program = Path.Combine(dir.FullName, "src", "Ha.Agent", "Program.cs");
        Assert.True(File.Exists(program), $"未找到 {program}");
        Assert.Contains("CleanupIfDue(", File.ReadAllText(program));
    }
}
