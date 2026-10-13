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

    /// <summary>生成一个日志备份文件名。输入须为 UTC 时间；同名冲突仅在毫秒内重复生成时可能出现（默认 5s 间隔下不可能）。</summary>
    public static string Name(DateTime utcNow) =>
        Prefix + utcNow.ToString(TimestampFormat, CultureInfo.InvariantCulture) + Extension;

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
        return fileNames
            .Where(f => f is not null)
            .Select(f => Path.GetFileName(f!))
            .Where(IsLogBackup)
            .Where(f => string.CompareOrdinal(f, lastAppliedFile) > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }
}
