using System.Globalization;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>
/// 文件镜像同步的 Settings 键约定与解析。
/// 键名双契约兼容（实测教训：GUI 向导写 camelCase sourceDir/targetDir/exclude，手工/文档写 PascalCase
/// SourceDir/DestDir/Exclusions——拼写不同的大小写不敏感救不了，必须双键名都认）：
///   源目录：SourceDir | sourceDir（主节点上被镜像的目录，必填）
///   目标目录：DestDir | targetDir（备节点落地目录；缺省=源目录同路径）
///   排除规则：Exclusions | exclude（分号分隔 glob，如 *.tmp;*.log；纯名称模式命中任一级祖先目录即排除整棵子树）
///   包含规则：Includes | include（分号分隔 glob；空=全部包含，与 Exclusions 取交集）
///   递归开关：Recursive（默认 true；false=仅源目录顶层）
///   周期：ScanIntervalSec（秒，默认 300）UseWatcher（默认 true）MirrorDeletes（默认 true）
///   限速：rateLimitMbps（非负整数 Mbps，0/缺省=不限）
///   完整性：VerifyChecksum（默认 false；true 时全量比对对 Size+mtime 一致的文件再比 SHA256）
///   低峰窗口：InitialSyncWindow | initialSyncWindow（"HH:mm[:ss]-HH:mm[:ss]" 本地时间，跨午夜如 22:00-06:00；
///             空=不限立即执行。大数据量首同步在窗口外推迟执行——业务影响控制硬约束，审计缺陷 C13）
///   快照目录：SnapshotDir（可选；推送前把正在被业务读写的源文件先落到本机快照再发送，缺省=系统临时目录）
/// 两个目录在解析时即规范化（Path.GetFullPath）：此前 `D:/data` 这类写法能通过 IsPathRooted 校验，却与对端
/// 回传的 GetFullPath 形式前缀对不上，对端清单全部相对化失败，每轮整库重传。
/// 中文路径全程以路径字面量传递，禁用任何 ASCII/编码转换假设。
/// </summary>
public sealed class FileSyncSettings
{
    public const string KeySourceDir = "SourceDir";
    public const string KeyDestDir = "DestDir";
    public const string KeyExclusions = "Exclusions";
    /// <summary>包含规则（白名单模型）：分号分隔 glob（如 *.db;logs\*.log）。
    /// 空 = 全部包含（既有语义）；非空 = 仅命中任一规则的文件进入同步（与 Exclusions 取交集）。</summary>
    public const string KeyIncludes = "Includes";
    public const string KeyIncludeAlias = "include";
    /// <summary>是否递归子目录（默认 true=既有镜像语义；false=仅同步源目录顶层）。</summary>
    public const string KeyRecursive = "Recursive";
    public const string KeyScanIntervalSec = "ScanIntervalSec";
    public const string KeyUseWatcher = "UseWatcher";
    public const string KeyMirrorDeletes = "MirrorDeletes";
    public const string KeyRateLimitMbps = "rateLimitMbps"; // 非负整数 Mbps；0=不限速（默认）
    public const string KeyVerifyChecksum = "VerifyChecksum"; // 大小写不敏感读取，verifyChecksum 同样命中
    public const string KeyInitialSyncWindow = "InitialSyncWindow";
    /// <summary>磁盘警告阈值（已用百分比，默认 90；0=禁用检查）。达阈值状态标注+事件。</summary>
    public const string KeyDiskWarnPercent = "DiskWarnPercent";
    /// <summary>磁盘断开阈值（已用百分比，默认 95；0=禁用）。达阈值跳过本轮同步（宁停不撕裂镜像）。</summary>
    public const string KeyDiskStopPercent = "DiskStopPercent";
    /// <summary>推送快照目录（空=系统临时目录）。需能容纳「同时在推的最大文件 × 并发度」的空间。</summary>
    public const string KeySnapshotDir = "SnapshotDir";
    // GUI camelCase 别名（大小写不敏感读取下与 PascalCase 等价的才是同拼写——targetDir 是独立别名）
    public const string KeyTargetDirAlias = "targetDir";
    public const string KeySourceDirAlias = "sourceDir";
    public const string KeyExcludeAlias = "exclude";
    public const string KeyInitialSyncWindowAlias = "initialSyncWindow";

    /// <summary>
    /// 冲突隔离目录名（位于目标目录根下）。推送方要覆盖/删除目标端「在上次同步之后被改过」的文件时，
    /// 先把目标端那一版挪到这里再写本机版本（DFSR ConflictAndDeleted、rsync --backup 的通行做法）——
    /// 分叉写入不静默丢失。它是节点本地的管理目录：两侧的扫描、Watcher、推送都跳过它，永不被镜像。
    /// </summary>
    public const string ConflictDirName = "_HotHA_冲突文件";

    /// <summary>低峰窗口各端时间的合法输入格式（严格解析：拒绝 25:00 之类非法值）。</summary>
    // TimeOnly 为 net6+ 类型（net4x 轨无、不可垫片），窗口时刻统一以 TimeSpan 表示并限定 [0,24h)
    private static readonly string[] WindowTimeFormats = { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss", @"h\:mm\:ss" };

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
    /// <summary>包含规则（空数组=全部包含）。与 Exclusions 组合：先选入再剔除。</summary>
    public string[] Includes { get; }
    /// <summary>是否递归子目录（默认 true）。false 时仅扫描源目录顶层。</summary>
    public bool Recursive { get; }
    public int ScanIntervalSec { get; }
    public bool UseWatcher { get; }
    public bool MirrorDeletes { get; }
    /// <summary>推送/拉取限速（Mbps，0=不限）。业务影响控制：宁可同步滞后不抢业务带宽。</summary>
    public int RateLimitMbps { get; }
    /// <summary>全量比对内容校验：Size+mtime 一致的文件再比 SHA256（防位腐烂/绕过通道的改动；默认关——算力换确定性）。</summary>
    public bool VerifyChecksum { get; }
    /// <summary>初始全量同步执行窗口（原始串，如 "22:00-06:00"；null=未配置=不限制）。窗口按本地时钟判定，起止可跨午夜。</summary>
    public string? InitialSyncWindow { get; }
    /// <summary>磁盘警告阈值（已用百分比；0=禁用）。见 DiskSpaceGuard。</summary>
    public int DiskWarnPercent { get; }
    /// <summary>磁盘断开阈值（已用百分比；0=禁用）。见 DiskSpaceGuard。</summary>
    public int DiskStopPercent { get; }
    /// <summary>推送快照目录（空=系统临时目录）。</summary>
    public string? SnapshotDir { get; }
    /// <summary>是否配置了低峰窗口（未配置时任何时刻都在窗口内——立即执行，兼容既有行为）。</summary>
    public bool HasInitialSyncWindow => InitialSyncWindow is not null;

    private readonly TimeSpan _winStart;
    private readonly TimeSpan _winEnd;

    private FileSyncSettings(string sourceDir, string destDir, string[] exclusions, string[] includes, bool recursive,
        int scanIntervalSec, bool useWatcher, bool mirrorDeletes, int rateLimitMbps, bool verifyChecksum,
        string? initialSyncWindow, int diskWarnPercent, int diskStopPercent, string? snapshotDir)
    {
        SourceDir = sourceDir;
        DestDir = destDir;
        Exclusions = exclusions;
        Includes = includes;
        Recursive = recursive;
        ScanIntervalSec = scanIntervalSec;
        UseWatcher = useWatcher;
        MirrorDeletes = mirrorDeletes;
        RateLimitMbps = rateLimitMbps;
        VerifyChecksum = verifyChecksum;
        InitialSyncWindow = string.IsNullOrWhiteSpace(initialSyncWindow) ? null : initialSyncWindow;
        DiskWarnPercent = diskWarnPercent;
        DiskStopPercent = diskStopPercent;
        SnapshotDir = snapshotDir;
        // FromJob/Validate 已先行解析校验，此处必成功；万一到达失败路径（不可达）保持 default 00:00-00:00，
        // WindowContains 退化为恒在窗口内——宁可放行执行也不无限等待
        if (InitialSyncWindow is not null && TryParseWindow(InitialSyncWindow, out var s, out var e))
        {
            _winStart = s;
            _winEnd = e;
        }
    }

    /// <summary>
    /// 从 job.Settings 解析；结构不合法时抛 InvalidOperationException（由 ValidateSettings 先行拦截，此处兜底）。
    /// 结构校验含路径形态/数值范围/危险目录；不检查目录存在性——Standby 节点上 SourceDir 常不存在（只有 DestDir），
    /// 存在性检查属主节点视角，在 Provider.ValidateSettings(onPrimary) 中做。
    /// </summary>
    public static FileSyncSettings FromJob(SyncJobDefinition job)
    {
        var s = job.Settings;
        string? err = Validate(s);
        if (err is not null) throw new InvalidOperationException(err);

        var sourceDir = PathSafety.NormalizeDir(Pick(s, KeySourceDir, KeySourceDirAlias));
        var destRaw = Pick(s, KeyDestDir, KeyTargetDirAlias, fallback: null);
        var destDir = string.IsNullOrWhiteSpace(destRaw) ? sourceDir : PathSafety.NormalizeDir(destRaw);
        var exclusions = GlobMatcher.Split(Pick(s, KeyExclusions, KeyExcludeAlias));
        var includes = GlobMatcher.Split(Pick(s, KeyIncludes, KeyIncludeAlias));
        var recursive = ParseBool(s.Get(KeyRecursive), true);

        var scan = int.TryParse(s.Get(KeyScanIntervalSec), out var n) && n > 0 ? n : 300;
        var useWatcher = ParseBool(s.Get(KeyUseWatcher), true);
        var mirrorDeletes = ParseBool(s.Get(KeyMirrorDeletes), true);
        // Validate 已拒绝非整数/负数，此处只有「空」与「合法非负整数」两种形态
        var rateLimit = int.TryParse(s.Get(KeyRateLimitMbps), out var rl) ? rl : 0;
        var verifyChecksum = ParseBool(s.Get(KeyVerifyChecksum), false);
        var window = Pick(s, KeyInitialSyncWindow, KeyInitialSyncWindowAlias).Trim();
        // 两个磁盘阈值：留空取默认值，填 0 = 关闭该项检查（与键注释一致）；负数与大于 100 的值在 Validate 已被拒绝
        var diskWarn = int.TryParse(s.Get(KeyDiskWarnPercent), out var dw) && dw >= 0 ? dw : 90;
        var diskStop = int.TryParse(s.Get(KeyDiskStopPercent), out var ds) && ds >= 0 ? ds : 95;
        var snapshot = s.Get(KeySnapshotDir).Trim();
        if (snapshot.Length == 0) snapshot = null;
        else if (!PathSafety.IsFullyQualifiedLocal(snapshot)) snapshot = Path.GetFullPath(snapshot); // 相对写法按进程目录展开，至少形态唯一

        return new FileSyncSettings(sourceDir, destDir, exclusions, includes, recursive, scan, useWatcher, mirrorDeletes,
            rateLimit, verifyChecksum, window, diskWarn, diskStop, snapshot);
    }

    /// <summary>
    /// 结构校验（无磁盘访问，双节点安全）；返回 null 表示通过。
    /// </summary>
    public static string? Validate(Dictionary<string, string> settings)
    {
        var src = Pick(settings, KeySourceDir, KeySourceDirAlias);
        if (string.IsNullOrWhiteSpace(src))
            return "缺少源目录：请填写主节点上要镜像的目录（如 D:\\AppFiles）";
        if (!PathSafety.IsFullyQualifiedLocal(src))
            return "源目录必须是完全限定的本地绝对路径（如 D:\\AppFiles）";
        var dst = Pick(settings, KeyDestDir, KeyTargetDirAlias);
        if (!string.IsNullOrWhiteSpace(dst) && !PathSafety.IsFullyQualifiedLocal(dst))
            return "目标目录必须是完全限定的本地绝对路径，或留空（留空=与源目录同路径）";

        // 危险目录（FIL-07）：卷根/系统目录 + 源目标自嵌套。此前只判「绝对路径 + 目录存在」，
        // 把 `D:\` 选成源目录能通过校验，叠加默认开启的镜像删除会波及备机上与任务无关的数据
        var srcDanger = PathSafety.DangerousDirReason(src);
        if (srcDanger is not null) return "源目录" + srcDanger;
        if (!string.IsNullOrWhiteSpace(dst))
        {
            var dstDanger = PathSafety.DangerousDirReason(dst);
            if (dstDanger is not null) return "目标目录" + dstDanger;
        }
        var nesting = PathSafety.NestingReason(src, dst);
        if (nesting is not null) return nesting;

        var rate = settings.Get(KeyRateLimitMbps);
        if (!string.IsNullOrWhiteSpace(rate) && (!int.TryParse(rate, out var rl) || rl < 0))
            return $"rateLimitMbps 必须是非负整数（Mbps，0=不限速）：「{rate}」无法识别，已填的限速不会生效";

        var win = Pick(settings, KeyInitialSyncWindow, KeyInitialSyncWindowAlias).Trim();
        if (win.Length > 0 && !TryParseWindow(win, out _, out _))
            return "InitialSyncWindow 格式不合法：应为 HH:mm-HH:mm（如 22:00-06:00，可跨午夜），且起止时间不能相同";

        // 磁盘阈值是「已用百分比」：超出 0~100 的值要么永远不触发、要么任务一启动就被判为磁盘已满而停止同步
        foreach (var (key, label, defaultText) in new[]
                 {
                     (KeyDiskWarnPercent, "磁盘警告阈值", "默认 90"), (KeyDiskStopPercent, "磁盘停止阈值", "默认 95"),
                 })
        {
            var raw = settings.Get(key);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!int.TryParse(raw, out var percent) || percent < 0 || percent > 100)
                return $"{label}（{key}）须是 0~100 的整数（已用百分比，留空={defaultText}，0=关闭）：「{raw}」无法识别";
        }
        return null;
    }

    /// <summary>对端（备机）上的绝对路径 = DestDir + 相对路径。仅做路径拼接，不触碰磁盘。</summary>
    public string ToRemotePath(string relativePath) =>
        Path.Combine(DestDir, relativePath);

    /// <summary>条目名是否为镜像根下的保留管理目录（冲突隔离目录）：两侧扫描、Watcher、推送一律跳过。</summary>
    public static bool IsReservedEntry(string name) =>
        string.Equals(name, ConflictDirName, StringComparison.OrdinalIgnoreCase);

    // ---------- 低峰窗口（审计缺陷 C13：初始全量同步的业务低峰期调度） ----------

    /// <summary>
    /// 解析低峰窗口串 "HH:mm[:ss]-HH:mm[:ss]"（本地时间）。失败条件：格式不符、任一端不是合法时刻、
    /// 起止相同（空窗口无意义）。跨午夜（如 22:00-06:00）合法——窗口 = [start, end)，绕过午夜拼接。
    /// </summary>
    public static bool TryParseWindow(string text, out TimeSpan start, out TimeSpan end)
    {
        start = default;
        end = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('-');
        if (parts.Length != 2) return false;
        // TimeSpan 解析会放行负值/超 24h（TimeOnly 语义拒绝），显式限定当日时刻
        return TimeSpan.TryParseExact(parts[0].Trim(), WindowTimeFormats, CultureInfo.InvariantCulture,
                   TimeSpanStyles.None, out start)
            && TimeSpan.TryParseExact(parts[1].Trim(), WindowTimeFormats, CultureInfo.InvariantCulture,
                   TimeSpanStyles.None, out end)
            && start >= TimeSpan.Zero && end >= TimeSpan.Zero
            && start < TimeSpan.FromHours(24) && end < TimeSpan.FromHours(24)
            && start != end;
    }

    /// <summary>localNow 是否处于低峰窗口内（未配置窗口恒为 true；窗口按本地时钟语义，传入本地时间）。</summary>
    public bool IsInInitialSyncWindow(DateTime localNow)
    {
        if (!HasInitialSyncWindow) return true;
        var now = localNow.TimeOfDay;
        // start<end：当日直窗 [start,end)；start>end：跨午夜窗（晚段+次日凌晨段）；end 不含（边界取整到秒由调用方格式决定）
        return _winStart < _winEnd
            ? now >= _winStart && now < _winEnd
            : now >= _winStart || now < _winEnd;
    }

    /// <summary>距下一次窗口开启的等待时长（窗口内返回 Zero；用于「等待低峰窗口」倒计时展示与轮询节奏）。</summary>
    public TimeSpan DelayUntilWindowStart(DateTime localNow)
    {
        if (IsInInitialSyncWindow(localNow)) return TimeSpan.Zero;
        var now = localNow.TimeOfDay;
        // 未进窗只可能有两种位置：窗口前（now<start，直窗与跨午夜窗同型）或直窗已过 end（now≥end>start）
        return now < _winStart
            ? _winStart - now
            : TimeSpan.FromDays(1) - (now - _winStart);
    }

    private static bool ParseBool(string v, bool @default)
    {
        if (bool.TryParse(v, out var b)) return b;
        if (v.Trim() == "1") return true;
        if (v.Trim() == "0") return false;
        return @default;
    }
}
