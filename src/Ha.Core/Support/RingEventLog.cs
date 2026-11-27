using System.Collections.Concurrent;
using System.Diagnostics;

namespace Ha.Core.Support;

/// <summary>极简滚动事件日志（内存 + 环形上限），GUI 与 CLI 共享展示；落盘由 Agent 负责。</summary>
public sealed class RingEventLog
{
    private readonly ConcurrentQueue<(DateTime Time, string Level, string Message)> _items = new();
    private readonly int _capacity;

    public RingEventLog(int capacity = 2000) => _capacity = capacity;

    public event Action<DateTime, string, string>? OnAppended;

    public void Info(string msg) => Append("INFO", msg);
    public void Warn(string msg) => Append("WARN", msg);
    public void Error(string msg) => Append("ERROR", msg);

    [Conditional("DEBUG")]
    public void Debug(string msg) => Append("DEBUG", msg);

    private void Append(string level, string msg)
    {
        var now = DateTime.Now;
        _items.Enqueue((now, level, msg));
        while (_items.Count > _capacity && _items.TryDequeue(out _)) { }
        var handlers = OnAppended;
        if (handlers is null) return;
        // 订阅者逐个隔离：日志调用点遍布引擎循环与各 Provider，任何一个订阅者（告警器/桥接/落盘）自身出错
        // 都不得把异常抛回调用点——那会让每一次 Info/Error 都在业务代码里炸，且排在后面的订阅者再也收不到
        foreach (Action<DateTime, string, string> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(now, level, msg);
            }
            catch (Exception ex)
            {
                // 不经本日志再记（订阅者持续失败会无限递归），只进调试跟踪
                System.Diagnostics.Trace.TraceError($"[HotHA] RingEventLog 订阅者异常（已隔离）: {ex}");
            }
        }
    }

    public IReadOnlyList<(DateTime Time, string Level, string Message)> Snapshot() => _items.ToArray();
}
