using Ha.Core.Models;

namespace Ha.Core.Support;

/// <summary>对端配置导出：把本机视角的配置镜像成对端视角（Self/Peer 互换、角色取反）。
/// 配对码下发（/hotha/pair）、离线导出导入（向导 / CLI pair）、配置同步（/config-sync）三条路径共用本变换，
/// 保证三条入口产物一致（审计缺陷 C3：文件配对路径的产品化落点）。</summary>
public static class PeerConfigExporter
{
    /// <summary>生成对端机器使用的等价配置。两台机器各跑一次向导、或对端直接导入此文件，结果一致。
    /// 先整体深拷贝全部公共属性，再只对「与机器视角有关」的字段做变换——集群级字段（接管新鲜度门控、
    /// 见证探活方式、应用巡检、磁盘阈值、事件钩子、任务定义…）双端语义一致，原值带走。
    /// 不含 PairingToken——由调用方按需注入（导出场景注入本机 Token，导入场景采纳后即清）。</summary>
    public static ClusterConfig BuildPeer(ClusterConfig cfg)
    {
        var peer = ConfigValidator.Normalize(ConfigDeepCopy.Clone(cfg));
        var local = peer.Self;
        var localPeer = peer.Peer;

        // 对端的"自己"= 本机的对端节点描述；地址语义互换
        peer.Self = new NodeInfo
        {
            Name = localPeer.Name,
            LocalAddress = localPeer.LocalAddress,
            PeerAddress = local.LocalAddress,
            HeartbeatPort = localPeer.HeartbeatPort
        };
        // Peer.* 描述"导出后在对端机上视角的对端节点"=本机：
        // 引擎以 Peer.PeerAddress 为对端可达地址（心跳/传输/命令目标），须指向本机 IP
        peer.Peer = new NodeInfo
        {
            Name = local.Name,
            LocalAddress = local.LocalAddress,
            PeerAddress = local.LocalAddress,
            HeartbeatPort = local.HeartbeatPort
        };
        peer.PreferPrimary = !peer.PreferPrimary;

        // 附加传输地址：对端机连本机的备选地址 = 本机各冗余链路的本机侧地址（直连网卡拓扑下这正是本机的
        // 多路径可达地址）；无冗余链路则空列表=仅主地址。服务器属性里手填的值描述的是「本机连对端」的路径，不随镜像走
        peer.TransferAddresses = peer.Heartbeat.ExtraLinks
            .Select(l => l.LocalAddress)
            .Where(a => !string.IsNullOrEmpty(a))
            .Distinct()
            .ToList();

        // 附加心跳链路：对端机的监听地址 = 本机视角的对端链路地址，对端机的对端地址 = 本机的该链路监听地址；
        // 端口双端一致，原值保留
        peer.Heartbeat.ExtraLinks = peer.Heartbeat.ExtraLinks
            .Select(l => new HeartbeatLink
            {
                LocalAddress = l.PeerAddress,
                PeerAddress = l.LocalAddress,
                Port = l.Port
            }).ToList();

        // 传输端口：对端的监听口 = 本机配置的对端口；对端视角的「对端(=本机)端口」= 本机监听口。
        // 异端口部署下不镜像会让对端机丢回默认 5391，连接错位
        var transferPort = peer.TransferPort;
        var peerTransferPort = peer.PeerTransferPort;
        peer.TransferPort = peerTransferPort ?? transferPort;
        peer.PeerTransferPort = (peerTransferPort ?? transferPort) == transferPort ? null : transferPort;

        // 集群 Token 与本机路径不随镜像扩散
        peer.PairingToken = null;
        peer.ConfigPath = "";
        return peer;
    }
}

/// <summary>采纳对端配置时的合并规则：集群级字段以对端为准，节点本地字段保留本机自己的值。</summary>
public static class ConfigMirror
{
    /// <summary>
    /// 采纳对端配置：返回「对端的集群级字段 + 本机的节点本地字段」。
    /// 节点本地字段两台机器本就不同，镜像过来的值在本机没有意义：Self（节点名与地址）、PreferPrimary（本机初始
    /// 角色）、Heartbeat.ExtraLinks（本机各链路的监听/对端地址）、TransferAddresses（本机连对端的备选路径）、
    /// Vip.AdapterName / Vip.FailoverAdapterName（网卡名两台机器可能不同）、
    /// Peer.PeerAddress / Peer.HeartbeatPort（本机如何到达对端——镜像里对应的是对端自己的监听地址，
    /// 对端留空表示自动探测时会把本机的对端地址清空，引擎随即退回待配对态）。
    /// Peer.Name 取对端自报的名字；Peer.LocalAddress 优先取对端自报的监听地址。
    /// 其余字段（任务、心跳参数、回切策略、巡检、事件钩子、VIP 地址、传输端口、修订号…）取 incoming。
    /// </summary>
    /// <param name="local">本机当前配置；null（本机尚无配置，如首次收到同步）时全量采用 incoming。</param>
    /// <param name="incoming">对端配置，须已换到本机视角（PeerConfigExporter.BuildPeer 的产物）。不与返回值共享引用。</param>
    public static ClusterConfig MergeIncoming(ClusterConfig? local, ClusterConfig incoming)
    {
        var merged = ConfigValidator.Normalize(ConfigDeepCopy.Clone(incoming));
        if (local is null) return merged;

        var mine = ConfigValidator.Normalize(ConfigDeepCopy.Clone(local));
        merged.Self = mine.Self;
        merged.PreferPrimary = mine.PreferPrimary;
        merged.Heartbeat.ExtraLinks = mine.Heartbeat.ExtraLinks;
        merged.TransferAddresses = mine.TransferAddresses;
        merged.Vip.AdapterName = mine.Vip.AdapterName;
        merged.Vip.FailoverAdapterName = mine.Vip.FailoverAdapterName;

        var peerName = string.IsNullOrWhiteSpace(merged.Peer.Name) ? mine.Peer.Name : merged.Peer.Name;
        var peerListen = string.IsNullOrWhiteSpace(merged.Peer.LocalAddress) ? mine.Peer.LocalAddress : merged.Peer.LocalAddress;
        var reachPeer = string.IsNullOrWhiteSpace(mine.Peer.PeerAddress) ? merged.Peer.PeerAddress : mine.Peer.PeerAddress;
        var peerPort = merged.Peer.HeartbeatPort;
        merged.Peer = new NodeInfo
        {
            Name = peerName,
            LocalAddress = peerListen,
            PeerAddress = reachPeer,
            HeartbeatPort = peerPort,
        };
        return merged;
    }
}
