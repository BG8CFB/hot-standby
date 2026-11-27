using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 主侧循环回归（DBS-05、DBS-11、DBS-19）：未种子不是故障；等待种子期间本机日志照常本地备份；
/// 推送失败时已推送的旧文件照常按保留期清理、未推送的不动；备份盘空间分级告警；种子类残留按时间回收。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressLoopTests : SqlServerEnvBase
{
    private SyncJobDefinition FastJob(FakeSqlNode a, Action<SyncJobDefinition>? configure = null) =>
        a.Job(configure: j =>
        {
            j.Settings[SettingsKeys.LogBackupIntervalSec] = "1";
            configure?.Invoke(j);
        });

    private FakeSqlInstance StandardPeer()
    {
        var peer = new FakeSqlInstance("peer");
        PeerInstanceIs(peer);
        return peer;
    }

    [Fact]
    public async Task UnseededPrimaryWithoutFullBackup_IdlesWithoutErrorEvents()
    {
        var a = Node("A", withFullBackup: false);
        StandardPeer();
        var job = FastJob(a);

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG")) >= 2));
        var status = Provider.GetStatus(a.JobId); // 停止前读：StopAsync 本身会把状态置为 Paused
        await Provider.StopAsync(job);

        Assert.Equal("Idle", status.State);                      // 等种子不是故障
        Assert.Contains("等待初始全量同步", status.Lag);
        Assert.Null(status.LastError);
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task UnseededPrimaryWithFullBackup_BacksUpLocallyToTruncateTheLog_ButDoesNotPush()
    {
        var a = Node("A");
        StandardPeer();
        var job = FastJob(a);
        DbOf(a).Write(5);

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => a.LogBackups().Count >= 2), "未种子期间没有做本地日志备份");
        var status = Provider.GetStatus(a.JobId);
        await Provider.StopAsync(job);

        Assert.Empty(Transfer.Pushed().Where(p => p.EndsWith(".trn"))); // 对端没有可应用的基准：不推送
        Assert.Equal("Idle", status.State);
        Assert.Contains("本地备份", status.Lag);
        Assert.Contains("未送达", status.Lag);
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task PushFailure_StillCleansPushedFilesPastRetention_AndKeepsUnpushedOnes()
    {
        var a = Node("A");
        StandardPeer();
        var job = FastJob(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StopAsync(job);

        // 对端离线前就已送达的一个旧文件，和一个 2 天前生成、尚未送达的文件（都写进了生产记录）
        var old = LogBackupFile.Name(DateTime.UtcNow.AddDays(-2));
        var unpushed = LogBackupFile.NameAfter(DateTime.UtcNow.AddDays(-2).AddSeconds(5), old);
        var oldPath = Path.Combine(a.TaskDir(), old);
        var unpushedPath = Path.Combine(a.TaskDir(), unpushed);
        File.WriteAllText(oldPath, "LOG|family|0|1000|appdb");
        File.WriteAllText(unpushedPath, "LOG|family|1000|2000|appdb");
        File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(unpushedPath, DateTime.UtcNow.AddDays(-2));
        File.AppendAllText(Path.Combine(a.TaskDir(), BackupLayout.ProducedJournalFileName), old + "\t17\r\n" + unpushed + "\t18\r\n");
        var peerDir = Path.Combine(Root, "peer-of-A", Path.GetFileName(a.TaskDir()));
        Directory.CreateDirectory(peerDir);
        File.WriteAllText(Path.Combine(peerDir, BackupLayout.AppliedMarkerFileName), old); // 对端已应用到 old
        a.WriteFile(BackupLayout.PushedWatermarkFileName, old); // 本机上次成功推送的水位（服务重启后内存游标没了，靠它识别「已推送」）

        Transfer.Online = false; // 对端离线：每轮推送都失败
        var restarted = new SqlServerSyncProvider(); // 生产记录只由 Provider 自己改写：换一个实例模拟服务重启后重新加载
        await restarted.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => restarted.GetStatus(a.JobId).State == "Error"));
        await restarted.StopAsync(job);
        var statusAfter = restarted.GetStatus(a.JobId);

        Assert.False(File.Exists(oldPath), "已确认推送且超保留期的文件应被清理");
        Assert.True(File.Exists(unpushedPath), "未送达的日志即使超保留期也不能删——删了就是日志链断洞");
        Assert.True(a.LogBackups().Count >= 2, "未送达的与停止前新备份的都应保留"); // unpushed + 至少一个本轮新备份
        Assert.Contains("不可用", statusAfter.LastError); // 状态如实说明推送失败的原因
    }

    [Fact]
    public async Task LowDiskSpace_RaisesTieredAlertsWithGuidance_NeverSilentlyFillsUp()
    {
        var a = Node("A");
        StandardPeer();
        var job = FastJob(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        SqlServerSyncProvider.DriveSpaceOverride = _ => (500L * 1024 * 1024, 10L * 1024 * 1024 * 1024); // 5%：严重
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Errors().Any(m => m.Contains("备份盘空间严重不足"))));
        await Provider.StopAsync(job);
        var warnsBefore = Warns().Count;

        SqlServerSyncProvider.DriveSpaceOverride = _ => (1024L * 1024 * 1024, 10L * 1024 * 1024 * 1024); // 10%：偏低（级别变化立即再报）
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Warns().Skip(warnsBefore).Any(m => m.Contains("备份盘空间偏低"))));
        await Provider.StopAsync(job);

        var alert = Warns().Concat(Errors()).First(m => m.Contains("备份盘空间"));
        Assert.Contains("不会被自动删除", alert);
        Assert.Contains("重新种子", alert);
        Assert.Equal("critical", SqlServerSyncProvider.SpaceAlertLevelOf(500L << 20, 10L << 30, 15, 5));
        Assert.Equal("warn", SqlServerSyncProvider.SpaceAlertLevelOf(1024L << 20, 10L << 30, 15, 5));
        Assert.Equal("", SqlServerSyncProvider.SpaceAlertLevelOf(5L << 30, 10L << 30, 15, 5));
        Assert.Equal("critical", SqlServerSyncProvider.SpaceAlertLevelOf(200L << 20, 10L << 30, 15, 5)); // 绝对下限
    }

    [Fact]
    public async Task StaleSeedArtifacts_AreReclaimedByAge_AfterTheSeed()
    {
        var a = Node("A");
        StandardPeer();
        var job = FastJob(a);
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        // 旧版本留下的全量基准与换代残留分片：字典序恒大于 log_…，按名字永远选不进清理
        foreach (var name in new[] { BackupLayout.BaselineBackupFileName, "seed_09.bak" })
        {
            var path = Path.Combine(a.TaskDir(), name);
            File.WriteAllText(path, "stale");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        }

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => !File.Exists(Path.Combine(a.TaskDir(), BackupLayout.BaselineBackupFileName))));
        await Provider.StopAsync(job);

        Assert.False(File.Exists(Path.Combine(a.TaskDir(), "seed_09.bak")));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), SeedBackup.ManifestFileName))); // 本轮清单还在
    }
}
