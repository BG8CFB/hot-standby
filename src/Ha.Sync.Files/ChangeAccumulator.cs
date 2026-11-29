using System.Diagnostics;

namespace Ha.Sync.Files;

/// <summary>一条待同步变更（防抖合并后的产物）。</summary>
/// <param name="RelativePath">相对 SourceDir 的相对路径，统一用 '\' 分隔；大小写取最近一次事件（仅大小写不同的重命名靠它识别）。</param>
/// <param name="Kind">变更类型。</param>
/// <param name="PriorDelete">折叠前该路径先发生过删除：处理时先把对端同路径的旧条目删掉（目录或文件）再执行 Kind。
/// 「删目录 a → 建同名文件 a」若只留一条 Upsert，文件会被推到对端同名目录上，每次都失败。</param>
public sealed record PendingChange(string RelativePath, ChangeKind Kind, bool PriorDelete = false);

public enum ChangeKind
{
    /// <summary>新建或内容变更（含重命名的目标侧）。</summary>
    Upsert,
    /// <summary>本地删除（含重命名的源侧；目录删除也走此类型，处理端按对端实际形态决定是否递归删）。</summary>
    Delete,
    /// <summary>目录创建。</summary>
    Mkdir
}

/// <summary>
/// 变更累积器：FileSystemWatcher 事件的防抖合并。规则：
///  - 同一路径的事件折叠为一条，类型留最新：Created→Changed→Changed 收敛为一条 Upsert；Upsert 后 Delete 收敛为 Delete；
///    Delete 后再建收敛为新类型并带「先行删除」标记——被删的旧条目可能是另一种类型（目录↔文件互换），
///    对端的旧条目必须先清掉，否则建目录落在同名文件上、推送撞上同名目录，任务永久 Error。
///  - 逐路径防抖：某条路径自它的最后一次事件起静默 QuietWindow（3 秒）才出队。此前按「首见 500ms」出队，
///    分步保存（建→写→改名）的文件会在写到一半时被推走，每个阶段再全量重推一次；
///  - 热文件上限：单路径持续有事件超过 MaxPendingAge 仍强制出队——应用一直在改的文件至多每 10 秒推一次，不被静默期无限扣住；
///    其他路径的出队不受它影响（各路径独立计时）。
/// 时间源用 Stopwatch（单调时钟）：出队判定与 10 秒上限都是「过了多久」，墙钟被 NTP 步进回拨 X 秒时按墙钟算会变成负数，
/// 积压滞留 X 秒不出队；单调时钟不受系统对时影响。测试可注入时间戳函数（<see cref="ClockForTests"/>）。
/// 线程安全：Watcher 回调（线程池）与扫描循环并发读写，全程持锁。
/// </summary>
public sealed class ChangeAccumulator
{
    /// <summary>逐路径静默批处理窗口：某路径最后一次事件后静默该时长，FlushIfQuiet 才会吐出它。</summary>
    public TimeSpan QuietWindow { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>热文件最大滞留时长：单路径从首见到出队的上限（持续被改写的文件不被静默期无限扣住）。</summary>
    public TimeSpan MaxPendingAge { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>时间戳函数（Stopwatch 刻度）。生产用 Stopwatch.GetTimestamp；测试注入可控的时间以确定性地验证出队判定。</summary>
    internal Func<long> ClockForTests { get; set; } = Stopwatch.GetTimestamp;

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _pending = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Entry(ChangeKind Kind, long FirstSeen, long LastEvent, string LatestPath, bool PriorDelete);

    /// <summary>记录一次 Watcher 事件。路径必须已是相对路径（统一 '\' 分隔，调用方负责 Exclusions 过滤）。</summary>
    public void Record(string relativePath, ChangeKind kind)
    {
        if (string.IsNullOrEmpty(relativePath)) return;
        lock (_lock)
        {
            var now = ClockForTests();
            if (_pending.TryGetValue(relativePath, out var cur))
            {
                // 同路径折叠：首见时间保留（它是热文件上限的计时起点），静默计时按本次事件重新起算
                var priorDelete = cur.PriorDelete || (cur.Kind == ChangeKind.Delete && kind != ChangeKind.Delete);
                _pending[relativePath] = new Entry(kind, cur.FirstSeen, now, relativePath, priorDelete);
            }
            else
            {
                _pending[relativePath] = new Entry(kind, now, now, relativePath, false);
            }
        }
    }

    /// <summary>
    /// 吐批（非阻塞）：已到期的路径——逐路径静默满 QuietWindow，或滞留满 MaxPendingAge。
    /// 未到期的路径留在累积器里继续等，不会同批重复吐出。
    /// </summary>
    public List<PendingChange> FlushIfQuiet()
    {
        lock (_lock)
        {
            if (_pending.Count == 0) return new List<PendingChange>();
            var now = ClockForTests();
            var quiet = QuietWindow.Ticks;
            var maxAge = MaxPendingAge.Ticks;
            List<string>? due = null;
            foreach (var kv in _pending)
            {
                var sinceEvent = TicksSince(kv.Value.LastEvent, now);
                var sinceFirst = TicksSince(kv.Value.FirstSeen, now);
                if (sinceEvent >= quiet || sinceFirst >= maxAge)
                    (due ??= new List<string>()).Add(kv.Key);
            }
            if (due is null) return new List<PendingChange>();
            var result = new List<PendingChange>(due.Count);
            foreach (var key in due)
            {
                result.Add(ToChange(_pending[key]));
                _pending.Remove(key);
            }
            return result;
        }
    }

    /// <summary>两个 Stopwatch 刻度之间经过的 TimeSpan ticks（100ns）。刻度差为负（理论上不会）按 0 计。</summary>
    private static long TicksSince(long from, long now)
    {
        var elapsed = now - from;
        return elapsed <= 0 ? 0 : TimeSpan.FromSeconds(elapsed * (1.0 / Stopwatch.Frequency)).Ticks;
    }

    /// <summary>强制吐出全部待同步项（不等静默窗口）。</summary>
    public List<PendingChange> ForceFlush()
    {
        lock (_lock)
        {
            var result = _pending.Values.Select(ToChange).ToList();
            _pending.Clear();
            return result;
        }
    }

    private static PendingChange ToChange(Entry e) => new(e.LatestPath, e.Kind, e.PriorDelete);

    /// <summary>当前待同步条目数（状态「待同步 N 个文件」用）。</summary>
    public int PendingCount
    {
        get { lock (_lock) return _pending.Count; }
    }
}
