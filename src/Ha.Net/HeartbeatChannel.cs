using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>单调递增序号（通道实例内严格递增）。</summary>
    public long Seq { get; init; }

    /// <summary>报文完整性校验码：HMAC-SHA256（密钥=SHA256(token)）截前 8 字节的 hex（16 字符），
    /// 计算范围为「本字段置 null 后序列化的完整 JSON 报文」。接收端配了 token 时必须携带且匹配，
    /// 否则拒收（防伪造；见 VerifyHmac）。</summary>
    public string? Hmac { get; init; }

    /// <summary>发送方集群名（配线错接防护）：接收端配置了期望集群名且报文携带值不匹配时拒收
    /// （HMAC 防伪造；本字段防「两套集群配线错接/同广播域互扰」）。null=不参与校验（旧版对端兼容）。</summary>
    public string? Cluster { get; init; }

    /// <summary>发送方 CPU 占用 0~100。null=不携带。
    /// WhenWritingNull：旧报文没有这三项，接收端重算 HMAC 时必须同样省略，否则旧包校验失败、心跳被拒。
    /// 混布注意：旧版节点一旦收到本节点携带非空占用的心跳，会因未知字段改变重算 HMAC 而拒收（表现＝双方尽快同窗升级）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Cpu { get; init; }

    /// <summary>发送方内存占用 0~100。null=不携带（见 Cpu）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Mem { get; init; }

    /// <summary>发送方系统盘已用百分比 0~100。null=不携带（见 Cpu）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Disk { get; init; }

    /// <summary>发送方时刻（Unix 毫秒，UTC），纳入 HMAC。接收端在「首次见到某通道实例」时要求它与本机时间相差
    /// 不超过容差——抓包重放的旧报文过不了这一关。同一实例的后续报文以 Seq 单调性把关，不再依赖时钟
    /// （发送方中途被 NTP 拨动时钟不会让在用的链路被判死）。null=旧版对端不携带。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Ts { get; init; }

    /// <summary>发送通道实例标识（每条通道随机生成），纳入 HMAC。接收端据此：① 丢弃本通道自己发出的报文
    /// （按来源地址无法区分同机多进程 / 多通道拓扑）；② 同一实例内 Seq 必须严格递增、已退役的实例不再接受
    /// ——重放包一律丢弃。null=旧版对端不携带。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstanceId { get; init; }

    // ---- 角色协调器新增字段（只增不删）。全部可空且为 null 时不序列化：不带扩展字段的报文字节与引入前完全一致。
    // 向后兼容的约束在发送侧——旧版本节点重算报文校验码时会被它不认识的字段改变字节而拒收，
    // 所以新字段只在得知对端与本机同协议版本之后才携带（见 HeartbeatChannel.ExtensionProvider）。
    // 接收侧：旧报文这些字段为 null，引擎按「未知 / 不适用」处理，不影响判活。

    /// <summary>发送方心跳协议版本（<see cref="HeartbeatProtocol.Version"/>）。两节点版本不一致时引擎拒绝计划内切换。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProtocolVersion { get; init; }

    /// <summary>发送方已持久化的代次下限：对端升主时取 max(本机, 对端样本, 下限)+1，不因样本旧一个心跳间隔而不够高。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EpochFloor { get; init; }

    /// <summary>发送方进行中的计划内切换（「SwitchoverOut:会话id」或「SwitchoverIn:会话id」）；无会话为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Transition { get; init; }

    /// <summary>发送方是否处于维护模式。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InMaintenance { get; init; }

    // ---- 身份质询（两机时钟偏差超过重放容差时，让真实的对端通道实例通过重放校验）。三个字段都纳入 HMAC。
    // 只在协议版本一致的对端之间携带；不带时与引入前的报文逐字节相同。

    /// <summary>质询：本机发给对端「尚未通过重放校验的通道实例」的随机数（base64）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Challenge { get; init; }

    /// <summary>质询所针对的对端通道实例标识（<see cref="InstanceId"/>）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChallengeTarget { get; init; }

    /// <summary>对质询的回应：<c>HMAC-SHA256(密钥, 质询随机数 + "|" + 回应方通道实例标识)</c> 截前 8 字节的 hex。
    /// 只有持有集群密钥且正在运行的对端才算得出来——抓包重放的旧报文里没有针对本次质询的回应。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NonceEcho { get; init; }

    public static byte[] Encode(HeartbeatMessage m) => JsonSerializer.SerializeToUtf8Bytes(m);

    public static HeartbeatMessage? TryDecode(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize<HeartbeatMessage>(data); }
        catch { return null; }
    }
}

/// <summary>
/// 心跳监听绑定失败。消息带监听地址、端口、Win32 错误码与常见原因——引擎启动失败的重试日志里只有这句话，
/// 原始 SocketException 只说「在其上下文中，该请求的地址无效」，说不出是哪个地址、哪个端口、该怎么办。
/// </summary>
public sealed class HeartbeatBindException : InvalidOperationException
{
    public string Address { get; }
    public int Port { get; }
    public int NativeErrorCode { get; }

    internal HeartbeatBindException(string address, int port, SocketException inner)
        : base(Describe(address, port, inner), inner)
    {
        Address = address;
        Port = port;
        NativeErrorCode = inner.NativeErrorCode;
    }

    private static string Describe(string address, int port, SocketException ex)
    {
        var hint = ex.NativeErrorCode switch
        {
            10048 => "端口已被其它程序占用：用 netstat -ano | findstr :" + port + " 查占用者，或修改心跳端口",
            10049 => "该 IP 不在本机任何网卡上：核对 Self.LocalAddress 配置与网卡实际地址（ipconfig），改为本机现有地址",
            10013 => "权限不足：端口被系统保留或被其它账户独占",
            10047 => "网卡未启用 IPv4 协议",
            _ => "网卡驱动未就绪或系统网络栈异常，稍后重试",
        };
        return $"心跳监听绑定失败：地址 {address}，端口 {port}，Win32 错误 {ex.NativeErrorCode}（{ex.SocketErrorCode}）。{hint}";
    }
}

/// <summary>
/// 心跳协议版本。引入角色协调器（代次下限、切换会话、维护标记）的报文为版本 1；此前的报文没有版本字段。
/// 两节点只在版本一致时交换扩展字段；版本不一致时计划内切换被拒绝，非计划接管不受影响。
/// </summary>
public static class HeartbeatProtocol
{
    public const int Version = 1;

    /// <summary>心跳报文是否携带了本版本的协议版本标识（即对端是同版本的新节点）。</summary>
    public static bool IsCurrent(HeartbeatMessage msg) => msg.ProtocolVersion == Version;
}

/// <summary>
/// 心跳报文的扩展字段（每包由 <see cref="HeartbeatChannel.ExtensionProvider"/> 提供）。
/// 返回 null 表示本包按旧格式发——不带任何新字段，旧版本节点可以照常校验与接收。
/// </summary>
public sealed record HeartbeatExtension
{
    /// <summary>本机已持久化的代次下限。</summary>
    public long EpochFloor { get; init; }

    /// <summary>进行中的计划内切换标识；无会话为 null。</summary>
    public string? Transition { get; init; }

    /// <summary>本机是否处于维护模式。</summary>
    public bool InMaintenance { get; init; }
}

/// <summary>重放防护的判定结果（纯函数 <see cref="HeartbeatChannel.DecideReplay"/> 的返回值）。</summary>
internal enum HeartbeatAccept
{
    /// <summary>接受：同一实例且 Seq 严格递增，或新实例且时间戳在容差内。</summary>
    Accept,
    /// <summary>同一实例的 Seq 不大于已收到的最大值：重复包 / 乱序旧包 / 重放包。</summary>
    RejectReplay,
    /// <summary>来自已经退役的通道实例（对端已重启过）：旧抓包的重放。</summary>
    RejectRetired,
    /// <summary>新实例首次出现，但时间戳与本机相差超过容差：陈旧抓包的重放，或两机时钟严重不同步。</summary>
    RejectStale,
    /// <summary>报文不带时间戳/实例标识（旧版对端）：接受，但不具备重放防护。</summary>
    AcceptLegacy,
}

/// <summary>
/// 心跳通道收发器：一个 UDP 端口，既发也收（双端对称）。
/// 收与发各跑一条专属线程（非线程池）——实测教训（bench run10/11，209MB 级种子推送）：
/// 发送循环原挂在引擎主循环（线程池任务 + Task.Delay 轮询），初始全量推送把线程池打满后
/// 心跳断流 &gt;60s，对端误判死亡触发假故障切换。专属线程 + 同步 socket 调用使心跳
/// 完全独立于线程池调度与引擎循环的健康状况（发送侧经 StartSender 启动，见引擎）。
/// 可观测：收发异常与各类拒收都计数（HmacRejectCount 等）并经诊断日志出口限频留痕（同类首条立即输出，
/// 之后每 <see cref="DiagnosticInterval"/> 至多一条）——发布版里日志出口必须是 Warn 级别而不是 Debug，
/// 否则「发不出去」与「收不到」在日志里无从区分。
/// 自愈：本机监听地址被改动后 socket 失效（发送报地址不可用 / 非法套接字）时，接收线程按原监听端点重建 socket，
/// 地址恢复即恢复收发。
/// </summary>
/// <summary>心跳采样值（发送线程每周期读取；引擎在锁内给出角色快照，占用率由调用方事先读好）。
/// Cpu/Mem/Disk 缺省 null：单测与未接采样器的发送路径不携带占用率。</summary>
public readonly record struct HeartbeatSampleValue(
    int Role, int Health, bool VipHeld, long Epoch,
    int? Cpu = null, int? Mem = null, int? Disk = null);

public sealed class HeartbeatChannel : IAsyncDisposable
{
    /// <summary>首次见到新通道实例时，报文时间戳与本机时间允许的最大偏差。取值明显宽于引擎的时间偏差告警口径
    /// （&gt;60s 报错），避免时钟略偏的节点被判死；超过它的报文只可能是旧抓包重放或时钟严重失步。
    /// 超差并不等于判死：对端是同协议版本的活节点时，本机向它发出身份质询（见 <see cref="Challenge"/>），它用共享密钥
    /// 回应后即被接受——两机时钟相差再多也能恢复心跳；没有密钥的重放设备回应不了，照样被拒。</summary>
    public static readonly TimeSpan MaxTimestampSkew = TimeSpan.FromMinutes(10);

    /// <summary>质询有效期：到期仍未得到正确回应就换一个新的随机数重发（活的对端 1~2 个心跳周期内就会回应；
    /// 始终不回应的只可能是重放设备或不支持质询的旧版本，换随机数对它们没有影响）。</summary>
    internal static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(30);

    /// <summary>被质询方在后续心跳里携带回应的时长：要覆盖质询方丢失个别 UDP 报文的窗口。</summary>
    internal static readonly TimeSpan EchoLifetime = TimeSpan.FromSeconds(10);

    /// <summary>同类诊断日志的最小间隔。</summary>
    public static readonly TimeSpan DiagnosticInterval = TimeSpan.FromSeconds(60);

    /// <summary>重建 socket 失败后的重试间隔（监听地址尚未恢复时避免空转）。</summary>
    private const int RebuildRetryMs = 2000;

    private UdpClient _udp; // 接收线程重建时替换；读写经 Volatile / Interlocked
    private readonly IPEndPoint _listenEndpoint;
    private Thread? _recvThread;
    private Thread? _sendThread;
    private volatile bool _run = true;
    private long _seq;
    private readonly byte[]? _hmacKey; // null=未启用完整性校验（未配 token，明文兼容模式）
    private readonly Action<string>? _log; // 诊断日志出口（拒收原因、收发异常）；null=不输出
    private readonly IPAddress? _expectedPeer; // 审计缺陷 C2：来源 IP 白名单（配置的对端地址）
    private readonly string? _expectedCluster; // 期望集群名（配线错接防护；null=不校验）
    private readonly string? _clusterName; // 本机报文携带的集群名（null=不携带，旧版兼容）
    private readonly string _instanceId = HexCompat.ToHexString(CryptoCompat.SecureRandomBytes(8));
    private readonly ConcurrentDictionary<string, PeerReplayState> _peerState = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _retiredInstances = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastDiagUtc = new(StringComparer.OrdinalIgnoreCase);
    private long _hmacRejectCount;
    private long _sourceRejectCount;
    private long _clusterRejectCount;
    private long _sendErrorCount;
    private long _receiveErrorCount;
    private long _replayRejectCount;
    private long _retiredRejectCount;
    private long _staleRejectCount;
    private long _legacyAcceptCount;
    private long _socketRebuildCount;
    private long _challengeAcceptCount;
    private string? _lastSendError;
    private string? _lastReceiveError;

    /// <summary>经身份质询被接受的新通道实例数（两机时钟偏差超过容差、但确实是活的对端）。</summary>
    public long ChallengeAcceptCount => _challengeAcceptCount;

    // ---- 质询–回应状态（_challengeGate 保护）。只有配置了集群 Token（有 HMAC 密钥）时才使用：回应必须用密钥算，
    // 没有密钥就没有「只有活的对端才答得上来」这回事。
    private sealed class PendingChallenge
    {
        public string Nonce = "";          // 发给对端的随机数（base64）
        public string Target = "";         // 被质询的对端通道实例
        public string ExpectedEcho = "";  // 该随机数对应的正确回应（签发时算好；比对时不再持有密钥运算）
        public DateTime IssuedUtc;
    }

    private PendingChallenge? _challengeOut;     // 本机已发出、等待对端回应的质询
    private string? _echoChallenge;              // 对端发来的、本机需要回应的质询随机数
    private DateTime _echoUntilUtc;
    private readonly object _challengeGate = new();

    /// <summary>报文时间戳与质询计时所用时钟。生产恒为 UTC 系统时间；测试用它模拟「对端时钟与本机相差十余分钟」。</summary>
    internal Func<DateTime>? ClockOverrideForTest { get; set; }

    private DateTime Now() => ClockOverrideForTest?.Invoke() ?? DateTime.UtcNow;

    /// <summary>对端某来源的重放防护状态：最近接受的通道实例与该实例内已收到的最大 Seq。</summary>
    internal sealed class PeerReplayState
    {
        public string InstanceId = "";
        public long LastSeq = long.MinValue;
    }

    public string LocalNode { get; }
    public int Port { get; }

    /// <summary>HMAC 校验失败被丢弃的报文数（两节点 token 不一致时的可见观测指标）。</summary>
    public long HmacRejectCount => _hmacRejectCount;

    /// <summary>来源地址不符被拒收的报文数（防伪造观测指标；审计缺陷 C2）。</summary>
    public long SourceRejectCount => _sourceRejectCount;

    /// <summary>集群名不符被拒收的报文数（配线错接观测指标）。</summary>
    public long ClusterRejectCount => _clusterRejectCount;

    /// <summary>发送失败的次数（每次心跳周期至多 +1）。配合 <see cref="LastSendError"/> 区分「发不出去」与「收不到」。</summary>
    public long SendErrorCount => _sendErrorCount;

    /// <summary>接收循环的异常次数。</summary>
    public long ReceiveErrorCount => _receiveErrorCount;

    /// <summary>同一实例 Seq 不递增而被拒的报文数（重复 / 乱序旧包 / 重放）。</summary>
    public long ReplayRejectCount => _replayRejectCount;

    /// <summary>来自已退役通道实例而被拒的报文数（对端重启前的旧抓包重放）。</summary>
    public long RetiredRejectCount => _retiredRejectCount;

    /// <summary>新实例的时间戳超出容差而被拒的报文数（旧抓包重放，或两机时钟严重不同步）。</summary>
    public long StaleRejectCount => _staleRejectCount;

    /// <summary>不带时间戳/实例标识而被接受的报文数（旧版对端）。</summary>
    public long LegacyAcceptCount => _legacyAcceptCount;

    /// <summary>监听 socket 因地址变更等原因被重建的次数。</summary>
    public long SocketRebuildCount => _socketRebuildCount;

    /// <summary>最近一次发送失败的描述（含错误码与目标）；无失败为 null。</summary>
    public string? LastSendError => _lastSendError;

    /// <summary>最近一次接收异常的描述；无异常为 null。</summary>
    public string? LastReceiveError => _lastReceiveError;

    /// <summary>收到合法心跳时触发（已过滤本通道自己的包与重放包）。</summary>
    public event Action<HeartbeatMessage, IPEndPoint>? OnHeartbeat;

    /// <summary>
    /// 每包心跳的扩展字段来源（发送线程每周期调用；与采样委托一样只做内存读取）。null（缺省）=按旧格式发。
    /// 引擎在得知对端与本机同协议版本之后才提供它：旧版本节点重算报文校验码时会被未知字段改变字节而拒收，
    /// 滚动升级期间必须让旧节点照常收得到本机心跳。
    /// </summary>
    public Func<HeartbeatExtension?>? ExtensionProvider { get; set; }

    /// <param name="token">集群通信 Token（HMAC 密钥派生源，与传输层共用）；null=不启用报文校验。</param>
    /// <param name="diagnosticLog">诊断日志出口（拒收原因与处置提示、收发异常、同名节点告警；限频）。
    /// 调用方应接 WARN 级别：接 Debug 则发布版（Release 编译）一条都不落盘。null=不输出。</param>
    /// <param name="expectedPeerAddress">期望对端地址（审计缺陷 C2）：配置后仅接受该来源的心跳，
    /// 其余来源拒收——防内网第三机伪造对端心跳抑制接管或强迫在任主让位；无法解析为 IPv4 地址时不启用（仅留痕）。</param>
    /// <param name="clusterName">本机集群名（写入报文 Cluster 字段）与期望集群名（配线错接防护）——
    /// 报文携带值与期望不符时拒收计数；null/空=不携带也不校验（旧版对端/单测兼容）。</param>
    /// <exception cref="HeartbeatBindException">监听地址/端口绑定失败（消息含地址、端口、Win32 错误码与处置提示）。</exception>
    /// <exception cref="NotSupportedException">监听地址是 IPv6：当前版本仅支持 IPv4。</exception>
    /// <exception cref="InvalidOperationException">监听地址不是合法 IP。</exception>
    public HeartbeatChannel(string localNode, string listenAddress, int port,
        string? token = null, Action<string>? diagnosticLog = null, string? expectedPeerAddress = null,
        string? clusterName = null)
    {
        LocalNode = localNode;
        Port = port;
        _log = diagnosticLog;
        if (!string.IsNullOrWhiteSpace(expectedPeerAddress))
        {
            if (IPAddress.TryParse(expectedPeerAddress, out var peer) && peer.AddressFamily == AddressFamily.InterNetwork)
                _expectedPeer = peer;
            else
                Diag("peeraddr", $"配置的对端地址「{expectedPeerAddress}」不是 IPv4 地址，心跳来源白名单未启用（该地址的心跳将不校验来源）");
        }
        if (!string.IsNullOrWhiteSpace(clusterName))
        {
            _clusterName = clusterName;
            _expectedCluster = clusterName;
        }
        // 密钥派生而非直接用 token 原文：token 同时承担 HTTP 头鉴权，隔离两条通道的密文暴露面
        _hmacKey = string.IsNullOrEmpty(token) ? null : HashCompat.Sha256HashData(Encoding.UTF8.GetBytes(token));
        _listenEndpoint = ResolveListenEndpoint(listenAddress, port);
        try
        {
            // UdpClient(IPEndPoint)：构造即建 socket 并绑定（缺省独占端口，双实例误配立即报错暴露）
            _udp = new UdpClient(_listenEndpoint);
        }
        catch (SocketException ex)
        {
            throw new HeartbeatBindException(listenAddress, port, ex);
        }
        _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "hotha-hb-recv" };
        _recvThread.Start();
    }

    private static IPEndPoint ResolveListenEndpoint(string listenAddress, int port)
    {
        if (string.IsNullOrEmpty(listenAddress) || listenAddress == "*")
            return new IPEndPoint(IPAddress.Any, port);
        if (IPAddress.TryParse(listenAddress, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork)
                throw new NotSupportedException($"心跳通道当前仅支持 IPv4：监听地址 {listenAddress} 是 IPv6 地址");
            return new IPEndPoint(ip, port);
        }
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
                var udp = Volatile.Read(ref _udp);
                IPEndPoint from = new(0, 0);
                var data = udp.Receive(ref from);
                var msg = HeartbeatMessage.TryDecode(data);
                if (msg is null || IsOwnPacket(msg, from)) continue; // 忽略坏包与本通道自己的环回包
                if (!SourceAllowed(from.Address)) continue; // 来源不符：拒收（防伪造，见 SourceRejectCount）
                if (!ClusterAllowed(msg)) continue; // 集群名不符：拒收（配线错接防护）
                if (!VerifyHmac(msg)) continue; // 校验失败：丢弃并计数（见 HmacRejectCount）
                NoteChallenge(msg);             // 对端质询本通道实例：记下以便回应（放在重放判定之前，见方法注释）
                if (!AcceptReplay(msg, from)) continue; // 重放 / 陈旧报文：丢弃并计数
                if (string.Equals(msg.Node, LocalNode, StringComparison.Ordinal))
                    Diag("samenode", $"对端心跳的节点名「{msg.Node}」与本机相同——节点名在集群内必须唯一"
                                     + "（同名会让日志、状态与仲裁无法区分两台机器）；请修改其中一台的节点名并重新保存");
                try { OnHeartbeat?.Invoke(msg, from); }
                catch (Exception ex) { Diag("handler", $"心跳处理回调异常: {ex.GetType().Name}: {ex.Message}"); }
            }
            catch (ObjectDisposedException)
            {
                if (!_run) break; // 停机关闭 socket
                // 本机监听地址被改动 / 发送侧判定 socket 失效：按原端点重建；地址尚未恢复则等一会再试
                if (!TryRebuildSocket()) Thread.Sleep(RebuildRetryMs);
            }
            catch (SocketException ex)
            {
                if (!_run) break; // 停机关闭 socket
                _receiveErrorCount++;
                _lastReceiveError = $"Win32 错误 {ex.NativeErrorCode}（{ex.SocketErrorCode}）";
                // 10054 等暂态（对端服务重启窗口的 ICMP 端口不可达）：稍歇继续；地址失效类错误走重建
                if (IsLocalSocketFailure(ex.NativeErrorCode)) TryRebuildSocket();
                else Thread.Sleep(50);
                Diag("recv", $"心跳接收异常（监听 {_listenEndpoint}，{_lastReceiveError}）——{ReceiveHint(ex.NativeErrorCode)}");
            }
            catch (Exception ex)
            {
                if (!_run) break;
                _receiveErrorCount++;
                _lastReceiveError = ex.Message;
                Diag("recv", $"心跳接收异常（监听 {_listenEndpoint}）: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static string ReceiveHint(int code) => code switch
    {
        10054 => "对端服务重启窗口的 ICMP 端口不可达，属暂态，继续接收",
        _ => "若持续出现，请检查网卡与本机监听地址是否被改动",
    };

    /// <summary>发送/接收异常里表示「本地 socket 已失效」（而非网络暂态）的错误码：
    /// 10038 非法套接字、10049 地址不在本机（监听地址被从网卡移除）、10050 网络已断、10041 地址族不支持。</summary>
    internal static bool IsLocalSocketFailure(int nativeErrorCode) =>
        nativeErrorCode is 10038 or 10049 or 10050 or 10041;

    /// <summary>按原监听端点重建 socket。成功返回 true；地址尚未回到网卡上（10049）等情况返回 false，由调用方稍后重试。</summary>
    private bool TryRebuildSocket()
    {
        if (!_run) return false;
        try
        {
            var fresh = new UdpClient(_listenEndpoint);
            var old = Interlocked.Exchange(ref _udp, fresh);
            try { old.Dispose(); } catch { /* 已关 */ }
            Interlocked.Increment(ref _socketRebuildCount);
            _lastSendError = null;
            _lastReceiveError = null;
            Diag("rebuild", $"心跳 socket 已按监听端点 {_listenEndpoint} 重建（本机监听地址曾变更）");
            return true;
        }
        catch (Exception ex)
        {
            Diag("rebuild", $"心跳 socket 重建失败（监听端点 {_listenEndpoint}）: {ex.Message}——监听地址恢复到网卡后自动重建");
            return false;
        }
    }

    /// <summary>发送侧判定 socket 失效：关掉现有 socket 让接收线程醒来去重建。</summary>
    private void RequestRebuild()
    {
        try { _udp.Dispose(); } catch { /* 接收线程会重建 */ }
    }

    /// <summary>本通道自己发出的报文：按报文里的通道实例标识识别（同机多进程/多通道拓扑下来源地址分不出彼此）。
    /// 旧版对端不带标识时退回按来源判断：来源端口与本通道相同，且来源地址就是本通道的绑定地址；
    /// 通配绑定（0.0.0.0）下再要求节点名与本机相同——同机的另一个节点进程来源也是本机地址，不能误丢。</summary>
    private bool IsOwnPacket(HeartbeatMessage msg, IPEndPoint from)
    {
        if (msg.InstanceId is not null) return msg.InstanceId == _instanceId;
        if (from.Port != Port) return false;
        var bound = _listenEndpoint.Address;
        if (!bound.Equals(IPAddress.Any)) return from.Address.Equals(bound);
        return LocalAddressCache.Contains(from.Address) && string.Equals(msg.Node, LocalNode, StringComparison.Ordinal);
    }

    /// <summary>
    /// 重放防护。每个来源记录「最近接受的通道实例 + 该实例内最大 Seq」：
    ///  - 同一实例：Seq 必须严格递增，否则是重复包 / 乱序旧包 / 重放包；
    ///  - 新实例（对端重启）：时间戳须在容差内，且不是已经退役过的实例；
    ///  - 新实例的时间戳超出容差（两机时钟偏差过大，或旧抓包重放）：先拒收并向它发出身份质询——
    ///    它带着针对该质询、用集群密钥算出的回应再来时才接受。没有密钥的重放设备过不了这一关；
    ///    而活的对端不受时钟偏差影响。不带协议版本（不认识质询字段）的对端不质询，维持拒收。
    /// 验证顺序：坏包与自发包 → 来源 → 集群名 → HMAC → 本函数（重放判定只在完整性验证之后做）。
    /// </summary>
    private bool AcceptReplay(HeartbeatMessage msg, IPEndPoint from)
    {
        var key = from.Address + ":" + from.Port;
        _peerState.TryGetValue(key, out var state);
        var verdict = DecideReplay(state, _retiredInstances.ToArray(), msg, Now(), MaxTimestampSkew);
        switch (verdict)
        {
            case HeartbeatAccept.AcceptLegacy:
                _legacyAcceptCount++;
                Diag("legacy", $"对端心跳不带时间戳/实例标识（旧版本 HotHA），不具备重放防护——建议两节点同窗升级");
                return true;
            case HeartbeatAccept.Accept:
                TrackAccepted(state ??= _peerState.GetOrAdd(key, _ => new PeerReplayState()), msg);
                return true;
            case HeartbeatAccept.RejectReplay:
                _replayRejectCount++;
                Diag("replay", $"拒绝重复/重放的心跳报文（来源 {key}，Seq {msg.Seq} 不大于已收到的 {state?.LastSeq}）");
                return false;
            case HeartbeatAccept.RejectRetired:
                _retiredRejectCount++;
                Diag("replay", $"拒绝来自对端已重启前旧实例的心跳报文（来源 {key}）");
                return false;
            default: // RejectStale
                _staleRejectCount++;
                if (ChallengeAnswered(msg))
                {
                    Interlocked.Increment(ref _challengeAcceptCount);
                    TrackAccepted(state ??= _peerState.GetOrAdd(key, _ => new PeerReplayState()), msg);
                    Diag("challenge", $"对端通道实例 {msg.InstanceId} 的报文时间戳与本机相差 "
                                      + SkewMinutes(msg) + " 分钟，已通过对端的身份质询并接受其心跳——"
                                      + "心跳已恢复，但两台服务器的时钟不同步会影响日志时间线与文件新旧判断，请尽快校时（w32tm /resync）");
                    return true;
                }
                IssueChallenge(msg);
                Diag("stale", $"拒绝时间戳过期的心跳报文（来源 {key}，与发送方实例 {msg.InstanceId} 首次通信，"
                              + $"时间戳与本机相差 {SkewMinutes(msg)} 分钟，"
                              + $"容差 {MaxTimestampSkew.TotalMinutes:0} 分钟），已向该实例发出身份质询——"
                              + "若对端是正在运行的同版本节点，它回应后即恢复；若非重放，请检查两节点时间同步（w32tm /query /status）");
                return false;
        }
    }

    /// <summary>把一个新接受的报文记入该来源的状态：换实例时旧实例退役（对端重启前抓的包此后重放不出来）。</summary>
    private void TrackAccepted(PeerReplayState state, HeartbeatMessage msg)
    {
        lock (state)
        {
            if (state.InstanceId.Length > 0 && state.InstanceId != msg.InstanceId)
            {
                _retiredInstances.Enqueue(state.InstanceId);
                while (_retiredInstances.Count > 32 && _retiredInstances.TryDequeue(out _)) { }
            }
            state.InstanceId = msg.InstanceId ?? "";
            state.LastSeq = msg.Seq;
        }
    }

    /// <summary>报文时间戳与本机时钟的偏差（分钟，带符号：正=报文比本机早）。</summary>
    private string SkewMinutes(HeartbeatMessage msg) =>
        msg.Ts is { } ts ? (Now() - DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime).TotalMinutes.ToString("0.#") : "?";

    /// <summary>
    /// 对端质询本通道实例时记下，随后的心跳带回应。必须在重放判定之前处理：质询方正因为时钟偏差拒收本机的报文，
    /// 本机若同样拒收它的报文，双方就永远建立不起来。能走到这里的报文已通过来源白名单与 HMAC 校验——
    /// 多带一个回应不构成风险：回应只对「发来这个随机数的一方」证明「本机持有密钥且在运行」，而这本来就是事实。
    /// </summary>
    private void NoteChallenge(HeartbeatMessage msg)
    {
        if (_hmacKey is null || msg.Challenge is null || msg.ChallengeTarget != _instanceId) return;
        lock (_challengeGate)
        {
            if (_echoChallenge == msg.Challenge) return;
            _echoChallenge = msg.Challenge;
            _echoUntilUtc = Now() + EchoLifetime;
        }
    }

    /// <summary>报文是否带着本机已发出质询的正确回应。是则清掉该质询（不再重发）并返回 true。</summary>
    private bool ChallengeAnswered(HeartbeatMessage msg)
    {
        if (_hmacKey is null || msg.InstanceId is null || msg.NonceEcho is null) return false;
        lock (_challengeGate)
        {
            if (_challengeOut is not { } pending || pending.Target != msg.InstanceId) return false;
            if (!SameSecret(pending.ExpectedEcho, msg.NonceEcho)) return false;
            _challengeOut = null;
            return true;
        }
    }

    /// <summary>向「时间戳超出容差的新通道实例」发出身份质询：同一实例的质询在有效期内不重复签发。
    /// 对端不认识质询字段（协议版本不一致）时不签发——那种对端维持原有的拒收行为。</summary>
    private void IssueChallenge(HeartbeatMessage msg)
    {
        if (_hmacKey is null || msg.InstanceId is null || !HeartbeatProtocol.IsCurrent(msg)) return;
        lock (_challengeGate)
        {
            var now = Now();
            if (_challengeOut is { } pending && pending.Target == msg.InstanceId && now - pending.IssuedUtc <= ChallengeLifetime)
                return;
            var nonce = Convert.ToBase64String(CryptoCompat.SecureRandomBytes(16));
            _challengeOut = new PendingChallenge
            {
                Nonce = nonce,
                Target = msg.InstanceId,
                ExpectedEcho = ComputeEcho(nonce, msg.InstanceId),
                IssuedUtc = now,
            };
        }
    }

    /// <summary>质询的回应：HMAC-SHA256(密钥, 随机数 + "|" + 回应方通道实例标识) 截前 8 字节的 hex。纯函数，单测直测。</summary>
    internal string ComputeEcho(string nonce, string responderInstanceId)
    {
        using var h = new HMACSHA256(_hmacKey!);
        var mac = h.ComputeHash(Encoding.UTF8.GetBytes(nonce + "|" + responderInstanceId));
        var prefix = new byte[8];
        Buffer.BlockCopy(mac, 0, prefix, 0, 8);
        return HexCompat.ToHexString(prefix);
    }

    /// <summary>两个 hex 串逐字节等长比较（用时与首个不同位置无关）。</summary>
    private static bool SameSecret(string a, string b)
    {
        if (a.Length != b.Length) return false;
        var diff = 0;
        for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    /// <summary>重放判定（纯函数，单测直测）。state=该来源此前的状态；retired=已退役的通道实例标识。</summary>
    internal static HeartbeatAccept DecideReplay(PeerReplayState? state, IReadOnlyCollection<string> retired,
        HeartbeatMessage msg, DateTime nowUtc, TimeSpan maxSkew)
    {
        if (msg.Ts is null || msg.InstanceId is null) return HeartbeatAccept.AcceptLegacy;
        if (state is not null && state.InstanceId == msg.InstanceId)
            return msg.Seq > state.LastSeq ? HeartbeatAccept.Accept : HeartbeatAccept.RejectReplay;
        if (retired.Contains(msg.InstanceId)) return HeartbeatAccept.RejectRetired;
        var skew = nowUtc - DateTimeOffset.FromUnixTimeMilliseconds(msg.Ts.Value).UtcDateTime;
        return skew.Duration() <= maxSkew ? HeartbeatAccept.Accept : HeartbeatAccept.RejectStale;
    }

    /// <summary>来源地址白名单（审计缺陷 C2）：配置了对端地址时仅接受该来源；
    /// IPv4-mapped IPv6 归一后比较。不匹配拒收并计数，限频提示（观测配置漂移）。</summary>
    private bool SourceAllowed(IPAddress remote)
    {
        if (_expectedPeer is null) return true;
        var a = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        var b = _expectedPeer.IsIPv4MappedToIPv6 ? _expectedPeer.MapToIPv4() : _expectedPeer;
        if (a.Equals(b)) return true;
        Interlocked.Increment(ref _sourceRejectCount);
        Diag("source", $"心跳来源 {a} 与配置对端 {b} 不符，拒收（防伪造；若为部署变更请同步两端配置，否则检查是否有第三台机器在向本机发心跳）");
        return false;
    }

    /// <summary>集群名校验：本通道配置了期望集群名时，报文携带 Cluster 且不匹配 → 拒收
    /// （HMAC 防伪造在前，本层防的是「凭据相同但属另一集群的对端」——多集群同广播域配线错接场景）。
    /// 报文未携带 Cluster（旧版对端）→ 放行（兼容期），限频提示。</summary>
    private bool ClusterAllowed(HeartbeatMessage msg)
    {
        if (_expectedCluster is null) return true;
        if (msg.Cluster is null)
        {
            Diag("cluster", "心跳报文未携带集群名（旧版对端），放行");
            return true;
        }
        if (string.Equals(msg.Cluster, _expectedCluster, StringComparison.OrdinalIgnoreCase)) return true;
        Interlocked.Increment(ref _clusterRejectCount);
        Diag("cluster", $"心跳携带集群名「{msg.Cluster}」与本机期望「{_expectedCluster}」不符，拒收（两套集群配线错接？请核对本机加入的集群与对端地址）");
        return false;
    }

    /// <summary>校验报文 HMAC（审计缺陷 C2 修复后语义）：启用校验（配了 token）时报文必须携带
    /// 匹配的 Hmac——无 Hmac 字段同样拒收并计数（V1 无旧版对端，「兼容放行」只会给伪造留门）。
    /// 发送与接收两侧用默认 JSON 序列化选项，同一对象重序列化字节一致，
    /// 因此「置 Hmac=null 后重序列化再重算」可与发送端逐字节对齐。比较用常量时间（CryptoCompat.FixedTimeEquals）。</summary>
    private bool VerifyHmac(HeartbeatMessage msg)
    {
        if (_hmacKey is null) return true;
        if (msg.Hmac is null)
        {
            Interlocked.Increment(ref _hmacRejectCount);
            Diag("hmac", "收到无 Hmac 字段的心跳报文，拒收（对端未配置 Token 或为伪造报文；两节点 Token 须一致，请重新配对）");
            return false;
        }
        var computed = Encoding.ASCII.GetBytes(ComputeHmac(msg with { Hmac = null }));
        var presented = Encoding.ASCII.GetBytes(msg.Hmac);
        if (CryptoCompat.FixedTimeEquals(computed, presented)) return true;
        Interlocked.Increment(ref _hmacRejectCount);
        Diag("hmac", $"心跳 Hmac 校验失败，拒收（两节点 Token 不一致——配对失败或单侧改过 token.txt；请重新配对或同步两节点的 token.txt）");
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

    /// <summary>构造一条带序号、时间戳、实例标识与 HMAC 的心跳报文（发送线程与 SendAsync 共用同一构造，保证字节级一致）。
    /// extension 为 null 时报文与引入扩展字段之前逐字节相同；非 null 时追加协议版本与三个协调字段。</summary>
    private HeartbeatMessage BuildMessage(int role, int health, bool vipHeld, long epoch,
        int? cpu = null, int? mem = null, int? disk = null, HeartbeatExtension? extension = null)
    {
        var msg = new HeartbeatMessage
        {
            Node = LocalNode,
            Cluster = _clusterName, // 接收端据此做配线错接校验（null=不携带）
            Role = role,
            Health = health,
            VipHeld = vipHeld,
            Epoch = epoch,
            Seq = Interlocked.Increment(ref _seq),
            Cpu = cpu,
            Mem = mem,
            Disk = disk,
            Ts = new DateTimeOffset(Now()).ToUnixTimeMilliseconds(),
            InstanceId = _instanceId
        };
        if (extension is not null)
        {
            // 身份质询与回应只在协议版本一致的对端之间携带（旧版本对端重算校验码时不认识这些字段会拒收）
            var (challenge, challengeTarget, echo) = PendingChallengeFields(Now());
            msg = msg with
            {
                ProtocolVersion = HeartbeatProtocol.Version,
                EpochFloor = extension.EpochFloor,
                Transition = extension.Transition,
                InMaintenance = extension.InMaintenance,
                Challenge = challenge,
                ChallengeTarget = challengeTarget,
                NonceEcho = echo,
            };
        }
        if (_hmacKey is not null) msg = msg with { Hmac = ComputeHmac(msg) };
        return msg;
    }

    /// <summary>本包要携带的质询与回应：有效期内未获回应的质询（继续发）；对端发来的、仍在回应期内的质询的回应。</summary>
    private (string? Challenge, string? ChallengeTarget, string? Echo) PendingChallengeFields(DateTime now)
    {
        lock (_challengeGate)
        {
            string? challenge = null, challengeTarget = null, echo = null;
            if (_challengeOut is { } pending && now - pending.IssuedUtc <= ChallengeLifetime)
            {
                challenge = pending.Nonce;
                challengeTarget = pending.Target;
            }
            if (_echoChallenge is not null && now <= _echoUntilUtc) echo = ComputeEcho(_echoChallenge, _instanceId);
            return (challenge, challengeTarget, echo);
        }
    }

    /// <summary>向对端发送一次心跳（测试/手工路径）。单包失败不抛（网络层故障由 DeadThreshold 兜底），计入
    /// <see cref="SendErrorCount"/> 并留痕。sendPort 缺省 = Port（双机同端口）；单机自测可指定不同端口模拟双节点。</summary>
    public async Task SendAsync(string peerAddress, int role, int health, bool vipHeld, long epoch, int? sendPort = null,
        int? cpu = null, int? mem = null, int? disk = null, HeartbeatExtension? extension = null)
    {
        var udp = Volatile.Read(ref _udp);
        try
        {
            var bytes = HeartbeatMessage.Encode(BuildMessage(role, health, vipHeld, epoch, cpu, mem, disk, extension));
            await udp.SendAsync(bytes, bytes.Length, peerAddress, sendPort ?? Port);
        }
        catch (Exception ex)
        {
            OnSendFailure(ex, peerAddress, sendPort ?? Port, udp);
        }
    }

    /// <summary>发送失败处理：计数、留痕（首条立即、之后限频）；本地 socket 失效则触发重建。
    /// 只有失败的那个 socket 仍是当前 socket（或无从得知是哪个）时才触发——接收线程刚换上新 socket 的瞬间，
    /// 旧 socket 的失败不代表新 socket 坏了。</summary>
    private void OnSendFailure(Exception ex, string peerAddress, int port, UdpClient? failedSocket)
    {
        _sendErrorCount++;
        var code = (ex as SocketException)?.NativeErrorCode ?? -1;
        _lastSendError = (ex is SocketException ? $"Win32 错误 {code}（{ex.Message}）" : $"{ex.GetType().Name}: {ex.Message}")
                         + $" → {peerAddress}:{port}";
        Diag("send", $"心跳发送失败（本机监听 {_listenEndpoint} → {peerAddress}:{port}，{_lastSendError}）——"
                     + (code is 1231 or 1232 ? "对端地址不可达：无路由或链路断，核对对端地址与网卡；" : "持续失败将导致对端判本机死亡；")
                     + "对端收不到本机心跳时先看这一条");
        if (ex is ObjectDisposedException || IsLocalSocketFailure(code))
        {
            if (failedSocket is null || ReferenceEquals(Volatile.Read(ref _udp), failedSocket)) RequestRebuild();
        }
    }

    /// <summary>心跳采样（发送线程每周期调用）。</summary>
    public delegate HeartbeatSampleValue HeartbeatSample();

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
                var udp = Volatile.Read(ref _udp);
                try
                {
                    var sampleValue = sample();
                    var extension = ExtensionProvider?.Invoke(); // null=旧格式：对端尚未确认为同协议版本
                    var bytes = HeartbeatMessage.Encode(BuildMessage(
                        sampleValue.Role, sampleValue.Health, sampleValue.VipHeld, sampleValue.Epoch,
                        sampleValue.Cpu, sampleValue.Mem, sampleValue.Disk, extension));
                    udp.Send(bytes, bytes.Length, peerAddress, port);
                }
                catch (Exception ex)
                {
                    // 单包发送失败不致命：下一轮重发；但必须计数并限频留痕
                    OnSendFailure(ex, peerAddress, port, udp);
                }
            }
            var remain = (int)(next - DateTime.UtcNow).TotalMilliseconds;
            // 分片睡（≤200ms）：停机时 Dispose 的 join 不必等满一个心跳周期
            Thread.Sleep(Math.Max(10, Math.Min(remain, 200)));
        }
    }

    /// <summary>限频诊断：同类消息首条立即输出，之后每 <see cref="DiagnosticInterval"/> 至多一条。</summary>
    private void Diag(string category, string message)
    {
        if (_log is null) return;
        var now = DateTime.UtcNow;
        if (_lastDiagUtc.TryGetValue(category, out var last) && now - last < DiagnosticInterval) return;
        _lastDiagUtc[category] = now;
        try { _log(message); } catch { /* 日志出口异常不得影响收发 */ }
    }

    /// <summary>作废当前 socket（测试用）：模拟本机监听地址被改动后 socket 失效，验证接收线程能自行重建。</summary>
    internal void InvalidateSocketForTest() => RequestRebuild();

    public async ValueTask DisposeAsync()
    {
        _run = false;
        try { _udp.Dispose(); } catch { /* 已关 */ } // 关闭 socket 让两条专属线程退出阻塞调用
        _sendThread?.Join(TimeSpan.FromSeconds(2));
        if (_recvThread is not null)
        {
            try { _recvThread.Join(TimeSpan.FromSeconds(2)); } catch { /* 停止路径 */ }
        }
        await Task.CompletedTask;
    }
}

/// <summary>本机全部 IPv4 单播地址的短时缓存（自发包判定用；网卡枚举有几毫秒开销，不逐包做）。</summary>
internal static class LocalAddressCache
{
    private static readonly object Gate = new();
    private static HashSet<string> _addresses = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _refreshedUtc = DateTime.MinValue;

    public static bool Contains(IPAddress address)
    {
        lock (Gate)
        {
            _ = Current();
            return _addresses.Contains(address.ToString());
        }
    }

    private static HashSet<string> Current()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _refreshedUtc < TimeSpan.FromSeconds(30)) return _addresses;
            var fresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var nic in NetworkSnapshot.Capture())
                    foreach (var addr in nic.Addresses) fresh.Add(addr.Ip);
            }
            catch { /* 枚举失败沿用旧缓存 */ }
            _addresses = fresh;
            _refreshedUtc = DateTime.UtcNow;
            return _addresses;
        }
    }
}
