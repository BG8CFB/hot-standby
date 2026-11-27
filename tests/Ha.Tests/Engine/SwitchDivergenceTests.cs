using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 回切偏差校验三层测试：
/// ① MirrorScanner.SwitchDivergentFiles 纯函数（多余/更新/滞后/一致的判定边界）；
/// ② FileSyncProvider.GetSwitchDivergentFilesAsync 真实扫描（主视角与备视角）；
/// ③ 引擎门控（手动倒换被偏差阻断 / --force 越过 / 自动回切被阻断）。
/// 端口 25450/25451（避开既有类）。
/// </summary>
[Collection("EnvSensitive")] // ②用 SyncRuntime.Configure（进程级 ambient）：与 FileSyncTests 等同串行（并行会互相清空 Transfer 造成假失败）
public class SwitchDivergenceTests : IAsyncLifetime
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-dv-{Guid.NewGuid():N}");
    private readonly string? _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    // 每个用例独占一份 node-state / token：引擎经 HOTHA_CONFIG_DIR 解析它们，LastEpoch 从 0 起、不与其它类共享
    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldCfgDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
        await Task.CompletedTask;
    }

    // ========================= ① 纯函数 =========================

    private static readonly DateTime T0 = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

    private static LocalFileInfo L(string rel, bool dir = false, long size = 10, DateTime? mtime = null) =>
        new(rel, dir, size, mtime ?? T0);

    private static RemoteFileInfo R(string root, string rel, bool dir = false, long size = 10, DateTime? mtime = null) =>
        new(Path.Combine(root, rel), dir, size, mtime ?? T0);

    [Fact]
    public void 纯函数_被动侧多余与更新计入_滞后与一致不计()
    {
        var root = @"D:\peer";
        var active = new List<LocalFileInfo>
        {
            L("same.txt", size: 10),                                        // 一致
            L("lagging-on-passive.txt", size: 10),                          // 被动侧更旧=常规滞后
            L("newer-on-passive.txt", size: 10),                            // 被动侧较新
            L("same-mtime-diff-size.txt", size: 10),                        // mtime 同 size 异=不可判
            L("dir-a", dir: true)
        };
        var passive = new List<RemoteFileInfo>
        {
            R(root, "same.txt", size: 10),
            R(root, "lagging-on-passive.txt", size: 10, mtime: T0.AddSeconds(-5)),   // 更旧 → 不计
            R(root, "newer-on-passive.txt", size: 10, mtime: T0.AddSeconds(5)),      // 更新 → 计
            R(root, "same-mtime-diff-size.txt", size: 99),                           // 不可判 → 保守计
            R(root, "orphan.txt", size: 5),                                          // 多余 → 计
            R(root, "dir-a", dir: true),                                             // 目录不计
            R(root, "dir-empty", dir: true)                                          // 多余目录不计
        };

        var d = MirrorScanner.SwitchDivergentFiles(active, passive, root);

        Assert.Contains("newer-on-passive.txt", d);
        Assert.Contains("same-mtime-diff-size.txt", d);
        Assert.Contains("orphan.txt", d);
        Assert.Equal(3, d.Count); // lagging/same/目录 均不计
    }

    [Fact]
    public void 纯函数_对偶重载_备侧视角同语义()
    {
        var activeRoot = @"D:\src";
        var active = new List<RemoteFileInfo>
        {
            R(activeRoot, "a.txt", size: 10),
            R(activeRoot, "b.txt", size: 10, mtime: T0)
        };
        var passive = new List<LocalFileInfo>
        {
            L("a.txt", size: 10),                         // 一致
            L("b.txt", size: 10, mtime: T0.AddSeconds(3)),// 本地（被动侧）更新 → 计
            L("extra.txt", size: 1)                       // 本地多余 → 计
        };

        var d = MirrorScanner.SwitchDivergentFiles(active, passive, activeRoot);

        Assert.Equal(new[] { "b.txt", "extra.txt" }, d.OrderBy(x => x).ToArray());
    }

    // ========================= ② Provider 真实扫描 =========================

    /// <summary>轻量假传输：字典文件系统（支持列举/推送/删除/Stat——校验日志与偏差扫描所需全语义）。</summary>
    private sealed class ListOnlyTransfer : ISyncTransfer
    {
        private sealed class Entry { public long Size; public DateTime MtimeUtc; }
        private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);

        public void Put(string path, long size, DateTime mtimeUtc) => _files[Path.GetFullPath(path)] = new Entry { Size = size, MtimeUtc = mtimeUtc };
        public int Count => _files.Count;

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
        {
            var fi = new FileInfo(localPath);
            _files[Path.GetFullPath(remotePath)] = new Entry { Size = fi.Length, MtimeUtc = fi.LastWriteTimeUtc };
            return Task.CompletedTask;
        }
        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
            => Task.FromResult(_files.TryGetValue(Path.GetFullPath(remotePath), out var e)
                ? new RemoteFileInfo(Path.GetFullPath(remotePath), false, e.Size, e.MtimeUtc)
                : null);
        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) => Task.FromResult(
            _files
                .Where(kv => kv.Key.StartsWith(remoteDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .Select(kv => new RemoteFileInfo(kv.Key, IsDirectory: false, kv.Value.Size, kv.Value.MtimeUtc))
                .ToList());
        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
        {
            _files.Remove(Path.GetFullPath(remotePath));
            return Task.CompletedTask;
        }
        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) => Task.CompletedTask;
    }

    private static SyncJobDefinition Job(string src, string dst) => new()
    {
        Name = "偏差测试",
        Settings = new Dictionary<string, string>
        {
            [FileSyncSettings.KeySourceDir] = src,
            [FileSyncSettings.KeyDestDir] = dst
        }
    };

    private static SyncJobDefinition JobWithId(string src, string dst, string id) => new()
    {
        Id = id,
        Name = "偏差测试",
        Settings = new Dictionary<string, string>
        {
            [FileSyncSettings.KeySourceDir] = src,
            [FileSyncSettings.KeyDestDir] = dst
        }
    };

    [Fact]
    public async Task Provider主视角_对端多余与更新文件被检出_一致与滞后不计()
    {
        using var src = new TempDir("dv-push-src");
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-dv-peer-" + Guid.NewGuid().ToString("N")[..8]);
        var t = new ListOnlyTransfer();
        var job = Job(src.Path, peerRoot);

        var now = DateTime.UtcNow.AddSeconds(-100);
        File.WriteAllText(Path.Combine(src.Path, "same.txt"), "12345");
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "same.txt"), now);
        File.WriteAllText(Path.Combine(src.Path, "lagged.txt"), "12345"); // 对端更旧 → 常规滞后
        File.SetLastWriteTimeUtc(Path.Combine(src.Path, "lagged.txt"), now);

        t.Put(Path.Combine(peerRoot, "same.txt"), 5, now);                       // 一致
        t.Put(Path.Combine(peerRoot, "lagged.txt"), 5, now.AddSeconds(-30));     // 对端更旧 → 不计
        t.Put(Path.Combine(peerRoot, "orphan.txt"), 3, now);                     // 对端多余 → 计
        t.Put(Path.Combine(peerRoot, "tampered.txt"), 3, now.AddSeconds(30));    // 对端更新 → 计

        var provider = new FileSyncProvider(src.StateDir);
        SyncRuntime.Configure(t, "10.0.0.2", "node-a");
        try
        {
            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            var d = await provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None);
            Assert.NotNull(d);
            Assert.Equal(2, d!.Count);
            Assert.Contains("orphan.txt", d);
            Assert.Contains("tampered.txt", d);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task Provider备视角_本地多余与更新文件被检出_传输未配置返回null()
    {
        using var dst = new TempDir("dv-pull-dst");
        var srcRoot = Path.Combine(Path.GetTempPath(), "hotstandby-dv-src-" + Guid.NewGuid().ToString("N")[..8]);
        var t = new ListOnlyTransfer();
        // 备视角：SourceDir=对端权威目录（假传输承载），DestDir=本地镜像目录（真实临时目录）——
        // Standby 运行时 LocalRoot=DestDir（本地扫描）、RemoteRoot=SourceDir（对端扫描）
        var job = Job(srcRoot, dst.Path);

        var now = DateTime.UtcNow.AddSeconds(-100);
        File.WriteAllText(Path.Combine(dst.Path, "same.txt"), "12345");
        File.SetLastWriteTimeUtc(Path.Combine(dst.Path, "same.txt"), now);
        File.WriteAllText(Path.Combine(dst.Path, "outage-write.txt"), "9"); // 故障窗口写入（本地更新）→ 计
        File.SetLastWriteTimeUtc(Path.Combine(dst.Path, "outage-write.txt"), now.AddSeconds(50));

        t.Put(Path.Combine(srcRoot, "same.txt"), 5, now);                          // 一致
        t.Put(Path.Combine(srcRoot, "pending-push.txt"), 5, now.AddSeconds(20));   // 对端更新=待拉取 → 不计

        var provider = new FileSyncProvider(dst.StateDir);
        SyncRuntime.Configure(t, "10.0.0.1", "node-b");
        try
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var d = await provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None);
            Assert.NotNull(d);
            Assert.Single(d);
            Assert.Contains("outage-write.txt", d);

            // 传输通道未配置 → null（未知=阻断语义的信号源）
            SyncRuntime.Configure(null, null, null);
            var d2 = await provider.GetSwitchDivergentFilesAsync(job, CancellationToken.None);
            Assert.Null(d2);
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
        }
    }

    [Fact]
    public async Task 校验日志_主推全量比对后落盘verify文件_来历不明未删与镜像删除分别计数()
    {
        using var src = new TempDir("vl-src");
        var baseDir = Path.Combine(Path.GetTempPath(), "hotstandby-vl-base-" + Guid.NewGuid().ToString("N")[..8]);
        var peerRoot = Path.Combine(Path.GetTempPath(), "hotstandby-vl-peer-" + Guid.NewGuid().ToString("N")[..8]);
        var t = new ListOnlyTransfer();
        var job = JobWithId(src.Path, peerRoot, "verify-job-1");

        File.WriteAllText(Path.Combine(src.Path, "a.txt"), "A");
        File.WriteAllText(Path.Combine(src.Path, "b.txt"), "B");
        // 对端孤儿：目标端有、源端没有、台账里也没有 = 来历不明，比对只计数不删（FIL-07）
        t.Put(Path.Combine(peerRoot, "orphan.txt"), 3, DateTime.UtcNow);

        var provider = new FileSyncProvider(baseDir);
        SyncRuntime.Configure(t, "10.0.0.2", "node-a");
        try
        {
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);

            var verifyPath = Path.Combine(baseDir, "logs", "verify-verify-job-1.log");
            Assert.True(File.Exists(verifyPath), $"校验日志应存在: {verifyPath}");
            var content = File.ReadAllText(verifyPath);
            Assert.Contains("[Verify]", content);
            Assert.Contains("模式=主推", content);
            Assert.Contains("结果=成功", content);
            Assert.Contains("推送=2/2", content);
            Assert.Contains("本地=2文件", content);
            // 来历不明的对端文件没被删：计入「来历不明未删」，「删除对端」为 0
            // （旧实现把它当多余项删掉并计入「删除对端=1」）
            Assert.Contains("来历不明未删=1", content);
            Assert.Contains("删除对端=0", content);
            Assert.DoesNotContain("删除对端=1", content);
            Assert.NotNull(await t.StatOnPeerAsync(Path.Combine(peerRoot, "orphan.txt"), CancellationToken.None));

            // 真正的镜像删除（本任务同步过、源端已删的文件）才计入「删除对端」。
            // 真实 HTTP 通道的 PUT 保留源 mtime（台账基线即对端版本）；本假件的基础推送记的是快照临时文件的时间，这里按真实语义对齐
            var a = Path.Combine(src.Path, "a.txt");
            t.Put(Path.Combine(peerRoot, "a.txt"), new FileInfo(a).Length, File.GetLastWriteTimeUtc(a));
            File.Delete(a);
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Null(await t.StatOnPeerAsync(Path.Combine(peerRoot, "a.txt"), CancellationToken.None));
            content = File.ReadAllText(verifyPath);
            Assert.Contains(content.Split('\n'), line => line.Contains("删除对端=1") && line.Contains("冲突隔离=0") && line.Contains("来历不明未删=1"));
            Assert.NotNull(await t.StatOnPeerAsync(Path.Combine(peerRoot, "orphan.txt"), CancellationToken.None)); // 镜像删除只删台账里有记录的路径
        }
        finally
        {
            await provider.StopAsync(job);
            SyncRuntime.Configure(null, null, null);
            try { Directory.Delete(baseDir, true); } catch { /* 状态目录尚未建或被占用，同样忽略 */ }
        }
    }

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
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hotstandby-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            StateDir = Path + "-state";
            Directory.CreateDirectory(Path);
        }
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* 尽力清理 */ }
            try { Directory.Delete(StateDir, recursive: true); } catch { /* 状态目录尚未建或被占用，同样忽略 */ }
        }
    }

    // ========================= ③ 引擎门控 =========================

    private const int PortA = 25450;
    private const int PortB = 25451;

    /// <summary>偏差可控的假 Host：DivergentFiles=null 模拟检测不可用；GetAllStatuses 恒 CaughtUp（追平门控放行）。</summary>
    private sealed class DivergenceProviderHost : ISyncProviderHost
    {
        public volatile List<string>? DivergentFiles = new();
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Array.Empty<ReplicaLagState>();
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() =>
            new() { new SyncJobStatus { JobId = "dv-job", State = "CaughtUp" } };
        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Array.Empty<(string, string)>();
        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string, List<string>?)>>(new[] { ("dv-job", DivergentFiles) });
        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct)
            => Task.FromResult(new JobVerifyResult { Error = "假 Host 不实现校验" });
    }

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort, int? peerPort) => new()
    {
        Name = "dv-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "DV-NODE-A" : "DV-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "DV-NODE-B" : "DV-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig { IntervalMs = 300, DeadThreshold = 3, Port = hbPort, PeerPort = peerPort },
        Vip = new VipConfig { Ip = "203.0.113.79", PrefixLength = 24 }
    };

    [Fact]
    public async Task 手动倒换_偏差超阈值被阻断_force可越过()
    {
        var hostA = new DivergenceProviderHost { DivergentFiles = new List<string> { "outage-write.txt" } };
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new DivergenceProviderHost());
        var logA = new RingEventLog();
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, hostA,
            peerTakeover: (peer, timeoutMs) => engineB.AcceptPeerDirectedTakeoverAsync());
        await engineB.StartAsync(CancellationToken.None);
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline
                   && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);

            // 阻断：被动侧（对端 B）存在权威侧没有的更新文件 → 拒绝倒换，角色不变
            var err = await engineA.ManualFailoverAsync();
            Assert.NotNull(err);
            Assert.Contains("偏差", err);
            Assert.Contains("outage-write.txt", err);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

            // force 越过（操作者自担）：倒换执行
            var err2 = await engineA.ManualFailoverAsync(force: true);
            Assert.Null(err2);
            Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    [Fact]
    public async Task 手动倒换_偏差检测不可用_保守阻断()
    {
        var hostA = new DivergenceProviderHost { DivergentFiles = null }; // 模拟对端扫描失败
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), hostA);
        await engineA.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);

            var err = await engineA.ManualFailoverAsync();
            Assert.NotNull(err);
            Assert.Contains("检测不可用", err);
        }
        finally { await engineA.DisposeAsync(); }
    }

    [Fact]
    public async Task 自动回切_偏差未消除_持续阻断()
    {
        // 阶段一：A 主 / B 备（FailOnHeartbeatOnly），杀 A → B 接管
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineA = new ClusterEngine(cfgA, new RingEventLog(), new DivergenceProviderHost());
        var logB = new RingEventLog();
        var engineB = new ClusterEngine(cfgB, logB, new DivergenceProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
            await Task.Delay(300);
        await engineA.DisposeAsync();
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);

        // 阶段二：A 复活（Auto 回切、门控 1s）但备侧存在偏差文件 → 自动回切必须被持续阻断
        var cfgA2 = MakeConfig(true, PortA, PortB);
        cfgA2.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        var hostA2 = new DivergenceProviderHost { DivergentFiles = new List<string> { "outage-write.txt" } };
        var logA2 = new RingEventLog();
        var engineA2 = new ClusterEngine(cfgA2, logA2, hostA2,
            peerDemote: (peer, timeoutMs) => engineB.AcceptPeerDirectedDemoteAsync());
        await engineA2.StartAsync(CancellationToken.None);
        try
        {
            // 等阻断日志出现（门控满足即检：peerStable 1s + gate 1s + 协商 ~2s ≈ 5s 内）
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            var sawBlock = false;
            while (DateTime.UtcNow < deadline && !sawBlock)
            {
                await Task.Delay(300);
                sawBlock = logA2.Snapshot().Any(e => e.Message.Contains("偏差校验阻断"));
            }
            Assert.True(sawBlock, "未见「自动回切被偏差校验阻断」日志");

            // 再观察 6s（远超门控时长之和）：必须仍为 A'=备 / B=主（未回切）
            await Task.Delay(6000);
            Assert.Equal(NodeRole.Standby, engineA2.Snapshot().MyRole);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        }
        finally
        {
            await engineA2.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }
}
