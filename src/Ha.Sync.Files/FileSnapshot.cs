using System.Security.Cryptography;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.Files;

/// <summary>源文件在读取期间发生变化且无法证明读到的内容是某个真实版本：放弃本轮，下一轮重推。</summary>
public sealed class SourceUnstableException : IOException
{
    public SourceUnstableException(string message) : base(message) { }
}

/// <summary>快照结果。TrailingAppendIgnored=true 表示快照是源文件当前内容的前缀（读取期间源文件只有追加），
/// 追加部分留给下一轮；SourceMtimeUtc 取开始读取时的源 mtime，使下一轮比对能看出「源端又变了」。</summary>
public sealed record SnapshotInfo(string TempPath, long Length, DateTime SourceMtimeUtc, string Sha256Hex, string HeadSha256Hex,
    bool TrailingAppendIgnored);

/// <summary>
/// 推送快照（活动文件保护）：业务正在读写的文件先一次性读到本机临时快照，哈希与发送都用这一份内容。
/// 为什么必须：直接推活动文件时，哈希遍与发送遍之间文件一旦追加就超出 Content-Length、被就地改写就对不上
/// SHA（对端 400）——持续追加的日志/录像永远同步不下来，每次重试又从整文件哈希开始。
/// 怎么做：以 FileShare.ReadWrite | FileShare.Delete 打开源文件（业务此刻持有写句柄也能读，我们读的期间
/// 也不挡业务写），只读「打开那一刻的长度」那么多字节，边读边算 SHA256；读完比对读取前后的 (长度, mtime)：
///  - 没变：快照即源文件此刻的完整内容；
///  - 变长且只是变长：再把源文件当前的「前 length 字节」读一遍比对哈希——相同说明期间只有尾部追加，
///    快照是源文件当前内容的真实前缀，可以发（追加部分由随后的变更事件触发下一轮）；不同说明有就地改写，放弃；
///  - 变短、或长度没变但 mtime 变了：原地改写，放弃本轮。
/// 放弃的文件由单文件退避重试，不拖累同批其他文件。失败条件：源文件打不开（共享冲突/已删除）、
/// 快照目录空间不足、读取被取消（抛 OperationCanceledException）——临时文件在所有失败路径上都会删除。
/// </summary>
public static class FileSnapshot
{
    /// <summary>快照目录至少要留出的余量：临时文件之外还得给系统留口气。</summary>
    internal const long HeadroomBytes = 64L * 1024 * 1024;

    private const int BufferBytes = 1024 * 1024;

    /// <summary>快照临时文件后缀：沿用协议临时文件后缀，即使快照目录被配进了同步树也会被扫描跳过。</summary>
    public const string TempSuffix = ".hotha.tmp";

    /// <summary>
    /// 测试钩子：每读完一块调用一次 (已读字节位置, 源文件路径)，用来确定性地制造「读取期间源文件被追加/改写」。
    /// 生产代码不设置。读第一块之前不调用，所以第一块永远是打开时刻的内容。
    /// </summary>
    internal static Action<long, string>? AfterChunkReadForTests;

    /// <summary>取源文件快照。snapshotDir 为空=系统临时目录。</summary>
    public static async Task<SnapshotInfo> TakeAsync(string sourcePath, string? snapshotDir, CancellationToken ct)
    {
        var dir = string.IsNullOrWhiteSpace(snapshotDir) ? Path.GetTempPath() : snapshotDir!;
        Directory.CreateDirectory(dir);

        // 共享方式读写删除全放开：业务正开着写也能读，读的期间业务也能继续写
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferBytes, FileOptions.SequentialScan);
        var lengthAtOpen = fs.Length;
        var mtimeAtOpen = File.GetLastWriteTimeUtc(sourcePath);
        EnsureHeadroom(dir, lengthAtOpen);

        var tempPath = Path.Combine(dir, Guid.NewGuid().ToString("N") + TempSuffix);
        try
        {
            string shaHex;
            using (var tmp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.SequentialScan))
            {
                using var sha = SHA256.Create();
                using var head = SHA256.Create();
                var buf = new byte[BufferBytes];
                long total = 0;
                long hashed = 0;
                while (total < lengthAtOpen)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = await fs.ReadAsync(buf, 0, (int)Math.Min(buf.Length, lengthAtOpen - total), ct);
                    if (n <= 0) throw new SourceUnstableException($"源文件在读取期间被截断：{sourcePath}");
                    await tmp.WriteAsync(buf, 0, n, ct);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    if (hashed < ResumePolicy.HeadBytes)
                    {
                        var hn = (int)Math.Min(n, ResumePolicy.HeadBytes - hashed);
                        head.TransformBlock(buf, 0, hn, null, 0);
                        hashed += hn;
                    }
                    total += n;
                    if (AfterChunkReadForTests is { } hook) hook(total, sourcePath);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                head.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                shaHex = HexCompat.ToHexString(sha.Hash!);
                await tmp.FlushAsync(ct);

                var lengthAfter = fs.Length;
                var mtimeAfter = File.GetLastWriteTimeUtc(sourcePath);
                if (lengthAfter != lengthAtOpen || mtimeAfter != mtimeAtOpen)
                {
                    // 读取期间文件变了：只有「变长」才可能是纯尾部追加，其余一律按原地改写放弃
                    if (lengthAfter <= lengthAtOpen)
                        throw new SourceUnstableException($"源文件在读取期间被改写，放弃本轮：{sourcePath}");
                    var prefixHex = await HashPrefixAsync(fs, lengthAtOpen, ct);
                    if (!string.Equals(prefixHex, shaHex, StringComparison.OrdinalIgnoreCase))
                        throw new SourceUnstableException($"源文件在读取期间被就地改写，放弃本轮：{sourcePath}");
                    return new SnapshotInfo(tempPath, lengthAtOpen, mtimeAtOpen, shaHex,
                        HexCompat.ToHexString(head.Hash!), TrailingAppendIgnored: true);
                }
                return new SnapshotInfo(tempPath, lengthAtOpen, mtimeAtOpen, shaHex,
                    HexCompat.ToHexString(head.Hash!), TrailingAppendIgnored: false);
            }
        }
        catch
        {
            DeleteQuietly(tempPath);
            throw;
        }
    }

    /// <summary>从流当前位置无关地重读前 length 字节的 SHA256（纯追加验证用）。</summary>
    private static async Task<string> HashPrefixAsync(FileStream fs, long length, CancellationToken ct)
    {
        fs.Seek(0, SeekOrigin.Begin);
        using var sha = SHA256.Create();
        var buf = new byte[BufferBytes];
        long total = 0;
        while (total < length)
        {
            ct.ThrowIfCancellationRequested();
            var n = await fs.ReadAsync(buf, 0, (int)Math.Min(buf.Length, length - total), ct);
            if (n <= 0) break; // 变短了：哈希对不上，按不稳定处理
            sha.TransformBlock(buf, 0, n, null, 0);
            total += n;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return HexCompat.ToHexString(sha.Hash!);
    }

    private static void EnsureHeadroom(string dir, long needed)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;
            if (drive.AvailableFreeSpace < needed + HeadroomBytes)
                throw new IOException($"快照目录所在磁盘空间不足（{drive.Name} 剩余 {drive.AvailableFreeSpace / 1024 / 1024} MB，快照需 {needed / 1024 / 1024} MB）：请清理空间或在任务设置里把 SnapshotDir 指向有空间的磁盘");
        }
        catch (IOException) { throw; }
        catch (Exception)
        {
            // 盘符信息取不到（UNC/映射盘）：不因预检失败放弃推送，交给实际写入报错
        }
    }

    /// <summary>删除快照临时文件；失败不抛（残留的同后缀文件会被扫描当协议临时文件跳过）。</summary>
    public static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 占用/已删：尽力而为 */ }
    }
}

/// <summary>断点续传决策（纯函数，便于单测）：返回应从哪个字节偏移开始推（0=整传）。</summary>
public static class ResumePolicy
{
    /// <summary>续传启用的最小文件大小（8MB）：小于它的文件多一次 partstat 往返不值得。</summary>
    public const long MinBytes = 8L * 1024 * 1024;

    /// <summary>续传匹配校验的头部哈希长度（1MB，与 TransferServer /partstat 口径一致）。</summary>
    public const int HeadBytes = 1024 * 1024;

    /// <summary>
    /// 对端半成品存在、长度合法（大于 0 且小于本次要发的长度）、且头 1MB 哈希与本地吻合 → 从半成品末尾续传。
    /// 其余一律整传：半成品属于另一个文件/另一个版本（哈希不吻合）、对端已是完整文件（长度≥本次）、无半成品。
    /// </summary>
    public static long DecideResumeFrom(long sendLength, PeerPartStat? part, string headSha256Hex)
    {
        if (sendLength <= MinBytes || part is null) return 0;
        if (part.Size <= 0 || part.Size >= sendLength) return 0;
        if (string.IsNullOrEmpty(part.HeadSha256)) return 0;
        return string.Equals(part.HeadSha256, headSha256Hex, StringComparison.OrdinalIgnoreCase) ? part.Size : 0;
    }
}
