namespace Ha.Sync.SqlServer;

/// <summary>
/// 推送限速令牌桶（任务书§5.1 资源限额 / §5.2 初始全量限速；审计缺陷 C15）。
/// 与 Ha.Sync.Files.RateLimiter 是同一令牌桶算法，但口径为 MB/s（Settings[MaxMBPerSec]）：
/// 100ms 粒度补充令牌，按推送字节数扣减，不足则等待——不中断、不丢数据，只拖慢（宁可滞后不抢业务带宽）。
/// 为什么独立实现而非引用 Files 模块：Provider 之间禁止横向依赖（各自只依赖 Ha.Core/Ha.Net 契约层），
/// 算法语义与 Files 保持一致以便行为对照；MB 按十进制 1,000,000 计（与网络带宽口径一致）。
/// 0/负=不限速（WaitAsync 恒立即返回）。构造即按配置生效——引擎流程 InitialSyncAsync 先于 StartAsync，
/// 初始全量阶段就必须受限速约束。线程安全：种子推送与日志推送共用同一桶。
/// </summary>
internal sealed class TransferThrottle
{
    private double _bytesPerTick; // 每 100ms 补充的字节数
    private readonly object _lock = new();
    private double _tokens;
    private DateTime _lastRefillUtc;

    public TransferThrottle(int maxMBPerSec) => Configure(maxMBPerSec);

    public bool Unlimited { get; private set; }

    /// <summary>当前生效的限速值（MB/s，0=不限）。任务定义热更新时经 Configure 重设。</summary>
    public int ConfiguredMBPerSec { get; private set; }

    /// <summary>
    /// 运行期重设速率（Settings 热加载/重入 InitialSync 时调用；不限↔限速、值变化都走这里）。
    /// 已积累令牌按新速率上限裁剪，避免降速瞬间仍按旧配额突发；首次配置预存 1 秒配额避免首片必等。
    /// </summary>
    public void Configure(int maxMBPerSec)
    {
        ConfiguredMBPerSec = maxMBPerSec;
        Unlimited = maxMBPerSec <= 0;
        _bytesPerTick = maxMBPerSec * 1_000_000.0 / 10; // MB/s→字节/s→/10（100ms 补充窗）
        lock (_lock)
        {
            _tokens = Math.Min(_tokens, _bytesPerTick * 10);
            if (_tokens <= 0)
                _tokens = _bytesPerTick * 10; // 起始预存 1 秒配额（构造/长期闲置后）
            _lastRefillUtc = DateTime.UtcNow;
        }
    }

    /// <summary>为传输 bytes 字节争取配额；不限速立即返回；限速时分片等待防长阻塞（取消经 ct 传递）。</summary>
    public async Task WaitAsync(long bytes, CancellationToken ct)
    {
        if (Unlimited || bytes <= 0)
            return;
        while (!ct.IsCancellationRequested)
        {
            double take;
            lock (_lock)
            {
                Refill();
                take = Math.Min(bytes, _tokens);
                _tokens -= take;
            }
            bytes -= (long)take;
            if (bytes <= 0)
                return;
            await Task.Delay(100, ct).ConfigureAwait(false); // 等下一个 100ms 补充窗
        }
        ct.ThrowIfCancellationRequested();
    }

    private void Refill()
    {
        var now = DateTime.UtcNow;
        var ticks = (now - _lastRefillUtc).TotalMilliseconds / 100;
        if (ticks <= 0)
            return;
        _tokens = Math.Min(_tokens + ticks * _bytesPerTick, _bytesPerTick * 10); // 上限 1 秒配额（突发容忍）
        _lastRefillUtc = now;
    }
}
