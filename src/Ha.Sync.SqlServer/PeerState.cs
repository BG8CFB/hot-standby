using System.Globalization;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 对端状态文件（BackupLayout.PeerStateFileName）的纯函数：备侧每轮循环把「应用到哪、链是否健康」写成
/// key=value 行；主侧经传输通道读取，据此判断对端副本是否健康、要不要重新种子。
/// 主侧重新种子成功后也会写一份 status=seeded 的状态：种子刚还原、首个日志还没到时，备侧沿用这一结论。
/// </summary>
public static class PeerState
{
    public const string Version = "v1";

    /// <summary>备侧副本健康状况。</summary>
    public enum Health
    {
        /// <summary>状态文件缺失或无法解析。</summary>
        Unknown,
        /// <summary>种子已还原，等待首个日志。</summary>
        Seeded,
        /// <summary>备侧因重新种子标志暂停应用（主侧的种子正在清旧链/还原）。主侧自己没有种子在途时，这个标志就是陈旧的。</summary>
        Reseeding,
        /// <summary>有已送达未应用的日志，正在追。</summary>
        CatchingUp,
        /// <summary>已送达的全部应用完。</summary>
        CaughtUp,
        /// <summary>日志链断裂（4305/4214）：必须重新种子。</summary>
        Broken,
        /// <summary>本机库处于 ONLINE（被人工恢复、或回归的旧主）：不是有效副本，必须重新种子。</summary>
        NotRestoring,
        /// <summary>本机不存在这个库。</summary>
        Absent,
    }

    public sealed record Snapshot(Health Health, string Applied, string Reason, DateTime? UpdatedUtc, int Pending);

    /// <summary>生成状态文件文本（单行值，换行统一为 \n）。</summary>
    public static string Format(Health health, string applied, int pending, string reason, DateTime utcNow) =>
        Version + "\n"
        + "status=" + KeywordOf(health) + "\n"
        + "applied=" + (applied ?? "") + "\n"
        + "pending=" + pending.ToString(CultureInfo.InvariantCulture) + "\n"
        + "reason=" + OneLine(reason) + "\n"
        + "updated_utc=" + utcNow.ToString("O", CultureInfo.InvariantCulture) + "\n";

    /// <summary>解析状态文件；结构不对返回 Unknown。</summary>
    public static Snapshot Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Snapshot(Health.Unknown, "", "", null, 0);
        string status = "", applied = "", reason = "", updated = "";
        var pending = 0;
        foreach (var rawLine in text!.Split('\n'))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            switch (key)
            {
                case "status": status = value; break;
                case "applied": applied = value; break;
                case "reason": reason = value; break;
                case "pending": int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out pending); break;
                case "updated_utc": updated = value; break;
            }
        }
        if (!TryParseKeyword(status, out var health)) return new Snapshot(Health.Unknown, "", "", null, 0);
        DateTime? utc = null;
        if (DateTime.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var u)) utc = u;
        return new Snapshot(health, LogBackupFile.IsLogBackup(applied) ? applied : "", reason, utc, pending);
    }

    /// <summary>主侧据此决定是否重新种子：种子未落地、链断、库不在还原态 → 对端没有可用副本。</summary>
    public static bool IsHealthy(Health health) =>
        health is Health.Seeded or Health.CatchingUp or Health.CaughtUp;

    private static string KeywordOf(Health health) => health switch
    {
        Health.Seeded => "seeded",
        Health.Reseeding => "reseeding",
        Health.CatchingUp => "catching_up",
        Health.CaughtUp => "caught_up",
        Health.Broken => "broken",
        Health.NotRestoring => "not_restoring",
        Health.Absent => "absent",
        _ => "unknown",
    };

    private static bool TryParseKeyword(string keyword, out Health health)
    {
        switch (keyword)
        {
            case "seeded": health = Health.Seeded; return true;
            case "reseeding": health = Health.Reseeding; return true;
            case "catching_up": health = Health.CatchingUp; return true;
            case "caught_up": health = Health.CaughtUp; return true;
            case "broken": health = Health.Broken; return true;
            case "not_restoring": health = Health.NotRestoring; return true;
            case "absent": health = Health.Absent; return true;
            default: health = Health.Unknown; return false;
        }
    }

    private static string OneLine(string? value) =>
        (value ?? "").Replace("\r", " ").Replace("\n", " ");
}
