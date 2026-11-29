namespace Ha.Core.Contracts;

/// <summary>
/// 跨节点文件传输通道（引擎在启动时通过 HTTP 实现，端口默认 5391，Token 鉴权）。
/// 用途：SQL Server 初始种子（备份文件搬运）、文件同步（主推备/备拉主）。
/// 约定：remotePath 一律为对方机器上的绝对路径。
/// </summary>
public interface ISyncTransfer
{
    /// <summary>从对端读取一个文件的流。对端没有该文件（HTTP 404）抛 HttpRequestException；对端在发送中途失联
    /// （一次读取长时间没有进展）抛 TimeoutException；调用方取消抛 OperationCanceledException。</summary>
    Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct);

    /// <summary>把本地文件推送到对端目标路径（对端原子写：临时文件+替换）。</summary>
    Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct);

    /// <summary>查询对端文件是否存在及最后写入时间与大小（不存在返回 null）。</summary>
    Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct);

    /// <summary>列出对端目录下的一层子项。目录不存在或不可枚举（HTTP 404 等）抛异常，不返回「空目录」——
    /// 调用方必须把这种情况当作清单不完整，而不是「对端什么都没有」。</summary>
    Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct);

    /// <summary>删除对端文件。</summary>
    Task DeleteOnPeerAsync(string remotePath, CancellationToken ct);

    /// <summary>在对端创建目录（递归）。</summary>
    Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct);
}

public sealed record RemoteFileInfo(string FullPath, bool IsDirectory, long Size, DateTime LastWriteTimeUtc)
{
    /// <summary>
    /// 该条目是重解析点（目录联接 / 符号链接 / 云文件占位符）。由 /list 回报；调用方据此不展开它——
    /// 展开一个目录联接会走到同步根之外，且接收端对穿过重解析点的列举回 400，清单会因此恒不完整。
    /// 旧版本对端的清单没有这个字段：保持 false（维持旧行为）。
    /// </summary>
    public bool IsReparsePoint { get; init; }
}

/// <summary>
/// Provider 运行时环境（引擎启动时注入，ambient 模式）。
/// Provider 不得假设它非空（单元测试/CLI 环境可能为空），用前判空并给出可读错误。
/// </summary>
public static class SyncRuntime
{
    /// <summary>跨节点传输通道；引擎启动后可用。</summary>
    public static ISyncTransfer? Transfer { get; private set; }

    /// <summary>对端心跳地址（同步直连地址可能不同，各 Provider 自行决定用哪个）。</summary>
    public static string? PeerAddress { get; private set; }

    /// <summary>本节点名。</summary>
    public static string? SelfName { get; private set; }

    public static void Configure(ISyncTransfer? transfer, string? peerAddress, string? selfName)
    {
        Transfer = transfer;
        PeerAddress = peerAddress;
        SelfName = selfName;
    }
}
