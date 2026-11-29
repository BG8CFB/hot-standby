using System.Collections.Concurrent;
using System.Diagnostics;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 配置落盘健壮性与损坏识别（AGT-07 / AGT-08 / AGT-23）：写入中断后从临时文件回退、目标损坏先备份再写、
/// 多写入方互不踩踏、迁移判据与注释一致。读写 HOTHA_CONFIG_DIR（默认路径的日志旁路），挂 EnvSensitive。
/// </summary>
[Collection("EnvSensitive")]
public class ConfigStorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-cfgstore-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;

    public ConfigStorageTests()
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

    private string CfgPath => Path.Combine(_dir, "cluster.json");

    // 回退读取的完整性门槛（R3C-01）要求恢复内容过统一校验：字段齐全（VIP、本机回环地址）
    private const string GoodJson =
        """{ "Name": "recovered", "Self": { "Name": "A", "LocalAddress": "127.0.0.1" }, "Vip": { "Ip": "192.0.2.1", "PrefixLength": 24 }, "SyncJobs": [] }""";

    [Theory]
    [InlineData(".tmp")]                       // 旧命名：cluster.json.tmp
    [InlineData(".1234.abcdef01.tmp")]         // 带进程号与随机后缀的命名
    [InlineData(".98765.00000000.tmp")]
    public void TryLoad_主文件缺失但临时文件完整_回退读取(string tempSuffix)
    {
        File.WriteAllText(CfgPath + tempSuffix, GoodJson);
        try
        {
            var cfg = ConfigStore.TryLoad(CfgPath);
            Assert.NotNull(cfg);
            Assert.Equal("recovered", cfg!.Name);
        }
        finally { File.Delete(CfgPath + tempSuffix); }
    }

    [Theory]
    [InlineData(".tmp")]
    [InlineData(".1234.abcdef01.tmp")]
    public void TryLoad_临时文件不完整_不回退(string tempSuffix)
    {
        File.WriteAllText(CfgPath + tempSuffix, GoodJson[..(GoodJson.Length / 2)]); // 写了一半
        try
        {
            Assert.Null(ConfigStore.TryLoad(CfgPath));
        }
        finally { File.Delete(CfgPath + tempSuffix); }
    }

    [Fact]
    public void TryLoad_主文件在位_临时文件不参与读取()
    {
        File.WriteAllText(CfgPath, GoodJson.Replace("recovered", "primary"));
        File.WriteAllText(CfgPath + ".1234.abcdef01.tmp", GoodJson.Replace("recovered", "stale"));
        Assert.Equal("primary", ConfigStore.TryLoad(CfgPath)!.Name);
    }

    [Fact]
    public void Save_目标文件损坏_先改名备份再写()
    {
        const string corrupt = """{ "Name": "broken", }""";
        File.WriteAllText(CfgPath, corrupt);

        ConfigStore.Save(new ClusterConfig { Name = "fresh" }, CfgPath);

        Assert.Equal("fresh", ConfigStore.TryLoad(CfgPath)!.Name);
        var backups = Directory.GetFiles(_dir, "cluster.json.corrupt-*");
        var backup = Assert.Single(backups);
        Assert.Equal(corrupt, File.ReadAllText(backup)); // 原配置（含任务与密码）可手工修复后恢复
    }

    [Fact]
    public void Save_目标文件完好_不产生corrupt备份()
    {
        ConfigStore.Save(new ClusterConfig { Name = "v1" }, CfgPath);
        ConfigStore.Save(new ClusterConfig { Name = "v2" }, CfgPath);
        Assert.Empty(Directory.GetFiles(_dir, "cluster.json.corrupt-*"));
        Assert.Equal("v2", ConfigStore.TryLoad(CfgPath)!.Name);
    }

    [Fact]
    public void Save_多线程并发_互不踩踏_终值完整()
    {
        const int threads = 6;
        const int rounds = 25;
        var errors = new ConcurrentBag<Exception>();
        var gate = new ManualResetEventSlim(false);
        var workers = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            for (var i = 0; i < rounds; i++)
            {
                try { ConfigStore.Save(new ClusterConfig { Name = $"n-{Environment.CurrentManagedThreadId}-{i}" }, CfgPath); }
                catch (Exception ex) { errors.Add(ex); }
            }
        })).ToArray();
        gate.Set();
        Task.WaitAll(workers);

        Assert.Empty(errors); // 共用同一 .tmp 文件名时后写者抛共享冲突
        var final = ConfigStore.TryLoad(CfgPath);
        Assert.NotNull(final);
        Assert.Matches("^n-\\d+-\\d+$", final!.Name); // 是某一次保存的完整内容，而非两次写入的拼接
        Assert.Empty(Directory.GetFiles(_dir, "cluster.json*.tmp")); // 成功替换后不留临时文件
    }

    [Fact]
    public void TryLoad_无Version字段_按v0形态迁移()
    {
        // 最早形态：无 Version 字段、PreventAutoFallback=false（旧布尔位=允许自动回切）→ Failback.Policy 须归一为 Auto
        File.WriteAllText(CfgPath,
            """
            { "Name": "v0", "PreventAutoFallback": false, "Vip": { "Ip": "10.0.0.100", "PreventAutoFallback": false } }
            """);
        var cfg = ConfigStore.TryLoad(CfgPath);
        Assert.NotNull(cfg);
        Assert.Equal(1, cfg!.Version);
        Assert.Equal("Auto", cfg.Failback.Policy);
    }

    [Fact]
    public void Load_损坏_报错含文件路径与解析位置_不抛()
    {
        File.WriteAllText(CfgPath, """{ "Name": "x", }""");

        var result = ConfigStore.Load(CfgPath);

        Assert.Null(result.Config);
        Assert.True(result.FileExists);
        Assert.True(result.Corrupt);
        Assert.NotNull(result.Error);
        Assert.Contains(CfgPath, result.Error);
        Assert.Contains("损坏", result.Error);
        // STJ 的解析错误自带位置信息（措辞随系统语言本地化）：至少含有行号或字节偏移数字
        Assert.Matches(@"(Line|行|Position|位置)\s*\d*", result.Error);
        Assert.Null(ConfigStore.TryLoad(CfgPath));
    }

    [Fact]
    public void Load_文件不存在_无错误_与损坏可区分()
    {
        var result = ConfigStore.Load(CfgPath);
        Assert.Null(result.Config);
        Assert.False(result.FileExists);
        Assert.Null(result.Error);
        Assert.False(result.Corrupt);
    }

    [Fact]
    public void Load_回退读取_带告警说明来源()
    {
        File.WriteAllText(CfgPath + ".1234.abcdef01.tmp", GoodJson);
        var result = ConfigStore.Load(CfgPath);
        Assert.Equal("recovered", result.Config!.Name);
        Assert.True(result.RecoveredFromTemp);
        Assert.False(result.FileExists);
        Assert.Null(result.Error);
        Assert.Contains("cluster.json.1234.abcdef01.tmp", result.Warning);
    }

    [Fact]
    public void Load_最新的临时文件不完整_取次新的完整临时文件()
    {
        File.WriteAllText(CfgPath + ".1111.aaaaaaaa.tmp", GoodJson.Replace("recovered", "older-complete"));
        File.WriteAllText(CfgPath + ".2222.bbbbbbbb.tmp", GoodJson[..30]); // 更新的那份写了一半
        File.SetLastWriteTimeUtc(CfgPath + ".1111.aaaaaaaa.tmp", DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(CfgPath + ".2222.bbbbbbbb.tmp", DateTime.UtcNow);
        Assert.Equal("older-complete", ConfigStore.Load(CfgPath).Config!.Name);
    }

    [Fact]
    public void Load_文件被独占_报IO错误而不是当成不存在()
    {
        File.WriteAllText(CfgPath, GoodJson);
        string? error;
        using (new FileStream(CfgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            error = ConfigStore.Load(CfgPath).Error;
        }
        Assert.NotNull(error);
        Assert.Contains("读取配置失败", error);
    }

    [Fact]
    public void TryLoad_默认路径损坏_向服务日志留痕_同状态只记一次_状态变化再记()
    {
        File.WriteAllText(CfgPath, """{ "Name": "broken", }""");

        ConfigStore.TryLoad();
        ConfigStore.TryLoad();
        ConfigStore.TryLoad();

        var logPath = Path.Combine(_dir, "logs", $"hotha-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(logPath));
        var lines = File.ReadAllLines(logPath).Where(l => l.Contains("损坏")).ToList();
        Assert.Single(lines);
        Assert.Contains("[ERROR]", lines[0]);
        Assert.Contains(CfgPath, lines[0]);

        // 修好后再坏（与上次同样的损坏）：状态变化过，再记一条
        File.WriteAllText(CfgPath, GoodJson);
        Assert.NotNull(ConfigStore.TryLoad());
        File.WriteAllText(CfgPath, """{ "Name": "broken", }""");
        Assert.Null(ConfigStore.TryLoad());
        Assert.Equal(2, File.ReadAllLines(logPath).Count(l => l.Contains("损坏")));
    }

    [Fact]
    public void TryLoad_非默认路径的损坏文件_不写服务日志()
    {
        var importFile = Path.Combine(_dir, "someone-else-cluster.json");
        File.WriteAllText(importFile, """{ "Name": "x", }""");
        Assert.Null(ConfigStore.TryLoad(importFile));
        Assert.False(Directory.Exists(Path.Combine(_dir, "logs")));
    }

    [Fact]
    public void TryLoad_显式null子对象_读取侧归一为空对象()
    {
        // rawop / pair import / 对端推送 / 手改都可能落出显式 null：引擎对 null 的 Failback/AppMonitor/
        // SyncJobs/ExtraLinks 会每循环 NRE；对 null 的 TransferAddresses 启动即 ArgumentNullException
        File.WriteAllText(CfgPath,
            """
            {
              "Name": "nulls",
              "TransferAddresses": null, "Failback": null, "AppMonitor": null, "GuardedServices": null,
              "SyncJobs": null, "EventHooks": null, "Self": null, "Peer": null,
              "Heartbeat": { "ExtraLinks": null, "WitnessAddresses": null, "WitnessProbeMode": null },
              "Vip": { "Ip": "10.0.0.100" }
            }
            """);

        var cfg = ConfigStore.TryLoad(CfgPath);

        Assert.NotNull(cfg);
        Assert.NotNull(cfg!.TransferAddresses); Assert.Empty(cfg.TransferAddresses);
        Assert.NotNull(cfg.Failback); Assert.Equal("Manual", cfg.Failback.Policy);
        Assert.NotNull(cfg.AppMonitor);
        Assert.NotNull(cfg.GuardedServices); Assert.Empty(cfg.GuardedServices);
        Assert.NotNull(cfg.SyncJobs); Assert.Empty(cfg.SyncJobs);
        Assert.NotNull(cfg.EventHooks); Assert.Empty(cfg.EventHooks);
        Assert.NotNull(cfg.Self); Assert.NotEmpty(cfg.Self.Name);
        Assert.NotNull(cfg.Peer);
        Assert.NotNull(cfg.Heartbeat.ExtraLinks); Assert.Empty(cfg.Heartbeat.ExtraLinks);
        Assert.NotNull(cfg.Heartbeat.WitnessAddresses);
        Assert.Equal("Icmp", cfg.Heartbeat.WitnessProbeMode);
        Assert.NotNull(cfg.Vip);
    }

    [Fact]
    public void TryLoad_列表里的null元素剔除_Settings为null补空字典()
    {
        File.WriteAllText(CfgPath,
            """
            {
              "Name": "null-items",
              "SyncJobs": [ null, { "Id": "j1", "Name": "n1", "Settings": null }, { "Id": "j2", "Name": "n2" } ],
              "Heartbeat": { "ExtraLinks": [ null, { "PeerAddress": "10.0.0.2" } ] },
              "EventHooks": [ null, { "Trigger": "Takeover", "Command": "cmd /c echo x" } ]
            }
            """);

        var cfg = ConfigStore.TryLoad(CfgPath);

        Assert.NotNull(cfg);
        Assert.Equal(new[] { "j1", "j2" }, cfg!.SyncJobs.Select(j => j.Id));
        Assert.NotNull(cfg.SyncJobs[0].Settings);
        Assert.Single(cfg.Heartbeat.ExtraLinks);
        Assert.Single(cfg.EventHooks);
    }

    [Fact]
    public void SaveSecretFile_落盘内容可被重新读取_与Save同一序列化口径()
    {
        var path = Path.Combine(_dir, "export", "cluster-peer.json");
        var cfg = new ClusterConfig { Name = "exp", SyncJobs = { new SyncJobDefinition { Id = "j", Name = "任务一" } } };

        ConfigStore.SaveSecretFile(cfg, path);

        var text = File.ReadAllText(path);
        Assert.Contains("\"Name\": \"exp\"", text); // 缩进、非 ASCII 不转义：与 Save 一致
        Assert.Contains("任务一", text);
        Assert.Equal(ClusterConfig.CurrentVersion, ConfigStore.TryLoad(path)!.Version);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void NodeState_主文件缺失_从完整临时文件回退()
    {
        File.WriteAllText(Path.Combine(_dir, "node-state.json") + ".4321.feedbeef.tmp",
            """{ "Version": 1, "Jobs": { "j1": { "JobId": "j1", "InitialSyncDone": true, "LastRole": "Primary" } }, "LastRole": "Standby", "LastEpoch": 7 }""");
        Assert.True(NodeStateStore.GetInitialSyncDone("j1")); // 不因一次写入中断重做全量种子
        Assert.Equal(7, NodeStateStore.Load().LastEpoch);
    }

    [Fact]
    public void NodeState_Save并发_互不踩踏()
    {
        var errors = new ConcurrentBag<Exception>();
        Task.WaitAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                try { NodeStateStore.SetInitialSyncDone($"job-{Environment.CurrentManagedThreadId}-{i}", true, "Primary"); }
                catch (Exception ex) { errors.Add(ex); }
            }
        })).ToArray());

        Assert.Empty(errors);
        Assert.Equal(120, NodeStateStore.Load().Jobs.Count);
        Assert.Empty(Directory.GetFiles(_dir, "node-state.json*.tmp"));
    }

    [Fact]
    public void NodeState_Token生成_落盘成功与再次读取可区分()
    {
        var (token, created, persisted) = NodeStateStore.ResolveToken();
        Assert.True(created);
        Assert.True(persisted);
        Assert.Equal(token, File.ReadAllText(Path.Combine(_dir, "token.txt")));

        var again = NodeStateStore.ResolveToken();
        Assert.Equal(token, again.Token);
        Assert.False(again.Created);
        Assert.True(again.Persisted);
    }

    [Fact]
    public void NodeState_Token生成_磁盘不可写_报未落盘且进程内稳定()
    {
        // 让配置目录无法创建：其父路径是一个文件
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "not a directory");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", Path.Combine(blocker, "HotHA"));
        try
        {
            var first = NodeStateStore.ResolveToken();
            var second = NodeStateStore.ResolveToken();

            Assert.True(first.Created);
            Assert.False(first.Persisted);          // 没有落盘：调用方不得照写「已持久化」
            Assert.Equal(64, first.Token.Length);
            Assert.Equal(first.Token, second.Token); // 进程内各组件拿到同一个临时 Token
            Assert.False(second.Persisted);
        }
        finally { Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _dir); }
    }

    [Fact]
    public void NodeState_Token主文件缺失_从完整临时文件回退并补齐正式文件()
    {
        const string tokenText = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        File.WriteAllText(Path.Combine(_dir, "token.txt") + ".8.abcd1234.tmp", tokenText);

        var resolved = NodeStateStore.ResolveToken();

        Assert.Equal(tokenText, resolved.Token);
        Assert.False(resolved.Created);
        Assert.True(resolved.Persisted);
        Assert.Equal(tokenText, File.ReadAllText(Path.Combine(_dir, "token.txt")));
    }

    [Fact]
    public void 节点状态与Token_文件权限收紧仅对特权进程生效()
    {
        NodeStateStore.SetInitialSyncDone("job", true, "Primary");
        NodeStateStore.GetOrCreateToken();
        foreach (var name in new[] { "node-state.json", "token.txt" })
        {
            var path = Path.Combine(_dir, name);
            Assert.True(File.Exists(path));
            var protectedDacl = new FileInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access)
                .AreAccessRulesProtected;
            Assert.Equal(SecureDirectory.IsPrivilegedProcess, protectedDacl);
        }
    }

    [Fact]
    public void 写锁_跨进程互斥()
    {
        // 用另一个进程（PowerShell）尝试取同名互斥：本进程持有时对方必须拿不到，释放后才拿得到
        var name = @"Global\HotHA.Test.Lock." + Guid.NewGuid().ToString("N");
        var script = Path.Combine(_dir, "lockprobe.ps1");
        File.WriteAllText(script,
            "param([string]$Name)\r\n$m = New-Object System.Threading.Mutex($false, $Name)\r\n"
            + "if ($m.WaitOne(0)) { $m.ReleaseMutex(); exit 0 } else { exit 5 }\r\n");

        int Probe()
        {
            using var child = Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" \"{name}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            child.StandardOutput.ReadToEnd();
            Assert.True(child.WaitForExit(60000), "探测子进程未在 60s 内退出");
            return child.ExitCode;
        }

        using (AtomicFile.AcquireWriteLock(name))
            Assert.Equal(5, Probe()); // 对方拿不到
        Assert.Equal(0, Probe());     // 释放后对方拿得到
    }

    [Fact]
    public void 写锁_同线程可重入_释放后可再次取锁写入()
    {
        using (AtomicFile.AcquireWriteLock())
        using (AtomicFile.AcquireWriteLock())
        {
            ConfigStore.Save(new ClusterConfig { Name = "nested" }, CfgPath); // Save 在锁内再取同一把锁
        }
        Assert.Equal("nested", ConfigStore.TryLoad(CfgPath)!.Name);
    }

    [Fact]
    public void TryLoad_有Version字段_显式策略不被v0迁移覆盖()
    {
        File.WriteAllText(CfgPath,
            """
            { "Version": 1, "Name": "v1", "Vip": { "Ip": "10.0.0.100", "PreventAutoFallback": false }, "Failback": { "Policy": "Manual" } }
            """);
        var cfg = ConfigStore.TryLoad(CfgPath);
        Assert.NotNull(cfg);
        Assert.Equal("Manual", cfg!.Failback.Policy); // 新口径以 Policy 为准
    }
}
