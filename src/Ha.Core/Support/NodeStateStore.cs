using System.Text.Json;

namespace Ha.Core.Support;

/// <summary>
/// 节点本地状态持久化（%ProgramData%\HotHA\node-state.json，HOTHA_CONFIG_DIR 可覆盖）。
/// 用途：服务重启后恢复「每个同步任务的 InitialSyncDone」标记——否则每次重启都重做全量种子
/// （pg_basebackup/mysqldump 小时级），是实测发现的真实缺陷的通用修复。
/// 写入为原子替换（唯一临时文件名 + 刷盘 + 跨进程写锁，见 AtomicFile），崩溃不留半截文件；
/// 主文件缺失时可从写入中断遗留的完整临时文件回退。文件由特权进程写出时收紧为仅 SYSTEM 与管理员可读。
/// </summary>
public static class NodeStateStore
{
    public sealed class JobStateRecord
    {
        /// <summary>SyncJobDefinition.Id。</summary>
        public string JobId { get; set; } = "";
        public bool InitialSyncDone { get; set; }
        public DateTime? LastSyncUtc { get; set; }
        /// <summary>最近一次完成该任务同步时本节点的角色（Primary/Standby），协商回归判定用。
        /// 只允许写角色名——「为什么要求重种子」另记 <see cref="ReseedReason"/>，不得借用本字段。</summary>
        public string? LastRole { get; set; }

        /// <summary>人工请求重种子的原因（选择数据源 / 完全镜像）；InitialSyncDone 回到 true 时清空。
        /// null=没有待处理的人工请求（标记为 false 是因为从未完成过或运行期回置）。</summary>
        public string? ReseedReason { get; set; }

        /// <summary>人工请求重种子的时刻（UTC）。</summary>
        public DateTime? ReseedRequestedUtc { get; set; }
    }

    public sealed class NodeState
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, JobStateRecord> Jobs { get; set; } = new();
        /// <summary>本节点最近角色（引擎停止前），故障恢复回归仲裁用。</summary>
        public string? LastRole { get; set; }
        public long LastEpoch { get; set; }
        /// <summary>本节点维护模式的到期时刻（UTC）；null=不在维护模式。记在节点状态里而不是只放在引擎字段，
        /// 使维护状态跨引擎热重载保持。</summary>
        public DateTime? MaintenanceUntilUtc { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>配置根目录（HOTHA_CONFIG_DIR 可覆盖）。切换日志等与节点状态同目录的文件从这里派生路径，
    /// 保证测试隔离（改写环境变量）时它们与 node-state.json 落在同一处。</summary>
    public static string ConfigDirectory => ConfigStore.ConfigDirectory;

    private static string ConfigDir => ConfigDirectory;

    private static string StatePath => Path.Combine(ConfigDir, "node-state.json");

    private static string TokenPath => Path.Combine(ConfigDir, "token.txt");

    /// <summary>磁盘不可写时的进程内兜底 Token：保证同一进程里多个组件（引擎/传输端/心跳）拿到的
    /// 临时 Token 一致——否则 HMAC 密钥互不相同，单进程双引擎的测试/自连场景会自我拒收心跳。</summary>
    private static string? _ephemeralToken;

    /// <summary>写 token.txt / node-state.json 时是否收紧文件 ACL：特权进程（服务 / 提权 GUI）写出的
    /// 文件仅 SYSTEM 与管理员可读。非特权进程不收紧，否则它写完就读不回自己的文件。</summary>
    private static bool ProtectWrites => SecureDirectory.IsPrivilegedProcess;

    /// <summary>
    /// 集群通信 Token 解析（修复缺陷：此前 HOTHA_TOKEN 未设置时回落公开默认值 "hotha-default-token"，
    /// 等于拆掉传输端点鉴权）。优先级：环境变量 HOTHA_TOKEN &gt; 配置目录 token.txt &gt; 首次生成。
    /// 生成为 32 字节随机数的 hex 并原子落盘（与 node-state.json 同目录），保证重启后稳定；
    /// 两节点配对时由向导/运维同步同一 Token。心跳（UDP）不走 Token，单机双进程各自目录互不影响。
    /// 返回 Created=true 表示本次新生成（调用方负责日志提示，不回显 Token 本体）。
    /// </summary>
    public static (string Token, bool Created) GetOrCreateToken()
    {
        var resolution = ResolveToken();
        return (resolution.Token, resolution.Created);
    }

    /// <summary>
    /// 同 GetOrCreateToken，并说明 Token 是否真正落盘：Persisted=false 且 Created=true 表示磁盘不可写、
    /// 只拿到了进程内临时 Token（重启即换，双机将 Token 失配）——启动日志必须按此区分，不能照写「已持久化」。
    /// Persisted 对环境变量来源恒为 false（它不依赖磁盘，重启同样稳定）。
    /// </summary>
    public static (string Token, bool Created, bool Persisted) ResolveToken()
    {
        var env = Environment.GetEnvironmentVariable("HOTHA_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return (env, false, false);
        try
        {
            if (File.Exists(TokenPath))
            {
                var existing = File.ReadAllText(TokenPath).Trim();
                // 长度门槛过滤半截/损坏文件（原子写保证正常文件要么完整要么不存在，此为双保险）
                if (existing.Length >= 32) return (existing, false, true);
            }
            else if (AtomicFile.TryRecoverText(TokenPath, IsPlausibleToken, out var recovered, out var source))
            {
                // 上次生成在「替换正式文件」前被中断：沿用已生成的 Token 并补齐正式文件，不无谓换 Token。
                // 临时文件的内容来源无法凭所有者判定（R3C-01）：格式门槛（长度 + 十六进制字符集）把非本产品
                // 生成形态的内容挡在采纳之外——自家的 Token 恒为 32 字节随机数的 hex，合法 HOTHA_TOKEN 环境变量
                // 不落盘、不经此路径
                using (AtomicFile.AcquireWriteLock())
                {
                    if (!File.Exists(TokenPath)) File.Move(source, TokenPath);
                }
                return (recovered.Trim(), false, true);
            }
            var token = HexCompat.ToHexString(CryptoCompat.SecureRandomBytes(32));
            AtomicFile.Write(TokenPath, token, ProtectWrites);
            return (token, true, true);
        }
        catch
        {
            // 磁盘故障等极端场景：给进程内共享的临时 Token（不持久化、重启会换——传输配对失败但可见），
            // 绝不回落固定默认值击穿鉴权
            var t = Volatile.Read(ref _ephemeralToken);
            if (t is null)
            {
                t = HexCompat.ToHexString(CryptoCompat.SecureRandomBytes(32));
                Interlocked.CompareExchange(ref _ephemeralToken, t, null);
                t = _ephemeralToken;
            }
            return (t, true, false);
        }
    }

    /// <summary>回退读取（临时文件）可采纳的 Token 形态：32~256 个十六进制字符。
    /// 自家生成的 Token 是 32 字节随机数的 hex（64 字符）；配对采纳落盘的值同样源自对端的该形态。
    /// 主文件不走此判据——运行中的双机可能经 HOTHA_TOKEN/人工同步使用任意口令，主文件内容以长度门槛为准。</summary>
    internal static bool IsPlausibleToken(string text)
    {
        var t = text.Trim();
        if (t.Length is < 32 or > 256) return false;
        foreach (var c in t)
            if (!Uri.IsHexDigit(c))
                return false;
        return true;
    }

    /// <summary>向导配对（审计缺陷 C3）：对端导入的 cluster.json 携带 PairingToken 时采纳为本机 Token。
    /// 规则：HOTHA_TOKEN 环境变量已显式设置时不覆盖（运维显式意图优先，仅在不一致时告警提示）；
    /// 本机 token.txt 已同值则无操作；否则原子覆写。双向导入收敛：后导入文件携带的值与先落地值
    /// 一致即无操作，不会形成覆盖环。返回 Reason 说明未采纳原因（null=已采纳或无需采纳）。</summary>
    public static (bool Adopted, string? Reason) AdoptPairingToken(string? pairingToken)
    {
        if (string.IsNullOrWhiteSpace(pairingToken)) return (false, null);
        // 短串不是任何合法来源的形态（自家生成恒为 64 个 hex 字符）：落盘后下次解析会按损坏静默换新，
        // 与对端失配而 CLI 已宣称「凭据一致」——在采纳入口就拒绝，让导入方看到真实原因（R3C-11）
        if (pairingToken.Trim().Length < 32)
            return (false, $"配对 Token 格式无效（长度 {pairingToken.Trim().Length}，应不少于 32 字符）——未落盘，本机 Token 未改变");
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
            AtomicFile.Write(TokenPath, (pairingToken ?? "").Trim(), ProtectWrites);
            return (true, null);
        }
        catch
        {
            return (false, "配置目录不可写，配对 Token 采纳失败（检查 %ProgramData%\\HotHA 权限）");
        }
    }

    public static NodeState Load()
    {
        var (state, _) = LoadDetailed();
        return state;
    }

    /// <summary>
    /// 读取节点状态并说明它是否可信。Corrupt=true 表示状态文件存在但读不出来（内容损坏 / 被独占）或从写入中断的
    /// 临时文件恢复失败：此时返回的是空状态，LastEpoch 与全部种子标记都已丢失——引擎启动时必须据此告警
    /// （「将重做全量同步」），并对齐对端的 epoch 下限，不能静默当作全新节点。
    /// 文件不存在且无临时文件时 Corrupt=false（全新节点的正常形态）。
    /// </summary>
    public static (NodeState State, bool Corrupt) LoadDetailed()
    {
        try
        {
            // 持写锁读取（同 ConfigStore.Load）：读者的句柄若恰好跨过写者的「替换正式文件」，写者会因共享冲突失败
            using var lease = AtomicFile.AcquireWriteLock();
            if (File.Exists(StatePath))
            {
                var text = File.ReadAllText(StatePath);
                var state = JsonSerializer.Deserialize<NodeState>(text, JsonOpts);
                if (state is null) return (new NodeState(), true);
                state.Jobs ??= new Dictionary<string, JobStateRecord>();
                return (state, false);
            }
            if (AtomicFile.TryRecoverText(StatePath, IsCompleteState, out var recovered, out _))
            {
                // 状态写入在替换前被中断：完整的临时文件就是最后一份有效状态，不因一次中断重做全量种子
                return (JsonSerializer.Deserialize<NodeState>(recovered, JsonOpts)!, false);
            }
            return (new NodeState(), HasUnrecoverableTemp());
        }
        catch
        {
            // 读取或解析失败：按空状态继续（数据面代价=重做种子），由调用方按 Corrupt=true 告警
            return (new NodeState(), true);
        }
    }

    /// <summary>正式文件不存在、却留有写入中断的临时文件且不完整：上一份状态已丢（断电 / 磁盘满写了一半），
    /// 与「从未写过状态的全新节点」区分开，供启动告警。</summary>
    private static bool HasUnrecoverableTemp()
    {
        var dir = Path.GetDirectoryName(StatePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
        return Directory.GetFiles(dir, "node-state.json*.tmp").Length > 0;
    }

    private static bool IsCompleteState(string text)
    {
        try { return JsonSerializer.Deserialize<NodeState>(text, JsonOpts) is not null; }
        catch { return false; }
    }

    /// <summary>节点状态持久化失败的通知（操作名 + 异常）。磁盘满、目录只读、文件被占用时 Save / SetInitialSyncDone /
    /// RequestReseed / SetMaintenance / SetLastRole 都会失败，而它们没有返回值——没有这道通知，
    /// 「人工重种子设了没生效」「维护模式重启后消失」完全不可见。订阅方自行限频落日志；订阅方异常不反噬调用点。</summary>
    public static event Action<string, Exception>? PersistenceFailure;

    private static void ReportPersistenceFailure(string operation, Exception ex)
    {
        try { PersistenceFailure?.Invoke(operation, ex); } catch { /* 通知异常不得反噬调用点 */ }
    }

    public static void Save(NodeState state)
    {
        try
        {
            SaveCore(state);
        }
        catch (Exception ex)
        {
            // 状态持久化失败不影响运行（内存态为准），下次成功写入自愈；但要让人知道
            ReportPersistenceFailure("保存节点状态", ex);
        }
    }

    /// <summary>序列化并原子落盘；失败抛出——由调用它的各变更方法按具体操作上报，笼统的「保存失败」说不清丢的是哪项修改。</summary>
    private static void SaveCore(NodeState state)
    {
        state.UpdatedUtc = DateTime.UtcNow;
        AtomicFile.Write(StatePath, JsonSerializer.Serialize(state, JsonOpts), ProtectWrites);
    }

    /// <summary>读某任务的 InitialSyncDone（不存在=false）。</summary>
    public static bool GetInitialSyncDone(string jobId) =>
        Load().Jobs.TryGetValue(jobId, out var r) && r.InitialSyncDone;

    /// <summary>更新某任务标记并落盘。</summary>
    public static void SetInitialSyncDone(string jobId, bool done, string? role = null)
    {
        try
        {
            // 读-改-写整段进跨进程写锁：两个任务先后完成种子时，各自「读旧文件→加自己→写回」会把对方的标记
            // 覆盖掉，被覆盖的任务下次重启重做全量种子
            using var lease = AtomicFile.AcquireWriteLock();
            var s = Load();
            s.Jobs.TryGetValue(jobId, out var r);
            r ??= new JobStateRecord { JobId = jobId };
            r.InitialSyncDone = done;
            if (role is not null) r.LastRole = role;
            if (done) r.ReseedReason = null; // 人工请求的重种子已完成：原因随之了结
            s.Jobs[jobId] = r;
            SaveCore(s);
        }
        catch (Exception ex)
        {
            // 同 Save：持久化失败不影响运行，下次成功写入自愈；但要让人知道
            ReportPersistenceFailure($"任务 {jobId} 的初始同步标记", ex);
        }
    }

    /// <summary>
    /// 人工请求重种子（选择数据源 / 完全镜像）：把任务标记回「未完成」并记下原因，不改任何角色的 LastRole。
    /// 原因串只进 <see cref="JobStateRecord.ReseedReason"/>，供状态展示与排障。
    /// </summary>
    public static void RequestReseed(string jobId, string reason)
    {
        try
        {
            using var lease = AtomicFile.AcquireWriteLock();
            var s = Load();
            s.Jobs.TryGetValue(jobId, out var r);
            r ??= new JobStateRecord { JobId = jobId };
            r.InitialSyncDone = false;
            r.ReseedReason = reason;
            r.ReseedRequestedUtc = DateTime.UtcNow;
            s.Jobs[jobId] = r;
            SaveCore(s);
        }
        catch (Exception ex)
        {
            // 同 Save：持久化失败不影响运行；但要让人知道
            ReportPersistenceFailure($"任务 {jobId} 的重种子请求", ex);
        }
    }

    /// <summary>本机维护模式的到期时刻（UTC）；null=退出维护模式。跨引擎热重载保持。</summary>
    public static void SetMaintenance(DateTime? untilUtc)
    {
        try
        {
            using var lease = AtomicFile.AcquireWriteLock();
            var s = Load();
            s.MaintenanceUntilUtc = untilUtc;
            SaveCore(s);
        }
        catch (Exception ex)
        {
            // 同 Save：持久化失败时维护模式只在本次引擎实例内有效；要让运维知道重启后会失效
            ReportPersistenceFailure("维护模式", ex);
        }
    }

    /// <summary>记录本节点最近角色（角色切换与停止时调用）。</summary>
    public static void SetLastRole(string role, long epoch)
    {
        try
        {
            using var lease = AtomicFile.AcquireWriteLock();
            var s = Load();
            s.LastRole = role;
            s.LastEpoch = epoch;
            SaveCore(s);
        }
        catch (Exception ex)
        {
            // 同 Save：持久化失败不影响运行；但要让人知道
            ReportPersistenceFailure("节点角色", ex);
        }
    }
}
