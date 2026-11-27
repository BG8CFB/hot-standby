using System.IO;
using System.Text.Json;
using System.Windows;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;
using Ha.Net;
using Ha.Net.Transfer;
using Microsoft.Win32;

namespace Ha.Gui.Services;

// 配置向导的服务层之三：加入集群（规格 1/2 §4.2）与对端配置文件的导入导出。

/// <summary>连接主节点的结果种类：三种结局分开，界面不靠错误文本猜。</summary>
public enum JoinResultKind
{
    /// <summary>拿到了主节点下发的配置（在线配对或离线导入）。</summary>
    Joined,
    /// <summary>主节点连得上，但没有接受这次加入（配对码不正确、已过期、版本过旧等）。</summary>
    Rejected,
    /// <summary>连不上主节点（地址、端口、服务未运行、防火墙）。</summary>
    Unreachable,
}

/// <summary>连接主节点或导入配置文件的结果。Grant 是换到本机视角的集群配置（含集群密钥）。</summary>
public sealed record JoinResult(JoinResultKind Kind, ClusterConfig? Grant, string? Reason)
{
    public bool Ok => Kind == JoinResultKind.Joined && Grant is not null;
}

/// <summary>在线配对的底层调用：地址、端口、归一后的配对码。</summary>
public delegate Task<(bool Ok, ClusterConfig? Config, string? Error)> JoinCall(string address, int port, string code);

public static class WizardJoin
{
    /// <summary>
    /// 连接主节点：先直接连一下对端端口，再提交配对码。端口都连不上就是「连不上」；
    /// 端口连得上而配对没有成功，就是「主节点没有接受」，原因用返回的原文。
    /// </summary>
    public static async Task<JoinResult> ConnectAsync(IControlService service, string address, int port, string code, JoinCall? join = null)
    {
        var probe = await service.ProbeTcpAsync(address, port, 3000);
        if (!probe.Ok)
            return new JoinResult(JoinResultKind.Unreachable, null, null);
        var result = await (join ?? DefaultJoin)(address, port, code);
        return result.Ok && result.Config is not null
            ? new JoinResult(JoinResultKind.Joined, result.Config, null)
            : new JoinResult(JoinResultKind.Rejected, null, result.Error ?? "主节点没有返回集群配置");
    }

    // 网络请求放线程池：与向导里其它管道 / 网络调用同一约定，界面线程不做 IO
    private static Task<(bool Ok, ClusterConfig? Config, string? Error)> DefaultJoin(string address, int port, string code) =>
        Task.Run(() => TransferClient.JoinClusterAsync(address, port, code));

    /// <summary>读取主节点「导出对端配置文件」生成的文件。只读文件，不改本机任何状态。</summary>
    public static JoinResult ImportFile(string path)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ClusterConfig>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (cfg is null || string.IsNullOrEmpty(cfg.Name))
                return new JoinResult(JoinResultKind.Rejected, null, "所选文件不是 HotHA 的集群配置。请选择主节点「导出对端配置文件」生成的文件。");
            if (string.IsNullOrWhiteSpace(cfg.PairingToken))
                return new JoinResult(JoinResultKind.Rejected, null, "所选文件不是主节点导出的对端配置（里面没有集群密钥）。请在主节点点「导出对端配置文件」重新生成。");
            return new JoinResult(JoinResultKind.Joined, ConfigMigrator.Migrate(cfg), "已读取配置文件");
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException || ex is NotSupportedException)
        {
            return new JoinResult(JoinResultKind.Rejected, null, "无法读取所选文件：它不是 HotHA 的配置文件。请选择主节点「导出对端配置文件」生成的 .json 文件。");
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return new JoinResult(JoinResultKind.Rejected, null, "无法打开所选文件：" + ClusterStatusMapper.FirstSentence(ex.Message));
        }
    }

    /// <summary>
    /// 把主节点下发的配置落到本机：集群级字段以主节点为准；本机已有的节点本地字段（节点名、附加心跳链路、
    /// 传输地址、网卡名）保留（ConfigMirror.MergeIncoming）。本机心跳地址用加入页选的那块网卡；
    /// 虚拟 IP 的绑定网卡取主节点那块同名网卡，本机没有同名网卡时交给引擎按心跳网段自动选。
    /// </summary>
    /// <param name="grant">主节点下发的配置（已是本机视角）。</param>
    /// <param name="local">本机现有配置；null = 本机还没有配置。</param>
    /// <param name="heartbeatIp">本机心跳地址（已连接网卡上的地址）。</param>
    /// <param name="connectedAdapters">本机已连接的网卡名。</param>
    public static ClusterConfig BuildJoinConfig(ClusterConfig grant, ClusterConfig? local, string heartbeatIp,
        IReadOnlyCollection<string> connectedAdapters, string machineName)
    {
        var cfg = ConfigMirror.MergeIncoming(local, grant);
        // 节点名：本机配置过的名字保留；首次加入时用本机机器名——主节点下发的只是占位（空值或对端地址）
        var localName = local?.Self.Name ?? "";
        cfg.Self.Name = string.IsNullOrWhiteSpace(localName) || LooksLikeAddress(localName) ? machineName : localName;
        cfg.Self.LocalAddress = heartbeatIp.Trim();
        cfg.Self.HeartbeatPort = cfg.Heartbeat.Port;
        cfg.PreferPrimary = false; // 加入方是备节点

        // 绑定网卡：本机自己配置过的优先，其次是主节点那块同名的；都不在本机已连接的网卡里就交给引擎自动选
        var adapter = local is null ? grant.Vip.AdapterName : local.Vip.AdapterName ?? grant.Vip.AdapterName;
        cfg.Vip.AdapterName = adapter is not null && connectedAdapters.Contains(adapter) ? adapter : null;
        cfg.Vip.FailoverAdapterName = cfg.Vip.FailoverAdapterName is { } failover && connectedAdapters.Contains(failover) ? failover : null;
        ConfigValidator.Normalize(cfg);
        return cfg;
    }

    private static bool LooksLikeAddress(string text) => NetProbe.IsIPv4(text);

    /// <summary>
    /// 等待主节点心跳：引擎启动后每秒读一次状态，最多等 timeoutSeconds；返回是否收到对端心跳，
    /// 以及最后一次读到的失败（服务中途连不上的情况）。
    /// </summary>
    public static async Task<(bool? PeerAlive, PipeFailure? Failure)> WaitForPeerAsync(IControlService service,
        int timeoutSeconds, Action<TimeSpan>? onCountdown, CancellationToken ct)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            var status = await service.GetStatusAsync(ct);
            if (status.Ok)
            {
                if (status.Value!.PeerAlive) return (true, null);
            }
            else if (status.Failure!.Kind is PipeFailureKind.Unreachable or PipeFailureKind.AccessDenied)
                return (null, status.Failure);
            var left = deadline - DateTime.Now;
            if (left <= TimeSpan.Zero) break;
            onCountdown?.Invoke(left);
            await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), ct);
        }
        return (false, null);
    }

    /// <summary>
    /// 采纳主节点下发的集群密钥（双机密钥一致才能互相通信）。采用后必须把它从配置里清掉：
    /// 常规运行的本机配置不携带密钥。
    /// </summary>
    public static (bool Adopted, string? Warning) AdoptToken(ClusterConfig cfg, Func<string?, (bool Adopted, string? Reason)> adopt)
    {
        if (string.IsNullOrWhiteSpace(cfg.PairingToken))
        {
            cfg.PairingToken = null;
            return (false, "主节点没有随配置下发集群密钥，加入后两台服务器可能无法通信。请在主节点重新出示配对码后再加入。");
        }
        var (adopted, reason) = adopt(cfg.PairingToken);
        cfg.PairingToken = null;
        return (adopted, reason);
    }
}

/// <summary>「导出对端配置文件」（规格 1/2 §4.3）：文件含集群密钥，落盘时收紧文件权限。</summary>
public static class PeerConfigExport
{
    public const string DialogFilter = "对端配置文件 (*.json)|*.json";

    public static string DefaultFileName(DateTime now) => "HotHA-对端配置-" + now.ToString("yyyyMMdd") + ".json";

    /// <summary>本机集群密钥（导出文件要带上它，对端导入后两台机器的密钥一致）。</summary>
    public static string LocalToken() => NodeStateStore.GetOrCreateToken().Token;

    /// <summary>
    /// 弹保存对话框并导出。返回导出的文件路径；用户取消或导出失败返回 null（失败原因已弹窗告知）。
    /// tokenProvider 取本机集群密钥，测试里注入固定值，不读本机配置目录。
    /// </summary>
    public static string? Export(Window? owner, ClusterConfig cfg, Func<string> tokenProvider)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出对端配置文件",
            Filter = DialogFilter,
            FileName = DefaultFileName(DateTime.Now),
        };
        if (dialog.ShowDialog(owner) != true) return null;
        var path = dialog.FileName ?? "";
        try
        {
            var peer = PeerConfigExporter.BuildPeer(cfg);
            peer.PairingToken = tokenProvider();
            ConfigStore.SaveSecretFile(peer, path);
            OperationLog.Record("导出对端配置文件", true, "");
            MessageBoxEx.Show(owner, MsgBoxOptions.Notice("导出对端配置文件", "对端配置文件已导出。",
                "请把它拷贝到另一台服务器，在那台机器的配置向导里选「加入现有集群」，再点「导入配置文件」选择它。\n\n文件包含集群密钥，请用安全渠道传递，对端导入后请删除。"));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBoxEx.Error(owner, "导出对端配置文件", "对端配置文件没有导出。", "请换一个位置（例如桌面）再试。", ex.Message);
            return null;
        }
    }
}
