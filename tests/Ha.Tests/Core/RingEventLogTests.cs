using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>环形事件日志的订阅者隔离（AGT-26）：任一订阅者抛异常不得反噬日志调用点
/// （引擎循环 / Provider 内的 Info、Error 调用），也不得阻断其余订阅者。</summary>
public class RingEventLogTests
{
    [Fact]
    public void 订阅者抛异常_不反噬调用点_其余订阅者照常收到()
    {
        var log = new RingEventLog();
        var faulting = 0;
        var healthy = 0;
        log.OnAppended += (_, _, _) => { faulting++; throw new InvalidOperationException("订阅者自身故障"); };
        log.OnAppended += (_, _, _) => healthy++;

        var ex = Record.Exception(() => log.Error("引擎循环里的一条错误"));

        Assert.Null(ex);
        Assert.Equal(1, faulting);
        Assert.Equal(1, healthy);
        Assert.Single(log.Snapshot());

        // 后续日志照常入环并投递
        log.Warn("第二条");
        Assert.Equal(2, faulting);
        Assert.Equal(2, healthy);
        Assert.Equal(2, log.Snapshot().Count);
    }

    [Fact]
    public void 无订阅者或订阅者正常_行为不变()
    {
        var log = new RingEventLog();
        var seen = new List<(DateTime, string, string)>();
        log.OnAppended += (t, l, m) => seen.Add((t, l, m));
        log.Info("i");
        log.Warn("w");
        log.Error("e");
        Assert.Equal(new[] { "INFO", "WARN", "ERROR" }, seen.Select(s => s.Item2).ToArray());
        Assert.Equal(3, log.Snapshot().Count);
    }
}
