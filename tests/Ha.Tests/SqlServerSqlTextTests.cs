using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// SQL Server 同步模块纯函数测试：连接串构造、SQL 注入面收敛（标识符/路径转义）、
/// 版本能力判定（2012~2022）、日志备份文件命名与排序（LSN 顺序保证）。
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
}
