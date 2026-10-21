namespace Ha.Sync.Files;

/// <summary>
/// 磁盘空间双阈值检查：
/// 警告阈值 = 状态标注 + 事件（人工可感知的提前量）；断开阈值 = 跳过本轮同步
/// （目标盘写满会撕裂镜像一致性、源盘溢出会拖垮业务盘——宁停不破坏）。
/// 仅检查本地侧盘（推送模式=源盘，拉取模式=本地目标盘）；对端盘检查需协议扩展，属诚实边界（未做）。
/// 检查异常（盘不就绪/权限）一律 Ok——阈值保护不得成为新的故障源。
/// </summary>
public static class DiskSpaceGuard
{
    public enum Level
    {
        /// <summary>空间充足（或检查不可用/阈值未配置——不阻断）。</summary>
        Ok = 0,
        /// <summary>已达警告阈值：可继续同步，状态标注提醒。</summary>
        Warn = 1,
        /// <summary>已达断开阈值：跳过本轮同步，任务状态置错误。</summary>
        Stop = 2
    }

    /// <summary>检查 dir 所在盘的已用百分比。desc 恒填充为可读描述（事件/状态文案直接用）。</summary>
    public static Level Check(string dir, int warnPercent, int stopPercent, out string desc)
    {
        desc = "";
        if (warnPercent <= 0 || stopPercent <= 0) return Level.Ok;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return Level.Ok;
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.TotalSize <= 0) return Level.Ok;
            var usedPercent = 100 - (int)(100.0 * drive.AvailableFreeSpace / drive.TotalSize);
            desc = $"磁盘 {drive.Name} 已用 {usedPercent}%（剩余 {drive.AvailableFreeSpace / 1024 / 1024} MB）";
            if (usedPercent >= stopPercent) return Level.Stop;
            if (usedPercent >= warnPercent) return Level.Warn;
            return Level.Ok;
        }
        catch
        {
            return Level.Ok;
        }
    }
}
