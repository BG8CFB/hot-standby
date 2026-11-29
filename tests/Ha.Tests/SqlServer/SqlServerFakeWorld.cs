using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Ha.Sync.SqlServer;

namespace Ha.Tests;

/// <summary>
/// 进程内假 SQL Server：库状态机（ONLINE / 只读 / RESTORING）、日志链（family GUID + LSN 区间）、
/// 登录名目录，以及 2022 Express 与 2012 SP4 上实测的错误号——
/// 4305 断洞、4326 已应用、4214 缺基准、927 已在还原态、3117 库在线、3254 空文件、3241 垃圾、3287 残缺、
/// 3154 别的库、3201+操作系统错误号（2/3/5/32）、3202 磁盘满、3153 已恢复、1844 Express 不支持压缩。
/// BACKUP / RESTORE 真实读写测试临时目录里的文件：备份文件内容是可解析文本（LOG|family|first|last|db）。
/// </summary>
public sealed class FakeSqlDatabase
{
    public FakeSqlDatabase(string name) { Name = name; }

    public string Name { get; }
    public string RecoveryModel = "FULL";
    public string State = "ONLINE";
    public bool ReadOnly;
    public bool Exists = true;
    public bool Encrypted;
    public int FileStreamContainers;
    public int FileTables;
    public string FamilyGuid = Guid.NewGuid().ToString("N");
    /// <summary>当前日志末尾 LSN。每次写入 +1000。</summary>
    public long Lsn;
    /// <summary>日志链上已备份/已还原到的 LSN：下一个日志备份从这里起，还原时它就是比对基准。</summary>
    public long RestoredLsn;
    /// <summary>
    /// 进行中的全量备份的检查点 LSN（语句开始时取）。真实引擎里全量备份的重做起点就是它：备份期间产生的日志记录
    /// 不在数据备份里，只存在于「备份期间取的日志备份」中——之后的日志备份从它起算（而不是从上一个日志备份的末尾起算）。
    /// </summary>
    public long? CheckpointLsn;
    public bool HasFullBackup;
    public long DataBytes = 200L * 1024 * 1024;

    /// <summary>业务写入：日志增长。</summary>
    public void Write(int times = 1)
    {
        for (var i = 0; i < times; i++) Lsn += 1000;
    }
}

/// <summary>msdb.dbo.backupset 的一行日志备份历史（type='L'）。</summary>
public sealed class FakeLogBackupHistory
{
    public FakeLogBackupHistory(string database, string device, DateTime finishUtc)
    {
        Database = database;
        Device = device;
        FinishUtc = finishUtc;
    }

    public string Database { get; }
    /// <summary>physical_device_name。</summary>
    public string Device { get; }
    public DateTime FinishUtc { get; }
    public string UserName { get; set; } = "sa";
    /// <summary>BACKUP LOG … WITH COPY_ONLY：不影响日志链，产品不把它算作外部备份。</summary>
    public bool CopyOnly { get; set; }
}

public sealed class FakeSqlLogin
{
    public FakeSqlLogin(string name, string typeDesc, string sidHex, string passwordHashHex)
    {
        Name = name;
        TypeDesc = typeDesc;
        SidHex = sidHex;
        PasswordHashHex = passwordHashHex;
    }

    public string Name;
    public string TypeDesc;
    public string SidHex;
    public string PasswordHashHex = "";
    public bool Disabled;
    public string DefaultDatabase = "master";
    public string DefaultLanguage = "简体中文";
}

/// <summary>
/// 一个假实例。Name 即连接数据源名。故障注入：BeforeExec / AfterExec 钩子按语句文本干预，
/// DiskFull、NotWritableDirs、UnreadableDirs、LockedFiles、DenyXpCreateSubdir 等开关。
/// </summary>
public sealed class FakeSqlInstance
{
    public readonly string Name;
    public string ProductVersion = "16.0.1000.6";
    public bool Unreachable;
    /// <summary>模拟 SQL 认证被拒（18456）。</summary>
    public bool AuthFailure;
    public bool SupportsBackupCompression;
    public bool DiskFull;
    public bool DiskFullOnRestore;
    public string FilestreamLevel = "0";
    public string ServiceAccount = "NT Service\\MSSQLSERVER";
    public bool DenyXpCreateSubdir;
    public HashSet<string> NotWritableDirs = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> UnreadableDirs = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> LockedFiles = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> DriveFreeMB = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>sys.master_files 里本库日志文件（type=1）的 physical_name：种子前的本机日志盘余量预检读取它。</summary>
    public string LogFilePath = @"L:\MSSQL\appdb_log.ldf";
    /// <summary>直接指定「外部日志备份查询」的返回行（旧用例的注入方式）。非空时优先于 LogBackupHistory 的求值。</summary>
    public List<Dictionary<string, string>> ForeignBackupRows = new();
    /// <summary>
    /// msdb.dbo.backupset 里本实例的日志备份历史：产品的 BACKUP LOG 自动登记；别的工具做的备份由测试直接追加。
    /// 产品按「设备路径 LIKE 本模块备份目录前缀」区分自己的备份与外部备份，假引擎按 SQL Server LIKE 语义如实求值。
    /// </summary>
    public readonly List<FakeLogBackupHistory> LogBackupHistory = new();
    public readonly object HistoryLock = new();
    public List<Dictionary<string, string>> ServiceAccountRows = new();
    public string LoginFingerprint = "3|2026-10-15T10:00:00";
    internal List<Dictionary<string, string>>? HeaderRows;
    /// <summary>语句执行前钩子：返回非 null 即抛该错误（钩子里可以自己落盘模拟半成品）。</summary>
    public Func<string, SqlServerError?>? BeforeExec;
    /// <summary>语句执行钩子（可等待取消令牌，模拟长时间备份被取消）。</summary>
    public Func<string, CancellationToken, Task>? OnExec;
    /// <summary>语句执行后钩子（模拟「服务端已完成备份，但应答没收到」等）。</summary>
    public Func<string, Exception?>? AfterExec;
    public Func<string, SqlServerError?>? BeforeLoginStatement;

    public readonly ConcurrentQueue<string> ExecLog = new();
    internal readonly Dictionary<string, FakeSqlDatabase> Databases = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<FakeSqlLogin> Logins = new();
    internal readonly object LoginLock = new();

    /// <summary>SERVERPROPERTY('MachineName')：默认每个假实例各在一台「机器」上；测试把它设成与本机实例相同即可模拟自引用。</summary>
    public string MachineName;
    /// <summary>SERVERPROPERTY('InstanceName')：默认实例按真实引擎返回 NULL，假实例统一写成 MSSQLSERVER 参与比对。</summary>
    public string InstanceName = "MSSQLSERVER";
    /// <summary>对端 sys.master_files 里指向种子 MOVE 目标路径的记录（path / owner），模拟「目标文件被别的数据库占用」。</summary>
    public List<Dictionary<string, string>> FileOwners = new();
    /// <summary>对端盘上「存在但不属于任何数据库」的文件路径（xp_fileexist 返回存在的），模拟分离后留下的旧文件。</summary>
    public HashSet<string> ExistingFiles = new(StringComparer.OrdinalIgnoreCase);

    public FakeSqlInstance(string name)
    {
        Name = name;
        MachineName = name + "-host";
    }

    public FakeSqlDatabase Database(string name, bool withFullBackup = true)
    {
        var db = new FakeSqlDatabase(name) { HasFullBackup = withFullBackup };
        Databases[name] = db;
        return db;
    }

    public FakeSqlDatabase? Find(string name) =>
        Databases.TryGetValue(name, out var db) && db.Exists ? db : null;

    public FakeSqlLogin AddLogin(string name, string typeDesc = "SQL_LOGIN", string sid = "", string hash = "0200AABB")
    {
        var login = new FakeSqlLogin(name, typeDesc, sid.Length > 0 ? sid : Guid.NewGuid().ToString("N")[..12].ToUpperInvariant(), hash);
        lock (LoginLock) Logins.Add(login);
        return login;
    }

    public FakeSqlLogin? FindLogin(string name)
    {
        lock (LoginLock) return Logins.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public List<string> Sql() => ExecLog.ToList();

    internal static bool Contains(string text, string part) => text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
}

/// <summary>假 SQL 引擎：接管 Sql 的三个注入点，按连接目标路由到假实例，并记录全部语句（含目标）。</summary>
public sealed class SqlServerFakeEngine
{
    private static readonly Regex BackupOrRestore = new(@"^(BACKUP|RESTORE)\s+(DATABASE|LOG)\s+\[(?<db>[^\]]+)\]\s*(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex DiskPattern = new(@"DISK\s*=\s*N?'([^']*)'", RegexOptions.Compiled);
    private static readonly Regex PathArgPattern = new(@"N?'([^']*)'", RegexOptions.Compiled);
    private static readonly Regex LoginNamePattern = new(@"LOGIN\s+\[(?<name>[^\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex HexPattern = new(@"0x(?<hex>[0-9A-Fa-f]+)", RegexOptions.Compiled);
    private static readonly Regex DbLiteral = new(@"N?'(?<db>[^']*)'", RegexOptions.Compiled); // 产品用 'db'，种子预检用 N'db'
    private static readonly Regex BracketDb = new(@"\[(?<db>[^\]]+)\]\.sys\.", RegexOptions.Compiled); // [db].sys.tables

    private readonly Dictionary<string, FakeSqlInstance> _byTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Target, string Sql)> _all = new();
    private readonly object _rec = new();

    /// <summary>登记连接目标 → 假实例。目标即 Provider 写进连接描述的文本（「本机实例 X」/「对端实例 Y」）。</summary>
    public void Map(string target, FakeSqlInstance instance) => _byTarget[target] = instance;

    public void Unmap(string target) => _byTarget.Remove(target);

    public List<(string Target, string Sql)> All()
    {
        lock (_rec) return _all.ToList();
    }

    /// <summary>全部语句文本（按执行顺序）。</summary>
    public List<string> AllSql() => All().Select(x => x.Sql).ToList();

    private readonly List<string> _connectionStrings = new();

    /// <summary>Provider 实际交给驱动的连接串（去重），用于断言登录名/加密选项确实生效。</summary>
    public List<string> ConnectionStrings()
    {
        lock (_rec) return _connectionStrings.Distinct().ToList();
    }

    public void Attach()
    {
        Sql.ExecOverride = (target, cs, sql, ct) => Task.Run(() => { Note(cs); return Exec(target, sql, ct); }, ct);
        Sql.QueryOverride = (target, cs, sql, ct) => Task.Run(() => { Note(cs); return Query(target, sql, ct); }, ct);
        Sql.ScalarOverride = (target, cs, sql, ct) => Task.Run(() => { Note(cs); return Scalar(target, sql, ct); }, ct);
    }

    private void Note(string cs)
    {
        lock (_rec) _connectionStrings.Add(cs);
    }

    public static void Detach()
    {
        Sql.ExecOverride = null;
        Sql.QueryOverride = null;
        Sql.ScalarOverride = null;
    }

    private FakeSqlInstance Resolve(string target)
    {
        if (!_byTarget.TryGetValue(target.Trim(), out var instance))
            throw new SqlServerError(target, "测试没有为连接目标「" + target + "」登记假实例", sqlErrorNumber: 4060);
        if (instance.Unreachable)
            throw new SqlServerError(target, "SQL 错误 -1: 在与 SQL Server 建立连接时出现与网络相关的或特定于实例的错误", sqlErrorNumber: -1);
        if (instance.AuthFailure)
            throw new SqlServerError(target, "SQL 错误 18456: Login failed for user 'sa'.", sqlErrorNumber: 18456);
        return instance;
    }

    private FakeSqlInstance Enter(string target, string sql)
    {
        var instance = Resolve(target);
        lock (_rec) _all.Add((target, sql));
        instance.ExecLog.Enqueue(sql);
        return instance;
    }

    private static void ThrowSql(int number, string message, int? also = null) =>
        throw new SqlServerError("fake", $"SQL 错误 {number}: {message}", sqlErrorNumber: number,
            numbers: also is int other ? new List<int> { number, other } : new List<int> { number });

    private static FakeSqlDatabase Require(FakeSqlInstance instance, string dbName) =>
        instance.Find(dbName) ?? throw new SqlServerError("fake", $"SQL 错误 911: Database '{dbName}' does not exist.", sqlErrorNumber: 911);

    private static string DbOf(string sql)
    {
        var m = DbLiteral.Match(sql);
        if (m.Success) return m.Groups["db"].Value;
        var b = BracketDb.Match(sql);
        return b.Success ? b.Groups["db"].Value : "";
    }

    // ---------- Exec ----------

    private int Exec(string target, string sql, CancellationToken ct)
    {
        var instance = Enter(target, sql);
        ct.ThrowIfCancellationRequested();
        var injected = instance.BeforeExec?.Invoke(sql);
        if (injected is not null) throw injected;
        // 全量备份的检查点在语句开始时落下（早于模拟的耗时）：耗时期间测试线程的写入不在全量里
        var backingUp = sql.StartsWith("BACKUP DATABASE", StringComparison.OrdinalIgnoreCase)
            ? instance.Find(BackupOrRestore.Match(sql).Groups["db"].Value)
            : null;
        if (backingUp is not null) backingUp.CheckpointLsn = backingUp.Lsn;
        try
        {
            if (instance.OnExec is not null) instance.OnExec(sql, ct).GetAwaiter().GetResult();
        }
        catch
        {
            if (backingUp is not null) backingUp.CheckpointLsn = null; // 没跑起来的备份不留检查点
            throw;
        }

        var statement = BackupOrRestore.Match(sql);
        if (statement.Success)
        {
            var db = statement.Groups["db"].Value;
            var rest = statement.Groups["rest"].Value;
            var with = rest.IndexOf("WITH", StringComparison.OrdinalIgnoreCase);
            var options = with >= 0 ? rest[(with + 4)..] : "";
            if (statement.Groups[1].Value == "BACKUP")
            {
                if (statement.Groups[2].Value == "LOG") BackupLog(instance, db, rest, options);
                else BackupDatabase(instance, db, rest, options);
            }
            else if (statement.Groups[2].Value == "LOG")
            {
                RestoreLog(instance, db, rest, options);
            }
            else if (DiskPattern.IsMatch(rest))
            {
                RestoreDatabaseFromFiles(instance, db, rest, options);
            }
            else
            {
                RecoverDatabase(instance, db);
            }
        }
        else if (sql.StartsWith("RESTORE HEADERONLY", StringComparison.OrdinalIgnoreCase))
        {
            HeaderOnly(instance, sql);
        }
        else if (sql.StartsWith("ALTER DATABASE", StringComparison.OrdinalIgnoreCase))
        {
            AlterDatabase(instance, sql);
        }
        else if (sql.StartsWith("EXEC master.dbo.xp_create_subdir", StringComparison.OrdinalIgnoreCase))
        {
            CreateSubdir(instance, sql);
        }
        else if (sql.StartsWith("xp_", StringComparison.OrdinalIgnoreCase) || sql.StartsWith("EXEC", StringComparison.OrdinalIgnoreCase))
        {
            // 无副作用的扩展过程（如登录名探测以外）：忽略
        }
        else if (FakeSqlInstance.Contains(sql, "LOGIN"))
        {
            LoginStatement(instance, sql);
        }

        var after = instance.AfterExec?.Invoke(sql);
        if (after is not null) throw after;
        return 0;
    }

    private static void BackupLog(FakeSqlInstance instance, string dbName, string rest, string options)
    {
        var database = Require(instance, dbName);
        if (database.State == "RESTORING")
            ThrowSql(927, $"Database '{dbName}' cannot be opened. It is in the middle of a restore.", 3013);
        var noTruncate = FakeSqlInstance.Contains(options, "NO_TRUNCATE");
        if (!database.HasFullBackup && !noTruncate)
            ThrowSql(4214, "BACKUP LOG cannot be performed because there is no current database backup.", 3013);

        var path = DiskPattern.Match(rest).Groups[1].Value;
        if (instance.DiskFull)
            ThrowSql(3202, $"Write on \"{path}\" failed: 112(There is not enough space on the disk.)", 3013);
        var dir = Path.GetDirectoryName(path) ?? "";
        if (instance.NotWritableDirs.Contains(dir))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 5(Access is denied.)", 3013);
        if (!Directory.Exists(dir))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 3(The system cannot find the path specified.)", 3013);
        if (instance.LockedFiles.Contains(path))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 32(The process cannot access the file because it is being used by another process.)", 3013);

        // 日志备份覆盖 [链起点, 当前日志末尾)：链起点 = 上一个日志备份的末尾，但全量备份落下检查点之后从检查点起算
        // （真实引擎：全量备份之后的第一个日志备份 FirstLSN = 该全量的 CheckpointLSN）。NORECOVERY 把库留在还原态（只读库除外——实测保持 ONLINE 只读）
        // 快照必须先于写文件：测试线程可能在这期间写入，先算内容再推进 LSN 会造出并不存在的断链
        var text = FakeBackupFile.LogText(database, FakeBackupFile.LogChainStart(database));
        File.WriteAllText(path, text);
        if (FakeSqlInstance.Contains(options, "NORECOVERY") && !database.ReadOnly) database.State = "RESTORING";
        database.RestoredLsn = long.Parse(text.Split('|')[3]);
        lock (instance.HistoryLock)
            instance.LogBackupHistory.Add(new FakeLogBackupHistory(dbName, path, DateTime.UtcNow) { CopyOnly = FakeSqlInstance.Contains(options, "COPY_ONLY") });
    }

    private static void BackupDatabase(FakeSqlInstance instance, string dbName, string rest, string options)
    {
        var database = Require(instance, dbName);
        try
        {
            if (FakeSqlInstance.Contains(options, "COMPRESSION") && !instance.SupportsBackupCompression)
                ThrowSql(1844, "BACKUP DATABASE WITH COMPRESSION is not supported on Express Edition (64-bit).", 3013);
            var paths = DiskPattern.Matches(rest).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            if (instance.DiskFull)
                ThrowSql(3202, $"Write on \"{paths[0]}\" failed: 112(There is not enough space on the disk.)", 3013);
            var dir = Path.GetDirectoryName(paths[0]) ?? "";
            if (instance.NotWritableDirs.Contains(dir))
                ThrowSql(3201, $"Cannot open backup device '{paths[0]}'. Operating system error 5(Access is denied.)", 3013);
            // 全量的重做起点 = 语句开始时的检查点。备份期间若有日志备份（链起点已被推到检查点之后），链起点只前进不后退
            var checkpoint = database.CheckpointLsn ?? database.Lsn;
            foreach (var p in paths) File.WriteAllText(p, FakeBackupFile.FullText(database, checkpoint));
            database.HasFullBackup = true;
            if (database.RestoredLsn < checkpoint) database.RestoredLsn = checkpoint;
        }
        finally
        {
            database.CheckpointLsn = null;
        }
    }

    private static void RestoreLog(FakeSqlInstance instance, string dbName, string rest, string options)
    {
        var database = Require(instance, dbName);
        if (database.State == "ONLINE")
            ThrowSql(3117, "The log or differential backup cannot be restored because no files are ready to rollforward.", 3013);
        var path = DiskPattern.Match(rest).Groups[1].Value;
        var dir = Path.GetDirectoryName(path) ?? "";
        if (instance.UnreadableDirs.Contains(dir))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 5(Access is denied.)", 3013);
        if (instance.LockedFiles.Contains(path))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 32(The process cannot access the file because it is being used by another process.)", 3013);
        if (!File.Exists(path))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 2(The system cannot find the file specified.)", 3013);
        if (new FileInfo(path).Length == 0) ThrowSql(3254, $"The volume on device '{path}' is empty.", 3013);
        var parts = File.ReadAllText(path).Split('|');
        if (parts.Length < 4 || parts[0] != "LOG")
            ThrowSql(3241, $"The media family on device '{path}' is incorrectly formed. SQL Server cannot process this media family.", 3013);
        if (parts.Length >= 6 && parts[5] == "TRUNC")
            ThrowSql(3287, $"The file ID 1 on device '{path}' is incorrectly formed and can not be read.", 3013);
        if (instance.DiskFullOnRestore) ThrowSql(3202, "Write on \"mdf\" failed: 112(There is not enough space on the disk.)", 3013);
        if (parts[1] != database.FamilyGuid)
            ThrowSql(3154, $"The backup set holds a backup of a database other than the existing '{dbName}' database.", 3013);
        var first = long.Parse(parts[2]);
        var last = long.Parse(parts[3]);
        if (last <= database.RestoredLsn)
            ThrowSql(4326, "The log in this backup set terminates at LSN " + last + ", which is too early to apply to the database.", 3013);
        if (first > database.RestoredLsn)
            ThrowSql(4305, "The log in this backup set begins at LSN " + first + ", which is too recent to apply to the database.", 3013);
        database.RestoredLsn = last;
        database.Lsn = last;
        if (!FakeSqlInstance.Contains(options, "NORECOVERY")) database.State = "ONLINE";
    }

    private static void RestoreDatabaseFromFiles(FakeSqlInstance instance, string dbName, string rest, string options)
    {
        var paths = DiskPattern.Matches(rest).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
        foreach (var p in paths)
        {
            if (!File.Exists(p))
                ThrowSql(3201, $"Cannot open backup device '{p}'. Operating system error 2(The system cannot find the file specified.)", 3013);
            if (!File.ReadAllText(p).StartsWith("FULL|", StringComparison.Ordinal))
                ThrowSql(3241, $"The media family on device '{p}' is incorrectly formed.", 3013);
        }
        if (paths.Count > 1 && FakeSqlInstance.Contains(options, "SINGLE_FAMILY_ONLY"))
            ThrowSql(3132, "The media set has 2 media families but only 1 are provided. All members must be provided.", 3013);
        if (instance.DiskFullOnRestore) ThrowSql(3202, "Write on \"mdf\" failed: 112(There is not enough space on the disk.)", 3013);
        var parts = File.ReadAllText(paths[0]).Split('|');
        var database = instance.Databases.TryGetValue(dbName, out var existing) && existing.Exists ? existing : instance.Database(dbName);
        database.FamilyGuid = parts[1];
        database.Lsn = long.Parse(parts[2]);
        database.RestoredLsn = database.Lsn;
        database.HasFullBackup = true;
        database.ReadOnly = false;
        database.State = FakeSqlInstance.Contains(options, "NORECOVERY") ? "RESTORING" : "ONLINE";
    }

    private static void RecoverDatabase(FakeSqlInstance instance, string dbName)
    {
        var database = Require(instance, dbName);
        if (database.State == "ONLINE") ThrowSql(3153, "The database is already fully recovered.", 3013);
        database.State = "ONLINE";
        database.ReadOnly = false;
    }

    private static void HeaderOnly(FakeSqlInstance instance, string sql)
    {
        var path = DiskPattern.Match(sql).Groups[1].Value;
        var dir = Path.GetDirectoryName(path) ?? "";
        if (instance.UnreadableDirs.Contains(dir))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 5(Access is denied.)", 3013);
        if (File.Exists(path) && new FileInfo(path).Length == 0)
            ThrowSql(3203, $"Read on \"{path}\" failed: 38(Reached the end of the file.)", 3013);
        if (!File.Exists(path))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 2(The system cannot find the file specified.)", 3013);
        var parts = File.ReadAllText(path).Split('|');
        if (parts.Length < 4 || parts[0] != "LOG")
            ThrowSql(3241, $"The media family on device '{path}'. is incorrectly formed.", 3013);
        instance.HeaderRows = new List<Dictionary<string, string>>
        {
            new(StringComparer.OrdinalIgnoreCase)
            {
                // 截断的备份文件头一列是 *** INCOMPLETE ***（2022 实测）
                ["DatabaseName"] = parts.Length >= 6 && parts[5] == "TRUNC" ? "*** INCOMPLETE ***" : parts[4],
                ["BackupType"] = "2",
            },
        };
    }

    private static void AlterDatabase(FakeSqlInstance instance, string sql)
    {
        var m = Regex.Match(sql, @"^ALTER DATABASE \[(?<db>[^\]]+)\] SET (?<opt>.*)$", RegexOptions.Singleline);
        if (!m.Success) return;
        var database = Require(instance, m.Groups["db"].Value);
        var opt = m.Groups["opt"].Value.Trim().ToUpperInvariant();
        if (opt.StartsWith("RECOVERY", StringComparison.Ordinal))
            database.RecoveryModel = opt.Split(' ')[1];
        else if (opt.StartsWith("READ_ONLY", StringComparison.Ordinal)) database.ReadOnly = true;
        else if (opt.StartsWith("READ_WRITE", StringComparison.Ordinal)) database.ReadOnly = false;
    }

    private static void CreateSubdir(FakeSqlInstance instance, string sql)
    {
        if (instance.DenyXpCreateSubdir)
            ThrowSql(229, "EXECUTE permission was denied on object 'xp_create_subdir', database 'master', schema 'dbo'.");
        var path = PathArgPattern.Match(sql).Groups[1].Value; // xp_create_subdir N'path'：不是 DISK= 形式
        var parent = Path.GetDirectoryName(path.TrimEnd('\\')) ?? "";
        if (instance.NotWritableDirs.Contains(parent))
            ThrowSql(3201, $"Cannot open backup device '{path}'. Operating system error 5(Access is denied.)", 3013);
        Directory.CreateDirectory(path);
    }

    private static void LoginStatement(FakeSqlInstance instance, string sql)
    {
        // 复合语句「CREATE LOGIN …; ALTER LOGIN … DISABLE」逐段执行
        foreach (var piece in sql.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            var injected = instance.BeforeLoginStatement?.Invoke(piece);
            if (injected is not null) throw injected;
            var name = LoginNamePattern.Match(piece).Groups["name"].Value.Replace("]]", "]");
            var hexes = HexPattern.Matches(piece).Cast<Match>().Select(x => x.Groups["hex"].Value).ToList();
            lock (instance.LoginLock)
            {
                var login = instance.Logins.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (piece.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    if (login is not null) ThrowSql(15025, $"The server principal '{name}' already exists.");
                    var windows = FakeSqlInstance.Contains(piece, "FROM WINDOWS");
                    login = new FakeSqlLogin(name, windows ? "WINDOWS_LOGIN" : "SQL_LOGIN", windows ? WinSid(name) : hexes[^1], windows ? "" : hexes[0]);
                    instance.Logins.Add(login);
                }
                else if (login is null)
                {
                    ThrowSql(15025, $"The login '{name}' does not exist.");
                }
                if (FakeSqlInstance.Contains(piece, "PASSWORD") && hexes.Count > 0 && !piece.StartsWith("CREATE", StringComparison.Ordinal))
                    login.PasswordHashHex = hexes[0];
                if (Regex.IsMatch(piece, @"\]\s+DISABLE$", RegexOptions.IgnoreCase)) login.Disabled = true;
                if (Regex.IsMatch(piece, @"\]\s+ENABLE$", RegexOptions.IgnoreCase)) login.Disabled = false;
                var defDb = Regex.Match(piece, @"DEFAULT_DATABASE = \[(?<db>[^\]]+)\]", RegexOptions.IgnoreCase);
                if (defDb.Success) login.DefaultDatabase = defDb.Groups["db"].Value;
                var defLang = Regex.Match(piece, @"DEFAULT_LANGUAGE = \[(?<l>[^\]]+)\]", RegexOptions.IgnoreCase);
                if (defLang.Success) login.DefaultLanguage = defLang.Groups["l"].Value;
            }
        }
    }

    private static string WinSid(string name) =>
        "010500000000000515000000" + BitConverter.ToString(System.Text.Encoding.UTF8.GetBytes(name.PadRight(6)[..6])).Replace("-", "");

    // ---------- Query ----------

    private List<Dictionary<string, string>> Query(string target, string sql, CancellationToken ct)
    {
        var instance = Enter(target, sql);
        ct.ThrowIfCancellationRequested();
        var injected = instance.BeforeExec?.Invoke(sql);
        if (injected is not null) throw injected;
        if (instance.OnExec is not null) instance.OnExec(sql, ct).GetAwaiter().GetResult();

        if (FakeSqlInstance.Contains(sql, "xp_fixeddrives"))
        {
            // 产品把结果接进表变量再按自己的列名输出（扩展过程原始列名是否本地化没有保证）
            var drives = new List<Dictionary<string, string>>();
            foreach (var kv in instance.DriveFreeMB)
                drives.Add(new(StringComparer.OrdinalIgnoreCase) { ["Drive"] = kv.Key, ["MBFree"] = kv.Value });
            return drives;
        }
        if (FakeSqlInstance.Contains(sql, "msdb.dbo.backupset")) return ForeignLogBackupQuery(instance, sql);
        if (FakeSqlInstance.Contains(sql, "sys.dm_server_services"))
        {
            var accounts = new List<Dictionary<string, string>>();
            if (instance.ServiceAccountRows.Count > 0) accounts.AddRange(instance.ServiceAccountRows);
            else accounts.Add(new(StringComparer.OrdinalIgnoreCase) { ["service_account"] = instance.ServiceAccount });
            return accounts;
        }
        if (FakeSqlInstance.Contains(sql, "DB_NAME(mf.database_id)"))
            return new(instance.FileOwners);
        if (FakeSqlInstance.Contains(sql, "xp_fileexist"))
        {
            // 对端盘上有没有这个文件：按本机磁盘 + 测试显式声明的 ExistingFiles 应答
            var path = PathArgPattern.Match(sql).Groups[1].Value;
            var exists = instance.ExistingFiles.Contains(path) || File.Exists(path);
            return new() { new(StringComparer.OrdinalIgnoreCase) { ["FileExists"] = exists ? "1" : "0", ["IsDirectory"] = "0" } };
        }
        if (FakeSqlInstance.Contains(sql, "InstanceDefaultDataPath"))
            return new() { new(StringComparer.OrdinalIgnoreCase) { ["DataPath"] = @"C:\PeerData\", ["LogPath"] = @"C:\PeerLog\" } };
        if (sql.StartsWith("RESTORE FILELISTONLY", StringComparison.OrdinalIgnoreCase)) return FileListOnly(sql);
        if (sql.StartsWith("RESTORE HEADERONLY", StringComparison.OrdinalIgnoreCase))
        {
            HeaderOnly(instance, sql);
            return instance.HeaderRows ?? new List<Dictionary<string, string>>();
        }
        if (FakeSqlInstance.Contains(sql, "SELECT name, type_desc FROM sys.server_principals WHERE type IN"))
            return LoginRows(instance, null, full: false);
        if (FakeSqlInstance.Contains(sql, "server_principals WHERE name IN"))
            return LoginRows(instance, NamesOf(sql), full: false);
        if (FakeSqlInstance.Contains(sql, "sys.server_principals sp LEFT JOIN sys.sql_logins sl"))
            return LoginRows(instance, NamesOf(sql), full: true);
        if (FakeSqlInstance.Contains(sql, "sys.server_principals p"))
            return LoginRows(instance, null, full: true);
        if (FakeSqlInstance.Contains(sql, "state_desc") && FakeSqlInstance.Contains(sql, "sys.databases"))
        {
            var database = instance.Find(DbOf(sql));
            if (database is null) return new List<Dictionary<string, string>>();
            // 与真实 sys.databases 同列：state 数值（0=ONLINE，1=RESTORING）、is_read_only、state_desc 文本
            return new() { new(StringComparer.OrdinalIgnoreCase) { ["state"] = database.State == "ONLINE" ? "0" : database.State == "RESTORING" ? "1" : "4", ["is_read_only"] = database.ReadOnly ? "True" : "False", ["state_desc"] = database.State } };
        }
        return new List<Dictionary<string, string>>();
    }

    private static List<string> NamesOf(string sql) =>
        Regex.Matches(sql, @"'(?<n>[^']*)'").Cast<Match>().Select(m => m.Groups["n"].Value).ToList();

    // ---------- msdb.dbo.backupset（外部日志备份检测）----------

    /// <summary>LIKE 谓词：LIKE 或 NOT LIKE，ESCAPE 子句可有可无（转义符按谓词各自生效，不跨谓词）。</summary>
    private static readonly Regex LikePredicate = new(@"(?<not>NOT\s+)?LIKE\s+N?'((?:[^']|'')*)'(?:\s+ESCAPE\s+'(?<esc>[^'])')?", RegexOptions.Compiled);
    private static readonly Regex HoursBack = new(@"DATEADD\(hour,\s*-(\d+),\s*GETDATE\(\)\)", RegexOptions.Compiled);

    /// <summary>
    /// 按产品的查询语义求值：@own = 设备路径匹配第一个 LIKE 谓词（认本模块自己的备份）的最近一次日志备份时间，
    /// 没有则为「现在 − N 小时」；返回晚于 @own、非 COPY_ONLY 且设备满足第二个谓词（NOT LIKE，排除本模块自己的备份）的行（最近 5 条）。
    /// 每个谓词的模式与转义符各自从 SQL 文本里取，按 SQL Server LIKE 语义求值——产品写错了转义符，这里就会如实暴露后果。
    /// </summary>
    private static List<Dictionary<string, string>> ForeignLogBackupQuery(FakeSqlInstance instance, string sql)
    {
        lock (instance.HistoryLock)
        {
            if (instance.ForeignBackupRows.Count > 0) return new(instance.ForeignBackupRows);
            var dbName = DbOf(sql);
            var predicates = LikePredicate.Matches(sql).Cast<Match>().ToList();
            if (predicates.Count < 2) return new List<Dictionary<string, string>>();
            string PatternOf(Match m) => m.Groups[1].Value.Replace("''", "'");
            char EscapeOf(Match m) => m.Groups["esc"].Success ? m.Groups["esc"].Value[0] : '\0';
            var ownPattern = PatternOf(predicates[0]);
            var ownEscape = EscapeOf(predicates[0]);
            var foreignPattern = PatternOf(predicates[1]);
            var foreignEscape = EscapeOf(predicates[1]);
            var hoursBack = HoursBack.Match(sql);
            var hours = hoursBack.Success ? int.Parse(hoursBack.Groups[1].Value) : 24;

            var history = instance.LogBackupHistory.Where(h => string.Equals(h.Database, dbName, StringComparison.OrdinalIgnoreCase)).ToList();
            var ownTimes = history.Where(h => FakeSqlLike.Matches(h.Device, ownPattern, ownEscape)).Select(h => h.FinishUtc).ToList();
            var since = ownTimes.Count > 0 ? ownTimes.Max() : DateTime.UtcNow.AddHours(-hours);
            return history
                .Where(h => !h.CopyOnly && h.FinishUtc > since && !FakeSqlLike.Matches(h.Device, foreignPattern, foreignEscape))
                .OrderByDescending(h => h.FinishUtc)
                .Take(5)
                .Select(h => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["info"] = h.FinishUtc.ToString("yyyy-MM-dd HH:mm:ss") + " 由 " + h.UserName + " 备份到 " + h.Device,
                })
                .ToList();
        }
    }

    /// <summary>登录名目录行：names 为空 = 全部；full=false 只给 name/sid_hex（SID 映射查询），true 给全部字段。</summary>
    private static List<Dictionary<string, string>> LoginRows(FakeSqlInstance instance, List<string>? names, bool full)
    {
        var rows = new List<Dictionary<string, string>>();
        lock (instance.LoginLock)
        {
            foreach (var login in instance.Logins)
            {
                if (names is not null && !names.Contains(login.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["name"] = login.Name };
                if (!full)
                {
                    row["sid_hex"] = login.SidHex;
                }
                else
                {
                    row["type_desc"] = login.TypeDesc;
                    // sys.server_principals.type 数值/单字符列：S=SQL_LOGIN，U=WINDOWS_LOGIN，G=WINDOWS_GROUP
                    row["type_code"] = login.TypeDesc == "SQL_LOGIN" ? "S" : login.TypeDesc == "WINDOWS_LOGIN" ? "U" : login.TypeDesc == "WINDOWS_GROUP" ? "G" : "R";
                    row["sid_hex"] = login.SidHex;
                    row["is_disabled"] = login.Disabled ? "True" : "False";
                    row["default_database_name"] = login.DefaultDatabase;
                    row["default_language_name"] = login.DefaultLanguage;
                    row["password_hash_hex"] = login.TypeDesc == "SQL_LOGIN" ? login.PasswordHashHex : "";
                }
                rows.Add(row);
            }
        }
        return rows;
    }

    private static List<Dictionary<string, string>> FileListOnly(string sql)
    {
        var first = DiskPattern.Matches(sql).Cast<Match>().Select(m => m.Groups[1].Value).First();
        if (!File.Exists(first))
            throw new SqlServerError("fake", $"SQL 错误 3201: Cannot open backup device '{first}'. Operating system error 2(The system cannot find the file specified.)", sqlErrorNumber: 3201);
        if (!File.ReadAllText(first).StartsWith("FULL|", StringComparison.Ordinal))
            throw new SqlServerError("fake", "SQL 错误 3241: The media family on device is incorrectly formed.", sqlErrorNumber: 3241);
        var db = File.ReadAllText(first).Split('|')[3];
        return new List<Dictionary<string, string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { ["LogicalName"] = db + "_data", ["Type"] = "D" },
            new(StringComparer.OrdinalIgnoreCase) { ["LogicalName"] = db + "_log", ["Type"] = "L" },
        };
    }

    private string Scalar(string target, string sql, CancellationToken ct)
    {
        var instance = Enter(target, sql);
        ct.ThrowIfCancellationRequested();
        var database = instance.Find(DbOf(sql));
        var injected = instance.BeforeExec?.Invoke(sql);
        if (injected is not null) throw injected;
        if (FakeSqlInstance.Contains(sql, "ProductVersion")) return instance.ProductVersion;
        if (FakeSqlInstance.Contains(sql, "SERVERPROPERTY('MachineName')")) return instance.MachineName + "|" + instance.InstanceName;
        if (FakeSqlInstance.Contains(sql, "CAST(recovery_model AS int)"))
            return database is null ? "" : database.RecoveryModel == "SIMPLE" ? "3" : database.RecoveryModel == "BULK_LOGGED" ? "2" : database.RecoveryModel == "FULL" ? "1" : "";
        if (FakeSqlInstance.Contains(sql, "recovery_model_desc")) return database?.RecoveryModel ?? "";
        if (FakeSqlInstance.Contains(sql, "MAX(modify_date)")) return instance.LoginFingerprint;
        if (FakeSqlInstance.Contains(sql, "sys.dm_database_encryption_keys")) return database is { Encrypted: true } ? "1" : "0";
        if (FakeSqlInstance.Contains(sql, "SUM(size)")) return (database?.DataBytes ?? 0).ToString();
        if (FakeSqlInstance.Contains(sql, "physical_name") && FakeSqlInstance.Contains(sql, "type = 1"))
            return instance.LogFilePath;
        if (FakeSqlInstance.Contains(sql, "FilestreamConfiguredLevel")) return instance.FilestreamLevel;
        if (FakeSqlInstance.Contains(sql, "containment")) return "0";
        if (FakeSqlInstance.Contains(sql, "type = 2")) return (database?.FileStreamContainers ?? 0).ToString();
        if (FakeSqlInstance.Contains(sql, "is_filetable")) return (database?.FileTables ?? 0).ToString();
        return "";
    }

    /// <summary>备份文件内容（测试与假引擎共用）。</summary>
    public static class FakeBackupFile
    {
        /// <summary>日志链起点：上一个日志备份的末尾；全量备份的检查点之后（备份进行中或刚结束）从检查点起算。</summary>
        public static long LogChainStart(FakeSqlDatabase database) =>
            database.CheckpointLsn is long checkpoint && checkpoint > database.RestoredLsn ? checkpoint : database.RestoredLsn;

        /// <summary>日志备份：覆盖 [链起点, 当前日志末尾)。</summary>
        public static string LogText(FakeSqlDatabase database) => LogText(database, LogChainStart(database));

        /// <summary>日志备份：覆盖 [firstLsn, 当前日志末尾)。测试直接造文件时用。</summary>
        public static string LogText(FakeSqlDatabase database, long firstLsn) =>
            $"LOG|{database.FamilyGuid}|{firstLsn}|{database.Lsn}|{database.Name}";

        /// <summary>全量备份：重做起点 = 当前日志末尾。</summary>
        public static string FullText(FakeSqlDatabase database) => FullText(database, database.Lsn);

        /// <summary>全量备份：重做起点 = checkpointLsn（语句开始时的检查点）。</summary>
        public static string FullText(FakeSqlDatabase database, long checkpointLsn) =>
            $"FULL|{database.FamilyGuid}|{checkpointLsn}|{database.Name}|{new string('x', 2000)}";
    }
}
