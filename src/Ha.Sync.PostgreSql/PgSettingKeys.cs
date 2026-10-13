using Ha.Core.Models;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// Settings 键约定（camelCase，经 SettingsEx 大小写不敏感读取）。
/// host/port/user/password：本机实例连接；slotName：物理复制槽（两节点一致）；
/// binDir：pg_basebackup/pg_rewind/pg_ctl 所在目录（空则自动探测 PATH 与 Program Files\PostgreSQL\*\bin）。
/// peerHost/peerPort：对端实例（缺省 SyncRuntime.PeerAddress + 同 port）。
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

    /// <summary>同步滞后告警阈值（秒），默认 300。主/备侧 LagSeconds 超过即写告警事件（限频 5 分钟），供 Alerter 告警链消费。</summary>
    public const string LagWarnSec = "lagWarnSec";

    /// <summary>默认端口（PostgreSQL 官方默认）。</summary>
    public const int DefaultPort = 5432;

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

    /// <summary>滞后告警阈值秒数（缺省 300；非正数/非法回退缺省——阈值只影响告警灵敏度，不值得因配置笔误阻断同步）。</summary>
    public static int GetLagWarnSec(SyncJobDefinition job)
    {
        var v = job.Settings.GetInt(LagWarnSec, 300);
        return v > 0 ? v : 300;
    }
}

file static class DictExt
{
    public static string Get(this Dictionary<string, string> d, string key, string fallback = "")
        => Ha.Core.Support.SettingsEx.Get(d, key, fallback);

    public static int GetInt(this Dictionary<string, string> d, string key, int fallback)
        => Ha.Core.Support.SettingsEx.GetInt(d, key, fallback);
}
