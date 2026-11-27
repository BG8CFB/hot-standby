using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.MySql;
using MySqlConnector;

namespace Ha.Tests;

/// <summary>opt-in 开关：HOTHA_E2E_DOCKER=1 才运行；按容器是否开了 GTID 选择用例。默认全部跳过（不运行也不失败）。</summary>
public sealed class MySqlE2EFactAttribute : FactAttribute
{
    public enum Gtid { Any, On, Off }

    public MySqlE2EFactAttribute(Gtid gtid = Gtid.Any)
    {
        if (Environment.GetEnvironmentVariable("HOTHA_E2E_DOCKER") != "1")
        {
            Skip = "opt-in 集成测试：设 HOTHA_E2E_DOCKER=1 且本机有 Docker 才运行";
            return;
        }
        var args = Environment.GetEnvironmentVariable("HOTHA_MYSQL_ARGS") ?? "";
        var gtidOn = args.Contains("gtid-mode=ON", StringComparison.OrdinalIgnoreCase)
            || args.Contains("gtid_mode=ON", StringComparison.OrdinalIgnoreCase);
        if ((gtid == Gtid.On && !gtidOn) || (gtid == Gtid.Off && gtidOn))
            Skip = $"需要 HOTHA_MYSQL_ARGS 为「{(gtid == Gtid.On ? "开" : "不开")} GTID」的容器配置";
    }
}

/// <summary>
/// MySQL Provider × 真实引擎（Docker 临时容器）的 opt-in 集成测试。
/// 覆盖必须靠真实 MySQL 才能确认的行为：位点模式重挂丢事务（DBM-01）、GTID 分叉检测（DBM-04）、
/// 默认 caching_sha2_password 的复制握手（DBM-05）、应用账号与 DEFINER 对象随种子同步（DBM-03）。
///
/// 环境变量：
///   HOTHA_E2E_DOCKER=1   开关（缺省跳过）
///   HOTHA_MYSQL_IMAGE    镜像，缺省 mysql:8.0
///   HOTHA_MYSQL_ARGS     追加给 mysqld 的参数，例如 "--gtid-mode=ON --enforce-gtid-consistency=ON"
///   HOTHA_MYSQL_PORTS    宿主端口对，缺省 "43306,43307"（只绑 127.0.0.1）
/// 运行（经全局锁；一次一种容器配置，换 HOTHA_MYSQL_IMAGE/HOTHA_MYSQL_ARGS 再跑一轮）：
///   set HOTHA_E2E_DOCKER=1 &amp; set HOTHA_MYSQL_ARGS=--gtid-mode=ON --enforce-gtid-consistency=ON &amp;
///   dotnet test tests/Ha.Tests -f net10.0-windows --filter "FullyQualifiedName~MySqlDockerE2ETests"
///
/// 宿主机不需要装 mysql.exe / mysqldump.exe：Provider 发起的客户端工具调用经 docker exec 用容器内自带的
/// 同版本客户端执行（dump 先落容器内再 docker cp 出来；导入把文件 cp 进去经 stdin 灌入）。数据库操作
/// （探测、CHANGE/START REPLICA、账号回放、状态读取）走真实连接；跨节点传输用进程内文件拷贝模拟，
/// 两个节点的配置目录（种子目录/状态文件）在同一进程内按 HOTHA_CONFIG_DIR 切换。
/// 容器只映射 127.0.0.1，由类夹具持有：本类最后一个用例结束（含失败）即删除；进程被硬杀时由进程退出事件
/// 兜底，再不行下次启动先清掉同名残留。
/// </summary>
[Collection("EnvSensitive")]
public class MySqlDockerE2ETests : MySqlEnvBase, IClassFixture<MySqlDockerPairFixture>
{
    private const string Password = "HotHA-E2E-2026";       // 一次性测试口令，只用于临时容器
    private const string ReplPassword = "HotHA-E2E-Repl-2026";

    public MySqlDockerE2ETests(MySqlDockerPairFixture fixture)
    {
        FakeMySqlWorld.Detach(); // 真连接：不经假实例
        MySqlSyncProvider.LoginProbeOverride = null; // 复制账号也真探测
        _pair = fixture.Pair;
        _bin = MakeBinDir(); // mysqldump.exe / mysql.exe 占位：真实调用经下面的 docker 执行
        InstallDockerTools();
    }

    private readonly DockerMySqlPair _pair;
    private readonly string _bin;

    // ---- 真实连接的小工具 ----

    private static MySqlConnection Open(int port, string user, string password, int timeout = 10)
    {
        var csb = new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = (uint)port, UserID = user, Password = password,
            ConnectionTimeout = (uint)timeout, AllowPublicKeyRetrieval = true, SslMode = MySqlSslMode.Preferred,
        };
        return new MySqlConnection(csb.ConnectionString);
    }

    private static async Task Exec(int port, string sql)
    {
        await using var c = Open(port, "root", Password);
        await c.OpenAsync();
        using var cmd = new MySqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(int port, string sql, string user = "root", string password = Password)
    {
        await using var c = Open(port, user, password);
        await c.OpenAsync();
        using var cmd = new MySqlCommand(sql, c);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }

    /// <summary>把两个实例复位成「互不复制、可写、无业务库、无业务账号」的初始状态。
    /// 上一用例可能让实例停在只读副本状态：先解除只读再停复制/清库，否则 DROP 在 super_read_only 下被拒（1290）。</summary>
    private async Task ResetAsync()
    {
        foreach (var port in new[] { _pair.PortA, _pair.PortB })
        {
            foreach (var s in new[]
            {
                "SET GLOBAL super_read_only=0, read_only=0",
                "STOP REPLICA", "RESET REPLICA ALL", "STOP SLAVE", "RESET SLAVE ALL",
                "RESET BINARY LOGS AND GTIDS", "RESET MASTER",
                "DROP DATABASE IF EXISTS appdb", "DROP USER IF EXISTS 'app'@'%'", "DROP USER IF EXISTS 'repl'@'%'",
            })
            {
                try { await Exec(port, s); }
                catch (MySqlException) { /* 该版本不认识此拼写 / 本就未配置复制 */ }
            }
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan budget, string what)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        Assert.True(await condition(), $"{what}：{budget.TotalSeconds:0}s 内未成立");
    }

    private static async Task<(int Code, string Output)> DockerAsync(IReadOnlyList<string> args, int timeoutSeconds = 300)
    {
        var psi = new ProcessStartInfo("docker")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        ProcessCompat.SetArguments(psi, args);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        var wait = p.WaitForExitAsync();
        if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != wait)
        {
            try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
            return (-1, "docker 命令超时");
        }
        await Task.WhenAll(outTask, errTask);
        return (p.ExitCode, (outTask.Result + errTask.Result).Trim());
    }

    /// <summary>Provider 调起 mysqldump / mysql 时改走容器内客户端。参数里的 --host/--port 是宿主映射地址，
    /// 容器内换成 127.0.0.1:3306；--result-file 与 stdin 文件在宿主与容器之间用 docker cp 搬运。</summary>
    private void InstallDockerTools()
    {
        MySqlTools.RunOverride = async (exe, args, password, stdin, ct) =>
        {
            var port = int.Parse(args.First(x => x.StartsWith("--port=", StringComparison.Ordinal))["--port=".Length..]);
            var user = args.First(x => x.StartsWith("--user=", StringComparison.Ordinal))["--user=".Length..];
            var container = port == _pair.PortA ? DockerMySqlPair.NameA : DockerMySqlPair.NameB;
            var inner = args.Where(x => !x.StartsWith("--host=", StringComparison.Ordinal)
                                     && !x.StartsWith("--port=", StringComparison.Ordinal)
                                     && !x.StartsWith("--result-file=", StringComparison.Ordinal)).ToList();
            var env = new[] { "exec", "-e", "MYSQL_PWD=" + password, container };
            if (Path.GetFileName(exe).StartsWith("mysqldump", StringComparison.Ordinal))
            {
                var outFile = args.First(x => x.StartsWith("--result-file=", StringComparison.Ordinal))["--result-file=".Length..];
                var dump = env.Concat(new[] { "mysqldump", "--host=127.0.0.1", "--port=3306" })
                    .Concat(inner).Concat(new[] { "--result-file=" + DockerMySqlPair.InnerDump }).ToList();
                var (code, output) = await DockerAsync(dump);
                if (code != 0) return (code, output);
                var (cp, cpOut) = await DockerAsync(new[] { "cp", container + ":" + DockerMySqlPair.InnerDump, outFile });
                return cp == 0 ? (0, "") : (cp, cpOut);
            }
            var (cpIn, cpMsg) = await DockerAsync(new[] { "cp", stdin!, container + ":" + DockerMySqlPair.InnerImport });
            if (cpIn != 0) return (cpIn, cpMsg);
            return await DockerAsync(env.Concat(new[]
            {
                "sh", "-c",
                "mysql --host=127.0.0.1 --port=3306 --user=" + user + " --binary-mode --default-character-set=utf8mb4 < " + DockerMySqlPair.InnerImport,
            }).ToList());
        };
    }

    // ---- 两节点拓扑 ----

    private TestNode NodeA() => Node("A", _pair.PortA);
    private TestNode NodeB() => Node("B", _pair.PortB);

    private SyncJobDefinition JobFor(TestNode self, TestNode peer, string id) => new()
    {
        Id = id, Kind = SyncKind.MySql, Name = "mysql-e2e",
        Settings = new Dictionary<string, string>
        {
            [MySqlSettingKeys.Host] = "127.0.0.1", [MySqlSettingKeys.Port] = self.Db.Port.ToString(),
            [MySqlSettingKeys.PeerHost] = "127.0.0.1", [MySqlSettingKeys.PeerPort] = peer.Db.Port.ToString(),
            [MySqlSettingKeys.User] = "repl", [MySqlSettingKeys.Password] = ReplPassword,
            [MySqlSettingKeys.AdminUser] = "root", [MySqlSettingKeys.RootPassword] = Password,
            [MySqlSettingKeys.BinDir] = _bin,
            // 备库实例连源库用的地址：容器内 127.0.0.1 指向自身，必须用对端容器名
            [MySqlSettingKeys.ReplicationSourceHost] = self.Db.Port == _pair.PortA ? DockerMySqlPair.NameB : DockerMySqlPair.NameA,
            [MySqlSettingKeys.ReplicationSourcePort] = "3306",
        },
    };

    private sealed class Topology
    {
        public TestNode A = null!;
        public TestNode B = null!;
        public string JobId = "";
        public SyncJobDefinition JobA = null!;
        public SyncJobDefinition JobB = null!;
        public MySqlSyncProvider ProvA = null!;
        public MySqlSyncProvider ProvB = null!;
        public FakeTransfer TransferAToB = null!; // A 推给 B：落在 B 的种子目录
        public FakeTransfer TransferBToA = null!; // 方向翻转后 B 推给 A：落在 A 的种子目录

        public async Task AsA(Func<Task> action) => await As(A, action);
        public async Task AsB(Func<Task> action) => await As(B, action);

        /// <summary>A 以指定角色启动一次（启动后立刻停掉监视循环，用例手动驱动每一步）。</summary>
        public async Task StartA(NodeRole role)
        {
            await ProvA.StartAsync(JobA, role, CancellationToken.None);
            await ProvA.StopAsync(JobA);
        }

        public async Task StartB(NodeRole role)
        {
            await ProvB.StartAsync(JobB, role, CancellationToken.None);
            await ProvB.StopAsync(JobB);
        }
    }

    /// <summary>A 主 B 备：A 导出推送，B 导入并挂载（真实 mysqldump / mysql / CHANGE / START REPLICA）。
    /// 业务数据、应用账号、DEFINER 视图在种子之前就存在于 A。</summary>
    private async Task<Topology> SeedAsync()
    {
        await ResetAsync();
        await Exec(_pair.PortA, "CREATE DATABASE appdb; CREATE TABLE appdb.t(id INT AUTO_INCREMENT PRIMARY KEY, v VARCHAR(50));"
            + "INSERT INTO appdb.t(v) VALUES('seed-1'),('seed-2');"
            + "CREATE USER 'app'@'%' IDENTIFIED BY 'App-E2E-1'; GRANT SELECT ON appdb.* TO 'app'@'%';"
            + "CREATE DEFINER='app'@'%' SQL SECURITY DEFINER VIEW appdb.v_t AS SELECT * FROM appdb.t;");
        var id = "e2e" + Guid.NewGuid().ToString("N")[..8];
        var a = NodeA();
        var b = NodeB();
        var t = new Topology
        {
            A = a, B = b, JobId = id,
            JobA = JobFor(a, b, id), JobB = JobFor(b, a, id),
            ProvA = new MySqlSyncProvider(), ProvB = new MySqlSyncProvider(),
            TransferAToB = new FakeTransfer(b.ConfigDir), TransferBToA = new FakeTransfer(a.ConfigDir),
        };
        await t.AsA(async () =>
        {
            SyncRuntime.Configure(t.TransferAToB, "127.0.0.1", "A");
            await t.StartA(NodeRole.Primary); // 主角色启动（记 GTID 基线）
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        var aState = await Describe(_pair.PortA);
        await t.AsB(async () =>
        {
            SyncRuntime.Configure(t.TransferBToA, "127.0.0.1", "B");
            await t.StartB(NodeRole.Standby); // 备角色启动：发现种子 → 导入 → 挂载
            var st = t.ProvB.GetStatus(t.JobId);
            Assert.True(t.ProvB.ReplicaReady(t.JobB) is null,
                $"备侧未就绪：State={st.State} Lag={st.Lag} LastError={st.LastError}\nB: {await Describe(_pair.PortB)}\nA: {aState}");
        });
        return t;
    }

    /// <summary>排障用现场：实例上的全部账号、复制账号能否登录、副本线程状态。</summary>
    private async Task<string> Describe(int port)
    {
        string accounts;
        try { accounts = await Scalar(port, "SELECT IFNULL(GROUP_CONCAT(CONCAT('[',user,'@',host,':',plugin,':',IFNULL(HEX(LEFT(authentication_string,6)),'NULL'),']') SEPARATOR ' '),'(无)') FROM mysql.user"); }
        catch (MySqlException ex) { accounts = "读 mysql.user 失败: " + ex.Message; }
        string login;
        try { login = "repl 登录=" + await Scalar(port, "SELECT 1", "repl", ReplPassword); }
        catch (MySqlException ex) { login = "repl 登录失败: " + ex.Message; }
        string replica;
        try
        {
            await using var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", port, "root", Password, CancellationToken.None);
            var rs = await admin.GetReplicaStatusAsync(CancellationToken.None);
            replica = rs is null ? "未配置复制" : $"{SqlText.DescribeLag(rs)} [IO={rs.Value.IoRunning} SQL={rs.Value.SqlRunning} errno={rs.Value.IoErrno}] {rs.Value.LastError}";
        }
        catch (Exception ex) { replica = "读副本状态失败: " + ex.Message; }
        return $"[{port}] 账号: {accounts}; {login}; {replica}";
    }

    private async Task<string> Rows(int port) => await Scalar(port, "SELECT IFNULL(GROUP_CONCAT(v ORDER BY id),'-') FROM appdb.t");

    // ---- 用例 ----

    [MySqlE2EFact]
    public async Task Seed_DataApplicationAccountAndDefinerView_ArriveOnStandby_AndLiveWritesFlow()
    {
        var t = await SeedAsync();
        Assert.Equal("seed-1,seed-2", await Rows(_pair.PortB));
        // 接管后应用账号能登录备库、DEFINER 视图可用（种子只导业务库时这里会是 1045 / 1449）
        Assert.Equal("2", await Scalar(_pair.PortB, "SELECT COUNT(*) FROM appdb.v_t", "app", "App-E2E-1"));
        // 复制线程都在跑且无错误：复制账号用的是服务器默认认证插件（8.0 即 caching_sha2_password，
        // 非加密连接的握手必须带公钥选项，否则 IO 线程 2061）
        await using (var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", _pair.PortB, "root", Password, CancellationToken.None))
        {
            var rs = await admin.GetReplicaStatusAsync(CancellationToken.None);
            Assert.NotNull(rs);
            Assert.True(rs.Value.IsHealthy, SqlText.DescribeLag(rs));
            Assert.Equal(await Scalar(_pair.PortA, "SELECT @@server_uuid"), rs.Value.SourceUuid);
        }
        Assert.Equal("1", await Scalar(_pair.PortB, "SELECT @@GLOBAL.super_read_only")); // 备机已收敛为只读

        await Exec(_pair.PortA, "INSERT INTO appdb.t(v) VALUES('live-1')");
        await WaitUntilAsync(async () => await Rows(_pair.PortB) == "seed-1,seed-2,live-1", TimeSpan.FromSeconds(30), "实时写入传播");
    }

    [MySqlE2EFact(MySqlE2EFactAttribute.Gtid.Off)]
    public async Task NonGtidFailover_OldPrimaryIsReseeded_NotAttachedAtNewPrimaryCurrentPosition()
    {
        var t = await SeedAsync();
        await t.AsB(async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        await Exec(_pair.PortB, "INSERT INTO appdb.t(v) VALUES('failover-1'),('failover-2'),('failover-3')");

        // 旧主回归降级：位点模式没有种子坐标，不得挂载；进入等待全量重种子
        string? demoteErr = null;
        await t.AsA(async () => demoteErr = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Null(demoteErr);
        await using (var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", _pair.PortA, "root", Password, CancellationToken.None))
            Assert.Null(await admin.GetReplicaStatusAsync(CancellationToken.None)); // 没有挂载——更不会是「新主当前位点」
        Assert.Equal("1", await Scalar(_pair.PortA, "SELECT @@GLOBAL.super_read_only"));
        await t.AsA(async () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
            Assert.NotEqual("CaughtUp", t.ProvA.GetStatus(t.JobId).State);
            Assert.Contains("全量种子", t.ProvA.GetStatus(t.JobId).Lag);
        });

        // 新主 reconcile：对端无副本 → 重种子
        await t.AsB(async () =>
        {
            SyncRuntime.Configure(t.TransferBToA, "127.0.0.1", "B");
            Assert.False(await t.ProvB.PeerHasReplicaAsync(t.JobB, CancellationToken.None));
            Assert.Null(await t.ProvB.InitialSyncAsync(t.JobB, NodeRole.Primary, CancellationToken.None));
        });
        await t.AsA(() => t.StartA(NodeRole.Standby));

        // 接管窗口的三笔在旧主上补齐了（旧行为：取当前位点直连，这三笔永久缺失却显示已追平）
        Assert.Equal("seed-1,seed-2,failover-1,failover-2,failover-3", await Rows(_pair.PortA));
        Assert.Equal(await Rows(_pair.PortB), await Rows(_pair.PortA));
        await Exec(_pair.PortB, "INSERT INTO appdb.t(v) VALUES('after-reseed-1')");
        await WaitUntilAsync(async () => (await Rows(_pair.PortA)).EndsWith("after-reseed-1"), TimeSpan.FromSeconds(30), "重种子后复制继续");
    }

    [MySqlE2EFact(MySqlE2EFactAttribute.Gtid.On)]
    public async Task GtidWindowWritesOnOldPrimary_AreDetectedAsDivergence_AndClearedOnlyByForcedResync()
    {
        var t = await SeedAsync();
        await t.AsB(async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        // 倒换窗口：对端已升主，本机仍可写的几百毫秒里写入了一笔
        await Exec(_pair.PortA, "INSERT INTO appdb.t(v) VALUES('window-1')");

        string? demoteErr = null;
        await t.AsA(async () => demoteErr = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.NotNull(demoteErr);
        Assert.Contains("数据分叉", demoteErr);
        await t.AsA(async () =>
        {
            Assert.Equal("Error", t.ProvA.GetStatus(t.JobId).State);
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
            Assert.False(NodeStateStore.GetInitialSyncDone(t.JobId));
            Assert.True(File.Exists(Path.Combine(t.A.SeedDir, $"hold-{t.JobId}.pending")));
        });
        Assert.Equal("1", await Scalar(_pair.PortA, "SELECT @@GLOBAL.super_read_only"));
        await using (var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", _pair.PortA, "root", Password, CancellationToken.None))
            Assert.Null(await admin.GetReplicaStatusAsync(CancellationToken.None)); // 没有静默挂载
        Assert.Contains(Events(), e => e.Level == "ERROR" && e.Message.Contains("数据分叉"));

        // 新主 reconcile：对端有待裁决标记 → 不自动重种子
        await t.AsB(async () =>
        {
            SyncRuntime.Configure(t.TransferBToA, "127.0.0.1", "B");
            Assert.True(await t.ProvB.PeerHasReplicaAsync(t.JobB, CancellationToken.None));
        });
        Assert.Contains("window-1", await Rows(_pair.PortA)); // 裁决前：本机独有写入原地保留，没有被自动覆盖

        // 人工裁决「放弃本机这部分写入」：在新主执行完全镜像（引擎把落盘标记置回 false 后 reconcile）
        await t.AsB(async () =>
        {
            NodeStateStore.SetInitialSyncDone(t.JobId, false);
            Assert.Null(await t.ProvB.InitialSyncAsync(t.JobB, NodeRole.Primary, CancellationToken.None));
        });
        await using (var admin = await MySqlAdminClient.OpenAsync("127.0.0.1", _pair.PortA, "root", Password, CancellationToken.None))
            Assert.Null(await admin.GetReplicaStatusAsync(CancellationToken.None)); // 强制路径先停掉并清除旧主复制
        await t.AsA(() => t.StartA(NodeRole.Standby));
        await t.AsA(async () =>
        {
            var st = t.ProvA.GetStatus(t.JobId);
            var files = Directory.Exists(t.A.SeedDir) ? string.Join(",", Directory.GetFiles(t.A.SeedDir).Select(Path.GetFileName)) : "(种子目录不存在)";
            Assert.True(t.ProvA.ReplicaReady(t.JobA) is null,
                $"强制重做后旧主未就绪：State={st.State} Lag={st.Lag} LastError={st.LastError}\n种子目录: {files}\nA: {await Describe(_pair.PortA)}\nB: {await Describe(_pair.PortB)}");
            Assert.False(File.Exists(Path.Combine(t.A.SeedDir, $"hold-{t.JobId}.pending")));
        });
        Assert.Equal(await Rows(_pair.PortB), await Rows(_pair.PortA));
        Assert.DoesNotContain("window-1", await Rows(_pair.PortA)); // 裁决为放弃：本机独有写入被新主全量覆盖
    }

    [MySqlE2EFact(MySqlE2EFactAttribute.Gtid.On)]
    public async Task GtidSwitchover_WithoutWindowWrites_OldPrimaryReattachesCleanly()
    {
        var t = await SeedAsync();
        await t.AsB(async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        string? demoteErr = null;
        await t.AsA(async () =>
        {
            demoteErr = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1");
            Assert.Null(t.ProvA.ReplicaReady(t.JobA));
        });
        Assert.Null(demoteErr);
        await Exec(_pair.PortB, "INSERT INTO appdb.t(v) VALUES('new-primary-1')");
        await WaitUntilAsync(async () => (await Rows(_pair.PortA)).EndsWith("new-primary-1"), TimeSpan.FromSeconds(30), "降级重挂后复制继续");
        Assert.Equal(await Rows(_pair.PortB), await Rows(_pair.PortA));
    }
}

/// <summary>
/// 测试类夹具：本类全部用例共用一对临时 MySQL 容器（只映射 127.0.0.1）。生命周期交给 xUnit——本类最后一个
/// 用例结束后 DisposeAsync 一定被执行（用例失败、断言异常也算正常结束），容器在那里删除。进程被硬杀时
/// 由进程退出事件兜底（同步实现），再不行下一次启动先清掉同名残留。
/// </summary>
public sealed class MySqlDockerPairFixture : IAsyncLifetime
{
    public DockerMySqlPair Pair { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Pair = DockerMySqlPair.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await DockerMySqlPair.RemoveAsync();
}

/// <summary>一对临时 MySQL 容器（只映射 127.0.0.1），由夹具持有、用完删除。</summary>
public sealed class DockerMySqlPair
{
    public const string NameA = "hotha-mysql-e2e-a";
    public const string NameB = "hotha-mysql-e2e-b";
    public const string Network = "hotha-mysql-e2e";
    public const string InnerDump = "/tmp/hotha-seed.sql";
    public const string InnerImport = "/tmp/hotha-import.sql";

    public int PortA { get; }
    public int PortB { get; }

    private DockerMySqlPair(int portA, int portB)
    {
        PortA = portA;
        PortB = portB;
        // 进程退出兜底：退出路径上线程池续体未必还能跑，只能用同步实现
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveSync();
    }

    /// <summary>启动一对新容器（先清掉上次异常退出留下的同名容器）并等到两端都能连上。</summary>
    public static DockerMySqlPair Start()
    {
        var ports = (Environment.GetEnvironmentVariable("HOTHA_MYSQL_PORTS") ?? "43306,43307").Split(',');
        var pair = new DockerMySqlPair(int.Parse(ports[0]), int.Parse(ports[1]));
        pair.StartContainers();
        return pair;
    }

    private static string Image => Environment.GetEnvironmentVariable("HOTHA_MYSQL_IMAGE") ?? "mysql:8.0";

    private static string[] ExtraArgs => (Environment.GetEnvironmentVariable("HOTHA_MYSQL_ARGS") ?? "")
        .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(x => x.Length > 0).ToArray();

    private static readonly string[] RmContainers = { "rm", "-f", NameA, NameB };
    private static readonly string[] RmNetwork = { "network", "rm", Network };

    /// <summary>删除两个容器与私有网络（异步版，夹具释放时用）。删不掉不抛：下次启动还会再清。</summary>
    public static async Task RemoveAsync()
    {
        await DockerAsync(RmContainers, 120);
        await DockerAsync(RmNetwork, 60);
    }

    /// <summary>同步删除（进程退出事件用）。</summary>
    private static void RemoveSync()
    {
        DockerSync(RmContainers, 120_000);
        DockerSync(RmNetwork, 60_000);
    }

    private void StartContainers()
    {
        RemoveSync(); // 上次异常退出留下的同名容器
        DockerSync(new[] { "network", "create", Network }, 60_000);
        foreach (var (name, port, sid) in new[] { (NameA, PortA, 43061), (NameB, PortB, 43062) })
        {
            var args = new List<string>
            {
                "run", "-d", "--name", name, "--network", Network, "-e", "MYSQL_ROOT_PASSWORD=HotHA-E2E-2026",
                "-p", $"127.0.0.1:{port}:3306", Image, $"--server-id={sid}", "--log-bin=binlog",
            };
            args.AddRange(ExtraArgs);
            var (code, output) = DockerSync(args, 300_000);
            if (code != 0) throw new InvalidOperationException("docker run 失败: " + output);
        }
        // 就绪：临时实例首次初始化要十几秒
        foreach (var port in new[] { PortA, PortB })
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
            while (true)
            {
                try
                {
                    using var c = new MySqlConnection(new MySqlConnectionStringBuilder
                    {
                        Server = "127.0.0.1", Port = (uint)port, UserID = "root", Password = "HotHA-E2E-2026",
                        ConnectionTimeout = 5, AllowPublicKeyRetrieval = true,
                    }.ConnectionString);
                    c.Open();
                    break;
                }
                catch (MySqlException)
                {
                    if (DateTime.UtcNow > deadline) throw new TimeoutException($"容器端口 {port} 的 MySQL 未在时限内就绪");
                    Thread.Sleep(2000);
                }
            }
        }
    }

    private static ProcessStartInfo DockerStartInfo(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        ProcessCompat.SetArguments(psi, args);
        return psi;
    }

    /// <summary>同步执行 docker 命令：输出用异步读避免管道塞死，等待退出用带超时的同步调用。</summary>
    private static (int Code, string Output) DockerSync(IReadOnlyList<string> args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(DockerStartInfo(args))!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
                return (-1, "docker 命令超时");
            }
            return (p.ExitCode, (outTask.Result + errTask.Result).Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, $"docker 命令未能执行: {ex.Message}");
        }
    }

    private static async Task<(int Code, string Output)> DockerAsync(IReadOnlyList<string> args, int timeoutSeconds)
    {
        try
        {
            using var p = Process.Start(DockerStartInfo(args))!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            var wait = p.WaitForExitAsync();
            if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != wait)
            {
                try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
                return (-1, "docker 命令超时");
            }
            return (p.ExitCode, (outTask.Result + errTask.Result).Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, $"docker 命令未能执行: {ex.Message}");
        }
    }
}
