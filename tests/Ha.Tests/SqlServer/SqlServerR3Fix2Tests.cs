using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核（db-b2）P2/P3 缺陷的回归：续传素材跨保留期（R3S-06）、全量备份/还原的命令超时（R3S-07）、
/// 追赶与备侧循环的互斥（R3S-08）、还原目标文件占用（R3S-09）、登录名同步的 sa 与密码策略（R3S-10）、
/// 共用目录下有清单的旧版归入（R3S-11）、本机声明的应用游标（R3S-13）、自引用判定的 IPv6 与实例身份（R3S-14）、
/// 残留临时文件与人工清理提示（R3S-15）、重种子后的健康状况（R3S-16），以及 *_desc 文本列不可依赖时的数值列判定。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerR3Fix2Tests : SqlServerEnvBase
{
    // ---------- R3S-06 ----------

    [Fact]
    public async Task ResumeMaterials_StayFreshWhileTheSeedWaits_SoResumingSkipsTheFullBackup()
    {
        // 种子被暂停/等窗口期间引擎每分钟重入一次：续传素材在这里「保鲜」，主循环的保留期清理不会把它们按旧文件回收
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Directory.CreateDirectory(a.TaskDir());
        var stripes = new List<SeedBackup.StripeInfo>();
        foreach (var (name, size) in new[] { ("seed_01.bak", 100L), ("seed_02.bak", 120L) })
        {
            // 合法的全量备份内容（假引擎还原时会校验介质头）
            File.WriteAllText(Path.Combine(a.TaskDir(), name), SqlServerFakeEngine.FakeBackupFile.FullText(DbOf(a)).Substring(0, (int)size));
            stripes.Add(new SeedBackup.StripeInfo(name, size));
        }
        var manifest = Path.Combine(a.TaskDir(), SeedBackup.ManifestFileName);
        File.WriteAllText(manifest, SeedBackup.BuildManifest("appdb", stripes, DateTime.UtcNow));
        var twoDaysAgo = DateTime.UtcNow.AddDays(-2);
        foreach (var path in new[] { manifest, Path.Combine(a.TaskDir(), "seed_01.bak"), Path.Combine(a.TaskDir(), "seed_02.bak") })
            File.SetLastWriteTimeUtc(path, twoDaysAgo);
        await Provider.StopAsync(job); // 暂停同步

        var paused = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.Contains("已暂停", paused);

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None); // 恢复：主循环先跑起来，reconcile 稍后才重入种子
        Assert.True(await UntilAsync(() => a.Db.Sql().Count(s => s.StartsWith("BACKUP LOG", StringComparison.Ordinal)) >= 3), "主循环没有运行");
        var resumed = await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
        await Provider.StopAsync(job);

        Assert.Null(resumed);
        Assert.DoesNotContain(a.Db.Sql(), s => s.StartsWith("BACKUP DATABASE", StringComparison.Ordinal)); // 续传成立：没有重做全量备份
        Assert.Equal(2, Transfer.Pushed().Count(p => Path.GetFileName(p).StartsWith("seed_", StringComparison.Ordinal)));
    }

    // ---------- R3S-07 ----------

    [Theory]
    [InlineData("BACKUP DATABASE [appdb] TO DISK=N'D:\\b\\seed_01.bak' WITH INIT, CHECKSUM, COMPRESSION", 86400)]
    [InlineData("BACKUP DATABASE [appdb] TO DISK=N'D:\\b\\seed_01.bak' WITH INIT, CHECKSUM", 86400)]
    [InlineData("RESTORE DATABASE [appdb] FROM DISK=N'D:\\b\\seed_01.bak' WITH NORECOVERY, REPLACE, CHECKSUM, MOVE N'x' TO N'C:\\d\\x.mdf'", 86400)]
    [InlineData("RESTORE DATABASE [appdb] WITH RECOVERY", 86400)]
    [InlineData("  RESTORE DATABASE [appdb] WITH RECOVERY", 86400)]
    [InlineData("BACKUP LOG [appdb] TO DISK=N'D:\\b\\log.trn' WITH CHECKSUM", 3600)]
    [InlineData("RESTORE LOG [appdb] FROM DISK=N'D:\\b\\log.trn' WITH NORECOVERY", 3600)]
    [InlineData("RESTORE FILELISTONLY FROM DISK=N'D:\\b\\seed_01.bak'", 3600)]
    [InlineData("SELECT state, is_read_only, state_desc FROM sys.databases WHERE name = N'appdb'", 3600)]
    public void CommandTimeout_FullBackupAndRestoreUseTheDayLongCeiling_EverythingElseOneHour(string sql, int expectedSeconds) =>
        Assert.Equal(expectedSeconds, Sql.CommandTimeoutOf(sql));

    // ---------- R3S-08 ----------

    [Fact]
    public async Task CatchUpWhileTheStandbyLoopIsRunning_NeverRestoresTheSameFileTwiceInParallel()
    {
        var (a, b) = await PairAsync();
        var standby = DbOf(b);
        try
        {
            DbOf(a).Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
            var cursor = b.ReadMarker();
            string? last = cursor;
            var lsn = standby.RestoredLsn;
            for (var i = 0; i < 6; i++)
            {
                last = PlantLogBackup(b, standby.FamilyGuid, lsn, lsn + 1000);
                lsn += 1000;
            }
            b.WriteFile(BackupLayout.PushedWatermarkFileName, last!);

            var inFlight = 0;
            var maxInFlight = 0;
            b.Db.OnExec = async (sql, ct) =>
            {
                if (!sql.StartsWith("RESTORE LOG", StringComparison.Ordinal)) return;
                var now = Interlocked.Increment(ref inFlight);
                int seen;
                do { seen = Volatile.Read(ref maxInFlight); } while (now > seen && Interlocked.CompareExchange(ref maxInFlight, now, seen) != seen);
                try { await Task.Delay(250, ct); }
                finally { Interlocked.Decrement(ref inFlight); }
            };

            await Provider.StartAsync(b.Job(), NodeRole.Standby, CancellationToken.None); // 备侧循环在跑
            var caughtUp = await Provider.CatchUpAsync(b.Job(), TimeSpan.FromSeconds(20), CancellationToken.None);
            await Provider.StopAsync(b.Job());
            b.Db.OnExec = null;

            Assert.True(caughtUp);
            Assert.Equal(1, Volatile.Read(ref maxInFlight)); // 同一时刻只有一个 RESTORE LOG 在飞
            Assert.Equal(last, b.ReadMarker());
            Assert.Equal(lsn, standby.RestoredLsn);
            Assert.Null(Provider.GetStatus(b.JobId).LastError);
        }
        finally
        {
            b.Db.OnExec = null;
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    // ---------- R3S-09 ----------

    [Fact]
    public async Task SeedRefusesToOverwritePeerFilesOwnedByAnotherDatabase()
    {
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = StandardPeer();
        Directory.CreateDirectory(Path.Combine(Root, "peer-of-A", Path.GetFileName(a.TaskDir())));
        peer.FileOwners.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["path"] = @"c:\peerdata\appdb.mdf", ["owner"] = "legacy_appdb",
        });

        var error = await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None);

        Assert.Contains("已被别的数据库占用", error);
        Assert.Contains("legacy_appdb", error);
        Assert.DoesNotContain(Engine.AllSql(), s => s.StartsWith("RESTORE DATABASE"));
    }

    [Fact]
    public async Task SeedRefusesToOverwriteUnownedLeftoverFilesOnThePeer_ButAllowsItsOwnPreviousSeed()
    {
        SqlServerSyncProvider.SeedBackoffFloor = TimeSpan.Zero; // 两次种子之间不测退避
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = StandardPeer();
        peer.ExistingFiles.Add(@"C:\PeerData\appdb.mdf"); // 分离旧库后留在默认数据目录里的文件

        var error = await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None);
        Assert.Contains("不属于任何数据库的同名文件", error);
        Assert.Contains(@"C:\PeerData\appdb.mdf", error);
        Assert.DoesNotContain(Engine.AllSql(), s => s.StartsWith("RESTORE DATABASE"));

        // 目标文件属于本库上一次种子的：重新种子本来就要覆盖它，不算冲突
        peer.ExistingFiles.Clear();
        peer.FileOwners.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["path"] = @"c:\peerdata\appdb.mdf", ["owner"] = "appdb",
        });
        Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None));
        Assert.Contains(peer.Sql(), s => s.StartsWith("RESTORE DATABASE"));
    }

    // ---------- R3MS-04（cleanup 轮） ----------

    [Fact]
    public async Task SeedPathComparison_FoldsCaseOnlyInCSharp_NotViaSqlServerLOWER()
    {
        // R3MS-04：物理路径的大小写折叠只允许在一处发生。SQL 侧 LOWER 按实例排序规则折叠（Turkish_CI 把 I 折成 ı），
        // 与 C# 的 Invariant 口径不一致时，非 ASCII 路径下本库自己的文件会被判成「无主孤儿」而拒绝种子（宁拒方向）。
        // 统一口径：master_files 原样取回，折叠集中在 NormalizePhysicalPath（本用例的行为断言守护 C# 侧归一不丢）。
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = StandardPeer();
        // 盘上有上一次种子留下的文件（与 MOVE 目标同路径），实例登记的大小写与之不同：属于本库，不得判孤儿
        peer.ExistingFiles.Add(@"C:\PeerData\appdb.mdf");
        peer.FileOwners.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["path"] = @"C:\PEERDATA\APPDB.MDF", ["owner"] = "appdb",
        });

        Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None));
        Assert.Contains(peer.Sql(), s => s.StartsWith("RESTORE DATABASE"));

        // 口径守卫：master_files 查询不再依赖 SQL 侧 LOWER 折叠（它是两侧口径分歧的根源）
        Assert.DoesNotContain(Engine.AllSql(), s => s.Contains("DB_NAME(mf.database_id)") && s.Contains("LOWER"));
    }

    // ---------- R3S-10 ----------

    [Fact]
    public void AlterLoginSql_SaIsNeverTouched_AndPeerPasswordPolicyIsRestoredAfterTheHashedImport()
    {
        var primary = new LoginSync.LoginInfo("sa", "SQL_LOGIN", "0100", "00FF", Disabled: true, DefaultDatabase: "appdb", DefaultLanguage: "EN");
        var peerSa = new LoginSync.PeerLoginState("sa", "SQL_LOGIN", "0100", "00EE", false, "master", "简体中文");
        Assert.Empty(LoginSync.BuildAlterLoginSql(primary, peerSa)); // 禁用态、默认库、默认语言、口令都不碰

        var user = primary with { Name = "app_user", SidHex = "A1" };
        var peerPolicyOn = peerSa with { Name = "app_user", SidHex = "A1", PolicyChecked = true, ExpirationChecked = true };
        Assert.Equal(new[]
        {
            "ALTER LOGIN [app_user] WITH CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF",
            "ALTER LOGIN [app_user] WITH PASSWORD = 0x00FF HASHED",
            "ALTER LOGIN [app_user] WITH CHECK_POLICY = ON, CHECK_EXPIRATION = ON", // 按对端原样恢复
            "ALTER LOGIN [app_user] DISABLE",
            "ALTER LOGIN [app_user] WITH DEFAULT_DATABASE = [appdb]",
            "ALTER LOGIN [app_user] WITH DEFAULT_LANGUAGE = [EN]",
        }, LoginSync.BuildAlterLoginSql(user, peerPolicyOn));
        var peerPolicyOff = peerSa with { Name = "app_user", SidHex = "A1" };
        Assert.DoesNotContain(LoginSync.BuildAlterLoginSql(user, peerPolicyOff), s => s.Contains("CHECK_POLICY = ON")); // 对端本来关着：不替用户打开

        // 主体类型按 type 列判定，文本列缺失或不是英文关键字都不影响
        Assert.Equal("SQL_LOGIN", LoginSync.TypeKeyword(new Dictionary<string, string> { ["type_code"] = "S", ["type_desc"] = "SQL 登录" }));
        Assert.Equal("WINDOWS_GROUP", LoginSync.TypeKeyword(new Dictionary<string, string> { ["type_code"] = "G" }));
        Assert.Equal("WINDOWS_LOGIN", LoginSync.TypeKeyword(new Dictionary<string, string> { ["type_desc"] = "windows_login" }));
        Assert.Equal("", LoginSync.TypeKeyword(new Dictionary<string, string> { ["type_code"] = "C", ["type_desc"] = "SQL_LOGIN" }));
        var localized = LoginSync.FromRow(new Dictionary<string, string>
        {
            ["name"] = "u1", ["type_code"] = "S", ["type_desc"] = "SQL 登录", ["sid_hex"] = "AB10", ["password_hash_hex"] = "0200FF",
            ["is_disabled"] = "0", ["default_database_name"] = "", ["default_language_name"] = "",
        });
        Assert.NotNull(localized);
        Assert.Equal("SQL_LOGIN", localized!.TypeDesc);
    }

    // ---------- R3S-11 ----------

    [Fact]
    public async Task LegacyFlatFiles_WithAManifestInASharedRoot_AreLeftAloneForEveryTask()
    {
        var a = Node("A", database: "appdb");
        a.Db.Database("otherdb");
        var other = a.Job("otherdb", j => j.Id = "other-job");
        SqlServerSyncProvider.SiblingTasksOverride = (_, _) => new List<SyncJobDefinition> { other };
        var own = LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 0, 0, DateTimeKind.Utc));
        var foreign = LogBackupFile.Name(new DateTime(2026, 10, 1, 0, 0, 5, 0, DateTimeKind.Utc));
        PlantFlat(a, own, "LOG|x|0|1000|appdb");
        PlantFlat(a, foreign, "LOG|x|1000|2000|otherdb");
        PlantFlat(a, BackupLayout.AppliedMarkerFileName, foreign);
        PlantFlat(a, SeedBackup.ManifestFileName, "v1\ndb=appdb\ncreated_utc=2026-10-01T00:00:00.0000000Z\nseed_01.bak 100\n");
        PlantFlat(a, "seed_01.bak", new string('x', 100));

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => Warns().Any(m => m.Contains("无法逐个文件判定归属"))));
        await Provider.StopAsync(a.Job());

        foreach (var name in new[] { own, foreign, BackupLayout.AppliedMarkerFileName, SeedBackup.ManifestFileName, "seed_01.bak" })
        {
            Assert.True(File.Exists(Path.Combine(a.BackupDir, name)), name + " 不该被移动");
            Assert.False(File.Exists(Path.Combine(a.TaskDir(), name)), name + " 不该被归入");
        }
    }

    // ---------- R3S-13 ----------

    [Fact]
    public async Task DemoteWithUnpushedBacklog_StandbyRestartTrustsTheLocallyDeclaredCursor()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => Transfer.Pushed().Count(p => p.EndsWith(".trn")) >= 1)); // 水位已建立
        Transfer.Online = false; // 对端离线：之后的日志备份送不出去
        DbOf(a).Write(3);
        Assert.True(await UntilAsync(() => a.LogBackups().Count >= 3), "离线期间没有继续本地备份");
        await Provider.StopAsync(job);
        var watermark = ReadText(a, BackupLayout.PushedWatermarkFileName);
        var newestLocal = a.LogBackups().OrderBy(n => n, StringComparer.Ordinal).Last(); // Max(IComparer) 为 net6+ API，net4x 轨用排序
        Assert.True(string.CompareOrdinal(newestLocal, watermark) > 0, "测试前提：本机最新的日志备份尚未送达");

        Assert.Null(await Provider.DemoteAsync(job, "peer-host"));
        await Provider.StartAsync(job, NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => File.Exists(Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName))));
        await Provider.StopAsync(job);

        Assert.DoesNotContain(Errors(), m => m.Contains("不可信")); // 本机库本就包含这些内容：游标不是「不可信」
        Assert.Equal(newestLocal, a.ReadMarker());
        Assert.Equal("broken", PeerStatus(a));
    }

    // ---------- R3S-14 ----------

    [Theory]
    [InlineData("fe80::1%12", "FE80:0:0:0:0:0:0:1", true)]
    [InlineData("[fe80::1]", "fe80::1%12", true)]
    [InlineData("2001:db8::2", "2001:DB8:0:0:0:0:0:1", false)]
    [InlineData("[::1]", "", true)]
    [InlineData("fe80::1%12,1433", "FE80::1%12", true)]
    [InlineData("192.168.1.20", "192.168.1.200", false)]
    public void SelfReference_RecognizesIpv6LiteralsByAddress(string peer, string localAddress, bool self) =>
        Assert.Equal(self, SelfReference.IsSelf(peer, "Node-A", "node-a", new[] { localAddress }));

    [Fact]
    public async Task SeedRefusesWhenThePeerResolvesToThisVeryInstance()
    {
        // PeerHost 写成本机别名/VIP 时名字与地址比对拦不住；对端实例身份与本机相同（机器名 + 实例名）即拒绝，
        // 且在清对端旧链之前拒绝
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = StandardPeer();
        Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None)); // 身份不同（peer-host / A-host）：正常种子
        Assert.Contains(peer.Sql(), s => s.StartsWith("RESTORE DATABASE"));
        peer.MachineName = Environment.MachineName; // 模拟「对端」解析回本机实例：机器名与实例名都相同
        a.Db.MachineName = Environment.MachineName;

        var error = await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None);

        Assert.Contains("同一个 SQL Server 实例", error);
        Assert.Equal(1, peer.Sql().Count(s => s.StartsWith("RESTORE DATABASE")));
        Assert.Equal(1, peer.Sql().Count(s => s.StartsWith("RESTORE FILELISTONLY")));
    }

    // ---------- R3S-15 ----------

    [Fact]
    public async Task StaleAtomicWriteTempFiles_AreReclaimed_MarkersAndSalvageDirectoriesAreNot()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        var stale = Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName + ".0a1b2c3d.tmp");
        File.WriteAllText(stale, "half written");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));
        var fresh = Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName + "ffffffff.tmp");
        File.WriteAllText(fresh, "being written now");
        File.WriteAllText(Path.Combine(a.TaskDir(), SqlServerSyncProvider.AutoFixMarkerFileName), "SIMPLE");
        Directory.CreateDirectory(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName));
        File.WriteAllText(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName, "log_20261001_000000000.trn"), "quarantined");

        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => !File.Exists(stale)));
        await Provider.StopAsync(job);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), SqlServerSyncProvider.AutoFixMarkerFileName)));
        Assert.True(File.Exists(Path.Combine(a.TaskDir(), BackupLayout.QuarantineDirName, "log_20261001_000000000.trn")));
    }

    [Fact]
    public void ManualCleanupHint_NamesOnlyOccupiedSalvageDirectories_WithTheirFootprint()
    {
        var taskDir = Path.Combine(Root, "hint-task");
        Assert.Equal("", SqlServerSyncProvider.ManualCleanupHint(taskDir));

        Directory.CreateDirectory(Path.Combine(taskDir, BackupLayout.QuarantineDirName));
        Assert.Equal("", SqlServerSyncProvider.ManualCleanupHint(taskDir)); // 空目录不提
        Directory.CreateDirectory(Path.Combine(taskDir, BackupLayout.LocalTailDirName));
        File.WriteAllBytes(Path.Combine(taskDir, BackupLayout.QuarantineDirName, "log_20261001_000000000.trn"), new byte[3 * 1024 * 1024]);
        File.WriteAllBytes(Path.Combine(taskDir, BackupLayout.LocalTailDirName, "log_20261001_000005000.trn"), new byte[1024 * 1024]);

        var hint = SqlServerSyncProvider.ManualCleanupHint(taskDir);

        Assert.StartsWith("④ 人工核对后可删除：", hint);
        Assert.Contains(Path.Combine(taskDir, BackupLayout.QuarantineDirName) + "（无法应用的备份文件；1 个文件、0.0 GB）", hint);
        Assert.Contains(Path.Combine(taskDir, BackupLayout.LocalTailDirName) + "（本机未同步写入的封存，人工核对抢救后可删；1 个文件、0.0 GB）", hint);
        Assert.EndsWith("。", hint);
    }

    // ---------- R3S-16 ----------

    [Fact]
    public async Task StandbyReportsSeededAfterAReseed_NotTheStaleBrokenVerdict()
    {
        var (a, b) = await PairAsync();
        var standby = DbOf(b);
        try
        {
            DbOf(a).Write(1);
            Assert.True(await UntilAsync(() => PeerStatus(b) == "caught_up"), "基线未追平：" + PeerStatus(b));
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
            var gap = LogBackupFile.NameAfter(DateTime.UtcNow, b.ReadMarker());
            b.WriteFile(gap, $"LOG|{standby.FamilyGuid}|{standby.RestoredLsn + 100000}|{standby.RestoredLsn + 101000}|appdb");
            b.WriteFile(BackupLayout.PushedWatermarkFileName, gap);
            Assert.False(await Provider.CatchUpAsync(b.Job(), TimeSpan.FromSeconds(10), CancellationToken.None));
            Assert.Equal("broken", PeerStatus(b));

            await Provider.StartAsync(a.Job(), NodeRole.Primary, CancellationToken.None); // 主侧循环在跑时 reconcile 触发重种子（StopAsync 留下的暂停门由 StartAsync 解除）
            Assert.Null(await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None)); // 重种子：旧链与游标标记一并清掉
            await Provider.StartAsync(b.Job(), NodeRole.Standby, CancellationToken.None);
            Assert.True(await UntilAsync(() => File.Exists(Path.Combine(b.TaskDir(), BackupLayout.PeerStateFileName))
                                         && (PeerStatus(b) is "seeded" or "caught_up")), "重种子后备侧仍报旧结论：" + PeerStatus(b));
            await Provider.StopAsync(b.Job());
        }
        finally
        {
            await Provider.StopAsync(a.Job());
            await Provider.StopAsync(b.Job());
        }
    }

    [Fact]
    public async Task StandbyThatFellBackToReadOnly_KeepsReportingNotRestoring_OnEveryRound()
    {
        // 取不了本地尾日志、退到只读的备库：缓存的库状态必须是「只读」而不是「还原态」——否则第二轮起健康状况按还原态推演，
        // 把一个不是可续接副本的库报成 seeded（健康），主侧就不重种子了
        var a = Node("A");
        var database = DbOf(a);
        a.Db.NotWritableDirs.Add(Path.Combine(a.TaskDir(), BackupLayout.LocalTailDirName)); // 尾日志目录不可写 → 退到只读
        a.WriteFile(BackupLayout.AppliedMarkerFileName, LogBackupFile.Name(DateTime.UtcNow.AddMinutes(-5)));

        await Provider.StartAsync(a.Job(), NodeRole.Standby, CancellationToken.None);
        Assert.True(await UntilAsync(() => database.ReadOnly), "没有退到只读");
        var stateFile = Path.Combine(a.TaskDir(), BackupLayout.PeerStateFileName);
        Assert.True(await UntilAsync(() => File.Exists(stateFile)));
        await Task.Delay(3000); // 跨至少一轮备侧循环：第二轮起写的是按缓存状态推演出的健康状况

        Assert.Equal("not_restoring", PeerStatus(a));
        Assert.NotNull(Provider.ReplicaReady(a.Job()));
        await Provider.StopAsync(a.Job());
    }

    // ---------- *_desc 文本列不可依赖：数值列判定 ----------

    [Theory]
    [InlineData("0", "False", "联机", "Online")]
    [InlineData("0", "True", "ONLINE", "ReadOnly")]
    [InlineData("1", "False", "正在还原", "Restoring")]
    [InlineData("3", "False", "RECOVERY_PENDING", "Other")]
    [InlineData("", "False", "RESTORING", "Restoring")] // 旧测试桩只给文本列：退回按文本判定
    [InlineData("", "False", "ONLINE", "Online")]
    [InlineData("", "True", "ONLINE", "ReadOnly")]
    [InlineData("", "False", "联机", "Other")] // 两者都认不出：按其它状态处理，不放行就绪
    [InlineData("1", "False", "", "Restoring")] // 文本列被本地化成空也不影响
    public void DbState_PrefersTheNumericColumn_WhenDescriptionsAreNotEnglish(string state, string readOnly, string desc, string expected) =>
        Assert.Equal(expected, SqlServerSyncProvider.DbStateOf(new List<Dictionary<string, string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { ["state"] = state, ["is_read_only"] = readOnly, ["state_desc"] = desc },
        }).ToString());

    [Theory]
    [InlineData("1", "FULL")]
    [InlineData("2", "BULK_LOGGED")]
    [InlineData("3", "SIMPLE")]
    [InlineData(" 完整 ", "")]
    [InlineData("simple", "SIMPLE")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void RecoveryModel_PrefersTheNumericColumn(string? scalar, string expected) =>
        Assert.Equal(expected, SqlServerSyncProvider.RecoveryModelKeyword(scalar));
}
