using Ha.Core.Support;
using Ha.Sync.Files;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 密闭化自证（TST-01）：测试进程内按 HOTHA_CONFIG_DIR 解析的落盘口不得指向宿主机真实的 %ProgramData%\HotHA。
/// 挂 EnvSensitive：该集合内的类会临时改写 HOTHA_CONFIG_DIR，串行才能断言「进程默认目录」本身。
/// 断言只做正向核对（探针落进隔离目录），本类不去读真实目录——「真实目录零变化」由外部快照比对证明
/// （跑全量前后对 %ProgramData%\HotHA 做文件清单/大小/修改时间比对）。
/// </summary>
[Collection("EnvSensitive")]
public sealed class TestEnvIsolationTests
{
    private static string RealConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

    [Fact]
    public void 进程默认配置目录_不是真实ProgramData_且位于临时目录()
    {
        var dir = Environment.GetEnvironmentVariable(TestEnv.ConfigDirVariable);
        Assert.False(string.IsNullOrWhiteSpace(dir), "HOTHA_CONFIG_DIR 未设置：被测代码将落回真实的 %ProgramData%\\HotHA");
        var full = Path.GetFullPath(dir!);
        Assert.NotEqual(Path.GetFullPath(RealConfigDir), full);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(full), "隔离目录应已存在");
        // 集合内串行：前一个类必须把环境变量恢复成进程默认目录，而不是留下自己的临时目录或置 null
        Assert.Equal(TestEnv.ProcessConfigDir, dir);
    }

    [Fact]
    public void 产品落盘口_节点状态_指纹_校验日志_配置路径_全部落在隔离目录()
    {
        var dir = Environment.GetEnvironmentVariable(TestEnv.ConfigDirVariable);
        Assert.False(string.IsNullOrWhiteSpace(dir), "HOTHA_CONFIG_DIR 未设置");
        var probe = "tst01-probe-" + Guid.NewGuid().ToString("N");

        // 三个以「配置目录」为缺省根的持久化口 + 配置文件缺省路径，全部走被测代码自己的目录解析
        NodeStateStore.SetInitialSyncDone(probe, true);
        new FingerprintStore(probe, Path.Combine(Path.GetTempPath(), probe)).Set("a.txt", 1, DateTime.UtcNow);
        VerifyLog.Append(null, probe, "[Verify] 密闭化自证");

        Assert.StartsWith(dir!, ConfigStore.DefaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(probe, File.ReadAllText(Path.Combine(dir!, "node-state.json")));
        Assert.True(File.Exists(Path.Combine(dir!, "filesync", probe + ".fp.json")), $"指纹文件未落在隔离目录: {dir}");
        Assert.True(File.Exists(Path.Combine(dir!, "logs", "verify-" + probe + ".log")), $"校验日志未落在隔离目录: {dir}");
    }
}
