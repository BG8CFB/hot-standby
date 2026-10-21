namespace Ha.Sync.PostgreSql;

/// <summary>
/// Provider 侧事件出口（告警链前半段）。
/// 为什么存在：同步滞后/持续错误需要进 RingEventLog → Alerter 告警链，但 RingEventLog 实例由
/// Ha.Agent 组合根创建并注入引擎，Provider 程序集既拿不到该实例、也不允许反向依赖 Ha.Agent。
/// 因此经此静态事件桥对外发布，宿主（Agent）一行接线即可并入告警链：
///   EventSink.OnEvent += (level, msg) => { if (level == "WARN") ringLog.Warn(msg); else ringLog.Error(msg); };
/// 未接线时退化为 Console 输出：控制台模式直接可见；Windows 服务模式下仅缺事件展示，不影响同步功能本身。
/// 事件内容不得包含密码/连接串（与 RingEventLog 的安全约定一致）。
/// </summary>
public static class EventSink
{
    /// <summary>(level, message)，level ∈ INFO/WARN/ERROR，与 RingEventLog 级别对齐，供宿主转发进事件日志。</summary>
    public static event Action<string, string>? OnEvent;

    internal static void Info(string message) => Raise("INFO", message);

    internal static void Warn(string message) => Raise("WARN", message);

    internal static void Error(string message) => Raise("ERROR", message);

    private static void Raise(string level, string message)
    {
        Console.WriteLine($"[HotHA][postgresql] [{level}] {message}");
        OnEvent?.Invoke(level, message);
    }
}
