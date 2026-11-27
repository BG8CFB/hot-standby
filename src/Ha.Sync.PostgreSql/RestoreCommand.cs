using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 备侧恢复命令文件（hotha-restore.json）模型：主侧 InitialSync 写入种子目录根，随种子一起推到对端；
/// 备侧 StartAsync 检测到即执行数据目录恢复。字段 camelCase（与 Settings 键风格一致）。
/// 注：曾经的 PrimaryConnInfo 字段已删除（审计：死字段）——备侧 primary_conninfo 一律由
/// WriteStandbyConfigAsync 按本机 Settings/PeerAddress 现算（pg_basebackup -R 写入的主侧地址备机不可达），
/// 主侧预写模板从未被读过，删掉简化真实路径。
/// </summary>
public sealed record RestoreCommand
{
    /// <summary>本任务 ID（多任务并存时备侧按 jobId 匹配自己的命令文件）。</summary>
    public string JobId { get; init; } = "";

    /// <summary>目标 data 目录绝对路径（备机本地路径；两机盘符约定一致时直接可用）。</summary>
    public string DataDir { get; init; } = "";

    /// <summary>主库大版本（决定 standby.signal / recovery.conf 分支）。</summary>
    public int MajorVersion { get; init; }

    /// <summary>主侧写死的 Windows 服务名（可空=备侧自行探测）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceName { get; init; }

    /// <summary>强制恢复：人工「完全镜像」要求覆盖对端——即使对端此刻是健康流备也要推倒重灌
    /// （缺省 false：旧版主侧推送的命令文件没有该字段，备侧按「对端健康则忽略」处理）。</summary>
    public bool Force { get; init; }

    /// <summary>生成时间（UTC ISO-8601，排查用）。</summary>
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public string Serialize() => JsonSerializer.Serialize(this, Options);

    public static RestoreCommand? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<RestoreCommand>(json); }
        catch (JsonException) { return null; }
    }
}
