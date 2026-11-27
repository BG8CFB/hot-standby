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

    /// <summary>
    /// 对端机器名或 IP；留空时取 SyncRuntime.PeerAddress 兜底。对端实例名/端口与本机不同时，可写成完整数据源
    /// （"主机\实例名" 或 "主机,端口"），此时原样作为对端数据源，不再按本机 Instance 换算。
    /// </summary>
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

    /// <summary>
    /// SQL 认证的登录名，默认 "sa"。两节点必须使用同一个登录名与同一口令（任务 Settings 两节点共享），
    /// 且该登录名在两端都具备 sysadmin 级权限（日志传送需要 BACKUP / RESTORE / 服务器级登录名 / ALTER DATABASE）。
    /// 留空即 "sa"。
    /// </summary>
    public const string SqlUser = "SqlUser";

    /// <summary>
    /// 到 SQL Server 的连接加密：Optional（默认，保持既有部署不变——只加密登录包、不认证服务器）/
    /// Mandatory（全部流量加密）/ Strict（TDS 8.0，仅 SQL Server 2022 起支持）。详见 ConnString 类注释。
    /// </summary>
    public const string Encrypt = "Encrypt";

    /// <summary>
    /// "false" = 校验服务器证书（证书链受信任、在有效期内、主机名匹配）。仅在 Encrypt=Mandatory 下有意义；
    /// 默认 "true"（信任自签证书，不认证服务器）。设为 false 前两端实例必须装好证书，否则连不上。
    /// </summary>
    public const string TrustServerCertificate = "TrustServerCertificate";

    /// <summary>
    /// 接管时应用积压日志的时间预算（秒），默认 600；0 = 不限时（数据优先，接管耗时随积压增长）。
    /// 预算耗尽仍有未应用的日志时直接恢复可写并告警：未应用的文件保留在备份目录供人工核对，
    /// 接管后的库缺少这部分数据。
    /// </summary>
    public const string PromoteBudgetSec = "PromoteBudgetSec";

    /// <summary>
    /// 登录名变更同步的检查间隔（秒），默认 60：每轮只查主库一次登录名集合指纹，变化才向对端重放。
    /// 即登录名的新建/改密/禁用最迟此时延内到达对端。
    /// </summary>
    public const string LoginSyncIntervalSec = "LoginSyncIntervalSec";

    /// <summary>备份目录所在卷的可用空间告警阈值（百分比），默认 15：低于即发 WARN。</summary>
    public const string SpaceWarnPercent = "SpaceWarnPercent";

    /// <summary>备份目录所在卷的可用空间严重告警阈值（百分比），默认 5：低于即发 ERROR（再往下 BACKUP LOG 会失败、主库日志无法截断）。</summary>
    public const string SpaceCriticalPercent = "SpaceCriticalPercent";

    /// <summary>
    /// 对端副本确认失效（日志链断裂/库不在还原态）后的最短重种子间隔（秒），默认 600。
    /// 若每次重种子后很快再断（典型是本库同时存在其它日志备份），按此间隔节流重种子而不是每分钟全量重灌一次。
    /// </summary>
    public const string MinReseedIntervalSec = "MinReseedIntervalSec";
}
