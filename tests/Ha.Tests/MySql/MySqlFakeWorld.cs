using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.MySql;
using MySqlConnector;

namespace Ha.Tests;

/// <summary>
/// MySQL Provider 离线测试的进程内假环境：若干「假实例」解释 Provider 实际发出的 SQL（版本、系统变量、
/// 复制状态、账号），一个假的跨节点传输通道把推送落到对端的种子目录。单元测试套件不依赖数据库。
/// </summary>
public sealed class FakeReplica
{
    public string SourceHost = "";
    public int SourcePort;
    public string SourceUuid = "";
    public bool Running = true;
    public string Io = "Yes";
    public string SqlThread = "Yes";
    public long? SecondsBehind = 0;
    public string LastIoError = "";
    public string LastSqlError = "";
    public int IoErrno;
    public int SqlErrno;
    public string Retrieved = "";
    public string Executed = "";

    /// 源库 binlog 坐标：IO 线程读到哪（Source_Log_File + Read_*_Log_Pos）、SQL 线程执行到哪
    ///（Relay_Source_Log_File + Exec_*_Log_Pos）。排空判定与中继积压判断都看它们。</summary>
    public string SourceLogFile = "binlog.000001";
    public long ReadPos = 4;
    public string RelaySourceLogFile = "binlog.000001";
    public long ExecPos = 4;
}

public sealed class FakeMySqlNode
{
    public string Host = "127.0.0.1";
    public int Port = 3306;
    public string Version = "8.0.46";
    public string Uuid = Guid.NewGuid().ToString();
    public bool Gtid;
    public string GtidExecuted = "";

    /// 本机 binlog 当前写入坐标（SHOW MASTER STATUS 的 File/Position）。</summary>
    public string BinlogFile = "binlog.000001";
    public long BinlogPos = 4;
    public string SqlMode = "ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES";
    public Dictionary<string, string> Variables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["log_bin"] = "ON",
        ["super_read_only"] = "OFF",
        ["read_only"] = "OFF",
        ["server_id"] = "1",
    };
    public FakeReplica? Replica;
    /// "user@host" → 该账号的授权语句。</summary>
    public Dictionary<string, List<string>> Accounts = new();

    /// 空口令账号 / 已锁定（角色、锁定账号）：对应 mysql.user 的 authentication_string='' 与 account_locked='Y'。</summary>
    public HashSet<string> EmptyPasswordAccounts = new();
    public HashSet<string> LockedAccounts = new();
    public List<string> Databases = new();
    private readonly object _sqlLock = new();
    private readonly List<string> _sql = new();

    /// 本实例收到的全部 SQL（按顺序）的快照。Provider 的监视循环在后台线程上继续发语句，
    /// 断言方读的必须是一份拷贝，不能边遍历边被追加。</summary>
    public List<string> Sql { get { lock (_sqlLock) return new List<string>(_sql); } }

    internal void Record(string sql) { lock (_sqlLock) _sql.Add(sql); }
    public bool Unreachable;
    public int LastConnectTimeoutSeconds = -1;

    public void AddAccount(string user, string host, params string[] grants)
    {
        Accounts[user + "@" + host] = grants.ToList();
    }

    public bool Exists(string key) => Accounts.ContainsKey(key);

    public bool ReadOnly => IsOn("super_read_only") || IsOn("read_only");

    private bool IsOn(string name) => Variables.TryGetValue(name, out var v) && v == "ON";
}

public sealed class FakeMySqlWorld
{
    public enum ReplicaOutcome { Healthy, IoAuthError, IoConnecting }

    public Dictionary<(string Host, int Port), FakeMySqlNode> Nodes = new();

    /// 挂载复制后的线程状态：健康 / IO 线程鉴权失败（2061）/ IO 线程连不上源库（2003）。</summary>
    public ReplicaOutcome Outcome = ReplicaOutcome.Healthy;

    /// 故障注入：读副本状态 / 建号语句时抛错（模拟流程中途的数据库异常）。</summary>
    public bool ThrowOnStatus;
    public bool ThrowOnCreateUser;

    /// <summary>故障注入：RESET MASTER / RESET BINARY LOGS AND GTIDS 报这个错误号（复制线程未停时服务端会拒绝）。</summary>
    public int? ResetMasterError;

    public FakeMySqlNode Add(string host, int port, string version = "8.0.46", bool gtid = false)
    {
        var node = new FakeMySqlNode { Host = host, Port = port, Version = version, Gtid = gtid };
        node.Variables["gtid_mode"] = gtid ? "ON" : "OFF";
        Nodes[(host, port)] = node;
        return node;
    }

    public void Attach()
    {
        MySqlAdminClient.OpenOverride = (host, port, user, timeoutSeconds, ct) =>
            Task.Run(() =>
            {
                if (!Nodes.TryGetValue((host, port), out var node))
                    throw Err(2003, $"Can't connect to MySQL server on '{host}' ({port})");
                node.LastConnectTimeoutSeconds = timeoutSeconds;
                if (node.Unreachable)
                    throw Err(2003, $"Can't connect to MySQL server on '{host}' ({port})");
                return MySqlAdminClient.CreateForTests(node.Version,
                    (sql, c) => Task.FromResult(Exec(node, sql)),
                    (sql, c) => Task.FromResult(Rows(node, sql)));
            }, ct);
    }

    public static void Detach() => MySqlAdminClient.OpenOverride = null;

    private static readonly Regex AccountRef = new("[`']([^`']+)[`']@[`']([^`']+)[`']", RegexOptions.Compiled);

    private static string? Opt(string sql, string name)
    {
        var m = Regex.Match(sql, @"\b(?:SOURCE|MASTER)_" + name + @"=('?)([^',]*)'", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[2].Value : null;
    }

    private void ApplyChange(FakeMySqlNode n, string sql)
    {
        var host = Opt(sql, "HOST") ?? "";
        var port = int.TryParse(Opt(sql, "PORT"), out var p) ? p : 0;
        var source = Nodes.Values.FirstOrDefault(x => x.Host == host && x.Port == port);
        var r = new FakeReplica { SourceHost = host, SourcePort = port, SourceUuid = source?.Uuid ?? "" };
        var logFile = Opt(sql, "LOG_FILE");
        if (!string.IsNullOrEmpty(logFile) && long.TryParse(Opt(sql, "LOG_POS"), out var logPos))
        {
            r.SourceLogFile = r.RelaySourceLogFile = logFile;
            r.ReadPos = r.ExecPos = logPos;
        }
        switch (Outcome)
        {
            case ReplicaOutcome.IoAuthError:
                r.Io = "Connecting";
                r.IoErrno = 2061;
                r.LastIoError = "Authentication plugin 'caching_sha2_password' reported error: Authentication requires secure connection.";
                r.SecondsBehind = null;
                break;
            case ReplicaOutcome.IoConnecting:
                r.Io = "Connecting";
                r.IoErrno = 2003;
                r.LastIoError = "Error reconnecting to source. Message: Can't connect to MySQL server";
                r.SecondsBehind = null;
                break;
        }
        n.Replica = r;
    }

    private object? Exec(FakeMySqlNode n, string sql)
    {
        n.Record(sql);
        var upper = sql.Trim().ToUpperInvariant();
        if (ThrowOnCreateUser && upper.StartsWith("CREATE USER")) throw Err(1927, "Connection was killed");
        if (upper.StartsWith("SELECT VERSION()")) return n.Version;
        if (upper.StartsWith("SELECT @@SERVER_UUID")) return n.Uuid;
        if (upper.StartsWith("SELECT @@GLOBAL.GTID_EXECUTED")) return n.GtidExecuted;
        if (upper.StartsWith("SELECT @@SESSION.SQL_MODE")) return n.SqlMode;
        if (upper.StartsWith("SET GLOBAL SUPER_READ_ONLY"))
        {
            var m = Regex.Match(upper, @"SUPER_READ_ONLY=(\d), READ_ONLY=(\d)");
            n.Variables["super_read_only"] = m.Groups[1].Value == "1" ? "ON" : "OFF";
            n.Variables["read_only"] = m.Groups[2].Value == "1" ? "ON" : "OFF";
            return 0;
        }
        if (upper.StartsWith("SET GLOBAL SERVER_ID="))
        {
            n.Variables["server_id"] = upper.Substring("SET GLOBAL SERVER_ID=".Length);
            return 0;
        }
        if (upper.StartsWith("CHANGE REPLICATION SOURCE TO") || upper.StartsWith("CHANGE MASTER TO"))
        {
            ApplyChange(n, sql);
            return 0;
        }
        if (upper is "START REPLICA" or "START SLAVE") { if (n.Replica is not null) n.Replica.Running = true; return 0; }
        if (upper is "STOP REPLICA" or "STOP SLAVE") { if (n.Replica is not null) n.Replica.Running = false; return 0; }
        if (upper is "RESET REPLICA ALL" or "RESET SLAVE ALL") { n.Replica = null; return 0; }
        if (upper == "RESET MASTER" || upper.StartsWith("RESET BINARY LOGS"))
        {
            if (ResetMasterError is { } errno) throw Err(errno, $"fake: RESET MASTER rejected ({errno})");
            n.GtidExecuted = "";
            return 0;
        }

        var account = AccountRef.Match(sql);
        var key = account.Success ? account.Groups[1].Value + "@" + account.Groups[2].Value : "";
        if (upper.StartsWith("CREATE USER") && key.Length > 0)
        {
            if (!n.Accounts.ContainsKey(key)) n.Accounts[key] = new List<string>();
            return 0;
        }
        if (upper.StartsWith("ALTER USER") && key.Length > 0) return n.Exists(key) ? 0 : Fail(1396);
        if (upper.StartsWith("GRANT ") && key.Length > 0)
        {
            if (!n.Accounts.TryGetValue(key, out var grants)) return Fail(1410);
            grants.Add(sql.Trim());
            return 0;
        }
        if (upper.StartsWith("DROP USER") && key.Length > 0) { n.Accounts.Remove(key); return 0; }
        return 0;
    }

    private static int Fail(int errno) => throw Err(errno, $"fake error {errno}");

    /// <summary>带错误号的 MySqlException：MySqlConnector 没有公开的「错误号 + 消息」构造函数，经反射调其
    /// 内部构造（errorCode, sqlState, message, innerException）。只为让 Provider 走进 MySqlException 分支。</summary>
    private static MySqlException Err(int number, string message)
    {
        var ctor = typeof(MySqlException).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .FirstOrDefault(c => c.GetParameters().Length == 4);
        if (ctor is not null)
            return (MySqlException)ctor.Invoke(new object?[] { number, "HY000", message, null });
        throw new InvalidOperationException("MySqlConnector 的内部构造签名已变，测试桩需同步更新");
    }

    private List<MySqlRow> Rows(FakeMySqlNode n, string sql)
    {
        n.Record(sql);
        var upper = sql.Trim().ToUpperInvariant();
        var rows = new List<MySqlRow>();
        if (upper.StartsWith("SHOW REPLICA STATUS") || upper.StartsWith("SHOW SLAVE STATUS"))
        {
            if (ThrowOnStatus) throw Err(1927, "Connection was killed");
            if (n.Replica is { } r)
            {
                var row = new MySqlRow
                {
                    ["Source_Host"] = r.SourceHost,
                    ["Source_Port"] = r.SourcePort.ToString(),
                    ["Source_UUID"] = r.SourceUuid,
                    ["Replica_SQL_Running_State"] = " Replica has read all relay log; waiting for more updates ",
                    ["Last_IO_Errno"] = r.IoErrno.ToString(),
                    ["Last_SQL_Errno"] = r.SqlErrno.ToString(),
                    ["Last_IO_Error"] = r.LastIoError,
                    ["Last_SQL_Error"] = r.LastSqlError,
                    ["Executed_Gtid_Set"] = r.Executed,
                    ["Retrieved_Gtid_Set"] = r.Retrieved,
                    ["Source_Log_File"] = r.SourceLogFile,
                    ["Read_Source_Log_Pos"] = r.ReadPos.ToString(),
                    ["Relay_Source_Log_File"] = r.RelaySourceLogFile,
                    ["Exec_Source_Log_Pos"] = r.ExecPos.ToString(),
                };
                row["Replica_IO_Running"] = r.Running ? r.Io : "No";
                row["Replica_SQL_Running"] = r.Running ? r.SqlThread : "No";
                row["Seconds_Behind_Source"] = r.SecondsBehind?.ToString() ?? "";
                rows.Add(row);
            }
        }
        else if (upper.StartsWith("SHOW MASTER STATUS") || upper.StartsWith("SHOW BINARY LOG STATUS"))
        {
            // 8.4 起才认识 SHOW BINARY LOG STATUS，更早的版本只认识 SHOW MASTER STATUS
            var knowsBinaryLogStatus = MySqlVersion.Parse(n.Version).PrefersBinaryLogStatus;
            if (upper.StartsWith("SHOW BINARY LOG STATUS") != knowsBinaryLogStatus
                && !upper.StartsWith("SHOW MASTER STATUS")) throw Err(1064, "You have an error in your SQL syntax");
            rows.Add(new MySqlRow { ["File"] = n.BinlogFile, ["Position"] = n.BinlogPos.ToString(), ["Binlog_Do_DB"] = "", ["Binlog_Ignore_DB"] = "", ["Executed_Gtid_Set"] = n.GtidExecuted });
        }
        else if (upper.StartsWith("SHOW VARIABLES LIKE"))
        {
            var name = sql[(sql.IndexOf('\'') + 1)..sql.LastIndexOf('\'')];
            rows.Add(new MySqlRow { ["Variable_name"] = name, ["Value"] = n.Variables.TryGetValue(name, out var v) ? v : "" });
        }
        else if (upper.StartsWith("SHOW DATABASES"))
        {
            foreach (var db in n.Databases.Concat(new[] { "mysql", "information_schema", "performance_schema", "sys" }))
                rows.Add(new MySqlRow { ["Database"] = db });
        }
        else if (upper.StartsWith("SELECT USER, HOST, PLUGIN, AUTHENTICATION_STRING, ACCOUNT_LOCKED, PASSWORD_EXPIRED FROM MYSQL.USER"))
        {
            foreach (var key in n.Accounts.Keys)
            {
                var i = key.LastIndexOf('@');
                rows.Add(new MySqlRow
                {
                    ["user"] = key[..i],
                    ["host"] = key[(i + 1)..],
                    ["plugin"] = "caching_sha2_password",
                    ["authentication_string"] = n.EmptyPasswordAccounts.Contains(key) ? "" : "$A$005$abc'd\\ef",
                    ["account_locked"] = n.LockedAccounts.Contains(key) ? "Y" : "N",
                    ["password_expired"] = n.LockedAccounts.Contains(key) ? "Y" : "N",
                });
            }
        }
        else if (upper.StartsWith("SHOW CREATE USER"))
        {
            var m = AccountRef.Match(sql);
            var key = m.Groups[1].Value + "@" + m.Groups[2].Value;
            if (!n.Exists(key)) Fail(1396);
            var usesQuotes = !MySqlVersion.Parse(n.Version).UsesReplicaSyntax;
            var acct = usesQuotes ? $"'{m.Groups[1].Value}'@'{m.Groups[2].Value}'" : $"`{m.Groups[1].Value}`@`{m.Groups[2].Value}`";
            var hash = "$A$005$abc'd\\ef";
            var text = $"CREATE USER {acct} IDENTIFIED WITH 'caching_sha2_password' AS '{hash}' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK";
            if (!usesQuotes) text += " PASSWORD HISTORY DEFAULT PASSWORD REUSE INTERVAL DEFAULT PASSWORD REQUIRE CURRENT DEFAULT";
            rows.Add(new MySqlRow { [$"CREATE USER for {acct}"] = text });
        }
        else if (upper.StartsWith("SHOW GRANTS FOR"))
        {
            var m = AccountRef.Match(sql);
            var key = m.Groups[1].Value + "@" + m.Groups[2].Value;
            if (!n.Accounts.TryGetValue(key, out var grants)) Fail(1141);
            foreach (var g in grants) rows.Add(new MySqlRow { [$"Grants for {m.Groups[1].Value}@{m.Groups[2].Value}"] = g });
        }
        return rows;
    }
}

/// <summary>假的跨节点传输通道：对端文件系统根目录下的 mysql-seed 就是 Provider 的种子目录约定。</summary>
public sealed class FakeTransfer : ISyncTransfer
{
    public string PeerRoot;
    public List<string> Ops = new();
    public bool Online = true;

    public FakeTransfer(string peerRoot) => PeerRoot = peerRoot;

    private string Map(string remotePath) => Path.Combine(PeerRoot, "mysql-seed", Path.GetFileName(remotePath));

    private void Ensure()
    {
        if (!Online) throw new IOException("对端传输通道不可用");
    }

    public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("pull " + Path.GetFileName(remotePath));
        return Task.FromResult<Stream>(File.OpenRead(Map(remotePath)));
    }

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("push " + Path.GetFileName(remotePath));
        var target = Map(remotePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(localPath, target, true);
        return Task.CompletedTask;
    }

    public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("stat " + Path.GetFileName(remotePath));
        var p = Map(remotePath);
        return Task.FromResult(File.Exists(p) ? new RemoteFileInfo(p, false, new FileInfo(p).Length, File.GetLastWriteTimeUtc(p)) : null);
    }

    public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) => Task.FromResult(new List<RemoteFileInfo>());

    public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Ensure();
        Ops.Add("delete " + Path.GetFileName(remotePath));
        var p = Map(remotePath);
        if (File.Exists(p)) File.Delete(p);
        return Task.CompletedTask;
    }

    public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        Ensure();
        Directory.CreateDirectory(Path.Combine(PeerRoot, "mysql-seed"));
        return Task.CompletedTask;
    }
}

/// <summary>一个「节点」：自己的配置目录（HOTHA_CONFIG_DIR 指向它）与假实例。</summary>
public sealed class TestNode
{
    public TestNode(string configDir, FakeMySqlNode db)
    {
        ConfigDir = configDir;
        Db = db;
        DbRoot = Path.Combine(configDir, "mysql-data");
        Directory.CreateDirectory(DbRoot);
    }

    public string ConfigDir { get; }
    public FakeMySqlNode Db { get; }
    /// 假实例的数据目录（my.ini 放在它的上级，对应安装器布局）。</summary>
    public string DbRoot { get; }
    public string SeedDir => Path.Combine(ConfigDir, "mysql-seed");
}

/// <summary>每个测试自备的临时环境：HOTHA_CONFIG_DIR 指到临时目录（构造时保存、Dispose 时恢复——不置 null，
/// 进程级隔离由别的测试类设置，这里只还原成原值）。Provider 的种子目录、状态文件都跟着配置目录走，
/// 不会写到宿主机真实的 %ProgramData%\HotHA。</summary>
public abstract class MySqlEnvBase : IDisposable
{
    protected readonly string Root;
    private readonly string? _oldConfigDir;
    private readonly List<(string Level, string Message)> _events = new();
    private readonly FakeMySqlWorld _world = new();

    protected MySqlEnvBase()
    {
        Root = Path.Combine(Path.GetTempPath(), "hotha-mysqltest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        _oldConfigDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        // 收紧等待类常量，让用例在秒级内跑完；Dispose 时还原
        TightenForTests();
        _world.Attach();
        EventSink.OnEvent += Capture;
    }

    private void Capture(string level, string message) { lock (_events) _events.Add((level, message)); }

    protected FakeMySqlWorld World => _world;

    /// <summary>建一个节点：配置目录 + 假实例（已有一个业务库 appdb）。</summary>
    protected TestNode Node(string name, int port, string version = "8.0.46", bool gtid = false)
    {
        var dir = Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        var db = _world.Add("127.0.0.1", port, version, gtid);
        db.Databases.Add("appdb");
        return new TestNode(dir, db);
    }

    /// <summary>当前进程当作某个节点执行（HOTHA_CONFIG_DIR 即该节点的配置目录；调用结束还原）。</summary>
    protected static async Task As(TestNode node, Func<Task> action)
    {
        var old = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", node.ConfigDir);
        try { await action(); }
        finally { Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", old); }
    }

    /// <summary>MySQL 任务定义：本机实例 Port、对端 PeerPort，本机有 mysqldump.exe/mysql.exe 占位文件。</summary>
    protected string MakeBinDir()
    {
        var bin = Path.Combine(Root, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllBytes(Path.Combine(bin, "mysqldump.exe"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(bin, "mysql.exe"), Array.Empty<byte>());
        return bin;
    }

    protected static SyncJobDefinition Job(string id, int port, int peerPort, string binDir) => new()
    {
        Id = id, Kind = SyncKind.MySql, Name = "mysql-" + id,
        Settings = new Dictionary<string, string>
        {
            [MySqlSettingKeys.Host] = "127.0.0.1", [MySqlSettingKeys.Port] = port.ToString(),
            [MySqlSettingKeys.PeerHost] = "127.0.0.1", [MySqlSettingKeys.PeerPort] = peerPort.ToString(),
            [MySqlSettingKeys.User] = "repl", [MySqlSettingKeys.Password] = "pw123",
            [MySqlSettingKeys.RootPassword] = "rootpw",
            [MySqlSettingKeys.BinDir] = binDir,
        },
    };

    protected List<(string Level, string Message)> Events() { lock (_events) return _events.ToList(); }

    /// <summary>等待类常量的生产值：各用例可以临时收紧它们让用例秒级跑完，Dispose 时在这里还原成生产值。</summary>
    protected static void RestoreDefaults()
    {
        MySqlSyncProvider.SeedBackoffFloor = TimeSpan.FromMinutes(1);
        MySqlSyncProvider.SeedBackoffCeiling = TimeSpan.FromMinutes(30);
        MySqlSyncProvider.HoldRetryInterval = TimeSpan.FromSeconds(30);
        MySqlSyncProvider.ReplicaHandshakeWindow = TimeSpan.FromSeconds(15);
        MySqlSyncProvider.PeerWarnInterval = TimeSpan.FromMinutes(5);
        MySqlSyncProvider.ReadOnlyHealInterval = TimeSpan.FromSeconds(30);
    }

    /// <summary>收紧复制线程确认窗：挂载后等 2s 即判未起来（生产值 15s）。</summary>
    private static void TightenForTests()
    {
        RestoreDefaults();
        MySqlSyncProvider.ReplicaHandshakeWindow = TimeSpan.FromSeconds(2);
    }

    public virtual void Dispose()
    {
        EventSink.OnEvent -= Capture;
        FakeMySqlWorld.Detach();
        MySqlAdminClient.ExecOverride = null;
        MySqlAdminClient.QueryRowsOverride = null;
        MySqlSyncProvider.LoginProbeOverride = null;
        MySqlTools.RunOverride = null;
        SyncRuntime.Configure(null, null, null);
        RestoreDefaults();
        if (_oldConfigDir is not null) Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldConfigDir);
        else Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", null);
        try { Directory.Delete(Root, true); } catch { /* 清理尽力而为 */ }
    }
}
