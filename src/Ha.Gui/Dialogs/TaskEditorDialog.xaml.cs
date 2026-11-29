using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Controls;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Dialogs;

/// <summary>扫描结果 → 编辑器的预填参数（「按所选实例添加任务」用）。</summary>
public sealed record SyncJobPrefill(SyncKind Kind, string Host = "", string Port = "", string InstanceName = "");

/// <summary>
/// 添加 / 编辑 / 查看同步任务（规格 2/2 §5.1）。两种用法：
/// · 只收集定义：构造时给预填参数与现有任务名，点「保存」把任务定义放进 Result 交给调用方（配置向导在自己的列表里汇总后再保存）；
/// · 直接保存：ForAdd / ForEdit 传入主窗口（IShell），点「保存」后经保存通道写入配置——带修订号，服务端拒绝时把每条原因显示到字段下面。
/// 校验分三层：输入停顿与失焦时做格式检查（不碰磁盘），点保存时做全量检查并在后台确认目录存在（GUI-23），
/// 服务端返回的字段级错误按任务在配置里的位置对应回表单。打开时不带任何报错（UX-28）。
/// </summary>
public partial class TaskEditorDialog : Window
{
    private enum EditorMode { Create, Modify, View }

    private static readonly TimeSpan NameDebounce = TimeSpan.FromMilliseconds(400);

    private EditorMode _mode = EditorMode.Create;
    private SyncKind _kind = SyncKind.Files;
    private string? _editingId;
    private string _originalName = "";
    private SyncJobDefinition? _original;
    private IReadOnlyCollection<string> _existing = Array.Empty<string>();
    /// <summary>修改态没改过的目录字段：不要求在本机存在（备节点上主节点的源目录、自动查找的客户端目录本就可以不在本机）。</summary>
    private readonly HashSet<string> _unchangedDirectoryKeys = new(StringComparer.Ordinal);

    private IControlService? _service;
    private IShell? _shell;
    /// <summary>HotHA 服务是否在线：null = 还不知道（向导打开的编辑器），测过一次之后按结果判断。</summary>
    private bool? _serviceOnline;
    private CancellationToken _lifetime = CancellationToken.None;
    private CancellationTokenSource? _ownLifetime;

    private bool _busy;
    private bool _testing;
    private bool _closed;
    private bool _loading;
    private bool _nameIsDefault = true;
    private string _lastDefaultName = "";
    private string? _testedFingerprint;
    private DispatcherTimer? _nameTimer;
    private readonly Dictionary<string, int> _dirChecks = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (Control Box, ValidationHint Hint)> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<DependencyObject, string> _keyOf = new();

    /// <summary>只收集定义时：点「保存」后的产物；取消为 null。直接保存时不使用。</summary>
    public SyncJobDefinition? Result { get; private set; }

    /// <summary>只收集定义（配置向导用）。existingNames 用于名称查重与默认名自动编号。</summary>
    public TaskEditorDialog(SyncJobPrefill? prefill = null, IReadOnlyCollection<string>? existingNames = null)
    {
        InitializeComponent();
        _existing = existingNames ?? Array.Empty<string>();
        DialogSizing.FitToWorkArea(this);
        MapFields();
        _nameTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = NameDebounce };
        _nameTimer.Tick += (_, _) => { _nameTimer.Stop(); ValidateName(); };
        Closed += (_, _) => { _closed = true; _nameTimer.Stop(); _ownLifetime?.Cancel(); };
        PreviewKeyDown += Window_PreviewKeyDown;
        // 新建时的默认值（规格 2/2 §5.1 的字段默认值；默认值必须自己就能通过校验）
        var defaults = new TaskFormInput();
        FileRate.Text = defaults.FileRate;
        FileScanInterval.Text = defaults.FileScanInterval;
        ChkEnabled.IsChecked = defaults.Enabled;
        ChkWaitCatchUp.IsChecked = defaults.WaitForCatchUp;   // 裁决 2.3：新任务默认勾选
        MyHost.Text = defaults.MySqlHost; MyPort.Text = defaults.MySqlPort; MyUser.Text = defaults.MySqlUser;
        PgHost.Text = defaults.PgHost; PgPort.Text = defaults.PgPort; PgUser.Text = defaults.PgUser; PgSlot.Text = defaults.PgSlot;
        // 备份目录的默认值只在它真的存在时才带出（默认值必须自己就能过校验）
        SqlBackupDir.Text = TaskEditorRules.DefaultSqlBackupDir();
        SelectKind(prefill?.Kind ?? SyncKind.Files);
        if (prefill is not null) ApplyPrefill(prefill);
    }

    /// <summary>修改态：回填全部字段、保留任务 Id，名称与类型锁定。</summary>
    public static TaskEditorDialog ForModify(SyncJobDefinition job, IReadOnlyCollection<string> existingNames)
    {
        var dlg = new TaskEditorDialog(null, existingNames);
        dlg.LoadExisting(job, EditorMode.Modify);
        return dlg;
    }

    /// <summary>查看态：全部只读，按钮只有「关闭」。</summary>
    public static TaskEditorDialog ForView(SyncJobDefinition job)
    {
        var dlg = new TaskEditorDialog(null, null);
        dlg.LoadExisting(job, EditorMode.View);
        return dlg;
    }

    /// <summary>从同步任务页新建：保存经保存通道，服务端拒绝时原因就地显示。</summary>
    public static TaskEditorDialog ForAdd(IShell shell, SyncJobPrefill? prefill, IReadOnlyCollection<string> existingNames)
    {
        var dlg = new TaskEditorDialog(prefill, existingNames);
        dlg.Attach(shell);
        return dlg;
    }

    /// <summary>从同步任务页编辑：保存经保存通道。</summary>
    public static TaskEditorDialog ForEdit(IShell shell, SyncJobDefinition job, IReadOnlyCollection<string> existingNames)
    {
        var dlg = new TaskEditorDialog(null, existingNames);
        dlg.LoadExisting(job, EditorMode.Modify);
        dlg.Attach(shell);
        return dlg;
    }

    /// <summary>
    /// 只收集定义的用法下接入后台服务，「测试连接」可用（配置向导里打开的编辑器）。
    /// serviceOnline 为 null = 还不知道服务是否在线：按钮先可用，测过一次之后按结果决定是否置灰并写明原因。
    /// 不接入时按钮显示但不可点，并写明原因。
    /// </summary>
    public void EnableConnectionTest(IControlService service, bool? serviceOnline = null)
    {
        _service = service;
        _serviceOnline = serviceOnline;
        UpdateTestButton();
    }

    private void Attach(IShell shell)
    {
        _shell = shell;
        _service = shell.Service;
        _serviceOnline = shell.View?.ServiceUp;
        if (shell.OwnerWindow is ILifetimeSource source)
        {
            _lifetime = source.Lifetime;
        }
        else
        {
            _ownLifetime = new CancellationTokenSource();
            _lifetime = _ownLifetime.Token;
        }
        UpdateTestButton();
    }

    // ============ 测试与截图工具用的观察点 ============

    internal bool Saving => _busy;
    internal bool Testing => _testing;
    internal SyncKind CurrentKind => _kind;
    internal string? TestResultText => TestResult.Visibility == Visibility.Visible ? TestText.Text : null;
    internal bool TestButtonEnabled => BtnTest.IsEnabled;
    internal string TopErrorValue => TopError.Visibility == Visibility.Visible ? TopErrorText.Text : "";
    internal string NameValue => TbName.Text;
    internal bool NameReadOnly => TbName.IsReadOnly;

    /// <summary>当前显示在字段下面的错误。</summary>
    internal IReadOnlyList<FieldError> VisibleErrors =>
        _fields.Where(kv => kv.Value.Hint.Error.Length > 0).Select(kv => new FieldError(kv.Key, kv.Value.Hint.Error)).ToList();

    /// <summary>键盘焦点落在哪个字段上（数字输入框的焦点在它内部的输入框上，向上找到对应的字段）。</summary>
    internal string? FocusedFieldKey
    {
        get
        {
            for (var focused = Keyboard.FocusedElement as DependencyObject; focused is not null;
                 focused = focused is System.Windows.Media.Visual ? VisualTreeHelper.GetParent(focused) : LogicalTreeHelper.GetParent(focused))
            {
                if (_keyOf.TryGetValue(focused, out var key)) return key;
            }
            return null;
        }
    }

    // ============ 载入 ============

    private void ApplyPrefill(SyncJobPrefill prefill)
    {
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

    private void LoadExisting(SyncJobDefinition job, EditorMode mode)
    {
        _loading = true;
        _mode = mode;
        _original = job;
        _editingId = job.Id;
        _originalName = job.Name ?? "";
        var input = TaskEditorRules.FromJob(job);

        SelectKind(job.Kind);
        TbName.Text = _originalName;
        ChkEnabled.IsChecked = input.Enabled;
        ChkWaitCatchUp.IsChecked = input.WaitForCatchUp;
        ChkUseSyncWindow.IsChecked = input.SyncWindow.Length > 0;
        TbSyncWindow.Text = input.SyncWindow;
        FileSource.Text = input.FileSource;
        FileTarget.Text = input.FileTarget;
        ChkSameTarget.IsChecked = input.SameTarget;
        FileExclude.Text = input.FileExclude;
        FileRate.Text = input.FileRate;
        FileScanInterval.Text = input.FileScanInterval;
        ChkVerifyChecksum.IsChecked = input.VerifyChecksum;
        MyHost.Text = input.MySqlHost; MyPort.Text = input.MySqlPort; MyUser.Text = input.MySqlUser;
        MyPassword.Password = input.MySqlPassword; MyRootPassword.Password = input.MySqlRootPassword; MyBinDir.Text = input.MySqlBinDir;
        PgHost.Text = input.PgHost; PgPort.Text = input.PgPort; PgUser.Text = input.PgUser;
        PgPassword.Password = input.PgPassword; PgSlot.Text = input.PgSlot; PgBinDir.Text = input.PgBinDir;
        SqlInstance.Text = input.SqlInstance; SqlDatabase.Text = input.SqlDatabase;
        SqlAuth.SelectedIndex = input.SqlIntegrated ? 0 : 1;
        SqlPassword.Password = input.SqlPassword;
        SqlBackupDir.Text = input.SqlBackupDir;
        if (input.SameTarget) FileTarget.Text = input.FileSource;
        _loading = false;

        Title = mode == EditorMode.Modify ? "编辑同步任务" : "查看同步任务";
        // 名称与类型是任务在集群内的身份标识：创建后不能修改。类型卡片保留选中高亮，只是不能再点
        NameLock.Visibility = Visibility.Visible;
        TbName.IsReadOnly = true;
        foreach (var card in Cards())
        {
            card.IsEnabled = false;
            card.ToolTip = "类型创建后不能修改";
        }
        if (input.FileSource.Length > 0) _unchangedDirectoryKeys.Add(TaskField.FileSource);
        if (input.MySqlBinDir.Length > 0) _unchangedDirectoryKeys.Add(TaskField.MySqlBinDir);
        if (input.PgBinDir.Length > 0) _unchangedDirectoryKeys.Add(TaskField.PgBinDir);
        if (input.SqlBackupDir.Length > 0) _unchangedDirectoryKeys.Add(TaskField.SqlBackupDir);

        if (mode == EditorMode.View) EnterViewMode();
        UpdateSyncWindowState();
        ApplySameTargetState();
        ClearErrors();
    }

    private void EnterViewMode()
    {
        foreach (var element in LogicalDescendants(DataPanel))
        {
            switch (element)
            {
                case TextBox box:
                    box.IsReadOnly = true;
                    break;
                case NumberBox number:
                    number.IsReadOnly = true;
                    break;
                case CheckBox or PasswordBox or ComboBox or Button:
                    ((Control)element).IsEnabled = false;
                    break;
            }
        }
        BtnOk.Content = "关闭";
        BtnCancel.Visibility = Visibility.Collapsed;
        UpdateTestButton();
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dependency) continue;
            yield return dependency;
            foreach (var nested in LogicalDescendants(dependency)) yield return nested;
        }
    }

    // ============ 类型 / 名称 ============

    private IEnumerable<RadioButton> Cards() => new[] { KindFiles, KindMySql, KindPostgreSql, KindSqlServer };

    private void Kind_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loading) return;
        var kind = ReferenceEquals(sender, KindMySql) ? SyncKind.MySql
            : ReferenceEquals(sender, KindPostgreSql) ? SyncKind.PostgreSql
            : ReferenceEquals(sender, KindSqlServer) ? SyncKind.SqlServer : SyncKind.Files;
        if (kind == _kind) return;
        SelectKind(kind);
    }

    private void SelectKind(SyncKind kind)
    {
        var previous = _kind;
        _kind = kind;
        (kind switch
        {
            SyncKind.MySql => KindMySql,
            SyncKind.PostgreSql => KindPostgreSql,
            SyncKind.SqlServer => KindSqlServer,
            _ => KindFiles,
        }).IsChecked = true;

        FormMySql.Visibility = kind == SyncKind.MySql ? Visibility.Visible : Visibility.Collapsed;
        FormPostgreSql.Visibility = kind == SyncKind.PostgreSql ? Visibility.Visible : Visibility.Collapsed;
        FormSqlServer.Visibility = kind == SyncKind.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        FormFiles.Visibility = kind == SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;

        var hasWindow = kind is SyncKind.Files or SyncKind.SqlServer;
        SyncWindowPanel.Visibility = hasWindow ? Visibility.Visible : Visibility.Collapsed;
        ChkVerifyChecksum.Visibility = kind == SyncKind.Files ? Visibility.Visible : Visibility.Collapsed;
        TestRow.Visibility = kind == SyncKind.Files ? Visibility.Collapsed : Visibility.Visible;
        if (!hasWindow && previous is SyncKind.Files or SyncKind.SqlServer)
        {
            // 别的类型没有「首次全量同步时段」：隐藏起来的旧值不能跟着写进去（GUI-36）
            ChkUseSyncWindow.IsChecked = false;
            TbSyncWindow.Text = "";
        }

        if (_mode == EditorMode.Create && (_nameIsDefault || TbName.Text.Trim().Length == 0))
        {
            // 名称还停在默认名上：换成这个类型的默认名（与现有任务重名时自动编号）；用户改过名字就不动它
            var name = TaskEditorRules.SuggestName(kind, _existing);
            _lastDefaultName = name;
            _nameIsDefault = true;
            if (TbName.Text != name) TbName.Text = name;
        }
        ClearTestResult();
        ClearErrors();
        UpdateSyncWindowState();
        UpdateTestButton();
    }

    private void TbName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        _nameIsDefault = string.Equals(TbName.Text, _lastDefaultName, StringComparison.Ordinal);
        // 输入停顿 400 毫秒再校验，不在每个字符上打断输入
        _nameTimer?.Stop();
        _nameTimer?.Start();
    }

    private void Name_LostFocus(object sender, RoutedEventArgs e)
    {
        _nameTimer?.Stop();
        ValidateName();
    }

    private void ValidateName()
    {
        if (_mode == EditorMode.View) return;
        NameHint.Error = TaskEditorRules.NameError(TbName.Text, _existing, _originalName) ?? "";
    }

    // ============ 字段与错误的对应 ============

    private void Map(string key, Control box, ValidationHint hint)
    {
        _fields[key] = (box, hint);
        _keyOf[box] = key;
    }

    private void MapFields()
    {
        Map(TaskField.Name, TbName, NameHint);
        Map(TaskField.FileSource, FileSource, FileSourceHint);
        Map(TaskField.FileTarget, FileTarget, FileTargetHint);
        Map(TaskField.FileExclude, FileExclude, FileExcludeHint);
        Map(TaskField.FileRate, FileRate, FileRateHint);
        Map(TaskField.FileScan, FileScanInterval, FileScanHint);
        Map(TaskField.MySqlHost, MyHost, MyHostHint);
        Map(TaskField.MySqlPort, MyPort, MyPortHint);
        Map(TaskField.MySqlUser, MyUser, MyUserHint);
        Map(TaskField.MySqlPassword, MyPassword, MyPasswordHint);
        Map(TaskField.MySqlBinDir, MyBinDir, MyBinDirHint);
        Map(TaskField.PgHost, PgHost, PgHostHint);
        Map(TaskField.PgPort, PgPort, PgPortHint);
        Map(TaskField.PgUser, PgUser, PgUserHint);
        Map(TaskField.PgPassword, PgPassword, PgPasswordHint);
        Map(TaskField.PgSlot, PgSlot, PgSlotHint);
        Map(TaskField.PgBinDir, PgBinDir, PgBinDirHint);
        Map(TaskField.SqlInstance, SqlInstance, SqlInstanceHint);
        Map(TaskField.SqlDatabase, SqlDatabase, SqlDatabaseHint);
        Map(TaskField.SqlPassword, SqlPassword, SqlPasswordHint);
        Map(TaskField.SqlBackupDir, SqlBackupDir, SqlBackupDirHint);
        Map(TaskField.SyncWindow, TbSyncWindow, SyncWindowHint);
    }

    private string ErrorOf(string key) => _fields.TryGetValue(key, out var field) ? field.Hint.Error : "";

    private void ShowFieldError(string key, string? message)
    {
        if (_fields.TryGetValue(key, out var field)) field.Hint.Error = message ?? "";
    }

    /// <summary>把一组错误显示到字段下面：有错的字段显示，其余字段清掉（修正后立即消失）。</summary>
    private void ShowErrors(IEnumerable<FieldError> errors)
    {
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var error in errors) byKey[error.Key] = error.Message;
        foreach (var pair in _fields) pair.Value.Hint.Error = byKey.TryGetValue(pair.Key, out var message) ? message : "";
    }

    private void ClearErrors() => ShowErrors(Array.Empty<FieldError>());

    private void ShowTopError(string? text)
    {
        TopErrorText.Text = text ?? "";
        TopError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private string? FormatErrorFor(string key, TaskFormInput input) =>
        TaskEditorRules.ValidateFormat(input, _existing, _originalName).FirstOrDefault(e => e.Key == key)?.Message;

    private void FocusFirst(IEnumerable<FieldError> errors)
    {
        var first = errors.Select(e => e.Key).FirstOrDefault(_fields.ContainsKey);
        if (first is null || !_fields.TryGetValue(first, out var field)) return;
        field.Box.BringIntoView();
        if (field.Box is NumberBox number) number.FocusEdit();
        else field.Box.Focus();
    }

    // ============ 输入过程中的校验 ============

    private void Field_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized || _loading) return;
        OnFieldEdited(sender);
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loading) return;
        OnFieldEdited(sender);
    }

    private void OnFieldEdited(object sender)
    {
        ClearTestResultIfChanged();
        // 输入时只做格式检查：这个字段之前报了错、现在没问题就立即消掉
        if (sender is DependencyObject dependency && _keyOf.TryGetValue(dependency, out var key) && ErrorOf(key).Length > 0)
            ShowFieldError(key, FormatErrorFor(key, ReadInput()));
    }

    private void FileSource_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Field_TextChanged(sender, e);
        // 目标目录默认与源目录联动（GUI-22）：改了源目录，目标跟着变
        if (!_loading && ChkSameTarget.IsChecked == true) FileTarget.Text = FileSource.Text;
    }

    private void SameTarget_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _loading) return;
        if (ChkSameTarget.IsChecked == true) FileTarget.Text = FileSource.Text;
        else if (FileTarget.Text.Trim().Length == 0) FileTarget.Text = FileSource.Text;
        ApplySameTargetState();
        FileTargetHint.Error = "";
    }

    private void ApplySameTargetState()
    {
        var same = ChkSameTarget.IsChecked == true;
        FileTarget.IsReadOnly = same || _mode == EditorMode.View;
        if (BtnBrowseTarget.IsEnabled != (_mode != EditorMode.View && !same))
            BtnBrowseTarget.IsEnabled = _mode != EditorMode.View && !same;
    }

    private void SyncWindow_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (ChkUseSyncWindow.IsChecked != true)
        {
            TbSyncWindow.Text = "";
            SyncWindowHint.Error = "";
        }
        UpdateSyncWindowState();
    }

    private void UpdateSyncWindowState() => TbSyncWindow.IsEnabled = ChkUseSyncWindow.IsChecked == true && _mode != EditorMode.View;

    private void SqlAuth_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        var sqlAccount = SqlAuth.SelectedIndex == 1;
        SqlPassword.Visibility = sqlAccount ? Visibility.Visible : Visibility.Collapsed;
        SqlWindowsHint.Visibility = sqlAccount ? Visibility.Collapsed : Visibility.Visible;
        if (!sqlAccount) SqlPasswordHint.Error = "";
    }

    private void Field_ValueChanged(object? sender, EventArgs e)
    {
        if (!IsInitialized || _loading) return;
        ClearTestResultIfChanged();
        if (sender is DependencyObject dependency && _keyOf.TryGetValue(dependency, out var key) && ErrorOf(key).Length > 0)
            ShowFieldError(key, FormatErrorFor(key, ReadInput()));
    }

    /// <summary>失焦：这个字段做一遍格式检查。碰磁盘的目录存在性也在后台顺带查一次。</summary>
    private async void RefreshField(object sender, bool checkDirectory)
    {
        if (!IsInitialized || _loading || _mode == EditorMode.View) return;
        if (sender is not DependencyObject dependency || !_keyOf.TryGetValue(dependency, out var key)) return;
        if (key == TaskField.Name)
        {
            ValidateName();
            return;
        }
        var input = ReadInput();
        var format = FormatErrorFor(key, input);
        ShowFieldError(key, format);
        if (!checkDirectory || format is not null) return;
        foreach (var check in TaskEditorRules.DirectoriesToCheck(input, TouchDir(key)))
        {
            if (check.Key != key) continue;
            var version = _dirChecks.TryGetValue(key, out var current) ? current + 1 : 1;
            _dirChecks[key] = version;
            var path = check.Path;
            var exists = await PathChecks.DirectoryExistsAsync(path);
            // 等待期间用户又动了这个字段，或者又查了一次：这一回的结果作废
            if (_closed || _dirChecks.TryGetValue(key, out var latest) && latest != version) return;
            if (!string.Equals(ValueOf(ReadInput(), key), path.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            if (!exists) ShowFieldError(key, check.Message);
        }
    }

    /// <summary>用户动过某个目录字段之后，它就不再是「没改过的值」。</summary>
    private ISet<string> TouchDir(string touchedKey)
    {
        _unchangedDirectoryKeys.Remove(touchedKey);
        return _unchangedDirectoryKeys;
    }

    private void Field_LostFocus(object sender, RoutedEventArgs e) => RefreshField(sender, false);
    private void Dir_LostFocus(object sender, RoutedEventArgs e) => RefreshField(sender, true);
    private void Password_LostFocus(object sender, RoutedEventArgs e) => RefreshField(sender, false);

    // ============ 表单内容 ============

    private TaskFormInput ReadInput() => new()
    {
        Kind = _kind,
        Name = TbName.Text ?? "",
        Enabled = ChkEnabled.IsChecked == true,
        WaitForCatchUp = ChkWaitCatchUp.IsChecked == true,
        SyncWindow = ChkUseSyncWindow.IsChecked == true ? TbSyncWindow.Text ?? "" : "",
        FileSource = FileSource.Text ?? "",
        SameTarget = ChkSameTarget.IsChecked == true,
        FileTarget = FileTarget.Text ?? "",
        FileExclude = FileExclude.Text ?? "",
        FileRate = FileRate.Text ?? "0",
        FileScanInterval = FileScanInterval.Text ?? "300",
        VerifyChecksum = ChkVerifyChecksum.IsChecked == true,
        MySqlHost = MyHost.Text ?? "",
        MySqlPort = MyPort.Text ?? "",
        MySqlUser = MyUser.Text ?? "",
        MySqlPassword = MyPassword.Password,
        MySqlRootPassword = MyRootPassword.Password,
        MySqlBinDir = MyBinDir.Text ?? "",
        PgHost = PgHost.Text ?? "",
        PgPort = PgPort.Text ?? "",
        PgUser = PgUser.Text ?? "",
        PgPassword = PgPassword.Password,
        PgSlot = PgSlot.Text ?? "",
        PgBinDir = PgBinDir.Text ?? "",
        SqlInstance = SqlInstance.Text ?? "",
        SqlDatabase = SqlDatabase.Text ?? "",
        SqlIntegrated = SqlAuth.SelectedIndex != 1,
        SqlPassword = SqlPassword.Password,
        SqlBackupDir = SqlBackupDir.Text ?? "",
    };

    private static string ValueOf(TaskFormInput input, string key) => key switch
    {
        TaskField.FileSource => input.FileSource.Trim(),
        TaskField.MySqlBinDir => input.MySqlBinDir.Trim(),
        TaskField.PgBinDir => input.PgBinDir.Trim(),
        TaskField.SqlBackupDir => input.SqlBackupDir.Trim(),
        _ => "",
    };

    private SyncJobDefinition BuildResult() => TaskEditorRules.Build(ReadInput(), _original);

    /// <summary>全量检查：格式 + 后台确认目录存在。有错时全部显示出来、焦点落在第一个出错的字段。</summary>
    internal async Task<bool> ValidateAllAsync()
    {
        _nameTimer?.Stop();
        var input = ReadInput();
        var errors = TaskEditorRules.ValidateFormat(input, _existing, _originalName);
        var checks = TaskEditorRules.DirectoriesToCheck(input, _unchangedDirectoryKeys);
        if (errors.Count == 0 && checks.Count > 0)
        {
            var results = await Task.WhenAll(checks.Select(async check => (check, await PathChecks.DirectoryExistsAsync(check.Path))));
            errors.AddRange(results.Where(r => !r.Item2).Select(r => new FieldError(r.check.Key, r.check.Message)));
        }
        ShowErrors(errors);
        if (errors.Count > 0) FocusFirst(errors);
        return errors.Count == 0;
    }

    // ============ 测试连接 ============

    private void ClearTestResult()
    {
        _testedFingerprint = null;
        TestResult.Visibility = Visibility.Collapsed;
    }

    /// <summary>表单有改动后，上一次的测试结果清空。</summary>
    private void ClearTestResultIfChanged()
    {
        if (_testedFingerprint is null) return;
        if (ReadInput().ConnectionFingerprint() != _testedFingerprint) ClearTestResult();
    }

    private async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TestConnectionAsync();
        }
        catch (Exception ex)
        {
            // 测试连接是只读探测：失败只影响结果文字，不让异常冒到全局错误框
            GuiLocalLog.Error("测试连接时出现内部错误：" + ex);
            if (!_closed) SetTesting(false);
        }
    }

    /// <summary>「测试连接」：用当前填写的连接信息实际连一次，结果写在按钮右侧。表单格式不对时先显示字段的错。</summary>
    internal async Task TestConnectionAsync()
    {
        if (_service is null || _testing || _busy || _mode == EditorMode.View) return;
        var input = ReadInput();
        // 格式没填对就不发请求：先把字段的错显示出来（名称、时段、备份目录与连接无关，不在此时校验）
        var errors = TaskEditorRules.ValidateFormat(input, _existing, _originalName)
            .Where(x => x.Key != TaskField.Name && x.Key != TaskField.SyncWindow && x.Key != TaskField.SqlBackupDir).ToList();
        if (errors.Count > 0)
        {
            ShowErrors(errors);
            FocusFirst(errors);
            return;
        }

        SetTesting(true);
        var fingerprint = input.ConnectionFingerprint();
        PipeResult<DbTestResult> result;
        try
        {
            result = await _service.TestDbConnectionAsync(input.Kind, TaskEditorRules.Build(input, _original).Settings, _lifetime);
        }
        finally
        {
            if (!_closed) SetTesting(false);
        }
        if (_closed) return;
        // 测试期间表单被改过：结果不再对应当前填写的内容，不显示
        if (ReadInput().ConnectionFingerprint() != fingerprint) return;
        _testedFingerprint = fingerprint;

        if (!result.Ok)
        {
            ShowTest(StatusTone.Danger, PipeMessage.Describe(result.Failure!, "连接测试没有完成"), PipeMessage.Detail(result.Failure!));
            if (result.Failure!.Kind is PipeFailureKind.Unreachable or PipeFailureKind.AccessDenied)
            {
                _serviceOnline = false;
                UpdateTestButton();
            }
            return;
        }
        var test = result.Value!;
        if (!test.Supported)
        {
            // 当前版本的服务不提供连接测试：如实说明并把按钮置灰，不做假成功
            DbTestCapability.Note(false);
            ShowTest(StatusTone.Muted, test.Message, null);
            UpdateTestButton();
            return;
        }
        DbTestCapability.Note(true);
        ShowTest(test.Ok ? StatusTone.Success : StatusTone.Danger, test.Message, null);
    }

    private void ShowTest(StatusTone tone, string text, string? tooltip)
    {
        TestIcon.Tone = tone;
        TestIcon.Glyph = tone == StatusTone.Success ? StatusGlyph.Check : tone == StatusTone.Danger ? StatusGlyph.Close : StatusGlyph.Info;
        TestText.Text = text;
        TestText.ToolTip = tooltip;
        TestResult.Visibility = Visibility.Visible;
    }

    private void SetTesting(bool on)
    {
        _testing = on;
        TestProgress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) TestResult.Visibility = Visibility.Collapsed;
        BtnOk.IsEnabled = !on && !_busy;
        UpdateTestButton();
    }

    private void UpdateTestButton()
    {
        var reason = _mode == EditorMode.View ? "查看模式只读，不能测试连接"
            : _testing ? "正在测试…"
            : _service is null ? DbTestCapability.DisabledReason(true, false)
            : _serviceOnline == false ? DbTestCapability.DisabledReason(false, true)
            : DbTestCapability.DisabledReason(true, true);
        BtnTest.DisabledReason = reason ?? "";
        BtnTest.IsEnabled = reason is null && !_testing && !_busy;
        BtnTest.Content = _testing ? "正在测试…" : "测试连接";
    }

    // ============ 目录类字段的「浏览…」（Win7 / Server 2008 R2 没有 OpenFolderDialog，net4x 轨回落 WinForms） ============

    private void BrowseFolder(string title, TextBox target)
    {
        var current = target.Text.Trim();
#if NET10_0_OR_GREATER
        var dialog = new OpenFolderDialog { Title = title };
        try
        {
            if (current.Length > 0 && Directory.Exists(current)) dialog.InitialDirectory = current;
        }
        catch
        {
            // 非法路径：从默认位置开始浏览
        }
        if (dialog.ShowDialog(this) == true) target.Text = dialog.FolderName;
#else
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title,
            ShowNewFolderButton = false,
        };
        try
        {
            if (current.Length > 0 && Directory.Exists(current)) dialog.SelectedPath = current;
        }
        catch
        {
            // 非法路径：从默认位置开始浏览
        }
        if (dialog.ShowDialog(new System.Windows.Forms.NativeWindow()) == System.Windows.Forms.DialogResult.OK) target.Text = dialog.SelectedPath;
#endif
    }

    private void BtnBrowseSource_Click(object sender, RoutedEventArgs e) => BrowseFolder("选择源目录（主节点上要保护的目录）", FileSource);
    private void BtnBrowseTarget_Click(object sender, RoutedEventArgs e) => BrowseFolder("选择目标目录（另一台服务器上的接收目录）", FileTarget);
    private void BtnBrowseMyBin_Click(object sender, RoutedEventArgs e) => BrowseFolder("选择 MySQL 的安装目录（里面有 mysqldump 与 mysql）", MyBinDir);
    private void BtnBrowsePgBin_Click(object sender, RoutedEventArgs e) => BrowseFolder("选择 PostgreSQL 的安装目录（里面有 pg_basebackup 与 pg_ctl）", PgBinDir);
    private void BtnBrowseSqlBackup_Click(object sender, RoutedEventArgs e) => BrowseFolder("选择备份目录（要允许 SQL Server 服务的账号写入）", SqlBackupDir);

    // ============ 保存 / 取消 ============

    private async void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SaveOrCloseAsync();
        }
        catch (Exception ex)
        {
            // 保存流程自己会说明失败；这里是流程之外的异常，窗口留着并留痕
            GuiLocalLog.Error("保存同步任务时出现内部错误：" + ex);
            if (!_closed && _busy) SetSaving(false);
        }
    }

    /// <summary>
    /// 「保存」：先全量检查（有错显示到字段并聚焦第一个，窗口不关、输入不清），
    /// 再把任务定义交给调用方（配置向导）或经保存通道写入配置。返回窗口是否已经关闭（已保存，或查看态关闭）。
    /// </summary>
    internal async Task<bool> SaveOrCloseAsync()
    {
        if (_busy || _testing) return false;
        if (_mode == EditorMode.View)
        {
            DialogCloser.CloseDialog(this, true);
            return true;
        }
        if (!await ValidateAllAsync()) return false;
        var job = BuildResult();
        if (_shell is null)
        {
            // 配置向导：只把定义交给调用方
            Result = job;
            DialogCloser.CloseDialog(this, true);
            return true;
        }
        await SaveStandaloneAsync(job);
        return _closed;
    }

    /// <summary>保存到配置：以最新的配置为基底，只动这一个任务；服务端拒绝时把原因对应回字段。</summary>
    private async Task SaveStandaloneAsync(SyncJobDefinition job)
    {
        var shell = _shell!;
        var latest = ConfigStore.TryLoad() ?? shell.Config;
        if (latest is null)
        {
            ShowTopError("本机还没有集群配置：请先运行「配置集群」。");
            return;
        }
        var index = _mode == EditorMode.Modify ? latest.SyncJobs.FindIndex(j => j.Id == job.Id) : latest.SyncJobs.Count;
        if (index < 0)
        {
            ShowTopError("这个任务已经不在配置里（可能在另一台服务器上被删除了）。关闭这个窗口，刷新后再看。");
            return;
        }
        if (_mode == EditorMode.Modify) latest.SyncJobs[index] = job;
        else latest.SyncJobs.Add(job);

        var action = (_mode == EditorMode.Modify ? "修改同步任务「" : "添加同步任务「") + ClusterStatusMapper.JobName(job) + "」";
        SetSaving(true);
        FormSaveResult result;
        try
        {
            result = await FormSaveFlow.SaveAsync(shell.Service, shell.Operations, latest, latest.ConfigRevision, action, this, _lifetime, shell.ShowToast);
        }
        finally
        {
            if (!_closed) SetSaving(false);
        }
        if (_closed) return;

        if (result.Rejected)
        {
            var (mapped, unmapped) = FieldPathMapper.MapForJob(result.Errors, index, TaskField.ServerPathMap(job.Kind));
            ShowErrors(mapped);
            var extra = unmapped.Select(u => u.Message).ToList();
            if (extra.Count == 0 && result.Errors.Count == 0 && !string.IsNullOrEmpty(result.Error)) extra.Add(result.Error);
            ShowTopError(extra.Count == 0 ? null : "配置没有保存：" + string.Join("；", extra));
            if (mapped.Count > 0) FocusFirst(mapped);
            return;
        }
        if (result.Saved)
        {
            DialogCloser.CloseDialog(this, true);
        }
        // 超时未确认 / 写不进本机文件：保存流程已经把情况说清楚，窗口留着由用户决定
    }

    private void SetSaving(bool on)
    {
        _busy = on;
        GeneralPanel.IsEnabled = !on;
        DataPanel.IsEnabled = !on;
        BtnOk.Content = on ? "正在保存…" : "保存";
        BtnOk.IsEnabled = !on && !_testing;
        BtnCancel.IsEnabled = !on;
        BusyText.Text = "正在保存配置，请稍候…";
        BusyText.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) ShowTopError(null);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 保存进行中不能关窗：关了就看不到保存结果，也可能重复提交
        if (_busy) e.Cancel = true;
        base.OnClosing(e);
    }

    private void Cancel()
    {
        if (_busy) return;
        DialogCloser.CloseDialog(this, _mode == EditorMode.View ? true : false);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Cancel();

    /// <summary>Esc 等同取消或关闭；保存进行中不响应。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Cancel();
    }
}
