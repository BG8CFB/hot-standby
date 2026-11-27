using System.Text.RegularExpressions;

namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL 错误号分类的纯函数（把引擎的数字错误号翻译成模块的动作），输入是 SqlServerError 携带的全部错误号与消息。
/// 错误号来自官方错误文本与 2022 Express 16.0.1000.6、2012 SP4 的真实引擎实测：
///  - RESTORE LOG：4305=日志起点太新（链上有断洞）；4214=缺全量基准；4326/4325=这段日志已应用过；
///    3241=介质格式不对（垃圾内容）、3254=空文件、3287=文件内容残缺（截断）、3203=读到文件尾、
///    3154=是别的数据库的备份；3201=打不开设备（消息里带操作系统错误号：2 文件不存在、3 路径不存在、
///    5 拒绝访问、32/33 被占用）；3117=目标库处于 ONLINE 可写状态；3101=无法独占。
///  - BACKUP LOG：3202/112=磁盘满；3201+5=目录不可写；3201+3=路径不存在；3201+32=文件被占用；4214=缺基准；
///    927=库已在还原态；3906=库只读（BACKUP LOG 仍可执行，此号只用于写入侧）。
/// </summary>
public enum SqlFailureKind
{
    /// <summary>未归类的错误：按瞬时错误处理（下一轮重试）。</summary>
    Other,
    /// <summary>这段日志已应用过（4326/4325）：跳过并推进游标。</summary>
    AlreadyApplied,
    /// <summary>日志链断洞（4305）：后续日志对不上，需要重新种子。</summary>
    ChainGap,
    /// <summary>缺全量基准（4214）：需要初始全量同步。</summary>
    NoLogBase,
    /// <summary>备份文件不可用（残缺/垃圾/空/别的库的）：隔离该文件后继续。</summary>
    UnusableBackup,
    /// <summary>文件已不存在（3201+操作系统错误 2）：跳过，不改游标语义。</summary>
    MissingFile,
    /// <summary>文件被占用或访问被拒（3201+32/33/5）：瞬时，下一轮重试，不隔离。</summary>
    Busy,
    /// <summary>目标库处于 ONLINE（3117）：需要先把它置为还原/只读态。</summary>
    DatabaseOnline,
    /// <summary>磁盘已满（3202、112）。</summary>
    DiskFull,
    /// <summary>目录对 SQL Server 服务账户不可写（3201+5）。</summary>
    AccessDenied,
    /// <summary>目标路径不存在（3201+3）。</summary>
    PathNotFound,
    /// <summary>库已在还原态（927），不能再备份。</summary>
    AlreadyRestoring,
    /// <summary>无法取得独占访问（3101/5011 等）。</summary>
    ExclusiveAccess,
}

/// <summary>错误号分类纯函数。</summary>
public static class SqlFailure
{
    private static readonly Regex OsErrorPattern = new(@"Operating system error (\d+)", RegexOptions.Compiled);

    /// <summary>从引擎消息里取操作系统错误号（「Operating system error 5(拒绝访问。)」→ 5）；没有返回 null。</summary>
    public static int? OsErrorOf(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var m = OsErrorPattern.Match(message!);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    /// <summary>备份/还原类命令失败的分类。numbers 为异常携带的全部 SQL 错误号（含结尾的 3013）。</summary>
    public static SqlFailureKind Classify(IEnumerable<int>? numbers, string? message, int? osError = null)
    {
        var set = numbers is null ? new HashSet<int>() : new HashSet<int>(numbers);
        osError ??= OsErrorOf(message);
        if (set.Contains(4305)) return SqlFailureKind.ChainGap;
        if (set.Contains(4214)) return SqlFailureKind.NoLogBase;
        if (set.Contains(4326) || set.Contains(4325)) return SqlFailureKind.AlreadyApplied;
        if (set.Contains(3241) || set.Contains(3254) || set.Contains(3287) || set.Contains(3203) || set.Contains(3154))
            return SqlFailureKind.UnusableBackup;
        if (set.Contains(3202) || set.Contains(112) || osError == 112) return SqlFailureKind.DiskFull;
        if (set.Contains(927)) return SqlFailureKind.AlreadyRestoring;
        if (set.Contains(3117)) return SqlFailureKind.DatabaseOnline;
        if (set.Contains(3101) || set.Contains(5011) || set.Contains(3156) || set.Contains(1834))
            return SqlFailureKind.ExclusiveAccess;
        if (set.Contains(3201))
        {
            if (osError == 2) return SqlFailureKind.MissingFile;
            if (osError == 3) return SqlFailureKind.PathNotFound;
            if (osError == 5) return SqlFailureKind.AccessDenied;
            return SqlFailureKind.Busy; // 32/33 被占用，或未知的打开失败
        }
        return SqlFailureKind.Other;
    }

    /// <summary>RESTORE LOG 失败的分类。</summary>
    public static SqlFailureKind ClassifyLogRestore(SqlServerError error) =>
        Classify(error.Numbers, error.Message);

    /// <summary>BACKUP LOG 失败的分类。</summary>
    public static SqlFailureKind ClassifyLogBackup(SqlServerError error) =>
        Classify(error.Numbers, error.Message);

    /// <summary>断洞或缺基准：只有这两类损伤需要重新种子（其余保持标记，避免把瞬时异常放大成全量重灌）。</summary>
    public static bool NeedsReseed(SqlFailureKind kind) => kind is SqlFailureKind.ChainGap or SqlFailureKind.NoLogBase;
}
