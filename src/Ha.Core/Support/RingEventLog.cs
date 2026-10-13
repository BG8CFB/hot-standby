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
        OnAppended?.Invoke(now, level, msg);
    }

    public IReadOnlyList<(DateTime Time, string Level, string Message)> Snapshot() => _items.ToArray();
}
