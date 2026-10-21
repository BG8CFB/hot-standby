namespace Ha.Sync.SqlServer;

/// <summary>
/// SQL Server 同步任务的 Settings 键约定（SyncJobDefinition.Settings）。
/// 两节点共享同一份集群配置，因此 BackupDir 等路径字符串在对端同样有效。
/// </summary>
public static class SettingsKeys
{
    /// <summary>要同步的数据库名。必填。仅允许字母/数字/下划线/中文/点（见 SqlText.IsValidIdentifier）。</summary>
    public const string Database = "Database";

    /// <summary>本机备份暂存目录（绝对路径，如 D:\HotHA\bak）。必填。主节点在此生成 .bak/.trn，备节点在此接收并按序重放。</summary>
    public const string BackupDir = "BackupDir";

    /// <summary>
    /// 连接本机 SQL 实例的 sa 密码（SQL 认证）。
    /// 留空且 IntegratedSecurity 未设为 "true" 时默认 Windows 集成认证——服务跑 LocalSystem 时最省事。
    /// 密码只进连接串，绝不写入日志/状态。
    /// </summary>
    public const string SaPassword = "SaPassword";

    /// <summary>"true" = 强制集成认证（即使配置了 SaPassword 也忽略）。</summary>
    public const string IntegratedSecurity = "IntegratedSecurity";

    /// <summary>本机实例名，默认 "."（默认实例）；命名实例写 ".\SQLEXPRESS"。</summary>
    public const string Instance = "Instance";

    /// <summary>对端机器名或 IP；留空时取 SyncRuntime.PeerAddress 兜底。</summary>
    public const string PeerHost = "PeerHost";

    /// <summary>备份文件保留小时数，默认 24。到期后主节点清本地已推送文件、备节点清已应用文件。</summary>
    public const string RetentionHours = "RetentionHours";

    /// <summary>日志备份间隔秒数，默认 5（即默认 RPO ≈ 5s + 传输/重放耗时）。</summary>
    public const string LogBackupIntervalSec = "LogBackupIntervalSec";

    /// <summary>
    /// "true" = ValidateSettings 发现恢复模式非 FULL 时自动执行
    /// ALTER DATABASE [db] SET RECOVERY FULL，并立刻做一次全量基准备份激活日志链
    /// （切到 FULL 后若无全量备份，BACKUP LOG 会因缺基准失败）。
    /// </summary>
    public const string AutoFixRecoveryModel = "AutoFixRecoveryModel";

    /// <summary>同步滞后告警阈值（秒），默认 300。主/备侧 LagSeconds 超过即写告警事件（限频 5 分钟），供 Alerter 告警链消费。</summary>
    public const string LagWarnSec = "LagWarnSec";

    /// <summary>
    /// 推送到对端的带宽上限（MB/s，十进制）。0=不限速（默认）。种子分片与日志 .trn 推送统一过令牌桶
    /// （任务书§5.1 资源限额；审计缺陷 C15）。限速导致滞后增大时界面如实显示滞后量并按 LagWarnSec 告警，
    /// 绝不为追赶进度自动突破限额。
    /// </summary>
    public const string MaxMBPerSec = "MaxMBPerSec";

    /// <summary>
    /// 初始全量种子的备份分片数（STRIPE，1~64），默认 1。分片=分批推送与暂停/恢复/断点续传的粒度边界；
    /// 大库建议 4~8（SQL Server 自动均衡各片大小）。
    /// </summary>
    public const string StripeCount = "StripeCount";

    /// <summary>
    /// 初始全量同步的低峰时间窗 "HH:mm-HH:mm"（本机本地时间，支持跨零点，如 22:00-06:00）；留空=不限时间。
    /// 窗口外不启动种子（引擎每 60s 重试，窗口开启后自动开始）；已开始的种子不因窗口结束而中止。
    /// 命名与文件同步模块的 InitialSyncWindow 对齐。
    /// </summary>
    public const string InitialSyncWindow = "InitialSyncWindow";

    /// <summary>
    /// "false"/"0" = 关闭服务器级登录名同步（默认开启）。开启时主侧把 SQL 认证登录名（SID+密码哈希）
    /// 与 Windows 登录/组脚本化重建到对端 master（审计缺陷 C17），接管后应用方可登录；
    /// 范围与限制见 LoginSync 类注释（msdb 作业/链接服务器不覆盖）。
    /// </summary>
    public const string SyncLogins = "SyncLogins";
}
