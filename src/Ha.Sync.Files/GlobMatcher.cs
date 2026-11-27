namespace Ha.Sync.Files;

/// <summary>
/// 分号分隔 glob（*.tmp;*.log）的匹配器。规则语义：
///  - 纯名称模式（不含分隔符，如 *.tmp、temp）：匹配「文件名」或「任一级祖先目录名」——目录名命中即整棵子树排除，
///    这样全量比对（在目录条目上剪枝）与 Watcher 事件（只拿到子项的相对路径）对同一条规则给出同一结论；
///  - 路径模式（含 / 或 \，如 logs\*.txt、sub\temp）：按相对路径全串匹配，同时对每一级祖先目录的路径前缀匹配
///    （写 sub\temp 等价于排除该目录及其下全部内容）；不支持 ** 递归。
///  - 匹配大小写不敏感（Windows 文件系统语义）。
/// 回溯复杂度：迭代式双指针算法，最坏 O(路径长 × 模式长)，与模式里 * 的个数无关——旧实现的逐起点递归在
/// 「3 个以上 * + 长文件名不匹配」时耗时按名字长度的幂增长，百万文件目录一轮扫描可拖到小时级。
/// </summary>
public static class GlobMatcher
{
    /// <summary>切分规则串为模式数组：分隔符只有分号（文件名本身可以含逗号/竖线，不能当分隔符）；去空白、剔除空项。</summary>
    public static string[] Split(string? patterns) =>
        (patterns ?? "").Split(Separator)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToArray();

    private static readonly char[] Separator = { ';' };

    /// <summary>
    /// 可疑规则提示：模式内含逗号/竖线（用户可能把它们当分隔符，实际会被整体当成一个文件名模式而永不命中）。
    /// 返回空列表=无可疑项。供任务启动时经事件出口提示，不改变匹配行为。
    /// </summary>
    public static IReadOnlyList<string> DescribeSuspicious(IReadOnlyList<string> patterns) =>
        patterns
            .Where(p => p.IndexOf(',') >= 0 || p.IndexOf('|') >= 0)
            .Select(p => $"排除/包含规则「{p}」含逗号或竖线——规则之间只能用分号分隔（如 *.tmp;*.log），该规则当前按完整文件名匹配，多半不会命中")
            .ToList();

    /// <summary>相对路径（以 / 或 \ 分隔）是否命中任一排除规则（含祖先目录命中）。</summary>
    public static bool IsExcluded(string relativePath, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0) return false;
        foreach (var raw in patterns)
        {
            var p = NormalizePattern(raw);
            if (p.Length == 0) continue;
            if (p.IndexOf('/') < 0)
            {
                // 纯名称模式：文件名或任一级祖先目录名命中即排除
                if (Match(GetFileName(relativePath), p)) return true;
                foreach (var ancestor in AncestorNames(relativePath))
                    if (Match(ancestor, p)) return true;
            }
            else
            {
                // 路径模式：相对路径全串，或任一级祖先目录的路径前缀
                var full = relativePath.Replace('\\', '/');
                if (Match(full, p)) return true;
                foreach (var ancestor in AncestorPaths(full))
                    if (Match(ancestor, p)) return true;
            }
        }
        return false;
    }

    /// <summary>相对路径是否命中任一包含规则（include 白名单）。
    /// 空规则集 = 全部包含（未配置 include 时的既有语义，向后兼容）。
    /// 只按文件名/路径全串匹配，不匹配祖先目录——包含规则是文件白名单（如 *.db），
    /// 目录名碰巧命中不应把目录下不符合规则的文件一并选入。与 IsExcluded 组合语义：先 include 选入（空=全选），再 exclude 剔除。</summary>
    public static bool IsIncluded(string relativePath, IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0) return true;
        foreach (var raw in patterns)
        {
            var p = NormalizePattern(raw);
            if (p.Length == 0) continue;
            if (p.IndexOf('/') < 0)
            {
                if (Match(GetFileName(relativePath), p)) return true;
            }
            else if (Match(relativePath.Replace('\\', '/'), p))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 模式规范化：去空白、去前导 .\ 或 ./、分隔符统一为 /、去尾分隔符。
    /// 用户手写 temp\、temp/、.\*.tmp 都归一为等价的标准形（此前这些写法静默不命中）。
    /// </summary>
    public static string NormalizePattern(string raw)
    {
        var p = (raw ?? "").Trim();
        if (p.StartsWith("./", StringComparison.Ordinal) || p.StartsWith(@".\", StringComparison.Ordinal)) p = p.Substring(2);
        p = p.Replace('\\', '/');
        return p.TrimEnd('/');
    }

    private static string GetFileName(string p)
    {
        var i = p.LastIndexOf('/');
        var j = p.LastIndexOf('\\');
        var k = i > j ? i : j;
        return k < 0 ? p : p.Substring(k + 1);
    }

    /// <summary>相对路径的各级祖先目录名（a\b\c.txt → a、b）。</summary>
    private static IEnumerable<string> AncestorNames(string relativePath)
    {
        var last = 0;
        for (var i = 0; i < relativePath.Length; i++)
        {
            if (relativePath[i] != '\\' && relativePath[i] != '/') continue;
            yield return relativePath.Substring(last, i - last);
            last = i + 1;
        }
    }

    /// <summary>已统一分隔符的相对路径的各级祖先目录路径（a/b/c.txt → a、a/b）。</summary>
    private static IEnumerable<string> AncestorPaths(string full)
    {
        for (var i = full.IndexOf('/'); i >= 0; i = full.IndexOf('/', i + 1))
            yield return full.Substring(0, i);
    }

    /// <summary>
    /// 单段通配匹配（* 任意串、? 单字符），大小写不敏感。输入与模式的分隔符须已统一。
    /// 迭代式双指针 + 单个最近 * 回溯点：经典线性回溯算法，* 只记住最后一次出现的位置即可保证正确性
    /// （更早的 * 多吞的字符可以由更晚的 * 少吞来补偿）。
    /// </summary>
    public static bool Match(string input, string pattern)
    {
        var s = 0;
        var p = 0;
        var starP = -1; // 最近一个未确定吞多少字符的 * 在模式中的下标
        var starS = 0;  // 该 * 下一轮尝试从输入的哪个下标继续匹配
        while (s < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || Same(input[s], pattern[p])))
            {
                s++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p;
                starS = s;
                p++;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                starS++;
                s = starS;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static bool Same(char a, char b) => char.ToLowerInvariant(a) == char.ToLowerInvariant(b);
}
