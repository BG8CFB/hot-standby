using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>推送限速令牌桶测试（M4 业务影响控制验收）。</summary>
public class RateLimiterTests
{
    [Fact]
    public async Task Unlimited_PassesImmediately()
    {
        var rl = new RateLimiter(0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rl.WaitAsync(1_000_000, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 100, $"不限速不应等待（实际 {sw.ElapsedMilliseconds}ms）");
    }

    [Fact]
    public async Task Limited_ThrottlesLargeTransfer()
    {
        // 8Mbps → 1MB/s。传 2MB（起始预存 1MB 配额）应等约 1 秒
        var rl = new RateLimiter(8);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rl.WaitAsync(2 * 1024 * 1024, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 700, $"限速应显著等待（实际 {sw.ElapsedMilliseconds}ms）");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"等待过久疑似死等（实际 {sw.ElapsedMilliseconds}ms）");
    }

    [Fact]
    public async Task Configure_CanChangeRateAtRuntime()
    {
        var rl = new RateLimiter(0);
        rl.Configure(8);
        Assert.False(rl.Unlimited);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await rl.WaitAsync(2 * 1024 * 1024, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 700, "重设后应生效");
    }

    [Fact]
    public async Task Limited_Cancel_ThrowsPromptly()
    {
        var rl = new RateLimiter(1); // 125KB/s
        using var cts = new CancellationTokenSource(400);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await rl.WaitAsync(100 * 1024 * 1024, cts.Token)); // 100MB 必然等不完→取消
    }
}
