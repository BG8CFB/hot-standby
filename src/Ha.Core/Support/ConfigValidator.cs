using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>
/// 集群配置的空值归一与校验（AGT-04 / SEC-11）。所有会落盘或进引擎的配置入口在写入/应用前都应过这里。
///
/// 归一（Normalize，就地修改并返回同一对象）：子对象与集合的 null 变为空对象/空列表，列表里的 null 元素剔除，
/// 地址与名称去首尾空白，空白的可空字符串归一——读取侧（ConfigMigrator.Migrate）每次都会做，手改文件、
/// rawop、导入、对端推送写出的显式 null 不再有机会进入引擎（null 的 Failback/AppMonitor/SyncJobs/ExtraLinks
/// 会让引擎循环每轮 NRE）。
///
/// 校验（Validate，须在归一之后调用）：只拦「会让服务起不来或引擎持续异常」的结构性问题，返回可直接展示给
/// 管理员的中文原因；不替管理员做策略选择。规则清单见各校验段的注释。
///
/// 本机地址判定（Self.LocalAddress 与附加链路的 LocalAddress）：空或 "*" = 自动/任意地址，放行；IPv4 字面量
/// 必须是本机某块网卡当前持有的地址，否则心跳套接字绑定失败、引擎启动重试 5 分钟后放弃。枚举失败时无法判定，
/// 按放行处理——不因校验器自身的不确定而拒绝配置。
/// </summary>
public static class ConfigValidator
{
    /// <summary>归一并校验。返回同一对象（已归一）与错误列表；错误列表为空表示可用。</summary>
    public static (ClusterConfig Config, IReadOnlyList<string> Errors) NormalizeAndValidate(ClusterConfig cfg)
    {
        Normalize(cfg);
        return (cfg, Validate(cfg));
    }

    /// <summary>就地归一（见类注释），返回同一对象。</summary>
    public static ClusterConfig Normalize(ClusterConfig cfg)
    {
        cfg.Name = (cfg.Name ?? "").Trim();
        cfg.PairingToken = NormalizeNullable(cfg.PairingToken);
        cfg.Self ??= new NodeInfo();
        NormalizeNode(cfg.Self);
        cfg.Peer ??= new NodeInfo();
        NormalizeNode(cfg.Peer);
        cfg.Heartbeat ??= new HeartbeatConfig();
        NormalizeHeartbeat(cfg.Heartbeat);
        cfg.Vip ??= new VipConfig();
        cfg.Vip.Ip = (cfg.Vip.Ip ?? "").Trim();
        cfg.Vip.AdapterName = NormalizeNullable(cfg.Vip.AdapterName);
        cfg.Vip.FailoverAdapterName = NormalizeNullable(cfg.Vip.FailoverAdapterName);
        cfg.Failback ??= new FailbackConfig();
        cfg.Failback.Policy = string.IsNullOrWhiteSpace(cfg.Failback.Policy) ? "Manual" : cfg.Failback.Policy.Trim();
        cfg.Switchover ??= new SwitchoverConfig();
        cfg.AppMonitor ??= new AppMonitorConfig();
        cfg.GuardedServices = NormalizeList(cfg.GuardedServices);
        cfg.TransferAddresses = NormalizeList(cfg.TransferAddresses);
        cfg.SyncJobs = (cfg.SyncJobs ?? new List<SyncJobDefinition>())
            .Where(j => j is not null)
            .Select(NormalizeJob)
            .ToList();
        cfg.EventHooks = (cfg.EventHooks ?? new List<EventHookConfig>())
            .Where(h => h is not null)
            .Select(NormalizeHook)
            .ToList();
        return cfg;
    }

    /// <summary>校验已归一的配置。返回按字段顺序排列的错误列表。</summary>
    public static IReadOnlyList<string> Validate(ClusterConfig cfg)
    {
        var errors = new List<string>();
        void Fail(string message) => errors.Add(message);

        if (cfg.Self.Name.Length == 0) Fail("本机节点名不能为空");

        // 虚拟 IP：合法 IP；前缀长度按地址族取范围（IPv4 0~32，IPv6 0~128）
        if (!IPAddress.TryParse(cfg.Vip.Ip, out var vip))
        {
            Fail($"虚拟 IP 格式无效：'{cfg.Vip.Ip}'");
        }
        else
        {
            var maxPrefix = vip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            if (cfg.Vip.PrefixLength < 0 || cfg.Vip.PrefixLength > maxPrefix)
                Fail($"子网前缀长度须在 0~{maxPrefix}（当前 {cfg.Vip.PrefixLength}）");
        }

        // 节点地址：对端地址允许为空（待配对形态）；本机监听地址允许为空（自动探测）或 "*"
        CheckAddress(cfg.Self.LocalAddress, "本机心跳监听地址（Self.LocalAddress）", allowEmpty: true, allowAny: true, mustBeLocal: true, Fail);
        CheckAddress(cfg.Peer.PeerAddress, "对端地址（Peer.PeerAddress）", allowEmpty: true, allowAny: false, mustBeLocal: false, Fail);

        // 心跳：端口 1~65535；间隔与判死阈值取会让判死逻辑失真的界（行规 1~3s、3~10 次）
        CheckPort(cfg.Heartbeat.Port, "心跳端口（Heartbeat.Port）", Fail);
        CheckPort(cfg.Heartbeat.PeerPort, "对端心跳端口（Heartbeat.PeerPort）", Fail);
        CheckPort(cfg.Heartbeat.WitnessTcpPort, "见证 TCP 探测端口（WitnessTcpPort）", Fail);
        if (cfg.Heartbeat.IntervalMs is < 100 or > 60000) Fail($"心跳间隔须在 100ms~60s（当前 {cfg.Heartbeat.IntervalMs}ms）");
        if (cfg.Heartbeat.DeadThreshold is < 1 or > 60) Fail($"心跳判死阈值须在 1~60（当前 {cfg.Heartbeat.DeadThreshold}）");
        if (!IsProbeMode(cfg.Heartbeat.WitnessProbeMode))
            Fail($"见证探活方式须为 Icmp 或 Tcp（当前 '{cfg.Heartbeat.WitnessProbeMode}'）");
        if (cfg.Heartbeat.MaxReplicaLagSec is < 0 or > 86400)
            Fail($"接管数据新鲜度门控秒数须在 0~86400，0=关闭（当前 {cfg.Heartbeat.MaxReplicaLagSec}）");
        // 见证确认次数 ≤0 会让「见证连续可达满 N 窗」的判定恒真：见证不可达也放行接管。行规 1~60 窗
        if (cfg.Heartbeat.WitnessConfirmCount is < 1 or > 60)
            Fail($"见证确认次数须在 1~60（当前 {cfg.Heartbeat.WitnessConfirmCount}）");
        CheckHost(cfg.Heartbeat.WitnessAddress, "见证地址（WitnessAddress）", allowEmpty: true, Fail);
        foreach (var witness in cfg.Heartbeat.WitnessAddresses)
            CheckHost(witness, "附加见证地址（WitnessAddresses）", allowEmpty: false, Fail);

        // 附加心跳链路：对端地址必填（缺失的链路会被引擎静默跳过）；本机监听地址规则同主链路；端口 1~65535
        for (var i = 0; i < cfg.Heartbeat.ExtraLinks.Count; i++)
        {
            var link = cfg.Heartbeat.ExtraLinks[i];
            var label = $"附加心跳链路 {i + 1} ";
            CheckAddress(link.PeerAddress, $"{label}的对端地址", allowEmpty: false, allowAny: false, mustBeLocal: false, Fail);
            CheckAddress(link.LocalAddress, $"{label}的本机监听地址", allowEmpty: true, allowAny: true, mustBeLocal: true, Fail);
            CheckPort(link.Port, $"{label}的端口", Fail);
        }

        // 传输：端口 1~65535；附加传输地址必须是 IP 字面量（换路连接不做名称解析）
        CheckPort(cfg.TransferPort, "传输端口（TransferPort）", Fail);
        CheckPort(cfg.PeerTransferPort, "对端传输端口（PeerTransferPort）", Fail);
        foreach (var address in cfg.TransferAddresses)
        {
            if (!IPAddress.TryParse(address, out _))
                Fail($"附加传输地址格式无效：'{address}'");
        }

        // 同步任务：Id 非空且唯一（节点状态按 Id 记账，重复即互相覆盖）、名称非空。
        // Id 会被拼进文件名与路径（种子文件、台账、校验日志、SQL Server 备份子目录）——含路径分隔符、
        // 盘符冒号或「..」时会越出所属目录，所以限定字符集；"." 与 ".." 是目录别名，同样不接受
        var seenJobIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < cfg.SyncJobs.Count; i++)
        {
            var job = cfg.SyncJobs[i];
            if (job.Id.Length == 0) Fail($"第 {i + 1} 个同步任务缺少 Id");
            else if (!seenJobIds.Add(job.Id)) Fail($"同步任务 Id 重复：'{job.Id}'");
            else if (!IsSafeFileToken(job.Id))
                Fail($"同步任务 Id「{job.Id}」不合法：只能包含字母、数字、点、下划线、连字符，且不能是「.」或「..」");
            if (job.Name.Length == 0) Fail($"同步任务 '{job.Id}' 的名称为空");
        }

        // 事件钩子：触发器必须是引擎认识的六个之一（写错即永不触发），命令非空
        for (var i = 0; i < cfg.EventHooks.Count; i++)
        {
            var hook = cfg.EventHooks[i];
            if (!EventTriggers.All.Contains(hook.Trigger, StringComparer.OrdinalIgnoreCase))
                Fail($"第 {i + 1} 个事件钩子的触发器无效：'{hook.Trigger}'（可选 {string.Join("/", EventTriggers.All)}）");
            if (hook.Command.Length == 0) Fail($"事件钩子 [{hook.Trigger}] 的命令为空");
        }

        // 回切策略：未知取值会被当成 Manual 静默生效；负的门控秒数等于没有稳定期
        if (!cfg.Failback.Policy.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            && !cfg.Failback.Policy.Equals("Manual", StringComparison.OrdinalIgnoreCase))
            Fail($"回切策略须为 Auto 或 Manual（当前 '{cfg.Failback.Policy}'）");
        if (cfg.Failback.PeerStableSec < 0) Fail($"自动回切的心跳稳定时长不能为负（当前 {cfg.Failback.PeerStableSec}s）");
        if (cfg.Failback.ResyncGateSec < 0) Fail($"自动回切的追平时长不能为负（当前 {cfg.Failback.ResyncGateSec}s）");
        if (cfg.Failback.DeviationFiles < 0) Fail($"回切偏差文件数阈值不能为负（当前 {cfg.Failback.DeviationFiles}）");

        // 计划内切换的排空预算：预排空 0=跳过；终排空至少 5s（再短等于不容许任何滞后）；上限 30 分钟
        if (cfg.Switchover.PreDrainBudgetSec is < 0 or > 1800)
            Fail($"计划内切换预排空预算须在 0~1800 秒，0=跳过预排空（当前 {cfg.Switchover.PreDrainBudgetSec}s）");
        if (cfg.Switchover.DrainBudgetSec is < 5 or > 1800)
            Fail($"计划内切换排空预算须在 5~1800 秒（当前 {cfg.Switchover.DrainBudgetSec}s）");

        // 系统盘告警阈值：0=禁用，其余须是合法百分比
        if (cfg.DiskWarnPercent is < 0 or > 100)
            Fail($"系统盘告警阈值须在 0~100，0=禁用（当前 {cfg.DiskWarnPercent}）");

        return errors;
    }

    private static void NormalizeNode(NodeInfo node)
    {
        node.Name = (node.Name ?? "").Trim();
        node.PeerAddress = (node.PeerAddress ?? "").Trim();
        node.LocalAddress = (node.LocalAddress ?? "").Trim();
    }

    private static void NormalizeHeartbeat(HeartbeatConfig heartbeat)
    {
        heartbeat.WitnessAddress = NormalizeNullable(heartbeat.WitnessAddress);
        heartbeat.WitnessAddresses = NormalizeList(heartbeat.WitnessAddresses);
        heartbeat.WitnessProbeMode = string.IsNullOrWhiteSpace(heartbeat.WitnessProbeMode) ? "Icmp" : heartbeat.WitnessProbeMode.Trim();
        heartbeat.ExtraLinks = (heartbeat.ExtraLinks ?? new List<HeartbeatLink>())
            .Where(l => l is not null)
            .Select(link =>
            {
                link.LocalAddress = (link.LocalAddress ?? "").Trim();
                link.PeerAddress = (link.PeerAddress ?? "").Trim();
                return link;
            })
            .ToList();
    }

    private static SyncJobDefinition NormalizeJob(SyncJobDefinition job)
    {
        job.Id = (job.Id ?? "").Trim();
        job.Name = (job.Name ?? "").Trim();
        job.Settings ??= new Dictionary<string, string>();
        foreach (var key in job.Settings.Keys.ToList())
            job.Settings[key] ??= "";
        return job;
    }

    private static EventHookConfig NormalizeHook(EventHookConfig hook)
    {
        hook.Trigger = (hook.Trigger ?? "").Trim();
        hook.Command = (hook.Command ?? "").Trim();
        return hook;
    }

    private static List<string> NormalizeList(List<string>? list) =>
        (list ?? new List<string>())
            .Where(item => item is not null)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>空白的可空字符串归一为 null（null 是「未设置」的合法形态）。</summary>
    private static string? NormalizeNullable(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool IsProbeMode(string mode) =>
        mode.Equals("Icmp", StringComparison.OrdinalIgnoreCase) || mode.Equals("Tcp", StringComparison.OrdinalIgnoreCase);

    private static void CheckPort(int port, string label, Action<string> fail)
    {
        if (port is < 1 or > 65535) fail($"{label} 须在 1~65535（当前 {port}）");
    }

    private static void CheckPort(int? port, string label, Action<string> fail)
    {
        if (port.HasValue) CheckPort(port.Value, label, fail);
    }

    /// <summary>地址校验：空值 / "*" 是否放行由调用方决定；IP 字面量之外不接受任何写法。</summary>
    private static void CheckAddress(string value, string label, bool allowEmpty, bool allowAny, bool mustBeLocal, Action<string> fail)
    {
        if (value.Length == 0)
        {
            if (!allowEmpty) fail($"{label}不能为空");
            return;
        }
        if (value == "*")
        {
            if (!allowAny) fail($"{label}不能为 '*'：{value}");
            return;
        }
        if (!IPAddress.TryParse(value, out var address))
        {
            fail($"{label}格式无效：'{value}'");
            return;
        }
        if (mustBeLocal && !IsLocalAddress(address))
            fail($"{label} {value} 不是本机网卡地址（心跳套接字无法绑定）");
    }

    /// <summary>见证地址允许写主机名（ping 与 TCP 探测都按名称解析），但不接受 URL、带端口或空白等明显笔误。</summary>
    private static void CheckHost(string? value, string label, bool allowEmpty, Action<string> fail)
    {
        var host = value?.Trim() ?? "";
        if (host.Length == 0)
        {
            if (!allowEmpty) fail($"{label}不能为空");
            return;
        }
        var plausible = host.Length <= 255
                        && !host.Any(char.IsWhiteSpace)
                        && host.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':');
        if (!plausible) fail($"{label}格式无效：'{host}'");
    }

    /// <summary>能安全地拼进文件名 / 路径段的标识：字母、数字、点、下划线、连字符，且不是「.」「..」这两个目录别名。</summary>
    internal static bool IsSafeFileToken(string value)
    {
        if (value is "." or "..") return false;
        foreach (var c in value)
        {
            if (!(CharCompat.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-')) return false;
        }
        return true;
    }

    internal static bool IsLocalAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        // 0.0.0.0 / :: 是通配监听地址：与空、"*" 同义（心跳通道绑定任意地址），不是「别人的地址」
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        try
        {
            // 不按 OperationalStatus 过滤：网线拔出的网卡仍持有静态地址，应算本机地址；被禁用的网卡本身不再持有地址
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(address));
        }
        catch
        {
            return true; // 网络栈枚举失败：无法判定，放行
        }
    }
}
