using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 日志链端到端（主备成对、同一进程）与游标防毒（SEC-03）：种子 → 日志备份 → 生产记录 → 推送 → 水位 → 备侧应用 → 对端状态。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressChainTests : SqlServerEnvBase
{
    private static string FarFutureName(int years = 1) =>
        LogBackupFile.Name(DateTime.UtcNow.AddYears(years));

    [Fact]
    public async Task SeedThenLogBackups_FlowFromPrimaryToStandby_ThroughWatermarkAndPeerState()
    {
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            Assert.Equal("RESTORING", standby.State); // 种子还原后备库停在还原态
            Assert.Equal(primary.FamilyGuid, standby.FamilyGuid);

            primary.Write(3);
            Assert.True(await UntilAsync(() => standby.RestoredLsn >= primary.Lsn), "备侧没有追上主侧");
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "对端状态应为 caught_up，实际 " + PeerStatus(b));

            // 主侧推了水位；备侧的应用游标落在任务目录；主侧状态显示已推送
            Assert.Contains(Transfer.Ops, o => o.StartsWith("push ") && o.EndsWith(BackupLayout.PushedWatermarkFileName));
            Assert.True(LogBackupFile.IsLogBackup(b.ReadMarker()));
            Assert.Equal("CaughtUp", Provider.GetStatus(a.JobId).State);
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task PlantedFarFutureFileOnStandby_IsIgnored_AndCursorDoesNotJump()
    {
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            primary.Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"));
            var cursorBefore = b.ReadMarker();
            var lsnBefore = standby.RestoredLsn;

            // 攻击步骤：把一个已应用的日志备份复制并改成未来的文件名
            var planted = FarFutureName();
            File.Copy(Path.Combine(b.TaskDir(), cursorBefore), Path.Combine(b.TaskDir(), planted));
            primary.Write(2);
            Assert.True(await UntilAsync(() => standby.RestoredLsn >= primary.Lsn), "备侧在遇到伪造文件后停止了应用");

            Assert.True(File.Exists(Path.Combine(b.TaskDir(), planted)));      // 文件没被应用（原样留在那里）
            Assert.DoesNotContain(b.Db.Sql(), s => s.Contains(planted));
            Assert.DoesNotContain(b.ReadMarker(), "2999");                      // 游标没有被推到未来
            Assert.True(string.CompareOrdinal(b.ReadMarker(), cursorBefore) > 0);
            Assert.True(standby.RestoredLsn > lsnBefore);
            Assert.Contains(Warns(), m => m.Contains("不在主侧推送范围内"));
            Assert.Equal("CaughtUp", Provider.GetStatus(b.JobId).State);        // 备侧状态照常
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task PoisonedPeerMarker_DoesNotStopThePrimaryFromPushing()
    {
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            primary.Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"));
            await Provider.StopAsync(a.Job());

            // 对端的应用游标标记被改到未来：主侧循环重启时读到它
            File.WriteAllText(Path.Combine(b.TaskDir(), BackupLayout.AppliedMarkerFileName), FarFutureName(5));
            var pushedBefore = Transfer.Pushed().Count;
            await Provider.StartAsync(a.Job(), NodeRole.Primary, CancellationToken.None);
            primary.Write(2);

            Assert.True(await UntilAsync(() => standby.RestoredLsn >= primary.Lsn), "主侧采信了被毒化的对端游标，停止推送");
            Assert.True(await UntilAsync(() => Provider.GetStatus(a.JobId).State == "CaughtUp"));
            Assert.True(Transfer.Pushed().Count > pushedBefore);
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task StandbyRestartWithImplausibleMarker_ResetsCursorAndCatchesUp()
    {
        var (a, b) = await PairAsync();
        var primary = DbOf(a);
        var standby = DbOf(b);
        try
        {
            primary.Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"));
            await Provider.StopAsync(b.Job());

            File.WriteAllText(Path.Combine(b.TaskDir(), BackupLayout.AppliedMarkerFileName), FarFutureName(5));
            await Provider.StartAsync(b.Job(), NodeRole.Standby, CancellationToken.None);
            primary.Write(2);

            Assert.True(await UntilAsync(() => standby.RestoredLsn >= primary.Lsn), "备侧重启后被毒化的游标卡住");
            Assert.Contains(Errors(), m => m.Contains("不可信"));
            Assert.NotEqual(FarFutureName(5), b.ReadMarker());
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task TakeoverLag_ReportsAgeOfLastAppliedFileEvenWhenNothingIsPending()
    {
        // 备侧没有待应用文件，但最后应用的文件是一小时前的：副本至少有这么旧，不能再报「检测不可用」放行
        var a = Node("A");
        DbOf(a).State = "RESTORING";
        var hourAgo = LogBackupFile.Name(DateTime.UtcNow.AddHours(-1));
        a.WriteFile(BackupLayout.AppliedMarkerFileName, hourAgo);

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        var (lag, reason) = await Provider.GetReplicaLagAsync(a.Job(), CancellationToken.None);
        await Provider.StopAsync(a.Job());

        Assert.Null(reason);
        Assert.NotNull(lag);
        Assert.InRange(lag!.Value.TotalSeconds, 3500, 3700);
    }

    [Fact]
    public async Task TakeoverLag_FreezesOnceTheChainStoppedReceiving_SoHealthyTakeoverIsNotBlockedForever()
    {
        // 链路已停止接收（推送水位 2 分钟没更新）：健康接管在主死后才被评估，滞后不能随评估时间一直变大
        var a = Node("A");
        DbOf(a).State = "RESTORING";
        var applied = LogBackupFile.Name(DateTime.UtcNow.AddSeconds(-8));
        a.WriteFile(BackupLayout.AppliedMarkerFileName, applied);
        a.WriteFile(BackupLayout.PushedWatermarkFileName, applied);
        File.SetLastWriteTimeUtc(Path.Combine(a.TaskDir(), BackupLayout.PushedWatermarkFileName), DateTime.UtcNow.AddMinutes(-2));
        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);

        var (first, _) = await Provider.GetReplicaLagAsync(a.Job(), CancellationToken.None);
        await Task.Delay(1300);
        var (second, _) = await Provider.GetReplicaLagAsync(a.Job(), CancellationToken.None);
        await Provider.StopAsync(a.Job());

        Assert.InRange(first!.Value.TotalSeconds, 7, 30);
        Assert.True(Math.Abs((second!.Value - first.Value).TotalMilliseconds) < 300, $"冻结后滞后不应继续增大: {first} -> {second}");
    }
}
