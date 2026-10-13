using Ha.Agent.Control;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>控制管道 Token 鉴权 + DACL 创建回归（审计缺陷 C1/C8）。
/// C1：管道服务端须能用 NamedPipeServerStreamAcl.Create 携 DACL 创建（LocalSystem 服务 ↔
/// 管理员 GUI 跨用户连通；CurrentUserOnly 在该形态下会拒绝全部 GUI 连接）。
/// C8：请求 Token 与本机 NodeStateStore Token 不一致时拒绝执行任何 op。</summary>
[Collection("EnvSensitive")]
public class ControlPipeAuthTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-pipe-test-" + Guid.NewGuid().ToString("N")[..8]);

    public ControlPipeAuthTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", null);
        try { Directory.Delete(_cfgDir, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    [Fact]
    public async Task 管道鉴权_正确Token放行_错误Token拒绝()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start(); // DACL 创建失败会在此抛出（覆盖 C1 的创建路径）

        // 正确 Token：ControlClient 自动注入本机 token（取或建共享文件）→ 放行
        var ok = await ControlClient.CallAsync(new ControlRequest { Op = "status" }, 8000);
        Assert.True(ok.Ok, $"正确 Token 被拒: {ok.Error}");
        Assert.NotNull(ok.Status); // engine 为 null 时也应返回 Stopped 快照而非异常

        // 错误 Token：显式传入不匹配值 → 鉴权门直接拒绝，不进入 op 分发
        var denied = await ControlClient.CallAsync(new ControlRequest { Op = "status", Token = "wrong-token-value" }, 8000);
        Assert.False(denied.Ok);
        Assert.Contains("Token", denied.Error);
    }
}
