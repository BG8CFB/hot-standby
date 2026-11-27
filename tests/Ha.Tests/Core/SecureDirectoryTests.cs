using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 配置目录与凭据文件的权限加固（AGT-01 / SEC-01）。在临时目录上复现旧安装形态：目录对 BUILTIN\Users
/// 与 Everyone 显式开放（等同 installer.iss 的 users-full），凭据文件在其中创建后继承到宽泛授权；
/// 再有一个文件自带显式的 Authenticated Users 读权限。断言加固后只剩受信主体、继承收敛、幂等。
/// testhost 通常非提权：此时调用方自身属于受信主体之一（见 SecureDirectory 类注释），期望值按此计算；
/// 「仅 SYSTEM 与 Administrators」这一严格形态由提权进程验证（服务即 SYSTEM）。
/// </summary>
public class SecureDirectoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-secd-" + Guid.NewGuid().ToString("N"));

    private const InheritanceFlags InheritBoth = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
    private const AccessControlSections Access = AccessControlSections.Access;

    private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier EveryoneSid = new(WellKnownSidType.WorldSid, null);
    private static readonly SecurityIdentifier AuthenticatedUsersSid = new(WellKnownSidType.AuthenticatedUserSid, null);

    public SecureDirectoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 尽力清理 */ }
    }

    /// <summary>受信主体：恒含 SYSTEM 与 Administrators；testhost 非提权时另含调用方自身。</summary>
    private static HashSet<SecurityIdentifier> Trusted()
    {
        var set = new HashSet<SecurityIdentifier> { SecureDirectory.SystemSid, SecureDirectory.AdministratorsSid };
        if (!SecureDirectory.IsPrivilegedProcess)
            set.Add(WindowsIdentity.GetCurrent().User!);
        return set;
    }

    private static List<FileSystemAccessRule> Rules(bool isDirectory, string path) =>
        (isDirectory ? new DirectoryInfo(path).GetAccessControl(Access) : (FileSystemSecurity)new FileInfo(path).GetAccessControl(Access))
        .GetAccessRules(true, true, typeof(SecurityIdentifier))
        .Cast<FileSystemAccessRule>()
        .ToList();

    private static string FileIn(string dir, string name) => Path.Combine(dir, name);

    /// <summary>复现旧安装形态。调用方是目录所有者，改 DACL 不需要管理员。</summary>
    private void MakeLegacyLayout(string dir)
    {
        var dirSecurity = new DirectoryInfo(dir).GetAccessControl(Access);
        dirSecurity.AddAccessRule(new FileSystemAccessRule(UsersSid, FileSystemRights.FullControl, InheritBoth, PropagationFlags.None, AccessControlType.Allow));
        dirSecurity.AddAccessRule(new FileSystemAccessRule(EveryoneSid, FileSystemRights.ReadAndExecute, InheritBoth, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(dirSecurity);

        File.WriteAllText(FileIn(dir, "cluster.json"), """{ "Name": "legacy" }""");
        File.WriteAllText(FileIn(dir, "token.txt"), new string('a', 64));
        Directory.CreateDirectory(FileIn(dir, "logs"));
        File.WriteAllText(FileIn(dir, Path.Combine("logs", "hotha-20261126.log")), "log");

        // 被单独放开过的文件：自带显式 Authenticated Users 读权限
        File.WriteAllText(FileIn(dir, "notify.json"), "{}");
        var fileSecurity = new FileInfo(FileIn(dir, "notify.json")).GetAccessControl(Access);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(AuthenticatedUsersSid, FileSystemRights.ReadData, AccessControlType.Allow));
        new FileInfo(FileIn(dir, "notify.json")).SetAccessControl(fileSecurity);
    }

    [Fact]
    public void 加固前_旧安装形态对宽泛主体开放()
    {
        MakeLegacyLayout(_dir);

        Assert.Contains(Rules(true, _dir), r => UsersSid.Equals(r.IdentityReference) && r.FileSystemRights == FileSystemRights.FullControl);
        Assert.Contains(Rules(false, FileIn(_dir, "token.txt")), r => UsersSid.Equals(r.IdentityReference) && r.IsInherited);
        Assert.NotEmpty(SecureDirectory.Inspect(_dir));
    }

    [Fact]
    public void 加固后_目录断继承_仅受信主体完全控制()
    {
        MakeLegacyLayout(_dir);
        var trusted = Trusted();

        var result = SecureDirectory.Harden(_dir);

        Assert.Empty(result.Warnings);
        Assert.True(result.DirectoryChanged);
        Assert.True(new DirectoryInfo(_dir).GetAccessControl(Access).AreAccessRulesProtected);
        var rules = Rules(true, _dir);
        Assert.DoesNotContain(rules, r => r.IsInherited);
        Assert.All(rules.Where(r => r.AccessControlType == AccessControlType.Allow), r => Assert.Contains(r.IdentityReference, trusted));
        foreach (var sid in new[] { SecureDirectory.SystemSid, SecureDirectory.AdministratorsSid })
        {
            Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && sid.Equals(r.IdentityReference)
                                        && r.FileSystemRights == FileSystemRights.FullControl && r.InheritanceFlags == InheritBoth);
        }
        Assert.DoesNotContain(rules, r => UsersSid.Equals(r.IdentityReference) || EveryoneSid.Equals(r.IdentityReference));
        Assert.Empty(SecureDirectory.Inspect(_dir));
    }

    [Fact]
    public void 加固后_子文件继承收敛_显式宽泛授权被剔除()
    {
        MakeLegacyLayout(_dir);
        var trusted = Trusted();

        var result = SecureDirectory.Harden(_dir);

        Assert.Empty(result.Warnings);
        foreach (var file in new[] { "cluster.json", "token.txt", Path.Combine("logs", "hotha-20261126.log"), "notify.json" })
        {
            var path = FileIn(_dir, file);
            var rules = Rules(false, path);
            Assert.All(rules.Where(r => r.AccessControlType == AccessControlType.Allow), r => Assert.Contains(r.IdentityReference, trusted));
            Assert.Contains(rules, r => r.IsInherited && SecureDirectory.SystemSid.Equals(r.IdentityReference)
                                        && r.FileSystemRights == FileSystemRights.FullControl);
            Assert.DoesNotContain(rules, r => AuthenticatedUsersSid.Equals(r.IdentityReference) || UsersSid.Equals(r.IdentityReference)
                                              || EveryoneSid.Equals(r.IdentityReference));
            Assert.Empty(SecureDirectory.InspectFile(path));
        }
        // 目录仍可用：受信主体照常读写新文件
        File.WriteAllText(FileIn(_dir, "node-state.json"), "{}");
        Assert.Equal("{}", File.ReadAllText(FileIn(_dir, "node-state.json")));
    }

    [Fact]
    public void 重复加固_幂等()
    {
        MakeLegacyLayout(_dir);

        var first = SecureDirectory.Harden(_dir);
        var second = SecureDirectory.Harden(_dir);

        Assert.True(first.DirectoryChanged);
        Assert.True(second.IsClean);
        Assert.False(second.DirectoryChanged);
        Assert.Equal(0, second.EntriesChanged);
    }

    [Fact]
    public void ProtectFile_不继承上级_仅受信主体完全控制_调用方仍可读写()
    {
        MakeLegacyLayout(_dir); // 上级目录对 Users 完全控制（未加固）
        var trusted = Trusted();
        var file = FileIn(_dir, "cluster-peer-export.json");
        File.WriteAllText(file, "{}");

        SecureDirectory.ProtectFile(file);

        Assert.True(new FileInfo(file).GetAccessControl(Access).AreAccessRulesProtected);
        var rules = Rules(false, file);
        Assert.All(rules.Where(r => r.AccessControlType == AccessControlType.Allow), r => Assert.Contains(r.IdentityReference, trusted));
        foreach (var sid in new[] { SecureDirectory.SystemSid, SecureDirectory.AdministratorsSid })
        {
            Assert.Contains(rules, r => sid.Equals(r.IdentityReference) && r.FileSystemRights == FileSystemRights.FullControl && !r.IsInherited);
        }
        Assert.DoesNotContain(rules, r => UsersSid.Equals(r.IdentityReference) || EveryoneSid.Equals(r.IdentityReference));
        File.WriteAllText(file, """{ "Name": "after" }""");
        Assert.Contains("after", File.ReadAllText(file));
    }

    [Fact]
    public void Ensure_按进程形态决定是否加固()
    {
        MakeLegacyLayout(_dir);

        var result = SecureDirectory.Ensure(_dir);

        if (SecureDirectory.ShouldHarden)
        {
            Assert.True(result.Applied);
            Assert.Empty(result.Warnings);
            Assert.Empty(SecureDirectory.Inspect(_dir));
        }
        else
        {
            Assert.False(result.Applied);
            Assert.False(result.DirectoryChanged);
            Assert.Contains("跳过", result.Summary);
            Assert.NotEmpty(SecureDirectory.Inspect(_dir)); // 原样未动
        }
    }

    [Fact]
    public void 目录联接不跟进_外部目录权限不变()
    {
        var root = FileIn(_dir, "root");
        var outside = FileIn(_dir, "outside");
        var link = FileIn(root, "link");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        File.WriteAllText(FileIn(outside, "secret.txt"), "x");
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        mklink.WaitForExit(10000);
        Assert.True(Directory.Exists(link), "未能创建目录联接（测试前置条件）");
        var outsideBefore = Rules(true, outside).Select(r => r.ToString()).ToList();

        try
        {
            var result = SecureDirectory.Harden(root);
            Assert.Empty(result.Warnings);

            Assert.Equal(outsideBefore, Rules(true, outside).Select(r => r.ToString()).ToList());
            Assert.False(new DirectoryInfo(outside).GetAccessControl(Access).AreAccessRulesProtected);
            Assert.Empty(Rules(false, FileIn(outside, "secret.txt")).Where(r => !r.IsInherited));
        }
        finally
        {
            try { Directory.Delete(link); } catch { /* 先摘联接，再由 Dispose 删树 */ }
        }
    }

    [Fact]
    public void Save_配置文件的权限收紧仅对特权进程生效()
    {
        MakeLegacyLayout(_dir);
        var path = FileIn(_dir, "cluster.json");

        ConfigStore.Save(new ClusterConfig { Name = "acl" }, path);

        if (SecureDirectory.IsPrivilegedProcess)
        {
            // 服务（SYSTEM）与提权 GUI/CLI 写出的配置含明文数据库密码：文件自身收紧
            Assert.True(new FileInfo(path).GetAccessControl(Access).AreAccessRulesProtected);
            Assert.All(Rules(false, path).Where(r => r.AccessControlType == AccessControlType.Allow),
                r => Assert.Contains(r.IdentityReference, new[] { SecureDirectory.SystemSid, SecureDirectory.AdministratorsSid }));
        }
        else
        {
            // 非提权进程（开发/测试直跑）不收紧：否则它写完就读不回自己的配置
            Assert.False(new FileInfo(path).GetAccessControl(Access).AreAccessRulesProtected);
            Assert.Contains(Rules(false, path), r => UsersSid.Equals(r.IdentityReference) && r.IsInherited);
        }
        Assert.Equal("acl", ConfigStore.TryLoad(path)!.Name);
    }

    [Fact]
    public void SaveSecretFile_无论调用方是否特权_文件都收紧且调用方可读()
    {
        MakeLegacyLayout(_dir);
        var path = FileIn(_dir, "cluster-peer-export.json");
        var trusted = Trusted();

        ConfigStore.SaveSecretFile(new ClusterConfig { Name = "export" }, path);

        Assert.True(new FileInfo(path).GetAccessControl(Access).AreAccessRulesProtected);
        var rules = Rules(false, path);
        Assert.All(rules.Where(r => r.AccessControlType == AccessControlType.Allow), r => Assert.Contains(r.IdentityReference, trusted));
        Assert.DoesNotContain(rules, r => UsersSid.Equals(r.IdentityReference) || EveryoneSid.Equals(r.IdentityReference));
        Assert.Equal("export", ConfigStore.TryLoad(path)!.Name);
    }

    // ---------------- 加固前所有者不受信的凭据文件（CORE2-05） ----------------

    [Fact]
    public void Harden_自己创建的文件不算不受信内容()
    {
        MakeLegacyLayout(_dir);

        var result = SecureDirectory.Harden(_dir);

        // 非特权进程加固自己拥有的目录：自己的文件属于受信主体（调用方自身例外），不能被误判
        Assert.Empty(result.UntrustedContent);
    }

    [Fact]
    public void NeutralizeUntrustedContent_作废token_剥掉配置里的事件钩子与配对Token_其余配置保留()
    {
        // 低权账户在安装前预先放好的凭据：Token 持有者可对本机下发配置与切换指令；
        // 配置里的事件钩子会以 SYSTEM 身份执行命令
        var token = FileIn(_dir, "token.txt");
        File.WriteAllText(token, new string('X', 64));
        var leftover = FileIn(_dir, "token.txt.1234.abcdef01.tmp");
        File.WriteAllText(leftover, "half");
        var cfgPath = FileIn(_dir, "cluster.json");
        File.WriteAllText(cfgPath,
            """{ "Name": "planted", "Vip": { "Ip": "192.168.1.250" }, "PairingToken": "TOKEN-FROM-PLANTER", "EventHooks": [ { "Trigger": "Takeover", "Command": "cmd /c whoami" } ] }""");
        var untouched = FileIn(_dir, "node-state.json");
        File.WriteAllText(untouched, "{}");
        var errors = new List<string>();

        var done = SecureDirectory.NeutralizeUntrustedContent(
            _dir, new[] { token, cfgPath, FileIn(_dir, "cluster.json.missing") }, errors.Add);

        Assert.Empty(errors);
        Assert.Equal(2, done.Count);
        Assert.False(File.Exists(token));      // 下次解析 Token 时自动生成新的
        Assert.False(File.Exists(leftover));   // 写入中断的临时文件也一并作废，否则会被回退读取恢复出来
        Assert.True(File.Exists(untouched));   // 不在处置范围内的文件不动
        var cfg = ConfigStore.TryLoad(cfgPath);
        Assert.NotNull(cfg);
        Assert.Equal("planted", cfg!.Name);                       // 其余配置保留（不整份隔离）
        Assert.Equal("192.168.1.250", cfg.Vip.Ip);
        Assert.Empty(cfg.EventHooks);
        Assert.Null(cfg.PairingToken);
    }

    [Fact]
    public void NeutralizeUntrustedContent_配置无法解析_不动它_没有处置说明()
    {
        var cfgPath = FileIn(_dir, "cluster.json");
        File.WriteAllText(cfgPath, "{ this is not json");
        var errors = new List<string>();

        var done = SecureDirectory.NeutralizeUntrustedContent(_dir, new[] { cfgPath }, errors.Add);

        Assert.Empty(done);
        Assert.Empty(errors);
        Assert.Equal("{ this is not json", File.ReadAllText(cfgPath));
    }

    [Fact]
    public void StripDangerousSections_没有需要去掉的内容时返回原文_非法JSON返回null()
    {
        const string clean = """{ "Name": "clean", "EventHooks": [], "PairingToken": null }""";
        Assert.Same(clean, ConfigStore.StripDangerousSections(clean));
        Assert.Null(ConfigStore.StripDangerousSections("[1,2,3]")); // 结构对不上配置模型
    }
}
