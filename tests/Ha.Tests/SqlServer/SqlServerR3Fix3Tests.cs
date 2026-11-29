using System.Net.NetworkInformation;
using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核后第二轮（db-mssql-after a/b 册）新发现缺陷的回归：切换等种子让路的硬上限（R3MS-01）、
/// 种子前本机日志盘余量预检（R3MS-02）、网卡枚举异常的降级（R3MS-03）、重新种子标志置位推送失败留痕
/// （R3MS-05）、补删失败限频告警（R3MS-06）。除注明「修复前后都绿」的反例外，每条先红后绿。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerR3Fix3Tests : SqlServerEnvBase
{
    // ---------- R3MS-01：网络栈卡死时切换不得永久挂起 ----------

    [Fact]
    public async Task DemoteWhileTheSeedIsStuckOnAnUnresponsiveBackup_FailsWithinTheCeiling_AndNothingLeaks()
    {
        // 极端场景：BACKUP DATABASE 的取消（attention）永不返回——种子不释放数据库操作互斥量，
        // 降级在 WaitAsync(CancellationToken.None) 上等它。没有硬上限时引擎切换线程永久挂起；
        // 有硬上限时按「种子无法中止」失败路径走（显式抛错，不吞），种子解卡后照常按中止收尾、互斥量不泄漏
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        var backupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Db.OnExec = (sql, ct) =>
        {
            if (!sql.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)) return Task.CompletedTask;
            backupStarted.TrySetResult(true);
            return stuck.Task; // 忽略取消令牌：模拟取消永不返回的卡死连接
        };
        SqlServerSyncProvider.SeedAbortWaitCeiling = TimeSpan.FromSeconds(3);
        try
        {
            var seed = Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.True(await Task.WhenAny(backupStarted.Task, Task.Delay(5000)) == backupStarted.Task, "种子没有开始全量备份");

            var demote = Provider.DemoteAsync(job, "peer-host");
            var finished = await Task.WhenAny(demote, Task.Delay(15000));
            Assert.Same(demote, finished); // 红：无硬上限时降级在这里永久挂起
            await Assert.ThrowsAsync<TimeoutException>(() => demote); // 失败路径显式抛错，不吞

            stuck.TrySetResult(0); // 网络恢复：种子随已取消的联动令牌按中止收尾、归还互斥量
            var unwound = await Task.WhenAny(seed, Task.Delay(10000));
            Assert.Same(seed, unwound);
            var outcome = seed.Status == TaskStatus.RanToCompletion ? await seed : "<thrown: " + seed.Status + ">";
            Assert.Contains("中止", outcome);
            Assert.NotEqual("Error", Provider.GetStatus(a.JobId).State); // 角色变更导致的中止不算失败
            Assert.Null(await Provider.DemoteAsync(job, "peer-host")); // 互斥量已还：第二次降级正常完成
            Assert.Equal("RESTORING", DbOf(a).State);
        }
        finally
        {
            stuck.TrySetResult(0);
            a.Db.OnExec = null;
            await Provider.StopAsync(job);
        }
    }

    // ---------- R3MS-02：种子前本机日志盘余量预检（告警不阻断） ----------

    [Fact]
    public async Task SeedPreflight_WarnsWhenTheLocalLogDiskHeadroomIsThin_ButTheSeedStillCompletes()
    {
        // 种子全程持互斥量、主循环不做日志备份：FULL 恢复模式下主库事务日志零截断，日志盘写满即 9002 拒写、
        // 伤生产业务。预检对「数据文件的 10%、下限 5GB」告警，但不阻断种子（真实增长速率只有业务方知道）
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        DbOf(a).DataBytes = 100L * 1024 * 1024 * 1024; // 100 GB：告警线 = max(10%, 5GB) = 10 GB
        var job = a.Job();
        // 备份目录所在卷保持默认查询（余量充足）；只把日志文件所在卷 L:\ 报成只剩 2 GB
        SqlServerSyncProvider.DriveSpaceOverride = path => path.StartsWith("L:", StringComparison.OrdinalIgnoreCase)
            ? (2L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024)
            : null;
        try
        {
            Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(Warns(), m => m.Contains("日志盘") && m.Contains("9002"));
            Assert.True(Provider.GetStatus(a.JobId).InitialSyncDone); // 告警不阻断
        }
        finally
        {
            SqlServerSyncProvider.DriveSpaceOverride = null;
            await Provider.StopAsync(job);
        }
    }

    [Fact]
    public async Task SeedPreflight_WhenTheLogLocationCannotBeDetermined_WarnsBestEffort_AndTheSeedStillCompletes()
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        a.Db.LogFilePath = ""; // sys.master_files 查不到日志文件路径：预检缺项要说清楚，同样不阻断
        var job = a.Job();
        try
        {
            Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(Warns(), m => m.Contains("日志盘") && m.Contains("无法核实"));
            Assert.True(Provider.GetStatus(a.JobId).InitialSyncDone);
        }
        finally { await Provider.StopAsync(job); }
    }

    [Fact]
    public async Task SeedPreflight_WithAmpleLogDiskHeadroom_EmitsNoLogDiskWarning()
    {
        // 反例（修复前后都绿，守住的是不误报）：余量充足时预检保持安静
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        DbOf(a).DataBytes = 100L * 1024 * 1024 * 1024;
        var job = a.Job();
        SqlServerSyncProvider.DriveSpaceOverride = path => path.StartsWith("L:", StringComparison.OrdinalIgnoreCase)
            ? (500L * 1024 * 1024 * 1024, 1000L * 1024 * 1024 * 1024)
            : null;
        try
        {
            Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.DoesNotContain(Warns(), m => m.Contains("日志盘"));
        }
        finally
        {
            SqlServerSyncProvider.DriveSpaceOverride = null;
            await Provider.StopAsync(job);
        }
    }

    // ---------- R3MS-03：网卡枚举异常不放大成校验/种子失败 ----------

    [Fact]
    public async Task SelfReferenceCheck_SurvivesNetworkEnumerationFailure_UsingPartialAddresses()
    {
        // NetworkInformationException 不继承 IOException（Windows 网络服务异常时 GetAllNetworkInterfaces 抛的就是它）：
        // 已收集的地址照用、自引用判定照常拦截；不把瞬时探测失败放大成配置校验失败/种子失败
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.PeerHost] = "192.0.2.55");
        SqlServerSyncProvider.LocalAddressCollectOverride = list =>
        {
            list.Add("192.0.2.55"); // IPv4 已枚举到，随后 IPv6 枚举抛网络服务异常
            throw new NetworkInformationException();
        };
        try
        {
            var err = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.NotNull(err);
            Assert.Contains("指向本机", err); // 降级到部分地址仍拦住自引用，而不是抛异常
        }
        finally { SqlServerSyncProvider.LocalAddressCollectOverride = null; }
    }

    // ---------- R3MS-05：置位推送失败留痕 ----------

    [Fact]
    public async Task SeedReseedFlagPushFailureIsLogged_AndTheSeedStillCompletes()
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job();
        Transfer.BeforeOp = path => path.EndsWith(BackupLayout.ReseedingFlagFileName, StringComparison.OrdinalIgnoreCase)
            ? new IOException("对端暂时不可达")
            : null;
        try
        {
            Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            Assert.Contains(Warns(), m => m.Contains("重新种子标志") && m.Contains("推送")); // 失败留痕（不阻断，维持既有语义）
            Assert.True(Provider.GetStatus(a.JobId).InitialSyncDone);
        }
        finally { Transfer.BeforeOp = null; await Provider.StopAsync(job); }
    }

    // ---------- R3MS-06：补删持续失败要有限频日志 ----------

    [Fact]
    public async Task ReseedFlagCleanupRetryFailure_IsLogged_AndRateLimited()
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Transfer.BeforeOp = path => path.EndsWith(BackupLayout.ReseedingFlagFileName, StringComparison.OrdinalIgnoreCase)
            ? new IOException("sharing violation")
            : null;
        try
        {
            // 种子收尾清不掉标志 → 补删挂起；主循环每秒重试、持续失败：失败要有日志，且按 EventEmitInterval 限频
            Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
            await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
            Assert.True(await UntilAsync(() => Warns().Any(m => m.Contains("重新种子标志补删"))), "补删持续失败没有任何日志");
            await Task.Delay(3000); // 循环再跑几轮：限频窗口内不再重复
            Assert.Equal(1, Warns().Count(m => m.Contains("重新种子标志补删")));
        }
        finally { Transfer.BeforeOp = null; await Provider.StopAsync(job); }
    }
}
