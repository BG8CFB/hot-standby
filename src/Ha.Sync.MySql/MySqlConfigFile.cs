using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Ha.Sync.MySql;

/// <summary>
/// my.ini 定位与 server-id 持久化。
/// 为什么需要：SET GLOBAL server_id 重启即失效，而 InitialSync/Start 每次都靠运行时改值兜底——
/// MySQL 服务一重启 server_id 回到 1，两机同值复制直接报错。这里把值写进配置文件才算修复完。
/// 定位策略（两路合并，mysqld --help 的读取顺序优先）：
///   1) mysqld --help 输出的 "Default options are read from ..." 列表（MySQL 真实读取顺序，最权威）
///   2) @@datadir 上级 / @@basedir 下的 my.ini|my.cnf（安装器布局推断，mysqld 找不到时兜底）
/// 写入策略：只改 [mysqld] 段下的 server-id/server_id 行（首次出现处替换、重复项删除）；
/// 段内没有则插到 [mysqld] 行之后；整文件没有 [mysqld] 段则文末追加。BOM/换行风格保持原样。
/// 安全红线：文件含非 UTF-8 字节（典型：ANSI/GBK 中文注释）时拒绝改写并返回手工指引——
/// 用错误编码回写会把整个配置文件毁成乱码。
/// </summary>
internal static class MySqlConfigFile
{
    /// <summary>
    /// 把 serverId 持久化进 my.ini 的 [mysqld] 段。
    /// 返回 null=成功（或文件已一致无需写）；非 null=给用户的中文指引（找不到文件/无权限/编码不安全等）。
    /// </summary>
    public static string? TryPersistServerId(MySqlAdminClient admin, uint serverId, string? binDir, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return $"自动持久化仅支持 Windows；请手工在 MySQL 配置文件 [mysqld] 段设置 server-id={serverId} 并重启 MySQL";

        foreach (var ini in LocateIniCandidates(admin, binDir, ct))
        {
            if (!File.Exists(ini)) continue;
            try
            {
                RewriteServerId(ini, serverId);
                return null;
            }
            catch (NotUtf8SafeException)
            {
                return $"{ini} 含非 UTF-8 字符（疑似 ANSI 编码的中文注释），自动改写可能损坏文件；请手工在 [mysqld] 段设置 server-id={serverId} 并重启 MySQL";
            }
            catch (UnauthorizedAccessException)
            {
                return $"无权限写 {ini}（需管理员身份的 MySQL 服务配置目录）；请手工在 [mysqld] 段设置 server-id={serverId} 并重启 MySQL，否则服务重启后 server_id 将回退";
            }
            catch (IOException ex)
            {
                return $"写入 {ini} 失败（{ex.Message}）；请手工在 [mysqld] 段设置 server-id={serverId} 并重启 MySQL，否则服务重启后 server_id 将回退";
            }
        }

        var datadir = TryGetVariable(admin, "datadir", ct) ?? "?";
        return $"未找到 my.ini/my.cnf（datadir={datadir}）。请手工在 MySQL 配置文件 [mysqld] 段设置 server-id={serverId} 并重启 MySQL，否则服务重启后 server_id 将回退";
    }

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

    /// <summary>运行 mysqld --help 解析 "Default options ... read from" 行。列表项可能是目录（MySQL 会在其中找 my.ini）。
    /// C# 禁止在带 catch 的 try 块内 yield，因此候选在 try 内先收集、循环结束后统一 yield。</summary>
    private static IEnumerable<string> FromMysqldHelp(string? binDir)
    {
        var mysqld = MySqlTools.Locate(binDir, "mysqld");
        if (mysqld is null) yield break;

        var found = new List<string>();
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
            if (p is not null)
            {
                var output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(15000)) try { p.Kill(entireProcessTree: true); } catch { /* 已退出 */ }

                var m = Regex.Match(output,
                    @"Default options are read from the following files in the given order:\s*\r?\n\s*(?<files>[^\r\n]+)");
                if (m.Success)
                {
                    foreach (var tok in m.Groups["files"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (Directory.Exists(tok))
                        {
                            found.Add(Path.Combine(tok, "my.ini"));
                            found.Add(Path.Combine(tok, "my.cnf"));
                        }
                        else
                        {
                            found.Add(tok);
                        }
                    }
                }
            }
        }
        catch
        {
            // mysqld 不可执行/超时等：退回变量推断路径
        }
        foreach (var f in found) yield return f;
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
    /// 就地改写 [mysqld] 段的 server-id。保持原文件编码（BOM 有无）与换行风格；
    /// 已是目标值且无重复项时不落盘（避免无意义 mtime 抖动被配置管理工具告警）。
    /// </summary>
    private static void RewriteServerId(string iniPath, uint serverId)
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

        var text = enc.GetString(bytes);
        // BOM 字符（U+FEFF）随 GetString 进入文本首行、GetBytes 时原样回到字节流，编码标记自然保持
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

        var inMysqld = false;
        var hasMysqldSection = false;
        var replaced = false;
        var changed = false;
        var wanted = $"server-id={serverId}";
        var regex = new Regex(@"^\s*server[-_]id\s*=", RegexOptions.IgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inMysqld = string.Equals(trimmed, "[mysqld]", StringComparison.OrdinalIgnoreCase);
                if (inMysqld) hasMysqldSection = true;
                continue;
            }
            if (!inMysqld || !regex.IsMatch(line)) continue;

            if (!replaced)
            {
                if (!string.Equals(line.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = wanted;
                    changed = true;
                }
                replaced = true;
            }
            else
            {
                // 同段重复的 server-id：MySQL 取最后出现值，留着会让用户误改第一处无效——删除
                lines[i] = null!;
                changed = true;
            }
        }

        if (!replaced)
        {
            if (!hasMysqldSection)
            {
                var list = lines.ToList();
                if (list.Count > 0 && list[^1].Length > 0) list.Add(""); // 与既有内容空行分隔
                list.Add("[mysqld]");
                list.Add(wanted);
                lines = list.ToArray();
            }
            else
            {
                // 有 [mysqld] 段但没有 server-id 行：插到段头之后（紧跟其余段前也安全）
                var list = new List<string>();
                var inserted = false;
                foreach (var l in lines)
                {
                    list.Add(l);
                    if (!inserted && string.Equals(l.Trim(), "[mysqld]", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(wanted);
                        inserted = true;
                    }
                }
                lines = list.ToArray();
            }
            changed = true;
        }

        if (!changed) return;

        var outText = string.Join(newline, lines);
        var outBytes = enc.GetBytes(outText);
        // 无 BOM 的 UTF-8 编码 GetPreamble 为空；带 BOM 编码自动带——与原文件一致
        File.WriteAllBytes(iniPath, outBytes);
    }
}
