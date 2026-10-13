using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ha.Net;

/// <summary>
/// 心跳消息：UDP 单播双向对发。字段刻意精简，收包即可更新对端存活状态。
/// 序列化用 UTF8 JSON（内网 1s 一包，性能无压力，换来可调试性）。
/// </summary>
public sealed record HeartbeatMessage
{
    /// <summary>发送者节点名。</summary>
    public string Node { get; init; } = "";

    /// <summary>发送者当前角色。</summary>
    public int Role { get; init; }

    /// <summary>发送者自报健康（0=Online 1=Degraded 2=Offline）。</summary>
    public int Health { get; init; }

    /// <summary>发送者是否持有 VIP。</summary>
    public bool VipHeld { get; init; }

    /// <summary>发送者引擎代次（每次角色变更+1，用于对端识别陈旧信息）。</summary>
    public long Epoch { get; init; }

    /// <summary>单调递增序号。</summary>
    public long Seq { get; init; }

    /// <summary>报文完整性校验码：HMAC-SHA256（密钥=SHA256(token)）截前 8 字节的 hex（16 字符），
    /// 计算范围为「本字段置 null 后序列化的完整 JSON 报文」。接收端配了 token 时必须携带且匹配，
    /// 否则拒收（防伪造；见 VerifyHmac）。</summary>
    public string? Hmac { get; init; }

    public static byte[] Encode(HeartbeatMessage m) => JsonSerializer.SerializeToUtf8Bytes(m);

    public static HeartbeatMessage? TryDecode(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize<HeartbeatMessage>(data); }
        catch { return null; }
    }
}

/// <summary>心跳通道收发器：一个 UDP 端口，既发也收（双端对称）。</summary>
public sealed class HeartbeatChannel : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private Task? _recvLoop;
    private long _seq;
    private readonly byte[]? _hmacKey; // null=未启用完整性校验（未配 token，明文兼容模式）
    private readonly Action<string>? _debugLog;
    private readonly IPAddress? _expectedPeer; // 审计缺陷 C2：来源 IP 白名单（配置的对端地址）
    private long _hmacRejectCount;
    private long _sourceRejectCount;
    private int _legacyHmacSkipLogged;
    private int _sourceRejectLogged;

    public string LocalNode { get; }
    public int Port { get; }

    /// <summary>HMAC 校验失败被丢弃的报文数（两节点 token 不一致时的可见观测指标）。</summary>
    public long HmacRejectCount => _hmacRejectCount;

    /// <summary>来源地址不符被拒收的报文数（防伪造观测指标；审计缺陷 C2）。</summary>
    public long SourceRejectCount => _sourceRejectCount;

    /// <summary>收到合法心跳时触发（已过滤自己的包）。</summary>
    public event Action<HeartbeatMessage, IPEndPoint>? OnHeartbeat;

    /// <param name="token">集群通信 Token（HMAC 密钥派生源，与传输层共用）；null=不启用报文校验。</param>
    /// <param name="debugLog">低级别日志出口（拒收提示等一次性低级别信息）；null=不输出。</param>
    /// <param name="expectedPeerAddress">期望对端地址（审计缺陷 C2）：配置后仅接受该来源的心跳，
    /// 其余来源拒收——防内网第三机伪造对端心跳抑制接管或强迫在任主让位；null=不校验（单测多源场景）。</param>
    public HeartbeatChannel(string localNode, string listenAddress, int port,
        string? token = null, Action<string>? debugLog = null, string? expectedPeerAddress = null)
    {
        LocalNode = localNode;
        Port = port;
        _debugLog = debugLog;
        if (expectedPeerAddress is not null && IPAddress.TryParse(expectedPeerAddress, out var peer))
            _expectedPeer = peer;
        // 密钥派生而非直接用 token 原文：token 同时承担 HTTP 头鉴权，隔离两条通道的密文暴露面
        _hmacKey = string.IsNullOrEmpty(token) ? null : SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var ep = ResolveListenEndpoint(listenAddress, port);
        // UdpClient(IPEndPoint)：构造即建 socket 并绑定（缺省独占端口，双实例误配立即报错暴露）
        _udp = new UdpClient(ep);
        _recvLoop = Task.Run(ReceiveLoopAsync);
    }

    private static IPEndPoint ResolveListenEndpoint(string listenAddress, int port)
    {
        if (string.IsNullOrEmpty(listenAddress) || listenAddress == "*")
            return new IPEndPoint(IPAddress.Any, port);
        if (IPAddress.TryParse(listenAddress, out var ip))
            return new IPEndPoint(ip, port);
        throw new InvalidOperationException($"心跳监听地址无效: {listenAddress}");
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var result = await _udp.ReceiveAsync(_cts.Token);
                var msg = HeartbeatMessage.TryDecode(result.Buffer);
                if (msg is null || msg.Node == LocalNode) continue; // 忽略坏包与自己的环回包
                if (!SourceAllowed(result.RemoteEndPoint.Address)) continue; // 来源不符：拒收（防伪造，见 SourceRejectCount）
                if (!VerifyHmac(msg)) continue; // 校验失败：丢弃并计数（见 HmacRejectCount）
                OnHeartbeat?.Invoke(msg, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { await Task.Delay(200, _cts.Token).ContinueWith(_ => { }); }
            catch (ObjectDisposedException) { break; }
        }
    }

    /// <summary>来源地址白名单（审计缺陷 C2）：配置了对端地址时仅接受该来源；
    /// IPv4-mapped IPv6 归一后比较。不匹配拒收并计数，一次性 Debug 提示（观测配置漂移）。</summary>
    private bool SourceAllowed(IPAddress remote)
    {
        if (_expectedPeer is null) return true;
        var a = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        var b = _expectedPeer.IsIPv4MappedToIPv6 ? _expectedPeer.MapToIPv4() : _expectedPeer;
        if (a.Equals(b)) return true;
        Interlocked.Increment(ref _sourceRejectCount);
        if (Interlocked.Exchange(ref _sourceRejectLogged, 1) == 0)
            _debugLog?.Invoke($"心跳来源 {a} 与配置对端 {b} 不符，拒收（防伪造；若为部署变更请同步两端配置）");
        return false;
    }

    /// <summary>校验报文 HMAC（审计缺陷 C2 修复后语义）：启用校验（配了 token）时报文必须携带
    /// 匹配的 Hmac——无 Hmac 字段同样拒收并计数（V1 无旧版对端，「兼容放行」只会给伪造留门）。
    /// 发送与接收两侧用默认 JSON 序列化选项，同一对象重序列化字节一致，
    /// 因此「置 Hmac=null 后重序列化再重算」可与发送端逐字节对齐。</summary>
    private bool VerifyHmac(HeartbeatMessage msg)
    {
        if (_hmacKey is null) return true;
        if (msg.Hmac is null)
        {
            Interlocked.Increment(ref _hmacRejectCount);
            if (Interlocked.Exchange(ref _legacyHmacSkipLogged, 1) == 0)
                _debugLog?.Invoke("收到无 Hmac 字段的心跳报文，拒收（对端未配置 Token 或为伪造报文）");
            return false;
        }
        if (string.Equals(ComputeHmac(msg with { Hmac = null }), msg.Hmac, StringComparison.Ordinal)) return true;
        Interlocked.Increment(ref _hmacRejectCount);
        return false;
    }

    /// <summary>计算报文 HMAC（调用方保证 m.Hmac 为 null：校验码覆盖其余全部字段）。</summary>
    private string ComputeHmac(HeartbeatMessage m)
    {
        var key = _hmacKey;
        if (key is null) return ""; // 契约上不可达（调用方已确认启用校验）；返回空串只会导致校验不通过，不抛异常
        using var h = new HMACSHA256(key);
        var mac = h.ComputeHash(JsonSerializer.SerializeToUtf8Bytes(m));
        return Convert.ToHexString(mac, 0, 8); // 截 8 字节：心跳 1s 一包，防篡改足够且包体只增 16 字符
    }

    /// <summary>向对端发送一次心跳。失败静默（网络层故障由 DeadThreshold 兜底）。
    /// sendPort 缺省 = Port（双机同端口）；单机自测可指定不同端口模拟双节点。</summary>
    public async Task SendAsync(string peerAddress, int role, int health, bool vipHeld, long epoch, int? sendPort = null)
    {
        try
        {
            var msg = new HeartbeatMessage
            {
                Node = LocalNode,
                Role = role,
                Health = health,
                VipHeld = vipHeld,
                Epoch = epoch,
                Seq = Interlocked.Increment(ref _seq)
            };
            if (_hmacKey is not null) msg = msg with { Hmac = ComputeHmac(msg) };
            var bytes = HeartbeatMessage.Encode(msg);
            await _udp.SendAsync(bytes, bytes.Length, peerAddress, sendPort ?? Port);
        }
        catch
        {
            // 单包发送失败不致命：下一轮重发
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udp.Dispose();
        if (_recvLoop is not null)
        {
            try { await _recvLoop; } catch { /* 关闭路径 */ }
        }
        _cts.Dispose();
    }
}
