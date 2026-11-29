using System.Collections.Concurrent;
using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 第二轮攻坚（R3 审核）的文件同步回归：R3F-01（排空首轮强制重试已在单文件退避中的文件）、
/// R3F-02（对端清单带重解析点标志，对端目录联接不再让清单恒不完整）、R3F-03（完全镜像对来历不明文件先隔离再删）及旧条目复核。
/// 内存假对端 + 临时目录 + 隔离的台账目录；独占 HOTHA_CONFIG_DIR（进程级环境变量，挂 EnvSensitive 串行）。
/// </summary>
[Collection("EnvSensitive")] // SyncRuntime / NodeStateStore / FileEventSink 都是进程级 ambient 静态，使用它的类必须串行
public sealed class FileSyncRegressR2Tests : IAsyncLifetime
{
    private string _cfgDir = "";
    private string? _savedConfigDir;

    public Task InitializeAsync()
    {
        _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-rg-r2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_cfgDir);
        _savedConfigDir = Environment.GetEnvironmentVariable(TestEnv.ConfigDirVariable);
        Environment.SetEnvironmentVariable(TestEnv.ConfigDirVariable, _cfgDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        // 原样恢复进入前的值（不得置 null：并行的其它类会落回真实目录）
        Environment.SetEnvironmentVariable(TestEnv.ConfigDirVariable, _savedConfigDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
        return Task.CompletedTask;
    }

    private sealed class Harness : IAsyncDisposable
    {
        public readonly FileSyncRegress.TempRoot Root = new("r2");
        public readonly FileSyncRegress.FakePeer Peer = new();
        public readonly FileSyncProvider Provider;
        public string Src => Root.Dir("src");
        public string Dest => Path.Combine(Root.Path, "peer-dest");
        public ConcurrentQueue<(string Level, string Message)> Events = new();
        private readonly List<SyncJobDefinition> _jobs = new();
        private readonly List<IDisposable> _extra = new();

        public Harness()
        {
            Provider = new FileSyncProvider(Root.Dir("cfg"));
            SyncRuntime.Configure(Peer, "10.0.0.2", "node-a");
            FileEventSink.OnEvent += OnEvent;
        }

        private void OnEvent(string level, string message) => Events.Enqueue((level, message));

        public SyncJobDefinition Job(bool mirrorDeletes = true, bool watcher = false)
        {
            var job = FileSyncRegress.Job(Src, Dest);
            job.Settings[FileSyncSettings.KeyMirrorDeletes] = mirrorDeletes ? "true" : "false";
            job.Settings[FileSyncSettings.KeyUseWatcher] = watcher ? "true" : "false";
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

        /// <summary>等待一条满足条件的事件（事件经线程池异步发出）；超时返回空串。</summary>
        public async Task<string> WaitForEventAsync(Func<string, bool> predicate, TimeSpan timeout) =>
            await UntilAsync(() => Events.Any(e => predicate(e.Message)), timeout)
                ? Events.First(e => predicate(e.Message)).Message
                : "";

        public async ValueTask DisposeAsync()
        {
            foreach (var job in _jobs)
            {
                try { await Provider.StopAsync(job); } catch { /* 收尾尽力而为 */ }
            }
            foreach (var d in _extra) d.Dispose();
            FileEventSink.OnEvent -= OnEvent;
            SyncRuntime.Configure(null, null, null);
            Root.Dispose();
        }
    }

    private static readonly DateTime T0 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>让一个被应用独占的文件连续失败 attempts 次：单文件退避按 5s→10s→20s→40s 翻倍，四次后退避时长已远超排空预算。
    /// 返回持有的独占句柄：调用方释放它=应用停止、文件可读；一直持有=应用没停。</summary>
    private static async Task<FileStream> LockIntoDeepBackoffAsync(Harness h, SyncJobDefinition job, string rel, int attempts)
    {
        var locked = new FileStream(Path.Combine(h.Src, rel), FileMode.Open, FileAccess.Read, FileShare.None);
        h.Keep(locked);
        for (var i = 0; i < attempts; i++)
        {
            var err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None); // 显式触发=强制重试
            Assert.NotNull(err);
            Assert.Contains(rel, err);
        }
        Assert.Equal(1, h.Provider.InternalsForTests(job.Id).BackoffItems);
        return locked;
    }

    // ========================= R3F-01 排空首轮强制重试退避中的文件 =========================

    /// <summary>应用常开写入的日志被监控循环退避到数十秒后，管理员发起计划内切换：引擎冻结、停受控服务（文件此刻已可读）、排空。
    /// 排空首轮必须强制重试退避中的文件——冻结期间监控循环不消费退避，不强制就只能等它到期，预算必然耗尽、每次切换都回滚。</summary>
    [Fact]
    public async Task R3F01_排空前已在单文件退避的文件_排空首轮强制重试_不再空等退避耗尽预算()
    {
        await using var h = new Harness();
        h.Write("held.log", "written-before-drain", T0);
        h.Write("stable.txt", "stable", T0);
        var job = h.Job();
        var locked = await LockIntoDeepBackoffAsync(h, job, "held.log", attempts: 4);

        // 停受控服务：应用释放了文件
        locked.Dispose();

        Assert.Null(await h.Provider.FreezeWritesAsync(job, CancellationToken.None));
        var sw = Stopwatch.StartNew();
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(8), CancellationToken.None);
        sw.Stop();

        Assert.True(reason is null, $"排空应成功：文件已可读，退避时长（约 40 秒）只是监控循环的重试节奏，不该让排空空等到预算耗尽（实际 {sw.ElapsedMilliseconds}ms：{reason}）");
        Assert.Equal("written-before-drain", h.Peer.Text(Path.Combine(h.Dest, "held.log")));
        Assert.Equal("stable", h.Peer.Text(Path.Combine(h.Dest, "stable.txt")));
        Assert.Equal(0, h.Provider.InternalsForTests(job.Id).BackoffItems);
    }

    /// <summary>退避中的文件重试仍推不动（应用没停）：这是「重试仍失败」——如实、尽快返回未排空，让引擎早点回滚恢复服务，不把预算耗完。</summary>
    [Fact]
    public async Task R3F01_排空前已退避的文件重试仍推不动_尽快如实返回未排空_不空耗预算()
    {
        await using var h = new Harness();
        h.Write("held.log", "still locked", T0);
        var job = h.Job();
        using var locked = await LockIntoDeepBackoffAsync(h, job, "held.log", attempts: 4);
        h.Write("fresh.txt", "fresh", T0); // 排空期间新到的变更

        Assert.Null(await h.Provider.FreezeWritesAsync(job, CancellationToken.None));
        var sw = Stopwatch.StartNew();
        var reason = await h.Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), CancellationToken.None);
        sw.Stop();

        Assert.NotNull(reason);
        Assert.Contains("held.log", reason);
        Assert.Contains("未排空", reason);
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "fresh.txt")), "能推的照常推");
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "held.log")));
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"持续失败不该耗完 30 秒预算（实际 {sw.ElapsedMilliseconds}ms）：{reason}");
    }

    // ========================= R3F-02 对端清单里的目录联接 =========================

    /// <summary>备机目标目录里有一个目录联接（低权用户 mklink /J 即可）：主侧比对必须像本地扫描一样「跳过并报告」它，
    /// 对端清单因此仍然完整——删除传播不暂停、偏差检测与校验可用；联接之下的东西不动。</summary>
    [Fact]
    public async Task R3F02_主推_对端目标目录里有目录联接_清单仍完整_删除传播不暂停_偏差校验可用()
    {
        await using var h = new Harness();
        h.Write("keep.txt", "keep", T0);
        h.Write("doomed.txt", "doomed", T0);
        var job = h.Job();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "doomed.txt")));

        h.Peer.PutLink(Path.Combine(h.Dest, "link"));                                   // 对端的目录联接
        h.Peer.PutFile(Path.Combine(h.Dest, "link", "outside.txt"), "not ours", T0);   // 联接指向的内容
        File.Delete(Path.Combine(h.Src, "doomed.txt"));                                 // 源端删掉一个同步过的文件

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var st = h.Provider.GetStatus(job.Id);
        Assert.Equal("CaughtUp", st.State);
        Assert.DoesNotContain("扫描不完整", st.Lag);
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "doomed.txt")), "对端联接不得让删除传播暂停");
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "link", "outside.txt")), "联接之下的东西不动");
        Assert.Equal(0, h.Peer.DirDeleteCalls);
        var evt = await h.WaitForEventAsync(m => m.Contains("重解析点") && m.Contains("link"), TimeSpan.FromSeconds(3));
        Assert.Contains("对端", evt); // 与本地扫描跳过重解析点的告警同一条通道

        // 偏差检测 / 手动校验：不再因为对端有联接而返回「未知」
        var divergent = await h.Provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None);
        Assert.NotNull(divergent);
        Assert.Empty(divergent!);
        var verify = await h.Provider.GetVerifyDifferencesAsync(job, CancellationToken.None);
        Assert.NotNull(verify);
        Assert.Empty(verify!);
    }

    /// <summary>主端源目录里有一个目录联接：备侧对账不再恒「不完整 → 同步中断」，备拉追平可达；联接不被拉到本地。
    /// 备侧对账只标记不拉取：先确认对账没有因联接报「不完整」，再由 CatchUp 拉取并确认追平。</summary>
    [Fact]
    public async Task R3F02_备侧_主端源目录里有目录联接_对账一致_追平可达_联接不拉()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = srcRoot;
        job.Settings[FileSyncSettings.KeyDestDir] = dest;
        h.Peer.PutFile(Path.Combine(srcRoot, "ok.txt"), "ok", T0);
        h.Peer.PutLink(Path.Combine(srcRoot, "link"));
        h.Peer.PutFile(Path.Combine(srcRoot, "link", "secret.txt"), "beyond the root", T0);

        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        // 对账完成且不因联接而「同步中断：对账不完整」（报的是「落后」：ok.txt 尚未收到，主端推送/拉取负责补齐）
        Assert.True(await h.UntilAsync(() =>
        {
            var st = h.Provider.GetStatus(job.Id);
            return st.State != "Syncing" || st.Lag.Contains("落后");
        }, TimeSpan.FromSeconds(10)), $"首次对账应有结果（实际 {h.Provider.GetStatus(job.Id).State} / {h.Provider.GetStatus(job.Id).Lag}）");
        Assert.Null(h.Provider.GetStatus(job.Id).LastError);

        Assert.True(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(dest, "ok.txt")));
        Assert.False(Directory.Exists(Path.Combine(dest, "link")), "主端的目录联接不得被拉到本地");
        Assert.False(Directory.Exists(Path.Combine(dest, "link", "secret.txt")));
    }

    // ========================= R3F-03 完全镜像不直接删来历不明文件 =========================

    /// <summary>回切场景：A 主宕机前最后几秒新建的 order-1024.pdf 没推出去；B（新主）执行完全镜像。
    /// 直接删掉 A 上唯一一份就是丢数据——必须先搬进对端的冲突隔离目录（与分叉隔离同一通道）再清除，并在结果里列出。</summary>
    [Fact]
    public async Task R3F03_完全镜像_来历不明文件先隔离到对端冲突目录再清除_结果里列出()
    {
        await using var h = new Harness();
        h.Write("a.txt", "A", T0);
        var job = h.Job();
        var order = Path.Combine(h.Dest, "order-1024.pdf");
        h.Peer.PutFile(order, "order placed seconds before the crash", T0);

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.Has(order), "周期比对不动来历不明文件");
        var note = h.Provider.GetStatus(job.Id).Lag;
        Assert.Contains("请先人工核对", note);                      // 文案引导先核对
        Assert.DoesNotContain("确认源端为权威后执行", note);          // 不再把「清除」说成推荐动作

        Assert.Null(await h.Provider.FullMirrorAsync(job, CancellationToken.None));
        Assert.False(h.Peer.Has(order));                            // 原位置清除
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("order placed seconds before the crash", h.Peer.Text(quarantined)); // 那一版没有丢
        Assert.Equal(1, h.Peer.MoveCalls);
        Assert.Equal(0, h.Peer.ReadCalls); // 有对端改名原语：隔离不经过网络（不下载再回传）
        Assert.Matches($@"{FileSyncSettings.ConflictDirName}\\\d{{8}}_\d{{6}}\\order-1024\.pdf$", quarantined);
        var evt = await h.WaitForEventAsync(m => m.Contains("order-1024.pdf") && m.Contains("隔离"), TimeSpan.FromSeconds(3));
        Assert.Contains("来历不明", evt);
        Assert.Contains("order-1024.pdf", h.Provider.GetStatus(job.Id).Lag); // 结果（状态）里列出
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 隔离目录是保留目录：不被当成多余项、不被同步
        Assert.True(h.Peer.Has(quarantined));
    }

    // ========================= FIL-15 残留：对端目标盘余量预检 =========================

    /// <summary>推送前经 GET /disk 预检对端目标盘：待推总量放不下时整轮不推、如实报错并发事件；空间恢复后下一轮自动重推。
    /// 此前只有「PUT 写不进去」这一种事后报错，一半文件落盘、一半失败，镜像被撕裂。</summary>
    [Fact]
    public async Task FIL15_对端目标盘空间不足_整轮不推_如实报告并告警_空间恢复后自动重推()
    {
        await using var h = new Harness();
        h.Write("big.bin", new string('x', 3 * 1024 * 1024), T0);
        var job = h.Job();
        h.Peer.DiskSpace = new PeerDiskSpace(1024 * 1024, 10L * 1024 * 1024 * 1024); // 对端只剩 1MB

        var err = await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);

        Assert.Contains("目标盘空间不足", err);
        Assert.Equal(0, h.Peer.PushCalls);
        Assert.Equal("Error", h.Provider.GetStatus(job.Id).State);
        var evt = await h.WaitForEventAsync(m => m.Contains("目标盘空间不足"), TimeSpan.FromSeconds(3));
        Assert.NotEqual("", evt);

        h.Peer.DiskSpace = new PeerDiskSpace(10L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.True(h.Peer.Has(Path.Combine(h.Dest, "big.bin")));
    }

    // ========================= CORE2-28 隔离事件按轮聚合 =========================

    /// <summary>一轮比对隔离几十个分叉写入：事件必须汇总成一条（带数量与样例），不逐文件刷事件日志与告警链。</summary>
    [Fact]
    public async Task CORE2_28_一轮隔离大量分叉写入_事件汇总成一条_不逐文件刷()
    {
        await using var h = new Harness();
        var job = h.Job();
        const int n = 40;
        for (var i = 0; i < n; i++) h.Write($"d\\f{i}.bin", $"v1-{i}", T0);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        for (var i = 0; i < n; i++) h.Peer.PutFile(Path.Combine(h.Dest, "d", $"f{i}.bin"), $"v2-on-old-primary-{i}", T0.AddMinutes(5));
        for (var i = 0; i < n; i++) h.Write($"d\\f{i}.bin", $"v3-local-{i}", T0.AddMinutes(10));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var summary = await h.WaitForEventAsync(m => m.Contains("本轮比对隔离了"), TimeSpan.FromSeconds(3));
        Assert.Contains($"{n} 个对端文件", summary);
        await Task.Delay(400); // 事件经线程池异步发出：等队列排空
        var perFile = h.Events.Count(e => e.Message.Contains("已隔离到") && !e.Message.Contains("本轮比对"));
        Assert.Equal(0, perFile);
        Assert.Equal(1, h.Events.Count(e => e.Message.Contains("本轮比对隔离了")));
        // 数的是文件而不是「路径含冲突目录名」：隔离目录节点本身（_HotHA_冲突文件\<时间>\d\）也在对端清单里
        Assert.Equal(n, h.Peer.PeerPaths.Count(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null));
    }

    // ========================= R3F-04 / R3F-05：无基线不等于旧副本 =========================

    private static byte[] MakeBytes(long size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>备侧台账只在对账时登记：原主宕机前刚推过来的文件没有基线。升主后推送时若按「对端比我新才隔离」的时间口径，
    /// 原主留在对端的那个较旧、不同的版本（它没来得及推出去的最后一版）就被静默覆盖。台账已有别的记录时，
    /// 无基线且版本不同一律先隔离。</summary>
    [Fact]
    public async Task R3F04_台账有记录但此文件无基线_对端那一版与本机不同且更旧_覆盖前仍先隔离()
    {
        await using var h = new Harness();
        var data = h.Root.Dir("data"); // 两节点同路径：SourceDir == DestDir
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = data;
        job.Settings[FileSyncSettings.KeyDestDir] = data;
        var seed = new FingerprintStore(job.Id, data, h.Root.Dir("cfg")); // 备侧台账：对账登记过 y.dat，没有 x.bin
        seed.MarkSynced("y.dat", 1, T0, T0);
        seed.Flush();
        Write(data, "x.bin", "V3-local", T0.AddMinutes(10));
        Write(data, "y.dat", "Y", T0);
        h.Peer.PutFile(Path.Combine(data, "x.bin"), "V2-unsynced-write-of-old-primary", T0.AddMinutes(5)); // 比本机旧、与本机不同
        h.Peer.PutFile(Path.Combine(data, "y.dat"), "Y", T0);

        await h.Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None); // 升主
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("V2-unsynced-write-of-old-primary", h.Peer.Text(quarantined)); // 原主没来得及推出去的那一版没有丢
        Assert.Equal("V3-local", h.Peer.Text(Path.Combine(data, "x.bin")));
    }

    /// <summary>全新台账（首次全量）：目标端的存量副本都是「无基线且与本机不同」，一律隔离会把整棵目标树复制进冲突目录——
    /// 这时才看新旧：旧副本直接覆盖，比本机新的才隔离。</summary>
    [Fact]
    public async Task R3F04_全新台账_存量旧副本按新旧判定_不隔离_比本机新的仍隔离()
    {
        await using var h = new Harness();
        h.Write("older.txt", "v3", T0);
        h.Write("newer.txt", "v3", T0);
        var job = h.Job();
        h.Peer.PutFile(Path.Combine(h.Dest, "older.txt"), "stale copy", T0.AddMinutes(-30));
        h.Peer.PutFile(Path.Combine(h.Dest, "newer.txt"), "edited on target", T0.AddMinutes(30));

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        Assert.Equal("v3", h.Peer.Text(Path.Combine(h.Dest, "older.txt")));
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) is not null);
        Assert.Equal("edited on target", h.Peer.Text(quarantined));
    }

    /// <summary>备拉向同一口径（R3F-05）：本地那一版与主端当前版本不同且无基线——即使不比主端新，也不能断定它只是旧副本，先隔离。</summary>
    [Fact]
    public async Task R3F05_备拉_本地那一版与主端不同且无基线_即使不比主端新也先隔离()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = srcRoot;
        job.Settings[FileSyncSettings.KeyDestDir] = dest;
        var seed = new FingerprintStore(job.Id, srcRoot, h.Root.Dir("cfg"));
        seed.MarkSynced("y.dat", 1, T0, T0);
        seed.Flush();
        Write(dest, "x.bin", "local-edit-older-than-primary", T0);
        Write(dest, "y.dat", "Y", T0);
        h.Peer.PutFile(Path.Combine(srcRoot, "x.bin"), "primary-version", T0.AddMinutes(5));
        h.Peer.PutFile(Path.Combine(srcRoot, "y.dat"), "Y", T0);

        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.True(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None));

        Assert.Equal("primary-version", File.ReadAllText(Path.Combine(dest, "x.bin")));
        var quarantined = Directory.GetFiles(dest, "x.bin", SearchOption.AllDirectories)
            .Single(p => p.Contains(FileSyncSettings.ConflictDirName));
        Assert.Equal("local-edit-older-than-primary", File.ReadAllText(quarantined)); // 备机上的那一版没有静默丢失
    }

    // ========================= R3F-06 续传前提被证伪 =========================

    /// <summary>半成品是旧版本的前缀（头 1MB 与本版本相同、中段不同）：续传拼出的内容与全文件哈希必不符、对端回 400。
    /// 此后半成品已不是续传资产而是永久失败的前提——清掉它，整传一次，而不是进单文件退避后每轮原样再失败。</summary>
    [Fact]
    public async Task R3F06_续传被对端拒收_清掉对端半成品后整传一次_文件最终到位()
    {
        await using var h = new Harness();
        var job = h.Job();
        var data = MakeBytes(12L * 1024 * 1024 + 77, 21);
        var path = Path.Combine(h.Src, "big.bin");
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, T0);
        var head = new byte[ResumePolicy.HeadBytes];
        Array.Copy(data, head, head.Length);
        h.Peer.Parts[Path.GetFullPath(Path.Combine(h.Dest, "big.bin"))] = new PeerPartStat(5L * 1024 * 1024, HexCompat.ToHexString(HashCompat.Sha256HashData(head)));
        h.Peer.RejectResumeOnce = true;

        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 现况：返回「SHA256 校验失败」的退避错误

        Assert.Equal(data, h.Peer.Bytes(Path.Combine(h.Dest, "big.bin")));
        Assert.Equal(2, h.Peer.PushCalls);                 // 续传一次（被拒）+ 整传一次
        Assert.Contains(h.Peer.Log, l => l == "delete");   // 清掉了对端半成品
        Assert.False(h.Peer.Parts.ContainsKey(Path.GetFullPath(Path.Combine(h.Dest, "big.bin"))));
    }

    // ========================= CORE2-29 / R3F-16：增量路径的大小写改名 =========================

    /// <summary>
    /// 服务端 /stat 回报磁盘真实大小写（CORE2-29）后，增量路径的「仅大小写不同改名」分支从死代码变为可达——
    /// 它删旧名必须走分叉保护（R3F-16）：对端那份旧名文件在上次同步之后被改过（原主任期内没同步出去的写入）时，
    /// 先隔离再删再落新名，而不是直接删掉。变更经测试钩子直达增量路径（丢删除事件、只剩 Upsert 的形状）。
    /// </summary>
    [Fact]
    public async Task CORE2_29_增量路径大小写改名_旧名文件被改过_先隔离再删再落新名()
    {
        await using var h = new Harness();
        h.Write("Name.TXT", "v1", T0);
        var job = h.Job(watcher: false); // 事件由测试钩子注入，不经 Watcher
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        h.Peer.PutFile(Path.Combine(h.Dest, "Name.TXT"), "peer-fork-v2", T0.AddMinutes(5)); // 对端改过（分叉）
        File.Delete(Path.Combine(h.Src, "Name.TXT"));                                      // 本地大小写改名 + 新内容
        h.Write("name.txt", "v3-local", T0.AddMinutes(10));
        h.Provider.RecordChangeForTests(job.Id, "name.txt", ChangeKind.Upsert);

        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "name.txt")) == "v3-local", TimeSpan.FromSeconds(12)),
            $"新名内容应到达对端（实际 {h.Peer.Text(Path.Combine(h.Dest, "name.txt"))}）");

        // 旧名那一版（对端分叉写入）进了冲突隔离目录，没有被静默删掉
        var quarantined = h.Peer.PeerPaths.Single(p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) == "peer-fork-v2");
        Assert.EndsWith("Name.TXT", quarantined, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>大小写改名的旧名文件来历不明（台账没有基线，比如对端被人手工放过一个同名文件）：
    /// 不推也不删——推送会落在同一路径上把它的内容覆盖掉；按「来历不明」经事件上报。</summary>
    [Fact]
    public async Task CORE2_29_增量路径大小写改名_旧名文件来历不明_不推不删并上报()
    {
        await using var h = new Harness();
        h.Write("data.bin", "seed", T0);
        var job = h.Job(watcher: false);
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        var stranger = Path.Combine(h.Dest, "Strange.INI");
        h.Peer.PutFile(stranger, "not ours", T0); // 对端手工放的：台账无记录
        h.Write("strange.ini", "ours", T0);
        h.Provider.RecordChangeForTests(job.Id, "strange.ini", ChangeKind.Upsert);
        var evt = await h.WaitForEventAsync(m => m.Contains("来历不明"), TimeSpan.FromSeconds(12));

        Assert.NotEqual("", evt); // 增量路径的来历不明走事件通道上报（事件里列的是相对路径）
        Assert.Contains("strange.ini", evt);
        Assert.Equal("not ours", h.Peer.Text(stranger)); // 没被覆盖也没被删
        Assert.DoesNotContain(h.Peer.PeerPaths, p => p.Contains(FileSyncSettings.ConflictDirName) && h.Peer.Text(p) == "not ours");
    }

    // ========================= R3F-07 等待低峰窗口期间的增量 =========================

    /// <summary>窗口外只推迟初始全量：运行中的增量变更照常同步（状态文案与设计如此）——此前等待期一拍整体跳过，十几个小时一个文件都不推。</summary>
    [Fact]
    public async Task R3F07_低峰窗口外_运行中的增量变更照常同步_初始全量仍等窗口()
    {
        await using var h = new Harness();
        h.Write("initial.txt", "part of the initial full set", T0);
        var job = h.Job(watcher: true);
        var start = DateTime.Now.AddMinutes(10);
        job.Settings[FileSyncSettings.KeyInitialSyncWindow] = start.ToString("HH:mm:ss") + "-" + start.AddMinutes(5).ToString("HH:mm:ss");

        Assert.NotNull(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 已排期
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "initial.txt")));

        h.Write("increment.txt", "written while waiting", T0);
        Assert.True(await h.UntilAsync(() => h.Peer.Text(Path.Combine(h.Dest, "increment.txt")) == "written while waiting", TimeSpan.FromSeconds(12)),
            "等待低峰窗口期间，运行中的增量变更应照常同步");
        Assert.False(h.Peer.Has(Path.Combine(h.Dest, "initial.txt"))); // 初始全量仍在等窗口
        Assert.False(NodeStateStore.GetInitialSyncDone(job.Id));
        Assert.Contains("业务低峰窗口", h.Provider.GetStatus(job.Id).Lag); // 状态仍如实显示等待窗口，而不是「已追平」
    }

    // ========================= R3F-10 / R3F-14 备侧 =========================

    /// <summary>备拉遇到一轮内的瞬时列举失败（主端扫描期间创建又删除了一个目录）：隔一拍重试一轮，而不是立即判「未能在预算内追平」。</summary>
    [Fact]
    public async Task R3F10_备拉遇到瞬时的子目录列举失败_隔一拍重试_不再立即判未追平()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = srcRoot;
        job.Settings[FileSyncSettings.KeyDestDir] = dest;
        h.Peer.PutDir(Path.Combine(srcRoot, "sub"));
        h.Peer.PutFile(Path.Combine(srcRoot, "sub", "a.txt"), "a", T0);
        h.Peer.PutFile(Path.Combine(srcRoot, "root.txt"), "r", T0);
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);

        h.Peer.FailListOnceDirs[Path.GetFullPath(Path.Combine(srcRoot, "sub"))] = null; // 第一次列举失败，第二次正常
        Assert.True(await h.Provider.CatchUpAsync(job, TimeSpan.FromSeconds(20), CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(dest, "sub", "a.txt")));
    }

    /// <summary>备节点落后时延迟不能是 0：回切门控与告警都看它。备侧对账只标记不拉取（拉取由 CatchUp/主端推送负责），
    /// 主端有而本地没有的文件会一直呈「落后」——延迟从运行时启动时刻起算（从未「与主端一致」过），不能按「无待处理变更」算成 0。</summary>
    [Fact]
    public async Task CORE2_15_备节点落后时LagSeconds不为零()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = srcRoot;
        job.Settings[FileSyncSettings.KeyDestDir] = dest;
        job.Settings[FileSyncSettings.KeyScanIntervalSec] = "2";
        h.Peer.PutFile(Path.Combine(srcRoot, "a.txt"), "a", T0); // 主端有、本地没有：对账恒「落后 1 项」
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).Lag.Contains("落后 1 项"), TimeSpan.FromSeconds(10)),
            $"首次对账应报告落后（实际 {h.Provider.GetStatus(job.Id).State} / {h.Provider.GetStatus(job.Id).Lag}）");
        await Task.Delay(2500); // 再过一次对账：仍落后，延迟不被「落后着的对账」归零

        var st = h.Provider.GetStatus(job.Id);
        Assert.Equal("Syncing", st.State);
        Assert.True(st.LagSeconds > 0, $"落后着的任务延迟不应为 0（实际 {st.LagSeconds}）");
    }

    /// <summary>已追平的任务做周期对账时不得把状态翻成「对账中…」：大树对账数十秒，引擎「全部追平」门控抽样到这一段就会误判。
    /// 本地预置与主端一致的 a.txt（备侧对账只标记不拉取），首次对账即「与主端一致」。</summary>
    [Fact]
    public async Task R3F14_已追平的备侧任务做周期对账_状态不翻成Syncing()
    {
        await using var h = new Harness();
        var srcRoot = Path.Combine(h.Root.Path, "peer-src");
        var dest = h.Root.Dir("dest");
        var job = h.Job();
        job.Settings[FileSyncSettings.KeySourceDir] = srcRoot;
        job.Settings[FileSyncSettings.KeyDestDir] = dest;
        job.Settings[FileSyncSettings.KeyScanIntervalSec] = "1";
        h.Peer.PutFile(Path.Combine(srcRoot, "a.txt"), "a", T0);
        Write(dest, "a.txt", "a", T0); // 与主端一致：首次对账即 CaughtUp
        h.Peer.SlowListDirs[Path.GetFullPath(srcRoot)] = 1500; // 每次对账 1.5 秒
        await h.Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.True(await h.UntilAsync(() => h.Provider.GetStatus(job.Id).State == "CaughtUp", TimeSpan.FromSeconds(15)));

        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            var st = h.Provider.GetStatus(job.Id);
            seen.Add(st.State + "|" + st.Lag);
            await Task.Delay(100);
        }
        Assert.DoesNotContain(seen, s => s.Contains("Syncing") || s.Contains("对账中")); // 期间至少经历两三次周期对账
        Assert.Contains(seen, s => s.StartsWith("CaughtUp") && s.Contains("最近接收") || s.Contains("本次运行尚未收到"));
    }

    // ========================= CORE2-14 / 16 / 18 / 20 =========================

    /// <summary>初始全量跨过了监控循环的首拍：它结束后循环不得原样再扫一遍（大目录首同步的扫描与对端列举 IO 翻倍）。</summary>
    [Fact]
    public async Task CORE2_14_初始全量耗时超过一拍_结束后不紧接着再扫一遍()
    {
        await using var h = new Harness();
        h.Write("a.txt", "a", T0);
        var job = h.Job(watcher: false);
        h.Peer.SlowListDirs[Path.GetFullPath(h.Dest)] = 800;
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Task.Delay(2500);
        Assert.Equal(1, h.Peer.ListCalls); // 只列举过初始全量那一次
    }

    /// <summary>同一新目录下的多个文件只建一次目录：逐文件 mkdir 在百万小文件的首同步里就是百万次多余的 HTTP 往返。</summary>
    [Fact]
    public async Task CORE2_16_同一新目录下的多个文件_只建一次目录_不逐文件mkdir往返()
    {
        await using var h = new Harness();
        for (var i = 0; i < 5; i++) h.Write($"d\\f{i}.txt", "x" + i, T0);
        var job = h.Job();
        Assert.Null(await h.Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(5, h.Peer.PushCalls);
        Assert.Equal(1, h.Peer.MkdirCalls);
    }

    /// <summary>某一层枚举失败时告警里要有目录与原因：只返回 Complete=false 的话，用户看到的只有「已暂停删除传播」。</summary>
    [Fact]
    public async Task CORE2_18_子目录枚举失败_告警里报出目录与原因()
    {
        await using var h = new Harness();
        h.Write("sub\\a.txt", "a", T0);
        h.Write("ok.txt", "ok", T0);
        var sub = Path.Combine(h.Src, "sub");
        var yields = 0;
        var warnings = new List<string>();
        // 扫到子目录的那一次让出钩子里把它删掉：父层列举看到了它，轮到枚举它时已不在
        var (items, complete) = await MirrorScanner.ScanLocalAsync(h.Src, Array.Empty<string>(), null, true, CancellationToken.None,
            yield: _ =>
            {
                if (Interlocked.Increment(ref yields) == 2) Directory.Delete(sub, true);
                return Task.CompletedTask;
            },
            onWarning: warnings.Add);

        Assert.False(complete);
        var warning = Assert.Single(warnings);
        Assert.Contains(sub, warning);
        Assert.Contains("枚举失败（", warning);
        Assert.Contains("DirectoryNotFoundException", warning);
    }

    /// <summary>任务 Id 被拼进台账文件名：含路径分隔符 / `..` / 冒号的 Id 会让台账越出 filesync 目录或写到别处——校验拒绝；绕过校验时台账仍不越界。</summary>
    [Fact]
    public void CORE2_20_任务Id含路径分隔符或冒号_校验拒绝_台账不越出filesync目录()
    {
        var h = new Harness();
        try
        {
            h.Write("a.txt", "a", T0);
            foreach (var bad in new[] { "..\\..\\evil", "a/b", "a:b", ".", "..", "", "任务 一" })
            {
                var job = h.Job();
                job.Id = bad;
                var err = h.Provider.ValidateSettings(job, onPrimary: true);
                Assert.True(err is not null && err.Contains("任务 Id"), $"Id「{bad}」应被拒绝：{err}");
                Assert.Contains("任务 Id", Assert.Single(FileSyncProvider.ValidateJobSet(new[] { job })));
            }
            var good = h.Job();
            Assert.Null(h.Provider.ValidateSettings(good, onPrimary: true));

            // 纵深防御：绕过校验直接建台账，文件仍落在 filesync 目录里
            var baseDir = h.Root.Dir("cfg-fp");
            var store = new FingerprintStore("..\\..\\evil", h.Src, baseDir);
            store.MarkDir("d");
            store.Flush();
            var files = Directory.GetFiles(Path.Combine(baseDir, "filesync"));
            var file = Assert.Single(files);
            // 安全属性是「不越出 filesync 目录、文件名不含路径分隔符」——清洗后的名字里有 ".." 子串并不是穿越
            Assert.Equal(Path.Combine(baseDir, "filesync"), Path.GetDirectoryName(file));
            Assert.DoesNotContain(Path.DirectorySeparatorChar, Path.GetFileName(file));
            Assert.Equal(new[] { "filesync" }, Directory.GetFileSystemEntries(baseDir).Select(Path.GetFileName));
        }
        finally
        {
            h.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>防抖计时用单调时钟并可注入：墙钟被 NTP 步进回拨时出队判定与 10 秒上限同时失效。</summary>
    [Fact]
    public void CORE2_17_防抖计时用单调时钟_注入时间戳可确定性出队()
    {
        long clock = 0; // Stopwatch 刻度
        var acc = new ChangeAccumulator { ClockForTests = () => Volatile.Read(ref clock) };
        acc.Record("a.txt", ChangeKind.Upsert);
        clock = Stopwatch.Frequency * 2;
        Assert.Empty(acc.FlushIfQuiet());   // 静默窗（3 秒）未满
        clock = Stopwatch.Frequency * 3;
        Assert.Equal("a.txt", Assert.Single(acc.FlushIfQuiet()).RelativePath);

        acc.Record("hot.log", ChangeKind.Upsert); // 持续有事件：静默窗永远不满，但自首见满 10 秒强制出队
        var first = clock;
        for (var i = 1; i <= 9; i++)
        {
            clock = first + Stopwatch.Frequency * i;
            acc.Record("hot.log", ChangeKind.Upsert);
            Assert.Empty(acc.FlushIfQuiet());
        }
        clock = first + Stopwatch.Frequency * 10;
        Assert.Equal("hot.log", Assert.Single(acc.FlushIfQuiet()).RelativePath);
    }

    private static void Write(string dir, string rel, string content, DateTime mtimeUtc)
    {
        var path = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, mtimeUtc);
    }
}
