using Ha.Agent.Control;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>控制管道同步等待死锁回归（向导 Finish 冻结根因）。
/// ControlClient 全链路 ConfigureAwait(false) 的防线：调用方若在「拥有同步上下文且该上下文
/// 无法泵消息」的线程上同步等待（WPF UI 线程 GetResult() 阻塞 Dispatcher 即此形态），
/// continuation 不得被弹回该上下文——否则连同 WhenAny 硬超时的 continuation 一起永久滞留，
/// 调用永不返回（点「完成并启动集群」整窗冻结无任何反应的实测根因；GuiPipe 侧的规约是
/// UI 一律 Task.Run 包管道调用，见 MainWindow.PollOnce / WizardPage.FinishAsync）。
/// 用例挂在 EnvSensitive 串行集合：Token 解析依赖 HOTHA_CONFIG_DIR，须与其它改写该变量的用例互斥。
/// 另须本机 HotHA Agent 服务处于停止状态：同名管道 hotha-control 的真实服务实例会抢走客户端连接。
/// </summary>
[Collection("EnvSensitive")]
public class ControlClientSyncWaitTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-syncwait-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public ControlClientSyncWaitTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    [Fact]
    public async Task 控制管道_被阻塞同步上下文线程上同步等待_不得死锁()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        // 模拟被阻塞的 WPF Dispatcher：Post 只丢弃不执行（UI 线程 GetResult() 期间消息队列正是此状态）
        var blocked = new NonPumpingContext();
        Exception? captured = null;
        var done = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(blocked);
            try
            {
                var resp = ControlClient.CallAsync(new ControlRequest { Op = "status" }, 8000)
                    .GetAwaiter().GetResult();
                Assert.True(resp.Ok, $"status 失败: {resp.Error}");
                Assert.NotNull(resp.Status);
            }
            catch (Exception ex) { captured = ex; }
            finally { done.Set(); }
        })
        { IsBackground = true }; // 死锁残留时不拖死 testhost 退出
        worker.Start();

        // 看门狗 20s：服务端秒回，正常路径远快于此；超时即 ConfigureAwait 防线被突破（UI 同模式将永久死锁）
        Assert.True(done.Wait(TimeSpan.FromSeconds(20)),
            "CallAsync 在同步上下文被阻塞的线程上同步等待 20s 未返回——continuation 仍被弹回调用方上下文，" +
            "ConfigureAwait(false) 防线失效（等价于向导点「完成并启动集群」后整窗冻结）");
        Assert.Null(captured);
    }

    /// <summary>Post 即丢弃：等价于 Dispatcher 线程阻塞在 GetResult() 时不再泵消息的队列。</summary>
    private sealed class NonPumpingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { /* 刻意不执行：模拟不泵消息的阻塞 UI 线程 */ }
    }
}
