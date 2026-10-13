using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// Windows 服务控制（经 sc.exe，零依赖；非 Windows 环境探测不到服务，流程走显式 dataDir 配置分支）。
/// 服务名发现：sc query 枚举匹配 postgresql*（EDB 安装器惯例 postgresql-x64-&lt;ver&gt;）。
/// </summary>
internal static class PgServiceControl
{
    /// <summary>枚举本机 postgresql* 服务名（可能多版本并存，全部返回）。失败返回空列表。</summary>
    public static List<string> FindServiceNames()
    {
        var names = new List<string>();
        var (code, stdout) = RunCapture("query", "type= service state= all");
        if (code != 0) return names;
        foreach (var line in stdout.Split('\n'))
        {
            // sc query 输出形如：SERVICE_NAME: postgresql-x64-16
            var idx = line.IndexOf("SERVICE_NAME:", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var name = line[(idx + "SERVICE_NAME:".Length)..].Trim();
            if (name.StartsWith("postgresql", StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }
        return names;
    }

    /// <summary>挑选服务：与本版本精确匹配 postgresql-x64-&lt;major&gt; 优先，否则首个 postgresql*。</summary>
    public static string? PickService(List<string> services, PgVersion? ver)
    {
        if (services.Count == 0) return null;
        if (ver is not null)
        {
            var exact = services.FirstOrDefault(s =>
                s.Equals($"postgresql-x64-{ver.Major}", StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }
        return services.FirstOrDefault();
    }

    /// <summary>sc qc &lt;name&gt; 的 BINARY_PATH_NAME 行解析 -D 参数得 data 目录。失败返回 null。</summary>
    public static string? ProbeDataDir(string serviceName)
    {
        var (code, stdout) = RunCapture("qc", $"\"{serviceName}\"");
        if (code != 0) return null;
        foreach (var line in stdout.Split('\n'))
        {
            if (!line.Contains("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase)) continue;
            var quoted = RegexMatch(line, @"-D\s+""([^""]+)""");
            if (quoted is not null) return quoted;
            var bare = RegexMatch(line, @"-D\s+([^\s""]+)");
            if (bare is not null) return bare;
        }
        return null;
    }

    /// <summary>停止服务并等待 STOPPED（默认 30s）。返回 null=成功；服务不存在视为已停（幂等）。</summary>
    public static async Task<string?> StopAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        RunFireAndForget("stop", $"\"{serviceName}\"");
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            var state = QueryState(serviceName);
            if (state == "STOPPED" || state is null) return null;
            await Task.Delay(500);
        }
        return $"停止服务 {serviceName} 超时（>{(int)limit.TotalSeconds}s，当前状态 {QueryState(serviceName)}）";
    }

    /// <summary>启动服务并等待 RUNNING（默认 60s，PG 首启含恢复可能较慢）。返回 null=成功。</summary>
    public static async Task<string?> StartAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(60);
        RunFireAndForget("start", $"\"{serviceName}\"");
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            if (QueryState(serviceName) == "RUNNING") return null;
            await Task.Delay(500);
        }
        return $"启动服务 {serviceName} 超时（>{(int)limit.TotalSeconds}s，当前状态 {QueryState(serviceName)}）";
    }

    /// <summary>查服务状态（RUNNING/STOPPED/START_PENDING/STOP_PENDING/PAUSED）；sc 失败返回 null。</summary>
    public static string? QueryState(string serviceName)
    {
        var (code, stdout) = RunCapture("query", $"\"{serviceName}\"");
        if (code != 0) return null;
        foreach (var line in stdout.Split('\n'))
        {
            if (!line.Contains("STATE", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "RUNNING";
            if (line.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "STOPPED";
            if (line.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) return "START_PENDING";
            if (line.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return "STOP_PENDING";
            if (line.Contains("PAUSED", StringComparison.OrdinalIgnoreCase)) return "PAUSED";
        }
        return null;
    }

    private static void RunFireAndForget(string verb, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("sc.exe", $"{verb} {args}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(15000);
        }
        catch { /* sc 失败由随后的状态轮询暴露 */ }
    }

    private static (int, string) RunCapture(string verb, string args)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"{verb} {args}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p is null) return (-1, "");
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, stdout);
        }
        catch { return (-1, ""); }
    }

    private static string? RegexMatch(string input, string pattern)
    {
        var m = Regex.Match(input, pattern);
        return m.Success ? m.Groups[1].Value : null;
    }
}
