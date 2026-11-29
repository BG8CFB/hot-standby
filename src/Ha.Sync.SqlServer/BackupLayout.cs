using System.Text;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 备份目录布局的纯函数（不含 I/O 的部分）。
/// 布局：每个 SQL Server 任务独占 BackupDir 下的一个子目录（任务目录），日志链、种子分片、应用游标、
/// 生产记录、对端状态等全部落在任务目录内——多个任务共用同一个 BackupDir（GUI 默认值即如此）时互不可见。
/// 任务目录名 = 数据库名 + 任务 Id：两者在集群内唯一且两节点一致，因此两端解析出同一个路径
/// （对端按同一路径接收推送，备节点按同一路径重放）。
/// 升级兼容：旧版本把文件直接放在 BackupDir 根下（平铺）。新版本首次使用任务时把能确认归属的平铺文件
/// 移入任务目录，文件名不变、应用游标随之迁移，两节点各自执行同一条规则，日志链不需要重新种子。
/// 归属判定见 <see cref="DecideLegacyOwnership"/>。
/// </summary>
public static class BackupLayout
{
    /// <summary>备侧应用游标标记（内容 = 最后应用的 .trn 文件名）。沿用旧版文件名，归入任务目录后内容不变。</summary>
    public const string AppliedMarkerFileName = "_hotah_last_applied.txt";

    /// <summary>主侧生产记录：每成功一次 BACKUP LOG 追加一行「文件名 制表符 字节数」。只有记录在案的文件才会被推送。</summary>
    public const string ProducedJournalFileName = "_hotah_produced.txt";

    /// <summary>推送水位（主侧推送到对端）：内容 = 已全部送达对端的最后一个 .trn 文件名。备侧只应用水位以下的文件。</summary>
    public const string PushedWatermarkFileName = "_hotah_pushed.txt";

    /// <summary>备侧写给主侧看的状态文件（应用游标、健康状态、原因），主侧据此探测「对端副本是否健康」。</summary>
    public const string PeerStateFileName = "_hotah_peer_state.txt";

    /// <summary>主侧重新种子期间推到对端的标志文件：备侧见到它就暂停重放（避免与种子还原并发）。</summary>
    public const string ReseedingFlagFileName = "_hotah_reseeding.flag";

    /// <summary>排空钩子取完尾日志后落盘的标记（内容 = 尾日志文件名）：解除冻结时据此把本机尾日志应用回去。</summary>
    public const string FrozenMarkerFileName = "_hotha_frozen.txt";

    /// <summary>无法应用的日志备份文件移入的子目录（隔离，不自动删除）。</summary>
    public const string QuarantineDirName = "quarantine";

    /// <summary>本机库进入备角色时取的本地尾日志存放的子目录（供人工抢救未同步写入，不进日志链）。</summary>
    public const string LocalTailDirName = "local-tail";

    /// <summary>AutoFix 恢复模式时的单文件全量基准（旧版遗留名，归入任务目录后仍按此名识别与清理）。</summary>
    public const string BaselineBackupFileName = "seed.bak";

    /// <summary>旧版平铺在 BackupDir 根下的本模块文件名（归入任务目录时按此识别）。</summary>
    public static bool IsLegacyArtifact(string? fileName)
    {
        if (fileName is null) return false;
        var name = Path.GetFileName(fileName);
        return LogBackupFile.IsLogBackup(name) || IsSeedArtifact(name)
               || name.Equals(AppliedMarkerFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>种子类文件：单文件基准、分片、分片清单。</summary>
    public static bool IsSeedArtifact(string? fileName)
    {
        if (fileName is null) return false;
        var name = Path.GetFileName(fileName);
        return name.Equals(BaselineBackupFileName, StringComparison.OrdinalIgnoreCase)
               || name.Equals(SeedBackup.ManifestFileName, StringComparison.OrdinalIgnoreCase)
               || SeedBackup.IsSeedStripe(name);
    }

    /// <summary>任务目录名：数据库名-任务Id。只保留字母/数字/下划线/连字符/点（含中文），其余替换为下划线。</summary>
    public static string Slug(string database, string jobId)
    {
        var db = Sanitize(database);
        var id = Sanitize(jobId);
        if (db.Length == 0) db = "db";
        if (id.Length == 0) id = "task";
        if (id.Length > 40) id = id[..40];
        return db + "-" + id;
    }

    /// <summary>任务目录 = BackupDir\数据库名-任务Id。</summary>
    public static string TaskDir(string backupDir, string database, string jobId) =>
        Path.Combine(backupDir, Slug(database, jobId));

    /// <summary>
    /// 平铺文件的归属判定（纯函数，输入由调用方从磁盘与配置读出）。
    /// 有清单且记录的是本任务的数据库：该目录没有别的任务共用时才认领——共用目录下清单只能证明分片是谁的，
    /// 证明不了同处的 .trn 与唯一的旧版应用游标是谁的（认领会把别的任务的游标一并搬走，两个任务都得以陈旧副本重新种子）。
    /// </summary>
    public static LegacyOwnership DecideLegacyOwnership(string? manifestText, string database, int siblingTaskCount)
    {
        var manifestDb = SeedBackup.ManifestDatabase(manifestText);
        if (manifestDb.Length > 0)
        {
            if (!string.Equals(manifestDb, database, StringComparison.OrdinalIgnoreCase))
                return LegacyOwnership.NotOurs;
            return siblingTaskCount == 0 ? LegacyOwnership.Claim : LegacyOwnership.Ambiguous;
        }
        return siblingTaskCount == 0 ? LegacyOwnership.Claim : LegacyOwnership.Ambiguous;
    }

    /// <summary>归入任务目录的归属结论。</summary>
    public enum LegacyOwnership
    {
        /// <summary>可确认归本任务：平铺文件移入任务目录。</summary>
        Claim,
        /// <summary>清单记录的是别的数据库：不动。</summary>
        NotOurs,
        /// <summary>多个任务共用该目录且无法逐个文件判定归属（无清单，或清单只证明了分片）：不动并告警。</summary>
        Ambiguous,
    }

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value!.Length);
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.') sb.Append(c);
            else sb.Append('_');
        }
        return sb.ToString().Trim('.', ' ');
    }
}
