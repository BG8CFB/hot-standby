using System.Diagnostics;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 种子回归（DBS-07 / 10 / 12 / 18 / 23 / 26）：条带集列全介质族、暂停与取消及时返回、对端还原失败作废续传素材、
/// 在途互斥、对端清旧链逐文件容错、文件名单调。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressSeedTests : SqlServerEnvBase
{
    private (FakeSqlNode A, FakeSqlInstance Peer) Single(bool compression = true)
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = compression;
        var peer = new FakeSqlInstance("peer");
        PeerInstanceIs(peer);
        return (a, peer);
    }

    private static int CountDisks(string sql) => System.Text.RegularExpressions.Regex.Matches(sql, "DISK=").Count;

    [Fact]
    public async Task StripedSeed_ListsEveryStripeInFileListOnlyAndRestore()
    {
        var (a, _) = Single();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.StripeCount] = "3");

        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        var filelist = Assert.Single(Engine.AllSql(), s => s.StartsWith("RESTORE FILELISTONLY")); // 在对端实例上执行
        Assert.Equal(3, CountDisks(filelist)); // 多介质族：读文件列表也列全成员
        var restore = Assert.Single(Engine.AllSql(), s => s.StartsWith("RESTORE DATABASE"));
        Assert.Equal(3, CountDisks(restore));
        Assert.Contains("NORECOVERY, REPLACE, CHECKSUM", restore);
    }

    [Fact]
    public async Task PauseDuringSeed_ReturnsImmediately_SoTheCallerIsNotBlocked()
    {
        var (a, _) = Single();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.StripeCount] = "3");
        await Provider.StopAsync(job); // 暂停同步（pause → StopAsync 置暂停门）

        var watch = Stopwatch.StartNew();
        var error = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);

        Assert.True(watch.ElapsedMilliseconds < 3000, $"暂停中的种子应立即返回，实际 {watch.ElapsedMilliseconds}ms");
        Assert.Contains("已暂停", error);
        Assert.Equal("Paused", Provider.GetStatus(a.JobId).State);
        Assert.Empty(a.Db.Sql().Where(s => s.StartsWith("BACKUP DATABASE"))); // 没做重活
        Assert.Empty(Errors());
        Assert.False(NodeStateStore.GetInitialSyncDone(a.JobId));

        // 恢复（StartAsync 解除暂停门并启动主循环）后由引擎重入：从头完成；主循环此时在跑，见到种子在途会让路
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        var resumed = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(resumed is null, "恢复后的种子应完成：" + resumed);
        Assert.Equal(1, a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE")));
        await Provider.StopAsync(job);
    }

    [Fact]
    public async Task CancellationDuringSeed_ReturnsPromptly_AndResumeReusesFinishedStripes()
    {
        var (a, _) = Single();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.StripeCount] = "3");
        a.Db.OnExec = async (sql, ct) =>
        {
            if (sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) await Task.Delay(Timeout.Infinite, ct);
        };
        var cts = new CancellationTokenSource();
        var seed = Provider.InitialSyncAsync(job, NodeRole.Primary, cts.Token);
        await Task.Delay(400);
        cts.Cancel();

        var finished = await Task.WhenAny(seed, Task.Delay(3000));
        Assert.Same(seed, finished); // 取消后数秒内返回，不会挂住调用方
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seed);
        Assert.Equal("Paused", Provider.GetStatus(a.JobId).State);
        Assert.Empty(Errors());

        // 续传：上一轮已写完的分片与清单还在，这一轮不再重做全量备份
        a.Db.OnExec = null;
        var backupsBeforeResume = a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE")); // 被取消的那一次尝试已被假引擎记下
        var stripes = Enumerable.Range(1, 3).Select(SeedBackup.StripeName)
            .Select(n => new SeedBackup.StripeInfo(n, 100)).ToList();
        foreach (var s in stripes) File.WriteAllText(Path.Combine(a.TaskDir(), s.FileName), SqlServerFakeEngine.FakeBackupFile.FullText(DbOf(a)).Substring(0, 100));
        File.WriteAllText(Path.Combine(a.TaskDir(), SeedBackup.ManifestFileName), SeedBackup.BuildManifest("appdb", stripes, DateTime.UtcNow));
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(backupsBeforeResume, a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE")));
    }

    [Fact]
    public async Task ConcurrentSeedCalls_SecondOneReturnsImmediately_OnlyOneFullBackup()
    {
        var (a, _) = Single();
        var job = a.Job();
        var gate = new SemaphoreSlim(0);
        a.Db.OnExec = async (sql, ct) =>
        {
            if (sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) await gate.WaitAsync(ct);
        };

        var first = Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => a.Db.Sql().Any(s => s.StartsWith("BACKUP DATABASE"))));
        var second = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.Contains("种子已在进行中", second);

        gate.Release();
        Assert.Null(await first);
        Assert.Equal(1, a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE")));
    }

    [Fact]
    public async Task PeerRestoreFailure_InvalidatesResumeMaterials_NextRoundDoesAFullBackupAndRepush()
    {
        SqlServerSyncProvider.SeedBackoffFloor = TimeSpan.Zero; // 不测退避：失败后立刻允许重入（退避时刻在失败当下计算）
        var (a, peer) = Single();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.StripeCount] = "3");
        peer.BeforeExec = sql => sql.StartsWith("RESTORE DATABASE", StringComparison.Ordinal)
            ? new SqlServerError("fake", "SQL 错误 3241: The media family on device is incorrectly formed.", sqlErrorNumber: 3241)
            : null;

        var error = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);

        Assert.Contains("3241", error);
        Assert.False(File.Exists(Path.Combine(a.TaskDir(), SeedBackup.ManifestFileName)));  // 续传素材作废
        for (var i = 1; i <= 3; i++) Assert.False(File.Exists(Path.Combine(a.TaskDir(), $"seed_{i:D2}.bak")));

        peer.BeforeExec = null;
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(2, a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE")));             // 全新备份
        Assert.Equal(6, Transfer.Pushed().Count(p => p.Contains("seed_0")));                  // 全部重推
    }

    [Fact]
    public async Task SeedFailsWithBackoff_InsteadOfRetryingTheFullBackupEveryMinute()
    {
        var (a, _) = Single();
        var job = a.Job();
        a.Db.DiskFull = true;

        Assert.NotNull(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var watch = Stopwatch.StartNew();
        var second = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);

        Assert.True(watch.ElapsedMilliseconds < 1000);
        Assert.Contains("后自动重试", second);
        Assert.Equal(2, a.Db.Sql().Count(s => s.StartsWith("BACKUP DATABASE"))); // 带/不带压缩各试一次，退避期内不再重试
        Assert.Equal("Idle", Provider.GetStatus(a.JobId).State);
    }

    [Fact]
    public async Task PeerPurgeFailureOfOneOldFile_DoesNotAbortTheSeed()
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = new FakeSqlInstance("peer");
        PeerInstanceIs(peer);
        var peerDir = Path.Combine(Root, "peer-of-A", Path.GetFileName(a.TaskDir()));
        Directory.CreateDirectory(peerDir);
        var stubborn = Path.Combine(peerDir, "log_20261001_000000000.trn");
        var other = Path.Combine(peerDir, "log_20261001_000005000.trn");
        File.WriteAllText(stubborn, "old");
        File.WriteAllText(other, "old");
        Transfer.BeforeOp = path => path.EndsWith("log_20261001_000000000.trn", StringComparison.OrdinalIgnoreCase)
            ? new IOException("sharing violation")
            : null;

        Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None));

        Assert.False(File.Exists(other));      // 其余旧链文件照删
        Assert.True(File.Exists(stubborn));    // 删不掉的那一个不中止整轮
        Assert.Contains(Warns(), m => m.Contains("删不掉"));
        Assert.Equal("RESTORING", peer.Find("appdb")!.State);
    }

    [Fact]
    public void LogBackupNames_AreStrictlyIncreasing_EvenWhenTheClockGoesBack()
    {
        var last = LogBackupFile.Name(new DateTime(2026, 11, 26, 12, 0, 0, 500, DateTimeKind.Utc));
        var back = LogBackupFile.NameAfter(new DateTime(2026, 11, 26, 11, 0, 0, 0, DateTimeKind.Utc), last);

        Assert.Equal(LogBackupFile.Name(new DateTime(2026, 11, 26, 12, 0, 0, 501, DateTimeKind.Utc)), back); // 排在上一个之后 1ms
        Assert.Equal(-1, string.CompareOrdinal(last, back));
        // 时钟正常向前：取当前时间；没有前一个文件名：等同 Name
        var later = new DateTime(2026, 11, 26, 12, 0, 1, 0, DateTimeKind.Utc);
        Assert.Equal(LogBackupFile.Name(later), LogBackupFile.NameAfter(later, last));
        Assert.Equal(LogBackupFile.Name(later), LogBackupFile.NameAfter(later, ""));
        Assert.Equal("log_20261126_120000500.trn", LogBackupFile.Newest(new[] { "seed.bak", "log_20261126_120000500.trn", "log_20261125_000000000.trn" }));
        Assert.Null(LogBackupFile.Newest(new[] { "seed.bak", "readme.txt" }));
    }
}
