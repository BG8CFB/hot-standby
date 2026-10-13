using System.Text.Json.Serialization;

namespace Ha.Core.Models;

/// <summary>同步任务类型，决定加载哪个 Provider 模块。</summary>
public enum SyncKind
{
    /// <summary>MySQL 主从/半同步复制托管。</summary>
    MySql = 0,
    /// <summary>SQL Server 镜像/可用性组式数据同步。</summary>
    SqlServer = 1,
    /// <summary>文件/目录实时同步。</summary>
    Files = 2,
    /// <summary>PostgreSQL 流复制托管（10~17）。</summary>
    PostgreSql = 3
}

/// <summary>一条同步任务定义。对应"一个数据集"，如一个库、一个目录。</summary>
public sealed class SyncJobDefinition
{
    /// <summary>任务 ID（集群内唯一，两节点一致）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public SyncKind Kind { get; set; } = SyncKind.Files;

    /// <summary>展示名（中文界面用）。</summary>
    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Provider 专属参数（连接串/路径/端口等），结构由各 Provider 定义。</summary>
    public Dictionary<string, string> Settings { get; set; } = new();

    /// <summary>故障接管时是否必须等本任务追平才允许漂移 VIP（默认 false：可用性优先）。</summary>
    public bool WaitForCatchUpOnFailover { get; set; } = false;
}

/// <summary>同步任务运行状态快照。</summary>
public sealed class SyncJobStatus
{
    public string JobId { get; set; } = "";

    /// <summary>Idle / Syncing / CaughtUp / Error / Paused。</summary>
    public string State { get; set; } = "Idle";

    /// <summary>当前延迟描述（如 "落后 120 个事务" / "落后 3 个文件"）。</summary>
    public string Lag { get; set; } = "";

    /// <summary>最后错误信息（无错为空）。</summary>
    public string? LastError { get; set; }

    public DateTime? LastSyncUtc { get; set; }

    /// <summary>首全量同步是否完成。</summary>
    public bool InitialSyncDone { get; set; }

    /// <summary>同步延迟（秒，结构化数值；null=不适用或未知——Files 任务无时间维度延迟）。
    /// 供 Dashboard 徽章与自动回切门控（Lag≤5s 判据）消费。</summary>
    public int? LagSeconds { get; set; }

    /// <summary>队列积压深度（Files=待同步文件数；SQLServer=未还原日志数；MySQL/PG=null 由 LagSeconds 表达）。</summary>
    public int? QueueDepth { get; set; }
}

/// <summary>Provider 能力/引擎识别结果：声明支持哪些大版本。</summary>
public sealed record EngineDescriptor(
    string ProviderId,
    string DisplayName,
    IReadOnlyList<string> SupportedVersions,
    string Notes);
