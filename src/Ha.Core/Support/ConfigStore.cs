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

    /// <summary>读取配置；文件不存在或损坏时返回 null（不抛）。</summary>
    public static ClusterConfig? TryLoad(string? path = null)
    {
        var p = path ?? DefaultPath;
        if (!File.Exists(p)) return null;
        try
        {
            // 剥 UTF-8 BOM：PowerShell 5.1 的 Out-File -Encoding utf8 带 BOM，STJ 不接受
            var text = File.ReadAllText(p);
            return JsonSerializer.Deserialize<ClusterConfig>(text, JsonOpts);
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
        // 原子写：先写临时文件再替换，防断电半截配置
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        File.Move(tmp, p, overwrite: true);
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
