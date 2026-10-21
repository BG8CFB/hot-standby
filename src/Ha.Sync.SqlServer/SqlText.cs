using System.Text.RegularExpressions;

namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL 注入面收敛：所有会拼接进 T-SQL 的库名（标识符）与文件路径必须经本类校验并转义，
/// 白名单之外的字符直接拒绝（抛 ArgumentException），绝不静默放行。
/// 无法白名单的不可控文本（如 RESTORE FILELISTONLY 返回的逻辑文件名）用 QuoteStringLiteral 双写单引号。
/// </summary>
public static class SqlText
{
    /// <summary>标识符（库名）白名单：字母/数字/下划线/中文/点（\w 为 Unicode 感知，显式补充 CJK 区间为纵深防御）。</summary>
    private static readonly Regex IdentifierPattern = new(@"^[\w\u4e00-\u9fa5\.]+$", RegexOptions.Compiled);

    /// <summary>路径字符白名单：引号/分号/反引号/控制字符等一律不在其中。</summary>
    private static readonly Regex PathCharsPattern = new(@"^[\w\u4e00-\u9fa5\.\-()+#$@\[\],!^~=&% :\\/]+$", RegexOptions.Compiled);

    private static readonly Regex DriveRootedPattern = new(@"^[A-Za-z]:[\\/]", RegexOptions.Compiled);

    /// <summary>库名是否合法（空串/null 非法）。含空格、方括号、引号、横杠等特殊字符的库名不支持（保守策略，杜绝注入面）。</summary>
    public static bool IsValidIdentifier(string? name) =>
        !string.IsNullOrWhiteSpace(name) && IdentifierPattern.IsMatch(name);

    /// <summary>
    /// 库名转 SQL 标识符：[name]。非法名抛 ArgumentException。
    /// 白名单已排除 ']'，内层双写 ']' 属纵深防御（若未来放宽白名单仍安全）。
    /// </summary>
    public static string QuoteIdentifier(string? name)
    {
        if (!IsValidIdentifier(name))
            throw new ArgumentException(
                $"非法 SQL 标识符：{name ?? "(null)"}（仅允许字母/数字/下划线/中文/点）", nameof(name));
        return "[" + name!.Replace("]", "]]") + "]";
    }

    /// <summary>路径是否可安全嵌入 SQL：必须是盘符根（D:\…）或 UNC（\\server\share\…）绝对路径，且字符全在白名单内。</summary>
    public static bool IsAcceptablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (!PathCharsPattern.IsMatch(path))
            return false;
        return DriveRootedPattern.IsMatch(path) || path!.StartsWith(@"\\", StringComparison.Ordinal);
    }

    /// <summary>
    /// 文件路径转 SQL 字符串字面量：'D:\HotHA\bak\seed.bak'。相对路径或含引号等特殊字符时抛 ArgumentException。
    /// 白名单已排除单引号，双写属纵深防御。
    /// </summary>
    public static string QuotePath(string? path)
    {
        if (!IsAcceptablePath(path))
            throw new ArgumentException(
                $"非法文件路径：{path ?? "(null)"}（需为 D:\\… 或 \\\\server\\share\\… 形式的绝对路径，且不含引号等特殊字符）",
                nameof(path));
        return "'" + path!.Replace("'", "''") + "'";
    }

    /// <summary>任意字符串转 SQL 字符串字面量（单引号双写）。用于 FILELISTONLY 返回值等不可控文本。</summary>
    public static string QuoteStringLiteral(string? value) => "'" + (value ?? "").Replace("'", "''") + "'";
}
