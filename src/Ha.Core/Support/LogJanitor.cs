namespace Ha.Core.Support;

/// <summary>
/// 按天日志文件的保留期清理（winsw zipOlderThanNumDays / healthchecks prune 对标）：
/// 删除超过保留天数的 hotha-*.log 与 events-*.jsonl。
/// 此前按天双写无上限累积（长期运行的服务器磁盘慢性泄漏）。启动时执行一次即可——
/// 按天粒度的清理无需常驻循环。只按文件名前缀匹配本产品日志，绝不误删目录内其他文件。
/// </summary>
public static class LogJanitor
{
    private static readonly string[] Prefixes = { "hotha-", "events-" };

    /// <summary>清理 logDir 下超过 retainDays 的按天日志。返回被删文件数（供启动日志留痕）。</summary>
    public static int Cleanup(string logDir, int retainDays)
    {
        if (retainDays <= 0 || !Directory.Exists(logDir)) return 0;
        var cutoff = DateTime.Now.Date.AddDays(-retainDays);
        var removed = 0;
        foreach (var prefix in Prefixes)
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
        return removed;
    }

    /// <summary>定位文件名尾部连续数字段的起点（hotha-20261020 → 6）。</summary>
    private static int DateStart(string stem)
    {
        var start = stem.Length;
        while (start > 0 && char.IsDigit(stem[start - 1])) start--;
        return start;
    }
}
