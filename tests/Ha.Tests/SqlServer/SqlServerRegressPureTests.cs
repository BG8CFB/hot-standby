using Ha.Sync.SqlServer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 纯函数回归：错误号分类（取自 2022 Express 与 2012 SP4 实测）、对端数据源的显式写法、
/// 对端状态文件、游标上界、布局识别、自引用判定。不碰文件系统以外的任何环境。
/// </summary>
public sealed class SqlServerRegressPureTests
{
    [Theory]
    [InlineData(new[] { 4305, 3013 }, null, SqlFailureKind.ChainGap)]
    [InlineData(new[] { 4214, 3013 }, null, SqlFailureKind.NoLogBase)]
    [InlineData(new[] { 4326, 3013 }, null, SqlFailureKind.AlreadyApplied)]
    [InlineData(new[] { 4325 }, null, SqlFailureKind.AlreadyApplied)]
    [InlineData(new[] { 3241, 3013 }, null, SqlFailureKind.UnusableBackup)]   // 垃圾内容
    [InlineData(new[] { 3254, 3013 }, null, SqlFailureKind.UnusableBackup)]   // 空文件
    [InlineData(new[] { 3287, 3013 }, null, SqlFailureKind.UnusableBackup)]   // 截断文件
    [InlineData(new[] { 3203, 3013 }, null, SqlFailureKind.UnusableBackup)]   // 读到文件尾
    [InlineData(new[] { 3154, 3013 }, null, SqlFailureKind.UnusableBackup)]   // 别的数据库的备份
    [InlineData(new[] { 3202, 3202, 3013 }, null, SqlFailureKind.DiskFull)]   // 磁盘满（同一条语句两个 3202）
    [InlineData(new[] { 927, 3013 }, null, SqlFailureKind.AlreadyRestoring)]  // 库已在还原态
    [InlineData(new[] { 3117, 3013 }, null, SqlFailureKind.DatabaseOnline)]   // 目标库在线
    [InlineData(new[] { 3201, 3013 }, "Operating system error 5(拒绝访问。)", SqlFailureKind.AccessDenied)]
    [InlineData(new[] { 3201, 3013 }, "Operating system error 3(系统找不到指定的路径。)", SqlFailureKind.PathNotFound)]
    [InlineData(new[] { 3201, 3013 }, "Operating system error 2(系统找不到指定的文件。)", SqlFailureKind.MissingFile)]
    [InlineData(new[] { 3201, 3013 }, "Operating system error 32(另一个程序正在使用此文件。)", SqlFailureKind.Busy)]
    [InlineData(new[] { 3201, 3013 }, null, SqlFailureKind.Busy)]
    [InlineData(new[] { 1844, 3013 }, null, SqlFailureKind.Other)]            // Express 不支持压缩
    [InlineData(new[] { 3153, 3013 }, null, SqlFailureKind.Other)]            // 已完全恢复
    [InlineData(new[] { 5011 }, null, SqlFailureKind.ExclusiveAccess)]
    public void SqlFailure_ClassifiesMeasuredErrorNumbers(int[] numbers, string? message, SqlFailureKind expected) =>
        Assert.Equal(expected, SqlFailure.Classify(numbers, message));

    [Theory]
    [InlineData("node2", @".\SQLEXPRESS", @"node2\SQLEXPRESS")]
    [InlineData("node2", ".", "node2")]
    [InlineData("node-b,1433", @".\SQLEXPRESS", "node-b,1433")]          // 显式写了对端数据源：原样使用
    [InlineData(@"node-b\INST2,1433", ".", @"node-b\INST2,1433")]
    public void ConnString_PeerDataSource_ExplicitPeerWins(string peerHost, string instance, string expected) =>
        Assert.Equal(expected, ConnString.PeerDataSource(peerHost, instance));

    [Fact]
    public void PeerState_RoundTrips_AndHealthRule()
    {
        var text = PeerState.Format(PeerState.Health.CatchingUp, "log_20261126_010203004.trn", 3, "落后中", new DateTime(2026, 11, 26, 1, 2, 3, DateTimeKind.Utc));
        var parsed = PeerState.Parse(text);

        Assert.Equal(PeerState.Health.CatchingUp, parsed.Health);
        Assert.Equal("log_20261126_010203004.trn", parsed.Applied);
        Assert.Equal(3, parsed.Pending);
        Assert.Equal("落后中", parsed.Reason);
        Assert.Equal(new DateTime(2026, 11, 26, 1, 2, 3, DateTimeKind.Utc), parsed.UpdatedUtc);
        Assert.Equal(PeerState.Health.Unknown, PeerState.Parse(null).Health);
        Assert.Equal(PeerState.Health.Unknown, PeerState.Parse("garbage").Health);
        Assert.Equal("", PeerState.Parse("v1\nstatus=caught_up\napplied=not-a-log-file\n").Applied);

        Assert.True(PeerState.IsHealthy(PeerState.Health.Seeded));
        Assert.True(PeerState.IsHealthy(PeerState.Health.CatchingUp));
        Assert.True(PeerState.IsHealthy(PeerState.Health.CaughtUp));
        Assert.False(PeerState.IsHealthy(PeerState.Health.Broken));
        Assert.False(PeerState.IsHealthy(PeerState.Health.NotRestoring));
        Assert.False(PeerState.IsHealthy(PeerState.Health.Absent));
    }

    [Fact]
    public void LogBackupFile_UpperBoundExcludesFilesBeyondTheWatermark()
    {
        var files = new[] { "log_20261126_000001000.trn", "log_20261126_000002000.trn", "log_20261126_000003000.trn", "log_29991231_235959999.trn" };

        var bounded = LogBackupFile.OrderPending(files, "log_20261126_000001000.trn", "log_20261126_000002000.trn");
        var open = LogBackupFile.OrderPending(files, "log_20261126_000001000.trn", null);

        Assert.Equal(new[] { "log_20261126_000002000.trn" }, bounded);
        Assert.Equal(new[] { "log_20261126_000002000.trn", "log_20261126_000003000.trn", "log_29991231_235959999.trn" }, open);
        Assert.Equal("log_29991231_235959999.trn", LogBackupFile.Newest(files));
    }

    [Fact]
    public void BackupLayout_RecognizesLegacyArtifacts()
    {
        Assert.True(BackupLayout.IsLegacyArtifact("log_20261126_000001000.trn"));
        Assert.True(BackupLayout.IsLegacyArtifact("seed.bak"));
        Assert.True(BackupLayout.IsLegacyArtifact("seed_03.bak"));
        Assert.True(BackupLayout.IsLegacyArtifact(SeedBackup.ManifestFileName));
        Assert.True(BackupLayout.IsLegacyArtifact(BackupLayout.AppliedMarkerFileName));
        Assert.False(BackupLayout.IsLegacyArtifact("_hotah_produced.txt"));   // 新版才有的文件不是「旧版平铺文件」
        Assert.False(BackupLayout.IsLegacyArtifact("readme.txt"));
        Assert.False(BackupLayout.IsLegacyArtifact("log_20261126_000001.trn"));
        Assert.Equal(@"D:\bak\app_db-6ad336719b06", BackupLayout.TaskDir(@"D:\bak", "app_db", "6ad336719b06"));
    }

    [Theory]
    [InlineData("127.0.0.1,1433", true)]
    [InlineData(@"NODE-A\SQL2012,11433", true)]
    [InlineData(".", true)]
    [InlineData("(local)", true)]
    [InlineData("node-b", false)]
    [InlineData("192.168.1.20", false)]
    public void SelfReference_ExplicitPeerFormsAreRecognized(string peer, bool self) =>
        Assert.Equal(self, SelfReference.IsSelf(peer, "Node-A", "node-a", new[] { "192.168.1.10" }));
}
