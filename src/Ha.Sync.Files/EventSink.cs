using System.Collections.Concurrent;

namespace Ha.Sync.Files;

/// <summary>
/// 文件同步 Provider 侧事件出口（告警链前半段），与各数据库 Provider 的 EventSink 同构。
/// 为什么存在：来历不明文件、分叉冲突、同步滞后超阈值、对端不可达这些情况必须进 RingEventLog → Alerter
/// 告警链，但 RingEventLog 实例由 Ha.Agent 组合根创建，Provider 程序集拿不到它、也不允许反向依赖。
/// 宿主一行接线即可并入告警链：
///   FileEventSink.OnEvent += (level, msg) =&gt; { if (level == "WARN") ringLog.Warn(msg); else ringLog.Error(msg); };
/// 未接线时退化为 Console 输出：不影响同步功能本身，只缺事件展示。
/// 事件内容不得包含凭据。
/// 类名带 File 前缀：各 Provider 都有同名 EventSink，组合根按别名引用时避免混淆。
/// </summary>
public static class FileEventSink
{
    /// <summary>(level, message)，level ∈ INFO/WARN/ERROR，与 RingEventLog 级别对齐，供宿主转发进事件日志。</summary>
    public static event Action<string, string>? OnEvent;

    /// <summary>文案变化后的最短重发间隔：数量每轮都变的告警（如落后项数逐轮递减）不至于每轮刷屏。</summary>
    private static readonly TimeSpan ChangedMinGap = TimeSpan.FromSeconds(60);

    private static readonly ConcurrentDictionary<string, (DateTime LastUtc, string LastMessage)> LastRaised = new(StringComparer.Ordinal);

    internal static void Info(string message) => Raise("INFO", message);
    internal static void Warn(string message) => Raise("WARN", message);
    internal static void Error(string message) => Raise("ERROR", message);

    /// <summary>
    /// 限频告警：同一 key 距上次发出满 minInterval 才重发；文案变了（如数量增减）且距上次 ≥ 60 秒也发。
    /// 用于周期比对每轮都会复现的情况——持续异常要有周期提醒，但同一句话不能每 5 分钟刷一遍。
    /// </summary>
    internal static void WarnThrottled(string key, string message, TimeSpan minInterval) =>
        Throttled(key, message, minInterval, Warn);

    /// <summary>持续 Error 状态的周期上报：进入即报一次，之后每 minInterval 一次，直到恢复。</summary>
    internal static void ErrorThrottled(string key, string message, TimeSpan minInterval) =>
        Throttled(key, message, minInterval, Error);

    /// <summary>状态恢复后清除限频记忆：下一次再异常时立即告警，而不是等上一个周期的间隔。</summary>
    internal static void Reset(string key) => LastRaised.TryRemove(key, out _);

    private static void Throttled(string key, string message, TimeSpan minInterval, Action<string> raise)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            var last = LastRaised.GetOrAdd(key, (DateTime.MinValue, ""));
            var due = now - last.LastUtc >= minInterval;
            var changed = !string.Equals(last.LastMessage, message, StringComparison.Ordinal)
                          && now - last.LastUtc >= ChangedMinGap;
            if (!due && !changed) return;
            if (LastRaised.TryUpdate(key, (now, message), last))
            {
                raise(message);
                return;
            }
            // 并发线程抢先更新：按最新状态重判
        }
    }

    private static void Raise(string level, string message)
    {
        // 投线程池发出，不在调用线程上做：事件多在文件同步的后台模式泵线程上触发，
        // 后台优先级线程做控制台/委托调用会被系统降速，拖住同步循环
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                Console.WriteLine($"[HotHA][files] [{level}] {message}");
                OnEvent?.Invoke(level, message);
            }
            catch
            {
                // 事件出口故障不得反噬同步循环（宿主侧转发异常由宿主自己兜，这里是第二道）
            }
        }, null);
    }
}
