using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>对端配置导出：把本机视角的配置镜像成对端视角（Self/Peer 互换、角色取反）。
/// GUI 向导「导出对端配置」与 CLI「hotha pair export」共用本变换，保证两条入口产物一致
///（审计缺陷 C3：文件配对路径的产品化落点）。</summary>
public static class PeerConfigExporter
{
    /// <summary>生成对端机器使用的等价配置。两台机器各跑一次向导、或对端直接导入此文件，结果一致。
    /// 不含 PairingToken——由调用方按需注入（导出场景注入本机 Token，导入场景采纳后即清）。</summary>
    public static ClusterConfig BuildPeer(ClusterConfig cfg)
    {
        var local = cfg.Self;
        var peer = cfg.Peer;
        return new ClusterConfig
        {
            Version = cfg.Version,
            Name = cfg.Name,
            // 对端的"自己"= 本机的对端节点描述；地址语义互换
            Self = new NodeInfo
            {
                Name = peer.Name,
                LocalAddress = peer.LocalAddress,
                PeerAddress = local.LocalAddress,
                HeartbeatPort = peer.HeartbeatPort
            },
            Peer = new NodeInfo
            {
                // Peer.* 描述"导出后在对端机上视角的对端节点"=本机：
                // 引擎以 Peer.PeerAddress 为对端可达地址（心跳/传输/命令目标），须指向本机 IP
                Name = local.Name,
                LocalAddress = local.LocalAddress,
                PeerAddress = local.LocalAddress,
                HeartbeatPort = local.HeartbeatPort
            },
            PreferPrimary = !cfg.PreferPrimary,
            // P1 修复（镜像完整性）：Heartbeat 必须深拷贝并镜像 ExtraLinks——共享引用会让
            // ExtraLinks 的 Local/Peer 地址失去视角互换（对端拿到的是本机的监听/目标地址，方向反了）；
            // 其余心跳字段（间隔/阈值/见证）双端一致，原值复制
            Heartbeat = new HeartbeatConfig
            {
                IntervalMs = cfg.Heartbeat.IntervalMs,
                DeadThreshold = cfg.Heartbeat.DeadThreshold,
                Port = cfg.Heartbeat.Port,
                PeerPort = cfg.Heartbeat.PeerPort,
                WitnessAddress = cfg.Heartbeat.WitnessAddress,
                WitnessAddresses = new List<string>(cfg.Heartbeat.WitnessAddresses ?? new List<string>()),
                ProbeTimeoutMs = cfg.Heartbeat.ProbeTimeoutMs,
                StopAppsWhenIsolated = cfg.Heartbeat.StopAppsWhenIsolated,
                WitnessConfirmCount = cfg.Heartbeat.WitnessConfirmCount,
                FailOnHeartbeatOnly = cfg.Heartbeat.FailOnHeartbeatOnly,
                ExtraLinks = (cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>())
                    .Select(l => new HeartbeatLink
                    {
                        LocalAddress = l.PeerAddress,   // 对端机的监听地址 = 本机视角的对端链路地址
                        PeerAddress = l.LocalAddress,   // 对端机的对端地址 = 本机的该链路监听地址
                        Port = l.Port
                    }).ToList()
            },
            Vip = cfg.Vip,
            Failback = cfg.Failback,
            // P1 修复：传输端口此前未镜像（对端机丢回默认 5391，异端口部署下连接错位）。
            // 对端的监听口 = 本机配置的对端口；对端视角的「对端(=本机)端口」= 本机监听口
            TransferPort = cfg.PeerTransferPort ?? cfg.TransferPort,
            PeerTransferPort = (cfg.PeerTransferPort ?? cfg.TransferPort) == cfg.TransferPort
                ? null
                : cfg.TransferPort,
            // P1 修复：镜像附加传输地址——对端机连本机的备选地址 = 本机各冗余链路的本机侧地址
            // （直连网卡拓扑下这正是本机的多路径可达地址）；无冗余链路则空列表=仅主地址
            TransferAddresses = (cfg.Heartbeat.ExtraLinks ?? new List<HeartbeatLink>())
                .Select(l => l.LocalAddress)
                .Where(a => !string.IsNullOrEmpty(a))
                .Distinct()
                .ToList(),
            GuardedServices = new List<string>(cfg.GuardedServices),
            SyncJobs = cfg.SyncJobs.Select(j => new SyncJobDefinition
            {
                Id = j.Id,
                Kind = j.Kind,
                Name = j.Name,
                Enabled = j.Enabled,
                Settings = new Dictionary<string, string>(j.Settings),
                WaitForCatchUpOnFailover = j.WaitForCatchUpOnFailover
            }).ToList()
        };
    }
}
