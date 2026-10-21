using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace Ha.Core.Support;

/// <summary>
/// 一键诊断包收集（M4）：zip 打包双机排障全套材料，输出到 {configDir}\diagnostics\HotHA-diag-{时间}.zip。
/// 内容：cluster.json（密码键掩码）/ node-state.json / 近 7 天日志 / status.json / system.txt（sc+防火墙+网络全家桶）/ env.txt / reason.txt。
/// 设计约束：任一子项失败只写占位文本，绝不中断整体收集（排障时最忌收集器自己崩）。
/// 触发：GUI 按钮 / hotha diag（CLI）/ 管道 op diag.collect。
/// 手工验证：var p = DiagCollector.Collect("manual", null); 解压 p 检查 7 类文件与掩码。
/// </summary>
public static class DiagCollector
{
    private static string ConfigDir => Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

    public static string Collect(string reason, Func<Ha.Core.Contracts.ClusterStatusSnapshot?>? statusProvider = null)
        => CollectAsync(reason, statusProvider).GetAwaiter().GetResult();

    public static async Task<string> CollectAsync(
        string reason, Func<Ha.Core.Contracts.ClusterStatusSnapshot?>? statusProvider = null)
    {
        var dir = Path.Combine(ConfigDir, "diagnostics");
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, $"HotHA-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);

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
            AddText(archive, "system.txt", BuildSystemDump());
            // 6) env.txt
            AddText(archive, "env.txt", BuildEnvDump());
            // 7) reason.txt
            AddText(archive, "reason.txt", reason);
        }

        FileCompat.MoveWithOverwrite(tmp, zipPath);
        await Task.CompletedTask;
        return zipPath;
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

    private static string BuildSystemDump()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# 收集时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss} (UTC {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss})");
        foreach (var cmd in new (string title, string exe, string args)[]
                 {
                     ("sc query HotHA", "sc", "query HotHA"),
                     ("sc qc HotHA", "sc", "qc HotHA"),
                     ("sc qfailure HotHA", "sc", "qfailure HotHA"),
                     ("ipconfig /all", "ipconfig", "/all"),
                     ("arp -a", "arp", "-a"),
                 })
        {
            sb.AppendLine($"\r\n===== {cmd.title} =====");
            sb.AppendLine(RunCapture(cmd.exe, cmd.args));
        }
        // 防火墙规则（过滤 HotHA 相关）
        sb.AppendLine("\r\n===== firewall (HotHA rules) =====");
        var fw = RunCapture("netsh", "advfirewall firewall show rule name=all");
        var keep = fw.Split('\n');
        var outLines = new List<string>();
        var block = new List<string>();
        foreach (var line in keep)
        {
            block.Add(line);
            if (string.IsNullOrWhiteSpace(line))
            {
                if (block.Any(l => l.Contains("HotHA", StringComparison.OrdinalIgnoreCase)))
                    outLines.AddRange(block);
                block.Clear();
            }
        }
        sb.AppendLine(outLines.Count > 0 ? string.Join("\n", outLines) : "（无 HotHA 相关规则）");

        sb.AppendLine("\r\n===== route print =====");
        sb.AppendLine(RunCapture("route", "print"));
        sb.AppendLine("\r\n===== netstat -ano =====");
        sb.AppendLine(RunCapture("netstat", "-ano"));
        return sb.ToString();
    }

    private static string BuildEnvDump()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return $"""
            机器名: {Environment.MachineName}
            OS: {Environment.OSVersion}
            64 位进程: {Environment.Is64BitProcess}
            管理员: {new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}
            时区: {TimeZoneInfo.Local.Id} (UTC{(TimeZoneInfo.Local.GetUtcOffset(DateTime.Now) >= TimeSpan.Zero ? "+" : "")}{TimeZoneInfo.Local.GetUtcOffset(DateTime.Now):hh\:mm})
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
                        if (p.Value.ValueKind == JsonValueKind.String &&
                            p.Name.Contains("password", StringComparison.OrdinalIgnoreCase) is var _ && IsSecretKey(p.Name))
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
        using var sw = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false));
        sw.Write(content);
    }

    private static string RunCapture(string exe, string args)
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
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { /* 超时强杀 */ } return "命令超时(15s)"; }
            return output;
        }
        catch (Exception ex) { return $"命令失败: {exe} {args} ({ex.Message})"; }
    }
}
