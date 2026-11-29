using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 文件同步面向引擎的行为回归（真实 Watcher + 低优先级泵 + 内存假对端）：
/// FIL-01/02（计划内切换追平、初始全量不阻塞调用方）、FIL-03/26（对端不可达快速失败）、FIL-04（活动文件单遍读取）、
/// FIL-05（单文件退避不拖累整任务）、FIL-08（备节点状态来自真实数据）、FIL-13（后台 IO 优先级）、
/// FIL-15（拉取半成品清理）、FIL-16/17（停机不崩、不悬挂）、FIL-22（协议临时文件）、FIL-24（风暴中的删除不丢）、
/// FIL-27（只读目标原子替换）、计划内切换钩子的幂等与取消、断点续传决策（TST-05）、重命名同步（TST-06）。
/// </summary>
[Collection("EnvSensitive")] // SyncRuntime 是进程级 ambient 静态，使用它的类必须串行
public sealed class FileSyncRegressRuntimeTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public readonly FileSyncRegress.TempRoot Root = new("runtime");
        public readonly FileSyncRegress.FakePeer Peer = new();
        public readonly FileSyncProvider Provider;
        public string Src => Root.Dir("src");
        public string Dest => Path.Combine(Root.Path, "peer-dest");
        private readonly List<SyncJobDefinition> _jobs = new();
        private readonly List<IDisposable> _extra = new();

        public Harness()
        {
            Provider = new FileSyncProvider(Root.Dir("cfg"));
            SyncRuntime.Configure(Peer, "10.0.0.2", "node-a");
        }

        public SyncJobDefinition Job(string? src = null, string? dest = null, bool watcher = true, int scanIntervalSec = 3600, bool mirrorDeletes = true)
        {
            var job = FileSyncRegress.Job(src ?? Src, dest ?? Dest);
            job.Settings[FileSyncSettings.KeyMirrorDeletes] = mirrorDeletes ? "true" : "false";
            job.Settings[FileSyncSettings.KeyUseWatcher] = watcher ? "true" : "false";
            job.Settings[FileSyncSettings.KeyScanIntervalSec] = scanIntervalSec.ToString();
            _jobs.Add(job);
            return job;
        }

        public void Keep(IDisposable d) => _extra.Add(d);

        public string Write(string rel, string content, DateTime? mtimeUtc = null)
        {
            var path = Path.Combine(Src, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            if (mtimeUtc.HasValue) File.SetLastWriteTimeUtc(path, mtimeUtc.Value);
            return path;
        }

        public Task<bool> UntilAsync(Func<bool> condition, TimeSpan timeout) => FileSyncRegress.UntilAsync(condition, timeout);

        public async ValueTask DisposeAsync()
        {
            foreach (var job in _jobs)
            {
                try { await Provider.StopAsync(job); } catch { /* 收尾尽力而为 */ }
            }
            foreach (var d in _extra) d.Dispose();
            SyncRuntime.Configure(null, null, null);
            Root.Dispose();
        }
    }

    private static readonly DateTime T0 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    private static byte[] MakeBytes(long size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    // ========================= FIL-02 初始全量不阻塞调用方 =========================

    [Fact]
    public async Task FIL02_低峰窗口外_InitialSync一秒内返回并排期_窗口开启后后台自动执行()
    {
        await using var h = new Harness();
        h.Write("f.txt", "低峰窗口内容", T0);
        var job = h.Job(watcher: false);
        var start = DateTime.Now.AddSeconds(2.5);
        job.Settings[FileSyncSettings.KeyInitialSyncWindow] =
            start.ToString("HH:mm:ss") + "-" + start.AddMinutes(10).ToString("HH:mm:ss");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        sw.Stop();
        Assert.NotNull(err); // 未执行：如实告知「已排期」，不冒充成功
        Assert.Contains("低峰窗口", err);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"窗口外不应阻塞调用方（实际 {sw.ElapsedMilliseconds}ms）");
        Assert.Equal(0, h.Peer.PushCalls);
        Assert.Contains("业务低峰窗口", h.Provider.GetStatus(job.Id).Lag);
        Assert.False(NodeStateStore.GetInitialSyncDone(job.Id)); // 没执行就不能落盘「已完成」

        // reconcile 每分钟重来的调用：立即返回，不再内联比对
        for (var i = 0; i < 3; i++) Assert.NotNull(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(0, h.Peer.ListCalls);

        // 窗口开启后由运行时自动执行
        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "f.txt")) == "低峰窗口内容", TimeSpan.FromSeconds(20)),
            "窗口开启后应自动完成初始全量");
        Assert.True(await h.UntilAsync(() => NodeStateStore.GetInitialSyncDone(job.Id), TimeSpan.FromSeconds(5)));
        Assert.Equal("CaughtUp", h.Provider.GetStatus(job.Id).State);
    }

    [Fact]
    public async Task FIL02_窗口内重复触发不重跑_有个别文件推不动时标记照样落盘()
    {
        await using var h = new Harness();
        h.Write("ok.txt", "a", T0);
        h.Write("stuck.log", "b", T0);
        h.Peer.RejectPushSuffix["stuck.log"] = new InvalidOperationException("PUT 500: 目标盘写满（模拟）");
        var job = h.Job(watcher: false);

        var err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.NotNull(err);          // 有失败项：如实返回
        Assert.Contains("stuck.log", err);
        // 整轮已执行：标记落盘，引擎 reconcile 不会每分钟在线程上内联重跑全量比对；卡住的文件由单文件退避重试
        Assert.True(NodeStateStore.GetInitialSyncDone(job.Id));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "ok.txt"))); // 失败的文件不拖累同批其他文件
        var internals = h.Provider.InternalsForTests(job.Id);
        Assert.Equal(1, internals.BackoffItems);
        Assert.Equal("Error", h.Provider.GetStatus(job.Id).State);

        h.Peer.RejectPushSuffix.Clear();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 显式触发=强制重试
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "stuck.log")));
        Assert.Equal("CaughtUp", h.Provider.GetStatus(job.Id).State);
    }

    // ========================= FIL-17 / FIL-16 停机 =========================

    [Fact]
    public async Task FIL17_初始全量进行到一半调用StopAsync_两秒内以取消结束_之后不再推送()
    {
        await using var h = new Harness();
        h.Write("big.bin", "x", T0);
        var job = h.Job(watcher: false);
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 8000; // 对端列举 8 秒才应答（尊重取消，与真实通道一致）
        var syncTask = h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Peer.ListCalls >= 1, TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Provider.StopAsync(job);
        var done = await Task.WhenAny(syncTask, Task.Delay(3000));
        sw.Stop();
        Assert.Same(syncTask, done);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => syncTask);
        Assert.False(NodeStateStore.GetInitialSyncDone(job.Id)); // 没执行完不能落盘

        var pushes = h.Peer.PushCalls;
        await Task.Delay(1500);
        Assert.Equal(pushes, h.Peer.PushCalls); // 暂停/停止之后推送不再继续
    }

    [Fact]
    public async Task FIL16_比对卡在对端时停任务_不抛未处理异常_泵线程自行退出()
    {
        await using var h = new Harness();
        h.Write("a.txt", "a", T0);
        var job = h.Job(watcher: false);
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 8000;
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Peer.ListCalls >= 1, TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await h.Provider.StopAsync(job); // 旧实现等 5 秒后释放队列，仍在执行的同步段回来时抛 ObjectDisposedException
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 4000, $"StopAsync 不应被挂起的传输拖住（实际 {sw.ElapsedMilliseconds}ms）");

        var pumpDone = await Task.WhenAny(h.Provider.PumpCompletionForTests(job.Id), Task.Delay(12000));
        Assert.NotNull(pumpDone);
        Assert.Same(h.Provider.PumpCompletionForTests(job.Id), pumpDone);
        await pumpDone; // 正常结束（线程池上的未处理异常会直接击穿测试进程）
    }

    // ========================= FIL-03 / FIL-26 对端不可达快速失败 =========================

    [Fact]
    public async Task FIL03_对端根目录列举失败_立即中止不建目录不推送_状态置Error()
    {
        await using var h = new Harness();
        for (var i = 0; i < 40; i++) h.Write($"d{i}\\file{i}.bin", "x", T0);
        var job = h.Job(watcher: false);
        h.Peer.FailListDirs[Path.GetFullPath(h.Dest)] = new IOException("模拟连接被拒");

        var err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.NotNull(err);
        Assert.Contains("无法列举", err);
        Assert.Equal(1, h.Peer.ListCalls);  // 只试了根目录
        Assert.Equal(0, h.Peer.MkdirCalls); // 不再把整棵树列为待推
        Assert.Equal(0, h.Peer.PushCalls);
        Assert.Equal("Error", h.Provider.GetStatus(job.Id).State);
        Assert.Contains("自动重试", h.Provider.GetStatus(job.Id).LastError);
        Assert.False(NodeStateStore.GetInitialSyncDone(job.Id));

        // 恢复后照常同步
        h.Peer.FailListDirs.Clear();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(40, h.Peer.PushCalls);
    }

    [Fact]
    public async Task FIL26_对端失联时追平在预算内返回false_不等25秒的挂起请求()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job(srcRoot, dest, watcher: false);
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "CaughtUp", TimeSpan.FromSeconds(8)), "空目录对账后应一致");

        h.Peer.PutFile(Path.Combine(srcRoot, "a.txt"), "a", T0);                      // 主端有了新文件，追平需要去拉
        h.Peer.HangListDirs[Path.GetFullPath(srcRoot)] = 25000;                      // 列举挂起且无视取消
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(3), CancellationToken.None);
        sw.Stop();
        Assert.False(ok);
        Assert.True(sw.ElapsedMilliseconds < 7000, $"预算 3 秒的追平应在预算附近返回（实际 {sw.ElapsedMilliseconds}ms）");
    }

    [Fact]
    public async Task FIL03_对端探测无响应_追平三秒左右返回false()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        // stat 是探测请求：让它挂起 25 秒（对端断电后 TCP 连接超时的等价物）
        var original = SyncRuntime.Transfer;
        SyncRuntime.Configure(new StallingStatTransfer(original!), "10.0.0.2", "node-a");
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ok = await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
            sw.Stop();
            Assert.False(ok);
            Assert.True(sw.ElapsedMilliseconds < 7000, $"探测应在 3 秒左右判死（实际 {sw.ElapsedMilliseconds}ms）");
        }
        finally
        {
            SyncRuntime.Configure(original, "10.0.0.2", "node-a");
        }
    }

    /// <summary>stat 请求挂起且无视取消：等价于对端断电后的 TCP 连接超时。</summary>
    private sealed class StallingStatTransfer : ISyncTransfer
    {
        private readonly ISyncTransfer _inner;
        public StallingStatTransfer(ISyncTransfer inner) => _inner = inner;

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) => _inner.OpenReadFromPeerAsync(remotePath, ct);
        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct) => _inner.PushToPeerAsync(localPath, remotePath, ct);
        public async Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
        {
            await Task.Delay(25000, CancellationToken.None);
            return await _inner.StatOnPeerAsync(remotePath, ct);
        }
        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) => _inner.ListOnPeerAsync(remoteDir, ct);
        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct) => _inner.DeleteOnPeerAsync(remotePath, ct);
        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) => _inner.MkdirOnPeerAsync(remoteDir, ct);
    }

    /// <summary>整体失联包装：Down 期间每个请求都像对端已断电一样失败。</summary>
    private sealed class OutageTransfer : ISyncTransfer
    {
        private readonly ISyncTransfer _inner;
        public volatile bool Down;

        public OutageTransfer(ISyncTransfer inner) => _inner = inner;

        private void FailIfDown()
        {
            if (Down) throw new IOException("模拟对端失联：连接被拒");
        }

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) { FailIfDown(); return _inner.OpenReadFromPeerAsync(remotePath, ct); }
        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct) { FailIfDown(); return _inner.PushToPeerAsync(localPath, remotePath, ct); }
        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct) { FailIfDown(); return _inner.StatOnPeerAsync(remotePath, ct); }
        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) { FailIfDown(); return _inner.ListOnPeerAsync(remoteDir, ct); }
        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct) { FailIfDown(); return _inner.DeleteOnPeerAsync(remotePath, ct); }
        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) { FailIfDown(); return _inner.MkdirOnPeerAsync(remoteDir, ct); }
    }

    // ========================= FIL-05 单文件退避 =========================

    [Fact]
    public async Task FIL05_被应用独占的文件只让自己退避_其他文件秒级到达_任务不进入退避()
    {
        await using var h = new Harness();
        var lockedPath = Path.Combine(h.Src, "locked.log");
        var locked = new FileStream(lockedPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        h.Keep(locked);
        var job = h.Job();
        var firstErr = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None); // locked.log 推不动：单文件退避
        Assert.NotNull(firstErr);
        Assert.Contains("locked.log", firstErr);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 改 6 次普通文件：每一版都应在「防抖 3 秒 + 余量」内到达，不被那个独占文件拖成分钟级
        var hot = Path.Combine(h.Src, "hot.txt");
        for (var i = 1; i <= 6; i++)
        {
            File.WriteAllText(hot, "v" + i);
            var expected = "v" + i;
            Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "hot.txt")) == expected, TimeSpan.FromSeconds(7)),
                $"第 {i} 版普通文件未及时到达对端");
            await Task.Delay(200);
        }

        Assert.Equal("v6", h.Peer.Text(Path.Combine(h.Dest, "hot.txt")));
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "locked.log")));
        var internals = h.Provider.InternalsForTests(job.Id);
        Assert.Equal(0, internals.RetryBackoffSec); // 任务级退避没有因为这一个文件而启动
        Assert.Equal(1, internals.BackoffItems);
        Assert.Contains("单文件退避", h.Provider.GetStatus(job.Id).LastError);
    }

    // ========================= FIL-04 活动文件 =========================

    [Fact]
    public async Task FIL04_读取期间只有尾部追加_快照作为前缀发出_追加部分下一轮再推()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        var path = Path.Combine(h.Src, "growing.log");
        var original = MakeBytes(6L * 1024 * 1024 + 123, 7);
        File.WriteAllBytes(path, original);
        File.SetLastWriteTimeUtc(path, T0);
        var tail = MakeBytes(1024 * 1024, 8);
        var appended = 0L;
        // 每读完一块就往源文件尾部追加：模拟「哈希/发送期间文件持续增长」
        FileSnapshot.AfterChunkReadForTests = (position, _) =>
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(tail, 0, tail.Length);
            Interlocked.Add(ref appended, tail.Length);
        };
        try
        {
            Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        }
        finally
        {
            FileSnapshot.AfterChunkReadForTests = null;
        }
        // 断言对象是初始比对这一次推送落到对端的状态（PushHistory 里 growing.log 的第一条）：运行时的监控循环
        // 在本轮比对结束后约 500ms 会自行再比一轮、把追加的部分也推过去，直接读对端当前内容会与它赛跑
        var pushed = h.Peer.PushHistory.First(p => p.RemotePath.Equals(Path.GetFullPath(Path.Combine(h.Dest, "growing.log")), StringComparison.OrdinalIgnoreCase));
        Assert.True(pushed.Length >= original.LongLength, "快照至少包含开始读取时的全部内容");
        Assert.True(pushed.Length < new FileInfo(path).Length, "读取期间追加的尾部不在这份快照里");
        // 发出去的是源文件某个真实版本的前缀：与源文件当前内容逐字节一致
        var sourceNow = File.ReadAllBytes(path);
        Assert.Equal(sourceNow.Take((int)pushed.Length).ToArray(), pushed.Data);
        Assert.Equal(T0, pushed.MtimeUtc); // 时间戳是快照开始读取时的：下一轮比对看得出又变了

        // 追加部分按新的变更再推，最终完整到达
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(File.ReadAllBytes(path), h.Peer.Bytes(Path.Combine(h.Dest, "growing.log")));
    }

    [Fact]
    public async Task FIL04_读取期间被就地改写_放弃本轮不留半截_下一轮重推()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        var path = Path.Combine(h.Src, "rewritten.db");
        File.WriteAllBytes(path, MakeBytes(3L * 1024 * 1024 + 555, 9));
        var rewrote = false;
        FileSnapshot.AfterChunkReadForTests = (position, _) =>
        {
            if (rewrote) return;
            rewrote = true;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(new byte[] { 0xAB, 0xCD, 0xEF, 0x01 }, 0, 4); // 改写开头（等长）
            File.SetLastWriteTimeUtc(path, T0.AddMinutes(1));
        };
        string? err;
        try
        {
            err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        }
        finally
        {
            FileSnapshot.AfterChunkReadForTests = null;
        }
        Assert.NotNull(err);
        Assert.Contains("改写", err);
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "rewritten.db"))); // 半截内容不落对端
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "*.hotha.tmp").Where(f => Path.GetFileName(f).Length == 32 + 10 && File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddMinutes(-1)));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 下一轮重推
        Assert.Equal(File.ReadAllBytes(path), h.Peer.Bytes(Path.Combine(h.Dest, "rewritten.db")));
    }

    [Fact]
    public async Task FIL04_推送期间业务仍可写源文件_读取方不持有独占句柄()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        var path = Path.Combine(h.Src, "shared.bin");
        File.WriteAllBytes(path, MakeBytes(4L * 1024 * 1024, 11));
        h.Peer.BeforePush = (_, _) =>
        {
            // 推送进行中（快照已取完）：此刻业务以写方式打开源文件必须成功——我们从不以独占方式持有源文件
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer.Seek(0, SeekOrigin.End);
            writer.WriteByte(0xFF);
        };
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var onPeer = h.Peer.Bytes(Path.Combine(h.Dest, "shared.bin"))!;
        Assert.Equal(4L * 1024 * 1024, onPeer.LongLength); // 推送的是取快照那一刻的内容
        Assert.Equal(4L * 1024 * 1024 + 1, new FileInfo(path).Length);
    }

    // ========================= FIL-08 备节点状态 =========================

    [Fact]
    public async Task FIL08_备节点状态来自真实对账_不是启动即追平的摆设()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job(srcRoot, dest, watcher: true, scanIntervalSec: 2);
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        var st0 = h.Provider.GetStatus(job.Id);
        Assert.NotEqual("CaughtUp", st0.State); // 没对账之前不宣称追平

        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "CaughtUp", TimeSpan.FromSeconds(8)), "首次对账后应追平");
        var st1 = h.Provider.GetStatus(job.Id);
        Assert.Contains("与主端一致", st1.Lag);
        Assert.True(st1.LagSeconds is null or 0);
        Assert.DoesNotContain("告警阈值", st1.Lag);

        // 主端多了文件但没推过来：落后 1 项，如实显示「接收中」
        h.Peer.PutFile(Path.Combine(srcRoot, "new-from-primary.txt"), "x", T0);
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).Lag.Contains("落后 1 项"), TimeSpan.FromSeconds(8)), h.Provider.GetStatus(job.Id).Lag);
        Assert.Equal("Syncing", h.Provider.GetStatus(job.Id).State);

        // 追平拉取后恢复「与主端一致」
        Assert.True(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "CaughtUp" && h.Provider.GetStatus(job.Id).Lag.Contains("已接收"),
            TimeSpan.FromSeconds(8)), h.Provider.GetStatus(job.Id).Lag);

        // 主端失联：同步中断，不再显示已追平
        h.Peer.FailListDirs[Path.GetFullPath(srcRoot)] = new IOException("模拟断链");
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "Error", TimeSpan.FromSeconds(10)));
        Assert.Contains("同步中断", h.Provider.GetStatus(job.Id).LastError);
        Assert.NotNull(h.Provider.GetStatus(job.Id).LagSeconds); // 距上次一致对账的秒数，而不是按启动时间累加的假延迟
    }

    // ========================= FIL-13 / FIL-22 / FIL-24 / FIL-15 / FIL-27 =========================

    [Fact]
    public async Task FIL13_同步跑在后台IO优先级的专用线程上()
    {
        await using var h = new Harness();
        h.Write("a.txt", "a", T0);
        var job = h.Job(watcher: false);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Provider.PumpIoPriorityForTests(job.Id).HasValue, TimeSpan.FromSeconds(5)));
        var io = h.Provider.PumpIoPriorityForTests(job.Id);
        Assert.True(io < 2, $"泵线程 IO 优先级应为 Very Low/Low，实际 {io}"); // 2=Normal：旧实现只设了 CPU 优先级，磁盘 IO 仍是 Normal
    }

    [Fact]
    public async Task FIL22_源目录里的协议临时文件不被当成业务文件推送()
    {
        await using var h = new Harness();
        var job = h.Job(); // 角色翻转后，新主的源目录里留有它做备时收下的半成品
        File.WriteAllText(Path.Combine(h.Src, "orphan.bin.hotha.tmp"), "half");
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        await Task.Delay(1500);
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "orphan.bin.hotha.tmp")));
        Assert.Equal(0, h.Peer.PushCalls);
    }

    [Fact]
    public async Task FIL24_事件风暴上卷_关闭镜像删除时删除事件仍然传播()
    {
        await using var h = new Harness();
        var old = FileSyncProvider.PendingStormThreshold;
        FileSyncProvider.PendingStormThreshold = 40;
        try
        {
            var job = h.Job(mirrorDeletes: false);
            await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            await Task.Delay(900); // 等监控循环的首轮比对过去，后面的文件全靠 Watcher 事件驱动
            for (var i = 0; i < 60; i++) h.Write($"s{i}.txt", "x", T0);
            Assert.True(await h.UntilAsync(() => h.Peer.PeerPaths.Count(p => Path.GetFileName(p).StartsWith("s", StringComparison.Ordinal)) >= 60, TimeSpan.FromSeconds(30)),
                "风暴上卷后应由全量比对把文件补齐");

            for (var i = 0; i < 60; i++) File.Delete(Path.Combine(h.Src, $"s{i}.txt")); // 再来一场删除风暴
            Assert.True(await h.UntilAsync(() => !h.Peer.PeerPaths.Any(p => Path.GetFileName(p).StartsWith("s", StringComparison.Ordinal)), TimeSpan.FromSeconds(30)),
                "MirrorDeletes 关闭时全量比对不删文件：上卷不能把删除事件丢掉");
        }
        finally
        {
            FileSyncProvider.PendingStormThreshold = old;
        }
    }

    [Fact]
    public async Task FIL15_拉取中途被取消_本地不留半成品临时文件()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job(srcRoot, dest, watcher: false);
        h.Peer.PutFile(Path.Combine(srcRoot, "r.txt"), "remote", T0);
        h.Peer.PutFile(Path.Combine(srcRoot, "stuck.bin"), "s", T0);
        h.Peer.RejectReadSuffix["stuck.bin"] = new IOException("模拟读到一半连接中断");
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.False(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(15), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dest, "*" + ".hotha.pull.tmp", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(dest, "stuck.bin"))); // 半截内容不落成正式文件
    }

    [Fact]
    public async Task FIL27_备拉覆盖只读目标文件_原子替换成功()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job(srcRoot, dest, watcher: false);
        h.Peer.PutFile(Path.Combine(srcRoot, "cfg.ini"), "NEW", T0);
        var local = Path.Combine(dest, "cfg.ini");
        File.WriteAllText(local, "OLD");
        File.SetAttributes(local, FileAttributes.ReadOnly);
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);

        Assert.True(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.Equal("NEW", File.ReadAllText(local));
        Assert.Empty(Directory.GetFiles(dest, "*.hotha.pull.tmp"));
    }

    // ========================= 计划内切换钩子（FIL-01） =========================

    [Fact]
    public async Task 切换钩子_冻结只记录不发送_排空后解除_三方法幂等()
    {
        await using var h = new Harness();
        var job = h.Job();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        Assert.Null(await h.Provider.FreezeWritesAsync(job, CancellationToken.None));
        Assert.Null(await h.Provider.FreezeWritesAsync(job, CancellationToken.None)); // 幂等
        h.Write("late.txt", "written while frozen", T0);
        await Task.Delay(2500); // 超过防抖静默窗
        Assert.Equal(0, h.Peer.PushCalls); // 冻结期不发送
        Assert.Contains("已冻结", h.Provider.GetStatus(job.Id).Lag);

        var drain = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(15), CancellationToken.None);
        Assert.Null(drain);
        Assert.Equal("written while frozen", h.Peer.Text(Path.Combine(h.Dest, "late.txt")));
        Assert.Null(await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(15), CancellationToken.None)); // 已静止：再排一次仍成功

        Assert.Null(await h.Provider.UnfreezeWritesAsync(job, CancellationToken.None));
        Assert.Null(await h.Provider.UnfreezeWritesAsync(job, CancellationToken.None)); // 幂等
        h.Write("after.txt", "after unfreeze", T0);
        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "after.txt")) == "after unfreeze", TimeSpan.FromSeconds(10)), "解除冻结后恢复正常推送");

        // 本机不是发送方/任务未登记：无物可冻、无物可排，同样返回成功
        var unknown = FileSyncRegress.Job(h.Src, h.Dest, "未登记");
        Assert.Null(await h.Provider.FreezeWritesAsync(unknown, CancellationToken.None));
        Assert.Null(await h.Provider.DrainToPeerAsync(unknown, TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Null(await h.Provider.UnfreezeWritesAsync(unknown, CancellationToken.None));
    }

    [Fact]
    public async Task 切换钩子_排空遇持续失败如实返回未排空原因_取消时立即返回()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        h.Write("a.txt", "a", T0);
        h.Write("reject.me", "r", T0);
        h.Peer.RejectPushSuffix["reject.me"] = new InvalidOperationException("PUT 500: 拒收");
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(4), CancellationToken.None);
        Assert.NotNull(reason);
        Assert.Contains(job.Name, reason);
        Assert.Contains("未排空", reason);
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "a.txt"))); // 能排的排掉了

        // 取消：对端挂起时调用方取消，排空立即返回而不是等挂起的请求
        h.Peer.RejectPushSuffix.Clear();
        h.Write("b.txt", "b", T0);
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 25000;
        using var cts = new CancellationTokenSource(500);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var reason2 = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), cts.Token);
        sw.Stop();
        Assert.NotNull(reason2);
        Assert.True(sw.ElapsedMilliseconds < 4000, $"取消后应立即返回（实际 {sw.ElapsedMilliseconds}ms）");
    }

    /// <summary>大目录下全量比对一轮可达数十秒。原规则要求「连续两轮全量静止」，预算内永远到不了，
    /// 计划内切换恒返回未排空并回滚。首轮全量已静止、且剩余预算放不下再跑一轮时，第二轮改为
    /// 「等满一个防抖窗口后确认没有新变更」。CORE2-06。
    /// 前提是 Watcher 在记变更（轻量确认的唯一依据是累积器为空）：UseWatcher=false 的任务不做轻量确认，见
    /// <see cref="R3F09_UseWatcher关闭_轻量静止确认是空检查_改为两轮全量"/>。</summary>
    [Fact]
    public async Task CORE2_06_全量比对一轮就要五秒_首轮静止后预算不够再跑一轮_仍在预算内判静止()
    {
        await using var h = new Harness();
        var job = h.Job(); // 需要 Watcher：轻量确认靠它接住比对之后的新变更
        h.Write("big.bin", new string('x', 200 * 1024), T0);
        await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "big.bin")));

        // 对端每次目录列举慢 5 秒：一轮全量比对至少 5 秒。
        // 两轮全量至少要 10 秒多，按原规则 10 秒预算必超时；
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 5000;
        await h.Provider.FreezeWritesAsync(job, CancellationToken.None); // 排空期间业务仍在写：新变更只记录
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(10), CancellationToken.None);
        sw.Stop();

        Assert.Null(reason); // 已静止
        Assert.True(sw.ElapsedMilliseconds < 10000, $"应在预算内返回（实际 {sw.ElapsedMilliseconds}ms）");
        Assert.True(sw.ElapsedMilliseconds >= 7500, $"至少经历了一轮全量加一个防抖窗口（实际 {sw.ElapsedMilliseconds}ms）——不能不放比对就判静止");
    }

    /// <summary>轻量静止确认唯一的依据是「累积器为空」，UseWatcher=false 时没人往累积器里记——它是空检查：
    /// 首轮全量之后到达的写入无人接住，却被判「已排空」。关闭 Watcher 的任务必须做两轮全量才判静止（R3F-09）。</summary>
    [Fact]
    public async Task R3F09_UseWatcher关闭_轻量静止确认是空检查_改为两轮全量()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        h.Write("a.txt", "a", T0);
        await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 对端每次目录列举慢 2 秒：首轮全量耗掉 10 秒预算的 20% 以上，但不至于放不下第二轮——
        // 现况（空检查路径）在首轮之后等 3 秒就判静止，全程只列举一次根目录；修复后必须再做一轮全量
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 2000;
        await h.Provider.FreezeWritesAsync(job, CancellationToken.None);
        var listsBefore = h.Peer.ListCalls;
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.Null(reason);
        Assert.True(h.Peer.ListCalls - listsBefore >= 2, $"关闭 Watcher 的任务排空必须做两轮全量比对（实际列举 {h.Peer.ListCalls - listsBefore} 次）");
    }

    /// <summary>轻量确认只是「等窗口看有没有新变更」：窗口内真有新变更时不能判静止，要回去再做全量。</summary>
    [Fact]
    public async Task CORE2_06_轻量确认的窗口内有新变更_不判静止_回去再做全量()
    {
        await using var h = new Harness();
        var job = h.Job(); // 需要 Watcher：新变更靠它记进累积器
        await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        await h.Provider.FreezeWritesAsync(job, CancellationToken.None); // 排空期间业务仍在写：新变更只记录不发送

        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 5000;
        // 对端列举慢的这 5 秒里业务写了一个新文件——它的事件在窗口内到达，窗口结束时待处理变更不为零
        _ = Task.Run(async () => { await Task.Delay(1000); h.Write("during-drain.txt", "written during drain", T0); });
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Null(reason); // 最终静止
        Assert.Equal("written during drain", h.Peer.Text(Path.Combine(h.Dest, "during-drain.txt"))); // 窗口内的变更没有漏
    }

    [Fact]
    public async Task FIL01_追平是循环排空直到静止_返回追平时源端此前的写入都已在备端()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 追平进行期间源端持续有新写入。写到一半的文件会被快照判定「读取期间被改写」而进单文件退避：
        // 追平必须等它退避到期重试成功，不能当轮就判未排空
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 12; i++)
            {
                h.Write($"w{i}.txt", "w" + i, T0);
                await Task.Delay(150);
            }
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
        sw.Stop();
        var atReturn = h.Provider.GetStatus(job.Id); // 返回那一刻的现场：失败时据此定位是哪一轮、哪个文件
        await writer;
        await Task.Delay(300); // 让最后的 Watcher 事件落地
        Assert.True(ok, $"追平应在预算内达到静止：耗时 {sw.ElapsedMilliseconds}ms，返回时状态 {atReturn.State} / {atReturn.LastError}");
        // 返回「已追平」之后再比一轮：不能再冒出任何未送达的文件（旧实现只拉一次快照，之后的写入被首轮比对静默回灌）
        var verify = await h.Provider.GetVerifyDifferencesAsync(job, CancellationToken.None);
        Assert.NotNull(verify);
        Assert.Empty(verify);
    }

    [Fact]
    public async Task 排空_仅剩的文件读到一半被改写是一过性失败_不立即判未排空_退避后重试直到静止()
    {
        await using var h = new Harness();
        h.Write("only.txt", "v1", T0);
        var job = h.Job(watcher: false);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 第一次取快照时源文件被就地改写（等长、时间戳变）：FileSnapshot 判「读取期间被改写」放弃本轮 → 单文件退避。
        // 此后文件稳定不变——这是一过性失败（业务此刻正在写它），不是「重试改变不了的状态」
        var rewrote = 0;
        FileSnapshot.AfterChunkReadForTests = (_, path) =>
        {
            if (Interlocked.Increment(ref rewrote) != 1) return;
            File.WriteAllText(path, "X1");
            File.SetLastWriteTimeUtc(path, T0.AddMinutes(1));
        };
        bool ok;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ok = await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        finally
        {
            FileSnapshot.AfterChunkReadForTests = null;
        }
        sw.Stop();
        var st = h.Provider.GetStatus(job.Id);
        Assert.True(rewrote >= 1, "前提：确实制造了一次「读到一半被改写」");
        Assert.True(ok, $"一过性失败应等单文件退避到期重试、直到静止，而不是当轮就判未排空（耗时 {sw.ElapsedMilliseconds}ms；状态 {st.State} / {st.LastError}）");
        Assert.Equal("X1", h.Peer.Text(Path.Combine(h.Dest, "only.txt"))); // 重试推上去的是改写后的内容
        Assert.Equal(0, h.Provider.InternalsForTests(job.Id).BackoffItems);
    }

    [Fact]
    public async Task 排空_仅剩的文件持续推不动_重试一轮后如实返回未排空_不把预算耗完()
    {
        await using var h = new Harness();
        h.Write("free.txt", "a", T0);
        h.Write("locked.log", "b", T0);
        var job = h.Job(watcher: false);
        using var locked = new FileStream(Path.Combine(h.Src, "locked.log"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 被应用独占的文件自始至终推不动：退避到期重试仍失败 = 条目持续失败，如实返回未排空；
        // 只多等一轮单文件退避（约 5 秒），不把 30 秒预算耗完
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
        sw.Stop();
        Assert.NotNull(reason);
        Assert.Contains(job.Name, reason);
        Assert.Contains("locked.log", reason);
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "free.txt"))); // 能推的照常推
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "locked.log")));
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"持续失败只应多等一轮单文件退避就返回（实际 {sw.ElapsedMilliseconds}ms）：{reason}");
    }

    // ========================= TST-05 断点续传决策 =========================

    [Fact]
    public void TST05_续传决策_大小门槛_半成品归属_哈希吻合()
    {
        var head = HexCompat.ToHexString(HashCompat.Sha256HashData(new byte[ResumePolicy.HeadBytes]));
        var part = new PeerPartStat(5L * 1024 * 1024, head);
        Assert.Equal(5L * 1024 * 1024, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, part, head)); // 吻合 → 续传
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, null, head));                 // 无半成品 → 整传
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(4L * 1024 * 1024, part, head));                  // 小文件不探测
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, new PeerPartStat(0, head), head));           // 空半成品
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, new PeerPartStat(12L * 1024 * 1024, head), head)); // 已完整
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, new PeerPartStat(1024, "OTHER"), head));      // 头部不吻合=别的版本
        Assert.Equal(0L, ResumePolicy.DecideResumeFrom(12L * 1024 * 1024, new PeerPartStat(1024, ""), head));          // 无哈希
    }

    [Fact]
    public async Task TST05_推送方按决策续传_只补传剩余字节_内容完整()
    {
        await using var h = new Harness();
        var job = h.Job(watcher: false);
        var data = MakeBytes(12L * 1024 * 1024 + 77, 21);
        var path = Path.Combine(h.Src, "big.bin");
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, T0);
        var half = 5L * 1024 * 1024;
        var head = new byte[ResumePolicy.HeadBytes];
        Array.Copy(data, head, head.Length);
        h.Peer.Parts[Path.GetFullPath(Path.Combine(h.Dest, "big.bin"))] = new PeerPartStat(half, HexCompat.ToHexString(HashCompat.Sha256HashData(head)));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(1, h.Peer.PartStatCalls);
        Assert.Equal(data.LongLength - half, h.Peer.GateChunks.Sum()); // 只传了剩余部分
        Assert.Equal(data, h.Peer.Bytes(Path.Combine(h.Dest, "big.bin"))); // 假对端按「半成品前缀 + 请求体」落盘，逐字节一致

        // 小文件不探测
        h.Write("small.txt", "s", T0);
        await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.Equal(1, h.Peer.PartStatCalls);
    }

    // ========================= TST-06 重命名同步 =========================

    [Fact]
    public async Task TST06_文件改名_对端旧名消失新名内容一致()
    {
        await using var h = new Harness();
        var job = h.Job();
        h.Write("old name.txt", "content-of-file", T0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        File.Move(Path.Combine(h.Src, "old name.txt"), Path.Combine(h.Src, "new name.txt"));
        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "new name.txt")) == "content-of-file", TimeSpan.FromSeconds(15)), "新名未到达对端");
        Assert.True(await h.UntilAsync(() => !h.Peer.Has(Path.Combine(h.Dest, "old name.txt")), TimeSpan.FromSeconds(15)), "旧名应被删除");
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "CaughtUp", TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TST06_目录改名_对端整树搬到新名下_旧目录消失()
    {
        await using var h = new Harness();
        var job = h.Job();
        h.Write("d1\\a.txt", "A", T0);
        h.Write("d1\\sub\\b.txt", "B", T0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        Directory.Move(Path.Combine(h.Src, "d1"), Path.Combine(h.Src, "d2"));
        Assert.True(await h.UntilAsync(() =>
            h.Peer.Text(Path.Combine(h.Dest, "d2", "a.txt")) == "A" && h.Peer.Text(Path.Combine(h.Dest, "d2", "sub", "b.txt")) == "B"
            && !h.Peer.Has(Path.Combine(h.Dest, "d1", "a.txt")) && !h.Peer.Has(Path.Combine(h.Dest, "d1", "sub", "b.txt")),
            TimeSpan.FromSeconds(20)), "目录改名后对端应在旧目录消失的同时在新目录下持有整棵树");
    }

    [Fact]
    public async Task TST06_改名发生在对端失联期间_恢复后旧名不复活()
    {
        await using var h = new Harness();
        var job = h.Job();
        h.Write("before.txt", "stable", T0);
        h.Write("victim.txt", "V", T0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);

        // 对端整体失联 → 改名（Watcher 记下「删旧名 + 传新名」）→ 5 秒后对端恢复
        var outage = new OutageTransfer(h.Peer);
        SyncRuntime.Configure(outage, "10.0.0.2", "node-a");
        outage.Down = true;
        File.Move(Path.Combine(h.Src, "victim.txt"), Path.Combine(h.Src, "renamed.txt"));
        await Task.Delay(5000);
        outage.Down = false;

        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "renamed.txt")) == "V", TimeSpan.FromSeconds(40)), "恢复后新名应到达");
        Assert.True(await h.UntilAsync(() => !h.Peer.Has(Path.Combine(h.Dest, "victim.txt")), TimeSpan.FromSeconds(10)), "旧名不得在对端复活/残留");
    }
}
