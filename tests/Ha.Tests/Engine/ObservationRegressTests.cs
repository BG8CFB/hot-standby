using System.Net;
using Ha.Agent.Engine;
using Ha.Core.Models;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 观测层回归（2026-11-29 VM 实测缺陷的对应用例）：
/// 1. 对端判死恢复后，陈旧探测结论必须清空（status 里不再显示隔离期的「见证: 不可达」）；
/// 2. 恢复时刻在途的那一轮探测（判死期发出、恢复后才落地）同样不得写回——它的结论属于已经结束的判死期。
/// </summary>
public class ObservationRegressTests
{
    private static HeartbeatMessage Beat(long seq) => new()
    {
        Node = "HA-B",
        Role = (int)NodeRole.Standby,
        Health = 0,
        Epoch = 1,
        Seq = seq,
    };

    private static readonly IPEndPoint From = new(IPAddress.Loopback, 5390);

    /// <summary>推进节拍让对端判死（心跳间隔 1s、5 个丢失窗判死）。</summary>
    private static void LetPeerDie(EngineObservation obs, DateTime t0, int beats = 6)
    {
        for (var i = 1; i <= beats; i++)
            obs.TrackDead(t0.AddSeconds(i), 1000, 5, t0, 0);
    }

    [Fact]
    public void 对端判死恢复后_探测结论清空不再残留()
    {
        var obs = new EngineObservation(new object());
        var t0 = DateTime.UtcNow;
        obs.RecordHeartbeat(Beat(1), From, t0); // 在线
        LetPeerDie(obs, t0);
        Assert.False(obs.PeerAlive, "前置：对端应已判死");
        obs.RecordProbeRound(witnessReachable: false, peerHostReachable: false, peerAgentAlive: null, peerDown: true, t0.AddSeconds(7));
        Assert.False(obs.WitnessReachable ?? true, "判死期探测结论应可见");

        obs.RecordHeartbeat(Beat(2), From, t0.AddSeconds(8)); // 恢复
        Assert.True(obs.PeerAlive);
        Assert.Null(obs.WitnessReachable);
        Assert.Null(obs.PeerHostReachable);
        Assert.Null(obs.PeerAgentAlive);
    }

    [Fact]
    public void 恢复后落地的在途探测轮_结论被丢弃()
    {
        var obs = new EngineObservation(new object());
        var t0 = DateTime.UtcNow;
        obs.RecordHeartbeat(Beat(1), From, t0);
        LetPeerDie(obs, t0);
        // 恢复（心跳先到）
        obs.RecordHeartbeat(Beat(2), From, t0.AddSeconds(8));
        Assert.True(obs.PeerAlive);
        // 判死期发出的探测轮此刻才跑完落地
        obs.RecordProbeRound(witnessReachable: false, peerHostReachable: false, peerAgentAlive: null, peerDown: true, t0.AddSeconds(9));
        Assert.True(obs.WitnessReachable is null, "在途探测轮的结论不得写回在线期");
        Assert.Null(obs.PeerHostReachable);
        Assert.True(obs.PeerAgentAlive is null);
    }
}
