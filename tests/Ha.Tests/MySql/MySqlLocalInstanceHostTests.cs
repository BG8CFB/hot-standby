using Ha.Sync.MySql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// IsLocalInstanceHost 语义锁定（2026-10-25 容器/远程部署形态支持）：
/// 判据用于 ValidateSettings 的工具预检门控——只有本机实例才要求本机装有 mysqldump/mysql
/// 客户端工具；DB 在容器映射端口或别机（只有 IP+账号+端口可达）时跳过预检，
/// 由种子阶段的同款中文指引兜底（60s reconcile 重试），不阻断建任务。
/// </summary>
public class MySqlLocalInstanceHostTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("127.0.0.1")]
    [InlineData("  127.0.0.1  ")]       // 容器地址映射表单常见首尾空白
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]           // 大小写不敏感
    [InlineData(".")]
    [InlineData("(local)")]             // SQL Server 风格拼写也认（防误填后误放行远程）
    [InlineData("[::1]")]
    [InlineData("::1")]
    public void 本机实例形态_判定为本地(string? host) => Assert.True(MySqlSyncProvider.IsLocalInstanceHost(host));

    [Theory]
    [InlineData("192.168.1.10")]        // 容器宿主/别机 IP：只有 IP+账号+端口
    [InlineData("db-host")]             // 远程 DNS 名
    [InlineData("10.0.0.2:3306")]       // 误把端口写进 Host 字段的脏值——绝不能判成本地
    [InlineData("127.0.0.2")]           // 环回段其余地址实际不指向本机默认实例
    public void 远程与脏值形态_判定为远程(string? host) => Assert.False(MySqlSyncProvider.IsLocalInstanceHost(host));
}
