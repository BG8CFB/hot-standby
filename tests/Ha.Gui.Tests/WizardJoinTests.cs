using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;

using static Ha.Gui.Tests.WizardThread;

namespace Ha.Gui.Tests;

/// <summary>
/// 配置集群向导（加入支）：连接主节点的三种结果、导入配置文件、确认并加入的执行与结果。
/// </summary>
public class WizardJoinTests
{
    private const string PrimaryIp = "192.168.1.204";
    private const string PeerToken = "peer-token-0123456789abcdef0123456789abcdef";

    /// <summary>主节点下发给加入方的配置：主节点视角的镜像 + 集群密钥。</summary>
    private static ClusterConfig Grant(bool token = true)
    {
        var cfg = Samples.Config();
        cfg.Vip.AdapterName = "以太网";
        var grant = PeerConfigExporter.BuildPeer(cfg);
        grant.PairingToken = token ? PeerToken : null;
        return grant;
    }

    private static async Task<JoinConnectStep> WalkToConnectAsync(WizardScenario sc)
    {
        var role = sc.Window.Page<RoleStep>();
        StaContext.Invoke(() => WizardTree.Get<RadioButton>(role, "CardJoin").IsChecked = true);
        Assert.Equal(new[] { "角色", "环境检查", "连接主节点", "确认并加入" }, sc.Window.RailTitles);
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.WaitPreflightAsync();
        Assert.True(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.JoinConnect, sc.Step);
        await sc.Window.EnterCurrentAsync();
        var page = sc.Window.Page<JoinConnectStep>();
        WizardTree.Get<TextBox>(page, "TbJoinAddress").Text = "192.168.1.205";
        WizardTree.Get<TextBox>(page, "TbJoinCode").Text = "KB7Q2M9D";
        page.ValidateAll(); // 填字时排下的「停顿后自动连接」到此取消，后面的连接由测试显式发起
        return page;
    }

    [Fact]
    public Task 加入支四步_连接主节点页就位_创建支的页面不出现() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        var page = await WalkToConnectAsync(sc);
        Assert.Same(page, WizardTree.CurrentPage(sc.Window));
        Assert.Contains("连接主节点并获取配置", WizardTree.Texts(page));
        Assert.Contains("导入配置文件…", WizardTree.Texts(page));
        Assert.DoesNotContain("虚拟 IP", sc.Window.RailTitles);
        Assert.Equal("下一步", sc.Window.PrimaryText);
        Assert.InRange(Tree.PrimarySolidButtonCount(page), 0, 1);
        Assert.True(Tree.Of<ScrollViewer>(page).All(s => s.ScrollableWidth == 0));
        });

    [Fact]
    public Task 连接成功后显示将加入的集群_下一步进入确认页() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        var result = WizardTree.Get<InlineResult>(page, "ConnectResult");
        Assert.Equal("已连接到主节点。将加入集群 ha-cluster，本机为备节点，会继承 3 个同步任务。", result.Text);
        Assert.Equal(("192.168.1.205", 5391, "KB7Q2M9D"), Assert.Single(sc.JoinCalls));
        Assert.NotNull(sc.Window.State.JoinGrant);

        Assert.True(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.JoinConfirm, sc.Step);
        await sc.Window.EnterCurrentAsync();
        var confirm = sc.Window.Page<JoinConfirmStep>();
        var texts = WizardTree.Texts(confirm);
        Assert.Contains("ha-cluster", texts);
        Assert.Contains("HA-A · 192.168.1.204", texts);
        Assert.Contains("192.168.1.250/24", texts);
        Assert.Contains(texts, t => t.Contains("MySQL数据同步（MySQL）→ 127.0.0.1:3306")); // 任务明细是同一个文本块里的多行
        Assert.Equal("加入集群", sc.Window.PrimaryText);
        // 默认选与主节点心跳地址同网段的已连接网卡
        Assert.Contains("192.168.1.204/24 · 以太网", WizardTree.TextOf(((ComboBoxItem)WizardTree.Get<ComboBox>(confirm, "CbHeartbeat").SelectedItem).Content));
        });

    [Fact]
    public Task 连不上主节点与主节点不接受分开说() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var page = await WalkToConnectAsync(sc);
        // 端口都连不上：不提交配对码
        sc.ProbeTcpResult = (_, _) => PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 3 秒没有连上", null));
        await page.ConnectAsync();
        Assert.Contains("无法连接到主节点。请检查地址和端口 5391", WizardTree.Get<InlineResult>(page, "ConnectResult").Text);
        Assert.Empty(sc.JoinCalls);
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.JoinConnect, sc.Step);

        // 端口连得上、主节点不接受：原因用返回的原文
        sc.ProbeTcpResult = null;
        sc.OnJoin = (_, _, _) => (false, null, "配对码无效或已过期");
        await page.ConnectAsync();
        Assert.Equal("主节点没有接受这次加入。" + Environment.NewLine + "配对码无效或已过期", WizardTree.Get<InlineResult>(page, "ConnectResult").Text);
        Assert.Null(sc.Window.State.JoinGrant);
        });

    [Fact]
    public Task 修改任一字段使上次的连接结果作废_主节点地址不能是本机地址() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create();
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        Assert.NotNull(sc.Window.State.JoinGrant);

        var code = WizardTree.Get<TextBox>(page, "TbJoinCode");
        code.Text = "KB7Q2M9E"; // 输错一位：上次的连接结果作废
        Assert.Null(sc.Window.State.JoinGrant);
        Assert.Empty(WizardTree.Get<InlineResult>(page, "ConnectResult").Text);

        // 字段都合法但还没有连接结果：点「下一步」会先连一次，连上了才走
        sc.OnJoin = (_, _, codeText) => codeText == "KB7Q2M9E" ? (true, Grant(), null) : (false, null, "配对码不正确");
        Assert.True(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardStep.JoinConfirm, sc.Step);

        sc.Window.GoTo(WizardStep.JoinConnect);
        WizardTree.Get<TextBox>(page, "TbJoinAddress").Text = PrimaryIp;
        Assert.False(page.ValidateAll());
        Assert.Equal("主节点地址不能是本机地址", WizardTree.Get<FieldHint>(page, "AddressError").Error);
        WizardTree.Get<TextBox>(page, "TbJoinPort").Text = "0";
        Assert.Equal("请输入 1 到 65535 之间的端口", WizardRules.PortError("0"));
        });

    [Fact]
    public Task 确认并加入_保存本机视角的配置并等待到主节点心跳() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.Window.EnterCurrentAsync();

        sc.ServiceRunning("Standby");
        sc.Service.Status.Value!.PeerAlive = true;
        ClusterConfig? saved = null;
        sc.SaveSucceeds((c, _) => saved = c);
        var confirm = sc.Window.Page<JoinConfirmStep>();
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardPagePhase.Done, confirm.Phase);
        Assert.Equal("已加入集群，与主节点心跳互通。", confirm.ResultText);
        Assert.NotNull(saved);
        Assert.Equal(PrimaryIp, saved!.Self.LocalAddress);        // 本机选的心跳地址
        Assert.Equal(Environment.MachineName, saved.Self.Name);   // 首次加入：用本机机器名
        Assert.False(saved.PreferPrimary);                        // 加入方是备节点
        Assert.Equal("ha-cluster", saved.Name);
        Assert.Equal(3, saved.SyncJobs.Count);                    // 任务继承自主节点
        Assert.Equal(5390, saved.Heartbeat.Port);
        Assert.Equal("以太网", saved.Vip.AdapterName);
        Assert.Null(saved.PairingToken);                          // 密钥采纳后不留在配置里
        Assert.Equal(new[] { PeerToken }, sc.AdoptedTokens);
        Assert.Equal(1, sc.Service.CountOf(Ops.ConfigSave));
        Assert.Equal(1, sc.Service.CountOf(Ops.EngineStart));
        Assert.Equal(0, sc.Service.RequestsOf(Ops.ConfigSave).Single().BaseRevision);

        await sc.Window.PrimaryAsync(); // 完成：关闭窗口
        Assert.False(sc.Window.IsVisible);
        Assert.Equal(1, sc.Service.CountOf(Ops.ConfigSave));
        });

    [Fact]
    public Task 没有等到主节点心跳时橙色提示_不算失败() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.Window.EnterCurrentAsync();
        sc.ServiceRunning("Standby");
        sc.Service.Status.Value!.PeerAlive = false;
        sc.SaveSucceeds();
        var confirm = sc.Window.Page<JoinConfirmStep>();
        confirm.PeerWaitSeconds = 1;
        Assert.False(await sc.Window.PrimaryAsync());

        Assert.Equal(WizardPagePhase.Done, confirm.Phase);
        Assert.Equal("配置已保存、集群已启动，但 1 秒内没有收到主节点心跳。", confirm.ResultText);
        Assert.Contains("UDP 5390", WizardTree.Get<ResultBanner>(confirm, "Banner").Detail);
        Assert.Equal("完成", sc.Window.PrimaryText);
        });

    [Fact]
    public Task 加入时引擎没有启动_如实报告失败() => OnUi(async () =>
    {
        using var sc = WizardScenario.Create().Show();
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.Window.EnterCurrentAsync();
        sc.Service.Status = PipeResult<ClusterStatusSnapshot>.Success(new ClusterStatusSnapshot { EngineRunning = false, EngineState = "Stopped" });
        sc.Service.OnRun = (_, _) => PipeResult<bool>.Success(true);
        sc.SaveSucceeds();
        var confirm = sc.Window.Page<JoinConfirmStep>();
        confirm.EngineWaitSeconds = 0;
        Assert.False(await sc.Window.PrimaryAsync());
        Assert.Equal(WizardPagePhase.Failed, confirm.Phase);
        Assert.Equal("加入集群失败：集群引擎没有启动。", confirm.ResultText);
        });

    [Fact]
    public void 导入配置文件_只接受主节点导出的带集群密钥的文件()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotha-gui-b-join-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var good = Path.Combine(dir, "peer.json");
            ConfigStore.SaveSecretFile(Grant(), good);
            var result = WizardJoin.ImportFile(good);
            Assert.True(result.Ok);
            Assert.Equal(PeerToken, result.Grant!.PairingToken);
            Assert.False(result.Grant.PreferPrimary);

            var noToken = Path.Combine(dir, "plain.json");
            ConfigStore.SaveSecretFile(Grant(token: false), noToken);
            Assert.Equal(JoinResultKind.Rejected, WizardJoin.ImportFile(noToken).Kind);

            var backup = Path.Combine(dir, "backup.json");
            File.WriteAllText(backup, JsonSerializer.Serialize(new ClusterConfig { Name = "x" }));
            Assert.Equal(JoinResultKind.Rejected, WizardJoin.ImportFile(backup).Kind);

            var garbage = Path.Combine(dir, "garbage.json");
            File.WriteAllText(garbage, "{ not json");
            Assert.Equal(JoinResultKind.Rejected, WizardJoin.ImportFile(garbage).Kind);
            Assert.Equal(JoinResultKind.Rejected, WizardJoin.ImportFile(Path.Combine(dir, "missing.json")).Kind);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 尽力清理 */ }
        }
    }

    [Fact]
    public void 加入配置以主节点为准_本机已有的节点本地字段保留()
    {
        var local = Samples.Config();
        local.Self.Name = "JOINER-B";
        local.Vip.AdapterName = "以太网 3";
        local.Heartbeat.ExtraLinks = new List<HeartbeatLink> { new() { LocalAddress = "10.0.0.6", PeerAddress = "10.0.0.4", Port = 5395 } };
        local.TransferAddresses = new List<string> { "10.0.0.4" };
        var adapters = new[] { "以太网", "以太网 3" };

        var merged = WizardJoin.BuildJoinConfig(Grant(), local, "172.20.0.5", adapters, "MACHINE");
        Assert.Equal("JOINER-B", merged.Self.Name);
        Assert.Equal("172.20.0.5", merged.Self.LocalAddress);
        Assert.False(merged.PreferPrimary);
        Assert.Equal("以太网 3", merged.Vip.AdapterName);
        Assert.Equal(5395, Assert.Single(merged.Heartbeat.ExtraLinks).Port);
        Assert.Equal(new[] { "10.0.0.4" }, merged.TransferAddresses);
        Assert.Equal(5390, merged.Heartbeat.Port);              // 心跳参数跟随主节点
        Assert.Equal("192.168.1.1", merged.Heartbeat.WitnessAddress);
        Assert.Equal(3, merged.SyncJobs.Count);

        // 首次加入：节点名用本机机器名；主节点那块同名网卡在本机存在时沿用它，否则交给引擎自动选
        var fresh = WizardJoin.BuildJoinConfig(Grant(), null, "192.168.1.204", adapters, "MACHINE");
        Assert.Equal("MACHINE", fresh.Self.Name);
        Assert.Equal("以太网", fresh.Vip.AdapterName);
        var noAdapter = WizardJoin.BuildJoinConfig(Grant(), null, "192.168.1.204", new[] { "别的网卡" }, "MACHINE");
        Assert.Null(noAdapter.Vip.AdapterName);

        var (adopted, warning) = WizardJoin.AdoptToken(Grant(), _ => (true, null));
        Assert.True(adopted);
        Assert.Null(warning);
        var (notAdopted, reason) = WizardJoin.AdoptToken(Grant(), _ => (false, "HOTHA_TOKEN 环境变量已显式设置"));
        Assert.False(notAdopted);
        Assert.Equal("HOTHA_TOKEN 环境变量已显式设置", reason);
        var (_, missing) = WizardJoin.AdoptToken(Grant(token: false), _ => (true, null));
        Assert.Contains("没有随配置下发集群密钥", missing);
    }

    [Fact]
    public Task 加入支各页不出现内部名词与禁用说法() => OnUi(async () =>
    {
        string[] banned = { "Primary", "Standby", "Negotiating", "cluster.json", "Token", "一次性码", "主机", "备机", "倒换", "升主", "切回", "镜像", "仲裁" };
        using var sc = WizardScenario.Create().Show(800, 560);
        var page = await WalkToConnectAsync(sc);
        sc.OnJoin = (_, _, _) => (false, null, "配对码无效或已过期（一次性、30 分钟内有效）");
        await page.ConnectAsync();
        foreach (var word in banned)
            Assert.False(WizardTree.Texts(sc.Window).Any(t => t.Contains(word)), $"加入支出现了「{word}」");
        sc.OnJoin = (_, _, _) => (true, Grant(), null);
        await page.ConnectAsync();
        Assert.True(await sc.Window.PrimaryAsync());
        await sc.Window.EnterCurrentAsync();
        var confirm = sc.Window.Page<JoinConfirmStep>();
        foreach (var word in banned)
            Assert.False(WizardTree.Texts(sc.Window).Any(t => t.Contains(word)), $"确认页出现了「{word}」");
        Assert.InRange(Tree.PrimarySolidButtonCount(confirm), 0, 1);
        Assert.True(Tree.Of<ScrollViewer>(confirm).All(s => s.ScrollableWidth == 0));
    });
}

/// <summary>把「到对端的 TCP 探测」与「签发配对码」换成测试指定的结果，其余调用原样转给内层通道。</summary>
internal sealed class ServiceOverride : IControlService
{
    private readonly IControlService _inner;
    private readonly Func<string, int, PipeResult<int>>? _probe;
    private readonly Func<PipeResult<string>>? _pairCode;

    public ServiceOverride(IControlService inner, Func<string, int, PipeResult<int>>? probe = null, Func<PipeResult<string>>? pairCode = null)
    {
        _inner = inner;
        _probe = probe;
        _pairCode = pairCode;
    }

    public Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default) => _inner.GetStatusAsync(ct);
    public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default) => _inner.GetEventsAsync(tail, ct);
    public Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default) => _inner.GetStatsAsync(ct);
    public Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default) => _inner.GetConfigAsync(ct);
    public Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default) => _inner.SaveConfigAsync(cfg, baseRevision, ct);
    public Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default) => _inner.RunAsync(op, fill, ct);
    public Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default) => _inner.ProbePortsAsync(ct);
    public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) => _inner.TestDbConnectionAsync(kind, settings, ct);
    public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default) => _inner.ScanDbInstancesAsync(ct);
    public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) => _pairCode is null ? _inner.IssuePairCodeAsync(ct) : Task.FromResult(_pairCode());
    public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) => _inner.CollectDiagnosticsAsync(ct);

    public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default) =>
        _probe is null ? _inner.ProbeTcpAsync(host, port, timeoutMs, ct) : Task.FromResult(_probe(host, port));
}
