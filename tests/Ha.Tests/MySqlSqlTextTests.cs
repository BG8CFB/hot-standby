using Ha.Sync.MySql;

namespace Ha.Tests;

/// <summary>
/// MySQL Provider 纯函数层测试：SqlText（SQL 构造/解析/版本分支）与 MySqlVersion（版本能力判定）。
/// 只测无副作用纯函数——不触库、不起进程，符合「无 MySQL 环境」约束。
/// </summary>
public class MySqlSqlTextTests
{
    // ---- MySqlVersion.Parse ----

    [Theory]
    [InlineData("8.0.36", 8, 0, 36)]
    [InlineData("5.7.44", 5, 7, 44)]
    [InlineData("5.7.44-log", 5, 7, 44)]
    [InlineData("8.0.23", 8, 0, 23)]
    [InlineData("8.4.0", 8, 4, 0)]
    [InlineData("9.1.0", 9, 1, 0)]
    [InlineData("10.11.6-MariaDB", 10, 11, 6)]
    [InlineData("8.0", 8, 0, 0)]
    public void Parse_AcceptsStandardVersionStrings(string input, int major, int minor, int patch)
    {
        var v = MySqlVersion.Parse(input);
        Assert.Equal(new MySqlVersion(major, minor, patch), v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("x.y.z")]
    public void Parse_RejectsGarbage(string input) => Assert.Throws<FormatException>(() => MySqlVersion.Parse(input));

    // ---- 版本能力分支 ----

    [Theory]
    [InlineData("8.0.23", true)]
    [InlineData("8.0.22", false)]
    [InlineData("5.7.44", false)]
    [InlineData("8.4.0", true)]
    [InlineData("9.1.0", true)]
    public void UsesReplicaSyntax_SwitchesAt8023(string ver, bool expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).UsesReplicaSyntax);

    // ---- 复制握手公钥选项：8.0 全系列都要（caching_sha2_password 非加密连接），5.7 不认识 ----

    [Theory]
    [InlineData("5.7.44", null)]
    [InlineData("8.0.11", "GET_MASTER_PUBLIC_KEY")]
    [InlineData("8.0.22", "GET_MASTER_PUBLIC_KEY")]
    [InlineData("8.0.23", "GET_SOURCE_PUBLIC_KEY")]
    [InlineData("8.0.25", "GET_SOURCE_PUBLIC_KEY")]
    [InlineData("8.0.36", "GET_SOURCE_PUBLIC_KEY")]
    [InlineData("8.4.0", "GET_SOURCE_PUBLIC_KEY")]
    public void PublicKeyOption_FollowsReplicaTerminology(string ver, string? expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).PublicKeyOption);

    // 8.0.22 与 8.0.25 实机验证：不带该选项 IO 线程报 2061（Authentication requires secure connection），
    // 带上即握手成功；5.7.44 的 CHANGE MASTER TO 对任何一种写法都是 1064
    [Theory]
    [InlineData("8.0.11", false, "GET_MASTER_PUBLIC_KEY=1")]
    [InlineData("8.0.22", false, "GET_MASTER_PUBLIC_KEY=1")]
    [InlineData("8.0.23", true, "GET_SOURCE_PUBLIC_KEY=1")]
    [InlineData("8.0.25", false, "GET_SOURCE_PUBLIC_KEY=1")]
    [InlineData("8.0.36", false, "GET_SOURCE_PUBLIC_KEY=1")]
    public void BuildChangeReplication_8x_AlwaysRequestsPublicKey(string ver, bool gtid, string clause)
    {
        var sql = SqlText.BuildChangeReplication(MySqlVersion.Parse(ver), "h", 3306, "repl", "x", gtid,
            gtid ? null : "binlog.000001", gtid ? null : 4L);
        Assert.Contains(clause, sql);
    }

    [Theory]
    [InlineData("8.0.26", true)]
    [InlineData("8.0.23", false)] // SQL 侧已改名但 mysqldump 仍用 --master-data
    [InlineData("5.7.44", false)]
    public void SupportsSourceDataDump_SwitchesAt8026(string ver, bool expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).SupportsSourceDataDump);

    [Theory]
    [InlineData("8.4.0", true)]
    [InlineData("8.0.36", false)]
    [InlineData("5.7.44", false)]
    public void PrefersBinaryLogStatus_SwitchesAt84(string ver, bool expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).PrefersBinaryLogStatus);

    [Theory]
    [InlineData("5.7.44", true)]
    [InlineData("8.0.36", true)]
    [InlineData("8.4.5", true)]
    [InlineData("5.6.50", false)]
    [InlineData("5.5.62", false)]
    public void IsSupported_Matches57And8x(string ver, bool expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).IsSupported);

    // ---- 标识符与字面量安全 ----

    [Theory]
    [InlineData("appdb", "`appdb`")]
    [InlineData("my_db_2", "`my_db_2`")]
    [InlineData("订单库", "`订单库`")] // CJK 库名放行
    public void QuoteIdentifier_WrapsValidNames(string name, string expected) =>
        Assert.Equal(expected, SqlText.QuoteIdentifier(name));

    [Theory]
    [InlineData("db; DROP TABLE x")]
    [InlineData("db'")]
    [InlineData("db`x")]
    [InlineData("my db")]
    [InlineData("db--")]
    [InlineData("")]
    [InlineData("   ")]
    public void QuoteIdentifier_RejectsInjectionOrEmpty(string name) =>
        Assert.Throws<ArgumentException>(() => SqlText.QuoteIdentifier(name));

    [Fact]
    public void QuoteIdentifier_RejectsOver64Chars()
    {
        var longName = new string('a', 65);
        Assert.Throws<ArgumentException>(() => SqlText.QuoteIdentifier(longName));
    }

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("p@ss'w", "'p@ss''w'")]
    [InlineData("back\\slash", "'back\\\\slash'")]
    [InlineData("", "''")]
    public void EscapeLiteral_DoublesQuotesAndBackslashes(string input, string expected) =>
        Assert.Equal(expected, SqlText.EscapeLiteral(input));

    // ---- CHANGE REPLICATION / CHANGE MASTER 构造 ----

    [Fact]
    public void BuildChangeReplication_57_Gtid_UsesMasterSyntax()
    {
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(5, 7, 44),
            "192.168.1.10", 3306, "repl", "p@ss'w", gtid: true);
        Assert.StartsWith("CHANGE MASTER TO ", sql);
        Assert.Contains("MASTER_HOST='192.168.1.10'", sql);
        Assert.Contains("MASTER_PORT=3306", sql);
        Assert.Contains("MASTER_USER='repl'", sql);
        Assert.Contains("MASTER_PASSWORD='p@ss''w'", sql);
        Assert.Contains("MASTER_AUTO_POSITION=1", sql);
        Assert.DoesNotContain("SOURCE_", sql);
        Assert.DoesNotContain("GET_SOURCE_PUBLIC_KEY", sql);
        Assert.DoesNotContain("GET_MASTER_PUBLIC_KEY", sql); // 5.7 的 CHANGE MASTER TO 不认识该选项（1064）
    }

    [Fact]
    public void BuildChangeReplication_8026_Gtid_UsesSourceSyntaxWithPublicKey()
    {
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(8, 0, 36),
            "192.168.1.10", 3307, "repl", "secret", gtid: true);
        Assert.StartsWith("CHANGE REPLICATION SOURCE TO ", sql);
        Assert.Contains("SOURCE_HOST='192.168.1.10'", sql);
        Assert.Contains("SOURCE_PORT=3307", sql);
        Assert.Contains("SOURCE_AUTO_POSITION=1", sql);
        Assert.Contains("GET_SOURCE_PUBLIC_KEY=1", sql); // 8.0.26+ 才有
        Assert.DoesNotContain("MASTER_", sql);
    }

    [Fact]
    public void BuildChangeReplication_8023_UsesReplicaSyntaxWithSourcePublicKey()
    {
        // 8.0.23 起 REPLICA 术语生效，GET_SOURCE_PUBLIC_KEY 随同一批改名出现（8.0.25 实机接受）
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(8, 0, 23),
            "10.0.0.2", 3306, "repl", "x", gtid: true);
        Assert.StartsWith("CHANGE REPLICATION SOURCE TO ", sql);
        Assert.Contains("GET_SOURCE_PUBLIC_KEY=1", sql);
        Assert.DoesNotContain("GET_MASTER_PUBLIC_KEY", sql);
    }

    [Fact]
    public void BuildChangeReplication_57_PositionMode_EmitsLogFileAndPos()
    {
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(5, 7, 44),
            "10.0.0.2", 3306, "repl", "x", gtid: false, logFile: "mysql-bin.000007", logPos: 1234);
        Assert.Contains("MASTER_LOG_FILE='mysql-bin.000007'", sql);
        Assert.Contains("MASTER_LOG_POS=1234", sql);
        Assert.DoesNotContain("AUTO_POSITION", sql);
    }

    [Fact]
    public void BuildChangeReplication_80_PositionMode_EmitsSourceLogFile()
    {
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(8, 0, 36),
            "10.0.0.2", 3306, "repl", "x", gtid: false, logFile: "binlog.000003", logPos: 157);
        Assert.Contains("SOURCE_LOG_FILE='binlog.000003'", sql);
        Assert.Contains("SOURCE_LOG_POS=157", sql);
    }

    [Fact]
    public void BuildChangeReplication_PositionModeWithoutCoords_Throws()
    {
        Assert.Throws<ArgumentException>(() => SqlText.BuildChangeReplication(
            new MySqlVersion(5, 7, 44), "h", 3306, "u", "p", gtid: false, logFile: null, logPos: null));
        Assert.Throws<ArgumentException>(() => SqlText.BuildChangeReplication(
            new MySqlVersion(5, 7, 44), "h", 3306, "u", "p", gtid: false, logFile: "f", logPos: 0));
        Assert.Throws<ArgumentException>(() => SqlText.BuildChangeReplication(
            new MySqlVersion(8, 0, 36), "h", 3306, "u", "p", gtid: false, logFile: " ", logPos: 5));
    }

    [Fact]
    public void BuildChangeReplication_EscapesPasswordWithQuote()
    {
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(8, 0, 36),
            "h", 3306, "repl", "a'b'c", gtid: true);
        Assert.Contains("SOURCE_PASSWORD='a''b''c'", sql);
    }

    // ---- REPLICA/SLAVE 命令族 ----

    [Theory]
    [InlineData("8.0.36", "SHOW REPLICA STATUS")]
    [InlineData("5.7.44", "SHOW SLAVE STATUS")]
    public void ShowReplicaStatus_VersionBranch(string ver, string expected) =>
        Assert.Equal(expected, SqlText.ShowReplicaStatus(MySqlVersion.Parse(ver)));

    [Fact]
    public void ReplicaCommandAlt_IsTheOtherSpelling()
    {
        var v8 = new MySqlVersion(8, 0, 36);
        Assert.Equal("SHOW SLAVE STATUS", SqlText.ShowReplicaStatusAlt(v8));
        Assert.Equal("START SLAVE", SqlText.StartReplicaAlt(v8));
        Assert.Equal("STOP SLAVE", SqlText.StopReplicaAlt(v8));
        Assert.Equal("RESET SLAVE ALL", SqlText.ResetReplicaAllAlt(v8));

        var v57 = new MySqlVersion(5, 7, 44);
        Assert.Equal("SHOW REPLICA STATUS", SqlText.ShowReplicaStatusAlt(v57));
        Assert.Equal("START REPLICA", SqlText.StartReplicaAlt(v57));
        Assert.Equal("RESET REPLICA ALL", SqlText.ResetReplicaAllAlt(v57));

        Assert.Equal("START SLAVE", SqlText.StartReplica(v57));
        Assert.Equal("STOP SLAVE", SqlText.StopReplica(v57));
        Assert.Equal("RESET SLAVE ALL", SqlText.ResetReplicaAll(v57));
        Assert.Equal("START REPLICA", SqlText.StartReplica(v8));
        Assert.Equal("STOP REPLICA", SqlText.StopReplica(v8));
        Assert.Equal("RESET REPLICA ALL", SqlText.ResetReplicaAll(v8));
    }

    [Fact]
    public void SetReadOnly_EmitsBothFlags()
    {
        Assert.Equal("SET GLOBAL super_read_only=1, read_only=1", SqlText.SetReadOnly(true));
        Assert.Equal("SET GLOBAL super_read_only=0, read_only=0", SqlText.SetReadOnly(false));
    }

    // ---- mysqldump / mysql 参数 ----

    [Fact]
    public void BuildDumpArgs_8026_UsesSourceData()
    {
        var args = SqlText.BuildDumpArgs(new MySqlVersion(8, 0, 36),
            "localhost", 3306, "root", new[] { "appdb", "user_db" }, @"C:\tmp\seed.sql");
        Assert.Contains("--source-data=2", args);
        Assert.Contains("--single-transaction", args);
        Assert.Contains("--result-file=C:\\tmp\\seed.sql", args);
        Assert.Equal("--databases", args[^3]);
        Assert.Equal("appdb", args[^2]);   // CLI 参数原样直传：反引号是 SQL 语法，mysqldump 会当库名一部分（e2e 实测 1049）
        Assert.Equal("user_db", args[^1]);
        Assert.DoesNotContain("--master-data=2", args);
        Assert.Contains("--add-drop-database", args); // 完全镜像：备机上多出来的表不残留
        Assert.DoesNotContain(args, a => a.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildDumpArgs_57_UsesMasterData()
    {
        var args = SqlText.BuildDumpArgs(new MySqlVersion(5, 7, 44),
            "localhost", 3306, "root", new[] { "appdb" }, "/tmp/seed.sql");
        Assert.Contains("--master-data=2", args);
        Assert.DoesNotContain("--source-data=2", args);
    }

    [Fact]
    public void BuildDumpArgs_EmptyDatabaseList_Throws() =>
        Assert.Throws<ArgumentException>(() => SqlText.BuildDumpArgs(
            new MySqlVersion(8, 0, 36), "localhost", 3306, "root", Array.Empty<string>(), "/tmp/s.sql"));

    [Fact]
    public void BuildDumpArgs_InjectionDatabaseName_Throws() =>
        Assert.Throws<ArgumentException>(() => SqlText.BuildDumpArgs(
            new MySqlVersion(8, 0, 36), "localhost", 3306, "root", new[] { "db`; DROP" }, "/tmp/s.sql"));

    [Fact]
    public void BuildImportArgs_NoPasswordExposed()
    {
        var args = SqlText.BuildImportArgs("localhost", 3306, "root");
        Assert.Contains("--host=localhost", args);
        Assert.Contains("--binary-mode", args);
        Assert.All(args, a => Assert.False(a.Contains("password", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void FilterUserDatabases_ExcludesSystemAndDuplicates()
    {
        var result = SqlText.FilterUserDatabases(new[]
            { "mysql", "information_schema", "performance_schema", "sys", "appdb", " AppDb ", "userdb", "" });
        Assert.Equal(new[] { "appdb", "userdb" }, result);
    }

    // ---- dump 坐标解析 ----

    [Fact]
    public void ParseDumpCoordinates_MasterDataComment_57()
    {
        var head = "-- Position to start replication or point-in-time recovery from\n" +
                   "-- CHANGE MASTER TO MASTER_LOG_FILE='mysql-bin.000004', MASTER_LOG_POS=1581;\n";
        var c = SqlText.ParseDumpCoordinates(head);
        Assert.NotNull(c);
        Assert.Equal("mysql-bin.000004", c!.Value.LogFile);
        Assert.Equal(1581, c.Value.LogPos);
    }

    [Fact]
    public void ParseDumpCoordinates_SourceDataComment_80()
    {
        var head = "-- CHANGE REPLICATION SOURCE TO SOURCE_LOG_FILE='binlog.000003', SOURCE_LOG_POS=157;\n";
        var c = SqlText.ParseDumpCoordinates(head);
        Assert.NotNull(c);
        Assert.Equal("binlog.000003", c!.Value.LogFile);
        Assert.Equal(157, c.Value.LogPos);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-- no coordinates here\nCREATE TABLE t(id int);\n")]
    public void ParseDumpCoordinates_NoMatch_ReturnsNull(string head) =>
        Assert.Null(SqlText.ParseDumpCoordinates(head));

    // ---- SHOW REPLICA STATUS 解析 ----

    [Fact]
    public void ParseReplicaStatus_NullRow_ReturnsNull() => Assert.Null(SqlText.ParseReplicaStatus(null));

    [Fact]
    public void ParseReplicaStatus_NewColumnNames()
    {
        var row = new MySqlRow
        {
            ["Replica_IO_Running"] = "Yes",
            ["Replica_SQL_Running"] = "Yes",
            ["Seconds_Behind_Source"] = "0",
            ["Last_IO_Error"] = "",
            ["Last_SQL_Error"] = "",
            ["Executed_Gtid_Set"] = "aaa:1-5",
            ["Retrieved_Gtid_Set"] = "aaa:1-5",
        };
        var s = SqlText.ParseReplicaStatus(row);
        Assert.NotNull(s);
        Assert.True(s!.Value.IoRunning);
        Assert.True(s.Value.SqlRunning);
        Assert.Equal(0, s.Value.SecondsBehind);
        Assert.False(s.Value.HasError);
        Assert.True(SqlText.IsCaughtUp(s));
    }

    [Fact]
    public void ParseReplicaStatus_OldColumnNames()
    {
        var row = new MySqlRow
        {
            ["Slave_IO_Running"] = "Yes",
            ["Slave_SQL_Running"] = "No",
            ["Seconds_Behind_Master"] = "120",
            ["Last_SQL_Error"] = "Error 'Duplicate entry' on query",
        };
        var s = SqlText.ParseReplicaStatus(row);
        Assert.NotNull(s);
        Assert.True(s!.Value.IoRunning);
        Assert.False(s.Value.SqlRunning);
        Assert.Equal(120, s.Value.SecondsBehind);
        Assert.Contains("Duplicate entry", s.Value.LastError);
        Assert.False(SqlText.IsCaughtUp(s));
    }

    [Fact]
    public void IsCaughtUp_FalseWhenBehindOrNull()
    {
        Assert.False(SqlText.IsCaughtUp(null));
        var behind = new ReplicaStatus(true, true, 5, "", "", "");
        Assert.False(SqlText.IsCaughtUp(behind));
        var unknownLag = new ReplicaStatus(true, true, null, "", "", "");
        Assert.False(SqlText.IsCaughtUp(unknownLag)); // Seconds_Behind 为 NULL（线程异常）不算追平
        var errored = new ReplicaStatus(true, true, 0, "io err", "", "");
        Assert.False(SqlText.IsCaughtUp(errored));
    }

    [Fact]
    public void DescribeLag_HumanReadable()
    {
        Assert.Equal("未配置复制", SqlText.DescribeLag(null));
        var stopped = new ReplicaStatus(false, true, null, "", "", "");
        Assert.Equal("复制线程未运行", SqlText.DescribeLag(stopped));
        var lagging = new ReplicaStatus(true, true, 42, "", "", "");
        Assert.Equal("落后 42 秒", SqlText.DescribeLag(lagging));
        var errored = new ReplicaStatus(true, true, 42, "connection refused", "", "");
        Assert.StartsWith("复制错误: connection refused", SqlText.DescribeLag(errored));
    }

    [Fact]
    public void DescribeLag_TruncatesLongError()
    {
        var longErr = new string('x', 500);
        var errored = new ReplicaStatus(true, true, 1, longErr, "", "");
        var text = SqlText.DescribeLag(errored);
        Assert.True(text.Length <= "复制错误: ".Length + 121);
    }

    // ---- GTID 事务计数与延迟估算（Seconds_Behind 为 NULL 的兜底路径） ----

    [Theory]
    [InlineData("", 0L)]
    [InlineData("3E11FA47-71CA-11E1-9E33-C80AA9429562:1-5", 5L)]
    [InlineData("3E11FA47:1-5:7", 6L)]                        // 多区间 1-5 + 单事务 7
    [InlineData("aaa:1-5,bbb:2-4", 8L)]                      // 多 UUID 求和
    [InlineData("aaa:23", 1L)]
    [InlineData("garbage", 0L)]                              // 解析不了按 0（宁缺勿假）
    public void CountGtidTransactions_SumsIntervals(string set, long expected) =>
        Assert.Equal(expected, SqlText.CountGtidTransactions(set));

    [Fact]
    public void EstimateLagSeconds_PrefersSecondsBehind()
    {
        // Seconds_Behind 有值时优先（服务端权威），GTID 差集不参与
        var s = new ReplicaStatus(true, true, 42, "", "aaa:1-10", "aaa:1-3");
        Assert.Equal(42L, SqlText.EstimateLagSeconds(s));
    }

    [Fact]
    public void EstimateLagSeconds_FallsBackToGtidDiff()
    {
        // SQL 线程卡住等场景 Seconds_Behind=NULL：Retrieved(1-10) - Executed(1-3) = 7 个事务
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-3", "aaa:1-10");
        Assert.Equal(7L, SqlText.EstimateLagSeconds(s));
    }

    [Fact]
    public void EstimateLagSeconds_NullWhenBothMissing()
    {
        // 非 GTID 服务器（两个集合都空）且 Seconds_Behind 为 NULL：无法估算
        var s = new ReplicaStatus(true, true, null, "", "", "");
        Assert.Null(SqlText.EstimateLagSeconds(s));
        Assert.Null(SqlText.EstimateLagSeconds(null));
    }

    [Fact]
    public void EstimateLagSeconds_GtidDiffNeverNegative()
    {
        // Executed 多于 Retrieved（自身事务/统计口径抖动）：钳为 0 而不是负数
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-20", "aaa:1-5");
        Assert.Equal(0L, SqlText.EstimateLagSeconds(s));
    }

    [Fact]
    public void IsCaughtUp_TrueWhenGtidSetsEqualAndSecondsBehindNull()
    {
        // 行为更新：Seconds_Behind 为 NULL 但 GTID 已全部执行完 → 判追平（旧行为恒 false，长尾误报）
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-5", "aaa:1-5");
        Assert.True(SqlText.IsCaughtUp(s));
    }

    [Fact]
    public void IsCaughtUp_FalseWhenGtidBacklog()
    {
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-3", "aaa:1-9");
        Assert.False(SqlText.IsCaughtUp(s));
    }

    [Fact]
    public void IsCaughtUp_StillFalseWhenNoGtidAndNullLag()
    {
        // 非 GTID + NULL 延迟维持旧语义：不算追平（无法证明）
        var s = new ReplicaStatus(true, true, null, "", "", "");
        Assert.False(SqlText.IsCaughtUp(s));
    }

    [Fact]
    public void DescribeLag_UsesGtidEstimateWhenSecondsBehindNull()
    {
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-3", "aaa:1-10");
        Assert.Equal("落后约 7 个事务（GTID 估算）", SqlText.DescribeLag(s));
    }

    // ---- server_id 生成：按实例 server_uuid 稳定哈希 ----

    [Fact]
    public void SuggestServerId_StablePerInstance_DistinctAcrossInstances_InValidRange()
    {
        var a = SqlText.SuggestServerId("9bc9c416-e90d-11f1-8fbe-36cb3ea39167");
        var b = SqlText.SuggestServerId("9beb0f07-e90d-11f1-b02a-5ad1951d4862");
        Assert.Equal(a, SqlText.SuggestServerId("9BC9C416-E90D-11F1-8FBE-36CB3EA39167")); // 跨重启稳定（大小写无关）
        Assert.NotEqual(a, b); // 实例间必不同——不依赖网卡枚举顺序，同机双实例也不撞
        foreach (var id in new[] { a, b, SqlText.SuggestServerId(""), SqlText.SuggestServerId(Guid.NewGuid().ToString()) })
        {
            Assert.InRange(id, 2u, uint.MaxValue - 1u);
            Assert.NotEqual(1u, id); // 不落回安装缺省值
        }
    }

    // ---- GTID 集合运算（分叉检测与延迟估算共用） ----

    [Fact]
    public void GtidDifference_IsSetDifference()
    {
        var d = SqlText.GtidDifference("aaa:1-100,b:5-10:20", "aaa:30-60,b:7-8,b2:1-3");
        Assert.Equal("aaa:1-29:61-100,b:5-6:9-10:20", SqlText.ToGtidSet(d));
        Assert.Empty(SqlText.GtidDifference("aaa:1-5", "aaa:1-5"));
        Assert.Empty(SqlText.GtidDifference("", "aaa:1-5"));
        Assert.Empty(SqlText.GtidDifference("garbage", ""));
        // 重叠/相邻区间先合并再求差
        Assert.Equal("aaa:1-4", SqlText.ToGtidSet(SqlText.GtidDifference("aaa:1-3:3-6:8", "aaa:5-8")));
        // 8.0 带标签的 GTID：uuid:tag:seq（与无标签的多区间写法以首个序号段为界）
        Assert.Equal("uuid:tag:1-2", SqlText.ToGtidSet(SqlText.GtidDifference("uuid:tag:1-5", "uuid:tag:3-5")));
        Assert.Equal("aaa:1-5:7", SqlText.ToGtidSet(SqlText.GtidDifference("aaa:1-5:7", "zzz:1")));
        Assert.Equal("aaa:6-8", SqlText.DescribeGtidDifference(SqlText.GtidDifference("aaa:1-8", "aaa:1-5")));
    }

    [Fact]
    public void OutstandingTransactions_SeedHistoryDoesNotMaskBacklog()
    {
        // 审查用例：Executed 里是种子带来的 100 万历史 + 已回放到 1000040；中继日志里是 1000001-1000050
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-1000040", "aaa:1000001-1000050");
        Assert.Equal(10, SqlText.OutstandingTransactions(s));
        Assert.Equal(10L, SqlText.EstimateLagSeconds(s));
        Assert.False(SqlText.IsCaughtUp(s));
        // 旧的「两个全集的计数相减」在这里得 50 − 1000040 < 0 → 钳成 0 → 误判追平
        Assert.True(SqlText.CountGtidTransactions(s.GtidExecuted) > SqlText.CountGtidTransactions(s.GtidRetrieved));
    }

    [Fact]
    public void OutstandingTransactions_UnknownWhenNothingRetrieved_NotZero()
    {
        // IO 线程还没收到任何事务（或非 GTID）：既不能证明追平也不能证明落后 → 未知
        var s = new ReplicaStatus(true, true, null, "", "aaa:1-5", "");
        Assert.Null(SqlText.OutstandingTransactions(s));
        Assert.Null(SqlText.EstimateLagSeconds(s));
        Assert.False(SqlText.IsCaughtUp(s));
        Assert.Null(SqlText.OutstandingTransactions(null));
    }

    [Fact]
    public void ParseReplicaStatus_ReadsSourceIdentityAndErrorNumbers()
    {
        var row = new MySqlRow
        {
            ["Replica_IO_Running"] = "Connecting", ["Replica_SQL_Running"] = "Yes",
            ["Source_Host"] = "node-b", ["Source_Port"] = "3306", ["Source_UUID"] = "9BEB0F07-E90D-11F1-B02A-5AD1951D4862",
            ["Last_IO_Errno"] = "2003", ["Last_IO_Error"] = "Error reconnecting to source", ["Last_SQL_Errno"] = "0", ["Last_SQL_Error"] = "",
        };
        var s = SqlText.ParseReplicaStatus(row)!.Value;
        Assert.False(s.IoRunning);
        Assert.True(s.IoConnecting);
        Assert.True(s.SqlRunning);
        Assert.Equal("node-b", s.SourceHost);
        Assert.Equal(3306, s.SourcePort);
        Assert.Equal("9BEB0F07-E90D-11F1-B02A-5AD1951D4862", s.SourceUuid);
        Assert.Equal(2003, s.IoErrno);
        Assert.False(s.IoErrorIsConfigural); // 连接类错误：源库不可达，不是副本失效
        Assert.False(s.SqlBroken);
        Assert.False(s.IsHealthy);

        var old = SqlText.ParseReplicaStatus(new MySqlRow
        {
            ["Slave_IO_Running"] = "Yes", ["Slave_SQL_Running"] = "No", ["Master_Host"] = "h", ["Master_UUID"] = "u", ["Last_SQL_Errno"] = "1062",
        })!.Value;
        Assert.Equal("h", old.SourceHost);
        Assert.Equal("u", old.SourceUuid);
        Assert.True(old.SqlBroken);
        Assert.Equal(1062, old.SqlErrno);

        Assert.True(new ReplicaStatus(false, true, null, "Could not find first log file name", "", "", IoErrno: 13114).IoStopped); // 8.0.22 实测
        Assert.False(new ReplicaStatus(false, true, null, "Error reconnecting", "", "", IoErrno: 2003, IoConnecting: true).IoStopped);

        // 鉴权/配置类 IO 错误码才撤销就绪
        foreach (var n in new[] { 1044, 1045, 1698, 2061, 1524 })
            Assert.True(new ReplicaStatus(false, true, null, "e", "", "", IoErrno: n).IoErrorIsConfigural, n.ToString());
        Assert.False(new ReplicaStatus(false, true, null, "e", "", "", IoErrno: 2013).IoErrorIsConfigural);
        Assert.True(new ReplicaStatus(true, true, 0, "", "", "").IsHealthy);
    }

    // ---- 应用账号导出：SHOW CREATE USER 文本的拆分与排除规则 ----

    [Theory]
    // 5.7：单引号账号、无口令管理子句
    [InlineData("CREATE USER 'app'@'%' IDENTIFIED WITH 'mysql_native_password' AS '*38BC' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK",
        "'app'@'%'", "IDENTIFIED WITH 'mysql_native_password' AS '*38BC' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK")]
    // 8.0：反引号账号、带口令管理子句；caching_sha2 哈希里含反引号（实机导出的 root@% 样本）
    [InlineData("CREATE USER `root`@`localhost` IDENTIFIED WITH 'caching_sha2_password' AS '$A$005$s0`DOUj8WQ%cMG' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK PASSWORD HISTORY DEFAULT",
        "`root`@`localhost`", "IDENTIFIED WITH 'caching_sha2_password' AS '$A$005$s0`DOUj8WQ%cMG' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK PASSWORD HISTORY DEFAULT")]
    // 8.0：无口令账号
    [InlineData("CREATE USER `nopwd`@`localhost` IDENTIFIED WITH 'caching_sha2_password' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK",
        "`nopwd`@`localhost`", "IDENTIFIED WITH 'caching_sha2_password' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK")]
    public void TrySplitCreateUserText_Accepts57And80Formats(string text, string account, string rest)
    {
        Assert.True(SqlText.TrySplitCreateUserText(text, out var acct, out var remainder));
        Assert.Equal(account, acct);
        Assert.Equal(rest, remainder);
    }

    [Theory]
    [InlineData("")]
    [InlineData("CREATE TABLE t(id int)")]
    [InlineData("CREATE USER")]
    [InlineData("CREATE USER 'o\\'b'@'%' IDENTIFIED WITH 'mysql_native_password'")] // 反斜杠转义的引号：保守拒绝
    public void TrySplitCreateUserText_RejectsUnknownShapes(string text) =>
        Assert.False(SqlText.TrySplitCreateUserText(text, out _, out _));

    [Fact]
    public void TrySplitCreateUserText_AcceptsBinaryHashWithQuoteSemicolonAndEscapes()
    {
        // 8.0.22 实测 300 个随机口令的 caching_sha2_password 账号：哈希是任意字节——控制字节与分号原样出现，
        // 换行/引号被服务端转义成 \n 与 \'。按分号或引号判「格式不认识」会漏掉约四分之一的账号。
        const string text = "CREATE USER 'u114'@'%' IDENTIFIED WITH 'caching_sha2_password' AS '$A$005$\x10gl%3\x01ETL\x1aTCH\\nAk\\'Pkv;9' REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK";
        Assert.True(SqlText.TrySplitCreateUserText(text, out var account, out var rest));
        Assert.Equal("'u114'@'%'", account);
        Assert.StartsWith("IDENTIFIED WITH 'caching_sha2_password' AS '$A$005$\x10gl%3\x01ETL\x1aTCH\\nAk\\'Pkv;9' REQUIRE NONE", rest);
    }

    [Theory]
    [InlineData("mysql.sys", "repl", true)]    // 内置系统账号
    [InlineData("MYSQL.SESSION", "repl", true)]
    [InlineData("mysql.infoschema", "repl", true)]
    [InlineData("repl", "repl", true)]         // HotHA 自管的复制账号
    [InlineData("REPL", "repl", true)]
    [InlineData("root", "root", true)]         // 管理员账号
    [InlineData("root", "repl", false)]        // 管理员另有其人时 root 是普通业务账号
    [InlineData("app", "repl", false)]
    public void IsExcludedAccount_SystemAndHotHaManagedOnly(string user, string managed, bool expected) =>
        Assert.Equal(expected, SqlText.IsExcludedAccount(user, managed));

    [Fact]
    public void QuoteAccount_DoublesBackticks() =>
        Assert.Equal("`a``b`@`%`", SqlText.QuoteAccount("a`b", "%"));

    // ---- 分叉检测：基线之后新增的本机独有事务才算分叉 ----

    [Fact]
    public void LocalOnlySinceBaseline_IgnoresPreBaselineTransactions()
    {
        var legacy = MySqlSyncProvider.LocalOnlySinceBaseline("aaa:1-9,bbb:1-3", "bbb:1-3", "aaa:1-9");
        Assert.Empty(legacy); // 旧版本在备机留下的本机 UUID 事务早于基线
        var fresh = MySqlSyncProvider.LocalOnlySinceBaseline("aaa:1-9", "aaa:1-5", "aaa:1-5");
        Assert.Equal("aaa:6-9", SqlText.ToGtidSet(fresh)); // 基线之后本机又写的
        var noBaseline = MySqlSyncProvider.LocalOnlySinceBaseline("aaa:1-9", "aaa:1-5", null);
        Assert.Equal("aaa:6-9", SqlText.ToGtidSet(noBaseline));
        Assert.Empty(MySqlSyncProvider.LocalOnlySinceBaseline("aaa:1-5", "aaa:1-8", null)); // 新主更新：没有本机独有事务
    }

    // ---- my.ini：mysqld --help 的选项文件列表与 [mysqld] 段改写 ----

    [Fact]
    public void ParseDefaultOptionFiles_RejoinsPathsWithSpaces()
    {
        // 5.7：列表换行输出；安装路径含空格，按空格硬切会得到碎片 "C:\Program"（恰是已存在目录）
        var help57 = "mysqld  Ver 5.7.44 for Win64\nDefault options are read from the following files in the given order:\r\n"
            + @"C:\Windows\my.ini C:\Windows\my.cnf C:\my.ini C:\my.cnf C:\Program Files\MySQL\MySQL Server 5.7\my.ini C:\Program Files\MySQL\MySQL Server 5.7\my.cnf"
            + "\r\nTo see what values a running MySQL server is using, type\n";
        Assert.Equal(new[]
        {
            @"C:\Windows\my.ini", @"C:\Windows\my.cnf", @"C:\my.ini", @"C:\my.cnf",
            @"C:\Program Files\MySQL\MySQL Server 5.7\my.ini", @"C:\Program Files\MySQL\MySQL Server 5.7\my.cnf",
        }, MySqlConfigFile.ParseDefaultOptionFiles(help57));

        // 8.0：列表跟在提示语同一行
        var help80 = "Default options are read from the following files in the given order: C:\\Windows\\my.ini C:\\Windows\\my.cnf C:\\my.ini C:\\my.cnf\n";
        Assert.Equal(new[] { @"C:\Windows\my.ini", @"C:\Windows\my.cnf", @"C:\my.ini", @"C:\my.cnf" }, MySqlConfigFile.ParseDefaultOptionFiles(help80));

        Assert.Empty(MySqlConfigFile.ParseDefaultOptionFiles("nothing here"));
        Assert.Empty(MySqlConfigFile.ParseDefaultOptionFiles(null));
    }

    [Fact]
    public void ApplyOptions_ReplacesFirstDuplicateRemovesRest_PreservesStyle()
    {
        var text = "[client]\r\nport=3306\r\n\r\n[mysqld]\r\nserver_id=1\r\ndatadir=C:/Data\r\nserver-id=9\r\nread_only=OFF\r\n[mysqldump]\r\nquick\r\n";
        var nl = "\r\n";
        var outText = MySqlConfigFile.ApplyOptions(text, nl, ("server-id", "7"), ("read_only", "ON"), ("super_read_only", "ON"));
        // 段外原样；首个同名行（连字符/下划线等价）改写、重复项删除；新选项插到段头；换行风格保持
        Assert.Equal("[client]\r\nport=3306\r\n\r\n[mysqld]\r\nsuper_read_only=ON\r\nserver-id=7\r\ndatadir=C:/Data\r\nread_only=ON\r\n[mysqldump]\r\nquick\r\n", outText);

        // 值为 null：从 [mysqld] 段移除，别处的同名行不动
        var removed = MySqlConfigFile.ApplyOptions(outText, nl, ("read_only", null), ("super_read_only", null));
        Assert.Equal("[client]\r\nport=3306\r\n\r\n[mysqld]\r\nserver-id=7\r\ndatadir=C:/Data\r\n[mysqldump]\r\nquick\r\n", removed);

        // 无变化：返回原文本（引用相等），不落盘
        Assert.Same(removed, MySqlConfigFile.ApplyOptions(removed, nl, ("server-id", "7")));

        // 整文件没有 [mysqld] 段：文末追加
        var appended = MySqlConfigFile.ApplyOptions("[client]\nport=3306\n", "\n", ("read_only", "ON"));
        Assert.Equal("[client]\nport=3306\n\n[mysqld]\nread_only=ON", appended); // 原文件以换行结尾：空一行再起段
    }

    [Fact]
    public void SeedBackoffAndFilePart_Basics()
    {
        Assert.Equal("seed-a_b_c.sql", MySqlSyncProvider.SeedFileName("a/b\\c")); // 任务 ID 不带路径分隔符出目录
        Assert.Equal("seed-abc123.sql", MySqlSyncProvider.SeedFileName("abc123"));
    }

    // ---- 升主自带复制账号（Hyper-V 矩阵实测缺陷：方向翻转后新主缺 repl 账号）----

    [Theory]
    // 授权词实测（8.0.46 实机）：REPLICATION REPLICA 并非合法权限名（1064），全系用 REPLICATION SLAVE
    [InlineData("8.0.46", "GRANT REPLICATION SLAVE")]
    [InlineData("8.4.0", "GRANT REPLICATION SLAVE")]
    [InlineData("8.0.22", "GRANT REPLICATION SLAVE")]
    [InlineData("5.7.44", "GRANT REPLICATION SLAVE")]
    public void BuildEnsureReplicationUser_IdempotentAndVersionedGrant(string ver, string grant)
    {
        var sql = SqlText.BuildEnsureReplicationUser(MySqlVersion.Parse(ver), "repl", "P'w\\d");
        Assert.Contains("CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY 'P''w\\\\d'", sql);
        Assert.Contains(grant, sql);
        Assert.Contains("ON *.* TO 'repl'@'%'", sql);
        Assert.EndsWith("FLUSH PRIVILEGES", sql);
    }
}
