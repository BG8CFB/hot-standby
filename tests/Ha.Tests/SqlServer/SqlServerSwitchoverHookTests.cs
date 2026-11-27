using System.Diagnostics;
using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 计划内切换钩子（DBS-02 的 Provider 一侧）：冻结 = 库置只读（可解除）；排空 = 尾部日志备份 + 推送 + 等对端应用到位；
/// 解除 = 把本机尾日志应用回去再恢复可写。幂等、可取消；排空后主循环不自行解冻。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerSwitchoverHookTests : SqlServerEnvBase
{
    private static string PeerDir(FakeSqlNode a) => Path.Combine(Path.GetDirectoryName(a.TaskDir())!.Replace(a.Name + Path.DirectorySeparatorChar + "sqlbk", "peer-of-" + a.Name), Path.GetFileName(a.TaskDir()));

    [Fact]
    public async Task FreezeDrainUnfreeze_Sequence_IsIdempotent_AndReportsWhatIsMissing()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        try
        {
            database.Write(3);
            await Provider.StopAsync(job); // 先停主循环：否则冻结期间每秒仍有新的（空）日志备份，排空目标一直在变

            // 冻结：ALTER DATABASE … SET READ_ONLY WITH ROLLBACK IMMEDIATE；重复调用不再发语句
            Assert.Null(await Provider.FreezeWritesAsync(job, CancellationToken.None));
            Assert.True(database.ReadOnly);
            var alters = a.Db.Sql().Count(s => s.Contains("SET READ_ONLY WITH ROLLBACK IMMEDIATE"));
            Assert.Equal(1, alters);
            Assert.Null(await Provider.FreezeWritesAsync(job, CancellationToken.None));
            Assert.Equal(1, a.Db.Sql().Count(s => s.Contains("SET READ_ONLY WITH ROLLBACK IMMEDIATE")));

            // 排空：尾日志已备份并送达，但对端还没确认应用 → 预算内如实返回还差什么
            var reason = await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(2), CancellationToken.None);
            Assert.Contains("未排空", reason);
            Assert.Contains("还差 ", reason);
            Assert.Contains("个文件", reason);
            Assert.Equal(1, a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY")));
            Assert.False(database.State == "ONLINE" && !database.ReadOnly); // 只读或还原态：都不可写

            // 对端应用到位后再排空：不重复备份，返回成功
            // 主循环在冻结期间仍每秒产出（空的）日志备份，排空目标是「最后一个已送达的文件」：读对端目录里的推送水位
            var tail = (File.ReadAllText(Path.Combine(PeerDir(a), BackupLayout.PushedWatermarkFileName)) ?? "").Trim();
            Assert.True(LogBackupFile.IsLogBackup(tail));
            Directory.CreateDirectory(PeerDir(a));
            File.WriteAllText(Path.Combine(PeerDir(a), BackupLayout.PeerStateFileName),
                PeerState.Format(PeerState.Health.CaughtUp, tail, 0, "", DateTime.UtcNow));
            Assert.Null(await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(5), CancellationToken.None));
            Assert.Equal(1, a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY")));

            // 排空后主循环保持冻结，不报错也不自行解冻
            await Task.Delay(1500);
            Assert.False(database.State == "ONLINE" && !database.ReadOnly);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State);

            // 解除：置回可写；链路随即继续
            var pushedBefore = Transfer.Pushed().Count(p => p.EndsWith(".trn"));
            Assert.Null(await Provider.UnfreezeWritesAsync(job, CancellationToken.None));
            await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.Equal("ONLINE", database.State);
            Assert.False(database.ReadOnly);
            Assert.Contains(a.Db.Sql(), s => s.Contains("SET READ_WRITE WITH ROLLBACK IMMEDIATE"));
            database.Write(1);
            Assert.True(await UntilAsync(() => Transfer.Pushed().Count(p => p.EndsWith(".trn")) > pushedBefore), "解除冻结后没有恢复日志备份");
            Assert.Null(await Provider.UnfreezeWritesAsync(job, CancellationToken.None)); // 幂等
        }
        finally
        {
            await Provider.StopAsync(job);
        }
    }

    [Fact]
    public async Task DrainedReadOnlyDatabase_DemoteDoesNotTakeAnotherTail()
    {
        // 引擎在排空成功、对端升主之后才调 DemoteAsync：库仍是只读，切换点就是排空时那份尾日志，降级不该再取一个
        // （对端已经 ONLINE，再推过去的空尾日志无人应用）
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        database.Write(2);
        Assert.Null(await Provider.FreezeWritesAsync(job, CancellationToken.None));
        Assert.NotNull(await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(2), CancellationToken.None)); // 对端尚未确认
        var tail = (File.ReadAllText(Path.Combine(PeerDir(a), BackupLayout.PushedWatermarkFileName)) ?? "").Trim();
        Directory.CreateDirectory(PeerDir(a));
        File.WriteAllText(Path.Combine(PeerDir(a), BackupLayout.PeerStateFileName),
            PeerState.Format(PeerState.Health.CaughtUp, tail, 0, "", DateTime.UtcNow));
        Assert.Null(await Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(5), CancellationToken.None));
        var tailBackups = a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY"));
        var pushedLogs = Transfer.Pushed().Count(p => p.EndsWith(".trn"));

        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));

        Assert.Equal(tailBackups, a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY")));
        Assert.Equal(pushedLogs, Transfer.Pushed().Count(p => p.EndsWith(".trn")));
        Assert.Equal(tail, a.ReadMarker());                            // 游标就是切换点
        Assert.Null(Provider.GetStatus(a.JobId).LastError);
        Assert.True(database.ReadOnly);
    }

    [Fact]
    public async Task Drain_WithRealStandby_WaitsUntilPeerApplied_UnfreezeReappliesOwnTail()
    {
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            primary.Write(3);
            var switchPoint = primary.Lsn;

            var watch = Stopwatch.StartNew();
            Assert.Null(await Provider.DrainToPeerAsync(a.Job(), TimeSpan.FromSeconds(20), CancellationToken.None));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));

            Assert.Equal("RESTORING", primary.State);            // 尾部日志 WITH NORECOVERY：排空本身就是冻结
            Assert.Equal(switchPoint, standby.RestoredLsn);       // 对端已应用到切换点：切换点之前没有丢下的写入
            Assert.Contains(a.Db.Sql(), s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY, CHECKSUM"));
            Assert.Contains(Transfer.Ops, o => o.StartsWith("push ") && o.EndsWith(BackupLayout.PushedWatermarkFileName));

            await Task.Delay(1500);                               // 主循环看到还原态：当作等待，不报错、不自行解冻
            Assert.Equal("RESTORING", primary.State);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State);
            Assert.Null(Provider.GetStatus(a.JobId).LastError);

            // 切换中止回滚：把本机尾日志应用回去再恢复可写，切换点的最后一笔写入还在
            Assert.Null(await Provider.UnfreezeWritesAsync(a.Job(), CancellationToken.None));
            Assert.Equal("ONLINE", primary.State);
            Assert.True(primary.RestoredLsn >= switchPoint);

            // 回滚后链路继续：新写入照常到达对端，不需要重新种子
            primary.Write(2);
            var after = primary.Lsn;
            Assert.True(await UntilAsync(() => standby.RestoredLsn >= after), "回滚后备侧没有继续应用");
            Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None));
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task Drain_CancelledWhileWaitingForPeer_ReturnsPromptly()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        using var cts = new CancellationTokenSource(600);

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), cts.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(DbOf(a).State == "ONLINE" && !DbOf(a).ReadOnly); // 取消不打断已完成的冻结
        await Provider.StopAsync(job);
    }

    [Fact]
    public async Task Freeze_FailsWithReason_WhenTheDatabaseCannotBeSetReadOnly()
    {
        var a = Node("A");
        var job = a.Job();
        a.Db.BeforeExec = sql => sql.Contains("SET READ_ONLY", StringComparison.Ordinal)
            ? new SqlServerError("fake", "SQL 错误 5011: User must be the only person using the database.", sqlErrorNumber: 5011)
            : null;

        var reason = await Provider.FreezeWritesAsync(job, CancellationToken.None);

        Assert.Contains("无法将数据库 appdb 置为只读", reason);
        Assert.Contains("5011", reason);
        Assert.False(DbOf(a).ReadOnly);
    }

    [Fact]
    public async Task PrimaryLoop_SelfHealsAfterAnInterruptedSwitchover()
    {
        // 排空后引擎没走完（既没解除冻结也没降级）：以主角色重新启动后把本机尾日志应用回去、恢复可写
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        DbOf(a).Write(2);
        using var quick = new CancellationTokenSource(1500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider.DrainToPeerAsync(job, TimeSpan.FromSeconds(30), quick.Token));
        var switchPoint = database.RestoredLsn;
        Assert.Equal("RESTORING", database.State);

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None); // 引擎重新以主角色启动：解除遗留冻结，走自愈
        Assert.True(await UntilAsync(() => database.State == "ONLINE"), "主循环没有把排空后的库恢复可写");
        Assert.True(database.RestoredLsn >= switchPoint);
        await Provider.StopAsync(job);
    }
}
