using Ha.Core.Models;
using Ha.Sync.MySql;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>DB 任务 Settings 键兼容（2026-10-24 修复回归）：GUI 1.3.20 及更早写小写键
/// （host/port/password/...），MySQL/SQL Server 引擎原为大小写敏感 TryGetValue，GUI 建的
/// DB 任务实际读到的是默认值（丢密码/binDir/backupDir 等）。本类锁定：引擎按规范键语义
/// 大小写不敏感解析存量配置。纯字典解析，不碰端口/管道，可与本机服务并行。</summary>
public class DbSettingsCompatTests
{
    [Fact]
    public void MySql_小写旧键_按规范键语义解析()
    {
        var s = MySqlJobSettings.From(new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1", ["port"] = "3307", ["user"] = "repl2",
            ["password"] = "pw", ["rootPassword"] = "rootpw", ["binDir"] = @"C:\db\mysql\bin",
        });
        Assert.Equal("127.0.0.1", s.Host);
        Assert.Equal(3307, s.Port);
        Assert.Equal("repl2", s.User);
        Assert.Equal("pw", s.Password);
        Assert.Equal("rootpw", s.RootPassword);
        Assert.Equal(@"C:\db\mysql\bin", s.BinDir);
    }

    [Fact]
    public void MySql_规范PascalCase键_不受兼容层影响()
    {
        var s = MySqlJobSettings.From(new Dictionary<string, string>
        {
            ["Host"] = "10.1.1.5", ["Port"] = "3306", ["User"] = "repl",
            ["Password"] = "p1", ["RootPassword"] = "p2", ["BinDir"] = @"C:\b",
            ["PeerHost"] = "10.1.1.6", ["Databases"] = "appdb, userdb",
        });
        Assert.Equal("10.1.1.5", s.Host);
        Assert.Equal("p1", s.Password);
        Assert.Equal("p2", s.RootPassword);
        Assert.Equal("10.1.1.6", s.PeerHost);
        Assert.Equal(new[] { "appdb", "userdb" }, s.Databases);
    }

    [Fact]
    public void SqlServer_小写旧键_校验不因键大小写拒绝()
    {
        // GUI 旧格式：instance/database/authMode/user/password/backupDir 全小写。
        // ValidateSettings 应读到 Database/BackupDir（此前大小写敏感读取直接报「Database 缺失」）。
        var provider = new SqlServerSyncProvider();
        var job = new SyncJobDefinition
        {
            Kind = SyncKind.SqlServer,
            Name = "sqllegacy",
            Settings = new Dictionary<string, string>
            {
                ["instance"] = "127.0.0.1\\SQLEXPRESS",
                ["database"] = "appdb",
                ["backupDir"] = @"C:\HotHA\sqlbackup",
                ["authMode"] = "Sql", ["user"] = "sa", ["password"] = "sapw",
            }
        };
        // 本机无 SQL Server 实例时校验会在连通性环节给出环境性错误，但绝不能是
        // 「Settings[Database] 缺失或非法」——那代表键没读到（本回归的判据）
        var err = provider.ValidateSettings(job, onPrimary: true);
        Assert.False(err?.Contains("Database] 缺失") == true, $"键大小写回退失败: {err}");
        Assert.False(err?.Contains("BackupDir] 缺失") == true, $"键大小写回退失败: {err}");
    }
}
