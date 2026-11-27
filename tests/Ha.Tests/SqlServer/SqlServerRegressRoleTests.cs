using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 接管与降级回归（DBS-17 / 24 / 27）：接管有预算、预算耗尽也恢复可写并如实告警；接管失败由主循环自愈重试；
/// 降级幂等、尾日志经限速通道推送、对端不可达时尾日志留给人工抢救。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressRoleTests : SqlServerEnvBase
{
    private void PlantPending(FakeSqlNode node, int count)
    {
        var database = DbOf(node);
        var lsn = database.RestoredLsn;
        string? last = null;
        for (var i = 0; i < count; i++)
        {
            last = PlantLogBackup(node, database.FamilyGuid, lsn, lsn + 1000); // 文件名由辅助方法按目录内最新文件单调生成
            lsn += 1000;
        }
        node.WriteFile(BackupLayout.PushedWatermarkFileName, last!);
    }

    [Fact]
    public async Task PromoteBudgetExhausted_RecoversAnyway_AndReportsTheUnappliedTail()
    {
        var a = Node("A");
        var database = DbOf(a);
        database.State = "RESTORING";
        var job = a.Job(configure: j => j.Settings[SettingsKeys.PromoteBudgetSec] = "1");
        var startLsn = database.RestoredLsn;
        PlantPending(a, 8);
        a.Db.OnExec = async (sql, ct) => { if (sql.StartsWith("RESTORE LOG", StringComparison.Ordinal)) await Task.Delay(400, ct); };

        var promoteError = await Provider.PromoteAsync(job);
        Assert.True(promoteError is null, promoteError);

        Assert.Equal("ONLINE", database.State);                       // 预算耗尽也恢复可写，VIP 不会绑在一个还原态的库上
        Assert.InRange(database.RestoredLsn, startLsn + 1000, startLsn + 7000); // 应用了一部分，没有全部应用
        Assert.Equal(8, Directory.EnumerateFiles(a.TaskDir(), "log_*.trn").Count()); // 未应用的文件原样保留，供人工核对
        Assert.Contains(Errors(), m => m.Contains("接管预算") && m.Contains("未应用"));
        Assert.Contains("预算", Provider.GetStatus(a.JobId).LastError);
        Assert.False(NodeStateStore.GetInitialSyncDone(a.JobId));     // 对新备尚未种子
    }

    [Fact]
    public async Task PromoteWithoutBudget_AppliesEverythingBeforeRecovery()
    {
        var a = Node("A");
        var database = DbOf(a);
        database.State = "RESTORING";
        var job = a.Job(configure: j => j.Settings[SettingsKeys.PromoteBudgetSec] = "0");
        PlantPending(a, 5);
        var expected = database.RestoredLsn + 5000;

        var promoteError = await Provider.PromoteAsync(job);
        Assert.True(promoteError is null, promoteError);

        Assert.Equal("ONLINE", database.State);
        Assert.Equal(expected, database.RestoredLsn);                 // 数据优先：全部应用完才恢复
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task PromoteFailure_IsRetriedByThePrimaryLoop_UntilWritable()
    {
        SqlServerSyncProvider.PromoteRetryInterval = TimeSpan.FromMilliseconds(400);
        var a = Node("A");
        var database = DbOf(a);
        database.State = "RESTORING";
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        var failRecovery = 1;
        a.Db.BeforeExec = sql => sql.StartsWith("RESTORE DATABASE", StringComparison.Ordinal) && Volatile.Read(ref failRecovery) == 1
            ? new SqlServerError("fake", "SQL 错误 3013: RESTORE DATABASE is terminating abnormally.", sqlErrorNumber: 3013)
            : null;

        var error = await Provider.PromoteAsync(job);

        Assert.Contains("将自动重试", error);                          // 失败不静默
        Assert.Equal("RESTORING", database.State);
        Assert.Equal("Error", Provider.GetStatus(a.JobId).State);

        Volatile.Write(ref failRecovery, 0);
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => database.State == "ONLINE"), "主循环没有把库恢复可写");
        await Provider.StopAsync(a.Job());

        Assert.Null(Provider.GetStatus(a.JobId).LastError);
        Assert.Contains(a.Db.Sql(), s => s.StartsWith("BACKUP LOG")); // 恢复后照常开始日志备份
    }

    [Fact]
    public async Task Demote_TakesTailLog_PushesItThroughTheThrottle_AndIsIdempotent()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        database.Write(2);

        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));

        Assert.Equal("RESTORING", database.State);                    // 取完尾日志本机不再可写
        var tail = LogBackupFile.Newest(a.LogBackups())!;
        Assert.Contains(a.Db.Sql(), s => s.StartsWith("BACKUP LOG") && s.Contains("NORECOVERY"));
        Assert.Contains(Transfer.Ops, o => o == "push-stream " + Path.Combine(a.TaskDir(), tail)); // 经限速通道，不是裸推送
        Assert.Contains(Transfer.Ops, o => o.StartsWith("push ") && o.EndsWith(BackupLayout.PushedWatermarkFileName));
        Assert.Equal(tail, a.ReadMarker());
        Assert.Equal("broken", PeerStatus(a));                        // 降级后不续接新主的链：等重新种子
        Assert.Null(Provider.GetStatus(a.JobId).LastError);

        var backupsBefore = a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG"));
        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));    // 重复调用：库已在还原态，不再取尾日志
        Assert.Equal(backupsBefore, a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG")));
        Assert.Null(Provider.GetStatus(a.JobId).LastError);           // 不误报「切换点事务可能丢失」
    }

    [Fact]
    public async Task Demote_WhenPeerIsUnreachable_KeepsTailForSalvage_AndStillBecomesStandby()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job();
        var database = DbOf(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Transfer.Online = false;

        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));

        Assert.Equal("RESTORING", database.State);
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(a.TaskDir(), BackupLayout.LocalTailDirName), "*.trn")); // 尾日志留给人工抢救
        Assert.Contains("尾日志", Provider.GetStatus(a.JobId).LastError);
        Assert.Contains(Errors(), m => m.Contains("切换点事务可能丢失"));
        Assert.Contains("已降级", Provider.GetStatus(a.JobId).Lag);
        Assert.NotNull(Provider.ReplicaReady(job));                    // 没有对端确认过的日志链：不放行自动接管
    }
}
