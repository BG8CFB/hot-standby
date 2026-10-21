using System.IO;
using System.Text.Json;

namespace Ha.Gui.Services;

/// <summary>
/// 控制台（GUI）本地偏好持久化：与集群配置（%ProgramData%\HotHA\cluster.json，服务侧事实）分离，
/// 只存 GUI 自身行为参数。文件=%LocalAppData%\HotHA\gui.json，损坏/缺失一律回默认值（不弹窗阻塞启动）。
/// 轮询间隔与消息保留条数两项可持久化（在「选项」里修改）；重连间隔不设——
/// HotHA 轮询即重连（每次 Poll 都是独立管道连接，失败自然计入离线提示），单设参数无真实语义。
/// </summary>
public sealed class GuiSettings
{
    /// <summary>状态轮询周期（秒），即连接状态信息的刷新间隔。范围 1~10，默认 2。</summary>
    public int PollSeconds { get; set; } = 2;

    /// <summary>在线消息区保留条数上限。范围 50~1000，默认 200。</summary>
    public int MessageLimit { get; set; } = 200;

    private static readonly object Gate = new();
    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HotHA", "gui.json");

    public static GuiSettings Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(SettingsPath)) return new GuiSettings();
                var s = JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(SettingsPath));
                if (s is null) return new GuiSettings();
                s.PollSeconds = Math.Max(1, Math.Min(10, s.PollSeconds));
                // 10000=「不限制」哨兵（OptionsDialog 落盘约定）：clamp 时须原样保留，否则重启后退化为 1000 条
                s.MessageLimit = s.MessageLimit >= 10000 ? 10000 : Math.Max(50, Math.Min(1000, s.MessageLimit));
                return s;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                GuiLocalLog.Warn($"读取 GUI 设置失败，使用默认值：{ex.Message}");
                return new GuiSettings();
            }
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                GuiLocalLog.Warn($"保存 GUI 设置失败：{ex.Message}");
            }
        }
    }
}
