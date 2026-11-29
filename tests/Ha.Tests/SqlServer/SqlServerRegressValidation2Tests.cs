using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 校验回归（DBS-08 / 15 / 21 / 28、SEC-04、DBS-29）：AutoFix 不再留永久基准备份、失败回切恢复模式；
/// TDE 与 FILESTREAM 指引；外部日志备份检测；种子前空间预检；连接串与加密选项。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressValidation2Tests : SqlServerEnvBase
{
    [Fact]
    public async Task AutoFix_SwitchesRecoveryModelWithoutBaselineBackup_AndRevertsWhenTheSeedBackupFails()
    {
        var a = Node("A");
        StandardPeer();
        var database = DbOf(a);
        database.RecoveryModel = "SIMPLE";
        var job = a.Job(configure: j =>
        {
            j.Settings[SettingsKeys.AutoFixRecoveryModel] = "true";
            j.Settings[SettingsKeys.LogBackupIntervalSec] = "1";
        });

        Assert.Null(Provider.ValidateSettings(job, onPrimary: true));
        Assert.Equal("FULL", database.RecoveryModel);
        Assert.DoesNotContain(a.Db.Sql(), s => s.StartsWith("BACKUP DATABASE")); // 不再另做一份永不清理的 seed.bak
        Assert.Equal("SIMPLE", File.ReadAllText(Path.Combine(a.TaskDir(), SqlServerSyncProvider.AutoFixMarkerFileName)).Trim());
        Assert.Contains(Warns(), m => m.Contains("恢复模式由 SIMPLE 改为 FULL") && m.Contains("事务日志会持续增长"));

        a.Db.DiskFull = true; // 紧随其后的种子全量备份失败
        Assert.NotNull(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));

        Assert.Equal("SIMPLE", database.RecoveryModel); // 回切：不让库停在「完整模式却没有任何备份」
        Assert.False(File.Exists(Path.Combine(a.TaskDir(), SqlServerSyncProvider.AutoFixMarkerFileName)));
        Assert.Contains(Warns(), m => m.Contains("已把恢复模式改回 SIMPLE"));
    }

    [Fact]
    public async Task SeedSpacePrecheck_RefusesWhenTheVolumeCannotHoldTheBackup_WithNumbers()
    {
        SqlServerSyncProvider.SeedBackoffFloor = TimeSpan.Zero; // 两次调用之间不测退避
        var a = Node("A");
        a.Db.SupportsBackupCompression = true;
        var peer = StandardPeer();
        DbOf(a).DataBytes = 8L * 1024 * 1024 * 1024; // 库 8 GB
        SqlServerSyncProvider.DriveSpaceOverride = _ => (2L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024); // 本机只剩 2 GB

        var error = await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None);

        Assert.Contains("放不下", error);
        Assert.Contains("2.0 GB", error);
        Assert.Contains("8.0 GB", error);
        Assert.Empty(a.Db.Sql().Where(s => s.StartsWith("BACKUP DATABASE"))); // 没有对生产库发起注定失败的全量备份

        SqlServerSyncProvider.DriveSpaceOverride = null;
        peer.DriveFreeMB[Path.GetPathRoot(Root)!.TrimEnd((char)92)] = "1024"; // 对端只剩 1 GB（任务目录所在盘）
        var peerError = await Provider.InitialSyncAsync(a.Job(), NodeRole.Primary, CancellationToken.None);
        Assert.Contains("对端实例的", peerError);
        Assert.Contains("接收不了", peerError);
    }

    [Fact]
    public void ForeignLogBackupsQuery_OnlyCountsBackupsAfterOurLatestOne()
    {
        var sql = SqlServerSyncProvider.BuildForeignLogBackupsSql("app_db", @"D:\bak_100%\x", 24);

        Assert.Contains("msdb.dbo.backupset", sql);
        Assert.Contains("bs.type = 'L'", sql);
        Assert.Contains("bs.is_copy_only = 0", sql);
        Assert.Contains("MAX(bs.backup_finish_date)", sql); // 以本模块最近一次日志备份为界
        Assert.Contains("DATEADD(hour, -24, GETDATE())", sql);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(sql, @"ESCAPE '!'").Count); // 两处 LIKE（认自己的 / 排除自己的）用同一个转义符
    }

    [Theory]
    [InlineData(@"D:\bak_100%\x")]        // 路径里允许出现与通配符同形的 _ % [
    [InlineData(@"D:\HotHA")]
    [InlineData(@"\\nas\share!x[y]_z")]   // UNC + 转义符本身出现在路径里
    [InlineData(@"D:/bak/")]              // 正斜杠与尾分隔符：产品拼设备名时不规范化
    public void ForeignLogBackupsQuery_PrefixPattern_MatchesOwnBackupsUnderAnyTaskDirectory_AndNothingElse(string root)
    {
        // 模式与转义符从生成的 SQL 里取，按 SQL Server LIKE 语义求值：只比对字符串看不出「末尾的 % 是不是通配符」
        var sql = SqlServerSyncProvider.BuildForeignLogBackupsSql("app_db", root, 24);
        var like = System.Text.RegularExpressions.Regex.Match(sql, @"LIKE N?'((?:[^']|'')*)'\s+ESCAPE\s+'(?<esc>[^'])'");
        Assert.True(like.Success, sql);
        var pattern = like.Groups[1].Value.Replace("''", "'");
        var escape = like.Groups["esc"].Value[0];

        // 备份设备名 = 产品拼任务目录的同一规则（Path.Combine(BackupDir, 任务目录名, 文件名)）
        var ownFile = Path.Combine(BackupLayout.TaskDir(root, "app_db", "6ad336719b06"), "log_20261128_010203004.trn");
        Assert.True(ownFile.StartsWith(root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase), ownFile);

        foreach (var device in new[] { ownFile, ownFile.ToUpperInvariant(), Path.ChangeExtension(ownFile, ".bak"), Path.Combine(root, "log_20261128_010203004.trn") })
            Assert.True(FakeSqlLike.Matches(device, pattern, escape), "本模块备份目录下的文件必须被认出来：" + device + " ｜ 模式 " + pattern);
        // 模式是备份根目录的前缀：根目录之外（名字前缀相似的兄弟目录、别的盘）一律不匹配
        var siblingRoot = root.TrimEnd('\\', '/') + "2";
        foreach (var device in new[] { Path.Combine(siblingRoot, "app_db-6ad336719b06", "log_20261128_010203004.trn"), @"E:\bak_100%\x\app_db-6ad336719b06\log_20261128_010203004.trn" })
            Assert.False(FakeSqlLike.Matches(device, pattern, escape), "不得匹配：" + device + " ｜ 模式 " + pattern);

        // 针对含通配符同形字符的根：_ % [ ! 都必须是字面量，转义符不能是路径分隔符 \
        var tricky = SqlServerSyncProvider.BuildForeignLogBackupsSql("app_db", @"D:\bak_100%\x", 24);
        var trickyLike = System.Text.RegularExpressions.Regex.Match(tricky, @"LIKE N?'((?:[^']|'')*)'\s+ESCAPE\s+'(?<esc>[^'])'");
        var trickyPattern = trickyLike.Groups[1].Value.Replace("''", "'");
        var trickyEscape = trickyLike.Groups["esc"].Value[0];
        Assert.NotEqual('\\', trickyEscape);
        foreach (var device in new[]
                 {
                     @"D:\bak_100%\x\app_db-6ad336719b06\log_20261128_010203004.trn",
                     @"d:\bak_100%\x\其它任务\log_1.trn",
                 })
            Assert.True(FakeSqlLike.Matches(device, trickyPattern, trickyEscape), "本模块自己的备份必须被认出来：" + device + " ｜ 模式 " + trickyPattern);
        foreach (var device in new[]
                 {
                     @"D:\bak_100%\x2\app_db-6ad336719b06\log_20261128_010203004.trn", // 兄弟目录（前缀相似的另一个目录）
                     @"D:\bakX100%\x\app_db-6ad336719b06\log_20261128_010203004.trn", // _ 不是通配符
                     @"D:\bak100%\x\app_db-6ad336719b06\log_20261128_010203004.trn",   // % 不是通配符
                     @"D:\ba[k]_100%\x\app_db-6ad336719b06\log_20261128_010203004.trn", // [ 是字面量，不是字符类
                     @"D:\ba!_100%\x\app_db-6ad336719b06\log_20261128_010203004.trn", // ! 不是转义符以外的任何东西
                     @"E:\bak_100%\x\app_db-6ad336719b06\log_20261128_010203004.trn",
                 })
            Assert.False(FakeSqlLike.Matches(device, trickyPattern, trickyEscape), "不得匹配：" + device + " ｜ 模式 " + trickyPattern);
    }

    [Theory]
    [InlineData("]", "[]]", true)]          // ] 紧跟 [ 是类内首成员：含 ] 的字符类
    [InlineData("x", "[]]", false)]
    [InlineData("a", "[^]]", true)]         // 取反类同样把首 ] 当成员：非 ] 字符
    [InlineData("]", "[^]]", false)]
    [InlineData("[]", "[]", true)]          // 未闭合（串尾没有第二个 ]）：[ 与 ] 各自按字面量，不随类吞掉
    [InlineData("[", "[]", false)]          // 单个 [ 只满足一半：字面量 [] 需要两个字符
    [InlineData("a", "[]", false)]
    [InlineData("[^]", "[^]", true)]        // 未闭合的 [ 后，^ 与 ] 回到普通字符
    [InlineData("a", "[^]", false)]
    [InlineData("[", "[[]", true)]          // [ 作为类内首成员
    [InlineData("a", "[a-z]", true)]
    [InlineData("m", "[a-z]", true)]
    [InlineData("7", "[a-z]", false)]
    public void FakeSqlLike_CharClassFirstBracketAndUnclosedFollowSqlServerSemantics(string input, string pattern, bool expected) =>
        Assert.Equal(expected, FakeSqlLike.Matches(input, pattern, '!'));

    [Fact]
    public async Task OwnLogBackups_AreNeverReportedAsForeign_SoValidationKeepsPassingAfterServiceRestart()
    {
        // 服务重启 / 热重载后引擎对主侧任务重新 ValidateSettings：本模块自己近 24h 的日志备份若被当成「外部备份」，任务就再也起不来
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => a.Db.LogBackupHistory.Count >= 3), "主循环没有做日志备份");
        await Provider.StopAsync(job);

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Null(error);
    }

    [Fact]
    public async Task ForeignLogBackups_OnlyThoseAfterOurLatestOneAreReported_AndCopyOnlyIsIgnored()
    {
        var a = Node("A");
        StandardPeer();
        var job = a.Job(configure: j => j.Settings[SettingsKeys.LogBackupIntervalSec] = "1");
        Assert.Null(await Provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None));
        await Provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => a.Db.LogBackupHistory.Count >= 3));
        await Provider.StopAsync(job);
        void History(string device, DateTime finishUtc, bool copyOnly = false)
        {
            lock (a.Db.HistoryLock)
                a.Db.LogBackupHistory.Add(new FakeLogBackupHistory("appdb", device, finishUtc) { CopyOnly = copyOnly, UserName = "SA" });
        }

        History(@"D:\other\appdb_old.trn", DateTime.UtcNow.AddMinutes(-30)); // 早于本模块最近一次备份：已被之后的日志链接管
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));
        History(@"D:\other\appdb_copyonly.trn", DateTime.UtcNow, copyOnly: true); // COPY_ONLY 不截断日志链
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));

        History(@"D:\other\appdb.trn", DateTime.UtcNow); // 别的日志备份作业，晚于本模块最近一次备份
        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("不由本模块产生的日志备份", error);
        Assert.Contains("由 SA 备份到 D:\\other\\appdb.trn", error);
        Assert.DoesNotContain("appdb_old", error);
        Assert.DoesNotContain("appdb_copyonly", error);
        Assert.Contains("COPY_ONLY", error);
        Assert.DoesNotContain(a.TaskDir(), error); // 本模块自己的备份不在名单里
    }

    [Fact]
    public async Task ForeignLogBackups_AreDetectedWithGuidance()
    {
        var a = Node("A");
        StandardPeer();
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));

        a.Db.ForeignBackupRows.Add(new Dictionary<string, string> { ["info"] = "2026-11-20 03:00:00 由 SA 备份到 D:\\bak\\appdb.trn" });
        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("不由本模块产生的日志备份", error);
        Assert.Contains("D:\\bak\\appdb.trn", error);
        Assert.Contains("COPY_ONLY", error);
    }

    [Fact]
    public async Task EncryptedDatabase_GivesCertificateGuidance()
    {
        var a = Node("A");
        StandardPeer();
        DbOf(a).Encrypted = true;

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("透明数据加密", error);
        Assert.Contains("33111", error);
        Assert.Contains("证书", error);
    }

    [Fact]
    public async Task FileStreamDatabase_RequiresMatchingFilestreamLevelOnPeer()
    {
        var a = Node("A");
        var peer = StandardPeer();
        DbOf(a).FileStreamContainers = 1;

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);
        Assert.Contains("FILESTREAM", error);
        Assert.Contains("filestream access level', 1", error);

        peer.FilestreamLevel = "1";
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));

        DbOf(a).FileTables = 1; // FileTable 需要级别 2
        Assert.Contains("FileTable", Provider.ValidateSettings(a.Job(), onPrimary: true));
        peer.FilestreamLevel = "2";
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));
    }

    [Theory]
    [InlineData("P@ss w0rd!'\";x")]
    [InlineData("back\\slash and 'quote'")]
    [InlineData("a;b=c d")]
    public void ConnString_PasswordWithSpecialCharacters_RoundTripsThroughTheBuilder(string password)
    {
        var cs = ConnString.Build(@".\SQLEXPRESS", password, user: "hotha");

        var parsed = new SqlConnectionStringBuilder(cs);
        Assert.Equal(password, parsed.Password);
        Assert.Equal("hotha", parsed.UserID);
        Assert.Equal(@".\SQLEXPRESS", parsed.DataSource);
    }

    [Fact]
    public void ConnString_EncryptionOptions()
    {
        var legacy = ConnString.Build(".", "pw");
        Assert.DoesNotContain("Encrypt=True", legacy, StringComparison.OrdinalIgnoreCase); // 默认不变：既有部署照常可连
        Assert.DoesNotContain("Encrypt=Strict", legacy, StringComparison.OrdinalIgnoreCase);

        // 驱动对冗余关键字有自己的序列化规则：按语义断言（重新解析后的属性值），不看字符串表面
        var mandatory = new SqlConnectionStringBuilder(ConnString.Build(".", "pw", encrypt: "Mandatory"));
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, mandatory.Encrypt);
        Assert.True(mandatory.TrustServerCertificate);

        var verified = new SqlConnectionStringBuilder(ConnString.Build(".", "pw", encrypt: "Mandatory", trustServerCertificate: false));
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, verified.Encrypt);
        Assert.False(verified.TrustServerCertificate);

        var strict = new SqlConnectionStringBuilder(ConnString.Build(".", "pw", encrypt: "Strict"));
        Assert.Equal(SqlConnectionEncryptOption.Strict, strict.Encrypt);

        Assert.Equal(SqlConnectionEncryptOption.Optional, ConnString.ParseEncryptOption("optional"));
        Assert.Equal(SqlConnectionEncryptOption.Optional, ConnString.ParseEncryptOption(null));
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, ConnString.ParseEncryptOption("TRUE"));
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, ConnString.ParseEncryptOption("required"));
        Assert.Equal(SqlConnectionEncryptOption.Strict, ConnString.ParseEncryptOption("Strict"));
    }

    [Fact]
    public void SqlUserAndEncryptSettings_AreAppliedToEveryConnection()
    {
        var a = Node("A");
        PeerInstanceIs(new FakeSqlInstance("peer"));
        var job = a.Job(configure: j =>
        {
            j.Settings[SettingsKeys.SaPassword] = "secret";
            j.Settings[SettingsKeys.SqlUser] = "hotha_svc";
            j.Settings[SettingsKeys.Encrypt] = "Mandatory";
        });

        Assert.Null(Provider.ValidateSettings(job, onPrimary: true));

        var connections = Engine.ConnectionStrings();
        Assert.NotEmpty(connections);
        Assert.All(connections, cs =>
        {
            var parsed = new SqlConnectionStringBuilder(cs);
            Assert.Equal("hotha_svc", parsed.UserID);   // 不再写死 sa
            Assert.Equal("secret", parsed.Password);
            Assert.Equal(SqlConnectionEncryptOption.Mandatory, parsed.Encrypt); // 任务级加密选项对本机与对端连接都生效
        });
        Assert.DoesNotContain("secret", string.Join(Environment.NewLine, Events().Select(e => e.Message)));
        Assert.DoesNotContain("secret", string.Join(Environment.NewLine, Engine.AllSql()));
    }
}
