using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>向导配对 Token 采纳（审计缺陷 C3）：导出的对端配置携带 PairingToken →
/// 对端 Agent 加载时采纳为本机 token.txt，双机自动一致（否则默认各自随机生成 → HTTP 互 401、HMAC 互拒）。</summary>
[Collection("EnvSensitive")]
public class PairingTokenTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-pair-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public PairingTokenTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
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

    [Fact]
    public void 短串_拒绝采纳并说明_本机Token不变()
    {
        // R3C-11：短串不是任何合法来源的形态，落盘后下次解析按损坏静默换新、与对端失配，
        // 而 CLI 已宣称「凭据一致」——采纳入口就拒绝
        const string keep = "KEEP64HEXCHARACTERSPLACEHOLDER_0123456789ABCDEF0123456789ABCDEF";
        Assert.True(NodeStateStore.AdoptPairingToken(keep).Adopted); // 前置：本机已有有效 Token

        var (adopted, reason) = NodeStateStore.AdoptPairingToken("short-token");

        Assert.False(adopted);
        Assert.NotNull(reason);
        Assert.Contains("格式无效", reason);
        Assert.Equal(keep, (File.ReadAllText(Path.Combine(_cfgDir, "token.txt"))).Trim()); // 本机 Token 未被短串覆盖
    }

    /// <summary>地址语义回归（复核发现的部署级缺陷）：引擎以 Peer.PeerAddress 为对端可达地址
    /// （心跳发送/来源白名单/对端命令/Transfer 目标，ClusterEngine 10 处消费）。
    /// 向导曾按镜像约定写 Peer.PeerAddress=本机 IP → 真实双机心跳发给自己、白名单拒真对端；
    /// 单测/e2e 全用 127.0.0.1 故结构性无法发现。本用例以可区分的 IP 锁死字段语义。</summary>
    [Fact]
    public void BuildPeer地址语义_导出配置的对端地址指向本机()
    {
        var cfgA = new Ha.Core.Models.ClusterConfig
        {
            Self = new Ha.Core.Models.NodeInfo { Name = "A", LocalAddress = "10.1.1.11", PeerAddress = "10.1.1.22" },
            Peer = new Ha.Core.Models.NodeInfo { Name = "B", LocalAddress = "10.1.1.22", PeerAddress = "10.1.1.22" }
        };
        var cfgB = PeerConfigExporter.BuildPeer(cfgA);

        // B 机配置：Self 是 B 自己（本机地址 22），Peer 是 A——引擎发送目标必须是 A 的地址
        Assert.Equal("10.1.1.22", cfgB.Self.LocalAddress);
        Assert.Equal("10.1.1.11", cfgB.Self.PeerAddress);
        Assert.Equal("10.1.1.11", cfgB.Peer.PeerAddress); // 引擎消费字段：心跳/命令/传输目标
        Assert.Equal("10.1.1.11", cfgB.Peer.LocalAddress);
    }

    /// <summary>旧镜像约定写出的 cluster.json（Peer.PeerAddress=本机 IP）经 BuildPeer 也能得到引擎可用的对端配置：
    /// Peer.PeerAddress 取 Self.LocalAddress（本机真实地址），与旧新两种写法都兼容。</summary>
    [Fact]
    public void BuildPeer兼容旧镜像约定_仍导出正确对端地址()
    {
        var legacyA = new Ha.Core.Models.ClusterConfig
        {
            Self = new Ha.Core.Models.NodeInfo { Name = "A", LocalAddress = "10.1.1.11", PeerAddress = "10.1.1.22" },
            Peer = new Ha.Core.Models.NodeInfo { Name = "B", LocalAddress = "10.1.1.22", PeerAddress = "10.1.1.11" } // 旧约定：PeerAddress=本机
        };
        var cfgB = PeerConfigExporter.BuildPeer(legacyA);
        Assert.Equal("10.1.1.11", cfgB.Peer.PeerAddress); // 修复点：不再继承旧值 10.1.1.22（那是 B 自己）
    }
}
