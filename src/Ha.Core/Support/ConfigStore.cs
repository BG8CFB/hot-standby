using System.Text;
using System.Text.Json;
using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>配置读取结果：区分「没有配置」「有配置但读不了（损坏 / 访问被拒绝 / IO 错误）」与「读到了但需人知道」。</summary>
public sealed class ConfigLoadResult
{
    private ConfigLoadResult(string path, ClusterConfig? config, bool fileExists, string? error, string? warning,
        bool recovered, bool corrupt)
    {
        Path = path;
        Config = config;
        FileExists = fileExists;
        Error = error;
        Warning = warning;
        RecoveredFromTemp = recovered;
        Corrupt = corrupt;
    }

    public string Path { get; }
    public ClusterConfig? Config { get; }
    /// <summary>主配置文件是否存在。RecoveredFromTemp=true 时为 false：主文件缺失，内容来自临时文件。</summary>
    public bool FileExists { get; }
    /// <summary>读取失败的人读原因（JSON 解析失败含行列位置 / 访问被拒绝 / IO 错误）；null=读取成功或文件不存在。</summary>
    public string? Error { get; }
    /// <summary>读取成功但需要人知道的事（从临时文件回退读取）。</summary>
    public string? Warning { get; }
    public bool RecoveredFromTemp { get; }
    /// <summary>文件在位但 JSON 不可解析。下次 Save 会先把它改名备份，不会直接覆盖。</summary>
    public bool Corrupt { get; }

    internal static ConfigLoadResult NotFound(string path) => new(path, null, false, null, null, false, false);
    internal static ConfigLoadResult Ok(string path, ClusterConfig config) => new(path, config, true, null, null, false, false);
    internal static ConfigLoadResult Recovered(string path, ClusterConfig config, string warning) => new(path, config, false, null, warning, true, false);
    internal static ConfigLoadResult Failed(string path, string error, bool corrupt) => new(path, null, true, error, null, false, corrupt);
}

/// <summary>集群配置读写（JSON，两节点各持一份，向导保证一致）。</summary>
public static class ConfigStore
{
    /// <summary>Save 写 PascalCase，但向导/脚本/手改可能写 camelCase，宽容读取避免静默丢字段。</summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 配置根目录。HOTHA_CONFIG_DIR 可覆盖（测试隔离 / 便携部署）；缺省 %ProgramData%\HotHA。
    /// 这是全仓唯一的解析入口：空白值一律视为未设置——此前各模块各写一遍，变量被设成空串时
    /// 配置按默认目录、节点状态与台账却落到「当前目录」（服务下是 System32）。
    /// </summary>
    public static string ConfigDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
            return string.IsNullOrWhiteSpace(overrideDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA")
                : overrideDir!;
        }
    }

    public static string DefaultPath => Path.Combine(ConfigDirectory, "cluster.json");

    /// <summary>读取配置；文件不存在、损坏、不可读均返回 null（不抛）。需要区分原因时用 Load。
    /// 读后经 ConfigMigrator 归一并升版：
    /// 读取方永远拿到当前版形态且不含 null 子对象的配置。
    /// 主配置文件（默认路径）读取异常时向服务日志留一条 WARN/ERROR——否则「配置损坏」会被当成「未配置」
    /// 静默吞掉，用户按提示重跑向导就把原配置覆盖了。同一状态只记一次，状态变化（修好/再次损坏）才再记。</summary>
    public static ClusterConfig? TryLoad(string? path = null)
    {
        var result = Load(path);
        if (IsDefaultPath(result.Path))
            NoteState(result.Path, result.Error ?? result.Warning, isError: result.Error is not null);
        return result.Config;
    }

    /// <summary>带原因的读取入口：Error 给出损坏位置或访问被拒绝，RecoveredFromTemp 标记从临时文件回退。
    /// 不抛（锁等待超时与 IO 错误同样落在 Error 里）。</summary>
    public static ConfigLoadResult Load(string? path = null)
    {
        var p = path ?? DefaultPath;
        // 持写锁读取：读者的句柄若恰好跨过写者的「替换正式文件」，写者会因共享冲突失败（GUI 报未保存、配置同步回 500）
        AtomicFile.WriteLockLease lease;
        try
        {
            lease = AtomicFile.AcquireWriteLock();
        }
        catch (IOException ex)
        {
            return ConfigLoadResult.Failed(p, $"读取配置失败：{ex.Message}（{p}）", corrupt: false);
        }
        using (lease)
        {
            return ReadUnderLock(p);
        }
    }

    /// <summary>锁内读取：先开主文件（对硬化后的配置目录，无权访问与「不存在」在 File.Exists 上无法区分），
    /// 主文件缺失再找写入中断遗留的完整临时文件。</summary>
    private static ConfigLoadResult ReadUnderLock(string p)
    {
        string text;
        try
        {
            // File.ReadAllText 会识别并剥掉 UTF-8 BOM（PowerShell 5.1 的 Out-File -Encoding utf8 带 BOM，直接喂给 STJ 不接受）
            text = File.ReadAllText(p);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                                    or ArgumentException or NotSupportedException)
        {
            // 路径不存在（或不是合法路径）：等同「没有配置」。主文件缺失而临时文件完整可解析时——写入在
            // 「替换正式文件」之前被中断——回退读取，不报「未配置」
            if (AtomicFile.TryRecoverText(p, IsCompleteConfig, out var recoveredText, out var source)
                && Parse(recoveredText, out _) is { } recovered)
            {
                return ConfigLoadResult.Recovered(p, recovered,
                    $"主配置文件 {p} 不存在，已从写入中断遗留的临时文件 {Path.GetFileName(source)} 回退读取；下次保存会重建正式文件");
            }
            return ConfigLoadResult.NotFound(p);
        }
        catch (UnauthorizedAccessException)
        {
            return ConfigLoadResult.Failed(p,
                $"读取配置被拒绝（访问被拒绝）：{p}——配置目录仅 SYSTEM 与管理员可访问，请以管理员身份运行", corrupt: false);
        }
        catch (IOException ex)
        {
            return ConfigLoadResult.Failed(p, $"读取配置失败：{ex.Message}（{p}）", corrupt: false);
        }

        var cfg = Parse(text, out var error);
        return cfg is null
            ? ConfigLoadResult.Failed(p, $"{error}（{p}）", corrupt: true)
            : ConfigLoadResult.Ok(p, cfg);
    }

    private static bool IsCompleteConfig(string text) => Parse(text, out _) is not null;

    /// <summary>反序列化 + 迁移归一。失败返回 null 并给出含位置信息的原因（JsonException 的 Message 自带行号与字节偏移）。</summary>
    internal static ClusterConfig? Parse(string text, out string? error)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ClusterConfig>(text, JsonOpts);
            if (cfg is null)
            {
                error = "配置文件内容为 JSON null";
                return null;
            }
            // 判据与 ConfigMigrator 的注释保持一致：「无 Version 字段」才是 v0 最早形态。
            // 模型的 Version 默认值是当前版本号，缺字段的旧文件若不做这一步标记，永远不会被迁移
            if (!HasVersionField(text)) cfg.Version = 0;
            var migrated = ConfigMigrator.Migrate(cfg);
            error = null;
            return migrated;
        }
        catch (JsonException ex)
        {
            error = $"配置文件损坏，无法解析：{ex.Message}";
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or OverflowException or FormatException)
        {
            // 字段类型不符等反序列化期错误同样属于文件损坏
            error = $"配置文件损坏，字段类型不符：{ex.Message}";
            return null;
        }
    }

    private static bool HasVersionField(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in doc.RootElement.EnumerateObject())
                if (string.Equals(property.Name, "Version", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch (JsonException)
        {
            return true; // 解析失败由反序列化报错，此处不误判为「无 Version」
        }
    }

    /// <summary>保存配置。目标文件在位但不可解析时先改名为 cluster.json.corrupt-&lt;时间戳&gt; 备份再写——
    /// 损坏的文件里往往还有全部任务与密码，直接覆盖即不可恢复。</summary>
    public static void Save(ClusterConfig cfg, string? path = null)
    {
        var p = path ?? cfg.ConfigPath;
        if (string.IsNullOrEmpty(p)) p = DefaultPath;
        // 保存即落当前版本号（升级安装后首次 config.save 即完成 cluster.json 的版本推进）
        cfg.Version = ClusterConfig.CurrentVersion;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cfg, JsonOpts));
        var dir = Path.GetDirectoryName(p);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (AtomicFile.AcquireWriteLock())
        {
            BackupCorruptTarget(p);
            // 特权进程（服务 / 提权 GUI）写出的配置带明文数据库密码：文件自身收紧为仅 SYSTEM 与管理员。
            // 非特权进程（开发/测试直跑）不收紧，否则它写完就读不回自己的配置
            AtomicFile.WriteUnderLock(p, bytes, protect: SecureDirectory.IsPrivilegedProcess);
        }
    }

    /// <summary>含明文凭据的导出文件落盘（对端配置导出 / 配置备份）：内容与 Save 相同，但文件 DACL 无条件收紧——
    /// 导出目标可能在桌面、System32 等标准用户可读的目录。调用方自身若非特权，仍保留对自己的访问。</summary>
    public static void SaveSecretFile(ClusterConfig cfg, string path)
    {
        cfg.Version = ClusterConfig.CurrentVersion;
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cfg, JsonOpts)), protect: true);
    }

    /// <summary>
    /// 去掉配置文本里「能以服务身份执行命令」与「携带凭据」的部分：事件钩子整段清空、残留的配对 Token 清空，
    /// 其余配置原样保留。用于所有者不受信的配置文件（内容可能由低权账户准备）。
    /// 返回改写后的 JSON；没有需要去掉的内容时返回原文；文本不是合法的配置 JSON 时返回 null（调用方不要动它）。
    /// </summary>
    public static string? StripDangerousSections(string json)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ClusterConfig>(json, JsonOpts);
            if (cfg is null) return null;
            var changed = false;
            if (cfg.EventHooks.Count > 0) { cfg.EventHooks = new List<EventHookConfig>(); changed = true; }
            if (!string.IsNullOrEmpty(cfg.PairingToken)) { cfg.PairingToken = null; changed = true; }
            return changed ? JsonSerializer.Serialize(cfg, JsonOpts) : json;
        }
        catch (JsonException) { return null; }
    }

    private static void BackupCorruptTarget(string p)
    {
        string text;
        try { text = File.ReadAllText(p); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        catch (IOException) { return; } // 被别的程序占着读不了：无法判断，按不损坏处理，交给后续写入报错
        if (Parse(text, out _) is not null) return;

        var backup = p + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        for (var n = 1; File.Exists(backup); n++) backup = p + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + n;
        File.Move(p, backup);
    }

    private static readonly Dictionary<string, string> NotedStates = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsDefaultPath(string p)
    {
        try { return string.Equals(Path.GetFullPath(p), Path.GetFullPath(DefaultPath), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>按「状态变化」留痕：同一份错误/告警只记一次；恢复正常不记但重置状态，同样的损坏再次出现时会再记。</summary>
    private static void NoteState(string path, string? state, bool isError)
    {
        var key = state ?? "";
        lock (NotedStates)
        {
            if (NotedStates.TryGetValue(path, out var previous) && previous == key) return;
            NotedStates[path] = key;
        }
        if (key.Length == 0) return;
        try
        {
            var now = DateTime.Now;
            var logDir = Path.Combine(Path.GetDirectoryName(path)!, "logs");
            Directory.CreateDirectory(logDir);
            // 与服务双写同一文件、同一行格式；日志目录不可写（非提权进程）时静默放弃
            File.AppendAllText(Path.Combine(logDir, $"hotha-{now:yyyyMMdd}.log"),
                $"{now:HH:mm:ss.fff} [{(isError ? "ERROR" : "WARN")}] {key}\r\n");
        }
        catch
        {
            // 留痕失败不影响读取结果
        }
    }
}

/// <summary>配置对象的深拷贝（JSON 往返）：公共属性全量复制，不与源共享任何子对象引用。</summary>
internal static class ConfigDeepCopy
{
    internal static ClusterConfig Clone(ClusterConfig cfg) =>
        JsonSerializer.Deserialize<ClusterConfig>(JsonSerializer.Serialize(cfg, ConfigStore.JsonOpts), ConfigStore.JsonOpts)!;
}

/// <summary>
/// 配置版本迁移器：
/// TryLoad 后逐版归一化到 CurrentVersion。规则——只升不降（未来版本配置在旧程序上保持原样，
/// 由新版程序处理）；迁移幂等（重复调用无副作用）；无 Version 字段的最早形态由读取侧标记为 Version=0
/// （模型默认值是当前版本号，缺字段的旧文件无从靠默认值识别）。
/// 迁移不落盘：保存路径（Save 统一推进 Version）与运行时读取（每次 TryLoad 都迁移）双通道生效。
/// </summary>
public static class ConfigMigrator
{
    public static ClusterConfig Migrate(ClusterConfig cfg)
    {
        // null 子对象与集合归一为空对象/空列表：rawop、导入、对端推送、手改都可能写出显式 null，
        // 引擎对 null 的 Failback/AppMonitor/SyncJobs/ExtraLinks 会每循环 NRE 一次
        ConfigValidator.Normalize(cfg);

        // v0（无 Version 字段的最早形态）→ v1：PreventAutoFallback 布尔 → Failback.Policy 归一。
        // v0 时代 Failback 对象尚不存在（反序列化填充的是默认值），Policy 一律按旧布尔位重建；
        // 读取侧 IsAutoEffective 仍双通道兼容，迁移保证快照/导出/二次序列化后口径一致
        if (cfg.Version < 1)
        {
            cfg.Failback.Policy = cfg.Vip.PreventAutoFallback ? "Manual" : "Auto";
            cfg.Version = 1;
        }
        // 后续版本迁移按版本号递增追加：if (cfg.Version < 2) { ...; cfg.Version = 2; }

        // 配置修订号基线化（P1#8 配置跨节点同步）：0=同步机制上线前的存量配置。真实配置（已配对
        // 或有任务）基线化为 1，使双方存量分叉能被首推收敛（同号时按节点名决胜）；全新/未配对
        // 配置保持 0（首个 config.save 会赋 1）。内存态推进，下次 Save 自然落盘
        if (cfg.ConfigRevision == 0 &&
            (!string.IsNullOrEmpty(cfg.Self?.PeerAddress) || !string.IsNullOrEmpty(cfg.Peer?.PeerAddress)
             || (cfg.SyncJobs?.Count ?? 0) > 0))
            cfg.ConfigRevision = 1;
        return cfg;
    }
}

public static class ClusterConfigDefaults
{
    /// <summary>新集群默认配置（向导起点）。</summary>
    public static ClusterConfig CreateDefault() => new()
    {
        Version = ClusterConfig.CurrentVersion,
        Name = "ha-cluster",
        PreferPrimary = true
    };
}
