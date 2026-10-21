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

    [Theory]
    [InlineData("8.0.26", true)]
    [InlineData("8.0.25", false)]
    [InlineData("8.0.23", false)]
    [InlineData("5.7.44", false)]
    public void SupportsGetSourcePublicKey_SwitchesAt8026(string ver, bool expected) =>
        Assert.Equal(expected, MySqlVersion.Parse(ver).SupportsGetSourcePublicKey);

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
    public void BuildChangeReplication_8023_NoPublicKeyClause()
    {
        // 8.0.23-8.0.25：REPLICA 术语已生效但 GET_SOURCE_PUBLIC_KEY 尚不存在
        var sql = SqlText.BuildChangeReplication(new MySqlVersion(8, 0, 23),
            "10.0.0.2", 3306, "repl", "x", gtid: true);
        Assert.StartsWith("CHANGE REPLICATION SOURCE TO ", sql);
        Assert.DoesNotContain("GET_SOURCE_PUBLIC_KEY", sql);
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
    public void MasterStatusCandidates_84_PrefersBinaryLogStatus()
    {
        var list = SqlText.MasterStatusCandidates(new MySqlVersion(8, 4, 0));
        Assert.Equal("SHOW BINARY LOG STATUS", list[0]);
        Assert.Equal("SHOW MASTER STATUS", list[1]);
    }

    [Fact]
    public void MasterStatusCandidates_57_PrefersMasterStatus()
    {
        var list = SqlText.MasterStatusCandidates(new MySqlVersion(5, 7, 44));
        Assert.Equal("SHOW MASTER STATUS", list[0]);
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

    // ---- server_id 生成 ----

    [Fact]
    public void SuggestServerId_UsesLastIpOctet()
    {
        Assert.Equal(23u, SqlText.SuggestServerId("192.168.1.23"));
        Assert.Equal(2u, SqlText.SuggestServerId("10.0.0.2"));
    }

    [Fact]
    public void SuggestServerId_FallsBackToRandomRange()
    {
        var id = SqlText.SuggestServerId("not-an-ip");
        Assert.True(id >= 1000, $"随机 server_id 应 >=1000，实际 {id}");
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

    /// <summary>PromoteAsync 真实行为（经 MySqlAdminClient.ExecOverride 假执行，含版本探测）：
    /// 升主时必须发出「确保复制账号」语句——这是方向翻转后备机重挂的认证前提
    /// （Hyper-V 矩阵实测：缺它则副本永挂不上、回切被接管守卫永久阻断）。</summary>
    [Fact]
    public async Task Promote_EnsuresReplicationUserLocally()
    {
        var job = new Ha.Core.Models.SyncJobDefinition { Id = "myw-1", Kind = Ha.Core.Models.SyncKind.MySql, Name = "myw" };
        job.Settings[Ha.Sync.MySql.MySqlSettingKeys.Host] = "127.0.0.1";
        job.Settings[Ha.Sync.MySql.MySqlSettingKeys.User] = "repl";
        job.Settings[Ha.Sync.MySql.MySqlSettingKeys.Password] = "pw123";
        var executed = new List<string>();
        Ha.Sync.MySql.MySqlAdminClient.ExecOverride = (sql, ct) =>
        {
            lock (executed) executed.Add(sql);
            return Task.FromResult<object?>(sql.Contains("SELECT VERSION()") ? "8.0.46" : 0);
        };
        Ha.Sync.MySql.MySqlAdminClient.QueryRowsOverride = (sql, ct) =>
            Task.FromResult(new List<Ha.Sync.MySql.MySqlRow>()); // SHOW REPLICA STATUS 无行=未配置复制（幂等跳过停复制步骤）
        try
        {
            var provider = new Ha.Sync.MySql.MySqlSyncProvider();
            var err = await provider.PromoteAsync(job);
            Assert.Null(err);
            lock (executed)
            {
                Assert.Contains(executed, s => s.Contains("CREATE USER IF NOT EXISTS 'repl'@'%'")
                                            && s.Contains("GRANT REPLICATION SLAVE ON *.* TO 'repl'@'%'"));
                Assert.Contains(executed, s => s.Contains("CREATE USER IF NOT EXISTS") && s.Contains("'pw123'"));
            }
        }
        finally { Ha.Sync.MySql.MySqlAdminClient.ExecOverride = null; Ha.Sync.MySql.MySqlAdminClient.QueryRowsOverride = null; }
    }
}
