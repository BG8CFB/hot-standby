using System.Text.Json;
using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>集群配置读写（JSON，两节点各持一份，向导保证一致）。</summary>
public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        // 大小写不敏感：Save 写 PascalCase，但向导/脚本/手改可能写 camelCase，宽容读取避免静默丢字段
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string DefaultPath
    {
        get
        {
            // HOTHA_CONFIG_DIR：测试/便携部署覆盖配置目录（缺省 %ProgramData%\HotHA）
            var overrideDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
            var dir = string.IsNullOrWhiteSpace(overrideDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA")
                : overrideDir!;
            return Path.Combine(dir, "cluster.json");
        }
    }

    /// <summary>读取配置；文件不存在或损坏时返回 null（不抛）。
    /// 读后经 ConfigMigrator 升版：
    /// 旧版字段归一化在此集中进行，读取方永远拿到 CurrentVersion 形态。</summary>
    public static ClusterConfig? TryLoad(string? path = null)
    {
        var p = path ?? DefaultPath;
        if (!File.Exists(p)) return null;
        try
        {
            // 剥 UTF-8 BOM：PowerShell 5.1 的 Out-File -Encoding utf8 带 BOM，STJ 不接受
            var text = File.ReadAllText(p);
            var cfg = JsonSerializer.Deserialize<ClusterConfig>(text, JsonOpts);
            return cfg is null ? null : ConfigMigrator.Migrate(cfg);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(ClusterConfig cfg, string? path = null)
    {
        var p = path ?? cfg.ConfigPath;
        if (string.IsNullOrEmpty(p)) p = DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        // 保存即落当前版本号（升级安装后首次 config.save 即完成 cluster.json 的版本推进）
        cfg.Version = ClusterConfig.CurrentVersion;
        // 原子写：先写临时文件再替换，防断电半截配置
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        FileCompat.MoveWithOverwrite(tmp, p);
    }
}

/// <summary>
/// 配置版本迁移器：
/// TryLoad 后逐版归一化到 CurrentVersion。规则——只升不降（未来版本配置在旧程序上保持原样，
/// 由新版程序处理）；迁移幂等（重复调用无副作用）；未知旧版本（Version=0/缺失）按 v1 前形态处理。
/// 迁移不落盘：保存路径（Save 统一推进 Version）与运行时读取（每次 TryLoad 都迁移）双通道生效。
/// </summary>
public static class ConfigMigrator
{
    public static ClusterConfig Migrate(ClusterConfig cfg)
    {
        // v0（无 Version 字段的最早形态）→ v1：PreventAutoFallback 布尔 → Failback.Policy 归一。
        // v0 时代 Failback 对象尚不存在（反序列化填充的是默认值），Policy 一律按旧布尔位重建；
        // 读取侧 IsAutoEffective 仍双通道兼容，迁移保证快照/导出/二次序列化后口径一致
        if (cfg.Version < 1)
        {
            cfg.Failback ??= new FailbackConfig();
            cfg.Failback.Policy = cfg.Vip is not null && !cfg.Vip.PreventAutoFallback ? "Auto" : "Manual";
            cfg.Version = 1;
        }
        // 后续版本迁移按版本号递增追加：if (cfg.Version < 2) { ...; cfg.Version = 2; }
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
