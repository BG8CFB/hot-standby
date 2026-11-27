using System.Diagnostics;
using System.IO.Compression;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 诊断包收集器（AGT-14）：子进程挂住或不关输出管道时限时返回并强杀整棵进程树；两路输出并行读取不互锁；
/// 诊断包目录按数量与天数清理。子进程用例直接调 internal 的带超时捕获入口（与正式收集同一实现）；
/// 整包收集用例走真实系统命令。读写 HOTHA_CONFIG_DIR，挂 EnvSensitive。
/// </summary>
[Collection("EnvSensitive")]
public class DiagCollectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-diag-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;

    public DiagCollectorTests()
    {
        Directory.CreateDirectory(_dir);
        _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    /// <summary>硬看门狗：捕获入口若永不返回（读到 EOF 才判超时的旧实现），用例以失败收场而不是挂死整套测试。</summary>
    private static async Task<string> GuardAsync(Task<string> capture, TimeSpan budget)
    {
        var done = await Task.WhenAny(capture, Task.Delay(budget));
        Assert.True(done == capture, $"捕获入口在 {budget.TotalSeconds:0}s 内未返回");
        return capture.Result;
    }

    [Fact]
    public async Task 子进程不退出且不关闭输出_限时返回超时标记()
    {
        var sw = Stopwatch.StartNew();
        var text = await GuardAsync(
            DiagCollector.RunCaptureAsync("cmd.exe", "/c ping -n 60 127.0.0.1", TimeSpan.FromSeconds(2)),
            TimeSpan.FromSeconds(30));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"耗时 {sw.Elapsed.TotalSeconds:0}s，超时判定形同虚设");
        Assert.Contains("超时", text);
    }

    [Fact]
    public async Task 超时强杀_连带孙进程一并结束()
    {
        // spawn.cmd（直接子进程）：start /b 再起一个 cmd 跑 tick.cmd（孙进程），随后自己 ping 挂住不退出；
        // tick.cmd 无限往 tick.txt 追加计数。到点强杀必须连带孙进程——以「文件停止增长」作为整棵树被杀的证据。
        var tickFile = Path.Combine(_dir, "tick.txt");
        var tickCmd = Path.Combine(_dir, "tick.cmd");
        var spawnCmd = Path.Combine(_dir, "spawn.cmd");
        File.WriteAllText(tickCmd, $"@echo off\r\nfor /l %%i in (1,1,100000000) do @echo %%i>>\"{tickFile}\"\r\n");
        File.WriteAllText(spawnCmd, $"@echo off\r\nstart \"\" /b cmd /c \"{tickCmd}\"\r\nping -n 120 127.0.0.1 >nul\r\n");

        var text = await GuardAsync(
            DiagCollector.RunCaptureAsync("cmd.exe", $"/c \"{spawnCmd}\"", TimeSpan.FromSeconds(2)),
            TimeSpan.FromSeconds(30));
        Assert.Contains("超时", text);

        await Task.Delay(1200); // 给残留进程（若有）继续写的时间
        Assert.True(File.Exists(tickFile) && new FileInfo(tickFile).Length > 0, "孙进程应在被杀前已写入计数");
        var size1 = new FileInfo(tickFile).Length;
        await Task.Delay(2000);
        var size2 = new FileInfo(tickFile).Length;
        Assert.Equal(size1, size2);
    }

    [Fact]
    public async Task 正常命令_输出完整合并标准输出与标准错误()
    {
        var text = await GuardAsync(
            DiagCollector.RunCaptureAsync("cmd.exe", "/c echo out-line & echo err-line 1>&2", TimeSpan.FromSeconds(15)),
            TimeSpan.FromSeconds(40));
        Assert.Contains("out-line", text);
        Assert.Contains("err-line", text);
        Assert.DoesNotContain("超时", text);
        Assert.DoesNotContain("命令失败", text);
    }

    [Fact]
    public async Task 两路输出都超出管道缓冲_并行读取不互锁()
    {
        // stderr 写满管道缓冲（约 4KB）后子进程阻塞，此时 stdout 还没到 EOF：顺序读到 EOF 再等的实现会永久挂死
        var text = await GuardAsync(
            DiagCollector.RunCaptureAsync("cmd.exe", "/c for /l %i in (1,1,4000) do @echo O%i & echo E%i 1>&2",
                TimeSpan.FromSeconds(15)),
            TimeSpan.FromSeconds(40));
        Assert.Contains("O4000", text);
        Assert.Contains("E4000", text);
        Assert.DoesNotContain("超时", text);
    }

    [Fact]
    public async Task 命令不存在_返回失败说明而不抛()
    {
        var text = await DiagCollector.RunCaptureAsync("hotha-no-such-tool-xyz", "", TimeSpan.FromSeconds(5));
        Assert.Contains("命令失败", text);
    }

    [Fact]
    public void 诊断包清理_超过数量或天数的删除_残留临时包删除_他文件不动()
    {
        var diagDir = Path.Combine(_dir, "diagnostics");
        Directory.CreateDirectory(diagDir);
        var now = DateTime.Now;
        void Make(string name, DateTime mtime)
        {
            var p = Path.Combine(diagDir, name);
            File.WriteAllBytes(p, new byte[] { 0x50, 0x4b, 0x05, 0x06 });
            File.SetLastWriteTime(p, mtime);
        }
        for (var i = 0; i < 25; i++) Make($"HotHA-diag-{i:D3}.zip", now.AddMinutes(-i)); // 25 个期内包：只留最新 20 个
        Make("HotHA-diag-ancient.zip", now.AddDays(-30));                                // 过期包
        Make("HotHA-diag-crashed.zip.tmp", now.AddDays(-2));                             // 收集中断留下的半截包
        Make("operator-notes.txt", now.AddDays(-400));                                   // 非本产品文件

        var removed = DiagCollector.CleanupOldPacks(diagDir);

        Assert.Equal(7, removed);
        var kept = Directory.GetFiles(diagDir, "HotHA-diag-*.zip").Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.Equal(20, kept.Count);
        Assert.Contains("HotHA-diag-000.zip", kept);
        Assert.Contains("HotHA-diag-019.zip", kept);
        Assert.DoesNotContain(kept, n => n is "HotHA-diag-020.zip" or "HotHA-diag-024.zip" or "HotHA-diag-ancient.zip");
        Assert.False(File.Exists(Path.Combine(diagDir, "HotHA-diag-crashed.zip.tmp")));
        Assert.True(File.Exists(Path.Combine(diagDir, "operator-notes.txt")));
    }

    [Fact]
    public void 诊断包清理_目录不存在_零操作()
    {
        Assert.Equal(0, DiagCollector.CleanupOldPacks(Path.Combine(_dir, "no-such")));
    }

    [Fact]
    public async Task 整包收集_七类文件齐全_密码键掩码()
    {
        ConfigStore.Save(new ClusterConfig
        {
            Name = "diag-cluster",
            SyncJobs = { new SyncJobDefinition { Id = "j1", Name = "db", Settings = { { "host", "10.0.0.5" }, { "password", "S3cret-Pw" } } } },
        });
        NodeStateStore.SetInitialSyncDone("j1", true, "Primary");

        var zip = await DiagCollector.CollectAsync("unit-test", null);

        Assert.True(File.Exists(zip));
        Assert.StartsWith(Path.Combine(_dir, "diagnostics"), zip);
        using var archive = ZipFile.OpenRead(zip);
        var names = archive.Entries.Select(e => e.FullName).ToList();
        foreach (var expected in new[] { "cluster.json", "node-state.json", "status.json", "system.txt", "env.txt", "reason.txt" })
            Assert.Contains(expected, names);
        string Read(string entry)
        {
            using var reader = new StreamReader(archive.GetEntry(entry)!.Open());
            return reader.ReadToEnd();
        }
        var cfg = Read("cluster.json");
        Assert.Contains("\"****\"", cfg);          // password 键掩码、结构保留
        Assert.DoesNotContain("S3cret-Pw", cfg);
        Assert.Contains("\"host\": \"10.0.0.5\"", cfg);
        Assert.Contains("diag-cluster", cfg);
        Assert.Contains("unit-test", Read("reason.txt"));
        Assert.Contains("Primary", Read("node-state.json"));
        Assert.Contains("ipconfig", Read("system.txt"));
    }
}
