using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Pages;

/// <summary>
/// 6 步配置向导：①环境预检 ②角色 ③心跳与对端（自动探测）④VIP（占用检查）⑤同步任务（含 DB 自动扫描）⑥受控服务+回切策略 → 保存 cluster.json + 推送服务热加载 + 导出对端配置。
/// 目标：全部自动填默认值，用户只点「下一步」即可完成。
/// </summary>
public partial class WizardPage : UserControl
{
    private int _step = 1;
    private bool _preferPrimary = true;      // Step2 选择
    private bool _vipChecked;                // Step4 VIP 占用检查通过标记
    private bool _preflightPassed;           // Step1 预检通过标记（红叉项阻断）
    private readonly List<SyncJobDefinition> _jobs = new();
    private readonly List<NetProbe.IpEntry> _localIps = new();
    private List<GuiPipe.DbRow> _dbRows = new();   // 最近一次扫描结果（驱动实例下拉）

    public WizardPage()
    {
        InitializeComponent();
        LoadExisting();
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
        TbPeerIp.Text = cfg.Self.PeerAddress;
        TbHeartbeatPort.Text = cfg.Heartbeat.Port.ToString();
        TbWitness.Text = cfg.Heartbeat.WitnessAddress ?? "";
        TbVip.Text = cfg.Vip.Ip;
        TbVipPrefix.Text = cfg.Vip.PrefixLength.ToString();
        TbGuardedServices.Text = string.Join(", ", cfg.GuardedServices);
        CbFailback.SelectedIndex = cfg.Failback.IsAuto ? 1 : 0;
        _jobs.AddRange(cfg.SyncJobs);
        RefreshJobList();

        BottomHint.Text = "检测到已有配置，已为您预填。修改后点「下一步」走完向导即可重新保存。";
    }

    // ============ 步骤导航 ============

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 1) Go(_step - 1);
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case 1:
                if (!_preflightPassed) { BottomHint.Text = "请先完成环境预检（红叉项需解决后重新检查）"; return; }
                Go(2);
                break;
            case 2:
                Go(3);
                break;
            case 3:
                if (!ValidateStep3()) return;
                Go(4);
                break;
            case 4:
                if (!ValidateStep4()) return;
                Go(5);
                break;
            case 5:
                RefreshJobList();
                Go(6);
                break;
            case 6:
                Finish();
                break;
        }
    }

    private void Go(int step)
    {
        _step = step;
        Step1.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;
        Step5.Visibility = step == 5 ? Visibility.Visible : Visibility.Collapsed;
        Step6.Visibility = step == 6 ? Visibility.Visible : Visibility.Collapsed;

        var heads = new (Ellipse Dot, TextBlock Label, int Index)[]
        {
            (Step1Dot, Step1Text, 1), (Step2Dot, Step2Text, 2), (Step3Dot, Step3Text, 3),
            (Step4Dot, Step4Text, 4), (Step5Dot, Step5Text, 5), (Step6Dot, Step6Text, 6)
        };
        foreach (var (dot, label, index) in heads)
        {
            bool active = index == step;
            bool done = index < step;
            dot.Fill = active ? StaticBrushes.Primary : done ? StaticBrushes.Success : StaticBrushes.GrayBadgeBg;
            label.Foreground = active ? StaticBrushes.Primary : done ? StaticBrushes.Success : StaticBrushes.Muted;
            label.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }

        BtnPrev.IsEnabled = step > 1;
        BtnNext.Content = step == 6 ? "完成并启动集群" : "下一步";
        BottomHint.Text = "";

        if (step == 3) InitStep3();
        if (step == 4) InitStep4();
    }

    // ============ Step1 环境预检 ============

    private void BtnPreflight_Click(object sender, RoutedEventArgs e)
    {
        BtnPreflight.IsEnabled = false;
        PreflightList.Items.Clear();
        var blockers = 0;

        void Item(string mark, string name, string detail)
        {
            PreflightList.Items.Add($"{mark}  {name} — {detail}");
            if (mark == "✗") blockers++;
        }

        // ① 管理员权限（红叉：VIP/netsh/服务全依赖）
        var isAdmin = NetProbe.IsAdmin();
        Item(isAdmin ? "✓" : "✗", "管理员权限", isAdmin ? "以管理员身份运行，全部功能可用"
            : "未以管理员运行——VIP 漂移与服务管理不可用。请右键以管理员身份重开控制台");

        // ② 操作系统（红叉：<Win10 不支持）
        var os = Environment.OSVersion;
        Item(os.Version.Major >= 10 ? "✓" : "✗", "操作系统", $"{os.VersionString}（要求 Win10 1607 / Server 2016+）");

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

        _preflightPassed = blockers == 0;
        PreflightSummary.Text = blockers == 0
            ? "✓ 预检通过，可进入下一步。"
            : $"✗ 有 {blockers} 项必须解决（标 ✗ 项），处理后点「开始检查」重试。";
        PreflightSummary.Foreground = blockers == 0 ? StaticBrushes.Success : StaticBrushes.Danger;
        BtnPreflight.IsEnabled = true;
        GuiLocalLog.Info($"向导环境预检：{(blockers == 0 ? "通过" : $"{blockers} 项阻断")}");
    }

    // ============ Step2 角色 ============

    private void Role_Click(object sender, RoutedEventArgs e)
    {
        _preferPrimary = (sender as Button)?.Tag as string == "Primary";
        MarkRoleCards();
        BottomHint.Text = "";
    }

    private void MarkRoleCards()
    {
        SetCardBorder(RolePrimary, _preferPrimary);
        SetCardBorder(RoleStandby, !_preferPrimary);
    }

    private static void SetCardBorder(Button btn, bool selected)
    {
        if (btn.Template.FindName("bd", btn) is Border bd)
            bd.BorderBrush = selected ? StaticBrushes.Primary : StaticBrushes.GrayBadgeBg;
    }

    // ============ Step3 心跳网络 ============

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

    private void TbPeerIp_Changed(object sender, TextChangedEventArgs e) => _vipChecked = false;

    private bool ValidateStep3()
    {
        if (CbLocalIp.SelectedIndex < 0) { BottomHint.Text = "请选择本机心跳 IP"; return false; }
        if (!NetProbe.IsIPv4(TbPeerIp.Text)) { BottomHint.Text = "对端 IP 格式不正确（示例 192.168.1.2）"; return false; }
        var local = _localIps[CbLocalIp.SelectedIndex].Ip;
        if (local == TbPeerIp.Text.Trim()) { BottomHint.Text = "对端 IP 不能等于本机 IP"; return false; }
        if (!int.TryParse(TbHeartbeatPort.Text, out var port) || port is < 1 or > 65535)
        { BottomHint.Text = "心跳端口必须是 1~65535（默认 5390）"; return false; }
        if (!string.IsNullOrWhiteSpace(TbWitness.Text) && !NetProbe.IsIPv4(TbWitness.Text))
        { BottomHint.Text = "见证地址格式不正确（留空可跳过）"; return false; }
        if (TbPeerIp.Text.Trim() == "127.0.0.1") { BottomHint.Text = "对端 IP 不能是回环地址"; return false; }
        return true;
    }

    private void BtnPingPeer_Click(object sender, RoutedEventArgs e)
    {
        if (!NetProbe.IsIPv4(TbPeerIp.Text)) { PingPeerResult.Text = "先填对端 IP"; return; }
        PingPeerResult.Text = "正在 ping…";
        var ok = NetProbe.Ping(TbPeerIp.Text.Trim());
        PingPeerResult.Text = ok ? "✓ 对端可达" : "✗ ping 不通（对端未开机/防火墙拦截，仍可保存配置）";
        PingPeerResult.Foreground = ok ? StaticBrushes.Success : StaticBrushes.Danger;
        GuiLocalLog.Info($"向导测试对端 {TbPeerIp.Text} 连通：{(ok ? "可达" : "不可达")}");
    }

    /// <summary>
    /// 双机环境检查（全部黄牌不阻断，逐项注明原因）：①ping 对端 ②双机时间偏差（经对端 /hotha/info serverTimeUtc，>5s 警告）
    /// ③现有同步任务目标盘剩余空间（&lt;10GB 警告）。网络探测与 HTTP 请求放 Task.Run，避免按钮冻结 UI。
    /// </summary>
    private async void BtnPeerEnvCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!NetProbe.IsIPv4(TbPeerIp.Text)) { PeerEnvResult.Text = "先填对端 IP 再检查"; return; }

        BtnPeerEnvCheck.IsEnabled = false;
        PeerEnvResult.Text = "正在检查…";
        var ip = TbPeerIp.Text.Trim();
        var lines = new List<string>();

        try
        {
            // ① 连通性（失败不阻断，注明可能原因；时间偏差依赖此通道，失败时一并跳过）
            var pingOk = await Task.Run(() => NetProbe.Ping(ip, 1500));
            lines.Add(pingOk ? "✓ 对端网络可达"
                : "！ 对端 ping 不通（未开机或防火墙禁 ICMP，不阻断；下方时间检查将不可用）");

            // ② 时间偏差：与引擎同协议（HTTP /hotha/info + X-HotHA-Token），偏差=对端时间-本机时间（RTT 半程补偿）
            if (pingOk)
            {
                var (ok, skew, err) = await Task.Run(() => NetProbe.PeerTimeSkew(ip));
                if (ok)
                    lines.Add(Math.Abs(skew) > 5
                        ? $"！ 双机时间偏差 {Math.Abs(skew):0.0} 秒（>5s）——影响 binlog/WAL 一致性判断，建议两机执行 w32tm /resync 或配置同一 NTP 源"
                        : $"✓ 双机时间偏差 {Math.Abs(skew):0.0} 秒（正常）");
                else
                    lines.Add($"！ 无法获取对端时间（{err}）——对端未安装/未启动 HotHA 或 5391 端口不通，不阻断");
            }

            // ③ 现有同步任务目标盘空间（备机接收数据的落盘位置；网络路径/本机不存在的目录跳过并注明）
            var targetDirs = JobLocalTargetDirs(_jobs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (targetDirs.Count == 0)
                lines.Add("· 尚未配置同步任务，跳过目标盘空间检查");
            foreach (var dir in targetDirs)
            {
                if (!Directory.Exists(dir))
                {
                    lines.Add($"· 跳过 {dir}（本机不存在，可能位于对端）");
                    continue;
                }
                var (known, freeGb, root) = await Task.Run(() => NetProbe.LocalDriveFreeGb(dir));
                lines.Add(known
                    ? (freeGb < 10
                        ? $"！ 目标盘 {root} 仅剩 {freeGb:0.0} GB（{dir}）<10GB——首全量同步可能写满磁盘"
                        : $"✓ 目标盘 {root} 剩余 {freeGb:0.0} GB（{dir}）")
                    : $"· 跳过 {dir}（非本地盘）");
            }
        }
        finally
        {
            BtnPeerEnvCheck.IsEnabled = true;
        }

        PeerEnvResult.Text = string.Join("\r\n", lines);
        GuiLocalLog.Info($"向导双机环境检查 {ip}：{lines.Count(x => x.StartsWith('！'))} 项警告");
    }

    /// <summary>提取任务在本机落盘的目标目录（Files=targetDir/DestDir；SqlServer=backupDir；数据库原生复制无本机目录）。</summary>
    private static IEnumerable<string> JobLocalTargetDirs(IEnumerable<SyncJobDefinition> jobs)
    {
        foreach (var j in jobs)
        {
            switch (j.Kind)
            {
                case SyncKind.Files:
                    var t = j.Settings.GetValueOrDefault("targetDir") ?? j.Settings.GetValueOrDefault("DestDir");
                    if (!string.IsNullOrWhiteSpace(t)) yield return t;
                    break;
                case SyncKind.SqlServer:
                    var b = j.Settings.GetValueOrDefault("backupDir");
                    if (!string.IsNullOrWhiteSpace(b)) yield return b;
                    break;
            }
        }
    }

    // ============ Step4 VIP ============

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
            if (CbVipAdapter.Items.Count > 0) CbVipAdapter.SelectedIndex = 0;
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

    // ============ Step5 同步任务 ============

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
        SyncKind.MySql => $"{j.Settings.GetValueOrDefault("host")}:{j.Settings.GetValueOrDefault("port")}",
        SyncKind.SqlServer => $"{j.Settings.GetValueOrDefault("instance")} / {j.Settings.GetValueOrDefault("database")}",
        SyncKind.PostgreSql => $"{j.Settings.GetValueOrDefault("host")}:{j.Settings.GetValueOrDefault("port")}",
        _ => $"{j.Settings.GetValueOrDefault("sourceDir")} → {j.Settings.GetValueOrDefault("targetDir")}"
    };

    private void BtnAddJob_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SyncJobDialog { Owner = Window.GetWindow(this) };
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
            "mysql" => new SyncJobPrefill(SyncKind.MySql, Host: "127.0.0.1", Port: row.Port),
            "sqlserver" => new SyncJobPrefill(SyncKind.SqlServer,
                // 默认实例两种来源形态：服务扫描=MSSQLSERVER（服务名），端口探测=默认实例——都直连主机不带 \实例名
                InstanceName: row.Name is "默认实例" or "MSSQLSERVER" ? "127.0.0.1" : $@"127.0.0.1\{row.Name}"),
            "postgresql" or "postgres" => new SyncJobPrefill(SyncKind.PostgreSql, Host: "127.0.0.1", Port: row.Port),
            _ => null
        };
        if (prefill is null)
        {
            BottomHint.Text = $"无法识别的实例类型：{row.Kind}";
            return;
        }

        var dlg = new SyncJobDialog(prefill) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.Result is { } job)
        {
            _jobs.Add(job);
            RefreshJobList();
            GuiLocalLog.Info($"向导按扫描实例添加同步任务：{job.Name}（{Zh.Kind(job.Kind)}）");
            BottomHint.Text = "";
        }
    }

    // ============ Step6/完成 ============

    private void Finish()
    {
        if (!ValidateStep3()) { Go(3); return; }

        var local = _localIps[CbLocalIp.SelectedIndex];

        var cfg = new ClusterConfig
        {
            Version = ClusterConfig.CurrentVersion,
            Name = "ha-cluster",
            PreferPrimary = _preferPrimary,
            Self = new NodeInfo
            {
                Name = Environment.MachineName,
                LocalAddress = local.Ip,
                PeerAddress = TbPeerIp.Text.Trim(),
                HeartbeatPort = int.Parse(TbHeartbeatPort.Text.Trim())
            },
            Peer = new NodeInfo
            {
                Name = TbPeerIp.Text.Trim(),
                PeerAddress = local.Ip,
                LocalAddress = TbPeerIp.Text.Trim(),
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
                .Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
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

        try
        {
            ConfigStore.Save(cfg);
            GuiLocalLog.Info($"集群配置已保存：{AppPaths.ConfigFile}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"保存配置失败：{ex.Message}\r\n\r\n请检查程序是否以管理员身份运行。",
                "HotHA", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var (pushOk, pushErr) = GuiPipe.SaveConfig(cfg);
        bool engineStarted = false;
        if (pushOk)
        {
            var (startOk, startErr) = GuiPipe.SetEngine(true);
            engineStarted = startOk;
            if (!startOk) GuiLocalLog.Warn($"引擎启动指令未成功：{startErr}");
        }
        else
        {
            GuiLocalLog.Warn($"服务未运行，配置已保存到本地，启动服务后将自动加载：{pushErr}");
        }

        var msg = pushOk
            ? $"集群配置已保存并推送到服务。{(engineStarted ? "引擎启动指令已下发。" : "")}\r\n\r\n" +
              "接下来请在对端机器上运行相同向导：\r\n" +
              $"  · 角色：选择与本次相反（本次=「{(_preferPrimary ? "本机做主节点" : "本机做备节点")}\"）\r\n" +
              $"  · 心跳 IP 互换：对端填本机 IP {local.Ip}\r\n\r\n" +
              "也可以直接导出对端配置文件拷贝过去使用。现在导出吗？"
            : $"配置已保存到：\r\n{AppPaths.ConfigFile}\r\n\r\n" +
              "服务当前未运行。启动 HotHA Agent 服务后配置将自动加载。\r\n\r\n" +
              "请在对端机器运行相同向导（选择相反角色），配置将自动对齐。\r\n现在导出对端配置文件吗？";

        if (MessageBox.Show(Window.GetWindow(this), msg, "配置完成",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            ExportPeer(cfg);
        }

        Go(1);
        _preflightPassed = false;   // 下一轮向导重走预检
        BottomHint.Text = "✓ 配置已保存。可到「首页仪表盘」查看集群状态。";
    }

    private void ExportPeer(ClusterConfig cfg)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出对端配置文件",
            Filter = "集群配置 (*.json)|*.json",
            FileName = $"cluster-peer-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            // 向导配对（审计缺陷 C3）：导出文件携带本机 Token，对端 Agent 加载时自动采纳——
            // 双机 Token 自动一致，免去手工同步 token.txt（否则默认各自随机生成：HTTP 互 401、HMAC 互拒）
            var peerCfg = PeerConfigExporter.BuildPeer(cfg);
            peerCfg.PairingToken = Ha.Core.Support.NodeStateStore.GetOrCreateToken().Token;
            ConfigStore.Save(peerCfg, dlg.FileName);
            GuiLocalLog.Info($"已导出对端配置：{dlg.FileName}");
            MessageBox.Show(Window.GetWindow(this),
                $"已导出：\r\n{dlg.FileName}\r\n\r\n拷贝到对端机器，放入目录：\r\n{AppPaths.ConfigDir}\r\n（重命名为 cluster.json）即可。\r\n\r\n" +
                "文件已内含集群配对 Token（对端导入后自动生效），请妥善保管，勿放入共享目录。",
                "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"导出失败：{ex.Message}", "HotHA",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
