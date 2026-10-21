using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 主机子窗口卡片：状态机（在线/失联 × 已连/未连 × 引擎故障/忙）驱动服务器图标角标与底图灰阶；
/// 资源行渲染私有网/网卡图标；任务磁贴可拖动（拖动后通知连线重算）。
/// 双击标题条 = 查看主机详情（属性树联动）。
/// </summary>
public partial class ServerNodeCard : UserControl
{
    /// <summary>磁贴被拖动/增删后触发，TopologyView 重算连线端点。</summary>
    public event Action? LayoutChanged;

    /// <summary>双击标题条（查看主机详情）。</summary>
    public event Action? TitleDoubleClicked;

    /// <summary>磁贴被单击选中（属性树联动）。参数=任务 Id。</summary>
    public event Action<string>? JobSelected;

    /// <summary>私有网图标被单击（属性树联动）。null=主链路，非 null=该附加链路。</summary>
    public event Action<HeartbeatLink?>? PnetSelected;

    /// <summary>网卡图标被单击（属性树联动）。</summary>
    public event Action? NicSelected;

    public bool IsSelf { get; }
    public string NodeName { get; private set; } = "";

    // 拖动状态
    private FrameworkElement? _dragTile;
    private Point _dragOrigin;

    // 最近一次快照/配置：画布尺寸变化时按同数据重排磁贴（换行阈值随宽度自适应）
    private ClusterStatusSnapshot? _lastSnap;
    private ClusterConfig? _lastCfg;

    // 未登录态：管道可达由 MainWindow 每轮轮询回灌；提权状态进程运行期不变
    private bool _pipeOk = true;
    private static readonly bool _isAdmin = NetProbe.IsAdmin();

    public ServerNodeCard(bool isSelf)
    {
        IsSelf = isSelf;
        InitializeComponent();
        JobCanvas.SizeChanged += (_, _) =>
        {
            if (_lastSnap is not null && IsInitialized) RenderJobs(_lastCfg, _lastSnap);
        };
    }

    /// <summary>按快照+配置刷新卡片。isSelfNode=true 用 Self 视角，false 用 Peer 视角。</summary>
    public void ApplySnapshot(ClusterStatusSnapshot snap, ClusterConfig? cfg)
    {
        _lastSnap = snap;
        _lastCfg = cfg;
        NodeName = IsSelf ? Environment.MachineName
            : cfg?.Peer?.PeerAddress is { Length: > 0 } addr ? addr
            : cfg?.Peer?.Name is { Length: > 0 } pn ? pn : "对端（未配对）";
        TitleText.Text = NodeName;

        // 角色徽章：主=蓝 / 备=绿待命 / 未决=灰 / 待配对=橙
        string role;
        if (!IsSelf)
        {
            role = snap.PeerAlive ? "备机" : "离线";
            // 对端实际角色本机不可见（status 无 PeerRole 字段），按「在线即备机位」呈现，
            // 双主等异常由连线/消息区表达——诚实边界，不编造对端状态
            if (snap.EngineState == "PendingPair") role = "待配对";
        }
        else
        {
            role = snap.MyRole switch
            {
                NodeRole.Primary => "主机",
                NodeRole.Standby => "备机",
                _ => Zh.EngineState(snap.EngineState),
            };
        }
        RoleText.Text = role;
        var badgeBrush = role switch
        {
            "主机" => BrushPrimary,
            "备机" => FindResource("TileBrushStandbyActive") as Brush,
            "待配对" => new SolidColorBrush(Color.FromRgb(0xEC, 0xB9, 0x1B)),
            "离线" => FindResource("ServerBrushGrayDark") as Brush,
            _ => FindResource("TileBrushStandby") as Brush,
        };
        RoleBadge.Background = badgeBrush ?? Brushes.Gray;

        HealthText.Text = IsSelf ? $"健康 {Zh.Health(snap.MyHealth)}" : (snap.PeerAlive ? "健康 在线" : "健康 未知");
        EngineLine.Text = IsSelf ? $"引擎：{(snap.EngineRunning ? "运行" : "停止")}（{Zh.EngineState(snap.EngineState)}）"
                                 : $"心跳：{(snap.PeerAlive
                                        ? snap.PeerLastSeenLocal is { } seen ? $"在线（{seen:HH:mm:ss}）" : "在线"
                                        : "丢失")}";
        VipLine.Text = string.IsNullOrEmpty(snap.Vip) ? "VIP：未配置"
            : $"VIP：{snap.Vip}{(snap.VipHeld == true ? "（本机持有）" : snap.VipHeld == false ? "（对端/未持有）" : "")}";
        PeerLine.Text = IsSelf
            ? $"对端：{(snap.PeerAlive ? "在线" : "失联")}{(snap.PeerPacketLoss >= 0 ? $" 丢包 {snap.PeerPacketLoss:P1}" : "")}"
            : $"维护：{(snap.InMaintenance ? "是" : "否")}";

        ApplyIconState(snap);
        RenderResources(cfg, snap);
        RenderJobs(cfg, snap);
    }

    private static Brush BrushPrimary => new SolidColorBrush(Color.FromRgb(0x0A, 0x6C, 0xFF));

    /// <summary>图标状态机：本机卡=引擎+连接；对端卡=心跳在线/失联/未知。失联=灰阶底图+红X。</summary>
    private void ApplyIconState(ClusterStatusSnapshot snap)
    {
        bool online = IsSelf ? snap.MyHealth != NodeHealth.Offline : snap.PeerAlive;
        bool engineFault = IsSelf && snap.EngineRunning && snap.MyHealth == NodeHealth.Degraded;
        bool engineBusy = IsSelf && (snap.EngineState == "Negotiating" || AnySyncing(snap));
        // 未登录（连接自检）=管道不可达或非管理员；在线/离线两态均叠加
        bool unauthed = !_pipeOk || !_isAdmin;
        // 对端状态未知（未配对或本机引擎停→心跳未在探测，PeerAlive=false 不代表对端真死）：红?，不灰化不打红X
        bool peerUnknown = !IsSelf && (snap.EngineState == "PendingPair" || !snap.EngineRunning);
        bool offline = !online && !peerUnknown;

        BadgeLock.Visibility = unauthed ? Visibility.Visible : Visibility.Collapsed;
        BadgeSpanner.Visibility = engineFault && online ? Visibility.Visible : Visibility.Collapsed;
        BadgeHourglass.Visibility = engineBusy && online && !engineFault ? Visibility.Visible : Visibility.Collapsed;
        BadgeRedX.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        BadgeRedQ.Visibility = peerUnknown ? Visibility.Visible : Visibility.Collapsed;
        if (peerUnknown) BadgeRedQ.ToolTip = "对端状态未知（未配对或心跳未运行，不代表对端离线）";

        // 失联=底图灰阶替换（保留剪影）；未知态保彩色底图+红?，不冒充失联
        ScreenPath.Fill = FindResource(offline ? "ServerBrushGrayScreen" : "ServerBrushScreen") as Brush;
        VmGridPath.Fill = FindResource(offline ? "ServerBrushGrayScreen" : "ServerBrushScreen") as Brush;
        Opacity = offline ? 0.75 : 1.0;

        // 绿 L 边=备机在线待命（TileBrushStandbyActive「备机在线待命 L 边」）。
        // 仅本机卡：status 无 PeerRole 字段（见 ApplySnapshot 诚实边界），对端不编造
        StandbyLEdge.Visibility = IsSelf && online && snap.EngineRunning && snap.MyRole == NodeRole.Standby
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>连接自检注入：管道可达+Token 有效由 MainWindow 每轮轮询回灌；false=未登录（挂锁）。</summary>
    public void SetPipeReachable(bool ok)
    {
        _pipeOk = ok;
        if (_lastSnap is not null && IsInitialized) ApplyIconState(_lastSnap);
    }

    /// <summary>管道断连降级（失联态通则：整机去饱和灰化+红X，保留界面剪影——不清磁贴/资源行）。</summary>
    public void ApplyOffline()
    {
        RoleText.Text = "离线";
        RoleBadge.Background = FindResource("ServerBrushGrayDark") as Brush ?? Brushes.Gray;
        HealthText.Text = "健康 未知";
        EngineLine.Text = IsSelf ? "引擎：未知" : "心跳：未知";
        BadgeLock.Visibility = Visibility.Collapsed;
        BadgeSpanner.Visibility = Visibility.Collapsed;
        BadgeHourglass.Visibility = Visibility.Collapsed;
        BadgeRedQ.Visibility = Visibility.Collapsed;
        BadgeRedX.Visibility = Visibility.Visible;
        ScreenPath.Fill = FindResource("ServerBrushGrayScreen") as Brush;
        VmGridPath.Fill = FindResource("ServerBrushGrayScreen") as Brush;
        Opacity = 0.75;
    }

    private static bool AnySyncing(ClusterStatusSnapshot snap) =>
        snap.Jobs?.Any(j => j.State is "Syncing") == true;

    /// <summary>资源行：私有网图标（主心跳+ExtraLinks）+ 网卡图标（本机按实际网卡数，对端按心跳绑定 1 枚）。</summary>
    private void RenderResources(ClusterConfig? cfg, ClusterStatusSnapshot snap)
    {
        ResourceRow.Children.Clear();
        if (cfg is null) return;

        int pnetCount = 1 + (cfg.Heartbeat.ExtraLinks?.Count ?? 0); // 主心跳链路 + 附加链路
        for (int i = 0; i < pnetCount; i++)
            ResourceRow.Children.Add(MakePnetIcon(i == 0 ? null : cfg.Heartbeat.ExtraLinks?.ElementAtOrDefault(i - 1)));

        // 本机按 NetProbe.EnumIps 去重网卡名计数；对端 status 快照无网卡清单（后端无对端枚举 op），
        // 仅按心跳绑定网卡呈现单枚——诚实边界，不编造对端网卡数
        var nicNames = IsSelf
            ? NetProbe.EnumIps().Select(e => e.Adapter).Distinct().ToList()
            : new List<string>();
        if (nicNames.Count == 0) nicNames.Add("");
        foreach (var _ in nicNames)
            ResourceRow.Children.Add(MakeNicIcon(online: IsSelf || snap.PeerAlive));
    }

    private UIElement MakePnetIcon(HeartbeatLink? link)
    {
        var g = new Grid { Width = 18, Height = 12, Margin = new Thickness(0, 0, 8, 0), ToolTip = MakePnetTip(link), Cursor = Cursors.Hand };
        g.MouseLeftButtonUp += (_, _) => PnetSelected?.Invoke(link); // 点击联动属性树
        g.Children.Add(new Path
        {
            Data = (Geometry)FindResource("GeoPnet"),
            Fill = (Brush)FindResource("PnetBrushShell"),
            Stroke = (Brush)FindResource("ServerBrushEdge"),
            StrokeThickness = 0.8,
            Stretch = Stretch.Uniform,
        });
        g.Children.Add(new Path
        {
            Data = (Geometry)FindResource("GeoPnetFingers"),
            Fill = (Brush)FindResource("PnetBrushGold"),
            Stretch = Stretch.Uniform,
        });
        return g;
    }

    private static string MakePnetTip(HeartbeatLink? link) =>
        link is null ? "主心跳链路（Socket）" : $"附加链路（Socket）{link.LocalAddress} → {link.PeerAddress}";

    private UIElement MakeNicIcon(bool online)
    {
        var g = new Grid { Width = 22, Height = 15, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand };
        g.MouseLeftButtonUp += (_, _) => NicSelected?.Invoke(); // 点击联动属性树
        g.Children.Add(new Path
        {
            Data = (Geometry)FindResource("GeoNic"),
            Fill = (Brush)FindResource(online ? "NicBrushGreen" : "ServerBrushGrayBody"),
            Stroke = (Brush)FindResource("ServerBrushEdge"),
            StrokeThickness = 0.8,
            Stretch = Stretch.Uniform,
        });
        g.Children.Add(new Path
        {
            Data = (Geometry)FindResource("GeoNicPins"),
            Fill = (Brush)FindResource("NicBrushGold"),
            Stretch = Stretch.Uniform,
        });
        if (!online)
            g.Children.Add(new Path
            {
                Data = (Geometry)FindResource("GeoCross"),
                Stroke = (Brush)FindResource("CrossBrushRed"),
                StrokeThickness = 1.6,
                Stretch = Stretch.Uniform,
            });
        return g;
    }

    /// <summary>任务磁贴：四象限图标（象限色按任务状态）+名称，自动两列排布，可拖动。</summary>
    private void RenderJobs(ClusterConfig? cfg, ClusterStatusSnapshot snap)
    {
        // 保留用户拖动过的位置（按任务 Id 记忆），重渲染不弹回
        var saved = JobCanvas.Children.OfType<FrameworkElement>()
            .Where(e => e.Tag is string)
            .ToDictionary(e => (string)e.Tag, e => new Point(Canvas.GetLeft(e), Canvas.GetTop(e)));
        JobCanvas.Children.Clear();

        var jobs = cfg?.SyncJobs?.Where(j => j.Enabled).ToList() ?? new List<SyncJobDefinition>();
        double x = 4, y = 4;
        // 换行阈值按画布实际宽度自适应（卡片列宽可变；旧硬编码 340 在窄卡下第二个磁贴即出界被裁）
        var avail = JobCanvas.ActualWidth > 20 ? JobCanvas.ActualWidth : 300;
        foreach (var job in jobs)
        {
            var st = snap.Jobs?.FirstOrDefault(j => j.JobId == job.Id);
            var tile = MakeJobTile(job, st);
            tile.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var w = Math.Max(tile.DesiredSize.Width, 60);
            if (saved.TryGetValue(job.Id, out var pt))
            {
                // 拖动记忆位置只在画布内生效（画布变窄时夹回边界）
                x = Math.Min(pt.X, Math.Max(4, avail - w));
                y = pt.Y;
            }
            else if (x + w > avail - 4 && x > 4) { x = 4; y += 62; }
            Canvas.SetLeft(tile, x);
            Canvas.SetTop(tile, y);
            JobCanvas.Children.Add(tile);
            x += w + 8;
        }
    }

    private FrameworkElement MakeJobTile(SyncJobDefinition job, SyncJobStatus? st)
    {
        var state = st?.State ?? "Idle";
        // 四象限色：运行=蓝 / 暂停=灰 / 错误=红 / 追平=绿边
        Brush qRun = state switch
        {
            "Error" => (Brush)FindResource("TileBrushError"),
            "Paused" => (Brush)FindResource("TileBrushStandby"),
            "Syncing" => (Brush)FindResource("TileBrushActive"),
            _ => (Brush)FindResource("TileBrushActive"),
        };
        Brush qSvc = state == "CaughtUp" ? (Brush)FindResource("TileBrushStandbyActive") : (Brush)FindResource("TileBrushStandby");

        var root = new Border
        {
            Tag = job.Id,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF6, 0xFA)),
            BorderBrush = (Brush)FindResource("ServerBrushEdge"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = $"{job.Name}（{Zh.Kind(job.Kind)}）：{Zh.JobState(state)}{(st?.LagSeconds is int lag and > 0 ? $"\n延迟 {lag}s" : "")}{(st?.LastError is { Length: > 0 } err ? $"\n错误：{err}" : "")}",
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        root.Child = sp;

        // 四象限磁贴图标 32×32
        var tile = new Grid { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center };
        // 象限块（左上方向 / 右上数据 / 左下服务 / 右下引擎）
        var qDir = new Border { Width = 14, Height = 14, Background = qRun, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 1, 1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var qData = new Border { Width = 14, Height = 14, Background = (Brush)FindResource("TileBrushActive"), CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 0, 1), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        var qSvcB = new Border { Width = 14, Height = 14, Background = qSvc, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 1, 1, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var qEng = new Border { Width = 14, Height = 14, Background = state == "Error" ? qRun : qSvc, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        tile.Children.Add(qDir);
        tile.Children.Add(qData);
        tile.Children.Add(qSvcB);
        tile.Children.Add(qEng);
        // 象限内容（白色符号）
        qDir.Child = new Path { Data = (Geometry)FindResource(state == "Paused" ? "GeoTilePauseBars" : "GeoTileArrowRight"), Fill = Brushes.White, Stretch = Stretch.Uniform, Margin = new Thickness(2.5) };
        qData.Child = new Path { Data = (Geometry)FindResource("GeoTileCylinders"), Fill = Brushes.White, Stretch = Stretch.Uniform, Margin = new Thickness(2) };
        qSvcB.Child = new Path { Data = (Geometry)FindResource("GeoTileMonitor"), Fill = Brushes.White, Stretch = Stretch.Uniform, Margin = new Thickness(2.5) };
        qEng.Child = new Path { Data = (Geometry)FindResource("GeoTileGear"), Fill = Brushes.White, Stretch = Stretch.Uniform, Margin = new Thickness(2.5) };

        var name = new TextBlock
        {
            Text = string.IsNullOrEmpty(job.Name) ? Zh.Kind(job.Kind) : job.Name,
            Foreground = (Brush)FindResource("TileBrushActive"),
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 4, 0),
        };
        sp.Children.Add(tile);
        sp.Children.Add(name);

        root.MouseLeftButtonDown += JobTile_MouseLeftButtonDown;
        root.MouseLeftButtonUp += (_, _) =>
        {
            if (_dragTile is null) JobSelected?.Invoke(job.Id);
            _dragTile = null;
            ReleaseMouseCapture();
        };
        return root;
    }

    private void JobTile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        _dragTile = fe;
        _dragOrigin = e.GetPosition(JobCanvas);
        fe.CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragTile is null || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(JobCanvas);
        double nx = Canvas.GetLeft(_dragTile) + pos.X - _dragOrigin.X;
        double ny = Canvas.GetTop(_dragTile) + pos.Y - _dragOrigin.Y;
        Canvas.SetLeft(_dragTile, Math.Max(0, nx));
        Canvas.SetTop(_dragTile, Math.Max(0, ny));
        _dragOrigin = pos;
        LayoutChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _dragTile = null;
    }

    /// <summary>任务磁贴中心（相对本卡片的坐标）——连线端点计算用。</summary>
    public Point GetJobCenter(string jobId)
    {
        var tile = FindTile(jobId);
        if (tile is null) return new Point(ActualWidth / 2, ActualHeight / 2);
        return new Point(Canvas.GetLeft(tile) + tile.ActualWidth / 2, Canvas.GetTop(tile) + tile.ActualHeight / 2);
    }

    /// <summary>按任务 Id 找磁贴元素（连线端点换算用）。</summary>
    public FrameworkElement? FindTile(string jobId) =>
        JobCanvas.Children.OfType<FrameworkElement>().FirstOrDefault(e => (string?)e.Tag == jobId);

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) TitleDoubleClicked?.Invoke();
    }
}
