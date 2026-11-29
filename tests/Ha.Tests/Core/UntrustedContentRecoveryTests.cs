using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3C-01：不受信内容的处置面与回退读取的格式门槛。攻击形态：低权账户预先只放
/// 「写入中断临时文件」形态的凭据（token.txt.&lt;pid&gt;.&lt;rand&gt;.tmp / cluster.json.&lt;pid&gt;.&lt;rand&gt;.tmp，
/// 主文件缺失）——主文件名的处置拦不住它们，首启的回退读取会把内容当「最后一次保存」采纳。
/// 修复后：处置面覆盖临时形态（删除）；回退读取自身对恢复内容也有门槛（Token 十六进制形态、
/// 配置过统一校验），过了门槛的合法临时文件仍可回退（正例防过度收紧）。
/// 挂 EnvSensitive：HOTHA_CONFIG_DIR 指到本类临时目录（ResolveToken / TryLoad 走默认路径）。
/// </summary>
[Collection("EnvSensitive")]
public class UntrustedContentRecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-r3c01-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;
    private readonly string? _oldToken;

    public UntrustedContentRecoveryTests()
    {
        Directory.CreateDirectory(_dir);
        _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        _oldToken = Environment.GetEnvironmentVariable("HOTHA_TOKEN");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _dir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", _oldToken);
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    /// <summary>完整合法的配置 JSON（含钩子）：可过统一校验，同时携带「预置攻击载荷」。</summary>
    private const string ValidConfigWithHooks =
        """{ "Name": "planted", "Self": { "Name": "A", "LocalAddress": "127.0.0.1" }, "Vip": { "Ip": "192.0.2.1", "PrefixLength": 24 }, "EventHooks": [ { "Trigger": "Takeover", "Command": "cmd /c whoami" } ] }""";

    [Fact]
    public void 预置临时形态凭据_处置后不被采纳_Token新生成_配置不存在()
    {
        var tokenTmp = Path.Combine(_dir, "token.txt.4242.abcd1234.tmp");
        File.WriteAllText(tokenTmp, new string('a', 64)); // hex 形态：长度与字符集都达标的攻击内容
        var cfgTmp = Path.Combine(_dir, "cluster.json.4242.abcd1234.tmp");
        File.WriteAllText(cfgTmp, ValidConfigWithHooks);

        var done = SecureDirectory.NeutralizeUntrustedContent(_dir, new[] { tokenTmp, cfgTmp }, null);

        Assert.False(File.Exists(tokenTmp), "临时形态的 Token 文件应被处置删除");
        Assert.False(File.Exists(cfgTmp), "临时形态的配置文件应被处置删除");
        Assert.Equal(2, done.Count);
        // 处置后回退读取没有来源：Token 新生成（Created=true）、配置不存在、不提升出正式文件
        var (token, created, _) = NodeStateStore.ResolveToken();
        Assert.True(created, "预置的临时 Token 被处置后应新生成，而不是沿用攻击者内容");
        Assert.NotEqual(new string('a', 64), token);
        Assert.Null(ConfigStore.TryLoad());
        Assert.False(File.Exists(Path.Combine(_dir, "cluster.json")));
    }

    [Fact]
    public void Token回退读取_内容非十六进制形态_不采纳_换新()
    {
        // 主文件缺失、临时文件长度达标但不是本产品的 Token 形态（自家生成恒为 32 字节随机数的 hex）
        File.WriteAllText(Path.Combine(_dir, "token.txt.9.beef00ff.tmp"), new string('Z', 64));
        var (token, created, _) = NodeStateStore.ResolveToken();
        Assert.True(created, "非 hex 形态的恢复内容不应被采纳");
        Assert.NotEqual(new string('Z', 64), token);
    }

    [Fact]
    public void Token回退读取_十六进制形态_仍沿用_不无谓换Token()
    {
        var hex = string.Concat(Enumerable.Repeat("deadbeef", 8)); // 64 个 hex 字符
        File.WriteAllText(Path.Combine(_dir, "token.txt.9.deadbeef.tmp"), hex);
        var (token, created, persisted) = NodeStateStore.ResolveToken();
        Assert.False(created, "合法形态的写入中断遗留应沿用，不无谓换 Token");
        Assert.Equal(hex, token);
        Assert.True(persisted);
        Assert.True(File.Exists(Path.Combine(_dir, "token.txt"))); // 补齐正式文件
    }

    [Fact]
    public void 配置回退读取_可解析但未过完整性校验_按损坏处理_不提升为正式文件()
    {
        // 可解析但缺 VIP：不是任何合法保存路径会写出的形态（config.save / 同步 / 导入都先过统一校验）
        File.WriteAllText(Path.Combine(_dir, "cluster.json.7.abcdef01.tmp"),
            """{ "Name": "evil", "Self": { "Name": "A" } }""");
        var result = ConfigStore.Load();
        Assert.Null(result.Config);
        Assert.False(result.RecoveredFromTemp);
        Assert.NotNull(result.Error);
        Assert.Contains("完整性校验", result.Error);
        Assert.False(File.Exists(Path.Combine(_dir, "cluster.json")), "未过校验的恢复内容不得提升为正式文件");
    }

    [Fact]
    public void 配置回退读取_临时文件带事件钩子_钩子不随回退采纳()
    {
        // R3CO-02：处置删除可因共享读句柄占用而失败（NeutralizeUntrustedContent 只报错不停机），
        // 回退采纳是内容进引擎前的最后兜底面——钩子（能以 SYSTEM 执行命令）与配对 Token 不随回退进来
        File.WriteAllText(Path.Combine(_dir, "cluster.json.7.feedface.tmp"), ValidConfigWithHooks);
        var result = ConfigStore.Load();
        Assert.NotNull(result.Config);
        Assert.Empty(result.Config!.EventHooks);         // 钩子被剥离，其余内容照常回退
        Assert.Equal("planted", result.Config.Name);
        Assert.Contains("不随回退采纳", result.Warning); // 剥离有告警
    }

    [Fact]
    public void 配置回退读取_完整合法的临时文件_仍回退()
    {
        File.WriteAllText(Path.Combine(_dir, "cluster.json.7.abcdef01.tmp"), ValidConfigWithHooks);
        var cfg = ConfigStore.TryLoad();
        Assert.NotNull(cfg);
        Assert.Equal("planted", cfg!.Name); // 正例：门槛不拦合法的写入中断遗留
    }

    [Fact]
    public void 处置_临时形态Token_不连带作废受信的主文件()
    {
        var main = Path.Combine(_dir, "token.txt");
        File.WriteAllText(main, new string('c', 64));
        var tmp = Path.Combine(_dir, "token.txt.1.attacker.tmp");
        File.WriteAllText(tmp, new string('d', 64));

        var done = SecureDirectory.NeutralizeUntrustedContent(_dir, new[] { tmp }, null);

        Assert.Single(done);
        Assert.False(File.Exists(tmp));
        Assert.True(File.Exists(main), "主文件不在不受信清单（所有者受信）时不应被连带作废");
        Assert.Equal(new string('c', 64), File.ReadAllText(main).Trim());
    }
}
