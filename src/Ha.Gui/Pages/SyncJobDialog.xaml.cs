using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Core.Models;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Pages;

/// <summary>扫描结果 → 新建任务对话框的预填参数（向导「按所选实例添加任务」用，读 DbProbe 返回结构）。</summary>
public sealed record SyncJobPrefill(SyncKind Kind, string Host = "", string Port = "", string InstanceName = "");

/// <summary>
/// 添加同步任务对话框：四种类型（MySQL / SQL Server / PostgreSQL / 文件目录）分表单展示。
/// 返回构造好的 SyncJobDefinition（DialogResult=true），取消返回 null。
/// 支持从向导扫描结果预填（SyncJobPrefill）：实例下拉选中后带出 host/port/实例名。
/// </summary>
public partial class SyncJobDialog : Window
{
    private SyncKind _kind = SyncKind.Files;
    private Button? _kindBtn;
    private bool _formValid;

    public SyncJobDefinition? Result { get; private set; }

    public SyncJobDialog() : this(null) { }

    /// <summary>prefill 非空时：预选类型卡片并回填连接参数（本机扫描出的实例 → host=127.0.0.1、端口/实例名取扫描值）。</summary>
    public SyncJobDialog(SyncJobPrefill? prefill)
    {
        InitializeComponent();

        var kindBtn = prefill?.Kind switch
        {
            SyncKind.MySql => KindMySql,
            SyncKind.SqlServer => KindSqlServer,
            SyncKind.PostgreSql => KindPostgreSql,
            SyncKind.Files => KindFiles,
            _ => null
        };
        if (prefill is null || kindBtn is null)
        {
            SelectKind(SyncKind.Files, KindFiles);
            return;
        }

        SelectKind(prefill.Kind, kindBtn);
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
        SelectKind(kind, btn);
    }

    /// <summary>切换类型卡片高亮 + 对应表单显示 + 校验。</summary>
    private void SelectKind(SyncKind kind, Button btn)
    {
        _kind = kind;

        foreach (var (b, k) in new[] { (KindMySql, SyncKind.MySql), (KindSqlServer, SyncKind.SqlServer),
                                       (KindPostgreSql, SyncKind.PostgreSql), (KindFiles, SyncKind.Files) })
        {
            bool sel = k == kind;
            if (b.Template.FindName("bd", b) is Border bd)
                bd.BorderBrush = sel ? StaticBrushes.Primary : StaticBrushes.GrayBadgeBg;
            if (sel) _kindBtn = b;
        }

        FormMySql.Visibility = kind == SyncKind.MySql ? Visibility.Visible : Visibility.Collapsed;
        FormSqlServer.Visibility = kind == SyncKind.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        FormPostgreSql.Visibility = kind == SyncKind.PostgreSql ? Visibility.Visible : Visibility.Collapsed;
        FormFiles.Visibility = kind == SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;

        TbName.Text = kind switch
        {
            SyncKind.MySql => "MySQL 数据同步",
            SyncKind.SqlServer => "SQL Server 数据同步",
            SyncKind.PostgreSql => "PostgreSQL 数据同步",
            _ => "文件目录同步"
        };
        Validate();
    }

    private void SqlAuth_Changed(object sender, SelectionChangedEventArgs e)
    {
        // SelectedIndex: 0=Windows 集成（隐藏账号），1=SQL 账号（显示）
        if (SqlAccountPanel is null) return;
        bool sqlAuth = SqlAuth.SelectedIndex == 1;
        SqlAccountPanel.Visibility = sqlAuth ? Visibility.Visible : Visibility.Collapsed;
        Validate();
    }

    private void Validate()
    {
        string err = "";
        if (string.IsNullOrWhiteSpace(TbName?.Text)) err = "请填写任务名称";
        else
        {
            switch (_kind)
            {
                case SyncKind.MySql:
                    if (!NetProbe.IsIPv4(MyHost.Text) && !Uri.CheckHostName(MyHost.Text).Equals(UriHostNameType.Dns))
                        err = "MySQL 主机格式不正确";
                    else if (!int.TryParse(MyPort.Text, out var p) || p is < 1 or > 65535) err = "端口必须是 1~65535";
                    else if (string.IsNullOrWhiteSpace(MyUser.Text)) err = "请填写 MySQL 用户名";
                    else if (!Directory.Exists(MyBinDir.Text)) err = "MySQL bin 目录不存在，请核对安装路径";
                    break;
                case SyncKind.SqlServer:
                    if (string.IsNullOrWhiteSpace(SqlInstance.Text)) err = "请填写实例名";
                    else if (string.IsNullOrWhiteSpace(SqlDatabase.Text)) err = "请填写数据库名";
                    else if (SqlAuth.SelectedIndex == 1 && string.IsNullOrWhiteSpace(SqlUser.Text)) err = "请填写 SQL Server 用户名";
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
        if (GetTemplateButton() is { } okBtn) okBtn.IsEnabled = _formValid;
    }

    // ============ Files 表单辅助（浏览 / 数值步进） ============

    private void FilesField_Changed(object sender, TextChangedEventArgs e) => Validate();

    /// <summary>选源目录（.NET 8+ WPF 原生 OpenFolderDialog；带当前填写值作初始目录）。</summary>
    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择源目录（主节点数据目录）", FileSource);

    /// <summary>选目标目录。目标目录常在备节点，本机可能不存在——浏览仅辅助定位，不强制存在。</summary>
    private void BtnBrowseTarget_Click(object sender, RoutedEventArgs e) =>
        BrowseFolder("选择目标目录（备节点接收目录）", FileTarget);

    private void BrowseFolder(string title, TextBox target)
    {
        var dlg = new OpenFolderDialog { Title = title };
        try
        {
            var cur = target.Text.Trim();
            if (cur.Length > 0 && Directory.Exists(cur)) dlg.InitialDirectory = cur;
        }
        catch { /* 非法路径忽略，从默认位置开始浏览 */ }
        if (dlg.ShowDialog(this) == true)
            target.Text = dlg.FolderName;
    }

    private void FileRateUp_Click(object sender, RoutedEventArgs e) => StepNumeric(FileRate, +1, min: 0, max: 100000);
    private void FileRateDown_Click(object sender, RoutedEventArgs e) => StepNumeric(FileRate, -1, min: 0, max: 100000);
    private void FileScanIntervalUp_Click(object sender, RoutedEventArgs e) => StepNumeric(FileScanInterval, +60, min: 1, max: 86400);
    private void FileScanIntervalDown_Click(object sender, RoutedEventArgs e) => StepNumeric(FileScanInterval, -60, min: 1, max: 86400);

    /// <summary>数值步进：保持文本框可手输，按钮按下按步长增减并夹在 [min,max]。非法输入按 min 起步。</summary>
    private static void StepNumeric(TextBox box, int delta, int min, int max)
    {
        if (!int.TryParse(box.Text.Trim(), out var v)) v = min;
        v = Math.Clamp(v + delta, min, max);
        box.Text = v.ToString();
    }

    /// <summary>底部确认按钮（x:Name 直达，避免模板查找）。</summary>
    private Button? GetTemplateButton() => BtnOk;

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        Validate();
        if (!_formValid) return;

        var settings = new Dictionary<string, string>();
        switch (_kind)
        {
            case SyncKind.MySql:
                settings["host"] = MyHost.Text.Trim();
                settings["port"] = MyPort.Text.Trim();
                settings["user"] = MyUser.Text.Trim();
                settings["password"] = MyPassword.Password;
                settings["rootPassword"] = MyRootPassword.Password;
                settings["binDir"] = MyBinDir.Text.Trim();
                break;
            case SyncKind.SqlServer:
                settings["instance"] = SqlInstance.Text.Trim();
                settings["database"] = SqlDatabase.Text.Trim();
                settings["authMode"] = SqlAuth.SelectedIndex == 1 ? "Sql" : "Windows";
                settings["user"] = SqlUser.Text.Trim();
                settings["password"] = SqlPassword.Password;
                settings["backupDir"] = SqlBackupDir.Text.Trim();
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

        Result = new SyncJobDefinition
        {
            Kind = _kind,
            Name = TbName.Text.Trim(),
            Enabled = true,
            Settings = settings
        };
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
