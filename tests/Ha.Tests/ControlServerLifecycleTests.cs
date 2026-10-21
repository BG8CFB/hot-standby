using Ha.Agent.Control;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>控制管道服务端生命周期回归（服务停止路径 FATAL 根因）。
/// ControlServer.DisposeAsync 会被调用两次：HaAgentService.StopAsync 显式释放一次 +
/// Host.Run 返回后 DI 容器 Dispose singleton 再释放一次。第二次进入时不得抛
/// ObjectDisposedException——曾导致每次停止服务都走 AppDomain 未处理异常 FATAL 退出
///（依赖 SCM 恢复策略拉起，日志留 [FATAL] 记录）。挂 EnvSensitive：与本机同名管道相关，
/// 须 HotHA Agent 服务停止时运行。</summary>
[Collection("EnvSensitive")]
public class ControlServerLifecycleTests
{
    [Fact]
    public async Task 管道服务端_DisposeAsync_重复调用不抛()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        var server = new ControlServer(holder, log);
        server.Start();

        await server.DisposeAsync();   // HaAgentService.StopAsync 的显式释放
        await server.DisposeAsync();   // Host 容器的第二次释放：旧版在此抛 ObjectDisposedException
    }
}
