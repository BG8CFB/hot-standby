using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Gui.Controls;

/// <summary>
/// 双主机拓扑视图：左=本机、右=对端（「交换主机位置」仅视觉重排，不改集群语义）。
/// 连线 = 每个启用任务一条（本机磁贴中心 → 对端磁贴中心），四色状态机随任务状态刷新。
/// </summary>
public partial class TopologyView : UserControl
{
    private readonly ServerNodeCard _selfCard = new(isSelf: true);
    private readonly ServerNodeCard _peerCard = new(isSelf: false);
    private bool _selfOnLeft = true;

    /// <summary>任务磁贴被单击（属性树联动）。</summary>
    public event Action<string>? JobSelected;

    /// <summary>卡片双击标题（属性树联动）。</summary>
    public event Action<bool>? NodeDoubleClicked; // true=本机

    /// <summary>私有网图标被单击（属性树联动）。null=主链路，非 null=该附加链路。</summary>
    public event Action<HeartbeatLink?>? PnetSelected;

    /// <summary>网卡图标被单击（属性树联动）。</summary>
    public event Action? NicSelected;

    public TopologyView()
    {
        InitializeComponent();
        foreach (var card in new[] { _selfCard, _peerCard })
        {
            card.LayoutChanged += UpdateLinks;
            card.JobSelected += id => JobSelected?.Invoke(id);
            card.TitleDoubleClicked += () => NodeDoubleClicked?.Invoke(card.IsSelf);
            card.PnetSelected += link => PnetSelected?.Invoke(link);
            card.NicSelected += () => NicSelected?.Invoke();
        }
        ArrangeCards();
    }

    public ServerNodeCard SelfCard => _selfCard;
    public ServerNodeCard PeerCard => _peerCard;

    /// <summary>交换主机位置（纯视觉，Self/Peer 槽位对调）。</summary>
    public void SwapSides()
    {
        _selfOnLeft = !_selfOnLeft;
        ArrangeCards();
        UpdateLinks();
    }

    private void ArrangeCards()
    {
        LeftSlot.Children.Clear();
        RightSlot.Children.Clear();
        LeftSlot.Children.Add(_selfOnLeft ? _selfCard : _peerCard);
        RightSlot.Children.Add(_selfOnLeft ? _peerCard : _selfCard);
    }

    public void ApplySnapshot(ClusterStatusSnapshot snap, ClusterConfig? cfg)
    {
        _selfCard.ApplySnapshot(snap, cfg);
        _peerCard.ApplySnapshot(snap, cfg);
        _linksOffline = false; // 恢复连接：连线回到状态着色
        UpdateLinks(snap, cfg);
    }

    /// <summary>连接自检转发：服务不可达时快照停更，未登录挂锁仍须独立刷新。</summary>
    public void SetPipeReachable(bool ok)
    {
        _selfCard.SetPipeReachable(ok);
        _peerCard.SetPipeReachable(ok);
    }

    /// <summary>管道断连：两卡降级离线态（灰化+红X，保留剪影），连线统一灰（无新鲜数据）。</summary>
    public void ApplyOffline()
    {
        _selfCard.ApplyOffline();
        _peerCard.ApplyOffline();
        _linksOffline = true;
        UpdateLinks();
    }

    /// <summary>重画任务连线。无快照时按最近一次状态（卡片重排/拖动后调用）。</summary>
    public void UpdateLinks() => UpdateLinks(_lastSnap, _lastCfg);

    private ClusterStatusSnapshot? _lastSnap;
    private ClusterConfig? _lastCfg;
    private bool _linksOffline; // 管道断连：连线统一灰（无新鲜状态数据，ApplyOffline 置位）

    private void UpdateLinks(ClusterStatusSnapshot? snap, ClusterConfig? cfg)
    {
        if (snap is not null) _lastSnap = snap;
        if (cfg is not null) _lastCfg = cfg;
        snap = _lastSnap;
        cfg = _lastCfg;
        LinkLayer.Children.Clear();
        if (cfg?.SyncJobs is not { Count: > 0 } jobs) return;
        if (!IsLoaded || ActualWidth == 0) return; // 首次布局前坐标不可信，Loaded 后会再触发

        foreach (var job in jobs.Where(j => j.Enabled))
        {
            var st = snap?.Jobs?.FirstOrDefault(j => j.JobId == job.Id);
            var brush = _linksOffline
                ? (Brush)System.Windows.Application.Current.FindResource("LinkBrushStop")
                : LinkBrushFor(st?.State ?? "Idle", snap?.EngineRunning != false);
            var (from, to) = (_selfOnLeft ? _selfCard : _peerCard, _selfOnLeft ? _peerCard : _selfCard);

            if (!TryGetTileCenter(from, job.Id, out var p1) || !TryGetTileCenter(to, job.Id, out var p2)) continue;

            // 视觉线 + 透明加宽命中线（Stroke 2.5px、命中 9px）
            var hit = new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                StrokeThickness = 9, Stroke = Brushes.Transparent, Cursor = Cursors.Hand,
                ToolTip = $"{job.Name}：{DescribeLink(st?.State ?? "Idle")}",
            };
            var line = new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                StrokeThickness = 2.5, Stroke = brush, StrokeDashArray = null, IsHitTestVisible = false,
            };
            LinkLayer.Children.Add(hit);
            LinkLayer.Children.Add(line);
        }
    }

    private static Brush LinkBrushFor(string state, bool engineRunning) => state switch
    {
        "Error" => (Brush)System.Windows.Application.Current.FindResource("LinkBrushError"),
        "Paused" => (Brush)System.Windows.Application.Current.FindResource("LinkBrushPause"),
        _ when !engineRunning => (Brush)System.Windows.Application.Current.FindResource("LinkBrushStop"),
        _ => (Brush)System.Windows.Application.Current.FindResource("LinkBrushOk"),
    };

    private static string DescribeLink(string state) => state switch
    {
        "Error" => "错误",
        "Paused" => "传输暂停",
        _ => "正常",
    };

    /// <summary>磁贴中心换算到连线层坐标（卡片→拓扑容器的祖先变换）。</summary>
    private bool TryGetTileCenter(ServerNodeCard card, string jobId, out Point center)
    {
        center = default;
        try
        {
            var tile = card.FindTile(jobId);
            if (tile is null) return false;
            center = tile.TransformToAncestor(this).Transform(new Point(tile.ActualWidth / 2, tile.ActualHeight / 2));
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // 布局未完成（无父 Visual），下次再画
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateLinks();
    }
}
