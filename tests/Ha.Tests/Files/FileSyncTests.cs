using System.Collections.Concurrent;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Ha.Sync.Files;

namespace Ha.Tests;

/// <summary>
/// 文件镜像同步模块测试：内存假 ISyncTransfer/IEnhancedSyncTransfer（记录全部调用）+ Path.GetTempPath 下临时目录。
/// 覆盖：全量比对差集、Exclusions 过滤、防抖合并、相对路径映射、删除同步、状态机流转、
/// 推送指纹缓存（防周期重推）、Standby 拉取追平（mtime 保留 → 幂等）、
/// 扫描不完整防误删（审计缺陷 C11/C12 回归，含 ACL 注入的真实本地枚举失败）、
/// 初始全量低峰窗口调度（审计缺陷 C13）、HTTP 增强通道分支（审计缺陷 C14：分块过闸/mtime 保留/
/// 受管根递归删除/内容校验失败自愈/VerifyChecksum 哈希复核——生产 HTTP 端点的协议级验证见 TransferChannelTests）。
/// </summary>
[Collection("EnvSensitive")] // SyncRuntime 是进程级 ambient 静态：本类与 SQL 种子场景等同样 Configure/清空它的类必须串行（实测并行时互相清空 Transfer 造成假失败）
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

    // ========================= 低峰窗口（审计缺陷 C13） =========================

    [Fact]
    public void 低峰窗口_解析与成员判定_跨午夜与非法输入()
    {
        Assert.True(FileSyncSettings.TryParseWindow("22:00-06:00", out var s, out var e));
        Assert.Equal(TimeSpan.FromHours(22), s);
        Assert.Equal(TimeSpan.FromHours(6), e);

        // 跨午夜窗：晚段 + 次日凌晨段都算窗口内；起点含、终点不含
        var night = SettingsWithWindow("22:00-06:00");
        Assert.True(night.HasInitialSyncWindow);
        Assert.True(night.IsInInitialSyncWindow(At(23, 0)));
        Assert.True(night.IsInInitialSyncWindow(At(2, 30)));
        Assert.True(night.IsInInitialSyncWindow(At(22, 0)));
        Assert.False(night.IsInInitialSyncWindow(At(6, 0)));
        Assert.False(night.IsInInitialSyncWindow(At(12, 0)));

        // 当日直窗
        var day = SettingsWithWindow("09:00-17:00");
        Assert.True(day.IsInInitialSyncWindow(At(9, 0)));
        Assert.True(day.IsInInitialSyncWindow(At(16, 59, 59)));
        Assert.False(day.IsInInitialSyncWindow(At(8, 59, 59)));
        Assert.False(day.IsInInitialSyncWindow(At(17, 0)));

        // 非法输入：格式不符 / 非法时刻 / 起止相同（空窗口）/ 空
        Assert.False(FileSyncSettings.TryParseWindow("25:00-06:00", out _, out _));
        Assert.False(FileSyncSettings.TryParseWindow("22:00", out _, out _));
        Assert.False(FileSyncSettings.TryParseWindow("22:00-22:00", out _, out _));
        Assert.False(FileSyncSettings.TryParseWindow("", out _, out _));

        // 未配置窗口：恒在窗口内（立即执行，兼容既有行为）
        var none = SettingsWithWindow(null);
        Assert.False(none.HasInitialSyncWindow);
        Assert.True(none.IsInInitialSyncWindow(DateTime.Now));
    }

    [Fact]
    public void 低峰窗口_窗口外等待时长计算()
    {
        var night = SettingsWithWindow("22:00-06:00");
        Assert.Equal(TimeSpan.Zero, night.DelayUntilWindowStart(At(23, 0)));      // 窗口内
        Assert.Equal(TimeSpan.FromHours(1), night.DelayUntilWindowStart(At(21, 0))); // 窗口前 1 小时
        Assert.Equal(TimeSpan.FromHours(16), night.DelayUntilWindowStart(At(6, 0))); // 窗口结束 → 次日 22:00

        var day = SettingsWithWindow("09:00-17:00");
        Assert.Equal(TimeSpan.FromHours(1), day.DelayUntilWindowStart(At(8, 0)));
        Assert.Equal(TimeSpan.FromHours(16), day.DelayUntilWindowStart(At(17, 0)));  // 已过 end → 次日 09:00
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

        Assert.Empty(acc.FlushIfQuiet()); // 刚记录未静默：不吐批
        Assert.Equal(1, acc.PendingCount);

        Thread.Sleep(80); // 超过静默窗口
        var batch = acc.FlushIfQuiet();
        Assert.Single(batch);
        Assert.Empty(acc.FlushIfQuiet()); // 出队即清除，不重复吐出
        Assert.Equal(0, acc.PendingCount);
    }

    // ========================= 全量比对差集（纯逻辑） =========================

    [Fact]
    public void 差集计算_缺失过旧推送_一致跳过_亚秒差无台账必推有台账跳过_多余删除()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var root = @"C:\Peer\Mirror";

        var local = new List<LocalFileInfo>
        {
            new("same.bin", false, 100, t0),                    // 远端一致 → 跳过
            new("subsecond.bin", false, 100, t0.AddTicks(9_000_000)), // 与远端差 0.8 秒（同一秒内、等大小）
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

        // 无台账：比对的是完整 ticks。同一秒内等大小的再次覆写（定长记录文件、状态文件）就是另一个版本，必须补推——
        // 旧实现截到秒比较会把它当成一致，备机永久停在第一次的内容（FIL-09）
        var noLedger = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: true);
        Assert.Equal(new[] { "changed.bin", "fresh.bin", "subsecond.bin" }, noLedger.PushFiles.Select(f => f.RelativePath).OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "d1" }, noLedger.Mkdirs);
        Assert.Equal(new[] { "orphan.bin" }, noLedger.DeleteRelPaths);

        // 跨文件系统的亚秒精度差（对端 FAT 2 秒 / exFAT 10ms 精度）：台账证明本地这一版已推成功 → 跳过，不重推
        var ledger = new Dictionary<string, (long, DateTime)> { ["subsecond.bin"] = (100, t0.AddTicks(9_000_000)) };
        var withLedger = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: true, pushedFingerprints: ledger);
        Assert.Equal(new[] { "changed.bin", "fresh.bin" }, withLedger.PushFiles.Select(f => f.RelativePath).OrderBy(x => x).ToArray());
        Assert.Equal(new[] { "d1" }, withLedger.Mkdirs);
        Assert.Equal(new[] { "orphan.bin" }, withLedger.DeleteRelPaths);

        // 台账里记的是上一版（同一秒内又覆写了一次）：本地这一版没推过 → 仍要推
        var staleLedger = new Dictionary<string, (long, DateTime)> { ["subsecond.bin"] = (100, t0.AddTicks(5_000_000)) };
        var rewritten = MirrorScanner.ComputeDiff(local, remote, root, mirrorDeletes: true, pushedFingerprints: staleLedger);
        Assert.Equal(new[] { "changed.bin", "fresh.bin", "subsecond.bin" }, rewritten.PushFiles.Select(f => f.RelativePath).OrderBy(x => x).ToArray());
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

        var provider = new FileSyncProvider(src.StateDir);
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
    public async Task 初始全量同步_来历不明文件不删只告警_仅完全镜像清除()
    {
        using var src = new TempDir("del-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot);

        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        // 对端预置：a.txt 的旧版本 + orphan.txt。orphan.txt 目标端有、源端没有、台账里也没有 = 来历不明
        // （可能是备机自己的数据、别的任务放的），MirrorDeletes 默认开也不删（FIL-07）
        peer.PutFile(Path.Combine(peerRoot, "orphan.txt"), "多余");
        peer.PutFile(Path.Combine(peerRoot, "a.txt"), "旧A");

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);
            Assert.Equal(1, peer.PushCalls); // 本任务的数据照常同步：对端的旧版本被本机版本覆盖
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));
            // 来历不明文件：比对不删（旧实现按「对端有而本地无」直接删），只在状态里告警并给出样例
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("orphan.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(peer.Log, l => l.StartsWith("delete:"));
            var st = provider.GetStatus(job.Id);
            Assert.Equal("CaughtUp", st.State);
            Assert.Contains("来历不明", st.Lag);
            Assert.Contains("orphan.txt", st.Lag);

            // 源端删除的是本任务同步过的文件：镜像删除照常执行，来历不明的仍然不动
            File.Delete(Path.Combine(src.Path, "a.txt"));
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(peer.Log, l => l == $"delete:{Path.Combine(peerRoot, "a.txt")}");
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(peer.PeerPaths, k => k.EndsWith("orphan.txt", StringComparison.OrdinalIgnoreCase));

            // 用户明确发起的完全镜像才清除外来文件：不是直接删——先搬进对端的冲突隔离目录再清除
            //（R3F-03：来历不明文件可能是原主故障前没来得及推出去的新文件），结果文案里列出
            Assert.Null(await provider.FullMirrorAsync(job, CancellationToken.None));
            Assert.Contains(peer.Log, l => l == $"delete:{Path.Combine(peerRoot, "orphan.txt")}");
            Assert.DoesNotContain(peer.PeerPaths, k => k.Equals(Path.Combine(peerRoot, "orphan.txt"), StringComparison.OrdinalIgnoreCase));
            var quarantined = peer.PeerPaths.Single(k => k.EndsWith("orphan.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(FileSyncSettings.ConflictDirName, quarantined);
            using (var qs = await peer.OpenReadFromPeerAsync(quarantined, CancellationToken.None))
            using (var ms = new System.IO.MemoryStream())
            {
                await qs.CopyToAsync(ms);
                Assert.Equal("多余", System.Text.Encoding.UTF8.GetString(ms.ToArray())); // 清除前的那一版留在冲突目录里
            }
            var st2 = provider.GetStatus(job.Id);
            Assert.Equal("CaughtUp", st2.State);
            Assert.DoesNotContain("来历不明", st2.Lag);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= HTTP 增强通道分支（审计缺陷 C14） =========================
    // FakeTransfer 实现 IEnhancedSyncTransfer（仿真 TransferServer/TransferClient 的增强语义），
    // 让 Provider 的分块流式推送、受管根递归删除、SHA256 复核分支在单测中真实走到。

    [Fact]
    public async Task 增强通道推送_分块过闸保留源mtime_外部改写mtime指纹兜底不重推()
    {
        using var src = new TempDir("fp2-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot);
        var localPath = Path.Combine(src.Path, "f1.bin");
        File.WriteAllText(localPath, new string('x', 1024));

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(1, peer.PushCalls);
            Assert.Equal(1, peer.StreamPushCalls); // 走的是增强分块流式分支（C14），而非基础整文件路径
            Assert.Equal(new long[] { 1024 }, peer.GateChunks); // 1MB 块 → 文件小于块：单块整文件过闸

            // 增强通道 PUT 保留源 mtime（对齐 X-HotHA-MTime）→ 对端 mtime 与本地一致
            var stat = await peer.StatOnPeerAsync(Path.Combine(peerRoot, "f1.bin"), CancellationToken.None);
            Assert.NotNull(stat);
            Assert.Equal(File.GetLastWriteTimeUtc(localPath), stat!.LastWriteTimeUtc);

            // 未变更 → 第二次比对零重推（mtime 保留 → 天然幂等）
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(1, peer.PushCalls);

            // 对端 mtime 被外部工具改写（同内容同大小）：指纹兜底 → 仍不重推
            peer.PutFile(Path.Combine(peerRoot, "f1.bin"), new string('x', 1024),
                File.GetLastWriteTimeUtc(localPath).AddHours(3));
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(1, peer.PushCalls);

            // 内容变化（Size 变）→ 重新推送
            File.AppendAllText(localPath, "more");
            await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(2, peer.PushCalls);
            Assert.Equal(2, peer.StreamPushCalls);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 增强通道目录删除传播_受管根递归删除对端子树()
    {
        using var src = new TempDir("dirdel-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var job = Job(src.Path, peerRoot);

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            Directory.CreateDirectory(Path.Combine(src.Path, "要删的目录"));
            File.WriteAllText(Path.Combine(src.Path, @"要删的目录\里面.txt"), "X");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(peer.PeerPaths, p => p.EndsWith(@"要删的目录\里面.txt", StringComparison.OrdinalIgnoreCase));

            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            Directory.Delete(Path.Combine(src.Path, "要删的目录"), recursive: true);

            // Watcher 删除事件 → 防抖批处理 → 传播删除（对端目录形态走增强通道递归删）；
            // 状态同时收敛到 CaughtUp 再断言（避免批处理中间态的竞态）
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline &&
                   (peer.DirDeleteCalls == 0 ||
                    peer.PeerPaths.Any(p => p.Contains("要删的目录")) ||
                    provider.GetStatus(job.Id).State != "CaughtUp"))
            {
                await Task.Delay(250);
            }
            Assert.True(peer.DirDeleteCalls >= 1, "目录删除必须走增强通道受管根递归删除（审计缺陷 C14）");
            Assert.Contains(peer.Log, l => l.StartsWith("deldir:") && l.Contains("要删的目录") && l.Contains(peerRoot));
            Assert.False(peer.PeerPaths.Any(p => p.Contains("要删的目录")), "对端整个子树应被移除");
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 增强通道内容校验失败_报错且不落盘_下一轮自愈重推()
    {
        using var src = new TempDir("ckfail-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer { FailNextChecksum = true };
        var job = Job(src.Path, peerRoot);
        File.WriteAllText(Path.Combine(src.Path, "f.bin"), "DATA");

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.NotNull(err); // 对端 400 必须计为同步失败，不得静默吞掉
            Assert.Contains("SHA256", err);
            Assert.Contains("f.bin", err);
            var st = provider.GetStatus(job.Id);
            Assert.Equal("Error", st.State);
            // 服务端语义：校验失败删半成品——对端不持有该文件
            Assert.Null(await peer.StatOnPeerAsync(Path.Combine(peerRoot, "f.bin"), CancellationToken.None));

            peer.FailNextChecksum = false;
            var err2 = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err2);
            Assert.Contains(peer.PeerPaths, p => p.EndsWith("f.bin", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task VerifyChecksum开启_元数据一致内容被篡改_增强哈希复核后重推()
    {
        using var src = new TempDir("vch-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        var t0 = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(src.Path, "same.bin"), "AAAA"); // 4B
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "same.bin"), t0);
        // 对端同大小同 mtime、内容不同（位腐烂/绕过通道改动的场景）——差集会漏判，靠哈希复核兜住
        peer.PutFile(Path.Combine(peerRoot, "same.bin"), "BBBB", t0);

        var job = Job(src.Path, peerRoot);
        job.Settings[FileSyncSettings.KeyVerifyChecksum] = "true";
        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);
            Assert.True(peer.HashCalls >= 1, "VerifyChecksum 必须经增强通道查询对端 SHA256");
            Assert.Equal(1, peer.PushCalls);

            using var rs = await peer.OpenReadFromPeerAsync(Path.Combine(peerRoot, "same.bin"), CancellationToken.None);
            using var ms = new MemoryStream();
            await rs.CopyToAsync(ms);
            Assert.Equal("AAAA", System.Text.Encoding.UTF8.GetString(ms.ToArray())); // 已被本地版本覆盖
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= Standby 拉取追平（CatchUp） =========================

    [Fact]
    public async Task Standby追平_首次对账如实报落后_拉取后追平并保留mtime_二次追平零重拉_只删本任务接收过的本地多余文件()
    {
        var srcRoot = @"C:\FakePrimary\AppFiles"; // 只存在于假对端字典中（备机磁盘上没有）
        using var dst = new TempDir("pull-dst");
        var peer = new FakeTransfer();
        var t0 = new DateTime(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        peer.PutFile(Path.Combine(srcRoot, "主数据.db"), "DB-BYTES", t0);
        peer.PutDir(Path.Combine(srcRoot, "报表"));
        peer.PutFile(Path.Combine(srcRoot, @"报表\六月.xlsx"), "XLSX", t0.AddHours(1));
        // 备机自己的数据：不是本任务接收来的（台账里没有）= 来历不明，镜像删除不碰它（FIL-07）
        File.WriteAllText(Path.Combine(dst.Path, "本地多余.txt"), "备机自己的数据");

        var job = Job(srcRoot, dst.Path); // SourceDir=对端目录，DestDir=本机目录
        var provider = new FileSyncProvider(dst.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            // 备节点不再「启动即已追平」：首次对账之前不宣称追平（FIL-08）
            var st0 = provider.GetStatus(job.Id);
            Assert.Equal("Syncing", st0.State);
            Assert.False(st0.InitialSyncDone);
            // 首次对账如实报告落后：主端有 2 个文件本机还没有。对账是异步的，轮询等待而非固定 sleep
            Assert.True(await FileSyncRegress.UntilAsync(() => provider.GetStatus(job.Id).Lag.Contains("落后 2 项"), TimeSpan.FromSeconds(10)),
                "首次对账应报告落后 2 项，实际：" + provider.GetStatus(job.Id).State + " / " + provider.GetStatus(job.Id).Lag + " / " + provider.GetStatus(job.Id).LastError);
            Assert.Equal("Syncing", provider.GetStatus(job.Id).State);

            var ok = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok);
            Assert.Equal(2, peer.ReadCalls); // 两个文件各拉一次（对账只比清单，不拉取）
            Assert.True(File.Exists(Path.Combine(dst.Path, "主数据.db")));
            Assert.True(File.Exists(Path.Combine(dst.Path, @"报表\六月.xlsx")));
            // 来历不明的本地文件保留并告警（旧实现在这里按「本地有而对端无」把它删了）
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")), "不是本任务接收来的文件不得被镜像删除");
            Assert.Contains("来历不明", provider.GetStatus(job.Id).Lag);
            Assert.Contains("本地多余.txt", provider.GetStatus(job.Id).Lag);
            // mtime 保留：下次比对幂等的依据
            Assert.Equal(t0, new FileInfo(Path.Combine(dst.Path, "主数据.db")).LastWriteTimeUtc);
            Assert.Equal(t0.AddHours(1), new FileInfo(Path.Combine(dst.Path, @"报表\六月.xlsx")).LastWriteTimeUtc);

            var readsBefore = peer.ReadCalls;
            var ok2 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok2);
            Assert.Equal(readsBefore, peer.ReadCalls); // 全部一致 → 零重拉

            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")));

            // 主端删除了本任务接收过的文件：备拉比对照常镜像删除本地副本（台账有记录、没被动过），来历不明的仍然不动
            peer.RemoveFile(Path.Combine(srcRoot, @"报表\六月.xlsx"));
            var ok3 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok3);
            Assert.False(File.Exists(Path.Combine(dst.Path, @"报表\六月.xlsx")), "本任务接收过的文件在主端删除后，本地副本应被镜像删除");
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")));
            Assert.Equal(readsBefore, peer.ReadCalls); // 只删不拉
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 扫描不完整防误删（审计缺陷 C11/C12 回归） =========================

    [Fact]
    public async Task Standby追平_对端单层列举失败_不镜像删除本地数据且不误报追平_恢复后来历不明文件仍保留()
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
        var provider = new FileSyncProvider(dst.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var ok = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);

            // 核心断言：残缺清单不得触发镜像删除——本地子树数据必须原地保留，且不误报追平成功
            Assert.False(ok, "扫描不完整时追平必须失败（否则误报成功）");
            var st1 = provider.GetStatus(job.Id);
            Assert.NotEqual("CaughtUp", st1.State);
            Assert.Contains("不完整", st1.LastError);
            Assert.True(File.Exists(Path.Combine(dst.Path, @"子目录A\重要数据.db")), "对端列举失败时本地数据被误删——审计缺陷 C11 回归");
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")), "删除阶段应整体跳过（保守），而非基于残缺清单部分执行");
            Assert.True(File.Exists(Path.Combine(dst.Path, "根文件.txt")), "可列举的根层文件仍正常拉取");

            // 恢复后：追平成功，本地副本与主端一致。「本地多余.txt」不是本任务接收来的（来历不明），
            // 扫描恢复后也不删——旧实现在这里把它当成镜像删除对象（FIL-07）
            peer.FailListDirs.Clear();
            var ok2 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok2);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.Equal(t0, new FileInfo(Path.Combine(dst.Path, "根文件.txt")).LastWriteTimeUtc);
            Assert.Equal(t0, new FileInfo(Path.Combine(dst.Path, @"子目录A\重要数据.db")).LastWriteTimeUtc);
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")), "来历不明的文件在扫描恢复后也不得被镜像删除");

            // 本任务接收过的文件在主端删除：恢复后的镜像删除照常执行（闸门不阻碍正常路径）
            peer.RemoveFile(Path.Combine(srcRoot, "根文件.txt"));
            var ok3 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok3);
            Assert.False(File.Exists(Path.Combine(dst.Path, "根文件.txt")), "本任务接收过的文件在主端删除后，本地副本应被镜像删除");
            Assert.True(File.Exists(Path.Combine(dst.Path, "本地多余.txt")));
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task Standby追平_对端列举失败_MirrorDeletes关闭_仍不误报追平成功()
    {
        // C11 收紧项：对端清单残缺意味着拉取结果本身不完整——即使关闭镜像删除（无删除风险），
        // 也不得宣称追平成功放行接管，否则接管后就是缺数据的服务
        var srcRoot = @"C:\FakePrimary\AppFiles";
        using var dst = new TempDir("pull-nomirror");
        var peer = new FakeTransfer();
        var t0 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        peer.PutFile(Path.Combine(srcRoot, "根文件.txt"), "ROOT", t0);
        peer.FailListDirs.Add(Path.GetFullPath(srcRoot)); // 根层列举失败 → 远端清单为空且不完整

        var job = Job(srcRoot, dst.Path);
        job.Settings[FileSyncSettings.KeyMirrorDeletes] = "false";
        var provider = new FileSyncProvider(dst.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var ok = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.False(ok, "对端清单残缺时即使关闭镜像删除也不得宣称追平——审计缺陷 C11");
            Assert.NotEqual("CaughtUp", provider.GetStatus(job.Id).State);
            Assert.False(File.Exists(Path.Combine(dst.Path, "根文件.txt")), "根层列举失败时无从拉取");

            // 恢复后正常追平（闸门不阻碍正常路径）
            peer.FailListDirs.Clear();
            var ok2 = await provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(ok2);
            Assert.True(File.Exists(Path.Combine(dst.Path, "根文件.txt")));
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 主侧全量比对_对端根目录列举失败立即中止不推送_恢复后只删本任务同步过的文件()
    {
        using var src = new TempDir("push-scanfail");
        var t0 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "a.txt"), t0);

        var peer = new FakeTransfer();
        var dest = @"C:\FakePeer\Dest";
        peer.PutDir(dest);
        peer.PutFile(Path.Combine(dest, "a.txt"), "A", t0);
        // 对端有、本地没有、台账里也没有 = 来历不明；根层列举失败时更不能据残缺清单动它（审计缺陷 C12）
        peer.PutFile(Path.Combine(dest, "对端多余.txt"), "STALE", t0);
        peer.FailListDirs.Add(Path.GetFullPath(dest)); // 根层列举失败：对端不可达/目录不可读

        var job = Job(src.Path, dest);
        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            // 根目录都列不出来：本轮立即中止并如实报错。旧实现把整棵本地树当成缺失去补推，
            // 对端断电时每个请求都要等 TCP 连接超时（FIL-03）
            Assert.NotNull(err);
            Assert.Contains("无法列举", err);
            Assert.Equal(0, peer.PushCalls); // a.txt 明明在对端：没有被当成缺失重推
            Assert.DoesNotContain(peer.Log, l => l.StartsWith("push:") || l.StartsWith("mkdir:") || l.StartsWith("delete:"));
            var st = provider.GetStatus(job.Id);
            Assert.Equal("Error", st.State);
            Assert.Contains("自动重试", st.LastError);
            Assert.False(NodeStateStore.GetInitialSyncDone(job.Id)); // 这一轮没执行完：不得落「初始同步已完成」
            // 核心断言：对端文件一个没动（审计缺陷 C12）
            Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")), "对端列举失败时对端文件被误删——审计缺陷 C12 回归");
            Assert.True(peer.Has(Path.Combine(dest, "a.txt")));

            // 恢复后：比对正常完成，已一致的文件不重推。「对端多余.txt」来历不明，恢复后也不删，只告警
            // （旧实现在这里按「对端有而本地无」把它删了——FIL-07）
            peer.FailListDirs.Clear();
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(0, peer.PushCalls);
            Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")), "来历不明的文件不得被镜像删除");
            Assert.Contains("来历不明", provider.GetStatus(job.Id).Lag);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);

            // 本任务同步过的文件在源端删除：恢复后的镜像删除照常执行（闸门不阻碍正常路径）
            File.Delete(Path.Combine(src.Path, "a.txt"));
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(peer.Log, l => l == $"delete:{Path.Combine(dest, "a.txt")}");
            Assert.False(peer.Has(Path.Combine(dest, "a.txt")));
            Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")));
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 主侧全量比对_本地子目录枚举失败_暂停镜像删除并告警_恢复后只删本任务同步过的文件()
    {
        // C12 的本地侧场景：真实权限注入（拒当前用户列举子目录）制造 ScanLocal 部分失败，
        // 而非仅靠对端列举失败旁证。只拒 ListDirectory/ReadData：目录自身属性仍可读（父层枚举不中断），
        // 子层 EnumerateFileSystemInfos 必须 UnauthorizedAccessException
        using var src = new TempDir("localacl-src");
        var t0 = new DateTime(2026, 6, 1, 9, 30, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "a.txt"), t0);
        File.WriteAllText(Path.Combine(src.Path, "根新增.txt"), "NEW"); // 本地新增 → 推送方向不受影响
        var sub = Path.Combine(src.Path, "受保护子目录");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "机密数据.db"), "DATA");
        File.SetLastWriteTimeUtc(Path.Combine(sub, "机密数据.db"), t0);

        var peer = new FakeTransfer();
        var dest = @"C:\FakePeer\Dest";
        peer.PutDir(dest);
        peer.PutFile(Path.Combine(dest, "a.txt"), "A", t0);
        peer.PutDir(Path.Combine(dest, "受保护子目录"));
        peer.PutFile(Path.Combine(dest, @"受保护子目录\机密数据.db"), "DATA", t0);
        // 对端有、本地没有、台账里也没有 = 来历不明（FIL-07：周期比对不删，只告警）
        peer.PutFile(Path.Combine(dest, "对端多余.txt"), "STALE", t0);

        var job = Job(src.Path, dest);
        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        var subDi = new DirectoryInfo(sub);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().Name,
            FileSystemRights.ListDirectory | FileSystemRights.ReadData, AccessControlType.Deny);
        try
        {
            var acl = subDi.GetAccessControl();
            acl.AddAccessRule(deny);
            subDi.SetAccessControl(acl);
            try
            {
                // 前置断言：注入必须真实生效（否则本测试失去意义，宁可失败不可空转）
                Assert.ThrowsAny<UnauthorizedAccessException>(() => subDi.EnumerateFileSystemInfos().ToList());

                var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
                Assert.Null(err); // 推送本身成功（幂等无害），只有删除被暂停

                // 核心断言（审计缺陷 C12）：本地扫描不完整 → 不得据「本地没有」删除对端整棵子树
                Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")),
                    "本地扫描不完整时对端文件被误删——审计缺陷 C12 回归");
                Assert.True(peer.Has(Path.Combine(dest, @"受保护子目录\机密数据.db")),
                    "本地不可见的子树也不得被当作对端多余项删除");
                Assert.True(peer.Has(Path.Combine(dest, "根新增.txt"))); // 推送不受影响
                Assert.DoesNotContain(peer.Log, l => l.StartsWith("delete:"));
                var st = provider.GetStatus(job.Id);
                Assert.Equal("CaughtUp", st.State);
                Assert.Contains("已暂停删除传播", st.Lag); // 告警必须落在最终状态里（持久可见，非中间态闪现）
            }
            finally
            {
                // 先撤 ACL 再让 TempDir 递归删除（Deny 会阻止删除子目录）
                var acl2 = subDi.GetAccessControl();
                acl2.RemoveAccessRule(deny);
                subDi.SetAccessControl(acl2);
            }

            // 权限恢复后：比对完整执行，删除传播不再暂停。「对端多余.txt」来历不明，不删只告警
            // （旧实现在这里按「对端有而本地无」把它删了——FIL-07）；两侧一致的子树不受影响
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")), "来历不明的文件不得被镜像删除");
            Assert.Contains("来历不明", provider.GetStatus(job.Id).Lag);
            Assert.DoesNotContain("已暂停删除传播", provider.GetStatus(job.Id).Lag);
            Assert.True(peer.Has(Path.Combine(dest, @"受保护子目录\机密数据.db")));

            // 本任务同步过的文件在源端删除：恢复后的镜像删除正常执行（闸门不阻碍正常路径）
            File.Delete(Path.Combine(src.Path, "根新增.txt"));
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(peer.Log, l => l == $"delete:{Path.Combine(dest, "根新增.txt")}");
            Assert.False(peer.Has(Path.Combine(dest, "根新增.txt")));
            Assert.True(peer.Has(Path.Combine(dest, "对端多余.txt")));
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    // ========================= 初始全量低峰窗口（审计缺陷 C13） =========================

    [Fact]
    public async Task 初始全量同步_低峰窗口外立即返回已排期_窗口开启后自动执行()
    {
        using var src = new TempDir("win-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-fakepeer-" + Guid.NewGuid().ToString("N")[..8]);
        var peer = new FakeTransfer();
        File.WriteAllText(Path.Combine(src.Path, "f.txt"), "低峰窗口内容");

        // 窗口 2.5 秒后开启、持续 10 分钟（含秒级格式——覆盖 HH:mm:ss 解析分支；
        // 格式化向下取整只会让窗口略早开，不会取反方向）
        var start = DateTime.Now.AddSeconds(2.5);
        var end = start.AddMinutes(10);
        var job = Job(src.Path, peerRoot);
        job.Settings[FileSyncSettings.KeyInitialSyncWindow] =
            start.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "-" +
            end.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(peer, "10.0.0.2", "node-a");
        try
        {
            // 窗口外：不阻塞调用方（旧实现在调用线程上一直等到窗口开启，引擎主循环随之冻结——FIL-02）。
            // 立即返回「已排期」的说明而不是冒充成功，也不落「初始同步已完成」标记
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            sw.Stop();
            Assert.NotNull(err);
            Assert.Contains("尚未执行", err);
            Assert.Contains("低峰窗口", err);
            Assert.True(sw.ElapsedMilliseconds < 1500, $"窗口外不应阻塞调用方（实际 {sw.ElapsedMilliseconds}ms）");
            Assert.Equal(0, peer.PushCalls); // 窗口外零推送
            var st0 = provider.GetStatus(job.Id);
            Assert.Equal("Syncing", st0.State);
            Assert.Contains("业务低峰窗口", st0.Lag); // 状态如实显示「等待业务低峰窗口」而非立即开始同步
            Assert.False(NodeStateStore.GetInitialSyncDone(job.Id));

            // 窗口开启后：运行时自动执行初始全量并落盘标记。执行是异步的，轮询等待（上限 20 秒）而非固定 sleep
            Assert.True(await FileSyncRegress.UntilAsync(
                    () => peer.Has(Path.Combine(peerRoot, "f.txt")) && NodeStateStore.GetInitialSyncDone(job.Id),
                    TimeSpan.FromSeconds(20)),
                "窗口开启后应自动执行初始全量：推送次数 " + peer.PushCalls + "，状态 " + provider.GetStatus(job.Id).State + " / " + provider.GetStatus(job.Id).Lag);
            Assert.Equal(1, peer.PushCalls);
            Assert.Equal("CaughtUp", provider.GetStatus(job.Id).State);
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
        var provider = new FileSyncProvider(src.StateDir);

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
    public async Task 状态机_Standby启动为Syncing_首次对账后才CaughtUp_未知角色InitialSync直接成功()
    {
        using var src = new TempDir("sb-src");
        var job = Job(src.Path);
        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(new FakeTransfer(), "10.0.0.1", "node-b");
        try
        {
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Standby, CancellationToken.None)); // 被动方直接成功
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Unknown, CancellationToken.None));
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            // 备节点不再「启动即已追平」：首次对账之前是 Syncing，不冒充追平（FIL-08）
            var st0 = provider.GetStatus(job.Id);
            Assert.Equal("Syncing", st0.State);
            Assert.False(st0.InitialSyncDone);
            Assert.Contains("等待首次对账", st0.Lag);
            // 空目录对账一致之后才 CaughtUp。对账是异步的：轮询等待（上限 10 秒）而非固定 sleep
            Assert.True(await FileSyncRegress.UntilAsync(() => provider.GetStatus(job.Id).State == "CaughtUp", TimeSpan.FromSeconds(10)),
                "首次对账后应追平，实际：" + provider.GetStatus(job.Id).State + " / " + provider.GetStatus(job.Id).Lag + " / " + provider.GetStatus(job.Id).LastError);
            var st1 = provider.GetStatus(job.Id);
            Assert.True(st1.InitialSyncDone);
            Assert.Contains("与主端一致", st1.Lag);
            Assert.True(st1.LagSeconds is null or 0);
            Assert.DoesNotContain("告警阈值", st1.Lag); // 被动方的延迟不再按启动时间累加出假告警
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
        using var tmp = new TempDir("validate");
        var p = new FileSyncProvider(tmp.StateDir);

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

        var badWindow = Job(@"D:\X");
        badWindow.Settings[FileSyncSettings.KeyInitialSyncWindow] = "22:00-25:00"; // 非法时刻
        Assert.NotNull(p.ValidateSettings(badWindow, onPrimary: false));

        var sameWindow = Job(@"D:\X");
        sameWindow.Settings[FileSyncSettings.KeyInitialSyncWindowAlias] = "22:00-22:00"; // camelCase 别名 + 空窗口
        Assert.NotNull(p.ValidateSettings(sameWindow, onPrimary: false));

        var goodWindow = Job(@"D:\X");
        goodWindow.Settings[FileSyncSettings.KeyInitialSyncWindow] = "22:00-06:00";
        Assert.Null(p.ValidateSettings(goodWindow, onPrimary: false)); // 合法窗口（备机不查目录存在性）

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

        var provider = new FileSyncProvider(src.StateDir);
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
            // 防抖铁律：3 次写入在折叠窗口内必须合并——恰好 1 次推送（此前放宽到 ≤2 掩盖过回归，收紧回原阈值）
            Assert.True(pushesFor == 1, $"防抖失效：实时文档.txt 被推送 {pushesFor} 次（预期合并为恰好 1 次）");

            // 本地删除 → 对端删除同步
            File.Delete(f);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (peer.Log.Any(l => l.StartsWith("delete:") && l.Contains("实时文档.txt"))) break;
                await Task.Delay(250);
            }
            Assert.Contains(peer.Log, l => l.StartsWith("delete:") && l.Contains("实时文档.txt"));
            Assert.DoesNotContain(peer.PeerPaths, k => k.EndsWith("实时文档.txt", StringComparison.OrdinalIgnoreCase));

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

    /// <summary>构造带（或不带）低峰窗口的配置。</summary>
    private static FileSyncSettings SettingsWithWindow(string? window)
    {
        var job = Job(@"D:\AppFiles");
        if (window is not null) job.Settings[FileSyncSettings.KeyInitialSyncWindow] = window;
        return FileSyncSettings.FromJob(job);
    }

    /// <summary>窗口判定用的本地时刻构造器（日期任意，仅时分秒参与判定）。</summary>
    private static DateTime At(int hour, int minute, int second = 0) =>
        new(2026, 6, 1, hour, minute, second);

    /// <summary>临时目录（Path.GetTempPath 下，构造即创建），Dispose 时递归删除。
    /// StateDir 是与它同级的独立状态目录：FileSyncProvider 的指纹（filesync\）与校验日志（logs\）以它为基目录。
    /// 不传则 Provider 落到进程级默认配置目录；也不能放进被同步的目录本身，否则状态文件会被当成业务文件扫描推送。</summary>
    private sealed class TempDir : IDisposable
    {
        public string Path { get; }
        /// <summary>Provider 状态目录（首次写入时由 Provider 自建），Dispose 时一并删除。</summary>
        public string StateDir { get; }
        public TempDir(string name)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "hotstandby-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            StateDir = Path + "-state";
            Directory.CreateDirectory(Path);
        }
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* 测试清理尽力而为 */ }
            try { Directory.Delete(StateDir, recursive: true); } catch { /* 状态目录尚未建或被占用，同样忽略 */ }
        }
    }

    /// <summary>
    /// 内存假 ISyncTransfer：字典充当对端文件系统，记录所有调用。
    /// 同时实现 IEnhancedSyncTransfer（审计缺陷 C14：让 Provider 的 HTTP 增强分支在单测中真实走到）：
    ///  - PushStreamToPeerAsync：分块过闸（仿真 ChunkGatedStream 的块语义）+ 保留源 mtime（对齐
    ///    TransferServer PUT X-HotHA-MTime 行为）；FailNextChecksum=true 模拟服务端内容校验失败
    ///    （400：删半成品、不落盘、客户端收异常）；
    ///  - DeleteDirOnPeerAsync：仿真服务端受管根闸门（目标严格位于申报根内且非卷根才递归删）；
    ///  - GetPeerSha256Async：按节点字节计算 SHA256（verifyChecksum 复核路径）。
    /// 基础 PushToPeerAsync 保留旧语义（落盘 mtime=FakeNow）供非增强调用方对照。
    /// </summary>
    private sealed class FakeTransfer : ISyncTransfer, IEnhancedSyncTransfer
    {
        private sealed class Node
        {
            public bool IsDir;
            public byte[] Data = Array.Empty<byte>();
            public DateTime MtimeUtc;
            public long Size => IsDir ? 0 : Data.LongLength;
        }

        // 并发字典：Provider 的监控 / 泵线程在推，测试线程同时在读（普通 Dictionary 被改着枚举会抛「集合已修改」）
        private readonly ConcurrentDictionary<string, Node> _peer = new(StringComparer.OrdinalIgnoreCase);

        public readonly List<string> Log = new();
        /// <summary>全部推送（基础+增强通道）合计次数。</summary>
        public int PushCalls;
        /// <summary>其中经增强通道分块流式推送的次数（证明增强分支被走到）。</summary>
        public int StreamPushCalls;
        /// <summary>增强通道受管根递归删除次数。</summary>
        public int DirDeleteCalls;
        /// <summary>对端 SHA256 查询次数。</summary>
        public int HashCalls;
        /// <summary>每次过闸的块大小序列（分块限速边界断言用）。</summary>
        public readonly List<long> GateChunks = new();
        /// <summary>置 true 后下一次增强推送模拟内容校验失败（对端 400：删半成品、不落盘）。</summary>
        public bool FailNextChecksum;
        public int ReadCalls;
        public DateTime FakeNow = DateTime.UtcNow;

        /// <summary>命中这些目录（规范化全路径）的 ListOnPeerAsync 抛 IOException——模拟网络抖动/列举失败。</summary>
        public HashSet<string> FailListDirs { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>对端当前的全部路径（快照，可在 Provider 仍在推送时安全枚举）。</summary>
        public IEnumerable<string> PeerPaths => _peer.Keys;

        public void PutFile(string path, string content, DateTime? mtimeUtc = null) =>
            _peer[Canon(path)] = new Node { Data = System.Text.Encoding.UTF8.GetBytes(content), MtimeUtc = mtimeUtc ?? FakeNow };
        public void PutDir(string path) => _peer[Canon(path)] = new Node { IsDir = true, MtimeUtc = FakeNow };
        public bool Has(string path) => _peer.ContainsKey(Canon(path));
        /// <summary>主端删除了一个文件：对端字典里移除，是备拉镜像删除的输入。</summary>
        public void RemoveFile(string path) => _peer.TryRemove(Canon(path), out _);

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

        public async Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
            Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
            long resumeFrom = 0)
        {
            PushCalls++;
            StreamPushCalls++;
            Log.Add($"push:{localPath}->{remotePath}"); // 与基础路径同前缀：调用方按 push: 前缀统计推送次数
            var data = await Task.Run(() => File.ReadAllBytes(localPath), ct); // net4x 无 ReadAllBytesAsync，测试桩同步读即可

            // 分块过闸：仿真 ChunkGatedStream——块大小取 min(chunkBytes, 剩余)，空文件不过闸
            if (chunkGate is not null)
            {
                var chunk = chunkBytes > 0 ? chunkBytes : data.LongLength;
                for (var off = 0L; off < data.LongLength; off += chunk)
                {
                    var n = (int)Math.Min(chunk, data.LongLength - off);
                    GateChunks.Add(n);
                    await chunkGate(n, ct);
                }
            }

            if (sendChecksum && FailNextChecksum)
            {
                FailNextChecksum = false;
                // 对齐真实服务端语义：校验失败删半成品 + 400（客户端非成功状态码抛异常）
                throw new InvalidOperationException("PUT 400 (Bad Request): SHA256 校验失败，半成品已删除（模拟）");
            }

            _peer[Canon(remotePath)] = new Node { Data = data, MtimeUtc = sourceMtimeUtc ?? FakeNow };
        }

        public Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct)
        {
            HashCalls++;
            Log.Add($"hash:{remotePath}");
            if (!_peer.TryGetValue(Canon(remotePath), out var n) || n.IsDir)
                return Task.FromResult<string?>(null);
            return Task.FromResult<string?>(HexCompat.ToHexString(HashCompat.Sha256HashData(n.Data)));
        }

        public Task<Ha.Net.Transfer.PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct)
            => Task.FromResult<Ha.Net.Transfer.PeerPartStat?>(null); // 测试桩无半成品：续传探测恒回退整传

        public Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct)
        {
            DirDeleteCalls++;
            Log.Add($"deldir:{remotePath}|root={managedRoot}");
            var target = Canon(remotePath);
            var root = Canon(managedRoot).TrimEnd('\\');
            // 仿真服务端防误删闸门：目标必须严格位于申报受管根内且非卷根，否则 400 语义拒绝
            var strictlyUnder = target.Length > root.Length + 1 &&
                target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
            var volumeRoot = string.Equals(target.TrimEnd('\\'),
                System.IO.Path.GetPathRoot(target)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            if (!strictlyUnder || volumeRoot)
                throw new InvalidOperationException("拒绝递归删除：目标不在受管根内或为卷根");

            var doomed = _peer.Keys
                .Where(k => k.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                            k.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var k in doomed) _peer.TryRemove(k, out _);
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
            _peer.TryRemove(Canon(remotePath), out _);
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
