using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 接管前置校验（ReplicaReady）判据测试：四个 Provider 的「本侧数据副本是否就绪可升主」
/// 判定逻辑。背景：bench run10/11 实测缺陷——饿死触发的假故障切换把服务切到空数据库；
/// 判据语义按引擎差异各自精确（MySQL=本侧复制挂载观测，PG=本侧 InitialSyncDone，
/// SQL Server=日志链应用游标标记，Files=备侧接收运行时在线）。
/// 纯判定函数直测（internal，仓库级 InternalsVisibleTo）+ SQL Server 标记文件真实路径用例。
/// </summary>
public class ProviderReplicaReadyTests
{
    // ---- MySQL：本侧复制挂载观测（InitialSyncDone 是主侧推送视角，方向翻转后可能陈旧为 true） ----

    [Theory]
    [InlineData(NodeRole.Primary, true, false)]   // 主库自身即数据源（挂载标志无关）
    [InlineData(NodeRole.Primary, false, false)]
    [InlineData(NodeRole.Standby, true, false)]   // 备侧已挂载 → 就绪
    [InlineData(NodeRole.Standby, false, true)]   // 备侧从未挂载 → 未就绪（空库/陈旧库）
    [InlineData(NodeRole.Unknown, false, true)]   // 尚未启动 → 保守未就绪
    public void MySql_ReadinessReason_ByRoleAndAttachment(NodeRole role, bool attached, bool expectReason)
    {
        var reason = Ha.Sync.MySql.MySqlSyncProvider.ReadinessReason(role, attached);
        Assert.Equal(expectReason, reason is not null);
        if (expectReason)
            Assert.Contains("空库", reason!); // 数据丢失风险必须在文案里说清
    }

    // ---- PostgreSQL：本侧 InitialSyncDone（备侧种子恢复完成置位；pg_rewind 失败回置） ----

    [Theory]
    [InlineData(NodeRole.Primary, true, false)]
    [InlineData(NodeRole.Primary, false, false)]
    [InlineData(NodeRole.Standby, true, false)]
    [InlineData(NodeRole.Standby, false, true)]
    public void PostgreSql_ReadinessReason_ByLocalSeed(NodeRole role, bool seeded, bool expectReason)
    {
        var reason = Ha.Sync.PostgreSql.PostgreSqlSyncProvider.ReadinessReason(role, seeded);
        Assert.Equal(expectReason, reason is not null);
        if (expectReason)
            Assert.Contains("空库", reason!);
    }

    // ---- SQL Server：日志链应用游标（InitialSyncDone 是主侧推送视角且 promote 后回置，不可用） ----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SqlServer_ReadinessReason_ByAppliedChainMarker(bool chainEstablished, bool expectReason)
    {
        var reason = Ha.Sync.SqlServer.SqlServerSyncProvider.ReadinessReason(chainEstablished);
        Assert.Equal(expectReason, reason is not null);
        if (expectReason)
            Assert.Contains("日志链", reason!);
    }

    // ---- Files：备侧接收运行时在线（文件同步无种子屏障，接管后差异可继续收敛） ----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Files_ReadinessReason_ByStandbyRuntime(bool runtimeUp, bool expectReason)
    {
        var reason = Ha.Sync.Files.FileSyncProvider.ReadinessReason(runtimeUp);
        Assert.Equal(expectReason, reason is not null);
    }

    /// <summary>SQL Server 公开接口真实路径：ReplicaReady 读任务 BackupDir 的应用游标标记文件——
    /// 无标记（从未种子/重种子已清）必须未就绪；标记存在（链已应用）必须就绪。跨重启语义由文件承载。</summary>
    [Fact]
    public void SqlServer_ReplicaReady_FollowsAppliedMarkerFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hotha-sqlready-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var provider = new Ha.Sync.SqlServer.SqlServerSyncProvider();
            var job = new SyncJobDefinition
            {
                Id = "job-sql-ready",
                Name = "sql-ready-job",
                Kind = SyncKind.SqlServer,
                Settings = new Dictionary<string, string> { ["Database"] = "db1", ["BackupDir"] = dir }
            };

            Assert.NotNull(provider.ReplicaReady(job)); // 无标记文件 → 未就绪

            File.WriteAllText(Path.Combine(dir, "_hotah_last_applied.txt"), "hotha-20261015T0000.trn");
            Assert.Null(provider.ReplicaReady(job));    // 链已应用 → 就绪
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理尽力而为 */ }
        }
    }
}
