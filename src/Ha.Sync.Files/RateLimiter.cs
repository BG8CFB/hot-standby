using System.Diagnostics;

namespace Ha.Sync.Files;

/// <summary>
/// 推送限速令牌桶（M4 业务影响控制）：Files 任务 Settings["rateLimitMbps"]（0/缺省=不限）。
/// 100ms 粒度补充令牌；按字节数扣减，不足则等待——不中断、不丢批，只拖慢（宁可滞后不抢业务带宽）。
/// 线程安全：多批并发推送共用同一桶。分块流式推送（1MB/块）下每块独立过桶，限速均匀而非先长等后突发。
/// 时间源用 Stopwatch（单调时钟）：墙钟被 NTP 步进回拨时，按 DateTime 计的「距上次补充时长」会变负，
/// 令牌在回拨秒数内不补充、传输停摆；单调时钟不受系统对时影响。
/// </summary>
public sealed class RateLimiter
{
    private double _bytesPerTick; // 每 100ms 补充的字节数
    private readonly object _lock = new();
    private double _tokens;
    private long _lastRefillTimestamp;

    /// <summary>rateLimitMbps：兆位/秒。0 或负 = 不限速（Wait 恒立即返回）。</summary>
    public RateLimiter(int rateLimitMbps)
    {
        ConfiguredMbps = rateLimitMbps;
        Unlimited = rateLimitMbps <= 0;
        _bytesPerTick = rateLimitMbps * 1_000_000.0 / 8 / 10; // Mbps→字节/s→/10（100ms）
        _tokens = _bytesPerTick * 10;                          // 起始预存 1 秒配额，避免首文件必等
        _lastRefillTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>当前是否不限速。等待循环每轮重读：运行期从限速热切到不限速时，在途等待者立即出队。</summary>
    public bool Unlimited { get; private set; }

    /// <summary>当前生效的限速值（Mbps，0=不限）。供热更新侧比较「值是否变化」，避免无谓重设。</summary>
    public int ConfiguredMbps { get; private set; }

    /// <summary>
    /// 运行期重设速率（任务定义热加载时调用；不限↔限速、值变化都走这里，无需重建桶）。
    /// 已积累令牌按新速率上限裁剪，避免降速瞬间仍按旧配额突发。不限速时令牌与时间基准一起归零，
    /// 之后再切回限速从「无预存」起步，不会把不限速期间流逝的时间折算成突发配额。
    /// </summary>
    public void Configure(int rateLimitMbps)
    {
        ConfiguredMbps = rateLimitMbps;
        _bytesPerTick = rateLimitMbps * 1_000_000.0 / 8 / 10;
        lock (_lock)
        {
            Unlimited = rateLimitMbps <= 0; // 锁内发布：等待线程先重读 Unlimited 再读令牌，不与裁剪交错
            if (Unlimited) _tokens = 0;
            else _tokens = Math.Min(_tokens, _bytesPerTick * 10);
            _lastRefillTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// 为传输 bytes 字节争取配额；不限速立即返回；限速时最多等 bytes/速率 秒（分片等待防长阻塞）。
    /// 可被 ct 取消（抛 OperationCanceledException）。
    /// </summary>
    public async Task WaitAsync(long bytes, CancellationToken ct)
    {
        if (bytes <= 0) return;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            double take;
            lock (_lock)
            {
                // 每轮在锁内重读：限速期间挂起的等待者，在 Configure(0) 之后必须能出队，
                // 否则每 100ms 空转到取消（期间持有任务闸门，整任务停摆）
                if (Unlimited) return;
                Refill();
                take = Math.Min(bytes, _tokens);
                _tokens -= take;
            }
            bytes -= (long)take;
            if (bytes <= 0) return;
            // 等待下一个 100ms 补充窗
            await Task.Delay(100, ct);
        }
    }

    private void Refill()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedMs = (now - _lastRefillTimestamp) * 1000.0 / Stopwatch.Frequency;
        var ticks = elapsedMs / 100;
        if (ticks <= 0) return;
        _tokens = Math.Min(_tokens + ticks * _bytesPerTick, _bytesPerTick * 10); // 上限 1 秒配额（突发容忍）
        _lastRefillTimestamp = now;
    }
}
