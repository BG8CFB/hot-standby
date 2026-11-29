using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Ha.Core.Support;
using Ha.Net.Transfer;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 传输端点的重解析点防线回归（第一轮代码审查 SEC-05）：对同步目录有写权限的低权用户（mklink /J 不需要特权）
/// 可在受管目录里建目录联接，让以 SYSTEM 运行的服务经 /list 看到目录之外的内容、经 DELETE / PUT 删写目录之外的文件。
/// 服务端是通用文件通道，不知道受管根；调用方申报 root（可选参数）后，服务端校验「受管根以下不得经过
/// 目录联接 / 符号链接」，命中即 400。本类用真实的目录联接走真实 HttpListener 回环验证。
/// TCP 端口取内核分配的空闲端口。
/// </summary>
public sealed class NetTransferReparseTests : IAsyncLifetime
{
    private const string Token = "hotha-reparse-test-token";

    private string _root = null!;   // 受管根
    private string _victim = null!; // 受管根之外的「受害者」目录
    private string _link = null!;   // _root\link → _victim 的目录联接
    private TransferServer _server = null!;
    private HttpClient _raw = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "hotha-reparse-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(baseDir, "managed");
        _victim = Path.Combine(baseDir, "victim");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_victim);
        await FileCompat.WriteAllBytesAsync(Path.Combine(_victim, "system-file.db"), "MUST-SURVIVE"u8.ToArray());

        // 真实的目录联接（不需要特权）；创建它正是低权用户的攻击动作
        _link = Path.Combine(_root, "link");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.FileName = ProcessCompat.SystemToolPath("cmd.exe");
        ProcessCompat.SetArguments(psi, new[] { "/c", "mklink", "/J", _link, _victim });
        using var mklink = System.Diagnostics.Process.Start(psi)!;
        await mklink.StandardOutput.ReadToEndAsync();
        await mklink.StandardError.ReadToEndAsync();
        Assert.True(mklink.WaitForExit(10000) && mklink.ExitCode == 0, "测试前置：mklink /J 失败");
        Assert.True(Directory.Exists(_link), "测试前置：目录联接未建立");

        for (var attempt = 0; ; attempt++)
        {
            var port = GetFreeTcpPort();
            var candidate = new TransferServer(port, Token);
            try { candidate.Start(); _server = candidate; _port = port; break; }
            catch (InvalidOperationException) when (attempt < 2) { /* 端口被抢：换口重试 */ }
        }
        _raw = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        _raw?.Dispose();
        if (_server is not null) await _server.DisposeAsync();
        TestTempCleanup.DeleteDirectory(Path.GetDirectoryName(_root)!);
    }

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    /// <summary>应答里的 error 字段（WriteJsonAsync 把非 ASCII 转成 \uXXXX，须反序列化后再比对）。</summary>
    private static async Task<string> ErrorOfAsync(HttpResponseMessage resp)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? "" : "";
    }

    private static string Q(string s) => Uri.EscapeDataString(s);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string query) =>
        _raw.SendAsync(new HttpRequestMessage(method, $"http://127.0.0.1:{_port}/hotha/{query}")
        {
            Headers = { { "X-HotHA-Token", Token } }
        });

    /// <summary>申报受管根后，经目录联接的目录列举被拒绝（400）——对端清单不会把联接目标当作「对端多余文件」。</summary>
    [Fact]
    public async Task SEC05_申报受管根_经目录联接的列举被拒()
    {
        using var resp = await SendAsync(HttpMethod.Get, $"list?dir={Q(_link)}&root={Q(_root)}");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("重解析点", await ErrorOfAsync(resp));
    }

    /// <summary>申报受管根后，经目录联接的文件删除被拒绝，联接目标里的文件原样保留。</summary>
    [Fact]
    public async Task SEC05_申报受管根_经目录联接的删除被拒_目标文件保留()
    {
        var victimFile = Path.Combine(_victim, "system-file.db");
        using var resp = await SendAsync(HttpMethod.Delete, $"file?path={Q(Path.Combine(_link, "system-file.db"))}&root={Q(_root)}");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.True(File.Exists(victimFile), "联接目标之外的文件被删除——删除越界");
    }

    /// <summary>申报受管根后，经目录联接的 PUT 被拒绝——不会把文件写进联接指向的任意位置。</summary>
    [Fact]
    public async Task SEC05_申报受管根_经目录联接的写入被拒()
    {
        using var content = new ByteArrayContent("evil"u8.ToArray());
        using var req = new HttpRequestMessage(HttpMethod.Put,
            $"http://127.0.0.1:{_port}/hotha/file?path={Q(Path.Combine(_link, "planted.bin"))}&root={Q(_root)}")
        {
            Content = content
        };
        req.Headers.Add("X-HotHA-Token", Token);
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _raw.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.False(File.Exists(Path.Combine(_victim, "planted.bin")), "文件被写进了联接目标——写入越界");
    }

    /// <summary>受管根以下的真实目录不受影响：没有链接的路径照常放行（防线不误伤）。</summary>
    [Fact]
    public async Task SEC05_申报受管根_无链接路径照常放行()
    {
        var plain = Path.Combine(_root, "plain");
        using (var ok = await SendAsync(HttpMethod.Post, $"mkdir?dir={Q(plain)}&root={Q(_root)}"))
            Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        using (var list = await SendAsync(HttpMethod.Get, $"list?dir={Q(_root)}&root={Q(_root)}"))
            Assert.True(list.IsSuccessStatusCode, await list.Content.ReadAsStringAsync()); // 根目录里「有」一个联接条目本身不碍事
    }

    /// <summary>受管根本身就是管理员建的目录联接时不误伤：校验只针对受管根「以下」的路径。</summary>
    [Fact]
    public async Task SEC05_受管根本身是联接_照常放行()
    {
        using var list = await SendAsync(HttpMethod.Get, $"list?dir={Q(_link)}&root={Q(_link)}");
        Assert.True(list.IsSuccessStatusCode, await list.Content.ReadAsStringAsync());
    }

    /// <summary>带受管根的递归删除：目标本身是目录联接时只删联接本身，不进入联接目标。</summary>
    [Fact]
    public async Task SEC05_递归删除目录联接_不进入目标()
    {
        var victimFile = Path.Combine(_victim, "system-file.db");
        using var resp = await SendAsync(HttpMethod.Delete, $"file?path={Q(_link)}&recurse=1&root={Q(_root)}");
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        Assert.False(Directory.Exists(_link));           // 联接本身被移除
        Assert.True(File.Exists(victimFile), "递归删除进入了联接目标——删除越界");
    }

    /// <summary>名字代理类重解析点识别：目录联接被识别；普通目录不被误判。</summary>
    [Fact]
    public void SEC05_重解析点识别()
    {
        Assert.True(FileSystemCompat.IsNameSurrogateLink(_link));
        Assert.False(FileSystemCompat.IsNameSurrogateLink(_root));
        Assert.False(FileSystemCompat.IsNameSurrogateLink(Path.Combine(_root, "not-exist")));
    }

    private static void MklinkJunction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.FileName = ProcessCompat.SystemToolPath("cmd.exe");
        ProcessCompat.SetArguments(psi, new[] { "/c", "mklink", "/J", link, target });
        using var mklink = System.Diagnostics.Process.Start(psi)!;
        mklink.StandardOutput.ReadToEnd();
        mklink.StandardError.ReadToEnd();
        Assert.True(mklink.WaitForExit(10000) && mklink.ExitCode == 0, "测试前置：mklink /J 失败");
        Assert.True(Directory.Exists(link), "测试前置：目录联接未建立");
    }

    /// <summary>
    /// 清单条目带重解析点标志（第二轮审核 R3F-02）：对端目录里只要有一个目录联接，客户端此前就得去列举它、被重解析点防线拒绝（400），
    /// 对端清单恒不完整——备侧对账恒 Error、自动回切偏差校验恒阻断、删除传播恒暂停。/list 必须把「这是重解析点」告诉客户端；
    /// 普通文件与普通目录不带该标志（本类 fixture 自带的 _root\link 也是一个联接，须一并排除）。
    /// </summary>
    [Fact]
    public async Task R3F02_list回报目录联接带重解析点标志_普通条目不带()
    {
        var link = Path.Combine(_root, "r3f02-link"); // 自建自清：不依赖其它用例留下的 _link
        MklinkJunction(link, _victim);
        try
        {
            using var client = new TransferClient("127.0.0.1", _port, Token);
            var items = await client.ListOnPeerAsync(_root, CancellationToken.None);

            var entry = Assert.Single(items, i => string.Equals(i.FullPath, Path.GetFullPath(link), StringComparison.OrdinalIgnoreCase));
            Assert.True(entry.IsDirectory);
            Assert.True(entry.IsReparsePoint, "目录联接必须带 IsReparsePoint，客户端据此不展开它");
            var junctions = new[] { Path.GetFullPath(link), Path.GetFullPath(_link) };
            Assert.All(items.Where(i => !junctions.Contains(i.FullPath)),
                i => Assert.False(i.IsReparsePoint, i.FullPath));
        }
        finally
        {
            try { Directory.Delete(link); } catch { /* 只摘联接 */ }
        }
    }
}
