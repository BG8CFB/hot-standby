using System.Text.RegularExpressions;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 残缺文件与对端副本探测（DBS-01、DBS-08、DBS-09）：残缺/垃圾/空文件不进推送队列，备侧隔离后继续；
/// 备侧断链通过状态文件让主侧知道，主侧据此重新种子（带节流与针对性提示）。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressHealthTests : SqlServerEnvBase
{
    [Fact]
    public async Task FailedBackupLeavingZeroByteFile_FileIsRemovedAndNeverPushed()
    {
        var a = Node("A");
        PeerInstanceIs(new FakeSqlInstance("peer"));
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var attempts = 0;
        a.Db.BeforeExec = sql =>
        {
            if (!sql.StartsWith("BACKUP LOG", StringComparison.Ordinal) || Interlocked.Increment(ref attempts) != 1)
                return null;
            // 模拟备份命令失败且盘上留下了 0 字节目标文件
            var path = Regex.Match(sql, @"DISK='([^']+)'").Groups[1].Value;
            File.WriteAllBytes(path, new byte[0]);
            return new SqlServerError("fake", "SQL 错误 3013: BACKUP LOG is terminating abnormally.", sqlErrorNumber: 3013);
        };

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Transfer.Pushed().Count(p => p.EndsWith(".trn")) >= 2), "主侧没有继续推送");
        var finalState = Provider.GetStatus(a.JobId).State; // 停止前读：StopAsync 会把状态置为 Paused
        await Provider.StopAsync(job);

        Assert.Equal(0, Directory.EnumerateFiles(a.TaskDir(), "*.trn").Count(f => new FileInfo(f).Length == 0));
        Assert.All(File.ReadAllLines(Path.Combine(a.TaskDir(), BackupLayout.ProducedJournalFileName)),
            line => Assert.False(line.EndsWith("\t0", StringComparison.Ordinal), line)); // 生产记录里没有「0 字节」条目
        Assert.Equal("CaughtUp", finalState);
    }

    [Fact]
    public async Task StandbyQuarantinesUnusableBackups_AndAppliesTheValidOnes()
    {
        var (a, b) = await PairAsync();
        DbOf(a).Write(1);
        Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
        await Provider.StopAsync(a.Job());
        await Provider.StopAsync(b.Job());
        var standby = DbOf(b);
        var family = standby.FamilyGuid;
        var baseLsn = standby.RestoredLsn;
        var cursor = b.ReadMarker();

        // 备侧目录里混进：空文件、截断文件、垃圾内容，以及一个真正的下一段日志
        var n0 = LogBackupFile.NameAfter(DateTime.UtcNow, cursor);
        var n1 = LogBackupFile.NameAfter(DateTime.UtcNow, n0);
        var n2 = LogBackupFile.NameAfter(DateTime.UtcNow, n1);
        var n3 = LogBackupFile.NameAfter(DateTime.UtcNow, n2);
        b.WriteFile(n0, "");
        b.WriteFile(n1, $"LOG|{family}|{baseLsn}|{baseLsn + 4000}|appdb|TRUNC");
        b.WriteFile(n2, "this is not a backup file");
        b.WriteFile(n3, $"LOG|{family}|{baseLsn}|{baseLsn + 4000}|appdb");
        b.WriteFile(BackupLayout.PushedWatermarkFileName, n3);

        var caughtUp = await Provider.CatchUpAsync(b.Job(), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.True(caughtUp);                                   // 没有卡死在坏文件上
        Assert.Equal(baseLsn + 4000, standby.RestoredLsn);       // 真正的那一段应用上了
        Assert.Equal(n3, b.ReadMarker());
        var quarantined = Directory.Exists(Path.Combine(b.TaskDir(), BackupLayout.QuarantineDirName))
            ? Directory.EnumerateFiles(Path.Combine(b.TaskDir(), BackupLayout.QuarantineDirName)).Select(Path.GetFileName).ToList()
            : new List<string?>();
        Assert.Contains(n0, quarantined);
        Assert.Contains(n1, quarantined);
        Assert.Contains(n2, quarantined);
        Assert.Contains(Errors(), m => m.Contains("无法应用"));
        Assert.Null(Provider.GetStatus(b.JobId).LastError);
    }

    [Fact]
    public async Task BrokenChainOnStandby_IsReportedToPrimary_WhichReseeds()
    {
        SqlServerSyncProvider.MinReseedInterval = TimeSpan.Zero;
        var (a, b) = await PairAsync();
        DbOf(a).Write(1);
        Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
        Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None)); // 健康：不需要重种子
        await Provider.StopAsync(a.Job());
        await Provider.StopAsync(b.Job());
        var standby = DbOf(b);

        // 备侧只收到断洞之后的文件（中间丢了一段）
        var gap = LogBackupFile.NameAfter(DateTime.UtcNow, b.ReadMarker());
        b.WriteFile(gap, $"LOG|{standby.FamilyGuid}|{standby.RestoredLsn + 100000}|{standby.RestoredLsn + 101000}|appdb");
        b.WriteFile(BackupLayout.PushedWatermarkFileName, gap);

        var caughtUp = await Provider.CatchUpAsync(b.Job(), TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.False(caughtUp);
        Assert.Equal("Error", Provider.GetStatus(b.JobId).State);
        Assert.Contains("4305", Provider.GetStatus(b.JobId).LastError);
        Assert.False(NodeStateStore.GetInitialSyncDone(b.JobId));
        Assert.Contains(Errors(), m => m.Contains("日志链断裂") && m.Contains("其它日志备份"));
        Assert.Equal("broken", PeerStatus(b));
        Assert.False(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None)); // 主侧据实得知对端副本不可用
    }

    [Fact]
    public async Task BrokenRightAfterASeed_IsHeldWithTargetedHint_InsteadOfReseedingEveryMinute()
    {
        var (a, b) = await PairAsync(); // 默认最短重种子间隔 10 分钟
        DbOf(a).Write(1);
        Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
        await Provider.StopAsync(a.Job());
        await Provider.StopAsync(b.Job());
        var standby = DbOf(b);
        var gap = LogBackupFile.NameAfter(DateTime.UtcNow, b.ReadMarker());
        b.WriteFile(gap, $"LOG|{standby.FamilyGuid}|{standby.RestoredLsn + 100000}|{standby.RestoredLsn + 101000}|appdb");
        b.WriteFile(BackupLayout.PushedWatermarkFileName, gap);
        await Provider.CatchUpAsync(b.Job(), TimeSpan.FromSeconds(10), CancellationToken.None);
        a.Db.ForeignBackupRows.Add(new Dictionary<string, string> { ["info"] = "2026-11-20 03:00:00 由 SA 备份到 D:\\bak\\appdb.trn" });

        Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None)); // 刚种子完不久：暂缓

        Assert.Contains(Warns(), m => m.Contains("暂不重复重种子") && m.Contains("不由本模块产生的日志备份") && m.Contains("D:\\bak\\appdb.trn"));
    }

    [Fact]
    public async Task PrimaryProbe_WithoutPeerStateFile_FallsBackToAppliedMarker()
    {
        var a = Node("A");
        var peerDir = Path.Combine(Root, "peer-of-A", Path.GetFileName(a.TaskDir()));
        Assert.False(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None)); // 既无状态文件也无游标：没有副本
        Directory.CreateDirectory(peerDir);
        File.WriteAllText(Path.Combine(peerDir, BackupLayout.AppliedMarkerFileName), LogBackupFile.Name(DateTime.UtcNow));
        Assert.True(await Provider.PeerHasReplicaAsync(a.Job(), CancellationToken.None));
    }

    private SyncJobDefinition SeededFastJob(FakeSqlNode a)
    {
        var peer = new FakeSqlInstance("peer");
        PeerInstanceIs(peer);
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult());
        Provider.StopAsync(job).GetAwaiter().GetResult(); // StartAsync 会解除暂停门
        return job;
    }

    [Fact]
    public async Task BackupCommandFailsAfterTheFileWasFullyWritten_FileIsKeptRegisteredAndShipped()
    {
        // 「服务端已写完、应答没收到」：文件是完整的日志链一环（事务日志已在这一点截断），删掉就是数据丢失
        var a = Node("A");
        var job = SeededFastJob(a);
        var database = DbOf(a);
        var fired = 0;
        a.Db.BeforeExec = sql =>
        {
            if (!sql.StartsWith("BACKUP LOG", StringComparison.Ordinal) || Interlocked.Increment(ref fired) != 1) return null;
            var path = Regex.Match(sql, @"DISK='([^']+)'").Groups[1].Value;
            database.Write(1);
            File.WriteAllText(path, SqlServerFakeEngine.FakeBackupFile.LogText(database));
            database.RestoredLsn = database.Lsn;
            return new SqlServerError("fake", "SQL 错误 -1: Operation cancelled by user.", sqlErrorNumber: -1);
        };

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Transfer.Pushed().Count(p => p.EndsWith(".trn")) >= 2));
        await Provider.StopAsync(job);

        var kept = a.LogBackups().OrderBy(n => n, StringComparer.Ordinal).First(); // 最老的那个就是失败那次留下的完整文件
        Assert.Contains(kept, Transfer.Pushed().Select(p => Path.GetFileName(p)));
        Assert.False(Directory.Exists(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName)));  // 没有被当成残缺文件
        Assert.Contains(Warns(), m => m.Contains("完整的日志备份") && m.Contains("已登记续用"));
        Assert.Contains(kept, File.ReadAllText(Path.Combine(a.TaskDir(), BackupLayout.ProducedJournalFileName)));
    }

    [Fact]
    public async Task BackupCommandFailsLeavingATruncatedFile_FileIsQuarantinedNotPushed()
    {
        // 进程崩溃式残留：有头无尾（HEADERONLY 报 *** INCOMPLETE ***）
        var a = Node("A");
        var job = SeededFastJob(a);
        var database = DbOf(a);
        var fired = 0;
        a.Db.BeforeExec = sql =>
        {
            if (!sql.StartsWith("BACKUP LOG", StringComparison.Ordinal) || Interlocked.Increment(ref fired) != 1) return null;
            var path = Regex.Match(sql, @"DISK='([^']+)'").Groups[1].Value;
            database.Write(1);
            File.WriteAllText(path, SqlServerFakeEngine.FakeBackupFile.LogText(database) + "|TRUNC");
            return new SqlServerError("fake", "SQL 错误 3013: BACKUP LOG is terminating abnormally.", sqlErrorNumber: 3013);
        };

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Transfer.Pushed().Count(p => p.EndsWith(".trn")) >= 2));
        await Provider.StopAsync(job);

        var quarantined = Directory.Exists(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName))
            ? Directory.EnumerateFiles(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName)).Select(Path.GetFileName).ToList()
            : new List<string?>();
        Assert.Single(quarantined);
        Assert.DoesNotContain(Transfer.Pushed(), p => quarantined.Contains(Path.GetFileName(p)));
    }
}
