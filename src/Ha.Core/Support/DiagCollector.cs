using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Ha.Core.Support;

/// <summary>
/// 一键诊断包收集（M4）：zip 打包双机排障全套材料，输出到 {configDir}\diagnostics\HotHA-diag-{时间}.zip。
/// 内容：cluster.json（密码键掩码）/ node-state.json / 近 7 天日志 / status.json / system.txt（sc+防火墙+网络全家桶）/ env.txt / reason.txt。
/// 设计约束：任一子项失败只写占位文本，绝不中断整体收集（排障时最忌收集器自己崩）；外部命令并行执行且
/// 每条限时，命令挂住（防火墙服务卡死、坏网卡上 ipconfig 挂起）到点强杀整棵进程树，收集必有返回。
/// 诊断包目录按数量与天数滚动清理，不再只增不删。
/// 触发：GUI 按钮 / hotha diag（CLI）/ 管道 op diag.collect。
/// </summary>
public static class DiagCollector
{
    /// <summary>单条外部命令的执行上限（秒）。</summary>
    internal static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    /// <summary>诊断包保留策略：最多保留最新 20 个包；超过 14 天的包不论数量一并清理。</summary>
    internal const int KeepPackages = 20;
    internal const int RetainDays = 14;
    /// <summary>收集过程中断留下的半截包（.zip.tmp）：超过这个时长不再可能是进行中的收集，删除。</summary>
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromDays(1);
    private const string PackPrefix = "HotHA-diag-";
    private const string PackSuffix = ".zip";
    private const int FirewallCommandIndex = 5;

    private static string ConfigDir => ConfigStore.ConfigDirectory;

    public static string Collect(string reason, Func<Ha.Core.Contracts.ClusterStatusSnapshot?>? statusProvider = null)
        => CollectAsync(reason, statusProvider).GetAwaiter().GetResult();

    public static async Task<string> CollectAsync(
        string reason, Func<Ha.Core.Contracts.ClusterStatusSnapshot?>? statusProvider = null)
    {
        var dir = Path.Combine(ConfigDir, "diagnostics");
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, $"{PackPrefix}{DateTime.Now:yyyyMMdd-HHmmss}{PackSuffix}");
        var tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);

        try
        {
            using (var archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                // 1) cluster.json（密码类键掩码，保结构）
                AddText(archive, "cluster.json", SafeFile(() => MaskSecrets(Path.Combine(ConfigDir, "cluster.json"))));
                // 2) node-state.json 原样
                AddText(archive, "node-state.json", SafeFile(() => File.ReadAllText(Path.Combine(ConfigDir, "node-state.json"))));
                // 3) 近 7 天日志（原文件入包）
                AddLogs(archive);
                // 4) status.json
                AddText(archive, "status.json", SafeFile(() =>
                {
                    var st = statusProvider?.Invoke();
                    return st is null
                        ? JsonSerializer.Serialize(new { engine = "stopped" })
                        : JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true });
                }));
                // 5) system.txt：命令全家桶
                AddText(archive, "system.txt", await BuildSystemDumpAsync().ConfigureAwait(false));
                // 6) env.txt
                AddText(archive, "env.txt", BuildEnvDump());
                // 7) reason.txt
                AddText(archive, "reason.txt", reason);
            }

            FileCompat.MoveWithOverwrite(tmp, zipPath);
        }
        catch
        {
            // 收集中断：半截临时包不留给下次当「可恢复的包」读
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理尽力而为 */ }
            throw;
        }
        CleanupOldPacks(dir);
        return zipPath;
    }

    /// <summary>诊断包目录滚动清理：按最后写入时间留最新的 keep 个包，超过 retainDays 天的包一并删除；
    /// 收集中断遗留、且已不可能是进行中收集的 .zip.tmp 一并清掉。返回删除的文件数。单文件删除失败（被占用）跳过。</summary>
    public static int CleanupOldPacks(string diagDir, int keep = KeepPackages, int retainDays = RetainDays)
    {
        if (!Directory.Exists(diagDir)) return 0;
        string[] files;
        try { files = Directory.GetFiles(diagDir, PackPrefix + "*"); }
        catch { return 0; } // 目录不可读：下次收集再试

        var cutoff = DateTime.Now - StaleTempAge;
        var staleBefore = DateTime.Now.AddDays(-retainDays);
        var packs = new List<FileInfo>();
        var staleTemps = new List<string>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(PackSuffix + ".tmp", StringComparison.OrdinalIgnoreCase))
            {
                if (File.GetLastWriteTime(file) < cutoff) staleTemps.Add(file);
            }
            else if (name.EndsWith(PackSuffix, StringComparison.OrdinalIgnoreCase))
            {
                packs.Add(new FileInfo(file));
            }
            // 其余文件（运维自己的笔记等）不属于本产品，不动
        }

        var doomed = staleTemps.ToList();
        var ordered = packs.OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (i >= keep || ordered[i].LastWriteTime < staleBefore) doomed.Add(ordered[i].FullName);
        }

        var removed = 0;
        foreach (var file in doomed)
        {
            try { File.Delete(file); removed++; }
            catch { /* 被占用等：下次再清 */ }
        }
        return removed;
    }

    // ---------- 子项收集 ----------

    private static void AddLogs(ZipArchive archive)
    {
        try
        {
            var logDir = Path.Combine(ConfigDir, "logs");
            if (!Directory.Exists(logDir)) return;
            var cutoff = DateTime.Now.AddDays(-7);
            foreach (var f in Directory.GetFiles(logDir, "hotha-*.log"))
            {
                if (File.GetLastWriteTime(f) < cutoff) continue;
                var entryName = "logs/" + Path.GetFileName(f);
                try { archive.CreateEntryFromFile(f, entryName); } catch { /* 单文件失败跳过 */ }
            }
        }
        catch { /* 目录不可读跳过 */ }
    }

    /// <summary>系统信息汇总：八条只读查询命令并行执行（总耗时≈最慢的一条），输出按清单顺序落盘。</summary>
    private static async Task<string> BuildSystemDumpAsync()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 收集时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss} (UTC {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss})");
        var commands = new (string Title, string Exe, string Args)[]
        {
            ("sc query HotHA", "sc", "query HotHA"),
            ("sc qc HotHA", "sc", "qc HotHA"),
            ("sc qfailure HotHA", "sc", "qfailure HotHA"),
            ("ipconfig /all", "ipconfig", "/all"),
            ("arp -a", "arp", "-a"),
            ("firewall (HotHA rules)", "netsh", "advfirewall firewall show rule name=all"),
            ("route print", "route", "print"),
            ("netstat -ano", "netstat", "-ano"),
        };
        // 系统工具一律用 SystemDirectory 下的全路径：以 SYSTEM 身份运行时 PATH 里可能混入可写目录（ CurrentDirectory、
        // 工具子目录），裸名会被同名的恶意程序顶替。文件名在此统一补全
        var outputs = await Task.WhenAll(commands.Select(c => RunCaptureAsync(ProcessCompat.SystemToolPath(c.Exe + ".exe"), c.Args, CommandTimeout)))
            .ConfigureAwait(false);
        for (var i = 0; i < commands.Length; i++)
        {
            sb.AppendLine($"\r\n===== {commands[i].Title} =====");
            sb.AppendLine(i == FirewallCommandIndex ? FilterFirewall(outputs[i]) : outputs[i]);
        }
        return sb.ToString();
    }

    /// <summary>防火墙规则输出只保留涉及 HotHA 的规则块；命令本身超时/失败时保留该说明，不淹没成「无相关规则」。</summary>
    private static string FilterFirewall(string output)
    {
        if (output.Contains("命令超时") || output.Contains("命令失败")) return output;
        // 防火墙规则（过滤 HotHA 相关）：规则以空行分隔，整块保留
        var block = new List<string>();
        var kept = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            block.Add(line);
            if (!string.IsNullOrWhiteSpace(line)) continue;
            if (block.Any(l => l.Contains("HotHA", StringComparison.OrdinalIgnoreCase))) kept.AddRange(block);
            block.Clear();
        }
        return kept.Count > 0 ? string.Join("\n", kept) : "（无 HotHA 相关规则）";
    }

    private static string BuildEnvDump()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
        return $"""
            机器名: {Environment.MachineName}
            OS: {Environment.OSVersion}
            64 位进程: {Environment.Is64BitProcess}
            管理员: {new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}
            时区: {TimeZoneInfo.Local.Id} (UTC{(offset >= TimeSpan.Zero ? "+" : "")}{offset:hh\:mm})
            本地时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}
            UTC 时间: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}
            配置目录: {ConfigDir}
            """;
    }

    /// <summary>密码类键掩码：递归遍历 JSON 结构，命中键名的字符串值→"****"（保结构不破格式）。</summary>
    private static string MaskSecrets(string path)
    {
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            WriteMasked(doc.RootElement, w);
        ms.Position = 0;
        using var reader = new StreamReader(ms);
        return reader.ReadToEnd();

        static void WriteMasked(JsonElement el, Utf8JsonWriter w)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    foreach (var p in el.EnumerateObject())
                    {
                        w.WritePropertyName(p.Name);
                        if (p.Value.ValueKind == JsonValueKind.String && IsSecretKey(p.Name))
                            w.WriteStringValue("****");
                        else
                            WriteMasked(p.Value, w);
                    }
                    w.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    foreach (var item in el.EnumerateArray()) WriteMasked(item, w);
                    w.WriteEndArray();
                    break;
                default:
                    el.WriteTo(w);
                    break;
            }
        }

        static bool IsSecretKey(string key) =>
            key.Contains("password", StringComparison.OrdinalIgnoreCase)
            || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || key.Contains("token", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 工具 ----------

    private static string SafeFile(Func<string> f)
    {
        try { return f(); }
        catch (Exception ex) { return $"（收集失败: {ex.Message}）"; }
    }

    private static void AddText(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }

    /// <summary>执行一条外部命令并合并其标准输出与标准错误。
    /// 两路输出并行异步读取（顺序读到 EOF 时，一路写满管道缓冲会让子进程阻塞、另一路永远到不了 EOF）；
    /// 以「进程退出」对「超时」判定，超时强杀整棵进程树（cmd 起出来的孙进程持有输出句柄，只杀直接子进程读流仍不会结束）。
    /// 不抛：启动失败返回「命令失败」说明，超时返回已捕获的输出加「命令超时」标记。</summary>
    internal static async Task<string> RunCaptureAsync(string exe, string args, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return $"命令失败: {exe} {args} (Process.Start 返回 null)";

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outPump = PumpAsync(p.StandardOutput, stdout);
            var errPump = PumpAsync(p.StandardError, stderr);
            var exitTask = p.WaitForExitAsync();
            var finished = await Task.WhenAny(exitTask, Task.Delay(timeout)).ConfigureAwait(false);
            if (finished != exitTask)
            {
                try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 恰好已退出 */ }
                try { await exitTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* 收尾竞态 */ }
                await SettleAsync(outPump, errPump, TimeSpan.FromSeconds(2));
                return $"{stdout}{stderr}\r\n命令超时({timeout.TotalSeconds:0}s)，已强制结束进程树";
            }
            await SettleAsync(outPump, errPump, TimeSpan.FromSeconds(5));
            return stdout.ToString() + stderr;
        }
        catch (Exception ex) { return $"命令失败: {exe} {args} ({ex.Message})"; }
    }

    /// <summary>限时等待两路读取收尾：进程已退出时输出管道随即到 EOF；若仍有句柄被残留进程持有，到点即带已有内容返回。</summary>
    private static async Task SettleAsync(Task outPump, Task errPump, TimeSpan grace)
    {
        var both = Task.WhenAll(outPump, errPump);
        var finished = await Task.WhenAny(both, Task.Delay(grace)).ConfigureAwait(false);
        if (finished == both)
        {
            try { await both.ConfigureAwait(false); }
            catch { /* 管道随进程释放而中断：已有内容照常使用 */ }
        }
    }

    private static async Task PumpAsync(TextReader reader, StringBuilder sink)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                lock (sink) sink.Append(buffer, 0, read);
        }
        catch (Exception)
        {
            // 进程释放时管道被关：读到的内容已入 sink
        }
    }
}
