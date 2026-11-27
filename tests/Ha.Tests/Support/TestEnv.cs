using System.Diagnostics;

namespace Ha.Tests;

/// <summary>
/// 测试程序集的进程级默认隔离。
/// 职责：进程一进入就把 HOTHA_CONFIG_DIR 指到「每次运行独立」的临时目录，使被测代码里一切按
/// HOTHA_CONFIG_DIR（缺省 %ProgramData%\HotHA）解析的落盘口——node-state.json、token.txt、filesync 指纹、
/// logs\verify-*.log 及配置目录派生路径——在任何测试子集（单类过滤、单轨、全量）下都不碰宿主机的真实配置目录。
/// 入口是 HotHaTestFramework（xunit 在发现/执行任何测试之前构造它）。隔离建不起来时直接抛出：
/// 宁可整套测试跑不起来，也不让任何用例写真实目录。
/// 约束：进程环境变量是全局的。需要独占配置目录的测试类可以自行改写 HOTHA_CONFIG_DIR，但必须恢复进入前的值
/// 而不是置 null——置 null 会让之后并行的测试落回真实目录。本类只在进程首次建立隔离时写一次 HOTHA_CONFIG_DIR，
/// 此后不再触碰它（运行中改写会打断正在使用独占目录的类）；进程级默认目录另记在
/// HOTHA_TEST_PROCESS_CONFIG_DIR，供不同 AppDomain（.NET Framework 轨的测试域）读取。
/// 清理：进程退出 / 测试 AppDomain 卸载时尽力删除本次运行目录；设 HOTHA_TEST_KEEP_CONFIG_DIR=1（任意非空值）
/// 可保留目录供排查。上次异常终止遗留的旧目录（标记文件超过 24 小时）在下次启动时清理。
/// </summary>
internal static class TestEnv
{
    /// <summary>被测代码读取的配置目录环境变量名（ConfigStore / NodeStateStore / FingerprintStore / VerifyLog 同名）。</summary>
    internal const string ConfigDirVariable = "HOTHA_CONFIG_DIR";

    /// <summary>进程级默认配置目录的登记处：进程内只写一次，测试类改写 HOTHA_CONFIG_DIR 不影响它。</summary>
    internal const string ProcessDefaultVariable = "HOTHA_TEST_PROCESS_CONFIG_DIR";

    /// <summary>置位（任意非空值）则进程退出时不删除本次运行的隔离目录。</summary>
    internal const string KeepVariable = "HOTHA_TEST_KEEP_CONFIG_DIR";

    private const string RunRootName = "hotha-test-runs";
    private const string MarkerFileName = ".hotha-testrun";
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(24);
    private static readonly object Gate = new();
    private static string? _processDir;

    /// <summary>进程级默认配置目录。尚未在本 AppDomain 内解析过时就地解析，不改写 HOTHA_CONFIG_DIR。</summary>
    internal static string ProcessConfigDir
    {
        get { lock (Gate) return _processDir ??= RegisteredDir() ?? EnsureProcessIsolation(); }
    }

    /// <summary>
    /// 建立进程级默认隔离并返回目录。幂等：本进程（任意 AppDomain）已建立时直接返回且不改动环境变量。
    /// </summary>
    internal static string EnsureProcessIsolation()
    {
        lock (Gate)
        {
            var registered = RegisteredDir();
            if (registered is not null)
            {
                _processDir = registered;
                return registered;
            }
            var dir = CreateRunDir();
            _processDir = dir;
            Environment.SetEnvironmentVariable(ProcessDefaultVariable, dir);
            Environment.SetEnvironmentVariable(ConfigDirVariable, dir);
            RegisterCleanup(dir);
            return dir;
        }
    }

    /// <summary>读登记变量并确认是本进程建立的目录；登记变量可能继承自父进程（如 IDE 内嵌运行），须核对进程号。</summary>
    private static string? RegisteredDir()
    {
        var dir = Environment.GetEnvironmentVariable(ProcessDefaultVariable);
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var marker = Path.Combine(dir, MarkerFileName);
        if (!File.Exists(marker)) return null;
        var recordedPid = 0;
        return int.TryParse(FirstLine(marker), out recordedPid) && recordedPid == CurrentProcessId ? dir : null;
    }

    private static string CreateRunDir()
    {
        var root = Path.Combine(Path.GetTempPath(), RunRootName);
        SweepStale(root);
        var name = $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{CurrentProcessId}-{Guid.NewGuid().ToString("N")[..8]}";
        var dir = Path.GetFullPath(Path.Combine(root, name));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, MarkerFileName), CurrentProcessId.ToString());
        return dir;
    }

    /// <summary>清理上次异常终止（被强杀、崩溃）留下的运行目录：只动带本程序集标记的目录，且标记文件超过 24 小时。</summary>
    private static void SweepStale(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow - StaleAge;
            foreach (var sub in Directory.GetDirectories(root))
            {
                try
                {
                    var marker = Path.Combine(sub, MarkerFileName);
                    if (File.Exists(marker) && File.GetLastWriteTimeUtc(marker) < cutoff) Directory.Delete(sub, true);
                }
                catch
                {
                    // 单个旧目录删不掉不影响本次运行，下次再清
                }
            }
        }
        catch
        {
            // 清扫属尽力而为
        }
    }

    private static void RegisterCleanup(string dir)
    {
        var done = 0;
        Action cleanup = () =>
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(KeepVariable))) return;
            TryDeleteDirectory(dir);
        };
        // 进程退出与 AppDomain 卸载都会触发，上面的 done 保证只删一次
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cleanup();
        AppDomain.CurrentDomain.DomainUnload += (_, _) => cleanup();
    }

    private static void TryDeleteDirectory(string dir)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                return;
            }
            catch when (attempt < 3)
            {
                Thread.Sleep(100); // 泄漏的后台线程刚释放文件句柄的瞬时占用，重试
            }
            catch
            {
                return; // 尽力而为：删不掉的目录由下次启动的清扫兜底
            }
        }
    }

    private static string FirstLine(string path)
    {
        using var reader = new StreamReader(path);
        return reader.ReadLine() ?? "";
    }

    private static int CurrentProcessId => Process.GetCurrentProcess().Id;
}
