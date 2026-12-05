using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 文件镜像的数据安全回归（内存假对端 + 临时目录 + 隔离的台账目录）：
/// 镜像删除只删本任务同步过的路径（FIL-07：来历不明文件不再被删）、首轮只登记基线、完全镜像、
/// 分叉写入先隔离再覆盖/删除（FIL-06）、类型互换与仅大小写改名收敛（FIL-21/22）、同秒等大小改写补推（FIL-09）、
/// 重解析点不跟随（SEC-05）、特殊文件名与长路径、校验报告双向（FIL-20）。
/// </summary>
[Collection("EnvSensitive")] // SyncRuntime 是进程级 ambient 静态，使用它的类必须串行
public sealed class FileSyncRegressMirrorTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public readonly FileSyncRegress.TempRoot Root = new("mirror");
        public readonly FileSyncRegress.FakePeer Peer = new();
        public readonly FileSyncProvider Provider;
        public string Src => Root.Dir("src");
        public string Dest => Path.Combine(Root.Path, "peer-dest");
        public ConcurrentQueue<(string Level, string Message)> Events = new();

        public Harness(bool collectEvents = true)
        {
            Provider = new FileSyncProvider(Root.Dir("cfg"));
            SyncRuntime.Configure(Peer, "10.0.0.2", "node-a");
            if (collectEvents) FileEventSink.OnEvent += OnEvent;
        }

        private void OnEvent(string level, string message) => Events.Enqueue((level, message));

        private readonly List<SyncJobDefinition> _jobs = new();

        public SyncJobDefinition Job(bool mirrorDeletes = true, string? exclusions = null)
        {
            var job = Register(FileSyncRegress.Job(Src, Dest));
            job.Settings[FileSyncSettings.KeyMirrorDeletes] = mirrorDeletes ? "true" : "false";
            job.Settings[FileSyncSettings.KeyUseWatcher] = "false"; // 本类全部走显式比对；Watcher 行为在 FileSyncRegressRuntimeTests
            if (exclusions is not null) job.Settings[FileSyncSettings.KeyExclusions] = exclusions;
            return job;
        }

        public SyncJobDefinition Register(SyncJobDefinition job)
        {
            _jobs.Add(job);
            return job;
        }

        /// <summary>等待一条满足条件的事件（事件经线程池异步发出）。</summary>
        public async Task<string> WaitForEventAsync(Func<string, bool> predicate, TimeSpan timeout) =>
            await FileSyncRegress.UntilAsync(() => Events.Any(e => predicate(e.Message)), timeout)
                ? Events.First(e => predicate(e.Message)).Message
                : "";

        public async ValueTask DisposeAsync()
        {
            foreach (var job in _jobs)
            {
                try { await Provider.StopAsync(job); } catch { /* 收尾尽力而为 */ }
            }
            FileEventSink.OnEvent -= OnEvent;
            SyncRuntime.Configure(null, null, null);
            Root.Dispose();
        }
    }

    private static void Write(string path, string content, DateTime? mtimeUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (mtimeUtc.HasValue) File.SetLastWriteTimeUtc(path, mtimeUtc.Value);
    }

    // ========================= 镜像删除的保护 =========================

    [Fact]
    public async Task 来历不明的对端文件不被镜像删除_只告警_源端删除过的照常删除()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "a.txt"), "A", t0);
        h.Peer.PutFile(Path.Combine(h.Dest, "a.txt"), "old", t0.AddHours(-1));
        h.Peer.PutFile(Path.Combine(h.Dest, "备机自己的备份.bak"), "not ours", t0);

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(1, h.Peer.PushCalls);                 // a.txt 推送
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "备机自己的备份.bak")), "来历不明的文件必须保留");
        Assert.DoesNotContain(h.Peer.Log, l => l == "delete");
        var st = h.Provider.GetStatus(job.Id);
        Assert.Contains("来历不明", st.Lag);
        var evt = await h.WaitForEventAsync(m => m.Contains("来历不明"), TimeSpan.FromSeconds(3));
        Assert.Contains("备机自己的备份.bak", evt);

        // 源端删除的是本任务同步过的文件：照常镜像删除
        File.Delete(Path.Combine(h.Src, "a.txt"));
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "a.txt")));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "备机自己的备份.bak")));
    }

    [Fact]
    public async Task 全新配对首轮比对只登记基线不删除_基线里的文件此后正常镜像()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        // 目标端已预置：a.txt 与源一致，stale.txt 源端没有（存量数据）
        Write(Path.Combine(h.Src, "a.txt"), "A", t0);
        Write(Path.Combine(h.Src, "b.txt"), "B", t0);
        h.Peer.PutFile(Path.Combine(h.Dest, "a.txt"), "A", t0);
        h.Peer.PutFile(Path.Combine(h.Dest, "stale.txt"), "old", t0);
        Assert.True(new FingerprintStore(job.Id, h.Src, h.Root.Dir("cfg-probe")).IsFresh); // 前提：台账全新

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 首轮：只登记
        Assert.Equal(1, h.Peer.PushCalls); // 仅 b.txt
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "stale.txt")));

        // 基线登记过的 a.txt：源端删除后次轮被镜像删除；来历不明的 stale.txt 始终不动
        File.Delete(Path.Combine(h.Src, "a.txt"));
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "a.txt")));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "stale.txt")));
    }

    /// <summary>完全镜像清除来历不明的文件，但不是直接删：先移进对端的冲突隔离目录再清除（R3F-03——回切场景下
    /// 来历不明的文件正是原主没来得及推出去的新文件）。来历不明目录之下不动（可能是目录联接），只报告。</summary>
    [Fact]
    public async Task 完全镜像清除来历不明文件_先隔离到冲突目录_来历不明目录只报告不递归删()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "a.txt"), "A", t0);
        h.Peer.PutFile(Path.Combine(h.Dest, "stale.txt"), "old", t0);
        h.Peer.PutDir(Path.Combine(h.Dest, "unknownDir"));
        h.Peer.PutFile(Path.Combine(h.Dest, "unknownDir", "inner.txt"), "x", t0);

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "stale.txt")));

        Assert.Null(await h.Provider.FullMirrorAsync(job, CancellationToken.None));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "stale.txt")));                 // 原位置清除
        // 清除前先隔离：对端冲突目录里留着它最后的那一版
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("old", h.Peer.Text(quarantined));
        Assert.Matches($@"{FileSyncSettings.ConflictDirName}\\\d{{8}}_\d{{6}}\\stale\.txt$", quarantined);
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "unknownDir", "inner.txt")));    // 来历不明目录之下不动（可能是目录联接）
        Assert.Equal(0, h.Peer.DirDeleteCalls);
        var evt = await h.WaitForEventAsync(m => m.Contains("来历不明") && m.Contains("unknownDir"), TimeSpan.FromSeconds(3));
        Assert.Contains("unknownDir", evt);
    }

    [Fact]
    public async Task 两任务目标目录重叠而源不同_后登记的任务不启动并置Error()
    {
        await using var h = new Harness(collectEvents: false);
        var srcA = h.Root.Dir("srcA");
        var srcB = h.Root.Dir("srcB");
        var destA = Path.Combine(h.Root.Path, "destA");
        var jobA = h.Register(FileSyncRegress.Job(srcA, destA, "甲"));
        var jobB = h.Register(FileSyncRegress.Job(srcB, Path.Combine(destA, "sub"), "乙"));
        await h.Provider.StartAsync(jobA, NodeRole.Primary, CancellationToken.None);

        var err = await h.Provider.InitialSyncAsync(jobB, NodeRole.Primary, CancellationToken.None);
        Assert.NotNull(err);
        Assert.Contains("目标目录", err);
        Assert.Equal("Error", h.Provider.GetStatus(jobB.Id).State);
    }

    // ========================= FIL-06 分叉写入不静默丢失 =========================

    [Fact]
    public async Task 对端文件在上次同步后被改过_覆盖前先隔离到冲突目录再写本机版本()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 11, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "data", "report.bin"), "v1", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 同步 v1

        // 原主在任期内改了这个文件、没来得及同步出去（对端这一版比台账里的新）
        h.Peer.PutFile(Path.Combine(h.Dest, "data", "report.bin"), "v2-written-on-old-primary", t0.AddMinutes(5));
        // 本机（新主）也有自己的修改：需要覆盖对端
        Write(Path.Combine(h.Src, "data", "report.bin"), "v3-local", t0.AddMinutes(10));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal("v3-local", h.Peer.Text(Path.Combine(h.Dest, "data", "report.bin"))); // 本机版本到位
        // …\_HotHA_冲突文件\<yyyyMMdd_HHmmss>\data\report.bin
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("v2-written-on-old-primary", h.Peer.Text(quarantined));               // 原主的那一版没有丢
        Assert.Equal(t0.AddMinutes(5), h.Peer.Mtime(quarantined));
        Assert.Matches($@"{FileSyncSettings.ConflictDirName}\\\d{{8}}_\d{{6}}\\data\\report\.bin$", quarantined);
        var evt = await h.WaitForEventAsync(m => m.Contains("report.bin") && m.Contains("隔离"), TimeSpan.FromSeconds(3));
        Assert.NotEqual("", evt);

        // 再比一轮：冲突目录是镜像根下的保留目录，不会被当成多余项、也不会被同步
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.Has(quarantined));
    }

    [Fact]
    public async Task 对端文件没被动过_覆盖是静默的_不产生冲突副本()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "f.bin"), "v1", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Write(Path.Combine(h.Src, "f.bin"), "v2-longer", t0.AddMinutes(1));
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal("v2-longer", h.Peer.Text(Path.Combine(h.Dest, "f.bin")));
        Assert.DoesNotContain(h.Peer.PeerPaths, p => p.Contains(FileSyncSettings.ConflictDirName));
        Assert.Equal(0, h.Peer.ReadCalls);
    }

    [Fact]
    public async Task 源端已删而目标端那一版被改过_删除前同样先隔离()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 13, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "g.bin"), "v1", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        h.Peer.PutFile(Path.Combine(h.Dest, "g.bin"), "edited-on-target", t0.AddMinutes(3)); // 目标端改过
        File.Delete(Path.Combine(h.Src, "g.bin"));                                          // 源端删了

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "g.bin")));
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("edited-on-target", h.Peer.Text(quarantined));
    }

    // ========================= FIL-20 校验 =========================

    [Fact]
    public async Task FIL20_校验报告是双向的_清单不完整时返回未知()
    {
        await using var h = new Harness(collectEvents: false);
        var t0 = new DateTime(2026, 6, 1, 14, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 空目录：登记运行时，不动对端

        Write(Path.Combine(h.Src, "on-primary-only.txt"), "x", t0);
        Write(Path.Combine(h.Src, "changed.txt"), "new", t0.AddMinutes(5));
        h.Peer.PutFile(Path.Combine(h.Dest, "changed.txt"), "old", t0);
        h.Peer.PutFile(Path.Combine(h.Dest, "extra-on-standby.txt"), "e", t0);

        var lines = await h.Provider.GetVerifyDifferencesAsync(job, CancellationToken.None);
        Assert.NotNull(lines);
        Assert.Contains(lines!, l => l == "缺失 on-primary-only.txt");   // 旧校验看不到这一类
        Assert.Contains(lines!, l => l == "多余 extra-on-standby.txt");
        Assert.Contains(lines!, l => l == "待同步 changed.txt");

        // 回切偏差检测仍是单向语义：只有被动侧多余/更新才阻断回切
        var divergent = await h.Provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None);
        Assert.Equal(new[] { "extra-on-standby.txt" }, divergent);

        // 任一侧清单不完整：两种检测都返回未知，不给出「无差异」的假结论
        h.Peer.PutDir(Path.Combine(h.Dest, "sub"));
        h.Peer.PutFile(Path.Combine(h.Dest, "sub", "a.txt"), "a", t0);
        h.Peer.FailListDirs[Path.GetFullPath(Path.Combine(h.Dest, "sub"))] = null;
        Assert.Null(await h.Provider.GetVerifyDifferencesAsync(job, CancellationToken.None));
        Assert.Null(await h.Provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None));
    }

    // ========================= FIL-21 / FIL-22 / FIL-09 收敛 =========================

    [Fact]
    public async Task FIL21_源端目录改成同名文件_对端目录先删再落文件_两轮内收敛()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 15, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Directory.CreateDirectory(Path.Combine(h.Src, "a"));
        Write(Path.Combine(h.Src, "a", "child.txt"), "c", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.HasDir(Path.Combine(h.Dest, "a")));

        Directory.Delete(Path.Combine(h.Src, "a"), true);
        Write(Path.Combine(h.Src, "a"), "now a file", t0.AddMinutes(1));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 旧实现每轮都失败
        Assert.False(h.Peer.HasDir(Path.Combine(h.Dest, "a")));
        Assert.Equal("now a file", h.Peer.Text(Path.Combine(h.Dest, "a")));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "a", "child.txt")));
        Assert.Equal("CaughtUp", h.Provider.GetStatus(job.Id).State);
    }

    [Fact]
    public async Task FIL21_源端文件改成同名目录_对端文件先删再建目录()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 16, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        Write(Path.Combine(h.Src, "b"), "file", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        File.Delete(Path.Combine(h.Src, "b"));
        Write(Path.Combine(h.Src, "b", "inside.txt"), "dir", t0);

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.HasDir(Path.Combine(h.Dest, "b")));
        Assert.Equal("dir", h.Peer.Text(Path.Combine(h.Dest, "b", "inside.txt")));
    }

    [Fact]
    public async Task FIL22_仅大小写不同的重命名_对端跟着改名()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 17, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        var upper = Path.Combine(h.Src, "A.TXT");
        Write(upper, "same", t0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Contains(h.Peer.PeerPaths, p => p.EndsWith("A.TXT", StringComparison.Ordinal));

        var lower = Path.Combine(h.Src, "a.txt");
        File.Move(upper, lower);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Contains(h.Peer.PeerPaths, p => p.EndsWith("a.txt", StringComparison.Ordinal)); // 新大小写
        Assert.DoesNotContain(h.Peer.PeerPaths, p => p.EndsWith("A.TXT", StringComparison.Ordinal));
        Assert.Equal("same", h.Peer.Text(Path.Combine(h.Dest, "a.txt")));
        Assert.Contains(h.Peer.Log, l => l == "delete"); // 先删旧名再落新名
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 收敛后不再反复
        Assert.Equal(2, h.Peer.PushCalls);
    }

    [Fact]
    public async Task FIL09_同一秒内等大小的再次覆写_第二次内容到达对端()
    {
        await using var h = new Harness();
        var t0 = new DateTime(2026, 6, 1, 18, 0, 0, DateTimeKind.Utc);
        var job = h.Job();
        var path = Path.Combine(h.Src, "fixed.rec");
        Write(path, "AAAAAAAAAA", t0.AddMilliseconds(100));
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        Write(path, "BBBBBBBBBB", t0.AddMilliseconds(900)); // 同一墙钟秒、等长
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(2, h.Peer.PushCalls);
        Assert.Equal("BBBBBBBBBB", h.Peer.Text(Path.Combine(h.Dest, "fixed.rec")));
    }

    // ========================= SEC-05 推送/拉取两侧 =========================

    [Fact]
    public async Task SEC05_推送侧_源目录里的目录联接不被推送到对端()
    {
        await using var h = new Harness();
        var job = h.Job();
        var victim = h.Root.Dir("victim");
        Write(Path.Combine(victim, "outside.txt"), "secret");
        Write(Path.Combine(h.Src, "inside.txt"), "ok");
        var link = Path.Combine(h.Src, "link");
        RunCmd($"mklink /J \"{link}\" \"{victim}\"");
        try
        {
            Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.True(h.Peer.Has(Path.Combine(h.Dest, "inside.txt")));
            Assert.False(h.Peer.Has(Path.Combine(h.Dest, "link", "outside.txt")), "联接目标的内容不得被实体化复制到对端");
            var evt = await h.WaitForEventAsync(m => m.Contains("重解析点"), TimeSpan.FromSeconds(3));
            Assert.Contains("link", evt);
        }
        finally
        {
            Directory.Delete(link); // 只摘联接
        }
    }

    [Fact]
    public async Task SEC05_拉取侧_目标目录下的目录联接不被写穿()
    {
        await using var h = new Harness(collectEvents: false);
        var srcRoot = Path.Combine(h.Root.Path, "peer-src"); // 只存在于假对端
        var dest = h.Root.Dir("dest");
        var victim = h.Root.Dir("victim2");
        var job = h.Register(FileSyncRegress.Job(srcRoot, dest));
        h.Peer.PutDir(Path.Combine(srcRoot, "link"));
        h.Peer.PutFile(Path.Combine(srcRoot, "link", "dropped.txt"), "malicious");
        h.Peer.PutFile(Path.Combine(srcRoot, "normal.txt"), "fine");
        RunCmd($"mklink /J \"{Path.Combine(dest, "link")}\" \"{victim}\"");
        try
        {
            await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.False(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None)); // 有一项写不进去：不算追平
            Assert.True(File.Exists(Path.Combine(dest, "normal.txt")));
            Assert.False(File.Exists(Path.Combine(victim, "dropped.txt")), "写入不得穿过目录联接落到同步根之外");
        }
        finally
        {
            await h.Provider.StopAsync(job);
            Directory.Delete(Path.Combine(dest, "link")); // 只摘联接，目标目录保持原样
        }
    }

    // ========================= 特殊文件名与长路径 =========================

    [Fact]
    public async Task 特殊字符文件名_推送一次_不重推_删除可传播()
    {
        await using var h = new Harness(collectEvents: false);
        var job = h.Job();
        var names = new[]
        {
            "100%.txt", "a%20b.txt", "中文 文件名.xlsx", "plus+file.bin", "hash#tag.dat", "amp&ersand.log",
            "报表 2026年 Q1.xlsx", "brack[et].txt", "tilde~x", "dash-dash.txt", "dot.name.v2.txt",
        };
        var paths = names.Select(n => Path.Combine(h.Src, n)).ToList();
        foreach (var p in paths) Write(p, "c-" + Path.GetFileName(p));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(paths.Count, h.Peer.PushCalls);
        foreach (var p in paths) Assert.Equal("c-" + Path.GetFileName(p), h.Peer.Text(Path.Combine(h.Dest, Path.GetFileName(p))));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(paths.Count, h.Peer.PushCalls); // 已一致的不重推

        File.Delete(paths[0]);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "100%.txt")));
    }

    [Fact]
    public async Task 长路径文件_能同步到对端()
    {
        await using var h = new Harness(collectEvents: false);
        var job = h.Job();
        // 逐级建子目录直到超过 MAX_PATH
        var rel = new StringBuilder();
        var full = h.Src;
        while (full.Length < 300)
        {
            rel.Append("level-").Append(rel.Length).Append('-').Append('x', 12).Append('\\');
            full = Path.Combine(h.Src, rel.ToString());
        }
        try
        {
            Write(Path.Combine(h.Src, rel.ToString(), "deep.bin"), "deep");
        }
        catch (PathTooLongException)
        {
            return; // 系统未开启长路径支持时产品同样无法访问这种路径，场景不成立
        }
        Assert.True(full.Length > 260);

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal("deep", h.Peer.Text(Path.Combine(h.Dest, rel.ToString(), "deep.bin")));
    }

    /// <summary>跑一条 cmd 内部命令（建目录联接）并等它结束；命令失败直接让用例失败。
    /// 不设短时限：机器负载高时起一个 cmd.exe 可能明显变慢，到点就走的话后面的断言会落在没建出来的联接上，
    /// 报出的是不相干的错误。120 秒是兜底，正常几毫秒就结束。</summary>
    private static void RunCmd(string args)
    {
        var psi = new ProcessStartInfo("cmd.exe", "/c " + args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        var exited = p.WaitForExit(120_000);
        if (!exited) { try { p.Kill(); p.WaitForExit(5000); } catch { /* 恰好已退出 */ } }
        Assert.True(exited, $"cmd 命令 120 秒内没有结束：{args}");
        Assert.True(p.ExitCode == 0, $"cmd 命令失败（退出码 {p.ExitCode}）：{args}");
    }
}
