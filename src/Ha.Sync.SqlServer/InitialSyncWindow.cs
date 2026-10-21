using System.Globalization;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 低峰时间窗（任务书§5.2：大数据量首次同步提供「业务低峰期执行」调度选项；审计缺陷 C15）。
/// 形如 "22:00-06:00"：起止均为本地时间 HH:mm，支持跨零点（Start&gt;End 表示 22:00→次日 06:00）。
/// 判定用本机本地时间（与运维直觉一致；双机时区不一致属环境配置错误，由部署约束兜底）。
/// 留空=不限制（默认）；起止相同视为非法（想表达全天请留空）。右端点不含（06:00 表示到 05:59:59.999）。
/// </summary>
public readonly record struct InitialSyncWindow(TimeSpan Start, TimeSpan End)
{
    private static readonly string[] TimeFormats = { "hh\\:mm", "h\\:mm" };

    /// <summary>解析 "HH:mm-HH:mm"；空白/结构不对/时刻非法/≥24h/起止相同均返回 false。</summary>
    public static bool TryParse(string? text, out InitialSyncWindow window)
    {
        window = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var parts = text!.Trim().Split('-');
        if (parts.Length != 2)
            return false;
        if (!TimeSpan.TryParseExact(parts[0].Trim(), TimeFormats, CultureInfo.InvariantCulture, out var start)
            || !TimeSpan.TryParseExact(parts[1].Trim(), TimeFormats, CultureInfo.InvariantCulture, out var end))
            return false;
        if (start >= TimeSpan.FromHours(24) || end >= TimeSpan.FromHours(24) || start < TimeSpan.Zero || end < TimeSpan.Zero)
            return false;
        if (start == end)
            return false;
        window = new InitialSyncWindow(start, end);
        return true;
    }

    /// <summary>localTime 的时刻是否落在窗口内（跨零点窗口=晚段或早段）。</summary>
    public bool Contains(DateTime localTime)
    {
        var t = localTime.TimeOfDay;
        return Start < End
            ? t >= Start && t < End
            : t >= Start || t < End;
    }

    public override string ToString() =>
        $"{(int)Start.TotalHours:D2}:{Start.Minutes:D2}-{(int)End.TotalHours:D2}:{End.Minutes:D2}";
}
