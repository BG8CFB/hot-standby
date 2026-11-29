using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;

namespace Ha.Gui.Services;

/// <summary>字段级错误：Key 是表单里某个字段的标识（各表单自己定义），Message 是给使用者看的原因与改法。</summary>
public sealed record FieldError(string Key, string Message);

/// <summary>
/// 表单保存配置的结果。与 ConfigSaveResult 相比多带「被拒绝时的原始错误清单」——表单把它们显示到对应字段下方
/// （规格 2/2 §7.3），定位不到的显示在表单顶部。
/// </summary>
public sealed record FormSaveResult(ConfigSaveOutcome Outcome, string Summary, IReadOnlyList<FieldErrorDto> Errors, string Error)
{
    /// <summary>配置现在是否已保存（含只写本机文件、超时后回读确认）。</summary>
    public bool Saved => Outcome is ConfigSaveOutcome.SavedInPlace or ConfigSaveOutcome.SavedEngineReloaded
        or ConfigSaveOutcome.NeedsRestart or ConfigSaveOutcome.Restarted or ConfigSaveOutcome.TimeoutConfirmed
        or ConfigSaveOutcome.SavedLocally;

    public bool Rejected => Outcome == ConfigSaveOutcome.Rejected;
}

/// <summary>
/// 表单类窗口（任务编辑器、设置页各分组）保存配置的入口：仍走 ConfigSaveFlow（带 BaseRevision、分级提示、
/// 超时回读、离线落本机），区别只在「服务拒绝」这一种结果——统一流程对拒绝会弹消息框，而表单要把每条原因
/// 显示到字段下面，所以这里把拒绝截下来交给调用方，其余结果原样返回。
/// </summary>
public static class FormSaveFlow
{
    /// <summary>
    /// owner 是发起保存的窗口：需要重启服务的询问以它为属主，不会被压在模态窗口后面。
    /// toast 是主窗口状态栏的轻提示。
    /// </summary>
    public static async Task<FormSaveResult> SaveAsync(IControlService service, OperationRunner ops, ClusterConfig cfg,
        long? baseRevision, string actionName, Window? owner, CancellationToken ct, Action<string>? toast = null,
        bool askBeforeRestart = true)
    {
        var capture = new RejectionCapture(service);
        // askBeforeRestart=false：调用方已经拿到重启服务的许可（如恢复配置的危险确认里写明了），不再问第二遍
        Func<string, Task<bool>>? askRestart = !askBeforeRestart ? _ => Task.FromResult(true)
            : owner is null ? null : summary => Task.FromResult(AskRestart(owner, summary));
        var result = await ConfigSaveFlow.RunAsync(capture, ops, cfg, baseRevision, actionName, ct, toast, askRestart);
        if (capture.Rejection is { } rejection)
        {
            OperationLog.Record(actionName, false, rejection.Error);
            return new FormSaveResult(ConfigSaveOutcome.Rejected, "配置没有保存：服务没有接受这次修改。", rejection.Errors, rejection.Error);
        }
        return new FormSaveResult(result.Outcome, result.Summary, Array.Empty<FieldErrorDto>(), "");
    }

    private static bool AskRestart(Window owner, string summary) =>
        MessageBoxEx.Show(owner, new MsgBoxOptions("需要重启服务", summary)
        {
            Supplement = "现在重启，还是稍后自己重启 HotHA 服务？重启期间约 1 分钟没有保护；如果本机是主节点，另一台服务器会接管。",
            Tone = MsgBoxTone.Warning,
            Buttons = new[]
            {
                new MsgBoxButton("稍后", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                new MsgBoxButton("立即重启", true, MsgBoxButtonStyle.Primary),
            },
        });

    /// <summary>
    /// 包一层控制服务：① 把「服务拒绝」记下来并改报成「已停止等待」——统一流程对后者不弹窗、不落盘、不记失败，
    /// 由表单自己显示字段级原因；② 旧版服务保存成功时不带结构化应答，界面无从知道哪些修改要重启服务——
    /// 本机传输端口是已知的服务级资源（监听与防火墙规则只在服务启动时建立），改了它就按事实补上「需重启服务」，
    /// 新版服务给了应答则以服务端的为准。
    /// </summary>
    internal sealed class RejectionCapture : IControlService
    {
        private readonly IControlService _inner;
        private int? _transferPortBefore;

        public (string Error, List<FieldErrorDto> Errors)? Rejection { get; private set; }

        internal RejectionCapture(IControlService inner) => _inner = inner;

        public async Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default)
        {
            try { _transferPortBefore = ConfigStore.TryLoad()?.TransferPort; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _transferPortBefore = null; }
            var result = await _inner.SaveConfigAsync(cfg, baseRevision, ct);
            if (!result.Ok && result.Failure?.Kind == PipeFailureKind.Rejected)
            {
                var errors = result.Response?.ConfigSave?.Errors ?? new List<FieldErrorDto>();
                Rejection = (result.Failure.Error ?? "服务没有接受这份配置", errors);
                return PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Canceled, "已取消", null));
            }
            if (result.Ok && result.Value is null && _transferPortBefore is { } before && cfg.TransferPort != before)
                return PipeResult<ConfigSaveResultDto?>.Success(new ConfigSaveResultDto { RestartRequired = true }, result.Response);
            return result;
        }

        public Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default) => _inner.GetStatusAsync(ct);
        public Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default) => _inner.GetEventsAsync(tail, ct);
        public Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default) => _inner.GetStatsAsync(ct);
        public Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default) => _inner.GetConfigAsync(ct);
        public Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default) => _inner.RunAsync(op, fill, ct);
        public Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default) => _inner.ProbePortsAsync(ct);
        public Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default) => _inner.TestDbConnectionAsync(kind, settings, ct);
        public Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default) => _inner.ScanDbInstancesAsync(ct);
        public Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default) => _inner.IssuePairCodeAsync(ct);
        public Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default) => _inner.CollectDiagnosticsAsync(ct);
        public Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default) => _inner.ProbeTcpAsync(host, port, timeoutMs, ct);
    }
}

/// <summary>
/// 把服务的字段级错误（Field 是配置路径，如 "Vip.Ip"、"SyncJobs[2].Settings[sourceDir]"）对应到表单字段。
/// 路径里的写法不一（方括号、点、大小写），统一归一后再比对；对应不上的留在清单里由表单显示在顶部。
/// </summary>
public static class FieldPathMapper
{
    /// <summary>归一配置路径：去空白，方括号里的下标或键名一律改成点号（"a[0].b" → "a.0.b"、"Settings[Port]" → "settings.port"），统一小写。</summary>
    public static string Normalize(string? field) =>
        Regex.Replace((field ?? "").Trim(), @"\[([^\]]+)\]", ".$1").ToLowerInvariant();

    /// <summary>按「配置路径 → 表单字段 Key」的字典对应；字典里的路径同样会被归一。</summary>
    public static (List<FieldError> Mapped, List<FieldError> Unmapped) Map(IEnumerable<FieldErrorDto> errors,
        IReadOnlyDictionary<string, string> pathToKey)
    {
        var table = pathToKey.ToDictionary(kv => Normalize(kv.Key), kv => kv.Value, StringComparer.Ordinal);
        var mapped = new List<FieldError>();
        var unmapped = new List<FieldError>();
        foreach (var e in errors)
        {
            var path = Normalize(e.Field);
            var hit = table.TryGetValue(path, out var key) ? key
                : table.Keys.Where(p => path.StartsWith(p + ".", StringComparison.Ordinal)).OrderByDescending(p => p.Length)
                    .Select(p => table[p]).FirstOrDefault();
            if (key is not null) mapped.Add(new FieldError(key, e.Message));
            else unmapped.Add(new FieldError("", e.Message));
        }
        return (mapped, unmapped);
    }

    /// <summary>设置页用：字段 Key 就是配置路径，归一后同名即对应。</summary>
    public static (List<FieldError> Mapped, List<FieldError> Unmapped) MapToKeys(IEnumerable<FieldErrorDto> errors, IEnumerable<string> keys)
    {
        var table = keys.Distinct(StringComparer.Ordinal).ToDictionary(k => Normalize(k), k => k, StringComparer.Ordinal);
        return Map(errors, table);
    }

    /// <summary>
    /// 任务编辑器用：只认这个任务在配置里的位置。jobIndex 是它在 SyncJobs 里的下标（新建 = 追加后的下标）；
    /// 不带下标的路径（"SyncJobs.Name"）与恰好是本下标的路径都算本任务，别的任务的错误不往这个表单上贴。
    /// pathToKey 的键写任务内部路径（"Name"、"Settings.sourcedir"）。
    /// </summary>
    public static (List<FieldError> Mapped, List<FieldError> Unmapped) MapForJob(IEnumerable<FieldErrorDto> errors, int jobIndex,
        IReadOnlyDictionary<string, string> pathToKey)
    {
        var mine = new List<FieldErrorDto>();
        var other = new List<FieldErrorDto>();
        foreach (var e in errors)
        {
            var path = Normalize(e.Field);
            // 本任务的路径："SyncJobs.Name"、"SyncJobs[2].Name"、"SyncJobs.2.Name"；带别的下标的是别的任务
            var m = Regex.Match(path, "^syncjobs(?:\\.(?<index>\\d+))?\\.?(?<rest>.*)$");
            var index = m.Groups["index"].Value;
            if (m.Success && (index.Length == 0 || index == jobIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                mine.Add(new FieldErrorDto(m.Groups["rest"].Value, e.Message));
                continue;
            }
            other.Add(e);
        }
        var (mapped, unmapped) = Map(mine, pathToKey);
        unmapped.AddRange(other.Select(e => new FieldError("", e.Message)));
        return (mapped, unmapped);
    }
}

/// <summary>任务编辑器的表单内容（全是字符串，便于规则与测试脱离控件）。</summary>
public sealed class TaskFormInput
{
    public SyncKind Kind { get; set; } = SyncKind.Files;
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool WaitForCatchUp { get; set; } = true;
    /// <summary>首次全量同步只在指定时间段进行（仅文件目录与 SQL Server 有意义）。</summary>
    public string SyncWindow { get; set; } = "";

    // 文件目录
    public string FileSource { get; set; } = "";
    /// <summary>目标目录与源目录相同（两端同路径）：此时 FileTarget 跟随源目录。</summary>
    public bool SameTarget { get; set; } = true;
    public string FileTarget { get; set; } = "";
    public string FileExclude { get; set; } = "";
    public string FileRate { get; set; } = "0";
    public string FileScanInterval { get; set; } = "300";
    public bool VerifyChecksum { get; set; }

    // MySQL
    public string MySqlHost { get; set; } = "127.0.0.1";
    public string MySqlPort { get; set; } = "3306";
    public string MySqlUser { get; set; } = "repl";
    public string MySqlPassword { get; set; } = "";
    public string MySqlRootPassword { get; set; } = "";
    public string MySqlBinDir { get; set; } = "";

    // PostgreSQL
    public string PgHost { get; set; } = "127.0.0.1";
    public string PgPort { get; set; } = "5432";
    public string PgUser { get; set; } = "postgres";
    public string PgPassword { get; set; } = "";
    public string PgSlot { get; set; } = "hotha_slot";
    public string PgBinDir { get; set; } = "";

    // SQL Server
    public string SqlInstance { get; set; } = "";
    public string SqlDatabase { get; set; } = "";
    public bool SqlIntegrated { get; set; } = true;
    public string SqlPassword { get; set; } = "";
    public string SqlBackupDir { get; set; } = "";

    /// <summary>供「表单有改动后清空测试结果」用：只比连接相关的字段。</summary>
    public string ConnectionFingerprint() => Kind switch
    {
        SyncKind.MySql => $"mysql|{MySqlHost}|{MySqlPort}|{MySqlUser}|{MySqlPassword}|{MySqlRootPassword}|{MySqlBinDir}",
        SyncKind.PostgreSql => $"pg|{PgHost}|{PgPort}|{PgUser}|{PgPassword}|{PgSlot}|{PgBinDir}",
        SyncKind.SqlServer => $"sql|{SqlInstance}|{SqlDatabase}|{SqlIntegrated}|{SqlPassword}|{SqlBackupDir}",
        _ => "files",
    };
}

/// <summary>任务表单字段的标识（ValidationHint 的对应键、服务端字段路径的落点）。</summary>
public static class TaskField
{
    public const string Name = "Name";
    public const string SyncWindow = "SyncWindow";
    public const string FileSource = "Files.Source";
    public const string FileTarget = "Files.Target";
    public const string FileExclude = "Files.Exclude";
    public const string FileRate = "Files.Rate";
    public const string FileScan = "Files.Scan";
    public const string MySqlHost = "MySql.Host";
    public const string MySqlPort = "MySql.Port";
    public const string MySqlUser = "MySql.User";
    public const string MySqlPassword = "MySql.Password";
    public const string MySqlBinDir = "MySql.BinDir";
    public const string PgHost = "Pg.Host";
    public const string PgPort = "Pg.Port";
    public const string PgUser = "Pg.User";
    public const string PgPassword = "Pg.Password";
    public const string PgSlot = "Pg.Slot";
    public const string PgBinDir = "Pg.BinDir";
    public const string SqlInstance = "Sql.Instance";
    public const string SqlDatabase = "Sql.Database";
    public const string SqlPassword = "Sql.Password";
    public const string SqlBackupDir = "Sql.BackupDir";

    /// <summary>
    /// 服务端字段路径 → 表单字段，按任务类型给：MySQL 与 PostgreSQL 的键名只差大小写，同一张表里分不开，
    /// 而编辑器同一时刻只编辑一种类型。路径是任务内部的那一段（"Name"、"Settings.sourceDir"）。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ServerPathMap(SyncKind kind)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = Name,
            ["Settings.InitialSyncWindow"] = SyncWindow,
        };
        switch (kind)
        {
            case SyncKind.MySql:
                map["Settings.Host"] = MySqlHost; map["Settings.Port"] = MySqlPort; map["Settings.User"] = MySqlUser;
                map["Settings.Password"] = MySqlPassword; map["Settings.BinDir"] = MySqlBinDir;
                break;
            case SyncKind.PostgreSql:
                map["Settings.host"] = PgHost; map["Settings.port"] = PgPort; map["Settings.user"] = PgUser;
                map["Settings.password"] = PgPassword; map["Settings.slotName"] = PgSlot; map["Settings.binDir"] = PgBinDir;
                break;
            case SyncKind.SqlServer:
                map["Settings.Instance"] = SqlInstance; map["Settings.Database"] = SqlDatabase;
                map["Settings.SaPassword"] = SqlPassword; map["Settings.BackupDir"] = SqlBackupDir;
                break;
            default:
                map["Settings.sourceDir"] = FileSource; map["Settings.targetDir"] = FileTarget; map["Settings.DestDir"] = FileTarget;
                map["Settings.rateLimitMbps"] = FileRate; map["Settings.ScanIntervalSec"] = FileScan;
                break;
        }
        return map;
    }
}

/// <summary>
/// 任务编辑器的规则（规格 2/2 §5.1）：名称、四种类型的默认值与校验、构造任务定义。纯函数，不碰控件与磁盘。
/// 引擎侧 Settings 的键名在这里写死（界面不引用同步模块）：MySQL / SQL Server 用 PascalCase，PostgreSQL 与
/// 文件目录用 camelCase——它们是引擎大小写敏感读取的规范键。
/// </summary>
public static class TaskEditorRules
{
    public const int NameMaxLength = 31;

    /// <summary>四种类型的默认名称。名称规则不允许空格，所以 SQL Server 的默认名连写。</summary>
    public static string DefaultName(SyncKind kind) => kind switch
    {
        SyncKind.MySql => "MySQL同步",
        SyncKind.SqlServer => "SQLServer同步",
        SyncKind.PostgreSql => "PostgreSQL同步",
        _ => "文件目录同步",
    };

    /// <summary>默认名与现有任务重名时追加序号（「文件目录同步2」「文件目录同步3」…）。</summary>
    public static string SuggestName(SyncKind kind, IEnumerable<string>? existing)
    {
        var taken = new HashSet<string>((existing ?? Array.Empty<string>()).Select(n => (n ?? "").Trim()), StringComparer.Ordinal);
        var baseName = DefaultName(kind);
        if (!taken.Contains(baseName)) return baseName;
        for (var n = 2; ; n++)
        {
            var candidate = baseName + n;
            if (!taken.Contains(candidate) && candidate.Length <= NameMaxLength) return candidate;
        }
    }

    /// <summary>名称规则：1–31 个字符、不含空格、不重名。originalName 是修改态的原名（改名不算重名）。</summary>
    public static string? NameError(string? name, IEnumerable<string>? existing, string? originalName)
    {
        var text = (name ?? "").Trim();
        if (text.Length == 0) return "请输入名称";
        if (text.Length > NameMaxLength) return "名称不能超过 31 个字符";
        if (text.Any(char.IsWhiteSpace)) return "名称不能包含空格";
        if (!string.IsNullOrEmpty(originalName) && string.Equals(text, originalName, StringComparison.Ordinal)) return null;
        return (existing ?? Array.Empty<string>()).Any(n => string.Equals((n ?? "").Trim(), text, StringComparison.Ordinal))
            ? "已经有同名的任务" : null;
    }

    /// <summary>主机名或 IPv4 地址。</summary>
    public static bool IsValidHost(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.Length == 0 || h.Length > 255 || h.Any(char.IsWhiteSpace)) return false;
        return NetProbe.IsIPv4(h) || Uri.CheckHostName(h) == UriHostNameType.Dns;
    }

    /// <summary>盘符根（D:\…）或 UNC（\\server\share\…）的完整路径；"data"、"C:foo" 这类相对路径不算。</summary>
    public static bool IsFullPath(string? path) =>
        Regex.IsMatch((path ?? "").Trim(), @"^[A-Za-z]:[\\/]|^\\\\[^\\]+\\[^\\]+");

    /// <summary>端口 1–65535 的整数。</summary>
    public static bool IsValidPort(string? port) => int.TryParse((port ?? "").Trim(), out var p) && p is >= 1 and <= 65535;

    /// <summary>
    /// 低峰窗口，与引擎同格式："HH:mm[:ss]-HH:mm[:ss]"，可跨零点，起止不得相同，留空 = 立即执行。
    /// </summary>
    public static bool IsValidSyncWindow(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) return true;
        var parts = s.Split(new[] { '-' }, 2);
        if (parts.Length != 2) return false;
        // TimeSpan 解析：hh 上限 23，天然拒绝 25:00 与负值
        var formats = new[] { @"hh\:mm", @"hh\:mm\:ss" };
        return TimeSpan.TryParseExact(parts[0].Trim(), formats, null, System.Globalization.TimeSpanStyles.None, out var start)
            && TimeSpan.TryParseExact(parts[1].Trim(), formats, null, System.Globalization.TimeSpanStyles.None, out var end)
            && start != end;
    }

    private static string? IntRange(string? text, int min, int max, string message) =>
        int.TryParse((text ?? "").Trim(), out var v) && v >= min && v <= max ? null : message;

    private static string? PathFormat(string? text, bool required, string requiredMessage)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return required ? requiredMessage : null;
        if (t.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return "路径里有不能使用的字符";
        return IsFullPath(t) ? null : "请输入完整的绝对路径（例如 D:\\data）";
    }

    /// <summary>
    /// 只做格式类检查（输入停顿与失焦时用；不含目录存在性——那是要碰磁盘的检查，另见 DirectoriesToCheck）。
    /// original 是修改态的原任务：没改过的目录不再要求本机存在（备节点上主节点的源目录、自动查找的客户端目录本就可以不在本机）。
    /// </summary>
    public static List<FieldError> ValidateFormat(TaskFormInput input, IEnumerable<string>? existing, string? originalName)
    {
        var errors = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) errors.Add(new FieldError(key, message));
        }

        Add(TaskField.Name, NameError(input.Name, existing, originalName));
        switch (input.Kind)
        {
            case SyncKind.Files:
                Add(TaskField.FileSource, PathFormat(input.FileSource, true, "请选择要同步的源目录"));
                if (!input.SameTarget)
                    Add(TaskField.FileTarget, PathFormat(input.FileTarget, true, "请填写目标目录，或勾选「两端相同」"));
                Add(TaskField.FileRate, IntRange(input.FileRate, 0, 100000, "请输入 0 到 100000 之间的整数，0 表示不限速"));
                Add(TaskField.FileScan, IntRange(input.FileScanInterval, 1, 86400, "请输入 1 到 86400 之间的秒数"));
                break;
            case SyncKind.MySql:
                Add(TaskField.MySqlHost, IsValidHost(input.MySqlHost) ? null : "请输入主机名或 IPv4 地址");
                Add(TaskField.MySqlPort, IsValidPort(input.MySqlPort) ? null : "请输入 1 到 65535 之间的端口");
                Add(TaskField.MySqlUser, string.IsNullOrWhiteSpace(input.MySqlUser) ? "请填写复制账号" : null);
                Add(TaskField.MySqlPassword, input.MySqlPassword.Length == 0 ? "请填写密码" : null);
                Add(TaskField.MySqlBinDir, PathFormat(input.MySqlBinDir, false, ""));
                break;
            case SyncKind.PostgreSql:
                Add(TaskField.PgHost, IsValidHost(input.PgHost) ? null : "请输入主机名或 IPv4 地址");
                Add(TaskField.PgPort, IsValidPort(input.PgPort) ? null : "请输入 1 到 65535 之间的端口");
                Add(TaskField.PgUser, string.IsNullOrWhiteSpace(input.PgUser) ? "请填写用户名" : null);
                Add(TaskField.PgPassword, input.PgPassword.Length == 0 ? "请填写密码" : null);
                // 数据库只接受小写的复制槽名，大写要等任务跑起来才在引擎侧报错
                Add(TaskField.PgSlot, Regex.IsMatch(input.PgSlot.Trim(), "^[a-z0-9_]+$") ? null : "只能使用小写字母、数字和下划线");
                Add(TaskField.PgBinDir, PathFormat(input.PgBinDir, false, ""));
                break;
            case SyncKind.SqlServer:
                Add(TaskField.SqlInstance, string.IsNullOrWhiteSpace(input.SqlInstance) ? "请填写实例" : null);
                Add(TaskField.SqlDatabase, string.IsNullOrWhiteSpace(input.SqlDatabase) ? "请填写数据库" : null);
                Add(TaskField.SqlPassword, !input.SqlIntegrated && input.SqlPassword.Length == 0 ? "请填写密码" : null);
                Add(TaskField.SqlBackupDir, PathFormat(input.SqlBackupDir, true, "请输入一个两台服务器上都存在的目录路径"));
                break;
        }
        if (input.Kind is SyncKind.Files or SyncKind.SqlServer && !IsValidSyncWindow(input.SyncWindow))
            errors.Add(new FieldError(TaskField.SyncWindow, "请按 22:00-06:00 的格式填写，留空表示立即执行"));
        return errors;
    }

    /// <summary>
    /// 需要在后台确认「本机存在」的目录及其不存在时的报错。只查有值的路径；
    /// unchanged 里的键是修改态没改过的目录——它们的值是否在本机存在由运行中的任务说话，不在保存时拦。
    /// </summary>
    public static IReadOnlyList<(string Key, string Path, string Message)> DirectoriesToCheck(TaskFormInput input, ISet<string> unchanged)
    {
        var list = new List<(string, string, string)>();
        void Add(string key, string path, string missing)
        {
            var t = (path ?? "").Trim();
            if (t.Length == 0 || !IsFullPath(t) || unchanged.Contains(key)) return;
            list.Add((key, t, missing));
        }
        switch (input.Kind)
        {
            case SyncKind.Files:
                Add(TaskField.FileSource, input.FileSource, "这个目录在本机上不存在，请先创建");
                break;
            case SyncKind.MySql:
                Add(TaskField.MySqlBinDir, input.MySqlBinDir, "这个目录不存在，请核对，或留空自动查找");
                break;
            case SyncKind.PostgreSql:
                Add(TaskField.PgBinDir, input.PgBinDir, "这个目录不存在，请核对，或留空自动查找");
                break;
            case SyncKind.SqlServer:
                Add(TaskField.SqlBackupDir, input.SqlBackupDir, "这个目录在本机上不存在，请先在两台服务器上都创建它");
                break;
        }
        return list;
    }

    /// <summary>本机默认备份目录：本机存在才作为默认值带出（默认值必须是能通过校验的值）。</summary>
    public static string DefaultSqlBackupDir() =>
        Directory.Exists(@"C:\HotHA\sqlbackup") ? @"C:\HotHA\sqlbackup" : "";

    /// <summary>按当前类型构造任务定义。original 是修改态的原任务：在其 Settings 上合并，未暴露的调优键原样保留。</summary>
    public static SyncJobDefinition Build(TaskFormInput input, SyncJobDefinition? original)
    {
        var settings = original is not null
            ? new Dictionary<string, string>(original.Settings, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (input.Kind)
        {
            case SyncKind.Files:
                settings["sourceDir"] = input.FileSource.Trim();
                settings["targetDir"] = input.SameTarget ? input.FileSource.Trim() : input.FileTarget.Trim();
                settings["exclude"] = (input.FileExclude ?? "").Trim();
                settings["rateLimitMbps"] = input.FileRate.Trim();
                settings["ScanIntervalSec"] = input.FileScanInterval.Trim();
                settings["verifyChecksum"] = input.VerifyChecksum ? "true" : "false";
                break;
            case SyncKind.MySql:
                settings["Host"] = input.MySqlHost.Trim();
                settings["Port"] = input.MySqlPort.Trim();
                settings["User"] = input.MySqlUser.Trim();
                settings["Password"] = input.MySqlPassword;
                settings["RootPassword"] = input.MySqlRootPassword;
                settings["BinDir"] = (input.MySqlBinDir ?? "").Trim();
                break;
            case SyncKind.PostgreSql:
                settings["host"] = input.PgHost.Trim();
                settings["port"] = input.PgPort.Trim();
                settings["user"] = input.PgUser.Trim();
                settings["password"] = input.PgPassword;
                settings["slotName"] = input.PgSlot.Trim();
                settings["binDir"] = (input.PgBinDir ?? "").Trim();
                break;
            case SyncKind.SqlServer:
                settings["Instance"] = input.SqlInstance.Trim();
                settings["Database"] = input.SqlDatabase.Trim();
                if (input.SqlIntegrated)
                {
                    settings["IntegratedSecurity"] = "true";
                    settings.Remove("SaPassword");
                }
                else
                {
                    settings["SaPassword"] = input.SqlPassword;
                    settings.Remove("IntegratedSecurity");
                }
                settings["BackupDir"] = input.SqlBackupDir.Trim();
                // 1.3.20 及更早的控制台写过引擎不认识的 authMode / user 键：修改时顺手清掉
                settings.Remove("authMode");
                settings.Remove("user");
                break;
        }
        // 低峰窗口只属于文件目录与 SQL Server：别的类型不带这个键，切换类型时隐藏的旧值也不会写进去
        if (input.Kind is SyncKind.Files or SyncKind.SqlServer && input.SyncWindow.Trim().Length > 0)
            settings["InitialSyncWindow"] = input.SyncWindow.Trim();
        else
            settings.Remove("InitialSyncWindow");

        return new SyncJobDefinition
        {
            Id = original?.Id ?? Guid.NewGuid().ToString("N")[..12],
            Kind = input.Kind,
            Name = (input.Name ?? "").Trim(),
            Enabled = input.Enabled,
            WaitForCatchUpOnFailover = input.WaitForCatchUp,
            Settings = settings,
        };
    }

    /// <summary>从任务定义回填表单（大小写不敏感读：规范键与 1.3.20 前的小写旧键都能回填）。</summary>
    public static TaskFormInput FromJob(SyncJobDefinition job)
    {
        var s = job.Settings;
        string Get(string key) => s.TryGetValue(key, out var v) && v is not null ? v
            : s.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value ?? "";

        var input = new TaskFormInput
        {
            Kind = job.Kind, Name = job.Name ?? "", Enabled = job.Enabled, WaitForCatchUp = job.WaitForCatchUpOnFailover,
            SyncWindow = Get("InitialSyncWindow"),
        };
        switch (job.Kind)
        {
            case SyncKind.MySql:
                input.MySqlHost = Get("Host"); input.MySqlPort = Get("Port"); input.MySqlUser = Get("User");
                input.MySqlPassword = Get("Password"); input.MySqlRootPassword = Get("RootPassword"); input.MySqlBinDir = Get("BinDir");
                break;
            case SyncKind.SqlServer:
                input.SqlInstance = Get("Instance"); input.SqlDatabase = Get("Database"); input.SqlBackupDir = Get("BackupDir");
                // 认证：规范键 IntegratedSecurity；旧控制台的 authMode 键兜底；缺省 = Windows 身份验证
                input.SqlIntegrated = Get("IntegratedSecurity").Equals("true", StringComparison.OrdinalIgnoreCase) || Get("authMode") == "Windows";
                input.SqlPassword = Get("SaPassword") is { Length: > 0 } pw ? pw : Get("password");
                break;
            case SyncKind.Files:
                input.FileSource = Get("sourceDir");
                input.SameTarget = Get("targetDir").Length == 0 || string.Equals(Get("targetDir"), Get("sourceDir"), StringComparison.OrdinalIgnoreCase);
                input.FileTarget = Get("targetDir");
                input.FileExclude = Get("exclude");
                input.FileRate = Get("rateLimitMbps") is { Length: > 0 } rate ? rate : "0";
                input.FileScanInterval = Get("ScanIntervalSec") is { Length: > 0 } scan ? scan : "300";
                input.VerifyChecksum = Get("verifyChecksum").Equals("true", StringComparison.OrdinalIgnoreCase);
                break;
            case SyncKind.PostgreSql:
                input.PgHost = Get("host") is { Length: > 0 } h ? h : "127.0.0.1";
                input.PgPort = Get("port") is { Length: > 0 } p ? p : "5432";
                input.PgUser = Get("user") is { Length: > 0 } u ? u : "postgres";
                input.PgPassword = Get("password"); input.PgSlot = Get("slotName"); input.PgBinDir = Get("binDir");
                break;
        }
        return input;
    }
}

/// <summary>
/// 数据库「测试连接」的能力探测。协议里没有单独的能力信号，只能在第一次实际测试时知道：
/// 服务应答里没有连接结果就是「当前版本的服务不支持」（ControlService 报 Supported=false）。
/// 这里把它记住——之后打开的编辑器直接禁用按钮并写明原因，不必每次白试一次（控制台重启后重新探测）。
/// </summary>
public static class DbTestCapability
{
    /// <summary>null = 还不知道；false = 当前版本的服务不支持连接测试；true = 支持。</summary>
    public static bool? Supported { get; private set; }

    public static void Note(bool supported) => Supported = supported;

    /// <summary>按钮不可用的原因；可用时返回 null。serviceOnline = 服务当前连得上。</summary>
    public static string? DisabledReason(bool serviceOnline, bool serviceAvailable) =>
        !serviceAvailable ? "保存任务后，可以在「同步任务」页的「编辑」里测试连接"
            : !serviceOnline ? "HotHA 服务没有运行，暂时不能测试连接"
            : Supported == false ? "当前版本的 HotHA 服务不支持连接测试"
            : null;

    internal static void Reset() => Supported = null;
}

/// <summary>碰磁盘 / 网络的检查一律放后台线程（GUI-23）：UNC 路径上一次 Directory.Exists 可能卡几秒。</summary>
public static class PathChecks
{
    public static Task<bool> DirectoryExistsAsync(string path) => Task.Run(() =>
    {
        try { return Directory.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    });
}

/// <summary>让对话框不超出当前工作区：内容多时在窗口内部滚动，按钮始终够得着（GUI-24）。</summary>
public static class DialogSizing
{
    public static void FitToWorkArea(Window window) =>
        Fit(window, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);

    /// <summary>按给定工作区收紧窗口的尺寸边界；截图工具用它注入 911×480 这类低工作区复现 R3G-09 场景。</summary>
    internal static void Fit(Window window, double workWidth, double workHeight)
    {
        var (minW, minH, maxW, maxH) = Fit(window.MinWidth, window.MinHeight, workWidth, workHeight);
        window.MinWidth = minW;
        window.MinHeight = minH;
        window.MaxWidth = maxW;
        window.MaxHeight = maxH;
    }

    /// <summary>
    /// 工作区能容纳的窗口尺寸边界，连同压进边界以内的最小尺寸。WPF 里 MinHeight 优先于 MaxHeight：
    /// 不把 XAML 声明的最小值压下来，低逻辑分辨率（如 1366×768@150% 的逻辑工作区约 911×480）下
    /// 最小高度会顶过最大高度，底部按钮行落到屏幕外且窗口缩不回去（R3G-09）。
    /// </summary>
    internal static (double MinWidth, double MinHeight, double MaxWidth, double MaxHeight) Fit(
        double minWidth, double minHeight, double workWidth, double workHeight)
    {
        // 各留一点余量给窗口边框与任务栏；再小的工作区也保底 480×360
        var maxW = Math.Max(480, workWidth - 16);
        var maxH = Math.Max(360, workHeight - 40);
        return (Math.Min(minWidth, maxW), Math.Min(minHeight, maxH), maxW, maxH);
    }
}

/// <summary>备份文件的读写与摘要（规格 2/2 §5.3）。</summary>
public sealed record BackupSummary(
    string ClusterName, string SelfName, bool PreferPrimary, string PeerName, string PeerAddress,
    string HeartbeatText, string Vip, int JobCount, int ServiceCount, long Revision)
{
    /// <summary>恢复配置对话框「摘要」卡的行。</summary>
    public IReadOnlyList<DetailRow> Rows => new[]
    {
        new DetailRow("集群名", ClusterName),
        new DetailRow("本机角色", PreferPrimary ? "优先作为主节点" : "优先作为备节点"),
        new DetailRow("对端节点", string.IsNullOrEmpty(PeerAddress) ? "还没有加入" : (string.IsNullOrEmpty(PeerName) ? PeerAddress : $"{PeerName}（{PeerAddress}）")),
        new DetailRow("虚拟 IP", string.IsNullOrEmpty(Vip) ? "未配置" : Vip),
        new DetailRow("同步任务", $"{JobCount} 个"),
        new DetailRow("受控服务", $"{ServiceCount} 个"),
    };
}

/// <summary>读备份文件的结果：Config 是归一并通过校验的配置；读不了时 Error 给一句人话，Detail 是异常原文（只进「详细信息」）。</summary>
public sealed record BackupReadResult(ClusterConfig? Config, string? Error, string? Detail);

public static class BackupFiles
{
    public static string FileName(DateTime now) => $"HotHA-配置备份-{now:yyyyMMdd}.json";

    /// <summary>默认落在桌面。</summary>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), FileName(DateTime.Now));

    /// <summary>备份目标路径的检查；合法返回 null。</summary>
    public static string? TargetError(string? path)
    {
        var t = (path ?? "").Trim();
        if (t.Length == 0) return "请填写备份文件的完整路径";
        if (t.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return "路径里有不能使用的字符";
        if (!Path.IsPathRooted(t)) return "请输入完整的路径（例如桌面上的一个 .json 文件）";
        return null;
    }

    /// <summary>写备份：不含集群密钥，但含同步任务的数据库密码，所以文件权限按敏感文件收紧。失败返回原因。</summary>
    public static Task<string?> WriteAsync(ClusterConfig cfg, string path) => Task.Run(() =>
    {
        try
        {
            cfg.PairingToken = null;
            ConfigStore.SaveSecretFile(cfg, path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return ex is UnauthorizedAccessException ? "没有权限写入这个位置" : "无法写入这个文件";
        }
    });

    /// <summary>读备份并做与保存配置相同的校验。文件不存在、不是配置文件、内容不合法各给一句人话；原文放 Detail。</summary>
    public static BackupReadResult Read(string? path)
    {
        var t = (path ?? "").Trim();
        if (t.Length == 0) return new BackupReadResult(null, "请选择备份文件", null);
        var loaded = ConfigStore.Load(t);
        if (loaded.Config is null)
        {
            // 文件在位但解析不了 = 不是配置文件；其余（不存在、访问被拒绝、IO 错误）按「读不了」说，原文给详细信息
            return new BackupReadResult(null, loaded.Corrupt ? "无法读取这个文件：不是 HotHA 的配置文件。" : "无法读取这个文件", loaded.Error);
        }
        var (config, errors) = ConfigValidator.NormalizeAndValidate(loaded.Config);
        if (errors.Count > 0)
            return new BackupReadResult(null, "这份配置不能用于恢复。", string.Join("\n", errors));
        config.PairingToken = null;
        config.ConfigPath = "";
        return new BackupReadResult(config, null, null);
    }

    public static BackupSummary Describe(ClusterConfig cfg) => new(
        cfg.Name, cfg.Self?.Name ?? "", cfg.PreferPrimary, cfg.Peer?.Name ?? "", cfg.Peer?.PeerAddress ?? "",
        $"{cfg.Heartbeat.IntervalMs / 1000.0:0.###} 秒 × {cfg.Heartbeat.DeadThreshold} 次（端口 {cfg.Heartbeat.Port}）",
        cfg.Vip?.Ip ?? "", cfg.SyncJobs?.Count ?? 0, cfg.GuardedServices?.Count ?? 0, cfg.ConfigRevision);

    /// <summary>
    /// 恢复方案：用备份的集群级设置与任务，配本机的节点本地字段（节点名、心跳地址、网卡、优先角色、附加链路）。
    /// 两台机器的节点本地字段本就不同，整份照搬会让两台同名同地址；备份若是在另一台服务器上做的，先换到本机视角。
    /// 调用方再把它经保存通道交给服务（修订号由服务推进并同步到对端，GUI-08）。
    /// </summary>
    public static (ClusterConfig Config, BackupSummary Summary, string? Note) RestorePlan(ClusterConfig? local, ClusterConfig backup)
    {
        var source = backup;
        string? note = null;
        if (local is not null
            && !string.Equals(backup.Self?.Name, local.Self?.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(backup.Self?.Name, local.Peer?.Name, StringComparison.OrdinalIgnoreCase))
        {
            source = PeerConfigExporter.BuildPeer(backup);
            note = "这份备份是在另一台服务器上做的，已按本机的角度转换。";
        }
        var merged = ConfigMirror.MergeIncoming(local, source);
        merged.PairingToken = null;
        merged.ConfigPath = "";
        return (merged, Describe(merged), note);
    }
}

/// <summary>
/// 日志查看器的分页（GUI-39）。日志按时间倒序，新事件不断插到最前面：翻到第 N 页后，记住这一页第一条作为锚点，
/// 每次刷新都贴着锚点重切，页里的内容就不会被顶走；回到第一页才永远显示最新。
/// </summary>
public sealed class LogPager
{
    private List<string>? _keys;

    public int PageSize { get; private set; }
    /// <summary>当前页在全量行里的起点。</summary>
    public int Start { get; private set; }
    /// <summary>true = 第一页，永远显示最新；翻过页之后为 false，直到回到首页。</summary>
    public bool Newest { get; private set; } = true;
    /// <summary>翻页后要贴着的行（下一次 Slice 生效）。</summary>
    private string? _pendingKey;

    public int PageNo => Start / PageSize + 1;
    public int PageCount => _keys is null ? 1 : PageCountOf(_keys.Count, PageSize);

    public static int PageCountOf(int total, int pageSize) => Math.Max(1, (total + pageSize - 1) / pageSize);

    public LogPager(int pageSize = 200) => PageSize = Math.Max(1, pageSize);

    /// <summary>用新的全量行重切当前页并返回这一页的内容。</summary>
    public List<T> Slice<T>(IReadOnlyList<T> rows, Func<T, string> keyOf)
    {
        var keys = rows.Select(keyOf).ToList();
        var lastStart = (PageCountOf(keys.Count, PageSize) - 1) * PageSize;
        int start;
        if (Newest) start = 0;
        else if (_pendingKey is not null && keys.IndexOf(_pendingKey) is var idx && idx >= 0) start = Math.Min(idx, lastStart);
        else start = Math.Min(Start, lastStart);
        Start = start;
        _keys = keys;
        // 记住本页第一条：新事件到达后仍贴着它
        _pendingKey = start < keys.Count ? keys[start] : null;
        return rows.Skip(start).Take(PageSize).ToList();
    }

    /// <summary>改每页条数：仍以当前页的第一条开头。</summary>
    public void Resize(int pageSize)
    {
        if (pageSize == PageSize) return;
        PageSize = Math.Max(1, pageSize);
    }

    public void First()
    {
        Newest = true;
        Start = 0;
        _pendingKey = null;
    }

    public void Next() => GoToPage(PageNo + 1);
    public void Prev() => GoToPage(PageNo - 1);
    public void Last() => GoToPage(PageCount);

    /// <summary>跳到指定页（1 起）。返回 false = 还没有数据可翻。</summary>
    public bool GoToPage(int pageNo)
    {
        if (pageNo < 1) return false;
        if (pageNo == 1) { First(); return true; }
        if (_keys is null) return false;
        var start = (pageNo - 1) * PageSize;
        if (start >= _keys.Count) return false;
        Newest = false;
        Start = start;
        _pendingKey = _keys[start];
        return true;
    }

    /// <summary>筛选条件变了：回到第一页。</summary>
    public void Reset() => First();
}

/// <summary>任务详情面板的补充说明：按后台服务在状态里给出的原文，解释它意味着什么、该怎么做。</summary>
public static class JobNotes
{
    /// <summary>
    /// 文件任务的状态里会带「来历不明的条目」（目标端有、源端没有、不是本任务同步来的）。它们默认不会被删除，
    /// 只有「完全重新同步」才会清除——用户在点完全重新同步之前必须看到这句话。
    /// </summary>
    public static int? UnknownCount(string? statusText) =>
        Regex.Match(statusText ?? "", @"有\s*(\d+)\s*个来历不明").Groups[1].Value is { Length: > 0 } n && int.TryParse(n, out var count)
            ? count : null;

    public static bool MentionsConflictFolder(string? statusText) =>
        (statusText ?? "").IndexOf(FileSyncConsts.ConflictFolderName, StringComparison.Ordinal) >= 0;

    /// <summary>
    /// 后台服务给出的状态文字在界面上的显示口径：服务端的个别旧说法（完全镜像 / 选择数据源）按规格第 9 节换成统一的词，
    /// 其余原文照录（「与主端一致」「落后 N 项」「切换排空」「等待全量重新同步」等都要如实显示）。原文放在悬停提示里。
    /// </summary>
    public static string DisplayStatus(string? statusText)
    {
        if (string.IsNullOrEmpty(statusText)) return "";
        var text = statusText;
        foreach (var (legacy, current) in LegacyTerms)
            text = text.Replace(legacy, current);
        return text;
    }

#region 旧说法映射（不是界面文字：服务端的个别旧说法在这里换成规格第 9 节的词）
    private static readonly (string Legacy, string Current)[] LegacyTerms =
    {
        ("完全镜像", "完全重新同步"), ("选择数据源", "以本机数据为准"), ("数据源选择", "以本机数据为准"),
    };
#endregion

    /// <summary>详情面板里「状态说明」下面要补的几句；没有可补的返回空。</summary>
    public static IReadOnlyList<string> NotesFor(SyncJobDefinition job, string? statusText)
    {
        var notes = new List<string>();
        if (job.Kind != SyncKind.Files || string.IsNullOrEmpty(statusText)) return notes;
        var text = statusText!;
        if (UnknownCount(text) is { } count)
            notes.Add($"对端上有 {count} 个来历不明的文件：它们在对端、不在本机，也不是这个任务同步过去的。默认不会被删除；只有「完全重新同步」才会清除它们。");
        else if (text.IndexOf("来历不明", StringComparison.Ordinal) >= 0)
            notes.Add("对端上有来历不明的文件：它们在对端、不在本机，也不是这个任务同步过去的。默认不会被删除；只有「完全重新同步」才会清除它们。");
        if (MentionsConflictFolder(text))
            notes.Add($"两端都改过的文件没有丢：被覆盖的那一版放在目标目录下的冲突文件夹「{FileSyncConsts.ConflictFolderName}」里，确认后可以手工取回。这个文件夹不参与同步。");
        if (text.IndexOf("低峰窗口", StringComparison.Ordinal) >= 0)
            notes.Add("初始全量同步在等待设定的时间段，到点自动开始；这段时间里新产生的变化照常同步。");
        return notes;
    }

    /// <summary>
    /// 完全重新同步的危险确认：按任务类型写明会覆盖对端哪些数据；文件任务另写明会清除来历不明的文件
    /// （它们平时只保留并告警，只有这一次会被清除——操作者点之前必须看到）。
    /// </summary>
    public static DangerConfirm ResyncConfirm(SyncJobDefinition job, string name)
    {
        var consequences = new List<string> { ResyncTargetText(job), "另一台服务器上多出来的或更新的数据会丢失" };
        if (job.Kind == SyncKind.Files)
            consequences.Add("对端上来历不明的文件（对端有、本机没有，也不是这个任务同步过去的）也会被清除。两端都改过的文件，被覆盖的那一版留在冲突文件夹里");
        consequences.Add("数据量大时需要较长时间，期间以本机数据为准");
        return new DangerConfirm("完全重新同步", $"用「{name}」在本机的数据覆盖另一台服务器，确定继续吗？", "重新同步", "仍要重新同步")
        {
            Consequences = consequences,
            Irreversible = "被覆盖的数据无法恢复。",
        };
    }

    /// <summary>完全重新同步会覆盖对端哪些数据（危险确认的「会发生什么」第一条）。</summary>
    public static string ResyncTargetText(SyncJobDefinition job)
    {
        var s = job.Settings;
        string Get(string key) => s.TryGetValue(key, out var v) && v is not null ? v
            : s.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        return job.Kind switch
        {
            SyncKind.Files => $"另一台服务器上「{Get("sourceDir")}」目录里的文件会被本机这个目录的内容全部替换",
            SyncKind.MySql => $"另一台服务器上 MySQL（{Get("Host")}:{Get("Port")}）的数据会被本机数据库全量覆盖",
            SyncKind.PostgreSql => $"另一台服务器上 PostgreSQL（{Get("host")}:{Get("port")}）的数据会被本机数据库全量覆盖",
            SyncKind.SqlServer => $"另一台服务器上 SQL Server 的数据库「{Get("Database")}」会被本机数据库全量覆盖",
            _ => $"另一台服务器上「{ClusterStatusMapper.JobName(job)}」的数据会被本机数据全部替换",
        };
    }
}

/// <summary>界面上会出现的文件同步固定目录名（与引擎同名；界面不引用同步模块）。</summary>
public static class FileSyncConsts
{
    public const string ConflictFolderName = "_HotHA_冲突文件";
}
