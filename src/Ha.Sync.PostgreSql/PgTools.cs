using System.Diagnostics;
using System.Text;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// pg 工具定位与进程调用。
/// 定位顺序（严格）：BinDir 显式指定 → PATH → C:\Program Files\PostgreSQL\&lt;ver&gt;\bin 与 Program Files (x86)。
/// 版本目录降序枚举，取最高版本（与实例版本不匹配时 pg_basebackup 会拒绝连接——这是期望的保护行为）。
/// 进程调用密码一律经 PGPASSWORD 环境变量，绝不进命令行参数/日志/stderr 回显。
/// </summary>
public static class PgTools
{
    /// <summary>找 exe 全路径；找不到返回 null（调用方给中文指引：填 Settings["binDir"]）。</summary>
    public static string? Find(string exeName, string? binDir)
    {
        var name = OsCompat.IsWindows() && !exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? exeName + ".exe"
            : exeName;

        // 1) 显式 binDir 最高优先
        if (!string.IsNullOrWhiteSpace(binDir))
        {
            var p = Path.Combine(binDir.Trim(), name);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }

        // 2) PATH
        if (TryFindOnPath(name, out var onPath)) return onPath;

        // 3) EDB 安装器默认目录（版本降序 = 最新优先）
        foreach (var pf in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                 })
        {
            if (string.IsNullOrEmpty(pf)) continue;
            var root = Path.Combine(pf, "PostgreSQL");
            if (!Directory.Exists(root)) continue;
            foreach (var ver in Directory.GetDirectories(root)
                         .OrderByDescending(d => ExtractLeadingNumber(Path.GetFileName(d)) ?? -1))
            {
                var bin = Path.Combine(ver, "bin", name);
                if (File.Exists(bin)) return Path.GetFullPath(bin);
            }
        }
        return null;
    }

    private static int? ExtractLeadingNumber(string dirName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(dirName, @"^\D*(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    private static bool TryFindOnPath(string exe, out string? found)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.SplitTrim(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir, exe);
                if (File.Exists(p)) { found = Path.GetFullPath(p); return true; }
            }
            catch { /* 非法路径项跳过 */ }
        }
        found = null;
        return false;
    }

    /// <summary>
    /// 运行 pg 工具（pg_basebackup / pg_rewind / pg_ctl）。
    /// 密码经 PGPASSWORD 环境变量传入（不出现在命令行与日志）。
    /// 返回 (exitCode, stderr 摘要)。超时或取消时杀进程树并返回错误；pg_basebackup 默认 4h、其余 10min。
    /// detachOutput：用于会孵化常驻子进程的命令（pg_ctl start 拉起 postgres）。重定向时 postgres
    /// 继承管道写端且不关闭，ReadToEndAsync 等 EOF 永不返回，只能靠超时兜底（实测死等 10min）；
    /// detach 模式不建管道、pg_ctl 自身退出即返回，错误看 -l 指定的 server.log。
    /// </summary>
    public static async Task<(int ExitCode, string Error)> RunAsync(
        string exePath, IReadOnlyList<string> args, string password,
        CancellationToken ct, int timeoutSeconds = 600, bool detachOutput = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!detachOutput)
        {
            psi.RedirectStandardOutput = true; // 必须吃掉 stdout（pg_basebackup -P 的进度表），防管道塞死
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
        }
        ProcessCompat.SetArguments(psi, args);
        psi.Environment["PGPASSWORD"] = password ?? ""; // 不落在命令行/日志

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start()) return (-1, "进程启动失败");
        if (OsCompat.IsWindows())
        {
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* 权限不足或已退出时忽略 */ }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        Task<string>? errTask = detachOutput ? null : proc.StandardError.ReadToEndAsync(linked.Token);
        Task<string>? outTask = detachOutput ? null : proc.StandardOutput.ReadToEndAsync(linked.Token);
        try
        {
            await proc.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            return (-1, ct.IsCancellationRequested ? "操作已取消" : $"执行超时（>{timeoutSeconds}s）");
        }
        finally
        {
            if (!proc.HasExited) TryKill(proc);
        }

        var stderr = errTask is not null ? await SafeAwait(errTask) : "";
        if (outTask is not null) await SafeAwait(outTask);
        return (proc.ExitCode, Truncate(stderr.Trim(), 2000));
    }

    /// <summary>pg_basebackup 参数（密码走 PGPASSWORD）。-Fp 平面格式（备侧直接当 data 目录用）、-Xs 流式 WAL、
    /// -P 进度、-R 写 primary_conninfo+standby 标识、--slot 已存在的槽、--create-slot 不存在时先建。
    /// 注意：--create-slot 与既有槽同用时 pg_basebackup 报错退出，因此由调用方先查 pg_replication_slots 幂等建槽。</summary>
    public static IReadOnlyList<string> BaseBackupArgs(string host, int port, string user, string destDir, string slot)
        => new[]
        {
            "-h", host,
            "-p", port.ToString(),
            "-U", user,
            "-D", destDir,
            "-Fp",
            "-Xs",
            "-P",
            "-R",
            $"--slot={slot}",
        };

    /// <summary>pg_rewind 参数（密码走 PGPASSWORD；--source-server 指向新主）。</summary>
    public static IReadOnlyList<string> RewindArgs(string dataDir, string sourceHost, int sourcePort, string user)
        => new[]
        {
            "-D", dataDir,
            $"--source-server=host={sourceHost} port={sourcePort} user={user} dbname=postgres",
        };

    /// <summary>pg_ctl 参数。</summary>
    public static IReadOnlyList<string> CtlArgs(string verb, string dataDir) => new[] { verb, "-D", dataDir };

    private static async Task<string> SafeAwait(Task<string> t)
    {
        try { return await t; }
        catch (OperationCanceledException) { return ""; }
        catch { return ""; }
    }

    private static void TryKill(Process p)
    {
        try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}
