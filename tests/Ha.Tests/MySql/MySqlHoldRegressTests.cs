using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;

namespace Ha.Tests;

/// <summary>
/// 「数据分叉待人工裁决」与「完全镜像 / 种子到达」之间的交互回归（fix-mysql 第二轮）。
/// 背景：真实引擎 e2e 发现 GTID 分叉 → 新主执行完全镜像 → 旧主重灌挂载成功，状态却仍停在「待裁决、未就绪」
///（就绪观测落在待裁决标记清除之前，被改写成 Error）。本轮守住：裁决后的种子到达即解除待裁决并重新就绪；
/// 早于裁决的陈旧种子不能解除待裁决；一直导入不了的种子会被放弃，主侧才肯重推。离线（假实例），不依赖数据库。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlHoldRegressTests : MySqlEnvBase
{
    private int _dumpRuns;
    private int _importRuns;
    private (int Code, string Err)? _importExit;

    private const string DumpText = "-- MySQL dump 10.13\n-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\nCREATE DATABASE `appdb`;\n";

    private void InstallFakeTools()
    {
        MySqlTools.RunOverride = (exe, args, password, stdin, ct) =>
        {
            if (Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal))
            {
                _dumpRuns++;
                var outFile = args.First(a => a.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                File.WriteAllText(outFile, DumpText);
                return Task.FromResult((0, ""));
            }
            _importRuns++;
            return Task.FromResult(_importExit ?? (0, ""));
        };
    }

    private static void LoginWorks() => MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((true, ""));

    /// <summary>让 A（旧主）进入「GTID 分叉待人工裁决」：基线 1-5，升主窗口后本机写到 1-8，新主只有 1-5。
    /// 返回的 Provider 实例是 A 侧那个——生产里 Provider 是单例，降级与随后的备角色启动共用同一份内存状态，
    /// 用例也必须复用它（换一个实例等于服务重启，内存里的待裁决就没了）。</summary>
    private async Task<(TestNode A, TestNode B, SyncJobDefinition JobA, SyncJobDefinition JobB, MySqlSyncProvider OldPrimary)> EnterDivergenceHoldAsync()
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
        var jobA = Job("hold", 43306, 43307, bin);
        var jobB = Job("hold", 43307, 43306, bin);
        var oldPrimary = new MySqlSyncProvider();
        await As(a, async () =>
        {
            File.WriteAllText(Path.Combine(a.ConfigDir, "mysql-gtid-baseline-hold.txt"), sid + ":1-5");
            var err = await oldPrimary.DemoteAsync(jobA, "127.0.0.1");
            Assert.Contains("数据分叉", err);
            Assert.True(File.Exists(Path.Combine(a.SeedDir, "hold-hold.pending")));
        });
        return (a, b, jobA, jobB, oldPrimary);
    }

    /// <summary>引擎的完全镜像：落盘标记置回 false 后立即 reconcile（InitialSyncAsync 识别为强制重做）。
    /// 强制信号是「Provider 内存里的已完成标记仍为真、落盘值被置回 false」——新主的 Provider 实例此前
    /// 推送过种子（内存标记为真），调用方须用同一个实例。返回新主视角的传输通道（对端根 = 旧主的配置目录）。</summary>
    private static async Task<FakeTransfer> ForcedResyncOnNewPrimaryAsync(
        TestNode a, TestNode b, SyncJobDefinition jobB, MySqlSyncProvider newPrimary)
    {
        var bToA = new FakeTransfer(a.ConfigDir);
        await As(b, async () =>
        {
            SyncRuntime.Configure(bToA, "127.0.0.1", "B");
            NodeStateStore.SetInitialSyncDone(jobB.Id, false, "manual-resync");
            Assert.Null(await newPrimary.InitialSyncAsync(jobB, NodeRole.Primary, CancellationToken.None));
        });
        return bToA;
    }

    [Fact]
    public async Task DivergenceHold_IsLiftedByForcedResyncSeed_AndOldPrimaryBecomesReadyAgain()
    {
        var (a, b, jobA, jobB, oldPrimary) = await EnterDivergenceHoldAsync();
        var newPrimary = new MySqlSyncProvider();
        await As(b, async () =>
        {
            NodeStateStore.SetInitialSyncDone(jobB.Id, true); // 新主此前作为备机导入过种子：Provider 内存标记为真
            SyncRuntime.Configure(new FakeTransfer(a.ConfigDir), "127.0.0.1", "B");
            Assert.True(await newPrimary.PeerHasReplicaAsync(jobB, CancellationToken.None)); // 裁决前不自动重种子
        });
        var bToA = await ForcedResyncOnNewPrimaryAsync(a, b, jobB, newPrimary);

        // 强制路径：旧主的待裁决标记被清除（人工裁决已执行），新种子落在旧主
        Assert.Contains(bToA.Ops, op => op == "delete hold-hold.pending");
        Assert.False(File.Exists(Path.Combine(a.SeedDir, "hold-hold.pending")));
        Assert.True(File.Exists(Path.Combine(a.SeedDir, "seed-hold.sql")));

        // 旧主以备角色启动：导入 → 挂载 → 解除待裁决 → 重新就绪（状态不再是「待裁决」）
        string stateBeforeStop = "", lag = "", lastError = "";
        await As(a, async () =>
        {
            await oldPrimary.StartAsync(jobA, NodeRole.Standby, CancellationToken.None); // 同一个实例：内存里仍是待裁决
            var st = oldPrimary.GetStatus("hold");
            (stateBeforeStop, lag, lastError) = (st.State, st.Lag, st.LastError ?? "");
            Assert.Null(oldPrimary.ReplicaReady(jobA)); // 不等监视循环的下一拍
            await oldPrimary.StopAsync(jobA);
        });
        Assert.Equal(1, _importRuns);
        Assert.Equal("CaughtUp", stateBeforeStop);
        Assert.DoesNotContain("待人工裁决", lag);
        Assert.Empty(lastError);
        Assert.Contains(a.Db.Sql, s => s.Contains("SOURCE_AUTO_POSITION=1"));
        Assert.Contains(Events(), e => e.Level == "INFO" && e.Message.Contains("待裁决/等待重种子已由到达的种子解除"));
        Assert.False(File.Exists(Path.Combine(a.SeedDir, "seed-hold.sql"))); // 消费完清理
        await As(a, () =>
        {
            Assert.True(NodeStateStore.GetInitialSyncDone("hold"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DivergenceHold_MarkerRemovedByOperator_BecomesAwaitingReseed_NotStuckOnHold()
    {
        // 新主已执行完全镜像、种子还在路上：旧主的标记已被删。界面必须如实显示「等待新主推送」，而不是继续
        // 显示「等待人工裁决」——人已经裁决过了
        var (a, _, jobA, _, oldPrimary) = await EnterDivergenceHoldAsync();
        await As(a, async () =>
        {
            File.Delete(Path.Combine(a.SeedDir, "hold-hold.pending")); // 新主强制路径经传输通道删除
            await oldPrimary.StartAsync(jobA, NodeRole.Standby, CancellationToken.None);
            var st = oldPrimary.GetStatus("hold"); // 停监视循环之前取（StopAsync 会把状态置 Paused）
            await oldPrimary.StopAsync(jobA);
            Assert.Equal("Idle", st.State);
            Assert.Contains("等待新主推送全量种子", st.Lag);
            Assert.DoesNotContain("待人工裁决", st.Lag);
            Assert.NotNull(oldPrimary.ReplicaReady(jobA)); // 种子没到：仍未就绪
        });
        Assert.Equal(0, _importRuns);
    }

    [Fact]
    public async Task DivergenceHold_StaleSeedPredatingTheDecision_IsDiscardedNotImported()
    {
        // 分叉前推送、本机一直没来得及消费的旧种子：内容比分叉还旧，不能拿它解除待裁决
        //（待裁决期间到达的种子一律不导入——不按 mtime 判陈旧，反向用例见 MySqlR3RegressTests）
        var (a, _, jobA, _, oldPrimary) = await EnterDivergenceHoldAsync();
        await As(a, async () =>
        {
            Directory.CreateDirectory(a.SeedDir);
            var stale = Path.Combine(a.SeedDir, "seed-hold.sql");
            File.WriteAllText(stale, DumpText);
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
            await oldPrimary.StartAsync(jobA, NodeRole.Standby, CancellationToken.None);
            await oldPrimary.StopAsync(jobA);
            Assert.NotNull(oldPrimary.ReplicaReady(jobA));
            Assert.True(File.Exists(Path.Combine(a.SeedDir, "hold-hold.pending"))); // 待裁决原样保留
        });
        Assert.Equal(0, _importRuns);
        Assert.False(File.Exists(Path.Combine(a.SeedDir, "seed-hold.sql")));
        Assert.Contains(Events(), e => e.Level == "WARN" && e.Message.Contains("不导入"));
    }

    [Fact]
    public async Task DivergenceHold_SurvivesServiceRestart_NotMisreportedAsFreshStandby()
    {
        // 服务重启后内存里的待裁决没了，只剩磁盘上的标记：不能被当成「全新备机等待初始数据」，
        // 主侧也仍要被这个标记挡着不自动重种子
        var (a, b, jobA, jobB, _) = await EnterDivergenceHoldAsync();
        await As(a, async () =>
        {
            var restarted = new MySqlSyncProvider(); // 上个进程周期的内存态不存在
            await restarted.StartAsync(jobA, NodeRole.Standby, CancellationToken.None);
            var st = restarted.GetStatus("hold");
            await restarted.StopAsync(jobA);
            Assert.Equal("Error", st.State);
            Assert.Contains("待人工裁决", st.Lag);
            Assert.DoesNotContain("全新备机", st.Lag);
            Assert.NotNull(restarted.ReplicaReady(jobA));
            Assert.False(NodeStateStore.GetInitialSyncDone("hold"));
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.StartsWith("CHANGE ", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(a.SeedDir, "hold-hold.pending")));
        await As(b, async () =>
        {
            SyncRuntime.Configure(new FakeTransfer(a.ConfigDir), "127.0.0.1", "B");
            NodeStateStore.SetInitialSyncDone(jobB.Id, true);
            Assert.True(await new MySqlSyncProvider().PeerHasReplicaAsync(jobB, CancellationToken.None));
        });
    }

    [Fact]
    public async Task UnimportableSeed_IsGivenUpAfterThreeFailures_SoPrimaryResends()
    {
        // 主侧见「对端种子未消费」就不重推：一份始终导入不了的种子如果一直留着，两边永远僵持
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        InstallFakeTools();
        LoginWorks();
        MySqlSyncProvider.SeedBackoffFloor = TimeSpan.Zero; // 退避逻辑另有用例；这里让每次尝试立刻发生
        var transfer = new FakeTransfer(b.ConfigDir);
        var jobA = Job("giveup", 43306, 43307, bin);
        var jobB = Job("giveup", 43307, 43306, bin);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(1, _dumpRuns);

        _importExit = (1, "ERROR 1064 (42000): You have an error in your SQL syntax");
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                await provider.StartAsync(jobB, NodeRole.Standby, CancellationToken.None);
                await provider.StopAsync(jobB);
            }
            Assert.Equal(3, _importRuns);
            Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-giveup.sql"))); // 放弃这份种子
            Assert.Equal("Error", provider.GetStatus("giveup").State);
        });
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("连续 3 次导入失败"));

        // 主侧：对端已无待消费种子 → 重新导出推送
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            var primary = new MySqlSyncProvider();
            Assert.False(await primary.PeerHasReplicaAsync(jobA, CancellationToken.None));
            Assert.Null(await primary.InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(2, _dumpRuns);
        Assert.True(File.Exists(Path.Combine(b.SeedDir, "seed-giveup.sql")));

        // 新种子能导入（故障已排除）：新种子的失败计数从零开始，照常成功
        _importExit = null;
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            await provider.StartAsync(jobB, NodeRole.Standby, CancellationToken.None);
            Assert.Null(provider.ReplicaReady(jobB));
            await provider.StopAsync(jobB);
        });
        Assert.Equal(4, _importRuns);
        Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-giveup.sql")));
    }

    [Fact]
    public async Task MissingImportTool_DoesNotBurnTheSeed()
    {
        // mysql 客户端缺失是环境问题不是种子的问题：不累计放弃次数，种子留着等工具装好
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        InstallFakeTools();
        LoginWorks();
        MySqlSyncProvider.SeedBackoffFloor = TimeSpan.Zero;
        var transfer = new FakeTransfer(b.ConfigDir);
        var jobA = Job("tool", 43306, 43307, bin);
        var jobB = Job("tool", 43307, 43306, bin);
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None));
        });
        // 备机的 BinDir 下没有 mysql.exe
        var noBin = Path.Combine(Root, "no-client-bin");
        Directory.CreateDirectory(noBin);
        jobB.Settings[MySqlSettingKeys.BinDir] = noBin;
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                await provider.StartAsync(jobB, NodeRole.Standby, CancellationToken.None);
                await provider.StopAsync(jobB);
            }
            Assert.Equal(0, _importRuns); // 工具缺失：导入根本没发起
            Assert.Contains("未找到 mysql", provider.GetStatus("tool").LastError);
        });
        Assert.True(File.Exists(Path.Combine(b.SeedDir, "seed-tool.sql"))); // 种子没被删
        Assert.Equal(1, _dumpRuns); // 主侧也没有被逼着重做全量导出
    }
}
