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
    /// <summary>同主题邮件节流窗口（秒），默认 300。</summary>
    public int ThrottleSec { get; set; } = 300;

    public bool SmtpEnabled => !string.IsNullOrWhiteSpace(SmtpHost) && To.Count > 0 && !string.IsNullOrWhiteSpace(From);
}

/// <summary>
/// 告警器（M4）：订阅 RingEventLog.OnAppended，按级别+关键词路由到两个通道——
///   ① Windows 事件日志（source=HotHA；不存在时自动创建需管理员，失败降级仅文件日志）
///   ② SMTP 邮件（可选，同主体 5 分钟节流——告警风暴是 HA 软件大忌）
/// 关键词白名单：故障切换/失败/Error/不可用/脑裂/超时/滞后/双主（只告关键事件，不告心跳 INFO）。
/// </summary>
public sealed class Alerter : IDisposable
{
    private const string Source = "HotHA";
    private readonly NotifyConfig _cfg;
    private readonly RingEventLog _log;
    private readonly object _lock = new();
    private DateTime _lastMailUtc = DateTime.MinValue;
    private string? _lastMailSubject;
    private bool _sourceReady;

    // 「滞后」入白名单是审计缺陷 C16 修复的一部分：Provider 的「同步滞后 Ns 超阈值」WARN
    // 不含既有关键词（「超阈值」≠「超时」），若不加则该 WARN 即便进了事件日志也会被级别门拦下、
    // 服务态仍无告警——滞后超阈值恰是 HA 软件最需要人介入的信号之一。
    private static readonly string[] AlertKeywords =
        { "故障切换", "失败", "error", "不可用", "脑裂", "双主", "超时", "滞后", "接管", "降级", "异常" };

    public Alerter(NotifyConfig cfg, RingEventLog log)
    {
        _cfg = cfg;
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

        // ② SMTP（节流）
        if (_cfg.SmtpEnabled && (isError || (isWarn && keywordHit)))
        {
            lock (_lock)
            {
                var subject = $"[HotHA] {(isError ? "告警" : "警告")}";
                if (_lastMailSubject == subject && DateTime.UtcNow - _lastMailUtc < TimeSpan.FromSeconds(_cfg.ThrottleSec))
                    return;
                _lastMailUtc = DateTime.UtcNow;
                _lastMailSubject = subject;
            }
            _ = Task.Run(() => TrySendMail(subject: $"[HotHA] {(isError ? "告警" : "警告")}",
                body: $"{time:yyyy-MM-dd HH:mm:ss} [{level}] {message}"));
        }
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

    private static bool KeywordHit(string message) =>
        AlertKeywords.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase));

    private void TrySendMail(string subject, string body)
    {
        try
        {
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
        }
        catch
        {
            // 邮件失败仅文件日志可见（Alerter 自身不再订阅防递归）
        }
    }

    public void Dispose() => _log.OnAppended -= OnEvent;
}
