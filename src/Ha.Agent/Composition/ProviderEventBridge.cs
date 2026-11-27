using Ha.Core.Support;
using FilesEventSink = Ha.Sync.Files.FileEventSink;
using SqlServerEventSink = Ha.Sync.SqlServer.EventSink;
using PostgreSqlEventSink = Ha.Sync.PostgreSql.EventSink;
using MySqlEventSink = Ha.Sync.MySql.EventSink;

namespace Ha.Agent.Composition;

/// <summary>
/// Provider 静态事件桥（审计缺陷 C16 修复）。
/// 为什么存在：Ha.Sync.* 的 EventSink 是 Provider 侧唯一的告警事件出口（静态事件 + Console 双写），
/// 但 RingEventLog 实例由 Agent 组合根持有，Provider 程序集拿不到实例也不允许反向依赖 Agent——
/// 不接线时这些事件只进 Console，Windows 服务形态没有控制台，滞后超阈值/持续错误/降级尾日志失败
/// 等告警全部静默丢失。本桥在 Agent 侧把各 Provider 的静态事件转发进 RingEventLog，从此：
///   ① Alerter 订阅 RingEventLog.OnAppended，事件进入告警链（Windows 事件日志 + SMTP）；
///   ② Agent 对 RingEventLog 双写落盘（%ProgramData%\HotHA\logs），服务态可事后追查；
///   ③ GUI 环形事件日志可见。
/// Console 输出保留（控制台直跑形态仍可见），桥接是加法不是替换。
/// 线程模型：EventSink 在 Provider 监视线程内同步触发，本桥只做转发不做 IO；
/// 源头已限频（滞后/持续错误 5 分钟一次），Alerter 侧另有 SMTP 节流，无需重复节流。
/// </summary>
internal static class ProviderEventBridge
{
    // 持有订阅 lambda 的引用：Attach 幂等（先解绑再挂接），防同一进程内服务热重启（Stop→Start）重复转发
    private static Action<string, string>? _sqlServer;
    private static Action<string, string>? _postgreSql;
    private static Action<string, string>? _mySql;
    private static Action<string, string>? _files;

    /// <summary>把各 Provider 的静态事件接到宿主事件日志。可在 Alerter 创建后调用；重复调用安全。</summary>
    public static void Attach(RingEventLog log)
    {
        Detach();
        _sqlServer = (level, message) => Forward(log, "sqlserver", level, message);
        SqlServerEventSink.OnEvent += _sqlServer;
        _postgreSql = (level, message) => Forward(log, "postgresql", level, message);
        PostgreSqlEventSink.OnEvent += _postgreSql;
        _mySql = (level, message) => Forward(log, "mysql", level, message);
        MySqlEventSink.OnEvent += _mySql;
        // 文件任务的滞后 / 冲突隔离 / 来历不明文件等事件：不接线时只进 Console，界面上看不到
        _files = (level, message) => Forward(log, "files", level, message);
        FilesEventSink.OnEvent += _files;
    }

    /// <summary>解绑全部 Provider 事件（服务停止时调用；进程退出场景可省略）。</summary>
    public static void Detach()
    {
        if (_sqlServer is not null) { SqlServerEventSink.OnEvent -= _sqlServer; _sqlServer = null; }
        if (_postgreSql is not null) { PostgreSqlEventSink.OnEvent -= _postgreSql; _postgreSql = null; }
        if (_mySql is not null) { MySqlEventSink.OnEvent -= _mySql; _mySql = null; }
        if (_files is not null) { FilesEventSink.OnEvent -= _files; _files = null; }
    }

    /// <summary>
    /// 级别映射转发：EventSink 契约 level ∈ WARN/ERROR，与 RingEventLog 级别对齐。
    /// 消息加 [provider] 标签：环形日志/落盘文件里区分事件来自哪个同步模块（消息本体不含模块名）。
    /// 未知级别按 ERROR 处理——告警出口的失败安全方向是宁可多告不可静默吞掉。
    /// </summary>
    private static void Forward(RingEventLog log, string providerTag, string level, string message)
    {
        try
        {
            if (level.Equals("WARN", StringComparison.OrdinalIgnoreCase))
                log.Warn($"[{providerTag}] {message}");
            else if (level.Equals("INFO", StringComparison.OrdinalIgnoreCase))
                log.Info($"[{providerTag}] {message}");
            else
                log.Error($"[{providerTag}] {message}");
        }
        catch (Exception ex)
        {
            // 事件在 Provider 线程内同步触发，桥接故障不得反噬同步循环（与引擎侧防御策略一致）
            try { Console.Error.WriteLine($"[HotHA][{providerTag}] 事件转发失败: {ex.Message}"); } catch { /* 尽力而为 */ }
        }
    }
}
