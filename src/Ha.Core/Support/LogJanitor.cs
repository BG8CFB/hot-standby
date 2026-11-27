using System.Collections.Concurrent;

namespace Ha.Core.Support;

/// <summary>
/// 按天日志文件的保留期清理（winsw zipOlderThanNumDays / healthchecks prune 对标）：
/// 删除超过保留天数的 hotha-*.log 与 events-*.jsonl，
/// 以及超过保留期未再写入的 GUI 异常日志 gui-errors.log（单文件、文件名不带日期，按最后写入时间判定）。
/// 只按文件名前缀匹配本产品日志，绝不误删目录内其他文件。
/// 清理入口两个：服务启动时 Cleanup 一次；常驻服务经 CleanupIfDue 周期调用（同一目录 24 小时内至多跑一次，
/// 可直接挂在既有节拍上）——HA 服务连续运行数月不重启是常态，只在启动时清等于长期不清。
/// </summary>
public static class LogJanitor
{
    private static readonly string[] DatedPrefixes = { "hotha-", "events-" };
    private static readonly string[] UndatedLogs = { "gui-errors.log" };

    /// <summary>CleanupIfDue 的最小调用间隔。</summary>
    internal static readonly TimeSpan MinInterval = TimeSpan.FromHours(24);
    /// <summary>时钟注入点（测试推进时间用），默认本地时间。</summary>
    internal static Func<DateTime> Now { get; set; } = () => DateTime.Now;

    private static readonly ConcurrentDictionary<string, DateTime> LastRunByDir = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>清理 logDir 下超过 retainDays 的日志。返回被删文件数（供启动日志留痕）。</summary>
    public static int Cleanup(string logDir, int retainDays)
    {
        if (retainDays <= 0 || !Directory.Exists(logDir)) return 0;
        var cutoff = Now().Date.AddDays(-retainDays);
        var removed = 0;
        foreach (var prefix in DatedPrefixes)
        {
            foreach (var file in Directory.EnumerateFiles(logDir, prefix + "*.log")
                         .Concat(Directory.EnumerateFiles(logDir, prefix + "*.jsonl")))
            {
                try
                {
                    // 文件名尾段 YYYYMMDD（与双写命名一致）；解析失败（非本产品形态）不动
                    var stem = Path.GetFileNameWithoutExtension(file);
                    var datePart = stem.Substring(DateStart(stem));
                    if (!DateTime.TryParseExact(datePart, "yyyyMMdd", null,
                            System.Globalization.DateTimeStyles.None, out var fileDate)) continue;
                    if (fileDate >= cutoff) continue;
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // 单文件失败（占用等）跳过——下次启动再试
                }
            }
        }
        // 不带日期的单文件日志：超过保留期没有新写入即视为无人再看
        foreach (var name in UndatedLogs)
        {
            try
            {
                var file = Path.Combine(logDir, name);
                if (File.Exists(file) && File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch
            {
                // 正被 GUI 写入（占用）等：下次再清
            }
        }
        return removed;
    }

    /// <summary>定位文件名尾部连续数字段的起点（hotha-20261020 → 6）。</summary>
    private static int DateStart(string stem)
    {
        var start = stem.Length;
        while (start > 0 && char.IsDigit(stem[start - 1])) start--;
        return start;
    }

    /// <summary>周期调用入口：同一日志目录距上次清理不足 MinInterval 时跳过。
    /// 返回本次是否执行了清理；removed 为本次删掉的文件数。</summary>
    public static bool CleanupIfDue(string logDir, int retainDays, out int removed)
    {
        removed = 0;
        var key = Path.GetFullPath(logDir);
        var now = Now();
        lock (LastRunByDir)
        {
            if (LastRunByDir.TryGetValue(key, out var last) && now - last < MinInterval) return false;
            LastRunByDir[key] = now;
        }
        removed = Cleanup(logDir, retainDays);
        return true;
    }
}
