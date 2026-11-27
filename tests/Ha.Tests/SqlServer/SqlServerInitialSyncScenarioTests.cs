using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Net.Transfer;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// SQL Server 初始全量同步的场景级测试（审计缺陷 C15/C17「场景级实测未执行」的补齐）：
/// 经 Sql 三注入点（Exec/Query/Scalar Override）+ 假传输通道，驱动真实 SqlServerSyncProvider.InitialSyncAsync
/// 全流程（不发真 SQL、不真传网络，但分片/清单/文件系统/限速门/暂停门全部真实落盘执行）。
/// 覆盖：低峰窗口外不启动、多分片备份→推送→还原、分片断点续传（只补缺片）、本地分片损毁走全量重做、
/// 片间暂停/恢复边界、登录名脚本化同步（C17 新建/幂等跳过/SID 冲突跳过/Windows 主体）。
/// SQL 语义的真实引擎验证（SELECT sys.sql_logins / CREATE LOGIN …HASHED,SID 在 2019/2022 的行为）
/// 由 build/dbtest/dbtest-mssql-docker.ps1 的 C17 段承担（与本文件的 SQL 同源）。
/// 挂 EnvSensitive 串行集合：写 HOTHA_CONFIG_DIR（NodeStateStore 落盘目录隔离）。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerInitialSyncScenarioTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-sqlseed-cfg-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-sqlseed-bak-" + Guid.NewGuid().ToString("N"));
    private readonly SqlServerSyncProvider _provider = new();
    private readonly SyncJobDefinition _job;
    private readonly FakeSql _sql = new();
    private readonly FakeTransfer _transfer = new();
    private readonly object _rec = new();

    public SqlServerInitialSyncScenarioTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        _job = new SyncJobDefinition { Id = "sqlseed-" + Guid.NewGuid().ToString("N")[..8], Kind = SyncKind.SqlServer, Name = "种子场景" };
        _job.Settings[SettingsKeys.Database] = "testdb";
        _job.Settings[SettingsKeys.BackupDir] = _dir;
        _job.Settings[SettingsKeys.SaPassword] = "pw";
        _job.Settings[SettingsKeys.PeerHost] = "peer-host";
        _job.Settings[SettingsKeys.SyncLogins] = "false"; // 种子场景关登录名，C17 场景单独打开
        _sql.Install();
        SyncRuntime.Configure(_transfer, "127.0.0.1", "TEST-A");
    }

    public void Dispose()
    {
        Sql.ExecOverride = null;
        Sql.QueryOverride = null;
        Sql.ScalarOverride = null;
        SyncRuntime.Configure(null, null, null);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        try { Directory.Delete(_cfgDir, true); } catch (IOException) { }
    }

    private List<string> ExecSqls() { lock (_rec) return new List<string>(_sql.Exec); }
    private List<string> Pushes() { lock (_rec) return new List<string>(_transfer.PushLog); }

    /// <summary>推送清单里的种子分片（按推送顺序）。清单里另有 `_hotah_*` 控制文件，不属于种子。</summary>
    private string[] SeedPushes() => Pushes().Where(p => p.StartsWith("seed_", StringComparison.Ordinal)).ToArray();

    private static string ReadText(string path) => File.ReadAllText(path);

    /// <summary>数一段 BACKUP/RESTORE 语句里的 DISK= 目标数（net48 无 string.Split(string)，统一走正则）。</summary>
    private static int DiskTargets(string sql) =>
        System.Text.RegularExpressions.Regex.Matches(sql, "DISK=").Count;

    /// <summary>构造一个必然不包含当前本地时刻的低峰窗口文本（跨零点/同日两类形态各试，逐时偏移兜底）。</summary>
    private static string WindowExcludingNow()
    {
        for (var off = 1; off <= 12; off++)
        {
            var start = DateTime.Now.AddHours(off).TimeOfDay;
            var end = DateTime.Now.AddHours(off + 1).TimeOfDay;
            var text = $"{(int)start.TotalHours:D2}:{start.Minutes:D2}-{(int)end.TotalHours:D2}:{end.Minutes:D2}";
            if (InitialSyncWindow.TryParse(text, out var w) && !w.Contains(DateTime.Now))
                return text;
        }
        throw new InvalidOperationException("找不到排除当前时刻的窗口（理论不可达）");
    }

    // ---- C15 场景 1：低峰窗口外不启动种子 ----

    [Fact]
    public async Task Seed_OutsideInitialSyncWindow_DoesNotStart()
    {
        _job.Settings[SettingsKeys.InitialSyncWindow] = WindowExcludingNow();
        var err = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.NotNull(err);
        Assert.Contains("等待低峰窗口", err);
        Assert.Empty(ExecSqls().Where(s => s.Contains("BACKUP DATABASE"))); // 未做任何重活
        Assert.Empty(Pushes());
        var st = _provider.GetStatus(_job.Id);
        Assert.Equal("Idle", st.State);
        Assert.Contains("等待低峰窗口", st.Lag);
    }

    // ---- C15 场景 2：多分片种子（备份→分批推送→多文件还原）----

    [Fact]
    public async Task Seed_ThreeStripes_BackupsPushesRestoresAll()
    {
        _job.Settings[SettingsKeys.StripeCount] = "3";
        var err = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.Null(err);

        var execs = ExecSqls();
        var backup = Assert.Single(execs.Where(s => s.Contains("BACKUP DATABASE")));
        Assert.Equal(3, DiskTargets(backup)); // 三个分片目标
        Assert.Contains("WITH INIT, CHECKSUM", backup);

        // 本地清单落地在该任务自己的子目录（每个任务的备份互不混装）；分片成功消费后即清除
        // （2026-10-25 语义收窄：跨轮复用旧快照曾把对端重基线到旧 LSN → 备侧 4305 死循环；
        // 断点续传只在「同一轮种子内」成立）
        var taskDir = BackupLayout.TaskDir(_dir, "testdb", _job.Id);
        Assert.True(Directory.Exists(taskDir), "种子产物必须落在任务子目录，不得与其它任务混装");
        Assert.True(File.Exists(Path.Combine(taskDir, "seed_manifest.txt")));
        for (var i = 1; i <= 3; i++)
            Assert.False(File.Exists(Path.Combine(taskDir, $"seed_{i:D2}.bak")), $"seed_{i:D2}.bak 成功后应清除");
        var manifest = ReadText(Path.Combine(taskDir, "seed_manifest.txt"));
        Assert.Contains("db=testdb", manifest);
        foreach (var line in new[] { "seed_01.bak ", "seed_02.bak ", "seed_03.bak " })
            Assert.Contains(line, manifest);

        // 逐片推送（3 次；推送清单里另有控制文件，只取种子分片），还原引用全部分片 + NORECOVERY/REPLACE/CHECKSUM
        Assert.Equal(new[] { "seed_01.bak", "seed_02.bak", "seed_03.bak" }, SeedPushes());
        var restore = Assert.Single(execs.Where(s => s.Contains("RESTORE DATABASE")));
        Assert.Equal(3, DiskTargets(restore));
        Assert.Contains("NORECOVERY, REPLACE, CHECKSUM", restore);
        Assert.Contains("MOVE", restore); // FILELISTONLY 逻辑名重定位

        var st = _provider.GetStatus(_job.Id);
        Assert.Equal("CaughtUp", st.State);
        Assert.True(st.InitialSyncDone);
        Assert.True(Ha.Core.Support.NodeStateStore.GetInitialSyncDone(_job.Id)); // 持久化（重启不重做种子）
    }

    // ---- C15 场景 3：断点续传——对端已有的分片不重推，也不重新备份 ----

    [Fact]
    public async Task Seed_ResumeSkipsPushedStripes_AndReusesBackup()
    {
        // 预置：上次中断现场——本地 3 片 + 清单与文件吻合；对端已有前 2 片（大小一致）。
        // 产物按任务子目录布局（见 BackupLayout）
        var taskDir = BackupLayout.TaskDir(_dir, "testdb", _job.Id);
        Directory.CreateDirectory(taskDir);
        var sizes = new[] { 1000L, 2000L, 3000L };
        var stripes = new List<SeedBackup.StripeInfo>();
        for (var i = 0; i < 3; i++)
        {
            var name = $"seed_{i + 1:D2}.bak";
            File.WriteAllBytes(Path.Combine(taskDir, name), new byte[sizes[i]]);
            stripes.Add(new SeedBackup.StripeInfo(name, sizes[i]));
        }
        File.WriteAllText(Path.Combine(taskDir, SeedBackup.ManifestFileName),
            SeedBackup.BuildManifest("testdb", stripes, DateTime.UtcNow));
        _transfer.PutPeerFile(Path.Combine(taskDir, "seed_01.bak"), sizes[0]);
        _transfer.PutPeerFile(Path.Combine(taskDir, "seed_02.bak"), sizes[1]);

        var err = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.Null(err);

        Assert.Empty(ExecSqls().Where(s => s.Contains("BACKUP DATABASE"))); // 复用中断备份，绝不重备
        Assert.Equal(new[] { "seed_03.bak" }, SeedPushes()); // 只补缺失的第 3 片
        var restore = Assert.Single(ExecSqls(), s => s.Contains("RESTORE DATABASE"));
        Assert.Equal(3, DiskTargets(restore)); // 还原仍需全部分片
    }

    // ---- C15 场景 4：本地分片损毁（清单不符）→ 安全方向走全量重备份并全部重推 ----

    [Fact]
    public async Task Seed_LocalStripeCorrupted_RestartsWithFreshBackup()
    {
        _job.Settings[SettingsKeys.StripeCount] = "3";
        // 预置现场按任务子目录布局——只有这样才会走到「清单与本地分片不吻合」这条分支，
        // 而不是因为找不到清单而简单地当作「从未备份过」
        var taskDir = BackupLayout.TaskDir(_dir, "testdb", _job.Id);
        Directory.CreateDirectory(taskDir);
        var stripes = new List<SeedBackup.StripeInfo>();
        for (var i = 1; i <= 3; i++)
        {
            var name = $"seed_{i:D2}.bak";
            File.WriteAllBytes(Path.Combine(taskDir, name), new byte[i * 1024]);
            stripes.Add(new SeedBackup.StripeInfo(name, i * 1024));
        }
        File.WriteAllText(Path.Combine(taskDir, SeedBackup.ManifestFileName),
            SeedBackup.BuildManifest("testdb", stripes, DateTime.UtcNow));
        // 损毁：清单写 9999，实际文件被截断/换代 → 不吻合
        File.WriteAllBytes(Path.Combine(taskDir, "seed_02.bak"), new byte[100]);
        _transfer.PutPeerFile(Path.Combine(taskDir, "seed_01.bak"), 1024); // 对端旧片不得被复用（内容可能已换代）

        var err = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.Null(err);

        Assert.Contains(ExecSqls(), s => s.Contains("BACKUP DATABASE")); // 全量重备份
        Assert.Equal(new[] { "seed_01.bak", "seed_02.bak", "seed_03.bak" }, SeedPushes()); // 全部重推
    }

    // ---- C15 场景 5：片间暂停/恢复（分批执行边界的真实语义）----
    // DBS-10：种子进行中点「暂停」不得把调用方（引擎）挂住——立即返回「已暂停」，
    // 状态如实显示；恢复后从头执行种子并完成。

    [Fact]
    public async Task Seed_PausesImmediately_WhenPaused_AndResumesFromThere()
    {
        _job.Settings[SettingsKeys.StripeCount] = "3";
        await _provider.StopAsync(_job); // pause（产品语义：pause→StopAsync 置暂停门）

        var paused = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.NotNull(paused);                                   // 未完成种子
        Assert.Contains("已暂停", paused);                         // 原因如实返回给调用方（不再阻塞等待恢复）
        Assert.Equal("Paused", _provider.GetStatus(_job.Id).State);
        Assert.Empty(Pushes());                                   // 一片都没推

        await _provider.StartAsync(_job, NodeRole.Primary, CancellationToken.None); // resume 放行
        Assert.Null(await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None));
        Assert.Equal(new[] { "seed_01.bak", "seed_02.bak", "seed_03.bak" }, SeedPushes()); // 三片全部推出
        Assert.Equal("CaughtUp", _provider.GetStatus(_job.Id).State);
        await _provider.StopAsync(_job); // 收尾停循环
    }

    // ---- C17 场景：登录名脚本化同步（种子完成后顺带执行）----

    [Fact]
    public async Task Seed_SyncLogins_CreatesMissing_SkipsSameSid_WarnsOnConflict()
    {
        _job.Settings[SettingsKeys.SyncLogins] = "true";
        _sql.LocalLogins = new List<Dictionary<string, string>>
        {
            Row("app_user", "SQL_LOGIN", "A1B2C3", "DEADBEEF", "0", "testdb", "简体中文"),
            Row("sa", "SQL_LOGIN", "0100", "00FF", "0", "master", ""),
            Row("legacy_app", "SQL_LOGIN", "0xB2", "AA11", "0", "", ""), // 0xB2 非 hex（带 0x 前缀）→ 不可脚本化
            Row("conflict_app", "SQL_LOGIN", "ABCD", "1122", "0", "", ""), // 可脚本化，但对端同名异 SID
            Row(@"WINDOM\users", "WINDOWS_GROUP", "CCDD", "", "0", "", ""),
        };
        _sql.PeerExistingLogins = new List<Dictionary<string, string>>
        {
            Row("sa", "SQL_LOGIN", "0100", "", "0", "", ""),           // 同名同 SID → 幂等跳过
            Row("conflict_app", "SQL_LOGIN", "7777", "", "0", "", ""), // 同名异 SID → 冲突跳过（不动对端）
        };

        var err = await _provider.InitialSyncAsync(_job, NodeRole.Primary, CancellationToken.None);
        Assert.Null(err);

        var execs = ExecSqls();
        Assert.Contains(execs, s => s.Contains(
            "CREATE LOGIN [app_user] WITH PASSWORD = 0xDEADBEEF HASHED, SID = 0xA1B2C3, CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [testdb], DEFAULT_LANGUAGE = [简体中文]"));
        Assert.Contains(execs, s => s.Trim() == "CREATE LOGIN [WINDOM\\users] FROM WINDOWS");
        Assert.Empty(execs.Where(s => s.Contains("CREATE LOGIN [sa]"))); // 绝不动对端已有密码
        Assert.Empty(execs.Where(s => s.Contains("CREATE LOGIN [legacy_app]"))); // 冲突留人工

        var st = _provider.GetStatus(_job.Id);
        Assert.Contains("新建 2，已存在跳过 1，SID 冲突跳过 1，失败 1", st.Lag); // 失败 1=不可脚本化的 legacy_app（hex 非法）
    }

    private static Dictionary<string, string> Row(string name, string type, string sid, string hash,
        string disabled, string defaultDb, string defaultLang) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["name"] = name, ["type_desc"] = type, ["sid_hex"] = sid, ["is_disabled"] = disabled,
        ["default_database_name"] = defaultDb, ["default_language_name"] = defaultLang,
        ["password_hash_hex"] = hash,
    };

    // ---- 测试替身 ----

    /// <summary>假 SQL：三注入点全装；BACKUP 按 DISK= 目标真实落盘模拟文件产物；查询按语句特征路由到夹具。</summary>
    private sealed class FakeSql
    {
        public readonly List<string> Exec = new();
        public List<Dictionary<string, string>> LocalLogins { get; set; } = new();
        public List<Dictionary<string, string>> PeerExistingLogins { get; set; } = new();

        public void Install()
        {
            Sql.ExecOverride = (target, cs, sql, ct) =>
            {
                lock (Exec) Exec.Add(sql);
                if (sql.Contains("BACKUP DATABASE"))
                {
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(sql, @"DISK=N?'([^']+)'"))
                        File.WriteAllBytes(m.Groups[1].Value, Enumerable.Repeat((byte)'B', 4096).ToArray());
                }
                return Task.FromResult(0);
            };
            Sql.QueryOverride = (target, cs, sql, ct) => Task.FromResult(Route(sql));
            Sql.ScalarOverride = (target, cs, sql, ct) =>
                Task.FromResult(sql.Contains("MAX(modify_date)") ? "4|2026-10-15T10:00:00" : "");
        }

        private List<Dictionary<string, string>> Route(string sql)
        {
            if (sql.Contains("RESTORE FILELISTONLY"))
                return new List<Dictionary<string, string>>
                {
                    new(StringComparer.OrdinalIgnoreCase) { ["LogicalName"] = "testdb_data", ["Type"] = "D" },
                    new(StringComparer.OrdinalIgnoreCase) { ["LogicalName"] = "testdb_log", ["Type"] = "L" },
                };
            if (sql.Contains("InstanceDefaultDataPath"))
                return new List<Dictionary<string, string>>
                {
                    new(StringComparer.OrdinalIgnoreCase) { ["DataPath"] = @"C:\PeerData\", ["LogPath"] = @"C:\PeerLog\" },
                };
            if (sql.Contains("server_principals WHERE name IN"))
                return PeerExistingLogins; // 对端已有登录名（sid_hex 字段被 ParseSidMap 消费）
            if (sql.Contains("sys.server_principals p"))
                return LocalLogins; // 主侧登录名目录（SelectLoginsSql）
            return new List<Dictionary<string, string>>();
        }
    }

    /// <summary>假传输（SQL 种子路径用到的最小面）：推送记录、stat 按字节数应答（断点续传判据）、list/delete 支撑 Purge。</summary>
    private sealed class FakeTransfer : ISyncTransfer, IEnhancedSyncTransfer
    {
        private readonly Dictionary<string, long> _peerSizes = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> PushLog = new();

        public void PutPeerFile(string path, long size) => _peerSizes[Path.GetFullPath(path)] = size;

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) =>
            throw new NotSupportedException("种子场景测试未使用");

        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
        {
            PushLog.Add(Path.GetFileName(remotePath));
            _peerSizes[Path.GetFullPath(remotePath)] = new FileInfo(localPath).Length;
            return Task.CompletedTask;
        }

        public Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
            Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
            long resumeFrom = 0)
        {
            PushLog.Add(Path.GetFileName(remotePath));
            _peerSizes[Path.GetFullPath(remotePath)] = new FileInfo(localPath).Length;
            return Task.CompletedTask;
        }

        public Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<Ha.Net.Transfer.PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct)
            => Task.FromResult<Ha.Net.Transfer.PeerPartStat?>(null);

        public Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct) => Task.CompletedTask;

        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct) =>
            Task.FromResult(_peerSizes.TryGetValue(Path.GetFullPath(remotePath), out var size)
                ? new RemoteFileInfo(Path.GetFullPath(remotePath), false, size, DateTime.UtcNow)
                : null);

        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            var root = Path.GetFullPath(remoteDir);
            return Task.FromResult(_peerSizes
                .Where(kv => kv.Key.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                .Select(kv => new RemoteFileInfo(kv.Key, false, kv.Value, DateTime.UtcNow))
                .ToList());
        }

        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
        {
            _peerSizes.Remove(Path.GetFullPath(remotePath));
            return Task.CompletedTask;
        }

        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) => Task.CompletedTask;
    }
}
