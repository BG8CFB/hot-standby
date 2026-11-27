using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>
/// 路径安全（误删防护 FIL-07 与重解析点防护 SEC-05 的共用判定，纯逻辑 + 只读文件系统查询）。
///  - 目录规范化：Path.GetFullPath（正斜杠、`.`/`..` 段、尾分隔符全部收敛到唯一写法），保留卷根的尾反斜杠
///    （`D:\` 去掉尾分隔符会变成「D 盘当前目录」这种随进程漂移的路径）。
///  - 危险路径：卷根、Windows 目录、Program Files、几个系统级根目录（只拒根本身，其下的应用数据目录允许）。
///  - 重解析点：从受管根逐级向下检查，根之下任何一段是重解析点（目录联接/符号链接/云占位符）即视为越界。
/// </summary>
public static class PathSafety
{
    /// <summary>HotHA 自身状态目录（配置、Token、节点状态、同步台账）——镜像它等于把节点私有状态互相覆盖。</summary>
    private static string HotHaStateDir => Ha.Core.Support.ConfigStore.ConfigDirectory;

    /// <summary>
    /// 目录绝对路径规范化。失败条件：不是完全限定的本地路径（缺盘符、设备路径 \\.\ 或 \\?\）时抛 ArgumentException。
    /// </summary>
    public static string NormalizeDir(string dir)
    {
        if (!IsFullyQualifiedLocal(dir))
            throw new ArgumentException($"不是完全限定的本地绝对路径：{dir}");
        var full = Path.GetFullPath(dir);
        return IsVolumeRoot(full) ? full : TrimEndingSeparator(full);
    }

    /// <summary>尝试规范化；不合法时返回 null（校验路径用，校验方再给出中文原因）。</summary>
    public static string? TryNormalizeDir(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && IsFullyQualifiedLocal(dir) ? NormalizeDir(dir!) : null;

    /// <summary>完全限定的本地路径：盘符根（X:\…）或 UNC 共享根（\\server\share\…）；排除设备路径。</summary>
    public static bool IsFullyQualifiedLocal(string? maybePath)
    {
        if (string.IsNullOrWhiteSpace(maybePath)) return false;
        string path = maybePath!; // net4x 引用程序集上 IsNullOrWhiteSpace 没有 NotNullWhen 注解，这里手动收窄
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // UNC：\\server\share 加至少一个字符的共享名
            var parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2;
        }
        return path.Length >= 3
               && char.IsLetter(path[0])
               && path[1] == ':'
               && (path[2] == '\\' || path[2] == '/');
    }

    /// <summary>是否卷根/共享根（`D:\`、`\\srv\share\`）。要求已规范化。</summary>
    public static bool IsVolumeRoot(string normalizedDir)
    {
        var trimmed = TrimEndingSeparator(normalizedDir);
        var root = Path.GetPathRoot(normalizedDir);
        return !string.IsNullOrEmpty(root)
               && string.Equals(TrimEndingSeparator(root), trimmed, StringComparison.OrdinalIgnoreCase);
    }

    public static string TrimEndingSeparator(string path) => path.TrimEnd('\\', '/');

    /// <summary>child 等于 root 或位于 root 之下（大小写不敏感；两者须已规范化）。</summary>
    public static bool IsSameOrUnder(string child, string root)
    {
        var r = TrimEndingSeparator(root);
        var c = TrimEndingSeparator(child);
        return c.Length == r.Length
            ? string.Equals(c, r, StringComparison.OrdinalIgnoreCase)
            : c.Length > r.Length && c.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 危险目录判定：返回中文原因（非空=应拒绝），null=允许。
    /// 拒绝范围：非完全限定路径、卷根/共享根、等于或位于 Windows 目录内、等于或位于 Program Files 内、
    /// 等于 ProgramData / Users 这类系统级根目录（其下的应用数据目录允许）、等于或位于 HotHA 自身状态目录内。
    /// </summary>
    public static string? DangerousDirReason(string dir)
    {
        if (!IsFullyQualifiedLocal(dir))
            return $"目录必须是完全限定的本地绝对路径（如 D:\\AppFiles 或 \\\\server\\share\\data）：{dir}";
        string full;
        try { full = NormalizeDir(dir); }
        catch (Exception ex) { return $"目录路径不合法（{dir}）：{ex.Message}"; }

        if (IsVolumeRoot(full))
            return $"不允许使用卷根/共享根目录（{full}）：镜像删除会波及与任务无关的数据，请指定具体的数据子目录";

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && IsSameOrUnder(full, windows))
            return $"不允许同步系统目录（{full} 位于 {windows} 内）：会以 SYSTEM 身份读取并覆盖对端系统文件";

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles.Length > 0 && IsSameOrUnder(full, programFiles))
            return $"不允许同步应用程序安装目录（{full} 位于 {programFiles} 内）：请把业务数据放到独立的数据目录";
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (programFilesX86.Length > 0 && IsSameOrUnder(full, programFilesX86))
            return $"不允许同步应用程序安装目录（{full} 位于 {programFilesX86} 内）：请把业务数据放到独立的数据目录";

        if (IsBreadthTooBroad(full))
            return $"不允许直接同步系统级根目录（{full}）：其下混杂操作系统与多个应用的数据，请指定具体应用的子目录";

        var stateDir = TryNormalizeDir(HotHaStateDir);
        if (stateDir is not null && IsSameOrUnder(full, stateDir))
            return $"不允许同步 HotHA 自身的状态目录（{stateDir}）：其中是本节点私有的配置与集群凭据，节点间不能互相镜像";
        return null;
    }

    /// <summary>系统级根目录本身（ProgramData、Users、Documents and Settings）：只拒根本身。</summary>
    private static bool IsBreadthTooBroad(string full)
    {
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (commonAppData.Length > 0 && SameDir(full, commonAppData)) return true;
        var profileRoot = ParentOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (profileRoot.Length > 0 && SameDir(full, profileRoot)) return true;
        var systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (string.IsNullOrEmpty(systemDrive)) return false;
        return SameDir(full, Path.Combine(systemDrive, "Documents and Settings"));
    }

    private static bool SameDir(string a, string b) =>
        string.Equals(TrimEndingSeparator(a), TrimEndingSeparator(b), StringComparison.OrdinalIgnoreCase);

    private static string ParentOf(string dir)
    {
        if (dir.Length == 0) return "";
        var parent = Path.GetDirectoryName(TrimEndingSeparator(dir));
        return parent ?? "";
    }

    /// <summary>
    /// 单任务源/目标自嵌套判定：目标目录严格位于源目录内（或反之）时拒绝——两节点角色互换后，
    /// 本机接收目录落在本机源目录里，收到的副本会被当成源数据再推回去，逐层自嵌套。相等是正常配置
    /// （两节点同路径，缺省即此）。返回中文原因或 null。
    /// </summary>
    public static string? NestingReason(string sourceDir, string destDir)
    {
        var src = TryNormalizeDir(sourceDir);
        var dst = TryNormalizeDir(destDir);
        if (src is null || dst is null || SameDir(src, dst)) return null;
        if (IsSameOrUnder(dst, src))
            return $"目标目录（{dst}）不能位于源目录（{src}）内部：角色互换后接收到的副本会被当成源数据再次推送，逐层自嵌套";
        if (IsSameOrUnder(src, dst))
            return $"源目录（{src}）不能位于目标目录（{dst}）内部：角色互换后接收到的副本会覆盖进源目录自身";
        return null;
    }

    /// <summary>
    /// 多任务目标目录重叠判定：两个文件任务的 DestDir 相同或互相包含、而 SourceDir 不同 → 两任务的比对会
    /// 各自把对方推送的文件当成「目标端多余项」，互相删对方的数据。ValidateSettings 只看得到单个任务，
    /// 配置校验/引擎可对本 Provider 的全部任务调用本方法。
    /// 返回互相冲突的任务对（i &lt; j）及原因；空=无冲突。
    /// </summary>
    public static IReadOnlyList<(SyncJobDefinition A, SyncJobDefinition B, string Reason)> CrossJobDestOverlap(IEnumerable<SyncJobDefinition> jobs)
    {
        var list = jobs.ToList();
        var result = new List<(SyncJobDefinition, SyncJobDefinition, string)>();
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            string aSrc, aDst;
            try { (aSrc, aDst) = ResolveDirs(a); }
            catch (Exception) { continue; } // 自身配置不合法的任务由其单任务校验报错
            for (var j = i + 1; j < list.Count; j++)
            {
                var b = list[j];
                string bSrc, bDst;
                try { (bSrc, bDst) = ResolveDirs(b); }
                catch (Exception) { continue; }
                if (!a.Enabled || !b.Enabled) continue;
                if (SameDir(aSrc, bSrc)) continue; // 同源同目标=重复任务，无互删风险
                if (!IsSameOrUnder(aDst, bDst) && !IsSameOrUnder(bDst, aDst)) continue;
                result.Add((a, b,
                    $"任务「{a.Name}」与「{b.Name}」的目标目录相同或互相包含（{aDst} / {bDst}）而源目录不同：两任务的比对会互相删除对方推送的文件"));
            }
        }
        return result;
    }

    private static (string Source, string Dest) ResolveDirs(SyncJobDefinition job)
    {
        var cfg = FileSyncSettings.FromJob(job);
        return (cfg.SourceDir, cfg.DestDir);
    }

    // ---------- 重解析点（SEC-05） ----------

    /// <summary>
    /// 受管根之下的路径是否穿越重解析点。逐级检查 root 与 path 之间的每一段已存在的目录：
    /// 任一段带 FileAttributes.ReparsePoint（目录联接/符号链接/云文件占位符）即返回 true。
    /// 根自身不检查——根是管理员显式配置的，指向别的卷（如 C:\HotHA\data → D:\data）是合法用法；
    /// 要防的是对同步目录有写权限的低权用户在根之下建联接，让 SYSTEM 跟着它读写/删除根之外的位置。
    /// 根不在 path 的祖先链上（或 path 就是根）同样视为不安全。
    /// </summary>
    public static bool EscapesManagedRoot(string managedRoot, string path)
    {
        var root = TrimEndingSeparator(managedRoot);
        var target = TrimEndingSeparator(path);
        if (target.Length <= root.Length || !target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        var current = root;
        foreach (var segment in target.Substring(root.Length + 1).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (IOException)
            {
                return false; // 这一段尚不存在：其后各段更不存在，无联接可穿
            }
            catch (UnauthorizedAccessException)
            {
                return true; // 读不到属性=无法证明安全，按越界处理
            }
        }
        return false;
    }

    /// <summary>文件系统条目本身是否重解析点（不跟随：目录不进入、文件不读取）。</summary>
    public static bool IsReparsePoint(FileSystemInfo entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Watcher 热路径用的带缓存版本：目录最近 CacheTtl 内确认过没有重解析点就不再逐级读属性
    /// （热目录每秒上千个事件）。缓存的是「目录 → 确认安全的时刻」；新建的目录不在缓存里，第一次照常检查。
    /// 攻击者刚替换成联接的那一个 TTL 窗口内事件会被放行，但后续的扫描、读取、删除各有自己的检查，不依赖这里。
    /// </summary>
    public static bool EscapesManagedRootCached(string managedRoot, string fullPath, IDictionary<string, DateTime> cache)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir)) return EscapesManagedRoot(managedRoot, fullPath);
        if (cache.TryGetValue(dir, out var at) && DateTime.UtcNow - at < CacheTtl) return false;
        var unsafePath = EscapesManagedRoot(managedRoot, fullPath);
        if (!unsafePath) cache[dir] = DateTime.UtcNow;
        return unsafePath;
    }

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
}
