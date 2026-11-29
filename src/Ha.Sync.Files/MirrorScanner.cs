using Ha.Core.Contracts;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>本地侧文件元信息（与 RemoteFileInfo 对等的本地表示）。</summary>
public sealed record LocalFileInfo(string RelativePath, bool IsDirectory, long Size, DateTime LastWriteTimeUtc);

/// <summary>对端根目录列举失败时抛出：传输通道不可用（拒连/超时/鉴权失败/对端目录不可读）——本轮比对无从谈起，调用方必须立即中止。</summary>
public sealed class PeerUnreachableException : InvalidOperationException
{
    public PeerUnreachableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>对端扫描结果：RootError 非空=根目录都没列出来（对端不可达/不可读），此时 Items 恒为空；
/// TempEntries=扫描中遇到的协议临时文件（不进 Items，供调用方清理孤儿）。</summary>
public sealed record PeerScan(List<RemoteFileInfo> Items, bool Complete, Exception? RootError,
    IReadOnlyList<RemoteFileInfo> TempEntries)
{
    public static readonly PeerScan Empty = new(new List<RemoteFileInfo>(), true, null, Array.Empty<RemoteFileInfo>());
}

/// <summary>
/// 镜像扫描与差集计算（纯逻辑，便于单测）。
/// 差集判定（增量判定）：对端同名且 Size 相等且 LastWriteTimeUtc 完整 ticks 相等 → 视为一致，跳过；
/// ticks 不等但本地此版本正是台账里记着「已推成功」的那一版 → 也跳过（对端文件系统时间戳精度更粗或 mtime 被外部改写）。
/// 只截到秒比较会漏掉「同一秒内等大小的再次覆写」（定长记录文件、状态文件），备机永久停在第一次的内容。
/// </summary>
public static class MirrorScanner
{
    /// <summary>本地扫描每处理这么多条目检查一次取消并让出一次（百万文件目录逐条让出反而拖慢两个数量级）。</summary>
    private const int YieldEveryEntries = 4096;

    /// <summary>
    /// 递归枚举本地目录（先 Includes 选入再 Exclusions 剔除，recursive=false 仅顶层），
    /// 返回全部文件与目录的相对路径清单。同步形态（既有调用兼容）；Provider 用带取消与让出的 ScanLocalAsync。
    /// 失败条件：目录不存在时抛 DirectoryNotFoundException；单个文件属性读取竞态跳过（业务目录持续写入，快照不必原子）。
    /// Complete=false 表示存在整层枚举失败（权限/占用），清单不完整——调用方必须据此禁用
    /// 镜像删除等以「本地没有」为依据的破坏性判定，否则会把对端整棵子树误删（审计缺陷 C12）。
    /// includes=null/空 = 全部包含（未配置时的既有语义，可选参数保持旧调用兼容）。
    /// </summary>
    public static (List<LocalFileInfo> Items, bool Complete) ScanLocal(string rootDir,
        IReadOnlyList<string> exclusionPatterns, IReadOnlyList<string>? includes = null, bool recursive = true)
    {
        var di = new DirectoryInfo(rootDir);
        if (!di.Exists) throw new DirectoryNotFoundException($"目录不存在: {rootDir}");
        var result = new List<LocalFileInfo>();
        var complete = ScanDir(di, "", result, exclusionPatterns, includes, recursive);
        return (result, complete);
    }

    /// <summary>
    /// 可取消的本地扫描：每个目录、每 YieldEveryEntries 条检查一次取消（抛 OperationCanceledException）；
    /// 让出钩子（可为 null）在每个检查点调用一次——Provider 传入「回到低优先级泵队列尾」，使监控循环的取消
    /// 观察与增量批处理能插在长扫描之间执行，而不是整轮扫描独占泵线程。目录不存在抛 DirectoryNotFoundException。
    /// 某一层枚举失败（权限 / 目录联接的目标不存在 / 超出交付轨的长路径能力）时经 onWarning 报出目录与异常类型——
    /// 只返回 Complete=false 的话，用户看到的只有「已暂停删除传播」，无从知道该去修哪个目录。
    /// </summary>
    public static async Task<(List<LocalFileInfo> Items, bool Complete)> ScanLocalAsync(string rootDir,
        IReadOnlyList<string> exclusionPatterns, IReadOnlyList<string>? includes, bool recursive,
        CancellationToken ct, Func<CancellationToken, Task>? yield = null, Action<string>? onWarning = null,
        Action<string>? onTempFile = null)
    {
        var result = new List<LocalFileInfo>();
        var di = new DirectoryInfo(rootDir);
        if (!di.Exists) throw new DirectoryNotFoundException($"目录不存在: {rootDir}");
        var counter = 0;
        var complete = await ScanDirAsync(di, "", result, exclusionPatterns, includes, recursive, ct, yield, onWarning, onTempFile, () => ++counter);
        return (result, complete);
    }

    /// <summary>一层枚举失败的告警文案：目录、异常类型与原因。</summary>
    private static string EnumerateFailureNote(DirectoryInfo dir, Exception ex) =>
        $"目录 {dir.FullName} 枚举失败（{ex.GetType().Name}: {ex.Message}），该层未纳入清单";

    /// <summary>返回该子树扫描是否完整：任一层枚举失败即 false（该层内容缺失于清单，但不中断其余层）。</summary>
    private static bool ScanDir(DirectoryInfo dir, string relParent, List<LocalFileInfo> sink,
        IReadOnlyList<string> patterns, IReadOnlyList<string>? includes, bool recursive)
    {
        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos(); }
        catch (Exception) { return false; } // 权限/占用：跳过该层，兜底周期还会再来

        var complete = true;
        foreach (var e in entries)
        {
            var rel = relParent.Length == 0 ? e.Name : relParent + "\\" + e.Name;
            if (SkipEntry(e, rel, patterns, includes, null)) continue;
            if (e is FileInfo f)
            {
                long size; DateTime mtime;
                try { size = f.Length; mtime = f.LastWriteTimeUtc; }
                catch { continue; } // 竞态：枚举到又被删（单个文件缺失不影响删除安全性）
                sink.Add(new LocalFileInfo(rel, false, size, mtime));
            }
            else
            {
                sink.Add(new LocalFileInfo(rel, true, 0, SafeMtime(e)));
                if (recursive && !ScanDir((DirectoryInfo)e, rel, sink, patterns, includes, recursive)) complete = false;
            }
        }
        return complete;
    }

    private static async Task<bool> ScanDirAsync(DirectoryInfo dir, string relParent, List<LocalFileInfo> sink,
        IReadOnlyList<string> patterns, IReadOnlyList<string>? includes, bool recursive,
        CancellationToken ct, Func<CancellationToken, Task>? yield, Action<string>? onWarning, Action<string>? onTempFile, Func<int> counter)
    {
        ct.ThrowIfCancellationRequested();
        if (yield is not null) await yield(ct);
        IEnumerator<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos().GetEnumerator(); }
        catch (Exception ex)
        {
            onWarning?.Invoke(EnumerateFailureNote(dir, ex));
            return false;
        }
        var complete = true;
        using (entries)
        {
            while (true)
            {
                FileSystemInfo e;
                try
                {
                    if (counter() % YieldEveryEntries == YieldEveryEntries - 1)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (yield is not null) await yield(ct);
                    }
                    if (!entries.MoveNext()) break;
                    e = entries.Current;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    onWarning?.Invoke(EnumerateFailureNote(dir, ex)); // 枚举中途失败（权限/目录被删）：该层不完整
                    return false;
                }

                var rel = relParent.Length == 0 ? e.Name : relParent + "\\" + e.Name;
                if (SkipEntry(e, rel, patterns, includes, onWarning, onTempFile)) continue;
                if (e is FileInfo f)
                {
                    long size; DateTime mtime;
                    try { size = f.Length; mtime = f.LastWriteTimeUtc; }
                    catch { continue; }
                    sink.Add(new LocalFileInfo(rel, false, size, mtime));
                }
                else
                {
                    sink.Add(new LocalFileInfo(rel, true, 0, SafeMtime(e)));
                    if (recursive && !await ScanDirAsync((DirectoryInfo)e, rel, sink, patterns, includes, recursive, ct, yield, onWarning, onTempFile, counter))
                        complete = false;
                }
            }
        }
        return complete;
    }

    private static DateTime SafeMtime(FileSystemInfo e)
    {
        try { return e.LastWriteTimeUtc; } catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// 条目过滤（两侧扫描共用）：协议临时文件、镜像根下的保留管理目录（冲突隔离）、排除规则（含祖先目录命中）、
    /// 重解析点。重解析点（目录联接/符号链接/云文件占位符）只报告不跟随：目录不进入、文件不读取——
    /// 跟随它会走到同步根之外，把别处的目录内容实体化复制到对端；指向祖先的联接还会成环递归到路径超长。
    /// 只在受管根的第一层识别保留目录（下层的同名目录是普通业务目录，照常同步）。
    /// </summary>
    private static bool SkipEntry(FileSystemInfo e, string rel, IReadOnlyList<string>? patterns,
        IReadOnlyList<string>? includes, Action<string>? onWarning, Action<string>? onTempFile = null)
    {
        if (IsProtocolTempFile(e.Name))
        {
            // 协议临时文件不属于镜像内容，但要报给调用方：源文件已消失时它们的半成品是永久孤儿，需要清理
            onTempFile?.Invoke(e.FullName);
            return true;
        }
        if (rel.IndexOf('\\') < 0 && FileSyncSettings.IsReservedEntry(e.Name)) return true;
        if (GlobMatcher.IsExcluded(rel, patterns ?? Array.Empty<string>())) return true;
        // include 只过滤文件：目录不滤——文件名模式（如 *.db）匹配不了目录名，
        // 若据此剪枝会连带丢弃子树内命中规则的文件（目录条目本身轻量，建出无害）
        if (!IsDirectoryEntry(e) && !GlobMatcher.IsIncluded(rel, includes)) return true;
        if (PathSafety.IsReparsePoint(e))
        {
            onWarning?.Invoke($"重解析点不跟随（符号链接/目录联接/云占位符，未同步）：{rel}");
            return true;
        }
        return false;
    }

    /// <summary>条目是否目录：以属性 ReparsePoint 之前的类型为准，已被 SkipEntry 的重解析点不会走到这里。</summary>
    private static bool IsDirectoryEntry(FileSystemInfo e) => e is DirectoryInfo;

    /// <summary>
    /// 递归列出对端目录（经 ListOnPeerAsync 逐层展开；Includes 选入 + Exclusions 剔除 + recursive 开关，
    /// 语义与 ScanLocal 对称）。目录不存在返回空清单（接口约定）。
    /// Complete=false 表示存在单层列举失败（网络抖动/目录消失竞态），清单不完整——调用方必须
    /// 据此禁用镜像删除且不得宣称追平成功，否则备机本地数据会被整层误删（审计缺陷 C11）。
    /// 注意：不 ConfigureAwait(false)——本方法可能运行在文件同步的低优先级泵线程上，延续需留在该线程。
    /// </summary>
    public static async Task<(List<RemoteFileInfo> Items, bool Complete)> ScanPeerAsync(ISyncTransfer transfer,
        string remoteRoot, IReadOnlyList<string> exclusionPatterns, CancellationToken ct,
        IReadOnlyList<string>? includes = null, bool recursive = true)
    {
        var scan = await ScanPeerDetailedAsync(transfer, remoteRoot, exclusionPatterns, ct, includes, recursive);
        if (scan.RootError is not null) throw new PeerUnreachableException(scan.RootError.Message, scan.RootError);
        return (scan.Items, scan.Complete);
    }

    /// <summary>
    /// 对端目录扫描（带根失败信息）：根目录列举失败不再被吞成「空清单 + Complete=false」——那会让调用方把整棵
    /// 本地树当成缺失去逐个建目录/推送，每个请求都等到 TCP 连接超时（对端断电约 21s），2000 个文件要拖 3 小时。
    /// 根失败原样放在 RootError，调用方据此立即中止本轮；子目录失败仍是 Complete=false 的宽容语义。
    /// 重解析点：/list 回报带 IsReparsePoint 的目录条目（目录联接 / 符号链接）与本地扫描对称——不跟随、只报告
    /// （onWarning），不计入清单，因此不影响 Complete。不这样做的话对端目录里只要有一个联接，对它的列举就会被接收端
    /// 的重解析点防线拒绝（400），清单恒不完整：备侧对账恒 Error、偏差校验恒阻断、删除传播恒暂停。
    /// 旧版本对端的清单不带该字段：维持旧行为（当作普通目录展开）。
    /// </summary>
    public static async Task<PeerScan> ScanPeerDetailedAsync(ISyncTransfer transfer,
        string remoteRoot, IReadOnlyList<string> exclusionPatterns, CancellationToken ct,
        IReadOnlyList<string>? includes = null, bool recursive = true, Action<string>? onWarning = null)
    {
        var result = new List<RemoteFileInfo>();
        var complete = true;
        var queue = new Queue<string>();
        queue.Enqueue(remoteRoot);
        Exception? rootError = null;
        var isRoot = true;
        var temps = new List<RemoteFileInfo>();
        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            ct.ThrowIfCancellationRequested(); // 每个目录一次：对端不可达/取消时整轮扫描及时中止
            List<RemoteFileInfo> items;
            try { items = await transfer.ListOnPeerAsync(dir, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (isRoot)
                {
                    // 根目录都列不出来：分不清「对端不可达」与「对端目录不可读」，一律按不可达处理
                    rootError = ex;
                    break;
                }
                complete = false; // 子层失败：其余层尽量扫全，删除安全性由 Complete 标志兜底
                isRoot = false;
                continue;
            }
            isRoot = false;

            foreach (var it in items)
            {
                var rel = ToRelative(remoteRoot, it.FullPath);
                if (!string.IsNullOrEmpty(rel))
                {
                    if (!it.IsDirectory && IsProtocolTempFile(it.FullPath))
                    {
                        temps.Add(it); // 不属于镜像内容，但报给调用方：源文件已消失时它的半成品是永久孤儿
                        continue;
                    }
                    if (rel.IndexOf('\\') < 0 && FileSyncSettings.IsReservedEntry(it.FullPath.Substring(it.FullPath.LastIndexOfAny(new[] { '\\', '/' }) + 1))) continue;
                    if (GlobMatcher.IsExcluded(rel, exclusionPatterns)) continue;
                    // include 只过滤文件（目录不剪枝，同 ScanLocal——防子树内命中文件被连带丢弃）
                    if (!it.IsDirectory && !GlobMatcher.IsIncluded(rel, includes)) continue;
                    if (it.IsDirectory && it.IsReparsePoint)
                    {
                        // 只跳过目录形态的重解析点：文件形态的（符号链接文件、云占位符）仍进清单——
                        // 它们有可比的 Size/mtime，列进来才不会被当成「对端没有」而去推送（接收端对落在重解析点上的写入回 400）
                        onWarning?.Invoke($"对端重解析点不跟随（目录联接/符号链接，未同步）：{rel}");
                        continue;
                    }
                }
                result.Add(it);
                if (it.IsDirectory && recursive) queue.Enqueue(it.FullPath);
            }
        }
        return new PeerScan(result, complete && rootError is null, rootError, temps);
    }

    /// <summary>
    /// 分块流式计算本地文件 SHA256（hex 大写）。为什么分块：GB 级文件一次读入会内存暴涨，
    /// 1MB 顺序读对磁盘也最友好。失败条件：文件不可读或读取中被删（抛 IO 异常，调用方按项失败处理）。
    /// 同步 IO：刻意不用 async——调用点在低优先级泵线程上，同步读让优先级约束全程生效。
    /// </summary>
    public static string ComputeFileSha256(string absolutePath)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = File.OpenRead(absolutePath);
        var buf = new byte[1024 * 1024];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            sha.TransformBlock(buf, 0, n, null, 0);
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return HexCompat.ToHexString(sha.Hash!);
    }

    /// <summary>
    /// remoteFullPath 相对 remoteRoot 的相对路径（统一 '\\'）；root 之外或等于 root 返回空串。
    /// 两边都先规范化（分隔符、`.`/`..`、尾分隔符）：对端回的是 GetFullPath 形式，本端若写成 `D:/data`，
    /// 只去尾分隔符的前缀匹配会全部失败。快路径直接前缀比较（对端 FullName 已是规范形式），未命中才规范化重试。
    /// </summary>
    public static string ToRelative(string remoteRoot, string remoteFullPath)
    {
        var root = Normalize(remoteRoot);
        var full = Normalize(remoteFullPath);
        if (full.Length <= root.Length) return "";
        if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            return full.Substring(root.Length + 1);
        return SlowRelative(root, full);
    }

    private static string SlowRelative(string root, string full)
    {
        string rootNorm, fullNorm;
        try
        {
            rootNorm = PathSafety.TrimEndingSeparator(PathSafety.NormalizeDir(root));
            fullNorm = Path.GetFullPath(full);
        }
        catch (Exception)
        {
            return ""; // 不是合法的绝对路径（对端回了畸形清单）：丢弃该条，不中断整轮
        }
        if (fullNorm.Length > rootNorm.Length && fullNorm.StartsWith(rootNorm + "\\", StringComparison.OrdinalIgnoreCase))
            return fullNorm.Substring(rootNorm.Length + 1);
        // 写法不同却指向同一位置（对端以 8.3 短名回报等）：交给 GetRelativePath；逃出根的丢弃
        string rel;
        try { rel = PathCompat.GetRelativePath(rootNorm, fullNorm); }
        catch (Exception) { return ""; }
        return rel.StartsWith("..", StringComparison.Ordinal) ? "" : rel.Replace('/', '\\');
    }

    private static string Normalize(string p)
    {
        var trimmed = p.TrimEnd('\\');
        return trimmed.Replace('/', '\\');
    }

    /// <summary>传输协议自身的临时文件（PUT 半成品 .hotha.tmp / 备拉临时 .hotha.pull.tmp）：
    /// 不是镜像内容——对账中必须跳过，否则「删除传播」会把正在续传的半成品当多余项删掉
    /// （断点续传引入后 tmp 生命周期变长，该排除从优化升格为正确性前提）。</summary>
    public static bool IsProtocolTempFile(string fileNameOrPath)
    {
        var name = fileNameOrPath;
        var slash = name.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) name = name.Substring(slash + 1);
        return name.EndsWith(".hotha.tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".hotha.pull.tmp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 全量比对差集：本地有而远端缺失/过旧 → 待推送；远端有而本地无（且 MirrorDeletes）→ 待删除。
    /// 过旧 = Size 不等，或 mtime 完整 ticks 不等且台账里没有「此版本已推成功」的记录（见 NeedsPush）。
    /// 同名条目类型互换（本地目录/对端文件，或反之）：对端条目先删后建/推，列入 TypeChangeRelPaths——
    /// 只比类型不处理时，建目录落在对端同名文件上、推送撞上对端同名目录，每次都失败，任务永久 Error。
    /// </summary>
    public static MirrorDiff ComputeDiff(
        List<LocalFileInfo> local,
        List<RemoteFileInfo> remote,
        string remoteRoot,
        bool mirrorDeletes,
        IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)>? pushedFingerprints = null)
    {
        var remoteFiles = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
        var remoteDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in remote)
        {
            var rel = ToRelative(remoteRoot, r.FullPath);
            if (string.IsNullOrEmpty(rel)) continue;
            if (r.IsDirectory) remoteDirs.Add(rel);
            else remoteFiles[rel] = r;
        }

        var push = new List<LocalFileInfo>();
        var mkdirs = new List<string>();
        var typeChanges = new List<string>();
        var localDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in local)
        {
            if (l.IsDirectory)
            {
                localDirs.Add(l.RelativePath);
                if (remoteFiles.ContainsKey(l.RelativePath))
                {
                    typeChanges.Add(l.RelativePath); // 本地目录、对端同名文件：先删对端文件
                    mkdirs.Add(l.RelativePath);
                }
                else if (!remoteDirs.Contains(l.RelativePath))
                {
                    mkdirs.Add(l.RelativePath);
                }
            }
            else
            {
                localFiles.Add(l.RelativePath);
                var remoteFile = remoteFiles.TryGetValue(l.RelativePath, out var rf) ? rf : null;
                if (remoteFile is null && remoteDirs.Contains(l.RelativePath))
                {
                    typeChanges.Add(l.RelativePath); // 本地文件、对端同名目录：目录下的子项按多余项走删除保护，目录清空后再推
                    push.Add(l);
                    continue;
                }
                if (NeedsPush(l, remoteFile, pushedFingerprints)) push.Add(l);
            }
        }

        // 多余项：对端有、本地无同名条目（文件与目录分开看，类型互换的同名条目不算多余——它在 TypeChange 里处理，
        // 其下子项因本地无对应路径仍作为普通多余项进入删除保护流程）
        var deletes = mirrorDeletes
            ? remote.Where(r =>
                {
                    var rel = ToRelative(remoteRoot, r.FullPath);
                    if (string.IsNullOrEmpty(rel)) return false;
                    return r.IsDirectory ? !localDirs.Contains(rel) : !localFiles.Contains(rel);
                })
                .Select(r => ToRelative(remoteRoot, r.FullPath))
                .ToList()
            : new List<string>();

        // 目录先建、文件后推、删除最后（删除按路径深度降序：子项先于父目录，
        // 目录条目由调用方决定是否走受管根内递归删除）
        return new MirrorDiff(mkdirs, push, deletes, typeChanges);
    }

    /// <summary>
    /// 单文件推送判定：远端缺失、或 Size 不等、或 mtime（完整 ticks）不等且台账无「此版本已推成功」记录 → 需要推送。
    /// 台账兜底：对端文件系统时间戳精度更粗（FAT 2 秒/exFAT 10ms）、对端 mtime 被外部工具改写——本地当前版本
    /// 的 (Size, ticks) 与台账里记的推成功版本一致，说明对端持有的就是这个版本，亚秒/人为差异不必重推。
    /// </summary>
    public static bool NeedsPush(
        LocalFileInfo local,
        RemoteFileInfo? remote,
        IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)>? pushedFingerprints)
    {
        if (remote is null) return true;
        if (local.Size != remote.Size) return true;
        if (local.LastWriteTimeUtc == remote.LastWriteTimeUtc) return false;
        return !(pushedFingerprints is not null &&
                 pushedFingerprints.TryGetValue(local.RelativePath, out var fp) &&
                 fp.Size == local.Size &&
                 fp.MtimeUtc == local.LastWriteTimeUtc);
    }

    public static DateTime TruncateToSecond(DateTime t) =>
        new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Kind);

    // ---------- 回切偏差检测 ----------

    /// <summary>
    /// 回切偏差集：被动侧（即将在回切后重新成为主节点的一方）相对主动侧（当前权威数据方）
    /// 的「多余文件 + 更新文件」相对路径清单。
    /// 其中「更新文件」单列一类——这些文件代表被动侧在
    /// 故障窗口内产生、尚未被权威侧收敛的写入；回切前必须人工裁决（否则被动侧升主后，
    /// 权威侧在接管期间的写入会被静默覆盖 = 数据丢失）。
    /// 判定（仅文件，目录不计）：
    ///   多余 = 被动侧相对路径在主动侧不存在；
    ///   更新 = 被动侧 mtime（截秒）严格更新；mtime 相同但 Size 不同也计（保守——无法判新旧时宁可拦下）。
    /// 主动侧有而被动侧无（常规同步滞后）不计入——那是追平门控（CaughtUp）的职责，由 VerifyDifferences 另行报告。
    /// </summary>
    public static List<string> SwitchDivergentFiles(
        IReadOnlyList<LocalFileInfo> activeLocal,
        IReadOnlyList<RemoteFileInfo> passiveRemote,
        string passiveRoot)
    {
        var active = new Dictionary<string, (long Size, DateTime Mtime)>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in activeLocal)
        {
            if (!a.IsDirectory) active[a.RelativePath] = (a.Size, TruncateToSecond(a.LastWriteTimeUtc));
        }
        return DivergentCore(active, passiveRemote.Select(p => (ToRelative(passiveRoot, p.FullPath), p.IsDirectory, p.Size, p.LastWriteTimeUtc)));
    }

    /// <summary>上方重载的对偶形态：主动侧清单来自对端扫描（备节点视角——权威数据在远端）。</summary>
    public static List<string> SwitchDivergentFiles(
        IReadOnlyList<RemoteFileInfo> activeRemote,
        IReadOnlyList<LocalFileInfo> passiveLocal,
        string activeRoot)
    {
        var active = new Dictionary<string, (long Size, DateTime Mtime)>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in activeRemote)
        {
            if (a.IsDirectory) continue;
            var rel = ToRelative(activeRoot, a.FullPath);
            if (rel.Length > 0) active[rel] = (a.Size, TruncateToSecond(a.LastWriteTimeUtc));
        }
        return DivergentCore(active, passiveLocal.Select(p => (p.RelativePath, p.IsDirectory, p.Size, p.LastWriteTimeUtc)));
    }

    private static List<string> DivergentCore(Dictionary<string, (long Size, DateTime Mtime)> active,
        IEnumerable<(string Rel, bool IsDir, long Size, DateTime Mtime)> passive)
    {
        var divergent = new List<string>();
        foreach (var p in passive)
        {
            if (p.IsDir) continue;
            if (string.IsNullOrEmpty(p.Rel)) continue;
            if (!active.TryGetValue(p.Rel, out var a))
            {
                divergent.Add(p.Rel); // 被动侧多余（孤儿或被动侧较新的文件）
                continue;
            }
            var pMtime = TruncateToSecond(p.Mtime);
            if (pMtime > a.Mtime || (pMtime == a.Mtime && p.Size != a.Size))
                divergent.Add(p.Rel); // 被动侧更新（或新旧不可判）——回切会让旧权威数据被覆盖
        }
        return divergent;
    }

    // ---------- 手动校验（双向差集） ----------

    /// <summary>
    /// 手动「校验」用的双向差异报告（只读不动数据）：权威侧有而被动侧无 = 缺失（同步滞后）、
    /// 被动侧有而权威侧无 = 多余、被动侧更新 = 被动侧较新、其余 (Size, ticks) 不一致 = 内容待同步。
    /// 只做单向「多余/更新」时，备机缺 1000 个文件也会报「校验通过」。
    /// </summary>
    public static List<string> VerifyDifferences(
        IReadOnlyList<LocalFileInfo> activeLocal,
        IReadOnlyList<RemoteFileInfo> passiveRemote,
        string passiveRoot)
    {
        var active = activeLocal.Where(a => !a.IsDirectory)
            .ToDictionary(a => a.RelativePath, a => (a.Size, a.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);
        var passive = passiveRemote.Where(p => !p.IsDirectory)
            .Select(p => (Rel: ToRelative(passiveRoot, p.FullPath), p.Size, p.LastWriteTimeUtc))
            .Where(p => p.Rel.Length > 0)
            .ToDictionary(p => p.Rel, p => (p.Size, p.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);
        return VerifyCore(active, passive);
    }

    /// <summary>上方重载的对偶形态（备节点视角：权威侧在对端，被动侧是本地目录）。</summary>
    public static List<string> VerifyDifferences(
        IReadOnlyList<RemoteFileInfo> activeRemote,
        IReadOnlyList<LocalFileInfo> passiveLocal,
        string activeRoot)
    {
        var active = activeRemote.Where(a => !a.IsDirectory)
            .Select(a => (Rel: ToRelative(activeRoot, a.FullPath), a.Size, a.LastWriteTimeUtc))
            .Where(a => a.Rel.Length > 0)
            .ToDictionary(a => a.Rel, a => (a.Size, a.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);
        var passive = passiveLocal.Where(p => !p.IsDirectory)
            .ToDictionary(p => p.RelativePath, p => (p.Size, p.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);
        return VerifyCore(active, passive);
    }

    private static List<string> VerifyCore(
        Dictionary<string, (long Size, DateTime Mtime)> active,
        Dictionary<string, (long Size, DateTime Mtime)> passive)
    {
        var lines = new List<string>();
        foreach (var kv in active)
        {
            if (!passive.TryGetValue(kv.Key, out var p))
            {
                lines.Add($"缺失 {kv.Key}");
                continue;
            }
            if (p.Size != kv.Value.Size || p.Mtime != kv.Value.Mtime)
                lines.Add(p.Mtime > kv.Value.Mtime ? $"被动侧更新 {kv.Key}" : $"待同步 {kv.Key}");
        }
        foreach (var kv in passive)
        {
            if (!active.ContainsKey(kv.Key)) lines.Add($"多余 {kv.Key}");
        }
        return lines;
    }
}

/// <summary>全量比对结果。</summary>
/// <param name="Mkdirs">需在对端创建的目录相对路径。</param>
/// <param name="PushFiles">需推送到对端的文件。</param>
/// <param name="DeleteRelPaths">需在对端删除的相对路径（含文件与目录条目；文件优先）。</param>
/// <param name="TypeChangeRelPaths">同名条目类型互换的相对路径：对端旧类型条目须先删，再建目录/推送。</param>
public sealed record MirrorDiff(List<string> Mkdirs, List<LocalFileInfo> PushFiles, List<string> DeleteRelPaths,
    List<string>? TypeChangeRelPaths = null);
