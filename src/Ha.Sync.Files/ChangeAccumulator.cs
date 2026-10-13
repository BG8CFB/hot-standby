namespace Ha.Sync.Files;

/// <summary>一条待同步变更（防抖合并后的产物）。</summary>
/// <param name="RelativePath">相对 SourceDir 的相对路径，统一用 '\\' 分隔。</param>
/// <param name="Kind">变更类型。</param>
public sealed record PendingChange(string RelativePath, ChangeKind Kind);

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
/// 变更累积器：FileSystemWatcher 事件的防抖合并。规则（任务约定）：
///  - 同一路径的事件折叠为一条（后到事件类型覆盖先到：Created→Changed→Changed 收敛为一条 Upsert；
///    Upsert 后 Delete 收敛为 Delete；Delete 后再建收敛为 Upsert）。折叠有上限（MergeWindow，默认 500ms）：
///    单路径距「首见」超过该窗口即强制出队——持续被改写的热文件不会被静默期无限扣住，
///    变更至多延迟 MergeWindow+批处理窗口传播（不再只依赖静默期）；
///  - 最后一次事件后静默 3 秒（QuietWindow）才整批吐出（FlushIfQuiet），交由上层批处理；
///  - 防饿死上限（MaxPendingAge）：最早待同步事件等待超过该时长后，无视静默窗口强制吐整批（AV 持续触碰场景）。
/// 线程安全：Watcher 回调（线程池）与扫描循环并发读写，全程持锁。
/// </summary>
public sealed class ChangeAccumulator
{
    /// <summary>同路径折叠窗口上限：单路径从首见到出队的最大滞留时长。静默窗口(3s)通常&gt;折叠上限，常规场景仍由静默期整批吐出。</summary>
    public TimeSpan MergeWindow { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>静默批处理窗口：最后一次事件后静默该时长，FlushIfQuiet 才会吐出整批。</summary>
    public TimeSpan QuietWindow { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>防饿死上限：最早待同步事件等待超过该时长后，无视静默窗口强制吐批（AV 持续触碰场景）。</summary>
    public TimeSpan MaxPendingAge { get; init; } = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private readonly Dictionary<string, (ChangeKind Kind, DateTime FirstSeenUtc)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastEventUtc = DateTime.MinValue;
    private DateTime _firstEventUtc = DateTime.MinValue;

    /// <summary>记录一次 Watcher 事件。路径必须已是相对路径（统一 '\\' 分隔，调用方负责 Exclusions 过滤）。</summary>
    public void Record(string relativePath, ChangeKind kind)
    {
        if (string.IsNullOrEmpty(relativePath)) return;
        lock (_lock)
        {
            if (_pending.Count == 0) _firstEventUtc = DateTime.UtcNow;
            // 同路径折叠：类型留最新；首见时间保留原值——它是 MergeWindow 折叠上限的计时起点
            _pending[relativePath] = _pending.TryGetValue(relativePath, out var cur)
                ? (kind, cur.FirstSeenUtc)
                : (kind, DateTime.UtcNow);
            _lastEventUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 静默吐批（非阻塞）：
    ///  - 距最后一次事件超过 QuietWindow → 整批吐出；
    ///  - 距最早事件超过 MaxPendingAge → 强制整批（防饿死）；
    ///  - 单路径距其首见超过 MergeWindow → 该路径单独强制出队（折叠上限：热文件不被静默期无限扣住）；
    ///  - 其余情况返回空列表。出队即清除，同批不会重复吐出。
    /// </summary>
    public List<PendingChange> FlushIfQuiet()
    {
        lock (_lock)
        {
            if (_pending.Count == 0) return new List<PendingChange>();
            var now = DateTime.UtcNow;
            var sinceLast = now - _lastEventUtc;
            var sinceFirst = now - _firstEventUtc;
            if (sinceLast >= QuietWindow || sinceFirst >= MaxPendingAge)
                return Drain();

            var expired = new List<PendingChange>();
            foreach (var kv in _pending)
                if (now - kv.Value.FirstSeenUtc >= MergeWindow)
                    expired.Add(new PendingChange(kv.Key, kv.Value.Kind));
            foreach (var p in expired) _pending.Remove(p.RelativePath);
            return expired;
        }
    }

    /// <summary>强制吐出全部待同步项（不等静默窗口）。</summary>
    public List<PendingChange> ForceFlush()
    {
        lock (_lock) return Drain();
    }

    private List<PendingChange> Drain()
    {
        var result = _pending.Select(kv => new PendingChange(kv.Key, kv.Value.Kind)).ToList();
        _pending.Clear();
        return result;
    }

    /// <summary>当前待同步条目数（状态「待同步 N 个文件」用）。</summary>
    public int PendingCount
    {
        get { lock (_lock) return _pending.Count; }
    }
}
