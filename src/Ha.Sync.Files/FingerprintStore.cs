using System.Text.Json;

namespace Ha.Sync.Files;

/// <summary>指纹文件的一条记录（DTO：值元组不是可序列化形状，落盘专用）。</summary>
public sealed class FingerprintEntry
{
    public long Size { get; set; }
    public DateTime MtimeUtc { get; set; }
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

    /// <summary>记录一次推送成功指纹（相对路径 → Size+mtimeUtc），限频落盘。</summary>
    public void Set(string relativePath, long size, DateTime mtimeUtc)
    {
        lock (_lock)
        {
            _map[relativePath] = (size, mtimeUtc);
            _dirty = true;
            TrySaveThrottled();
        }
    }

    /// <summary>移除指纹（对应文件已删除/需要重推），限频落盘。返回是否真的移除了条目。</summary>
    public bool Remove(string relativePath)
    {
        lock (_lock)
        {
            if (!_map.Remove(relativePath)) return false;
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
                fmt.Files[kv.Key] = new FingerprintEntry { Size = kv.Value.Size, MtimeUtc = kv.Value.MtimeUtc };
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(fmt, JsonOpts));
            File.Move(tmp, _path, overwrite: true); // 原子替换：崩溃不留半截指纹文件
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
                _map[kv.Key] = (kv.Value.Size, kv.Value.MtimeUtc);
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
