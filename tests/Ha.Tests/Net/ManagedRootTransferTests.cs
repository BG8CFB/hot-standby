using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ha.Core.Contracts;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 受管根与重解析点防线（第二轮代码审核 CORE2-01）：对备机同步目录有写权限的低权账户可以用
/// <c>mklink /J</c>（不需要特权）在目录里放一个指向同步目录之外的目录联接。主节点推送、建目录、删除时
/// 必须申报受管根（对端目录），对端服务才会在落盘前逐级检查并拒绝——否则 SYSTEM 服务会顺着联接
/// 把文件写到或删到同步根之外。走真实回环通道（TransferServer + TransferClient）。
/// </summary>
public sealed class ManagedRootTransferTests : IAsyncLifetime
{
    private const string Token = "hotha-managed-root-test-token";

    private string _root = null!;
    private string _peerDir = null!; // 受管根（备机上的同步目录）
    private TransferServer _server = null!;
    private TransferClient _client = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "hotha-managed-root-" + Guid.NewGuid().ToString("N"));
        _peerDir = Path.Combine(_root, "peer");
        Directory.CreateDirectory(_peerDir);
        Directory.CreateDirectory(Path.Combine(_root, "local"));
        for (var attempt = 0; ; attempt++)
        {
            var port = GetFreeTcpPort();
            var candidate = new TransferServer(port, Token);
            try { candidate.Start(); _server = candidate; _port = port; break; }
            catch (InvalidOperationException) when (attempt < 2) { }
        }
        _client = new TransferClient("127.0.0.1", _port, Token);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { /* 尽力清理 */ }
        await Task.CompletedTask;
    }

    private string Local(string rel) => Path.Combine(_root, "local", rel);

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    /// <summary>创建目录联接（不需要特权）。失败时抛出——测试环境不具备条件时明确暴露，而不是静默跳过。</summary>
    private static void MakeJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(10000) && p.ExitCode == 0, "mklink /J 失败: " + output);
    }

    /// <summary>只摘掉联接本身（非递归删除不会进入联接目标）。</summary>
    private static void RemoveJunction(string link)
    {
        try { if (Directory.Exists(link)) Directory.Delete(link, recursive: false); } catch { /* 尽力清理 */ }
    }

    [Fact]
    public async Task 受管根内的目录联接_写入_建目录_删除_读取_全部被拒_联接目标不受影响()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var victim = Path.Combine(outside, "victim.txt");
        File.WriteAllText(victim, "keep"); // net4x 没有 File.WriteAllTextAsync，三轨同源只能用同步版
        var link = Path.Combine(_peerDir, "link");
        MakeJunction(link, outside);
        try
        {
            var rooted = new ManagedRootTransfer(_client, _peerDir);
            var local = Local("a.txt");
            File.WriteAllText(local, "x");

            // 写入：基础推送与分块推送两条路径都要被拦在落盘之前
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.PushToPeerAsync(local, Path.Combine(link, "evil.txt"), CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.PushStreamToPeerAsync(local, Path.Combine(link, "evil2.txt"),
                65536, null, null, true, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(outside, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(outside, "evil2.txt")));

            // 建目录
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.MkdirOnPeerAsync(Path.Combine(link, "sub"), CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(outside, "sub")));

            // 删除：联接目标里的文件必须原样保留
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.DeleteOnPeerAsync(Path.Combine(link, "victim.txt"), CancellationToken.None));
            Assert.True(File.Exists(victim));
            Assert.Equal("keep", File.ReadAllText(victim));

            // 读取：不能把同步目录之外的内容当成同步数据读走
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.StatOnPeerAsync(Path.Combine(link, "victim.txt"), CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.ListOnPeerAsync(link, CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.OpenReadFromPeerAsync(Path.Combine(link, "victim.txt"), CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => rooted.GetPeerSha256Async(Path.Combine(link, "victim.txt"), CancellationToken.None));

            // 受管根之内的正常路径不受影响（防线只拦「经过联接」的路径）
            await rooted.PushToPeerAsync(local, Path.Combine(_peerDir, "ok.txt"), CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(_peerDir, "ok.txt")));
            var ok = await rooted.StatOnPeerAsync(Path.Combine(_peerDir, "ok.txt"), CancellationToken.None);
            Assert.NotNull(ok);
            await rooted.MkdirOnPeerAsync(Path.Combine(_peerDir, "newdir"), CancellationToken.None);
            Assert.True(Directory.Exists(Path.Combine(_peerDir, "newdir")));

            // 对照：不申报受管根的通用通道无从界定边界，同样的写请求会顺着联接落出去——
            // 这正是文件同步的每次对端访问都必须带上受管根的原因
            await _client.PushToPeerAsync(local, Path.Combine(link, "plain.txt"), CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(outside, "plain.txt")));
        }
        finally
        {
            RemoveJunction(link); // 先摘联接，再做临时目录的递归清理
        }
    }

    /// <summary>包装通道对不是 HTTP 通道的底层（测试替身等）按原样转发：分块推送退回基础推送、
    /// 哈希与半成品状态返回 null——调用方「能用增强就用、不能用就退回」的写法保持不变。</summary>
    [Fact]
    public async Task 底层不是HTTP通道时_按原样转发_增强能力不可用时退回基础方法()
    {
        var fake = new RecordingTransfer();
        var rooted = new ManagedRootTransfer(fake, @"C:\peer-root");
        await rooted.PushToPeerAsync(@"C:\src\a.txt", @"C:\peer-root\a.txt", CancellationToken.None);
        await rooted.PushStreamToPeerAsync(@"C:\src\b.txt", @"C:\peer-root\b.txt", 65536, null, null, true, CancellationToken.None); // 退回基础推送
        Assert.Equal(new[] { @"C:\peer-root\a.txt", @"C:\peer-root\b.txt" }, fake.Pushed);
        Assert.Null(await rooted.GetPeerSha256Async(@"C:\peer-root\a.txt", CancellationToken.None));   // 底层给不出哈希：调用方据此跳过校验
        Assert.Null(await rooted.GetPeerPartStatAsync(@"C:\peer-root\a.txt", CancellationToken.None)); // 给不出半成品状态：调用方回退整传
        await rooted.MkdirOnPeerAsync(@"C:\peer-root\d", CancellationToken.None);
        Assert.Equal(new[] { @"C:\peer-root\d" }, fake.Mkdirs);
    }

    private sealed class RecordingTransfer : ISyncTransfer
    {
        public List<string> Pushed { get; } = new();
        public List<string> Mkdirs { get; } = new();

        public Task<Stream> OpenReadFromPeerAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task PushToPeerAsync(string localPath, string remotePath, CancellationToken ct)
        {
            Pushed.Add(remotePath);
            return Task.CompletedTask;
        }
        public Task<RemoteFileInfo?> StatOnPeerAsync(string remotePath, CancellationToken ct) => Task.FromResult<RemoteFileInfo?>(null);
        public Task<List<RemoteFileInfo>> ListOnPeerAsync(string remoteDir, CancellationToken ct) => Task.FromResult(new List<RemoteFileInfo>());
        public Task DeleteOnPeerAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task MkdirOnPeerAsync(string remoteDir, CancellationToken ct)
        {
            Mkdirs.Add(remoteDir);
            return Task.CompletedTask;
        }
    }
}
