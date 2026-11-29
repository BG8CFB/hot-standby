using Ha.Agent.Control;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 清除本机配置（config.clear）的清理范围（CORE2-04）：落盘的临时文件是为了「写入中断后恢复最后一次保存」
/// 而存在的回退来源；清除配置时若只删主文件，一份完整的临时文件会把刚清掉的配置与节点状态复活。
/// 这里按 ControlServer.config.clear 的同一规则执行清理，断言读取侧不再回退。
/// 读写 HOTHA_CONFIG_DIR，挂 EnvSensitive。
/// </summary>
[Collection("EnvSensitive")]
public sealed class ConfigClearTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hotha-cfgclear-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldDir;

    public ConfigClearTests()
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
        """{ "Name": "resurrected", "Self": { "Name": "A", "LocalAddress": "127.0.0.1" }, "Vip": { "Ip": "192.0.2.1", "PrefixLength": 24 }, "SyncJobs": [] }""";

    /// <summary>与 ControlServer.config.clear 相同的清理规则。</summary>
    private void ClearStateArtifacts()
    {
        foreach (var stem in new[] { "cluster.json", "node-state.json", "transition.json" })
        {
            foreach (var p in Directory.GetFiles(_dir, stem + "*"))
            {
                if (ControlServer.IsStateArtifact(Path.GetFileName(p), stem)) File.Delete(p);
            }
        }
    }

    [Theory]
    [InlineData(".tmp")]                     // 旧命名
    [InlineData(".1234.abcdef01.tmp")]       // 带进程号与随机后缀的现行命名
    public void 清除后_写入中断遗留的临时文件不会把配置复活(string tempSuffix)
    {
        File.WriteAllText(CfgPath + tempSuffix, GoodJson);
        Assert.Equal("resurrected", ConfigStore.TryLoad(CfgPath)!.Name); // 清除之前：回退读取确实会恢复它

        ClearStateArtifacts();

        Assert.Null(ConfigStore.TryLoad(CfgPath));
        Assert.Null(ConfigStore.Load().Config); // 读取侧不区分入口，都不能把它读回来
        Assert.False(File.Exists(CfgPath + tempSuffix));
    }

    [Fact]
    public void 清除后_损坏备份与节点状态临时文件一并清除()
    {
        File.WriteAllText(CfgPath + ".corrupt-20261126120000", GoodJson.Replace("resurrected", "corrupt-backup"));
        File.WriteAllText(CfgPath + ".bak-prev", GoodJson.Replace("resurrected", "installer-backup"));
        NodeStateStore.SetLastRole("Primary", 4242);
        File.WriteAllText(Path.Combine(_dir, "node-state.json.4321.00ff00ff.tmp"),
            """{ "LastRole": "Primary", "LastEpoch": 5, "Jobs": [] }""");

        ClearStateArtifacts();

        Assert.Equal(0, NodeStateStore.Load().LastEpoch); // 主文件与临时文件都不在了：按全新节点处理
        Assert.False(File.Exists(CfgPath + ".corrupt-20261126120000"));
        // 安装器的升级备份不是任何代码的回退来源，保留作误清除后的找回途径
        Assert.True(File.Exists(CfgPath + ".bak-prev"));
    }

    [Fact]
    public void 配置目录变量被设成空串时_所有模块都按默认目录_而不是当前目录()
    {
        // 各模块曾各写一遍解析：空串时配置按默认目录、节点状态却落到「当前目录」（服务下是 System32）
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", "");
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

        Assert.Equal(expected, ConfigStore.ConfigDirectory);
        Assert.Equal(Path.Combine(expected, "cluster.json"), ConfigStore.DefaultPath);
        Assert.Equal(expected, NodeStateStore.ConfigDirectory);   // 只比对解析结果，不读写真实的 ProgramData
        Assert.True(Path.IsPathRooted(NodeStateStore.ConfigDirectory)); // 空串不会被当成「当前目录」
    }

    /// <summary>节点状态文件写不进去（磁盘满、目录只读、路径被文件占住）时，运行期没有任何返回值——
    /// 没有这道通知，「人工重新种子 / 维护模式设了没生效」完全不可见。</summary>
    [Fact]
    public void 节点状态写不进去_发出持久化失败通知_带操作名与原因()
    {
        // 让配置根目录解析到一个创建不出来的位置：上级路径是一个普通文件
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "i am a file, not a directory");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", Path.Combine(blocker, "state"));
        var failures = new List<(string Operation, Exception Error)>();
        void OnFailure(string operation, Exception error) => failures.Add((operation, error));
        NodeStateStore.PersistenceFailure += OnFailure;
        try
        {
            NodeStateStore.SetMaintenance(DateTime.UtcNow.AddHours(1));
            NodeStateStore.RequestReseed("job-x", "人工重新种子");
            NodeStateStore.SetLastRole("Primary", 5);
        }
        finally { NodeStateStore.PersistenceFailure -= OnFailure; }

        Assert.Equal(3, failures.Count); // 每次写入失败各发一条，同步发出
        Assert.Contains(failures, f => f.Operation == "维护模式");
        Assert.Contains(failures, f => f.Operation.Contains("job-x") && f.Operation.Contains("重种子"));
        Assert.Contains(failures, f => f.Operation == "节点角色");
        Assert.All(failures, f => Assert.NotNull(f.Error));
    }

    [Theory]
    [InlineData("cluster.json", true)]
    [InlineData("cluster.json.tmp", true)]
    [InlineData("cluster.json.1234.abcdef01.tmp", true)]
    [InlineData("cluster.json.corrupt-20261126120000", true)]
    [InlineData("cluster.json.bak-prev", false)]          // 安装器升级备份
    [InlineData("cluster.json.bak-old1", false)]
    [InlineData("cluster.jsonx", false)]
    [InlineData("cluster.json-notes.txt", false)]
    public void IsStateArtifact_只认主文件_临时文件_损坏备份(string fileName, bool expected)
    {
        Assert.Equal(expected, ControlServer.IsStateArtifact(fileName, "cluster.json"));
    }
}
