using Ha.Core.Support;

namespace Ha.Sync.MySql;

/// <summary>
/// MySQL 同步任务 Settings 键约定（唯一权威定义，UI/文档以此为准）。
/// 设计模型：主备各自守护「本机」MySQL 实例（默认 localhost:3306），
/// Settings 描述「本机实例连接信息」+「对端实例地址」，复制流量走对端 IP。
/// </summary>
public static class MySqlSettingKeys
{
    /// <summary>本机 MySQL 地址（默认 localhost，主备各填各的本地实例）。</summary>
    public const string Host = "Host";

    /// <summary>本机 MySQL 端口（默认 3306）。</summary>
    public const string Port = "Port";

    /// <summary>对端 MySQL 地址（复制连接目标；缺省与 Host 同值）。</summary>
    public const string PeerHost = "PeerHost";

    /// <summary>对端 MySQL 端口（缺省与本机 Port 同值）。</summary>
    public const string PeerPort = "PeerPort";

    /// <summary>复制账号（需 REPLICATION SLAVE 权限，两机共用同一账号密码）。</summary>
    public const string User = "User";

    /// <summary>复制账号密码。绝不写入日志。</summary>
    public const string Password = "Password";

    /// <summary>本机管理员（root）密码：执行 CHANGE REPLICATION/SET GLOBAL 需要管理员连接。</summary>
    public const string RootPassword = "RootPassword";

    /// <summary>管理员用户名（缺省 root）。</summary>
    public const string AdminUser = "AdminUser";

    /// <summary>MySQL 客户端工具目录（含 mysqldump.exe / mysql.exe），缺省从 PATH 查找。</summary>
    public const string BinDir = "BinDir";

    /// <summary>本机 server_id（可选显式指定）。注意任务 Settings 两节点共用同一份：在这里填值会让两机
    /// 得到同一个 server_id，常规部署请留空——留空时由本机实例的 server_uuid 自动生成，两机必不相同。</summary>
    public const string ServerId = "ServerId";

    /// <summary>对端 server_id（仅在任务校验连不上对端实例时用作比对兜底；留空则不做该项兜底比对）。</summary>
    public const string PeerServerId = "PeerServerId";

    /// <summary>要同步的数据库列表（逗号分隔，如 "appdb,userdb"）；缺省=全部数据库）。</summary>
    public const string Databases = "Databases";

    /// <summary>复制源地址（CHANGE ... SOURCE_HOST 用，即「备库 MySQL 视角」能解析的地址）。
    /// 缺省与 PeerHost 同值。何时需要显式填写：MySQL 跑在容器/NAT 后而 Agent 在宿主机时，
    /// Agent 可用的对端地址（如 127.0.0.1+映射端口）在备库实例内不可达、甚至指向备库自身
    ///（单机双容器实测：IO 线程连到自己 → server_id 相同被拒）。常规双机部署无需填写。</summary>
    public const string ReplicationSourceHost = "ReplicationSourceHost";

    /// <summary>复制源端口（备库视角；缺省与 PeerPort 同值）。容器部署对内端口与宿主映射端口不同时填写。</summary>
    public const string ReplicationSourcePort = "ReplicationSourcePort";

    /// <summary>种子导出（mysqldump）与导入（mysql 客户端）的进程超时秒数，缺省 7200（2 小时）。大库按体量调大
    ///（超时按种子失败处理并退避重试，超时偏小会让大库永远种不完）；范围 60~604800，越界回退缺省。</summary>
    public const string SeedTimeoutSec = "SeedTimeoutSec";

    /// <summary>主侧导出用的本机暂存目录。缺省 %TEMP%\hotha-mysql-seed；系统盘放不下整份 dump 时指到数据盘。</summary>
    public const string SeedTempDir = "SeedTempDir";

    public const int DefaultPort = 3306;
    public const int DefaultSeedTimeoutSec = 7200;
}

/// <summary>从 SyncJobDefinition.Settings 解析出的强类型配置。密码仅存在内存，禁止 ToString/日志输出。</summary>
internal sealed class MySqlJobSettings
{
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = MySqlSettingKeys.DefaultPort;
    public string PeerHost { get; init; } = "localhost";
    public int PeerPort { get; init; } = MySqlSettingKeys.DefaultPort;
    public string User { get; init; } = "repl";
    public string Password { get; init; } = "";
    public string AdminUser { get; init; } = "root";
    public string RootPassword { get; init; } = "";
    public string? BinDir { get; init; }
    public uint? ServerId { get; init; }
    public uint? PeerServerId { get; init; }
    /// <summary>解析后的库名列表（已去空白、去空项）；空列表 = 全库。</summary>
    public IReadOnlyList<string> Databases { get; init; } = Array.Empty<string>();

    /// <summary>复制源地址（备库视角）；null=沿用 PeerHost。语义见 MySqlSettingKeys.ReplicationSourceHost。</summary>
    public string? ReplicationSourceHost { get; init; }

    /// <summary>复制源端口（备库视角）；null=沿用 PeerPort。</summary>
    public int? ReplicationSourcePort { get; init; }

    /// <summary>种子导出 / 导入的进程超时秒数（SeedTimeoutSec；非法或越界回退缺省 7200）。</summary>
    public int SeedTimeoutSec { get; init; } = MySqlSettingKeys.DefaultSeedTimeoutSec;

    /// <summary>主侧导出暂存目录（SeedTempDir）；null=系统临时目录下的固定子目录。</summary>
    public string? SeedTempDir { get; init; }

    /// <summary>对端地址：PeerHost 显式填写优先，缺省回落 SyncRuntime.PeerAddress（心跳地址），再缺省与 Host 同值。</summary>
    public string EffectivePeerHost(string? runtimePeerAddress) =>
        PeerHost != "localhost" ? PeerHost
            : !string.IsNullOrWhiteSpace(runtimePeerAddress) ? runtimePeerAddress!
            : Host;

    public static MySqlJobSettings From(IDictionary<string, string> s) => new()
    {
        Host = Get(s, MySqlSettingKeys.Host, "localhost"),
        Port = GetInt(s, MySqlSettingKeys.Port, MySqlSettingKeys.DefaultPort),
        PeerHost = Get(s, MySqlSettingKeys.PeerHost, "localhost"),
        PeerPort = GetInt(s, MySqlSettingKeys.PeerPort, GetInt(s, MySqlSettingKeys.Port, MySqlSettingKeys.DefaultPort)),
        User = Get(s, MySqlSettingKeys.User, "repl"),
        Password = Get(s, MySqlSettingKeys.Password, ""),
        AdminUser = Get(s, MySqlSettingKeys.AdminUser, "root"),
        RootPassword = Get(s, MySqlSettingKeys.RootPassword, ""),
        BinDir = GetOrNull(s, MySqlSettingKeys.BinDir),
        ServerId = GetUInt(s, MySqlSettingKeys.ServerId),
        PeerServerId = GetUInt(s, MySqlSettingKeys.PeerServerId),
        Databases = Get(s, MySqlSettingKeys.Databases, "")
            .SplitTrim(','),
        ReplicationSourceHost = GetOrNull(s, MySqlSettingKeys.ReplicationSourceHost),
        ReplicationSourcePort = GetInt(s, MySqlSettingKeys.ReplicationSourcePort, 0) > 0
            ? GetInt(s, MySqlSettingKeys.ReplicationSourcePort, 0)
            : null,
        SeedTimeoutSec = GetSeedTimeoutSec(s),
        SeedTempDir = GetOrNull(s, MySqlSettingKeys.SeedTempDir),
    };

    /// <summary>种子超时秒数（1 分钟 ~ 7 天）：越界或非法回退缺省。不走 GetInt——它把 >65535 的值当成非法。</summary>
    private static int GetSeedTimeoutSec(IDictionary<string, string> s) =>
        int.TryParse(Get(s, MySqlSettingKeys.SeedTimeoutSec, ""), out var v) && v >= 60 && v <= 604800
            ? v : MySqlSettingKeys.DefaultSeedTimeoutSec;

    /// <summary>Port / PeerPort 显式填写却不是 1~65535 的整数时的报错：静默回退缺省端口会连到别的实例上，
    /// 后面的校验全部落到错误的实例上。返回 null=合法或未填。</summary>
    internal static string? ValidatePorts(IDictionary<string, string> s)
    {
        foreach (var (key, label) in new[] { (MySqlSettingKeys.Port, "Port"), (MySqlSettingKeys.PeerPort, "PeerPort") })
            if (TryGet(s, key, out var raw) && !string.IsNullOrWhiteSpace(raw) && GetInt(s, key, 0) == 0)
                return $"{label} 取值非法（{raw.Trim()}）：必须是 1~65535 的整数";
        return null;
    }

    /// <summary>大小写不敏感兜底读取（2026-10-24 修复：GUI 1.3.20 及更早写小写键 host/port/password/...，
    /// 大小写敏感 TryGetValue 让 GUI 建的 MySQL 任务丢密码/binDir 等全部配置；权威拼法仍以本类常量为准）。</summary>
    private static bool TryGet(IDictionary<string, string> s, string key, out string value)
    {
        if (s.TryGetValue(key, out value!)) return true;
        foreach (var kv in s)
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) { value = kv.Value; return true; }
        return false;
    }

    private static string Get(IDictionary<string, string> s, string key, string def) =>
        TryGet(s, key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : def;

    private static string? GetOrNull(IDictionary<string, string> s, string key) =>
        TryGet(s, key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    private static int GetInt(IDictionary<string, string> s, string key, int def) =>
        int.TryParse(Get(s, key, ""), out var n) && n > 0 && n <= 65535 ? n : def;

    private static uint? GetUInt(IDictionary<string, string> s, string key) =>
        uint.TryParse(Get(s, key, ""), out var n) && n > 0 ? n : null;
}
