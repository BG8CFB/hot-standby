using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.Files;

namespace Ha.Tests;

/// <summary>
/// 文件镜像同步模块测试：内存假 ISyncTransfer（记录全部调用）+ Path.GetTempPath 下临时目录。
/// 覆盖：全量比对差集、Exclusions 过滤、防抖合并、相对路径映射、删除同步、状态机流转、
/// 推送指纹缓存（防周期重推）、Standby 拉取追平（mtime 保留 → 幂等）。
/// </summary>
public sealed class FileSyncTests
{
    // ========================= GlobMatcher / 排除规则 =========================

    [Fact]
    public void GlobMatcher_基础通配_大小写不敏感()
    {
        Assert.True(GlobMatcher.Match("a.tmp", "*.tmp"));
        Assert.True(GlobMatcher.Match("A.TMP", "*.tmp"));
        Assert.True(GlobMatcher.Match("report1.log", "report?.log"));
        Assert.False(GlobMatcher.Match("report12.log", "report?.log"));
        Assert.True(GlobMatcher.Match("readme", "read*"));
        Assert.True(GlobMatcher.Match("data.csv", "data.csv"));
    }

    [Fact]
    public void GlobMatcher_路径模式_分隔符归一化()
    {
        var patterns = GlobMatcher.Split("logs\\*.txt;cache/*");
        Assert.Equal(2, patterns.Length);
        Assert.True(GlobMatcher.IsExcluded("logs\\a.txt", patterns));
        Assert.True(GlobMatcher.IsExcluded("logs/a.txt", patterns));
        Assert.True(GlobMatcher.IsExcluded("cache\\x", patterns));
        Assert.False(GlobMatcher.IsExcluded("logs\\a.dat", patterns));
        Assert.False(GlobMatcher.IsExcluded("other\\a.txt", patterns)); // 无 ** 递归：仅匹配相对路径全串
    }

    // ========================= 相对路径映射 =========================

    [Fact]
    public void ToRemotePath_DestDir缺省_与SourceDir同路径()
    {
        var job = Job(@"D:\AppFiles");
        var cfg = FileSyncSettings.FromJob(job);
        Assert.Equal(@"D:\AppFiles", cfg.DestDir);
        Assert.Equal(@"D:\AppFiles\sub\a.txt".Replace('/', '\\'), cfg.ToRemotePath(@"sub\a.txt"));
    }

    [Fact]
    public void ToRemotePath_显式DestDir_中文路径字面量映射()
    {
        var job = Job(@"D:\业务数据\附件", @"E:\镜像\附件");
        var cfg = FileSyncSettings.FromJob(job);
        Assert.Equal(@"E:\镜像\附件\报销单.pdf", cfg.ToRemotePath(@"报销单.pdf"));
        Assert.Equal(@"E:\镜像\附件\2026年\Q1\报表 v2.xlsx", cfg.ToRemotePath(@"2026年\Q1\报表 v2.xlsx"));
    }

    // ========================= 防抖合并 =========================

    [Fact]
    public void 防抖_同路径多事件_合并为一条()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(50) };
        acc.Record("a.txt", ChangeKind.Upsert);
        acc.Record("a.txt", ChangeKind.Upsert);
        acc.Record("a.txt", ChangeKind.Upsert);
        acc.Record("b.txt", ChangeKind.Upsert);

        var batch = acc.ForceFlush();
        Assert.Equal(2, batch.Count);
        Assert.Equal(1, batch.Count(c => c.RelativePath == "a.txt" && c.Kind == ChangeKind.Upsert));
    }

    [Fact]
    public void 防抖_写后删_收敛为Delete_删后又建_收敛为Upsert()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(50) };
        acc.Record("a.txt", ChangeKind.Upsert);
        acc.Record("a.txt", ChangeKind.Delete);
        acc.Record("b.txt", ChangeKind.Delete);
        acc.Record("b.txt", ChangeKind.Upsert);

        var batch = acc.ForceFlush();
        Assert.Equal(ChangeKind.Delete, batch.Single(c => c.RelativePath == "a.txt").Kind);
        Assert.Equal(ChangeKind.Upsert, batch.Single(c => c.RelativePath == "b.txt").Kind);
    }

    [Fact]
    public void 防抖_静默窗口前不吐批_窗口后整批吐出()
    {
        var acc = new ChangeAccumulator { QuietWindow = TimeSpan.FromMilliseconds(50) };
        acc.Record("a.txt", ChangeKind.Upsert);

        Assert.Empty(acc.ForceFlush == null ? Array.Empty<PendingChange>() : acc.FlushIfQuiet()); // 刚记录未静默
        Assert.Equal(1, acc.PendingCount);

        Thread.Sleep(80); // 超过静默窗口
        var batch = acc.FlushIfQuiet();
        Assert.Single(batch);
        Assert.Empty(acc.FlushIfQuiet()); // 出队即清除，不重复吐出
        Assert.Equal(0, acc.PendingCount);
    }

    // ========================= 全量比对差集（纯逻辑） =========================

    [Fact]
    public void 差集计算_缺失过旧推送_一致跳过_多余删除()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var root = @"C:\Peer\Mirror";

        var local = new List<LocalFileInfo>
        {
            new("same.bin", false, 100, t0),                    // 远端一致 → 跳过
            new("subsecond.bin", false, 100, t0.AddTicks(9_000_000)), // 远端亚秒差 → 截秒相等 → 跳过
            new("changed.bin", false, 999, t0),                 // Size 变 → 推送
            new("fresh.bin", false, 10, t0),                    // 远端缺失 → 推送
            new("d1", true, 0, t0),                             // 远端缺失 → 建目录
        };
        var remote = new List<RemoteFileInfo>
        {
            new($@"{root}\same.bin", false, 100, t0),
            new($@"{root}\subsecond.bin", false, 100, t0.AddTicks(1_000_000)),
            new($@"{root}\changed.bin", false, 100, t0),
            new($@"{root}\orphan.bin", false, 5, t0),           // 本地无 → 删除
        };

        var diff = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: true);

        // 过旧（Size 变）与缺失都要推；一致与亚秒差跳过
        Assert.Equal(new[] { "changed.bin", "fresh.bin" }, diff.PushFiles.Select(f => f.RelativePath).OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "d1" }, diff.Mkdirs);
        Assert.Equal(new[] { "orphan.bin" }, diff.DeleteRelPaths);
    }

    [Fact]
    public void 差集计算_推送指纹命中_mtime不一致也不重推()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var root = @"C:\Peer\Mirror";
        var local = new List<LocalFileInfo> { new("f.bin", false, 10, t0) };
        // 对端 mtime=落盘时刻（≠源 mtime，TransferServer PUT 不保留源时间戳）
        var remote = new List<RemoteFileInfo> { new($@"{root}\f.bin", false, 10, t0.AddHours(3)) };

        var noFp = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: false);
        Assert.Single(noFp.PushFiles); // 无指纹 → 过旧 → 推送

        var fp = new Dictionary<string, (long, DateTime)> { ["f.bin"] = (10, t0) };
        var withFp = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: false, pushedFingerprints: fp);
        Assert.Empty(withFp.PushFiles); // 指纹证明此版本刚推过 → 跳过
    }

    [Fact]
    public void 差集计算_MirrorDeletes关闭_不删对端多余项()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var root = @"C:\Peer\Mirror";
        var local = new List<LocalFileInfo>();
        var remote = new List<RemoteFileInfo> { new($@"{root}\orphan.bin", false, 5, t0) };

        var diff = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: false);
        Assert.Empty(diff.DeleteRelPaths);
    }

    // ========================= End-to-End：真实临时目录 + 内存假对端 =========================

    [Fact]
    public async Task 初始全量同步_推送缺失文件_Exclusions生效_跳过一致文件()
    {
        using var src = new TempDir("init-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot, excl: "*.tmp;*.log");

        File.WriteAllText(Path.Combine(src.Path, "keep.txt"), "内容A");
        File.WriteAllText(Path.Combine(src.Path, "skip.tmp"), "临时");
        Directory.CreateDirectory(Path.Combine(src.Path, "sub"));
        File.WriteAllText(Path.Combine(src.Path, @"sub\文档 v2.pdf"), "内容B-中文");
        // 对端已有 keep.txt（Size+mtime 截秒一致）→ 应跳过
        peer.PutFile(Path.Combine(peerRoot, "keep.txt"), "内容A",
            new FileInfo(Path.Combine(src.Path, "keep.txt")).LastWriteTimeUtc);

        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);

            Assert.Equal(1, peer.PushCalls); // keep.txt 一致跳过；skip.tmp 排除；只推 sub\文档 v2.pdf
            Assert.Contains(peer.Log, l => l.StartsWith("mkdir:") && l.EndsWith("sub", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("文档 v2.pdf", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("skip.tmp", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(peer.Log, l => l.Contains("keep.txt")); // 一致文件零交互

            var st = provider.GetStatus(job.Id);
            Assert.Equal("CaughtUp", st.State);
            Assert.True(st.InitialSyncDone);
            Assert.Null(st.LastError);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 初始全量同步_删除对端多余文件_MirrorDeletes默认开()
    {
        using var src = new TempDir("del-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot);

        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        peer.PutFile(Path.Combine(peerRoot, "orphan.txt"), "多余");
        peer.PutFile(Path.Combine(peerRoot, "a.txt"), "旧A");

        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);
            Assert.Contains(peer.Log, l => l == $"delete:{Path.Combine(peerRoot, "orphan.txt")}");
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("orphan.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 初始全量同步_指纹缓存_第二次比对零重推()
    {
        using var src = new TempDir("fp-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer(); // 模拟 TransferServer：对端 mtime=落盘时刻，不保留源 mtime
        var job = Job(src.Path, peerRoot);
        File.WriteAllText(Path.Combine(src.Path, "f1.bin"), new string('x', 1024));

        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(1, peer.PushCalls);

            // 文件未变：指纹命中 → 不重推（否则 mtime 永不相等会整库重推）
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(1, peer.PushCalls);

            // 文件变化（Size 变）→ 重新推送
            File.AppendAllText(Path.Combine(src.Path, "f1.bin"), "more");
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(2, peer.PushCalls);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= Standby 拉取追平（CatchUp） =========================

    [Fact]
    public async Task Standby追平_从对端拉取_保留mtime_二次追平零重拉_删除本地多余()
    {
        var srcRoot = @"C:\FakePrimary\AppFiles"; // 只存在于假对端字典中（备机磁盘上没有）
        using var dst = new TempDir("pull-dst");
        var peer = new FakeTransfer();
        var t0 = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        peer.PutFile(Path.Combine(srcRoot, "主数据.db"), "DB-BYTES", t0);
        peer.PutDir(Path.Combine(srcRoot, "报表"));
        peer.PutFile(Path.Combine(srcRoot, @"报表\六月.xlsx"), "XLSX", t0.AddHours(1));
        File.WriteAllText(Path.Combine(dst.Path, "本地多余.txt"), "应被镜像删除");

        var job = Job(srcRoot, dst.Path); // SourceDir=对端目录，DestDir=本机目录
        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State); // 被动方直接标记追上

            var ok = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok);
            Assert.Equal(2, peer.ReadCalls); // 两个文件各拉一次
            Assert.True(File.Exists(Path.Combine(dst.Path, "主数据.db")));
            Assert.True(File.Exists(Path.Combine(dst.Path, @"报表\六月.xlsx")));
            Assert.False(File.Exists(Path.Combine(dst.Path, "本地多余.txt"))); // MirrorDeletes 默认开
            // mtime 保留：下次比对幂等的依据
            Assert.Equal(t0, new FileInfo(Path.Combine(dst.Path, "主数据.db")).LastWriteTimeUtc);

            var readsBefore = peer.ReadCalls;
            var ok2 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok2);
            Assert.Equal(readsBefore, peer.ReadCalls); // 全部一致 → 零重拉

            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 扫描不完整防误删（审计缺陷 C11/C12 回归） =========================

    [Fact]
    public async Task Standby追平_对端单层列举失败_不镜像删除本地数据且不误报追平()
    {
        var srcRoot = @"C:\FakePrimary\AppFiles";
        using var dst = new TempDir("pull-scanfail");
        var peer = new FakeTransfer();
        var t0 = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        peer.PutDir(Path.Combine(srcRoot, "子目录A"));
        peer.PutFile(Path.Combine(srcRoot, @"子目录A\重要数据.db"), "DATA", t0);
        peer.PutFile(Path.Combine(srcRoot, "根文件.txt"), "ROOT", t0);
        // 本地已持有该子树数据（此前同步过）+ 一个本地多余文件
        Directory.CreateDirectory(Path.Combine(dst.Path, "子目录A"));
        File.WriteAllText(Path.Combine(dst.Path, @"子目录A\重要数据.db"), "DATA");
        File.WriteAllText(Path.Combine(dst.Path, "本地多余.txt"), "x");

        // 注入：对端「子目录A」层列举失败 → 该层不出现在远端清单（残缺清单）
        peer.FailListDirs.Add(Path.GetFullPath(Path.Combine(srcRoot, "子目录A")));

        var job = Job(srcRoot, dst.Path);
        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var ok = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);

            // 核心断言：残缺清单不得触发镜像删除——本地子树数据必须原地保留，且不误报追平成功
            Assert.False(ok, "扫描不完整时追平必须失败（否则误报成功）");
            Assert.NotEqual("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.True(File.Exists(Path.Combine(dst.Path, @"子目录A\重要数据.db")), "对端列举失败时本地数据被误删——审计缺陷 C11 回归");
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")), "删除阶段应整体跳过（保守），而非基于残缺清单部分执行");
            Assert.True(File.Exists(Path.Combine(dst.Path, "根文件.txt")), "可列举的根层文件仍正常拉取");

            // 恢复后下一周期：正常镜像删除恢复（闸门不阻碍正常路径）
            peer.FailListDirs.Clear();
            var ok2 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok2);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.False(File.Exists(Path.Combine(dst.Path, "本地多余.txt")), "扫描恢复后镜像删除应正常执行");
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 主侧全量比对_对端列举失败_跳过对端镜像删除_恢复后补删()
    {
        using var src = new TempDir("push-scanfail");
        var t0 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "a.txt"), t0);

        var peer = new FakeTransfer();
        peer.PutDir(@"C:\FakePeer\Dest");
        peer.PutFile(@"C:\FakePeer\Dest\a.txt", "A", t0);
        peer.PutFile(@"C:\FakePeer\Dest\对端多余.txt", "STALE", t0); // 对端存在、本地没有 → 正常应被镜像删除
        peer.FailListDirs.Add(Path.GetFullPath(@"C:\FakePeer\Dest")); // 根层列举失败 → 远端清单为空且不完整

        var job = Job(src.Path, @"C:\FakePeer\Dest");
        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err); // 推送本身成功（缺失重推幂等无害），不算失败
            // 核心断言：远端清单残缺时，不得据「对端有而本地无」删除——审计缺陷 C12 回归
            Assert.True(peer.PeerPaths.Any(p => p.EndsWith("对端多余.txt", StringComparison.OrdinalIgnoreCase)),
                "对端列举失败时对端文件被误删——审计缺陷 C12 回归");

            // 恢复后：主侧全量比对（InitialSync 对 Primary 即全量比对推路径）正常执行镜像删除
            peer.FailListDirs.Clear();
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.False(peer.PeerPaths.Any(p => p.EndsWith("对端多余.txt", StringComparison.OrdinalIgnoreCase)),
                "扫描恢复后镜像删除应正常执行");
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 状态机流转 =========================

    [Fact]
    public async Task 状态机_Idle_Error_未就绪_CaughtUp_Demote回Idle()
    {
        using var src = new TempDir("sm-src");
        var job = Job(src.Path);
        var provider = new FileSyncProvider();

        Assert.Equal("Idle", provider.GetStatus(job.Id).State); // 未知 job → Idle

        SyncRuntime.Configure(null, null, null); // 无引擎环境
        var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.Equal("传输通道未就绪", err);
        var st = provider.GetStatus(job.Id);
        Assert.Equal("Error", st.State);
        Assert.Equal("传输通道未就绪", st.LastError);

        var peer = new FakeTransfer();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        var err2 = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.Null(err2);
        Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State); // Error → 修复后回到 CaughtUp
        Assert.True(provider.GetStatus(job.Id).InitialSyncDone);

        var promoteErr = await provider.PromoteAsync(job); // 幂等无副作用
        Assert.Null(promoteErr);

        var demoteErr = await provider.DemoteAsync(job, "10.0.0.2"); // 降级：清 InitialSyncDone、回 Idle
        Assert.Null(demoteErr);
        var stD = provider.GetStatus(job.Id);
        Assert.Equal("Idle", stD.State);
        Assert.False(stD.InitialSyncDone);

        await provider.StopAsync(job);
        Assert.Equal("Idle", provider.GetStatus(job.Id).State);
    }

    [Fact]
    public async Task 状态机_Standby启动即CaughtUp_未知角色InitialSync直接成功()
    {
        using var src = new TempDir("sb-src");
        var job = Job(src.Path);
        var provider = new FileSyncProvider();
        SyncRuntime.Configure(new FakeTransfer(), "10.0.0.1", "node-b");
        try
        {
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Standby, CancellationToken.None)); // 被动方直接成功
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Unknown, CancellationToken.None));
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.True(provider.GetStatus(job.Id).InitialSyncDone);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 校验 =========================

    [Fact]
    public void 校验_缺SourceDir_相对路径_非法数值_主节点目录不存在()
    {
        var p = new FileSyncProvider();

        var noSrc = Job("");
        noSrc.Settings.Remove(FileSyncSettings.KeySourceDir);
        Assert.NotNull(p.ValidateSettings(noSrc, onPrimary: true));

        Assert.NotNull(p.ValidateSettings(Job(@"relative\path"), onPrimary: true)); // 非绝对路径

        var badScan = Job(@"D:\X");
        badScan.Settings[FileSyncSettings.KeyScanIntervalSec] = "abc";
        Assert.NotNull(p.ValidateSettings(badScan, onPrimary: false));

        var badWatcher = Job(@"D:\X");
        badWatcher.Settings[FileSyncSettings.KeyUseWatcher] = "yes";
        Assert.NotNull(p.ValidateSettings(badWatcher, onPrimary: false));

        Assert.NotNull(p.ValidateSettings(Job(@"Q:\肯定不存在_" + Guid.NewGuid().ToString("N")), onPrimary: true)); // 主节点目录必须存在
        Assert.Null(p.ValidateSettings(Job(@"Q:\备机不检查_" + Guid.NewGuid().ToString("N")), onPrimary: false)); // 备机不查 SourceDir 存在性
    }

    // ========================= 端到端：Watcher 增量（真实文件系统） =========================

    [Fact]
    public async Task Watcher增量_防抖合并后推送_新文件变更删除与排除项()
    {
        using var src = new TempDir("watch-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot, excl: "*.tmp");

        var provider = new FileSyncProvider();
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            // 初始全量：空目录 → CaughtUp
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

            // 同一文件 500ms 内写 3 次（防抖应合并为 1 次推送）+ 1 个排除文件 + 1 个新目录文件
            var f = Path.Combine(src.Path, "实时文档.txt");
            for (var i = 0; i < 3; i++)
            {
                File.WriteAllText(f, "第" + i + "版");
                Thread.Sleep(60);
            }
            File.WriteAllText(Path.Combine(src.Path, "垃圾.tmp"), "排除");
            Directory.CreateDirectory(Path.Combine(src.Path, "新建目录"));
            File.WriteAllText(Path.Combine(src.Path, @"新建目录\嵌套.bin"), "BIN");

            // 等静默窗口(3s)+监控循环(500ms tick)+推送完成
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (peer.PeerPaths.Any(k => k.EndsWith("实时文档.txt", StringComparison.OrdinalIgnoreCase)) &&
                    peer.PeerPaths.Any(k => k.EndsWith("嵌套.bin", StringComparison.OrdinalIgnoreCase)))
                    break;
                await Task.Delay(250);
            }
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("实时文档.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("嵌套.bin", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("垃圾.tmp", StringComparison.OrdinalIgnoreCase));
            var pushesFor = peer.Log.Count(l => l.StartsWith("push:") && l.Contains("实时文档.txt"));
            Assert.True(pushesFor <= 2, $"防抖失效：实时文档.txt 被推送 {pushesFor} 次（预期合并为 1~2 次）");

            // 本地删除 → 对端删除同步
            var pushes = peer.PushCalls;
            File.Delete(f);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (peer.Log.Any(l => l.StartsWith("delete:") && l.Contains("实时文档.txt"))) break;
                await Task.Delay(250);
            }
            Assert.Contains(peer.Log, l => l.StartsWith("delete:") && l.Contains("实时文档.txt"));
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("实时文档.txt", StringComparison.OrdinalIgnoreCase));
            _ = pushes;

            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 辅助 =========================

    private static SyncJobDefinition Job(string src, string? dst = null, string? excl = null)
    {
        var j = new SyncJobDefinition { Name = "文件镜像测试" };
        if (!string.IsNullOrWhiteSpace(src)) j.Settings[FileSyncSettings.KeySourceDir] = src;
        if (dst != null) j.Settings[FileSyncSettings.KeyDestDir] = dst;
        if (excl != null) j.Settings[FileSyncSettings.KeyExclusions] = excl;
        return j;
    }

    /// <summary>临时目录（Path.GetTempPath 下，构造即创建），Dispose 时递归删除。</summary>
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }
        public TempDir(string name)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "hotstandby-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path);
        }
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* 测试清理尽力而为 */ }
        }
    }

    /// <summary>
    /// 内存假 ISyncTransfer：字典充当对端文件系统，记录所有调用。
    /// 关键仿真点：PushToPeerAsync 落盘 mtime = 写入时刻（FakeNow，默认 UtcNow），
    /// 与 TransferServer 的临时文件+替换行为一致（不保留源 mtime）。
    /// </summary>
    private sealed class FakeTransfer : ISyncTransfer
    {
        private sealed class Node
        {
            public bool IsDir;
            public byte[] Data = Array.Empty<byte>();
            public DateTime MtimeUtc;
            public long Size => IsDir ? 0 : Data.LongLength;
        }

        private readonly Dictionary<string, Node> _peer = new(StringComparer.OrdinalIgnoreCase);

        public readonly List<string> Log = new();
        public int PushCalls;
        public int ReadCalls;
        public DateTime FakeNow = DateTime.UtcNow;

        /// <summary>命中这些目录（规范化全路径）的 ListOnPeerAsync 抛 IOException——模拟网络抖动/列举失败。</summary>
        public HashSet<string> FailListDirs { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> PeerPaths => _peer.Keys;

        public void PutFile(string path, string content, DateTime? mtimeUtc = null) =>
            _peer[Canon(path)] = new Node { Data = System.Text.Encoding.UTF8.GetBytes(content), MtimeUtc = mtimeUtc ?? FakeNow };
        public void PutDir(string path) => _peer[Canon(path)] = new Node { IsDir = true, MtimeUtc = FakeNow };

        private static string Canon(string p) => System.IO.Path.GetFullPath(p);

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
        {
            ReadCalls++;
            Log.Add($"read:{remotePath}");
            if (!_peer.TryGetValue(Canon(remotePath), out var n) || n.IsDir)
                throw new FileNotFoundException("对端文件不存在", remotePath);
            return Task.FromResult<Stream>(new MemoryStream(n.Data));
        }

        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
        {
            PushCalls++;
            Log.Add($"push:{localPath}->{remotePath}");
            _peer[Canon(remotePath)] = new Node { Data = File.ReadAllBytes(localPath), MtimeUtc = FakeNow };
            return Task.CompletedTask;
        }

        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
        {
            Log.Add($"stat:{remotePath}");
            if (!_peer.TryGetValue(Canon(remotePath), out var n)) return Task.FromResult<RemoteFileInfo?>(null);
            return Task.FromResult<RemoteFileInfo?>(new RemoteFileInfo(Canon(remotePath), n.IsDir, n.Size, n.MtimeUtc));
        }

        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            Log.Add($"list:{remoteDir}");
            var dir = Canon(remoteDir);
            if (FailListDirs.Contains(dir)) throw new IOException("模拟对端列举失败（网络抖动）");
            var items = _peer
                .Where(kv => string.Equals(System.IO.Path.GetDirectoryName(kv.Key), dir, StringComparison.OrdinalIgnoreCase))
                .Select(kv => new RemoteFileInfo(kv.Key, kv.Value.IsDir, kv.Value.Size, kv.Value.MtimeUtc))
                .ToList();
            return Task.FromResult(items);
        }

        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
        {
            Log.Add($"delete:{remotePath}");
            _peer.Remove(Canon(remotePath));
            return Task.CompletedTask;
        }

        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            Log.Add($"mkdir:{remoteDir}");
            _peer[Canon(remoteDir)] = new Node { IsDir = true, MtimeUtc = FakeNow };
            return Task.CompletedTask;
        }
    }
}
