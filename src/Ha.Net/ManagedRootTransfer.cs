using Ha.Core.Contracts;

namespace Ha.Net.Transfer;

/// <summary>
/// 受管根包装（文件同步专用）：把本任务在对端的受管根目录随每个请求申报给对端（root 查询参数），
/// 让对端落盘 / 读取前的重解析点防线真正生效。
/// 防的是：对备机同步目录有写权限的低权账户用 <c>mklink /J</c>（不需要特权）在目录里放一个目录联接，
/// 指向同步目录之外——主节点推送 <c>DestDir\联接\x</c>、mkdir、DELETE 时，若请求不带受管根，
/// 对端服务（SYSTEM）会顺着联接把文件写到或删到同步根之外。本机扫描侧的检查管不到这条路：
/// 主推写入由对端服务直接落盘，不经过备机的 Provider。
///
/// 包装后的通道同时实现 <see cref="IEnhancedSyncTransfer"/>：底层通道支持增强能力（分块 / 断点续传 / 哈希）时转给底层，
/// 不支持（旧版本对端、测试替身）时退回基础方法——调用方「能用增强就用、不能用就退回」的写法保持不变。
/// <see cref="IPeerMoveTransfer"/> / <see cref="IPeerDiskSpaceTransfer"/> 同理：底层通道支持才可用；
/// 不支持时改名抛 NotSupportedException（调用方退回「下载到本机再传回对端」），空间查询返回 null（调用方不做预检）。
/// </summary>
public sealed class ManagedRootTransfer : ISyncTransfer, IEnhancedSyncTransfer, IPeerMoveTransfer, IPeerDiskSpaceTransfer
{
    private readonly ISyncTransfer _inner;
    private readonly TransferClient? _http;
    private readonly IEnhancedSyncTransfer? _enhanced;
    private readonly IPeerMoveTransfer? _move;
    private readonly IPeerDiskSpaceTransfer? _disk;
    private readonly string _root;

    /// <summary>managedRoot 须是对端机器上的绝对路径；inner 通常取自 SyncRuntime.Transfer。</summary>
    public ManagedRootTransfer(ISyncTransfer inner, string managedRoot)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (string.IsNullOrWhiteSpace(managedRoot)) throw new ArgumentException("受管根不能为空", nameof(managedRoot));
        _root = managedRoot;
        // 只有真实的 HTTP 通道能申报受管根；其它实现（测试替身）按原样转发
        _http = inner as TransferClient;
        _enhanced = inner as IEnhancedSyncTransfer;
        _move = inner as IPeerMoveTransfer;
        _disk = inner as IPeerDiskSpaceTransfer;
    }

    public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) =>
        _http is not null ? _http.OpenReadUnderRootAsync(remotePath, _root, ct) : _inner.OpenReadFromPeerAsync(remotePath, ct);

    public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct) =>
        _http is not null ? _http.PushToPeerUnderRootAsync(localPath, remotePath, _root, ct) : _inner.PushToPeerAsync(localPath, remotePath, ct);

    public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct) =>
        _http is not null ? _http.StatUnderRootAsync(remotePath, _root, ct) : _inner.StatOnPeerAsync(remotePath, ct);

    public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) =>
        _http is not null ? _http.ListUnderRootAsync(remoteDir, _root, ct) : _inner.ListOnPeerAsync(remoteDir, ct);

    public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct) =>
        _http is not null ? _http.DeleteUnderRootAsync(remotePath, _root, ct) : _inner.DeleteOnPeerAsync(remotePath, ct);

    public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct) =>
        _http is not null ? _http.MkdirUnderRootAsync(remoteDir, _root, ct) : _inner.MkdirOnPeerAsync(remoteDir, ct);

    public Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
        Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
        long resumeFrom = 0) =>
        _http is not null
            ? _http.PushStreamUnderRootAsync(localPath, remotePath, chunkBytes, chunkGate, sourceMtimeUtc, sendChecksum, ct, resumeFrom, _root)
            // 底层支持增强能力但不是 HTTP 通道（测试替身等）：原样转给它的增强方法
            : _enhanced is not null
                ? _enhanced.PushStreamToPeerAsync(localPath, remotePath, chunkBytes, chunkGate, sourceMtimeUtc, sendChecksum, ct, resumeFrom)
                // 底层不支持增强能力：退回基础推送（与调用方原先「不是增强通道就走基础方法」等价）
                : PushToPeerAsync(localPath, remotePath, ct);

    public Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct) =>
        _http is not null ? _http.GetPeerSha256UnderRootAsync(remotePath, _root, ct)
        : _enhanced is not null ? _enhanced.GetPeerSha256Async(remotePath, ct)
        : Task.FromResult<string?>(null);

    public Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct) =>
        _http is not null ? _http.GetPeerPartStatUnderRootAsync(remotePath, _root, ct)
        : _enhanced is not null ? _enhanced.GetPeerPartStatAsync(remotePath, ct)
        : Task.FromResult<PeerPartStat?>(null);

    public Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct) =>
        _enhanced is not null
            ? _enhanced.DeleteDirOnPeerAsync(remotePath, managedRoot, ct)
            : _http is not null
                ? _http.DeleteDirOnPeerAsync(remotePath, managedRoot, ct)
                : DeleteOnPeerAsync(remotePath, ct);

    public Task MoveOnPeerAsync(string remoteFrom, string remoteTo, CancellationToken ct) =>
        _http is not null
            ? _http.MoveUnderRootAsync(remoteFrom, remoteTo, _root, ct)
            : _move is not null
                ? _move.MoveOnPeerAsync(remoteFrom, remoteTo, ct)
                : throw new NotSupportedException("底层通道不支持对端改名");

    public Task<PeerDiskSpace?> GetPeerDiskSpaceAsync(string remoteDir, CancellationToken ct) =>
        _http is not null
            ? _http.GetPeerDiskSpaceUnderRootAsync(remoteDir, _root, ct)
            : _disk is not null
                ? _disk.GetPeerDiskSpaceAsync(remoteDir, ct)
                : Task.FromResult<PeerDiskSpace?>(null);
}
