using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核回归（MySQL）：所有「本机将以备机身份面对新主」的入口统一做 GTID 分叉裁决（R3M-01）、待裁决期间不导入
/// 种子（R3M-02）、导入前先停清复制线程且 RESET MASTER 失败不再被吞（R3M-03），以及主角色启动停复制（R3M-04）、
/// 归队挂载成功回置已完成标记（R3M-05）、InitialSync 在途去重（R3M-06）、冗余种子判定不看已完成标记（R3M-07）、
/// 主库只读自愈（R3M-08）、完全镜像先导出再停对端（R3M-09）、SBM=0 不短路（R3M-11）、对端不可达不算失败（R3M-12）、
/// 导入失败不外泄语句（R3M-14）、裸开关行（R3M-16）、端口非法报错（R3M-19）。离线（假实例）。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlR3RegressTests : MySqlEnvBase
{
    private int _dumpRuns;
    private int _importRuns;
    private (int Code, string Err)? _importExit;
    private (int Code, string Err)? _dumpExit;

    private const string DumpText = "-- MySQL dump 10.13\n-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\nCREATE DATABASE `appdb`;\n";

    private void InstallFakeTools()
    {
        MySqlTools.RunOverride = (exe, args, password, stdin, ct) =>
        {
            if (Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal))
            {
                _dumpRuns++;
                if (_dumpExit is { } d) return Task.FromResult(d);
                var outFile = args.First(a => a.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                File.WriteAllText(outFile, DumpText);
                return Task.FromResult((0, ""));
            }
            _importRuns++;
            return Task.FromResult(_importExit ?? (0, ""));
        };
    }

    private static void LoginWorks() => MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((true, ""));

    private static void PutSeed(TestNode n, string jobId)
    {
        Directory.CreateDirectory(n.SeedDir);
        File.WriteAllText(Path.Combine(n.SeedDir, $"seed-{jobId}.sql"), DumpText);
    }

    private static string HoldMarker(TestNode n, string jobId) => Path.Combine(n.SeedDir, $"hold-{jobId}.pending");

    private static async Task WaitUntil(Func<bool> condition, TimeSpan budget, string what)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.True(condition(), $"{what}：{budget.TotalSeconds:0.#}s 内未成立");
    }

    private static int IndexOf(List<string> sql, string prefix) => sql.FindIndex(s => s.StartsWith(prefix, StringComparison.Ordinal));

    // ================= R3M-01（P0）：归队直连与种子导入都要先做分叉裁决 =================

    [Fact]
    public async Task Rejoin_OldPrimaryWithWindowWrites_HoldsForDecision_NeverDirectAttaches()
    {
        // A 主期间基线 1-5；接管窗口内 A 又写了 6-8（新主没有）。A 崩溃重启后以备机身份归队：不得 AUTO_POSITION 直连
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1a", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-r3m1a.txt"), sid + ":1-5");
            a.Db.GtidExecuted = sid + ":1-8";
            b.Db.GtidExecuted = sid + ":1-5";
            NodeStateStore.SetInitialSyncDone("r3m1a", true); // A 当主推完种子时置位的标记
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var st = provider.GetStatus("r3m1a");
            await provider.StopAsync(job);
            Assert.Equal("Error", st.State);
            Assert.Contains("数据分叉", st.Lag + " " + st.LastError);
            Assert.Contains(sid + ":6-8", st.LastError);
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.False(NodeStateStore.GetInitialSyncDone("r3m1a"));
            Assert.True(File.Exists(HoldMarker(a, "r3m1a")));
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
        Assert.True(a.Db.ReadOnly);
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("数据分叉"));

        // 新主侧：对端待裁决标记挡住自动重种子
        await As(b, async () =>
        {
            SyncRuntime.Configure(new FakeTransfer(a.ConfigDir), "127.0.0.1", "B");
            Assert.True(await new MySqlSyncProvider().PeerHasReplicaAsync(Job("r3m1a", 43307, 43306, MakeBinDir()), CancellationToken.None));
        });
    }

    [Fact]
    public async Task Rejoin_OldPrimaryWithoutWindowWrites_AttachesWithAutoPosition_BecomesReady()
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1b", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-r3m1b.txt"), sid + ":1-5");
            a.Db.GtidExecuted = sid + ":1-5"; // 窗口内没有本地写入
            b.Db.GtidExecuted = sid + ":1-8";
            NodeStateStore.SetInitialSyncDone("r3m1b", true);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
            Assert.False(File.Exists(HoldMarker(a, "r3m1b")));
            Assert.True(NodeStateStore.GetInitialSyncDone("r3m1b"));
        });
        Assert.Contains(a.Db.Sql, s => s.Contains("SOURCE_AUTO_POSITION=1"));
    }

    [Fact]
    public async Task Rejoin_NewPrimaryUnreachable_WaitsForComparison_DoesNotAttach()
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1c", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-r3m1c.txt"), sid + ":1-5");
            a.Db.GtidExecuted = sid + ":1-5";
            b.Db.GtidExecuted = sid + ":1-5";
            NodeStateStore.SetInitialSyncDone("r3m1c", true);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            // 不断言 Lag 文案：监视循环首拍会把等待文案覆写成待裁决的通用文案（“数据分叉待人工裁决”）；
            // “暂不可达”的原因经 WARN 事件与待裁决标记（HoldMarker）对外告知，两者都无竞态
            Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("暂不可达"));
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.True(File.Exists(HoldMarker(a, "r3m1c")));
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
        Assert.True(a.Db.ReadOnly);
    }

    [Fact]
    public async Task SeedArrivingOnOldPrimaryWithWindowWrites_IsRefused_NotImported_HoldsForDecision()
    {
        // 种子先于归队启动到达（新主 reconcile 判「对端无副本」后自动推的）：导入 = RESET MASTER + 整库覆盖，
        // 必须在销毁之前比对，有本机独有事务就拒绝导入
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1d", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-r3m1d.txt"), sid + ":1-5");
            a.Db.GtidExecuted = sid + ":1-8";
            b.Db.GtidExecuted = sid + ":1-5";
            NodeStateStore.SetInitialSyncDone("r3m1d", true);
            PutSeed(a, "r3m1d");
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var st = provider.GetStatus("r3m1d");
            await provider.StopAsync(job);
            Assert.Equal("Error", st.State);
            Assert.Contains("数据分叉", st.LastError);
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.True(File.Exists(HoldMarker(a, "r3m1d")));
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "seed-r3m1d.sql"))); // 不导入的种子删掉，等裁决后重推
        });
        Assert.Equal(0, _importRuns);
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("RESET ", StringComparison.Ordinal)); // 证据（gtid_executed / binlog）未被销毁
        Assert.Equal(sid + ":1-8", a.Db.GtidExecuted);
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("数据分叉"));
    }

    [Fact]
    public async Task SeedArrivingOnFreshStandbyWithLocalHistory_IsImported_NotHeld()
    {
        // 从未当过主的备机：实例里自带的零散事务不是「接管窗口的本地写入」，全量种子照常导入
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1e", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        a.Db.GtidExecuted = Guid.NewGuid().ToString() + ":1-5";
        b.Db.GtidExecuted = Guid.NewGuid().ToString() + ":1-3"; // 备机实例自己的历史
        await As(b, async () =>
        {
            PutSeed(b, "r3m1e");
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
            Assert.False(File.Exists(HoldMarker(b, "r3m1e")));
        });
        Assert.Equal(1, _importRuns);
    }

    [Fact]
    public async Task ForcedSeedArrivingOnOldPrimaryWithWindowWrites_IsImported_OperatorDecisionWins()
    {
        // 新主执行「完全镜像」= 人工裁决放弃本机这部分写入：带强制标记的种子不做分叉预检
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m1f", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-r3m1f.txt"), sid + ":1-5");
            a.Db.GtidExecuted = sid + ":1-8";
            b.Db.GtidExecuted = sid + ":1-5";
            NodeStateStore.SetInitialSyncDone("r3m1f", true);
            PutSeed(a, "r3m1f");
            File.WriteAllText(Path.Combine(a.SeedDir, "force-r3m1f.pending"), DateTime.UtcNow.ToString("O"));
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
            Assert.False(File.Exists(HoldMarker(a, "r3m1f")));
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "force-r3m1f.pending"))); // 消费完即清
        });
        Assert.Equal(1, _importRuns);
    }

    // ================= R3M-02（P1）：待裁决期间到达的种子一律不导入 =================

    [Fact]
    public async Task Hold_SeedNewerThanDecision_IsNotImported_HoldKept()
    {
        var (a, _, job, _, provider) = await EnterDivergenceHoldAsync("r3m2a");
        await As(a, async () =>
        {
            PutSeed(a, "r3m2a");
            File.SetLastWriteTimeUtc(Path.Combine(a.SeedDir, "seed-r3m2a.sql"), DateTime.UtcNow.AddHours(1)); // 分叉之后才推送的种子
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.True(File.Exists(HoldMarker(a, "r3m2a")));
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "seed-r3m2a.sql")));
        });
        Assert.Equal(0, _importRuns);
        Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("不导入"));
    }

    [Fact]
    public async Task ForcedSeedWithOldTimestamp_IsImported_NotMistakenForStale()
    {
        // 两机时钟差 >5 分钟时，裁决后新主推来的种子 mtime 会「早于」本机的裁决时刻：不能据此判陈旧
        var (a, _, job, _, provider) = await EnterDivergenceHoldAsync("r3m2b");
        await As(a, async () =>
        {
            File.Delete(HoldMarker(a, "r3m2b")); // 新主完全镜像的强制路径删掉了对端标记
            PutSeed(a, "r3m2b");
            File.WriteAllText(Path.Combine(a.SeedDir, "force-r3m2b.pending"), DateTime.UtcNow.ToString("O")); // 并推来了带强制标记的种子
            File.SetLastWriteTimeUtc(Path.Combine(a.SeedDir, "seed-r3m2b.sql"), DateTime.UtcNow.AddHours(-1));
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
        });
        Assert.Equal(1, _importRuns);
    }

    private async Task<(TestNode A, TestNode B, SyncJobDefinition Job, SyncJobDefinition JobB, MySqlSyncProvider Provider)> EnterDivergenceHoldAsync(string id)
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var bin = MakeBinDir();
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        a.Db.GtidExecuted = sid + ":1-8";
        b.Db.GtidExecuted = sid + ":1-5";
        var jobA = Job(id, 43306, 43307, bin);
        var jobB = Job(id, 43307, 43306, bin);
        var provider = new MySqlSyncProvider();
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, $"mysql-gtid-baseline-{id}.txt"), sid + ":1-5");
            Assert.Contains("数据分叉", await provider.DemoteAsync(jobA, "127.0.0.1"));
            Assert.True(File.Exists(HoldMarker(a, id)));
        });
        return (a, b, jobA, jobB, provider);
    }

    // ================= R3M-03（P1）：导入前停清复制线程；RESET MASTER 失败不吞 =================

    [Fact]
    public async Task Import_StopsAndResetsReplicaThreads_BeforeResetMasterAndClient()
    {
        // 「对端指向本机但不健康」触发的自动重种子：备库 SQL 线程带错停止、IO 线程还在跑
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m3a", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        b.Db.Replica = new FakeReplica { SourceHost = "127.0.0.1", SourcePort = 43306, SourceUuid = a.Db.Uuid, SqlThread = "No", SqlErrno = 1062, LastSqlError = "Duplicate entry" };
        await As(b, async () =>
        {
            PutSeed(b, "r3m3a");
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
        });
        Assert.Equal(1, _importRuns);
        var sql = b.Db.Sql;
        var stop = IndexOf(sql, "STOP REPLICA");
        var reset = IndexOf(sql, "RESET REPLICA ALL");
        var resetMaster = IndexOf(sql, "RESET MASTER");
        Assert.True(stop >= 0 && reset > stop, "导入前必须先 STOP + RESET REPLICA");
        Assert.True(resetMaster > reset, "RESET MASTER 必须在复制线程停清之后");
    }

    [Fact]
    public async Task Import_ResetMasterFailure_IsReportedWithErrno_SeedKept_NotCountedAsSeedFailure()
    {
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m3b", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        MySqlSyncProvider.SeedBackoffFloor = TimeSpan.Zero;
        World.ResetMasterError = 3021;
        await As(b, async () =>
        {
            PutSeed(b, "r3m3b");
            for (var round = 1; round <= 4; round++)
            {
                await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
                await provider.StopAsync(job);
            }
            var st = provider.GetStatus("r3m3b");
            Assert.Equal("Error", st.State);
            Assert.Contains("3021", st.LastError);
            Assert.Equal(0, _importRuns); // 清不了 GTID 历史就不往下灌 dump
            Assert.True(File.Exists(Path.Combine(b.SeedDir, "seed-r3m3b.sql"))); // 实例侧的问题不是种子的问题：不放弃种子
            Assert.NotNull(provider.ReplicaReady(job));
        });
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("3021"));
    }

    // ================= R3M-04（P2）：主角色启动保证复制线程已停 =================

    [Fact]
    public async Task StartPrimary_WithLeftoverRunningReplica_StopsAndResetsIt_BeforeOpeningWrites()
    {
        var a = Node("A", 43306);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m4", 43306, 43307, MakeBinDir());
        LoginWorks();
        a.Db.Replica = new FakeReplica { SourceHost = "10.0.0.9", SourcePort = 3306 }; // Promote 中途失败残留的复制配置
        await As(a, async () =>
        {
            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            await provider.StopAsync(job);
        });
        var sql = a.Db.Sql;
        var reset = IndexOf(sql, "RESET REPLICA ALL");
        var open = sql.FindIndex(s => s.Contains("read_only=0", StringComparison.OrdinalIgnoreCase));
        Assert.True(reset >= 0, "主角色启动必须清掉残留的复制配置");
        Assert.True(open > reset, "必须在复制线程停清之后才解除只读");
        Assert.Null(a.Db.Replica);
    }

    // ================= R3M-05（P2）：await-check 重挂成功回置已完成标记 =================

    [Fact]
    public async Task RejoinViaAwaitCheck_AttachSuccess_RestoresInitialSyncDone()
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m5", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        MySqlSyncProvider.HoldRetryInterval = TimeSpan.FromSeconds(1);
        a.Db.GtidExecuted = sid + ":1-5";
        b.Db.GtidExecuted = sid + ":1-5";
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            Assert.Contains("暂不可达", await provider.DemoteAsync(job, "127.0.0.1"));
            Assert.False(NodeStateStore.GetInitialSyncDone("r3m5"));

            b.Db.Unreachable = false;
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await WaitUntil(() => provider.ReplicaReady(job) is null, TimeSpan.FromSeconds(15), "新主可达后自动挂载");
            await provider.StopAsync(job);
            Assert.True(NodeStateStore.GetInitialSyncDone("r3m5"));
            Assert.True(provider.GetStatus("r3m5").InitialSyncDone);
        });
    }

    // ================= R3M-06（P2）：InitialSync 在途去重 =================

    [Fact]
    public async Task InitialSync_ConcurrentCalls_RunASingleDump()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m6", 43306, 43307, MakeBinDir());
        LoginWorks();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MySqlTools.RunOverride = (exe, args, password, stdin, ct) =>
        {
            if (!Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal)) return Task.FromResult((0, ""));
            Interlocked.Increment(ref _dumpRuns);
            started.TrySetResult(true);
            return release.Task.ContinueWith(_ =>
            {
                var outFile = args.First(x => x.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                File.WriteAllText(outFile, DumpText);
                return (0, "");
            });
        };
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            var first = provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            await started.Task; // 导出进行中
            var second = provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None); // reconcile 重入
            var finished = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(3)));
            release.TrySetResult(true);
            Assert.Null(await first);
            Assert.Same(second, finished); // 重入立刻返回，不排第二个 mysqldump
            Assert.Null(await second);
        });
        Assert.Equal(1, _dumpRuns);
    }

    // ================= R3M-07（P2）：冗余种子判定不看已完成标记 =================

    [Fact]
    public async Task SeedOnHealthyReplicaWithFlagCleared_IsRedundant_NotReimported()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m7", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = new FakeReplica { SourceHost = "127.0.0.1", SourcePort = 43306, SourceUuid = a.Db.Uuid };
        await As(b, async () =>
        {
            PutSeed(b, "r3m7");
            Assert.False(NodeStateStore.GetInitialSyncDone("r3m7")); // await-check 自动重挂过的节点：标记已清、副本却健康
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
            Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-r3m7.sql")));
        });
        Assert.Equal(0, _importRuns);
    }

    // ================= R3M-08（P2）：主库只读（非冻结）自愈 =================

    [Fact]
    public async Task PrimaryReadOnlyWithoutFreeze_MonitorRestoresWritable()
    {
        var a = Node("A", 43306);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m8", 43306, 43307, MakeBinDir());
        LoginWorks();
        await As(a, async () =>
        {
            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            // 解除冻结失败遗留的只读：没人会再解除它
            a.Db.Variables["super_read_only"] = "ON";
            a.Db.Variables["read_only"] = "ON";
            await WaitUntil(() => provider.GetStatus("r3m8").State == "CaughtUp" && !a.Db.ReadOnly, TimeSpan.FromSeconds(10), "监视循环把主库恢复为可写");
            await provider.StopAsync(job);
        });
        Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("只读"));
    }

    [Fact]
    public async Task PrimaryReadOnlyDuringPlannedFreeze_IsLeftReadOnly()
    {
        var a = Node("A", 43306);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m8b", 43306, 43307, MakeBinDir());
        LoginWorks();
        await As(a, async () =>
        {
            await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            // 主角色启动本身就开写（冻结到此为止），所以冻结要在启动之后施加
            Assert.Null(await provider.FreezeWritesAsync(job, CancellationToken.None));
            await Task.Delay(2500); // 越过至少一拍监视
            await provider.StopAsync(job);
            Assert.True(a.Db.ReadOnly);
            Assert.Contains("冻结", provider.GetStatus("r3m8b").Lag);
        });
    }

    // ================= R3M-09（P3）：完全镜像先导出成功，再停清对端 =================

    [Fact]
    public async Task ForcedResync_DumpFailure_DoesNotStripPeerReplica()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m9", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        _dumpExit = (1, "mysqldump: Error 2013: Lost connection to MySQL server");
        b.Db.Replica = new FakeReplica { SourceHost = "127.0.0.1", SourcePort = 43306, SourceUuid = a.Db.Uuid };
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 健康副本：跳过（内存标记置真）
            NodeStateStore.SetInitialSyncDone("r3m9", false, "manual-resync"); // 引擎的完全镜像：落盘标记置回 false
            Assert.Contains("mysqldump 导出失败", await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(1, _dumpRuns);
        Assert.NotNull(b.Db.Replica); // 导出都没成：对端的复制不该先被清掉
        Assert.DoesNotContain(b.Db.Sql, s => s.StartsWith("RESET REPLICA", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForcedResync_PushesForceMarkerAfterSeed()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m9b", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = new FakeReplica { SourceHost = "127.0.0.1", SourcePort = 43306, SourceUuid = a.Db.Uuid };
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 健康副本：跳过（内存标记置真）
            NodeStateStore.SetInitialSyncDone("r3m9b", false, "manual-resync"); // 引擎的完全镜像
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        });
        Assert.True(File.Exists(Path.Combine(b.SeedDir, "force-r3m9b.pending")));
        Assert.True(transfer.Ops.FindIndex(o => o == "push force-r3m9b.pending") > transfer.Ops.FindIndex(o => o == "push seed-r3m9b.sql")); // 种子之后才落「提交」标记
        Assert.False(File.Exists(Path.Combine(a.SeedDir, "force-r3m9b.pending"))); // 本机暂存即清
        Assert.Equal(1, transfer.Ops.Count(o => o == "push seed-r3m9b.sql")); // 种子只推一次
    }

    // ================= R3M-12（P3）：对端不可达按「待定」不按失败 =================

    [Fact]
    public async Task PrimaryInitialSync_PeerUnreachable_IsPendingNotError()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m12", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            SyncRuntime.Configure(new FakeTransfer(b.ConfigDir), "127.0.0.1", "A");
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Contains("探测失败", err);
            var st = provider.GetStatus("r3m12");
            Assert.NotEqual("Error", st.State); // 本机主库是健康的：不是同步故障
            Assert.Contains("等待对端", st.Lag);
            Assert.False(NodeStateStore.GetInitialSyncDone("r3m12"));
        });
        Assert.Equal(0, _dumpRuns);
        Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("探测失败"));
        Assert.DoesNotContain(Events(), e => e.Level == "ERROR");
    }

    // ================= R3M-14（P3）：导入失败不外泄语句片段 =================

    [Fact]
    public async Task ImportFailure_ReportCarriesErrnoAndLine_NotStatementText()
    {
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m14", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        _importExit = (1, "ERROR 1064 (42000) at line 3: You have an error in your SQL syntax; check the manual near 'INSERT INTO secret_table VALUES (42)' at line 1");
        await As(b, async () =>
        {
            PutSeed(b, "r3m14");
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            var st = provider.GetStatus("r3m14");
            Assert.Equal("Error", st.State);
            Assert.Contains("退出码 1", st.LastError);
            Assert.Contains("1064", st.LastError);
            Assert.DoesNotContain("secret_table", st.LastError);
        });
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("1064"));
        Assert.DoesNotContain(Events(), e => e.Message.Contains("secret_table"));
    }

    // ================= 纯函数 =================

    [Fact]
    public void IsCaughtUp_FalseWhenSecondsBehindZeroButGtidBacklog()
    {
        // R3M-11：积压都是 1 秒内的事务时 SBM=0 但未回放完，不得判追平
        var sid = Guid.NewGuid().ToString();
        var s = new ReplicaStatus(true, true, 0, "", sid + ":1-5", sid + ":1-10");
        Assert.False(SqlText.IsCaughtUp(s));
        Assert.True(SqlText.IsCaughtUp(s with { GtidRetrieved = sid + ":1-5" }));
        Assert.True(SqlText.IsCaughtUp(s with { GtidRetrieved = "", GtidExecuted = "" })); // 位点模式：仍看 SBM
    }

    [Theory]
    [InlineData("read_only")]
    [InlineData("read-only")]
    [InlineData("  read_only  ")]
    public void ApplyOptions_BareSwitchLine_IsReplacedOrRemoved(string bare)
    {
        // R3M-16：不带「=」的裸开关行等于 ON，升主移除只读时必须认得它
        var text = "[mysqld]\n" + bare + "\nserver-id=7\n";
        var removed = MySqlConfigFile.ApplyOptions(text, "\n", ("read_only", null));
        Assert.False(removed.Replace("read-only", "read_only").Contains("read_only", StringComparison.OrdinalIgnoreCase), removed);
        Assert.Contains("server-id=7", removed);
        var on = MySqlConfigFile.ApplyOptions(text, "\n", ("read_only", "ON"));
        Assert.Contains("[mysqld]\nread_only=ON\n", on);
    }

    [Fact]
    public async Task Validate_InvalidPort_IsRejected_NotSilentlyDefaulted()
    {
        // R3M-19：端口写错（33O6）静默回退 3306 会连到别的实例
        var a = Node("A", 3306);
        var provider = new MySqlSyncProvider();
        var job = Job("r3m19", 3306, 43307, MakeBinDir());
        LoginWorks();
        job.Settings[MySqlSettingKeys.Port] = "33O6";
        await As(a, async () => Assert.Contains("Port", await Task.FromResult(provider.ValidateSettings(job, true))));
        job.Settings[MySqlSettingKeys.Port] = "3306";
        job.Settings[MySqlSettingKeys.PeerPort] = "70000";
        await As(a, async () => Assert.Contains("PeerPort", await Task.FromResult(provider.ValidateSettings(job, true))));
    }

    [Fact]
    public void DescribeClientError_ExtractsErrnoAndLineOnly()
    {
        const string stderr = "ERROR 2013 (HY000) at line 88: Lost connection to MySQL server at 'reading initial communication packet', system error: 0\n" +
            "INSERT INTO t VALUES ('data must not leak')";
        var text = SqlText.DescribeClientError(stderr);
        Assert.Contains("2013", text);
        Assert.Contains("88", text);
        Assert.DoesNotContain("data must not leak", text);
        Assert.Contains("2002", SqlText.DescribeClientError("ERROR 2002 (HY000): Can't connect to MySQL server on '127.0.0.1' (10061)"));
        Assert.DoesNotContain("boom", SqlText.DescribeClientError("some unrelated text boom"));
    }
}
