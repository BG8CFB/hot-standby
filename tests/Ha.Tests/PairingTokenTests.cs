using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>向导配对 Token 采纳（审计缺陷 C3）：导出的对端配置携带 PairingToken →
/// 对端 Agent 加载时采纳为本机 token.txt，双机自动一致（否则默认各自随机生成 → HTTP 互 401、HMAC 互拒）。</summary>
[Collection("EnvSensitive")]
public class PairingTokenTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-pair-" + Guid.NewGuid().ToString("N")[..8]);

    public PairingTokenTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", null);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", null);
        try { Directory.Delete(_cfgDir, true); } catch { /* 尽力清理 */ }
    }

    [Fact]
    public void 采纳_无本机Token时写入并生效()
    {
        const string imported = "A64HEXCHARACTERSPLACEHOLDER_0123456789ABCDEF0123456789ABCDEF";
        var (adopted, reason) = NodeStateStore.AdoptPairingToken(imported);
        Assert.True(adopted);
        Assert.Null(reason);
        Assert.Equal(imported, NodeStateStore.GetOrCreateToken().Token); // 统一解析口读到采纳值
    }

    [Fact]
    public void 收敛_本机已同值时无操作_不同值时覆写()
    {
        const string imported = "B64HEXCHARACTERSPLACEHOLDER_0123456789ABCDEF0123456789ABCDEF";
        Assert.True(NodeStateStore.AdoptPairingToken(imported).Adopted);
        var (adopted2, _) = NodeStateStore.AdoptPairingToken(imported); // 双向导入收敛：同值无操作
        Assert.False(adopted2);

        const string newer = "C64HEXCHARACTERSPLACEHOLDER_0123456789ABCDEF0123456789ABCDEF";
        Assert.True(NodeStateStore.AdoptPairingToken(newer).Adopted); // 以导入值为准
        Assert.Equal(newer, NodeStateStore.GetOrCreateToken().Token);
    }

    [Fact]
    public void 环境变量优先_HOTHA_TOKEN显式设置时不覆盖()
    {
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", "env-explicit-token-value-64-chars-aaaaaaaaaaaaaaaaaaaaaa");
        var (adopted, reason) = NodeStateStore.AdoptPairingToken("D64HEXCHARACTERSPLACEHOLDER_0123456789ABCDEF0123456789ABCDEF");
        Assert.False(adopted);
        Assert.NotNull(reason); // 告警原因可见
        Assert.StartsWith("env-explicit", NodeStateStore.GetOrCreateToken().Token); // env 仍为有效 Token
    }

    [Fact]
    public void 空值_无操作()
    {
        var (adopted, reason) = NodeStateStore.AdoptPairingToken(null);
        Assert.False(adopted);
        Assert.Null(reason);
        var (adopted2, _) = NodeStateStore.AdoptPairingToken("   ");
        Assert.False(adopted2);
    }
}
