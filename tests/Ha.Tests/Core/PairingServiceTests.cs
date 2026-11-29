using Ha.Agent.Control;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;

namespace Ha.Tests;

/// <summary>
/// 一次性配对码生命周期（向导「一端创建、一端加入」）：
/// 正确性（签发→消费一次性）、归一化（大小写/分隔符/空白）、
/// 爆破闸门（错误 5 次作废）、TTL 过期（注入时钟）、新签发作废旧码、
/// pair.code 管道 op（签发进入服务端 PairingService 实例，供 /hotha/pair 校验）。
/// 管道用例挂 EnvSensitive 串行集合：Token 解析依赖 HOTHA_CONFIG_DIR 且管道名全局唯一，
/// 须与其它改环境变量/占管道的用例互斥；本机 HotHA 服务须停止（同名管道抢连接，见项目记忆）。
/// </summary>
[Collection("EnvSensitive")]
public sealed class PairingServiceTests : IDisposable
{
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public PairingServiceTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR",
            Path.Combine(Path.GetTempPath(), "hotha-pairing-test-" + Guid.NewGuid().ToString("N")[..8]));
    }

    public void Dispose() => Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);

    [Fact]
    public void 正确码消费通过_且一次性()
    {
        var p = new PairingService();
        var code = p.IssueCode();
        Assert.Equal(PairingService.CodeLength, code.Length);
        Assert.True(p.TryConsume(code), "首次消费应通过");
        Assert.False(p.TryConsume(code), "同一码第二次消费必须拒绝（一次性）");
    }

    [Fact]
    public void 归一化_小写连字符与空白均可通过()
    {
        var p = new PairingService();
        var code = p.IssueCode();
        Assert.True(p.TryConsume(code.ToLowerInvariant()));
    }

    // ---------------- 只读查看当前活跃码（GUIS-08：向导重开「显示配对码」窗口回显用） ----------------

    [Fact]
    public void Peek_未签发或已消费_返回null()
    {
        var p = new PairingService();
        Assert.Null(p.PeekActiveCode()); // 从未签发
        var code = p.IssueCode();
        Assert.NotNull(p.PeekActiveCode());
        Assert.True(p.TryConsume(code));
        Assert.Null(p.PeekActiveCode()); // 一次性：用后即焚，不再回显
    }

    [Fact]
    public void Peek_不签发不作废不计次_码仍有效()
    {
        var p = new PairingService();
        var code = p.IssueCode();
        for (var i = 0; i < 3; i++)
        {
            var peek = p.PeekActiveCode();
            Assert.NotNull(peek);
            Assert.Equal(code, peek!.Code);
        }
        Assert.True(p.TryConsume(code), "反复 Peek 不得破坏一次性语义（重开窗口回显是常态操作）");
    }

    [Fact]
    public void Peek_带过期与剩余次数_输错后递减_过期后置null()
    {
        var now = DateTime.UtcNow;
        var p = new PairingService(() => now);
        var code = p.IssueCode();
        var peek = p.PeekActiveCode()!;
        Assert.Equal(5, peek.RemainingAttempts);
        Assert.Equal(now.Add(PairingService.Ttl), peek.ExpiresUtc, TimeSpan.FromSeconds(1));

        Assert.False(p.TryConsume("WRONGCODE")); // 输错一次
        Assert.Equal(4, p.PeekActiveCode()!.RemainingAttempts);

        now += PairingService.Ttl + TimeSpan.FromSeconds(1);
        Assert.Null(p.PeekActiveCode()); // 过期即无可用码
    }

    [Fact]
    public void 归一化_展示分隔符可被剥掉()
    {
        var p = new PairingService();
        var code = p.IssueCode();
        var formatted = $"{code[..4]}-{code[4..]}"; // 弹窗展示格式 XXXX-XXXX
        Assert.True(p.TryConsume(formatted));
    }

    [Fact]
    public void 错误码计次_五次作废_正确码随即也拒()
    {
        var p = new PairingService();
        var code = p.IssueCode();
        for (var i = 1; i <= 4; i++)
            Assert.False(p.TryConsume("WRONG" + i), "错误码应拒绝");
        // 第 5 次错误触发作废：同码再输正确值也拒（爆破闸门）
        Assert.False(p.TryConsume("WRONG5"));
        Assert.False(p.TryConsume(code));
    }

    [Fact]
    public void TTL过期_时钟注入_过期即拒()
    {
        var now = DateTime.UtcNow;
        var mutable = now;
        var p = new PairingService(() => mutable);
        var code = p.IssueCode();

        mutable = now + PairingService.Ttl - TimeSpan.FromSeconds(1); // TTL 内：有效
        Assert.True(p.TryConsume(code), "TTL 内应有效");

        var code2 = p.IssueCode(); // 重新签发（前码已消费；签发时刻 = 当前注入时钟 now+Ttl-1s）
        // code2 的过期时刻 = 签发时刻 + Ttl，须拨过 now+2*Ttl 才算过期（原断言只拨到 now+Ttl+1s，离过期还差近 29 分钟）
        mutable = now + PairingService.Ttl + PairingService.Ttl + TimeSpan.FromSeconds(1);
        Assert.False(p.TryConsume(code2), "过期后必须拒绝");
    }

    [Fact]
    public void 新签发立即作废旧码()
    {
        var p = new PairingService();
        var old = p.IssueCode();
        var fresh = p.IssueCode();
        Assert.False(p.TryConsume(old), "旧码必须已被新签发作废（单活跃原则）");
        Assert.True(p.TryConsume(fresh));
        Assert.NotEqual(old, fresh);
    }

    [Fact]
    public void 无签发_空码_null码_均拒绝()
    {
        var p = new PairingService();
        Assert.False(p.TryConsume(null));
        Assert.False(p.TryConsume(""));
        Assert.False(p.TryConsume("   "));
        Assert.False(p.TryConsume("ABCDEFGH")); // 从未签发过的码
    }

    /// <summary>pair.code 管道 op：签发结果进入注入的 PairingService 实例（即 /hotha/pair 将校验的同一实例），
    /// 且不应答不回显任何多余信息。走真实命名管道 + ControlClient（Token 自动注入）。</summary>
    [Fact]
    public async Task 管道op_pair_code_签发进入PairingService()
    {
        var log = new RingEventLog();
        var pairing = new PairingService();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log, pairing);
        server.Start();
        try
        {
            var resp = await ControlClient.CallAsync(new ControlRequest { Op = "pair.code" }, 8000);
            Assert.True(resp.Ok, $"pair.code 失败: {resp?.Error}");
            var code = resp!.Error; // Error 字段承载码原文（diag.collect 复用先例）
            Assert.Matches("^[0-9A-HJKMNPQRSTVWXYZ]{8}$", code); // Crockford Base32，无 I/L/O/U
            Assert.True(pairing.TryConsume(code), "op 签发的码必须落在注入的 PairingService 实例里");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
