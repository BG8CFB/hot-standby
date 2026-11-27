using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 事件外部钩子（repmgr event notification 对标）：
/// 真实 cmd.exe 执行（写标记文件）+ 超时强杀 + 同命令重入跳过 + 上下文环境变量 + 触发器不匹配不执行。
/// </summary>
public class EventHookRunnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"hotha-hook-{Guid.NewGuid():N}");

    public EventHookRunnerTests() { Directory.CreateDirectory(_dir); }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    private string Marker => Path.Combine(_dir, "mark.txt");

    private static EventHookConfig Hook(string trigger, string command, int timeoutSec = 30) => new()
    {
        Trigger = trigger,
        Command = command,
        TimeoutSec = timeoutSec
    };

    /// <summary>等待标记文件出现（cmd 异步执行），超时返回假。</summary>
    private async Task<bool> WaitMarkerAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(Marker)) return true;
            await Task.Delay(100);
        }
        return File.Exists(Marker);
    }

    [Fact]
    public async Task 匹配触发器_执行命令写入标记()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        runner.Fire(new[] { Hook(EventTriggers.Takeover, $"cmd /c echo ok > \"{Marker}\"") },
            EventTriggers.Takeover, "NODE-A", "Standby", "测试接管");
        Assert.True(await WaitMarkerAsync(TimeSpan.FromSeconds(10)), "钩子命令未在预算内写出标记");
        // 命令结束后的完成留痕（限 15s：cmd 启动+执行）
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !log.Snapshot().Any(e => e.Message.Contains("已执行"))) await Task.Delay(100);
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("事件钩子 [Takeover] 已执行"));
    }

    [Fact]
    public async Task 上下文经环境变量传递_不进命令行()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        runner.Fire(new[] { Hook(EventTriggers.Demote, $"cmd /c echo %HOTHA_EVENT%/%HOTHA_NODE% > \"{Marker}\"") },
            EventTriggers.Demote, "NODE-B", "Primary", "手动倒换");
        Assert.True(await WaitMarkerAsync(TimeSpan.FromSeconds(10)));
        var content = File.ReadAllText(Marker).Trim();
        Assert.Equal("Demote/NODE-B", content);
    }

    [Fact]
    public async Task 超时强杀并告警()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        // ping -n 15 挂 ~14s，超时 1s 必杀
        runner.Fire(new[] { Hook(EventTriggers.IsolationStop, "ping -n 15 127.0.0.1", timeoutSec: 1) },
            EventTriggers.IsolationStop, "NODE-A", "Primary", "隔离");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !log.Snapshot().Any(e => e.Message.Contains("超时"))) await Task.Delay(200);
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("事件钩子 [IsolationStop] 超时"));
    }

    [Fact]
    public async Task 同命令运行中_新触发被跳过()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        var cmd = $"cmd /c ping -n 6 127.0.0.1 >nul & echo x > \"{Marker}\"";
        runner.Fire(new[] { Hook(EventTriggers.Takeover, cmd) }, EventTriggers.Takeover, "N", "S", "第一次");
        await Task.Delay(300); // 让首个实例进入运行态
        runner.Fire(new[] { Hook(EventTriggers.Takeover, cmd) }, EventTriggers.Takeover, "N", "S", "第二次");
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("仍在执行中，本次触发被跳过"));
        // 首个命令最终正常完成（重入闸门正确释放——否则后续永远被跳过）
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !File.Exists(Marker)) await Task.Delay(200);
        Assert.True(File.Exists(Marker), "首个命令应在重入保护下正常完成");
    }

    /// <summary>TimeoutSec 超过 Task.Delay 的合法上限（net48 约 24.8 天、net10 约 49.7 天）时钩子不得失管：
    /// 超时须截断到合法范围，进程照常被等待到退出并留痕（AGT-26）。ping -n 3 约 2 秒后自然退出。</summary>
    [Fact]
    public async Task 超大超时秒数_截断后钩子仍被等待到结束()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        runner.Fire(new[] { Hook(EventTriggers.Takeover, "ping -n 3 127.0.0.1", timeoutSec: int.MaxValue) },
            EventTriggers.Takeover, "NODE-A", "Standby", "测试");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline
               && !log.Snapshot().Any(e => e.Message.Contains("已执行") || e.Message.Contains("异常")))
            await Task.Delay(100);
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("事件钩子 [Takeover] 已执行"));
        Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("执行异常"));
    }

    [Fact]
    public void 触发器不匹配或空命令_不执行()
    {
        var log = new RingEventLog();
        var runner = new EventHookRunner(log);
        runner.Fire(new[] { Hook(EventTriggers.Demote, $"cmd /c echo bad > \"{Marker}\"") },
            EventTriggers.Takeover, "N", "S", "不匹配");
        runner.Fire(new[] { Hook(EventTriggers.Takeover, "  ") },
            EventTriggers.Takeover, "N", "S", "空命令");
        runner.Fire(null, EventTriggers.Takeover, "N", "S", "空配置");
        Assert.False(File.Exists(Marker));
        Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("已执行"));
    }
}
