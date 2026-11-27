using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>opt-in 开关：HOTHA_E2E_MSSQL=1 才运行；默认全部跳过（不运行也不失败）。</summary>
public sealed class SqlServerE2EFactAttribute : FactAttribute
{
    public SqlServerE2EFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("HOTHA_E2E_MSSQL") != "1")
            Skip = "opt-in 集成测试：设 HOTHA_E2E_MSSQL=1 且可达 SQL Server 实例才运行";
    }
}

/// <summary>一个场景的执行结果（控制台 harness 与 xunit 共用）。</summary>
public sealed record ScenarioResult(string Name, bool Ok, string Details);

/// <summary>
/// 真实 SQL Server 引擎上的端到端场景（产品代码原样执行，只有跨节点传输换成同一台机器上的目录映射）。
/// 两个「节点」= 两个实例：主实例的数据源 HOTHA_MSSQL_PRIMARY、备实例 HOTHA_MSSQL_STANDBY
/// （备实例版本不得低于主实例；相同时只跑不依赖两个实例的场景）。SQL 认证可选：HOTHA_MSSQL_USER / HOTHA_MSSQL_PASSWORD，
/// 缺省 Windows 集成认证。备份根目录 HOTHA_MSSQL_BACKUP_ROOT（须对本进程与两个实例的服务账户都可写）。
/// 两个节点用同一个任务 Id（与生产一致：任务定义两节点共享），各自有独立的 Provider 实例。
/// 口令类内容只在内存里生成与使用，不进任何输出。进度步骤写到标准错误（Step），供卡住时定位。
/// 同一份场景代码既由本文件的 opt-in 用例调用，也由 VM 里运行的控制台 harness 调用。
/// </summary>
public static class SqlServerRealEngineScenarios
{
    private static string _step = "start";

    /// <summary>最近一步的说明（卡住时由 harness 的看门狗报出来）。</summary>
    public static string CurrentStep => _step;

    private static void Step(string text)
    {
        _step = text;
        Console.Error.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " step: " + text);
    }

    private static string Env(string name, string fallback) =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)) ? fallback : Environment.GetEnvironmentVariable(name)!.Trim();

    public static string PrimaryDs => Env("HOTHA_MSSQL_PRIMARY", ".");
    public static string StandbyDs => Env("HOTHA_MSSQL_STANDBY", PrimaryDs);
    /// <summary>对端数据源的显式写法（含反斜杠或逗号即原样使用）。本机是命名实例、对端是默认实例时须写「主机,端口」。</summary>
    private static string PeerOfPrimary => Env("HOTHA_MSSQL_PRIMARY_PEER", StandbyDs);
    private static string PeerOfStandby => Env("HOTHA_MSSQL_STANDBY_PEER", PrimaryDs);
    public static bool TwoInstances => !string.Equals(PrimaryDs.Trim(), StandbyDs.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string BackupRoot => Env("HOTHA_MSSQL_BACKUP_ROOT", Path.Combine(Path.GetTempPath(), "hotha-mssql-e2e"));
    private static string User => Env("HOTHA_MSSQL_USER", "");
    private static string Password => Env("HOTHA_MSSQL_PASSWORD", "");

    private static string Cs(string dataSource, int timeout = 15) =>
        ConnString.Build(dataSource, Password.Length > 0 ? Password : null, timeout, User.Length > 0 ? User : null);

    private static Task<int> Exec(string ds, string sql) => Sql.ExecAsync("e2e", Cs(ds), sql, CancellationToken.None);
    private static Task<string> Scalar(string ds, string sql) => Sql.ScalarAsync("e2e", Cs(ds), sql, CancellationToken.None);

    /// <summary>全部场景；任一场景内部异常都转成失败结果，不中断其余场景。</summary>
    public static async Task<List<ScenarioResult>> RunAllAsync()
    {
        var results = new List<ScenarioResult>();
        foreach (var (name, scenario) in new (string, Func<Task<ScenarioResult>>)[]
        {
            ("connection_probes", RunConnectionProbesAsync),
            ("seed_and_ship_striped", () => RunSeedAndShipAsync()),
            ("planned_switchover_drain", RunSwitchoverAsync),
            ("login_sync_changes", RunLoginSyncAsync),
        })
        {
            Step("scenario " + name);
            try { results.Add(await scenario().ConfigureAwait(false)); }
            catch (Exception ex) { results.Add(new ScenarioResult(name, false, "EXCEPTION(步骤 " + _step + ") " + ex.GetType().Name + ": " + First(ex.Message, 400))); }
        }
        Step("all scenarios finished");
        return results;
    }

    private static string First(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ---------- 环境 ----------

    private sealed class World : IDisposable
    {
        public const string JobId = "job-e2e";
        public readonly string Root = Path.Combine(BackupRoot, "run-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly string Database = "hotha_e2e_" + Guid.NewGuid().ToString("N")[..8];
        public readonly string OldCfg = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        public readonly FakePeerTransfer Transfer = new();
        public readonly SqlServerSyncProvider Pa = new();
        public readonly SqlServerSyncProvider Pb = new();
        public readonly FakeSqlNode A;
        public readonly FakeSqlNode B;
        private readonly bool _syncLogins;

        public World(bool syncLogins)
        {
            Directory.CreateDirectory(Root);
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", Path.Combine(Root, "cfg"));
            A = Make("A", PrimaryDs, PeerOfStandby);
            B = Make("B", StandbyDs, PeerOfPrimary);
            // 两端的对端数据源必须真的指向另一个实例：解析回本机就是「对自己的生产库做自还原」（DBS-22 的场景）。
            // 按字符串比不出来（"." 与 "127.0.0.1,1433" 是同一个实例），用引擎自报的实例身份比对
            foreach (var node in new[] { A, B })
            {
                var self = IdentityOf(node.Instance);
                var peer = IdentityOf(ConnString.PeerDataSource(node.PeerHost, node.Instance));
                if (string.Equals(self, peer, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("节点 " + node.Name + " 的对端数据源「" + ConnString.PeerDataSource(node.PeerHost, node.Instance)
                        + "」解析回本机实例（" + self + "）：请用 HOTHA_MSSQL_*_PEER 指定另一个实例");
            }
            Transfer.Map(A.BackupDir, B.BackupDir);
            Transfer.Map(B.BackupDir, A.BackupDir);
            SyncRuntime.Configure(Transfer, null, Environment.MachineName);
            SqlServerSyncProvider.AllowSelfPeer = true; // 两个实例都在本机
            _syncLogins = syncLogins;
        }

        private FakeSqlNode Make(string name, string instance, string peerHost) =>
            new(name, instance, peerHost, Path.Combine(Root, name, "sqlbk"), null!, Path.Combine(Root, "cfg"));

        public SyncJobDefinition Job(FakeSqlNode node) => node.Job(Database, j =>
        {
            j.Id = JobId;
            j.Name = "e2e-" + Database;
            j.Settings[SettingsKeys.Instance] = node.Instance;
            j.Settings[SettingsKeys.PeerHost] = node.PeerHost;
            if (User.Length > 0) j.Settings[SettingsKeys.SaPassword] = Password;
            j.Settings[SettingsKeys.SyncLogins] = _syncLogins ? "true" : "false";
            j.Settings[SettingsKeys.LogBackupIntervalSec] = "1";
            j.Settings[SettingsKeys.StripeCount] = "3";
            j.Settings[SettingsKeys.LoginSyncIntervalSec] = "1";
        });

        public void Dispose()
        {
            Step("world dispose: stop loops");
            try { Pa.StopAsync(Job(A)).GetAwaiter().GetResult(); } catch (Exception ex) { Step("stop A: " + First(ex.Message, 120)); }
            try { Pb.StopAsync(Job(B)).GetAwaiter().GetResult(); } catch (Exception ex) { Step("stop B: " + First(ex.Message, 120)); }
            SyncRuntime.Configure(null, null, null);
            foreach (var ds in new[] { PrimaryDs, StandbyDs }.Distinct())
            {
                Step("world dispose: drop db on " + ds);
                TryDropDatabase(ds, Database);
                TryDropLogin(ds, "hotha_e2e_login");
            }
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", OldCfg);
            SqlServerSyncProvider.AllowSelfPeer = false;
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    /// <summary>实例自报的身份（ServerName|InstanceName），用于确认对端数据源不是本机。</summary>
    private static string IdentityOf(string ds)
    {
        try { return Scalar(ds, "SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(128)) + '|' + ISNULL(CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128)), '-')").GetAwaiter().GetResult().Trim(); }
        catch (Exception ex) { return "unreachable:" + First(ex.Message, 60); }
    }

    private static void TryDropDatabase(string ds, string database)
    {
        try
        {
            Exec(ds, $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; "
                + $"IF EXISTS (SELECT 1 FROM sys.databases WHERE name = N'{database}' AND state_desc <> 'ONLINE') RESTORE DATABASE [{database}] WITH RECOVERY; "
                + $"ALTER DATABASE [{database}] SET READ_WRITE; DROP DATABASE [{database}]; END").GetAwaiter().GetResult();
        }
        catch (Exception ex) { Step("drop db on " + ds + ": " + First(ex.Message, 200)); }
    }

    private static void TryDropLogin(string ds, string login)
    {
        try { Exec(ds, $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]").GetAwaiter().GetResult(); }
        catch { }
    }

    /// <summary>在主实例上建测试库（完整恢复模式）并建表。</summary>
    private static async Task PrepareAsync(World world, int rows)
    {
        var db = world.Database;
        await Exec(PrimaryDs, $"CREATE DATABASE [{db}]").ConfigureAwait(false);
        await Exec(PrimaryDs, $"ALTER DATABASE [{db}] SET RECOVERY FULL").ConfigureAwait(false);
        await Exec(PrimaryDs, $"CREATE TABLE [{db}].dbo.t (id int IDENTITY PRIMARY KEY, v nvarchar(200) DEFAULT REPLICATE('x',200), ts datetime2 DEFAULT sysdatetime())").ConfigureAwait(false);
        await InsertAsync(world, rows).ConfigureAwait(false);
    }

    private static Task<int> InsertAsync(World world, int rows) =>
        Exec(PrimaryDs, string.Join(" ", Enumerable.Range(0, Math.Max(1, rows)).Select(_ => $"INSERT INTO [{world.Database}].dbo.t DEFAULT VALUES;")));

    private static Task<string> CountAsync(string ds, string database) =>
        Scalar(ds, $"SELECT CAST(COUNT(*) AS nvarchar(20)) FROM [{database}].dbo.t");

    private static Task<string> StateAsync(string ds, string database) =>
        Scalar(ds, $"SELECT state_desc FROM sys.databases WHERE name = N'{database}'");

    private static async Task<bool> WaitCaughtUpAsync(World world)
    {
        // 「追平」必须看到实据：备侧至少真正应用过一个日志备份（应用游标标记落盘），且状态为已追平
        var marker = Path.Combine(BackupLayout.TaskDir(world.B.BackupDir, world.Database, World.JobId), BackupLayout.AppliedMarkerFileName);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var status = world.Pb.GetStatus(World.JobId);
            if (status.State == "CaughtUp" && File.Exists(marker)) return true;
            await Task.Delay(1000).ConfigureAwait(false);
        }
        var last = world.Pb.GetStatus(World.JobId);
        Step("standby did not catch up: " + last.State + " / " + last.Lag + " / " + last.LastError);
        return false;
    }

    // ---------- 场景 ----------

    /// <summary>连接加密选项的真实行为（SEC-04 证据）：各加密选项下连接是否成功、会话是否加密。</summary>
    public static async Task<ScenarioResult> RunConnectionProbesAsync()
    {
        var sb = new System.Text.StringBuilder();
        var ok = true;
        foreach (var ds in new[] { PrimaryDs, StandbyDs }.Distinct())
        {
            string version;
            try { version = await Scalar(ds, "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) + ' ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(60))").ConfigureAwait(false); }
            catch (Exception ex) { ok = false; sb.Append(ds).Append(" 连接失败: ").Append(First(ex.Message, 200)).Append("; "); continue; }
            sb.Append('[').Append(ds).Append(' ').Append(version).Append("] ");
            foreach (var (label, encrypt, trust) in new[] { ("Optional", "Optional", true), ("Mandatory", "Mandatory", true), ("Mandatory+校验证书", "Mandatory", false) })
            {
                Step("probe " + ds + " " + label);
                try
                {
                    var cs = ConnString.Build(ds, Password.Length > 0 ? Password : null, 10, User.Length > 0 ? User : null, encrypt, trust);
                    var option = await Sql.ScalarAsync("e2e", cs,
                        "SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID", CancellationToken.None).ConfigureAwait(false);
                    sb.Append(label).Append("=成功(会话加密:").Append(option).Append(") ");
                }
                catch (SqlServerError ex)
                {
                    sb.Append(label).Append("=失败(错误 ").Append(ex.SqlErrorNumber).Append(": ").Append(First(ex.Message, 160)).Append(") ");
                }
            }
            sb.Append("; ");
        }
        return new ScenarioResult("connection_probes", ok, sb.ToString());
    }

    /// <summary>条带种子（3 分片，跨版本：主实例版本 ≤ 备实例）→ 日志备份 → 推送 → 备实例还原 → 接管比对行数。</summary>
    public static async Task<ScenarioResult> RunSeedAndShipAsync()
    {
        if (!TwoInstances) return new ScenarioResult("seed_and_ship_striped", true, "只有一个实例：跳过（日志传送需要两个实例）");
        var world = new World(syncLogins: false);
        try
        {
            var jobA = world.Job(world.A);
            Step("prepare source database");
            await PrepareAsync(world, rows: 10).ConfigureAwait(false);
            Step("validate");
            var validation = world.Pa.ValidateSettings(jobA, onPrimary: true);
            if (validation is not null) return new ScenarioResult("seed_and_ship_striped", false, "校验失败: " + validation);
            Step("initial sync (3 stripes)");
            var seedError = await world.Pa.InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            if (seedError is not null) return new ScenarioResult("seed_and_ship_striped", false, "种子失败: " + seedError);
            var standbyState = await StateAsync(StandbyDs, world.Database).ConfigureAwait(false);
            var lines = new List<string> { "种子完成(3 分片)，备库状态=" + standbyState };

            Step("write 200 rows and start loops");
            await InsertAsync(world, 200).ConfigureAwait(false);
            await world.Pa.StartAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            await world.Pb.StartAsync(world.Job(world.B), NodeRole.Standby, CancellationToken.None).ConfigureAwait(false);
            Step("wait for catch-up");
            var caughtUp = await WaitCaughtUpAsync(world).ConfigureAwait(false);
            var primaryCount = await CountAsync(PrimaryDs, world.Database).ConfigureAwait(false);
            Step("stop loops and promote the standby");
            await world.Pa.StopAsync(jobA).ConfigureAwait(false);
            await world.Pb.StopAsync(world.Job(world.B)).ConfigureAwait(false);
            var promote = await world.Pb.PromoteAsync(world.Job(world.B)).ConfigureAwait(false);
            if (promote is not null) return new ScenarioResult("seed_and_ship_striped", false, "备库升主失败: " + promote + "；" + string.Join(" ", lines));
            var standbyCount = await CountAsync(StandbyDs, world.Database).ConfigureAwait(false);
            lines.Add($"日志追平={caughtUp}；接管后行数：主 {primaryCount} / 备 {standbyCount}");
            return new ScenarioResult("seed_and_ship_striped", standbyState == "RESTORING" && caughtUp && primaryCount == standbyCount, string.Join("；", lines));
        }
        finally { world.Dispose(); }
    }

    /// <summary>
    /// 计划内切换的 Provider 一侧：冻结（库只读、写入被拒）→ 排空（尾日志送达并被对端应用）→ 对端升主 → 两边行数一致 →
    /// 解除冻结（本机尾日志应用回去，恢复可写）。
    /// </summary>
    public static async Task<ScenarioResult> RunSwitchoverAsync()
    {
        if (!TwoInstances) return new ScenarioResult("planned_switchover_drain", true, "只有一个实例：跳过");
        var world = new World(syncLogins: false);
        try
        {
            var jobA = world.Job(world.A);
            await PrepareAsync(world, rows: 10).ConfigureAwait(false);
            Step("switchover: seed");
            var seedError = await world.Pa.InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            if (seedError is not null) return new ScenarioResult("planned_switchover_drain", false, "种子失败: " + seedError);
            await world.Pa.StartAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            await world.Pb.StartAsync(world.Job(world.B), NodeRole.Standby, CancellationToken.None).ConfigureAwait(false);
            if (!await WaitCaughtUpAsync(world).ConfigureAwait(false)) return new ScenarioResult("planned_switchover_drain", false, "备库没有追平");

            await InsertAsync(world, 50).ConfigureAwait(false); // 尚未备份的写入：只能靠尾日志带过去
            var before = await CountAsync(PrimaryDs, world.Database).ConfigureAwait(false);
            var lines = new List<string>();
            Step("switchover: freeze");
            var freeze = await world.Pa.FreezeWritesAsync(jobA, CancellationToken.None).ConfigureAwait(false);
            if (freeze is not null) return new ScenarioResult("planned_switchover_drain", false, "冻结失败: " + freeze);
            try
            {
                await Exec(PrimaryDs, $"INSERT INTO [{world.Database}].dbo.t DEFAULT VALUES").ConfigureAwait(false);
                return new ScenarioResult("planned_switchover_drain", false, "冻结后写入竟成功");
            }
            catch (SqlServerError ex) { lines.Add("冻结后写入被拒(错误 " + ex.SqlErrorNumber + ")"); }

            Step("switchover: drain");
            var watch = Stopwatch.StartNew();
            var drain = await world.Pa.DrainToPeerAsync(jobA, TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
            if (drain is not null) return new ScenarioResult("planned_switchover_drain", false, "排空失败: " + drain);
            lines.Add($"排空完成 {watch.Elapsed.TotalSeconds:0.0}s");
            Step("switchover: promote the standby");
            await world.Pb.StopAsync(world.Job(world.B)).ConfigureAwait(false);
            var promote = await world.Pb.PromoteAsync(world.Job(world.B)).ConfigureAwait(false);
            if (promote is not null) return new ScenarioResult("planned_switchover_drain", false, "对端升主失败: " + promote);
            var after = await CountAsync(StandbyDs, world.Database).ConfigureAwait(false);
            lines.Add($"行数：切换点前主 {before} / 新主 {after}");
            Step("switchover: unfreeze (rollback path)");
            var unfreeze = await world.Pa.UnfreezeWritesAsync(jobA, CancellationToken.None).ConfigureAwait(false);
            if (unfreeze is not null) return new ScenarioResult("planned_switchover_drain", false, "解除冻结失败: " + unfreeze);
            var localState = await StateAsync(PrimaryDs, world.Database).ConfigureAwait(false);
            await InsertAsync(world, 1).ConfigureAwait(false);
            lines.Add("解除冻结后本机库 " + localState + "，可写");
            await world.Pa.StopAsync(jobA).ConfigureAwait(false);
            return new ScenarioResult("planned_switchover_drain", before == after, string.Join("；", lines));
        }
        finally { world.Dispose(); }
    }

    /// <summary>登录名同步：新建 → 改密 → 禁用，逐项用新/旧口令连备实例验证。</summary>
    public static async Task<ScenarioResult> RunLoginSyncAsync()
    {
        if (!TwoInstances) return new ScenarioResult("login_sync_changes", true, "只有一个实例：跳过（需要两个实例验证对端口令变更）");
        var world = new World(syncLogins: true);
        var login = "hotha_e2e_login";
        var password1 = "P1" + Guid.NewGuid().ToString("N") + "!a";
        var password2 = "P2" + Guid.NewGuid().ToString("N") + "!b";
        try
        {
            var jobA = world.Job(world.A);
            await PrepareAsync(world, rows: 1).ConfigureAwait(false);
            await Exec(PrimaryDs, $"CREATE LOGIN [{login}] WITH PASSWORD = N'{password1}', CHECK_POLICY = OFF").ConfigureAwait(false);
            Step("login sync: seed (creates the login on the peer)");
            var seedError = await world.Pa.InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            if (seedError is not null) return new ScenarioResult("login_sync_changes", false, "种子失败: " + seedError);
            var lines = new List<string>();
            string Check(string password)
            {
                try
                {
                    Sql.ScalarAsync("e2e", ConnString.Build(StandbyDs, password, 10, login), "SELECT SUSER_SNAME()", CancellationToken.None).GetAwaiter().GetResult();
                    return "成功";
                }
                catch (SqlServerError ex) { return "失败(" + ex.SqlErrorNumber + ")"; }
            }
            lines.Add("同步后用新口令连对端=" + Check(password1));

            Step("login sync: change password on primary");
            await Exec(PrimaryDs, $"ALTER LOGIN [{login}] WITH PASSWORD = N'{password2}'").ConfigureAwait(false);
            await world.Pa.StartAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
            string second = "?";
            var deadline = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < deadline)
            {
                second = Check(password2);
                if (second == "成功") break;
                await Task.Delay(1500).ConfigureAwait(false);
            }
            lines.Add("主库改密后新口令连对端=" + second + "，旧口令=" + Check(password1));
            Step("login sync: disable on primary");
            await Exec(PrimaryDs, $"ALTER LOGIN [{login}] DISABLE").ConfigureAwait(false);
            string disabled = "?";
            deadline = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < deadline)
            {
                disabled = Check(password2);
                if (disabled != "成功") break;
                await Task.Delay(1500).ConfigureAwait(false);
            }
            lines.Add("主库禁用后连对端=" + disabled);
            await world.Pa.StopAsync(jobA).ConfigureAwait(false);
            var ok = second == "成功" && Check(password1) != "成功" && disabled != "成功";
            return new ScenarioResult("login_sync_changes", ok, string.Join("；", lines));
        }
        finally { world.Dispose(); }
    }
}

/// <summary>真实引擎的 opt-in 用例（默认跳过）。环境变量见 SqlServerRealEngineScenarios。</summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRealEngineE2ETests
{
    [SqlServerE2EFact]
    public async Task ConnectionProbes()
    {
        var result = await SqlServerRealEngineScenarios.RunConnectionProbesAsync();
        Assert.True(result.Ok, result.Details);
    }

    [SqlServerE2EFact]
    public async Task SeedAndShipStriped()
    {
        var result = await SqlServerRealEngineScenarios.RunSeedAndShipAsync();
        Assert.True(result.Ok, result.Details);
    }

    [SqlServerE2EFact]
    public async Task PlannedSwitchoverDrain()
    {
        var result = await SqlServerRealEngineScenarios.RunSwitchoverAsync();
        Assert.True(result.Ok, result.Details);
    }

    [SqlServerE2EFact]
    public async Task LoginSyncChanges()
    {
        var result = await SqlServerRealEngineScenarios.RunLoginSyncAsync();
        Assert.True(result.Ok, result.Details);
    }
}
