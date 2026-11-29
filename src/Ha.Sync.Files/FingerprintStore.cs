using System.Collections.Concurrent;
using System.Text.Json;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>同步台账的一条文件记录（DTO：值元组不是可序列化形状，落盘专用）。</summary>
public sealed class FingerprintEntry
{
    public long Size { get; set; }
    public DateTime MtimeUtc { get; set; }
    /// <summary>这一版在本节点确认已与对端一致的时刻（推送成功/拉取成功/比对确认一致）。诊断与状态文案用；
    /// 冲突判定本身比的是版本（Size+mtime），不依赖它——两节点墙钟有偏差时按时间比会产生假冲突。</summary>
    public DateTime SyncedUtc { get; set; }
    /// <summary>对端同一文件在「上次确认一致/推送成功」时的 (Size, mtime)——冲突判定拿对端当前版本与它比。
    /// 平时与本地的 Size/MtimeUtc 相等（对端 PUT 保留源 mtime）；对端 mtime 被外部工具改写而靠台账判定一致时，
    /// 记下改写后的值，之后正常覆盖不会把它误判成分叉写入。旧版台账没有这两个字段：视为与本地版本相同。</summary>
    public long? PeerSize { get; set; }
    public DateTime? PeerMtimeUtc { get; set; }
    /// <summary>VerifyChecksum 校验通过时的内容哈希（syncthing 扫描缓存对标）：
    /// null=未校验过。下轮 Size+mtime 未变时直接复用，跳过双侧全量 SHA256。
    /// Set（新版本推送）时必须置 null——防「同 size+mtime 但内容已变」的残留误判。</summary>
    public string? Sha256 { get; set; }
}

/// <summary>
/// 同步台账（job 维度，JSON 文件，位于配置目录 filesync/ 子目录）。每个节点各有一份，记的是「本节点持有的
/// 镜像内容里，哪些路径是本任务同步来的、以及同步的是哪一版」。
/// 三种用途：
///  ① 推送幂等：对端 PUT 已保留源 mtime，绝大多数情况周期比对天然幂等；台账是第二道保险（对端 mtime 被外部
///     工具改写、跨文件系统的亚秒精度差异等场景），且服务重启后内存字典清零曾是真实缺陷。
///  ② 分叉保护：要覆盖/删除对端文件前，比对对端当前版本与台账里「上次同步的那一版」——不一致说明它在目标端
///     被改过（原主任期内没来得及同步出去的写入），先隔离再写，不静默丢失。
///  ③ 误删防护：镜像删除只作用于台账里有记录的路径；目标端有、源端没有、台账里也没有的文件是「来历不明」
///     的文件（可能是备机自己的数据、其他任务推的、对方目录联接带出来的），周期比对不删，只告警。
/// 目录也记（Dirs）：删除某个多余目录前要知道它是不是本任务建出来的，不能递归删进一个来历不明的目录。
/// 写入策略：脏标记 + 最短 30s 落盘间隔（高频推送不打磁盘），任务停止/运行时销毁时 Flush 兜底；
/// 原子替换（tmp+move）防崩溃留半截文件。读写失败静默：内存态继续有效，下次成功写自愈。
/// 线程安全：内部持锁（变更点实际都在 job 的 Gate 串行区内，锁是防御性的）。
/// </summary>
public sealed class FingerprintStore
{
    /// <summary>限频落盘的最短间隔。</summary>
    private static readonly TimeSpan MinSaveInterval = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    // ConcurrentDictionary（R3F-17）：View 把它直接暴露给锁外读取，而备侧 Watcher 线程会并发调用 Remove——
    // 普通 Dictionary 一写多读不受支持（改链表时并发 TryGetValue 可能漏判）。复合变更仍在 _lock 内，
    // 并发安全只针对「锁外只读 + Watcher 的单键 Remove」这一种实际并发布局
    private readonly ConcurrentDictionary<string, (long Size, DateTime MtimeUtc)> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _synced = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>对端版本基线：与 _map 同键；缺项=与本地已同步版本相同。</summary>
    private readonly Dictionary<string, (long Size, DateTime MtimeUtc)> _peer = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>校验缓存（与 _map 同键）：null=未校验。与 _map 分开存（值可独立失效）。</summary>
    private readonly Dictionary<string, string?> _sha = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _jobId;
    private readonly string _sourceDir;
    private readonly string _path;
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;

    /// <summary>只读视图（MirrorScanner 差集计算与 NeedsPush 消费）：相对路径 → 已同步版本的 (Size, mtimeUtc)。</summary>
    public IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)> View => _map;

    /// <summary>打开时磁盘上没有本任务的台账文件——全新配对或存量升级后首跑，第一次比对只登记基线。</summary>
    public bool IsFresh { get; }

    /// <summary>台账里的文件条目数。</summary>
    public int Count { get { lock (_lock) return _map.Count; } }

    /// <summary>
    /// 打开（或创建）job 的台账。baseDir 缺省解析到 HOTHA_CONFIG_DIR（缺省 %ProgramData%\HotHA）；
    /// 测试可显式传入隔离目录。job 换绑 SourceDir 时旧台账作废（与现目录无对应关系）。
    /// </summary>
    public FingerprintStore(string jobId, string sourceDir, string? baseDir = null)
    {
        _jobId = jobId;
        _sourceDir = sourceDir;
        var dir = baseDir ?? DefaultBaseDir();
        _path = Path.Combine(dir, "filesync", SafeFileStem(jobId) + ".fp.json");
        IsFresh = !File.Exists(_path);
        Load();
    }

    /// <summary>
    /// jobId 到文件名主体：只保留字母、数字、下划线、连字符、点，其余一律换成下划线，空结果回落 job。
    /// 配置校验（ValidateSettings / ValidateJobSet）已拒绝不合法的 Id；这里是纵深防御——含路径分隔符或 `..` 的 Id
    /// 直接拼进文件名会让台账越出 filesync 目录。清洗后的文件里记着原始 JobId，加载时不一致按空台账处理。
    /// </summary>
    internal static string SafeFileStem(string? jobId)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in (jobId ?? "").Trim())
        {
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
            sb.Append(ok ? c : '_');
        }
        var stem = sb.ToString().TrimEnd('.');
        return stem.Length == 0 || stem is "." or ".." ? "job" : stem;
    }

    /// <summary>记录一次推送/拉取成功：该路径的当前版本已在两侧一致。清空校验指纹（新内容未校验）。
    /// 版本未变时不动 SyncedUtc、不置脏——周期比对会对每个一致文件调用它，不能因此每轮重写整个文件。</summary>
    public void Set(string relativePath, long size, DateTime mtimeUtc)
        => MarkSynced(relativePath, size, mtimeUtc, DateTime.UtcNow);

    /// <summary>
    /// 把两侧此刻一致的 (relativePath, size, mtimeUtc) 登记为「已同步」。peerSize/peerMtimeUtc 是对端此刻的版本，
    /// 为 null 表示与本地相同。同一版本重复确认不置脏（周期比对会对每个一致文件调用它）；只有「对端版本基线」
    /// 变化而本地版本没变时只更新基线，同步时刻与校验哈希都保留。
    /// </summary>
    public void MarkSynced(string relativePath, long size, DateTime mtimeUtc, DateTime syncedUtc,
        long? peerSize = null, DateTime? peerMtimeUtc = null)
    {
        lock (_lock)
        {
            var peer = (peerSize ?? size, peerMtimeUtc ?? mtimeUtc);
            var known = _map.TryGetValue(relativePath, out var cur);
            if (known && cur.Size == size && cur.MtimeUtc == mtimeUtc
                && _synced.TryGetValue(relativePath, out var t0) && t0 != default
                && PeerBaselineLocked(relativePath, cur) == peer)
            {
                return; // 同一版：台账已是最新
            }
            var newVersion = !known || cur.Size != size || cur.MtimeUtc != mtimeUtc;
            _map[relativePath] = (size, mtimeUtc);
            _synced.TryGetValue(relativePath, out var t);
            if (newVersion) _synced[relativePath] = syncedUtc; // 新版本：同步时刻属于这一版
            else if (t == default) _synced[relativePath] = syncedUtc;
            if (newVersion) _sha[relativePath] = null; // 新内容：旧校验哈希失效
            _peer[relativePath] = peer;
            _dirty = true;
            TrySaveThrottled();
        }
    }

    /// <summary>
    /// 对端同一文件上一次被确认时的版本（冲突判定用）：对端当前版本与它不同，说明对端这份在上次同步之后被改过。
    /// 台账无该文件时返回 null。
    /// </summary>
    public (long Size, DateTime MtimeUtc)? GetPeerBaseline(string relativePath)
    {
        lock (_lock)
        {
            return _map.TryGetValue(relativePath, out var cur) ? PeerBaselineLocked(relativePath, cur) : null;
        }
    }

    private (long Size, DateTime MtimeUtc) PeerBaselineLocked(string relativePath, (long Size, DateTime MtimeUtc) local) =>
        _peer.TryGetValue(relativePath, out var p) ? p : local;

    /// <summary>校验缓存：VerifyChecksum 校验通过时记录 (Size, mtime, SHA256)。</summary>
    public void SetVerified(string relativePath, long size, DateTime mtimeUtc, string sha256Hex,
        long? peerSize = null, DateTime? peerMtimeUtc = null)
    {
        lock (_lock)
        {
            var peer = (peerSize ?? size, peerMtimeUtc ?? mtimeUtc);
            var known = _map.TryGetValue(relativePath, out var cur);
            var unchanged = known && cur.Size == size && cur.MtimeUtc == mtimeUtc
                            && string.Equals(_sha.TryGetValue(relativePath, out var s) ? s : null, sha256Hex, StringComparison.OrdinalIgnoreCase)
                            && _synced.TryGetValue(relativePath, out var t0) && t0 != default
                            && PeerBaselineLocked(relativePath, cur) == peer;
            if (unchanged) return;
            var newVersion = !known || cur.Size != size || cur.MtimeUtc != mtimeUtc;
            _map[relativePath] = (size, mtimeUtc);
            _sha[relativePath] = sha256Hex;
            _peer[relativePath] = peer;
            _synced.TryGetValue(relativePath, out var t);
            if (newVersion || t == default) _synced[relativePath] = DateTime.UtcNow;
            _dirty = true;
            TrySaveThrottled();
        }
    }

    /// <summary>校验缓存命中判定：该路径存在校验哈希，且 (Size,mtime) 与给定值截秒一致。
    /// 命中=上轮校验结论对本版本仍有效（调用方可跳过双侧哈希）。语义取舍（注释披露）：
    /// 缓存模式下「元数据不变的内容位腐烂」不可检出（syncthing 默认扫描同款取舍）；
    /// 需要强校验的运维窗口可手工触发校验任务走全量路径。</summary>
    public bool VerifiedCacheHit(string relativePath, long size, DateTime mtimeUtc)
    {
        lock (_lock)
        {
            if (!_sha.TryGetValue(relativePath, out var sha) || string.IsNullOrEmpty(sha)) return false;
            return _map.TryGetValue(relativePath, out var fp)
                && fp.Size == size
                && TruncateToSecond(fp.MtimeUtc) == TruncateToSecond(mtimeUtc);
        }
    }

    private static DateTime TruncateToSecond(DateTime t) =>
        new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, t.Kind);

    /// <summary>移除文件记录（对端与本地都已不存在）。返回是否真的移除了条目。</summary>
    public bool Remove(string relativePath)
    {
        lock (_lock)
        {
            if (!_map.TryRemove(relativePath, out _)) return false;
            _sha.Remove(relativePath);
            _synced.Remove(relativePath);
            _peer.Remove(relativePath);
            _dirty = true;
            TrySaveThrottled();
            return true;
        }
    }

    /// <summary>该路径是否是本任务同步来的文件（台账有记录）。</summary>
    public bool IsSyncedFile(string relativePath)
    {
        lock (_lock) return _map.ContainsKey(relativePath);
    }

    /// <summary>该目录是否由本任务建立/确认过。根目录（空串）恒为已知。</summary>
    public bool IsSyncedDir(string relativePath)
    {
        if (relativePath.Length == 0) return true;
        lock (_lock) return _dirs.Contains(relativePath);
    }

    /// <summary>登记一个由本任务同步的目录（幂等）。</summary>
    public void MarkDir(string relativePath)
    {
        if (relativePath.Length == 0) return;
        lock (_lock)
        {
            if (!_dirs.Add(relativePath)) return;
            _dirty = true;
            TrySaveThrottled();
        }
    }

    /// <summary>
    /// 按两侧现状裁剪台账：本地与对端都没有的路径，其记录已无意义（目录整树删除、重命名后旧名、
    /// 风暴上卷丢弃的条目——只靠单文件删除事件移除会让台账随运行时间只增不减）。调用方须在两侧扫描
    /// 都完整时才调用，残缺清单会把仍然存在的路径当成已消失。
    /// </summary>
    public int Prune(ISet<string> liveLocalFiles, ISet<string> liveRemoteFiles,
        ISet<string> liveLocalDirs, ISet<string> liveRemoteDirs)
    {
        lock (_lock)
        {
            var removed = 0;
            foreach (var key in _map.Keys.ToList())
            {
                if (liveLocalFiles.Contains(key) || liveRemoteFiles.Contains(key)) continue;
                _map.TryRemove(key, out _);
                _sha.Remove(key);
                _synced.Remove(key);
                _peer.Remove(key);
                removed++;
            }
            foreach (var d in _dirs.ToList())
            {
                if (liveLocalDirs.Contains(d) || liveRemoteDirs.Contains(d)) continue;
                _dirs.Remove(d);
                removed++;
            }
            if (removed > 0)
            {
                _dirty = true;
                TrySaveThrottled();
            }
            return removed;
        }
    }

    /// <summary>立即落盘（任务停止/运行时销毁时调用；无脏变更则跳过）。</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            SaveNow();
        }
    }

    private void TrySaveThrottled()
    {
        if (!_dirty) return;
        if (DateTime.UtcNow - _lastSaveUtc < MinSaveInterval) return;
        SaveNow();
    }

    private void SaveNow()
    {
        try
        {
            var fmt = new StoreFile { JobId = _jobId, SourceDir = _sourceDir, SavedUtc = DateTime.UtcNow };
            foreach (var kv in _map)
            {
                fmt.Files[kv.Key] = new FingerprintEntry
                {
                    Size = kv.Value.Size,
                    MtimeUtc = kv.Value.MtimeUtc,
                    SyncedUtc = _synced.TryGetValue(kv.Key, out var t) ? t : default,
                    PeerSize = _peer.TryGetValue(kv.Key, out var pv) ? pv.Size : (long?)null,
                    PeerMtimeUtc = _peer.TryGetValue(kv.Key, out var pv2) ? pv2.MtimeUtc : (DateTime?)null,
                    Sha256 = _sha.TryGetValue(kv.Key, out var s) ? s : null
                };
            }
            fmt.Dirs = _dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(fmt, JsonOpts));
            FileCompat.MoveWithOverwrite(tmp, _path); // 原子替换：崩溃不留半截台账文件
            _dirty = false;
            _lastSaveUtc = DateTime.UtcNow;
        }
        catch
        {
            // 落盘失败不影响运行（内存态为准），下次写或 Flush 自愈
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var fmt = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_path), JsonOpts);
            if (fmt is null) return;
            // 文件里记的是别的任务（Id 清洗后撞名的两个任务共用一个文件名）：不能拿它的台账当自己的
            if (!string.Equals(fmt.JobId, _jobId, StringComparison.Ordinal)) return;
            // 同 Id 换绑源目录：旧台账与现目录无对应关系，作废重建（代价=多推一轮，安全方向）
            if (!string.Equals(fmt.SourceDir, _sourceDir, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var kv in fmt.Files)
            {
                _map[kv.Key] = (kv.Value.Size, kv.Value.MtimeUtc);
                _sha[kv.Key] = kv.Value.Sha256; // 旧版文件无该字段=全部 null=首轮补算（幂等收敛）
                // 旧版台账没有 SyncedUtc：记为文件落盘时刻，仅用于展示，不参与判定
                _synced[kv.Key] = kv.Value.SyncedUtc == default ? File.GetLastWriteTimeUtc(_path) : kv.Value.SyncedUtc;
                if (kv.Value.PeerSize is long ps && kv.Value.PeerMtimeUtc is { } pm) _peer[kv.Key] = (ps, pm);
            }
            if (fmt.Dirs is not null)
                foreach (var d in fmt.Dirs) _dirs.Add(d);
        }
        catch
        {
            // 台账文件损坏：按空处理（代价=重推一轮 + 首轮不删除，幂等自愈方向安全）
        }
    }

    private static string DefaultBaseDir() => Ha.Core.Support.ConfigStore.ConfigDirectory;

    /// <summary>台账文件形状（含归属校验头：JobId/SourceDir）。</summary>
    private sealed class StoreFile
    {
        public string JobId { get; set; } = "";
        public string SourceDir { get; set; } = "";
        public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
        public Dictionary<string, FingerprintEntry> Files { get; set; } = new();
        public List<string>? Dirs { get; set; }
    }
}
