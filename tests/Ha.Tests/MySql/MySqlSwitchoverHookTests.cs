using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;

namespace Ha.Tests;

/// <summary>
/// MySQL Provider 的计划内切换钩子（IPlannedSwitchoverHook：冻结 / 排空 / 解除）、滞后门控在「源库不可达」
/// 时的三值语义、备角色任务校验阶段的只读收敛。离线（假实例解释 SQL），不依赖数据库。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlSwitchoverHookTests : MySqlEnvBase
{
    private static void LoginWorks() => MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((true, ""));

    private const string FreezeSql = "SET GLOBAL super_read_only=1, read_only=1";
    private const string UnfreezeSql = "SET GLOBAL super_read_only=0, read_only=0";

    /// <summary>A=主（本机位点 / GTID），B=复制品。jobA 是 A 视角的任务，jobB 是 B 视角的同一个任务。</summary>
    private (TestNode A, TestNode B, SyncJobDefinition JobA, SyncJobDefinition JobB) Pair(bool gtid)
    {
        var a = Node("A", 43306, gtid: gtid);
        var b = Node("B", 43307, gtid: gtid);
        LoginWorks();
        var bin = MakeBinDir();
        return (a, b, Job("sw", 43306, 43307, bin), Job("sw", 43307, 43306, bin));
    }

    private static FakeReplica ReplicaOf(FakeMySqlNode source) => new()
    {
        SourceHost = "127.0.0.1", SourcePort = source.Port, SourceUuid = source.Uuid,
    };

    /// <summary>A 以主角色启动一次（监视循环随即停掉，用例手动驱动）。</summary>
    private static async Task StartPrimaryAsync(TestNode a, SyncJobDefinition jobA)
    {
        var p = new MySqlSyncProvider();
        await p.StartAsync(jobA, NodeRole.Primary, CancellationToken.None);
        await p.StopAsync(jobA);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan budget, string what)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.True(condition(), $"{what}：{budget.TotalSeconds:0}s 内未成立");
    }

    // ---- 冻结 / 解除 ----

    [Fact]
    public async Task Freeze_SetsInstanceReadOnly_AndUnfreezeRestores_BothIdempotent()
    {
        var (a, _, jobA, _) = Pair(gtid: true);
        await As(a, async () =>
        {
            await StartPrimaryAsync(a, jobA);
            var p = new MySqlSyncProvider();
            Assert.False(a.Db.ReadOnly);

            Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None));
            Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None)); // 幂等
            Assert.True(a.Db.ReadOnly);
            Assert.Equal("Syncing", p.GetStatus("sw").State);
            Assert.Contains("冻结", p.GetStatus("sw").Lag);

            Assert.Null(await p.UnfreezeWritesAsync(jobA, CancellationToken.None));
            Assert.False(a.Db.ReadOnly);
            Assert.Equal("CaughtUp", p.GetStatus("sw").State);
            // 解除也是幂等的：冻结标记已清，第二次不再碰实例
            var unfreezeStatements = a.Db.Sql.Count(s => s == UnfreezeSql);
            Assert.Null(await p.UnfreezeWritesAsync(jobA, CancellationToken.None));
            Assert.Equal(unfreezeStatements, a.Db.Sql.Count(s => s == UnfreezeSql));
        });
    }

    [Fact]
    public async Task FrozenPrimary_IsShownAsSwitching_NotAsReadOnlyError()
    {
        // 冻结期间的只读是切换流程的一部分：监视循环不得把它报成「主库处于只读状态」（会把节点拖成 Degraded）
        var (a, _, jobA, _) = Pair(gtid: true);
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            await p.StartAsync(jobA, NodeRole.Primary, CancellationToken.None);
            try
            {
                Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None));
                await WaitUntilAsync(() => p.GetStatus("sw").State == "Syncing", TimeSpan.FromSeconds(8), "监视循环显示冻结态");
                Assert.Contains("冻结", p.GetStatus("sw").Lag);
                Assert.Null(p.GetStatus("sw").LastError);

                Assert.Null(await p.UnfreezeWritesAsync(jobA, CancellationToken.None));
                await WaitUntilAsync(() => p.GetStatus("sw").State == "CaughtUp", TimeSpan.FromSeconds(8), "解除后恢复");
            }
            finally { await p.StopAsync(jobA); }
        });
    }

    [Fact]
    public async Task Unfreeze_AfterDemote_LeavesTheStandbyReadOnly()
    {
        // 排空后切换完成、本机已降级成副本：引擎若随后调用解除冻结，副本不能被解成可写
        var (a, b, jobA, _) = Pair(gtid: true);
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(a, async () =>
        {
            await StartPrimaryAsync(a, jobA);
            var unfreezeStatements = a.Db.Sql.Count(s => s == UnfreezeSql); // 主角色启动时解除过一次只读
            var p = new MySqlSyncProvider();
            Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None));
            Assert.Null(await p.DemoteAsync(jobA, "127.0.0.1")); // 无分叉：干净挂载
            Assert.Null(await p.UnfreezeWritesAsync(jobA, CancellationToken.None));
            Assert.True(a.Db.ReadOnly);
            Assert.Equal(unfreezeStatements, a.Db.Sql.Count(s => s == UnfreezeSql)); // 降级之后没有再往实例发过「置回可写」
        });
        _ = b;
    }

    [Fact]
    public async Task Freeze_UnreachableInstance_ReturnsReasonNotThrow()
    {
        var (a, _, jobA, _) = Pair(gtid: true);
        a.Db.Unreachable = true;
        await As(a, async () =>
        {
            var reason = await new MySqlSyncProvider().FreezeWritesAsync(jobA, CancellationToken.None);
            Assert.Contains("任务 [mysql-sw]", reason);
            Assert.Contains("冻结写入失败", reason);
        });
    }

    // ---- 排空：GTID（集合包含） ----

    [Fact]
    public async Task Drain_Gtid_WaitsUntilPeerHasAppliedTheLocalSet()
    {
        var (a, b, jobA, _) = Pair(gtid: true);
        var sid = Guid.NewGuid().ToString();
        a.Db.GtidExecuted = sid + ":1-10";
        b.Db.GtidExecuted = sid + ":1-7";
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None));
            _ = Task.Run(async () => { await Task.Delay(700); b.Db.GtidExecuted = sid + ":1-10"; }); // 对端 700ms 后追平
            var sw = Stopwatch.StartNew();
            Assert.Null(await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(8), CancellationToken.None));
            Assert.True(sw.ElapsedMilliseconds >= 500, "对端未追平时不应提前返回已排空");
        });
    }

    [Fact]
    public async Task Drain_Gtid_BudgetExhausted_ReportsHowFarBehind()
    {
        var (a, b, jobA, _) = Pair(gtid: true);
        var sid = Guid.NewGuid().ToString();
        a.Db.GtidExecuted = sid + ":1-10";
        b.Db.GtidExecuted = sid + ":1-7";
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            var reason = await p.DrainToPeerAsync(jobA, TimeSpan.FromMilliseconds(1200), CancellationToken.None);
            Assert.NotNull(reason);
            Assert.Contains("任务 [mysql-sw]", reason);
            Assert.Contains("未排空", reason);
            Assert.Contains("3 个事务", reason);
            Assert.Contains(sid + ":8-10", reason);
        });
    }

    // ---- 排空：位点（文件 + 位点） ----

    [Fact]
    public async Task Drain_Position_WaitsForPeerExecPositionToReachLocalCoordinates()
    {
        var (a, b, jobA, _) = Pair(gtid: false);
        a.Db.BinlogFile = "binlog.000003";
        a.Db.BinlogPos = 5000;
        var replica = ReplicaOf(a.Db);
        replica.SourceLogFile = replica.RelaySourceLogFile = "binlog.000003";
        replica.ReadPos = 5000;
        replica.ExecPos = 1200;
        b.Db.Replica = replica;
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            Assert.Null(await p.FreezeWritesAsync(jobA, CancellationToken.None));
            _ = Task.Run(async () => { await Task.Delay(700); replica.ExecPos = 5000; });
            var sw = Stopwatch.StartNew();
            Assert.Null(await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(8), CancellationToken.None));
            Assert.True(sw.ElapsedMilliseconds >= 500);
        });
    }

    [Theory]
    [InlineData("binlog.000003", 5000L, true)]  // 正好到达
    [InlineData("binlog.000003", 9000L, true)]  // 越过
    [InlineData("binlog.000004", 4L, true)]     // 已翻到下一个文件（编号大的在后）
    [InlineData("binlog.000010", 4L, true)]     // 编号位数不同也要按数值比
    [InlineData("binlog.000003", 4999L, false)] // 还差 1 个字节
    [InlineData("binlog.000002", 999999L, false)] // 还在上一个文件
    public async Task Drain_Position_ReachedOnlyWhenExecAtOrBeyondTarget(string execFile, long execPos, bool drained)
    {
        var (a, b, jobA, _) = Pair(gtid: false);
        a.Db.BinlogFile = "binlog.000003";
        a.Db.BinlogPos = 5000;
        var replica = ReplicaOf(a.Db);
        replica.SourceLogFile = "binlog.000003";
        replica.ReadPos = 5000;
        replica.RelaySourceLogFile = execFile;
        replica.ExecPos = execPos;
        b.Db.Replica = replica;
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            // 已到达的立即返回；未到达的属于「还在追赶」，等预算用尽才如实返回
            var reason = await p.DrainToPeerAsync(jobA, drained ? TimeSpan.FromSeconds(8) : TimeSpan.FromMilliseconds(1200), CancellationToken.None);
            if (drained)
            {
                Assert.Null(reason);
            }
            else
            {
                Assert.Contains("未排空", reason);
                Assert.Contains($"对端已应用到 {execFile}:{execPos}", reason);
                Assert.Contains("尚差到 binlog.000003:5000", reason);
            }
        });
    }

    // ---- 排空：等不出结果的状态立即返回 ----

    [Fact]
    public async Task Drain_FailsFast_WhenPeerReplicaCannotProgress()
    {
        var (a, b, jobA, _) = Pair(gtid: false);
        a.Db.BinlogFile = "binlog.000003";
        a.Db.BinlogPos = 5000;
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();

            b.Db.Replica = null;
            Assert.Contains("对端尚未配置复制", await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(6), CancellationToken.None));

            var foreign = ReplicaOf(a.Db);
            foreign.SourceUuid = Guid.NewGuid().ToString();
            foreign.SourceHost = "10.9.9.9";
            b.Db.Replica = foreign;
            Assert.Contains("复制的不是本机", await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(6), CancellationToken.None));

            var sqlStopped = ReplicaOf(a.Db);
            sqlStopped.SqlThread = "No";
            sqlStopped.LastSqlError = "Duplicate entry '1' for key 'PRIMARY'";
            sqlStopped.SqlErrno = 1062;
            sqlStopped.RelaySourceLogFile = "binlog.000003";
            sqlStopped.ExecPos = 100;
            b.Db.Replica = sqlStopped;
            var sw = Stopwatch.StartNew();
            Assert.Contains("SQL 线程已停止", await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(6), CancellationToken.None));
            Assert.True(sw.ElapsedMilliseconds < 3000, "等不出结果的状态不应把预算耗完");

            var ioDead = ReplicaOf(a.Db);
            ioDead.Io = "No";
            ioDead.IoErrno = 13114;
            ioDead.LastIoError = "Got fatal error 1236 from master when reading data from binary log";
            b.Db.Replica = ioDead;
            Assert.Contains("IO 线程已停止", await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(6), CancellationToken.None));

            var auth = ReplicaOf(a.Db);
            auth.Io = "Connecting";
            auth.IoErrno = 1045;
            auth.LastIoError = "Access denied for user 'repl'";
            b.Db.Replica = auth;
            Assert.Contains("认证失败", await p.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(6), CancellationToken.None));
        });
    }

    [Fact]
    public async Task Drain_PeerUnreachable_WaitsOutTheBudget_ThenReports()
    {
        var (a, b, jobA, _) = Pair(gtid: true);
        b.Db.Unreachable = true;
        await As(a, async () =>
        {
            var p = new MySqlSyncProvider();
            var sw = Stopwatch.StartNew();
            var reason = await p.DrainToPeerAsync(jobA, TimeSpan.FromMilliseconds(1300), CancellationToken.None);
            Assert.Contains("无法连接对端 MySQL", reason);
            Assert.Contains("未排空", reason);
            Assert.True(sw.ElapsedMilliseconds >= 1000, "对端暂时连不上应在预算内重试，而不是立即放弃");
        });
    }

    [Fact]
    public async Task Drain_Cancelled_ReturnsReasonInsteadOfThrowing()
    {
        var (a, b, jobA, _) = Pair(gtid: true);
        a.Db.GtidExecuted = "aaaa:1-10";
        b.Db.GtidExecuted = "aaaa:1-3";
        await As(a, async () =>
        {
            using var cts = new CancellationTokenSource(300);
            var reason = await new MySqlSyncProvider().DrainToPeerAsync(jobA, TimeSpan.FromSeconds(10), cts.Token);
            Assert.Contains("排空被取消", reason);
        });
    }

    [Fact]
    public async Task Drain_PositionMode_WithoutBinlog_ReportsWhy()
    {
        // 位点模式的本机读不到 binlog 坐标：排空没有目标，如实说明
        var (a, _, jobA, _) = Pair(gtid: false);
        a.Db.BinlogPos = 0; // 读不出有效位点（File 在、Position 为 0）
        await As(a, async () =>
        {
            var reason = await new MySqlSyncProvider().DrainToPeerAsync(jobA, TimeSpan.FromSeconds(2), CancellationToken.None);
            Assert.Contains("未开启 binlog", reason);
        });
    }

    // ---- 纯函数 ----

    [Theory]
    [InlineData("binlog.000003", "binlog.000003", 0)]
    [InlineData("binlog.000003", "binlog.000010", -1)]
    [InlineData("binlog.000010", "binlog.000009", 1)]
    [InlineData("mysql-bin.000003", "mysql-bin.000010", -1)]
    [InlineData("BINLOG.000003", "binlog.000004", -1)] // 大小写无关
    public void CompareBinlogFiles_OrdersByNumericSuffix(string a, string b, int expectedSign)
    {
        var c = SqlText.CompareBinlogFiles(a, b);
        Assert.Equal(expectedSign, Math.Sign(c));
    }

    [Fact]
    public void RelayBacklog_ReadPositionAheadOfExecPosition()
    {
        // 同文件：读到位点领先执行位点 = 有积压；相等 = 无
        Assert.True(SqlText.ParseReplicaStatus(Row(read: "binlog.000003:900", exec: "binlog.000003:100"))!.Value.HasRelayBacklog);
        Assert.False(SqlText.ParseReplicaStatus(Row(read: "binlog.000003:900", exec: "binlog.000003:900"))!.Value.HasRelayBacklog);
        // IO 线程已读到下一个文件，SQL 线程还在上一个文件：有积压
        Assert.True(SqlText.ParseReplicaStatus(Row(read: "binlog.000004:157", exec: "binlog.000003:999999"))!.Value.HasRelayBacklog);
        // 列缺失（旧版解析结果）：无从判断，按无积压
        Assert.False(new ReplicaStatus(true, true, null, "", "", "").HasRelayBacklog);
    }

    private static MySqlRow Row(string read, string exec)
    {
        var (rf, rp) = Split(read);
        var (ef, ep) = Split(exec);
        return new MySqlRow
        {
            ["Replica_IO_Running"] = "Yes", ["Replica_SQL_Running"] = "Yes", ["Seconds_Behind_Source"] = "",
            ["Source_Log_File"] = rf, ["Read_Source_Log_Pos"] = rp,
            ["Relay_Source_Log_File"] = ef, ["Exec_Source_Log_Pos"] = ep,
        };
    }

    private static (string File, string Pos) Split(string coordinate)
    {
        var i = coordinate.LastIndexOf(':');
        return (coordinate[..i], coordinate[(i + 1)..]);
    }

    // ---- 滞后门控：源库不可达不是「确定陈旧」 ----

    [Fact]
    public async Task LagGate_SourceUnreachableWithoutRelayBacklog_IsUnknown_NotStale()
    {
        // 故障切换的常态：源库一死，备机 IO 线程转 Connecting + 2003、Seconds_Behind_Source=NULL。
        // 把它判成「确定陈旧」会让 MaxReplicaLagSec>0 时每一次真实故障切换都被这道门拦住
        var (_, b, _, jobB) = Pair(gtid: false);
        await As(b, async () =>
        {
            var p = new MySqlSyncProvider();
            p.ObserveReplica("sw", NodeRole.Standby, null); // 角色=备
            b.Db.Replica = new FakeReplica
            {
                Io = "Connecting", IoErrno = 2003, LastIoError = "Error reconnecting to source: Can't connect to MySQL server",
                SecondsBehind = null, Retrieved = "", Executed = "",
                SourceLogFile = "binlog.000003", ReadPos = 900, RelaySourceLogFile = "binlog.000003", ExecPos = 900,
            };
            var (lag, reason) = await p.GetReplicaLagAsync(jobB, CancellationToken.None);
            Assert.Null(lag);
            Assert.Null(reason); // 检测不可用：引擎按可用性优先放行
        });
    }

    [Fact]
    public async Task LagGate_SourceUnreachableWithRelayBacklog_StillBlocks()
    {
        var (_, b, _, jobB) = Pair(gtid: false);
        await As(b, async () =>
        {
            var p = new MySqlSyncProvider();
            p.ObserveReplica("sw", NodeRole.Standby, null);
            // 位点模式（GTID 集合为空）：中继里还有已接收未回放的事件
            b.Db.Replica = new FakeReplica
            {
                Io = "Connecting", IoErrno = 2003, LastIoError = "Error reconnecting to source", SecondsBehind = null,
                SourceLogFile = "binlog.000003", ReadPos = 900, RelaySourceLogFile = "binlog.000003", ExecPos = 100,
            };
            var (lag, reason) = await p.GetReplicaLagAsync(jobB, CancellationToken.None);
            Assert.Null(lag);
            Assert.Contains("中继日志尚有未回放事件", reason);
        });
    }

    [Fact]
    public async Task LagGate_AuthFailureOrDeadIoThread_StillBlocks()
    {
        var (_, b, _, jobB) = Pair(gtid: true);
        await As(b, async () =>
        {
            var p = new MySqlSyncProvider();
            p.ObserveReplica("sw", NodeRole.Standby, null);
            b.Db.Replica = new FakeReplica { Io = "Connecting", IoErrno = 1045, LastIoError = "Access denied", SecondsBehind = null };
            Assert.Contains("确定陈旧", (await p.GetReplicaLagAsync(jobB, CancellationToken.None)).BlockReason);

            b.Db.Replica = new FakeReplica { Io = "No", IoErrno = 13114, LastIoError = "Could not find first log file", SecondsBehind = null };
            Assert.Contains("确定陈旧", (await p.GetReplicaLagAsync(jobB, CancellationToken.None)).BlockReason);

            b.Db.Replica = new FakeReplica { SqlThread = "No", SqlErrno = 1062, LastSqlError = "Duplicate entry", SecondsBehind = null };
            Assert.Contains("确定陈旧", (await p.GetReplicaLagAsync(jobB, CancellationToken.None)).BlockReason);
        });
    }

    // ---- 备角色任务校验：无论校验是否通过，本机实例都应是只读副本 ----

    [Fact]
    public async Task Validate_StandbyRole_MakesInstanceReadOnly_EvenWhenValidationFails()
    {
        var (_, b, _, jobB) = Pair(gtid: true);
        b.Db.Variables["log_bin"] = "OFF"; // 校验必然失败：任务永远到不了 StartAsync
        await As(b, async () =>
        {
            var err = new MySqlSyncProvider().ValidateSettings(jobB, onPrimary: false);
            Assert.Contains("log_bin", err);
            Assert.True(b.Db.ReadOnly); // 校验不过的备机不再停在可写
        });
    }

    [Fact]
    public async Task Validate_PrimaryRole_NeverTouchesReadOnly()
    {
        var (a, _, jobA, _) = Pair(gtid: true);
        a.Db.Variables["log_bin"] = "OFF";
        await As(a, async () =>
        {
            Assert.NotNull(new MySqlSyncProvider().ValidateSettings(jobA, onPrimary: true));
            Assert.False(a.Db.ReadOnly);
        });
    }

    [Fact]
    public async Task Validate_RunningStandbyTask_IsNotTouched()
    {
        // 任务已在跑（含导入种子途中，状态 Syncing）：校验不得插手置只读——导入半途被置只读会 1290 失败
        var (_, b, _, jobB) = Pair(gtid: true);
        await As(b, async () =>
        {
            var p = new MySqlSyncProvider();
            await p.StartAsync(jobB, NodeRole.Standby, CancellationToken.None); // 等待种子的备任务，监视循环在跑
            try
            {
                b.Db.Variables["super_read_only"] = "OFF"; // 模拟导入种子途中临时解除只读
                b.Db.Variables["read_only"] = "OFF";
                Assert.Null(p.ValidateSettings(jobB, onPrimary: false));
                Assert.False(b.Db.ReadOnly);
            }
            finally { await p.StopAsync(jobB); }
        });
    }
}
