using System.Collections.ObjectModel;
using System.Text;
using Ha.Core.Contracts;

namespace Ha.Gui.Services;

/// <summary>事件的来源：后台 HotHA 服务写的日志，或控制台自己记的操作记录 / 本地事件。</summary>
public enum EventSource { Service, Console }

public enum EventKind
{
    Info,
    Warning,
    Error,
    /// <summary>控制台操作记录（时间 / Windows 用户 / 操作 / 结果）。</summary>
    Operation,
}

/// <summary>事件页与概览「最近事件」的一行。</summary>
public sealed record EventItem(DateTime Time, EventKind Kind, EventSource Source, string Message)
{
    public string TimeText => Time.ToString("yyyy-MM-dd HH:mm:ss");

    public string SourceText => Source == EventSource.Service ? "后台服务" : "控制台";

    public string LevelText => Kind switch
    {
        EventKind.Warning => "警告",
        EventKind.Error => "错误",
        EventKind.Operation => "操作",
        _ => "信息",
    };

    /// <summary>级别同时有图标与文字，颜色只是辅助。</summary>
    public StatusTone Tone => Kind switch
    {
        EventKind.Error => StatusTone.Danger,
        EventKind.Warning => StatusTone.Warning,
        EventKind.Operation => StatusTone.Maintenance,
        _ => StatusTone.Primary,
    };

    public StatusGlyph Glyph => Kind switch
    {
        EventKind.Error => StatusGlyph.Close,
        EventKind.Warning => StatusGlyph.Alert,
        EventKind.Operation => StatusGlyph.None,
        _ => StatusGlyph.Info,
    };
}

/// <summary>事件页筛选条件；全部条件即时生效。</summary>
public sealed record EventFilter(bool Info, bool Warning, bool Error, EventSource? Source, TimeSpan? MaxAge, string Keyword)
{
    public static EventFilter Default { get; } = new(true, true, true, null, null, "");

    public bool Passes(EventItem item, DateTime now)
    {
        if (item.Kind == EventKind.Error && !Error) return false;
        if (item.Kind == EventKind.Warning && !Warning) return false;
        if (item.Kind is EventKind.Info or EventKind.Operation && !Info) return false;
        if (Source is { } src && item.Source != src) return false;
        if (MaxAge is { } age && now - item.Time > age) return false;
        if (!string.IsNullOrWhiteSpace(Keyword) &&
            item.Message.IndexOf(Keyword.Trim(), StringComparison.OrdinalIgnoreCase) < 0 &&
            item.SourceText.IndexOf(Keyword.Trim(), StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }
}

/// <summary>
/// 事件流的合并与裁剪（纯函数）：后台服务事件、操作记录、控制台本地事件按时间倒序（新在上）合并，
/// 同一条不重复；裁剪时永远保留最新的（GUI-01）；「清除显示」记一个时间水位，之后到达的旧事件不再出现（GUI-32）。
/// </summary>
public static class EventFeed
{
    public const int DefaultLimit = 200;

    /// <summary>服务日志级别字符串 → 事件级别；无法识别的按信息处理。</summary>
    public static EventKind KindOf(string? level) => level?.ToLowerInvariant() switch
    {
        "warn" or "warning" => EventKind.Warning,
        "error" or "fatal" => EventKind.Error,
        _ => EventKind.Info,
    };

    /// <summary>
    /// 把上一轮已知的清单与这一轮拉到的三路来源合并成新清单（时间倒序）。
    /// known 里已经不在服务环形日志尾段里的旧事件继续保留，直到被 limit 挤出。
    /// </summary>
    public static List<EventItem> Merge(IEnumerable<EventItem> known, IReadOnlyList<EventLineDto>? serviceTail,
        IEnumerable<OperationRecord> operations,
        IEnumerable<(DateTime Time, string Level, string Message)> local,
        int limit, DateTime? clearedBefore)
    {
        var set = new HashSet<EventItem>();
        void Add(EventItem e)
        {
            if (clearedBefore is { } since && e.Time <= since) return;
            set.Add(e);
        }
        foreach (var k in known) Add(k);
        if (serviceTail is not null)
            foreach (var e in serviceTail) Add(new EventItem(e.Time, KindOf(e.Level), EventSource.Service, e.Message));
        foreach (var op in operations)
            Add(new EventItem(op.Time, EventKind.Operation, EventSource.Console,
                $"操作记录：{op.User} {op.Action} —— {(op.Success ? "成功" : "失败")}{(string.IsNullOrEmpty(op.Detail) ? "" : "：" + op.Detail)}"));
        foreach (var l in local)
            Add(new EventItem(l.Time, KindOf(l.Level), EventSource.Console, l.Message));

        var sorted = set.OrderByDescending(e => e.Time).ToList();
        if (limit > 0 && sorted.Count > limit) sorted.RemoveRange(limit, sorted.Count - limit);
        return sorted;
    }

    /// <summary>
    /// 把 target 就地调整成 desired 的内容与顺序（增删差异项），已有的行对象原样保留——
    /// 事件页的选中行与滚动位置不会每轮轮询被重置。要求 target 与 desired 都按同一顺序排好。
    /// </summary>
    public static void Reconcile(ObservableCollection<EventItem> target, IReadOnlyList<EventItem> desired)
    {
        var keep = new HashSet<EventItem>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i])) target.RemoveAt(i);

        var t = 0;
        foreach (var item in desired)
        {
            if (t < target.Count && target[t] == item)
            {
                t++;
                continue;
            }
            target.Insert(Math.Min(t, target.Count), item);
            t++;
        }
    }

    /// <summary>导出文本（UTF-8，制表符分隔）：时间 / 级别 / 来源 / 内容。</summary>
    public static string Export(IEnumerable<EventItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("时间\t级别\t来源\t内容");
        foreach (var e in items.OrderBy(x => x.Time))
            sb.Append(e.TimeText).Append('\t').Append(e.LevelText).Append('\t').Append(e.SourceText).Append('\t')
              .Append(e.Message.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')).AppendLine();
        return sb.ToString();
    }
}
