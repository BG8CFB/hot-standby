using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Ha.Core.Models;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>扫描结果 → 编辑器的预填参数（向导「按所选实例添加任务」用，读 DbProbe 返回结构）。</summary>
public sealed record SyncJobPrefill(SyncKind Kind, string Host = "", string Port = "", string InstanceName = "");

/// <summary>
/// 应用服务编辑器三态（创建/修改/查看）：
/// 创建=全字段可编辑；修改=名称/类型锁定（集群内身份标识）；查看=只读、确定钮=关闭。
/// 三页签：常规（名称+类型+启用）/ 数据（四类型连接表单）/ 策略（切换追平+低峰窗口+校验和）。
/// 确定返回构造好的 SyncJobDefinition（DialogResult=true），取消返回 null。
/// 名称规则：≤31 字符、不含空格、不得与既有任务重名。
/// </summary>
public partial class TaskEditorDialog : Window
{
    private enum EditorMode { Create, Modify, View }

    private EditorMode _mode = EditorMode.Create;
    private SyncKind _kind = SyncKind.Files;
    private bool _formValid;
    private string? _editingId;      // 修改/查看：保留原任务 Id（调用方按 Id 原位替换）
    private string _originalName = ""; // 重名校验排除自身原名
    private IReadOnlyCollection<string> _existingNames = Array.Empty<string>();
    private Dictionary<string, string>? _origSettings; // 修改态原 Settings：确定时在其上合并，保留对话框未暴露的调优键

    // 引擎侧 Settings 键契约（GUI 不引用 Ha.Sync.* 模块，按键名硬编码；权威定义在
    // MySqlSettingKeys / SqlServer SettingsKeys）。2026-10-24 修复：1.3.20 及更早 GUI 写
    // host/port/... 小写键，MySQL/SQL 引擎大小写敏感读取导致 DB 任务丢密码/binDir 全部失效——
    // 本对话框改写引擎规范键，引擎侧另加了大小写不敏感兼容读取救活存量配置。
    private const string KHost = "Host", KPort = "Port", KUser = "User", KPassword = "Password",
        KRootPassword = "RootPassword", KBinDir = "BinDir",
        KInstance = "Instance", KDatabase = "Database", KSaPassword = "SaPassword",
        KIntegratedSecurity = "IntegratedSecurity";

    /// <summary>确定/关闭后的产物；取消为 null。</summary>
    public SyncJobDefinition? Result { get; private set; }

    /// <summary>创建态（可带向导扫描预填）。existingNames 用于重名校验。</summary>
    public TaskEditorDialog(SyncJobPrefill? prefill = null, IReadOnlyCollection<string>? existingNames = null)
    {
        InitializeComponent();
        if (existingNames is not null) _existingNames = existingNames;

        var kindBtn = prefill?.Kind switch
        {
            SyncKind.MySql => KindMySql,
            SyncKind.SqlServer => KindSqlServer,
            SyncKind.PostgreSql => KindPostgreSql,
            SyncKind.Files => KindFiles,
            _ => null
        };
        Title = "创建应用服务";
        if (prefill is null || kindBtn is null)
        {
            SelectKind(SyncKind.Files, KindFiles, overwriteDefaultName: true);
            return;
        }

        SelectKind(prefill.Kind, kindBtn, overwriteDefaultName: true);
        switch (prefill.Kind)
        {
            case SyncKind.MySql:
                if (prefill.Host.Length > 0) MyHost.Text = prefill.Host;
                if (int.TryParse(prefill.Port, out _)) MyPort.Text = prefill.Port;
                break;
            case SyncKind.SqlServer:
                if (prefill.InstanceName.Length > 0) SqlInstance.Text = prefill.InstanceName;
                break;
            case SyncKind.PostgreSql:
                if (prefill.Host.Length > 0) PgHost.Text = prefill.Host;
                if (int.TryParse(prefill.Port, out _)) PgPort.Text = prefill.Port;
                break;
        }
    }

    /// <summary>修改态：回填全部字段、保留 Id/启用位/切换策略，名称与类型锁定。</summary>
    public static TaskEditorDialog ForModify(SyncJobDefinition job, IReadOnlyCollection<string> existingNames)
    {
        var dlg = new TaskEditorDialog(null, existingNames);
        dlg.LoadExisting(job, EditorMode.Modify);
        return dlg;
    }

    /// <summary>查看态：全部只读，确定按钮变「关闭」。</summary>
    public static TaskEditorDialog ForView(SyncJobDefinition job)
    {
        var dlg = new TaskEditorDialog(null);
        dlg.LoadExisting(job, EditorMode.View);
        return dlg;
    }

    private void LoadExisting(SyncJobDefinition edit, EditorMode mode)
    {
        _mode = mode;
        _editingId = edit.Id;
        _originalName = edit.Name ?? "";

        var kindBtn = edit.Kind switch
        {
            SyncKind.MySql => KindMySql,
            SyncKind.SqlServer => KindSqlServer,
            SyncKind.PostgreSql => KindPostgreSql,
            _ => KindFiles
        };
        SelectKind(edit.Kind, kindBtn, overwriteDefaultName: false);
        TbName.Text = _originalName;
        ChkEnabled.IsChecked = edit.Enabled;
        ChkWaitCatchUp.IsChecked = edit.WaitForCatchUpOnFailover;

        var s = edit.Settings;
        _origSettings = edit.Settings; // 确定时原样合并（见 BtnOk_Click）
        // 大小写不敏感读：规范键（PascalCase/camelCase）与 1.3.20 前小写旧键都能回填
        string Get(string key) =>
            s.TryGetValue(key, out var v) ? v
            : s.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        switch (edit.Kind)
        {
            case SyncKind.MySql:
                MyHost.Text = Get(KHost); MyPort.Text = Get(KPort);
                MyUser.Text = Get(KUser); MyPassword.Password = Get(KPassword);
                MyRootPassword.Password = Get(KRootPassword); MyBinDir.Text = Get(KBinDir);
                break;
            case SyncKind.SqlServer:
                SqlInstance.Text = Get(KInstance); SqlDatabase.Text = Get(KDatabase);
                SqlBackupDir.Text = Get("BackupDir");
                // 认证：规范键 IntegratedSecurity；旧 GUI 的 authMode 键兜底；缺省=SQL 认证（XAML 默认）
                SqlAuth.SelectedIndex = Get(KIntegratedSecurity).Equals("true", StringComparison.OrdinalIgnoreCase)
                    || Get("authMode") == "Windows" ? 0 : 1;
                SqlPassword.Password = Get(KSaPassword) is { Length: > 0 } pw ? pw : Get("password");
                break;
            case SyncKind.Files:
                FileSource.Text = Get("sourceDir"); FileTarget.Text = Get("targetDir");
                FileExclude.Text = Get("exclude"); FileRate.Text = Get("rateLimitMbps");
                FileScanInterval.Text = Get("ScanIntervalSec");
                ChkVerifyChecksum.IsChecked = Get("verifyChecksum").Equals("true", StringComparison.OrdinalIgnoreCase);
                break;
            case SyncKind.PostgreSql:
                PgHost.Text = Get("host"); PgPort.Text = Get("port");
                PgUser.Text = Get("user"); PgPassword.Password = Get("password");
                PgSlot.Text = Get("slotName"); PgBinDir.Text = Get("binDir");
                break;
        }
        // 低峰窗口（SqlServer/Files 有此设置；MySQL/PG 无）
        TbSyncWindow.Text = Get("InitialSyncWindow");

        // 状态化外观
        Title = mode == EditorMode.Modify ? $"修改应用服务 - {edit.Name}" : $"查看应用服务 - {edit.Name}";
        if (mode == EditorMode.View)
        {
            GeneralPanel.IsEnabled = false;
            DataPanel.IsEnabled = false;
            PolicyPanel.IsEnabled = false;
            BtnOk.Content = "关闭(C)";
            BtnCancel.Visibility = Visibility.Collapsed;
            BtnOk.IsEnabled = true; // 查看态无输入可校验，按钮常开
        }
        else
        {
            // 修改态：名称/类型是集群内身份标识，锁定
            TbName.IsReadOnly = true;
            KindMySql.IsEnabled = false;
            KindSqlServer.IsEnabled = false;
            KindPostgreSql.IsEnabled = false;
            KindFiles.IsEnabled = false;
        }
        Validate();
    }

    // ============ 页签 ============

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb || tb.Tag is not string tag || !int.TryParse(tag, out var idx)) return;
        SwitchTab(idx);
    }

    private void SwitchTab(int idx)
    {
        PageGeneral.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageData.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PagePolicy.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
        TabGeneral.IsChecked = idx == 0;
        TabData.IsChecked = idx == 1;
        TabPolicy.IsChecked = idx == 2;
    }

    // ============ 类型选择 ============

    private void Kind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var kind = (btn.Tag as string) switch
        {
            "MySql" => SyncKind.MySql,
            "SqlServer" => SyncKind.SqlServer,
            "PostgreSql" => SyncKind.PostgreSql,
            _ => SyncKind.Files
        };
        SelectKind(kind, btn, overwriteDefaultName: _mode == EditorMode.Create);
    }

    /// <summary>切换类型：卡片高亮 + 表单显示 + 策略页联动 + 校验。
    /// overwriteDefaultName=仅创建态切类型时把名称替换为默认文案（修改/查看态名称已定，不得覆盖）。</summary>
    private void SelectKind(SyncKind kind, Button btn, bool overwriteDefaultName)
    {
        _kind = kind;

        foreach (var (b, k) in new[] { (KindMySql, SyncKind.MySql), (KindSqlServer, SyncKind.SqlServer),
                                       (KindPostgreSql, SyncKind.PostgreSql), (KindFiles, SyncKind.Files) })
        {
            bool sel = k == kind;
            if (b.Template.FindName("bd", b) is Border bd)
            {
                bd.BorderBrush = sel ? StaticBrushes.Primary : StaticBrushes.GrayBadgeBg;
                bd.Background = sel ? StaticBrushes.PrimaryLight : Brushes.White; // 选中=蓝描边+浅蓝底，双通道强调
            }
        }

        FormMySql.Visibility = kind == SyncKind.MySql ? Visibility.Visible : Visibility.Collapsed;
        FormSqlServer.Visibility = kind == SyncKind.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        FormPostgreSql.Visibility = kind == SyncKind.PostgreSql ? Visibility.Visible : Visibility.Collapsed;
        FormFiles.Visibility = kind == SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;

        // 策略页联动：低峰窗口仅 SqlServer/Files；校验和仅 Files
        SyncWindowPanel.Visibility = kind is SyncKind.SqlServer or SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;
        SyncWindowLabel.Text = kind == SyncKind.SqlServer
            ? "初始全量备份低峰窗口（如 22:00-06:00，跨零点；留空 = 立即执行）"
            : "初始全量拷贝低峰窗口（如 22:00-06:00，跨零点；留空 = 立即执行）";
        ChksumPanel.Visibility = kind == SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;

        if (overwriteDefaultName)
            TbName.Text = kind switch
            {
                // 默认名必须通过名称校验（不含空格）——曾用「MySQL 数据同步」等含空格文案，
                // 切完类型即被自家「名称不能包含空格」拦死，用户不改名的下一步永远点不动
                SyncKind.MySql => "MySQL数据同步",
                SyncKind.SqlServer => "SQLServer数据同步",
                SyncKind.PostgreSql => "PostgreSQL数据同步",
                _ => "文件目录同步"
            };
        Validate();
    }

    private void SqlAuth_Changed(object sender, SelectionChangedEventArgs e)
    {
        // SelectedIndex: 0=Windows 集成（隐藏账号），1=SQL 账号（显示）
        if (SqlAccountPanel is null) return;
        SqlAccountPanel.Visibility = SqlAuth.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        Validate();
    }

    // ============ 校验 ============

    private void Field_Changed(object sender, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        // XAML 带初始值的 Text 在 InitializeComponent 解析期即触发 TextChanged 进入本方法，
        // 此时 XAML 末尾的 HintText/BtnOk 尚未接线，访问会 NullReferenceException；初始化完成前跳过
        if (!IsInitialized) return;

        string err = "";
        var name = TbName?.Text?.Trim() ?? "";
        if (_mode != EditorMode.View)
        {
            if (name.Length == 0) err = "请填写应用服务名称";
            else if (name.Length > 31) err = "应用服务名称不能超过 31 个字符";
            else if (name.Any(char.IsWhiteSpace)) err = "应用服务名称中间不能包含空格";
            else if (_existingNames.Where(n => n != _originalName).Contains(name)) err = "该应用服务名已经存在。";
        }

        if (err.Length == 0 && _mode != EditorMode.View)
        {
            switch (_kind)
            {
                case SyncKind.MySql:
                    if (!NetProbe.IsIPv4(MyHost.Text) && !Uri.CheckHostName(MyHost.Text).Equals(UriHostNameType.Dns))
                        err = "MySQL 主机格式不正确";
                    else if (!int.TryParse(MyPort.Text, out var p) || p is < 1 or > 65535) err = "端口必须是 1~65535";
                    else if (string.IsNullOrWhiteSpace(MyUser.Text)) err = "请填写 MySQL 用户名";
                    else if (MyBinDir.Text.Trim().Length > 0 && !Directory.Exists(MyBinDir.Text.Trim()))
                        err = "MySQL bin 目录不存在，请核对安装路径（留空表示按 PATH 自动探测）";
                    break;
                case SyncKind.SqlServer:
                    if (string.IsNullOrWhiteSpace(SqlInstance.Text)) err = "请填写实例名";
                    else if (string.IsNullOrWhiteSpace(SqlDatabase.Text)) err = "请填写数据库名";
                    else if (!IsValidSyncWindow(TbSyncWindow.Text.Trim())) err = SyncWindowFormatHint;
                    break;
                case SyncKind.Files:
                    if (string.IsNullOrWhiteSpace(FileSource.Text) || FileSource.Text.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                        err = "源目录不合法";
                    else if (string.IsNullOrWhiteSpace(FileTarget.Text) || FileTarget.Text.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                        err = "目标目录不合法";
                    // 源目录在主节点上必须已存在（引擎从该目录读取镜像；目录不存在=配置笔误）
                    else if (!Directory.Exists(FileSource.Text.Trim()))
                        err = "源目录不存在（主节点数据目录必须已创建）";
                    else if (!int.TryParse(FileRate.Text.Trim(), out var rl) || rl is < 0 or > 100000)
                        err = "限速必须是 0~100000 的整数 Mbps（0=不限）";
                    else if (!int.TryParse(FileScanInterval.Text.Trim(), out var si) || si is < 1 or > 86400)
                        err = "兜底扫描间隔必须是 1~86400 的整数秒";
                    else if (!IsValidSyncWindow(TbSyncWindow.Text.Trim())) err = SyncWindowFormatHint;
                    break;
                case SyncKind.PostgreSql:
                    if (!NetProbe.IsIPv4(PgHost.Text) && !Uri.CheckHostName(PgHost.Text).Equals(UriHostNameType.Dns))
                        err = "PostgreSQL 主机格式不正确";
                    else if (!int.TryParse(PgPort.Text, out var pgp) || pgp is < 1 or > 65535) err = "端口必须是 1~65535";
                    else if (string.IsNullOrWhiteSpace(PgUser.Text)) err = "请填写 PostgreSQL 用户名";
                    else if (string.IsNullOrWhiteSpace(PgSlot.Text) || !System.Text.RegularExpressions.Regex.IsMatch(PgSlot.Text, @"^[a-z0-9_]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        err = "复制槽名称只允许字母数字下划线";
                    else if (PgBinDir.Text.Trim().Length > 0 && !Directory.Exists(PgBinDir.Text.Trim()))
                        err = "PostgreSQL bin 目录不存在，请核对安装路径";
                    break;
            }
        }
        _formValid = err.Length == 0;
        HintText.Text = err;
        BtnOk.IsEnabled = _mode == EditorMode.View || _formValid;
    }

    /// <summary>低峰窗口格式提示（SqlServer/Files 共用）。</summary>
    private const string SyncWindowFormatHint =
        "低峰窗口格式应为 HH:mm-HH:mm（如 22:00-06:00，支持跨零点），留空表示立即执行";

    /// <summary>低峰窗口输入校验（与引擎侧契约一致：Ha.Sync.Files 的 InitialSyncWindow 与
    /// Ha.Sync.SqlServer 的 SettingsKeys.InitialSyncWindow 同名同格式——"HH:mm[:ss]-HH:mm[:ss]"，
    /// 起止时刻不得相同；留空合法=不限制）。GUI 不引用同步模块，轻量本地校验防笔误。</summary>
    private static bool IsValidSyncWindow(string s)
    {
        if (s.Length == 0) return true;
        var parts = s.Split(new[] { '-' }, 2);
        if (parts.Length != 2) return false;
        // TimeSpan 解析（TimeOnly 为 net6+ 类型）：hh 上限 23，天然拒绝 25:00/负值，与引擎侧 TryParseWindow 同格式数组
        var formats = new[] { @"hh\:mm", @"hh\:mm\:ss" };
        return TimeSpan.TryParseExact(parts[0].Trim(), formats, null, System.Globalization.TimeSpanStyles.None, out var start)
            && TimeSpan.TryParseExact(parts[1].Trim(), formats, null, System.Globalization.TimeSpanStyles.None, out var end)
            && start != end;
    }

    // ============ 目录类字段浏览（Files 源/目标 + 各引擎 bin/备份目录共用） ============

    /// <summary>选 MySQL bin 目录（mysqldump/mysql 客户端工具所在；留空=按 PATH 自动探测）。</summary>
    private void BtnBrowseMyBin_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择 MySQL bin 目录（含 mysqldump/mysql 客户端工具）", MyBinDir);

    /// <summary>选 SQL Server 备份目录（备份/还原工作目录，两节点同路径约定）。</summary>
    private void BtnBrowseSqlBackup_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择备份目录（须允许 SQL Server 服务账户写入）", SqlBackupDir);

    /// <summary>选 PostgreSQL bin 目录（pg_basebackup/pg_ctl 所在；留空=自动探测）。</summary>
    private void BtnBrowsePgBin_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择 PostgreSQL bin 目录（含 pg_basebackup/pg_ctl）", PgBinDir);

    /// <summary>选源目录（.NET 8+ WPF 原生 OpenFolderDialog；带当前填写值作初始目录）。</summary>
    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择源目录（主节点数据目录）", FileSource);

    /// <summary>选目标目录。目标目录常在备节点，本机可能不存在——浏览仅辅助定位，不强制存在。</summary>
    private void BtnBrowseTarget_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择目标目录（备节点接收目录）", FileTarget);

    private void BrowseFolder(string title, TextBox target)
    {
        // 类型级分轨：OpenFolderDialog 为 .NET 8+ WPF 类型，net4x 老系统轨回落 WinForms 树形选目录
        var cur = target.Text.Trim();
#if NET10_0_OR_GREATER
        var dlg = new OpenFolderDialog { Title = title };
        try
        {
            if (cur.Length > 0 && Directory.Exists(cur)) dlg.InitialDirectory = cur;
        }
        catch { /* 非法路径忽略，从默认位置开始浏览 */ }
        if (dlg.ShowDialog(this) == true)
            target.Text = dlg.FolderName;
#else
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title,
            ShowNewFolderButton = false,
        };
        try
        {
            if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
        }
        catch { /* 非法路径忽略，从默认位置开始浏览 */ }
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            target.Text = dlg.SelectedPath;
#endif
    }

    private void FileRateUp_Click(object sender, RoutedEventArgs e) => StepNumeric(FileRate, +1, min: 0, max: 100000);
    private void FileRateDown_Click(object sender, RoutedEventArgs e) => StepNumeric(FileRate, -1, min: 0, max: 100000);
    private void FileScanIntervalUp_Click(object sender, RoutedEventArgs e) => StepNumeric(FileScanInterval, +60, min: 1, max: 86400);
    private void FileScanIntervalDown_Click(object sender, RoutedEventArgs e) => StepNumeric(FileScanInterval, -60, min: 1, max: 86400);

    /// <summary>数值步进：保持文本框可手输，按钮按下按步长增减并夹在 [min,max]。非法输入按 min 起步。</summary>
    private static void StepNumeric(TextBox box, int delta, int min, int max)
    {
        if (!int.TryParse(box.Text.Trim(), out var v)) v = min;
        // Math.Clamp 为 netcore 专属，net4x 手写夹取
        v += delta;
        if (v < min) v = min; else if (v > max) v = max;
        box.Text = v.ToString();
    }

    // ============ 确定 / 取消 ============

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == EditorMode.View)
        {
            DialogResult = true; // 查看态：按钮即「关闭」
            Close();
            return;
        }

        Validate();
        if (!_formValid) return;
        Result = BuildResult();
        DialogResult = true;
        Close();
    }

    /// <summary>从当前表单构造 SyncJobDefinition（抽出以供冒烟测试：DialogResult 只能在
    /// ShowDialog 后设置，测试无法走完整 BtnOk 路径）。修改态合并原 Settings 保留调优键，
    /// 键名契约见类顶 K* 常量注释。</summary>
    private SyncJobDefinition BuildResult()
    {
        // 修改态在原 Settings 上合并（大小写不敏感字典自动归一旧小写键的拼写）：
        // 对话框没暴露的引擎调优键（PeerHost/Databases/StripeCount/RetentionHours 等）原样保留，
        // 对话框管理的键按当前值覆盖
        var settings = _mode == EditorMode.Modify && _origSettings is not null
            ? new Dictionary<string, string>(_origSettings, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (_kind)
        {
            case SyncKind.MySql:
                settings[KHost] = MyHost.Text.Trim();
                settings[KPort] = MyPort.Text.Trim();
                settings[KUser] = MyUser.Text.Trim();
                settings[KPassword] = MyPassword.Password;
                settings[KRootPassword] = MyRootPassword.Password;
                settings[KBinDir] = MyBinDir.Text.Trim();
                break;
            case SyncKind.SqlServer:
                settings[KInstance] = SqlInstance.Text.Trim();
                settings[KDatabase] = SqlDatabase.Text.Trim();
                if (SqlAuth.SelectedIndex == 1)
                {
                    settings[KSaPassword] = SqlPassword.Password;
                    settings.Remove(KIntegratedSecurity);
                }
                else
                {
                    settings[KIntegratedSecurity] = "true";
                    settings.Remove(KSaPassword);
                }
                settings["BackupDir"] = SqlBackupDir.Text.Trim();
                // 1.3.20 及更早 GUI 写过引擎不认识的 authMode/user 键——修改时顺手清掉
                settings.Remove("authMode");
                settings.Remove("user");
                break;
            case SyncKind.Files:
                settings["sourceDir"] = FileSource.Text.Trim();
                settings["targetDir"] = FileTarget.Text.Trim();
                settings["exclude"] = FileExclude.Text.Trim();
                // 键名对齐引擎 FileSyncSettings（SettingsEx 大小写不敏感读取；rateLimitMbps 为其原生 camelCase 键）
                settings["rateLimitMbps"] = FileRate.Text.Trim();
                settings["ScanIntervalSec"] = FileScanInterval.Text.Trim();
                settings["verifyChecksum"] = ChkVerifyChecksum.IsChecked == true ? "true" : "false";
                break;
            case SyncKind.PostgreSql:
                settings["host"] = PgHost.Text.Trim();
                settings["port"] = PgPort.Text.Trim();
                settings["user"] = PgUser.Text.Trim();
                settings["password"] = PgPassword.Password;
                settings["slotName"] = PgSlot.Text.Trim();
                settings["binDir"] = PgBinDir.Text.Trim();
                break;
        }
        // 低峰窗口（策略页）：留空=移除键——引擎侧「无键=不限时间/立即执行」；修改时清空也要删旧键
        if (TbSyncWindow.Text.Trim().Length > 0) settings["InitialSyncWindow"] = TbSyncWindow.Text.Trim();
        else settings.Remove("InitialSyncWindow");

        var result = new SyncJobDefinition
        {
            Kind = _kind,
            Name = TbName.Text.Trim(),
            Enabled = ChkEnabled.IsChecked == true,
            WaitForCatchUpOnFailover = ChkWaitCatchUp.IsChecked == true,
            Settings = settings
        };
        if (_editingId is not null) result.Id = _editingId; // 修改保留 Id：调用方按 Id 原位替换
        return result;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
