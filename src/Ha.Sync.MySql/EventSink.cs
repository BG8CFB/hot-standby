namespace Ha.Sync.MySql;

/// <summary>
/// Provider 侧事件出口（告警链前半段，与 Ha.Sync.SqlServer.EventSink 同构）。
/// 为什么存在：种子导入/挂载复制/复制线程异常需要进 RingEventLog → Alerter 告警链，但
/// RingEventLog 实例由 Ha.Agent 组合根创建并注入引擎，Provider 程序集拿不到实例也不允许
/// 反向依赖 Ha.Agent。经此静态事件对外发布，宿主一行接线（见 Ha.Agent.ProviderEventBridge）。
/// 未接线时退化为 Console 输出：控制台直跑可见；Windows 服务/隐藏窗形态仅缺事件展示，
/// 不影响同步功能本身（e2e 实测教训：B 侧种子导入失败曾完全无日志可查）。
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
        Console.WriteLine($"[HotHA][mysql] [{level}] {message}");
        OnEvent?.Invoke(level, message);
    }
}
