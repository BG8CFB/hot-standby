using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 目录布局回归（DBS-06 及升级兼容）：每个任务独占 BackupDir 下的子目录；旧版平铺文件按归属归入任务目录，
/// 归入后应用游标沿用、不需要重新种子。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressLayoutTests : SqlServerEnvBase
{
    [Fact]
    public async Task TwoTasksSharingBackupDir_KeepSeparateChains_AndPeerRestoresEachFromItsOwnSeed()
    {
        var a = Node("A", database: "db1");
        a.Db.Database("db2");
        var peer = new FakeSqlInstance("peer");
        PeerInstanceIs(peer);
        var job1 = a.Job("db1", j => j.Id = "job-one");
        var job2 = a.Job("db2", j => j.Id = "job-two");

        Assert.Null(await Provider.InitialSyncAsync(job1, NodeRole.Primary, CancellationToken.None));
        Assert.Null(await Provider.InitialSyncAsync(job2, NodeRole.Primary, CancellationToken.None));

        var dir1 = BackupLayout.TaskDir(a.BackupDir, "db1", "job-one");
        var dir2 = BackupLayout.TaskDir(a.BackupDir, "db2", "job-two");
        Assert.Equal(a.BackupDir, Path.GetDirectoryName(dir1)); // 子目录就在 BackupDir 下
        Assert.NotEqual(dir1, dir2);                             // 同一个 BackupDir，两个任务各占一个子目录
        Assert.Equal(a.Db.Find("db1")!.FamilyGuid, peer.Find("db1")!.FamilyGuid); // 对端各自从自己的种子还原
        Assert.Equal(a.Db.Find("db2")!.FamilyGuid, peer.Find("db2")!.FamilyGuid);
        Assert.Contains(Transfer.Ops, o => o.StartsWith("push-stream " + dir2));
        Assert.Equal("db1", SeedBackup.ManifestDatabase(File.ReadAllText(Path.Combine(dir1, SeedBackup.ManifestFileName))));
    }

    [Fact]
    public async Task SameDatabaseInTwoTasks_IsRejectedByValidation()
    {
        var a = Node("A");
        PeerInstanceIs(new FakeSqlInstance("peer") { ProductVersion = "16.0.1000.6" });
        var other = a.Job("appdb", j => j.Id = "other-job");
        SqlServerSyncProvider.SiblingTasksOverride = (_, _) => new List<SyncJobDefinition> { other };

        var error = Provider.ValidateSettings(a.Job("appdb"), onPrimary: true);

        Assert.NotNull(error);
        Assert.Contains("已由任务", error);
        Assert.Contains("互相截断", error);
    }

    [Fact]
    public async Task LegacyFlatFiles_AreAdoptedIntoTaskDir_AndAppliedCursorContinues()
    {
        var a = Node("A");
        var db = DbOf(a);
        db.State = "RESTORING"; // 本机是备库
        var baseLsn = db.RestoredLsn;
        var old1 = Ha.Sync.SqlServer.LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 0, 0, DateTimeKind.Utc));
        var old2 = Ha.Sync.SqlServer.LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 5, 0, DateTimeKind.Utc));
        PlantFlat(a, old1, $"LOG|{db.FamilyGuid}|{baseLsn - 2000}|{baseLsn - 1000}|appdb"); // 旧链：库早已包含
        PlantFlat(a, old2, $"LOG|{db.FamilyGuid}|{baseLsn - 1000}|{baseLsn}|appdb");
        PlantFlat(a, BackupLayout.AppliedMarkerFileName, old2);
        PlantFlat(a, SeedBackup.ManifestFileName, "v1\ndb=appdb\ncreated_utc=2026-10-01T00:00:00.0000000Z\n");
        // 旧链从本机库的日志链上续过来的下一段
        var next = Ha.Sync.SqlServer.LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 10, 0, DateTimeKind.Utc));
        PlantFlat(a, next, $"LOG|{db.FamilyGuid}|{db.RestoredLsn}|{db.RestoredLsn + 5000}|appdb");
        db.Lsn = db.RestoredLsn + 5000;

        var caughtUp = await Provider.CatchUpAsync(a.Job(), TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(caughtUp);
        Assert.False(File.Exists(Path.Combine(a.BackupDir, old1))); // 平铺文件已归入任务目录
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), old1)));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), next)));
        Assert.Equal(next, a.ReadMarker()); // 游标停在续上的那一段
        // 直接调追赶接口时内存游标为空：旧链两段被引擎以 4326「已应用」跳过（不断链、不隔离），续上的那段应用成功
        Assert.Contains(a.Db.Sql(), s => s.StartsWith("RESTORE LOG") && s.Contains(old1));
        Assert.Contains(a.Db.Sql(), s => s.StartsWith("RESTORE LOG") && s.Contains(next));
        Assert.False(Directory.Exists(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName)));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), old1)));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), old2)));
        Assert.Contains(Warns(), m => m.Contains("归入任务目录") && m.Contains("无需重新种子"));
        // 旧日志备份登记进了生产记录，升级后仍会被推送
        var journal = File.ReadAllText(Path.Combine(a.TaskDir(), BackupLayout.ProducedJournalFileName));
        Assert.Contains(old1, journal);
    }

    [Fact]
    public async Task LegacyFlatFiles_WithSiblingTaskAndNoManifest_AreLeftAloneWithWarning()
    {
        var a = Node("A");
        var old = Ha.Sync.SqlServer.LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 0, 0, DateTimeKind.Utc));
        PlantFlat(a, old, "LOG|x|0|1000|appdb");
        SqlServerSyncProvider.SiblingTasksOverride = (_, _) => new List<SyncJobDefinition> { a.Job("other", j => j.Id = "other-job") };

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => Warns().Any(m => m.Contains("无法逐个文件判定归属"))));
        await Provider.StopAsync(a.Job());

        Assert.True(File.Exists(Path.Combine(a.BackupDir, old))); // 判不出归属：不动
        Assert.False(Directory.Exists(Path.Combine(a.TaskDir(), old)));
    }

    [Fact]
    public void Layout_SlugAndOwnershipRules_ArePure()
    {
        Assert.Equal("订单库-6ad336719b06", BackupLayout.Slug("订单库", "6ad336719b06"));
        Assert.Equal(40, BackupLayout.Slug("app", new string('z', 80)).Split('-')[1].Length); // 任务 Id 截到 40 字符
        // 有清单且是本任务的库：目录没有别的任务共用才认领；共用时清单只证明了分片是谁的，证明不了同处的 .trn 与旧版游标
        Assert.Equal(BackupLayout.LegacyOwnership.Claim, BackupLayout.DecideLegacyOwnership("v1\ndb=AppDB\n", "appdb", 0));
        Assert.Equal(BackupLayout.LegacyOwnership.Ambiguous, BackupLayout.DecideLegacyOwnership("v1\ndb=AppDB\n", "appdb", 3));
        Assert.Equal(BackupLayout.LegacyOwnership.NotOurs, BackupLayout.DecideLegacyOwnership("v1\ndb=other\n", "appdb", 0));
        Assert.Equal(BackupLayout.LegacyOwnership.Claim, BackupLayout.DecideLegacyOwnership(null, "appdb", 0));
        Assert.Equal(BackupLayout.LegacyOwnership.Ambiguous, BackupLayout.DecideLegacyOwnership(null, "appdb", 2));
    }
}
