using System.Diagnostics;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// SQL Server 同步模块纯函数测试：连接串构造、SQL 注入面收敛（标识符/路径转义）、
/// 版本能力判定（2012~2022）、日志备份文件命名与排序（LSN 顺序保证）；
/// 及 C15/C17 修复件：低峰窗口、限速令牌桶、种子分片清单、登录名脚本生成。
/// </summary>
public class SqlServerSqlTextTests
{
    // ---------- ConnString ----------

    [Theory]
    [InlineData(".", false)]
    [InlineData(@".\SQLEXPRESS", false)]
    [InlineData("192.168.1.20,1433", false)]
    public void ConnString_Build_WithoutPassword_UsesIntegratedSecurity(string instance, bool _)
    {
        var cs = ConnString.Build(instance, null);
        Assert.Contains("Integrated Security=True", cs, StringComparison.OrdinalIgnoreCase);
        // Encrypt=Optional：SqlConnectionStringBuilder 不序列化冗余的 TrustServerCertificate；
        // 但串里绝不能出现强制加密（老版本 SQL Server 无证书会被 Encrypt=True 拒连）
        Assert.DoesNotContain("Encrypt=True", cs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password=", cs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConnString_Build_WithPassword_UsesSqlAuth()
    {
        var cs = ConnString.Build(".", "P@ss w0rd!'\"");
        Assert.Contains("User ID=sa", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Password=", cs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Integrated Security=True", cs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConnString_Build_EmptyInstance_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => ConnString.Build(" ", null));
    }

    [Fact]
    public void ConnString_Build_TimeoutClamped()
    {
        Assert.Contains("Connect Timeout=5", ConnString.Build(".", null, timeoutSeconds: 0));
        Assert.Contains("Connect Timeout=5", ConnString.Build(".", null, timeoutSeconds: 9999));
        Assert.Contains("Connect Timeout=15", ConnString.Build(".", null, timeoutSeconds: 15));
    }

    [Theory]
    [InlineData("node2", ".", "node2")]
    [InlineData("node2", "(local)", "node2")]
    [InlineData("node2", null, "node2")]
    [InlineData("node2", @".\SQLEXPRESS", @"node2\SQLEXPRESS")]
    [InlineData("node2", @"localhost\INST25", @"node2\INST25")]
    [InlineData("node2", @"oldhost\INST", @"node2\INST")]
    [InlineData("node2", "oldhost", "node2")]
    public void ConnString_PeerDataSource_ReplacesLocalHostPart(string peer, string? instance, string expected)
    {
        Assert.Equal(expected, ConnString.PeerDataSource(peer, instance));
    }

    // ---------- SqlText ----------

    [Theory]
    [InlineData("mydb")]
    [InlineData("My_DB_2026")]
    [InlineData("订单库")]
    [InlineData("db.sub")]
    public void SqlText_QuoteIdentifier_ValidNames_Accepted(string name)
    {
        var quoted = SqlText.QuoteIdentifier(name);
        Assert.Equal("[" + name + "]", quoted);
    }

    [Theory]
    [InlineData("bad name")]        // 空格
    [InlineData("db;DROP")]         // 分号
    [InlineData("x'y")]             // 单引号
    [InlineData("a--b")]            // 注释符
    [InlineData("]")]
    [InlineData("")]
    [InlineData(null)]
    public void SqlText_QuoteIdentifier_InvalidNames_Rejected(string? name)
    {
        Assert.ThrowsAny<ArgumentException>(() => SqlText.QuoteIdentifier(name));
    }

    [Fact]
    public void SqlText_QuotePath_ValidAbsolutePaths_Accepted()
    {
        Assert.Equal("'D:\\HotHA\\bak\\seed.bak'", SqlText.QuotePath(@"D:\HotHA\bak\seed.bak"));
        Assert.Equal(@"'\\node2\share\bak\seed.bak'", SqlText.QuotePath(@"\\node2\share\bak\seed.bak"));
    }

    [Theory]
    [InlineData("seed.bak")]                    // 相对路径
    [InlineData("D:\\bak\\a'b.bak")]            // 单引号
    [InlineData("D:\\bak\\a\"b.bak")]           // 双引号
    [InlineData("D:\\bak\\a;b.bak")]            // 分号
    [InlineData("")]
    [InlineData(null)]
    public void SqlText_QuotePath_InvalidPaths_Rejected(string? path)
    {
        Assert.ThrowsAny<ArgumentException>(() => SqlText.QuotePath(path));
    }

    [Fact]
    public void SqlText_QuoteStringLiteral_DoublesSingleQuotes()
    {
        Assert.Equal("''", SqlText.QuoteStringLiteral(""));
        Assert.Equal("'it''s'", SqlText.QuoteStringLiteral("it's"));
        Assert.Equal("''", SqlText.QuoteStringLiteral(null));
    }

    // ---------- VersionCapabilities ----------

    /// <summary>SQL Server 大版本 → ProductVersion 首发值。11=2012 … 16=2022。</summary>
    public static IEnumerable<object[]> SupportedVersions()
    {
        yield return new object[] { "11.0.2100.60", 2012 };  // 2012 RTM（无备份压缩，标准版）
        yield return new object[] { "11.0.3000.0", 2012 };   // 2012 SP1（标准版备份压缩可用）
        yield return new object[] { "11.1.3000.0", 2012 };   // 2012 SP1 规范次版本写法
        yield return new object[] { "12.0.2000.8", 2014 };
        yield return new object[] { "13.0.4001.4", 2016 };
        yield return new object[] { "14.0.1000.169", 2017 };
        yield return new object[] { "15.0.2000.5", 2019 };
        yield return new object[] { "16.0.1000.6", 2022 };
    }

    [Theory]
    [MemberData(nameof(SupportedVersions))]
    public void VersionCapabilities_ParsesSupportedYears(string productVersion, int expectedYear)
    {
        Assert.True(VersionCapabilities.TryParse(productVersion, out var caps));
        Assert.True(caps.IsSupported);
        Assert.Equal(expectedYear, caps.Year);
        Assert.True(caps.SupportsSequence); // 2012 起全部支持 SEQUENCE
    }

    [Fact]
    public void VersionCapabilities_BackupCompression_Matrix()
    {
        // 2012 RTM（11.0.x，build<3000）：标准版无备份压缩
        Assert.False(VersionCapabilities.Create(11, 0, 2100).SupportsBackupCompression);
        // 2012 SP1（11.0.3000+）：标准版起可用
        Assert.True(VersionCapabilities.Create(11, 0, 3000).SupportsBackupCompression);
        Assert.True(VersionCapabilities.Create(11, 1, 0).SupportsBackupCompression);
        // 2014+ 全系可用
        Assert.True(VersionCapabilities.Create(12, 0, 2000).SupportsBackupCompression);
        Assert.True(VersionCapabilities.Create(16, 0, 1000).SupportsBackupCompression);
    }

    [Fact]
    public void VersionCapabilities_UnsupportedVersions()
    {
        Assert.True(VersionCapabilities.TryParse("10.50.1600.1", out var v2008r2));
        Assert.False(v2008r2.IsSupported);
        Assert.Equal(0, v2008r2.Year);

        Assert.True(VersionCapabilities.TryParse("17.0.100.1", out var v2025));
        Assert.False(v2025.IsSupported); // 2025 尚未验证，保守拒绝

        Assert.False(VersionCapabilities.TryParse("", out var empty));
        Assert.False(VersionCapabilities.TryParse(null, out _));
        Assert.False(VersionCapabilities.TryParse("not-a-version", out _));
        Assert.False(VersionCapabilities.TryParse("11", out _)); // 缺次版本号
    }

    // ---------- LogBackupFile ----------

    [Fact]
    public void LogBackupFile_NameIsLexicographicallyOrdered()
    {
        // 定宽 UTC 时间戳：字典序 = 时间序（跨日/跨月/跨年也成立）
        var earlier = LogBackupFile.Name(new DateTime(2026, 10, 12, 23, 59, 59, 999, DateTimeKind.Utc));
        var later = LogBackupFile.Name(new DateTime(2026, 10, 13, 0, 0, 0, 001, DateTimeKind.Utc));
        Assert.Equal(-1, string.CompareOrdinal(earlier, later));
    }

    [Fact]
    public void LogBackupFile_RoundTripsTimestamp()
    {
        var utc = new DateTime(2026, 10, 12, 13, 6, 30, 123, DateTimeKind.Utc);
        var name = LogBackupFile.Name(utc);
        Assert.True(LogBackupFile.TryGetTimestamp(name, out var parsed));
        Assert.Equal(utc, parsed);
        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
    }

    [Fact]
    public void LogBackupFile_DetectsOnlyOwnFiles()
    {
        Assert.True(LogBackupFile.IsLogBackup("log_20261012_130630123.trn"));
        Assert.False(LogBackupFile.IsLogBackup("seed.bak"));
        Assert.False(LogBackupFile.IsLogBackup("log_20261012_1306.trn"));       // 时间戳不完整
        Assert.False(LogBackupFile.IsLogBackup("mylog_20261012_130630123.trn"));// 前缀不对
        Assert.False(LogBackupFile.IsLogBackup("log_20261012_130630123.trn.exe"));
        Assert.False(LogBackupFile.IsLogBackup(null));
    }

    [Fact]
    public void LogBackupFile_OrderPending_SortsAndFilters()
    {
        var names = new[]
        {
            @"D:\bak\log_20261012_130630999.trn",  // 乱序给入
            @"D:\bak\log_20261012_130630123.trn",
            @"D:\bak\log_20261012_130700001.trn",
            @"D:\bak\seed.bak",                      // 非日志备份
            @"D:\bak\log_20261012_130629000.trn",    // 早于游标
            @"D:\bak\readme.txt"
        };
        var pending = LogBackupFile.OrderPending(names, lastAppliedFile: "log_20261012_130630123.trn");

        // 游标本身与更早的排除；其余按时间升序
        Assert.Equal(
            new[] { "log_20261012_130630999.trn", "log_20261012_130700001.trn" },
            pending);
    }

    [Fact]
    public void LogBackupFile_OrderPending_EmptyCursor_ReturnsAllInOrder()
    {
        var pending = LogBackupFile.OrderPending(
            new[] { "log_20261012_000002000.trn", "log_20261012_000001000.trn", "seed.bak", null! },
            lastAppliedFile: "");
        Assert.Equal(new[] { "log_20261012_000001000.trn", "log_20261012_000002000.trn" }, pending);
    }

    // ---------- 工厂 ----------

    [Fact]
    public void Factory_ResolvesSqlServerKindAndId()
    {
        var factory = new SqlServerSyncProviderFactory();
        var byKind = factory.Resolve(Ha.Core.Models.SyncKind.SqlServer);
        var byId = factory.ResolveById("sqlserver");

        Assert.NotNull(byKind);
        Assert.NotNull(byId);
        Assert.Same(byKind, byId); // 单例
        Assert.Equal("sqlserver", byKind!.Id);
        Assert.Null(factory.Resolve(Ha.Core.Models.SyncKind.Files));
        Assert.Null(factory.ResolveById("mysql"));

        var desc = Assert.Single(factory.DescribeAll());
        Assert.Equal("sqlserver", desc.ProviderId);
        Assert.Contains("2012", desc.SupportedVersions);
        Assert.Contains("2022", desc.SupportedVersions);
    }

    // ---------- InitialSyncWindow（C15 低峰窗口） ----------

    [Fact]
    public void InitialSyncWindow_ParseAndContains_OvernightWindow()
    {
        Assert.True(InitialSyncWindow.TryParse("22:00-06:00", out var w));
        Assert.Equal("22:00-06:00", w.ToString());
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 22, 0, 0)));   // 左端点含
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 23, 30, 0)));
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 0, 0, 0)));    // 次日早段在窗口内
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 5, 59, 59)));
        Assert.False(w.Contains(new DateTime(2026, 10, 13, 6, 0, 0)));   // 右端点不含
        Assert.False(w.Contains(new DateTime(2026, 10, 13, 12, 0, 0)));  // 白天不在窗口内
    }

    [Fact]
    public void InitialSyncWindow_ParseAndContains_SameDayWindow()
    {
        Assert.True(InitialSyncWindow.TryParse("01:00-05:00", out var w));
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 1, 0, 0)));
        Assert.True(w.Contains(new DateTime(2026, 10, 13, 4, 59, 59)));
        Assert.False(w.Contains(new DateTime(2026, 10, 13, 0, 59, 59)));
        Assert.False(w.Contains(new DateTime(2026, 10, 13, 5, 0, 0)));

        // 1 位小时写法（9:30-10:30）同样接受
        Assert.True(InitialSyncWindow.TryParse("9:30-10:30", out var h));
        Assert.True(h.Contains(new DateTime(2026, 10, 13, 9, 30, 0)));
        Assert.Equal("09:30-10:30", h.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("22:00")]
    [InlineData("22:00-06:00-08:00")]
    [InlineData("25:00-06:00")]     // 小时越界
    [InlineData("22:60-06:00")]     // 分钟越界
    [InlineData("abc-06:00")]
    [InlineData("22:00-22:00")]     // 起止相同（想表达全天应留空）
    [InlineData("-06:00")]
    [InlineData("22:00-")]
    public void InitialSyncWindow_RejectsInvalid(string text) =>
        Assert.False(InitialSyncWindow.TryParse(text, out _));

    // ---------- TransferThrottle（C15 限速） ----------

    [Fact]
    public async Task TransferThrottle_WaitAsync_ThrottlesWhenLimitedAndInstantWhenUnlimited()
    {
        var throttle = new TransferThrottle(1); // 1 MB/s
        var sw = Stopwatch.StartNew();
        await throttle.WaitAsync(2_000_000, CancellationToken.None); // 预存 1MB 立即扣，余 1MB 需等补充
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 800, $"限速下应等待约 1s，实际 {sw.ElapsedMilliseconds}ms");

        throttle.Configure(0); // 切回不限速
        sw.Restart();
        await throttle.WaitAsync(10_000_000, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"不限速应立即返回，实际 {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task TransferThrottle_Configure_DowngradeClipsBurstBudget()
    {
        var throttle = new TransferThrottle(100);
        await Task.Delay(200); // 积累令牌（上限=1 秒配额）
        throttle.Configure(1); // 降速：积累量按新速率 1MB 上限裁剪
        var sw = Stopwatch.StartNew();
        await throttle.WaitAsync(1_500_000, CancellationToken.None); // 至多立即放行 1MB，其余约 0.5s
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 300, $"降速后不应按旧配额突发，实际 {sw.ElapsedMilliseconds}ms");
    }

    // ---------- SeedBackup 分片清单（C15 分批/断点续传） ----------

    [Fact]
    public void SeedBackup_ManifestRoundTrips()
    {
        var stripes = new List<SeedBackup.StripeInfo>
        {
            new("seed_01.bak", 111),
            new("seed_02.bak", 222),
            new("seed_03.bak", 333)
        };
        var text = SeedBackup.BuildManifest("订单库", stripes, new DateTime(2026, 10, 13, 8, 0, 0, DateTimeKind.Utc));

        var parsed = SeedBackup.TryParseManifest(text);

        Assert.NotNull(parsed);
        Assert.Equal(stripes.Select(s => s.FileName), parsed!.Select(s => s.FileName));
        Assert.Equal(stripes.Select(s => s.Size), parsed.Select(s => s.Size));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1\ndb=x\ncreated_utc=2026-10-13T08:00:00.0000000Z")] // 无分片行
    [InlineData("v1\nseed_01.bak\n")]                                   // 缺字节数
    [InlineData("v1\nother.txt 100")]                                   // 非分片文件名
    [InlineData("v1\nseed_01.bak abc")]                                 // 字节数非数字
    [InlineData("v1\nseed_01.bak -5")]                                  // 负字节数
    public void SeedBackup_TryParseManifest_Invalid_ReturnsNull(string? text) =>
        Assert.Null(SeedBackup.TryParseManifest(text));

    [Fact]
    public void SeedBackup_LocalStripesMatch_RequiresAllFilesAtExactSizes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-seedtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "seed_01.bak"), new string('a', 100));
            File.WriteAllText(Path.Combine(dir, "seed_02.bak"), new string('b', 200));
            var exact = new List<SeedBackup.StripeInfo> { new("seed_01.bak", 100), new("seed_02.bak", 200) };
            Assert.True(SeedBackup.LocalStripesMatch(dir, exact));

            var wrongSize = new List<SeedBackup.StripeInfo> { new("seed_01.bak", 100), new("seed_02.bak", 201) };
            Assert.False(SeedBackup.LocalStripesMatch(dir, wrongSize)); // 大小不符 → 重备份

            var missing = new List<SeedBackup.StripeInfo> { new("seed_01.bak", 100), new("seed_03.bak", 1) };
            Assert.False(SeedBackup.LocalStripesMatch(dir, missing));   // 分片缺失 → 重备份
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("seed_01.bak", true)]
    [InlineData("seed_1.bak", true)]
    [InlineData("SEED_02.BAK", true)]
    [InlineData("seed_64.bak", true)]
    [InlineData("seed.bak", false)]        // 单文件时代名字，非分片
    [InlineData("seed_001.bak", false)]    // 3 位序号
    [InlineData("myseed_01.bak", false)]
    [InlineData("seed_01.bak.exe", false)]
    [InlineData(null, false)]
    public void SeedBackup_IsSeedStripe(string? name, bool expected) =>
        Assert.Equal(expected, SeedBackup.IsSeedStripe(name));

    // ---------- LoginSync（C17 登录名脚本化同步） ----------

    [Fact]
    public void LoginSync_BuildCreateLoginSql_SqlLogin()
    {
        var sql = LoginSync.BuildCreateLoginSql(new LoginSync.LoginInfo(
            "app_user", "SQL_LOGIN", "A1B2C3", "0200AABBCC", Disabled: false,
            DefaultDatabase: "orders", DefaultLanguage: "简体中文"));

        Assert.Contains("CREATE LOGIN [app_user] WITH PASSWORD = 0x0200AABBCC HASHED, SID = 0xA1B2C3", sql);
        Assert.Contains("CHECK_POLICY = OFF", sql);       // HASHED 导入必须关策略
        Assert.Contains("CHECK_EXPIRATION = OFF", sql);
        Assert.Contains("DEFAULT_DATABASE = [orders]", sql);
        Assert.Contains("DEFAULT_LANGUAGE = [简体中文]", sql);
        Assert.DoesNotContain("DISABLE", sql);
    }

    [Fact]
    public void LoginSync_BuildCreateLoginSql_WindowsLoginAndBracketEscaping()
    {
        var win = LoginSync.BuildCreateLoginSql(new LoginSync.LoginInfo(
            @"DOMAIN\svc", "WINDOWS_LOGIN", "010500AB", "", Disabled: false, DefaultDatabase: "", DefaultLanguage: ""));
        Assert.StartsWith("CREATE LOGIN [DOMAIN\\svc] FROM WINDOWS", win);
        Assert.DoesNotContain("PASSWORD", win); // Windows 主体无密码哈希

        var disabled = LoginSync.BuildCreateLoginSql(new LoginSync.LoginInfo(
            "we]rd", "SQL_LOGIN", "AB", "CD", Disabled: true, DefaultDatabase: "", DefaultLanguage: ""));
        Assert.Contains("CREATE LOGIN [we]]rd] WITH PASSWORD = 0xCD HASHED, SID = 0xAB", disabled); // ] 双写转义
        Assert.EndsWith("ALTER LOGIN [we]]rd] DISABLE", disabled); // 禁用态随行
    }

    [Fact]
    public void LoginSync_BuildCreateLoginSql_RejectsNonHexSidOrHash()
    {
        Assert.Throws<SqlServerError>(() => LoginSync.BuildCreateLoginSql(new LoginSync.LoginInfo(
            "x", "SQL_LOGIN", "AB", "zz-not-hex", Disabled: false, DefaultDatabase: "", DefaultLanguage: "")));
        Assert.Throws<SqlServerError>(() => LoginSync.BuildCreateLoginSql(new LoginSync.LoginInfo(
            "x", "SQL_LOGIN", "", "AB", Disabled: false, DefaultDatabase: "", DefaultLanguage: "")));
    }

    [Fact]
    public void LoginSync_FromRow_ParsesAndFiltersUnscriptable()
    {
        static Dictionary<string, string> Row(params (string Key, string Value)[] kv) =>
            kv.ToDictionary(x => x.Key, x => x.Value);

        var sqlLogin = LoginSync.FromRow(Row(
            ("name", "u1"), ("type_desc", "SQL_LOGIN"), ("sid_hex", "AB10"),
            ("password_hash_hex", "0200FF"), ("is_disabled", "True"),
            ("default_database_name", "db"), ("default_language_name", "")));
        Assert.NotNull(sqlLogin);
        Assert.Equal("u1", sqlLogin!.Name);
        Assert.True(sqlLogin.Disabled);

        var winLogin = LoginSync.FromRow(Row(
            ("name", "w"), ("type_desc", "WINDOWS_LOGIN"), ("sid_hex", "CD"),
            ("password_hash_hex", ""), ("is_disabled", "0"),
            ("default_database_name", ""), ("default_language_name", "")));
        Assert.NotNull(winLogin);
        Assert.False(winLogin!.Disabled); // Windows 主体允许空哈希

        Assert.Null(LoginSync.FromRow(Row(               // SQL 登录缺密码哈希：不可脚本化
            ("name", "u2"), ("type_desc", "SQL_LOGIN"), ("sid_hex", "AB"),
            ("password_hash_hex", ""), ("is_disabled", "0"))));
        Assert.Null(LoginSync.FromRow(Row(               // SID 非 hex
            ("name", "u3"), ("type_desc", "SQL_LOGIN"), ("sid_hex", "nothex"),
            ("password_hash_hex", "AA"), ("is_disabled", "0"))));
        Assert.Null(LoginSync.FromRow(Row(               // 名字为空
            ("name", ""), ("type_desc", "SQL_LOGIN"), ("sid_hex", "AB"),
            ("password_hash_hex", "AA"), ("is_disabled", "0"))));
        Assert.Null(LoginSync.FromRow(Row(               // 不支持的主体类型（证书映射等）
            ("name", "c"), ("type_desc", "CERTIFICATE_MAPPED_LOGIN"), ("sid_hex", "AB"),
            ("password_hash_hex", ""), ("is_disabled", "0"))));
    }

    [Fact]
    public void LoginSync_ExistingSidsSql_EscapesNames_AndParsesCaseInsensitive()
    {
        var sql = LoginSync.BuildSelectExistingSidsSql(new List<string> { "u1", "o'brien" });
        Assert.Contains("WHERE name IN ('u1', 'o''brien')", sql); // 单引号双写

        var map = LoginSync.ParseSidMap(new List<Dictionary<string, string>>
        {
            new() { ["name"] = "u1", ["sid_hex"] = "AB" },
            new() { ["name"] = "", ["sid_hex"] = "CD" } // 空名行忽略
        });
        Assert.Single(map);
        Assert.Equal("AB", map["U1"]); // 键大小写不敏感（与 SQL 登录名排序规则一致）
    }

    // ---------- SqlServerError 错误号直传（测试注入基础） ----------

    [Fact]
    public void SqlServerError_SqlErrorNumber_OverrideWinsOverNullInner()
    {
        Assert.Equal(4305, new SqlServerError("t", "m", sqlErrorNumber: 4305).SqlErrorNumber);
        Assert.Null(new SqlServerError("t", "m").SqlErrorNumber);
    }
}

/// <summary>
/// ApplyPendingAsync 行为测试（不发真 SQL）：经 Sql.ExecOverride 注入假 SQL 结果/错误，
/// 本地临时目录 + 真实命名的 .trn 文件驱动游标推进，断言：4326 已应用→跳过且游标照推；
/// 4305 断洞→Error + InitialSyncDone 降标并持久化（触发重种子）；预算耗尽→中途停止不算错误；
/// 游标跨调用推进（内存）并落盘标记文件（重启恢复）。
/// 挂 EnvSensitive 串行集合：写 HOTHA_CONFIG_DIR（NodeStateStore 落盘目录隔离）。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerProviderApplyPendingTests : IDisposable
{
    private const string AppliedMarkerFile = "_hotah_last_applied.txt"; // 与 Provider 内常量同步

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-sqlapply-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-sqlbak-" + Guid.NewGuid().ToString("N"));
    private readonly SqlServerSyncProvider _provider = new();
    private readonly SyncJobDefinition _job = new() { Kind = SyncKind.SqlServer, Name = "sql-test" };
    private readonly object _rec = new();
    private readonly List<string> _executedSqls = new();
    private readonly List<string> _createdFiles = new();
    private readonly Dictionary<string, Func<Task<int>>> _script = new(StringComparer.Ordinal);

    public SqlServerProviderApplyPendingTests()
    {
        Directory.CreateDirectory(_cfgDir);
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        _job.Settings[SettingsKeys.Database] = "testdb";
        _job.Settings[SettingsKeys.BackupDir] = _dir;
        // 假 SQL：按 SQL 文本中出现的 .trn 文件名分派测试脚本；未命中视为成功
        Sql.ExecOverride = (target, cs, sql, ct) =>
        {
            Func<Task<int>>? behavior = null;
            lock (_rec)
            {
                _executedSqls.Add(sql);
                var matched = _script.Keys.FirstOrDefault(k => sql.Contains(k, StringComparison.Ordinal));
                if (matched is not null)
                    behavior = _script[matched];
            }
            return behavior is not null ? behavior() : Task.FromResult(0);
        };
    }

    public void Dispose()
    {
        Sql.ExecOverride = null;
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        try { Directory.Delete(_cfgDir, true); } catch (IOException) { }
    }

    /// <summary>造一个真实命名的 .trn 文件（内容无关紧要：RESTORE 由 ExecOverride 假执行）。</summary>
    private string CreateTrn(int secondsAgo)
    {
        var name = LogBackupFile.Name(DateTime.UtcNow.AddSeconds(-secondsAgo));
        // 产物按任务子目录布局；该目录尚未建立时写平铺目录（覆盖「升级后首轮把旧布局归入任务目录」的场景）。
        // 任务目录建立后再往平铺目录写，产品不会看到——真实部署里新文件总是由 Provider 直接写进任务目录
        var taskDir = BackupLayout.TaskDir(_dir, _job.Settings[SettingsKeys.Database], _job.Id);
        File.WriteAllText(Path.Combine(Directory.Exists(taskDir) ? taskDir : _dir, name), "x");
        lock (_rec) _createdFiles.Add(name);
        return name;
    }

    private void SetScript(string fileName, Func<Task<int>> behavior)
    {
        lock (_rec) _script[fileName] = behavior;
    }

    /// <summary>按执行顺序把 SQL 文本映射回它针对的 .trn 文件名。</summary>
    private IReadOnlyList<string> ExecutedOrder()
    {
        lock (_rec)
            return _executedSqls
                .Select(sql => _createdFiles.FirstOrDefault(f => sql.Contains(f, StringComparison.Ordinal)))
                .Where(f => f is not null)
                .Select(f => f!)
                .ToList();
    }

    // 应用游标标记落在该任务自己的子目录（每个任务的备份互不混装，见 BackupLayout）
    private string ReadMarker() =>
        File.ReadAllText(Path.Combine(BackupLayout.TaskDir(_dir, _job.Settings[SettingsKeys.Database], _job.Id), AppliedMarkerFile)).Trim();

    private static Task<int> SqlError(int number, string message) =>
        Task.FromException<int>(new SqlServerError("test", message, sqlErrorNumber: number));

    [Fact]
    public async Task CatchUp_Skips4326_AndAdvancesCursorThroughIt()
    {
        var f1 = CreateTrn(90);
        var f2 = CreateTrn(60);
        SetScript(f1, () => SqlError(4326, "SQL 错误 4326: 此备份集中的日志已应用"));
        NodeStateStore.SetInitialSyncDone(_job.Id, true); // 预置 true：断言 4326 不触发重种子

        var ok = await _provider.CatchUpAsync(_job, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(ok);                                  // 全部处理完（含跳过）= 追平
        Assert.Equal(new[] { f1, f2 }, ExecutedOrder());  // 两个文件都尝试过 RESTORE
        Assert.Equal(f2, ReadMarker());                   // 游标越过 4326 文件推进到 f2
        var st = _provider.GetStatus(_job.Id);
        Assert.True(st.InitialSyncDone);                  // 4326 幂等跳过，不降重种子标记
        Assert.Null(st.LastError);
    }

    [Fact]
    public async Task CatchUp_4305_MarksReseed_AndStopsBeforeGap()
    {
        var f1 = CreateTrn(90);
        var f2 = CreateTrn(60);
        var f3 = CreateTrn(30); // 断洞之后的文件：不应被应用
        SetScript(f2, () => SqlError(4305, "SQL 错误 4305: 此备份集中的日志太旧，无法应用到数据库"));
        NodeStateStore.SetInitialSyncDone(_job.Id, true);

        var ok = await _provider.CatchUpAsync(_job, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.False(ok);                                 // 断洞未追平
        Assert.Equal(new[] { f1, f2 }, ExecutedOrder());  // f3 未触达
        Assert.Equal(f1, ReadMarker());                   // 游标停在断洞前
        var st = _provider.GetStatus(_job.Id);
        Assert.Equal("Error", st.State);
        Assert.NotNull(st.LastError);
        Assert.Contains("4305", st.LastError!);
        Assert.False(st.InitialSyncDone);                 // 断洞 → 降标记触发引擎重种子
        Assert.False(NodeStateStore.GetInitialSyncDone(_job.Id)); // 且已持久化（重启不丢）
    }

    [Fact]
    public async Task CatchUp_BudgetExhaustion_StopsMidway_WithoutError()
    {
        var f1 = CreateTrn(90);
        var f2 = CreateTrn(60);
        // 预算(500ms) 与单文件耗时(600ms) 拉开差距：首轮预算检查离 Stopwatch 启动仅数微秒，
        // CI 高负载下也不至于进门即超时（那样会连 f1 都不执行，断言误报）
        SetScript(f1, async () => { await Task.Delay(600).ConfigureAwait(false); return 0; });

        var ok = await _provider.CatchUpAsync(_job, TimeSpan.FromMilliseconds(500), CancellationToken.None);

        Assert.False(ok);                                 // 预算耗尽仍有剩余
        Assert.Equal(new[] { f1 }, ExecutedOrder());      // 只应用了 f1，第二轮循环前预算已尽
        Assert.Equal(f1, ReadMarker());
        var st = _provider.GetStatus(_job.Id);
        Assert.Null(st.LastError);                        // 预算耗尽不是错误（接管追平的常规退路）
    }

    [Fact]
    public async Task CatchUp_CursorAdvancesAcrossInvocations_AndPersistsToDisk()
    {
        var f1 = CreateTrn(90);
        var ok1 = await _provider.CatchUpAsync(_job, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(ok1);
        Assert.Equal(new[] { f1 }, ExecutedOrder());

        var f2 = CreateTrn(30); // 追平后新到的文件
        var ok2 = await _provider.CatchUpAsync(_job, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.True(ok2);
        Assert.Equal(new[] { f1, f2 }, ExecutedOrder());  // 第二次只执行 f2（内存游标已越过 f1）
        Assert.Equal(f2, ReadMarker());                   // 游标同时持久化在标记文件（重启恢复依据）
    }
}
