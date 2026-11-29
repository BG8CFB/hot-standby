using Ha.Cli;
using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 只在本机落地的命令：purge-data（形态校验与删除前清单）、tls12（全机改动的告知、幂等、撤销）、
/// selftest / diag / vip 的输出与退出码。文件操作落在临时目录，注册表用内存替身，不改真实注册表。
/// </summary>
public class CliLocalTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-cli-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------- purge-data ----------------

    [Fact]
    public async Task purge_目录不存在_返回0()
    {
        var rig = new CliRig();
        rig.Cluster.ConfigDir = Path.Combine(Path.GetTempPath(), "hotha-cli-not-there-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("purge-data", "--yes"));
        Assert.Contains("无需清理：", rig.Console.Output);
    }

    [Fact]
    public async Task purge_目录里没有标记文件_拒绝并返回1_内容原样保留()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "unrelated-data.txt"), "keep");
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("purge-data", "--yes"));

            Assert.Contains("拒绝清理：" + dir + " 不是 HotHA 配置目录", rig.Console.Output);
            Assert.Contains("cluster.json / node-state.json / cluster.cleared", rig.Console.Output);
            Assert.Contains("  unrelated-data.txt", rig.Console.Output);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(dir, "unrelated-data.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_服务运行中_拒绝并返回1_内容原样保留()
    {
        // 服务运行中清掉 token.txt，服务下一次解析凭据就换用新的随机 Token，与另一台服务器立刻失去联系
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "cluster.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "token.txt"), "keep-token");
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;
            rig.Services.Service.State = SvcState.Running;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("purge-data", "--yes"));

            Assert.Contains("拒绝清理：HotHA 服务当前状态为 Running", rig.Console.Output);
            Assert.Contains("hotha stop", rig.Console.Output);
            Assert.True(File.Exists(Path.Combine(dir, "cluster.json")));
            Assert.Equal("keep-token", File.ReadAllText(Path.Combine(dir, "token.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_yes_无人值守也先列出条目_再删除_返回0()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "cluster.json"), "{}");
            Directory.CreateDirectory(Path.Combine(dir, "logs"));
            File.WriteAllText(Path.Combine(dir, "logs", "hotha-20261126.log"), "x");
            Directory.CreateDirectory(Path.Combine(dir, "diagnostics"));
            File.WriteAllText(Path.Combine(dir, "diagnostics", "HotHA-diag-1.zip"), "x");
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("purge-data", "--yes"));

            var o = rig.Console.Output;
            Assert.Contains("不可恢复。共 3 项：", o);
            Assert.Contains("  cluster.json", o);
            Assert.Contains("  logs\\（目录，1 个文件）", o);
            Assert.Contains("  diagnostics\\（目录，1 个文件）", o);
            Assert.Contains("已清理 " + dir, o);
            // 目录清空后根目录本身也会被删掉（非空或被占用时保留目录壳）
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_只有通名文件token_txt_不算配置目录_拒绝()
    {
        // R3C-14：token.txt 是通名（别的程序也可能用），单独存在不构成「这是 HotHA 数据目录」的强标记
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "token.txt"), new string('k', 64));
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("purge-data", "--yes"));

            Assert.Contains("不是 HotHA 配置目录", rig.Console.Output);
            Assert.True(File.Exists(Path.Combine(dir, "token.txt"))); // 内容原样保留
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_交互确认未通过或无输入_返回3_内容原样保留()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "cluster.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "token.txt"), new string('k', 64));
            foreach (var answer in new string?[] { "n", null })
            {
                var rig = new CliRig();
                rig.Cluster.ConfigDir = dir;
                if (answer is not null) rig.Console.Feed(answer);

                Assert.Equal(ExitCodes.Cancelled, await rig.RunAsync("purge-data"));
                Assert.Contains("确认？(y/N)", rig.Console.Output);
                Assert.Contains("已取消（卸载后想彻底清除可执行: hotha purge-data --yes）", rig.Console.Output);
                Assert.True(File.Exists(Path.Combine(dir, "token.txt")));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_交互确认通过_删除并返回0()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "node-state.json"), "{}");
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;
            rig.Console.Feed("y");

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("purge-data"));
            Assert.Contains("  node-state.json", rig.Console.Output);
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_有文件删不掉_返回1并报失败项数()
    {
        var dir = NewDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "cluster.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "token.txt"), new string('k', 64));
            var rig = new CliRig();
            rig.Cluster.ConfigDir = dir;
            using (File.Open(Path.Combine(dir, "cluster.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(ExitCodes.Failure, await rig.RunAsync("purge-data", "--yes"));
                Assert.Contains("未能删除 " + Path.Combine(dir, "cluster.json"), rig.Console.Output);
                Assert.Contains("1 项删除失败", rig.Console.Output);
                Assert.True(File.Exists(Path.Combine(dir, "cluster.json")));
            }
            Assert.False(File.Exists(Path.Combine(dir, "token.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task purge_目标是卷的根目录_拒绝()
    {
        var rig = new CliRig();
        rig.Cluster.ConfigDir = Path.GetPathRoot(Path.GetTempPath())!;

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("purge-data", "--yes"));
        Assert.Contains("是卷的根目录", rig.Console.Output);
    }

    // ---------------- tls12 ----------------

    private static string BackupPath(CliRig rig) => Path.Combine(rig.Cluster.ConfigDir, "tls12-backup.json");

    [Fact]
    public async Task tls12_查看与report别名_打印各组开关_返回0_不写注册表()
    {
        var rig = new CliRig();
        rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "1";
        rig.Tls.Values[Tls12Setting.SchannelClientDisabledByDefault] = "0";

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "status"));
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "report"));

        var o = rig.Console.Output;
        Assert.Equal(3, CliTest.Count(o, "Client Enabled=1  DisabledByDefault=0"));
        Assert.Contains("  Server Enabled=未配置  DisabledByDefault=未配置", o);
        Assert.Contains("  .NET4x(64位) SchUseStrongCrypto=未配置  SystemDefaultTlsVersions=未配置", o);
        Assert.Contains("  .NET4x(32位) SchUseStrongCrypto=未配置  SystemDefaultTlsVersions=未配置", o);
        Assert.Contains("尚未开启（2/8 已开启）", o);
        Assert.Contains("hotha tls12 disable 撤销", o);
        Assert.Empty(rig.Tls.Writes);
    }

    [Fact]
    public async Task tls12_enable_非管理员_返回1_不写任何值()
    {
        var rig = new CliRig();
        rig.Local.Admin = false;

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("tls12", "enable"));
        Assert.Contains("[失败] 修改注册表需要管理员权限：未做任何修改", rig.Console.Output);
        Assert.Empty(rig.Tls.Writes);
    }

    [Fact]
    public async Task tls12_enable_先告知影响范围_只改未到位的开关_并记下原值()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "0";
            rig.Tls.Values[Tls12Setting.SchannelClientDisabledByDefault] = "1";

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "enable"));

            var o = rig.Console.Output;
            Assert.Contains("影响范围是整台机器，不限于 HotHA", o);
            Assert.Contains("SChannel：开启 TLS 1.2 客户端与服务端协议", o);
            Assert.Contains(".NET Framework 4.x", o);
            Assert.Contains("需修改 8 项；可用 hotha tls12 disable 撤销", o);
            Assert.Contains("[OK] 已开启 TLS 1.2（修改 8 项注册表值）", o);
            Assert.Equal(8, rig.Tls.Writes.Count);
            Assert.Equal("1", rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
            Assert.Equal("0", rig.Tls.Get(Tls12Setting.SchannelClientDisabledByDefault));
            Assert.Equal("1", rig.Tls.Get(Tls12Setting.NetFx32SystemDefault));

            var backup = File.ReadAllText(BackupPath(rig));
            Assert.Contains("\"Setting\": \"SchannelClientEnabled\"", backup);
            Assert.Contains("\"Existed\": true", backup);
            Assert.Contains("\"Value\": \"0\"", backup);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task tls12_enable_重复执行幂等_不再写入_原值记录不被覆盖()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "0";
            await rig.RunAsync("tls12", "enable");
            var backupAfterFirst = File.ReadAllText(BackupPath(rig));
            rig.Tls.Writes.Clear();

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "enable"));

            Assert.Contains("无需修改", rig.Console.Output);
            Assert.Empty(rig.Tls.Writes);
            Assert.Equal(backupAfterFirst, File.ReadAllText(BackupPath(rig)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task tls12_enable_只补齐缺的开关_已到位的不动()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            foreach (var s in Enum.GetValues(typeof(Tls12Setting)).Cast<Tls12Setting>())
                rig.Tls.Values[s] = IsDisabledByDefault(s) ? "0" : "1";
            rig.Tls.Values.Remove(Tls12Setting.NetFx32StrongCrypto);

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "enable"));

            Assert.Contains("[OK] 已开启 TLS 1.2（修改 1 项注册表值）", rig.Console.Output);
            Assert.Equal("1", rig.Tls.Get(Tls12Setting.NetFx32StrongCrypto));
            Assert.Single(rig.Tls.Writes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task tls12_enable_写入被拒_返回1并说明完成到第几项()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            rig.Tls.AllowWrites = 3;

            Assert.Equal(ExitCodes.Failure, await rig.RunAsync("tls12", "enable"));

            var o = rig.Console.Output;
            Assert.Contains("[失败] 写入注册表失败（已完成 3/8 项）: 不允许所请求的注册表访问权。", o);
            Assert.Contains("已写入的部分可用 hotha tls12 disable 撤销", o);
            Assert.Equal("1", rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
            Assert.Null(rig.Tls.Get(Tls12Setting.NetFx32SystemDefault));

            // 已写入的 3 项仍在撤销记录里，disable 能收回
            rig.Tls.AllowWrites = int.MaxValue;
            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "disable"));
            Assert.Null(rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool IsDisabledByDefault(Tls12Setting s) =>
        s is Tls12Setting.SchannelClientDisabledByDefault or Tls12Setting.SchannelServerDisabledByDefault;

    [Fact]
    public async Task tls12_disable_按记录恢复enable之前的值_并清掉记录()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "0";
            rig.Tls.Values[Tls12Setting.SchannelClientDisabledByDefault] = "1";
            rig.Tls.Values[Tls12Setting.NetFx64StrongCrypto] = "0";
            await rig.RunAsync("tls12", "enable");
            Assert.Equal(3, CliTest.Count(File.ReadAllText(BackupPath(rig)), "\"Existed\": true"));

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "disable"));

            Assert.Contains("[OK] 已撤销 TLS 1.2 开启（恢复 8 项为 enable 前的原值）", rig.Console.Output);
            Assert.Equal("0", rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
            Assert.Equal("1", rig.Tls.Get(Tls12Setting.SchannelClientDisabledByDefault));
            Assert.Equal("0", rig.Tls.Get(Tls12Setting.NetFx64StrongCrypto));
            Assert.Null(rig.Tls.Get(Tls12Setting.SchannelServerEnabled));
            Assert.Null(rig.Tls.Get(Tls12Setting.NetFx32SystemDefault));
            Assert.False(File.Exists(BackupPath(rig)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task tls12_disable_没有记录时只删除本命令写入的开启值_别人的设置不动()
    {
        var rig = new CliRig();
        rig.Local.Admin = true;
        rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "1";
        rig.Tls.Values[Tls12Setting.SchannelClientDisabledByDefault] = "0";
        rig.Tls.Values[Tls12Setting.SchannelServerEnabled] = "0";

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "disable"));

        Assert.Null(rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
        Assert.Null(rig.Tls.Get(Tls12Setting.SchannelClientDisabledByDefault));
        Assert.Equal("0", rig.Tls.Get(Tls12Setting.SchannelServerEnabled));
        Assert.Contains("[OK] 已撤销 TLS 1.2 开启（恢复 2 项为系统默认（未找到改动前记录））", rig.Console.Output);
    }

    [Fact]
    public async Task tls12_disable_开启后被别处改过的开关_保持不动并说明()
    {
        var dir = NewDir();
        try
        {
            var rig = new CliRig();
            rig.Local.Admin = true;
            rig.Cluster.ConfigDir = dir;
            rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "0";
            await rig.RunAsync("tls12", "enable");
            // enable 之后有别的程序或人工把这一项改成了第三个值
            rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "5";

            Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "disable"));

            Assert.Equal("5", rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
            Assert.Contains("恢复 7 项为 enable 前的原值；1 项因已被其他程序或人工改动而保持不动", rig.Console.Output);
            Assert.False(File.Exists(BackupPath(rig)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task tls12_disable_没有可撤销的开关_返回0()
    {
        var rig = new CliRig();
        rig.Local.Admin = true;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("tls12", "disable"));
        Assert.Contains("无需撤销", rig.Console.Output);
        Assert.Empty(rig.Tls.Writes);
    }

    [Fact]
    public async Task tls12_disable_非管理员_返回1_不写任何值()
    {
        var rig = new CliRig();
        rig.Tls.Values[Tls12Setting.SchannelClientEnabled] = "1";

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("tls12", "disable"));
        Assert.Contains("需要管理员权限", rig.Console.Output);
        Assert.Equal("1", rig.Tls.Get(Tls12Setting.SchannelClientEnabled));
        Assert.Empty(rig.Tls.Writes);
    }

    [Theory]
    [InlineData("tls12", "foo", "")]
    [InlineData("tls12", "enable", "x")]
    [InlineData("tls12", "--enable", "")]
    public async Task tls12_子命令或参数不合法_返回2_不写任何值(string a, string b, string c)
    {
        var rig = new CliRig();
        rig.Local.Admin = true;
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c)));
        Assert.Contains("用法: hotha tls12 [status | enable | disable]", rig.Console.Output);
        Assert.Empty(rig.Tls.Writes);
    }

    // ---------------- selftest / diag ----------------

    [Fact]
    public async Task selftest_打印本机信息与服务状态_返回0()
    {
        var rig = new CliRig();
        rig.Services.Service.State = SvcState.Running;
        rig.Cluster.Local = new ClusterConfig { Name = "cli-test", Vip = new VipConfig { Ip = "192.168.1.100" } };

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("selftest"));

        var o = rig.Console.Output;
        Assert.Contains("机器名: CLI-TEST", o);
        Assert.Contains("管理员: 否（管理 VIP/服务需要）", o);
        Assert.Contains("  以太网: 192.168.1.10/24", o);
        Assert.Contains("集群配置: cli-test", o);
        Assert.Contains("HotHA 服务: Running", o);
    }

    [Fact]
    public async Task selftest_服务未安装_未配置_如实显示()
    {
        var rig = new CliRig();
        rig.Local.Admin = true;
        rig.Services.Service.State = SvcState.NotInstalled;

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("selftest"));

        var o = rig.Console.Output;
        Assert.Contains("管理员: 是", o);
        Assert.Contains("集群配置: 未配置", o);
        Assert.Contains("HotHA 服务: 未安装", o);
    }

    [Fact]
    public async Task diag_成功_打印诊断包路径_返回0()
    {
        var rig = new CliRig();
        string? reason = null;
        rig.Local.OnCollect = r =>
        {
            reason = r;
            return @"C:\ProgramData\HotHA\diagnostics\HotHA-diag-20261126-120000.zip";
        };

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("diag"));

        Assert.Contains("诊断包已生成: C:\\ProgramData\\HotHA\\diagnostics\\HotHA-diag-20261126-120000.zip", rig.Console.Output);
        Assert.Equal("hotha diag 命令行触发", reason);
    }

    [Fact]
    public async Task diag_收集失败_返回1()
    {
        var rig = new CliRig();
        rig.Local.OnCollect = _ => throw new InvalidOperationException("拒绝访问");

        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("diag"));
        Assert.Contains("诊断包生成失败: 拒绝访问", rig.Console.Output);
    }

    // ---------------- vip ----------------

    [Theory]
    [InlineData("add", true, 1, "VIP 10.0.0.9 已添加（IsHeld=True）")]
    [InlineData("del", false, 0, "VIP 10.0.0.9 已移除（IsHeld=False）")]
    public async Task vip_add与del_成功_返回0(string op, bool heldAfter, int broadcasts, string line)
    {
        var rig = new CliRig();

        Assert.Equal(ExitCodes.Success, await rig.RunAsync("vip", op, "10.0.0.9/24"));

        Assert.Equal(("10.0.0.9", 24), Assert.Single(rig.Vip.Created));
        Assert.Equal(heldAfter, rig.Vip.Held);
        Assert.Equal(broadcasts, rig.Vip.Broadcasts);
        Assert.Contains(line, rig.Console.Output);
    }

    [Fact]
    public async Task vip_省略前缀长度_按24()
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Success, await rig.RunAsync("VIP", "ADD", "10.0.0.9"));
        Assert.Equal(("10.0.0.9", 24), Assert.Single(rig.Vip.Created));
    }

    [Fact]
    public async Task vip_绑定或解绑失败_返回1并带出原因()
    {
        var rig = new CliRig();
        rig.Vip.BindError = "找不到与 10.0.0.9 同网段的可用网卡";
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("vip", "add", "10.0.0.9/24"));
        Assert.Contains("失败: 找不到与 10.0.0.9 同网段的可用网卡", rig.Console.Output);
        Assert.Equal(0, rig.Vip.Broadcasts);

        rig.Vip.UnbindError = "拒绝访问";
        Assert.Equal(ExitCodes.Failure, await rig.RunAsync("vip", "del", "10.0.0.9/24"));
        Assert.Contains("失败: 拒绝访问", rig.Console.Output);
    }

    [Theory]
    [InlineData("vip", "", "", "")]
    [InlineData("vip", "delte", "1.2.3.4/24", "")]
    [InlineData("vip", "add", "", "")]
    [InlineData("vip", "add", "abc", "")]
    [InlineData("vip", "add", "192.168.1", "")]
    [InlineData("vip", "add", "1.2.3.4/33", "")]
    [InlineData("vip", "add", "1.2.3.4/0", "")]
    [InlineData("vip", "add", "1.2.3.4/abc", "")]
    [InlineData("vip", "add", "1.2.3.4/24/5", "")]
    [InlineData("vip", "add", "::1", "")]
    [InlineData("vip", "add", "1.2.3.4/24", "extra")]
    [InlineData("vip", "add", "--yes", "")]
    public async Task vip_只接受add与del_IP须为IPv4点分四段_前缀1到32_否则返回2且不碰网卡(string a, string b, string c, string d)
    {
        var rig = new CliRig();
        Assert.Equal(ExitCodes.Usage, await rig.RunAsync(CliTest.Args(a, b, c, d)));
        Assert.Contains("用法: hotha vip add|del 192.168.1.3/24", rig.Console.Output);
        Assert.Empty(rig.Vip.Created);
    }

}
