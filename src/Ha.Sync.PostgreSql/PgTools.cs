using System.Diagnostics;
using System.Text;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// pg 工具定位与进程调用。
/// 定位顺序（探测到实例大版本时）：BinDir 显式指定 → C:\Program Files\PostgreSQL\&lt;大版本&gt;\bin 与 Program Files (x86)
/// → PATH。版本目录排在 PATH 之前：PATH 里的 bin 目录常常是「最后安装的那个版本」（安装器把它加进系统 PATH），
/// 实例是 16、PATH 是 17 时按 PATH 取会让 PG16 的数据目录被 v17 的 pg_ctl/pg_rewind 操作，校验通过、故障发生在切换当时。
/// PATH 里不是安装器布局（便携版把自己加进 PATH）时版本目录找不到，自然落到 PATH。未探测到版本时才退回「最高版本目录」。
/// 进程调用密码一律经 PGPASSWORD 环境变量，绝不进命令行参数/日志/stderr 回显。
/// </summary>
public static class PgTools
{
    /// <summary>测试注入点：非 null 时 RunAsync 交给它（离线测试不真的起进程）。输出（stdout）按空串处理。</summary>
    internal static Func<string, IReadOnlyList<string>, string, CancellationToken, Task<(int ExitCode, string Error)>>? RunOverride;

    /// <summary>测试注入点：自动探测工具时搜索的「Program Files」根目录（生产恒为 null=系统真实目录）。</summary>
    internal static Func<string[]>? ProgramFilesRootsOverride;

    /// <summary>测试注入点：为 true 时跳过 PATH 查找（宿主机上可能真装了 PostgreSQL，避免离线测试被它影响）。</summary>
    internal static bool SkipPathLookup;

    /// <summary>找 exe 全路径；找不到返回 null（调用方给中文指引：填 Settings["binDir"]）。
    /// majorVersion：实例大版本（SELECT version() 的主号），用于匹配 PostgreSQL\&lt;major&gt;\bin。</summary>
    public static string? Find(string exeName, string? binDir, int? majorVersion = null)
    {
        var name = OsCompat.IsWindows() && !exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? exeName + ".exe"
            : exeName;

        // 1) 显式 binDir 最高优先（运维声明的就是它）
        if (!string.IsNullOrWhiteSpace(binDir))
        {
            var p = Path.Combine(binDir.Trim(), name);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }

        // 2) EDB 安装器默认目录：按实例大版本精确匹配；未探测到版本时取最高版本
        foreach (var pf in ProgramFilesRootsOverride?.Invoke()
                 ?? new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                 })
        {
            if (string.IsNullOrEmpty(pf)) continue;
            var root = Path.Combine(pf, "PostgreSQL");
            if (!Directory.Exists(root)) continue;
            if (majorVersion is not null)
            {
                var bin = Path.Combine(root, majorVersion.Value.ToString(), "bin", name);
                if (File.Exists(bin)) return Path.GetFullPath(bin);
                continue;
            }
            foreach (var ver in Directory.GetDirectories(root)
                         .OrderByDescending(d => ExtractLeadingNumber(Path.GetFileName(d)) ?? -1))
            {
                var bin = Path.Combine(ver, "bin", name);
                if (File.Exists(bin)) return Path.GetFullPath(bin);
            }
        }

        // 3) PATH（便携版等非安装器布局）
        if (!SkipPathLookup && TryFindOnPath(name, out var onPath)) return onPath;
        return null;
    }

    private static int? ExtractLeadingNumber(string dirName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(dirName ?? "", @"^\D*(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    private static bool TryFindOnPath(string exe, out string? found)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.SplitTrim(Path.PathSeparator))
        {
            try
            {
                if (dir.Length == 0) continue;
                var p = Path.Combine(dir, exe);
                if (File.Exists(p)) { found = Path.GetFullPath(p); return true; }
            }
            catch { /* 非法路径项跳过 */ }
        }
        found = null;
        return false;
    }

    /// <summary>
    /// 运行 pg 工具（pg_basebackup / pg_rewind / pg_ctl）。返回 (exitCode, stderr 摘要)；需要 stdout（pg_rewind 的进度
    /// 输出）用 RunAsyncCapture。密码经 PGPASSWORD 环境变量传入（不出现在命令行与日志）——仅限带管道的模式：
    /// detach 模式（pg_ctl start）孵化出的 postgres 会继承整个环境，口令不能留给数据库服务进程。
    /// 超时或取消时杀进程树并返回错误；默认 10min（pg_basebackup 的超时由调用方传入）。
    /// detachOutput：用于会孵化常驻子进程的命令（pg_ctl start 拉起 postgres）。重定向时 postgres
    /// 继承管道写端且不关闭，ReadToEndAsync 等 EOF 永不返回，只能靠超时兜底（实测死等 10min）；
    /// detach 模式不建管道、pg_ctl 自身退出即返回，错误看 -l 指定的 server.log。pg_ctl start/stop 本身不连库，不需要口令。
    /// </summary>
    public static async Task<(int ExitCode, string Error)> RunAsync(
        string exePath, IReadOnlyList<string> args, string password,
        CancellationToken ct, int timeoutSeconds = 600, bool detachOutput = false)
    {
        var (code, error, _) = await RunAsyncCapture(exePath, args, password, ct, timeoutSeconds, detachOutput);
        return (code, error);
    }

    /// <summary>同 RunAsync，另带回 stdout（截断）。stdout 与 stderr 都必须有人读：pg_rewind 12+ 的进度信息走 stdout。</summary>
    public static async Task<(int ExitCode, string Error, string Output)> RunAsyncCapture(
        string exePath, IReadOnlyList<string> args, string password,
        CancellationToken ct, int timeoutSeconds = 600, bool detachOutput = false)
    {
        if (RunOverride is not null)
        {
            var (hookCode, hookError) = await RunOverride(exePath, args, password, ct);
            return (hookCode, hookError, "");
        }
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
        if (!detachOutput) psi.Environment["PGPASSWORD"] = password ?? ""; // 不落在命令行/日志；detach 模式下会留给 postgres 进程

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start()) return (-1, "进程启动失败", "");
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
            return (-1, ct.IsCancellationRequested ? "操作已取消" : $"执行超时（>{timeoutSeconds}s）", "");
        }
        finally
        {
            if (!proc.HasExited) TryKill(proc);
        }

        var stderr = errTask is not null ? await SafeAwait(errTask) : "";
        var stdout = outTask is not null ? await SafeAwait(outTask) : "";
        return (proc.ExitCode, Truncate(stderr.Trim(), 2000), Truncate(stdout.Trim(), 2000));
    }

    /// <summary>pg_basebackup 参数（密码走 PGPASSWORD）。-Fp 平面格式（备侧直接当 data 目录用）、-Xs 流式 WAL、
    /// -P 进度、-R 写 standby 标识与 primary_conninfo/primary_slot_name。
    /// slot：--slot 指定一个已存在的槽；该槽正被备库消费时必须传 null（被占用的槽 pg_basebackup 用不了，
    /// 此时它自建临时复制槽）。备库配置里的 primary_slot_name 由本模块自己写，不依赖 -R 的输出。
    /// maxRate：--max-rate 限速（取自任务配置；空=不限速）——种子期间主库 IO 与网卡不应被备份跑满。
    /// 注意：--create-slot 与既有槽同用时 pg_basebackup 报错退出，因此由调用方先查 pg_replication_slots 幂等建槽。</summary>
    public static IReadOnlyList<string> BaseBackupArgs(string host, int port, string user, string destDir, string? slot,
        string? maxRate = null)
    {
        var args = new List<string>
        {
            "-h", host,
            "-p", port.ToString(),
            "-U", user,
            "-D", destDir,
            "-Fp",
            "-Xs",
            "-P",
            "-R",
        };
        if (!string.IsNullOrWhiteSpace(slot)) args.Add("--slot=" + slot);
        if (!string.IsNullOrWhiteSpace(maxRate)) args.Add("--max-rate=" + maxRate);
        return args;
    }

    /// <summary>pg_rewind 参数（密码走 PGPASSWORD）。--source-server 的值是 libpq 连接串：账号名等含空格、
    /// 引号、反斜杠时按 libpq 规则引用，否则工具解析连接串失败。</summary>
    public static IReadOnlyList<string> RewindArgs(string dataDir, string sourceHost, int sourcePort, string user,
        string? sslMode = null, string? sslRootCert = null) => new[]
        {
            "-D", dataDir,
            "--source-server=" + PgConnString.ConnInfo(sourceHost, sourcePort, user, null, "", sslMode, sslRootCert),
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
