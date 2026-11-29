using System.Text.RegularExpressions;
using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 登录名同步回归（DBS-03 / DBS-25）：改密、禁用、默认库变更都传播到对端（ALTER LOGIN … PASSWORD = 0x… HASHED）；
/// sa 永不动；对端解析不了的 Windows 主体只披露一次、不再每周期重放；瞬时失败会重试；主库已删的不自动 DROP。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressLoginTests : SqlServerEnvBase
{
    private SyncJobDefinition LoginJob(FakeSqlNode a, Action<SyncJobDefinition>? configure = null) =>
        a.Job(configure: j =>
        {
            j.Settings[SettingsKeys.SyncLogins] = "true";
            j.Settings[SettingsKeys.LogBackupIntervalSec] = "1";
            configure?.Invoke(j);
        });

    private string EventText() => string.Join(Environment.NewLine, Events().Select(e => e.Message));

    [Fact]
    public async Task PasswordDisableAndDefaultDatabaseChanges_ArePropagatedByAlterLogin_SaUntouched()
    {
        var a = Node("A");
        var peer = StandardPeer();
        a.Db.AddLogin("app_user", sid: "A1B2C3", hash: "0200AAAA");
        peer.AddLogin("app_user", sid: "A1B2C3", hash: "0200OLD").DefaultDatabase = "master";
        a.Db.FindLogin("app_user")!.DefaultDatabase = "appdb";
        a.Db.AddLogin("sa", sid: "0100", hash: "00FF");
        peer.AddLogin("sa", sid: "0100", hash: "00EE"); // 对端 sa 口令与主库不同
        a.Db.AddLogin("legacy_user", sid: "D4E5", hash: "0200BEEF").Disabled = true;
        peer.AddLogin("legacy_user", sid: "D4E5", hash: "0200BEEF").Disabled = false;

        Assert.Null(await Provider.InitialSyncAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None));

        Assert.Equal("0200AAAA", peer.FindLogin("app_user")!.PasswordHashHex);   // 主库改过密：对端跟上
        Assert.Equal("appdb", peer.FindLogin("app_user")!.DefaultDatabase);      // 默认库变更
        Assert.True(peer.FindLogin("legacy_user")!.Disabled);                    // 主库禁用：对端禁用
        Assert.Equal("00EE", peer.FindLogin("sa")!.PasswordHashHex);             // sa 的口令不碰
        var statements = peer.Sql();
        var policy = statements.FindIndex(s => s == "ALTER LOGIN [app_user] WITH CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF");
        var password = statements.FindIndex(s => s == "ALTER LOGIN [app_user] WITH PASSWORD = 0x0200AAAA HASHED");
        Assert.True(policy >= 0 && password >= 0 && policy < password, "应先关密码策略再导入哈希");
        Assert.Contains(statements, s => s == "ALTER LOGIN [legacy_user] DISABLE");
        Assert.Contains(statements, s => s == "ALTER LOGIN [app_user] WITH DEFAULT_DATABASE = [appdb]");
        Assert.DoesNotContain(statements, s => s.Contains("[sa]"));

        var status = Provider.GetStatus(a.JobId);
        Assert.Contains("已同步变更 2", status.Lag);
        Assert.DoesNotContain("0200AAAA", EventText() + status.Lag);             // 口令哈希不进事件/状态
        Assert.DoesNotContain("0200OLD", EventText() + status.Lag);

        var altersAfterFirst = peer.Sql().Count(s => s.StartsWith("ALTER LOGIN"));
        Assert.Null(await Provider.InitialSyncAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None));
        Assert.Equal(altersAfterFirst, peer.Sql().Count(s => s.StartsWith("ALTER LOGIN"))); // 已一致：重入不再 ALTER
    }

    [Fact]
    public async Task UnresolvableWindowsLogin_IsDisclosedOnce_NotReplayedEveryCycle()
    {
        var a = Node("A");
        var peer = StandardPeer();
        a.Db.AddLogin(@"WINDOM\svc", "WINDOWS_LOGIN");
        a.Db.AddLogin("app_user");
        peer.BeforeLoginStatement = sql => sql.Contains("WINDOM", StringComparison.Ordinal)
            ? new SqlServerError("fake", "SQL 错误 15401: Windows NT user or group 'WINDOM\\svc' not found.", sqlErrorNumber: 15401)
            : null;

        Assert.Null(await Provider.InitialSyncAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None));
        Assert.Contains("失败 1", Provider.GetStatus(a.JobId).Lag);
        Assert.NotNull(peer.FindLogin("app_user"));

        await Provider.StartAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None);
        await Task.Delay(7000); // 跨多个登录名检查周期（间隔下限 5s）
        Assert.Equal(1, peer.Sql().Count(s => s.StartsWith("CREATE") && s.Contains("WINDOM"))); // 登录名集合没变：不再重放
        Assert.Equal(1, Warns().Count(m => m.Contains("登录名同步存在冲突/失败")));

        a.Db.LoginFingerprint = "4|2026-11-26T10:00:00"; // 主库新建了一个登录名
        a.Db.AddLogin("new_user", sid: "9988", hash: "0200CAFE");
        Assert.True(await UntilAsync(() => peer.FindLogin("new_user") is not null), "登录名集合变化后没有重放");
        await Provider.StopAsync(a.Job());
    }

    [Fact]
    public async Task TransientLoginFailure_IsRetriedUntilItSucceeds()
    {
        var a = Node("A");
        var peer = StandardPeer();
        a.Db.AddLogin("flaky_user", sid: "77", hash: "0200F");
        var attempts = 0;
        peer.BeforeLoginStatement = sql => sql.Contains("flaky_user", StringComparison.Ordinal) && ++attempts <= 2
            ? new SqlServerError("fake", "SQL 错误 10060: 网络相关错误", sqlErrorNumber: 10060)
            : null;

        Assert.Null(await Provider.InitialSyncAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None));
        Assert.Null(peer.FindLogin("flaky_user")); // 第一次种子时没建成

        await Provider.StartAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None);
        Assert.True(await UntilAsync(() => peer.FindLogin("flaky_user") is not null, 20000), "瞬时失败后没有在下一周期重试");
        await Provider.StopAsync(a.Job());
        Assert.True(attempts >= 3);
    }

    [Fact]
    public async Task LoginDroppedOnPrimary_IsNotDroppedOnPeer_ButReported_SidConflictLeftAlone()
    {
        var a = Node("A");
        var peer = StandardPeer();
        a.Db.AddLogin("kept", sid: "11", hash: "02001");
        peer.AddLogin("gone_user", sid: "22", hash: "02002"); // 主库已删除
        a.Db.AddLogin("dup", sid: "33", hash: "02003");
        peer.AddLogin("dup", sid: "44", hash: "02004");       // 同名异 SID

        Assert.Null(await Provider.InitialSyncAsync(LoginJob(a), NodeRole.Primary, CancellationToken.None));

        Assert.NotNull(peer.FindLogin("gone_user")); // 不自动 DROP
        Assert.Equal("44", peer.FindLogin("dup")!.SidHex);
        Assert.Equal("02004", peer.FindLogin("dup")!.PasswordHashHex);
        var lag = Provider.GetStatus(a.JobId).Lag;
        Assert.Contains("SID 冲突跳过 1", lag);
        Assert.Contains("对端多出 1", lag);
        Assert.DoesNotContain(peer.Sql(), s => s.StartsWith("DROP LOGIN"));
        Assert.DoesNotContain(peer.Sql(), s => s.Contains("[dup]"));
    }

    [Fact]
    public void AlterLoginSql_FollowsDocumentedSyncSemantics()
    {
        var primary = new LoginSync.LoginInfo("u", "SQL_LOGIN", "AB", "0200AABB", Disabled: true, DefaultDatabase: "db2", DefaultLanguage: "EN");
        var peer = new LoginSync.PeerLoginState("u", "SQL_LOGIN", "AB", "0200CCDD", false, "master", "简体中文");

        var sql = LoginSync.BuildAlterLoginSql(primary, peer);

        Assert.Equal(new[]
        {
            "ALTER LOGIN [u] WITH CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF",
            "ALTER LOGIN [u] WITH PASSWORD = 0x0200AABB HASHED",
            "ALTER LOGIN [u] DISABLE",
            "ALTER LOGIN [u] WITH DEFAULT_DATABASE = [db2]",
            "ALTER LOGIN [u] WITH DEFAULT_LANGUAGE = [EN]",
        }, sql);
        // 对端口令哈希未知：不凭空改口令；只同步能确认的禁用态
        var unknown = peer with { PasswordHashHex = "" };
        Assert.Equal(new[] { "ALTER LOGIN [u] DISABLE", "ALTER LOGIN [u] WITH DEFAULT_DATABASE = [db2]", "ALTER LOGIN [u] WITH DEFAULT_LANGUAGE = [EN]" },
            LoginSync.BuildAlterLoginSql(primary, unknown));
        // 一致：无语句
        Assert.Empty(LoginSync.BuildAlterLoginSql(primary with { Disabled = false }, peer with { Disabled = false, DefaultDatabase = "db2", DefaultLanguage = "EN", PasswordHashHex = "0200aabb" }));
        // SID/哈希非法不生成口令语句
        Assert.Empty(LoginSync.BuildAlterLoginSql(primary with { PasswordHashHex = "zz" }, unknown with { Disabled = true, DefaultDatabase = "db2", DefaultLanguage = "EN" }));

        Assert.Equal(@"SELECT sp.name AS name, sp.type AS type_code, sp.type_desc AS type_desc, CONVERT(varchar(256), sp.sid, 2) AS sid_hex, sp.is_disabled AS is_disabled, ISNULL(sp.default_database_name, '') AS default_database_name, ISNULL(sp.default_language_name, '') AS default_language_name, ISNULL(CONVERT(varchar(512), sl.password_hash, 2), '') AS password_hash_hex, ISNULL(CONVERT(int, sl.is_policy_checked), 0) AS is_policy_checked, ISNULL(CONVERT(int, sl.is_expiration_checked), 0) AS is_expiration_checked FROM sys.server_principals sp LEFT JOIN sys.sql_logins sl ON sl.principal_id = sp.principal_id WHERE sp.name IN ('o''brien', 'u')",
            LoginSync.BuildSelectPeerLoginStatesSql(new List<string> { "o'brien", "u" }));
        Assert.True(LoginSync.IsSa("SA"));
        Assert.False(LoginSync.IsSa("sa2"));
    }
}
