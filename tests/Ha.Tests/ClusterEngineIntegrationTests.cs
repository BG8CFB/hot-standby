using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 集群引擎单机集成测试：一台机器上两个引擎实例（不同心跳端口）模拟双节点。
/// 覆盖：引擎启动协商（一主一备）、VIP 状态、状态快照、手动倒换拒绝（非主节点）。
/// VIP 实际绑定需要管理员权限，引擎对 netsh 失败有容错（记日志不崩），断言只验证角色逻辑。
/// </summary>
[Collection("EnvSensitive")] // 依赖 NodeStateStore 进程内 Token（ephemeral 兜底），与改 HOTHA_* 环境变量的类必须串行
public class ClusterEngineIntegrationTests : IAsyncLifetime
{
    private const int PortA = 25390;
    private const int PortB = 25391;

    private readonly string _cfgDir = Path.Combine(Path.GetTempPath(), $"hotha-it-{Guid.NewGuid():N}");

    private static ClusterConfig MakeConfig(bool preferPrimary, int hbPort, int? peerPort) => new()
    {
        Name = "it-cluster",
        PreferPrimary = preferPrimary,
        Self = new NodeInfo { Name = preferPrimary ? "IT-NODE-A" : "IT-NODE-B", PeerAddress = "127.0.0.1", LocalAddress = "127.0.0.1" },
        Peer = new NodeInfo { Name = preferPrimary ? "IT-NODE-B" : "IT-NODE-A", PeerAddress = "127.0.0.1" },
        Heartbeat = new HeartbeatConfig
        {
            IntervalMs = 300,          // 加速测试
            DeadThreshold = 3,
            Port = hbPort,
            PeerPort = peerPort,
            WitnessAddress = null,     // 无见证（避免测试依赖网关 ICMP）
            FailOnHeartbeatOnly = false
        },
        Vip = new VipConfig { Ip = "203.0.113.77", PrefixLength = 24 } // TEST-NET-3 保留段，netsh 绑定会失败但引擎容错
    };

    public Task InitializeAsync() { Directory.CreateDirectory(_cfgDir); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        try { Directory.Delete(_cfgDir, true); } catch { /* 临时目录清理尽力而为 */ }
        await Task.CompletedTask;
    }

    private sealed class NullProviderHost : ISyncProviderHost
    {
        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct) => Task.CompletedTask;
        public Task PromoteAllAsync() => Task.CompletedTask;
        public Task DemoteAllAsync(string newPrimaryAddress) => Task.CompletedTask;
        public Task CatchUpAllAsync(TimeSpan budget) => Task.CompletedTask;
        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role) => Task.CompletedTask;
        public bool IsBuilt => true;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(true);
        public Task StopAllAsync() => Task.CompletedTask;
        public List<SyncJobStatus> GetAllStatuses() => new();
    }

    /// <summary>可记录调用序列的假 Host：验证 P0 断链修复后的生命周期接线（Rebuild 被调、切换时 Promote/Demote 触发、停止时 StopAll）。</summary>
    private sealed class RecordingProviderHost : ISyncProviderHost
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();
        public volatile bool Built;

        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct)
        {
            Calls.Enqueue($"Rebuild:{currentRole}");
            Built = true;
            return Task.CompletedTask;
        }
        public Task PromoteAllAsync() { Calls.Enqueue("PromoteAll"); return Task.CompletedTask; }
        public Task DemoteAllAsync(string newPrimaryAddress) { Calls.Enqueue("DemoteAll"); return Task.CompletedTask; }
        public Task CatchUpAllAsync(TimeSpan budget) { Calls.Enqueue("CatchUpAll"); return Task.CompletedTask; }
        public Task PauseAllAsync() { Calls.Enqueue("PauseAll"); return Task.CompletedTask; }
        public Task ResumeAllAsync(NodeRole role) { Calls.Enqueue($"ResumeAll:{role}"); return Task.CompletedTask; }
        public Task ReconcileAsync(ClusterConfig cfg, NodeRole role) { Calls.Enqueue($"Reconcile:{role}"); return Task.CompletedTask; }
        public bool IsBuilt => Built;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(Built);
        public Task StopAllAsync() { Calls.Enqueue("StopAll"); return Task.CompletedTask; }
        public List<SyncJobStatus> GetAllStatuses() => new();
    }

    /// <summary>P0 断链①回归测试：引擎成为主/备后必须触发 RebuildAsync（修复前该调用全仓为零）。</summary>
    [Fact]
    public async Task Engine_BecomeRole_TriggersProviderRebuild()
    {
        var host = new RecordingProviderHost();
        var engine = new ClusterEngine(MakeConfig(true, PortB, PortA), new RingEventLog(), host);
        await engine.StartAsync(CancellationToken.None);
        try
        {
            // 协商期 10s（无对端 → 单机成主）+ Rebuild 后台触发，15s 余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && host.Calls.IsEmpty)
                await Task.Delay(300);
            Assert.Contains("Rebuild:Primary", host.Calls);
        }
        finally
        {
            await engine.DisposeAsync();
            Assert.Contains("StopAll", host.Calls); // P1：停止必须停 Provider
        }
    }

    [Fact]
    public async Task TwoEngines_Negotiate_PrimaryAndStandby()
    {
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), logA, new NullProviderHost());
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), logB, new NullProviderHost());

        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        try
        {
            // 协商窗口 10s + 余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            NodeRole roleA = NodeRole.Unknown, roleB = NodeRole.Unknown;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                roleA = engineA.Snapshot().MyRole;
                roleB = engineB.Snapshot().MyRole;
                if (roleA == NodeRole.Primary && roleB == NodeRole.Standby) break;
            }

            Assert.Equal(NodeRole.Primary, roleA);   // PreferPrimary=true 的做主
            Assert.Equal(NodeRole.Standby, roleB);
            Assert.True(engineA.Snapshot().PeerAlive, "A 应看到 B 在线");
            Assert.True(engineB.Snapshot().PeerAlive, "B 应看到 A 在线");
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    [Fact]
    public async Task StandbyEngine_RejectsManualFailover()
    {
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new NullProviderHost());
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 等协商完成（B 在无对端时按 PreferPrimary=false 待命）
            await Task.Delay(2000);
            var err = await engineB.ManualFailoverAsync();
            Assert.NotNull(err); // 备节点必须拒绝手动倒换
            Assert.Contains("不是主节点", err);
        }
        finally { await engineB.DisposeAsync(); }
    }

    [Fact]
    public async Task FailOnHeartbeatOnly_StandbyTakesOver_WhenPeerDies()
    {
        // B 配置心跳超时即切换，A 起来后杀掉 → B 应在 DeadThreshold×Interval 内接管
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());

        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        // 等双方协商到位
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Standby)
            await Task.Delay(300);

        // 杀 A（模拟主节点宕机）
        await engineA.DisposeAsync();

        // B 应接管（0.3s×3=0.9s 判死 + 处理，留 10s 余量）
        var deadline2 = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline2 && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);

        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        await engineB.DisposeAsync();
    }

    /// <summary>
    /// 自动回切断链回归（blocker 缺陷修复）：原实现门控满足后调 ManualFailoverAsync——该方法要求
    /// 调用方是 Primary，备机调用必被拒、门控空转死循环。修复后语义：备侧发起协调倒换
    /// （本机升主 + 命令对端降级）。测试用直连回调模拟生产环境的 TransferClient.PeerDemoteAsync
    /// （两者最终都进 AcceptPeerDirectedDemoteAsync，链路等价）。
    /// 行为变化说明：断言依据新语义编写——修复前本场景永远停在「A'=Standby / B=Primary」。
    /// </summary>
    [Fact]
    public async Task AutoFailback_StandbyWithPrimaryPeer_CoordinatedSwitchback()
    {
        // 阶段一：A(prefer) 主、B 备；杀 A → B 接管（FailOnHeartbeatOnly 模式，模拟原主故障）
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline
               && (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
        Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

        await engineA.DisposeAsync(); // 原主宕机

        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
            await Task.Delay(300);
        Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);

        // 阶段二：原主复活（Auto 回切、门控时长压到 1s）→ 期望 A' 协调倒换回主、B 降级
        var cfgA2 = MakeConfig(true, PortA, PortB);
        cfgA2.Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 1, ResyncGateSec = 1 };
        var engineA2 = new ClusterEngine(cfgA2, new RingEventLog(), new NullProviderHost(),
            peerDemote: (peer, timeoutMs) => engineB.AcceptPeerDirectedDemoteAsync());
        await engineA2.StartAsync(CancellationToken.None);
        try
        {
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
            while (DateTime.UtcNow < deadline
                   && !(engineA2.Snapshot().MyRole == NodeRole.Primary && engineB.Snapshot().MyRole == NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA2.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);
        }
        finally
        {
            await engineA2.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>协商期心跳回归（缺陷修复）：双引擎零间隔同时启动，必须在协商死线（10s）之前完成
    /// 角色协商。修复前：协商窗内双方都不发心跳，互相看不见、各自盲等满 10s 死线按缺省角色定夺
    /// （e2e 场景③实测失败根因）。判据：7s 内（死线-3s 余量）角色稳定为一主一备且互相在线。</summary>
    [Fact]
    public async Task SimultaneousStart_NegotiatesBeforeDeadline_BeatsFlowDuringNegotiation()
    {
        var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
        var engineB = new ClusterEngine(MakeConfig(false, PortB, PortA), new RingEventLog(), new NullProviderHost());
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(7); // 必须早于 10s 协商死线
            while (DateTime.UtcNow < deadline
                   && !(engineA.Snapshot().MyRole == NodeRole.Primary && engineB.Snapshot().MyRole == NodeRole.Standby))
                await Task.Delay(200);

            Assert.True(engineA.Snapshot().MyRole == NodeRole.Primary
                && engineB.Snapshot().MyRole == NodeRole.Standby,
                $"7s 内未完成协商（A={engineA.Snapshot().MyRole} B={engineB.Snapshot().MyRole}）——协商期心跳未生效");
            Assert.True(engineA.Snapshot().PeerAlive, "A 应在协商期看到 B");
            Assert.True(engineB.Snapshot().PeerAlive, "B 应在协商期看到 A");
        }
        finally
        {
            await engineA.DisposeAsync();
            await engineB.DisposeAsync();
        }
    }

    /// <summary>从未见过对端的判死回归（缺陷修复）：对端先死、备机后启动（FailOnHeartbeatOnly 模式）。
    /// 修复前 _peerMissedBeats 只在 _peerAlive=true 后累计 → peerDead 恒 false → 永不接管。</summary>
    [Fact]
    public async Task StandbyTakesOver_WhenPeerDiedBeforeEverSeen()
    {
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgB.Heartbeat.FailOnHeartbeatOnly = true;
        var engineB = new ClusterEngine(cfgB, new RingEventLog(), new NullProviderHost());
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            // 12s 从未见过宽限（含协商窗）+ 3×300ms 判死 + 处理余量
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
        }
        finally { await engineB.DisposeAsync(); }
    }

    /// <summary>审计缺陷 C7 回归：被对端命令升主（手动倒换的升主侧）时 epoch 必须对齐到
    /// 「不低于对端最后观测值」再 +1。修复前本机 epoch 只按自身历史递增——本机曾让位后
    /// epoch 落后于接管过多次的对端，升主后双主仲裁会立刻把自己打回备机，而命令方已在
    /// 确认后降级 → 双备死锁。同时覆盖 C10 双主仲裁路径：对端 epoch 高 → 在任主让位。</summary>
    [Fact]
    public async Task PeerDirectedTakeover_EpochAlignedToPeer_SurvivesTransitionWindow()
    {
        // 独立 token（env 优先级最高，绕开 NodeStateStore 磁盘解析），测试后恢复
        Environment.SetEnvironmentVariable("HOTHA_TOKEN", "it-c7-token");
        try
        {
            var engineA = new ClusterEngine(MakeConfig(true, PortA, PortB), new RingEventLog(), new NullProviderHost());
            await engineA.StartAsync(CancellationToken.None);
            try
            {
                // A 单机成主（协商窗 10s + 余量）
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Primary)
                    await Task.Delay(300);
                Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);

                // 模拟对端 B（长期接管、epoch 极高的在任主）持续发心跳——用真实 HeartbeatChannel
                // 生成合法 HMAC 报文；epoch 高于 A → 双主仲裁让 A 归位为备（C10：epoch 高者胜）。
                // 取大数：本测试类的 node-state.json 跨用例共享（同 _cfgDir），A 的 epoch 会被历史
                // 用例抬高，固定小值会偶发「不够高」而让让位断言悬空
                const long peerEpoch = 9_000_000;
                await using var fakeB = new Ha.Net.HeartbeatChannel("IT-NODE-B", "127.0.0.1", 25395, "it-c7-token");
                await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (DateTime.UtcNow < deadline && engineA.Snapshot().MyRole != NodeRole.Standby)
                {
                    await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                    await Task.Delay(300);
                }
                Assert.Equal(NodeRole.Standby, engineA.Snapshot().MyRole); // C10：对端 epoch 高 → 让位

                // B 命令 A 升主（手动倒换的升主侧）。修复后 A 的 epoch 对齐为 peerEpoch+1
                Assert.Null(await engineA.AcceptPeerDirectedTakeoverAsync());

                // 过渡窗口：B 仍在广播自己的 Primary 心跳（降级尚未完成）——
                // 修复后 A（epoch=peerEpoch+1）不得被打回，否则双备死锁
                for (var i = 0; i < 15; i++)
                {
                    await fakeB.SendAsync("127.0.0.1", (int)NodeRole.Primary, 0, true, epoch: peerEpoch, sendPort: PortA);
                    await Task.Delay(300);
                }
                Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            }
            finally { await engineA.DisposeAsync(); }
        }
        finally { Environment.SetEnvironmentVariable("HOTHA_TOKEN", null); }
    }

    /// <summary>审计缺陷 C9 回归：见证可达 + 心跳丢失 → 备机经「见证确认」路径接管成主。
    /// 此前自动化只覆盖了「见证不可达拒绝接管」（e2e 场景①）与「无见证弱仲裁不接管」（场景②），
    /// 主力接管分支（见证可达确认）零验证。见证用 127.0.0.1（本机永远可达）。</summary>
    [Fact]
    public async Task WitnessReachable_StandbyTakesOver_AfterPeerDeath()
    {
        var logA = new RingEventLog();
        var logB = new RingEventLog();
        var cfgA = MakeConfig(true, PortA, PortB);
        var cfgB = MakeConfig(false, PortB, PortA);
        cfgA.Heartbeat.WitnessAddress = "127.0.0.2"; // 见证（环回段另一地址，仅作区分标识）
        cfgB.Heartbeat.WitnessAddress = "127.0.0.2";

        var engineA = new ClusterEngine(cfgA, logA, new NullProviderHost());
        var engineB = new ClusterEngine(cfgB, logB, new NullProviderHost());
        // 可达性注入（同机双进程拓扑 127.0.0.1 恒 ping 通，无法复现「对端主机死」）：
        // 见证 127.0.0.2 → 可达；其余（对端 PeerAddress）→ 不可达 = 模拟 A 主机宕机
        engineB.PingOverride = ip => Task.FromResult(ip == "127.0.0.2");
        await engineA.StartAsync(CancellationToken.None);
        await engineB.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline &&
                   (engineA.Snapshot().MyRole != NodeRole.Primary || engineB.Snapshot().MyRole != NodeRole.Standby))
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineA.Snapshot().MyRole);
            Assert.Equal(NodeRole.Standby, engineB.Snapshot().MyRole);

            await engineA.DisposeAsync(); // 模拟主机 A 宕机（心跳消失）

            // B：判死（3×300ms）+ 见证确认 → 接管。修复前该分支无任何自动化验证
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && engineB.Snapshot().MyRole != NodeRole.Primary)
                await Task.Delay(300);
            Assert.Equal(NodeRole.Primary, engineB.Snapshot().MyRole);
            Assert.Contains(logB.Snapshot(), e => e.Message.Contains("见证") && e.Message.Contains("可达"));
        }
        finally
        {
            await engineB.DisposeAsync();
        }
    }
}
