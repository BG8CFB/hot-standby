using System.Collections.Concurrent;
using System.Text;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Ha.Sync.Files;

namespace Ha.Tests;

/// <summary>
/// 文件同步回归测试的共用假对端与工具（FileSyncRegress* 用）。字典充当对端文件系统并记录每一次调用，
/// 可按需注入：根目录/子目录列举失败、列举挂起（无视取消）、半成品状态、指定文件推送被拒。
/// 同时实现 IEnhancedSyncTransfer，让分块流式推送、保留源 mtime、受管根递归删除这些增强分支真实走到。
/// 不是测试类：使用 SyncRuntime 的测试类必须自己挂 [Collection("EnvSensitive")]。
/// </summary>
public static class FileSyncRegress
{
    /// <summary>等到条件成立或超时；返回最终是否成立。</summary>
    public static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan timeout, int pollMs = 50)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(pollMs);
        }
        return condition();
    }

    public static void RetryIo(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (IOException) when (i < 20) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) when (i < 20) { Thread.Sleep(50); }
        }
    }

    public static SyncJobDefinition Job(string sourceDir, string destDir, string name = "回归测试") => new()
    {
        Name = name,
        Kind = SyncKind.Files,
        Settings = new Dictionary<string, string>
        {
            [FileSyncSettings.KeySourceDir] = sourceDir,
            [FileSyncSettings.KeyDestDir] = destDir,
            // 测试里不等 3 秒静默：Watcher 用例要快；防抖语义由 ChangeAccumulator 的纯逻辑用例单独覆盖
            ["ScanIntervalSec"] = "3600"
        }
    };

    public sealed class TempRoot : IDisposable
    {
        public string Path { get; }

        public TempRoot(string name)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"hotha-rg-{name}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Dir(params string[] parts)
        {
            var p = System.IO.Path.Combine(new[] { Path }.Concat(parts).ToArray());
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            if (!Directory.Exists(Path)) return;
            RetryIo(() =>
            {
                // 被测代码把只读文件原样挪进冲突隔离目录：递归删除前先清只读属性
                foreach (var f in Directory.GetFiles(Path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* 已删/占用 */ }
                }
                Directory.Delete(Path, true);
            });
        }
    }

    public sealed class FakePeer : ISyncTransfer, IEnhancedSyncTransfer, IPeerMoveTransfer, IPeerDiskSpaceTransfer
    {
        private sealed class Node
        {
            public bool IsDir;
            /// <summary>目录联接 / 符号链接：/list 回报带 IsReparsePoint，对它本身的列举被服务端的重解析点防线拒绝（400）。</summary>
            public bool IsReparse;
            /// <summary>首次落盘时的路径写法（对端的「磁盘真实大小写」，见 StatOnPeerAsync）。</summary>
            public string StoredPath = "";
            public byte[] Data = Array.Empty<byte>();
            public DateTime MtimeUtc;
            public long Size => IsDir ? 0 : Data.LongLength;
        }

        /// <summary>一次推送落到对端后的状态（见 PushHistory）。</summary>
        public sealed record PushedFile(string RemotePath, long Length, DateTime MtimeUtc, byte[] Data);

        // 并发字典：Provider 的监控 / 泵线程在推，测试线程同时在读。普通 Dictionary 被改着枚举会抛
        // 「集合已修改」（FIL24 的事件风暴用例实测）；ConcurrentDictionary 的 Keys 与枚举都取快照
        private readonly ConcurrentDictionary<string, Node> _peer = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _logLock = new();

        public readonly ConcurrentQueue<string> Log = new();
        public readonly ConcurrentDictionary<string, int> Calls = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>命中这些目录（规范化全路径）的 ListOnPeerAsync 抛出给定异常；null=IOException。</summary>
        public ConcurrentDictionary<string, Exception?> FailListDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>命中这些目录的 ListOnPeerAsync 只失败这一次（瞬时的列举失败），之后照常。</summary>
        public ConcurrentDictionary<string, Exception?> FailListOnceDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>命中这些目录的 ListOnPeerAsync 先挂起指定毫秒（无视取消）——模拟对端失联后 TCP 连接超时。</summary>
        public ConcurrentDictionary<string, int> HangListDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>同上，但尊重取消令牌——等价于真实 HTTP 通道（请求会被及时取消）。</summary>
        public ConcurrentDictionary<string, int> SlowListDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>推送这些相对路径（对端全路径的后缀）时抛出给定异常（模拟对端拒收单个文件）。</summary>
        public ConcurrentDictionary<string, Exception> RejectPushSuffix { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>人为放置的 PUT 半成品：目标全路径 → (长度, 头 1MB 哈希)。</summary>
        public ConcurrentDictionary<string, PeerPartStat> Parts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int StatCalls, ListCalls, MkdirCalls, DeleteCalls, ReadCalls, DirDeleteCalls, HashCalls, PartStatCalls, PushCalls, StreamPushCalls;
        /// <summary>对端改名（POST /move）调用数；DiskSpaceQueries=空间查询次数。</summary>
        public int MoveCalls, DiskSpaceQueries;
        /// <summary>对端目标盘空间（null=通道不支持空间查询 / 未知：Provider 不做预检）。</summary>
        public PeerDiskSpace? DiskSpace;
        /// <summary>每一次推送落地时的对端状态（规范化全路径、长度、落盘 mtime、内容），按先后排列。
        /// 断言「某次比对刚结束时对端是什么」要看这里而不是当前字典：运行时的监控循环在首轮比对结束后约 500ms
        /// 会自行再比一轮，直接读字典会与它赛跑。</summary>
        public readonly ConcurrentQueue<PushedFile> PushHistory = new();
        public readonly List<long> GateChunks = new();
        public bool FailNextChecksum;
        /// <summary>下一次带 resumeFrom 的推送被拒收（400），再下一次整传照常。</summary>
        public bool RejectResumeOnce;
        public DateTime FakeNow = DateTime.UtcNow;
        /// <summary>推送时执行的钩子（本地路径、对端路径）；可在钩子里改写源文件制造「读取期间文件变化」。</summary>
        public Action<string, string>? BeforePush;
        public Action<string>? BeforeList;
        /// <summary>读取这些对端文件（全路径后缀）时：先给出前 100 字节，然后抛出给定异常——模拟读到一半连接中断。</summary>
        public ConcurrentDictionary<string, Exception> RejectReadSuffix { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>对端当前的全部路径（快照，可在 Provider 仍在推送时安全枚举）。</summary>
        public IEnumerable<string> PeerPaths => _peer.Keys;

        public int Count(string op) => Calls.TryGetValue(op, out var n) ? n : 0;

        private void Note(string op)
        {
            Log.Enqueue(op);
            Calls.AddOrUpdate(op, 1, (_, c) => c + 1);
        }

        private static string Canon(string p) => System.IO.Path.GetFullPath(p);

        public void PutFile(string path, string content, DateTime? mtimeUtc = null) =>
            _peer[Canon(path)] = new Node { StoredPath = Canon(path), Data = Encoding.UTF8.GetBytes(content), MtimeUtc = mtimeUtc ?? FakeNow };
        public void PutBytes(string path, byte[] data, DateTime mtimeUtc) =>
            _peer[Canon(path)] = new Node { StoredPath = Canon(path), Data = data, MtimeUtc = mtimeUtc };
        public void PutDir(string path) => _peer[Canon(path)] = new Node { StoredPath = Canon(path), IsDir = true, MtimeUtc = FakeNow };
        /// <summary>对端目录联接 / 符号链接（带 IsReparsePoint 回报；列举它会被拒绝，同真实接收端的 ReparseHop 防线）。</summary>
        public void PutLink(string path) => _peer[Canon(path)] = new Node { StoredPath = Canon(path), IsDir = true, IsReparse = true, MtimeUtc = FakeNow };

        public byte[]? Bytes(string path) => _peer.TryGetValue(Canon(path), out var n) && !n.IsDir ? n.Data : null;
        public string? Text(string path) => Bytes(path) is { } b ? Encoding.UTF8.GetString(b) : null;
        public DateTime? Mtime(string path) => _peer.TryGetValue(Canon(path), out var n) ? n.MtimeUtc : null;
        public bool Has(string path) => _peer.ContainsKey(Canon(path));
        public bool HasDir(string path) => _peer.TryGetValue(Canon(path), out var n) && n.IsDir;

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct)
        {
            ReadCalls++;
            Note("read");
            if (!_peer.TryGetValue(Canon(remotePath), out var n) || n.IsDir)
                throw new FileNotFoundException("对端文件不存在", remotePath);
            foreach (var kv in RejectReadSuffix)
            {
                if (remotePath.EndsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<Stream>(new FailingStream(n.Data, kv.Value));
            }
            return Task.FromResult<Stream>(new MemoryStream(n.Data));
        }

        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
        {
            PushCalls++;
            Note("push");
            var data = File.ReadAllBytes(localPath);
            _peer[Canon(remotePath)] = new Node { StoredPath = Canon(remotePath), Data = data, MtimeUtc = FakeNow };
            PushHistory.Enqueue(new PushedFile(Canon(remotePath), data.LongLength, FakeNow, data));
            return Task.CompletedTask;
        }

        public async Task PushStreamToPeerAsync(string localPath, string remotePath, long chunkBytes,
            Func<long, CancellationToken, Task>? chunkGate, DateTime? sourceMtimeUtc, bool sendChecksum, CancellationToken ct,
            long resumeFrom = 0)
        {
            PushCalls++;
            StreamPushCalls++;
            Note("push");
            BeforePush?.Invoke(localPath, remotePath);
            foreach (var kv in RejectPushSuffix)
            {
                if (remotePath.EndsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    Note("push-rejected");
                    throw kv.Value;
                }
            }
            // 续传请求被对端拒收一次（模拟「半成品是旧版本前缀、头 1MB 吻合但拼接后全文件哈希不符」→ 400）：R3F-06
            if (resumeFrom > 0 && RejectResumeOnce)
            {
                RejectResumeOnce = false;
                Note("push-rejected");
                throw new PeerRejectedException(400, "PUT 400 (Bad Request): {\"error\":\"SHA256 校验失败\"}");
            }
            var data = await Task.Run(() => File.ReadAllBytes(localPath), ct);

            // 分块过闸：仿真 ChunkGatedStream——块大小取 min(chunkBytes, 剩余)，空文件不过闸
            if (chunkGate is not null)
            {
                var chunk = chunkBytes > 0 ? chunkBytes : data.LongLength;
                for (var off = resumeFrom; off < data.LongLength; off += chunk)
                {
                    var n = (int)Math.Min(chunk, data.LongLength - off);
                    lock (GateChunks) GateChunks.Add(n);
                    await chunkGate(n, ct);
                }
            }

            if (sendChecksum && FailNextChecksum)
            {
                FailNextChecksum = false;
                throw new InvalidOperationException("PUT 400 (Bad Request): SHA256 校验失败，半成品已保留（模拟）");
            }

            _peer[Canon(remotePath)] = new Node { StoredPath = Canon(remotePath), Data = data, MtimeUtc = sourceMtimeUtc ?? FakeNow };
            PushHistory.Enqueue(new PushedFile(Canon(remotePath), data.LongLength, sourceMtimeUtc ?? FakeNow, data));
            Parts.TryRemove(Canon(remotePath), out _);
        }

        public Task<string?> GetPeerSha256Async(string remotePath, CancellationToken ct)
        {
            HashCalls++;
            Note("hash");
            if (!_peer.TryGetValue(Canon(remotePath), out var n) || n.IsDir) return Task.FromResult<string?>(null);
            return Task.FromResult<string?>(HexCompat.ToHexString(HashCompat.Sha256HashData(n.Data)));
        }

        public Task<PeerPartStat?> GetPeerPartStatAsync(string remotePath, CancellationToken ct)
        {
            PartStatCalls++;
            Note("partstat");
            return Task.FromResult(Parts.TryGetValue(Canon(remotePath), out var p) ? p : null);
        }

        public Task DeleteDirOnPeerAsync(string remotePath, string managedRoot, CancellationToken ct)
        {
            DirDeleteCalls++;
            Note("deldir");
            var target = Canon(remotePath);
            var root = Canon(managedRoot).TrimEnd('\\');
            var strictlyUnder = target.Length > root.Length + 1 && target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
            if (!strictlyUnder) throw new InvalidOperationException("拒绝递归删除：目标不在受管根内");
            foreach (var k in _peer.Keys.Where(k => k.Equals(target, StringComparison.OrdinalIgnoreCase) || k.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
                _peer.TryRemove(k, out _);
            return Task.CompletedTask;
        }

        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct)
        {
            StatCalls++;
            Note("stat");
            if (!_peer.TryGetValue(Canon(remotePath), out var n)) return Task.FromResult<RemoteFileInfo?>(null);
            // 回报落盘时的路径写法（磁盘真实大小写，与修复后的真实 /stat 一致，CORE2-29）：
            // 客户端据此识别「仅大小写不同的改名」。字典键忽略大小写，TryGetValue 命中的是首插键，取它存的写法
            return Task.FromResult<RemoteFileInfo?>(new RemoteFileInfo(n.StoredPath.Length == 0 ? Canon(remotePath) : n.StoredPath, n.IsDir, n.Size, n.MtimeUtc) { IsReparsePoint = n.IsReparse });
        }

        public async Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            ListCalls++;
            Note("list");
            BeforeList?.Invoke(remoteDir);
            var dir = Canon(remoteDir);
            if (HangListDirs.TryGetValue(dir, out var hangMs)) await Task.Delay(hangMs, CancellationToken.None); // 无视取消
            if (SlowListDirs.TryGetValue(dir, out var slowMs)) await Task.Delay(slowMs, ct);
            if (FailListDirs.TryGetValue(dir, out var err)) throw err ?? new IOException("模拟对端列举失败（网络抖动）");
            if (FailListOnceDirs.TryRemove(dir, out var errOnce)) throw errOnce ?? new IOException("模拟对端瞬时的列举失败（扫描期间目录被创建又删除）");
            // 受管根之下不得经过重解析点：列举一个目录联接本身，真实接收端回 400（TransferServer.RejectReparseAsync）
            if (_peer.TryGetValue(dir, out var self) && self.IsReparse)
                throw new InvalidOperationException("GET list 400: {\"ok\":false,\"error\":\"拒绝：路径经过重解析点（目录联接/符号链接）——同步目录内不允许存在链接\"}");
            return _peer
                .Where(kv => string.Equals(System.IO.Path.GetDirectoryName(kv.Key), dir, StringComparison.OrdinalIgnoreCase))
                .Select(kv => new RemoteFileInfo(kv.Key, kv.Value.IsDir, kv.Value.Size, kv.Value.MtimeUtc) { IsReparsePoint = kv.Value.IsReparse })
                .ToList();
        }

        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct)
        {
            DeleteCalls++;
            Note("delete");
            _peer.TryRemove(Canon(remotePath), out _);
            // 删的是协议半成品（x.hotha.tmp）：它作为续传资产的记录一并消失
            if (remotePath.EndsWith(".hotha.tmp", StringComparison.OrdinalIgnoreCase))
                Parts.TryRemove(Canon(remotePath.Substring(0, remotePath.Length - ".hotha.tmp".Length)), out _);
            return Task.CompletedTask;
        }

        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            MkdirCalls++;
            Note("mkdir");
            _peer[Canon(remoteDir)] = new Node { StoredPath = Canon(remoteDir), IsDir = true, MtimeUtc = FakeNow };
            return Task.CompletedTask;
        }

        public Task MoveOnPeerAsync(string remoteFrom, string remoteTo, CancellationToken ct)
        {
            MoveCalls++;
            Note("move");
            if (!_peer.TryRemove(Canon(remoteFrom), out var node))
                throw new PeerRejectedException(404, "POST move 404 (NotFound)");
            _peer[Canon(remoteTo)] = node; // 同卷改名：内容与 mtime 原样
            return Task.CompletedTask;
        }

        public Task<PeerDiskSpace?> GetPeerDiskSpaceAsync(string remoteDir, CancellationToken ct)
        {
            DiskSpaceQueries++;
            return Task.FromResult(DiskSpace);
        }

        /// <summary>给出前若干字节后抛出的只读流（半截传输）。</summary>
        public sealed class FailingStream : Stream
        {
            private readonly byte[] _data;
            private readonly Exception _failure;
            private int _given;

            public FailingStream(byte[] data, Exception failure)
            {
                _data = data;
                _failure = failure;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _given; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                if (_given >= 100) throw _failure;
                var n = Math.Min(count, 100 - _given);
                Array.Copy(_data, _given, buffer, offset, n);
                _given += n;
                return Task.FromResult(n);
            }
        }
    }
}
