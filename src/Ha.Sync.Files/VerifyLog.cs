namespace Ha.Sync.Files;

/// <summary>
/// 校验日志：每次全量比对追加一条结构化记录
/// 到 {configDir}\logs\verify-{jobId}.log——起止/耗时/两侧规模/差异处置统计，供事后审计
/// 「这一轮校验动了哪些数据面」。编码 UTF-8 无 BOM（与 Agent 主日志同口径）；超 5MB 轮转为 .old。
/// 设计边界：日志写失败绝不影响同步主流程（catch 静默）；单文件锁防多任务并发追加交错。
/// </summary>
internal static class VerifyLog
{
    private const long RotateBytes = 5 * 1024 * 1024;
    private static readonly object Gate = new();

    public static void Append(string? baseDir, string jobId, string message)
    {
        try
        {
            var root = baseDir
                ?? Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"verify-{Sanitize(jobId)}.log");
            lock (Gate)
            {
                RotateIfLarge(path);
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n",
                    new System.Text.UTF8Encoding(false));
            }
        }
        catch
        {
            // 校验日志属旁路观测面：磁盘满/权限问题不允许反过来打断同步本体
        }
    }

    private static string Sanitize(string jobId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = jobId.ToCharArray().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var name = new string(chars).TrimEnd('.');
        return name.Length == 0 ? "job" : name;
    }

    private static void RotateIfLarge(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            if (new FileInfo(path).Length < RotateBytes) return;
            var old = path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        catch
        {
            // 轮转失败继续追加（文件略超阈值无碍）
        }
    }
}
