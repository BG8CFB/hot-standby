using System.Collections;
using System.Reflection;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>配置镜像完整性：BuildPeer 必须复制 ClusterConfig 及其子对象的全部公共属性，只允许在
/// 显式白名单内做视角变换。反射式逐值比对——以后给模型新增字段而漏复制时本用例必红。</summary>
public class ConfigMirrorTests
{
    /// <summary>有意做视角变换（或不应随镜像扩散）的属性路径；白名单之外的任何差异都算丢字段。</summary>
    private static readonly HashSet<string> TransformedPaths = new(StringComparer.Ordinal)
    {
        "Self", "Self.Name", "Self.LocalAddress", "Self.PeerAddress", "Self.HeartbeatPort",
        "Peer", "Peer.Name", "Peer.LocalAddress", "Peer.PeerAddress", "Peer.HeartbeatPort",
        "PreferPrimary",
        "Heartbeat.ExtraLinks",                              // 列表元素地址逐条互换（下方按下标匹配）
        "TransferPort", "PeerTransferPort",
        "TransferAddresses", "TransferAddresses.Count",      // 由冗余链路本机侧地址推导（元素见下方前缀匹配）
        "PairingToken",                                      // 永不随镜像扩散（调用方按需注入）
        "ConfigPath",                                        // [JsonIgnore]，对端机路径无意义
    };

    private static bool IsTransformed(string path)
    {
        if (TransformedPaths.Contains(path)) return true;
        if (path.StartsWith("TransferAddresses[", StringComparison.Ordinal) || path == "TransferAddresses.Count")
            return true;
        // Heartbeat.ExtraLinks[i].LocalAddress / .PeerAddress：地址互换；其余（Port）与链路条数必须原值
        if (path.StartsWith("Heartbeat.ExtraLinks[", StringComparison.Ordinal))
        {
            var dot = path.LastIndexOf('.');
            return dot >= 0 && path[(dot + 1)..] is "LocalAddress" or "PeerAddress";
        }
        return false;
    }

    /// <summary>每个公共属性都赋可区分的非默认值，任何漏复制都会暴露为差异。</summary>
    internal static ClusterConfig FullSample() => new()
    {
        Version = 1,
        ConfigRevision = 37,
        PairingToken = "TOK-" + new string('x', 40),
        Name = "cluster-a",
        Self = new NodeInfo { Name = "NODE-A", LocalAddress = "10.1.1.11", PeerAddress = "10.1.1.22", HeartbeatPort = 5391 },
        Peer = new NodeInfo { Name = "NODE-B", LocalAddress = "10.1.1.22", PeerAddress = "10.1.1.11", HeartbeatPort = 5392 },
        PreferPrimary = true,
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 2500, DeadThreshold = 9, Port = 15390, PeerPort = 15391,
            WitnessAddress = "10.1.1.1", WitnessAddresses = { "10.1.1.254", "10.9.9.1" },
            ProbeTimeoutMs = 3500, StopAppsWhenIsolated = true, WitnessConfirmCount = 7, FailOnHeartbeatOnly = true,
            ExtraLinks =
            {
                new HeartbeatLink { LocalAddress = "10.2.2.11", PeerAddress = "10.2.2.22", Port = 25390 },
                new HeartbeatLink { LocalAddress = "10.3.3.11", PeerAddress = "10.3.3.22" },
            },
            WitnessProbeMode = "Tcp", WitnessTcpPort = 8443, MaxReplicaLagSec = 45,
        },
        Vip = new VipConfig
        {
            Ip = "10.1.1.100", PrefixLength = 25, AdapterName = "以太网-A", FailoverAdapterName = "网卡2-A",
            GratuitousArpCount = 9, PreventAutoFallback = false, NicErrorDelayMs = 1500,
        },
        Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 111, ResyncGateSec = 222, VerifyBeforeSwitch = false, DeviationFiles = 4 },
        AppMonitor = new AppMonitorConfig { Enabled = true, IntervalSec = 77, RestartLimit = 8, WindowSec = 900 },
        GuardedServices = { "Svc1", "Svc2" },
        TransferPort = 25391,
        DiskWarnPercent = 77,
        PeerTransferPort = 25392,
        TransferAddresses = { "10.7.7.7" },
        SyncJobs =
        {
            new SyncJobDefinition
            {
                Id = "job-1", Kind = SyncKind.MySql, Name = "db-one", Enabled = true,
                Settings = { { "host", "10.1.1.5" }, { "password", "P@ss" } }, WaitForCatchUpOnFailover = true,
            },
            new SyncJobDefinition { Id = "job-2", Kind = SyncKind.Files, Name = "files-two", Enabled = false },
        },
        EventHooks = { new EventHookConfig { Trigger = "Takeover", Command = "cmd /c echo x", TimeoutSec = 55 } },
        ConfigPath = @"C:\cfg\cluster.json",
    };

    [Fact]
    public void BuildPeer_白名单之外的全部公共属性逐值复制()
    {
        var cfg = FullSample();
        var peer = PeerConfigExporter.BuildPeer(cfg);

        var unexpected = ReflectionDiff.Compare(cfg, peer, "")
            .Where(d => !IsTransformed(d.Path))
            .Select(d => $"{d.Path}: 源={Fmt(d.Left)} 镜像={Fmt(d.Right)}")
            .ToList();
        Assert.True(unexpected.Count == 0, "镜像丢失或篡改了非视角字段：\n" + string.Join("\n", unexpected));
    }

    [Fact]
    public void BuildPeer_易漏的集群级字段与源相等()
    {
        var cfg = FullSample();
        var peer = PeerConfigExporter.BuildPeer(cfg);
        Assert.Equal(45, peer.Heartbeat.MaxReplicaLagSec);
        Assert.Equal("Tcp", peer.Heartbeat.WitnessProbeMode);
        Assert.Equal(8443, peer.Heartbeat.WitnessTcpPort);
        Assert.Equal(cfg.AppMonitor, peer.AppMonitor, AppMonitorComparer.Instance);
        Assert.Equal(77, peer.DiskWarnPercent);
        Assert.Equal(37, peer.ConfigRevision);
        Assert.Single(peer.EventHooks);
        Assert.Equal("Takeover", peer.EventHooks[0].Trigger);
        Assert.Equal("cmd /c echo x", peer.EventHooks[0].Command);
        Assert.Equal(55, peer.EventHooks[0].TimeoutSec);
    }

    [Fact]
    public void BuildPeer_视角变换语义_地址端口按既有规则互换()
    {
        var cfg = FullSample();
        var peer = PeerConfigExporter.BuildPeer(cfg);

        // Self = 本机视角的对端节点；Peer.PeerAddress 必须指向本机（引擎的发送目标）
        Assert.Equal("NODE-B", peer.Self.Name);
        Assert.Equal("10.1.1.22", peer.Self.LocalAddress);
        Assert.Equal("10.1.1.11", peer.Self.PeerAddress);
        Assert.Equal(5392, peer.Self.HeartbeatPort);
        Assert.Equal("NODE-A", peer.Peer.Name);
        Assert.Equal("10.1.1.11", peer.Peer.LocalAddress);
        Assert.Equal("10.1.1.11", peer.Peer.PeerAddress);
        Assert.False(peer.PreferPrimary);

        // 附加心跳链路：监听地址与对端地址互换，端口原值
        Assert.Equal(2, peer.Heartbeat.ExtraLinks.Count);
        Assert.Equal("10.2.2.22", peer.Heartbeat.ExtraLinks[0].LocalAddress);
        Assert.Equal("10.2.2.11", peer.Heartbeat.ExtraLinks[0].PeerAddress);
        Assert.Equal(25390, peer.Heartbeat.ExtraLinks[0].Port);
        Assert.Equal("10.3.3.22", peer.Heartbeat.ExtraLinks[1].LocalAddress);
        Assert.Equal("10.3.3.11", peer.Heartbeat.ExtraLinks[1].PeerAddress);
        Assert.Null(peer.Heartbeat.ExtraLinks[1].Port);

        // 传输端口互换：对端监听口 = 本机配的对端口；对端视角的「对端口」= 本机监听口
        Assert.Equal(25392, peer.TransferPort);
        Assert.Equal(25391, peer.PeerTransferPort);

        // 附加传输地址保持「由冗余链路本机侧地址推导」的语义（服务器属性里手填的值不参与镜像）
        Assert.Equal(new[] { "10.2.2.11", "10.3.3.11" }, peer.TransferAddresses);

        // Token 与本机路径不随镜像扩散
        Assert.Null(peer.PairingToken);
        Assert.Equal("", peer.ConfigPath);
    }

    [Fact]
    public void BuildPeer_同端口部署_PeerTransferPort保持为空()
    {
        var peer = PeerConfigExporter.BuildPeer(new ClusterConfig { TransferPort = 5391, PeerTransferPort = null });
        Assert.Equal(5391, peer.TransferPort);
        Assert.Null(peer.PeerTransferPort);
    }

    [Fact]
    public void BuildPeer_深拷贝_不与源共享任何子对象引用()
    {
        var cfg = FullSample();
        var peer = PeerConfigExporter.BuildPeer(cfg);

        Assert.NotSame(cfg.Heartbeat, peer.Heartbeat);
        Assert.NotSame(cfg.Heartbeat.WitnessAddresses, peer.Heartbeat.WitnessAddresses);
        Assert.NotSame(cfg.Heartbeat.ExtraLinks, peer.Heartbeat.ExtraLinks);
        Assert.NotSame(cfg.Heartbeat.ExtraLinks[0], peer.Heartbeat.ExtraLinks[0]);
        Assert.NotSame(cfg.Vip, peer.Vip);
        Assert.NotSame(cfg.Failback, peer.Failback);
        Assert.NotSame(cfg.AppMonitor, peer.AppMonitor);
        Assert.NotSame(cfg.GuardedServices, peer.GuardedServices);
        Assert.NotSame(cfg.SyncJobs, peer.SyncJobs);
        Assert.NotSame(cfg.SyncJobs[0], peer.SyncJobs[0]);
        Assert.NotSame(cfg.SyncJobs[0].Settings, peer.SyncJobs[0].Settings);
        Assert.NotSame(cfg.EventHooks, peer.EventHooks);
        Assert.NotSame(cfg.EventHooks[0], peer.EventHooks[0]);
        Assert.NotSame(cfg.TransferAddresses, peer.TransferAddresses);

        // 改动镜像不得回写源（共享引用会让对端视角的变换污染本机配置对象）
        peer.Vip.Ip = "192.0.2.1";
        peer.Failback.Policy = "Manual";
        peer.Heartbeat.ExtraLinks[0].LocalAddress = "203.0.113.1";
        peer.SyncJobs[0].Settings["password"] = "changed";
        peer.EventHooks[0].Command = "changed";
        Assert.Equal("10.1.1.100", cfg.Vip.Ip);
        Assert.Equal("Auto", cfg.Failback.Policy);
        Assert.Equal("10.2.2.11", cfg.Heartbeat.ExtraLinks[0].LocalAddress);
        Assert.Equal("P@ss", cfg.SyncJobs[0].Settings["password"]);
        Assert.Equal("cmd /c echo x", cfg.EventHooks[0].Command);
    }

    private static string Fmt(object? v) => v is null ? "<null>" : v is string s ? $"\"{s}\"" : v.ToString() ?? "";

    private sealed class AppMonitorComparer : IEqualityComparer<AppMonitorConfig>
    {
        public static readonly AppMonitorComparer Instance = new();
        public bool Equals(AppMonitorConfig? x, AppMonitorConfig? y) =>
            x is not null && y is not null && x.Enabled == y.Enabled && x.IntervalSec == y.IntervalSec
            && x.RestartLimit == y.RestartLimit && x.WindowSec == y.WindowSec;
        public int GetHashCode(AppMonitorConfig obj) => obj.GetHashCode();
    }
}

/// <summary>对象图逐值比对工具：按公共属性 / 列表下标 / 字典键递归，产出差异路径（叶子值不相等或一侧为 null）。</summary>
public static class ReflectionDiff
{
    public sealed record Difference(string Path, object? Left, object? Right);

    private static readonly Type[] LeafTypes =
    {
        typeof(string), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(Guid), typeof(decimal),
    };

    public static IReadOnlyList<Difference> Compare(object? left, object? right, string path)
    {
        var diffs = new List<Difference>();
        Walk(left, right, path, diffs);
        return diffs;
    }

    private static void Walk(object? a, object? b, string path, List<Difference> diffs)
    {
        if (a is null || b is null)
        {
            if ((a is null) != (b is null)) diffs.Add(new Difference(path, a, b));
            return;
        }
        var t = a.GetType();
        if (IsLeaf(t))
        {
            if (!Equals(a, b)) diffs.Add(new Difference(path, a, b));
            return;
        }
        if (a is IDictionary da && b is IDictionary db)
        {
            var keys = da.Keys.Cast<object>().Select(k => k.ToString()).Union(db.Keys.Cast<object>().Select(k => k.ToString()));
            foreach (var k in keys)
                Walk(da[k!], db[k!], $"{path}[\"{k}\"]", diffs);
            return;
        }
        if (a is IEnumerable sa && b is IEnumerable sb)
        {
            var ea = sa.Cast<object?>().ToList();
            var eb = sb.Cast<object?>().ToList();
            if (ea.Count != eb.Count)
            {
                diffs.Add(new Difference(path + ".Count", ea.Count, eb.Count));
                return;
            }
            for (var i = 0; i < ea.Count; i++) Walk(ea[i], eb[i], $"{path}[{i}]", diffs);
            return;
        }
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
            var child = path.Length == 0 ? p.Name : path + "." + p.Name;
            Walk(p.GetValue(a), p.GetValue(b), child, diffs);
        }
    }

    private static bool IsLeaf(Type t)
    {
        if (t.IsPrimitive || t.IsEnum || LeafTypes.Contains(t)) return true;
        return t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Nullable<>) && IsLeaf(t.GetGenericArguments()[0]);
    }
}

/// <summary>采纳对端配置的合并规则（AGT-02 配套）：集群级字段取对端，节点本地字段保留本机。</summary>
public class ConfigMirrorMergeTests
{
    /// <summary>本机（HA-B 视角）的配置：节点本地字段带可识别的 B 侧取值。</summary>
    private static ClusterConfig LocalB() => new()
    {
        Name = "local-name", ConfigRevision = 5, PreferPrimary = false,
        Self = new NodeInfo { Name = "HA-B", LocalAddress = "10.0.0.2", PeerAddress = "10.0.0.1", HeartbeatPort = 5390 },
        Peer = new NodeInfo { Name = "HA-A", LocalAddress = "10.0.0.1", PeerAddress = "10.0.0.1" },
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 999, MaxReplicaLagSec = 11,
            ExtraLinks = { new HeartbeatLink { LocalAddress = "10.0.2.2", PeerAddress = "10.0.2.1", Port = 25390 } },
        },
        Vip = new VipConfig { Ip = "10.0.0.100", PrefixLength = 24, AdapterName = "B-主网卡", FailoverAdapterName = "B-备用网卡" },
        TransferAddresses = { "10.0.3.2" },
        SyncJobs = { new SyncJobDefinition { Id = "local-job", Name = "本机私有任务" } },
    };

    /// <summary>对端推来的配置（已换到本机视角）：集群级字段全部不同，节点本地字段是对端机器的值。</summary>
    private static ClusterConfig IncomingFromA() => new()
    {
        Name = "peer-name", ConfigRevision = 88, PreferPrimary = true,
        Self = new NodeInfo { Name = "HA-B-shadow", LocalAddress = "10.0.0.22", PeerAddress = "10.0.0.1" },
        Peer = new NodeInfo { Name = "HA-A", LocalAddress = "10.0.0.1", PeerAddress = "10.0.0.2" },
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 3000, DeadThreshold = 12, MaxReplicaLagSec = 45, WitnessProbeMode = "Tcp", WitnessTcpPort = 8443,
            WitnessAddress = "10.0.0.254",
            ExtraLinks = { new HeartbeatLink { LocalAddress = "10.0.2.1", PeerAddress = "10.0.2.2", Port = 25390 } },
        },
        Vip = new VipConfig { Ip = "10.0.0.200", PrefixLength = 25, AdapterName = "A-主网卡", FailoverAdapterName = "A-备用网卡", NicErrorDelayMs = 900 },
        Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 111 },
        AppMonitor = new AppMonitorConfig { Enabled = true, IntervalSec = 77 },
        GuardedServices = { "SvcX" },
        TransferPort = 25399, PeerTransferPort = 25398, DiskWarnPercent = 66,
        TransferAddresses = { "10.0.9.9" },
        SyncJobs =
        {
            new SyncJobDefinition { Id = "peer-job", Name = "对端任务", Settings = { { "password", "p" } }, WaitForCatchUpOnFailover = true },
            new SyncJobDefinition { Id = "peer-job-2", Name = "对端任务2" },
        },
        EventHooks = { new EventHookConfig { Trigger = "Demote", Command = "cmd /c echo bye", TimeoutSec = 12 } },
        PairingToken = "TOK-from-peer",
    };

    [Fact]
    public void MergeIncoming_集群级字段取对端_节点本地字段保留本机()
    {
        var local = LocalB();
        var incoming = IncomingFromA();

        var merged = ConfigMirror.MergeIncoming(local, incoming);

        // 集群级：对端为准
        Assert.Equal("peer-name", merged.Name);
        Assert.Equal(88, merged.ConfigRevision);
        Assert.Equal(3000, merged.Heartbeat.IntervalMs);
        Assert.Equal(45, merged.Heartbeat.MaxReplicaLagSec);
        Assert.Equal("Tcp", merged.Heartbeat.WitnessProbeMode);
        Assert.Equal("10.0.0.254", merged.Heartbeat.WitnessAddress);
        Assert.Equal("10.0.0.200", merged.Vip.Ip);
        Assert.Equal(25, merged.Vip.PrefixLength);
        Assert.Equal(900, merged.Vip.NicErrorDelayMs);
        Assert.Equal("Auto", merged.Failback.Policy);
        Assert.True(merged.AppMonitor.Enabled);
        Assert.Equal(new[] { "SvcX" }, merged.GuardedServices);
        Assert.Equal(25399, merged.TransferPort);
        Assert.Equal(66, merged.DiskWarnPercent);
        Assert.Equal(new[] { "peer-job", "peer-job-2" }, merged.SyncJobs.Select(j => j.Id));
        Assert.Equal("p", merged.SyncJobs[0].Settings["password"]);
        Assert.Equal("Demote", merged.EventHooks[0].Trigger);
        Assert.Equal("TOK-from-peer", merged.PairingToken); // Token 的取舍由调用方决定（同步路径落盘前清空）

        // 节点本地：本机为准
        Assert.Equal(("HA-B", "10.0.0.2", "10.0.0.1", 5390),
            (merged.Self.Name, merged.Self.LocalAddress, merged.Self.PeerAddress, merged.Self.HeartbeatPort));
        Assert.False(merged.PreferPrimary);
        Assert.Equal("B-主网卡", merged.Vip.AdapterName);
        Assert.Equal("B-备用网卡", merged.Vip.FailoverAdapterName);
        var link = Assert.Single(merged.Heartbeat.ExtraLinks);
        Assert.Equal(("10.0.2.2", "10.0.2.1", 25390), (link.LocalAddress, link.PeerAddress, link.Port));
        Assert.Equal(new[] { "10.0.3.2" }, merged.TransferAddresses);

        // 对端节点的名字取对端自报的值
        Assert.Equal("HA-A", merged.Peer.Name);
    }

    /// <summary>Peer 描述「本机如何到达对端」，是节点本地字段：镜像里对应的是对端自己的监听地址。
    /// 对端留空（自动探测）或与对本机的可达路径不同时，本机的对端地址必须保留——
    /// 被清空后引擎会退回待配对态，不协商、不绑 VIP。</summary>
    [Fact]
    public void MergeIncoming_本机通往对端的地址保留_对端镜像里的地址为空或不同也不覆盖()
    {
        var local = LocalB();
        var incoming = IncomingFromA();
        incoming.Peer.LocalAddress = "";    // 对端自动探测监听地址
        incoming.Peer.PeerAddress = "";

        var merged = ConfigMirror.MergeIncoming(local, incoming);

        Assert.Equal(local.Peer.PeerAddress, merged.Peer.PeerAddress);   // 本机如何到达对端，保留
        Assert.Equal(local.Peer.LocalAddress, merged.Peer.LocalAddress); // 对端自报为空时退回本机已知的值
        Assert.Equal("HA-A", merged.Peer.Name);
        Assert.NotSame(local.Peer, merged.Peer);

        // 镜像里的对端地址与本机不同（多网卡下对端自报的监听地址）时，仍以本机的可达路径为准；
        // 对端自报的监听地址则采用对端的
        incoming.Peer.PeerAddress = "10.0.7.7";
        incoming.Peer.LocalAddress = "10.0.7.8";
        merged = ConfigMirror.MergeIncoming(local, incoming);
        Assert.Equal(local.Peer.PeerAddress, merged.Peer.PeerAddress);
        Assert.Equal("10.0.7.8", merged.Peer.LocalAddress);

        // 本机还没有对端地址时才退回取镜像里的值
        local.Peer.PeerAddress = "";
        merged = ConfigMirror.MergeIncoming(local, incoming);
        Assert.Equal("10.0.7.7", merged.Peer.PeerAddress);
    }

    [Fact]
    public void MergeIncoming_不与任何输入共享子对象引用()
    {
        var local = LocalB();
        var incoming = IncomingFromA();

        var merged = ConfigMirror.MergeIncoming(local, incoming);

        Assert.NotSame(local.Self, merged.Self);
        Assert.NotSame(local.Heartbeat.ExtraLinks, merged.Heartbeat.ExtraLinks);
        Assert.NotSame(local.Heartbeat.ExtraLinks[0], merged.Heartbeat.ExtraLinks[0]);
        Assert.NotSame(local.TransferAddresses, merged.TransferAddresses);
        Assert.NotSame(incoming.SyncJobs, merged.SyncJobs);
        Assert.NotSame(incoming.SyncJobs[0].Settings, merged.SyncJobs[0].Settings);
        Assert.NotSame(incoming.EventHooks, merged.EventHooks);
        Assert.NotSame(incoming.Failback, merged.Failback);

        merged.Self.Name = "changed";
        merged.Heartbeat.ExtraLinks[0].Port = 1;
        merged.SyncJobs[0].Settings["password"] = "changed";
        Assert.Equal("HA-B", local.Self.Name);
        Assert.Equal(25390, local.Heartbeat.ExtraLinks[0].Port);
        Assert.Equal("p", incoming.SyncJobs[0].Settings["password"]);
    }

    [Fact]
    public void MergeIncoming_本机尚无配置_全量采用对端()
    {
        var incoming = IncomingFromA();

        var merged = ConfigMirror.MergeIncoming(null, incoming);

        var diffs = ReflectionDiff.Compare(incoming, merged, "").Where(d => d.Path != "PairingToken").ToList();
        Assert.Empty(diffs);
        Assert.Equal("HA-B-shadow", merged.Self.Name); // 节点本地字段也来自对端（本机没有可保留的）
        Assert.NotSame(incoming.SyncJobs, merged.SyncJobs);
    }

    [Fact]
    public void MergeIncoming_输入带null子对象_不抛且结果已归一()
    {
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var incoming = System.Text.Json.JsonSerializer.Deserialize<ClusterConfig>(
            """{ "Name": "n", "Failback": null, "AppMonitor": null, "SyncJobs": null, "GuardedServices": null, "EventHooks": null, "TransferAddresses": null, "Heartbeat": { "ExtraLinks": null, "WitnessAddresses": null } }""",
            options)!;
        var local = System.Text.Json.JsonSerializer.Deserialize<ClusterConfig>(
            """{ "Name": "l", "Vip": null, "Heartbeat": null, "Self": null }""", options)!;

        var merged = ConfigMirror.MergeIncoming(local, incoming);

        Assert.NotNull(merged.Failback);
        Assert.NotNull(merged.AppMonitor);
        Assert.NotNull(merged.SyncJobs);
        Assert.NotNull(merged.GuardedServices);
        Assert.NotNull(merged.EventHooks);
        Assert.NotNull(merged.TransferAddresses);
        Assert.NotNull(merged.Heartbeat.ExtraLinks);
        Assert.NotNull(merged.Heartbeat.WitnessAddresses);
        Assert.Equal("Manual", merged.Failback.Policy);
    }
}
