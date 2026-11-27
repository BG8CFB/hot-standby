using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// PostgreSQL 模块的纯函数回归测试（不触库、不触盘、不碰进程级环境）：
/// 连接串三层引用（DBP-08 / SEC-04）、流复制状态判定（DBP-03 / 04 / 07 / 14）、复制槽保留上限与退避（DBP-01 / 02）、
/// 尺寸解析与限速格式（DBP-17 / 18）、hba 规则粗判（DBP-16）、服务 binpath 解析（DBP-10）。
/// </summary>
public class PgPureLogicTests
{
    // ---------- 连接串：libpq 层 + GUC 层（DBP-08） ----------

    [Theory]
    [InlineData("p@ss word")]          // 空格：未引用时被当成参数分隔符
    [InlineData("p'w")]                // 单引号
    [InlineData("p\\w")]               // 反斜杠
    [InlineData("a b'c\\d\"e=f")]      // 组合（PG16 真实引擎实测可建流复制的口令）
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("")]
    [InlineData("'; drop role postgres; --")]
    public void ConnInfo_PasswordSpecials_RoundTripThroughLibpqParsing(string password)
    {
        var conn = PgConnString.ConnInfo("10.0.0.2", 5432, "postgres", password, "hotha");

        // libpq 层：值一律单引号包裹，内层 ' 与 \ 用反斜杠转义
        Assert.Contains("host='10.0.0.2'", conn);
        Assert.Contains("user='postgres'", conn);
        var parsed = FakePgWorld.ParseConnInfo(conn);
        Assert.Equal("10.0.0.2", parsed["host"]);
        Assert.Equal("5432", parsed["port"]);
        Assert.Equal("postgres", parsed["user"]);
        if (password.Length == 0) Assert.False(parsed.ContainsKey("password")); // 空口令不写，交给 PGPASSWORD
        else Assert.Equal(password, parsed["password"]);
        Assert.Equal("hotha", parsed["application_name"]);
    }

    [Theory]
    [InlineData("p@ss word")]
    [InlineData("p'w")]
    [InlineData("p\\w")]
    [InlineData("a b'c\\d\"e=f")]
    public void PrimaryConnInfo_TwoLayerQuoting_GucThenLibpqRoundTrips(string password)
    {
        var line = PgConnString.PrimaryConnInfo("10.0.0.2", 5432, "postgres", password);
        Assert.StartsWith("primary_conninfo = '", line);
        Assert.EndsWith("'", line);

        // GUC 层：整体单引号包裹、内层单引号双写——去掉外层引号后应还原出 libpq 连接串原文
        var connFromGuc = FakePgWorld.Guc(line, "primary_conninfo");
        Assert.NotNull(connFromGuc);
        Assert.DoesNotContain("''", connFromGuc!); // 双写只属于外层
        var parsed = FakePgWorld.ParseConnInfo(connFromGuc!);
        Assert.Equal(password, parsed["password"]);
        Assert.Equal("postgres", parsed["user"]);
    }

    [Fact]
    public void ConnInfo_OmitsPasswordAndSslModeByDefault()
    {
        var conn = PgConnString.ConnInfo("h", 5432, "u", null, "hotha");
        Assert.DoesNotContain("password", conn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sslmode", conn, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("host='h' port='5432' user='u' dbname='postgres' application_name='hotha'", conn);
    }

    [Fact]
    public void ConnInfo_InvalidArgs_Throw()
    {
        Assert.ThrowsAny<ArgumentException>(() => PgConnString.ConnInfo("", 5432, "u", "p", "a"));
        Assert.ThrowsAny<ArgumentException>(() => PgConnString.ConnInfo("h", 0, "u", "p", "a"));
        Assert.ThrowsAny<ArgumentException>(() => PgConnString.PrimaryConnInfo("h", 70000, "u", "p"));
    }

    // ---------- 连接串：Npgsql 管理连接（SEC-04） ----------

    [Fact]
    public void AdminConnString_DefaultSslModeStaysPrefer_CompatibleWithExistingDeployments()
    {
        var cs = PgConnString.Build("127.0.0.1", 5432, "postgres", "secret");
        Assert.Contains("SSL Mode=Prefer", cs);
        Assert.DoesNotContain("Root Certificate", cs);
    }

    [Theory]
    [InlineData("VerifyCA", null, "VerifyCA")]
    [InlineData("verify-full", null, "VerifyFull")]
    [InlineData(null, @"C:\ca\pg-root.pem", "VerifyFull")]   // 给了 CA 证书而未指定模式：按最强校验
    [InlineData("Require", @"C:\ca\pg-root.pem", "Require")]
    [InlineData("bogus", null, "Prefer")]                      // 非法取值不炸连接，回退缺省（校验层另报）
    public void AdminConnString_SslSettings(string? mode, string? rootCert, string expected)
    {
        var cs = PgConnString.Build("h", 5432, "u", "p", 5, mode, rootCert);
        Assert.Contains("SSL Mode=" + expected, cs);
        if (rootCert is not null) Assert.Contains("Root Certificate=", cs);
        else Assert.DoesNotContain("Root Certificate", cs);
    }

    [Fact]
    public void ConnInfo_AppliesSslModeToWalReceiverWhenConfigured()
    {
        var line = PgConnString.PrimaryConnInfo("h", 5432, "u", "p", "hotha", "VerifyFull", @"C:\ca.pem");
        var conn = FakePgWorld.Guc(line, "primary_conninfo")!;
        var parsed = FakePgWorld.ParseConnInfo(conn);
        Assert.Equal("verify-full", parsed["sslmode"]);
        Assert.Equal(@"C:\ca.pem", parsed["sslrootcert"]);
    }

    [Fact]
    public void RewindArgs_SourceServerIsLibpqQuoted_NoPassword()
    {
        var args = PgTools.RewindArgs(@"D:\pgdata", "10.0.0.2", 5433, "repl user'x\\y");
        var src = args.Single(a => a.StartsWith("--source-server=", StringComparison.Ordinal));
        Assert.DoesNotContain("password", src, StringComparison.OrdinalIgnoreCase);
        var parsed = FakePgWorld.ParseConnInfo(src["--source-server=".Length..]);
        Assert.Equal("10.0.0.2", parsed["host"]);
        Assert.Equal("5433", parsed["port"]);
        Assert.Equal("repl user'x\\y", parsed["user"]);
        Assert.Equal("postgres", parsed["dbname"]);
    }

    [Fact]
    public void BaseBackupArgs_OptionalMaxRate()
    {
        var plain = PgTools.BaseBackupArgs("127.0.0.1", 5432, "postgres", @"C:\seed", "hotha_slot");
        Assert.DoesNotContain(plain, a => a.StartsWith("--max-rate"));
        var limited = PgTools.BaseBackupArgs("127.0.0.1", 5432, "postgres", @"C:\seed", "hotha_slot", "100M");
        Assert.Contains("--max-rate=100M", limited);
        Assert.Contains("--slot=hotha_slot", limited);
    }

    [Fact]
    public void BaseBackupArgs_SlotIsOptional()
    {
        var free = PgTools.BaseBackupArgs("127.0.0.1", 5432, "postgres", @"C:\seed", null);
        Assert.DoesNotContain(free, a => a.StartsWith("--slot"));
        Assert.Contains("-R", free);
    }

    [Fact]
    public void ResultCell_ArraysRenderLikePostgresText()
    {
        // pg_hba_file_rules.database 是 text[]：Npgsql 给 string[]，按 PG 文本形态输出，判定才认得出 replication / all
        Assert.Equal("{all}", PgAdminClient.RenderCell(new[] { "all" }));
        Assert.Equal("{all,appdb}", PgAdminClient.RenderCell(new[] { "all", "appdb" }));
        Assert.Equal("host", PgAdminClient.RenderCell("host"));
        Assert.Equal("", PgAdminClient.RenderCell(null));
        Assert.Equal("True", PgAdminClient.RenderCell(true));
    }

    // ---------- 接管新鲜度门控（DBP-03） ----------

    private static readonly DateTime Now = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LagGate_StreamingAndFullyReplayed_IsUnknown_Allowed()
    {
        var r = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "streaming", "0/100", "0/100", null), null, Now);
        Assert.Null(r.Lag);
        Assert.Null(r.BlockReason);
    }

    [Fact]
    public void LagGate_ReceiverGone_FullyReplayed_ReportsTimeSinceLastContact()
    {
        // 主库刚死几秒：可能陈旧的时长=距最近一次 streaming 的时间，交给引擎按 MaxReplicaLagSec 比较
        var justBroke = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "", "0/100", "0/100", Now.AddDays(-3)),
            Now.AddSeconds(-5), Now);
        Assert.Equal(TimeSpan.FromSeconds(5), justBroke.Lag);
        Assert.Null(justBroke.BlockReason);

        // 断连三小时：即便主库空闲（没有回放事务）、位点相等，也不能再当成「检测不可用」放行
        var stale = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "", "0/100", "0/100", Now.AddHours(-3).AddSeconds(-1)),
            Now.AddHours(-3), Now);
        Assert.Equal(TimeSpan.FromHours(3), stale.Lag);
        Assert.Null(stale.BlockReason);
    }

    [Fact]
    public void LagGate_ReceiverGone_NeverObservedStreaming_FallsBackToLastReplayedTransaction()
    {
        // 服务重启后丢了「最近 streaming」记录：最后回放的事务 20s 前 → 至少 20s 前还在同步
        var r = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "", "0/100", "0/100", Now.AddSeconds(-20)), null, Now);
        Assert.Equal(TimeSpan.FromSeconds(20), r.Lag);
    }

    [Fact]
    public void LagGate_ReceiverGone_NoReferenceAtAll_IsUnknown()
    {
        var r = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "", "0/100", "0/100", null), null, Now);
        Assert.Null(r.Lag);
        Assert.Null(r.BlockReason);
    }

    [Fact]
    public void LagGate_UnreplayedWal_Blocks()
    {
        // 链路已断、中继没重放完：确定陈旧
        var gone = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "", "0/200", "0/100", Now.AddMinutes(-5)), Now.AddMinutes(-5), Now);
        Assert.Null(gone.Lag);
        Assert.Contains("确定陈旧", gone.BlockReason);
        Assert.Contains("256 B", gone.BlockReason); // 还差多少要说清

        // 在线但有未回放 WAL：能量化就给时长
        var streaming = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "streaming", "0/200", "0/100", Now.AddSeconds(-30)), null, Now);
        Assert.Equal(TimeSpan.FromSeconds(30), streaming.Lag);
        Assert.Null(streaming.BlockReason);

        // 在线、有未回放 WAL、估不出时间：确定存在
        var noTs = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(true, "streaming", "0/200", "0/100", null), null, Now);
        Assert.Null(noTs.Lag);
        Assert.NotNull(noTs.BlockReason);
    }

    [Fact]
    public void LagGate_NotInRecovery_IsNotApplicable()
    {
        var r = PgReplicationLogic.EvaluateLagGate(new PgStandbyView(false, "", null, null, null), null, Now);
        Assert.Null(r.Lag);
        Assert.Null(r.BlockReason);
    }

    // ---------- 备侧状态与滞后读数（DBP-04 / DBP-07） ----------

    [Fact]
    public void Standby_IdlePrimary_FullyReplayed_IsCaughtUpWithZeroLag()
    {
        // 主库一个周末没写入：没有回放事务时间戳，也不得把延迟报成无限增大
        var (state, lagSec, lag) = PgReplicationLogic.EvaluateStandby(new PgStandbyView(true, "streaming", "0/100", "0/100", null), Now);
        Assert.Equal("CaughtUp", state);
        Assert.Equal(0, lagSec);
        Assert.Contains("已追平", lag);

        var idleWithOldTx = PgReplicationLogic.EvaluateStandby(new PgStandbyView(true, "streaming", "0/100", "0/100", Now.AddDays(-2)), Now);
        Assert.Equal("CaughtUp", idleWithOldTx.Item1);
        Assert.Equal(0, idleWithOldTx.Item2);
    }

    [Fact]
    public void Standby_ReceivingButBehind_IsSyncingWithMeasuredLag()
    {
        var (state, lagSec, lag) = PgReplicationLogic.EvaluateStandby(new PgStandbyView(true, "streaming", "1/0", "0/F00000", Now.AddSeconds(-12)), Now);
        Assert.Equal("Syncing", state);
        Assert.Equal(12, lagSec);
        Assert.Contains("未回放", lag);
        Assert.Contains("GB", lag);
    }

    [Theory]
    [InlineData("")]
    [InlineData("starting")]
    [InlineData("stopped")]
    public void Standby_NotStreaming_IsSyncing_UnknownLag(string status)
    {
        var (state, lagSec, lag) = PgReplicationLogic.EvaluateStandby(new PgStandbyView(true, status, "0/100", "0/100", Now.AddDays(-30)), Now);
        Assert.Equal("Syncing", state); // 自动回切门控不能被它满足
        Assert.Null(lagSec);
        Assert.Contains("未连接", lag);
    }

    [Fact]
    public void ReplayLagSeconds_UnknownWhenNoReplayOrClockSkew()
    {
        Assert.Null(PgReplicationLogic.ReplayLagSeconds(null, Now));
        Assert.Null(PgReplicationLogic.ReplayLagSeconds(Now.AddMinutes(5), Now)); // 时钟倒挂
        Assert.Equal(90, PgReplicationLogic.ReplayLagSeconds(Now.AddSeconds(-90), Now));
    }

    // ---------- 追平判定（DBP-14） ----------

    [Fact]
    public void CatchUp_UsesFixedTarget_NotStrictEqualityWithCurrentLsn()
    {
        // 持续写入：主库位点已经越过目标，备库回放到目标之后即追平
        Assert.True(PgReplicationLogic.IsCaughtUp("0/300", "0/300", "0/200"));
        Assert.True(PgReplicationLogic.IsCaughtUp("0/200", "0/200", "0/200"));
        // 还没到目标
        Assert.False(PgReplicationLogic.IsCaughtUp("0/300", "0/180", "0/200"));
        // 到了目标但还有收下来没回放的 WAL
        Assert.False(PgReplicationLogic.IsCaughtUp("0/300", "0/200", "0/200"));
        // 主库不可达：只看已接收 vs 已回放
        Assert.True(PgReplicationLogic.IsCaughtUp("0/300", "0/300", null));
        Assert.False(PgReplicationLogic.IsCaughtUp("0/300", "0/100", null));
        // 从未收到任何 WAL（刚恢复、还没连上主库）
        Assert.False(PgReplicationLogic.IsCaughtUp(null, "0/100", null));
    }

    // ---------- 复制槽保留上限与退避（DBP-01 / 02） ----------

    [Theory]
    [InlineData("12", false)]
    [InlineData("13", true)]
    [InlineData("17", true)]
    public void MaxSlotWalKeepSize_AvailableFrom13(string major, bool available)
    {
        Assert.Equal(available, PgVersion.Parse("PostgreSQL " + major + ".1")!.HasMaxSlotWalKeepSize);
    }

    [Fact]
    public void SlotKeepLimit_AutoIsVolumeProportionalAndClamped()
    {
        Assert.Equal(20L * 1024, PgReplicationLogic.AutoSlotKeepLimitMb(100L * 1024 * 1024 * 1024));
        Assert.Equal(PgReplicationLogic.SlotKeepLimitMinMb, PgReplicationLogic.AutoSlotKeepLimitMb(10L * 1024 * 1024 * 1024));
        Assert.Equal(PgReplicationLogic.SlotKeepLimitMaxMb, PgReplicationLogic.AutoSlotKeepLimitMb(4L * 1024 * 1024 * 1024 * 1024));
        Assert.Equal(PgReplicationLogic.DefaultSlotKeepLimitMb, PgReplicationLogic.AutoSlotKeepLimitMb(null));
    }

    [Fact]
    public void SlotKeepLimit_SettingWins_ExplicitUnlimitedHonored()
    {
        Assert.Equal(10240, PgReplicationLogic.ResolveSlotKeepLimitMb("10GB", 50L * 1024 * 1024 * 1024));
        Assert.Equal(10240, PgReplicationLogic.ResolveSlotKeepLimitMb("10240", null));
        Assert.Equal(-1, PgReplicationLogic.ResolveSlotKeepLimitMb("-1", null));
        Assert.Equal(PgReplicationLogic.AutoSlotKeepLimitMb(200L * 1024 * 1024 * 1024),
            PgReplicationLogic.ResolveSlotKeepLimitMb("auto", 200L * 1024 * 1024 * 1024));
        Assert.Equal(PgReplicationLogic.AutoSlotKeepLimitMb(null), PgReplicationLogic.ResolveSlotKeepLimitMb("garbage", null));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("auto", null)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("10GB", null)]
    [InlineData("2048", null)]
    [InlineData("8MB", "不能小于 16MB")]
    [InlineData("abc", "取值非法")]
    public void SlotKeepSetting_Validated(string? setting, string? expectedFragment)
    {
        var err = PostgreSqlSyncProvider.ValidateSlotKeepSetting(setting);
        if (expectedFragment is null) Assert.Null(err);
        else Assert.Contains(expectedFragment, err);
    }

    [Fact]
    public void RetainedWal_MeasuredFromRestartLsn()
    {
        Assert.Equal(1, PgReplicationLogic.RetainedWalMb("0/0", "0/100000")); // 1MB + 0x100000? 0/100000 = 1048576 B = 1 MB
        Assert.Equal(0, PgReplicationLogic.RetainedWalMb("0/200", "0/100"));  // 备超前不产生负数
        Assert.Null(PgReplicationLogic.RetainedWalMb("", "0/100"));            // 从未被消费过
    }

    [Fact]
    public void SeedBackoff_ExponentialWithCeiling()
    {
        var floor = TimeSpan.FromMinutes(1);
        var ceiling = TimeSpan.FromMinutes(30);
        Assert.Equal(TimeSpan.Zero, PostgreSqlSyncProvider.SeedBackoff(0, floor, ceiling));
        Assert.Equal(floor, PostgreSqlSyncProvider.SeedBackoff(1, floor, ceiling));
        Assert.Equal(TimeSpan.FromMinutes(2), PostgreSqlSyncProvider.SeedBackoff(2, floor, ceiling));
        Assert.Equal(TimeSpan.FromMinutes(8), PostgreSqlSyncProvider.SeedBackoff(4, floor, ceiling));
        Assert.Equal(ceiling, PostgreSqlSyncProvider.SeedBackoff(6, floor, ceiling));
        Assert.Equal(ceiling, PostgreSqlSyncProvider.SeedBackoff(40, floor, ceiling));
        Assert.Equal("30 分钟", PostgreSqlSyncProvider.DescribeWait(ceiling));
        Assert.Equal("45 秒", PostgreSqlSyncProvider.DescribeWait(TimeSpan.FromSeconds(45.2)));
    }

    // ---------- 尺寸解析与限速格式（DBP-17 / 18） ----------

    [Theory]
    [InlineData("10240", "MB", 10240L)]
    [InlineData("10", "GB", 10240L)]
    [InlineData("-1", "MB", -1L)]
    [InlineData("16", "8kB", 1L)]
    [InlineData("2048", "kB", 2L)]
    [InlineData("5", "", 5L)]
    public void SettingToMb(string setting, string unit, long expected)
    {
        Assert.Equal(expected, PgSize.SettingToMb(setting, unit));
    }

    [Fact]
    public void SettingToMb_Unparseable_ReturnsNull()
    {
        Assert.Null(PgSize.SettingToMb("x", "MB"));
        Assert.Null(PgSize.SettingToMb("5", "bogus"));
        Assert.Null(PgSize.SettingToMb("", null));
    }

    [Theory]
    [InlineData("10GB", 10240L)]
    [InlineData("10240", 10240L)]
    [InlineData("1.5gb", 1536L)]
    [InlineData("512kB", 1L)]
    [InlineData("-1", -1L)]
    [InlineData("2 TB", 2097152L)]
    public void ParseMb(string text, long expected)
    {
        Assert.Equal(expected, PgSize.ParseMb(text));
    }

    [Fact]
    public void ParseMb_EmptyOrGarbage_ReturnsNull()
    {
        Assert.Null(PgSize.ParseMb(""));
        Assert.Null(PgSize.ParseMb("10 GB x"));
        Assert.Null(PgSize.ParseMb(null));
    }

    [Theory]
    [InlineData("100M", true)]
    [InlineData("1G", true)]
    [InlineData("102400", true)]
    [InlineData("512 k", true)]
    [InlineData("10MB", false)]   // pg_basebackup 只认单字母单位
    [InlineData("", false)]
    [InlineData("fast", false)]
    [InlineData("1G;", false)]
    public void BaseBackupRateFormat(string text, bool valid)
    {
        Assert.Equal(valid, PgSize.IsValidBaseBackupRate(text));
    }

    [Fact]
    public void BaseBackupRate_Normalized()
    {
        Assert.Equal("100M", PgSize.NormalizeBaseBackupRate("100 m"));
        Assert.Equal("1G", PgSize.NormalizeBaseBackupRate("1g"));
        Assert.Equal("102400", PgSize.NormalizeBaseBackupRate(" 102400 "));
    }

    // ---------- hba 规则粗判（DBP-16）与 standby 配置行识别 ----------

    [Theory]
    [InlineData("host", "{replication}", "{all}", true)]
    [InlineData("hostssl", "{all}", "{postgres}", true)]
    [InlineData("host", "{all,appdb}", "{all}", true)]
    [InlineData("host", "{appdb}", "{all}", false)]        // 库列表里既没有 replication 也没有 all
    [InlineData("local", "{replication}", "{all}", false)]
    [InlineData("host", "replication", "all", true)]        // 单元素时 PG 不加花括号
    public void HbaRule_MatchesReplicationPseudoDatabase(string type, string databases, string users, bool expected)
    {
        var rule = new Dictionary<string, string> { ["type"] = type, ["database"] = databases, ["user_name"] = users };
        Assert.Equal(expected, PostgreSqlSyncProvider.IsReplicationHbaRule(rule));
    }

    [Theory]
    [InlineData("primary_conninfo = 'host=x'", true)]
    [InlineData("  primary_slot_name = 's'", true)]
    [InlineData("port = 5432", true)]
    [InlineData("port=5432", true)]
    [InlineData("work_mem = '8MB'", false)]
    [InlineData("port_file = 'x'", false)]
    [InlineData("# port comment", false)]
    public void StandbyConfig_ManagedLines(string line, bool managed)
    {
        Assert.Equal(managed, PostgreSqlSyncProvider.IsManagedStandbyLine(line));
    }

    // ---------- 服务 binpath 解析（DBP-10） ----------

    [Fact]
    public void BinPath_ExtractsDataDir_QuotedWithChineseAndSpaces()
    {
        const string bin = "\"C:\\Program Files\\PostgreSQL\\16\\bin\\pg_ctl.exe\" runservice -N \"postgresql-x64-16\" -D \"D:\\数据库\\PostgreSQL\\16\\data\" -w";
        Assert.Equal("D:\\数据库\\PostgreSQL\\16\\data", PgServiceControl.ExtractDataDir(bin));
    }

    [Fact]
    public void BinPath_ExtractsDataDir_BareAndLineWrappedForms()
    {
        Assert.Equal(@"E:\pgdata", PgServiceControl.ExtractDataDir(@"pg_ctl.exe runservice -D E:\pgdata -w"));
        // sc qc 在 -D 与值之间折行：两段直接相接
        Assert.Equal(@"D:\data", PgServiceControl.ExtractDataDir(@"-D""D:\data"" -w"));
        Assert.Null(PgServiceControl.ExtractDataDir("pg_ctl.exe runservice -w"));
    }

    // ---------- 只读冻结取值 ----------

    [Theory]
    [InlineData("on", true)]
    [InlineData("True", true)]
    [InlineData("yes", true)]
    [InlineData("1", true)]
    [InlineData("off", false)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public void ReadOnlyOn(string? value, bool expected)
    {
        Assert.Equal(expected, PostgreSqlSyncProvider.IsReadOnlyOn(value));
    }
}
