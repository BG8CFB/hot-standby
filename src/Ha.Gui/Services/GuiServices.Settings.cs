using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using System.Text;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Gui.Services;

/// <summary>页面的在途操作随主窗口关闭而取消：主窗口实现它，设置页经 IShell.OwnerWindow 取用。</summary>
public interface ILifetimeSource
{
    CancellationToken Lifetime { get; }
}

/// <summary>设置页各分组字段的标识 = 配置路径，服务端字段级错误按同名对应。</summary>
public static class SettingsField
{
    public const string ClusterName = "Name";
    public const string IntervalMs = "Heartbeat.IntervalMs";
    public const string DeadThreshold = "Heartbeat.DeadThreshold";
    public const string HeartbeatPort = "Heartbeat.Port";
    public const string TransferPort = "TransferPort";
    public const string TransferAddresses = "TransferAddresses";
    public const string PeerAddress = "Peer.PeerAddress";
    public const string PeerPort = "Heartbeat.PeerPort";
    public const string PeerTransferPort = "PeerTransferPort";
    public const string WitnessAddress = "Heartbeat.WitnessAddress";
    public const string WitnessAddresses = "Heartbeat.WitnessAddresses";
    public const string WitnessProbeMode = "Heartbeat.WitnessProbeMode";
    public const string WitnessTcpPort = "Heartbeat.WitnessTcpPort";
    public const string ProbeTimeoutMs = "Heartbeat.ProbeTimeoutMs";
    public const string WitnessConfirmCount = "Heartbeat.WitnessConfirmCount";
    public const string FailOnHeartbeatOnly = "Heartbeat.FailOnHeartbeatOnly";
    public const string StopAppsWhenIsolated = "Heartbeat.StopAppsWhenIsolated";
    public const string MaxReplicaLagSec = "Heartbeat.MaxReplicaLagSec";
    public const string VipIp = "Vip.Ip";
    public const string VipPrefix = "Vip.PrefixLength";
    public const string VipAdapter = "Vip.AdapterName";
    public const string VipFailoverAdapter = "Vip.FailoverAdapterName";
    public const string NicErrorDelayMs = "Vip.NicErrorDelayMs";
    public const string GratuitousArpCount = "Vip.GratuitousArpCount";
    public const string FailbackPolicy = "Failback.Policy";
    public const string PeerStableSec = "Failback.PeerStableSec";
    public const string ResyncGateSec = "Failback.ResyncGateSec";
    public const string VerifyBeforeSwitch = "Failback.VerifyBeforeSwitch";
    public const string DeviationFiles = "Failback.DeviationFiles";
    public const string GuardedServices = "GuardedServices";
    public const string AppMonitorEnabled = "AppMonitor.Enabled";
    public const string AppMonitorInterval = "AppMonitor.IntervalSec";
    public const string AppMonitorRestartLimit = "AppMonitor.RestartLimit";
    public const string AppMonitorWindow = "AppMonitor.WindowSec";
    public const string DiskWarnPercent = "DiskWarnPercent";

    /// <summary>改了要重启 HotHA 服务才生效的字段（监听端口与防火墙规则只在服务启动时建立）。</summary>
    public static readonly IReadOnlyList<string> RestartServiceFields = new[] { TransferPort };
}

/// <summary>数值字段的取值与校验。范围取统一校验器（ConfigValidator）的边界，不让界面比它更严（GUI-17 / GUI-33）。</summary>
public static class NumberField
{
    /// <summary>端口下界与 ConfigValidator / 向导同一口径（1~65535）：服务以 SYSTEM 运行可绑定 1024 以下端口，
    /// 界面拦在 1024 会让合法存量配置（离线保存、对端同步采纳的）无法应用本组任何修改。</summary>
    public const int PortMin = 1;
    public const int PortMax = 65535;

    /// <summary>整数文本在 [min, max] 内返回值，否则 null。</summary>
    public static int? Int(string? text, int min, int max) =>
        int.TryParse((text ?? "").Trim(), out var v) && v >= min && v <= max ? v : null;

    public static decimal? Decimal(string? text, decimal min, decimal max) =>
        decimal.TryParse((text ?? "").Trim(), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= min && v <= max ? v : null;

    public static string? IntError(string? text, int min, int max, string message) => Int(text, min, max) is null ? message : null;

    /// <summary>可留空的整数：留空返回 null。</summary>
    public static string? OptionalIntError(string? text, int min, int max, string message) =>
        (text ?? "").Trim().Length == 0 ? null : IntError(text, min, max, message);

    public static string? PortError(string? text) => IntError(text, PortMin, PortMax, $"请输入 {PortMin} 到 {PortMax} 之间的端口");

    public static string? OptionalPortError(string? text) =>
        OptionalIntError(text, PortMin, PortMax, $"请输入 {PortMin} 到 {PortMax} 之间的端口，或留空表示与本机相同");

    /// <summary>分号 / 逗号 / 换行分隔的地址清单。</summary>
    public static List<string> SplitList(string? text) =>
        (text ?? "").Split(new[] { ';', '；', '，', ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    public static string JoinList(IEnumerable<string?> items) => string.Join(";", items.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed class NetworkInput
{
    public string ClusterName { get; set; } = "";
    /// <summary>心跳间隔，秒（可带一位小数：存量配置可能是 1500 毫秒这样的值）。</summary>
    public string IntervalSec { get; set; } = "1";
    public string DeadThreshold { get; set; } = "5";
    public string HeartbeatPort { get; set; } = "5390";
    public string TransferPort { get; set; } = "5391";
    public string TransferAddresses { get; set; } = "";
    public string PeerAddress { get; set; } = "";
    public string PeerPort { get; set; } = "";
    public string PeerTransferPort { get; set; } = "";

    public static NetworkInput From(ClusterConfig cfg) => new()
    {
        ClusterName = cfg.Name ?? "",
        IntervalSec = (cfg.Heartbeat.IntervalMs / 1000m).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
        DeadThreshold = cfg.Heartbeat.DeadThreshold.ToString(),
        HeartbeatPort = cfg.Heartbeat.Port.ToString(),
        TransferPort = cfg.TransferPort.ToString(),
        TransferAddresses = NumberField.JoinList(cfg.TransferAddresses),
        PeerAddress = cfg.Peer.PeerAddress ?? "",
        PeerPort = cfg.Heartbeat.PeerPort?.ToString() ?? "",
        PeerTransferPort = cfg.PeerTransferPort?.ToString() ?? "",
    };

    public List<FieldError> Validate()
    {
        var e = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) e.Add(new FieldError(key, message));
        }
        Add(SettingsField.ClusterName, ClusterName.Trim().Length == 0 ? "请填写集群名" : null);
        Add(SettingsField.IntervalMs, NumberField.Decimal(IntervalSec, 0.1m, 60m) is null ? "请输入 0.1 到 60 之间的秒数（例如 1 或 1.5）" : null);
        Add(SettingsField.DeadThreshold, NumberField.IntError(DeadThreshold, 1, 60, "请输入 1 到 60 之间的次数"));
        Add(SettingsField.HeartbeatPort, NumberField.PortError(HeartbeatPort));
        Add(SettingsField.TransferPort, NumberField.PortError(TransferPort));
        Add(SettingsField.PeerAddress, PeerAddress.Trim().Length == 0 || NetProbe.IsIPv4(PeerAddress) ? null : "请输入对端的 IPv4 地址，或留空表示还没有加入");
        Add(SettingsField.PeerPort, NumberField.OptionalPortError(PeerPort));
        Add(SettingsField.PeerTransferPort, NumberField.OptionalPortError(PeerTransferPort));
        var extras = NumberField.SplitList(TransferAddresses);
        if (extras.Any(a => !NetProbe.IsIPv4(a))) e.Add(new FieldError(SettingsField.TransferAddresses, "附加传输地址请填写 IPv4 地址，多个地址用分号分隔"));

        // 端口两两不同：相同的话后建的那个监听会失败
        var hb = NumberField.Int(HeartbeatPort, NumberField.PortMin, NumberField.PortMax);
        var tp = NumberField.Int(TransferPort, NumberField.PortMin, NumberField.PortMax);
        if (hb is not null && hb == tp)
            e.Add(new FieldError(SettingsField.TransferPort, "传输端口不能与心跳端口相同"));
        var pp = NumberField.Int(PeerPort, NumberField.PortMin, NumberField.PortMax);
        var pt = NumberField.Int(PeerTransferPort, NumberField.PortMin, NumberField.PortMax);
        if (pp is not null && pp == pt)
            e.Add(new FieldError(SettingsField.PeerTransferPort, "对端的传输端口不能与对端的心跳端口相同"));
        return e;
    }

    /// <summary>只写本分组的字段；其余字段原样不动（配置可能已被别处更新）。</summary>
    public void ApplyTo(ClusterConfig cfg)
    {
        cfg.Name = ClusterName.Trim();
        if (NumberField.Decimal(IntervalSec, 0.1m, 60m) is { } seconds) cfg.Heartbeat.IntervalMs = (int)Math.Round(seconds * 1000m);
        if (NumberField.Int(DeadThreshold, 1, 60) is { } threshold) cfg.Heartbeat.DeadThreshold = threshold;
        if (NumberField.Int(HeartbeatPort, NumberField.PortMin, NumberField.PortMax) is { } hb) cfg.Heartbeat.Port = hb;
        if (NumberField.Int(TransferPort, NumberField.PortMin, NumberField.PortMax) is { } tp) cfg.TransferPort = tp;
        cfg.TransferAddresses = NumberField.SplitList(TransferAddresses).Where(NetProbe.IsIPv4).ToList();
        cfg.Peer.PeerAddress = PeerAddress.Trim();
        // 对端地址在 Self 与 Peer 里各有一份副本（向导回填、对端配置镜像都读），两处保持一致
        cfg.Self.PeerAddress = PeerAddress.Trim();
        cfg.Heartbeat.PeerPort = NumberField.Int(PeerPort, NumberField.PortMin, NumberField.PortMax);
        cfg.PeerTransferPort = NumberField.Int(PeerTransferPort, NumberField.PortMin, NumberField.PortMax);
    }

    public bool SameAs(ClusterConfig cfg)
    {
        var current = From(cfg);
        return ClusterName.Trim() == current.ClusterName && IntervalSec.Trim() == current.IntervalSec
            && DeadThreshold.Trim() == current.DeadThreshold && HeartbeatPort.Trim() == current.HeartbeatPort
            && TransferPort.Trim() == current.TransferPort
            && NumberField.JoinList(NumberField.SplitList(TransferAddresses)) == current.TransferAddresses
            && PeerAddress.Trim() == current.PeerAddress && PeerPort.Trim() == current.PeerPort
            && PeerTransferPort.Trim() == current.PeerTransferPort;
    }
}

public sealed class WitnessInput
{
    public string WitnessAddress { get; set; } = "";
    public string WitnessAddresses { get; set; } = "";
    public bool UseTcp { get; set; }
    public string WitnessTcpPort { get; set; } = "80";
    public string ProbeTimeoutMs { get; set; } = "2000";
    public string ConfirmCount { get; set; } = "3";
    /// <summary>「心跳丢失后还要见证与对端探测都确认才切换」——配置里存的是它的反面。</summary>
    public bool ConfirmBeforeTakeover { get; set; } = true;
    public bool StopAppsWhenIsolated { get; set; }
    public string MaxReplicaLagSec { get; set; } = "";

    public static WitnessInput From(ClusterConfig cfg) => new()
    {
        WitnessAddress = cfg.Heartbeat.WitnessAddress ?? "",
        WitnessAddresses = NumberField.JoinList(cfg.Heartbeat.WitnessAddresses),
        UseTcp = string.Equals(cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase),
        WitnessTcpPort = cfg.Heartbeat.WitnessTcpPort.ToString(),
        ProbeTimeoutMs = cfg.Heartbeat.ProbeTimeoutMs.ToString(),
        ConfirmCount = cfg.Heartbeat.WitnessConfirmCount.ToString(),
        ConfirmBeforeTakeover = !cfg.Heartbeat.FailOnHeartbeatOnly,
        StopAppsWhenIsolated = cfg.Heartbeat.StopAppsWhenIsolated,
        MaxReplicaLagSec = cfg.Heartbeat.MaxReplicaLagSec > 0 ? cfg.Heartbeat.MaxReplicaLagSec.ToString() : "",
    };

    public List<FieldError> Validate()
    {
        var e = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) e.Add(new FieldError(key, message));
        }
        var main = WitnessAddress.Trim();
        Add(SettingsField.WitnessAddress, main.Length == 0 || LooksLikeHost(main) ? null : "请输入一个 IPv4 地址或主机名，或留空表示不使用见证");
        var extras = NumberField.SplitList(WitnessAddresses);
        if (extras.Any(a => !NetProbe.IsIPv4(a))) e.Add(new FieldError(SettingsField.WitnessAddresses, "附加见证地址请填写 IPv4 地址，多个地址用分号分隔"));
        Add(SettingsField.WitnessTcpPort, NumberField.IntError(WitnessTcpPort, 1, 65535, "请输入 1 到 65535 之间的端口"));
        Add(SettingsField.ProbeTimeoutMs, NumberField.IntError(ProbeTimeoutMs, 100, 60000, "请输入 100 到 60000 之间的毫秒数"));
        Add(SettingsField.WitnessConfirmCount, NumberField.IntError(ConfirmCount, 1, 99, "请输入 1 到 99 之间的次数"));
        Add(SettingsField.MaxReplicaLagSec, NumberField.OptionalIntError(MaxReplicaLagSec, 1, 86400, "请输入 1 到 86400 之间的秒数，或留空 / 0 表示不限制"));
        return e;
    }

    /// <summary>见证地址允许写主机名（ping 与 TCP 探测都按名称解析），但明显笔误（带空格、带协议头）要拦。</summary>
    private static bool LooksLikeHost(string host) =>
        host.Length <= 255 && !host.Any(char.IsWhiteSpace) && host.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':');

    public void ApplyTo(ClusterConfig cfg)
    {
        cfg.Heartbeat.WitnessAddress = WitnessAddress.Trim().Length == 0 ? null : WitnessAddress.Trim();
        cfg.Heartbeat.WitnessAddresses = NumberField.SplitList(WitnessAddresses).Where(NetProbe.IsIPv4).ToList();
        cfg.Heartbeat.WitnessProbeMode = UseTcp ? "Tcp" : "Icmp";
        if (NumberField.Int(WitnessTcpPort, 1, 65535) is { } port) cfg.Heartbeat.WitnessTcpPort = port;
        if (NumberField.Int(ProbeTimeoutMs, 100, 60000) is { } timeout) cfg.Heartbeat.ProbeTimeoutMs = timeout;
        if (NumberField.Int(ConfirmCount, 1, 99) is { } count) cfg.Heartbeat.WitnessConfirmCount = count;
        cfg.Heartbeat.FailOnHeartbeatOnly = !ConfirmBeforeTakeover;
        cfg.Heartbeat.StopAppsWhenIsolated = StopAppsWhenIsolated;
        cfg.Heartbeat.MaxReplicaLagSec = NumberField.Int(MaxReplicaLagSec, 1, 86400) ?? 0;
    }

    public bool SameAs(ClusterConfig cfg) =>
        WitnessAddress.Trim() == (cfg.Heartbeat.WitnessAddress ?? "")
        && NumberField.JoinList(NumberField.SplitList(WitnessAddresses)) == NumberField.JoinList(cfg.Heartbeat.WitnessAddresses)
        && UseTcp == string.Equals(cfg.Heartbeat.WitnessProbeMode, "Tcp", StringComparison.OrdinalIgnoreCase)
        && WitnessTcpPort.Trim() == cfg.Heartbeat.WitnessTcpPort.ToString()
        && ProbeTimeoutMs.Trim() == cfg.Heartbeat.ProbeTimeoutMs.ToString()
        && ConfirmCount.Trim() == cfg.Heartbeat.WitnessConfirmCount.ToString()
        && ConfirmBeforeTakeover == !cfg.Heartbeat.FailOnHeartbeatOnly
        && StopAppsWhenIsolated == cfg.Heartbeat.StopAppsWhenIsolated
        && MaxReplicaLagSec.Trim() == (cfg.Heartbeat.MaxReplicaLagSec > 0 ? cfg.Heartbeat.MaxReplicaLagSec.ToString() : "");
}

public sealed class VipInput
{
    public string Ip { get; set; } = "";
    public string PrefixLength { get; set; } = "24";
    /// <summary>空 = 自动选择与心跳同网段的网卡。</summary>
    public string AdapterName { get; set; } = "";
    public string FailoverAdapterName { get; set; } = "";
    public string NicErrorDelayMs { get; set; } = "0";
    public string GratuitousArpCount { get; set; } = "5";

    public static VipInput From(ClusterConfig cfg) => new()
    {
        Ip = cfg.Vip.Ip ?? "",
        PrefixLength = cfg.Vip.PrefixLength.ToString(),
        AdapterName = cfg.Vip.AdapterName ?? "",
        FailoverAdapterName = cfg.Vip.FailoverAdapterName ?? "",
        NicErrorDelayMs = cfg.Vip.NicErrorDelayMs.ToString(),
        GratuitousArpCount = cfg.Vip.GratuitousArpCount.ToString(),
    };

    /// <summary>knownAdapters 是本机网卡名清单：绑定网卡必须真实存在，拼错的名字会让虚拟 IP 绑不上。</summary>
    public List<FieldError> Validate(IEnumerable<string> knownAdapters)
    {
        var e = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) e.Add(new FieldError(key, message));
        }
        Add(SettingsField.VipIp, NetProbe.IsIPv4(Ip) ? null : "请输入 IPv4 地址，例如 192.168.1.250");
        Add(SettingsField.VipPrefix, NumberField.IntError(PrefixLength, 8, 32, "请输入 8 到 32 之间的前缀长度，通常是 24"));
        var known = new HashSet<string>(knownAdapters, StringComparer.OrdinalIgnoreCase);
        Add(SettingsField.VipAdapter, AdapterName.Length == 0 || known.Contains(AdapterName) ? null : "这块网卡在本机上不存在，请重新选择，或留空自动选择");
        Add(SettingsField.VipFailoverAdapter, FailoverAdapterName.Length == 0 || known.Contains(FailoverAdapterName) ? null : "这块网卡在本机上不存在，请重新选择，或选「没有」");
        if (FailoverAdapterName.Length > 0 && string.Equals(AdapterName, FailoverAdapterName, StringComparison.OrdinalIgnoreCase))
            e.Add(new FieldError(SettingsField.VipFailoverAdapter, "备用网卡不能与绑定网卡是同一块"));
        Add(SettingsField.NicErrorDelayMs, NumberField.IntError(NicErrorDelayMs, 0, 600000, "请输入 0 到 600000 之间的毫秒数，0 表示立即确认"));
        Add(SettingsField.GratuitousArpCount, NumberField.IntError(GratuitousArpCount, 1, 20, "请输入 1 到 20 之间的次数"));
        return e;
    }

    public void ApplyTo(ClusterConfig cfg)
    {
        cfg.Vip.Ip = Ip.Trim();
        if (NumberField.Int(PrefixLength, 8, 32) is { } prefix) cfg.Vip.PrefixLength = prefix;
        cfg.Vip.AdapterName = AdapterName.Length == 0 ? null : AdapterName;
        cfg.Vip.FailoverAdapterName = FailoverAdapterName.Length == 0 ? null : FailoverAdapterName;
        if (NumberField.Int(NicErrorDelayMs, 0, 600000) is { } delay) cfg.Vip.NicErrorDelayMs = delay;
        if (NumberField.Int(GratuitousArpCount, 1, 20) is { } count) cfg.Vip.GratuitousArpCount = count;
    }

    public bool SameAs(ClusterConfig cfg)
    {
        var c = From(cfg);
        return Ip.Trim() == c.Ip && PrefixLength.Trim() == c.PrefixLength && AdapterName == c.AdapterName
            && FailoverAdapterName == c.FailoverAdapterName && NicErrorDelayMs.Trim() == c.NicErrorDelayMs
            && GratuitousArpCount.Trim() == c.GratuitousArpCount;
    }
}

public sealed class FailbackInput
{
    public bool Auto { get; set; }
    public string PeerStableSec { get; set; } = "120";
    public string ResyncGateSec { get; set; } = "300";
    public bool VerifyBeforeSwitch { get; set; } = true;
    public string DeviationFiles { get; set; } = "0";

    public static FailbackInput From(ClusterConfig cfg) => new()
    {
        // 与引擎同一口径（IsAutoEffective）：存量配置可能只带旧布尔位 PreventAutoFallback=false 表达自动，
        // 只读 Policy 会显示手动，点「应用」还会把旧布尔位一起写成手动、静默关掉自动回切（R3G-01）
        Auto = cfg.Failback.IsAutoEffective(cfg.Vip),
        PeerStableSec = cfg.Failback.PeerStableSec.ToString(),
        ResyncGateSec = cfg.Failback.ResyncGateSec.ToString(),
        VerifyBeforeSwitch = cfg.Failback.VerifyBeforeSwitch,
        DeviationFiles = cfg.Failback.DeviationFiles.ToString(),
    };

    public List<FieldError> Validate()
    {
        var e = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) e.Add(new FieldError(key, message));
        }
        // 手动回切时两个时长不参与判断，保留原值不校验
        if (Auto)
        {
            Add(SettingsField.PeerStableSec, NumberField.IntError(PeerStableSec, 1, 86400, "请输入 1 到 86400 之间的秒数"));
            Add(SettingsField.ResyncGateSec, NumberField.IntError(ResyncGateSec, 1, 86400, "请输入 1 到 86400 之间的秒数"));
        }
        Add(SettingsField.DeviationFiles, NumberField.IntError(DeviationFiles, 0, 1000000, "请输入 0 到 1000000 之间的文件数"));
        return e;
    }

    public void ApplyTo(ClusterConfig cfg)
    {
        cfg.Failback.Policy = Auto ? "Auto" : "Manual";
        if (NumberField.Int(PeerStableSec, 0, 86400) is { } stable) cfg.Failback.PeerStableSec = stable;
        if (NumberField.Int(ResyncGateSec, 0, 86400) is { } gate) cfg.Failback.ResyncGateSec = gate;
        cfg.Failback.VerifyBeforeSwitch = VerifyBeforeSwitch;
        if (NumberField.Int(DeviationFiles, 0, 1000000) is { } deviation) cfg.Failback.DeviationFiles = deviation;
        // 旧布尔位同步：读取侧 PreventAutoFallback 优先，两处必须一致
        cfg.Vip.PreventAutoFallback = !Auto;
    }

    public bool SameAs(ClusterConfig cfg)
    {
        var c = From(cfg);
        return Auto == c.Auto && PeerStableSec.Trim() == c.PeerStableSec && ResyncGateSec.Trim() == c.ResyncGateSec
            && VerifyBeforeSwitch == c.VerifyBeforeSwitch && DeviationFiles.Trim() == c.DeviationFiles;
    }
}

/// <summary>受控服务清单 + 受控服务自愈（巡检拉起）。</summary>
public sealed class ServicesInput
{
    public List<string> GuardedServices { get; set; } = new();
    public bool MonitorEnabled { get; set; }
    public string IntervalSec { get; set; } = "30";
    public string RestartLimit { get; set; } = "3";
    public string WindowSec { get; set; } = "600";

    public static ServicesInput From(ClusterConfig cfg) => new()
    {
        GuardedServices = cfg.GuardedServices.ToList(),
        MonitorEnabled = cfg.AppMonitor.Enabled,
        IntervalSec = cfg.AppMonitor.IntervalSec.ToString(),
        RestartLimit = cfg.AppMonitor.RestartLimit.ToString(),
        WindowSec = cfg.AppMonitor.WindowSec.ToString(),
    };

    public List<FieldError> Validate()
    {
        var e = new List<FieldError>();
        void Add(string key, string? message)
        {
            if (message is not null) e.Add(new FieldError(key, message));
        }
        // 没启用巡检时三个参数不参与判断
        if (MonitorEnabled)
        {
            Add(SettingsField.AppMonitorInterval, NumberField.IntError(IntervalSec, 10, 3600, "请输入 10 到 3600 之间的秒数"));
            Add(SettingsField.AppMonitorRestartLimit, NumberField.IntError(RestartLimit, 1, 99, "请输入 1 到 99 之间的次数"));
            Add(SettingsField.AppMonitorWindow, NumberField.IntError(WindowSec, 60, 86400, "请输入 60 到 86400 之间的秒数"));
        }
        return e;
    }

    public void ApplyTo(ClusterConfig cfg)
    {
        cfg.GuardedServices = GuardedServices.ToList();
        cfg.AppMonitor.Enabled = MonitorEnabled;
        if (NumberField.Int(IntervalSec, 1, 86400) is { } interval) cfg.AppMonitor.IntervalSec = interval;
        if (NumberField.Int(RestartLimit, 1, 99) is { } limit) cfg.AppMonitor.RestartLimit = limit;
        if (NumberField.Int(WindowSec, 1, 86400) is { } window) cfg.AppMonitor.WindowSec = window;
    }

    public bool SameAs(ClusterConfig cfg)
    {
        var c = From(cfg);
        return GuardedServices.SequenceEqual(c.GuardedServices) && MonitorEnabled == c.MonitorEnabled
            && IntervalSec.Trim() == c.IntervalSec && RestartLimit.Trim() == c.RestartLimit && WindowSec.Trim() == c.WindowSec;
    }
}

public sealed class AlertInput
{
    /// <summary>系统盘使用率告警阈值（%，0 = 关闭）。</summary>
    public string DiskWarnPercent { get; set; } = "90";

    public static AlertInput From(ClusterConfig cfg) => new() { DiskWarnPercent = cfg.DiskWarnPercent.ToString() };

    public List<FieldError> Validate() =>
        NumberField.IntError(DiskWarnPercent, 0, 100, "请输入 0 到 100 之间的百分比，0 表示关闭告警") is { } message
            ? new List<FieldError> { new(SettingsField.DiskWarnPercent, message) } : new List<FieldError>();

    public void ApplyTo(ClusterConfig cfg)
    {
        if (NumberField.Int(DiskWarnPercent, 0, 100) is { } percent) cfg.DiskWarnPercent = percent;
    }

    public bool SameAs(ClusterConfig cfg) => DiskWarnPercent.Trim() == cfg.DiskWarnPercent.ToString();
}

/// <summary>附加心跳链路的行内编辑规则（创建与修改共用）。</summary>
public static class HeartbeatLinkRules
{
    public static List<FieldError> Validate(string? local, string? peer, string? port, IEnumerable<HeartbeatLink> others,
        int mainPort, string? mainLocal, string? mainPeer)
    {
        var e = new List<FieldError>();
        var l = (local ?? "").Trim();
        var p = (peer ?? "").Trim();
        var portText = (port ?? "").Trim();
        if (l.Length > 0 && !NetProbe.IsIPv4(l)) e.Add(new FieldError("Local", "本机地址请填本机网卡上的 IPv4 地址，或留空沿用主心跳的监听地址"));
        if (!NetProbe.IsIPv4(p)) e.Add(new FieldError("Peer", "对端地址必须是有效的 IPv4 地址"));
        int? portValue = null;
        if (portText.Length > 0 && !(int.TryParse(portText, out var v) && v is >= 1 and <= 65535))
            e.Add(new FieldError("Port", "请输入 1 到 65535 之间的端口，留空表示与主心跳端口相同"));
        else if (portText.Length > 0) portValue = int.Parse(portText);
        if (e.Count > 0) return e;

        var effectivePort = portValue ?? mainPort;
        var effectiveLocal = l.Length == 0 ? (mainLocal ?? "") : l;
        if (others.Any(o => o.PeerAddress == p && (o.Port ?? mainPort) == effectivePort && (o.LocalAddress.Length == 0 ? mainLocal ?? "" : o.LocalAddress) == effectiveLocal))
            e.Add(new FieldError("Peer", "已经有一条相同的附加心跳链路"));
        else if (p == (mainPeer ?? "") && effectivePort == mainPort && effectiveLocal == (mainLocal ?? ""))
            e.Add(new FieldError("Peer", "这条链路与主心跳完全相同，请换一组地址或端口"));
        return e;
    }

    public static HeartbeatLink Build(string? local, string? peer, string? port)
    {
        var portText = (port ?? "").Trim();
        return new HeartbeatLink
        {
            LocalAddress = (local ?? "").Trim(),
            PeerAddress = (peer ?? "").Trim(),
            Port = portText.Length == 0 ? null : int.Parse(portText),
        };
    }
}

/// <summary>连通性探测的结果：Reached + 一句人话；Detail 是异常原文（只进提示）。</summary>
public sealed record ProbeResult(bool Reached, string Text, string? Detail);

/// <summary>见证地址的「测试」：按配置的探测方式（ping 或 TCP 端口）实际探一次。</summary>
public static class WitnessProbe
{
    public static Task<ProbeResult> TestAsync(string address, bool tcp, int port, int timeoutMs, CancellationToken ct) => Task.Run(async () =>
    {
        var watch = Stopwatch.StartNew();
        try
        {
            if (tcp)
            {
                // TCP 探测：对方回了「拒绝」也算主机在线（同引擎判定）；只有超时才是没有响应
                using var client = new TcpClient();
                var connecting = client.ConnectAsync(address.Trim(), port);
                var done = await Task.WhenAny(connecting, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
                if (done != connecting)
                {
                    ct.ThrowIfCancellationRequested();
                    return new ProbeResult(false, "没有响应。请换一个两台服务器都能访问到的地址，例如交换机的管理地址。", "连接超时");
                }
                await connecting.ConfigureAwait(false);
                return new ProbeResult(true, $"可达（端口有响应，{watch.ElapsedMilliseconds} 毫秒）", null);
            }
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address.Trim(), timeoutMs).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success) return new ProbeResult(true, $"可达（{reply.RoundtripTime} 毫秒）", null);
            return new ProbeResult(false, "没有响应。请换一个两台服务器都能访问到的地址，例如交换机的管理地址。", reply.Status.ToString());
        }
        catch (SocketException ex) when (tcp && ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return new ProbeResult(true, $"可达（主机有应答，端口 {port} 没有开放，{watch.ElapsedMilliseconds} 毫秒）", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProbeResult(false, "已取消", null);
        }
        catch (Exception ex) when (ex is PingException or SocketException or InvalidOperationException or ArgumentException)
        {
            return new ProbeResult(false, "无法探测这个地址：请核对地址是否写对。", ex.Message);
        }
    }, ct);
}

/// <summary>对端节点的「测试连接」：向对端的传输端口做一次 TCP 连通探测。</summary>
public static class PeerProbe
{
    public static async Task<ProbeResult> TestAsync(IControlService service, string host, int port, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = await service.ProbeTcpAsync(host.Trim(), port, 3000, ct);
        return Describe(result, watch.ElapsedMilliseconds);
    }

    public static ProbeResult Describe(PipeResult<int> result, long elapsedMs) =>
        result.Ok ? new ProbeResult(true, $"可达（{elapsedMs} 毫秒）", null)
            : result.Failure?.Kind == PipeFailureKind.Canceled ? new ProbeResult(false, "已取消", null)
            : new ProbeResult(false, "连不上：请检查对端地址、端口与防火墙", result.Failure?.Detail);
}

/// <summary>
/// 控制台开机自启（计划任务，随卸载移除）。注册表 Run 键对需要管理员权限的程序每次登录都会弹 UAC，不可用；
/// 计划任务以完整令牌触发，不弹 UAC、不保存密码。
/// schtasks 的输出按系统代码页解码：失败时把它的原因带回来，不让「退出码非零」成为用户看到的全部；
/// 10 秒内没有返回按失败处理，不当作成功。
/// </summary>
public static class ConsoleAutostart
{
    private const string TaskName = "HotHA.GuiAutostart";

    /// <summary>测试注入：替换实际执行 schtasks 的函数（参数 = 命令行参数，返回退出码、错误输出、是否已返回）。</summary>
    internal static Func<string, (int ExitCode, string ErrorText, bool Exited)>? Runner { get; set; }

    /// <summary>测试注入：控制台程序路径（单文件发布时程序集的 Location 为空，取入口程序集）。</summary>
    internal static Func<string?>? ExePath { get; set; }

    public static Task<bool> ExistsAsync() => Task.Run(() => Run("/Query /TN " + TaskName).ExitCode == 0);

    /// <summary>注册（enable）或移除任务；返回 null = 成功，否则带原因的错误文本。</summary>
    public static Task<string?> SetAsync(bool enable)
    {
        var exe = ExePath?.Invoke() ?? System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
        if (enable && string.IsNullOrEmpty(exe)) return Task.FromResult<string?>("无法定位控制台程序路径");
        return Task.Run(() => enable ? Enable(exe) : Disable());
    }

    internal static string? Enable(string exe)
    {
        // schtasks 按自己的规则切分命令行：/TR 的值里要带引号，只能写成 \"（"\"C:\Program Files\HotHA\HotHA.Gui.exe\" --tray"），
        // 它才把整条命令收成一个参数，任务里 Command 是带引号的完整路径、Arguments 是 --tray。
        // 写成 "" 或把路径裸着放进外层引号，路径都会在空格处被拆开——默认安装目录就带空格，任务建不出来
        var (exit, error, exited) = Run($"/Create /F /TN {TaskName} /TR \"\\\"{exe}\\\" --tray\" /SC ONLOGON /RL HIGHEST /IT");
        return exited && exit == 0 ? null : Text("创建开机自启任务失败", exit, error, exited);
    }

    private static string? Disable()
    {
        var (exit, error, exited) = Run("/Delete /F /TN " + TaskName);
        // 16 = 任务不存在：幂等通过
        return exited && exit is 0 or 16 ? null : Text("移除开机自启任务失败", exit, error, exited);
    }

    private static string Text(string what, int exit, string error, bool exited) =>
        exited ? $"{what}：{First(error, $"计划任务工具返回了代码 {exit}")}" : $"{what}：计划任务工具 10 秒内没有返回，请稍后重试";

    private static string First(string text, string fallback)
    {
        var line = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? fallback : ClusterStatusMapper.FirstSentence(line, 160);
    }

    private static (int ExitCode, string ErrorText, bool Exited) Run(string arguments)
    {
        if (Runner is { } runner) return runner(arguments);
        try
        {
            var psi = new ProcessStartInfo(ProcessCompat.SystemToolPath("schtasks.exe"), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = ProcessCompat.SystemToolEncoding,
                StandardErrorEncoding = ProcessCompat.SystemToolEncoding,
            };
            using var p = Process.Start(psi);
            if (p is null) return (-1, "无法启动计划任务工具", true);
            // 先异步读完两路输出再等退出：重定向管道写满时子进程会卡在写上，先等退出会互相等
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            var exited = p.WaitForExit(10000);
            if (!exited)
            {
                try { p.Kill(); } catch { /* 已退出 */ }
                return (-1, "", false);
            }
            var errorText = (stderr.Result ?? "").Trim();
            if (errorText.Length == 0 && p.ExitCode != 0) errorText = (stdout.Result ?? "").Trim();
            return (p.ExitCode, errorText, true);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or NotSupportedException)
        {
            return (-1, ex.Message, true);
        }
    }
}

/// <summary>本机 Windows 服务清单（选择服务对话框与受控服务分组用）。</summary>
public sealed record ServiceRow(string Name, string DisplayName, string Status, string StartType, bool Guarded);

/// <summary>服务清单：Failed = 整个枚举没做成；Warning 是部分服务读不到时的说明（列表可能不完整）。</summary>
public sealed record ServiceCatalogResult(IReadOnlyList<ServiceRow> Rows, string? Warning, bool Failed);

public static class ServiceCatalog
{
    public static Task<ServiceCatalogResult> ListAsync(ISet<string> guarded, CancellationToken ct) => Task.Run(() =>
    {
        ServiceController[] services;
        try { services = ServiceController.GetServices(); }
        catch (Exception ex) { return new ServiceCatalogResult(Array.Empty<ServiceRow>(), "无法读取系统服务列表：" + Friendly(ex), true); }
        var rows = new List<ServiceRow>();
        string? firstError = null;
        var failed = 0;
        foreach (var service in services)
        {
            using (service)
            {
                try
                {
                    rows.Add(new ServiceRow(service.ServiceName, service.DisplayName ?? service.ServiceName,
                        StatusText(service.Status), StartTypeText(service.StartType), guarded.Contains(service.ServiceName)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // 单个服务的属性读不到（权限）不影响其余的
                    failed++;
                    firstError ??= Friendly(ex);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        rows.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        var warning = failed == 0 ? null
            : failed == services.Length && services.Length > 0 ? "无法读取系统服务列表：" + firstError
            : $"有 {failed} 个服务读取失败（{firstError}），列表可能不完整。请以管理员身份运行控制台。";
        return new ServiceCatalogResult(rows, warning, warning is not null && rows.Count == 0);
    }, ct);

    public static string StatusText(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Running => "运行",
        ServiceControllerStatus.Stopped => "已停止",
        ServiceControllerStatus.StartPending => "正在启动",
        ServiceControllerStatus.StopPending => "正在停止",
        ServiceControllerStatus.Paused => "已暂停",
        ServiceControllerStatus.ContinuePending => "正在继续",
        ServiceControllerStatus.PausePending => "正在暂停",
        _ => "未知",
    };

    public static string StartTypeText(ServiceStartMode mode) => mode switch
    {
        ServiceStartMode.Automatic => "自动",
        ServiceStartMode.Manual => "手动",
        ServiceStartMode.Disabled => "禁用",
        _ => "系统",
    };

    public static string StatusTextOf(string? status) => string.IsNullOrEmpty(status) ? "—" : status!;

    private static string Friendly(Exception ex) =>
        ex is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode == 5 ? "权限不足" : ClusterStatusMapper.FirstSentence(ex.Message, 120);
}

/// <summary>进入维护模式的时长选项。</summary>
public static class MaintenanceRules
{
    public static readonly IReadOnlyList<(int Minutes, string Text)> Presets = new[]
    {
        (30, "30 分钟"), (60, "1 小时"), (240, "4 小时"),
    };

    public const int MinMinutes = 1;
    public const int MaxMinutes = 1440;

    public static int? ParseCustom(string? text) => NumberField.Int(text, MinMinutes, MaxMinutes);

    public static string? CustomError(string? text) =>
        ParseCustom(text) is null ? $"请输入 {MinMinutes} 到 {MaxMinutes} 之间的分钟数" : null;

    /// <summary>「直到手动退出」在本版本是否可用：后台服务的维护模式只有「到期自动退出」一种语义，无期限需要服务端支持。</summary>
    public static bool IndefiniteSupported => false;

    public const string IndefiniteReason = "当前版本的后台服务只支持按时长进入维护模式，到期后自动退出";
}

/// <summary>以本机数据为准的前置检查（规格 2/2 §5.7）：逐行自动检查，任何一项不通过都不能执行。</summary>
public sealed record PrecheckItem(string Title, bool Passed, string Detail);

public static class ElectSourceRules
{
    public static List<PrecheckItem> Precheck(ClusterStatusSnapshot? snap, DateTime now)
    {
        var items = new List<PrecheckItem>();
        items.Add(new PrecheckItem("另一台服务器已关机或断网",
            snap is not null && !snap.PeerAlive,
            snap is null ? "读不到集群状态"
                : snap.PeerAlive ? "对端仍在线，现在不能执行"
                : snap.PeerLastSeenLocal is { } seen ? $"最近心跳 {seen:HH:mm:ss}（{ClusterStatusMapper.AgoText(seen, now)}）"
                : "从未收到对端心跳"));
        items.Add(new PrecheckItem("集群引擎在运行", snap?.EngineRunning == true, snap?.EngineRunning == true ? "运行中" : "集群引擎没有运行"));
        items.Add(new PrecheckItem("本机是备节点", snap?.MyRole == NodeRole.Standby,
            snap?.MyRole == NodeRole.Primary ? "本机是主节点，不需要指定以本机数据为准" : snap?.MyRole == NodeRole.Standby ? "备节点" : "角色还没有确定"));
        // 隔离自停态：对端与见证都联系不上，本机已停受控服务并释放虚拟 IP——先恢复网络，不在此刻覆盖对端
        if (snap?.Isolated == true)
            items.Add(new PrecheckItem("本机没有被网络隔离", false, "本机与另一台服务器、见证地址都失去了联系：先恢复网络再操作"));
        return items;
    }

    /// <summary>第一项没通过的原因；全部通过返回 null。</summary>
    public static string? BlockReason(IEnumerable<PrecheckItem> items) => items.FirstOrDefault(i => !i.Passed)?.Detail;

    /// <summary>「将被覆盖的内容」：每个同步任务一行。</summary>
    public static IReadOnlyList<string> Impact(ClusterConfig? cfg) =>
        (cfg?.SyncJobs ?? new List<SyncJobDefinition>()).Select(JobNotes.ResyncTargetText).ToList();
}

/// <summary>帮助内容的数据（帮助窗口按它排版；测试据此核对内容不含有失实的说法）。</summary>
public abstract record HelpBlock(string Text);
public sealed record HelpParagraph(string Text) : HelpBlock(Text);
public sealed record HelpHeading(string Text) : HelpBlock(Text);
public sealed record HelpList(IReadOnlyList<string> Items) : HelpBlock("");
public sealed record HelpTerms(IReadOnlyList<(string Term, string Meaning)> Rows) : HelpBlock("");

public sealed record HelpTopic(string Title, IReadOnlyList<HelpBlock> Blocks);

public static class HelpContent
{
    public static IReadOnlyList<HelpTopic> Topics { get; } = new[]
    {
        new HelpTopic("快速上手", new HelpBlock[]
        {
            new HelpParagraph("两台服务器分别安装 HotHA（同一个安装包），然后打开管理控制台（需要管理员权限）。先在正在对外提供服务的那台服务器上配置，再到另一台上加入。"),
            new HelpHeading("在主节点上"),
            new HelpList(new[]
            {
                "点「更多 ▸ 配置集群」，第一步选「本机做主节点」。",
                "环境检查大约 10 秒，标红的项目需要先解决，处理办法写在每一行的右侧。",
                "按向导选择心跳网卡、填写虚拟 IP、添加要保护的目录或数据库、选择切换时要启动的服务，最后点「开始保护」。",
                "完成后会显示一个配对码：只能使用一次，30 分钟内有效。",
            }),
            new HelpHeading("在另一台服务器上"),
            new HelpList(new[]
            {
                "打开控制台，点「更多 ▸ 配置集群」，第一步选「加入现有集群」。",
                "输入主节点显示的地址和配对码，确认后加入集群。心跳地址选与主节点同一网段、已连接的网卡。",
                "两台服务器心跳互通后开始初始全量同步，数据量大时需要一段时间，进度在「同步任务」页查看。",
            }),
            new HelpParagraph("配对码过期或丢失：主节点等待另一台服务器加入时，概览页的告警条上有「出示配对码」，不必重新配置。两台服务器暂时连不通时，可以用「导出对端配置文件」的方式加入。"),
        }),
        new HelpTopic("日常操作", new HelpBlock[]
        {
            new HelpHeading("切换"),
            new HelpParagraph("命令栏的「切换」把主节点转到另一台服务器。切换会先停止受控服务并等待数据同步追平，业务通常中断十几秒到 1 分钟左右（数据延迟大时可能更久），期间命令栏下方会显示正在做哪一步。切换前会先校验两端数据是否一致，不一致时不会切换，并告诉你另一台上有哪些更新的数据。本机是备节点、另一台在线时，这个按钮叫「接管」。"),
            new HelpHeading("强制接管"),
            new HelpParagraph("只在另一台服务器确认已经关机或断网时使用，入口在「切换 ▾」的下拉里。它会跳过数据检查，立即让本机成为主节点；如果另一台其实还在运行，会出现两台主节点，数据可能损坏。"),
            new HelpHeading("维护模式"),
            new HelpParagraph("维护期间本机不会自动接管，也不会自动回切；手动切换不受影响；数据同步照常进行。选择一个时长，到期后自动退出，也可以随时点「退出维护模式」。"),
            new HelpHeading("暂停同步与恢复同步"),
            new HelpParagraph("命令栏的按钮作用于全部同步任务；单个任务在「同步任务」页选中后暂停或恢复。暂停期间文件变化仍在记录，恢复后一并同步。"),
            new HelpHeading("同步任务"),
            new HelpParagraph("在「同步任务」页添加、编辑、停用或删除任务（一个目录或一个数据库）。添加数据库任务时，当前版本的 HotHA 服务如果支持，可以点「测试连接」确认账号可用。"),
            new HelpHeading("完全重新同步"),
            new HelpParagraph("用本机的数据全量覆盖另一台服务器，另一台上多出来的或更新的数据会丢失，需要输入确认词。文件任务的对端上如果有来历不明的文件（不是这个任务同步过去的），也会在这一次被清除；平时它们只是保留并告警，不会被删除。"),
            new HelpHeading("校验数据"),
            new HelpParagraph("比对两端数据是否一致，结果出现在「事件」页。校验可以随时停止。"),
            new HelpHeading("以本机数据为准"),
            new HelpParagraph("两台服务器断开后又重新连通、两端数据不一致时，用来指定以哪一端为准。只有本机是备节点且另一台服务器已经关机或断网时才能执行，另一台上的数据会被本机覆盖。"),
            new HelpHeading("备份与恢复配置"),
            new HelpParagraph("在「设置 ▸ 备份与危险操作」里把集群配置另存为文件。备份不含集群密钥，但含同步任务的数据库密码，请妥善保管。恢复会用备份替换当前配置：需要输入确认词，之后可能重启 HotHA 服务，对端在线时可能触发一次切换。"),
            new HelpHeading("日志查看器与资源监控"),
            new HelpParagraph("「更多 ▸ 日志查看器」查看后台服务与控制台的全部日志，可以筛选、导出；「更多 ▸ 资源监控」查看本机 CPU、内存、系统盘的实时曲线。"),
        }),
        new HelpTopic("状态含义", new HelpBlock[]
        {
            new HelpParagraph("命令栏左侧的徽标是集群的总状态，取当前最需要注意的一种："),
            new HelpTerms(new[]
            {
                ("保护中", "虚拟 IP 在主节点上，对端在线，同步正常。"),
                ("保护中·需要注意", "保护正常，但有任务延迟、同步中断或见证不可达等需要注意的事，告警条里逐条列出。"),
                ("维护模式", "自动接管与自动回切已暂停，其余功能正常；到期后自动恢复。"),
                ("等待对端加入", "本机已配置完成，另一台服务器还没有加入，虚拟 IP 尚未对外提供。"),
                ("协商中", "集群刚启动，正在确定谁是主节点。"),
                ("未保护·引擎已停止", "虚拟 IP 和数据同步都没有在保护。"),
                ("未保护·服务未运行", "无法连接本机 HotHA 服务，保护状态未知。"),
                ("未配置", "还没有配置集群。"),
            }),
            new HelpHeading("同步任务的状态"),
            new HelpTerms(new[]
            {
                ("已同步", "数据已经同步完，没有延迟。"),
                ("同步中", "正在传输，初始全量同步期间也显示这个状态。"),
                ("延迟告警", "备节点的数据落后超过 5 秒。"),
                ("同步中断", "任务停止了同步，需要人工处理；有些情况系统会自动重试，详情里会写明。"),
                ("已暂停", "任务被暂停，文件变化仍在记录。"),
                ("等待对端", "另一台服务器还没有加入，暂时不能同步。"),
            }),
        }),
        new HelpTopic("常见问题", new HelpBlock[]
        {
            new HelpHeading("连不上本机 HotHA 服务"),
            new HelpParagraph("打开「服务」，找到 HotHA 并启动；找不到说明没有安装成功，请重新安装。控制台需要以管理员身份运行。点告警条或命令栏上的「诊断」可以看到具体原因。"),
            new HelpHeading("配对码过期了"),
            new HelpParagraph("配对码只能使用一次，30 分钟内有效。在主节点的概览页点「出示配对码」重新生成，旧的配对码会立即作废。"),
            new HelpHeading("同步中断"),
            new HelpParagraph("在「同步任务」页点选这个任务，详情里会显示完整的原因（可以复制）。数据库任务常见的原因是账号或密码不对、数据库地址不通；修复后点「编辑」，用「测试连接」确认后再保存。"),
            new HelpHeading("切换被阻断"),
            new HelpParagraph("最常见的原因是另一台服务器上有比本机更新的数据。先在那一台上处理这些文件，再切换；确认可以放弃那些数据时，可以选择「仍然切换」。"),
            new HelpHeading("改了设置没有生效"),
            new HelpParagraph("改了传输端口这类服务级的设置后，要重启 HotHA 服务才完全生效，应用后会有「立即重启」的提示。在配置目录里手工修改配置文件同样要重启 HotHA 服务才生效；之后在控制台的设置页或同步任务页保存时，手工修改的内容会保留。"),
            new HelpHeading("来历不明的文件"),
            new HelpParagraph("文件任务的另一台服务器上如果有本机没有、也不是这个任务同步过去的文件，它们被当作来历不明的文件保留下来并告警，平时不会被删除。确认本机数据是准的之后，用「完全重新同步」清除它们。两端都改过的文件不会被直接丢掉：被覆盖的那一版放在目标目录下的「_HotHA_冲突文件」文件夹里。"),
        }),
        new HelpTopic("术语表", new HelpBlock[]
        {
            new HelpParagraph("界面统一使用左列的说法；右列是同类产品里常见的其他叫法。"),
            new HelpTerms(new[]
            {
                ("集群", "又称群集。两台服务器组成的双机热备单元。"),
                ("节点", "集群里的一台服务器。"),
                ("主节点 / 备节点", "又称主机 / 备机、活动主机。当前对外提供服务的节点 / 随时准备接管的节点。"),
                ("虚拟 IP", "又称浮动 IP、活动 IP。随主节点漂移的对外服务地址。"),
                ("切换", "又称主备倒换、转移。计划内把主节点角色转到另一台。"),
                ("接管", "又称升主。故障时备节点自动成为主节点。"),
                ("强制接管", "又称强制启动、强制升主。对端失联时跳过数据检查成为主节点。"),
                ("回切", "又称切回、切返。原主节点恢复后重新成为主节点。"),
                ("维护模式", "又称带入 / 带出、移入 / 移出。暂停自动接管与自动回切。"),
                ("暂停同步 / 恢复同步", "又称传输暂停。停止或恢复数据同步。"),
                ("同步任务", "又称应用服务、作业。一条数据保护规则：一个目录或一个数据库。"),
                ("完全重新同步", "又称完全镜像、全量重推。用本机数据全量覆盖对端。"),
                ("以本机数据为准", "又称选择数据源、裁决。两端数据不一致时指定哪一端为准。"),
                ("校验数据 / 停止校验", "又称核对。比对两端数据是否一致。"),
                ("初始全量同步", "又称种子、基线。第一次把全部数据复制到对端。"),
                ("同步延迟", "备节点数据落后主节点的时长。"),
                ("队列积压", "又称待处理项。等待同步的文件数或日志数。"),
                ("心跳 / 附加心跳链路", "附加心跳链路又称私有网。两节点间的周期探测 / 第二条探测通道。"),
                ("见证地址", "又称仲裁、见证服务器。用来区分「对端宕机」与「网络中断」的第三方地址。"),
                ("受控服务", "又称 NT 服务、应用服务。切换时随角色一起启停的 Windows 服务。"),
                ("配对码", "又称一次性码。一次性加入凭据，30 分钟有效。"),
                ("配置集群", "又称安装向导、配置向导。首次配置的向导。"),
                ("事件 / 日志", "界面里实时滚动的是「事件」；落盘可导出的是「日志」。"),
            }),
        }),
    };
}
