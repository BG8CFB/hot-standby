using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;

namespace Ha.Tests;

/// <summary>
/// MySQL Provider 种子链路回归（第一轮代码审查 DBM-01/02/04/06/07 与应用账号同步 DBM-03）。
/// 离线：假实例解释 Provider 发出的 SQL，假传输通道把推送落到对端配置目录；不依赖数据库。
/// 每个用例的 HOTHA_CONFIG_DIR 指到临时目录，Provider 的种子目录/状态文件随之隔离，不碰真实 ProgramData。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlSeedRegressTests : MySqlEnvBase
{
    private int _dumpRuns;
    private int _importRuns;
    private IReadOnlyList<string>? _dumpArgs;
    private (int Code, string Err)? _importExit;

    /// <summary>假的 mysqldump / mysql：导出写出一个带复制坐标的 dump，导入只记一次次数。
    /// （「账号回放先于业务库导入」的先后顺序断言在 MySqlOpsRegressTests 里。）</summary>
    private void InstallFakeTools()
    {
        MySqlTools.RunOverride = (exe, args, password, stdin, ct) =>
        {
            if (Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal))
            {
                _dumpRuns++;
                _dumpArgs = args;
                var outFile = args.First(a => a.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                File.WriteAllText(outFile, "-- MySQL dump 10.13\n"
                    + "-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\n"
                    + "CREATE DATABASE /*!32312 IF NOT EXISTS*/ `appdb`;\n");
                return Task.FromResult((0, ""));
            }
            _importRuns++;
            if (stdin is not null && File.Exists(stdin)) File.ReadAllText(stdin);
            return Task.FromResult(_importExit ?? (0, ""));
        };
    }

    private static void LoginFails() =>
        MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((false, "账号或密码错误（Access denied）"));

    private static void LoginWorks() =>
        MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((true, ""));

    private static FakeReplica ReplicaOf(FakeMySqlNode source, string host = "127.0.0.1", int port = 43306) =>
        new() { SourceHost = host, SourcePort = port, SourceUuid = source.Uuid };

    private static async Task WaitUntil(Func<bool> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.True(condition(), "条件在预算内未成立");
    }

    // ---- DBM-01：位点模式降级不得取「新主当前位点」直连 ----

    [Fact]
    public async Task Demote_NonGtidNewPrimary_NeverAttachesAtCurrentPosition_AwaitsReseed()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("d1", 43306, 43307, MakeBinDir());
        a.Db.Replica = new FakeReplica { SourceHost = "10.0.0.9", SourcePort = 3306 }; // 很久以前留下的复制配置
        await As(a, async () =>
        {
            var err = await provider.DemoteAsync(job, "127.0.0.1");
            Assert.Null(err); // 降级本身成立：已只读、已脱离旧复制；复制要等全量种子
            var st = provider.GetStatus("d1");
            Assert.NotEqual("CaughtUp", st.State);
            Assert.Contains("全量种子", st.Lag);
            Assert.Contains("永久缺失", st.Lag); // 接管窗口内的本地写入不保留，要说清
            Assert.NotNull(provider.ReplicaReady(job)); // 绝不能显示成已追平/可升主
            Assert.False(NodeStateStore.GetInitialSyncDone("d1")); // 引擎 reconcile 据此重推种子
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
        Assert.Contains("RESET REPLICA ALL", a.Db.Sql); // 旧复制配置已清除：主侧探测到「无副本」才重种子
        Assert.True(a.Db.ReadOnly);
        Assert.True(Events().Any(e => e.Level == "WARN" && e.Message.Contains("全量重种子")));
    }

    [Fact]
    public async Task Demote_AttachHelper_RefusesPositionModeWithoutSeedCoordinates()
    {
        // 位点源库 + 没有种子坐标：连「等种子」的机会都不给，挂载原语直接拒绝（防止别的调用点绕过）
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("d2", 43306, 43307, MakeBinDir());
        LoginWorks();
        await As(a, async () =>
        {
            // 本机此前完成过种子、当前无复制配置 → StartAsync 走归队裁决；位点源库没有种子坐标无从挂起，
            // 必须转入等待全量种子（R3M-01 之后裁决文案与活体降级同款）
            NodeStateStore.SetInitialSyncDone("d2", true);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.Contains("全量种子", provider.GetStatus("d2").Lag);
            Assert.Contains("位点", provider.GetStatus("d2").Lag);
        });
    }

    // ---- DBM-02：全新备机不得首挂直连；首挂成功要 IO 与 SQL 都在跑且无错误 ----

    [Fact]
    public async Task Standby_NeverSeeded_WaitsForSeedInsteadOfDirectAttach()
    {
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("f1", 43307, 43306, MakeBinDir());
        LoginWorks();
        await As(b, async () =>
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            var st = provider.GetStatus("f1"); // 停监视循环之前取：StopAsync 会把状态置 Paused
            await provider.StopAsync(job);
            Assert.Equal("Idle", st.State);
            Assert.Contains("全新备机必须先完成全量种子", st.Lag);
            Assert.False(st.InitialSyncDone);
            Assert.NotNull(provider.ReplicaReady(job));
        });
        Assert.DoesNotContain(b.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Standby_PreviouslySeeded_GtidDirectAttach_HealthyThreadsBecomeReady()
    {
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("f2", 43307, 43306, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(b, async () =>
        {
            NodeStateStore.SetInitialSyncDone("f2", true); // 本机此前确实完成过种子
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(job));
            await provider.StopAsync(job);
        });
        var change = Assert.Single(b.Db.Sql, s => s.StartsWith("CHANGE REPLICATION SOURCE TO", StringComparison.Ordinal));
        Assert.Contains("SOURCE_AUTO_POSITION=1", change);
        Assert.Contains("GET_SOURCE_PUBLIC_KEY=1", change); // 8.0 默认 caching_sha2_password：必须请求公钥
        Assert.DoesNotContain("SOURCE_LOG_FILE", change);
    }

    [Theory]
    [InlineData(FakeMySqlWorld.ReplicaOutcome.IoAuthError)]
    [InlineData(FakeMySqlWorld.ReplicaOutcome.IoConnecting)]
    public async Task Standby_DirectAttach_NotHealthy_StaysUnready(FakeMySqlWorld.ReplicaOutcome outcome)
    {
        // START 成功 ≠ 线程活着：IO 线程鉴权失败/一直连不上，都不能算挂载成功。
        // 源库要在假世界里（归队裁决先连源库比对 GTID），线程状态由 Outcome 注入
        Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("f3", 43307, 43306, MakeBinDir());
        LoginWorks();
        World.Outcome = outcome;
        await As(b, async () =>
        {
            NodeStateStore.SetInitialSyncDone("f3", true);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.NotNull(provider.ReplicaReady(job));
            // 不断言 Lag 文案：监视循环首拍会把过渡期文案覆写成副本观测（复制线程错误描述）；
            // “直连未成功”经 WARN 事件对外告知，事件在启动内联路径同步发出、无竞态
            Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("直连未成功"));
        });
    }

    // ---- 主侧：对端有副本的判据 ----

    [Fact]
    public async Task PrimaryInitialSync_FreshPeerWithoutReplica_ExportsAndPushes()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("s1", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginFails();
        a.Db.AddAccount("app", "%", "GRANT SELECT, INSERT ON `appdb`.* TO `app`@`%`");
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.False(await provider.PeerHasReplicaAsync(job, CancellationToken.None)); // 探测：对端确无副本
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Null(err);
            Assert.Equal(1, _dumpRuns);
            Assert.True(NodeStateStore.GetInitialSyncDone("s1"));
            Assert.True(await provider.PeerHasReplicaAsync(job, CancellationToken.None)); // 种子已在对端待消费：不重复导出
        });
        Assert.Contains("--add-drop-database", _dumpArgs!); // 完全镜像语义：备机上多出来的表不残留
        Assert.True(File.Exists(Path.Combine(b.SeedDir, "seed-s1.sql")));
        Assert.True(File.Exists(Path.Combine(b.SeedDir, "seed-s1.users.sql")));
    }

    [Fact]
    public async Task PrimaryInitialSync_HealthyReplicaPointingAtMe_SkipsDump()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("s2", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = ReplicaOf(a.Db);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(0, _dumpRuns);
            Assert.True(await provider.PeerHasReplicaAsync(job, CancellationToken.None));
        });
    }

    [Fact]
    public async Task PrimaryInitialSync_ReplicaPointingElsewhere_Reseeds()
    {
        // 对端有复制配置但复制的不是本机：不是「已有副本」，照样种子
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("s3", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = new FakeReplica { SourceHost = "10.9.9.9", SourcePort = 3306, SourceUuid = Guid.NewGuid().ToString() };
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.False(await provider.PeerHasReplicaAsync(job, CancellationToken.None)); // 复制的不是本机：不算「已有副本」
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(1, _dumpRuns);
    }

    [Fact]
    public async Task PrimaryInitialSync_UnhealthyReplica_NeedsTwoObservationsBeforeReseed()
    {
        // 对端复制指向本机但线程没起来：先观察一轮（reconcile ≥60s），连续两轮仍异常才重种子——
        // 连接抖动、实例重启几秒内自愈，立刻全量重推就是种子风暴
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("s4", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = new FakeReplica
        {
            SourceHost = "127.0.0.1", SourcePort = 43306, SourceUuid = a.Db.Uuid,
            Io = "Connecting", IoErrno = 2003, LastIoError = "Error reconnecting to source", SecondsBehind = null,
        };
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(0, _dumpRuns);
            Assert.Contains("下一轮复核", provider.GetStatus("s4").Lag);
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(1, _dumpRuns);
    }

    [Fact]
    public async Task PrimaryInitialSync_PeerUnreachable_DoesNotDump()
    {
        // 对端不可达≠对端无副本：不导出、不推送，报出可读原因
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("s5", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            var err = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.NotNull(err);
            Assert.Contains("副本探测失败", err);
            Assert.False(NodeStateStore.GetInitialSyncDone("s5"));
        });
        Assert.Equal(0, _dumpRuns);
        Assert.Empty(transfer.Ops.Where(o => o.StartsWith("push")));
    }

    // ---- DBM-06：完全镜像必须真的重做 ----

    [Fact]
    public async Task ForcedResync_ResetsPeerReplicaAndRedumps()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var provider = new MySqlSyncProvider();
        var job = Job("r1", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = ReplicaOf(a.Db);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 健康副本：跳过
            Assert.Equal(0, _dumpRuns);

            // 引擎的「完全镜像」只做这一件事：把落盘标记置回 false 后立即 reconcile
            NodeStateStore.SetInitialSyncDone("r1", false);
            Assert.Null(await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(1, _dumpRuns);
            Assert.Null(b.Db.Replica); // 对端复制先被停掉并清除
            Assert.Contains("STOP REPLICA", b.Db.Sql);
            Assert.Contains("RESET REPLICA ALL", b.Db.Sql);
            Assert.True(NodeStateStore.GetInitialSyncDone("r1"));
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "resync-r1.pending"))); // 请求已完成，标记清除
        });
        Assert.True(Events().Any(e => e.Level == "WARN" && e.Message.Contains("完全镜像")));
    }

    [Fact]
    public async Task ForcedResync_RequestSurvivesServiceRestart()
    {
        // 请求发出后、完成前服务重启：内存标记丢了，落盘标记文件让重启后的进程继续做，不能回成「跳过」
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var job = Job("r2", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = ReplicaOf(a.Db);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            var live = new MySqlSyncProvider();
            Assert.Null(await live.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            NodeStateStore.SetInitialSyncDone("r2", false);

            b.Db.Unreachable = true; // 请求发出时对端不可达：不做导出，请求保留
            var err = await live.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Contains("对端可达后自动继续", err);
            Assert.Equal(0, _dumpRuns);
            Assert.True(File.Exists(Path.Combine(a.SeedDir, "resync-r2.pending")));

            b.Db.Unreachable = false;
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None)); // 重启后的进程
            Assert.Equal(1, _dumpRuns);
            Assert.Null(b.Db.Replica);
        });
    }

    [Fact]
    public async Task LostStateFile_IsNotMistakenForForcedResync()
    {
        // node-state.json 整个丢失：落盘记录不存在 ≠ 用户要求重做。对端副本健康就跳过，不去 RESET 对端
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var transfer = new FakeTransfer(b.ConfigDir);
        var job = Job("r3", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = ReplicaOf(a.Db);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            File.Delete(Path.Combine(a.ConfigDir, "node-state.json"));
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(0, _dumpRuns);
            Assert.NotNull(b.Db.Replica);
        });
    }

    // ---- DBM-04：GTID 降级重挂前的分叉检测 ----

    [Fact]
    public async Task Demote_GtidDivergence_HoldsReadOnly_BlocksAutoReseed_NeedsHumanDecision()
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var transfer = new FakeTransfer(a.ConfigDir); // 新主看旧主：对端根是 A 的配置目录
        var provider = new MySqlSyncProvider();
        var job = Job("g1", 43306, 43307, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        a.Db.GtidExecuted = sid + ":1-5"; // 升主时的基线
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-g1.txt"), sid + ":1-5");
            // 倒换窗口：对端已升主，本机又写了几笔（基线之后的新事务），新主没有
            a.Db.GtidExecuted = sid + ":1-8";
            b.Db.GtidExecuted = sid + ":1-5";
            var err = await provider.DemoteAsync(job, "127.0.0.1");
            Assert.NotNull(err);
            Assert.Contains("数据分叉", err);
            Assert.Contains(sid + ":6-8", err);
            Assert.Contains("选择数据源", err);
            Assert.Contains("完全镜像", err);
            Assert.Equal("Error", provider.GetStatus("g1").State);
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.False(NodeStateStore.GetInitialSyncDone("g1"));
            Assert.True(File.Exists(Path.Combine(a.SeedDir, "hold-g1.pending")));
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
        Assert.True(a.Db.ReadOnly);
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("数据分叉"));

        // 新主侧：探测到对端的待裁决标记 → 不自动重种子
        await As(b, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "B");
            Assert.True(await new MySqlSyncProvider().PeerHasReplicaAsync(Job("g1", 43307, 43306, MakeBinDir()), CancellationToken.None));
        });
        Assert.Equal(0, _dumpRuns);
    }

    [Fact]
    public async Task Demote_GtidNoDivergence_AttachesWithAutoPosition()
    {
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("g2", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        a.Db.GtidExecuted = sid + ":1-5";
        b.Db.GtidExecuted = sid + ":1-8";
        await As(a, async () =>
        {
            var err = await provider.DemoteAsync(job, "127.0.0.1");
            Assert.Null(err);
            Assert.Null(provider.ReplicaReady(job));
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "hold-g2.pending")));
        });
        Assert.Contains(a.Db.Sql, s => s.Contains("SOURCE_AUTO_POSITION=1"));
    }

    [Fact]
    public async Task Demote_GtidLegacyLocalTransactions_BeforeBaselineAreNotDivergence()
    {
        // 旧版本在备机上留下的本机 UUID 事务（建复制账号的 DDL 进了 binlog）早于基线：不算分叉
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("g3", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        a.Db.GtidExecuted = sid + ":1-9";
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-g3.txt"), sid + ":1-9");
            var err = await provider.DemoteAsync(job, "127.0.0.1");
            Assert.Null(err);
            Assert.Null(provider.ReplicaReady(job));
        });
        Assert.Contains(a.Db.Sql, s => s.Contains("SOURCE_AUTO_POSITION=1"));
    }

    [Fact]
    public async Task Demote_NewPrimaryUnreachable_WaitsForComparison_ThenAttachesWhenReachable()
    {
        // 连不上新主就回答不了「本机有没有多出来的数据」：不能先挂上再说；可达后自动补做比对
        var sid = Guid.NewGuid().ToString();
        var a = Node("A", 43306, gtid: true);
        var b = Node("B", 43307, gtid: true);
        var provider = new MySqlSyncProvider();
        var job = Job("g4", 43306, 43307, MakeBinDir());
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        MySqlSyncProvider.HoldRetryInterval = TimeSpan.FromSeconds(1);
        a.Db.GtidExecuted = sid + ":1-5";
        b.Db.GtidExecuted = sid + ":1-5";
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            var err = await provider.DemoteAsync(job, "127.0.0.1");
            Assert.Contains("暂不可达", err);
            Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(a.SeedDir, "hold-g4.pending")));

            b.Db.Unreachable = false;
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None); // 备侧监视循环每 HoldRetryInterval 重试
            await WaitUntil(() => provider.ReplicaReady(job) is null, TimeSpan.FromSeconds(15));
            await provider.StopAsync(job);
            Assert.False(File.Exists(Path.Combine(a.SeedDir, "hold-g4.pending")));
        });
        Assert.Contains(a.Db.Sql, s => s.Contains("SOURCE_AUTO_POSITION=1"));
    }

    // ---- DBM-07：备侧导入失败不得被吞、按退避重试 ----

    [Fact]
    public async Task SeedImportFailure_IsReported_BacksOff_AndStaysReadOnly()
    {
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("i1", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        _importExit = (1, "ERROR 1064 (42000) at line 3: You have an error in your SQL syntax");
        await As(b, async () =>
        {
            Directory.CreateDirectory(b.SeedDir);
            File.WriteAllText(Path.Combine(b.SeedDir, "seed-i1.sql"), "-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\n");
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            var st = provider.GetStatus("i1");
            Assert.Equal("Error", st.State);
            Assert.Contains("退出码 1", st.LastError);
            Assert.Contains("后重试", st.Lag);
            Assert.True(b.Db.ReadOnly);

            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None); // 退避期内再启动：不重试
            await provider.StopAsync(job);
            Assert.Equal(1, _importRuns);
            Assert.NotNull(provider.ReplicaReady(job));
            Assert.False(NodeStateStore.GetInitialSyncDone("i1"));
        });
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("种子导入失败"));
    }

    [Fact]
    public async Task AttachFailureAfterSuccessfulImport_RetriesAttachOnly_NotFullReload()
    {
        // 数据已灌进去、只是挂载没成（比如当时连不上源库）：重试只重挂载，不再清库重灌
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("i2", 43307, 43306, MakeBinDir());
        InstallFakeTools();
        LoginWorks();
        Directory.CreateDirectory(b.SeedDir);
        File.WriteAllText(Path.Combine(b.SeedDir, "seed-i2.sql"), "-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\n");
        await As(b, async () =>
        {
            World.Outcome = FakeMySqlWorld.ReplicaOutcome.IoConnecting; // IO 线程 15s 内连不上 → 挂载失败
            // 首轮保持生产退避：StartAsync 内启动的监视循环落在退避期，不会抢在断言之前重试挂载改写状态
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.Equal(1, _importRuns);
            Assert.Equal("Error", provider.GetStatus("i2").State);

            World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
            MySqlSyncProvider.SeedBackoffFloor = TimeSpan.Zero; // 第二轮让重试立刻发生（退避逻辑另有用例）
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.Equal(1, _importRuns); // 没有重灌
            Assert.Null(provider.ReplicaReady(job));
            Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-i2.sql"))); // 消费完清理
        });
    }
}
