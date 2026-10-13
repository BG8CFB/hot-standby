using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;

namespace Ha.Gui.Pages;

/// <summary>首页仪表盘：一眼看清主备角色、VIP 位置、对端心跳、同步任务。</summary>
public partial class DashboardPage : UserControl
{
    /// <summary>状态刷新成功时通知主窗口同步顶栏灯。</summary>
    public event Action<ClusterStatusSnapshot>? StatusRefreshed;

    private static readonly SolidColorBrush Green = new(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush Amber = new(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush Red = new(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush Gray = new(Color.FromRgb(0x9C, 0xA3, 0xAF));

    // 同步暂停本地记忆（快照无全局暂停字段）：仅 DB 任务暂停后上报 Paused，Files 任务暂停后
    // 回落 Idle 无从分辨——记忆漂移由 pause/resume op 幂等性兜底（重复下发无副作用）
    private bool _syncPaused;
    // 操作在飞标记：防 2s 轮询在执行中把按钮重新启用或改写「暂停中…」文案
    private bool _syncOpInFlight;

    static DashboardPage()
    {
        Green.Freeze(); Amber.Freeze(); Red.Freeze(); Gray.Freeze();
    }

    public DashboardPage()
    {
        InitializeComponent();
    }

    /// <summary>应用一次在线状态快照（2s 轮询驱动）。</summary>
    public void ApplyStatus(ClusterStatusSnapshot s)
    {
        StatusRefreshed?.Invoke(s);
        var cfg = ConfigStore.TryLoad();

        // ---- 角色大卡 ----
        switch (s.MyRole)
        {
            case NodeRole.Primary:
                SetRole("主", "主节点", "正在对外提供服务，持有虚拟 IP。", Green,
                    "运行中", StaticBrushes.Primary, StaticBrushes.PrimaryLight);
                break;
            case NodeRole.Standby:
                SetRole("备", "备节点", "数据同步中，随时可接管主节点。", Green,
                    "已就绪", Amber, StaticBrushes.WarnLight);
                break;
            default:
                SetRole("?", "角色未决", s.EngineRunning
                    ? "引擎正在协商主备角色，请稍候。"
                    : "引擎未运行，无法确定角色。", Amber, "未决", Gray, StaticBrushes.GrayBadgeBg);
                break;
        }

        // ---- VIP 卡 ----
        var vip = string.IsNullOrEmpty(s.Vip) ? cfg?.Vip.Ip ?? "" : s.Vip;
        if (string.IsNullOrEmpty(vip))
        {
            VipDot.Fill = Gray;
            VipText.Text = "未配置";
            SetBadge(VipHolderBadge, VipHolderText, "未配置", StaticBrushes.Muted, StaticBrushes.GrayBadgeBg);
            VipSub.Text = "请在配置向导第 4 步设置虚拟 IP";
        }
        else if (s.VipHeld)
        {
            VipDot.Fill = Green;
            VipText.Text = vip;
            SetBadge(VipHolderBadge, VipHolderText, $"在本机（{Environment.MachineName}）", StaticBrushes.Success, StaticBrushes.SuccessLight);
            VipSub.Text = "虚拟 IP 当前由本机持有，客户端可正常访问。";
        }
        else if (s.PeerAlive && s.MyRole == NodeRole.Standby)
        {
            VipDot.Fill = Green;
            VipText.Text = vip;
            SetBadge(VipHolderBadge, VipHolderText, $"在对端（{cfg?.Peer.Name ?? "对端"}）", StaticBrushes.Primary, StaticBrushes.PrimaryLight);
            VipSub.Text = "虚拟 IP 正常运行在对端主节点上。";
        }
        else
        {
            VipDot.Fill = s.PeerAlive ? Green : Red;
            VipText.Text = vip;
            SetBadge(VipHolderBadge, VipHolderText, s.PeerAlive ? "在对端" : "位置异常", s.PeerAlive ? StaticBrushes.Primary : StaticBrushes.Danger,
                s.PeerAlive ? StaticBrushes.PrimaryLight : StaticBrushes.DangerLight);
            VipSub.Text = s.PeerAlive
                ? "虚拟 IP 由对端持有（本机为备节点）。"
                : "对端不可达且本机未持有虚拟 IP，请检查网络或执行手动接管。";
        }

        // ---- 心跳卡 ----
        if (s.PeerAlive)
        {
            PeerDot.Fill = Green;
            PeerText.Text = cfg?.Peer.Name ?? "对端节点";
            var lag = s.PeerLastSeenLocal is { } seen
                ? $"最后心跳 {Math.Max(0, (int)(DateTime.Now - seen).TotalSeconds)} 秒前"
                : "心跳正常";
            SetBadge(null, PeerLagText, lag, StaticBrushes.Success, StaticBrushes.SuccessLight);
            PeerSub.Text = cfg is null || string.IsNullOrEmpty(cfg.Peer.PeerAddress)
                ? "对端在线"
                : $"地址 {cfg.Peer.PeerAddress} · 在线";

            // 心跳丢包率徽章（引擎按心跳序列号间隙统计，-1=未知不展示）；>10% 黄色提示网络质量劣化
            if (s.PeerPacketLoss is > 0.10)
            {
                SetBadge(null, PeerLagText, $"心跳丢包率 {s.PeerPacketLoss * 100:0.#}%",
                    StaticBrushes.Warn, StaticBrushes.WarnLight);
                PeerSub.Text += " · 丢包率偏高，请检查心跳链路（独立心跳网或更换网线/交换机口）";
            }
        }
        else
        {
            PeerDot.Fill = Red;
            PeerText.Text = cfg?.Peer.Name ?? "对端节点";
            var lag = s.PeerLastSeenLocal is { } seen
                ? $"最后心跳 {Math.Max(0, (int)(DateTime.Now - seen).TotalSeconds)} 秒前"
                : "未收到心跳";
            SetBadge(null, PeerLagText, lag, StaticBrushes.Danger, StaticBrushes.DangerLight);
            PeerSub.Text = cfg is null || string.IsNullOrEmpty(cfg.Peer.PeerAddress)
                ? "尚未配置对端地址"
                : $"地址 {cfg.Peer.PeerAddress} · 不可达（若主节点失联超过阈值将自动接管）";
        }

        // ---- 同步任务 ----
        var defs = cfg?.SyncJobs ?? new List<SyncJobDefinition>();
        JobsList.Items.Clear();
        foreach (var def in defs)
        {
            var st = s.Jobs.FirstOrDefault(j => j.JobId == def.Id);
            JobsList.Items.Add(JobRow.From(def, st));
        }
        JobsSummary.Text = s.Jobs.Count > 0
            ? $"共 {s.Jobs.Count} 个任务"
            : $"共 {defs.Count} 个任务（引擎未上报运行状态）";
        JobsEmpty.Visibility = defs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // ---- 切换记录 ----
        LastFailoverText.Text = string.IsNullOrEmpty(s.LastFailoverInfo) ? "无记录" : s.LastFailoverInfo;

        // ---- 按钮态 ----
        BtnFailover.IsEnabled = s.EngineRunning && s.MyRole != NodeRole.Unknown;
        BtnEngine.Content = s.EngineRunning ? "暂停引擎" : "启动引擎";
        BtnEngine.IsEnabled = true;
        BtnRefresh.IsEnabled = true;

        // 同步暂停/恢复按钮：以任务状态推断对齐本地记忆（DB 任务暂停后上报 Paused；
        // 任一任务回到活跃态说明已恢复）。推断不出的场景（全 Files 任务）保持记忆，
        // 由 op 幂等性兜底。执行中由 _syncOpInFlight 让路，防轮询覆盖「暂停中…」文案
        if (s.Jobs.Any(j => j.State == "Paused")) _syncPaused = true;
        else if (s.Jobs.Any(j => j.State is "Syncing" or "CaughtUp")) _syncPaused = false;
        if (!_syncOpInFlight) BtnSyncPause.Content = _syncPaused ? "恢复同步" : "暂停同步";
        BtnSyncPause.IsEnabled = s.EngineRunning && !_syncOpInFlight;

        // 维护按钮以服务端快照为准（60 分钟到期后快照自动翻回，刷新即恢复）；
        // 本地记忆仅在点击后的 2s 轮询间隙内起即时反馈作用，不再长期持有状态
        BtnMaintenance.Content = s.InMaintenance ? "退出维护" : "维护模式";
    }

    /// <summary>服务不可达时降级展示（仍可导航去向导）。</summary>
    public void ApplyOffline(string err)
    {
        SetRole("!", "服务未运行", $"{err}。可先完成配置向导，稍后启动服务。", Amber,
            "未连接", StaticBrushes.Danger, StaticBrushes.DangerLight);
        VipDot.Fill = Gray;
        SetBadge(VipHolderBadge, VipHolderText, "未知", StaticBrushes.Muted, StaticBrushes.GrayBadgeBg);
        PeerDot.Fill = Gray;
        SetBadge(null, PeerLagText, "未知", StaticBrushes.Muted, StaticBrushes.GrayBadgeBg);
        BtnFailover.IsEnabled = false;
        BtnEngine.IsEnabled = false;
        BtnEngine.Content = "暂停引擎";
        BtnSyncPause.IsEnabled = false;
    }

    private void SetRole(string icon, string title, string sub, Brush iconColor,
        string badge, Brush badgeFg, Brush badgeBg)
    {
        RoleIconText.Text = icon;
        RoleIconText.Foreground = iconColor;
        RoleTitle.Text = title;
        RoleSub.Text = sub;
        SetBadge(RoleBadge, RoleBadgeText, badge, badgeFg, badgeBg);
    }

    private static void SetBadge(Border? badge, TextBlock text, string s, Brush fg, Brush bg)
    {
        if (badge is not null) badge.Background = bg;
        text.Text = s;
        text.Foreground = fg;
    }

    // ============ 按钮 ============

    private async void BtnFailover_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ConfigStore.TryLoad();
        var confirm = MessageBox.Show(Window.GetWindow(this),
            $"即将执行主备倒换。\r\n\r\n" +
            $"· 虚拟 IP 将漂移到对端节点（{cfg?.Peer.Name ?? "对端"}）\r\n" +
            $"· 业务会中断数秒（通常 3~10 秒），请确认可承受\r\n" +
            $"· 切换后由对端接管服务，本机转为备节点\r\n\r\n" +
            $"确定要继续吗？",
            "确认手动切换", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        BtnFailover.IsEnabled = false;
        var (ok, err) = await Task.Run(GuiPipe.Failover);
        BtnFailover.IsEnabled = true;

        if (ok)
        {
            GuiLocalLog.Info("已下发手动切换指令（主备倒换）");
            MessageBox.Show(Window.GetWindow(this), "切换指令已下发，VIP 漂移与业务接管约需数秒，请观察首页状态。",
                "切换已发起", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            GuiLocalLog.Error($"手动切换失败：{err}");
            MessageBox.Show(Window.GetWindow(this), $"切换失败：{err}", "HotHA", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>维护模式：进入后暂停自动接管/回切（手动操作不受限），到时自动退出。按钮显示状态由 ApplyStatus 读快照 InMaintenance 权威驱动。</summary>
    private async void BtnMaintenance_Click(object sender, RoutedEventArgs e)
    {
        var on = "维护模式".Equals(BtnMaintenance.Content as string, StringComparison.Ordinal);
        var minutes = on ? 60 : 0;
        var confirm = on
            ? MessageBox.Show(Window.GetWindow(this),
                $"进入维护模式 {minutes} 分钟？\r\n\r\n期间：自动接管与自动回切暂停（对端故障不会切换）；\r\n手动切换仍可用。到时自动恢复正常保护。",
                "维护模式", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show(Window.GetWindow(this), "立即退出维护模式，恢复正常保护？", "维护模式",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, err) = await GuiPipe.RawOpAsync(on ? $"{{\"op\":\"maintenance.on\",\"tail\":{minutes}}}" : "{\"op\":\"maintenance.off\"}");
        if (ok)
        {
            BtnMaintenance.Content = on ? "退出维护" : "维护模式";
            GuiLocalLog.Info(on ? $"已进入维护模式（{minutes} 分钟后自动退出）" : "已退出维护模式");
        }
        else
        {
            MessageBox.Show(Window.GetWindow(this), $"操作未成功：{err}", "维护模式",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>一键诊断包（zip 含配置掩码/日志/状态/网络全家桶）。</summary>
    private async void BtnDiag_Click(object sender, RoutedEventArgs e)
    {
        BtnDiag.IsEnabled = false;
        BtnDiag.Content = "打包中…";
        try
        {
            var zip = await Task.Run(() => DiagCollector.Collect("GUI 一键诊断", null));
            GuiLocalLog.Info($"诊断包已生成：{zip}");
            MessageBox.Show(Window.GetWindow(this),
                $"诊断包已生成：\r\n{zip}\r\n\r\n包含：配置（密码已掩码）/近 7 天日志 / 状态快照 / 网络与服务信息。",
                "一键诊断", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"诊断包生成失败：{ex.Message}", "一键诊断",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnDiag.IsEnabled = true;
            BtnDiag.Content = "一键诊断";
        }
    }
    private async void BtnEngine_Click(object sender, RoutedEventArgs e)
    {
        bool start = "启动引擎".Equals(BtnEngine.Content as string, StringComparison.Ordinal);
        if (start)
        {
            if (ConfigStore.TryLoad() is null)
            {
                MessageBox.Show(Window.GetWindow(this), "尚未完成集群配置，请先运行配置向导。", "HotHA",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        else
        {
            var confirm = MessageBox.Show(Window.GetWindow(this),
                "暂停引擎后本机将停止心跳与 VIP 守护（不漂移 VIP、不接管业务），仅同步任务可能继续。\r\n确定暂停？",
                "确认暂停引擎", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var text = start ? "启动" : "暂停";
        BtnEngine.IsEnabled = false;
        var (ok, err) = await Task.Run(() => GuiPipe.SetEngine(start));
        BtnEngine.IsEnabled = true;

        if (ok) GuiLocalLog.Info($"已下发引擎{text}指令");
        else
        {
            GuiLocalLog.Error($"引擎{text}失败：{err}");
            MessageBox.Show(Window.GetWindow(this), $"引擎{text}失败：{err}", "HotHA", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>暂停/恢复全部同步任务（审计缺陷 C19/C22 的 GUI 入口；服务端 pause/resume 为
    /// 全局粒度，不按任务区分）。可逆操作不做确认弹窗；管道调用放后台避免冻结 UI，
    /// 在飞期间禁用按钮防重复下发（2s 轮询经 _syncOpInFlight 让路）。</summary>
    private async void BtnSyncPause_Click(object sender, RoutedEventArgs e)
    {
        var pause = "暂停同步".Equals(BtnSyncPause.Content as string, StringComparison.Ordinal);
        _syncOpInFlight = true;
        BtnSyncPause.IsEnabled = false;
        BtnSyncPause.Content = pause ? "暂停中…" : "恢复中…";
        try
        {
            var (ok, err) = await Task.Run(() => pause ? GuiPipe.PauseSync() : GuiPipe.ResumeSync());
            if (ok)
            {
                _syncPaused = pause;
                GuiLocalLog.Info(pause
                    ? "已暂停全部同步任务（文件变更仍在记录，恢复后统一补同步）"
                    : "已恢复全部同步任务");
            }
            else
            {
                GuiLocalLog.Error($"同步任务{(pause ? "暂停" : "恢复")}失败：{err}");
                MessageBox.Show(Window.GetWindow(this), $"操作未成功：{err}", "同步任务",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            _syncOpInFlight = false;
            // 引擎若恰好已停，此处短暂可用会被下一轮 2s 轮询立即纠正（服务端也会以「引擎未运行」兜底）
            BtnSyncPause.Content = _syncPaused ? "恢复同步" : "暂停同步";
            BtnSyncPause.IsEnabled = true;
        }
    }

    /// <summary>手动刷新：管道调用同样放后台（与轮询一致），避免服务无响应时点「刷新」冻结 UI。</summary>
    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        BtnRefresh.IsEnabled = false;
        try
        {
            var (ok, snap, err) = await Task.Run(GuiPipe.GetStatus);
            if (ok && snap is not null) ApplyStatus(snap);
            else ApplyOffline(err);
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
        }
    }
}

/// <summary>任务行展示模型（x:Name + Binding 混合，字段全部预置无空路径）。</summary>
public sealed class JobRow
{
    public string Name { get; init; } = "";
    public string KindIcon { get; init; } = "📁";
    public string KindText { get; init; } = "";
    public string StateText { get; init; } = "未知";
    public string Lag { get; init; } = "";
    public string Note { get; init; } = "";
    public Brush StateBrush { get; init; } = Brushes.Gray;

    public static JobRow From(SyncJobDefinition def, SyncJobStatus? st)
    {
        var icon = def.Kind switch
        {
            SyncKind.MySql => "🐬",
            SyncKind.SqlServer => "🗂",
            SyncKind.PostgreSql => "🐘",
            _ => "📁"
        };
        var (stateText, brush) = st is null
            ? ("未上报", StaticBrushes.Gray)
            : st.State switch
            {
                "Syncing" => ("同步中", StaticBrushes.Primary),
                "CaughtUp" => ("已追平", StaticBrushes.Success),
                "Error" => ("错误", StaticBrushes.Danger),
                "Paused" => ("已暂停", StaticBrushes.Warn),
                "Idle" => ("空闲", StaticBrushes.Gray),
                _ => (Zh.JobState(st.State), StaticBrushes.Gray)
            };
        return new JobRow
        {
            Name = string.IsNullOrEmpty(def.Name) ? def.Id : def.Name,
            KindIcon = icon,
            KindText = Zh.Kind(def.Kind),
            StateText = stateText,
            Lag = st?.Lag ?? "",
            Note = st?.LastError ?? (st?.InitialSyncDone == false ? "首全量同步未完成" : ""),
            StateBrush = brush
        };
    }
}

/// <summary>冻结画刷缓存（跨线程安全）。</summary>
public static class StaticBrushes
{
    public static readonly SolidColorBrush Primary = Frozen(Color.FromRgb(0x0A, 0x6C, 0xFF));
    public static readonly SolidColorBrush PrimaryLight = Frozen(Color.FromRgb(0xE8, 0xF1, 0xFF));
    public static readonly SolidColorBrush Success = Frozen(Color.FromRgb(0x10, 0xB9, 0x81));
    public static readonly SolidColorBrush SuccessLight = Frozen(Color.FromRgb(0xE7, 0xF8, 0xF1));
    public static readonly SolidColorBrush Warn = Frozen(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly SolidColorBrush WarnLight = Frozen(Color.FromRgb(0xFE, 0xF5, 0xE7));
    public static readonly SolidColorBrush Danger = Frozen(Color.FromRgb(0xEF, 0x44, 0x44));
    public static readonly SolidColorBrush DangerLight = Frozen(Color.FromRgb(0xFD, 0xEC, 0xEC));
    public static readonly SolidColorBrush Muted = Frozen(Color.FromRgb(0x6B, 0x72, 0x80));
    public static readonly SolidColorBrush Gray = Frozen(Color.FromRgb(0x9C, 0xA3, 0xAF));
    public static readonly SolidColorBrush GrayBadgeBg = Frozen(Color.FromRgb(0xEE, 0xF1, 0xF5));

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
