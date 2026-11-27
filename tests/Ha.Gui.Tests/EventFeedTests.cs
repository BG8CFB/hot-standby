using System.Collections.ObjectModel;
using System.Text;
using Ha.Core.Contracts;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>事件流的合并、裁剪、清除水位与筛选（GUI-01、GUI-32）。</summary>
public class EventFeedTests
{
    private static readonly DateTime T0 = new(2026, 11, 26, 10, 0, 0);

    private static EventLineDto Ev(int secondsAgo, string message, string level = "INFO") =>
        new(T0.AddSeconds(-secondsAgo), level, message);

    private static List<EventItem> Merge(IEnumerable<EventItem> known, IReadOnlyList<EventLineDto>? tail, int limit, DateTime? cleared = null) =>
        EventFeed.Merge(known, tail, new List<OperationRecord>(), new List<(DateTime, string, string)>(), limit, cleared);

    [Fact]
    public void 服务事件按时间正序到达_合并后最新在上()
    {
        // 服务端 logs 返回的是时间正序（旧 → 新）的尾段
        var tail = new List<EventLineDto> { Ev(60, "第一条"), Ev(30, "第二条"), Ev(0, "第三条") };
        var merged = Merge(Array.Empty<EventItem>(), tail, EventFeed.DefaultLimit);
        Assert.Equal(new[] { "第三条", "第二条", "第一条" }, merged.Select(m => m.Message));
    }

    [Fact]
    public void 裁剪时保留最新的事件()
    {
        // 旧实现裁剪时丢的是最新 N 条，留下的是尾段里最旧的
        var tail = new List<EventLineDto> { Ev(40, "旧1"), Ev(30, "旧2"), Ev(20, "新1"), Ev(10, "新2"), Ev(0, "新3") };
        var merged = Merge(Array.Empty<EventItem>(), tail, limit: 2);
        Assert.Equal(new[] { "新3", "新2" }, merged.Select(m => m.Message));
    }

    [Fact]
    public void 三路来源按时间倒序合并_同一条不重复()
    {
        var tail = new List<EventLineDto> { Ev(50, "服务事件"), Ev(10, "服务最新") };
        var ops = new List<OperationRecord>
        {
            new(T0.AddSeconds(-40), "DOMAIN\\ops", "切换", true, ""),
            new(T0.AddSeconds(-5), "DOMAIN\\ops", "暂停同步", false, "服务没有运行"),
        };
        var local = new List<(DateTime, string, string)> { (T0.AddSeconds(-30), "WARN", "控制台本地事件") };
        var merged = EventFeed.Merge(Array.Empty<EventItem>(), tail.Concat(tail).ToList(), ops, local, EventFeed.DefaultLimit, null);
        Assert.Equal(
            new[] { "操作记录：DOMAIN\\ops 暂停同步 —— 失败：服务没有运行", "服务最新", "控制台本地事件", "操作记录：DOMAIN\\ops 切换 —— 成功", "服务事件" },
            merged.Select(m => m.Message));
        Assert.Equal(new[] { EventKind.Operation, EventKind.Info, EventKind.Warning, EventKind.Operation, EventKind.Info }, merged.Select(m => m.Kind));
        Assert.Equal(new[] { EventSource.Console, EventSource.Service, EventSource.Console, EventSource.Console, EventSource.Service }, merged.Select(m => m.Source));
    }

    [Fact]
    public void 清除显示之后旧事件不再回来()
    {
        var tail = new List<EventLineDto> { Ev(300, "已清除的旧事件") };
        var clearedAt = T0.AddSeconds(-100);
        var merged = Merge(Array.Empty<EventItem>(), tail, EventFeed.DefaultLimit, clearedAt);
        Assert.Empty(merged);

        // 服务端每轮仍会重拉这条旧事件；水位之后新产生的事件照常出现
        tail.Add(Ev(30, "清除后的新事件"));
        merged = Merge(merged, tail, EventFeed.DefaultLimit, clearedAt);
        Assert.Equal(new[] { "清除后的新事件" }, merged.Select(m => m.Message));
    }

    [Fact]
    public void 增量合并就地调整_已有行对象与顺序保持不变()
    {
        var rows = new ObservableCollection<EventItem>
        {
            new(T0, EventKind.Info, EventSource.Service, "最新"),
            new(T0.AddMinutes(-1), EventKind.Info, EventSource.Service, "次新"),
            new(T0.AddMinutes(-5), EventKind.Info, EventSource.Service, "将被挤出"),
        };
        var oldest = rows[2];
        var newest = rows[0];
        var desired = new List<EventItem>
        {
            new(T0.AddSeconds(10), EventKind.Warning, EventSource.Service, "刚到的"),
            newest,
            new(T0.AddMinutes(-1), EventKind.Info, EventSource.Service, "次新"),
        };
        EventFeed.Reconcile(rows, desired);
        Assert.Equal(new[] { "刚到的", "最新", "次新" }, rows.Select(r => r.Message));
        Assert.Same(newest, rows[1]);                       // 已有行对象原样保留（选中与滚动位置不丢）
        Assert.DoesNotContain(rows, r => ReferenceEquals(r, oldest));
    }

    [Fact]
    public void 筛选条件_级别_来源_时间_关键字()
    {
        var now = T0;
        var items = new[]
        {
            new EventItem(now.AddMinutes(-1), EventKind.Error, EventSource.Service, "MySQL数据同步 同步中断"),
            new EventItem(now.AddMinutes(-2), EventKind.Warning, EventSource.Service, "系统盘使用率 91%"),
            new EventItem(now.AddMinutes(-3), EventKind.Info, EventSource.Console, "操作记录：ops 切换"),
            new EventItem(now.AddHours(-2), EventKind.Info, EventSource.Service, "两小时前的信息"),
        };
        Assert.Equal(4, items.Count(i => EventFilter.Default.Passes(i, now)));
        Assert.Equal(2, items.Count(i => new EventFilter(false, true, true, null, null, "").Passes(i, now)));
        Assert.Equal(1, items.Count(i => new EventFilter(true, true, true, EventSource.Console, null, "").Passes(i, now)));
        Assert.Equal(3, items.Count(i => new EventFilter(true, true, true, null, TimeSpan.FromHours(1), "").Passes(i, now)));
        Assert.Equal(1, items.Count(i => new EventFilter(true, true, true, null, null, "mysql").Passes(i, now)));
        Assert.Equal(1, items.Count(i => new EventFilter(true, true, true, null, null, "控制台").Passes(i, now)));
    }

    [Fact]
    public void 导出为按时间正序的制表符分隔文本()
    {
        var items = new[]
        {
            new EventItem(T0, EventKind.Warning, EventSource.Service, "较新\r\n带换行"),
            new EventItem(T0.AddMinutes(-1), EventKind.Info, EventSource.Console, "较旧"),
        };
        var text = EventFeed.Export(items);
        var lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("时间\t级别\t来源\t内容", lines[0]);
        Assert.EndsWith("\t信息\t控制台\t较旧", lines[1]);
        Assert.EndsWith("\t警告\t后台服务\t较新 带换行", lines[2]);
    }

    [Theory]
    [InlineData("WARN", EventKind.Warning)]
    [InlineData("warning", EventKind.Warning)]
    [InlineData("ERROR", EventKind.Error)]
    [InlineData("FATAL", EventKind.Error)]
    [InlineData("INFO", EventKind.Info)]
    [InlineData("Trace", EventKind.Info)]
    [InlineData(null, EventKind.Info)]
    public void 服务日志级别归一化_无法识别的按信息处理(string? level, EventKind expected)
    {
        Assert.Equal(expected, EventFeed.KindOf(level));
    }
}
