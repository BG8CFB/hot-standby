using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Text.Json;

namespace Ha.Core.Support;

/// <summary>告警配置（SMTP 可选；默认只写 Windows 事件日志）。</summary>
public sealed class NotifyConfig
{
    /// <summary>SMTP 主机；空=不发邮件。</summary>
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 25;
    public bool Ssl { get; set; }
    public string? From { get; set; }
    public List<string> To { get; set; } = new();
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>同一事件类别的邮件节流窗口（秒），默认 300。</summary>
    public int ThrottleSec { get; set; } = 300;

    // To 可能来自手写的 notify.json（"To": null）：这里必须容忍，否则每个 ERROR 日志调用点都会被 NRE 反噬
    public bool SmtpEnabled => !string.IsNullOrWhiteSpace(SmtpHost) && (To?.Count ?? 0) > 0 && !string.IsNullOrWhiteSpace(From);
}

/// <summary>
/// 告警器（M4）：订阅 RingEventLog.OnAppended，按级别+关键词路由到两个通道——
///   ① Windows 事件日志（source=HotHA；不存在时自动创建需管理员，失败降级仅文件日志）
///   ② SMTP 邮件（可选，按「级别 + 事件类别」节流——同类的告警风暴只发第一封；不同类别各自独立，
///      故障切换序列里紧挨着的「VIP 绑定失败」「同步任务失败」都能送达值班人）
/// 关键词白名单：故障切换/失败/Error/不可用/脑裂/超时/滞后/双主（只告关键事件，不告心跳 INFO）。
/// 邮件发送失败经 RingEventLog 落 WARN（限频）——SMTP 配错时通道整体失效，不能不留任何痕迹。
/// </summary>
public sealed class Alerter : IDisposable
{
    private const string Source = "HotHA";
    private readonly NotifyConfig _cfg;
    private readonly RingEventLog _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _lastMailUtcBySubject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _lastMailFailUtcBySubject = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mailInFlight = new(StringComparer.Ordinal);
    private DateTime _lastMailFailureLogUtc = DateTime.MinValue;
    private bool _sourceReady;

    // 「滞后」入白名单是审计缺陷 C16 修复的一部分：Provider 的「同步滞后 Ns 超阈值」WARN
    // 不含既有关键词（「超阈值」≠「超时」），若不加则该 WARN 即便进了事件日志也会被级别门拦下、
    // 服务态仍无告警——滞后超阈值恰是 HA 软件最需要人介入的信号之一。
    private static readonly string[] AlertKeywords =
        { "故障切换", "失败", "error", "不可用", "脑裂", "双主", "超时", "滞后", "接管", "降级", "异常" };

    /// <summary>发送失败留痕的最小间隔：SMTP 配错时每封告警都会失败，逐封留痕等于换一种方式刷屏。</summary>
    internal static readonly TimeSpan MailFailureLogInterval = TimeSpan.FromSeconds(60);

    /// <summary>同一类别发送失败后、下一次尝试之间的最小间隔：失败不计入正常节流窗（否则这一类告警在整个窗口内
    /// 都发不出去），但也不能来一条事件就立刻重试一遍——SMTP 不可用时那样只会把事件风暴变成发送风暴。
    /// internal 可写仅供测试收紧（生产恒为 60 秒）。</summary>
    internal static TimeSpan MailFailureRetryInterval = TimeSpan.FromSeconds(60);

    /// <summary>邮件是否正在发送（供测试注入替身：测试里把发送替换成可控的委托）。</summary>
    internal Func<string, string, bool>? MailSenderOverride { get; set; }

    /// <summary>事件类别表：按序匹配，首个命中的词决定类别。专门词在前（事件钩子、磁盘、受控服务…），
    /// 泛化词在后（心跳、传输、配置）；都不命中归「其他」。类别决定节流键与邮件主题。</summary>
    private static readonly (string Category, string[] Words)[] Categories =
    {
        ("事件钩子", new[] { "事件钩子" }),
        ("告警邮件", new[] { "告警邮件" }),
        ("防火墙", new[] { "防火墙" }),
        ("磁盘", new[] { "磁盘", "盘空间", "空间水位" }),
        ("受控服务", new[] { "受控服务", "巡检", "拉起" }),
        ("回切", new[] { "回切", "倒换" }),
        ("双主", new[] { "双主", "脑裂" }),
        ("隔离", new[] { "隔离", "见证", "仲裁" }),
        ("同步", new[] { "同步", "复制", "滞后", "种子", "追平", "日志传送", "还原" }),
        ("VIP", new[] { "VIP", "虚拟 IP", "虚拟IP", "免费ARP", "网卡" }),
        ("接管", new[] { "接管", "升主", "漂移" }),
        ("降级", new[] { "降级", "让位" }),
        ("心跳", new[] { "心跳" }),
        ("传输", new[] { "传输", "连接", "HTTP", "管道" }),
        ("配置", new[] { "配置" }),
    };

    public Alerter(NotifyConfig cfg, RingEventLog log)
    {
        _cfg = cfg;
        cfg.To ??= new(); // notify.json 写成 "To": null 时补成空列表：邮件通道判定为未启用，而不是抛
        _log = log;
        EnsureEventSource();
        _log.OnAppended += OnEvent;
    }

    private void EnsureEventSource()
    {
        try
        {
            if (!EventLog.SourceExists(Source))
                EventLog.CreateEventSource(Source, "Application");
            _sourceReady = true;
        }
        catch
        {
            // 无管理员权限建不了源：降级为仅文件日志（防火墙/服务场景安装期已建）
            _sourceReady = false;
        }
    }

    private void OnEvent(DateTime time, string level, string message)
    {
        // 级别门收敛到 ShouldAlert（C16 修复配套抽出：供单测锁定关键词白名单行为，判定逻辑不变）
        if (!ShouldAlert(level, message)) return;
        var isError = level.Equals("ERROR", StringComparison.OrdinalIgnoreCase);
        var isWarn = level.Equals("WARN", StringComparison.OrdinalIgnoreCase);
        var keywordHit = KeywordHit(message);

        // ① 事件日志
        if (_sourceReady)
        {
            try
            {
                using var el = new EventLog("Application") { Source = Source };
                var type = isError ? EventLogEntryType.Error
                          : isWarn ? EventLogEntryType.Warning
                          : EventLogEntryType.Information;
                el.WriteEntry($"[{level}] {message}", type);
            }
            catch { /* 事件日志满等场景不反噬 */ }
        }

        // ② SMTP（按「级别 + 事件类别」节流）。告警器自己发出的留痕不再触发邮件（防递归）。
        // 节流时间以「发送成功」为准：失败的类别不记成功时间，窗口内再来同类事件仍会重试
        // （间隔由 MailFailureRetryInterval 兜底）；同一类别同一时刻只发一封
        if (!_cfg.SmtpEnabled || !(isError || (isWarn && keywordHit)) || SelfLogScope.IsActive) return;
        var subject = $"[HotHA] {(isError ? "告警" : "警告")}[{Categorize(message)}]";
        var body = $"{time:yyyy-MM-dd HH:mm:ss} [{level}] {message}";
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_mailInFlight.Contains(subject)) return;
            if (_lastMailUtcBySubject.TryGetValue(subject, out var last)
                && now - last < TimeSpan.FromSeconds(_cfg.ThrottleSec))
                return;
            if (_lastMailFailUtcBySubject.TryGetValue(subject, out var failed)
                && now - failed < MailFailureRetryInterval)
                return;
            _mailInFlight.Add(subject);
        }
        _ = Task.Run(() =>
        {
            var ok = SendMail(subject, body);
            lock (_lock)
            {
                _mailInFlight.Remove(subject);
                if (ok) _lastMailUtcBySubject[subject] = DateTime.UtcNow;
                else _lastMailFailUtcBySubject[subject] = DateTime.UtcNow;
            }
        });
    }

    /// <summary>
    /// 级别门：ERROR 全收；WARN/INFO 需命中关键词白名单（只告关键事件，不告心跳 INFO）。
    /// 独立成 internal 静态方法是为了可测——「滞后告警是否放行」是 C16 修复的回归点，
    /// 通道（事件日志/SMTP）都是外部副作用，单测只锁这道纯判定门。
    /// </summary>
    internal static bool ShouldAlert(string level, string message)
    {
        if (level.Equals("ERROR", StringComparison.OrdinalIgnoreCase)) return true;
        var isWarnOrInfo = level.Equals("WARN", StringComparison.OrdinalIgnoreCase)
                           || level.Equals("INFO", StringComparison.OrdinalIgnoreCase);
        return isWarnOrInfo && KeywordHit(message);
    }

    /// <summary>事件类别（节流键的一部分）：按 Categories 顺序取首个命中的词，都不命中归「其他」。</summary>
    internal static string Categorize(string message)
    {
        foreach (var (category, words) in Categories)
        {
            if (words.Any(word => message.Contains(word, StringComparison.OrdinalIgnoreCase)))
                return category;
        }
        return "其他";
    }

    private static bool KeywordHit(string message) =>
        AlertKeywords.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>发送一封告警邮件。返回是否发送成功；失败只留痕（限频），不抛。</summary>
    private bool SendMail(string subject, string body)
    {
        try
        {
            if (MailSenderOverride is not null) return MailSenderOverride(subject, body);
            using var client = new SmtpClient(_cfg.SmtpHost, _cfg.SmtpPort) { EnableSsl = _cfg.Ssl };
            if (!string.IsNullOrEmpty(_cfg.Username))
                client.Credentials = new NetworkCredential(_cfg.Username, _cfg.Password);
            using var msg = new MailMessage(_cfg.From!, _cfg.To[0])
            {
                Subject = subject,
                Body = body,
                IsBodyHtml = false
            };
            for (var i = 1; i < _cfg.To.Count; i++) msg.To.Add(_cfg.To[i]);
            client.Send(msg);
            return true;
        }
        catch (Exception ex)
        {
            LogMailFailure(ex);
            return false;
        }
    }

    /// <summary>发送失败落日志（限频）。经 RingEventLog 发出，随服务的双写落盘并进入 GUI/CLI 的事件流；
    /// SelfLogScope 保证这条留痕不会再触发一次发送。</summary>
    private void LogMailFailure(Exception ex)
    {
        try
        {
            lock (_lock)
            {
                if (DateTime.UtcNow - _lastMailFailureLogUtc < MailFailureLogInterval) return;
                _lastMailFailureLogUtc = DateTime.UtcNow;
            }
            using var scope = SelfLogScope.Enter();
            _log.Warn($"告警邮件发送失败（{(string.IsNullOrWhiteSpace(_cfg.SmtpHost) ? "未配置 SMTP" : $"{_cfg.SmtpHost}:{_cfg.SmtpPort}")}，"
                      + $"每 {MailFailureLogInterval.TotalSeconds:0}s 至多留痕一次）: {ex.Message}");
        }
        catch
        {
            // 留痕本身失败（日志订阅者异常等已由 RingEventLog 隔离）无处可去
        }
    }

    /// <summary>告警器自身发日志期间的线程标记：这段时间经 RingEventLog 产生的事件不再触发邮件。</summary>
    private readonly struct SelfLogScope : IDisposable
    {
        [ThreadStatic] private static int s_depth;

        internal static bool IsActive => s_depth > 0;

        internal static SelfLogScope Enter()
        {
            s_depth++;
            return default;
        }

        public void Dispose() => s_depth--;
    }

    public void Dispose() => _log.OnAppended -= OnEvent;
}
