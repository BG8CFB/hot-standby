using System.Globalization;
using Ha.Core.Models;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// Settings 键约定（camelCase，经 SettingsEx 大小写不敏感读取）。
/// host/port/user/password：本机实例连接；slotName：物理复制槽（两节点一致）；
/// binDir：pg_basebackup/pg_rewind/pg_ctl 所在目录（空则按实例大版本在 PATH 与 Program Files\PostgreSQL\&lt;大版本&gt;\bin 探测）。
/// peerHost/peerPort：对端实例（缺省 SyncRuntime.PeerAddress + 同 port）。dataDir：本机 data 目录（空则从服务 binpath 解析）。
/// replicationHost/replicationPort（可空）：备库 WAL 接收器与 pg_rewind 连主库用的地址（缺省同 peerHost/peerPort）——
///   容器 / 端口映射部署下「管理连接走的地址」（宿主机映射端口）与「数据库之间互连的地址」（容器名、内部端口）不同。
/// 可选项（均有缺省，不填即沿用缺省行为）：sslMode/sslRootCert（管理连接与流复制的 TLS 校验）、
/// maxSlotWalKeepSize（复制槽保留 WAL 上限）、seedTempDir（种子暂存目录）、baseBackupMaxRate（基础备份限速）、
/// baseBackupTimeoutSec（基础备份超时）、dataDirBackupKeep（data 目录旧备份保留份数）。
/// </summary>
public static class PgSettingKeys
{
    public const string Host = "host";
    public const string Port = "port";
    public const string User = "user";
    public const string Password = "password";
    public const string BinDir = "binDir";
    public const string SlotName = "slotName";
    public const string PeerHost = "peerHost";
    public const string PeerPort = "peerPort";
    public const string DataDir = "dataDir";
    public const string ReplicationHost = "replicationHost";
    public const string ReplicationPort = "replicationPort";

    /// <summary>同步滞后告警阈值（秒），默认 300。主/备侧 LagSeconds 超过即写告警事件（限频 5 分钟），供 Alerter 告警链消费。</summary>
    public const string LagWarnSec = "lagWarnSec";

    /// <summary>Npgsql SSL 模式（Prefer/Require/VerifyCA/VerifyFull）。空=Prefer；但填了 sslRootCert 而未填本项时为 VerifyFull。</summary>
    public const string SslMode = "sslMode";

    /// <summary>校验服务器证书用的 CA 证书文件（PEM，两节点本机路径）。空=不校验证书。</summary>
    public const string SslRootCert = "sslRootCert";

    /// <summary>复制槽保留 WAL 的上限：复制槽闲置（备机离线）时主库最多为它保留多少 WAL。
    /// 取值：空/auto=按数据目录所在卷容量的 20%（2GB~200GB）；"10240"/"10GB" 等带或不带单位；-1=不限制（沿用 PG 缺省的无限保留）。
    /// 13+ 写入 max_slot_wal_keep_size；10~12 无此参数，由本模块监视并删除超限的闲置槽。</summary>
    public const string MaxSlotWalKeepSize = "maxSlotWalKeepSize";

    /// <summary>主侧 pg_basebackup 输出的暂存目录。空=%TEMP%\hotha-pg-seed。</summary>
    public const string SeedTempDir = "seedTempDir";

    /// <summary>pg_basebackup --max-rate 的取值（如 100M、1G，单位字节/秒；pg_basebackup 的 k/M/G 为 1024 进制）。空=不限速。</summary>
    public const string BaseBackupMaxRate = "baseBackupMaxRate";

    /// <summary>单次 pg_basebackup 的超时秒数，缺省 14400（4 小时）。</summary>
    public const string BaseBackupTimeoutSec = "baseBackupTimeoutSec";

    /// <summary>种子恢复后 data 目录旧备份（data.hotha-bak-*）的保留份数，缺省 1；0=不自动清理。</summary>
    public const string DataDirBackupKeep = "dataDirBackupKeep";

    /// <summary>默认端口（PostgreSQL 官方默认）。</summary>
    public const int DefaultPort = 5432;

    /// <summary>缺省的单次基础备份超时（4 小时）。</summary>
    public const int DefaultBaseBackupTimeoutSec = 4 * 3600;

    public static string GetHost(SyncJobDefinition job) => job.Settings.Get(Host, "127.0.0.1");
    public static int GetPort(SyncJobDefinition job) => job.Settings.GetInt(Port, 5432);
    public static string GetUser(SyncJobDefinition job) => job.Settings.Get(User, "postgres");
    public static string GetPassword(SyncJobDefinition job) => job.Settings.Get(Password);
    public static string GetSlot(SyncJobDefinition job) => job.Settings.Get(SlotName, "hotha_slot");
    public static string? GetBinDir(SyncJobDefinition job) { var v = job.Settings.Get(BinDir); return v.Length == 0 ? null : v; }
    public static string? GetDataDir(SyncJobDefinition job) { var v = job.Settings.Get(DataDir); return v.Length == 0 ? null : v; }

    public static string GetPeerHost(SyncJobDefinition job)
    {
        var v = job.Settings.Get(PeerHost);
        return v.Length > 0 ? v : (Ha.Core.Contracts.SyncRuntime.PeerAddress ?? "127.0.0.1");
    }

    public static int GetPeerPort(SyncJobDefinition job)
        => job.Settings.GetInt(PeerPort, GetPort(job));

    public static string? GetReplicationHost(SyncJobDefinition job)
    {
        var v = job.Settings.Get(ReplicationHost).Trim();
        return v.Length == 0 ? null : v;
    }

    /// <summary>数据库之间互连的端口（0=未设置，沿用 peerPort）。</summary>
    public static int GetReplicationPort(SyncJobDefinition job) => job.Settings.GetInt(ReplicationPort, 0);

    /// <summary>滞后告警阈值秒数（缺省 300；非正数/非法回退缺省——阈值只影响告警灵敏度，不值得因配置笔误阻断同步）。</summary>
    public static int GetLagWarnSec(SyncJobDefinition job)
    {
        var v = job.Settings.GetInt(LagWarnSec, 300);
        return v > 0 ? v : 300;
    }

    public static string? GetSslMode(SyncJobDefinition job)
    {
        var v = job.Settings.Get(SslMode).Trim();
        return v.Length == 0 ? null : v;
    }

    public static string? GetSslRootCert(SyncJobDefinition job)
    {
        var v = job.Settings.Get(SslRootCert).Trim();
        return v.Length == 0 ? null : v;
    }

    /// <summary>基础备份超时秒数（60~86400；越界或非法回退缺省）。</summary>
    public static int GetBaseBackupTimeoutSec(SyncJobDefinition job)
    {
        var v = job.Settings.GetInt(BaseBackupTimeoutSec, DefaultBaseBackupTimeoutSec);
        return v is >= 60 and <= 86400 ? v : DefaultBaseBackupTimeoutSec;
    }

    /// <summary>data 目录旧备份保留份数（0~10；越界或非法回退 1）。</summary>
    public static int GetDataDirBackupKeep(SyncJobDefinition job)
    {
        var v = job.Settings.GetInt(DataDirBackupKeep, 1);
        return v is >= 0 and <= 10 ? v : 1;
    }
}

/// <summary>
/// PostgreSQL 带单位数值的解析与换算（纯函数）。服务端 pg_settings 的 setting+unit、用户填写的
/// "10240" / "10GB" / "1.5TB" 都归一到 MB。失败条件：无法识别时返回 null（调用方给中文提示或回退缺省）。
/// </summary>
public static class PgSize
{
    private static readonly Dictionary<string, long> UnitToBytes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["B"] = 1L, ["KB"] = 1024L, ["MB"] = 1024L * 1024, ["GB"] = 1024L * 1024 * 1024,
        ["TB"] = 1024L * 1024 * 1024 * 1024, ["8KB"] = 8L * 1024,
    };

    /// <summary>pg_settings 的 setting（按 unit 计量）→ MB，向上取整（容量口径宁大勿小）。unit 为空按 MB。</summary>
    public static long? SettingToMb(string? setting, string? unit)
    {
        if (!long.TryParse((setting ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return null;
        var u = (unit ?? "").Trim();
        long bytes;
        if (u.Length == 0) return n;
        if (!UnitToBytes.TryGetValue(u, out var unitBytes)) return null;
        bytes = n * unitBytes;
        return bytes >= 0 ? (bytes + 1024 * 1024 - 1) / (1024 * 1024) : -((-bytes + 1024 * 1024 - 1) / (1024 * 1024));
    }

    /// <summary>解析用户填写的尺寸："10240"/"10240MB"（MB）、"10GB"、"512kB"…；-1 表示不限制（返回 -1）。
    /// 无单位按 MB（与 max_slot_wal_keep_size 的计量单位一致）。非法返回 null。</summary>
    public static long? ParseMb(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^([+-]?\d+(?:\.\d+)?)\s*([A-Za-z]*)$");
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        var unit = m.Groups[2].Value.ToUpperInvariant();
        long unitBytes;
        if (unit.Length == 0 || unit == "MB") unitBytes = 1024 * 1024;
        else if (unit == "K" || unit == "KB") unitBytes = 1024;
        else if (unit == "G" || unit == "GB") unitBytes = 1024L * 1024 * 1024;
        else if (unit == "T" || unit == "TB") unitBytes = 1024L * 1024 * 1024 * 1024;
        else if (unit == "B") unitBytes = 1;
        else return null;
        var bytes = n * unitBytes;
        return bytes >= 0 ? (long)Math.Ceiling(bytes / (1024.0 * 1024)) : -(long)Math.Ceiling(-bytes / (1024.0 * 1024));
    }

    /// <summary>MB → 人可读（事件与界面文案）。</summary>
    public static string DescribeMb(long mb) => mb switch
    {
        < 0 => "不限制",
        < 1024 => $"{mb}MB",
        < 1024L * 1024 => $"{mb / 1024.0:0.#}GB",
        _ => $"{mb / 1024.0 / 1024:0.##}TB",
    };

    /// <summary>pg_basebackup --max-rate 取值合法性：数字 + 可选单字母单位 k/M/G（pg_basebackup 只认这三个后缀，
    /// 1024 进制），如 100M、1G、102400（字节/秒）。</summary>
    public static bool IsValidBaseBackupRate(string? text) =>
        System.Text.RegularExpressions.Regex.IsMatch((text ?? "").Trim(), @"^\d+\s?[kKmMgG]?$");

    /// <summary>规范化 --max-rate 取值：去掉空白、单位大写（"100 m" → "100M"）。非法输入原样返回，由调用方决定。</summary>
    public static string NormalizeBaseBackupRate(string text)
    {
        var t = (text ?? "").Trim().Replace(" ", "");
        return t.Length > 0 && char.IsLetter(t[^1]) ? t[..^1] + char.ToUpperInvariant(t[^1]) : t;
    }
}

file static class DictExt
{
    public static string Get(this Dictionary<string, string> d, string key, string fallback = "")
        => Ha.Core.Support.SettingsEx.Get(d, key, fallback);

    public static int GetInt(this Dictionary<string, string> d, string key, int fallback)
        => Ha.Core.Support.SettingsEx.GetInt(d, key, fallback);
}
