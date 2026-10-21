using Ha.Core.Contracts;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>本地侧文件元信息（与 RemoteFileInfo 对等的本地表示）。</summary>
public sealed record LocalFileInfo(string RelativePath, bool IsDirectory, long Size, DateTime LastWriteTimeUtc);

/// <summary>
/// 镜像扫描与差集计算（纯逻辑，便于单测）。
/// 差集判定（增量判定）：对端同名且 Size 相等且 LastWriteTimeUtc 截断到秒相等 → 视为一致，跳过。
/// </summary>
public static class MirrorScanner
{
    /// <summary>
    /// 递归枚举本地目录（先 Includes 选入再 Exclusions 剔除，recursive=false 仅顶层），
    /// 返回全部文件与目录的相对路径清单。
    /// 失败条件：目录不存在时抛 DirectoryNotFoundException；单个文件属性读取竞态跳过（业务目录持续写入，快照不必原子）。
    /// Complete=false 表示存在整层枚举失败（权限/占用），清单不完整——调用方必须据此禁用
    /// 镜像删除等以「本地没有」为依据的破坏性判定，否则会把对端整棵子树误删（审计缺陷 C12）。
    /// includes=null/空 = 全部包含（未配置时的既有语义，可选参数保持旧调用兼容）。
    /// </summary>
    public static (List<LocalFileInfo> Items, bool Complete) ScanLocal(string rootDir,
        IReadOnlyList<string> exclusionPatterns, IReadOnlyList<string>? includes = null, bool recursive = true)
    {
        var result = new List<LocalFileInfo>();
        var di = new DirectoryInfo(rootDir);
        if (!di.Exists) throw new DirectoryNotFoundException($"目录不存在: {rootDir}");
        var complete = ScanDir(di, "", result, exclusionPatterns, includes, recursive);
        return (result, complete);
    }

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
            if (e is FileInfo && IsProtocolTempFile(e.Name)) continue;
            if (GlobMatcher.IsExcluded(rel, patterns)) continue;
            // include 只过滤文件：目录不滤——文件名模式（如 *.db）匹配不了目录名，
            // 若据此剪枝会连带丢弃子树内命中规则的文件（目录条目本身轻量，建出无害）
            if (e is FileInfo && !GlobMatcher.IsIncluded(rel, includes)) continue;

            if (e is FileInfo f)
            {
                long size; DateTime mtime;
                try { size = f.Length; mtime = f.LastWriteTimeUtc; }
                catch { continue; } // 竞态：枚举到又被删（单个文件缺失不影响删除安全性）
                sink.Add(new LocalFileInfo(rel, false, size, mtime));
            }
            else
            {
                sink.Add(new LocalFileInfo(rel, true, 0, e.LastWriteTimeUtc));
                if (recursive && !ScanDir((DirectoryInfo)e, rel, sink, patterns, includes, recursive)) complete = false;
            }
        }
        return complete;
    }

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
        var result = new List<RemoteFileInfo>();
        var complete = true;
        var queue = new Queue<string>();
        queue.Enqueue(remoteRoot);
        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            List<RemoteFileInfo> items;
            try { items = await transfer.ListOnPeerAsync(dir, ct); }
            catch (Exception) { complete = false; continue; } // 单层失败：其余层尽量扫全，删除安全性由 Complete 标志兜底

            foreach (var it in items)
            {
                var rel = ToRelative(remoteRoot, it.FullPath);
                if (!string.IsNullOrEmpty(rel))
                {
                    if (!it.IsDirectory && IsProtocolTempFile(it.FullPath)) continue;
                    if (GlobMatcher.IsExcluded(rel, exclusionPatterns)) continue;
                    // include 只过滤文件（目录不剪枝，同 ScanLocal——防子树内命中文件被连带丢弃）
                    if (!it.IsDirectory && !GlobMatcher.IsIncluded(rel, includes)) continue;
                }
                result.Add(it);
                if (it.IsDirectory && recursive) queue.Enqueue(it.FullPath);
            }
        }
        return (result, complete);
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

    /// <summary>remoteFullPath 相对 remoteRoot 的相对路径（统一 '\\'）；root 之外或等于 root 返回空串。</summary>
    public static string ToRelative(string remoteRoot, string remoteFullPath)
    {
        var root = Normalize(remoteRoot);
        var full = Normalize(remoteFullPath);
        if (full.Length <= root.Length) return "";
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return "";
        var tail = full[(root.Length)..];
        return tail.TrimStart('\\');
    }

    private static string Normalize(string p) => p.TrimEnd('\\');

    /// <summary>传输协议自身的临时文件（PUT 半成品 .hotha.tmp / 备拉临时 .hotha.pull.tmp）：
    /// 不是镜像内容——对账中必须跳过，否则「删除传播」会把正在续传的半成品当多余项删掉
    /// （断点续传引入后 tmp 生命周期变长，该排除从优化升格为正确性前提）。</summary>
    public static bool IsProtocolTempFile(string fileNameOrPath)
    {
        var name = fileNameOrPath;
        var slash = name.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) name = name[(slash + 1)..];
        return name.EndsWith(".hotha.tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".hotha.pull.tmp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 全量比对差集：本地有而远端缺失/过旧 → 待推送；远端有而本地无（且 MirrorDeletes）→ 待删除。
    /// 过旧 = Size 不等，或 LastWriteTimeUtc 截断到秒不等且不匹配推送指纹。
    /// 推送指纹（持久化）：对端 PUT 落盘已保留源 mtime（X-HotHA-MTime，对齐拉取路径），
    /// mtime 一致即跳过；指纹是第二道保险——对端 mtime 被外部改写、跨文件系统亚秒精度差异等场景下，
    /// 推送成功时记录的 (Size, 截秒 mtime) 与本地当前值一致即认定对端已持有该版本（重启后仍有效）。
    /// verifyChecksum=true 时一致性候选另做内容校验（见 FileSyncProvider 全量比对流程）。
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
        foreach (var l in local)
        {
            if (l.IsDirectory)
            {
                if (!remoteDirs.Contains(l.RelativePath)) mkdirs.Add(l.RelativePath);
            }
            else if (NeedsPush(l, remoteFiles.TryGetValue(l.RelativePath, out var remoteFile) ? remoteFile! : null, pushedFingerprints))
            {
                push.Add(l);
            }
        }

        var localPaths = new HashSet<string>(local.Select(l => l.RelativePath), StringComparer.OrdinalIgnoreCase);
        var deletes = mirrorDeletes
            ? remote.Where(r =>
                {
                    var rel = ToRelative(remoteRoot, r.FullPath);
                    return !string.IsNullOrEmpty(rel) && !localPaths.Contains(rel);
                })
                .Select(r => ToRelative(remoteRoot, r.FullPath))
                .ToList()
            : new List<string>();

        // 目录先建、文件后推、删除最后（删除按路径深度降序：子项先于父目录，
        // 目录条目由调用方决定是否走受管根内递归删除）
        return new MirrorDiff(mkdirs, push, deletes);
    }

    /// <summary>
    /// 单文件推送判定：远端缺失、或 Size 不等、或（mtime 不一致且指纹也不匹配）→ 需要推送。
    /// 远端为 null（缺失）时无条件推送。
    /// </summary>
    public static bool NeedsPush(
        LocalFileInfo local,
        RemoteFileInfo? remote,
        IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)>? pushedFingerprints)
    {
        if (remote is null) return true;
        if (local.Size != remote.Size) return true;
        if (TruncateToSecond(local.LastWriteTimeUtc) == TruncateToSecond(remote.LastWriteTimeUtc)) return false;
        // mtime 不一致但本地此版本是我们推过的且指纹仍匹配（对端 mtime 被外部改写等场景）→ 已同步，跳过
        return !(pushedFingerprints is not null &&
                 pushedFingerprints.TryGetValue(local.RelativePath, out var fp) &&
                 fp.Size == local.Size &&
                 TruncateToSecond(fp.MtimeUtc) == TruncateToSecond(local.LastWriteTimeUtc));
    }

    /// <summary>Size+LastWriteTimeUtc（截断到秒）一致性判定：一致则无需推送（纯远端比对语义）。</summary>
    public static bool IsStale(LocalFileInfo local, RemoteFileInfo remote) =>
        local.Size != remote.Size ||
        TruncateToSecond(local.LastWriteTimeUtc) != TruncateToSecond(remote.LastWriteTimeUtc);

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
    /// 主动侧有而被动侧无（常规同步滞后）不计入——那是追平门控（CaughtUp）的职责。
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
        var divergent = new List<string>();
        foreach (var p in passiveRemote)
        {
            if (p.IsDirectory) continue;
            var rel = ToRelative(passiveRoot, p.FullPath);
            if (string.IsNullOrEmpty(rel)) continue;
            if (!active.TryGetValue(rel, out var a))
            {
                divergent.Add(rel); // 被动侧多余（孤儿或被动侧较新的文件）
                continue;
            }
            var pMtime = TruncateToSecond(p.LastWriteTimeUtc);
            if (pMtime > a.Mtime || (pMtime == a.Mtime && p.Size != a.Size))
                divergent.Add(rel); // 被动侧更新（或新旧不可判）——回切会让旧权威数据被覆盖
        }
        return divergent;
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
        var divergent = new List<string>();
        foreach (var p in passiveLocal)
        {
            if (p.IsDirectory) continue;
            if (!active.TryGetValue(p.RelativePath, out var a))
            {
                divergent.Add(p.RelativePath);
                continue;
            }
            var pMtime = TruncateToSecond(p.LastWriteTimeUtc);
            if (pMtime > a.Mtime || (pMtime == a.Mtime && p.Size != a.Size))
                divergent.Add(p.RelativePath);
        }
        return divergent;
    }
}

/// <summary>全量比对结果。</summary>
/// <param name="Mkdirs">需在对端创建的目录相对路径。</param>
/// <param name="PushFiles">需推送到对端的文件。</param>
/// <param name="DeleteRelPaths">需在对端删除的相对路径（含文件与目录条目；文件优先）。</param>
public sealed record MirrorDiff(List<string> Mkdirs, List<LocalFileInfo> PushFiles, List<string> DeleteRelPaths);
