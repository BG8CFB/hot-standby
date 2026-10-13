using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>
/// 文件镜像同步的 Settings 键约定与解析。
/// 键名双契约兼容（实测教训：GUI 向导写 camelCase sourceDir/targetDir/exclude，手工/文档写 PascalCase
/// SourceDir/DestDir/Exclusions——拼写不同的大小写不敏感救不了，必须双键名都认）：
///   源目录：SourceDir | sourceDir（主节点上被镜像的目录，必填）
///   目标目录：DestDir | targetDir（备节点落地目录；缺省=源目录同路径）
///   排除规则：Exclusions | exclude（分号分隔 glob，如 *.tmp;*.log）
///   周期：ScanIntervalSec（秒，默认 300）UseWatcher（默认 true）MirrorDeletes（默认 true）
///   完整性：VerifyChecksum（默认 false；true 时全量比对对 Size+mtime 一致的文件再比 SHA256）
/// 中文路径全程以路径字面量传递，禁用任何 ASCII/编码转换假设。
/// </summary>
public sealed class FileSyncSettings
{
    public const string KeySourceDir = "SourceDir";
    public const string KeyDestDir = "DestDir";
    public const string KeyExclusions = "Exclusions";
    public const string KeyScanIntervalSec = "ScanIntervalSec";
    public const string KeyUseWatcher = "UseWatcher";
    public const string KeyMirrorDeletes = "MirrorDeletes";
    public const string KeyRateLimitMbps = "rateLimitMbps"; // 0=不限速（默认）
    public const string KeyVerifyChecksum = "VerifyChecksum"; // 大小写不敏感读取，verifyChecksum 同样命中
    // GUI camelCase 别名（大小写不敏感读取下与 PascalCase 等价的才是同拼写——targetDir 是独立别名）
    public const string KeyTargetDirAlias = "targetDir";
    public const string KeySourceDirAlias = "sourceDir";
    public const string KeyExcludeAlias = "exclude";

    /// <summary>双契约取值：优先 PascalCase 常量键，空则试 camelCase 别名，再空回 fallback。</summary>
    private static string Pick(Dictionary<string, string> s, string primary, string alias, string? fallback = null)
    {
        var v = s.Get(primary);
        if (!string.IsNullOrWhiteSpace(v)) return v;
        v = s.Get(alias);
        if (!string.IsNullOrWhiteSpace(v)) return v;
        return fallback ?? "";
    }

    public string SourceDir { get; }
    public string DestDir { get; }
    public string[] Exclusions { get; }
    public int ScanIntervalSec { get; }
    public bool UseWatcher { get; }
    public bool MirrorDeletes { get; }
    /// <summary>推送限速（Mbps，0=不限）。业务影响控制：宁可同步滞后不抢业务带宽。</summary>
    public int RateLimitMbps { get; }
    /// <summary>全量比对内容校验：Size+mtime 一致的文件再比 SHA256（防位腐烂/绕过通道的改动；默认关——算力换确定性）。</summary>
    public bool VerifyChecksum { get; }

    private FileSyncSettings(string sourceDir, string destDir, string[] exclusions,
        int scanIntervalSec, bool useWatcher, bool mirrorDeletes, int rateLimitMbps, bool verifyChecksum)
    {
        SourceDir = sourceDir;
        DestDir = destDir;
        Exclusions = exclusions;
        ScanIntervalSec = scanIntervalSec;
        UseWatcher = useWatcher;
        MirrorDeletes = mirrorDeletes;
        RateLimitMbps = rateLimitMbps;
        VerifyChecksum = verifyChecksum;
    }

    /// <summary>
    /// 从 job.Settings 解析；结构不合法时抛 InvalidOperationException（由 ValidateSettings 先行拦截，此处兜底）。
    /// 只做结构校验（路径形态/数值范围），不检查目录存在性——Standby 节点上 SourceDir 常不存在（只有 DestDir），
    /// 存在性检查属主节点视角，在 Provider.ValidateSettings(onPrimary) 中做。
    /// </summary>
    public static FileSyncSettings FromJob(SyncJobDefinition job)
    {
        var s = job.Settings;
        string? err = Validate(job.Settings);
        if (err is not null) throw new InvalidOperationException(err);

        var sourceDir = Pick(s, KeySourceDir, KeySourceDirAlias).Trim();
        var destDir = Pick(s, KeyDestDir, KeyTargetDirAlias, fallback: sourceDir).Trim();
        var exclusions = Pick(s, KeyExclusions, KeyExcludeAlias)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var scan = int.TryParse(s.Get(KeyScanIntervalSec), out var n) && n > 0 ? n : 300;
        var useWatcher = ParseBool(s.Get(KeyUseWatcher), true);
        var mirrorDeletes = ParseBool(s.Get(KeyMirrorDeletes), true);
        var rateLimit = int.TryParse(s.Get(KeyRateLimitMbps), out var rl) ? Math.Max(0, rl) : 0;
        var verifyChecksum = ParseBool(s.Get(KeyVerifyChecksum), false);

        return new FileSyncSettings(sourceDir, destDir, exclusions, scan, useWatcher, mirrorDeletes, rateLimit, verifyChecksum);
    }

    /// <summary>结构校验（无磁盘访问，双节点安全）；返回 null 表示通过。</summary>
    public static string? Validate(Dictionary<string, string> settings)
    {
        var src = Pick(settings, KeySourceDir, KeySourceDirAlias);
        if (string.IsNullOrWhiteSpace(src))
            return "缺少源目录：请填写主节点上要镜像的目录（如 D:\\AppFiles）";
        if (!Path.IsPathRooted(src))
            return "源目录必须是绝对路径（如 D:\\AppFiles）";
        var dst = Pick(settings, KeyDestDir, KeyTargetDirAlias);
        if (!string.IsNullOrWhiteSpace(dst) && !Path.IsPathRooted(dst))
            return "目标目录必须是绝对路径，或留空（留空=与源目录同路径）";
        return null;
    }

    /// <summary>对端（备机）上的绝对路径 = DestDir + 相对路径。仅做路径拼接，不触碰磁盘。</summary>
    public string ToRemotePath(string relativePath) =>
        Path.Combine(DestDir, relativePath);

    private static bool ParseBool(string v, bool @default)
    {
        if (bool.TryParse(v, out var b)) return b;
        if (v.Trim() == "1") return true;
        if (v.Trim() == "0") return false;
        return @default;
    }
}
