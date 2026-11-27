using System.Net;
using System.Net.Sockets;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 告警器（AGT-13 / AGT-26）：节流键按事件类别、发送失败落日志且限频、notify.json 的 To 为 null 时容错。
/// SMTP 通道用回环「接受即断开」的假服务统计真实发送次数——走的是 Alerter 的真实 SmtpClient 路径，
/// 不替换任何内部实现；断开即失败，顺带覆盖失败留痕。
/// </summary>
public class AlerterTests
{
    /// <summary>回环假 SMTP：每条入站连接计数后立刻断开（不握手）。</summary>
    private sealed class CountingSmtpSink : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private int _connections;

        public CountingSmtpSink()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception) { return; } // Stop 后 Accept 抛异常即退出
                Interlocked.Increment(ref _connections);
                client.Dispose();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    private static NotifyConfig Cfg(CountingSmtpSink sink) => new()
    {
        SmtpHost = "127.0.0.1",
        SmtpPort = sink.Port,
        From = "hotha@test.local",
        To = { "ops@test.local", "backup@test.local" },
        ThrottleSec = 300,
    };

    private static async Task UntilAsync(Func<bool> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline && !condition()) await Task.Delay(50);
    }

    [Fact]
    public async Task 不同类别的两条错误_节流窗口内都要发出()
    {
        using var sink = new CountingSmtpSink();
        var log = new RingEventLog();
        using var alerter = new Alerter(Cfg(sink), log);

        // 故障切换序列的典型相邻两条：一条关于 VIP、一条关于同步——值班人两条都需要看到
        log.Error("VIP 绑定失败：地址已被占用");
        log.Error("同步任务 job1 失败：连接被拒绝");

        await UntilAsync(() => sink.Connections >= 2, TimeSpan.FromSeconds(15));
        await Task.Delay(800); // 稳定窗口：之后不应再出现第三条连接
        Assert.Equal(2, sink.Connections);
    }

    [Fact]
    public async Task 同一类别的两条错误_窗口内只发第一封()
    {
        using var sink = new CountingSmtpSink();
        var log = new RingEventLog();
        using var alerter = new Alerter(Cfg(sink), log);

        log.Error("VIP 绑定失败：地址已被占用");
        log.Error("VIP 漂移超时，VIP 回绑失败");

        await UntilAsync(() => sink.Connections >= 1, TimeSpan.FromSeconds(15));
        await Task.Delay(1500);
        Assert.Equal(1, sink.Connections);
    }

    [Fact]
    public async Task 发送失败_落日志并限频_且不再触发邮件()
    {
        using var sink = new CountingSmtpSink();
        var log = new RingEventLog();
        using var alerter = new Alerter(Cfg(sink), log);

        log.Error("VIP 绑定失败：地址已被占用");
        log.Error("同步任务 job1 失败：连接被拒绝");
        log.Error("磁盘空间水位超过阈值，写入失败");

        await UntilAsync(() => sink.Connections >= 3, TimeSpan.FromSeconds(15));
        await UntilAsync(() => log.Snapshot().Any(e => e.Message.Contains("告警邮件发送失败")), TimeSpan.FromSeconds(15));
        await Task.Delay(1500);

        // 三次发送全部失败：留痕有且仅有一条（限频），不再完全静默
        var failures = log.Snapshot().Where(e => e.Message.Contains("告警邮件发送失败")).ToList();
        Assert.Single(failures);
        Assert.Equal("WARN", failures[0].Level);
        // 留痕自身不得再触发邮件（否则失败→留痕→再失败的无穷递归）
        Assert.Equal(3, sink.Connections);
    }

    [Fact]
    public void To为null_不抛异常且判定为未启用邮件()
    {
        var cfg = System.Text.Json.JsonSerializer.Deserialize<NotifyConfig>("""{"SmtpHost":"127.0.0.1","From":"a@b","To":null}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var log = new RingEventLog();
        using var alerter = new Alerter(cfg, log); // 被测点：构造后第一条 ERROR 不得因 To 为 null 而 NRE

        var ex = Record.Exception(() => log.Error("VIP 绑定失败"));
        Assert.Null(ex);
        Assert.False(cfg.SmtpEnabled);
        Assert.Single(log.Snapshot());
    }

    /// <summary>节流时间以「发送成功」为准（CORE2-26）：失败的类别不能被计入节流窗——否则 SMTP 抖动时
    /// 这一整类告警在窗口内都发不出去。失败后的重试有最小间隔兜底，不会来一条事件就立刻重发。</summary>
    [Fact]
    public async Task 发送失败的类别_不计入节流窗_过了重试间隔会再发_成功后才进入节流窗()
    {
        using var sink = new CountingSmtpSink();
        var log = new RingEventLog();
        using var alerter = new Alerter(Cfg(sink), log);
        var oldRetry = Alerter.MailFailureRetryInterval;
        Alerter.MailFailureRetryInterval = TimeSpan.FromMilliseconds(120);
        try
        {
            var attempts = 0;
            var deliverable = false; // 「SMTP 是否可用」
            alerter.MailSenderOverride = (_, _) => { Interlocked.Increment(ref attempts); return deliverable; };

            log.Error("VIP 绑定失败：地址已被占用");
            await UntilAsync(() => Volatile.Read(ref attempts) >= 1, TimeSpan.FromSeconds(5));

            // 刚失败：重试间隔内的同类事件不立刻重发
            for (var i = 0; i < 5; i++) log.Error("VIP 漂移超时，VIP 回绑失败");
            await Task.Delay(60);
            Assert.Equal(1, Volatile.Read(ref attempts));

            // 过了重试间隔：同类事件仍会触发新的发送尝试（失败没有被当成「已发」）
            await UntilAsync(() => Volatile.Read(ref attempts) >= 2, () => { deliverable = true; log.Error("VIP 回绑失败"); return false; }, TimeSpan.FromSeconds(5));
            await Task.Delay(300);

            // 这次发成功了：节流窗口内同类事件不再发
            var after = Volatile.Read(ref attempts);
            for (var i = 0; i < 5; i++) log.Error("VIP 漂移超时");
            await Task.Delay(400);
            Assert.InRange(Volatile.Read(ref attempts), after, after + 1);
        }
        finally
        {
            Alerter.MailFailureRetryInterval = oldRetry;
        }
    }

    /// <summary>带动作的等待：每轮先执行一次 act 再检查条件（用来「持续制造事件直到发生重试」）。</summary>
    private static async Task UntilAsync(Func<bool> condition, Func<bool> act, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline && !condition())
        {
            act();
            await Task.Delay(50);
        }
        Assert.True(condition(), "等待的条件在预算内没有达成");
    }
}
