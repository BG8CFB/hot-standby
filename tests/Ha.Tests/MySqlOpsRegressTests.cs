using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;

namespace Ha.Tests;

/// <summary>
/// MySQL Provider 运行期回归（第一轮代码审查 DBM-03/05/07/08/09/10/11/12/13/14/15/16 及种子目录隔离）。
/// 离线：假实例解释 Provider 发出的 SQL；HOTHA_CONFIG_DIR 指到临时目录，不写真实 ProgramData。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlOpsRegressTests : MySqlEnvBase
{
    private int _dumpRuns;
    private int _importRuns;
    private FakeMySqlNode? _importTarget;

    private void InstallFakeTools()
    {
        MySqlTools.RunOverride = (exe, args, password, stdin, ct) =>
        {
            if (Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal))
            {
                _dumpRuns++;
                var outFile = args.First(a => a.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                File.WriteAllText(outFile, DumpText);
                return Task.FromResult((0, ""));
            }
            _importRuns++;
            if (stdin is not null && File.Exists(stdin)) File.ReadAllText(stdin);
            _importTarget?.Record("-- IMPORT-DUMP");
            return Task.FromResult((0, ""));
        };
    }

    private const string DumpText = "-- MySQL dump 10.13\n-- CHANGE MASTER TO MASTER_LOG_FILE='binlog.000003', MASTER_LOG_POS=157;\nCREATE DATABASE `appdb`;\n";

    private static void LoginWorks() => MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((true, ""));
    private static void LoginFails() => MySqlSyncProvider.LoginProbeOverride = ct => Task.FromResult((false, "账号或密码错误（Access denied）"));

    private static FakeReplica ReplicaOf(FakeMySqlNode source) =>
        new() { SourceHost = "127.0.0.1", SourcePort = source.Port, SourceUuid = source.Uuid };

    private static async Task WaitUntil(Func<bool> condition, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.True(condition(), "条件在预算内未成立");
    }

    // ---- DBM-07：子进程提前退出导致 stdin 断管，不得把 IOException 抛给调用方 ----

    [Fact]
    public async Task RunAsync_ChildExitsEarly_BrokenStdin_ReturnsExitCodeInsteadOfThrowing()
    {
        var stdin = Path.Combine(Root, "in.sql");
        File.WriteAllText(stdin, new string('x', 4_000_000)); // 大到子进程退出时管道里还有没写完的数据
        var (code, err) = await MySqlTools.RunAsync("cmd.exe", new[] { "/c", "exit", "3" }, "", stdin, CancellationToken.None, 60);
        Assert.Equal(3, code);
    }

    // ---- DBM-14：本机 MySQL 不可达时状态不得停在「已追平」 ----

    [Fact]
    public async Task Monitor_LocalMySqlUnreachable_SetsErrorAfterThreshold_ThenRecovers()
    {
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        var provider = new MySqlSyncProvider();
        var job = Job("m1", 43307, 43306, bin);
        LoginWorks();
        await As(b, async () =>
        {
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            b.Db.Unreachable = true;
            await WaitUntil(() => provider.GetStatus("m1").LastError?.Contains("无法连接本机 MySQL") == true, TimeSpan.FromSeconds(20));
            Assert.Equal("Error", provider.GetStatus("m1").State);
            Assert.NotNull(provider.ReplicaReady(job));

            b.Db.Unreachable = false;
            await WaitUntil(() => provider.GetStatus("m1").LastError is null, TimeSpan.FromSeconds(20));
            await provider.StopAsync(job);
            Assert.Contains(Events(), e => e.Level == "INFO" && e.Message.Contains("连接恢复"));
        });
    }

    // ---- DBM-13：复制账号能登录就不改密 ----

    [Fact]
    public async Task ReplicationUser_AlteredOnlyWhenLoginFails_AndNeverBinlogged()
    {
        var a = Node("A", 43306);
        var bin = MakeBinDir();
        LoginWorks();
        await As(a, async () =>
        {
            await new MySqlSyncProvider().StartAsync(Job("u1", 43306, 43307, bin), NodeRole.Primary, CancellationToken.None);
        });
        Assert.DoesNotContain(a.Db.Sql, s => s.Contains("ALTER USER"));
        Assert.DoesNotContain(a.Db.Sql, s => s.Contains("CREATE USER"));

        var c = Node("C", 43308);
        LoginFails();
        await As(c, async () =>
        {
            await new MySqlSyncProvider().StartAsync(Job("u2", 43308, 43306, bin), NodeRole.Primary, CancellationToken.None);
        });
        Assert.Contains("CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY 'pw123'", c.Db.Sql);
        Assert.Contains("ALTER USER 'repl'@'%' IDENTIFIED BY 'pw123'", c.Db.Sql); // 建号后仍登不上：才改密
        Assert.True(Array.IndexOf(c.Db.Sql.ToArray(), "SET SESSION sql_log_bin=0") < Array.IndexOf(c.Db.Sql.ToArray(), "CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY 'pw123'"));
        Assert.DoesNotContain(Events(), e => e.Message.Contains("pw123")); // 密码不进事件
    }

    // ---- DBM-10 / DBM-16：server_id 校验与校验总预算 ----

    [Fact]
    public async Task Promote_EnsuresReplicationUserLocally()
    {
        // 方向翻转后新主必须自带复制账号（Hyper-V 矩阵实测缺陷）：升主时账号登不上就补建
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        LoginFails();
        b.Db.Variables["datadir"] = b.DbRoot + "\\Data";
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            var job = Job("pm1", 43307, 43306, bin);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.Null(await provider.PromoteAsync(job));
        });
        Assert.Contains("CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY 'pw123'", b.Db.Sql);
        Assert.Contains("GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'repl'@'%'", b.Db.Sql);
        Assert.True(b.Db.Exists("repl@%"));
    }

    [Fact]
    public async Task Validate_DefaultServerIdOneOnBothNodes_Passes_AndAutoAssignsDistinctIds()
    {
        var a = Node("A", 43306);
        Node("B", 43307);
        var bin = MakeBinDir();
        LoginWorks();
        await As(a, async () =>
        {
            Assert.Null(await Task.Run(() => new MySqlSyncProvider().ValidateSettings(Job("v1", 43306, 43307, bin), true)));
            var provider = new MySqlSyncProvider();
            await provider.StartAsync(Job("v1", 43306, 43307, bin), NodeRole.Primary, CancellationToken.None);
            await provider.StopAsync(Job("v1", 43306, 43307, bin));
        });
        // 两台都是安装缺省值 1：放行，启动时按各自 server_uuid 自动分配 → 两机运行值不同
        Assert.NotEqual("1", a.Db.Variables["server_id"]);
        Assert.Contains(a.Db.Sql, s => s.StartsWith("SET GLOBAL server_id=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Validate_SameNonDefaultServerId_ReportsMyIni_NotSharedTaskSettings()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        a.Db.Variables["server_id"] = "7";
        b.Db.Variables["server_id"] = "7";
        LoginWorks();
        await As(a, async () =>
        {
            var err = await Task.Run(() => new MySqlSyncProvider().ValidateSettings(Job("v2", 43306, 43307, MakeBinDir()), true));
            Assert.NotNull(err);
            Assert.Contains("server_id 相同", err);
            Assert.Contains("各自的 my.ini", err); // 指向每台机器自己的配置文件
            Assert.Contains("不要在本任务 Settings 里填 ServerId", err); // 明确否定共享配置里的写法
            Assert.DoesNotContain("可各用本机 IP 末段", err);
        });
    }

    [Fact]
    public async Task Validate_ConnectTimeoutsStayWithinBudget()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        b.Db.Unreachable = true;
        LoginWorks();
        await As(a, async () =>
        {
            Assert.Null(await Task.Run(() => new MySqlSyncProvider().ValidateSettings(Job("v3", 43306, 43307, MakeBinDir()), true)));
        });
        Assert.InRange(a.Db.LastConnectTimeoutSeconds, 1, 8);
        Assert.InRange(b.Db.LastConnectTimeoutSeconds, 1, 5); // 对端探测另设 5s 上限
    }

    [Fact]
    public void Validate_UnreachableHost_ReturnsWithinBudget()
    {
        // 真实连接：TEST-NET 地址无人应答，连接会一直挂到超时——校验必须在预算附近返回而不是 10+5+10×2 秒
        FakeMySqlWorld.Detach();
        var sw = Stopwatch.StartNew();
        var err = new MySqlSyncProvider().ValidateSettings(new SyncJobDefinition
        {
            Id = "v4", Kind = SyncKind.MySql,
            Settings = new Dictionary<string, string>
            {
                [MySqlSettingKeys.Host] = "192.0.2.1", [MySqlSettingKeys.Port] = "3306",
                [MySqlSettingKeys.User] = "repl", [MySqlSettingKeys.Password] = "pw",
            },
        }, onPrimary: true);
        sw.Stop();
        Assert.Contains("无法连接本机 MySQL", err);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(11), $"校验耗时 {sw.Elapsed.TotalSeconds:0.0}s，超出预算");
    }

    // ---- DBM-08：就绪只认「两个线程都在跑且无错误」 ----

    [Fact]
    public async Task Readiness_RefreshedByHealthyObservation_RevokedBySqlStopOrAuthError_KeptWhenSourceDown()
    {
        var provider = new MySqlSyncProvider();
        var job = Job("rd1", 43307, 43306, MakeBinDir());
        provider.ObserveReplica("rd1", NodeRole.Standby, null);
        Assert.NotNull(provider.ReplicaReady(job)); // 从未观测到复制在跑

        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, true, 0, "", "", ""));
        Assert.Null(provider.ReplicaReady(job));

        // 源库宕机：IO 线程 Connecting + 连接错误（8.0 实测 2003），Seconds_Behind_Source=NULL——故障切换的常态
        provider.ObserveReplica("rd1", NodeRole.Standby,
            new ReplicaStatus(false, true, null, "Error reconnecting to source", "", "", IoErrno: 2003, IoConnecting: true));
        Assert.Null(provider.ReplicaReady(job));
        Assert.Equal("Error", provider.GetStatus("rd1").State); // 状态如实显示复制线程异常

        // SQL 线程带错停止：本机回放中断，数据不完整 → 未就绪
        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, false, null, "Duplicate entry", "", "", SqlErrno: 1062));
        Assert.NotNull(provider.ReplicaReady(job));

        // IO 线程彻底停死（不是重连中）：位点被清理、server_id 冲突等，不会自己恢复 → 未就绪
        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, true, 0, "", "", ""));
        Assert.Null(provider.ReplicaReady(job));
        provider.ObserveReplica("rd1", NodeRole.Standby,
            new ReplicaStatus(false, true, null, "Could not find first log file name in binary log index file", "", "", IoErrno: 13114));
        Assert.NotNull(provider.ReplicaReady(job));

        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, true, 0, "", "", ""));
        Assert.Null(provider.ReplicaReady(job));

        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, true, 3, "", "", ""));
        Assert.Null(provider.ReplicaReady(job));

        // IO 线程鉴权失败（caching_sha2_password 未请求公钥）：复制关系根本没建起来 → 未就绪
        provider.ObserveReplica("rd1", NodeRole.Standby,
            new ReplicaStatus(false, true, null, "Authentication requires secure connection", "", "", IoErrno: 2061, IoConnecting: true));
        Assert.NotNull(provider.ReplicaReady(job));

        provider.ObserveReplica("rd1", NodeRole.Standby, new ReplicaStatus(true, true, 0, "", "", ""));
        Assert.Null(provider.ReplicaReady(job));
        provider.ObserveReplica("rd1", NodeRole.Standby, null);
        Assert.NotNull(provider.ReplicaReady(job)); // 复制配置被清除
    }

    // ---- DBM-09：滞后门控用集合差，不用两个不同全集的计数相减 ----

    [Fact]
    public async Task LagGate_OutstandingIsSetDifference_NotCountDifference()
    {
        var b = Node("B", 43307);
        var provider = new MySqlSyncProvider();
        var job = Job("lg1", 43307, 43306, MakeBinDir());
        var sid = Guid.NewGuid().ToString();
        await As(b, async () =>
        {
            provider.ObserveReplica("lg1", NodeRole.Standby, null);
            // 种子带进来的历史 100 万个事务都在 Executed 里；中继日志里是 50 个新事务，已回放到 1000040
            b.Db.Replica = new FakeReplica { Executed = sid + ":1-1000040", Retrieved = sid + ":1000001-1000050", SecondsBehind = null };
            var (lag, reason) = await provider.GetReplicaLagAsync(job, CancellationToken.None);
            Assert.Null(lag);
            Assert.Contains("10 个已接收未重放", reason);

            b.Db.Replica = new FakeReplica { Executed = sid + ":1-1000050", Retrieved = sid + ":1000001-1000050", SecondsBehind = null };
            (lag, reason) = await provider.GetReplicaLagAsync(job, CancellationToken.None);
            Assert.Null(lag);
            Assert.Null(reason);

            b.Db.Replica = new FakeReplica { Executed = sid + ":1-5", Retrieved = sid + ":1-5", SecondsBehind = 7 };
            (lag, reason) = await provider.GetReplicaLagAsync(job, CancellationToken.None);
            Assert.Equal(TimeSpan.FromSeconds(7), lag);
            Assert.Null(reason);
        });
    }

    // ---- DBM-15 / DBM-11：my.ini 改写 ----

    [Fact]
    public async Task ConfigFile_PersistOptions_IsAtomicAndKeepsBackup()
    {
        var a = Node("A", 43306);
        a.Db.Variables["datadir"] = a.DbRoot + "\\Data";
        var ini = Path.Combine(a.DbRoot, "my.ini");
        const string original = "[client]\r\nport=3306\r\n\r\n[mysqld]\r\ndatadir=C:/Data\r\nserver-id=1\r\nread_only=OFF\r\n";
        File.WriteAllText(ini, original);
        await As(a, async () =>
        {
            await using var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", 43306, "root", "x", CancellationToken.None);
            Assert.Null(MySqlConfigFile.TryPersistOptions(admin, null, CancellationToken.None, ("server-id", "7"), ("read_only", "ON"), ("super_read_only", "ON")));
        });
        var text = File.ReadAllText(ini);
        Assert.StartsWith("[client]\r\nport=3306\r\n\r\n[mysqld]\r\n", text); // 段外内容原样
        Assert.Contains("server-id=7", text);
        Assert.Contains("read_only=ON", text);
        Assert.Contains("super_read_only=ON", text);
        Assert.Contains("\r\n", text); // 换行风格保持
        Assert.False(File.Exists(ini + ".hotha.tmp")); // 临时文件已被替换掉
        Assert.Equal(original, File.ReadAllText(ini + ".hotha-bak")); // 留了一份原文件

        await As(a, async () =>
        {
            await using var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", 43306, "root", "x", CancellationToken.None);
            Assert.Null(MySqlConfigFile.TryPersistOptions(admin, null, CancellationToken.None, ("read_only", null), ("super_read_only", null)));
        });
        text = File.ReadAllText(ini);
        Assert.DoesNotContain("read_only", text);
        Assert.Contains("server-id=7", text);
    }

    [Fact]
    public async Task StandbyReadOnly_PersistedToMyIni_RemovedOnPromote()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        b.Db.Variables["datadir"] = b.DbRoot + "\\Data";
        var ini = Path.Combine(b.DbRoot, "my.ini");
        File.WriteAllText(ini, "[mysqld]\nserver-id=2\n");
        b.Db.Replica = ReplicaOf(a.Db);
        LoginWorks();
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            var job = Job("ro1", 43307, 43306, bin);
            NodeStateStore.SetInitialSyncDone("ro1", true);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.True(b.Db.ReadOnly); // 运行期只读
            Assert.Contains("read_only=ON", File.ReadAllText(ini)); // 并且写进了 my.ini：MySQL 重启后实例起来就是只读
            Assert.Contains("super_read_only=ON", File.ReadAllText(ini));

            Assert.Null(await provider.PromoteAsync(job));
            Assert.False(b.Db.ReadOnly);
            Assert.DoesNotContain("read_only", File.ReadAllText(ini)); // 升主后撤掉：本机重启后是主，必须可写
        });
    }

    [Fact]
    public async Task StartAsyncFailure_OnStandby_RestoresReadOnly()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        b.Db.Replica = ReplicaOf(a.Db);
        World.ThrowOnStatus = true; // 启动流程中途数据库异常
        LoginWorks();
        await As(b, async () =>
        {
            var provider = new MySqlSyncProvider();
            await provider.StartAsync(Job("sf1", 43307, 43306, bin), NodeRole.Standby, CancellationToken.None);
            Assert.Equal("Error", provider.GetStatus("sf1").State);
        });
        Assert.True(b.Db.ReadOnly); // 中途失败也不能让副本停在可写
    }

    // ---- DBM-07 / DBM-12：退避 ----

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(5, 960)]
    [InlineData(6, 1800)] // 32 分钟封顶到 30
    [InlineData(20, 1800)]
    public void SeedBackoff_ExponentialFromOneMinute_CappedAtThirty(int failures, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), MySqlSyncProvider.SeedBackoff(failures));

    [Fact]
    public void SweepStaleFiles_RemovesOnlyOldMatchingArtifacts()
    {
        var dir = Path.Combine(Root, "sweep");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "seed-old.sql"), "x");
        File.WriteAllText(Path.Combine(dir, "seed-old.users.sql"), "x");
        File.WriteAllText(Path.Combine(dir, "seed-fresh.sql"), "x");
        File.WriteAllText(Path.Combine(dir, "hold-old.pending"), "x"); // 待裁决标记不在清理范围
        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "seed-old.sql"), now.AddDays(-8));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "seed-old.users.sql"), now.AddDays(-8));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "hold-old.pending"), now.AddDays(-40));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "seed-fresh.sql"), now.AddDays(-1));

        var deleted = MySqlSyncProvider.SweepStaleFiles(dir, new[] { "seed-" }, TimeSpan.FromDays(7), now);

        Assert.Equal(2, deleted);
        Assert.False(File.Exists(Path.Combine(dir, "seed-old.sql")));
        Assert.False(File.Exists(Path.Combine(dir, "seed-old.users.sql")));
        Assert.True(File.Exists(Path.Combine(dir, "seed-fresh.sql"))); // 重试期间仍可能要用
        Assert.True(File.Exists(Path.Combine(dir, "hold-old.pending"))); // 裁决不因超时被放弃
    }

    // ---- DBM-03：应用账号随种子同步，在业务库之前回放，口令哈希不进日志 ----

    [Fact]
    public async Task Accounts_ExportedFromPrimary_ReplayedOnStandbyBeforeImport_NeverLogged()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        var transfer = new FakeTransfer(b.ConfigDir);
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        a.Db.AddAccount("app", "%", "GRANT SELECT, INSERT ON `appdb`.* TO `app`@`%`");
        a.Db.AddAccount("mysql.sys", "localhost", "GRANT USAGE ON *.* TO `mysql.sys`@`localhost`");
        a.Db.AddAccount("repl", "%", "GRANT REPLICATION SLAVE ON *.* TO `repl`@`%`");
        a.Db.AddAccount("root", "%");
        a.Db.AddAccount("root", "localhost");
        a.Db.AddAccount("nopwd", "%"); // 空口令的普通账号
        a.Db.EmptyPasswordAccounts.Add("nopwd@%");
        a.Db.AddAccount("app_role", "%"); // 8.0 角色：锁定的账号
        a.Db.LockedAccounts.Add("app_role@%");
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(Job("acc", 43306, 43307, bin), NodeRole.Primary, CancellationToken.None));
        });

        var users = File.ReadAllLines(Path.Combine(b.SeedDir, "seed-acc.users.sql"));
        Assert.Contains("CREATE USER IF NOT EXISTS `app`@`%`", users);
        Assert.Contains(users, l => l.StartsWith("ALTER USER `app`@`%` IDENTIFIED WITH", StringComparison.Ordinal));
        Assert.Contains("GRANT SELECT, INSERT ON `appdb`.* TO `app`@`%`", users);
        // 空口令普通账号补一条空口令设置（5.7 实测否则 password_expired=Y、登录被拒）；角色不补（8.0 实测补了会把角色解锁）
        Assert.Contains("ALTER USER `nopwd`@`%` IDENTIFIED WITH 'caching_sha2_password' BY ''", users);
        Assert.DoesNotContain(users, l => l.Contains("`app_role`") && l.Contains("BY ''"));
        Assert.Contains(users, l => l.StartsWith("SET SESSION sql_mode=")); // 哈希字面量的转义取决于 sql_mode，回放端照设
        // 系统账号与 HotHA 自管账号不随种子同步
        Assert.DoesNotContain(users, l => l.Contains("mysql.sys") || l.Contains("`root`") || l.Contains("'root'") || l.Contains("`repl`") || l.Contains("'repl'"));
        Assert.True(Array.FindIndex(users, l => l.StartsWith("CREATE USER")) < Array.FindIndex(users, l => l.StartsWith("GRANT "))); // 先全部建号、后授权

        _importTarget = b.Db;
        await As(b, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "B");
            var provider = new MySqlSyncProvider();
            await provider.StartAsync(Job("acc", 43307, 43306, bin), NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(Job("acc", 43307, 43306, bin));
        });
        Assert.True(b.Db.Exists("app@%")); // 接管后应用账号能登录备库
        Assert.Single(b.Db.Accounts["app@%"]);
        Assert.False(b.Db.Exists("root@%"));
        var sql = b.Db.Sql;
        var createIdx = sql.FindIndex(s => s.StartsWith("CREATE USER IF NOT EXISTS `app`", StringComparison.Ordinal));
        var importIdx = sql.IndexOf("-- IMPORT-DUMP");
        Assert.True(createIdx >= 0 && createIdx < importIdx, "账号必须在业务库导入之前回放");
        Assert.True(sql.IndexOf("SET SESSION sql_log_bin=0") >= 0 && sql.IndexOf("SET SESSION sql_log_bin=0") < createIdx); // 不进本机 binlog
        Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-acc.users.sql"))); // 含口令哈希的文件回放后即删
        Assert.DoesNotContain(Events(), e => e.Message.Contains("$A$005$abc")); // 哈希不进事件/日志
    }

    // ---- 种子目录随配置根目录隔离；消费后两端清理 ----

    [Fact]
    public async Task Seed_FollowsConfigDir_IsConsumed_AndCleanedOnBothEnds()
    {
        var id = "cc" + Guid.NewGuid().ToString("N")[..8];
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        var transfer = new FakeTransfer(b.ConfigDir);
        InstallFakeTools();
        LoginWorks();
        World.Outcome = FakeMySqlWorld.ReplicaOutcome.Healthy;
        await As(a, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "A");
            Assert.Null(await new MySqlSyncProvider().InitialSyncAsync(Job(id, 43306, 43307, bin), NodeRole.Primary, CancellationToken.None));
            Assert.Equal(1, _dumpRuns);
        });
        Assert.True(File.Exists(Path.Combine(b.SeedDir, $"seed-{id}.sql"))); // 对端配置目录下的 mysql-seed

        _importTarget = b.Db;
        await As(b, async () =>
        {
            SyncRuntime.Configure(transfer, "127.0.0.1", "B");
            var provider = new MySqlSyncProvider();
            var job = Job(id, 43307, 43306, bin);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.Equal(1, _importRuns);
            Assert.Null(provider.ReplicaReady(job));
            Assert.True(NodeStateStore.GetInitialSyncDone(id));
        });
        var change = Assert.Single(b.Db.Sql, s => s.StartsWith("CHANGE REPLICATION SOURCE TO", StringComparison.Ordinal));
        Assert.Contains("SOURCE_LOG_FILE='binlog.000003', SOURCE_LOG_POS=157", change); // 位点模式用种子坐标挂载
        Assert.Contains("GET_SOURCE_PUBLIC_KEY=1", change);
        Assert.False(File.Exists(Path.Combine(b.SeedDir, $"seed-{id}.sql"))); // 整库明文不留在磁盘
        Assert.Contains(transfer.Ops, o => o == $"delete seed-{id}.sql");
        // 宿主机真实的 %ProgramData%\HotHA\mysql-seed 里没有本次任务的任何文件
        var realSeed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA", "mysql-seed");
        Assert.False(File.Exists(Path.Combine(realSeed, $"seed-{id}.sql")));
    }

    [Fact]
    public async Task RedundantSeedOnHealthyReplica_IsRemovedNotImported()
    {
        var a = Node("A", 43306);
        var b = Node("B", 43307);
        var bin = MakeBinDir();
        InstallFakeTools();
        LoginWorks();
        b.Db.Replica = ReplicaOf(a.Db);
        Directory.CreateDirectory(b.SeedDir);
        File.WriteAllText(Path.Combine(b.SeedDir, "seed-rd9.sql"), DumpText);
        File.WriteAllText(Path.Combine(b.SeedDir, "seed-rd9.users.sql"), "-- x");
        await As(b, async () =>
        {
            NodeStateStore.SetInitialSyncDone("rd9", true);
            var provider = new MySqlSyncProvider();
            var job = Job("rd9", 43307, 43306, bin);
            await provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
            await provider.StopAsync(job);
            Assert.Equal(0, _importRuns);
            Assert.Null(provider.ReplicaReady(job));
        });
        Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-rd9.sql")));
        Assert.False(File.Exists(Path.Combine(b.SeedDir, "seed-rd9.users.sql")));
        Assert.Contains(Events(), e => e.Message.Contains("清理冗余种子"));
    }
}
