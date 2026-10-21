using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 对象属性树：分组节点蓝球/叶子白球，
/// 三个呈现入口（主机 / 任务磁贴 / 集群概览），字段全部取自 status 快照与配置，
/// 后端无指标的分组直接省略（不造假占位）。
/// </summary>
public partial class PropertyTreePanel : UserControl
{
    public PropertyTreePanel()
    {
        InitializeComponent();
    }

    /// <summary>主机对象详情（服务器属性「常规」页字段子集 + 运行态）。</summary>
    public void ShowHost(bool isSelf, ClusterStatusSnapshot snap, ClusterConfig? cfg)
    {
        Tree.Items.Clear();
        var name = isSelf ? Environment.MachineName
            : !string.IsNullOrEmpty(cfg?.Peer?.PeerAddress) ? cfg!.Peer.PeerAddress : cfg?.Peer?.Name ?? "对端（未配对）";
        var root = Group($"主机 | {name}");
        AddLeaf(root, "名称", name);
        AddLeaf(root, "角色", isSelf ? Zh.Role(snap.MyRole) : snap.PeerAlive ? "备机位" : "未知（失联）");
        if (isSelf)
        {
            AddLeaf(root, "健康", Zh.Health(snap.MyHealth));
            AddLeaf(root, "引擎", $"{(snap.EngineRunning ? "运行" : "停止")}（{Zh.EngineState(snap.EngineState)}）");
            AddLeaf(root, "维护模式", snap.InMaintenance ? "是" : "否");
            AddLeaf(root, "IP 地址", cfg?.Self?.LocalAddress ?? "—");
        }
        else
        {
            AddLeaf(root, "心跳", snap.PeerAlive ? $"在线（{snap.PeerLastSeenLocal:HH:mm:ss}）" : "丢失");
            AddLeaf(root, "丢包率", snap.PeerPacketLoss >= 0 ? $"{snap.PeerPacketLoss:P1}" : "未知");
            AddLeaf(root, "IP 地址", cfg?.Peer?.PeerAddress ?? "—");
        }
        var vip = Group("活动 IP");
        AddLeaf(vip, "虚拟 IP", string.IsNullOrEmpty(snap.Vip) ? "未配置" : snap.Vip);
        AddLeaf(vip, "持有方", snap.VipHeld ? "本机" : "对端");
        root.Items.Add(vip);
        var hb = Group("心跳");
        AddLeaf(hb, "本机端口", cfg?.Heartbeat.Port.ToString() ?? "—");
        AddLeaf(hb, "对端地址", cfg?.Peer?.PeerAddress ?? "—");
        AddLeaf(hb, "间隔 / 判死阈值", cfg is null ? "—" : $"{cfg.Heartbeat.IntervalMs}ms / {cfg.Heartbeat.DeadThreshold} 次");
        AddLeaf(hb, "见证", string.Join("、",
            new[] { cfg?.Heartbeat.WitnessAddress }.Where(w => !string.IsNullOrEmpty(w))
            .Concat(cfg?.Heartbeat.WitnessAddresses ?? Enumerable.Empty<string>())));
        AddLeaf(hb, "见证可达", snap.WitnessReachable switch { true => "是", false => "否", _ => "未知" });
        root.Items.Add(hb);
        Tree.Items.Add(root);
        root.IsExpanded = true;
    }

    /// <summary>任务对象详情：双根结构（数据根：连接/镜像/复制；应用服务根：常规）。</summary>
    public void ShowJob(string jobId, ClusterStatusSnapshot snap, ClusterConfig? cfg)
    {
        Tree.Items.Clear();
        var def = cfg?.SyncJobs?.FirstOrDefault(j => j.Id == jobId);
        if (def is null) { ShowClusterSummary(snap, cfg); return; }
        var st = snap.Jobs?.FirstOrDefault(j => j.JobId == jobId);

        // 根 1：数据（连接/镜像/复制——目标端分组后端无指标，省略）
        var data = Group($"数据 | {def.Name}");
        var conn = Group("连接");
        AddLeaf(conn, "状态", st?.State switch { "Error" => "Error", "Paused" => "Pause", null or "" => "Stop", _ => "OK" });
        AddLeaf(conn, "源 IP", cfg?.Self?.LocalAddress ?? "—");
        AddLeaf(conn, "目标 IP", cfg?.Peer?.PeerAddress ?? "—");
        AddLeaf(conn, "延迟", st?.Lag ?? "—");
        data.Items.Add(conn);

        var mirror = Group("镜像");
        AddLeaf(mirror, "状态", st?.InitialSyncDone switch
        {
            true => "Idle（已追平）",
            false => st?.State == "Paused" ? "Pause" : "Syncing",
            _ => "—",
        });
        AddLeaf(mirror, "剩余", st?.QueueDepth is int q and > 0 ? (def.Kind == SyncKind.Files ? $"{q} 个文件待同步" : $"{q} 项待处理") : "0");
        // 校验级别映射：verifyChecksum=true→Manually（显式校验和比对）；否则集群 VerifyBeforeSwitch=true→Auto；皆否→No
        AddLeaf(mirror, "是否校验", def.Kind == SyncKind.Files
            ? (def.Settings.TryGetValue("verifyChecksum", out var v) && v == "true" ? "Manually"
                : cfg?.Failback.VerifyBeforeSwitch == true ? "Auto" : "No") : "—");
        data.Items.Add(mirror);

        var repl = Group("复制");
        AddLeaf(repl, "状态", st?.State is null ? "Stop" : Zh.JobState(st.State));
        AddLeaf(repl, "延迟秒", st?.LagSeconds?.ToString() ?? "—");
        AddLeaf(repl, "最后同步", st?.LastSyncUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—");
        data.Items.Add(repl);
        Tree.Items.Add(data);
        data.IsExpanded = true;

        // 根 2：应用服务
        var svc = Group($"应用服务 | {def.Name}");
        AddLeaf(svc, "类型", Zh.Kind(def.Kind));
        AddLeaf(svc, "状态", st is null ? "—" : Zh.JobState(st.State));
        AddLeaf(svc, "活动主机", snap.MyRole == NodeRole.Primary ? Environment.MachineName : cfg?.Peer?.PeerAddress ?? "—");
        AddLeaf(svc, "最后错误", st?.LastError is { Length: > 0 } err ? err : "无");
        // NT服务：GuardedServices 集群级清单平移（不含启动/停止超时对）；空清单不渲染空组
        if (cfg?.GuardedServices is { Count: > 0 })
        {
            var nt = Group("NT服务");
            foreach (var name in cfg.GuardedServices)
                AddLeaf(nt, name, "—");
            svc.Items.Add(nt);
        }
        Tree.Items.Add(svc);
        svc.IsExpanded = true;
    }

    /// <summary>私有网对象详情：主链路或某附加链路（link=null=主链路）。</summary>
    public void ShowPnet(HeartbeatLink? link, ClusterConfig? cfg)
    {
        Tree.Items.Clear();
        var root = Group(link is null ? "私有网 | 主链路" : $"私有网 | 附加链路（{link.LocalAddress} → {link.PeerAddress}）");
        AddLeaf(root, "类型", "Socket");
        AddLeaf(root, "间隔", cfg is null ? "—" : $"{cfg.Heartbeat.IntervalMs}ms");
        AddLeaf(root, "最大丢失次数", cfg?.Heartbeat.DeadThreshold.ToString() ?? "—");
        AddLeaf(root, "本机", link is null ? $"{cfg?.Self?.LocalAddress ?? "—"}:{cfg?.Heartbeat.Port.ToString() ?? "—"}" : link.LocalAddress);
        AddLeaf(root, "对端", link is null ? $"{cfg?.Peer?.PeerAddress ?? "—"}:{cfg?.Heartbeat.Port.ToString() ?? "—"}" : link.PeerAddress);
        Tree.Items.Add(root);
        root.IsExpanded = true;
    }

    /// <summary>网卡对象详情：本机枚举名称/IP 对；对端无枚举 op，仅心跳绑定地址。</summary>
    public void ShowNic(bool isSelf, ClusterConfig? cfg)
    {
        Tree.Items.Clear();
        var root = Group("网卡");
        if (isSelf)
        {
            foreach (var e in NetProbe.EnumIps())
                AddLeaf(root, e.Adapter, e.Ip);
            if (root.Items.Count == 0) AddLeaf(root, "名称", "—");
        }
        else
        {
            AddLeaf(root, "名称", "—");
            AddLeaf(root, "IP 地址", cfg?.Peer?.PeerAddress ?? "—");
        }
        Tree.Items.Add(root);
        root.IsExpanded = true;
    }

    /// <summary>无选中时：集群概览（诚实默认视图）。</summary>
    public void ShowClusterSummary(ClusterStatusSnapshot snap, ClusterConfig? cfg)
    {
        Tree.Items.Clear();
        var root = Group($"集群 | {cfg?.Name ?? "未配置"}");
        AddLeaf(root, "本机角色", Zh.Role(snap.MyRole));
        AddLeaf(root, "对端状态", snap.PeerAlive ? "在线" : "失联");
        AddLeaf(root, "引擎", $"{(snap.EngineRunning ? "运行" : "停止")}（{Zh.EngineState(snap.EngineState)}）");
        AddLeaf(root, "任务数", (cfg?.SyncJobs?.Count ?? 0).ToString());
        AddLeaf(root, "维护模式", snap.InMaintenance ? "是" : "否");
        var last = Group("最近切换");
        AddLeaf(last, "信息", snap.LastFailoverInfo ?? "—");
        AddLeaf(last, "原因", string.IsNullOrEmpty(snap.LastFailoverReason) ? "—" : Zh.FailoverReason(snap.LastFailoverReason));
        root.Items.Add(last);
        Tree.Items.Add(root);
        root.IsExpanded = true;
    }

    // ============ 构建辅助 ============

    private TreeViewItem Group(string title)
    {
        var item = new TreeViewItem();
        item.Header = Row(title, null, isGroup: true);
        item.IsExpanded = false;
        return item;
    }

    private void AddLeaf(TreeViewItem parent, string name, string value) =>
        parent.Items.Add(new TreeViewItem { Header = Row(name, value, isGroup: false) });

    private static FrameworkElement Row(string name, string? value, bool isGroup)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto), SharedSizeGroup = "PropName" });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto), SharedSizeGroup = "PropValue" });

        var nameSp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 1, 8, 1) };
        nameSp.Children.Add(new Ellipse
        {
            Width = 7, Height = 7, Margin = new Thickness(0, 0, 5, 0),
            Fill = isGroup ? (Brush)System.Windows.Application.Current.FindResource("MsgBrushInfo")
                           : new SolidColorBrush(Color.FromRgb(0xC5, 0xCD, 0xD5)),
        });
        nameSp.Children.Add(new TextBlock
        {
            Text = name,
            FontWeight = isGroup ? FontWeights.Bold : FontWeights.Normal,
            Foreground = isGroup ? new SolidColorBrush(Color.FromRgb(0x1D, 0x35, 0x5E)) : new SolidColorBrush(Color.FromRgb(0x33, 0x47, 0x5B)),
            FontSize = 12,
        });
        Grid.SetColumn(nameSp, 0);
        g.Children.Add(nameSp);

        var val = new TextBlock
        {
            Text = value ?? "",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x47, 0x5B)),
            Margin = new Thickness(2, 1, 2, 1),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(val, 1);
        g.Children.Add(val);
        return g;
    }
}
