namespace Ha.Sync.SqlServer;

/// <summary>一个 SQL Server 实例的版本能力集。</summary>
/// <param name="Major">主版本号（11=2012 … 16=2022）。</param>
/// <param name="Minor">次版本号。</param>
/// <param name="Build">内部版本号（2012 SP1 起为 11.0.3000+）。</param>
/// <param name="Year">发布年份（2012/2014/…/2022）；无法识别为 0。</param>
/// <param name="SupportsBackupCompression">BACKUP … WITH COMPRESSION 是否可用（仅判定参考：执行侧始终用失败回退双发兜底）。</param>
/// <param name="SupportsSequence">是否支持 SEQUENCE 对象（2012 起）。</param>
public sealed record SqlServerCapabilities(
    int Major,
    int Minor,
    int Build,
    int Year,
    bool SupportsBackupCompression,
    bool SupportsSequence)
{
    /// <summary>大版本 11（2012）~16（2022）视为受支持。</summary>
    public bool IsSupported => Major is >= 11 and <= 16;
}

/// <summary>
/// 大版本适配纯函数：输入 SERVERPROPERTY('ProductVersion') 字符串（如 "11.0.2100.60"），输出能力集。
/// 测试需覆盖 2012/2014/2016/2017/2019/2022 主版本号。
/// </summary>
public static class VersionCapabilities
{
    /// <summary>
    /// 解析 ProductVersion（"major.minor.build[.revision]"）。格式非法返回 false 且 capabilities 为全零。
    /// </summary>
    public static bool TryParse(string? productVersion, out SqlServerCapabilities capabilities)
    {
        capabilities = new SqlServerCapabilities(0, 0, 0, 0, false, false);
        if (string.IsNullOrWhiteSpace(productVersion))
            return false;

        var parts = productVersion!.Trim().Split('.');
        if (parts.Length < 2)
            return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return false;
        var build = parts.Length >= 3 && int.TryParse(parts[2], out var b) ? b : 0;

        capabilities = Create(major, minor, build);
        return true;
    }

    /// <summary>
    /// 由主/次/内部版本号直接构造能力集（纯函数，供测试）：
    /// - 年份映射：11→2012、12→2014、13→2016、14→2017、15→2019、16→2022，其余 0（不受支持）。
    /// - 备份压缩：2012 SP1 起标准版可用。SP1 的 ProductVersion 实际是 11.0.3000.x（次版本仍为 0），
    ///   故判定取 minor>=1（规范写法 11.1+）或 build>=3000（2012 SP1 实际值）任一成立；
    ///   判定只用于省一次失败尝试，执行侧用「带 COMPRESSION 失败则去掉重试」双发兜底，Edition 差异不会致败。
    /// - SEQUENCE：2012（11）起。
    /// </summary>
    public static SqlServerCapabilities Create(int major, int minor, int build) =>
        new(major, minor, build, YearOf(major), SupportsBackupCompression(major, minor, build), major >= 11);

    private static int YearOf(int major) => major switch
    {
        11 => 2012,
        12 => 2014,
        13 => 2016,
        14 => 2017,
        15 => 2019,
        16 => 2022,
        _ => 0
    };

    private static bool SupportsBackupCompression(int major, int minor, int build) =>
        major >= 12 || (major == 11 && (minor >= 1 || build >= 3000));
}
