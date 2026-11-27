using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// PG 流程测试共用的拓扑与驱动：两个节点（A 主 / B 备）、「A 推种子 → B 恢复并建立流复制」、
/// Provider 实例登记（测试结束停掉全部监视循环）。
/// </summary>
public abstract class PgFlowBase : PgEnvBase
{
    private readonly List<(PostgreSqlSyncProvider Provider, SyncJobDefinition Job)> _running = new();

    /// <summary>启动 Provider（监视循环随之运行），登记以便测试结束时停掉。</summary>
    protected async Task<PostgreSqlSyncProvider> Start(PostgreSqlSyncProvider prov, SyncJobDefinition job, NodeRole role)
    {
        await prov.StartAsync(job, role, CancellationToken.None);
        _running.Add((prov, job));
        return prov;
    }

    public override void Dispose()
    {
        foreach (var (p, j) in _running)
        {
            try { p.StopAsync(j).GetAwaiter().GetResult(); } catch { /* 收尾尽力而为 */ }
        }
        base.Dispose();
    }

    protected sealed class Topo
    {
        public PgTestNode A = null!;
        public PgTestNode B = null!;
        public string Id = "job" + Guid.NewGuid().ToString("N")[..6];
        public SyncJobDefinition JobA = null!;
        public SyncJobDefinition JobB = null!;
        public PostgreSqlSyncProvider ProvA = new();
        public PostgreSqlSyncProvider ProvB = new();
        public string BSeedDir => B.SeedDirFor(Id);
        public string BCmd => Path.Combine(BSeedDir, "hotha-restore.json");
        public string BData => B.Db.DataDir;
    }

    /// <summary>A 是有数据的主库，B 是空的可写实例（待种子）。两实例都在运行。</summary>
    protected Topo NewTopo(string major = "16", string password = "pw")
    {
        var t = new Topo();
        t.A = Node("A", 45432, major, password);
        t.B = Node("B", 45433, major, password);
        t.JobA = Job(t.A, t.B, t.Id);
        t.JobB = Job(t.B, t.A, t.Id);
        Assert.Null(World.Start(t.A.Db));
        Assert.Null(World.Start(t.B.Db));
        World.Write(t.A.Db, 5);
        return t;
    }

    protected static Task AsA(Topo t, Func<Task> action) => As(t.A, t.B, action);
    protected static Task AsB(Topo t, Func<Task> action) => As(t.B, t.A, action);

    /// <summary>走完「A 推种子 → B 恢复并建立流复制」。</summary>
    protected async Task SeedAndRestore(Topo t)
    {
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        Assert.True(File.Exists(t.BCmd), "命令文件应随种子推到 B 的配置根目录下");
        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        Assert.True(t.ProvB.ReplicaReady(t.JobB) is null, t.ProvB.GetStatus(t.Id).LastError + " | " + t.ProvB.GetStatus(t.Id).Lag);
        Assert.True(t.B.Db.InRecovery && t.B.Db.ReceiverStatus == "streaming", t.ProvB.GetStatus(t.Id).Lag);
    }

    protected int ToolCallsFor(string tool) => World.ToolCalls.Count(c => c.StartsWith(tool + ".exe ", StringComparison.Ordinal));

    /// <summary>data 目录同级、名字带 infix 的备份目录。</summary>
    protected static List<string> SiblingDirs(string dataDir, string infix) =>
        Directory.GetDirectories(Path.GetDirectoryName(dataDir)!, Path.GetFileName(dataDir) + infix + "*")
            .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
}
