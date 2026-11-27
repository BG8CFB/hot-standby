using Ha.Core.Models;
using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 校验回归（DBS-13 / 14 / 20 / 22 / 29）：系统库、对端指向本机、命名实例的真实连接探测、对端认证与版本、
/// 备份目录对 SQL Server 服务账户的可写/可读性。
/// </summary>
[Collection("EnvSensitive")]
public sealed class SqlServerRegressValidationTests : SqlServerEnvBase
{
    [Theory]
    [InlineData("master")]
    [InlineData("MODEL")]
    [InlineData("msdb")]
    [InlineData("tempdb")]
    public async Task SystemDatabases_AreRejected(string database)
    {
        var a = Node("A", database: "appdb");
        StandardPeer();
        var error = Provider.ValidateSettings(a.Job(database), onPrimary: true);
        Assert.Contains("系统数据库", error);
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("127.0.0.1")]
    [InlineData("local-ip")]
    public void PeerHostPointingToSelf_IsRejected(string kind)
    {
        var peer = kind switch
        {
            "machine" => Environment.MachineName,
            "local-ip" => "10.11.12.13",
            _ => "127.0.0.1",
        };
        SqlServerSyncProvider.LocalAddressesOverride = () => new[] { "10.11.12.13", "192.168.1.5" };
        Assert.True(SelfReference.IsSelf(peer, Environment.MachineName, "A-node", SqlServerSyncProvider.LocalAddressesOverride()));
        Assert.False(SelfReference.IsSelf("10.11.12.14", Environment.MachineName, "A-node", new[] { "10.11.12.13" }));
        Assert.False(SelfReference.IsSelf("node-b", "node-a", "node-a", new[] { "10.0.0.1" }));
    }

    [Fact]
    public async Task PeerHostEqualToMachineName_FailsValidation()
    {
        var a = Node("A", peerHost: Environment.MachineName);
        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);
        Assert.Contains("指向本机", error);
        Assert.Contains("WITH NORECOVERY, REPLACE", error);
    }

    [Fact]
    public async Task NamedInstanceWithoutPort_IsProbedByRealConnection_NotByPort1433()
    {
        var a = Node("A", instance: @".\SQLEXPRESS", peerHost: "peer-host");
        var peer = new FakeSqlInstance("peer");
        Engine.Map("对端实例 " + a.PeerDataSource, peer); // peer-host\SQLEXPRESS：只有真实连接探测能到达

        Assert.Equal(@"peer-host\SQLEXPRESS", a.PeerDataSource);
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));
        Assert.Contains(Engine.All(), s => s.Target == "对端实例 " + a.PeerDataSource && s.Sql.Contains("ProductVersion"));
    }

    [Fact]
    public async Task DefaultInstancePeerUnreachable_ExplainsFixedPortWithoutMisleadingUdp1434()
    {
        var a = Node("A", instance: ".", peerHost: "nonexistent-host.invalid");
        SqlServerSyncProvider.TcpProbeOverride = (_, _) => false; // 对端 1433 不通

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("TCP 探测失败", error);
        Assert.Contains("固定端口", error);
        Assert.DoesNotContain("1434", error);
    }

    [Fact]
    public async Task PeerAuthFailure_ExplainsSharedCredentials()
    {
        var a = Node("A");
        StandardPeer().AuthFailure = true;

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("认证失败", error);
        Assert.Contains("同一个 SQL 登录名", error);
        Assert.Contains("SqlUser", error);
    }

    [Fact]
    public async Task PeerVersionLowerThanLocal_IsRejected_HigherIsFine()
    {
        var a = Node("A", productVersion: "16.0.1000.6");
        var peer = StandardPeer();
        peer.ProductVersion = "11.0.7001.0";

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);
        Assert.Contains("低于本机", error);
        Assert.Contains("2012", error);
        Assert.Contains("2022", error);

        peer.ProductVersion = "16.0.1000.7";
        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));
    }

    [Fact]
    public async Task BackupDirNotWritableForServiceAccount_GivesIcaclsGuidance_AndUnreadableOnStandby()
    {
        var a = Node("A");
        StandardPeer();
        a.Db.NotWritableDirs.Add(a.TaskDir());

        var error = Provider.ValidateSettings(a.Job(), onPrimary: true);

        Assert.Contains("不可写", error);
        Assert.Contains("icacls", error);
        Assert.Contains(@"""NT Service\MSSQLSERVER:(OI)(CI)M""", error);

        a.Db.NotWritableDirs.Clear();
        a.Db.UnreadableDirs.Add(a.TaskDir());
        var standbyError = Provider.ValidateSettings(a.Job(), onPrimary: false);
        Assert.Contains("不可读", standbyError);
        Assert.Contains("(OI)(CI)RX", standbyError);
    }

    [Fact]
    public async Task TaskDirectory_IsCreatedBySqlServerItself_WhenTheAccountMayDoSo()
    {
        var a = Node("A");
        StandardPeer();

        Assert.Null(Provider.ValidateSettings(a.Job(), onPrimary: true));

        Assert.Contains(a.Db.Sql(), s => s.StartsWith("EXEC master.dbo.xp_create_subdir") && s.Contains(BackupLayout.Slug("appdb", a.JobId)));
        Assert.True(Directory.Exists(a.TaskDir()));
        Assert.Empty(Directory.EnumerateDirectories(a.TaskDir(), "_hotha_probe_*")); // 一次性探测目录已清掉
    }
}
