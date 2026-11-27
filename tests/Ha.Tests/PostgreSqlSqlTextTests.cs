using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// PostgreSQL 同步模块纯函数测试：版本能力矩阵（10~17）、LSN 解析与追平判定、
/// 标识符白名单、连接串构造（密码转义）。
/// </summary>
public class PostgreSqlSqlTextTests
{
    // ---------- PgVersion 能力矩阵 ----------

    [Theory]
    [InlineData("PostgreSQL 10.23, compiled by Visual C++ build 1800, 64-bit", 10, 23)]
    [InlineData("PostgreSQL 11.22", 11, 22)]
    [InlineData("PostgreSQL 12.18", 12, 18)]
    [InlineData("PostgreSQL 13.16", 13, 16)]
    [InlineData("PostgreSQL 14.13", 14, 13)]
    [InlineData("PostgreSQL 15.8", 15, 8)]
    [InlineData("PostgreSQL 16.4, compiled by Visual C++ build 1938, 64-bit", 16, 4)]
    [InlineData("PostgreSQL 17.0", 17, 0)]
    public void Parse_VersionString_10to17(string text, int major, int minor)
    {
        var v = PgVersion.Parse(text);
        Assert.NotNull(v);
        Assert.Equal(major, v!.Major);
        Assert.Equal(minor, v.Minor);
        Assert.True(v.IsSupported);
    }

    [Theory]
    [InlineData(10, false, false)]   // recovery.conf、pg_ctl promote
    [InlineData(11, false, false)]
    [InlineData(12, true, true)]     // standby.signal 与 pg_promote() 均自 12 起（PG12 Release Notes）
    [InlineData(13, true, true)]
    [InlineData(17, true, true)]
    public void Capabilities_Matrix(int major, bool signal, bool promote)
    {
        var v = new PgVersion(major, 0);
        Assert.Equal(signal, v.UsesStandbySignal);
        Assert.Equal(promote, v.HasSqlPromote);
        // HasWalReceiverLag 已删除：pg_stat_wal_receiver 根本没有 replay_lag 列（官方文档 Table 28.16），
        // 该能力声明是不实信息；滞后口径改为 now()-pg_last_xact_replay_timestamp()（10 起可用，无版本分界）
    }

    [Theory]
    [InlineData("PostgreSQL 9.6.24")]   // 9.x 不支持
    [InlineData("postgres 18 beta")]
    [InlineData("")]
    [InlineData("no version here!")]
    public void Parse_UnsupportedOrNull_ReturnsNullOrUnsupported(string text)
    {
        var v = PgVersion.Parse(text);
        // 9.6 可解析但不支持；垃圾串解析为 null
        if (v is not null) Assert.False(v.IsSupported, $"{v} 应不受支持");
    }

    [Fact]
    public void IsSupported_18_PendingVerification_Rejected()
    {
        // 版本口径（审计修正）：IsSupported 与 SupportedVersions 统一 10~17；18 未双机实测验证，保守拒绝
        Assert.False(new PgVersion(18, 0).IsSupported);
        Assert.True(new PgVersion(17, 99).IsSupported);
    }

    // ---------- LSN ----------

    [Theory]
    [InlineData("0/16B374D8", 0x16B374D8UL)]
    [InlineData("1/0", 0x100000000UL)]
    [InlineData("2/AB", 0x2000000ABUL)]
    public void Lsn_Parse(string lsn, ulong expected)
    {
        Assert.Equal(expected, Lsn.Parse(lsn));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0/XYZ")]
    [InlineData("0/1/2")]
    public void Lsn_Parse_Invalid_ReturnsNull(string? lsn)
    {
        Assert.Null(Lsn.Parse(lsn));
    }

    [Fact]
    public void Lsn_Diff_CatchesUp()
    {
        Assert.Equal(0UL, Lsn.Diff("0/100", "0/100"));
        Assert.Equal(0x100UL, Lsn.Diff("0/200", "0/100"));
        Assert.Equal(0UL, Lsn.Diff("0/100", "0/200")); // 备超前不产生负数
        Assert.Null(Lsn.Diff("bad", "0/100"));
    }

    [Fact]
    public void Lsn_Describe_HumanReadable()
    {
        Assert.Equal("已追平", Lsn.Describe(0));
        Assert.Equal("落后 512 B", Lsn.Describe(512));
        Assert.Contains("KB", Lsn.Describe(2048));
        Assert.Contains("MB", Lsn.Describe(5 * 1024 * 1024));
        Assert.Equal("未知", Lsn.Describe(null));
    }

    // ---------- 标识符 ----------

    [Theory]
    [InlineData("hotha_slot", null)]
    [InlineData("Slot_1", null)]
    [InlineData("_private", null)]
    public void Ident_Valid(string name, string? _)
    {
        Assert.Null(PgIdent.Validate(name, "复制槽名称"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]      // 数字开头
    [InlineData("my-slot")]   // 连字符
    [InlineData("drop; --")]  // 注入面
    [InlineData("槽名")]
    public void Ident_Invalid(string name)
    {
        Assert.NotNull(PgIdent.Validate(name, "复制槽名称"));
    }

    // ---------- 连接串 ----------

    [Fact]
    public void ConnString_ContainsCoreParts()
    {
        var cs = PgConnString.Build("127.0.0.1", 5432, "postgres", "secret");
        Assert.Contains("Host=127.0.0.1", cs);
        Assert.Contains("Port=5432", cs);
        Assert.Contains("Username=postgres", cs);
        Assert.Contains("Database=postgres", cs);
        Assert.Contains("SSL Mode=Prefer", cs);
    }

    [Fact]
    public void ConnString_EscapesPasswordSpecials()
    {
        // Npgsql 连接串遵循 DbConnectionStringBuilder 语义：单引号包裹、内层单引号双写、反斜杠为字面量
        var withQuoteAndBackslash = PgConnString.Build("h", 5432, "u", "p@ss\"\\word");
        Assert.Contains("Password='p@ss\"\\word'", withQuoteAndBackslash);

        var withSingleQuote = PgConnString.Build("h", 5432, "u", "p'q");
        Assert.Contains("Password='p''q'", withSingleQuote);
    }

    [Theory]
    [InlineData("", 5432)]
    [InlineData("h", 0)]
    [InlineData("h", 70000)]
    public void ConnString_InvalidArgs_Throw(string host, int port)
    {
        Assert.ThrowsAny<ArgumentException>(() => PgConnString.Build(host, port, "u", "p"));
    }

    [Fact]
    public void ServiceName_Guess()
    {
        Assert.Equal("postgresql-x64-16", PgConnString.GuessServiceName(new PgVersion(16, 4)));
        Assert.Null(PgConnString.GuessServiceName(null));
    }

    // ---------- hotha-restore.json 序列化往返 ----------

    [Fact]
    public void RestoreCommand_RoundTrips()
    {
        // PrimaryConnInfo 字段已删除（审计：死字段——备侧 primary_conninfo 由 WriteStandbyConfigAsync
        // 按本机 Settings 现算，主侧预写模板从未被读取），断言随之移除
        var cmd = new RestoreCommand
        {
            JobId = "job01",
            DataDir = @"C:\Program Files\PostgreSQL\16\data",
            MajorVersion = 16,
            ServiceName = "postgresql-x64-16",
            CreatedUtc = new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc),
        };
        var json = cmd.Serialize();
        Assert.DoesNotContain("primaryConnInfo", json);
        var back = RestoreCommand.Deserialize(json);
        Assert.NotNull(back);
        Assert.Equal(cmd.JobId, back!.JobId);
        Assert.Equal(cmd.DataDir, back.DataDir);
        Assert.Equal(cmd.MajorVersion, back.MajorVersion);
        Assert.Equal(cmd.ServiceName, back.ServiceName);
        Assert.Equal(cmd.CreatedUtc, back.CreatedUtc);
    }

    [Fact]
    public void RestoreCommand_NullServiceName_OmittedInJson_AndRoundTrips()
    {
        var cmd = new RestoreCommand { JobId = "j2", DataDir = @"D:\pgdata", MajorVersion = 13 };
        var json = cmd.Serialize();
        Assert.DoesNotContain("serviceName", json);
        var back = RestoreCommand.Deserialize(json);
        Assert.NotNull(back);
        Assert.Null(back!.ServiceName);
        Assert.Equal(13, back.MajorVersion);
    }

    [Fact]
    public void RestoreCommand_CorruptJson_ReturnsNull()
        => Assert.Null(RestoreCommand.Deserialize("{ not valid json !!!"));

    // ---------- PgTools 命令行参数（e2e 实测教训：-u 小写导致 pg_basebackup illegal option 直接退出） ----------

    [Fact]
    public void PrimaryConnInfo_FullQuotedLine_PasswordDoubledQuotes()
    {
        var line = PgConnString.PrimaryConnInfo("127.0.0.1", 5432, "postgres", "p'w");
        // 整体单引号包裹（裸写会让 PG 报 .0 语法错误拒绝启动）
        Assert.StartsWith("primary_conninfo = '", line);
        Assert.EndsWith("'", line);
        // GUC 层去掉外层引号 = libpq 连接串原文；外层的 '' 只来自内层 '
        var conn = FakePgWorld.Guc(line, "primary_conninfo");
        Assert.NotNull(conn);
        Assert.Contains("host='127.0.0.1'", conn);
        Assert.Contains("password='p\\'w'", conn);
        // libpq 层解析后得到原口令
        var parsed = FakePgWorld.ParseConnInfo(conn!);
        Assert.Equal("p'w", parsed["password"]);
        Assert.Equal("postgres", parsed["user"]);
        Assert.Equal("5432", parsed["port"]);
    }

    [Fact]
    public void BaseBackupArgs_UsesCapitalU_ForUsername()
    {
        var args = PgTools.BaseBackupArgs("127.0.0.1", 5432, "postgres", @"C:\seed", "hotha_slot");
        // pg_basebackup 用户名参数是大写 -U；小写 -u 是非法选项（退出码 1，illegal option -- u）
        var userIndex = args.Select((a, i) => (a, i)).First(t => t.a == "postgres").i;
        Assert.Equal("-U", args[userIndex - 1]);
        Assert.DoesNotContain("-u", args);
        Assert.Contains("-D", args);
        Assert.Contains("-R", args);
        Assert.Contains("--slot=hotha_slot", args);
    }

    [Fact]
    public void RewindArgs_SourceServer_ContainsHostPortUser_NoPassword()
    {
        var args = PgTools.RewindArgs(@"D:\pgdata", "10.0.0.2", 5433, "postgres");
        var src = args.Single(a => a.StartsWith("--source-server=", StringComparison.Ordinal));
        // 密码只走 PGPASSWORD，绝不出现在命令行
        Assert.DoesNotContain("password", string.Join(" ", args), StringComparison.OrdinalIgnoreCase);
        // 值按 libpq 规则引用（单引号包裹），解析后得到原值
        var parsed = FakePgWorld.ParseConnInfo(src["--source-server=".Length..]);
        Assert.Equal("10.0.0.2", parsed["host"]);
        Assert.Equal("5433", parsed["port"]);
        Assert.Equal("postgres", parsed["user"]);
        Assert.Equal("postgres", parsed["dbname"]);
    }

}
