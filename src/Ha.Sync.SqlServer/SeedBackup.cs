using System.Globalization;
using System.Text.RegularExpressions;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 种子备份分片（STRIPE）与断点续传清单（任务书§5.2 初始全量「分批执行、可暂停/恢复」；审计缺陷 C15）。
/// BACKUP DATABASE … TO DISK=f1, DISK=f2, … 把全量备份切成 N 个分片文件（引擎自动均衡各片大小）：
///  - 分批推送：每片独立推送，片间是暂停/恢复的粒度边界；
///  - 断点续传：备份成功后写 manifest（分片名+字节数）。重入 InitialSync 时清单与本地文件完全吻合则
///    跳过重备份，直接续推；已完整到达对端的分片按大小比对跳过重推（对端 PUT 为临时文件+原子替换，
///    「存在」即「完整」）。仅复用本地分片（同一次备份的产物）时才信任对端大小比对——重新备份后内容
///    已换代，全部重推 + RESTORE WITH CHECKSUM 双保险防新旧分片混装。
///  - 还原端 FROM DISK=(f1,…,fN) 多文件一次还原。
/// 命名 seed_01.bak…；StripeCount 改变/换代后的残留分片不属于当前清单，由 PurgeOldChain* 清理，
/// 保留期清理（CleanupOldFiles）也会按文件名识别回收。
/// </summary>
internal static partial class SeedBackup
{
    public const string ManifestFileName = "seed_manifest.txt";

    /// <summary>一个种子分片：文件名与字节数（清单行/续传比对的最小单元）。</summary>
    public sealed record StripeInfo(string FileName, long Size);

    /// <summary>第 index 个分片（1 起）的文件名：定宽 2 位序号，字典序=分片序。</summary>
    public static string StripeName(int index) => $"seed_{index:D2}.bak";

    // GeneratedRegex 为 net7+ 专属（net4x 轨无 GeneratedRegexAttribute），退回运行期 Compiled 正则
    private static readonly Regex StripePattern = new(
        @"^seed_\d{1,2}\.bak$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>是否本模块的种子分片文件名（保留期清理识别用；单文件时代的 seed.bak 由 SeedFileName 常量另行识别）。</summary>
    public static bool IsSeedStripe(string? fileName) =>
        fileName is not null && StripePattern.IsMatch(Path.GetFileName(fileName));

    /// <summary>生成清单文本：版本行 + db + created_utc + 每分片一行「文件名 字节数」。</summary>
    public static string BuildManifest(string db, IReadOnlyList<StripeInfo> stripes, DateTime createdUtc) =>
        "v1\n"
        + "db=" + db + "\n"
        + "created_utc=" + createdUtc.ToString("O", CultureInfo.InvariantCulture) + "\n"
        + string.Join("\n", stripes.Select(s => s.FileName + " " + s.Size.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// 解析清单文本；空白/结构损坏/出现无法识别的行返回 null（调用方据此走重新备份，安全方向）。
    /// </summary>
    public static List<StripeInfo>? TryParseManifest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var result = new List<StripeInfo>();
        foreach (var rawLine in text!.Split('\n'))
        {
            var line = rawLine.Trim('\r', ' ');
            if (line.Length == 0 || line == "v1" || line.StartsWith("db=", StringComparison.Ordinal)
                || line.StartsWith("created_utc=", StringComparison.Ordinal))
                continue;
            var space = line.LastIndexOf(' ');
            if (space <= 0)
                return null;
            var name = line[..space];
            if (!IsSeedStripe(name)
                || !long.TryParse(line[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                || size < 0)
                return null;
            result.Add(new StripeInfo(name, size));
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>清单记录的数据库名（db= 行）；没有清单或没有该行返回空串。平铺文件归属判定用它。</summary>
    public static string ManifestDatabase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        foreach (var rawLine in text!.Split('\n'))
        {
            var line = rawLine.Trim('\r', ' ');
            if (line.StartsWith("db=", StringComparison.Ordinal)) return line[3..];
        }
        return "";
    }

    /// <summary>本地分片与清单完全吻合（齐全且大小一致）才可复用续传；任一不符返回 false（走重新备份）。</summary>
    public static bool LocalStripesMatch(string dir, IReadOnlyList<StripeInfo> stripes)
    {
        foreach (var s in stripes)
        {
            var path = Path.Combine(dir, s.FileName);
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length != s.Size)
                    return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        return true;
    }
}
