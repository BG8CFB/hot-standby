using System.Security.AccessControl;
using System.Security.Principal;
using Ha.Agent;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// ACL 加固自检不达标时的配置净化（R3C-07③ / SEC-01）：目录与目标形态仍有差距（无 WRITE_DAC、
/// 被人为放开等）时，凭据内容无法凭 ACL 证明出自受信之手——cluster.json 的事件钩子与配对 Token
/// 被剥掉；目录合规时不动任何内容。
/// 挂 EnvSensitive：改写 HOTHA_CONFIG_DIR（DefangConfigWhenAclNonCompliant 经默认路径解析配置）。
/// </summary>
[Collection("EnvSensitive")]
public class AclDistrustDefangTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-acldefang-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _oldDir;

    public AclDistrustDefangTests()
    {
        Directory.CreateDirectory(_dir);
        _oldDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldDir);
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    private const string ConfigWithHooks =
        """{ "Name": "defang", "Self": { "Name": "A", "LocalAddress": "127.0.0.1" }, "Vip": { "Ip": "192.0.2.1", "PrefixLength": 24 }, "PairingToken": "TOKEN-SHOULD-BE-STRIPPED", "EventHooks": [ { "Trigger": "Takeover", "Command": "cmd /c whoami" } ] }""";

    /// <summary>复现「无法加固收敛」的宽泛目录：对 BUILTIN\Users 完全控制（等同 installer users-full 时期）。</summary>
    private void MakeWideOpen()
    {
        var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var security = new DirectoryInfo(_dir).GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(_dir).SetAccessControl(security);
    }

    [Fact]
    public void 目录不合规_钩子与配对Token被剥离_其余保留_幂等()
    {
        MakeWideOpen();
        File.WriteAllText(Path.Combine(_dir, "cluster.json"), ConfigWithHooks);
        Assert.NotEmpty(SecureDirectory.Inspect(_dir)); // 前置：自检确实不达标

        var notes = HaAgentService.DefangConfigWhenAclNonCompliant(_dir);

        Assert.Contains(notes, n => n.Contains("事件钩子"));
        var cfg = ConfigStore.TryLoad()!;
        Assert.NotNull(cfg);
        Assert.Empty(cfg.EventHooks);                 // 不能以服务身份执行命令的内容不再加载
        Assert.Null(cfg.PairingToken);
        Assert.Equal("defang", cfg.Name);             // 其余配置保留（不整份隔离）
        Assert.Equal("192.0.2.1", cfg.Vip.Ip);

        // 幂等：第二次调用没有可剥离内容，也不再产出处置说明
        var again = HaAgentService.DefangConfigWhenAclNonCompliant(_dir);
        Assert.DoesNotContain(again, n => n.Contains("事件钩子"));
    }

    [Fact]
    public void 目录合规_内容不动()
    {
        File.WriteAllText(Path.Combine(_dir, "cluster.json"), ConfigWithHooks);
        SecureDirectory.Harden(_dir); // 调用方可加固（testhost 非提权：产物含自身，Inspect 判合规）
        Assert.Empty(SecureDirectory.Inspect(_dir)); // 前置：合规

        var notes = HaAgentService.DefangConfigWhenAclNonCompliant(_dir);

        Assert.Empty(notes);
        var cfg = ConfigStore.TryLoad()!;
        Assert.Single(cfg.EventHooks); // 管理员显式配置的钩子在 ACL 可信时不被误剥
    }
}
