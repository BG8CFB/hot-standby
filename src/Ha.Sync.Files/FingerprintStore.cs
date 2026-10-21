using System.Text.Json;
using Ha.Core.Support;

namespace Ha.Sync.Files;

/// <summary>指纹文件的一条记录（DTO：值元组不是可序列化形状，落盘专用）。</summary>
public sealed class FingerprintEntry
{
    public long Size { get; set; }
    public DateTime MtimeUtc { get; set; }
    /// <summary>VerifyChecksum 校验通过时的内容哈希（syncthing 扫描缓存对标）：
    /// null=未校验过。下轮 Size+mtime 未变时直接复用，跳过双侧全量 SHA256。
    /// Set（新版本推送）时必须置 null——防「同 size+mtime 但内容已变」的残留误判。</summary>
    public string? Sha256 { get; set; }
}

/// <summary>
/// 推送指纹持久化仓库（job 维度，JSON 文件，位于配置目录 filesync/ 子目录）。
/// 为什么持久化：对端 PUT 已保留源 mtime（X-HotHA-MTime），绝大多数情况周期比对天然幂等；
/// 指纹是第二道保险（对端文件被外部工具改写 mtime、跨文件系统的秒级精度差异等场景），
/// 且内存字典在服务重启后清零曾是真实缺陷——mtime 恰好不匹配时会整库重推。持久化后重启不重推。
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
    private readonly Dictionary<string, (long Size, DateTime MtimeUtc)> _map = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>校验缓存（与 _map 同键）：null=未校验。与 _map 分开存（值可独立失效）。</summary>
    private readonly Dictionary<string, string?> _sha = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _jobId;
    private readonly string _sourceDir;
    private readonly string _path;
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;

    /// <summary>只读视图（MirrorScanner 差集计算与 NeedsPush 消费）。</summary>
    public IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)> View => _map;

    /// <summary>
    /// 打开（或创建）job 的指纹仓库。baseDir 缺省解析到 HOTHA_CONFIG_DIR（缺省 %ProgramData%\HotHA）；
    /// 测试可显式传入隔离目录。job 换绑 SourceDir 时旧指纹作废（与现目录无对应关系）。
    /// </summary>
    public FingerprintStore(string jobId, string sourceDir, string? baseDir = null)
    {
        _jobId = jobId;
        _sourceDir = sourceDir;
        var dir = baseDir ?? DefaultBaseDir();
        _path = Path.Combine(dir, "filesync", jobId + ".fp.json");
        Load();
    }

    /// <summary>记录一次推送成功指纹（相对路径 → Size+mtimeUtc），限频落盘。
    /// 同时清空校验指纹（新内容未校验——Set 与 SetVerified 语义互斥防残留误判）。</summary>
    public void Set(string relativePath, long size, DateTime mtimeUtc)
    {
        lock (_lock)
        {
            _map[relativePath] = (size, mtimeUtc);
            _sha[relativePath] = null; // 推送的是新版本内容，旧校验哈希立即失效
            _dirty = true;
            TrySaveThrottled();
        }
    }

    /// <summary>校验缓存：VerifyChecksum 校验通过时记录 (Size, mtime, SHA256)。</summary>
    public void SetVerified(string relativePath, long size, DateTime mtimeUtc, string sha256Hex)
    {
        lock (_lock)
        {
            _map[relativePath] = (size, mtimeUtc);
            _sha[relativePath] = sha256Hex;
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

    /// <summary>移除指纹（对应文件已删除/需要重推），限频落盘。返回是否真的移除了条目。</summary>
    public bool Remove(string relativePath)
    {
        lock (_lock)
        {
            if (!_map.Remove(relativePath)) return false;
            _sha.Remove(relativePath);
            _dirty = true;
            TrySaveThrottled();
            return true;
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
                    Sha256 = _sha.TryGetValue(kv.Key, out var s) ? s : null
                };
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(fmt, JsonOpts));
            FileCompat.MoveWithOverwrite(tmp, _path); // 原子替换：崩溃不留半截指纹文件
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
            // 同 Id 换绑源目录：旧指纹与现目录无对应关系，作废重建（代价=多推一轮，安全方向）
            if (!string.Equals(fmt.SourceDir, _sourceDir, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var kv in fmt.Files)
            {
                _map[kv.Key] = (kv.Value.Size, kv.Value.MtimeUtc);
                _sha[kv.Key] = kv.Value.Sha256; // 旧版文件无该字段=全部 null=首轮补算（幂等收敛）
            }
        }
        catch
        {
            // 指纹文件损坏：按空处理（代价=重推一轮，幂等自愈方向安全）
        }
    }

    private static string DefaultBaseDir() =>
        Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");

    /// <summary>指纹文件形状（含归属校验头：JobId/SourceDir）。</summary>
    private sealed class StoreFile
    {
        public string JobId { get; set; } = "";
        public string SourceDir { get; set; } = "";
        public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
        public Dictionary<string, FingerprintEntry> Files { get; set; } = new();
    }
}
