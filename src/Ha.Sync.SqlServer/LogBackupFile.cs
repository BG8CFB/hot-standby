using System.Globalization;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 日志备份文件命名与排序纯函数。
/// 文件名形如 log_20261012_211234_123.trn（UTC 时间戳，定宽），因此「按文件名字典序」=「按时间序」=「按备份顺序」。
/// msdb.dbo.backupset 的 last_lsn 严格顺序要求由此满足：应用端永远按名升序重放。
/// </summary>
public static class LogBackupFile
{
    public const string Extension = ".trn";

    private const string Prefix = "log_";
    private const string TimestampFormat = "yyyyMMdd_HHmmssfff";

    /// <summary>生成一个日志备份文件名。输入须为 UTC 时间。需要保证严格递增时用 <see cref="NameAfter"/>。</summary>
    public static string Name(DateTime utcNow) =>
        Prefix + utcNow.ToString(TimestampFormat, CultureInfo.InvariantCulture) + Extension;

    /// <summary>
    /// 生成严格排在 afterName 之后的日志备份文件名：时间戳取「当前 UTC 时间」与「afterName 的时间戳 + 1 毫秒」的较大者。
    /// 文件名字典序即应用顺序，而主库时钟可能回拨或两节点时钟不一致——只按时钟取名会在回拨后排出小于游标的文件名
    /// （主侧不推送、备侧不应用，直到时钟追上），与既有文件同名时 BACKUP LOG 还会向旧文件追加第二个备份集。
    /// afterName 为空或无法解析时等同 <see cref="Name"/>。
    /// </summary>
    public static string NameAfter(DateTime utcNow, string? afterName)
    {
        // 文件名只保留毫秒：比较也必须在毫秒精度上做。带亚毫秒的「现在」虽大于上一个文件名的时间戳，
        // 格式化后却可能与它同名（两次取名落在同一毫秒内）——那正是 BACKUP LOG 向旧文件追加备份集的条件
        var ts = new DateTime(utcNow.Ticks - utcNow.Ticks % TimeSpan.TicksPerMillisecond, utcNow.Kind);
        if (TryGetTimestamp(afterName ?? "", out var last) && last >= ts) ts = last.AddMilliseconds(1);
        return Name(ts);
    }

    /// <summary>一组文件名中最大的合法日志备份文件名（升序末位）；没有返回 null。</summary>
    public static string? Newest(IEnumerable<string?> fileNames) =>
        fileNames.Where(f => f is not null).Select(f => Path.GetFileName(f!)).Where(IsLogBackup)
            .OrderBy(f => f, StringComparer.Ordinal).LastOrDefault();

    /// <summary>是否为本模块生成的日志备份文件（前缀 + 定宽时间戳 + 扩展名）。</summary>
    public static bool IsLogBackup(string? fileName)
    {
        if (fileName is null)
            return false;
        var name = Path.GetFileName(fileName);
        return name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            && TryGetTimestamp(name, out _);
    }

    /// <summary>从文件名解析 UTC 时间戳；非本命名规则返回 false。</summary>
    public static bool TryGetTimestamp(string fileName, out DateTime utc)
    {
        utc = default;
        if (fileName is null)
            return false;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (!stem.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        // log_(4) + yyyyMMdd(8) + _(1) + HHmmssfff(9) = 22
        if (stem.Length != Prefix.Length + 8 + 1 + 9)
            return false;
        return DateTime.TryParseExact(
            stem[Prefix.Length..],
            TimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out utc);
    }

    /// <summary>
    /// 取「尚未应用」的日志备份，按应用顺序（文件名字典升序）返回。
    /// 输入为任意路径或文件名（内部统一取文件名）；只保留合法 .trn 且字典序大于 lastAppliedFile 的项。
    /// 返回文件名（非全路径），调用方自行拼接目录。
    /// </summary>
    public static List<string> OrderPending(IEnumerable<string?> fileNames, string lastAppliedFile)
    {
        return OrderPending(fileNames, lastAppliedFile, null);
    }

    /// <summary>
    /// 取「尚未应用」的日志备份，并以上界 upperBound 截断：只保留字典序不大于 upperBound 的文件
    /// （upperBound 为空表示不设上界）。备侧常态重放时上界取主侧声明的推送水位——目录里多出来的、
    /// 主侧从未推送过的同名规则文件不会改变应用游标。
    /// </summary>
    public static List<string> OrderPending(IEnumerable<string?> fileNames, string lastAppliedFile, string? upperBound)
    {
        IEnumerable<string> names = fileNames
            .Where(f => f is not null)
            .Select(f => Path.GetFileName(f!))
            .Where(IsLogBackup)
            .Where(f => string.CompareOrdinal(f, lastAppliedFile) > 0);
        if (!string.IsNullOrEmpty(upperBound))
            names = names.Where(f => string.CompareOrdinal(f, upperBound) <= 0);
        return names.Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal).ToList();
    }
}
