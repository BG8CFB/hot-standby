using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ha.Core.Support;

namespace Ha.Sync.MySql;

/// <summary>
/// my.ini 定位与 [mysqld] 选项持久化（server-id，以及备机只读开关）。
/// 为什么需要：SET GLOBAL 只改运行时值，MySQL 服务一重启就回到配置文件里的值——server_id 回到 1
/// 两机同值复制直接报错；备机的 read_only/super_read_only 回到 OFF，实例起来到 HotHA 启动任务之间
/// 副本可写。写进配置文件才算修复完。
/// 定位策略（两路合并，mysqld --help 的读取顺序优先）：
///   1) mysqld --help 输出的 "Default options are read from ..." 列表（MySQL 真实读取顺序，最权威）
///   2) @@datadir 上级 / @@basedir 下的 my.ini|my.cnf（安装器布局推断，mysqld 找不到时兜底）
/// 写入策略：只改 [mysqld] 段下同名选项行（首次出现处替换、重复项删除、值为 null 表示移除）；
/// 段内没有则插到 [mysqld] 行之后；整文件没有 [mysqld] 段则文末追加。BOM/换行风格保持原样。
/// 安全性：先写同目录临时文件再替换（进程被杀/磁盘满不会留下半截 my.ini），并留一份 .hotha-bak；
/// 文件含非 UTF-8 字节（典型：ANSI/GBK 中文注释）时拒绝改写并返回手工指引——用错误编码回写会把整个
/// 配置文件毁成乱码。
/// </summary>
internal static class MySqlConfigFile
{
    /// <summary>
    /// 把 serverId 持久化进 my.ini 的 [mysqld] 段。
    /// 返回 null=成功（或文件已一致无需写）；非 null=给用户的中文指引（找不到文件/无权限/编码不安全等）。
    /// </summary>
    public static string? TryPersistServerId(MySqlAdminClient admin, uint serverId, string? binDir, CancellationToken ct) =>
        TryPersistOptions(admin, binDir, ct, ("server-id", serverId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// 把一组 [mysqld] 选项写入 my.ini。options 的 Value 为 null 表示从段内移除该选项。
    /// 返回 null=成功（或文件已一致无需写）；非 null=给用户的中文指引。
    /// 失败条件：未找到配置文件、无写权限、编码不是安全的 Unicode/UTF-8、磁盘写入失败。
    /// </summary>
    public static string? TryPersistOptions(MySqlAdminClient admin, string? binDir, CancellationToken ct, params (string Name, string? Value)[] options)
    {
        var summary = Describe(options);
        if (!OsCompat.IsWindows())
            return $"自动持久化仅支持 Windows；请手工在 MySQL 配置文件 [mysqld] 段设置 {summary} 并重启 MySQL";

        foreach (var ini in LocateIniCandidates(admin, binDir, ct))
        {
            if (!File.Exists(ini)) continue;
            try
            {
                RewriteOptions(ini, options);
                return null;
            }
            catch (NotUtf8SafeException)
            {
                return $"{ini} 含非 UTF-8 字符（疑似 ANSI 编码的中文注释），自动改写可能损坏文件；请手工在 [mysqld] 段设置 {summary} 并重启 MySQL";
            }
            catch (UnauthorizedAccessException)
            {
                return $"无权限写 {ini}（需管理员身份的 MySQL 服务配置目录）；请手工在 [mysqld] 段设置 {summary} 并重启 MySQL";
            }
            catch (IOException ex)
            {
                return $"写入 {ini} 失败（{ex.Message}）；请手工在 [mysqld] 段设置 {summary} 并重启 MySQL";
            }
        }

        var datadir = TryGetVariable(admin, "datadir", ct) ?? "?";
        return $"未找到 my.ini/my.cnf（datadir={datadir}）。请手工在 MySQL 配置文件 [mysqld] 段设置 {summary} 并重启 MySQL";
    }

    private static string Describe((string Name, string? Value)[] options) =>
        string.Join("、", options.Select(o => o.Value is null ? $"（移除 {o.Name}）" : $"{o.Name}={o.Value}"));

    /// <summary>候选配置文件列表（按 MySQL 实际读取优先级排序，去重）。不触库的本地路径优先返回。</summary>
    private static IEnumerable<string> LocateIniCandidates(MySqlAdminClient admin, string? binDir, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();

        // 路径①：mysqld --help 的默认选项文件列表（真实读取顺序）
        foreach (var p in FromMysqldHelp(binDir)) candidates.Add(p);

        // 路径②：变量推断（安装器 datadir 通常在 <安装根>\Data，my.ini 在安装根；ZIP 安装在 basedir）
        var datadir = TryGetVariable(admin, "datadir", ct);
        if (!string.IsNullOrWhiteSpace(datadir))
        {
            var root = ParentOf(datadir);
            if (root is not null)
            {
                candidates.Add(Path.Combine(root, "my.ini"));
                candidates.Add(Path.Combine(root, "my.cnf"));
            }
        }
        var basedir = TryGetVariable(admin, "basedir", ct);
        if (!string.IsNullOrWhiteSpace(basedir))
        {
            candidates.Add(Path.Combine(basedir.TrimEnd('/', '\\'), "my.ini"));
            candidates.Add(Path.Combine(basedir.TrimEnd('/', '\\'), "my.cnf"));
        }

        foreach (var c in candidates)
            if (seen.Add(Normalize(c)))
                yield return c;
    }

    /// <summary>mysqld --help 的输出只取决于那个 mysqld 可执行文件，与实例无关：按 BinDir 缓存，
    /// 免得每次持久化选项（server-id、只读开关）都重新拉起一次 mysqld。</summary>
    private static readonly Dictionary<string, IReadOnlyList<string>> HelpCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>运行 mysqld --help 取 "Default options ... read from" 行并解析成文件列表。列表项可能是目录
    /// （MySQL 会在其中找 my.ini），展开成目录下的 my.ini/my.cnf。</summary>
    private static IEnumerable<string> FromMysqldHelp(string? binDir)
    {
        var mysqld = MySqlTools.Locate(binDir, "mysqld");
        if (mysqld is null) yield break;

        IReadOnlyList<string> parsed;
        lock (HelpCache)
        {
            if (!HelpCache.TryGetValue(mysqld, out parsed!)) HelpCache[mysqld] = parsed = RunMysqldHelp(mysqld);
        }
        foreach (var tok in parsed)
        {
            if (Directory.Exists(tok))
            {
                yield return Path.Combine(tok, "my.ini");
                yield return Path.Combine(tok, "my.cnf");
            }
            else
            {
                yield return tok;
            }
        }
    }

    private static IReadOnlyList<string> RunMysqldHelp(string mysqld)
    {
        try
        {
            var psi = new ProcessStartInfo(mysqld, "--help")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p is null) return Array.Empty<string>();
            // stderr 必须有人读：只重定向不读，子进程的输出超过管道缓冲（几 KB）就写阻塞，WaitForExit 永远等不到，
            // 整个 StartAsync 被卡死。读取放线程池，主线程照常同步读 stdout、等退出
            var errTask = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000)) try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
            try { errTask.Wait(1000); } catch { /* stderr 读失败不影响解析 */ }
            return ParseDefaultOptionFiles(output);
        }
        catch
        {
            // mysqld 不可执行/超时等：退回变量推断路径
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 解析 mysqld --help 的 "Default options are read from the following files in the given order:" 行。
    /// 该行以空格分隔多个路径，而路径本身可以含空格（C:\Program Files\MySQL\…）：不能按空格硬切
    /// （碎片 "C:\Program" 又恰好是已存在目录，会被错当成配置目录）。做法是只在「像路径开头」的位置
    /// 断开——盘符开头、/ 开头、~ 开头——其余碎片并回上一个路径。
    /// </summary>
    internal static IReadOnlyList<string> ParseDefaultOptionFiles(string? helpOutput)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(helpOutput)) return list;
        var m = Regex.Match(helpOutput,
            @"Default options are read from the following files in the given order:\s*(?<files>[^\r\n]+)");
        if (!m.Success) return list;

        var startsPath = new Regex(@"^(?:[A-Za-z]:[\\/]|/|~)", RegexOptions.Compiled);
        string? current = null;
        foreach (var tok in m.Groups["files"].Value.Split(' ').Where(t => t.Length > 0))
        {
            if (startsPath.IsMatch(tok))
            {
                if (current is not null) list.Add(current);
                current = tok;
            }
            else if (current is not null)
            {
                current += " " + tok;
            }
        }
        if (current is not null) list.Add(current);
        return list;
    }

    private static string? TryGetVariable(MySqlAdminClient admin, string name, CancellationToken ct)
    {
        // 同步等待与 MySqlSyncProvider 预检路径同款（无同步上下文，无死锁风险）
        try { return admin.GetVariableAsync(name, ct).GetAwaiter().GetResult(); }
        catch { return null; }
    }

    private static string? ParentOf(string dir)
    {
        try
        {
            var norm = dir.Trim().Replace('/', '\\').TrimEnd('\\');
            if (!Path.IsPathRooted(norm)) return null;
            var parent = Path.GetDirectoryName(norm);
            return string.IsNullOrEmpty(parent) ? null : parent;
        }
        catch { return null; }
    }

    private static string Normalize(string p) => p.Replace('/', '\\').TrimEnd('\\');

    /// <summary>内部信号：文件不是安全 UTF-8，拒绝改写（防编码毁文件）。</summary>
    private sealed class NotUtf8SafeException : Exception
    {
        public NotUtf8SafeException(string message) : base(message) { }
    }

    /// <summary>
    /// 改写 [mysqld] 段的选项行并原子落盘。保持原文件编码（BOM 有无）与换行风格；
    /// 内容无变化时不落盘（避免无意义 mtime 抖动被配置管理工具告警）。
    /// </summary>
    private static void RewriteOptions(string iniPath, (string Name, string? Value)[] options)
    {
        var bytes = File.ReadAllBytes(iniPath);

        // 编码判定：BOM → 用对应编码回写；无 BOM → 严格 UTF-8 校验（失败拒写，防 ANSI/GBK 文件被写坏）
        Encoding enc;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            enc = new UTF8Encoding(true);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            enc = Encoding.Unicode;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            enc = Encoding.BigEndianUnicode;
        }
        else
        {
            var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
            try
            {
                _ = strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new NotUtf8SafeException(ex.Message);
            }
            enc = new UTF8Encoding(false);
        }

        // BOM 字符（U+FEFF）随 GetString 进入文本首行、GetBytes 时原样回到字节流，编码标记自然保持
        var text = enc.GetString(bytes);
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var outText = ApplyOptions(text, newline, options);
        if (outText == text) return;

        var outBytes = enc.GetBytes(outText);
        // 无 BOM 的 UTF-8 编码 GetPreamble 为空；带 BOM 编码自动带——与原文件一致。
        // 先写临时文件再替换：写到一半被杀/磁盘满时原文件完好；替换前留一份备份供回退
        var tmp = iniPath + ".hotha.tmp";
        File.WriteAllBytes(tmp, outBytes);
        try { File.Copy(iniPath, iniPath + ".hotha-bak", true); }
        catch (IOException) { /* 备份失败不阻断：临时文件已是完整新内容 */ }
        FileCompat.MoveWithOverwrite(tmp, iniPath);
    }

    /// <summary>
    /// 纯文本变换：在 [mysqld] 段内把每个选项的首个出现行改成目标值、删除段内重复项；段内不存在则插到
    /// 段头之后；值为 null 表示移除。整文件没有 [mysqld] 段时在文末追加该段与所有非移除选项。
    /// 返回改写后的文本；无需改动时返回原文本（引用相等）。
    /// </summary>
    internal static string ApplyOptions(string text, string newline, params (string Name, string? Value)[] options)
    {
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        var sectionOf = new int[lines.Length]; // 每行所属的段：-1=不在 [mysqld] 段，否则为 1
        var inMysqld = false;
        var hasMysqldSection = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                inMysqld = string.Equals(trimmed, "[mysqld]", StringComparison.OrdinalIgnoreCase);
            if (inMysqld) hasMysqldSection = true;
            sectionOf[i] = inMysqld ? 1 : -1;
        }

        var changed = false;
        var wantLine = new Dictionary<string, string?>();
        foreach (var (name, value) in options)
        {
            var regex = OptionRegex(name);
            var replaced = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (sectionOf[i] < 0 || lines[i] is null || !regex.IsMatch(lines[i])) continue;
                if (value is null)
                {
                    lines[i] = null!; // 移除：段内所有同名行都删
                    changed = true;
                }
                else if (!replaced)
                {
                    var wanted = $"{name}={value}";
                    if (!string.Equals(lines[i].Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = wanted;
                        changed = true;
                    }
                    replaced = true;
                }
                else
                {
                    // 同段重复的同名选项：MySQL 取最后出现值，留着会让用户误改第一处无效——删除
                    lines[i] = null!;
                    changed = true;
                }
            }
            if (value is not null && !replaced) wantLine[name] = value;
        }

        if (wantLine.Count > 0)
        {
            var insert = wantLine.Select(kv => $"{kv.Key}={kv.Value}").ToList();
            var list = new List<string>(lines.Length + insert.Count + 2);
            if (!hasMysqldSection)
            {
                list.AddRange(lines.Where(l => l is not null));
                if (list.Count > 0 && list[^1].Length > 0) list.Add(""); // 与既有内容空行分隔
                list.Add("[mysqld]");
                foreach (var l in insert) list.Add(l);
            }
            else
            {
                // 有 [mysqld] 段但没有该选项行：插到段头之后（紧跟其余段之前也安全）
                var inserted = false;
                foreach (var l in lines)
                {
                    if (l is null) continue;
                    list.Add(l);
                    if (!inserted && string.Equals(l.Trim(), "[mysqld]", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var nl in insert) list.Add(nl);
                        inserted = true;
                    }
                }
            }
            lines = list.ToArray();
            changed = true;
        }

        if (!changed) return text;
        // 去掉被置 null 的行，再按原换行风格拼回
        return string.Join(newline, lines.Where(l => l is not null));
    }

    private static Regex OptionRegex(string name)
    {
        // 选项名的连字符与下划线等价（read_only / read-only）；行首锚定避免 super_read_only 误配 read_only。
        // 也认不带「=」的裸开关行（单独一行 read_only 等于 ON）：升主移除只读时漏掉它，MySQL 重启后主库就是只读的
        var pattern = @"^\s*" + string.Concat(name.Select(c => c is '-' or '_' ? "[-_]" : Regex.Escape(c.ToString()))) + @"(?:\s*=|\s*$)";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}
