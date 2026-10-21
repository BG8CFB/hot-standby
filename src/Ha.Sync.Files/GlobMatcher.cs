using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>
/// 分号分隔 glob（*.tmp;*.log）的匹配器。规则语义：
///  - 模式匹配「相对路径全串」或「纯文件名」任一命中即排除（对 *.log 这类按名排除最直观）；
///  - 支持段内通配（* 与 ?），段内含 / 或 \ 时按相对路径全串匹配；不支持 ** 递归（BCL 无内置支持，业务上 *.tmp 这类够用）。
///  - 匹配大小写不敏感（Windows 文件系统语义）。
/// </summary>
public static class GlobMatcher
{
    /// <summary>切分 Exclusions 字符串为模式数组（空项剔除）。</summary>
    public static string[] Split(string? exclusions) =>
        (exclusions ?? "").SplitTrim(';');

    /// <summary>相对路径（以 / 或 \ 分隔）是否命中任一排除规则。</summary>
    public static bool IsExcluded(string relativePath, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0) return false;
        return HitAny(relativePath, patterns);
    }

    /// <summary>相对路径是否命中任一包含规则（include 白名单）。
    /// 空规则集 = 全部包含（未配置 include 时的既有语义，向后兼容）。
    /// 与 IsExcluded 组合语义：先 include 选入（空=全选），再 exclude 剔除——交集。</summary>
    public static bool IsIncluded(string relativePath, IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0) return true;
        return HitAny(relativePath, patterns);
    }

    /// <summary>模式命中核心（文件名模式按纯名匹配、路径模式按全串匹配，语义同 IsExcluded）。</summary>
    private static bool HitAny(string relativePath, IReadOnlyList<string> patterns)
    {
        var fileName = GetFileName(relativePath);
        foreach (var p in patterns)
        {
            if (p.Length == 0) continue;
            // 纯文件名模式（无分隔符）：按文件名匹配，覆盖 "包含/排除所有 *.tmp" 的语义
            if (p.IndexOf('/') < 0 && p.IndexOf('\\') < 0)
            {
                if (Match(fileName, p)) return true;
            }
            else
            {
                // 路径模式：双侧分隔符统一为 / 再比较（用户可能写 \ 或 /）
                if (Match(relativePath.Replace('\\', '/'), p.Replace('\\', '/'))) return true;
            }
        }
        return false;
    }

    private static string GetFileName(string p)
    {
        var i = p.LastIndexOf('/');
        var j = p.LastIndexOf('\\');
        var k = i > j ? i : j;
        return k < 0 ? p : p[(k + 1)..];
    }

    /// <summary>单段通配匹配（* 任意串、? 单字符），大小写不敏感。输入与模式的分隔符须已统一。</summary>
    public static bool Match(string input, string pattern)
    {
        return MatchCore(input, 0, pattern, 0);
        bool MatchCore(string s, int si, string pat, int pi)
        {
            while (pi < pat.Length)
            {
                var pc = pat[pi];
                if (pc == '*')
                {
                    // 连续 * 压缩
                    while (pi < pat.Length && pat[pi] == '*') pi++;
                    if (pi == pat.Length) return true;
                    for (var k = si; k <= s.Length; k++)
                    {
                        if (MatchCore(s, k, pat, pi)) return true;
                    }
                    return false;
                }
                if (si >= s.Length) return false;
                if (pc != '?' && !string.Equals(s[si].ToString(), pc.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
                si++; pi++;
            }
            return si == s.Length;
        }
    }
}
