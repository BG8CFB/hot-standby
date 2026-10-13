using System.Text.Json;

namespace Ha.Core.Support;

/// <summary>
/// 节点本地状态持久化（%ProgramData%\HotHA\node-state.json，HOTHA_CONFIG_DIR 可覆盖）。
/// 用途：服务重启后恢复「每个同步任务的 InitialSyncDone」标记——否则每次重启都重做全量种子
/// （pg_basebackup/mysqldump 小时级），是实测发现的真实缺陷的通用修复。
/// 写入为原子替换（tmp+move），崩溃不留半截文件。
/// </summary>
public static class NodeStateStore
{
    public sealed class JobStateRecord
    {
        /// <summary>SyncJobDefinition.Id。</summary>
        public string JobId { get; set; } = "";
        public bool InitialSyncDone { get; set; }
        public DateTime? LastSyncUtc { get; set; }
        /// <summary>最近一次角色（Primary/Standby），协商回归判定用。</summary>
        public string? LastRole { get; set; }
    }

    public sealed class NodeState
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, JobStateRecord> Jobs { get; set; } = new();
        /// <summary>本节点最近角色（引擎停止前），故障恢复回归仲裁用。</summary>
        public string? LastRole { get; set; }
        public long LastEpoch { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static string ConfigDir =>
        Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

    private static string StatePath => Path.Combine(ConfigDir, "node-state.json");

    private static string TokenPath => Path.Combine(ConfigDir, "token.txt");

    /// <summary>磁盘不可写时的进程内兜底 Token：保证同一进程里多个组件（引擎/传输端/心跳）拿到的
    /// 临时 Token 一致——否则 HMAC 密钥互不相同，单进程双引擎的测试/自连场景会自我拒收心跳。</summary>
    private static string? _ephemeralToken;

    /// <summary>
    /// 集群通信 Token 解析（修复缺陷：此前 HOTHA_TOKEN 未设置时回落公开默认值 "hotha-default-token"，
    /// 等于拆掉传输端点鉴权）。优先级：环境变量 HOTHA_TOKEN &gt; 配置目录 token.txt &gt; 首次生成。
    /// 生成为 32 字节随机数的 hex 并原子落盘（与 node-state.json 同目录），保证重启后稳定；
    /// 两节点配对时由向导/运维同步同一 Token。心跳（UDP）不走 Token，单机双进程各自目录互不影响。
    /// 返回 Created=true 表示本次新生成（调用方负责日志提示，不回显 Token 本体）。
    /// </summary>
    public static (string Token, bool Created) GetOrCreateToken()
    {
        var env = Environment.GetEnvironmentVariable("HOTHA_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return (env, false);
        try
        {
            if (File.Exists(TokenPath))
            {
                var existing = File.ReadAllText(TokenPath).Trim();
                // 长度门槛过滤半截/损坏文件（原子写保证正常文件要么完整要么不存在，此为双保险）
                if (existing.Length >= 32) return (existing, false);
            }
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            Directory.CreateDirectory(ConfigDir);
            var tmp = TokenPath + ".tmp";
            File.WriteAllText(tmp, token);
            File.Move(tmp, TokenPath, overwrite: true);
            return (token, true);
        }
        catch
        {
            // 磁盘故障等极端场景：给进程内共享的临时 Token（不持久化、重启会换——传输配对失败但可见），
            // 绝不回落固定默认值击穿鉴权
            var t = Volatile.Read(ref _ephemeralToken);
            if (t is null)
            {
                t = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                Interlocked.CompareExchange(ref _ephemeralToken, t, null);
                t = _ephemeralToken;
            }
            return (t, true);
        }
    }

    /// <summary>向导配对（审计缺陷 C3）：对端导入的 cluster.json 携带 PairingToken 时采纳为本机 Token。
    /// 规则：HOTHA_TOKEN 环境变量已显式设置时不覆盖（运维显式意图优先，仅在不一致时告警提示）；
    /// 本机 token.txt 已同值则无操作；否则原子覆写。双向导入收敛：后导入文件携带的值与先落地值
    /// 一致即无操作，不会形成覆盖环。返回 Reason 说明未采纳原因（null=已采纳或无需采纳）。</summary>
    public static (bool Adopted, string? Reason) AdoptPairingToken(string? pairingToken)
    {
        if (string.IsNullOrWhiteSpace(pairingToken)) return (false, null);
        var env = Environment.GetEnvironmentVariable("HOTHA_TOKEN");
        if (!string.IsNullOrWhiteSpace(env))
            return string.Equals(env, pairingToken, StringComparison.Ordinal)
                ? (false, null)
                : (false, "HOTHA_TOKEN 环境变量已显式设置且与配置内配对 Token 不一致（以环境变量为准）");
        try
        {
            if (File.Exists(TokenPath))
            {
                var existing = File.ReadAllText(TokenPath).Trim();
                if (existing.Length >= 32 && string.Equals(existing, pairingToken, StringComparison.Ordinal))
                    return (false, null); // 已一致（双向导入收敛点）
            }
            Directory.CreateDirectory(ConfigDir);
            var tmp = TokenPath + ".tmp";
            File.WriteAllText(tmp, pairingToken.Trim());
            File.Move(tmp, TokenPath, overwrite: true);
            return (true, null);
        }
        catch
        {
            return (false, "配置目录不可写，配对 Token 采纳失败（检查 %ProgramData%\\HotHA 权限）");
        }
    }

    public static NodeState Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return new NodeState();
            var text = File.ReadAllText(StatePath);
            return JsonSerializer.Deserialize<NodeState>(text, JsonOpts) ?? new NodeState();
        }
        catch
        {
            return new NodeState(); // 损坏按空处理（代价=重做种子，安全方向）
        }
    }

    public static void Save(NodeState state)
    {
        try
        {
            state.UpdatedUtc = DateTime.UtcNow;
            var dir = Path.GetDirectoryName(StatePath)!;
            Directory.CreateDirectory(dir);
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch
        {
            // 状态持久化失败不影响运行（内存态为准），下次成功写入自愈
        }
    }

    /// <summary>读某任务的 InitialSyncDone（不存在=false）。</summary>
    public static bool GetInitialSyncDone(string jobId) =>
        Load().Jobs.TryGetValue(jobId, out var r) && r.InitialSyncDone;

    /// <summary>更新某任务标记并落盘。</summary>
    public static void SetInitialSyncDone(string jobId, bool done, string? role = null)
    {
        var s = Load();
        s.Jobs.TryGetValue(jobId, out var r);
        r ??= new JobStateRecord { JobId = jobId };
        r.InitialSyncDone = done;
        if (role is not null) r.LastRole = role;
        s.Jobs[jobId] = r;
        Save(s);
    }

    /// <summary>记录本节点最近角色（角色切换与停止时调用）。</summary>
    public static void SetLastRole(string role, long epoch)
    {
        var s = Load();
        s.LastRole = role;
        s.LastEpoch = epoch;
        Save(s);
    }
}
