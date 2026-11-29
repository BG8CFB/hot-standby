namespace Ha.Tests;

/// <summary>
/// SQL Server LIKE 的求值器（测试专用，离线复现「模式到底能匹配什么」）：
/// 语义按官方文档 LIKE (Transact-SQL)——% 任意长度串；_ 恰好一个字符；[...] 字符类（首字符 ^ 取反、a-z 区间、
/// 类内的 % _ [ 与转义符都是字面量）；转义符后跟 % _ [ 或转义符自身即字面量，后跟其它字符时转义符被丢弃；
/// 比较大小写不敏感（msdb 的常见排序规则为 CI）。它存在的意义：只比对生成 SQL 的字符串看不出「末尾的 % 是不是通配符」。
/// </summary>
public static class FakeSqlLike
{
    private enum Kind { Any, One, Set, Literal }

    private readonly struct Token
    {
        public Token(Kind kind, char literal) { Kind = kind; Literal = literal; Negated = false; Chars = ""; }
        public Token(bool negated, string chars) { Kind = Kind.Set; Literal = '\0'; Negated = negated; Chars = chars; }
        public Kind Kind { get; }
        public char Literal { get; }
        public bool Negated { get; }
        public string Chars { get; }
    }

    public static bool Matches(string? input, string pattern, char escape)
    {
        if (input is null) return false;
        var tokens = Tokenize(pattern, escape);
        return Match(input, 0, tokens, 0);
    }

    private static List<Token> Tokenize(string pattern, char escape)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == escape && i + 1 < pattern.Length)
            {
                tokens.Add(new Token(Kind.Literal, pattern[++i]));
            }
            else if (c == '%') tokens.Add(new Token(Kind.Any, '%'));
            else if (c == '_') tokens.Add(new Token(Kind.One, '_'));
            else if (c == '[')
            {
                // 字符类：] 紧跟 [ 或 ^（尚无其它成员）时是类内首成员（[]] 匹配 ]）。走到底没有闭合的 ] 时
                // 只把 [ 当字面量，其后的字符（含 ^、]）回到普通解析——SQL Server 不把它们随未闭合的类一起吞掉
                var j = i + 1;
                var negated = j < pattern.Length && pattern[j] == '^';
                if (negated) j++;
                var chars = new System.Text.StringBuilder();
                var closed = false;
                while (j < pattern.Length)
                {
                    if (pattern[j] == ']' && chars.Length > 0) { closed = true; break; }
                    chars.Append(pattern[j]);
                    j++;
                }
                if (closed) { tokens.Add(new Token(negated, chars.ToString())); i = j; }
                else tokens.Add(new Token(Kind.Literal, '[')); // 未闭合：[ 按字面量，i 不动，后续字符由 for 继续
            }
            else tokens.Add(new Token(Kind.Literal, c));
        }
        return tokens;
    }

    private static bool Match(string input, int pos, List<Token> tokens, int t)
    {
        while (t < tokens.Count)
        {
            var token = tokens[t];
            if (token.Kind == Kind.Any)
            {
                // % 之后的所有 token 对剩余后缀逐位置试：标准回溯
                for (var rest = pos; rest <= input.Length; rest++)
                    if (Match(input, rest, tokens, t + 1)) return true;
                return false;
            }
            if (pos >= input.Length) return false;
            var ok = token.Kind switch
            {
                Kind.One => true,
                Kind.Literal => char.ToUpperInvariant(input[pos]) == char.ToUpperInvariant(token.Literal),
                _ => InSet(char.ToUpperInvariant(input[pos]), token.Chars.ToUpperInvariant()) != token.Negated,
            };
            if (!ok) return false;
            pos++;
            t++;
        }
        return pos == input.Length;
    }

    /// <summary>字符类成员判定（chars 已是类内内容的大写形式，支持 a-z 区间）。</summary>
    private static bool InSet(char c, string chars)
    {
        for (var i = 0; i < chars.Length; i++)
        {
            if (i + 2 < chars.Length && chars[i + 1] == '-')
            {
                if (c >= chars[i] && c <= chars[i + 2]) return true;
                i += 2;
            }
            else if (chars[i] == c) return true;
        }
        return false;
    }
}
