using System.Collections.Concurrent;
using System.Security.Cryptography;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Net.Transfer;
using Ha.Sync.SqlServer;

namespace Ha.Tests;

/// <summary>
/// 假的跨节点传输通道。生产环境里两节点的任务目录是同一个路径字符串；测试里两个「节点」各用不同的本地目录，
/// 所以按前缀映射：A 目录下的远端路径落到 B 的目录，反之亦然。所有远端文件操作真实读写映射后的本地文件。
/// 故障注入：Online=false 全部失败；BeforeOp(path) 对指定路径抛异常（如删除失败、列目录失败）。
/// </summary>
public sealed class FakePeerTransfer : ISyncTransfer, IEnhancedSyncTransfer
{
    private readonly List<(string From, string To)> _map = new();
    public volatile bool Online = true;
    public readonly ConcurrentQueue<string> Ops = new();
    public Func<string, Exception?>? BeforeOp;

    public void Map(string from, string to)
    {
        lock (_map) _map.Add((from.TrimEnd('\\'), to.TrimEnd('\\')));
    }

    public void Unmap(string from, string to)
    {
        lock (_map) _map.RemoveAll(m => m.From == from.TrimEnd(Path.DirectorySeparatorChar) && m.To == to.TrimEnd(Path.DirectorySeparatorChar));
    }

    public List<string> Pushed() => Ops.Where(o => o.StartsWith("push ") || o.StartsWith("push-stream "))
        .Select(o => o[(o.IndexOf(' ') + 1)..]).ToList();

    private string Local(string remotePath)
    {
        lock (_map)
        {
            foreach (var (from, to) in _map)
            {
                if (remotePath.StartsWith(from + @"\", StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(to, remotePath[(from.Length + 1)..]);
                if (string.Equals(remotePath.TrimEnd('\\'), from, StringComparison.OrdinalIgnoreCase))
                    return to;
            }
        }
        return remotePath;
    }

    private void Enter(string op, string remotePath)
    {
        if (!Online) throw new IOException("对端传输通道不可用");
        var failure = BeforeOp?.Invoke(remotePath);
        if (failure is not null) throw failure;
        Ops.Enqueue(op + " " + remotePath);
    }

    public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
    {
        Enter("pull", remotePath);
        return Task.FromResult<Stream>(File.OpenRead(Local(remotePath)));
    }

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
    {
        Enter("push", remotePath);
        var target = Local(remotePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(localPath, target, true);
        return Task.CompletedTask;
    }

    public Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom = 0)
    {
        Enter("push-stream", remotePath);
        var target = Local(remotePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // 宿主机的实时防病毒会短暂独占刚生成的文件：读端遇到共享冲突稍等重试（真实通道由主循环下一轮重推）
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(localPath, target, true);
                return Task.CompletedTask;
            }
            catch (IOException) when (attempt < 20)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }

    public async Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct)
    {
        Enter("hash", remotePath);
        var local = Local(remotePath);
        if (!File.Exists(local)) return null;
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(local);
        // SHA256.ComputeHashAsync 为 netcore API，net4x 轨用同步重载
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    public Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct) => Task.FromResult<PeerPartStat?>(null);

    public Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct) => Task.CompletedTask;

    public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Enter("stat", remotePath);
        var local = Local(remotePath);
        return Task.FromResult(File.Exists(local)
            ? new RemoteFileInfo(remotePath, false, new FileInfo(local).Length, File.GetLastWriteTimeUtc(local))
            : null);
    }

    public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        Enter("list", remoteDir);
        var local = Local(remoteDir);
        if (!Directory.Exists(local)) return Task.FromResult(new List<RemoteFileInfo>());
        return Task.FromResult(Directory.EnumerateFiles(local)
            .Select(f => new RemoteFileInfo(Path.Combine(remoteDir.TrimEnd('\\'), Path.GetFileName(f)), false, new FileInfo(f).Length, File.GetLastWriteTimeUtc(f)))
            .ToList());
    }

    public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
    {
        Enter("delete", remotePath);
        var local = Local(remotePath);
        if (File.Exists(local)) File.Delete(local);
        return Task.CompletedTask;
    }

    public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
    {
        Enter("mkdir", remoteDir);
        Directory.CreateDirectory(Local(remoteDir));
        return Task.CompletedTask;
    }
}

/// <summary>一个「节点」：自己的备份根目录、假实例、对端主机名。任务定义两节点共享（同一份 Settings）。</summary>
public sealed class FakeSqlNode
{
    public FakeSqlNode(string name, string instance, string peerHost, string backupDir, FakeSqlInstance db, string configDir)
    {
        Name = name;
        Instance = instance;
        PeerHost = peerHost;
        BackupDir = backupDir;
        Db = db;
        ConfigDir = configDir;
        Directory.CreateDirectory(configDir);
    }

    public string Name { get; }
    public string Instance { get; }
    public string PeerHost { get; }
    public string BackupDir { get; }
    public FakeSqlInstance Db { get; }
    public string ConfigDir { get; }

    public string JobId => "job-" + Name;

    public string PeerDataSource => Ha.Sync.SqlServer.ConnString.PeerDataSource(PeerHost, Instance);

    public string TaskDir(string database = "appdb") => BackupLayout.TaskDir(BackupDir, database, JobId);

    public SyncJobDefinition Job(string database = "appdb", Action<SyncJobDefinition>? configure = null)
    {
        var job = new SyncJobDefinition
        {
            Id = JobId,
            Kind = SyncKind.SqlServer,
            Name = "sql-" + Name,
            Settings = new Dictionary<string, string>
            {
                [SettingsKeys.Database] = database,
                [SettingsKeys.BackupDir] = BackupDir,
                [SettingsKeys.Instance] = Instance,
                [SettingsKeys.PeerHost] = PeerHost,
                [SettingsKeys.SyncLogins] = "false",
                [SettingsKeys.LoginSyncIntervalSec] = "1",
            },
        };
        configure?.Invoke(job);
        return job;
    }

    public List<string> LogBackups() =>
        Directory.Exists(TaskDir())
            ? Directory.EnumerateFiles(TaskDir()).Select(Path.GetFileName).Where(Ha.Sync.SqlServer.LogBackupFile.IsLogBackup).ToList()
            : new List<string>();

    /// <summary>应用游标标记的第一行（文件名）；第二行若有是来源标记（source=local=本机降级时自己声明的旧链末尾）。</summary>
    public string ReadMarker() => File.Exists(Path.Combine(TaskDir(), BackupLayout.AppliedMarkerFileName))
        ? File.ReadAllLines(Path.Combine(TaskDir(), BackupLayout.AppliedMarkerFileName))[0].Trim() : "";

    public void WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(TaskDir(), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}

/// <summary>
/// SQL Server Provider 离线测试的环境基类：临时根目录、HOTHA_CONFIG_DIR 指向临时目录（Dispose 时还原成原值，不置 null）、
/// 假 SQL 引擎与假传输通道、事件捕获。两个节点在同一进程内模拟：调用某个节点的 Provider 方法时用 As(node, …)
/// 把配置目录切到该节点（节点状态文件各归各），连接按目标名路由到各节点的假实例。
/// </summary>
[Collection("EnvSensitive")]
public abstract class SqlServerEnvBase : IDisposable
{
    private readonly string? _oldConfigDir;
    private readonly List<(string Level, string Message)> _events = new();
    private readonly List<FakeSqlNode> _nodes = new();
    private string? _defaultPeerRoot;

    protected SqlServerEnvBase()
    {
        Root = Path.Combine(Path.GetTempPath(), "hotha-sqltest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "cfg-default"));
        _oldConfigDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", Path.Combine(Root, "cfg-default"));
        RestoreStatics();
        SqlServerSyncProvider.TcpProbeOverride = (_, _) => true; // 假环境里对端主机名不可解析：TCP 探测默认视为可达
        Engine.Attach();
        SyncRuntime.Configure(Transfer, null, Environment.MachineName);
        EventSink.OnEvent += Capture;
        DefaultPeer = new FakeSqlInstance("peer-default");
    }

    protected readonly string Root;
    protected readonly SqlServerFakeEngine Engine = new();
    protected readonly FakePeerTransfer Transfer = new();
    protected readonly SqlServerSyncProvider Provider = new();
    /// <summary>单节点测试里「对端实例」的默认替身（没有第二个节点时使用）。</summary>
    protected FakeSqlInstance DefaultPeer;

    private static void RestoreStatics()
    {
        SqlServerSyncProvider.SiblingTasksOverride = null;
        SqlServerSyncProvider.DriveSpaceOverride = null;
        SqlServerSyncProvider.LocalAddressesOverride = null;
        SqlServerSyncProvider.LocalAddressCollectOverride = null;
        SqlServerSyncProvider.SeedAbortWaitCeiling = TimeSpan.FromMinutes(10);
        SqlServerSyncProvider.MinReseedInterval = TimeSpan.FromMinutes(10);
        SqlServerSyncProvider.SeedBackoffFloor = TimeSpan.FromMinutes(1);
        SqlServerSyncProvider.SeedBackoffCeiling = TimeSpan.FromMinutes(30);
        SqlServerSyncProvider.EventEmitInterval = TimeSpan.FromMinutes(5);
        SqlServerSyncProvider.StandbyDbStateRefresh = TimeSpan.FromSeconds(30);
        SqlServerSyncProvider.StandbyPollInterval = TimeSpan.FromSeconds(2);
        SqlServerSyncProvider.LagAnchorDelay = TimeSpan.FromSeconds(30);
        SqlServerSyncProvider.PromoteRetryInterval = TimeSpan.FromSeconds(10);
        SqlServerSyncProvider.ReseedingFlagMaxAge = TimeSpan.FromHours(2);
        SqlServerSyncProvider.TcpProbeOverride = null;
    }

    public virtual void Dispose()
    {
        EventSink.OnEvent -= Capture;
        SqlServerFakeEngine.Detach();
        SyncRuntime.Configure(null, null, null);
        RestoreStatics();
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldConfigDir);
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Capture(string level, string message) { lock (_events) _events.Add((level, message)); }

    protected List<(string Level, string Message)> Events() { lock (_events) return _events.ToList(); }

    protected List<string> Errors() => Events().Where(e => e.Level == "ERROR").Select(e => e.Message).ToList();
    protected List<string> Warns() => Events().Where(e => e.Level == "WARN").Select(e => e.Message).ToList();

    /// <summary>
    /// 建一个节点：备份根目录与配置目录在临时根下。第二个节点自动与第一个节点互为对端（连接目标与传输路径双向映射）。
    /// </summary>
    protected FakeSqlNode Node(string name, string instance = "A", string peerHost = "peer-host", string database = "appdb",
        bool withFullBackup = true, string productVersion = "16.0.1000.6")
    {
        var db = new FakeSqlInstance(instance) { ProductVersion = productVersion };
        db.Database(database, withFullBackup);
        var node = new FakeSqlNode(name, instance, peerHost, Path.Combine(Root, name, "sqlbk"), db, Path.Combine(Root, name, "cfg"));
        Engine.Map("本机实例 " + instance, db);
        if (_nodes.Count == 0)
        {
            // 第一个节点：对端连接落到默认替身实例，对端路径落到独立的 peer 目录
            Engine.Map("对端实例 " + node.PeerDataSource, DefaultPeer);
            _defaultPeerRoot = Path.Combine(Root, "peer-of-" + name);
            Transfer.Map(node.BackupDir, _defaultPeerRoot);
        }
        else
        {
            // 成对后撤掉单节点时的默认对端映射（它排在前面会抢先匹配）
            if (_defaultPeerRoot is not null)
            {
                Transfer.Unmap(_nodes[0].BackupDir, _defaultPeerRoot);
                Engine.Unmap("对端实例 " + _nodes[0].PeerDataSource);
                _defaultPeerRoot = null;
            }
            foreach (var other in _nodes)
            {
                Engine.Map("对端实例 " + Ha.Sync.SqlServer.ConnString.PeerDataSource(node.PeerHost, node.Instance), other.Db);
                Engine.Map("对端实例 " + Ha.Sync.SqlServer.ConnString.PeerDataSource(other.PeerHost, other.Instance), db);
            }
        }
        _nodes.Add(node);
        return node;
    }

    /// <summary>单节点测试：把对端的连接目标指到指定假实例（替换默认替身）。</summary>
    protected FakeSqlInstance PeerInstanceIs(FakeSqlInstance instance)
    {
        DefaultPeer = instance;
        foreach (var node in _nodes.Take(1)) Engine.Map("对端实例 " + node.PeerDataSource, instance);
        return instance;
    }

    /// <summary>单节点测试的默认对端实例。</summary>
    protected FakeSqlInstance StandardPeer() => PeerInstanceIs(new FakeSqlInstance("peer"));

    /// <summary>等待条件成立（轮询 50ms）；超时返回 false。</summary>
    protected static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return condition();
    }

    protected static FakeSqlDatabase DbOf(FakeSqlNode node, string database = "appdb") =>
        node.Db.Find(database) ?? throw new InvalidOperationException(database + " 不存在于 " + node.Name);

    /// <summary>
    /// 主备成对拉起：A 做种子推到 B，两侧循环启动（主侧日志备份间隔 intervalSec 秒，备侧 2s 轮询）。
    /// 备机初始没有库（种子还原后才有）。
    /// </summary>
    protected async Task<(FakeSqlNode A, FakeSqlNode B)> PairAsync(
        string primaryVersion = "16.0.1000.6", string standbyVersion = "16.0.1000.6", int intervalSec = 1, string database = "appdb")
    {
        var a = Node("A", "A", "B-host", database: database, productVersion: primaryVersion);
        var b = Node("B", "B", "A-host", withFullBackup: false, database: database, productVersion: standbyVersion);
        b.Db.Databases.Clear();
        var jobA = a.Job(database, j => j.Settings[SettingsKeys.LogBackupIntervalSec] = intervalSec.ToString());
        var jobB = b.Job(database);
        LinkTaskDirs(a, b, database); // 两侧任务 Id 不同、任务目录名不同：按任务目录一一对应（生产里两节点任务 Id 相同，路径本来就一致）
        var seedError = await Provider.InitialSyncAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
        Assert.True(seedError is null, "成对拉起时种子失败：" + seedError);
        await Provider.StartAsync(jobA, NodeRole.Primary, CancellationToken.None).ConfigureAwait(false);
        await Provider.StartAsync(jobB, NodeRole.Standby, CancellationToken.None).ConfigureAwait(false);
        return (a, b);
    }

    private void LinkTaskDirs(FakeSqlNode a, FakeSqlNode b, string database)
    {
        var dirA = BackupLayout.TaskDir(a.BackupDir, database, a.JobId);
        var dirB = BackupLayout.TaskDir(b.BackupDir, database, b.JobId);
        Transfer.Unmap(a.BackupDir, _defaultPeerRoot ?? Path.Combine(Root, "peer-of-" + a.Name));
        _defaultPeerRoot = null;
        Transfer.Map(dirA, dirB);
        Transfer.Map(dirB, dirA);
    }

    /// <summary>备侧写到状态文件里的健康状况关键字（seeded / catching_up / caught_up / broken / not_restoring / absent）；没有文件返回空串。</summary>
    protected static string PeerStatus(FakeSqlNode node, string database = "appdb")
    {
        var path = Path.Combine(node.TaskDir(database), BackupLayout.PeerStateFileName);
        if (!File.Exists(path)) return "";
        // 状态文件里的关键字（seeded / catching_up / caught_up / broken / not_restoring / absent），不是枚举名
        var line = File.ReadAllLines(path).FirstOrDefault(l => l.StartsWith("status=", StringComparison.Ordinal));
        return line is null ? "" : line[7..].Trim();
    }

    protected static string ReadText(FakeSqlNode node, string fileName, string database = "appdb")
    {
        var path = Path.Combine(node.TaskDir(database), fileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    /// <summary>造一个日志备份文件（内容是合法的日志链区间），返回文件名。</summary>
    protected static string PlantLogBackup(FakeSqlNode node, string family, long firstLsn, long lastLsn, string? fileName = null, string sub = "", string database = "appdb")
    {
        var name = fileName ?? Ha.Sync.SqlServer.LogBackupFile.NameAfter(DateTime.UtcNow, Ha.Sync.SqlServer.LogBackupFile.Newest(Directory.Exists(node.TaskDir(database)) ? Directory.EnumerateFiles(node.TaskDir(database)) : Array.Empty<string>()) ?? "");
        var path = Path.Combine(node.TaskDir(database), sub, name);
        // 静默覆盖会把「上一个文件」换成别的内容，制造出看似莫名其妙的断链：撞名直接报错
        if (File.Exists(path)) throw new InvalidOperationException("PlantLogBackup 撞名：" + path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"LOG|{family}|{firstLsn}|{lastLsn}|{database}");
        return name;
    }

    /// <summary>在节点的备份根目录（旧版平铺位置）造一个文件。</summary>
    protected static void PlantFlat(FakeSqlNode node, string fileName, string content)
    {
        Directory.CreateDirectory(node.BackupDir);
        File.WriteAllText(Path.Combine(node.BackupDir, fileName), content);
    }
}