using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 备角色不变量（DBS-04）：进入备角色时本机库必须不可写。回归的旧主、被人工恢复的备库在这里被纠正：
/// 本机尾日志封存、库置还原态、应用游标作废、对端状态报告需要重新种子。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressStandbyTests : SqlServerEnvBase
{
    [Fact]
    public async Task OnlineWritableDatabase_IsPutIntoRestoringStateWithLocalTail_MarkerInvalidated()
    {
        var a = Node("A"); // 崩溃重启后回归的旧主：库是断电前的 ONLINE 状态，还带着自己旧链的应用游标
        var database = DbOf(a);
        database.Write(2);
        a.WriteFile(BackupLayout.AppliedMarkerFileName, LogBackupFile.Name(DateTime.UtcNow.AddMinutes(-5)));

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => database.State == "RESTORING"), "库没有被置为还原态，实际 " + database.State);
        await Provider.StopAsync(a.Job());

        Assert.Contains(a.Db.Sql(), s => s.StartsWith("BACKUP LOG") && s.Contains(BackupLayout.LocalTailDirName) && s.Contains("NORECOVERY, NO_TRUNCATE"));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(a.TaskDir(), BackupLayout.LocalTailDirName))); // 未同步写入留给人工抢救
        Assert.Equal("", a.ReadMarker());                       // 不是对端的有效副本：就绪判定不再放行
        Assert.NotNull(Provider.ReplicaReady(a.Job()));
        Assert.Equal("not_restoring", PeerStatus(a));           // 主侧探测得知对端需要重新种子
        Assert.Contains(Warns(), m => m.Contains("处于 ONLINE 状态而本节点是备节点") && m.Contains("封存于"));
        Assert.DoesNotContain(Transfer.Ops, o => o.Contains("local-tail")); // 本地尾日志不进对端
    }

    [Fact]
    public async Task StaleMarkerOfCrashedPrimary_IsDroppedOnStandbyStartup_EvenWhenAlreadyRestoring()
    {
        var a = Node("A");
        var database = DbOf(a);
        database.State = "RESTORING";
        a.WriteFile(BackupLayout.AppliedMarkerFileName, LogBackupFile.Name(DateTime.UtcNow.AddMinutes(-5)));
        NodeStateStore.SetLastRole("Primary", 3); // 节点状态：上次是主（崩溃前）

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => File.Exists(Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName)))); // 循环已核对过库状态
        await Provider.StopAsync(a.Job());

        Assert.Equal("", a.ReadMarker());                       // 带着旧标记再次接管 = 以陈旧库对外服务
        Assert.NotNull(Provider.ReplicaReady(a.Job()));
    }

    [Fact]
    public async Task LocalTailCannotBeTaken_FallsBackToReadOnly_StillNotWritable()
    {
        var a = Node("A");
        var database = DbOf(a);
        a.Db.NotWritableDirs.Add(Path.Combine(a.TaskDir(), BackupLayout.LocalTailDirName)); // 尾日志目录不可写
        a.WriteFile(BackupLayout.AppliedMarkerFileName, LogBackupFile.Name(DateTime.UtcNow.AddMinutes(-5)));

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => database.ReadOnly), "没有退到只读");
        await Provider.StopAsync(a.Job());

        Assert.Contains(a.Db.Sql(), s => s.StartsWith("ALTER DATABASE") && s.Contains("SET READ_ONLY WITH ROLLBACK IMMEDIATE"));
        Assert.Equal("", a.ReadMarker());
        Assert.Equal("not_restoring", PeerStatus(a));
        Assert.Contains(Warns(), m => m.Contains("已改为只读"));
    }

    [Fact]
    public async Task StandbyDatabaseRecoveredByHand_IsPutBackAndReported()
    {
        SqlServerSyncProvider.StandbyDbStateRefresh = TimeSpan.FromMilliseconds(300);
        var a = Node("A");
        var database = DbOf(a);
        database.State = "RESTORING";

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => File.Exists(Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName))));
        database.State = "ONLINE"; // 有人手工 RESTORE … WITH RECOVERY 了备库
        Assert.True(await UntilAsync(() => database.State == "RESTORING" && a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG")) >= 1), "备库被恢复成可写后没有被纠正");
        await Provider.StopAsync(a.Job());

        Assert.Equal("not_restoring", PeerStatus(a));
        Assert.NotNull(Provider.ReplicaReady(a.Job()));
    }
}
