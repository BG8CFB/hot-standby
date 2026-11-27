using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Cli;

/// <summary>标准输出口（提示与结果一律走标准输出；错误不进 stderr，便于脚本 2&gt;&amp;1 合并采集）。</summary>
internal interface IConsole
{
    void Write(string? text);
    void WriteLine(string? line);

    /// <summary>读一行确认输入。无输入流（无人值守、stdin 已关闭）时返回 null，调用方按「未确认」处理。</summary>
    string? ReadLine();

    string ReadToEnd();
}

/// <summary>控制管道调用面。生产实现是 hotha-control 命名管道；测试注入假实现，不触碰真实管道。</summary>
internal interface IControlChannel
{
    Task<ControlResponse> CallAsync(ControlRequest req, int timeoutMs = 15000, CancellationToken ct = default);
}

/// <summary>本机集群配置与通信 Token 的读写面（配置根目录 = HOTHA_CONFIG_DIR，缺省 %ProgramData%\HotHA）。</summary>
internal interface IClusterStore
{
    /// <summary>配置根目录（绝对路径）。</summary>
    string ConfigDir { get; }

    /// <summary>本机 cluster.json 的完整路径。</summary>
    string LocalConfigPath { get; }

    ClusterConfig? LoadLocal();

    ClusterConfig? LoadFile(string path);

    /// <summary>落盘配置；path 为 null 时写本机 cluster.json。</summary>
    void Save(ClusterConfig cfg, string? path = null);

    /// <summary>把含明文凭据的配置写到任意路径（对端配置导出）：与 Save 内容相同，但文件权限无条件收紧——
    /// 导出目标可能在桌面、System32 等标准用户可读的目录。</summary>
    void SaveSecret(ClusterConfig cfg, string path);

    (string Token, bool Created) GetOrCreateToken();

    (bool Adopted, string? Reason) AdoptPairingToken(string? pairingToken);
}

/// <summary>本机只读探测与诊断收集。</summary>
internal interface ILocalSystem
{
    bool IsAdmin();

    string MachineName { get; }

    string OsVersion { get; }

    List<(string Adapter, string Ip, int Prefix)> EnumerateIPv4();

    /// <summary>TCP 连通探测：连接建立即通，超时或被拒均不通（不抛）。</summary>
    Task<bool> TcpProbeAsync(string host, int port, int timeoutMs);

    /// <summary>收集一键诊断包，返回 zip 路径；失败抛异常。</summary>
    string CollectDiagnostics(string reason);
}

/// <summary>防火墙规则（安装期放行、卸载时移除、doctor 检查）。</summary>
internal interface IFirewall
{
    bool RuleExists(string ruleName);

    /// <summary>确保心跳、传输与探活 ICMP 规则就位；返回失败说明（空=全部成功）。</summary>
    List<string> EnsureAll(int heartbeatPort, int transferPort);

    void Remove(string ruleName);

    /// <summary>移除 HotHA 的全部防火墙规则（含附加心跳链路的 HotHA-Heartbeat-Extra-*）。返回失败说明（空=全部成功）。</summary>
    List<string> RemoveAll();
}

internal interface IVipHandle : IDisposable
{
    Task<string?> BindAsync();

    Task<string?> UnbindAsync();

    bool IsHeld();

    void BroadcastGratuitousArp();
}

internal interface IVipFactory
{
    IVipHandle Create(string ip, int prefix, Action<string> log);
}

/// <summary>hotha tls12 读写的注册表值。SChannel 两个协议开关影响本机全部程序；.NET 两个开关影响本机全部 .NET Framework 程序。</summary>
internal enum Tls12Setting
{
    SchannelClientEnabled,
    SchannelClientDisabledByDefault,
    SchannelServerEnabled,
    SchannelServerDisabledByDefault,
    NetFx64StrongCrypto,
    NetFx64SystemDefault,
    NetFx32StrongCrypto,
    NetFx32SystemDefault,
}

/// <summary>TLS 1.2 相关注册表值的读写面。生产实现写 HKLM（需管理员，无权限时抛 UnauthorizedAccessException）。</summary>
internal interface ITlsSettingsStore
{
    /// <summary>值的原始文本；null=未配置（键或值不存在）。</summary>
    string? Get(Tls12Setting setting);

    void Set(Tls12Setting setting, int value);

    /// <summary>删除值；值不存在时无操作。</summary>
    void Remove(Tls12Setting setting);
}

/// <summary>
/// 一条命令运行所需的全部外部依赖。生产入口用 <see cref="Production"/>；测试逐项换成假实现后直接调命令逻辑，
/// 不装服务、不连管道、不改注册表。
/// </summary>
internal sealed class CliDeps
{
    public IConsole Console { get; init; } = new RealConsole();

    public IControlChannel Control { get; init; } = new PipeControlChannel();

    public IServiceControllerFactory Services { get; init; } = new WindowsServiceFactory();

    public IClusterStore Cluster { get; init; } = new FileClusterStore();

    public ILocalSystem Local { get; init; } = new WindowsLocalSystem();

    public IFirewall Firewall { get; init; } = new NetshFirewall();

    public IVipFactory Vip { get; init; } = new VipManagerFactory();

    public ITlsSettingsStore Tls { get; init; } = new RegistryTlsSettingsStore();

    /// <summary>管理的 Windows 服务名（sc create 与安装器约定为 HotHA）。</summary>
    public string ServiceName { get; init; } = "HotHA";

    /// <summary>服务状态落定、到达目标状态的等待预算，start / stop / install / uninstall 共用。</summary>
    public TimeSpan ServiceWait { get; init; } = ServiceLifecycle.DefaultWait;

    /// <summary>等过渡态落定时的查询间隔。</summary>
    public TimeSpan ServicePoll { get; init; } = ServiceLifecycle.DefaultPoll;

    /// <summary>安装失败回滚时等待停止的预算：不超过正常等待预算。</summary>
    public TimeSpan RollbackWait =>
        ServiceLifecycle.RollbackWait < ServiceWait ? ServiceLifecycle.RollbackWait : ServiceWait;

    public static CliDeps Production() => new();
}
