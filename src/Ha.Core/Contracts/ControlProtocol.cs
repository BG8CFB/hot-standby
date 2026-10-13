using Ha.Core.Models;

namespace Ha.Core.Contracts;

/// <summary>GUI/CLI ↔ Agent(Windows 服务) 控制协议（命名管道 hotha-control，JSON 行）。</summary>
public sealed class ControlRequest
{
    /// <summary>status | logs | config.get | config.save | engine.start | engine.stop | failover | takeover |
    /// job.status | maintenance.on | maintenance.off | probe.net | probe.db | probe.ports | pause | resume | diag.collect</summary>
    public string Op { get; set; } = "status";

    /// <summary>管道鉴权（审计缺陷 C8）：与本机 NodeStateStore Token 比对，不匹配拒绝执行。
    /// ControlClient 自动注入，GUI/CLI 无需手工传。</summary>
    public string? Token { get; set; }

    public ClusterConfig? Config { get; set; }

    /// <summary>probe.db 的探测目标参数（provider id + 连接信息）。</summary>
    public Dictionary<string, string>? Probe { get; set; }

    public int Tail { get; set; } = 200;
}

/// <summary>集群整体状态快照（GUI 主界面数据源）。</summary>
public sealed class ClusterStatusSnapshot
{
    public NodeRole MyRole { get; set; } = NodeRole.Unknown;
    public NodeHealth MyHealth { get; set; } = NodeHealth.Online;

    /// <summary>Peer 是否可达。</summary>
    public bool PeerAlive { get; set; }

    /// <summary>对端最后心跳时间（本机时区）。</summary>
    public DateTime? PeerLastSeenLocal { get; set; }

    /// <summary>VIP 是否在本机。</summary>
    public bool VipHeld { get; set; }

    public string Vip { get; set; } = "";

    /// <summary>见证（网关）是否可达；null=未配置。</summary>
    public bool? WitnessReachable { get; set; }

    /// <summary>引擎是否在运行。</summary>
    public bool EngineRunning { get; set; }

    public string EngineState { get; set; } = "Stopped";

    public List<SyncJobStatus> Jobs { get; set; } = new();

    /// <summary>最近一次切换记录。</summary>
    public string? LastFailoverInfo { get; set; }

    /// <summary>本机是否处于维护模式（GUI 按钮状态对齐用，防本地记忆漂移）。</summary>
    public bool InMaintenance { get; set; }

    /// <summary>对端心跳丢包率估计（0~1，-1=未知）。按心跳序列号间隙统计；GUI 健康提示用。</summary>
    public double PeerPacketLoss { get; set; } = -1;
}

/// <summary>事件行 DTO（System.Text.Json 无法序列化 ValueTuple，协议层统一用本类型）。</summary>
public sealed record EventLineDto(DateTime Time, string Level, string Message);

/// <summary>控制管道统一应答。</summary>
public sealed class ControlResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    public ClusterStatusSnapshot? Status { get; set; }

    public ClusterConfig? Config { get; set; }

    public List<EventLineDto>? Events { get; set; }

    public List<Dictionary<string, string>>? ProbeResult { get; set; }

    public static ControlResponse OkObj() => new() { Ok = true };
    public static ControlResponse Fail(string err) => new() { Ok = false, Error = err };
}
