using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 文件同步的路径安全、规则匹配、差集判定、台账与限速（纯逻辑 + 临时目录，不驱动引擎与 SyncRuntime）。
/// 覆盖第一轮审查的 FIL-07（危险路径无校验）、FIL-09（同秒等大小改写漏推）、FIL-10（防抖窗不生效）、
/// FIL-11（正斜杠/点段导致清单相对化失败）、FIL-12（目录排除对 Watcher 路径不生效）、FIL-14（限速取值无校验）、
/// FIL-18/SEC-05（重解析点被跟随）、FIL-21（类型互换不收敛）、FIL-23（限速热切/时钟回拨）、FIL-25（台账只增不减）、
/// FIL-28（glob 回溯无上界）。
/// </summary>
public sealed class FileSyncRegressSafetyTests : IDisposable
{
    private readonly FileSyncRegress.TempRoot _root = new("safety");

    public void Dispose() => _root.Dispose();

    // ========================= FIL-07 危险路径 =========================

    [Theory]
    [InlineData(@"D:\")]                      // 卷根
    [InlineData(@"\\srv\share\")]              // 共享根
    [InlineData(@"C:\Windows")]                // 系统目录本身
    [InlineData(@"C:\Windows\System32\config")] // 系统目录之内
    [InlineData(@"relative\path")]             // 相对路径
    [InlineData(@"\\.\PhysicalDrive0")]        // 设备路径
    public void FIL07_源目录为危险路径_校验拒绝(string sourceDir)
    {
        var job = new SyncJobDefinition { Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = sourceDir } };
        var err = new FileSyncProvider().ValidateSettings(job, onPrimary: false);
        Assert.NotNull(err);
        Assert.Contains("源目录", err);
    }

    [Fact]
    public void FIL07_应用安装目录与系统级根目录被拒_其下的应用数据目录允许()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var reject = new[]
        {
            pf,                                   // Program Files 根
            Path.Combine(pf, "MyApp", "data"),   // 安装目录之内
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), // ProgramData 根
            Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, "Users"),
        };
        foreach (var dir in reject)
        {
            var job = new SyncJobDefinition { Settings = new Dictionary<string, string> { [FileSyncSettings.KeyDestDir] = "C:\\HotHA\\data", [FileSyncSettings.KeySourceDir] = dir } };
            var err = new FileSyncProvider().ValidateSettings(job, onPrimary: false);
            Assert.NotNull(err);
        }

        // 其下的应用数据目录是合法的 HA 场景（保护某个应用放在 ProgramData 里的数据）
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MyApp", "data");
        var ok = new SyncJobDefinition { Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = appData } };
        Assert.Null(new FileSyncProvider().ValidateSettings(ok, onPrimary: false));
        var guiDefault = new SyncJobDefinition { Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"C:\HotHA\data" } };
        Assert.Null(new FileSyncProvider().ValidateSettings(guiDefault, onPrimary: false));
    }

    [Fact]
    public void FIL07_源目标自嵌套被拒_同路径与互不包含允许()
    {
        string? Validate(string src, string dst)
        {
            var job = new SyncJobDefinition
            {
                Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = src, [FileSyncSettings.KeyDestDir] = dst }
            };
            return new FileSyncProvider().ValidateSettings(job, onPrimary: false);
        }

        Assert.NotNull(Validate(@"D:\data", @"D:\data\mirror"));  // 目标在源之内
        Assert.NotNull(Validate(@"D:\data\mirror", @"D:\data"));  // 源在目标之内
        Assert.Null(Validate(@"D:\data", @"D:\data"));            // 两节点同路径=缺省形态
        Assert.Null(Validate(@"D:\data", @"E:\backup\data"));    // 互不包含
        Assert.NotNull(Validate(@"D:\data", @"d:\DATA\sub"));     // 大小写与斜杠变体也要识别
    }

    [Fact]
    public void FIL07_多任务目标目录重叠而源不同被拒_同源或互不相干允许()
    {
        SyncJobDefinition J(string src, string dst, string name) => new()
        {
            Name = name,
            Kind = SyncKind.Files,
            Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = src, [FileSyncSettings.KeyDestDir] = dst }
        };

        var overlap = new[]
        {
            J(@"D:\app1", @"E:\mirror", "任务甲"),
            J(@"D:\app2", @"E:\mirror", "任务乙"),       // 目标相同
            J(@"D:\app3", @"E:\mirror\sub", "任务丙"),   // 目标被包含
        };
        var errors = FileSyncProvider.ValidateJobSet(overlap);
        Assert.Equal(3, errors.Count); // 甲-乙、甲-丙、乙-丙
        Assert.All(errors, e => Assert.Contains("目标目录", e));

        Assert.Empty(FileSyncProvider.ValidateJobSet(new[] { J(@"D:\app1", @"E:\mirror", "任务甲"), J(@"D:\app1", @"E:\mirror", "任务甲副本") })); // 同源同目标=重复任务
        Assert.Empty(FileSyncProvider.ValidateJobSet(new[] { J(@"D:\a", @"E:\one", "a"), J(@"D:\b", @"E:\two", "b") }));                         // 互不相干
        Assert.Empty(FileSyncProvider.ValidateJobSet(new[]
        {
            J(@"D:\a", @"E:\one", "a"), new SyncJobDefinition { Kind = SyncKind.MySql, Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"D:\a", [FileSyncSettings.KeyDestDir] = @"E:\one" } },
        })); // 非文件任务不参与
    }

    // ========================= FIL-14 限速取值 =========================

    [Theory]
    [InlineData("10M")]
    [InlineData("10 Mbps")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("abc")]
    public void FIL14_rateLimitMbps非非负整数_校验拒绝(string rate)
    {
        var job = new SyncJobDefinition { Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"D:\X", [FileSyncSettings.KeyRateLimitMbps] = rate } };
        Assert.NotNull(new FileSyncProvider().ValidateSettings(job, onPrimary: false));
        Assert.Throws<InvalidOperationException>(() => FileSyncSettings.FromJob(job));
    }

    [Fact]
    public void FIL14_rateLimitMbps合法值解析生效()
    {
        foreach (var (text, expected) in new[] { ("", 0), ("8", 8), ("0", 0) })
        {
            var cfg = FileSyncSettings.FromJob(new SyncJobDefinition
            {
                Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"D:\X", [FileSyncSettings.KeyRateLimitMbps] = text }
            });
            Assert.Equal(expected, cfg.RateLimitMbps);
        }
    }

    // ========================= FIL-11 目录形态归一化 =========================

    [Fact]
    public void FIL11_正斜杠与点段目录归一化_对端清单相对化成功()
    {
        var cfg = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"D:/app/./data", [FileSyncSettings.KeyDestDir] = @"E:/mirror/./sub/" }
        });
        Assert.Equal(@"D:\app\data", cfg.SourceDir);
        Assert.Equal(@"E:\mirror\sub", cfg.DestDir);
        Assert.Equal(@"E:\mirror\sub\a b\文档.txt", cfg.ToRemotePath(@"a b\文档.txt"));

        // 对端以 GetFullPath 形式回报，本端写法不同也能相对化
        Assert.Equal(@"sub\a.txt", MirrorScanner.ToRelative(@"E:/mirror", @"E:\mirror\sub\a.txt"));
        Assert.Equal(@"a.txt", MirrorScanner.ToRelative(@"E:\mirror\", @"E:/mirror/a.txt"));
        Assert.Equal("", MirrorScanner.ToRelative(@"E:\mirror", @"E:\other\a.txt")); // 根之外
        Assert.Equal("", MirrorScanner.ToRelative(@"E:\mirror", @"E:\mirror"));       // 等于根
        Assert.Equal(@"卷根\a.txt", MirrorScanner.ToRelative(@"D:\", @"D:\卷根\a.txt")); // 卷根保留尾分隔符：不会退化成「D 盘当前目录」
    }

    [Fact]
    public void FIL11_备拉路径_DestDir写成正斜杠也能识别已一致文件_不重复拉取()
    {
        // 备拉比对的幂等依赖 NeedsPull 对归一化后的路径做比较：这里直接验证归一化后的比较结果
        var cfg = FileSyncSettings.FromJob(new SyncJobDefinition
        {
            Settings = new Dictionary<string, string> { [FileSyncSettings.KeySourceDir] = @"C:/FakePrimary/AppFiles", [FileSyncSettings.KeyDestDir] = @"C:/FakeStandby/AppFiles/" }
        });
        var rel = MirrorScanner.ToRelative(cfg.SourceDir, @"C:\FakePrimary\AppFiles\报表\六月.xlsx"); // 备视角：对端源目录=SourceDir
        Assert.Equal(@"报表\六月.xlsx", rel);
        Assert.Equal(@"C:\FakeStandby\AppFiles\报表\六月.xlsx", Path.Combine(cfg.DestDir, rel));         // 备视角：本地目标目录=DestDir
    }

    // ========================= FIL-28 glob 回溯 =========================

    [Fact]
    public void FIL28_多星号模式遇长文件名不匹配_百毫秒内返回()
    {
        var name = new string('a', 200) + "!";
        var sw = Stopwatch.StartNew();
        var hit = GlobMatcher.Match(name, "*a*a*a*a*b");
        sw.Stop();
        Assert.False(hit);
        Assert.True(sw.ElapsedMilliseconds < 100, $"回溯耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData("a.tmp", "*.tmp", true)]
    [InlineData("A.TMP", "*.tmp", true)]
    [InlineData("report12.log", "report?.log", false)]
    [InlineData("x ay bz cw d", "*a*b*c*d", true)]
    [InlineData("x ay bz cw ", "*a*b*c*d", false)]
    [InlineData("", "*?", false)]
    [InlineData("", "*", true)]
    [InlineData("abc", "a*b*c*", true)]
    [InlineData("abc", "a*b*c*e", false)]
    public void Glob_迭代匹配与原语义一致(string input, string pattern, bool expected) =>
        Assert.Equal(expected, GlobMatcher.Match(input, pattern));

    // ========================= FIL-12 目录排除 =========================

    [Fact]
    public void FIL12_按目录名排除_命中任一级祖先目录_包含规则不受目录名影响()
    {
        string[] temp = { "temp" };
        Assert.True(GlobMatcher.IsExcluded(@"temp\a.txt", temp));          // 目录下的文件
        Assert.True(GlobMatcher.IsExcluded(@"sub\temp\x.log", temp));      // 更深一级的同名目录
        Assert.True(GlobMatcher.IsExcluded(@"temp", temp));                // 目录本身
        Assert.False(GlobMatcher.IsExcluded(@"other\a.txt", temp));
        Assert.True(GlobMatcher.IsExcluded(@"temp\a.txt", new[] { @"temp\" }));   // 尾分隔符写法
        Assert.True(GlobMatcher.IsExcluded(@"sub\temp\a.txt", new[] { @"sub\temp" })); // 目录路径模式=整棵子树
        Assert.True(GlobMatcher.IsExcluded(@"a.tmp", new[] { @".\*.tmp" }));        // 前导 .\ 写法
        Assert.False(GlobMatcher.IsExcluded(@"logs\a.dat", new[] { @"logs\*.txt" }));

        // 包含规则是文件白名单：目录名碰巧命中不应把目录下不符合规则的文件选入
        Assert.False(GlobMatcher.IsIncluded(@"x.db\a.txt", new[] { "*.db" }));
        Assert.True(GlobMatcher.IsIncluded(@"sub\c.db", new[] { "*.db" }));
    }

    [Fact]
    public void FIL12_扫描与规则对目录排除给出同一结论()
    {
        _root.Dir("data", "temp");
        File.WriteAllText(Path.Combine(_root.Path, "data", "keep.txt"), "k");
        File.WriteAllText(Path.Combine(_root.Path, "data", "temp", "junk.txt"), "j");
        var (items, complete) = MirrorScanner.ScanLocal(Path.Combine(_root.Path, "data"), new[] { "temp" });
        Assert.True(complete);
        var item = Assert.Single(items);
        Assert.Equal("keep.txt", item.RelativePath);
        Assert.True(GlobMatcher.IsExcluded(@"temp\junk.txt", new[] { "temp" })); // Watcher 拿到的是这条路径
    }

    [Fact]
    public void FIL12_可疑规则被识别出来()
    {
        var notes = GlobMatcher.DescribeSuspicious(new[] { "*.tmp,*.log", "a|b", "*.bak" });
        Assert.Equal(2, notes.Count);
    }

    // ========================= FIL-18 / SEC-05 重解析点 =========================

    /// <summary>建目录联接（mklink /J 不需要特权）。返回联接路径。</summary>
    private string MakeJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(10000);
        Assert.True(Directory.Exists(link), "目录联接创建失败");
        return link;
    }

    [Fact]
    public void SEC05_本地扫描不跟随目录联接_环状联接也能及时返回()
    {
        var data = _root.Dir("data");
        var victim = _root.Dir("victim"); // 联接目标：同步根之外（仍在测试临时目录内）
        File.WriteAllText(Path.Combine(victim, "secret.txt"), "s");
        File.WriteAllText(Path.Combine(data, "normal.txt"), "n");
        var outLink = MakeJunction(Path.Combine(data, "toVictim"), victim);
        var loopLink = MakeJunction(Path.Combine(data, "loop"), data); // 指向上级目录：成环

        try
        {
            var sw = Stopwatch.StartNew();
            var (items, complete) = MirrorScanner.ScanLocal(data, Array.Empty<string>());
            sw.Stop();
            Assert.True(complete);
            Assert.True(sw.ElapsedMilliseconds < 3000, $"扫描耗时 {sw.ElapsedMilliseconds}ms");
            Assert.Equal("normal.txt", Assert.Single(items).RelativePath); // 两个联接都不进入
            Assert.True(File.Exists(Path.Combine(victim, "secret.txt")));
        }
        finally
        {
            // 先摘掉联接再删目录树（只删联接本身，不动目标）
            Directory.Delete(outLink);
            Directory.Delete(loopLink);
        }
    }

    [Fact]
    public void SEC05_受管根之下穿越重解析点的路径被判为越界()
    {
        var data = _root.Dir("data");
        var victim = _root.Dir("victim");
        var link = MakeJunction(Path.Combine(data, "link"), victim);
        try
        {
            Assert.True(PathSafety.EscapesManagedRoot(data, Path.Combine(data, "link", "x.txt")));
            Assert.False(PathSafety.EscapesManagedRoot(data, Path.Combine(data, "a.txt")));
            Assert.False(PathSafety.EscapesManagedRoot(data, Path.Combine(data, "new", "deep", "a.txt"))); // 尚不存在的段没有联接
            Assert.True(PathSafety.EscapesManagedRoot(data, data));                   // 等于根
            Assert.True(PathSafety.EscapesManagedRoot(data, victim + "\\x.txt"));    // 根之外
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    // ========================= FIL-09 / FIL-21 差集判定 =========================

    [Fact]
    public void FIL09_同一秒内等大小再次改写_判定需要补推()
    {
        var t0 = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        var local = new LocalFileInfo("rec.bin", false, 100, t0.AddMilliseconds(900)); // 第二次改写
        var remote = new RemoteFileInfo(@"D:\peer\rec.bin", false, 100, t0.AddMilliseconds(100)); // 第一次的内容

        // 无台账：截秒相等但完整 ticks 不同 → 必须推（旧实现截秒比较会永久停在第一次的内容）
        Assert.True(MirrorScanner.NeedsPush(local, remote, null));

        // 跨文件系统亚秒精度：本地这一版正是台账里推成功的那一版 → 对端持有的就是它，不重推
        var ledger = new Dictionary<string, (long, DateTime)> { ["rec.bin"] = (100, t0.AddMilliseconds(900)) };
        Assert.False(MirrorScanner.NeedsPush(local, remote, ledger));

        // 台账记的是更早的那一版（第一次改写后推的）→ 本地已是新版 → 推
        var stale = new Dictionary<string, (long, DateTime)> { ["rec.bin"] = (100, t0.AddMilliseconds(100)) };
        Assert.True(MirrorScanner.NeedsPush(local, remote, stale));
    }

    [Fact]
    public void FIL21_同名条目类型互换进入预删除清单()
    {
        var t0 = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        var root = @"D:\peer";
        // 本地是文件 a、目录 b；对端相反
        var local = new List<LocalFileInfo> { new("a", false, 5, t0), new("b", true, 0, t0) };
        var remote = new List<RemoteFileInfo>
        {
            new(Path.Combine(root, "a"), true, 0, t0),              // 对端 a 是目录
            new(Path.Combine(root, "a", "child.txt"), false, 3, t0),
            new(Path.Combine(root, "b"), false, 7, t0),             // 对端 b 是文件
        };
        var diff = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: true);

        Assert.Contains("a", diff.TypeChangeRelPaths!);
        Assert.Contains("b", diff.TypeChangeRelPaths!);
        Assert.Contains("a", diff.PushFiles.Select(f => f.RelativePath)); // 文件 a 要推
        Assert.Contains("b", diff.Mkdirs);                            // 目录 b 要建
        Assert.Contains(@"a\child.txt", diff.DeleteRelPaths);         // 对端目录 a 的子项
        Assert.Contains("a", diff.DeleteRelPaths);
        Assert.Contains("b", diff.DeleteRelPaths);                    // 对端文件 b：由调用方在预删除阶段先删，再建目录
    }

    [Fact]
    public void FIL21_累积器_删目录后建同名文件_保留先行删除()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(50) };
        acc.Record("a", ChangeKind.Delete);
        acc.Record("a", ChangeKind.Upsert);
        var batch = acc.ForceFlush();
        var item = Assert.Single(batch);
        Assert.Equal(ChangeKind.Upsert, item.Kind);
        Assert.True(item.PriorDelete);

        // 文件写后又删、删后又建的既有折叠语义不变
        var acc2 = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(50) };
        acc2.Record("x", ChangeKind.Upsert);
        acc2.Record("x", ChangeKind.Delete);
        acc2.Record("y", ChangeKind.Delete);
        acc2.Record("y", ChangeKind.Upsert);
        var b2 = acc2.ForceFlush();
        Assert.Equal(ChangeKind.Delete, b2.Single(c => c.RelativePath == "x").Kind);
        Assert.Equal(ChangeKind.Upsert, b2.Single(c => c.RelativePath == "y").Kind);
    }

    // ========================= FIL-10 真正的防抖 =========================

    [Fact]
    public async Task FIL10_同一路径持续有事件_静默满窗口才出队()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(1000) };
        acc.Record("a.txt", ChangeKind.Upsert);
        await Task.Delay(300);
        acc.Record("a.txt", ChangeKind.Upsert);
        await Task.Delay(300);
        Assert.Empty(acc.FlushIfQuiet()); // 首见已 600ms：旧实现此时就把半截文件推出去了
        Assert.Equal(1, acc.PendingCount);
        await Task.Delay(800);
        Assert.Single(acc.FlushIfQuiet());
    }

    [Fact]
    public async Task FIL10_热文件不被静默期无限扣住_其他路径不受影响()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromSeconds(30), MaxPendingAge = TimeSpan.FromMilliseconds(1500) };
        acc.Record("hot.log", ChangeKind.Upsert);
        await Task.Delay(600);
        acc.Record("cold.txt", ChangeKind.Upsert);
        await Task.Delay(1200);
        acc.Record("hot.log", ChangeKind.Upsert); // 仍在持续变化：静默计时重新起算
        var batch = acc.FlushIfQuiet();
        Assert.Contains(batch, c => c.RelativePath == "hot.log");     // 滞留满上限，强制出队
        Assert.DoesNotContain(batch, c => c.RelativePath == "cold.txt"); // 刚开始变化的文件仍在等
        Assert.Equal(1, acc.PendingCount);
    }

    // ========================= FIL-25 台账裁剪 =========================

    [Fact]
    public void FIL25_整目录删除并跑完比对后_台账不再含这些键()
    {
        var baseDir = _root.Dir("cfg");
        var store = new FingerprintStore("job-prune", @"D:\data", baseDir);
        for (var i = 0; i < 1000; i++) store.Set($@"gone\file{i}.bin", 10, DateTime.UtcNow);
        store.Set("alive.txt", 5, DateTime.UtcNow);
        store.MarkDir("gone");
        store.MarkDir("keep");
        store.Flush();

        var removed = store.Prune(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "alive.txt" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "alive.txt" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep" });
        Assert.Equal(1001, removed);
        store.Flush();

        var reloaded = new FingerprintStore("job-prune", @"D:\data", baseDir);
        Assert.Equal(1, reloaded.Count);
        Assert.True(reloaded.IsSyncedFile("alive.txt"));
        Assert.False(reloaded.IsSyncedFile(@"gone\file500.bin"));
        Assert.True(reloaded.IsSyncedDir("keep"));
        Assert.False(reloaded.IsSyncedDir("gone"));
    }

    [Fact]
    public void 台账_同一版重复确认不置脏_对端版本基线单独更新_重启后保留()
    {
        var baseDir = _root.Dir("cfg2");
        var store = new FingerprintStore("job-base", @"D:\data", baseDir);
        Assert.True(store.IsFresh); // 全新配对：首轮只登记基线
        var t0 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        store.Set("f.bin", 10, t0);
        store.Flush();
        var before = File.GetLastWriteTimeUtc(Path.Combine(baseDir, "filesync", "job-base.fp.json"));
        Thread.Sleep(1100);
        store.MarkSynced("f.bin", 10, t0, DateTime.UtcNow); // 同一版：不重写
        store.Flush();
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(baseDir, "filesync", "job-base.fp.json")));

        // 对端 mtime 被外部改写：本地版本没变，只更新对端基线
        store.MarkSynced("f.bin", 10, t0, DateTime.UtcNow, 10, t0.AddHours(3));
        store.Flush();
        var reloaded = new FingerprintStore("job-base", @"D:\data", baseDir);
        Assert.Equal((10L, t0), reloaded.View["f.bin"]);
        Assert.Equal((10L, t0.AddHours(3)), reloaded.GetPeerBaseline("f.bin"));
        Assert.Null(reloaded.GetPeerBaseline("missing.bin"));
    }

    // ========================= FIL-23 限速 =========================

    [Fact]
    public async Task FIL23_挂起的等待者在切到不限速后立即出队()
    {
        var rl = new RateLimiter(1); // 125KB/s
        var wait = rl.WaitAsync(100L * 1024 * 1024, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(wait.IsCompleted);
        rl.Configure(0);
        // 等待者由限速器的 100ms 轮询释放，延续排在线程池队列里：全量并行时线程池会被其它用例占满，
        // 预算只给 1s 会偶发超时，这里给 5s。断言的仍是「切到不限速后等待者出队」
        var done = await Task.WhenAny(wait, Task.Delay(5000));
        Assert.Same(wait, done);
    }

    [Fact]
    public async Task FIL23_限速按单调时钟补充_降低速率后积累令牌被裁剪()
    {
        var rl = new RateLimiter(64); // 8MB/s，起始预存 8MB
        await rl.WaitAsync(4L * 1024 * 1024, CancellationToken.None); // 预存配额内：立即通过
        rl.Configure(8);                                              // 热切到 1MB/s：积累令牌裁到 1 秒配额
        var sw = Stopwatch.StartNew();
        await rl.WaitAsync(2L * 1024 * 1024, CancellationToken.None); // 1MB 预存 + 1MB 需等约 1 秒补充
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 600, $"实际 {sw.ElapsedMilliseconds}ms");
        Assert.True(sw.ElapsedMilliseconds < 5000, $"实际 {sw.ElapsedMilliseconds}ms");
    }
}
