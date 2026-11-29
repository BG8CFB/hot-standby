using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 本机 PostgreSQL 实例的进程/服务操作：枚举 postgresql* 服务、按版本挑服务、解析 data 目录、启停与状态查询。
/// 抽象成接口是为了让离线测试用假实现替换（真实实现走注册表、sc.exe 与 pg_ctl）；生产代码只经
/// PostgreSqlSyncProvider.InstanceControl 取用。
/// </summary>
internal interface IPgInstanceControl
{
    /// <summary>枚举本机 postgresql* 服务名（可能多版本并存，全部返回）。失败返回空列表。</summary>
    List<string> FindServiceNames();

    /// <summary>挑选服务：与本大版本精确匹配 postgresql-x64-&lt;major&gt; 优先，否则首个 postgresql*。</summary>
    string? PickService(List<string> services, PgVersion? ver);

    /// <summary>解析服务对应的 data 目录。失败返回 null。</summary>
    string? ProbeDataDir(string serviceName);

    /// <summary>查服务状态（RUNNING/STOPPED/START_PENDING/STOP_PENDING/PAUSED）；查询失败返回 null=未知（不是已停止）。</summary>
    string? QueryState(string serviceName);

    /// <summary>停止服务并等待 STOPPED（默认 30s）。返回 null=成功；服务不存在返回含 1060 的错误（调用方据此转 pg_ctl）。</summary>
    Task<string?> StopAsync(string serviceName, TimeSpan? timeout = null);

    /// <summary>启动服务并等待 RUNNING（默认 60s，PG 首启含恢复可能较慢）。返回 null=成功。</summary>
    Task<string?> StartAsync(string serviceName, TimeSpan? timeout = null);
}

/// <summary>
/// 真实实现。服务控制经 sc.exe（零依赖，非 Windows 环境探测不到服务，流程走显式 dataDir 配置分支）。
/// 服务名发现：sc query 枚举匹配 postgresql*（EDB 安装器惯例 postgresql-x64-&lt;ver&gt;）。
/// data 目录解析优先读注册表 ImagePath（UTF-16，中文路径无歧义）——sc qc 的输出是控制台代码页
/// （中文 Windows 为 936/GBK），按 UTF-8 解码会把中文路径变成替换符，种子恢复就会把整套数据拷进错误目录；
/// 注册表读不到时才退回 sc qc。
/// </summary>
internal sealed class PgServiceControl : IPgInstanceControl
{
    private const int ServiceStartWaitSec = 60;
    private const int ServiceStopWaitSec = 30;

    public List<string> FindServiceNames()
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

    public string? PickService(List<string> services, PgVersion? ver)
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

    public string? ProbeDataDir(string serviceName)
    {
        var binPath = ReadImagePathFromRegistry(serviceName) ?? ParseBinaryPathFromSc(serviceName);
        return binPath is null ? null : ExtractDataDir(binPath);
    }

    /// <summary>从 binpath（可能是带引号的可执行路径 + 参数）里取 -D 参数值：带引号整体取，否则取到下一个空白。</summary>
    internal static string? ExtractDataDir(string binPath)
    {
        foreach (var line in binPath.Split('\n'))
        {
            var quoted = RegexMatch(line, @"-D\s+""([^""]+)""");
            if (quoted is not null) return quoted;
            var bare = RegexMatch(line, @"-D\s+([^\s""]+)");
            if (bare is not null) return bare;
            // sc 在 -D 与其值之间折行时两段直接相接，中间没有空白
            var joined = RegexMatch(line, @"-D""([^""]+)""");
            if (joined is not null) return joined;
        }
        return null;
    }

    // sc qc 的 BINARY_PATH_NAME 行：值太长时 sc 在固定列宽处折行（可能在词中间断开），续行以空格开头，
    // 直到下一个字段（LOAD_ORDER_GROUP / TAG / …）为止
    private static readonly Regex NextField = new(
        @"^\s*(LOAD_ORDER_GROUP|TAG|DISPLAY_NAME|DEPENDENCIES|SERVICE_START_NAME)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string? ParseBinaryPathFromSc(string serviceName)
    {
        var (code, stdout) = RunCapture("qc", $"\"{serviceName}\"");
        if (code != 0) return null;
        string? binPath = null;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var idx = line.IndexOf("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                binPath = line[(idx + "BINARY_PATH_NAME".Length)..].Trim().TrimStart(':').Trim();
            else if (binPath is not null)
            {
                if (NextField.IsMatch(line)) break;
                binPath += line.Trim(); // 续行（sc 折行不补字符，去掉行首行尾空白后直接拼接）
            }
        }
        return binPath;
    }

    private static string? ReadImagePathFromRegistry(string serviceName)
    {
        if (!OsCompat.IsWindows()) return null;
        // HKLM\SYSTEM\CurrentControlSet\Services\<name>\ImagePath；REG_EXPAND_SZ 里的环境变量由系统展开
        const int HKEY_LOCAL_MACHINE = unchecked((int)0x80000002);
        const int RRF_RT_REG_SZ = 0x00000002;
        const int RRF_RT_REG_EXPAND_SZ = 0x00000004;
        var subKey = @"SYSTEM\CurrentControlSet\Services\" + serviceName;
        var size = 2048; // 字节
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            var rc = RegGetValueW(new IntPtr(HKEY_LOCAL_MACHINE), subKey, "ImagePath",
                RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, out _, buf, ref size);
            if (rc != 0) return null;
            return size <= 2 ? null : Marshal.PtrToStringUni(buf);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, BestFitMapping = false, ExactSpelling = true)]
    private static extern int RegGetValueW(IntPtr hkey, string lpSubKey, string lpValue, int dwFlags,
        out int pdwType, IntPtr pvData, ref int pcbData);

    /// <summary>测试注入点：非 null 时 sc.exe 的调用（verb + args）交给它，返回 (退出码, stdout)。生产恒为 null。</summary>
    internal static Func<string, string, (int Code, string Stdout)>? RunCaptureOverride;

    public async Task<string?> StopAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(ServiceStopWaitSec);
        // 服务不存在要明确报出来：调用方据此转 pg_ctl 便携路径。把它当「已停止」会让 pg_rewind 直接在一个
        // 可能仍在运行的实例上改写数据目录（PG ≤12 的 pg_rewind 不检查目标是否在运行）
        if (!ServiceExists(serviceName))
            return $"服务 {serviceName} 不存在（sc 1060），无法经服务控制停止";
        RunFireAndForget("stop", $"\"{serviceName}\"");
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            // 查询返回 null=状态未知（sc 异常、输出不认识），不是已停止：接着等到超时，超时按失败上报
            if (QueryState(serviceName) == "STOPPED") return null;
            await Task.Delay(500);
        }
        return $"停止服务 {serviceName} 超时（>{(int)limit.TotalSeconds}s，当前状态 {QueryState(serviceName) ?? "未知"}）";
    }

    /// <summary>服务是否已注册：sc query 对不存在的服务返回 Win32 错误码 1060 作为退出码。
    /// sc.exe 本身跑不起来（返回 -1）按「存在」处理——宁可让停止流程去等并超时，也不凭一次异常断定服务不在。</summary>
    private bool ServiceExists(string serviceName)
    {
        var (code, _) = RunCapture("query", $"\"{serviceName}\"");
        return code != 1060;
    }

    public async Task<string?> StartAsync(string serviceName, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(ServiceStartWaitSec);
        // 与 StopAsync 对称：服务不存在直接报 1060（调用方转 pg_ctl），不要白等 60s 再报一个调用方认不出的「超时」
        if (!ServiceExists(serviceName))
            return $"服务 {serviceName} 不存在（sc 1060），无法经服务控制启动";
        RunFireAndForget("start", $"\"{serviceName}\"");
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            if (QueryState(serviceName) == "RUNNING") return null;
            await Task.Delay(500);
        }
        return $"启动服务 {serviceName} 超时（>{(int)limit.TotalSeconds}s，当前状态 {QueryState(serviceName)}）";
    }

    public string? QueryState(string serviceName)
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
        if (RunCaptureOverride is not null) { RunCaptureOverride(verb, args); return; } // 测试注入时绝不碰宿主机的服务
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

    /// <summary>跑 sc 并捕获输出。输出编码取系统缺省（sc 按控制台/ANSI 代码页写出；这里只用其中的 ASCII 字段，
    /// 中文 data 目录一律走注册表读取）。</summary>
    private static (int, string) RunCapture(string verb, string args)
    {
        if (RunCaptureOverride is not null) return RunCaptureOverride(verb, args);
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"{verb} {args}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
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
