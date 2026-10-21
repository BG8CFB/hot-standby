using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ha.Core.Support;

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

    /// <summary>发送方集群名（配线错接防护）：接收端配置了期望集群名且报文携带值不匹配时拒收
    /// （HMAC 防伪造；本字段防「两套集群配线错接/同广播域互扰」）。null=不参与校验（旧版对端兼容）。</summary>
    public string? Cluster { get; init; }

    public static byte[] Encode(HeartbeatMessage m) => JsonSerializer.SerializeToUtf8Bytes(m);

    public static HeartbeatMessage? TryDecode(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize<HeartbeatMessage>(data); }
        catch { return null; }
    }
}

/// <summary>
/// 心跳通道收发器：一个 UDP 端口，既发也收（双端对称）。
/// 收与发各跑一条专属线程（非线程池）——实测教训（bench run10/11，209MB 级种子推送）：
/// 发送循环原挂在引擎主循环（线程池任务 + Task.Delay 轮询），初始全量推送把线程池打满后
/// 心跳断流 &gt;60s，对端误判死亡触发假故障切换。专属线程 + 同步 socket 调用使心跳
/// 完全独立于线程池调度与引擎循环的健康状况（发送侧经 StartSender 启动，见引擎）。
/// </summary>
public sealed class HeartbeatChannel : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private Thread? _recvThread;
    private Thread? _sendThread;
    private volatile bool _run = true;
    private long _seq;
    private readonly byte[]? _hmacKey; // null=未启用完整性校验（未配 token，明文兼容模式）
    private readonly Action<string>? _debugLog;
    private readonly IPAddress? _expectedPeer; // 审计缺陷 C2：来源 IP 白名单（配置的对端地址）
    private readonly string? _expectedCluster; // 期望集群名（配线错接防护；null=不校验）
    private readonly string? _clusterName; // 本机报文携带的集群名（null=不携带，旧版兼容）
    private long _hmacRejectCount;
    private long _sourceRejectCount;
    private long _clusterRejectCount;
    private int _legacyHmacSkipLogged;
    private int _sourceRejectLogged;
    private int _clusterRejectLogged;

    public string LocalNode { get; }
    public int Port { get; }

    /// <summary>HMAC 校验失败被丢弃的报文数（两节点 token 不一致时的可见观测指标）。</summary>
    public long HmacRejectCount => _hmacRejectCount;

    /// <summary>来源地址不符被拒收的报文数（防伪造观测指标；审计缺陷 C2）。</summary>
    public long SourceRejectCount => _sourceRejectCount;

    /// <summary>集群名不符被拒收的报文数（配线错接观测指标）。</summary>
    public long ClusterRejectCount => _clusterRejectCount;

    /// <summary>收到合法心跳时触发（已过滤自己的包）。</summary>
    public event Action<HeartbeatMessage, IPEndPoint>? OnHeartbeat;

    /// <param name="token">集群通信 Token（HMAC 密钥派生源，与传输层共用）；null=不启用报文校验。</param>
    /// <param name="debugLog">低级别日志出口（拒收提示等一次性低级别信息）；null=不输出。</param>
    /// <param name="expectedPeerAddress">期望对端地址（审计缺陷 C2）：配置后仅接受该来源的心跳，
    /// 其余来源拒收——防内网第三机伪造对端心跳抑制接管或强迫在任主让位；null=不校验（单测多源场景）。</param>
    /// <param name="clusterName">本机集群名（写入报文 Cluster 字段）与期望集群名（配线错接防护）——
    /// 报文携带值与期望不符时拒收计数；null/空=不携带也不校验（旧版对端/单测兼容）。</param>
    public HeartbeatChannel(string localNode, string listenAddress, int port,
        string? token = null, Action<string>? debugLog = null, string? expectedPeerAddress = null,
        string? clusterName = null)
    {
        LocalNode = localNode;
        Port = port;
        _debugLog = debugLog;
        if (expectedPeerAddress is not null && IPAddress.TryParse(expectedPeerAddress, out var peer))
            _expectedPeer = peer;
        if (!string.IsNullOrWhiteSpace(clusterName))
        {
            _clusterName = clusterName;
            _expectedCluster = clusterName;
        }
        // 密钥派生而非直接用 token 原文：token 同时承担 HTTP 头鉴权，隔离两条通道的密文暴露面
        _hmacKey = string.IsNullOrEmpty(token) ? null : HashCompat.Sha256HashData(Encoding.UTF8.GetBytes(token));
        var ep = ResolveListenEndpoint(listenAddress, port);
        // UdpClient(IPEndPoint)：构造即建 socket 并绑定（缺省独占端口，双实例误配立即报错暴露）
        _udp = new UdpClient(ep);
        _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "hotha-hb-recv" };
        _recvThread.Start();
    }

    private static IPEndPoint ResolveListenEndpoint(string listenAddress, int port)
    {
        if (string.IsNullOrEmpty(listenAddress) || listenAddress == "*")
            return new IPEndPoint(IPAddress.Any, port);
        if (IPAddress.TryParse(listenAddress, out var ip))
            return new IPEndPoint(ip, port);
        throw new InvalidOperationException($"心跳监听地址无效: {listenAddress}");
    }

    /// <summary>收包循环（专属线程 + 同步 Receive）：线程池打满时收包不受影响（与发送侧同理由，
    /// 见类注释——判死判据是「收到对端心跳」，收侧饿死同样造成假故障切换）。
    /// Windows UDP 坑：向未监听端口发过包后，ICMP 端口不可达会让下一次 Receive 抛 10054——
    /// 这是暂态（对端服务重启窗口），吞掉继续收；socket 关闭（停机）则退出。</summary>
    private void ReceiveLoop()
    {
        while (_run)
        {
            try
            {
                IPEndPoint from = new(0, 0);
                var data = _udp.Receive(ref from);
                var msg = HeartbeatMessage.TryDecode(data);
                if (msg is null || msg.Node == LocalNode) continue; // 忽略坏包与自己的环回包
                if (!SourceAllowed(from.Address)) continue; // 来源不符：拒收（防伪造，见 SourceRejectCount）
                if (!ClusterAllowed(msg)) continue; // 集群名不符：拒收（配线错接防护）
                if (!VerifyHmac(msg)) continue; // 校验失败：丢弃并计数（见 HmacRejectCount）
                OnHeartbeat?.Invoke(msg, from);
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (!_run) break; // 停机关闭 socket
                Thread.Sleep(50); // 10054 等暂态：稍歇继续（热循环保护）
            }
            catch (Exception)
            {
                if (!_run) break;
            }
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

    /// <summary>集群名校验：本通道配置了期望集群名时，报文携带 Cluster 且不匹配 → 拒收
    /// （HMAC 防伪造在前，本层防的是「凭据相同但属另一集群的对端」——多集群同广播域配线错接场景）。
    /// 报文未携带 Cluster（旧版对端）→ 放行（兼容期），一次性 Debug 提示。</summary>
    private bool ClusterAllowed(HeartbeatMessage msg)
    {
        if (_expectedCluster is null) return true;
        if (msg.Cluster is null) return true; // 旧版对端不携带：放行（HMAC 已验证来源），版本混布由升级收敛
        if (string.Equals(msg.Cluster, _expectedCluster, StringComparison.OrdinalIgnoreCase)) return true;
        Interlocked.Increment(ref _clusterRejectCount);
        if (Interlocked.Exchange(ref _clusterRejectLogged, 1) == 0)
            _debugLog?.Invoke($"心跳携带集群名「{msg.Cluster}」与本机期望「{_expectedCluster}」不符，拒收（两套集群配线错接？）");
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
        // 截前 8 字节（net4x 编译器缺数组 range 索引所需的 GetSubArray，改显式拷贝）：
        // 心跳 1s 一包，防篡改足够且包体只增 16 字符
        var prefix = new byte[8];
        Buffer.BlockCopy(mac, 0, prefix, 0, 8);
        return HexCompat.ToHexString(prefix);
    }

    /// <summary>构造一条带序号与 HMAC 的心跳报文（发送线程与 SendAsync 共用同一构造，保证字节级一致）。</summary>
    private HeartbeatMessage BuildMessage(int role, int health, bool vipHeld, long epoch)
    {
        var msg = new HeartbeatMessage
        {
            Node = LocalNode,
            Cluster = _clusterName, // 接收端据此做配线错接校验（null=不携带）
            Role = role,
            Health = health,
            VipHeld = vipHeld,
            Epoch = epoch,
            Seq = Interlocked.Increment(ref _seq)
        };
        if (_hmacKey is not null) msg = msg with { Hmac = ComputeHmac(msg) };
        return msg;
    }

    /// <summary>向对端发送一次心跳（测试/手工路径）。失败静默（网络层故障由 DeadThreshold 兜底）。
    /// sendPort 缺省 = Port（双机同端口）；单机自测可指定不同端口模拟双节点。</summary>
    public async Task SendAsync(string peerAddress, int role, int health, bool vipHeld, long epoch, int? sendPort = null)
    {
        try
        {
            var bytes = HeartbeatMessage.Encode(BuildMessage(role, health, vipHeld, epoch));
            await _udp.SendAsync(bytes, bytes.Length, peerAddress, sendPort ?? Port);
        }
        catch
        {
            // 单包发送失败不致命：下一轮重发
        }
    }

    /// <summary>心跳采样值（发送线程每周期读取；引擎在锁内给出一致快照）。</summary>
    public delegate (int Role, int Health, bool VipHeld, long Epoch) HeartbeatSample();

    /// <summary>
    /// 启动专属发送线程（引擎 StartAsync 调用；幂等）。sample 从引擎状态取 (角色,健康,VIP,epoch)，
    /// 协商期引擎角色为 Unknown——与原「协商期发 Unknown 心跳」语义一致，协商决策后自动携带新角色。
    /// 发送用同步 UdpClient.Send（数据报 syscall，非阻塞语义，不依赖线程池完成端口）。
    /// </summary>
    public void StartSender(string peerAddress, int? sendPort, int intervalMs, HeartbeatSample sample)
    {
        if (_sendThread is not null) return;
        var port = sendPort ?? Port;
        var cadence = Math.Max(50, intervalMs);
        _sendThread = new Thread(() => SendLoop(peerAddress, port, cadence, sample))
        {
            IsBackground = true,
            Name = "hotha-hb-send",
            Priority = ThreadPriority.AboveNormal // 心跳是判死的唯一依据，调度优先级高于普通工作线程
        };
        _sendThread.Start();
    }

    private void SendLoop(string peerAddress, int port, int intervalMs, HeartbeatSample sample)
    {
        var next = DateTime.UtcNow; // 立即发首包：对端尽快观测到本机在线（协商窗依赖）
        while (_run)
        {
            var now = DateTime.UtcNow;
            if (now >= next)
            {
                next = now + TimeSpan.FromMilliseconds(intervalMs); // 绝对节拍：发送/采样耗时不再累积漂移
                try
                {
                    var (role, health, vipHeld, epoch) = sample();
                    var bytes = HeartbeatMessage.Encode(BuildMessage(role, health, vipHeld, epoch));
                    _udp.Send(bytes, bytes.Length, peerAddress, port);
                }
                catch
                {
                    // 单包发送失败不致命：下一轮重发
                }
            }
            var remain = (int)(next - DateTime.UtcNow).TotalMilliseconds;
            // 分片睡（≤200ms）：停机时 Dispose 的 join 不必等满一个心跳周期
            Thread.Sleep(Math.Max(10, Math.Min(remain, 200)));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _run = false;
        _udp.Dispose(); // 关闭 socket 让两条专属线程退出阻塞调用
        _sendThread?.Join(TimeSpan.FromSeconds(2));
        if (_recvThread is not null)
        {
            try { _recvThread.Join(TimeSpan.FromSeconds(2)); } catch { /* 停止路径 */ }
        }
        await Task.CompletedTask;
    }
}
