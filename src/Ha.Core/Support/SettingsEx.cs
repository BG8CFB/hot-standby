namespace Ha.Core.Support;

/// <summary>
/// Settings 字典大小写不敏感读取。
/// 背景：GUI 向导写 camelCase 键（host/port/binDir…），Provider 常量可能是 PascalCase；
/// Dictionary 默认键匹配大小写敏感，跨模块协作必须统一走本扩展，避免键名大小写漂移造成「配置丢失」。
/// </summary>
public static class SettingsEx
{
    /// <summary>大小写不敏感取值；不存在返回 fallback（默认空串）。</summary>
    public static string Get(this IReadOnlyDictionary<string, string> settings, string key, string? fallback = null)
    {
        foreach (var kv in settings)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }
        return fallback ?? "";
    }

    /// <summary>大小写不敏感取 int 值；不存在或解析失败返回 fallback。</summary>
    public static int GetInt(this IReadOnlyDictionary<string, string> settings, string key, int fallback)
    {
        var raw = Get(settings, key);
        return int.TryParse(raw, out var v) ? v : fallback;
    }

    /// <summary>大小写不敏感取 bool 值（"true"/"1"/"yes" 为真）；不存在返回 fallback。</summary>
    public static bool GetBool(this IReadOnlyDictionary<string, string> settings, string key, bool fallback)
    {
        var raw = Get(settings, key).Trim().ToLowerInvariant();
        if (raw.Length == 0) return fallback;
        return raw is "true" or "1" or "yes" or "on";
    }
}
