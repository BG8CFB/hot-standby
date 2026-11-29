using System.Collections;
using System.Reflection;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Tests;

/// <summary>
/// 状态映射器（规格 2/2 §6.4）的纯函数测试：徽标文字取自状态目录、一句话状态非空、
/// 英文枚举名与内部名词不出界面、对默认值宽容、节点卡只陈述各自的事实。
/// </summary>
public class ClusterStatusMapperTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 10, 31, 5);

    private static ClusterViewState Map(ClusterStatusSnapshot? snap, ClusterConfig? cfg, ServiceFailure? failure = null) =>
        ClusterStatusMapper.Map(snap, cfg, failure, NicSnapshot.Empty, Now, "HA-A");

    /// <summary>界面上禁止出现的词（规格 2/2 §9 术语表、§11 验收项 #5 / #15）。</summary>
    public static readonly string[] BannedWords =
    {
        "Primary", "Standby", "Negotiating", "PendingPair", "CaughtUp", "Idle", "Paused", "Syncing", "Error",
        "job.", "WaitFor", "hotha-control", "cluster.json",
        "带入", "带出", "主备倒换", "应用服务", "私有网", "完全镜像", "选择数据源", "数据源选择", "群集", "备机",
        "NT服务", "在线日志", "详细属性", "未决", "已追平", "首页",
    };

    [Theory]
    [InlineData("未配置")]
    [InlineData("未保护·服务未运行")]
    [InlineData("未保护·引擎已停止")]
    [InlineData("等待对端加入")]
    [InlineData("协商中")]
    [InlineData("保护中")]
    [InlineData("保护中·需要注意")]
    [InlineData("维护模式")]
    public void 状态目录的每一种状态徽标文字都取自目录(string expected)
    {
        var (snap, cfg, failure) = State(expected);
        var view = Map(snap, cfg, failure);
        Assert.Equal(expected, view.BadgeText);
        Assert.Contains(view.BadgeText, ClusterStatusMapper.CatalogBadgeTexts);
        Assert.False(string.IsNullOrWhiteSpace(view.Summary));
        Assert.True(view.Summary.Length <= 120, $"一句话状态过长：{view.Summary}");
    }

    [Fact]
    public void 虚拟IP不在任何节点上时判未保护并说明原因()
    {
        // 对端最后一次自报「持有」——它已经失联，这个值只是陈旧值，不代表虚拟 IP 还在提供服务
        var snap = Samples.Protecting(primary: false, peerAlive: false);
        snap.VipHeld = false;
        Assert.True(snap.PeerVipHeld);
        var view = Map(snap, Samples.Config());
        Assert.Equal(ClusterState.NoVipHolder, view.State);
        Assert.Equal("未保护·尚未接管", view.BadgeText);
        Assert.StartsWith("失联前持有虚拟 IP 192.168.1.250", view.Peer.VipText);
        Assert.Equal("未持有虚拟 IP", view.Self.VipText);
        Assert.StartsWith("未保护·", view.BadgeText);
        Assert.Contains("虚拟 IP 192.168.1.250 当前不在任何节点上", view.Summary);
        Assert.Contains(view.Alerts, a => a.Level == AlertLevel.Error && a.Action == AlertAction.ForceTakeover);
    }

    [Fact]
    public void 隔离自停时徽标写明已被网络隔离()
    {
        var snap = Samples.Protecting();
        snap.Isolated = true;
        snap.VipHeld = false;
        var view = Map(snap, Samples.Config());
        Assert.Equal("未保护·已被网络隔离", view.BadgeText);
        Assert.Equal("已隔离：为防止脑裂已停止服务", view.Self.ConditionText);
        Assert.Contains(view.Alerts, a => a.What.Contains("网络隔离"));
    }

    [Fact]
    public void 主节点视图下对端卡写未持有而不是本机持有()
    {
        var view = Map(Samples.Protecting(primary: true), Samples.Config());
        Assert.Equal("持有虚拟 IP 192.168.1.250", view.Self.VipText);
        Assert.Equal("未持有虚拟 IP", view.Peer.VipText);
        Assert.DoesNotContain("本机持有", view.Self.VipText + view.Peer.VipText);
        Assert.DoesNotContain("对端持有", view.Self.VipText + view.Peer.VipText);
    }

    [Fact]
    public void 备节点视图下两张卡各自陈述虚拟IP持有情况()
    {
        // GUI-13：本机卡此前不使用对端自报的持有情况
        var view = Map(Samples.Protecting(primary: false, peerAlive: true), Samples.Config());
        Assert.Equal("未持有虚拟 IP", view.Self.VipText);
        Assert.Equal("持有虚拟 IP 192.168.1.250", view.Peer.VipText);
        Assert.Contains("虚拟 IP 192.168.1.250 在对端", view.Summary);
    }

    [Fact]
    public void 对端卡不显示本机的维护状态()
    {
        // GUI-12：维护是对本机生效的，此前对端卡第三行写的是本机的维护位
        var snap = Samples.Protecting();
        snap.InMaintenance = true;
        snap.InMaintenanceUntilLocal = Now.AddMinutes(57);
        var view = Map(snap, Samples.Config());
        Assert.Equal(NodeCondition.Maintenance, view.Self.Condition);
        Assert.NotEqual(NodeCondition.Maintenance, view.Peer.Condition);
        Assert.Equal("维护模式", view.BadgeText);
        Assert.Contains("剩余 57 分钟", view.Summary);
        Assert.Contains(view.Alerts, a => a.Action == AlertAction.ExitMaintenance);

        // 对端自己的维护状态只在对端卡的详情里
        snap.PeerInMaintenance = true;
        view = Map(snap, Samples.Config());
        Assert.Equal(NodeCondition.Maintenance, Map(snap, Samples.Config()).Peer.Condition);
        Assert.Contains(view.Peer.Details, d => d.Name == "维护" && d.Value == "维护中");
    }

    [Fact]
    public void 维护叠加需要注意时徽标取更严重的一方且告警条列出维护()
    {
        var snap = Samples.Attention();
        snap.InMaintenance = true;
        var view = Map(snap, Samples.Config());
        Assert.Equal("保护中·需要注意", view.BadgeText);
        Assert.Contains(view.Alerts, a => a.What.StartsWith("维护模式"));
    }

    [Fact]
    public void 待配对时对端卡是等待加入而不是失联()
    {
        var snap = new ClusterStatusSnapshot
        {
            EngineRunning = true, EngineState = "PendingPair", MyRole = NodeRole.Unknown,
            VipHeld = false, Vip = Samples.Vip, PeerRole = NodeRole.Unknown, PeerPacketLoss = -1,
        };
        var view = Map(snap, Samples.Config(peer: false, jobs: true));
        Assert.Equal("等待对端加入", view.BadgeText);
        Assert.Equal("对端（未加入）", view.Peer.Name);
        Assert.Equal(NodeCondition.Unknown, view.Peer.Condition);
        Assert.Equal("等待加入", view.Peer.ConditionText);
        Assert.Contains(view.Alerts, a => a.Action == AlertAction.ShowPairCode);
        Assert.Contains(view.Jobs, j => j.Condition == JobCondition.WaitingPeer && j.StatusText == "等待对端");
    }

    [Fact]
    public void 对端失联时对端卡标失联并写最近心跳()
    {
        var snap = Samples.Protecting();
        snap.PeerAlive = false;
        snap.PeerLastSeenLocal = Now.AddMinutes(-3);
        var view = Map(snap, Samples.Config());
        Assert.Equal(NodeCondition.Lost, view.Peer.Condition);
        Assert.True(view.Peer.Dim);
        Assert.Contains("最近心跳 10:28:05（3 分钟前）", view.Peer.VipText);
        Assert.Null(view.Peer.Cpu);   // 判死前的陈旧值不再冒充实时占用率
        Assert.Equal("保护中·需要注意", view.BadgeText);
    }

    [Fact]
    public void 任务状态按目录映射且未知值显示状态未知()
    {
        var cfg = Samples.Config();
        var snap = Samples.Protecting();
        var jobs = snap.Jobs.ToDictionary(j => j.JobId);
        jobs["files-biz"].State = "Syncing";
        jobs["files-biz"].InitialSyncDone = false;
        jobs["mysql-biz"].State = "Error";
        jobs["mysql-biz"].LastError = "复制线程异常停止。无法执行写入事件。";
        jobs["pg-biz"].State = "SomethingNew";
        var view = Map(snap, cfg);
        var byId = view.Jobs.ToDictionary(j => j.Id);

        Assert.Equal((JobCondition.Syncing, "同步中", "正在同步：初始全量同步进行中"), (byId["files-biz"].Condition, byId["files-biz"].StatusText, byId["files-biz"].DetailText));
        Assert.Equal((JobCondition.Broken, "同步中断"), (byId["mysql-biz"].Condition, byId["mysql-biz"].StatusText));
        Assert.Equal(JobCondition.Unknown, byId["pg-biz"].Condition);
        Assert.Equal("状态未知", byId["pg-biz"].StatusText);

        // 延迟超过 5 秒告警线
        jobs["pg-biz"].State = "CaughtUp";
        jobs["pg-biz"].LagSeconds = 47;
        byId = Map(snap, cfg).Jobs.ToDictionary(j => j.Id);
        Assert.Equal((JobCondition.LagWarning, "延迟告警", "延迟 47 秒，超过 5 秒告警线"), (byId["pg-biz"].Condition, byId["pg-biz"].StatusText, byId["pg-biz"].DetailText));

        // 已暂停
        jobs["pg-biz"].State = "Paused";
        byId = Map(snap, cfg).Jobs.ToDictionary(j => j.Id);
        Assert.Equal((JobCondition.Paused, "已暂停"), (byId["pg-biz"].Condition, byId["pg-biz"].StatusText));
    }

    [Fact]
    public void 延迟告警与等待对端时链路带按中间态着色_不显示绿色数据已同步()
    {
        // R3GP-01：链路带的中间态集合漏了 LagWarning / WaitingPeer——数据库任务延迟超线时整条带仍绿着说「数据已同步」
        var snap = Samples.Protecting();
        snap.Jobs.RemoveAll(j => j.JobId == "files-biz"); // 文件任务没有时间维度延迟，留下会让「已同步」混进样本
        foreach (var j in snap.Jobs) j.LagSeconds = 47;
        var view = Map(snap, Samples.Config());
        Assert.Contains(view.Jobs, j => j.Condition == JobCondition.LagWarning); // 前置：任务确实处于延迟告警
        Assert.Equal("同步延迟告警", view.Link.SyncText);
        Assert.Equal(StatusTone.Warning, view.Link.SyncTone);

        // 待配对窗口：任务全部「等待对端」——协商中不画数据箭头，链路带 Muted，绝不显示「数据已同步」
        //（WaitingPeer 只在 PendingPair 引擎态产生，该态下心跳行本就是 Muted，不与黄色中间态同拍出现；
        // 把它并入中间态集合是口径完整性：一旦将来引擎态与任务态解耦，也不会退回绿色）
        snap = Samples.Protecting();
        snap.EngineState = "PendingPair";
        snap.MyRole = NodeRole.Unknown;
        view = Map(snap, Samples.Config());
        Assert.All(view.Jobs, j => Assert.Equal(JobCondition.WaitingPeer, j.Condition));
        Assert.Equal("等待对端", view.Link.SyncText);
        Assert.Equal(StatusTone.Muted, view.Link.SyncTone);

        // 全部任务真正追平：才回到绿色
        view = Map(Samples.Protecting(), Samples.Config());
        Assert.Equal("数据已同步", view.Link.SyncText);
        Assert.Equal(StatusTone.Success, view.Link.SyncTone);
    }

    [Fact]
    public void 映射结果里不出现英文枚举名与内部名词()
    {
        // 快照里全是英文枚举名，映射后任何一个字符串都不该把它们带到界面上
        var views = new[]
        {
            Map(null, null, ServiceFailure.NotInstalled()),
            Map(null, Samples.Config(), ServiceFailure.Stopped()),
            Map(new ClusterStatusSnapshot(), Samples.Config()),
            Map(Samples.Protecting(), Samples.Config()),
            Map(Samples.Protecting(primary: false, peerAlive: false), Samples.Config()),
            Map(Samples.Attention(), Samples.Config()),
        };
        var maintenance = Samples.Protecting();
        maintenance.InMaintenance = true;
        views = views.Append(Map(maintenance, Samples.Config())).ToArray();

        foreach (var view in views)
        foreach (var text in StringsOf(view))
        {
            foreach (var word in BannedWords)
                Assert.False(text.Contains(word, StringComparison.Ordinal), $"界面文字出现禁用词「{word}」：{text}");
        }
    }

    [Fact]
    public void 快照新增字段缺省时不影响状态判定()
    {
        // 旧版服务不填 Transition / Isolated / PeerInMaintenance / GuardedServices 等字段
        var plain = new ClusterStatusSnapshot
        {
            MyRole = NodeRole.Primary, MyHealth = NodeHealth.Online, PeerAlive = true, VipHeld = true,
            Vip = Samples.Vip, WitnessReachable = true, EngineRunning = true, EngineState = "Primary",
            PeerRole = NodeRole.Standby, PeerVipHeld = false, PeerPacketLoss = -1,
        };
        var view = Map(plain, Samples.Config(jobs: false));
        Assert.Equal(ClusterState.Protecting, view.State);
        Assert.False(view.TransitionInProgress);
        Assert.Empty(view.Alerts);
        Assert.Empty(view.LiveServices);
        Assert.Equal(4, view.Metrics.Count);
        Assert.All(view.Metrics, m => Assert.False(string.IsNullOrWhiteSpace(m.Value)));
    }

    [Fact]
    public void 角色变更进行中与被阻断原因进告警条()
    {
        var snap = Samples.Protecting();
        snap.Transition = "升主中：第 3/6 步 绑定虚拟 IP";
        snap.TransitionError = "绑定虚拟 IP 失败：地址被占用";
        snap.FailbackGate = "等待数据追平：MySQL数据同步 滞后 12 秒";
        snap.TakeoverBlockedReason = "副本滞后 40 秒，超过上限 30 秒";
        snap.ProtocolCompatible = false;
        var view = Map(snap, Samples.Config());
        Assert.True(view.TransitionInProgress);
        Assert.Contains(view.Alerts, a => a.What == "正在变更角色" && a.Doing == snap.Transition);
        Assert.Contains(view.Alerts, a => a.What == "最近一次角色变更没有完成" && a.Action == AlertAction.OpenLogs);
        Assert.Contains(view.Alerts, a => a.What == "正在等待自动回切");
        Assert.Contains(view.Alerts, a => a.What == "自动接管被阻断");
        Assert.Contains(view.Alerts, a => a.What == "两台服务器的 HotHA 版本不一致");
    }

    [Fact]
    public void 任务参数用用户语言不出现配置键名()
    {
        var rows = ClusterStatusMapper.JobParameters(Samples.Config().SyncJobs[0]);
        Assert.Contains(rows, r => r.Name == "源目录" && r.Value == @"C:\HotHA\data");
        Assert.Contains(rows, r => r.Name == "目标目录" && r.Value == "与源目录相同");
        Assert.DoesNotContain(rows, r => r.Name.Contains("Dir") || r.Name.Contains("dir") || r.Name.Contains("rate"));
    }

    [Fact]
    public void 文案工具_相对时间_剩余时间_首句()
    {
        Assert.Equal("刚刚", ClusterStatusMapper.AgoText(Now.AddSeconds(-30), Now));
        Assert.Equal("3 分钟前", ClusterStatusMapper.AgoText(Now.AddMinutes(-3), Now));
        Assert.Equal("2 小时前", ClusterStatusMapper.AgoText(Now.AddHours(-2), Now));
        Assert.Equal("剩余 57 分钟", ClusterStatusMapper.RemainingText(Now.AddMinutes(57), Now));
        Assert.Equal("剩余 1 小时 5 分钟", ClusterStatusMapper.RemainingText(Now.AddHours(1).AddMinutes(5), Now));
        Assert.Equal("即将到期", ClusterStatusMapper.RemainingText(Now.AddSeconds(10), Now));
        Assert.Equal("3 天 2 小时 14 分", ClusterStatusMapper.DurationText((3 * 86400) + 2 * 3600 + 14 * 60));
        Assert.Equal("复制线程异常停止", ClusterStatusMapper.FirstSentence("复制线程异常停止。无法执行写入事件。"));
        Assert.Equal("", ClusterStatusMapper.FirstSentence(null));
    }

    /// <summary>按状态目录的名字造出对应的快照 / 配置。</summary>
    private static (ClusterStatusSnapshot? Snap, ClusterConfig? Cfg, ServiceFailure? Failure) State(string badge) => badge switch
    {
        "未配置" => (Samples.Protecting(), null, null),
        "未保护·服务未运行" => (null, Samples.Config(), ServiceFailure.NotInstalled()),
        "未保护·引擎已停止" => (Stopped(), Samples.Config(), null),
        "等待对端加入" => (With(s => s.EngineState = "PendingPair"), Samples.Config(), null),
        "协商中" => (With(s => s.EngineState = "Negotiating"), Samples.Config(), null),
        "保护中" => (Samples.Protecting(), Samples.Config(), null),
        "保护中·需要注意" => (Samples.Attention(), Samples.Config(), null),
        "维护模式" => (With(s => s.InMaintenance = true), Samples.Config(), null),
        _ => throw new ArgumentOutOfRangeException(nameof(badge)),
    };

    private static ClusterStatusSnapshot Stopped()
    {
        var snap = Samples.Protecting();
        snap.EngineRunning = false;
        snap.EngineState = "Stopped";
        return snap;
    }

    private static ClusterStatusSnapshot With(Action<ClusterStatusSnapshot> change)
    {
        var snap = Samples.Protecting();
        change(snap);
        return snap;
    }

    /// <summary>递归收集模型里的全部字符串（任务的原始状态与定义、配置与快照本身是服务端数据，不算界面文案，跳过）。</summary>
    private static IReadOnlyCollection<string> StringsOf(object? value)
    {
        var collector = new StringCollector();
        collector.Visit(value, 0);
        return collector.Strings;
    }

    private sealed class StringCollector
    {
        private readonly HashSet<object> _seen = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        public readonly HashSet<string> Strings = new(StringComparer.Ordinal);

        public void Visit(object? v, int depth)
        {
            if (v is null || depth > 6) return;
            if (v is string s)
            {
                Strings.Add(s);
                return;
            }
            if (v is ValueType || v is Type) return;
            if (v is SyncJobDefinition or SyncJobStatus or ClusterConfig or ClusterStatusSnapshot) return;
            if (v is IEnumerable list)
            {
                foreach (var item in list) Visit(item, depth + 1);
                return;
            }
            if (!_seen.Add(v)) return;
            foreach (var prop in v.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                if (prop.Name is nameof(JobView.Raw) or nameof(JobView.Definition)) continue;
                object? child;
                try { child = prop.GetValue(v); }
                catch (Exception) { continue; }
                Visit(child, depth + 1);
            }
        }
    }
}
