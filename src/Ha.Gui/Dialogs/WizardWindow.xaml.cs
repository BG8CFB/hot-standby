using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 集群配置向导（左侧步骤栏只列到当前步、末页执行流水逐行输出）。
/// 创建流程 8 步：欢迎 → 环境预检 → 角色 → 本机网络 → VIP（占用检查）→ 同步任务（含 DB 自动扫描）
/// → 策略与受控服务 → 配置详细信息（点「完成」跑执行流水：保存 cluster.json + 推送服务热加载 + 引擎启动）。
/// Join 流程 5 步（行业「一端创建、一端加入」范式——WSFC Add Node / pcs host auth / kubeadm join）：
/// 选「加入现有集群」→ 填主节点 IP + 一次性配对码 → POST /hotha/pair 拉取镜像配置（含 PairingToken，
/// 采纳后双机 Token 自动一致）→ 确认并完成（同样跑执行流水 + 心跳确认）。
/// 执行流水：-----------开始配置---------- → 各子步成功/失败两态（保存失败=硬失败中止并弹「向导配置失败！」，
/// 服务离线/心跳未确认=软失败带 △ 提示继续）→ -----------配置结束-----------。
/// </summary>
public partial class WizardWindow : Window
{
    private static readonly string[] CreateSteps =
        { "欢迎", "环境预检", "本机角色", "本机网络", "虚拟 IP", "同步任务", "策略与受控服务", "配置详细信息" };
    private static readonly string[] JoinSteps =
        { "欢迎", "环境预检", "本机角色", "加入集群", "确认并完成" };

    private int _step = 1;
    private bool _preferPrimary = true;      // 角色选择
    private bool _vipChecked;                // VIP 占用检查通过标记
    private bool _preflightPassed;           // 预检通过标记（红叉项阻断）
    private bool _joinMode;                  // 选「加入现有集群」：向导切换为 5 步加入流程
    private ClusterConfig? _joinGrant;       // 主节点经 /pair 下发的镜像配置（连接成功后持有，完成时消费）
    private readonly List<SyncJobDefinition> _jobs = new();
    private readonly List<NetProbe.IpEntry> _localIps = new();
    private List<GuiPipe.DbRow> _dbRows = new();   // 最近一次扫描结果（驱动实例下拉）
    private bool _busy;                      // 完成执行流水进行中：禁导航、禁关闭（半途关窗会留下未知状态）
    private bool _completed;                 // 已成功完成：关闭不再询问「现在退出向导吗？」
    private bool _prefilled;                 // LoadExisting 预填过（Go(1) 清 hint 后回填）
    private string? _vipAdapterPrefill;      // 编辑模式回填：已有配置的 VIP 绑定网卡（InitStep4 选中它，避免静默覆盖）

    public WizardWindow()
    {
        InitializeComponent();
        LoadExisting();
        Go(1);
        if (_prefilled)
            BottomHint.Text = "检测到已有配置，已为您预填。修改后点「下一步」走完向导即可重新保存。";
    }

    /// <summary>编辑模式：已有配置时预填全部字段（服务未运行也可打开）。</summary>
    private void LoadExisting()
    {
        var cfg = ConfigStore.TryLoad();
        if (cfg is null)
        {
            MarkRoleCards();
            return;
        }

        _preferPrimary = cfg.PreferPrimary;
        MarkRoleCards();
        TbHeartbeatPort.Text = cfg.Heartbeat.Port.ToString();
        TbWitness.Text = cfg.Heartbeat.WitnessAddress ?? "";
        TbVip.Text = cfg.Vip.Ip;
        TbVipPrefix.Text = cfg.Vip.PrefixLength.ToString();
        _vipAdapterPrefill = cfg.Vip.AdapterName;
        TbGuardedServices.Text = string.Join(", ", cfg.GuardedServices);
        CbFailback.SelectedIndex = cfg.Failback.IsAuto ? 1 : 0;
        _jobs.AddRange(cfg.SyncJobs);
        RefreshJobList();
        _prefilled = true;
    }

    // ============ 步骤导航 ============

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_step > 1) Go(_step - 1);
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        switch (_step)
        {
            case 1: // 欢迎
                Go(2);
                break;
            case 2: // 环境预检
                if (!_preflightPassed) { BottomHint.Text = "请先完成环境预检（红叉项需解决后重新检查）"; return; }
                Go(3);
                break;
            case 3: // 角色（点卡即选）
                Go(4);
                break;
            case 4: // 本机网络（创建）/ 加入集群（Join）
                if (_joinMode)
                {
                    if (_joinGrant is null) { BottomHint.Text = "请先点「连接并获取配置」并成功后再继续"; return; }
                    FillJoinConfirm();
                    Go(5);
                }
                else
                {
                    if (!ValidateStep3()) return;
                    Go(5);
                }
                break;
            case 5: // VIP
                if (!ValidateStep4()) return;
                Go(6);
                break;
            case 6: // 同步任务
                RefreshJobList();
                Go(7);
                break;
            case 7: // 策略与受控服务
                FillSummary();
                Go(8);
                break;
        }
    }

    private async void BtnFinish_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_joinMode) await FinishJoinAsync();
        else await FinishAsync();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>执行流水进行中禁止关窗；未完成的向导点关闭/X 时先确认再退出。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_busy) { e.Cancel = true; return; }
        if (!_completed && _step > 1 &&
            !MessageBoxEx.Ask(this, "是否退出向导？", "退出向导"))
            e.Cancel = true;
        base.OnClosing(e);
    }

    private void Go(int step)
    {
        _step = step;
        PgWelcome.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        PgPreflight.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        PgRole.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        PgNet.Visibility = step == 4 && !_joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgJoinNet.Visibility = step == 4 && _joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgVip.Visibility = step == 5 && !_joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgJobs.Visibility = step == 6 && !_joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgPolicy.Visibility = step == 7 && !_joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgSummary.Visibility = step == 8 && !_joinMode ? Visibility.Visible : Visibility.Collapsed;
        PgJoinConfirm.Visibility = step == 5 && _joinMode ? Visibility.Visible : Visibility.Collapsed;

        BuildStepList();

        var last = _joinMode ? 5 : 8;
        BtnPrev.IsEnabled = step > 1;
        BtnNext.Visibility = step == last ? Visibility.Collapsed : Visibility.Visible;
        BtnFinish.Visibility = step == last ? Visibility.Visible : Visibility.Collapsed;
        BottomHint.Text = "";

        if (!_joinMode && step == 4) InitStep3();
        if (!_joinMode && step == 5) InitStep4();
    }

    /// <summary>左步骤栏（只列到当前步——当前步=蓝底数字高亮，之前步=绿勾已完成）。</summary>
    private void BuildStepList()
    {
        var titles = _joinMode ? JoinSteps : CreateSteps;
        StepList.Children.Clear();
        for (var i = 0; i < titles.Length && i <= _step - 1; i++)
        {
            var current = i == _step - 1;
            var dot = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = current ? StaticBrushes.Primary : StaticBrushes.Success,
                Child = new TextBlock
                {
                    Text = current ? (i + 1).ToString() : "✓",
                    Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var label = new TextBlock
            {
                Text = titles[i], FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Foreground = current ? StaticBrushes.Primary : StaticBrushes.Success,
                FontWeight = current ? FontWeights.Bold : FontWeights.Normal,
            };
            StepList.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 16),
                Children = { dot, label },
            });
        }
    }

    // ============ 环境预检 ============

    private sealed record PreflightRow(string Mark, string Name, string Detail)
    {
        public string Display => $"{Mark}  {Name} — {Detail}";
        public bool Blocker => Mark == "✗";
    }

    // 探测含管道握手/WMI 查询/netstat（秒级）：必须放后台线程跑，
    // UI 线程同步等管道 IO 曾导致预检点击后整窗冻结（线程栈实证，同约定见 MainWindow.PollOnce）
    private async void BtnPreflight_Click(object sender, RoutedEventArgs e)
    {
        BtnPreflight.IsEnabled = false;
        PreflightList.Items.Clear();
        BtnPreflight.Content = "正在检查…";
        try
        {
            var rows = await Task.Run(RunPreflight);
            var blockers = 0;
            foreach (var row in rows)
            {
                PreflightList.Items.Add(row.Display);
                if (row.Blocker) blockers++;
            }

            _preflightPassed = blockers == 0;
            PreflightSummary.Text = blockers == 0
                ? "✓ 预检通过，可进入下一步。"
                : $"✗ 有 {blockers} 项必须解决（标 ✗ 项），处理后点「开始检查」重试。";
            PreflightSummary.Foreground = blockers == 0 ? StaticBrushes.Success : StaticBrushes.Danger;
            GuiLocalLog.Info($"向导环境预检：{(blockers == 0 ? "通过" : $"{blockers} 项阻断")}");
        }
        catch (Exception ex)
        {
            _preflightPassed = false;
            PreflightSummary.Text = $"✗ 检查失败：{ex.Message}";
            PreflightSummary.Foreground = StaticBrushes.Danger;
        }
        finally
        {
            BtnPreflight.Content = "开始检查(_C)";
            BtnPreflight.IsEnabled = true;
        }
    }

    /// <summary>逐项环境检测（纯探测，不碰 UI 控件）。红叉=阻断、叹号=警告不阻断、对勾=通过。</summary>
    private static List<PreflightRow> RunPreflight()
    {
        var rows = new List<PreflightRow>();
        void Item(string mark, string name, string detail) => rows.Add(new PreflightRow(mark, name, detail));

        // ① 管理员权限（红叉：VIP/netsh/服务全依赖）
        var isAdmin = NetProbe.IsAdmin();
        Item(isAdmin ? "✓" : "✗", "管理员权限", isAdmin ? "以管理员身份运行，全部功能可用"
            : "未以管理员运行——VIP 漂移与服务管理不可用。请右键以管理员身份重开控制台");

        // ② 操作系统（红叉：低于产品最低支持版本。三轨产物下限 = Server 2008 SP2 / 内核 6.0.6002；
        //    经 RtlGetVersion 取真实版本，不受 net4x 无 supportedOS GUID 时的 GetVersionEx 谎报影响）
        var os = OsCompat.GetRealVersion();
        Item(os >= OsCompat.MinimumSupported ? "✓" : "✗", "操作系统", $"{os}（要求 Windows Server 2008 SP2 及以上）");

        // ③ 内存（黄：≥4GB 警告不阻断）
        var memGb = Math.Round(NetProbe.TotalMemoryGb(), 1);
        Item(memGb >= 4 ? "✓" : "！", "物理内存", $"{memGb} GB（推荐 ≥4GB）");

        // ④ 磁盘（黄：<10GB 警告）
        try
        {
            var drive = new DriveInfo(AppPaths.ConfigDir);
            var freeGb = Math.Round(drive.TotalFreeSpace / 1024.0 / 1024 / 1024, 1);
            Item(freeGb >= 10 ? "✓" : "！", "数据盘可用空间", $"{freeGb} GB（{drive.RootDirectory}，推荐 ≥10GB）");
        }
        catch { Item("！", "数据盘可用空间", "无法读取"); }

        // ⑤ HotHA 服务状态（信息性）
        var svcRunning = GuiPipe.IsServiceUp();
        Item(svcRunning ? "✓" : "！", "HotHA 后台服务", svcRunning ? "运行中" : "未运行（安装器装完会自启；也可 hotha start）");

        // ⑥ 端口占用（管道可用时走服务探测；服务未运行则本地直测）
        var portRows = svcRunning
            ? GuiPipe.ProbePorts()
            : NetProbe.LocalPortProbe(5390, 5391);
        foreach (var row in portRows ?? new List<GuiPipe.PortRow>())
        {
            var free = row.Status == "free";
            // 心跳/传输端口被自身服务占用属正常；被他人占用才警示
            Item(free || row.Owner?.Contains("Ha.Agent") == true ? "✓" : "！",
                $"端口 {row.Proto.ToUpper()} {row.Port}",
                free ? "空闲" : $"被 {row.Owner} 占用（与本软件冲突时请更换端口）");
        }

        return rows;
    }

    // ============ 角色选择 ============

    private void Role_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string;
        _joinMode = tag == "Join";
        _preferPrimary = tag == "Primary";
        MarkRoleCards();
        BottomHint.Text = "";
        BuildStepList(); // 步骤数在创建/加入两种模式间切换，左栏即时反映
    }

    private void MarkRoleCards()
    {
        SetCardBorder(RolePrimary, !_joinMode && _preferPrimary);
        SetCardBorder(RoleStandby, !_joinMode && !_preferPrimary);
        SetCardBorder(RoleJoin, _joinMode);
    }

    private static void SetCardBorder(Button btn, bool selected)
    {
        if (btn.Template.FindName("bd", btn) is Border bd)
            bd.BorderBrush = selected ? StaticBrushes.Primary : StaticBrushes.GrayBadgeBg;
    }

    // ============ 本机网络（创建模式） ============

    private void InitStep3()
    {
        if (CbLocalIp.Items.Count > 0) return;
        _localIps.Clear();
        foreach (var ip in NetProbe.EnumIps())
        {
            _localIps.Add(ip);
            CbLocalIp.Items.Add($"{ip.Ip}  （{ip.Adapter} /{ip.Prefix}）");
        }
        if (CbLocalIp.Items.Count > 0) CbLocalIp.SelectedIndex = 0;

        if (string.IsNullOrWhiteSpace(TbWitness.Text))
            TbWitness.Text = NetProbe.DefaultGatewayFor(_localIps.Count > 0 ? _localIps[0].Ip : null) ?? "";
    }

    private void CbLocalIp_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CbLocalIp.SelectedIndex < 0 || CbLocalIp.SelectedIndex >= _localIps.Count) return;
        var ip = _localIps[CbLocalIp.SelectedIndex];
        if (string.IsNullOrWhiteSpace(TbWitness.Text) ||
            NetProbe.IsIPv4(TbWitness.Text) == false)
            TbWitness.Text = NetProbe.DefaultGatewayFor(ip.Ip) ?? TbWitness.Text;
    }

    private bool ValidateStep3()
    {
        if (CbLocalIp.SelectedIndex < 0) { BottomHint.Text = "请选择本机心跳 IP"; return false; }
        // 创建向导只配本机（用户决定）：对端不经向导收集，凭配对码加入后由 Agent 侧
        // AdoptJoinSourceAddress 按加入来源回写——本步不再有对端地址输入，无从校验
        if (!int.TryParse(TbHeartbeatPort.Text, out var port) || port is < 1 or > 65535)
        { BottomHint.Text = "心跳端口必须是 1~65535（默认 5390）"; return false; }
        if (!string.IsNullOrWhiteSpace(TbWitness.Text) && !NetProbe.IsIPv4(TbWitness.Text))
        { BottomHint.Text = "见证地址格式不正确（留空可跳过）"; return false; }
        return true;
    }

    // ============ 加入集群（Join 模式） ============

    /// <summary>主节点地址/配对码任一变动即作废已拉取的配置，防止「改了 IP 还用旧 grant 完成加入」。</summary>
    private void TbJoinCode_Changed(object sender, TextChangedEventArgs e) => _joinGrant = null;

    /// <summary>
    /// 连接主节点换取镜像配置：POST /hotha/pair（免集群 Token，凭一次性配对码鉴权）。
    /// HTTP 调用放 Task.Run（同向导管道调用约定：UI 线程不做网络 IO）。
    /// </summary>
    private async void BtnJoin_Click(object sender, RoutedEventArgs e)
    {
        if (!NetProbe.IsIPv4(TbJoinPeerIp.Text)) { JoinResult.Text = "✗ 主节点 IP 格式不正确（示例 192.168.1.2）"; return; }
        if (!int.TryParse(TbJoinPort.Text.Trim(), out var port) || port is < 1 or > 65535)
        { JoinResult.Text = "✗ 传输端口必须是 1~65535（默认 5391）"; return; }
        var code = TbJoinCode.Text.Trim();
        if (code.Length is < 6 or > 9) { JoinResult.Text = "✗ 请输入主节点向导显示的 8 位配对码"; return; }
        if (TbJoinPeerIp.Text.Trim() == "127.0.0.1") { JoinResult.Text = "✗ 主节点 IP 不能是本机回环地址"; return; }

        BtnJoin.IsEnabled = false;
        BtnJoin.Content = "正在连接…";
        // UI 值先在线程池 lambda 外取：lambda 内读 TextBox.Text 属跨线程访问 DispatcherObject
        // （GUI e2e 实测 VerifyAccess 异常、加入请求从未发出——同 BtnPeerEnvCheck_Click 的 ip 先取约定）
        var peerAddr = TbJoinPeerIp.Text.Trim();
        try
        {
            var (ok, cfg, err) = await Task.Run(() =>
                Ha.Net.Transfer.TransferClient.JoinClusterAsync(peerAddr, port, code).GetAwaiter().GetResult());
            if (!ok || cfg is null)
            {
                _joinGrant = null;
                JoinResult.Foreground = StaticBrushes.Danger;
                JoinResult.Text = $"✗ {err}";
                return;
            }
            _joinGrant = cfg;
            JoinResult.Foreground = StaticBrushes.Success;
            JoinResult.Text = "✓ 已连接主节点并获取配置。点「下一步」核对摘要。";
            GuiLocalLog.Info($"向导在线配对成功：已从主节点 {peerAddr} 获取镜像配置（本机角色={(cfg.PreferPrimary ? "主" : "备")}，同步任务 {cfg.SyncJobs.Count} 个）");
        }
        finally
        {
            BtnJoin.IsEnabled = true;
            BtnJoin.Content = "连接并获取配置(_N)";
        }
    }

    /// <summary>加入模式确认页摘要（全部来自主节点下发的镜像配置，仅核对不编辑）。</summary>
    private void FillJoinConfirm()
    {
        if (_joinGrant is not { } g) return;
        var lines = new List<string>
        {
            $"集群名：{g.Name}",
            $"本机角色：{(g.PreferPrimary ? "主节点（镜像反演自对端「备」）" : "备节点（镜像反演自对端「主」）")}",
            $"对端（主节点）：{g.Peer.PeerAddress}　心跳端口 {g.Heartbeat.Port}/UDP",
            $"虚拟 IP：{g.Vip.Ip}/{g.Vip.PrefixLength}",
            $"同步任务：{g.SyncJobs.Count} 个" + (g.SyncJobs.Count > 0
                ? $"（{string.Join("、", g.SyncJobs.Take(5).Select(Summarize))}{(g.SyncJobs.Count > 5 ? " …" : "")}）" : ""),
            $"受控服务：{(g.GuardedServices.Count == 0 ? "（未配置）" : string.Join(", ", g.GuardedServices))}",
            $"回切策略：{(g.Failback.IsAuto ? "自动回切" : "手动回切（推荐）")}"
        };
        JoinConfirmText.Text = string.Join("\r\n", lines);
    }

    /// <summary>执行流水目标：加入模式写入下方 JoinExecLog（创建模式 ExecLog）。</summary>
    private void AppendExec(string line)
    {
        var tb = _joinMode ? JoinExecLog : ExecLog;
        tb.AppendText(line + "\r\n");
        tb.ScrollToEnd();
    }

    /// <summary>完成导航锁定（执行流水期间禁全部导航钮，防重入/防走位；见 FinishAsync 死锁注释）。</summary>
    private void LockNav(bool locked)
    {
        _busy = locked;
        BtnPrev.IsEnabled = !locked && _step > 1;
        BtnNext.IsEnabled = !locked;
        BtnFinish.IsEnabled = !locked;
        BtnCancel.IsEnabled = !locked;
        if (locked) { BtnFinish.Content = "正在执行…"; BottomHint.Text = "正在执行配置……"; }
        else BtnFinish.Content = "完成(_F)";
    }

    /// <summary>
    /// 完成加入（B 侧落地）：本机化适配 → 采纳配对 Token（双机一致的关键一步）→
    /// 保存配置 → 推送服务热加载 → 启动引擎 → 轮询对端心跳确认。管道/轮询调用全部 Task.Run
    /// （ControlClient 全链路无 ConfigureAwait(false)，UI 线程同步 GetResult() 会永久死锁——
    /// 服务在线时点完成即整窗冻结无任何反应，GUI e2e 实测）。
    /// </summary>
    private async Task FinishJoinAsync()
    {
        if (_joinGrant is not { } grant) return;

        // B 侧本地化适配：主节点的镜像描述不了 B 的物理事实
        grant.Self.Name = Environment.MachineName;                     // A 侧只知道 B 的 IP，节点名用本机名
        if (!string.IsNullOrEmpty(grant.Vip.AdapterName) &&
            !NetProbe.EnumIps().Any(x => x.Adapter == grant.Vip.AdapterName))
            grant.Vip.AdapterName = null;                               // 本机无同名网卡 → 交给引擎按心跳网段自动选

        JoinExecLog.Clear();
        LockNav(true);
        try
        {
            AppendExec("-----------开始配置----------");

            AppendExec("开始采纳集群配对 Token……");
            var adoptWarn = "";
            var (adopted, adoptReason) = NodeStateStore.AdoptPairingToken(grant.PairingToken);
            if (adopted) AppendExec("✓ Token 已采纳（双机密钥自动一致）");
            else if (!string.IsNullOrEmpty(adoptReason))
            {
                adoptWarn = adoptReason;
                AppendExec($"△ Token 采纳提示：{adoptReason}");
            }
            else AppendExec("△ Token 未变化（已是配对形态）");
            grant.PairingToken = null;                                  // 用后即清（C3 卫生：本机配置不携带 Token）

            bool hardFail = false;
            AppendExec("开始保存配置文件……");
            try
            {
                ConfigStore.Save(grant);
                AppendExec($"✓ 保存成功：{AppPaths.ConfigFile}");
                GuiLocalLog.Info($"加入集群：配置已保存 {AppPaths.ConfigFile}");
            }
            catch (Exception ex)
            {
                hardFail = true;
                AppendExec($"✗ 保存失败：{ex.Message}");
            }
            if (hardFail)
            {
                AppendExec("-----------配置结束-----------");
                MessageBoxEx.Show(this, $"向导配置失败！\r\n\r\n保存配置文件失败，加入已中止。\r\n\r\n请检查程序是否以管理员身份运行。",
                    "错误", MsgBoxKind.Error);
                return;
            }

            AppendExec("开始推送服务热加载……");
            var (pushOk, pushErr) = await Task.Run(() => GuiPipe.SaveConfig(grant));
            bool engineStarted = false;
            if (pushOk) AppendExec("✓ 服务已热加载新配置");
            else AppendExec($"△ 服务未运行，配置已保存本地（启动服务后自动加载）：{pushErr}");

            AppendExec("开始启动集群引擎……");
            if (pushOk)
            {
                var (startOk, startErr) = await Task.Run(() => GuiPipe.SetEngine(true));
                engineStarted = startOk;
                if (startOk) AppendExec("✓ 引擎启动指令已下发");
                else
                {
                    AppendExec($"✗ 引擎启动指令未成功：{startErr}");
                    GuiLocalLog.Warn($"引擎启动指令未成功：{startErr}");
                }
            }
            else AppendExec("△ 跳过（服务未运行）");

            // 心跳确认：引擎启动后轮询快照 PeerAlive（A 机引擎在跑、向 B 发心跳；B 收到即双向通道建立）
            var peerAlive = false;
            if (engineStarted)
            {
                AppendExec("等待与主节点建立心跳（最多 15 秒）……");
                BottomHint.Text = "正在等待与主节点建立心跳…";
                for (var i = 0; i < 15 && !peerAlive; i++)
                {
                    await Task.Delay(1000);
                    var (ok, st, _) = await Task.Run(GuiPipe.GetStatus);
                    peerAlive = ok && st is { PeerAlive: true };
                }
                AppendExec(peerAlive
                    ? "✓ 对端心跳已确认，双向通道建立"
                    : "✗ 15 秒内未确认对端心跳（检查主节点引擎是否运行、防火墙是否放行 UDP 5390）");
            }

            AppendExec("-----------配置结束-----------");
            GuiLocalLog.Info($"向导加入集群完成：服务推送={(pushOk ? "成功" : "离线保存")}，引擎={(engineStarted ? "已启动" : "待服务启动")}，对端心跳={(peerAlive ? "已确认" : "未确认")}");
            var msg = engineStarted
                ? peerAlive
                    ? "✓ 已加入集群，并与主节点心跳互通。\r\n\r\n数据首全量同步视数据量可能耗时较长，可到「首页仪表盘」查看进度。"
                    : "配置已保存、引擎已启动，但 15 秒内未确认对端心跳。\r\n\r\n请检查：主节点引擎是否在运行、双方防火墙是否放行心跳端口（UDP 5390）。可稍后在「首页仪表盘」观察对端状态。"
                : "配置已保存到本地。HotHA 服务当前未运行，启动服务后将自动加载并运行。\r\n\r\n（服务安装后自启；也可在服务管理器中启动 HotHA）";
            if (adoptWarn != "") msg += $"\r\n\r\n⚠ Token 采纳提示：{adoptWarn}";
            _completed = true;
            MessageBoxEx.Show(this, msg, "加入集群",
                engineStarted && peerAlive ? MsgBoxKind.Info : MsgBoxKind.Warn);
            Close();
        }
        finally
        {
            LockNav(false);
        }
    }

    // ============ VIP ============

    private void InitStep4()
    {
        if (string.IsNullOrWhiteSpace(TbVip.Text) && _localIps.Count > 0 && CbLocalIp.SelectedIndex >= 0)
        {
            var local = _localIps[CbLocalIp.SelectedIndex];
            if (TrySuggestVip(local.Ip, local.Prefix, out var suggest))
                TbVip.Text = suggest;
        }
        if (CbVipAdapter.Items.Count == 0)
        {
            foreach (var nic in NetProbe.EnumIps().Select(x => x.Adapter).Distinct())
                CbVipAdapter.Items.Add(nic);
            // 编辑模式回填已保存网卡；已不存在的网卡回退第一块（同 FinishJoinAsync 引擎自动选网卡兜底）
            var ai = CbVipAdapter.Items.IndexOf(_vipAdapterPrefill);
            CbVipAdapter.SelectedIndex = ai >= 0 ? ai : (CbVipAdapter.Items.Count > 0 ? 0 : -1);
        }
    }

    private static bool TrySuggestVip(string localIp, int prefix, out string vip)
    {
        vip = "";
        if (!NetProbe.IsIPv4(localIp)) return false;
        var b = localIp.Split('.').Select(int.Parse).ToArray();
        if (prefix == 24 && b[3] is >= 1 and <= 254)
        {
            vip = $"{b[0]}.{b[1]}.{b[2]}.250";
            return true;
        }
        return false;
    }

    private void TbVip_Changed(object sender, TextChangedEventArgs e) => _vipChecked = false;

    private bool ValidateStep4()
    {
        if (!NetProbe.IsIPv4(TbVip.Text)) { BottomHint.Text = "VIP 格式不正确"; return false; }
        if (!int.TryParse(TbVipPrefix.Text, out var p) || p is < 8 or > 32)
        { BottomHint.Text = "掩码位数 8~32（家用/办公一般填 24）"; return false; }
        if (!_vipChecked)
        { BottomHint.Text = "请先点「检查 VIP 未被占用」并通过检查"; return false; }
        return true;
    }

    private void BtnCheckVip_Click(object sender, RoutedEventArgs e)
    {
        if (!NetProbe.IsIPv4(TbVip.Text)) { VipCheckResult.Text = "VIP 格式不正确"; return; }
        var vip = TbVip.Text.Trim();
        if (vip == "127.0.0.1") { VipCheckResult.Text = "不能用回环地址"; return; }

        var alreadyHeld = NetProbe.EnumIps().Any(x => x.Ip == vip);
        if (alreadyHeld)
        {
            _vipChecked = true;
            VipCheckResult.Text = "✓ VIP 已绑定在本机（继续使用）";
            VipCheckResult.Foreground = StaticBrushes.Success;
            return;
        }

        VipCheckResult.Text = "正在检查占用…";
        var reachable = NetProbe.Ping(vip, 1500);
        if (reachable)
        {
            _vipChecked = false;
            VipCheckResult.Text = "✗ 该 IP 有设备响应，已被占用，请换一个";
            VipCheckResult.Foreground = StaticBrushes.Danger;
        }
        else
        {
            _vipChecked = true;
            VipCheckResult.Text = "✓ 无人使用，可用作虚拟 IP";
            VipCheckResult.Foreground = StaticBrushes.Success;
            GuiLocalLog.Info($"向导检查 VIP {vip}：未被占用");
        }
    }

    // ============ 同步任务 ============

    private void RefreshJobList()
    {
        JobList.Items.Clear();
        foreach (var j in _jobs)
        {
            JobList.Items.Add(new
            {
                Name = string.IsNullOrEmpty(j.Name) ? j.Id : j.Name,
                KindText = Zh.Kind(j.Kind),
                Detail = Summarize(j)
            });
        }
    }

    private static string Summarize(SyncJobDefinition j) => j.Kind switch
    {
        SyncKind.MySql => $"{DictVal.Get(j.Settings, "host")}:{DictVal.Get(j.Settings, "port")}",
        SyncKind.SqlServer => $"{DictVal.Get(j.Settings, "instance")} / {DictVal.Get(j.Settings, "database")}",
        SyncKind.PostgreSql => $"{DictVal.Get(j.Settings, "host")}:{DictVal.Get(j.Settings, "port")}",
        _ => $"{DictVal.Get(j.Settings, "sourceDir")} → {DictVal.Get(j.Settings, "targetDir")}"
    };

    private IReadOnlyCollection<string> JobNames() =>
        _jobs.Select(j => string.IsNullOrEmpty(j.Name) ? j.Id : j.Name).ToList();

    private void BtnAddJob_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TaskEditorDialog(existingNames: JobNames()) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is { } job)
        {
            _jobs.Add(job);
            RefreshJobList();
            GuiLocalLog.Info($"向导添加同步任务：{job.Name}（{Zh.Kind(job.Kind)}）");
        }
    }

    private void BtnRemoveJob_Click(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedIndex < 0) return;
        _jobs.RemoveAt(JobList.SelectedIndex);
        RefreshJobList();
    }

    /// <summary>
    /// 自动扫描本机数据库实例（probe.db 三库全扫；服务未运行时提示先启动服务）。
    /// 管道调用最长 10s，放 Task.Run 避免按钮卡死 UI；结果同时驱动下方实例下拉（选中后一键带参数添加任务）。
    /// </summary>
    private async void BtnScanDb_Click(object sender, RoutedEventArgs e)
    {
        BtnScanDb.IsEnabled = false;
        DbScanResult.Text = "正在扫描…";
        try
        {
            var found = await Task.Run(() => GuiPipe.ProbeDb("all"));
            if (found is null || found.Count == 0)
            {
                DbInstancePanel.Visibility = Visibility.Collapsed;
                DbScanResult.Text = "未发现数据库实例（需后台服务运行以扫描服务名/注册表/端口）。装好数据库后可重试，或点「添加任务」手动填写。";
                return;
            }

            _dbRows = found;
            CbDbInstance.Items.Clear();
            foreach (var f in found)
                CbDbInstance.Items.Add($"{Zh.KindName(f.Kind)}：{f.Name}（端口 {f.Port}" +
                    $"{(string.IsNullOrEmpty(f.Version) ? "" : $"，版本 {f.Version}")}）");
            CbDbInstance.SelectedIndex = 0;
            DbInstancePanel.Visibility = Visibility.Visible;

            var lines = found.Select(f => $"· {Zh.KindName(f.Kind)}：{f.Name}（端口 {f.Port}{(string.IsNullOrEmpty(f.Version) ? "" : $"，版本 {f.Version}")}，来源 {f.Source}）");
            DbScanResult.Text = "发现以下实例，可在下方下拉选中后点「按所选实例添加任务」自动带出参数：\r\n" + string.Join("\r\n", lines);
            GuiLocalLog.Info($"向导扫描数据库实例：{found.Count} 个");
        }
        finally
        {
            BtnScanDb.IsEnabled = true;
        }
    }

    /// <summary>按扫描选中实例新建任务：DbProbe 行 → 预填参数（本机实例 → host=127.0.0.1；SQL Server 命名实例 → 127.0.0.1\名）。</summary>
    private void BtnAddScannedJob_Click(object sender, RoutedEventArgs e)
    {
        if (CbDbInstance.SelectedIndex < 0 || CbDbInstance.SelectedIndex >= _dbRows.Count)
        {
            BottomHint.Text = "请先在下拉框选中一个扫描出的实例";
            return;
        }
        var row = _dbRows[CbDbInstance.SelectedIndex];

        SyncJobPrefill? prefill = row.Kind.ToLowerInvariant() switch
        {
            "mysql" => new SyncJobPrefill(SyncKind.MySql, Host: "127.0.0.1", Port: row.Port.ToString()),
            "sqlserver" => new SyncJobPrefill(SyncKind.SqlServer,
                // 默认实例两种来源形态：服务扫描=MSSQLSERVER（服务名），端口探测=默认实例——都直连主机不带 \实例名
                InstanceName: row.Name is "默认实例" or "MSSQLSERVER" ? "127.0.0.1" : $@"127.0.0.1\{row.Name}"),
            "postgresql" or "postgres" => new SyncJobPrefill(SyncKind.PostgreSql, Host: "127.0.0.1", Port: row.Port.ToString()),
            _ => null
        };
        if (prefill is null)
        {
            BottomHint.Text = $"无法识别的实例类型：{row.Kind}";
            return;
        }

        var dlg = new TaskEditorDialog(prefill, JobNames()) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is { } job)
        {
            _jobs.Add(job);
            RefreshJobList();
            GuiLocalLog.Info($"向导按扫描实例添加同步任务：{job.Name}（{Zh.Kind(job.Kind)}）");
            BottomHint.Text = "";
        }
    }

    // ============ 配置详细信息 / 完成 ============

    /// <summary>创建模式末页摘要（配置详细信息，末页只读核对）。</summary>
    private void FillSummary()
    {
        var local = CbLocalIp.SelectedIndex >= 0 && CbLocalIp.SelectedIndex < _localIps.Count
            ? _localIps[CbLocalIp.SelectedIndex] : null;
        var witness = TbWitness.Text.Trim();
        var vipAdapter = CbVipAdapter.SelectedItem as string;
        var guarded = TbGuardedServices.Text.Trim();
        var lines = new List<string>
        {
            "集群名：ha-cluster",
            $"本机角色：{(_preferPrimary ? "主节点（业务在本机运行）" : "备节点（本机待命同步）")}",
            local is null ? "本机心跳 IP：（未选择）" : $"本机心跳 IP：{local.Ip}（{local.Adapter} /{local.Prefix}）",
            $"心跳端口：{TbHeartbeatPort.Text.Trim()}/UDP",
            $"见证地址：{(witness.Length == 0 ? "（未配置）" : witness)}",
            $"虚拟 IP：{TbVip.Text.Trim()}/{TbVipPrefix.Text.Trim()}{(string.IsNullOrEmpty(vipAdapter) ? "" : $"（{vipAdapter}）")}",
            $"同步任务：{_jobs.Count} 个" + (_jobs.Count > 0
                ? $"（{string.Join("、", _jobs.Take(5).Select(Summarize))}{(_jobs.Count > 5 ? " …" : "")}）" : ""),
            $"受控服务：{(guarded.Length == 0 ? "（未配置）" : guarded)}",
            $"回切策略：{(CbFailback.SelectedIndex == 1 ? "自动回切" : "手动回切（推荐）")}"
        };
        SummaryText.Text = string.Join("\r\n", lines);
    }

    /// <summary>
    /// 完成向导（创建侧）：保存配置 → 推送服务热加载 → 下发引擎启动 →（服务在线时）
    /// 弹一次性配对码窗引导对端加入。管道调用放 Task.Run——ControlClient 全链路无 ConfigureAwait(false)，
    /// UI 线程同步 GetResult() 时 continuation 会 Post 回被阻塞的 Dispatcher 造成永久死锁
    /// （WhenAny 硬超时的 continuation 同样需要 Dispatcher，救不了），服务在线时点「完成」即整窗冻结无任何反应。
    /// 保存失败=硬失败：流水打 ✗ 后中止并弹「向导配置失败！」；服务未运行=软失败 △ 继续（离线保存合法）。
    /// </summary>
    private async Task FinishAsync()
    {
        // Go() 会清空 BottomHint：先留住校验失败原因，跳回对应步后回填（否则用户看不到被拒原因）
        if (!ValidateStep3()) { var reason = BottomHint.Text; Go(4); BottomHint.Text = reason; return; }
        if (!ValidateStep4()) { var reason = BottomHint.Text; Go(5); BottomHint.Text = reason; return; }

        var local = _localIps[CbLocalIp.SelectedIndex];

        // 对端地址不经创建向导收集（用户决定：向导只配本机）：新装机器=待配对空（对端凭配对码
        // 加入后由 Agent 侧 AdoptJoinSourceAddress 按加入来源回写）；已配对机器重跑向导保留
        // 现有对端描述，避免把已建立的集群抹回待配对态。引擎语义：Peer.PeerAddress=对端可达
        // 地址（心跳发送/来源白名单/对端命令目标），历史坑：曾按镜像写本机 IP 导致心跳发给自己
        var existing = ConfigStore.TryLoad();
        var peerAddr = existing?.Peer.PeerAddress ?? "";
        var peerName = string.IsNullOrEmpty(peerAddr) ? "" : existing!.Peer.Name;

        var cfg = new ClusterConfig
        {
            Version = ClusterConfig.CurrentVersion,
            Name = "ha-cluster",
            PreferPrimary = _preferPrimary,
            Self = new NodeInfo
            {
                Name = Environment.MachineName,
                LocalAddress = local.Ip,
                PeerAddress = peerAddr,
                HeartbeatPort = int.Parse(TbHeartbeatPort.Text.Trim())
            },
            Peer = new NodeInfo
            {
                Name = peerName,
                PeerAddress = peerAddr,
                LocalAddress = peerAddr,
                HeartbeatPort = int.Parse(TbHeartbeatPort.Text.Trim())
            },
            Heartbeat = new HeartbeatConfig
            {
                Port = int.Parse(TbHeartbeatPort.Text.Trim()),
                WitnessAddress = string.IsNullOrWhiteSpace(TbWitness.Text) ? null : TbWitness.Text.Trim()
            },
            Vip = new VipConfig
            {
                Ip = TbVip.Text.Trim(),
                PrefixLength = int.Parse(TbVipPrefix.Text.Trim()),
                AdapterName = CbVipAdapter.SelectedItem as string
            },
            Failback = new FailbackConfig
            {
                Policy = CbFailback.SelectedIndex == 1 ? "Auto" : "Manual"
            },
            GuardedServices = TbGuardedServices.Text
                .SplitTrim(',', ';')
                .ToList(),
            SyncJobs = _jobs.Select(j => new SyncJobDefinition
            {
                Id = j.Id,
                Kind = j.Kind,
                Name = j.Name,
                Enabled = j.Enabled,
                Settings = new Dictionary<string, string>(j.Settings),
                WaitForCatchUpOnFailover = j.WaitForCatchUpOnFailover
            }).ToList()
        };

        ExecLog.Clear();
        LockNav(true);
        try
        {
            AppendExec("-----------开始配置----------");

            AppendExec("开始保存配置文件……");
            try
            {
                ConfigStore.Save(cfg);
                AppendExec($"✓ 保存成功：{AppPaths.ConfigFile}");
                GuiLocalLog.Info($"集群配置已保存：{AppPaths.ConfigFile}");
            }
            catch (Exception ex)
            {
                AppendExec($"✗ 保存失败：{ex.Message}");
                AppendExec("-----------配置结束-----------");
                MessageBoxEx.Show(this, $"向导配置失败！\r\n\r\n保存配置文件失败，配置已中止。\r\n\r\n请检查程序是否以管理员身份运行。",
                    "错误", MsgBoxKind.Error);
                return;
            }

            AppendExec("开始推送服务热加载……");
            var (pushOk, pushErr) = await Task.Run(() => GuiPipe.SaveConfig(cfg));
            if (pushOk) AppendExec("✓ 服务已热加载新配置");
            else AppendExec($"△ 服务未运行，配置已保存本地（启动服务后自动加载）：{pushErr}");

            AppendExec("开始启动集群引擎……");
            if (pushOk)
            {
                var (startOk, startErr) = await Task.Run(() => GuiPipe.SetEngine(true));
                if (startOk) AppendExec("✓ 引擎启动指令已下发");
                else
                {
                    AppendExec($"✗ 引擎启动指令未成功：{startErr}");
                    GuiLocalLog.Warn($"引擎启动指令未成功：{startErr}");
                }
            }
            else AppendExec("△ 跳过（服务未运行）");

            AppendExec("-----------配置结束-----------");
            _preflightPassed = false;   // 下一轮向导重走预检

            if (pushOk)
            {
                // 在线配对引导（行业 join-token 范式）：弹一次性配对码窗，对端向导「加入现有集群」即可，
                // 心跳/VIP/任务/Token 全部自动对齐；「导出配置文件」降级为窗内离线兜底按钮。
                // 新装机器此时对端地址为空（待配对）：对端加入成功即按加入来源自动回写本机对端地址
                if (string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress))
                    GuiLocalLog.Info("本机配置完成（待配对形态）：对端凭配对码加入后，"
                        + "本机对端地址将自动回写并热重载建立心跳（无需重跑向导）");
                _completed = true;
                var dlg = new PairCodeDialog { Owner = this, LocalIp = local.Ip };
                dlg.ShowDialog();
                if (dlg.ExportRequested) ExportPeer(cfg);
                Close();
                return;
            }

            // 服务离线：配置已本地保存（合法终态），询问是否顺带导出对端配置文件离线拷贝
            _completed = true;
            if (MessageBoxEx.Ask(this,
                    $"配置已保存到：\r\n{AppPaths.ConfigFile}\r\n\r\n" +
                    "服务当前未运行。启动 HotHA Agent 服务后配置将自动加载（在线配对端点也将随之可用）。\r\n\r\n" +
                    "对端机器待本机服务启动后可走向导「加入现有集群」；或现在导出对端配置文件离线拷贝。\r\n现在导出吗？",
                    "配置完成", MsgBoxKind.Query))
            {
                ExportPeer(cfg);
            }
            MessageBoxEx.Show(this, "配置已保存到本地。HotHA 服务启动后将自动加载并运行集群引擎。", "配置完成", MsgBoxKind.Warn);
            Close();
        }
        finally
        {
            LockNav(false);
        }
    }

    private void ExportPeer(ClusterConfig cfg)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出对端配置文件",
            Filter = "集群配置 (*.json)|*.json",
            FileName = $"cluster-peer-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            // 向导配对（审计缺陷 C3）：导出文件携带本机 Token，对端 Agent 加载时自动采纳——
            // 双机 Token 自动一致，免去手工同步 token.txt（否则默认各自随机生成：HTTP 互 401、HMAC 互拒）
            var peerCfg = PeerConfigExporter.BuildPeer(cfg);
            peerCfg.PairingToken = Ha.Core.Support.NodeStateStore.GetOrCreateToken().Token;
            ConfigStore.Save(peerCfg, dlg.FileName);
            GuiLocalLog.Info($"已导出对端配置：{dlg.FileName}");
            MessageBoxEx.Show(this,
                $"已导出：\r\n{dlg.FileName}\r\n\r\n拷贝到对端机器，放入目录：\r\n{AppPaths.ConfigDir}\r\n（重命名为 cluster.json）即可。\r\n\r\n" +
                "文件已内含集群配对 Token（对端导入后自动生效），请妥善保管，勿放入共享目录。",
                "导出成功", MsgBoxKind.Info);
        }
        catch (Exception ex)
        {
            MessageBoxEx.Show(this, $"导出失败：{ex.Message}", "错误", MsgBoxKind.Error);
        }
    }
}
