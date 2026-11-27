using Ha.Agent.Composition;
using Ha.Core.Support;
using Xunit;
using SqlServerEventSink = Ha.Sync.SqlServer.EventSink;
using PostgreSqlEventSink = Ha.Sync.PostgreSql.EventSink;

namespace Ha.Tests;

/// <summary>
/// 审计缺陷 C16 回归：EventSink（Provider 静态事件出口）→ ProviderEventBridge → RingEventLog 的转发链。
/// Alerter 本体难以替身（告警通道是 Windows 事件日志 + SMTP，均为单测不可断言的外部副作用），
/// 故以「订阅 RingEventLog.OnAppended 的假告警器」代替——这与真 Alerter 的接入点完全一致，
/// 足以证明事件到达告警链入口、级别映射与来源标签正确；Alerter 自身的级别门另用 ShouldAlert 纯函数锁定。
/// 须挂 EnvSensitive 串行：这里往 Provider 的静态事件出口打测试事件，并临时替换进程级的 Console.Out；
/// 并行时这些事件会被恰好正在捕获同一事件源的 Provider 测试当成自己的。
/// </summary>
[Collection("EnvSensitive")]
public sealed class ProviderEventBridgeTests : IDisposable
{
    /// <summary>假告警器：镜像 Alerter 的接入方式（订阅 OnAppended），只记录不做 IO。</summary>
    private sealed class FakeAlerter : IDisposable
    {
        private readonly RingEventLog _log;
        private readonly Action<DateTime, string, string> _handler;
        public List<(string Level, string Message)> Received { get; } = new();

        public FakeAlerter(RingEventLog log)
        {
            _log = log;
            _handler = (_, level, message) => Received.Add((level, message));
            log.OnAppended += _handler;
        }

        public void Dispose() => _log.OnAppended -= _handler;
    }

    [Fact]
    public void Bridge_ForwardsSqlServerEvents_WithLevelAndTag()
    {
        var log = new RingEventLog();
        using var fake = new FakeAlerter(log);
        ProviderEventBridge.Attach(log);

        SqlServerEventSink.Warn("同步滞后 301s 超阈值 300s（任务 [db1]）");
        SqlServerEventSink.Error("任务 [db1] 同步持续异常（每 5 分钟限频上报）: boom");

        Assert.Equal(2, fake.Received.Count);
        Assert.Equal(("WARN", "[sqlserver] 同步滞后 301s 超阈值 300s（任务 [db1]）"), fake.Received[0]);
        Assert.Equal(("ERROR", "[sqlserver] 任务 [db1] 同步持续异常（每 5 分钟限频上报）: boom"), fake.Received[1]);
    }

    [Fact]
    public void Bridge_ForwardsPostgreSqlEvents_WithLevelAndTag()
    {
        var log = new RingEventLog();
        using var fake = new FakeAlerter(log);
        ProviderEventBridge.Attach(log);

        PostgreSqlEventSink.Warn("wal_log_hints=off 且 data checksums 未开启");
        PostgreSqlEventSink.Error("任务 [pg1] 降级尾日志处理失败");

        Assert.Equal(2, fake.Received.Count);
        Assert.StartsWith("[postgresql] ", fake.Received[0].Message);
        Assert.Equal("WARN", fake.Received[0].Level);
        Assert.StartsWith("[postgresql] ", fake.Received[1].Message);
        Assert.Equal("ERROR", fake.Received[1].Level);
    }

    [Fact]
    public void Bridge_Detach_StopsForwarding()
    {
        var log = new RingEventLog();
        using var fake = new FakeAlerter(log);
        ProviderEventBridge.Attach(log);
        ProviderEventBridge.Detach();

        SqlServerEventSink.Warn("解绑后不应再转发");

        Assert.Empty(fake.Received);
    }

    [Fact]
    public void Bridge_AttachTwice_IsIdempotent_NoDuplicateForwarding()
    {
        // 同一进程内服务热重启（Stop→Start）会再次 Attach，不得产生重复订阅/重复告警
        var log = new RingEventLog();
        using var fake = new FakeAlerter(log);
        ProviderEventBridge.Attach(log);
        ProviderEventBridge.Attach(log);

        SqlServerEventSink.Error("只应收到一次");

        Assert.Single(fake.Received);
    }

    [Fact]
    public void Bridge_EventsAlsoLandInRingLog_ForFilePersistenceAndGui()
    {
        // RingEventLog 是落盘与 GUI 展示的数据源：桥接后事件必须进入环形日志，而非只走告警
        var log = new RingEventLog();
        ProviderEventBridge.Attach(log);

        SqlServerEventSink.Warn("同步滞后 301s 超阈值 300s（任务 [db1]）");

        var entry = Assert.Single(log.Snapshot());
        Assert.Equal("WARN", entry.Level);
        Assert.StartsWith("[sqlserver] ", entry.Message);
    }

    [Fact]
    public void EventSink_StillWritesToConsole_ConsoleModeStaysVisible()
    {
        // 桥接是加法不是替换：控制台直跑形态下 Console 输出必须保留
        var log = new RingEventLog();
        ProviderEventBridge.Attach(log);
        var original = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try { SqlServerEventSink.Warn("控制台仍可见"); }
        finally { Console.SetOut(original); }

        Assert.Contains("[HotHA][sqlserver] [WARN] 控制台仍可见", sw.ToString());
    }

    // ---- Alerter 级别门（C16 修复点：「滞后」入关键词白名单）----

    [Theory]
    [InlineData("WARN", "同步滞后 301s 超阈值 300s（任务 [db1]）", true)]   // C16 核心场景：滞后告警必须放行
    [InlineData("WARN", "wal_log_hints=off——故障接管后原主将无法 pg_rewind 在线回切", true)] // 「接管」关键词
    [InlineData("ERROR", "任意错误内容都放行", true)]                        // ERROR 全收
    [InlineData("INFO", "心跳正常", false)]                                 // 普通 INFO 不告
    [InlineData("WARN", "常规警告无关键词", false)]                          // 无关键词 WARN 不告（防告警风暴）
    [InlineData("INFO", "故障切换完成", true)]                              // 关键词 INFO 告（如切换完成）
    public void Alerter_ShouldAlert_KeywordGate(string level, string message, bool expected)
    {
        Assert.Equal(expected, Alerter.ShouldAlert(level, message));
    }

    public void Dispose() => ProviderEventBridge.Detach();
}
