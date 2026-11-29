using Ha.Cli;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// pair export / import：走真实的配置与 Token 文件读写（FileClusterStore，配置根目录指到临时目录）。
/// 读写进程级环境变量 HOTHA_CONFIG_DIR / HOTHA_TOKEN，必须挂在 EnvSensitive 集合串行执行。
/// </summary>
[Collection("EnvSensitive")]
public class CliPairTests : IDisposable
{
    // 节点地址用回环段：导入时的校验要求「本机心跳监听地址是本机网卡地址」，而导出→导入在同一台机器上模拟
    private const string ConfigA =
        "{\"Name\":\"pair-test\",\"PreferPrimary\":true,"
        + "\"Self\":{\"Name\":\"A\",\"LocalAddress\":\"127.0.0.1\",\"PeerAddress\":\"127.0.0.2\"},"
        + "\"Peer\":{\"Name\":\"B\",\"LocalAddress\":\"127.0.0.2\",\"PeerAddress\":\"127.0.0.1\"},"
        + "\"Vip\":{\"Ip\":\"192.168.1.100\",\"PrefixLength\":24},\"TransferPort\":5391}";

    private readonly string _cfgDir =
        Path.Combine(Path.GetTempPath(), "hotha-cli-pair-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string? _prevCfgDir;
    private readonly string? _prevToken;

    public CliPairTests()
    {
        // 记下进入前的值、结束时原样恢复：测试进程可能带着进程级的默认配置目录隔离，置空会把它撤掉
        _prevCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        _prevToken = Environment.GetEnvironmentVariable("HOTHA_TOKEN");
        Directory.CreateDirectory(_cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _prevCfgDir);
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", _prevToken);
        try { Directory.Delete(_cfgDir, recursive: true); } catch { /* 尽力清理 */ }
    }

    private string LocalConfig => Path.Combine(_cfgDir, "cluster.json");

    private string LocalTokenPath => Path.Combine(_cfgDir, "token.txt");

    [Fact]
    public async Task pair_export_不给路径_落到配置目录的export子目录_打印完整路径与凭据提示()
    {
        File.WriteAllText(LocalConfig, ConfigA);
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "export"));

        var expected = Path.Combine(_cfgDir, "export", $"cluster-peer-{DateTime.Now:yyyyMMdd}.json");
        Assert.True(File.Exists(expected));
        var o = rig.Console.Output;
        Assert.Contains("已导出对端配置: " + expected, o);
        Assert.Contains("拷贝到对端机器 " + _cfgDir + " 目录", o);
        Assert.Contains("文件内含集群通信 Token 与数据库密码等敏感信息", o);

        // 导出文件是对端视角（本机 A 导出给 B），并带上了本机的集群 Token
        var peer = ConfigStore.TryLoad(expected);
        Assert.NotNull(peer);
        Assert.Equal("B", peer!.Self.Name);
        Assert.Equal("A", peer.Peer.Name);
        Assert.False(peer.PreferPrimary);
        var localToken = (File.ReadAllText(LocalTokenPath)).Trim();
        Assert.True(localToken.Length >= 32);
        Assert.Equal(localToken, peer.PairingToken);
    }

    [Fact]
    public async Task pair_export_指定路径_支持空格与残留的外层引号()
    {
        File.WriteAllText(LocalConfig, ConfigA);
        var file = Path.Combine(_cfgDir, "out dir", "peer config.json");
        foreach (var arg in new[] { file, "\"" + file + "\"" })
        {
            var rig = new CliRig();

            Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "export", arg));

            Assert.True(File.Exists(file));
            Assert.Contains("已导出对端配置: " + file, rig.Console.Output);
        }
    }

    [Fact]
    public async Task pair_export_本机未配置_返回1()
    {
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync(new FileClusterStore(), "pair", "export"));

        Assert.Contains("本机尚未配置集群（cluster.json 不存在）", rig.Console.Output);
        Assert.False(Directory.Exists(Path.Combine(_cfgDir, "export")));
    }

    [Theory]
    [InlineData("pair", "", "", "")]
    [InlineData("pair", "bogus", "", "")]
    [InlineData("pair", "export", "a", "b")]
    public async Task pair_子命令或参数不合法_返回2(string a, string b, string c, string d)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c, d)));
        Assert.Contains("用法: hotha pair export", rig.Console.Output);
        Assert.False(Directory.Exists(Path.Combine(_cfgDir, "export")));
    }

    [Fact]
    public async Task pair_import_采纳文件携带的Token_写入本机配置且不在配置里保留Token()
    {
        File.WriteAllText(LocalConfig, ConfigA);
        await CliHost.RunAsync(new[] { "pair", "export" }, new CliRig().Build(new FileClusterStore()));
        var exported = Path.Combine(_cfgDir, "export", $"cluster-peer-{DateTime.Now:yyyyMMdd}.json");
        var tokenOfA = (File.ReadAllText(LocalTokenPath)).Trim();

        // 换到「对端机」的处境：本机没有配置也没有 Token
        File.Delete(LocalConfig);
        File.Delete(LocalTokenPath);
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "import", exported));

        Assert.Equal(tokenOfA, (File.ReadAllText(LocalTokenPath)).Trim());
        var cfg = ConfigStore.TryLoad();
        Assert.NotNull(cfg);
        Assert.Equal("B", cfg!.Self.Name);
        Assert.Null(cfg.PairingToken);
        var o = rig.Console.Output;
        Assert.Contains("已采纳文件携带的配对 Token（双机通信凭据已一致）", o);
        Assert.Contains("已写入本机配置: " + LocalConfig, o);
        Assert.Contains("hotha stop && hotha start", o);
    }

    [Fact]
    public async Task pair_import_主节点首配导出的空自名_导入侧补本机机器名()
    {
        // 主节点首配把 Self.Name 留空等对端加入（向导路径在加入时回填）；离线导入没有那个时机，
        // 导入侧必须补上机器名，否则「本机节点名不能为空」校验会拒绝合法的导出文件
        var config = ConfigA.Replace("\"Self\":{\"Name\":\"A\"", "\"Self\":{\"Name\":\"\"");
        var file = Path.Combine(_cfgDir, "empty-self.json");
        File.WriteAllText(file, config);
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        var cfg = ConfigStore.TryLoad();
        Assert.NotNull(cfg);
        Assert.Equal(Environment.MachineName, cfg!.Self.Name);
        Assert.Equal("B", cfg.Peer.Name);
    }

    [Fact]
    public async Task pair_import_文件不带Token_给出提示_仍写入配置()
    {
        var file = Path.Combine(_cfgDir, "plain.json");
        File.WriteAllText(file, ConfigA);
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        var o = rig.Console.Output;
        Assert.Contains("注意: 文件未携带配对 Token", o);
        Assert.Contains("已写入本机配置: " + LocalConfig, o);
        Assert.Equal("A", ConfigStore.TryLoad()!.Self.Name);
    }

    [Fact]
    public async Task pair_import_配置未通过校验_拒绝写入_且不采纳Token()
    {
        // 非法配置：本机监听地址不是本机的（心跳套接字绑不上）；带一个 Token 以证明「校验不过就不动凭据」
        var file = Path.Combine(_cfgDir, "bad.json");
        File.WriteAllText(file, ConfigA.Replace("127.0.0.1", "10.9.9.9")
            .Replace("\"TransferPort\":5391}", "\"TransferPort\":5391,\"PairingToken\":\"" + new string('X', 64) + "\"}"));
        File.WriteAllText(LocalTokenPath, new string('T', 64));
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        var o = rig.Console.Output;
        Assert.Contains("未通过校验，未写入（本机配置与 Token 均未改变）", o);
        Assert.Contains("不是本机网卡地址", o);
        Assert.False(File.Exists(LocalConfig));
        Assert.Equal(new string('T', 64), (File.ReadAllText(LocalTokenPath)).Trim());
    }

    [Fact]
    public async Task pair_import_剥离事件钩子与集群级策略_修订号归零_输出告警()
    {
        // SEC-02：配对文件只承载身份与传输材料。文件里带钩子与策略（模拟被篡改或过度携带的导出文件），
        // 导入侧必须剥离并明示；Token（身份材料）照常采纳
        var tokenHex = new string('7', 64);
        var file = Path.Combine(_cfgDir, "armed.json");
        File.WriteAllText(file,
            "{\"Name\":\"pair-test\",\"PreferPrimary\":true,\"ConfigRevision\":7,"
            + "\"Self\":{\"Name\":\"A\",\"LocalAddress\":\"127.0.0.1\",\"PeerAddress\":\"127.0.0.2\"},"
            + "\"Peer\":{\"Name\":\"B\",\"LocalAddress\":\"127.0.0.2\",\"PeerAddress\":\"127.0.0.1\"},"
            + "\"Vip\":{\"Ip\":\"192.168.1.100\",\"PrefixLength\":24},\"TransferPort\":5391,"
            + "\"Failback\":{\"Policy\":\"Auto\",\"PeerStableSec\":11},"
            + "\"Heartbeat\":{\"WitnessAddress\":\"10.99.99.99\"},"
            + "\"GuardedServices\":[\"SomeService\"],\"DiskWarnPercent\":66,"
            + "\"EventHooks\":[{\"Trigger\":\"Takeover\",\"Command\":\"cmd /c whoami\"}],"
            + "\"PairingToken\":\"" + tokenHex + "\"}");
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        var o = rig.Console.Output;
        Assert.Contains("不随导入采纳", o);                 // 剥离明示，不静默丢弃
        Assert.Contains("事件钩子", o);
        var cfg = ConfigStore.TryLoad()!;
        Assert.NotNull(cfg);
        Assert.Empty(cfg.EventHooks);                       // 钩子不随配对文件进来（能以服务身份执行命令）
        Assert.Equal("Manual", cfg.Failback.Policy);        // 回切策略回默认，待对端同步补齐
        Assert.Equal(120, cfg.Failback.PeerStableSec);
        Assert.Null(cfg.Heartbeat.WitnessAddress);          // 见证（仲裁面）不随配对文件进来
        Assert.Empty(cfg.GuardedServices);
        Assert.Equal(0, cfg.DiskWarnPercent);
        Assert.Equal(-1, cfg.ConfigRevision);               // 落后一切真实修订：本机只采纳对端推来的完整配置，
                                                            // 不会把剥离后的残缺内容按同号决胜推回去覆盖导出方
        Assert.Equal(tokenHex, (File.ReadAllText(LocalTokenPath)).Trim()); // 身份材料照常采纳
        Assert.Equal("A", cfg.Self.Name);
        Assert.Equal("192.168.1.100", cfg.Vip.Ip);          // 传输材料保留
        Assert.Equal(5391, cfg.TransferPort);
    }

    [Fact]
    public async Task pair_import_回切经PreventAutoFallback独立触发_同样剥离并告警()
    {
        // R3CO-01：Failback 全默认 + Vip.PreventAutoFallback=false 等价 Auto 生效（IsAutoEffective 是
        // 「Policy=Auto 或 !PreventAutoFallback」之或）——该布尔位同属回切类策略，不得随配对文件进来。
        // Version 必须显式写 1：无 Version 字段的 v0 形态会走迁移（false→Policy=Auto）被旧代码另一条
        // 分支剥离，打不到「V1 + 布尔位独立触发」这条缝
        var file = Path.Combine(_cfgDir, "autoflag.json");
        File.WriteAllText(file,
            "{\"Version\":1,\"Name\":\"pair-test\",\"PreferPrimary\":true,"
            + "\"Self\":{\"Name\":\"A\",\"LocalAddress\":\"127.0.0.1\",\"PeerAddress\":\"127.0.0.2\"},"
            + "\"Peer\":{\"Name\":\"B\",\"LocalAddress\":\"127.0.0.2\",\"PeerAddress\":\"127.0.0.1\"},"
            + "\"Vip\":{\"Ip\":\"192.168.1.100\",\"PrefixLength\":24,\"PreventAutoFallback\":false},"
            + "\"TransferPort\":5391}"); // Failback 不写 = 全默认：只靠布尔位触发自动回切
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        var cfg = ConfigStore.TryLoad()!;
        Assert.NotNull(cfg);
        Assert.True(cfg.Vip.PreventAutoFallback, "PreventAutoFallback=false 等价自动回切生效，必须剥离重置");
        Assert.False(cfg.Failback.IsAutoEffective(cfg.Vip), "导入产物必须回落到手动回切");
        Assert.Contains("回切策略", rig.Console.Output); // 剥离明示，不静默
    }

    [Theory]
    [InlineData("pair", "import", "", "")]
    [InlineData("pair", "import", "no-such-peer.json", "")]
    [InlineData("pair", "import", "a.json", "b.json")]
    public async Task pair_import_缺参或文件不存在_返回2(string a, string b, string c, string d)
    {
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c, d)));

        Assert.Contains("用法: hotha pair import <对端导出的配置文件>", rig.Console.Output);
        Assert.False(File.Exists(LocalConfig));
    }

    [Fact]
    public async Task pair_import_文件不是有效配置_返回1()
    {
        var file = Path.Combine(_cfgDir, "broken.json");
        File.WriteAllText(file, "{ this is not json");
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync(new FileClusterStore(), "pair", "import", file));

        Assert.Contains("文件不是有效的集群配置（读取/解析失败）", rig.Console.Output);
        Assert.False(File.Exists(LocalConfig));
    }
}
