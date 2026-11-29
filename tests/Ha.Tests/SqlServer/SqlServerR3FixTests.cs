using System.Diagnostics;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核（db-b1/db-b2）在 SQL Server Provider 里确认的缺陷的回归：
/// 主循环运行期间的重种子（R3S-01）、成功降级后的解冻钩子（R3S-03）、冻结中的主库被接管（R3S-04）、
/// 重新种子标志不过期（R3S-05）。每条先红后绿。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerR3FixTests : SqlServerEnvBase
{
    private static string FlagPath(FakeSqlNode node) => Path.Combine(node.TaskDir(), BackupLayout.ReseedingFlagFileName);

    // ---------- R3S-01：主循环运行期间的重种子 ----------

    [Fact]
    public async Task ReseedWhileThePrimaryLoopIsRunning_KeepsTheNewChainUnbroken()
    {
        // 接管后新主的 reconcile、对端副本探测触发的重种子都在主循环运行中执行。全量备份的重做起点是备份开始时的检查点：
        // 备份期间与「备份结束、种子收尾」之间主循环取的日志备份若被种子收尾整批清掉，下一条日志在备侧就报 4305。
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            primary.Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));

            // 全量备份耗时 3 秒，期间业务持续写入
            a.Db.OnExec = async (sql, ct) =>
            {
                if (!sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) return;
                for (var i = 0; i < 12; i++)
                {
                    primary.Write(1);
                    await Task.Delay(250, ct);
                }
            };
            var seedWatch = Stopwatch.StartNew();
            Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None));
            Assert.True(seedWatch.Elapsed >= TimeSpan.FromSeconds(3), "全量备份没有按预期耗时，测试前提不成立");

            // 种子结束后主循环的下一条日志备份必须能接上新的全量基准，并一直追平
            Assert.True(await UntilAsync(() => standby.RestoredLsn >= primary.Lsn, 10000),
                $"种子后备侧没有追上：主 {primary.Lsn} / 备 {standby.RestoredLsn}，对端状态 {PeerStatus(b)}，备侧错误 {Provider.GetStatus(b.JobId).LastError}");
            await Task.Delay(2500); // 再跑几个备份间隔，确认链路持续完好
            Assert.Equal("caught_up", PeerStatus(b));
            Assert.Null(Provider.GetStatus(b.JobId).LastError);
            Assert.DoesNotContain(b.Db.Sql(), s => s.Contains("WITH RECOVERY")); // 备库从未被断链逼到「恢复可写」
            Assert.DoesNotContain(Errors(), m => m.Contains("日志链断裂"));
            Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None));
            Assert.DoesNotContain(Errors(), m => m.Contains("同步持续异常"));
        }
        finally
        {
            a.Db.OnExec = null;
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task SeedWhileThePrimaryLoopIsRunning_TakesNoLogBackupUntilTheSeedIsDone()
    {
        // 互斥的正面断言：种子进行期间主循环不做 BACKUP LOG；种子收尾后生产记录与盘上日志链一致（首条日志接得上全量）
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        var releaseBackup = new SemaphoreSlim(0);
        var backupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Db.OnExec = async (sql, ct) =>
        {
            if (!sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) return;
            backupStarted.TrySetResult(true);
            await releaseBackup.WaitAsync(ct);
        };
        try
        {
            var seed = Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.True(await Task.WhenAny(backupStarted.Task, Task.Delay(5000)) == backupStarted.Task, "种子没有开始全量备份");
            // 从这一刻起种子已持有互斥量：之前主循环可能正有一轮备份在飞，不算在种子头上
            var logsWhenSeedHoldsGate = a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG", StringComparison.Ordinal));
            await Task.Delay(2500); // 跨两个备份间隔
            var logsDuringSeed = a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG", StringComparison.Ordinal)) - logsWhenSeedHoldsGate;
            Assert.Equal(0, logsDuringSeed); // 种子期间主循环让路
            Assert.Equal("Syncing", Provider.GetStatus(a.JobId).State);

            releaseBackup.Release();
            Assert.Null(await seed);
            Assert.True(await UntilAsync(() => a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG", StringComparison.Ordinal)) >= 2), "种子结束后主循环没有恢复日志备份");
            await Provider.StopAsync(job);

            // 生产记录与盘上一致：记录里的每个文件都在，且没有不在记录里的日志备份
            var journal = File.ReadAllLines(Path.Combine(a.TaskDir(), BackupLayout.ProducedJournalFileName))
                .Select(l => l.Split('\t')[0]).ToHashSet(StringComparer.Ordinal);
            var onDisk = a.LogBackups().ToHashSet(StringComparer.Ordinal);
            Assert.True(onDisk.SetEquals(journal), $"生产记录与盘上不一致：记录 {string.Join(",", journal)} / 盘上 {string.Join(",", onDisk)}");
        }
        finally
        {
            releaseBackup.Release();
            a.Db.OnExec = null;
            await Provider.StopAsync(job);
        }
    }

    [Fact]
    public async Task RoleChangeDuringASeed_AbortsTheSeed_InsteadOfRacingOrBlocking()
    {
        // 种子会对本机做全量备份、对对端做 RESTORE … WITH REPLACE：本机角色/可写性即将改变时必须先停下来，
        // 否则降级（引擎在 Provider.DemoteAsync 上同步等待）会被一次长种子卡住
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        var releaseBackup = new SemaphoreSlim(0);
        var backupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Db.OnExec = async (sql, ct) =>
        {
            if (!sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) return;
            backupStarted.TrySetResult(true);
            await releaseBackup.WaitAsync(ct);
        };
        var seedPushesBefore = Transfer.Pushed().Count(p => Path.GetFileName(p).StartsWith("seed_", StringComparison.Ordinal)); // 上一轮种子（拉起主循环之前）已推过分片
        try
        {
            var seed = Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.True(await Task.WhenAny(backupStarted.Task, Task.Delay(5000)) == backupStarted.Task, "种子没有开始全量备份");

            var demoteWatch = Stopwatch.StartNew();
            Assert.Null(await Provider.DemoteAsync(job, "peer-host"));
            Assert.True(demoteWatch.Elapsed < TimeSpan.FromSeconds(5), $"降级被在途种子卡住：{demoteWatch.Elapsed}");

            var finished = await Task.WhenAny(seed, Task.Delay(5000));
            Assert.Same(seed, finished); // 种子被中止并返回，不是继续跑完
            var outcome = seed.Status == TaskStatus.RanToCompletion ? await seed : "<thrown: " + seed.Status + ">";
            Assert.NotNull(outcome);
            Assert.Contains("中止", outcome);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State); // 角色变更导致的中止不算失败
            Assert.Equal("RESTORING", DbOf(a).State); // 降级照常完成
            Assert.Equal(seedPushesBefore, Transfer.Pushed().Count(p => Path.GetFileName(p).StartsWith("seed_", StringComparison.Ordinal))); // 被中止的种子没有推分片
        }
        finally
        {
            releaseBackup.Release();
            a.Db.OnExec = null;
            await Provider.StopAsync(job);
        }
    }

    [Fact]
    public async Task RoleChangeQueuedWhileASeedWaitsForTheGate_SupersedesIt_AndNothingLeaksTheGate()
    {
        // 「取消源还没登记」窗口的另一侧：种子已经在等互斥量（主循环正占着它做日志备份），角色变更此时排队——
        // 种子拿到互斥量后必须按代次自行退出，并且把互斥量放回去
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        var release = new SemaphoreSlim(0);
        var holding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backups = 0;
        a.Db.OnExec = async (sql, ct) =>
        {
            if (!sql.StartsWith("BACKUP LOG", StringComparison.Ordinal) || Interlocked.Increment(ref backups) != 1) return;
            holding.TrySetResult(true);
            await release.WaitAsync(ct);
        };
        try
        {
            Assert.True(await Task.WhenAny(holding.Task, Task.Delay(5000)) == holding.Task, "主循环没有占住互斥量");
            var seed = Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None); // 在互斥量上等
            await Task.Delay(300);
            using var freezeToken = new CancellationTokenSource(3000);
            var freeze = Provider.FreezeWritesAsync(job, freezeToken.Token); // 角色变更排在它后面
            release.Release();

            Assert.Null(await freeze);
            var outcome = await seed;
            Assert.Contains("中止", outcome);
            Assert.True(DbOf(a).ReadOnly);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State);

            using var probe = new CancellationTokenSource(3000); // 互斥量若被漏放，这里会超时取消
            Assert.Null(await Provider.UnfreezeWritesAsync(job, probe.Token));
            Assert.False(DbOf(a).ReadOnly);
        }
        finally
        {
            release.Release();
            a.Db.OnExec = null;
            await Provider.StopAsync(job);
        }
    }

    // ---------- R3S-03：成功降级后的解冻钩子 ----------

    [Fact]
    public async Task UnfreezeAfterDemote_LeavesTheStandbyDatabaseNotWritable()
    {
        // 引擎真实顺序：Freeze → Drain → 对端升主 → DemoteAsync → StartAsync(Standby) → UnfreezeAllAsync（收尾清理）。
        // 备角色不变量：解冻钩子此时不得把刚降级的库恢复成可写
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        database.Write(2);
        Assert.Null(await Provider.FreezeWritesAsync(job, CancellationToken.None));
        Assert.NotNull(await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(1), CancellationToken.None)); // 单节点台：对端不会确认
        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));
        await Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        try
        {
            var unfreezeWatch = Stopwatch.StartNew();
            Assert.Null(await Provider.UnfreezeWritesAsync(job, CancellationToken.None));
            Assert.True(unfreezeWatch.Elapsed < TimeSpan.FromSeconds(2), "备角色的解冻不应去做任何恢复");
            await Task.Delay(2500); // 跨备侧轮询
            Assert.True(database.ReadOnly || database.State == "RESTORING", $"降级后的库被解冻成可写：State={database.State} ReadOnly={database.ReadOnly}");
            Assert.DoesNotContain(a.Db.Sql(), s => s.Contains("SET READ_WRITE") || s.Contains("WITH RECOVERY"));
            Assert.Null(Provider.GetStatus(a.JobId).LastError);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State);
            Assert.Equal("not_restoring", PeerStatus(a)); // 仍如实报告「不是可续接的副本，等待新主重新种子」（备角色启动会清掉降级时置的 broken，改由库状态说话）
        }
        finally
        {
            await Provider.StopAsync(job);
        }
    }

    // ---------- R3S-04：冻结中的主库被接管 ----------

    [Fact]
    public async Task PromoteOfAFrozenPrimary_OnlyRestoresWritable_WithoutReseedOrStaleDataAlarm()
    {
        // 隔离解除（RecoverAsync）与「对端升主失败、收回主角色」：库只读/还原态来自冻结与排空，日志链完好、对端副本健康。
        // 这种「升主」不是把备库升为主：不置待重新种子，不发「数据可能落后」的 ERROR
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None); // 本节点一直是主角色
        try
        {
            database.Write(2);
            var switchPoint = database.Lsn;
            Assert.Null(await Provider.FreezeWritesAsync(job, CancellationToken.None));
            Assert.True(database.ReadOnly);

            Assert.Null(await Provider.PromoteAsync(job));

            Assert.Equal("ONLINE", database.State);
            Assert.False(database.ReadOnly);
            Assert.True(NodeStateStore.GetInitialSyncDone(a.JobId)); // 对端副本健康：不需要重新种子
            Assert.True(Provider.GetStatus(a.JobId).InitialSyncDone);
            Assert.Null(Provider.GetStatus(a.JobId).LastError);
            Assert.DoesNotContain(Errors(), m => m.Contains("无效副本") || m.Contains("数据可能落后"));

            // 排空后（库在还原态）收回主角色同样成立：本机尾日志应用回去、恢复可写、不置待重新种子
            await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            database.Write(3);
            var drained = database.Lsn;
            Assert.NotNull(await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(1), CancellationToken.None)); // 对端未确认即预算到
            Assert.Equal("RESTORING", database.State);
            Assert.Null(await Provider.PromoteAsync(job));
            Assert.Equal("ONLINE", database.State);
            Assert.True(database.RestoredLsn >= drained);
            Assert.True(NodeStateStore.GetInitialSyncDone(a.JobId));
            Assert.DoesNotContain(Errors(), m => m.Contains("无效副本") || m.Contains("数据可能落后") || m.Contains("升主失败"));
            Assert.True(switchPoint <= drained);
        }
        finally
        {
            await Provider.StopAsync(job);
        }
    }

    // ---------- R3S-05：重新种子标志不过期 ----------

    [Fact]
    public async Task StaleReseedingFlagOnStandby_IsDiscardedWithAWarning_AndLogsAreAppliedAgain()
    {
        var (a, b) = await PairAsync();
        var standby = DbOf(b);
        try
        {
            DbOf(a).Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());

            // 上一次种子在对端还原阶段被服务停止取消：标志留在盘上，此后再没有种子来清它
            b.WriteFile(BackupLayout.ReseedingFlagFileName, DateTime.UtcNow.AddHours(-3).ToString("O"));
            var expectedLsn = standby.RestoredLsn + 1000;
            var delivered = PlantLogBackup(b, standby.FamilyGuid, standby.RestoredLsn, expectedLsn);
            b.WriteFile(BackupLayout.PushedWatermarkFileName, delivered);

            await Provider.StartAsync(b.Job(), NodeRole.Standby, CancellationToken.None);
            Assert.True(await UntilAsync(() => standby.RestoredLsn >= expectedLsn), "过期的重新种子标志仍让备侧暂停应用");
            await Provider.StopAsync(b.Job());
            Assert.False(File.Exists(FlagPath(b)));
            Assert.Contains(Warns(), m => m.Contains("重新种子") && m.Contains("过期"));
            Assert.Equal(delivered, b.ReadMarker());
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task StandbyPausedByReseedFlag_ReportsReseeding_AndPrimaryWithoutASeedTreatsItAsStale()
    {
        var (a, b) = await PairAsync();
        var standby = DbOf(b);
        try
        {
            DbOf(a).Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
            await Provider.StopAsync(a.Job()); // 主侧没有种子在途
            await Provider.StopAsync(b.Job());
            b.WriteFile(BackupLayout.ReseedingFlagFileName, DateTime.UtcNow.ToString("O")); // 新鲜的标志：备侧如实报告，而不是报告健康
            var delivered = PlantLogBackup(b, standby.FamilyGuid, standby.RestoredLsn, standby.RestoredLsn + 1000);
            b.WriteFile(BackupLayout.PushedWatermarkFileName, delivered);
            var lsnBefore = standby.RestoredLsn;

            await Provider.StartAsync(b.Job(), NodeRole.Standby, CancellationToken.None);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "reseeding"), "被标志暂停的备侧应报告 reseeding，实际 " + PeerStatus(b));
            Assert.Equal(lsnBefore, standby.RestoredLsn); // 暂停期间确实不应用

            // 主侧自己没有种子在途，对端却报「正在重新种子」= 标志是陈旧的：替对端清掉它（副本本身无需重灌）；
            // 清不掉才算不健康（没有节流时交给 reconcile 的重种子路径去纠正）
            SqlServerSyncProvider.MinReseedInterval = TimeSpan.Zero;
            Transfer.BeforeOp = path => path.EndsWith(BackupLayout.ReseedingFlagFileName, StringComparison.OrdinalIgnoreCase)
                ? new IOException("sharing violation")
                : null;
            Assert.False(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None));
            Assert.True(File.Exists(FlagPath(b)));
            Transfer.BeforeOp = null;
            Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None));
            Assert.True(await UntilAsync(() => standby.RestoredLsn > lsnBefore), "陈旧标志被清掉后备侧没有恢复应用");
            Assert.False(File.Exists(FlagPath(b)));
            Assert.Equal("caught_up", PeerStatus(b));
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }
}
