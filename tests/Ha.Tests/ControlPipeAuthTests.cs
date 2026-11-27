using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Ha.Agent.Control;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>控制管道 Token 鉴权 + DACL 创建回归（审计缺陷 C1/C8）。
/// C1：管道服务端用 NamedPipeServerStreamAcl.Create 携自建 DACL 创建（LocalSystem 服务 ↔
/// 管理员 GUI 跨用户连通；CurrentUserOnly 在该形态下会拒绝全部 GUI 连接），且 DACL 只放开
/// SYSTEM / Administrators / 创建用户，不得放开 Everyone/匿名。
/// C8：请求 Token 与本机 NodeStateStore Token 不一致（含缺失/空串）时在任何 op 分发前拒绝，
/// 拒绝不产生 op 副作用、不拆除连接（同一连接后续合法帧仍可用）。
/// 用例挂在 EnvSensitive 串行集合：改写 HOTHA_CONFIG_DIR 决定服务端/客户端两侧 Token 的解析目录，
/// 并行改写会互相污染导致两侧 Token 不一致（见 EnvSensitiveCollection 注释）。</summary>
[Collection("EnvSensitive")]
public class ControlPipeAuthTests : IDisposable
{
    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), "hotha-pipe-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR"); // Dispose 时原样恢复，不得置 null（见 TestEnv）

    public ControlPipeAuthTests()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _cfgDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_cfgDir, true); } catch { /* 临时目录清理尽力而为 */ }
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task 管道鉴权_正确Token放行_错误Token拒绝()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start(); // DACL 创建失败会在此抛出（覆盖 C1 的创建路径）

        // 正确 Token：ControlClient 自动注入本机 token（取或建共享文件）→ 放行
        var ok = await ControlClient.CallAsync(new ControlRequest { Op = "status" }, 8000);
        Assert.True(ok.Ok, $"正确 Token 被拒: {ok.Error}");
        Assert.NotNull(ok.Status); // engine 为 null 时也应返回 Stopped 快照而非异常

        // 错误 Token：显式传入不匹配值 → 鉴权门直接拒绝，不进入 op 分发
        var denied = await ControlClient.CallAsync(new ControlRequest { Op = "status", Token = "wrong-token-value" }, 8000);
        Assert.False(denied.Ok);
        Assert.Contains("Token", denied.Error);
    }

    [Theory]
    [InlineData("{\"op\":\"status\"}")]                                                          // 旧版/手拼客户端：不携带 Token 字段
    [InlineData("{\"op\":\"status\",\"token\":\"\"}")]                                           // 空串
    [InlineData("{\"op\":\"status\",\"token\":\"   \"}")]                                        // 空白串
    [InlineData("{\"op\":\"config.save\",\"token\":\"wrong-token-value\",\"config\":{\"name\":\"不应落盘\"}}")] // 高危 op 同样不得绕过
    public async Task 管道鉴权_缺失空串或错误Token_统一拒绝且无副作用(string json)
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        var resp = await RawCallAsync(json); // 裸管道客户端：绕过 ControlClient 的自动注入

        Assert.False(resp.Ok, "Token 不合规仍返回 Ok");
        Assert.Contains("Token", resp.Error);
        // 副作用断言：config.save 未被分发执行（测试配置目录内未出现 cluster.json）
        Assert.Null(ConfigStore.TryLoad());
    }

    [Fact]
    public async Task 管道鉴权_同连接先拒后通_拒绝不拆除连接()
    {
        var log = new RingEventLog();
        var holder = new ClusterEngineHolder(log, () => null!);
        await using var server = new ControlServer(holder, log);
        server.Start();

        using var pipe = await ConnectRawAsync();
        var denied = await RawRoundtripAsync(pipe, "{\"op\":\"status\",\"token\":\"nope\"}");
        Assert.False(denied.Ok);
        Assert.Contains("Token", denied.Error);

        // 同一连接的下一帧换正确 Token（NodeStateStore 取或建，与服务端解析目录一致）→ 放行
        var ok = await RawRoundtripAsync(pipe, JsonSerializer.Serialize(
            new ControlRequest { Op = "status", Token = NodeStateStore.GetOrCreateToken().Token }, JsonOpts));
        Assert.True(ok.Ok, $"拒绝后同连接合法帧被拒: {ok.Error}");
        Assert.NotNull(ok.Status);
    }

    [Fact]
    public void 管道DACL_只放开SYSTEM管理员与创建用户()
    {
        var ps = ControlServer.BuildPipeSecurity();
        var rules = ps.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>().ToList();

        // 全部为允许项（不得出现 Deny 误伤提权 GUI）
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));

        // Synchronize 位由 Win32 GENERIC 映射强制并入允许项（PipeSecurity 写入后读回永远携带，
        // 无法通过实现去掉），比对时按掩码剔除；断言强度仍为「除 Synchronize 外不多不少」。
        static PipeAccessRights Granted(PipeAccessRule r) => r.PipeAccessRights & ~PipeAccessRights.Synchronize;

        // LocalSystem：读写 + 续建实例（服务进程本体）
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        Assert.Contains(rules, r => r.IdentityReference.Equals(system)
            && Granted(r) == (PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance));

        // Administrators 组：读写+续建实例（提权 GUI/CLI 的跨用户连入路径，C1 修复点；
        // 续建实例：单机双 Agent 拓扑下向既有管道对象加实例需 CreateNewInstance，e2e 实测缺陷）
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.Contains(rules, r => r.IdentityReference.Equals(admins)
            && Granted(r) == (PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance));

        // 创建进程用户：读写+续建实例（控制台直跑/开发形态保持原同用户可达能力）
        var me = WindowsIdentity.GetCurrent().User!;
        Assert.Contains(rules, r => r.IdentityReference.Equals(me)
            && Granted(r) == (PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance));

        // 白名单封口：除上述三个 SID 外不得有任何 ACE（覆盖 Everyone/匿名/其他主体的无声放宽；
        // 以 SID 值比对，服务以 SYSTEM 身份跑时「创建用户」与 SYSTEM 重复添加同值也通过）
        var expected = new HashSet<string>(StringComparer.Ordinal) { system.Value, admins.Value, me.Value };
        Assert.All(rules, r => Assert.Contains(((SecurityIdentifier)r.IdentityReference).Value, expected));
    }

    /// <summary>裸管道客户端单帧调用：不经 ControlClient 的 Token 自动注入，直接发送指定 JSON 帧
    ///（模拟旧版/手拼客户端与未授权帧）。</summary>
    private static async Task<ControlResponse> RawCallAsync(string json)
    {
        using var pipe = await ConnectRawAsync();
        return await RawRoundtripAsync(pipe, json);
    }

    private static async Task<NamedPipeClientStream> ConnectRawAsync()
    {
        var pipe = new NamedPipeClientStream(".", ControlClient.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await pipe.ConnectAsync(8000);
        return pipe;
    }

    /// <summary>4 字节长度前缀 + JSON 帧，与 ControlServer/ControlClient 帧格式一致。</summary>
    private static async Task<ControlResponse> RawRoundtripAsync(NamedPipeClientStream pipe, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        await StreamCompat.WriteAsync(pipe, BitConverter.GetBytes(body.Length));
        await StreamCompat.WriteAsync(pipe, body);
        await pipe.FlushAsync();

        var lenBuf = new byte[4];
        await ReadExactAsync(pipe, lenBuf);
        var respBody = new byte[BitConverter.ToInt32(lenBuf, 0)];
        await ReadExactAsync(pipe, respBody);
        return JsonSerializer.Deserialize<ControlResponse>(respBody, JsonOpts)
            ?? new ControlResponse { Ok = false, Error = "应答解析失败" };
    }

    private static async Task ReadExactAsync(PipeStream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await StreamCompat.ReadAsync(s, buf.AsMemory(off));
            if (n <= 0) throw new EndOfStreamException("管道提前关闭");
            off += n;
        }
    }
}
