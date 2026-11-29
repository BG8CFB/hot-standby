using Ha.Agent.Engine;
using Ha.Core.Models;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// 角色判定器（纯函数）的规则表：DESIGN §3.2 的 R1～R10 逐行覆盖，外加接管仲裁的各分支、
/// 双备收敛的发起次序、双主裁决、回切门控文案。每条用例给一组观测，断言决策。
/// </summary>
public class RolePlannerTests
{
    private sealed class B
    {
        public DateTime Now = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        public NodeRole Role = NodeRole.Standby;
        public long Epoch = 5;
        public bool PeerAlive = true;
        public NodeRole PeerRole = NodeRole.Primary;
        /// <summary>对端样本的采集时刻：缺省与 Now 同刻（在线对端的样本是新鲜的）；要演练「在线但样本过旧」时改它。</summary>
        public DateTime PeerLastSeenUtc = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        public long PeerEpoch = 5;
        public string PeerNameInHeartbeat = "PEER";
        public string? PeerTransition;
        public TimeSpan CatchUpBudget = TimeSpan.FromSeconds(30);
        public bool PeerStateSeen = true;
        public bool WitnessConfigured = true;
        public bool? WitnessReachable = true;
        public int WitnessOkCount = 3;
        public int WitnessFailStreak;
        public int WitnessConfirmCount = 3;
        public bool? PeerHostReachable = false;
        public bool? PeerAgentAlive = false;
        public int PeerDownStreak = 3;
        public bool PeerProbeDone = true;
        public bool Isolated;
        public int IsolationRecoveryOkCount;
        public bool InMaintenance;
        public bool InSession;
        public SwitchoverHandoff? Handoff;
        public DateTime PromoteExemptUntilUtc = DateTime.MinValue;
        public DateTime? BothStandbySinceUtc;
        public DateTime? PeerStableSinceUtc;
        public DateTime? GateSinceUtc;
        public DateTime RelinquishUntilUtc = DateTime.MinValue;
        public bool RelinquishActive;
        public bool RelinquishFaultPresent;
        public DateTime NextTakeoverAttemptUtc = DateTime.MinValue;
        public string? NicError;
        public DateTime? NicErrorSinceUtc;
        public bool AppFailureRelinquishPending;
        public bool FailOnHeartbeatOnly;
        public bool StopAppsWhenIsolated = true;
        public bool FailbackAuto = true;
        public bool PreferPrimary = true;
        public int PeerStableSec = 120;
        public int ResyncGateSec = 300;
        public int NicErrorDelayMs;
        public string SelfName = "SELF";
        public string PeerName = "PEER";
        public IReadOnlyList<SyncJobStatus> Jobs = Array.Empty<SyncJobStatus>();

        public ObservationView Build() => new()
        {
            NowUtc = Now,
            Role = Role,
            Epoch = Epoch,
            PeerAlive = PeerAlive,
            PeerRole = PeerRole,
            PeerLastSeenUtc = PeerLastSeenUtc,
            PeerEpoch = PeerEpoch,
            PeerNameInHeartbeat = PeerNameInHeartbeat,
            PeerTransition = PeerTransition,
            PeerStateSeen = PeerStateSeen,
            PeerDead = !PeerAlive,
            WitnessConfigured = WitnessConfigured,
            WitnessAddress = "10.0.0.254",
            WitnessReachable = WitnessReachable,
            WitnessOkCount = WitnessOkCount,
            WitnessFailStreak = WitnessFailStreak,
            WitnessConfirmCount = WitnessConfirmCount,
            PeerHostReachable = PeerHostReachable,
            PeerAgentAlive = PeerAgentAlive,
            PeerDownStreak = PeerDownStreak,
            PeerConfirmCount = RolePlanner.DefaultPeerConfirmCount,
            PeerProbeDone = PeerProbeDone,
            Isolated = Isolated,
            IsolationRecoveryOkCount = IsolationRecoveryOkCount,
            InMaintenance = InMaintenance,
            InSession = InSession,
            Handoff = Handoff,
            PromoteExemptUntilUtc = PromoteExemptUntilUtc,
            BothStandbySinceUtc = BothStandbySinceUtc,
            PeerStableSinceUtc = PeerStableSinceUtc,
            GateSinceUtc = GateSinceUtc,
            LastFailbackAttemptUtc = DateTime.MinValue,
            RelinquishUntilUtc = RelinquishUntilUtc,
            RelinquishActive = RelinquishActive,
            RelinquishReason = "让位原因",
            RelinquishFaultPresent = RelinquishFaultPresent,
            NextTakeoverAttemptUtc = NextTakeoverAttemptUtc,
            NicError = NicError,
            NicErrorSinceUtc = NicErrorSinceUtc,
            AppFailureRelinquishPending = AppFailureRelinquishPending,
            AppFailureReason = "受控服务反复故障",
            FailOnHeartbeatOnly = FailOnHeartbeatOnly,
            StopAppsWhenIsolated = StopAppsWhenIsolated,
            FailbackAuto = FailbackAuto,
            PreferPrimary = PreferPrimary,
            PeerStableSec = PeerStableSec,
            ResyncGateSec = ResyncGateSec,
            NicErrorDelayMs = NicErrorDelayMs,
            HeartbeatIntervalMs = 1000,
            CatchUpBudget = CatchUpBudget,
            SelfName = SelfName,
            PeerName = PeerName,
            Jobs = Jobs,
        };
    }

    private static RoleDecision? Plan(B b) => RolePlanner.Plan(b.Build());

    // ---------------- R3 隔离自停 ----------------

    /// <summary>隔离的全部前提：主机、对端判死、配了见证、见证不可达且连续满确认数的探测窗不可达。</summary>
    private static B IsolationReady() => new()
    {
        Role = NodeRole.Primary, PeerAlive = false, WitnessReachable = false, WitnessOkCount = 0, WitnessFailStreak = 3,
    };

    [Fact]
    public void R3_主机_对端判死_见证连续不可达满确认数_开启开关_隔离自停()
    {
        var d = Plan(IsolationReady());
        Assert.NotNull(d);
        Assert.Equal(TransitionKind.Isolate, d!.Kind);
    }

    [Theory]
    [InlineData("开关关闭")] [InlineData("见证仍可达")] [InlineData("确认计数未归零")] [InlineData("未配见证")]
    [InlineData("对端未判死")] [InlineData("见证不可达未满确认窗")]
    public void R3_任一条件不满足_不隔离(string why)
    {
        var b = IsolationReady();
        switch (why)
        {
            case "开关关闭": b.StopAppsWhenIsolated = false; break;
            case "见证仍可达": b.WitnessReachable = true; break;
            case "确认计数未归零": b.WitnessOkCount = 1; break;
            case "未配见证": b.WitnessConfigured = false; b.WitnessReachable = null; break;
            case "对端未判死": b.PeerAlive = true; break;
            case "见证不可达未满确认窗": b.WitnessFailStreak = 2; break; // ENG2-06：判死那一刻一次 ping 丢包不隔离
        }
        var d = Plan(b);
        Assert.True(d is null || d.Kind != TransitionKind.Isolate, $"{why} 时不得隔离：{d?.Kind}");
    }

    [Fact]
    public void R3_见证确认次数配置为0_按缺省3窗兜底_不因非法配置提前隔离()
    {
        // ENG2-12 的隔离侧：确认次数 ≤0 时若直接比较，「连续不可达 0 窗」恒真——判死后第一拍就隔离
        var b = IsolationReady();
        b.WitnessConfirmCount = 0;
        b.WitnessFailStreak = 0;
        Assert.True(Plan(b) is null || Plan(b)!.Kind != TransitionKind.Isolate);
        b.WitnessFailStreak = RolePlanner.DefaultWitnessConfirmCount;
        Assert.Equal(TransitionKind.Isolate, Plan(b)?.Kind);
    }

    [Fact]
    public void R3_人工强制接管后对端心跳再现前_不自动隔离自停()
    {
        // 人工强制接管后置 ManualOverride：操作者的明确决定优先于自动隔离
        var view = IsolationReady().Build() with { ManualOverrideActive = true };
        Assert.Null(RolePlanner.Plan(view));
    }

    [Fact]
    public void R3_维护模式内_隔离自停不被暂停_是安全动作()
    {
        var d = Plan(new B { Role = NodeRole.Primary, PeerAlive = false, WitnessReachable = false, WitnessOkCount = 0, WitnessFailStreak = 3, InMaintenance = true });
        Assert.Equal(TransitionKind.Isolate, d?.Kind);
    }

    // ---------------- R4 隔离恢复 ----------------

    [Fact]
    public void R4_隔离中_确认窗未满_不动作()
    {
        Assert.Null(Plan(new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 2 }));
    }

    [Fact]
    public void R4_隔离中_对端已升主_本机走降备而不是回绑VIP()
    {
        var d = Plan(new B { Role = NodeRole.Primary, PeerAlive = true, PeerRole = NodeRole.Primary, PeerEpoch = 99, Isolated = true, IsolationRecoveryOkCount = 3 });
        Assert.Equal(TransitionKind.Demote, d?.Kind);
        Assert.Equal(FailoverReason.PeerDirected, d?.ReasonKind);
    }

    [Fact]
    public void R4_隔离中_对端在线但样本过旧_等下一包心跳再动()
    {
        // R3E-15：对端刚翻转角色而下一包主心跳未达时，最后一包样本还带着升主前的身份——凭陈旧样本
        // 恢复（PromoteAll + 绑 VIP）会造成秒级双可写。样本窗口（3s）内的才是新鲜样本
        var b = new B { Role = NodeRole.Primary, PeerAlive = true, PeerRole = NodeRole.Standby, Isolated = true, IsolationRecoveryOkCount = 3 };
        b.PeerLastSeenUtc = b.Now.AddSeconds(-10);
        Assert.Null(Plan(b));
        var d = new B { Role = NodeRole.Primary, PeerAlive = true, PeerRole = NodeRole.Standby, Isolated = true, IsolationRecoveryOkCount = 3 };
        Assert.Equal(TransitionKind.Recover, Plan(d)?.Kind);
    }

    [Fact]
    public void R4_备机带着隔离残留_不在备机上恢复()
    {
        // R3E-04②：隔离只发生在主机上；备机带 Isolated 是残留（如隔离态让出后未清）——
        // 在备机上 Recover 会「持 VIP 可写却自称备机」，R5 对它失明。R2 普通接管（判死 + 仲裁成立）
        // 与残留无关、照常可用：那条路径的 Promote 会正常翻转角色
        var d = Plan(new B { Role = NodeRole.Standby, PeerAlive = true, PeerRole = NodeRole.Standby, Isolated = true, IsolationRecoveryOkCount = 3 });
        Assert.Null(d);
        var d2 = Plan(new B { Role = NodeRole.Standby, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3 });
        Assert.NotEqual(TransitionKind.Recover, d2?.Kind);
    }

    [Fact]
    public void R4_隔离中_对端不是主_恢复本机服务()
    {
        var d = Plan(new B { Role = NodeRole.Primary, PeerAlive = true, PeerRole = NodeRole.Standby, Isolated = true, IsolationRecoveryOkCount = 3 });
        Assert.Equal(TransitionKind.Recover, d?.Kind);
        var d2 = Plan(new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3 });
        Assert.Equal(TransitionKind.Recover, d2?.Kind);
    }

    [Fact]
    public void R4_隔离中_对端仍判死_须接管仲裁成立才恢复_见证可达但对端主机可达时不回绑()
    {
        // ENG2-27：见证丢包与心跳链路故障同时发生又先恢复、而对端其实已凭同一见证接管——
        // 只凭「见证可达」就恢复服务回绑 VIP，心跳链路恢复前就是两台同时对外服务
        var peerHostUp = new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3, PeerHostReachable = true, PeerDownStreak = 0 };
        Assert.Null(Plan(peerHostUp));
        var noWitnessConfirm = new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3, WitnessOkCount = 1 };
        Assert.Null(Plan(noWitnessConfirm));
        var noProbeYet = new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3, PeerProbeDone = false };
        Assert.Null(Plan(noProbeYet));
        // 与接管相同的仲裁成立：见证确认满 + 对端主机连续不可达 → 恢复
        var granted = new B { Role = NodeRole.Primary, PeerAlive = false, Isolated = true, IsolationRecoveryOkCount = 3, WitnessOkCount = 3, PeerHostReachable = false, PeerDownStreak = 3 };
        Assert.Equal(TransitionKind.Recover, Plan(granted)?.Kind);
    }

    // ---------------- R5 双主收敛 ----------------

    [Fact]
    public void R5_对端代次更高_本机让位()
    {
        var d = Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6 });
        Assert.Equal(TransitionKind.Demote, d?.Kind);
        Assert.Equal(FailoverReason.DualPrimaryResolution, d?.ReasonKind);
        Assert.Contains("双主冲突", d?.Reason);
    }

    [Fact]
    public void R5_对端代次更低或对端非主_本机不动作()
    {
        Assert.Null(Plan(new B { Role = NodeRole.Primary, Epoch = 6, PeerEpoch = 5 }));
        Assert.Null(Plan(new B { Role = NodeRole.Primary, PeerRole = NodeRole.Standby }));
        Assert.Null(Plan(new B { Role = NodeRole.Primary, PeerAlive = false }));
    }

    [Theory]
    [InlineData("AAA", true)]   // 同代次、对端名字更小 → 对端胜
    [InlineData("ZZZ", false)]  // 同代次、对端名字更大 → 本机胜
    public void R5_同代次_按节点名字典序平局(string peerNode, bool peerWins)
    {
        var d = Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 5, PeerNameInHeartbeat = peerNode });
        Assert.Equal(peerWins, d?.Kind == TransitionKind.Demote);
    }

    [Fact]
    public void R5_切换会话期间豁免_维护模式内不豁免()
    {
        Assert.Null(Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, InSession = true }));
        Assert.Equal(TransitionKind.Demote, Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, InMaintenance = true })?.Kind);
    }

    [Fact]
    public void R5_对端正在让出的会话内_不按代次裁决()
    {
        // 对端心跳携带 SwitchoverOut：它正在让出（角色翻转前仍报主），此刻按代次裁决可能把两边都打成备机
        Assert.Null(Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, PeerTransition = "SwitchoverOut:s1" }));
        // 会话标识不是让出种类（比如对端也在升主）则不豁免
        Assert.Equal(TransitionKind.Demote, Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, PeerTransition = "SwitchoverIn:s1" })?.Kind);
        // 过时的会话标识（对端已不在会话里，字段为空）不豁免
        Assert.Equal(TransitionKind.Demote, Plan(new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, PeerTransition = null })?.Kind);
    }

    [Fact]
    public void R5_刚升主的豁免期内不把过时主心跳当成冲突()
    {
        var b = new B { Role = NodeRole.Primary, Epoch = 5, PeerEpoch = 6, PromoteExemptUntilUtc = new DateTime(2026, 11, 26, 12, 0, 2, DateTimeKind.Utc) };
        Assert.Null(Plan(b));
    }

    [Fact]
    public void 双主裁决_代次高者胜_同值名字小者胜()
    {
        Assert.True(RolePlanner.PeerWinsDualPrimary(1, "A", 2, "B"));
        Assert.False(RolePlanner.PeerWinsDualPrimary(2, "A", 1, "B"));
        Assert.True(RolePlanner.PeerWinsDualPrimary(3, "B", 3, "A"));
        Assert.False(RolePlanner.PeerWinsDualPrimary(3, "A", 3, "B"));
    }

    // ---------------- 交接逾期收回 ----------------

    private static readonly DateTime T0 = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SwitchoverHandoff HandoffAtT0 = new() { SessionId = "s", StartedUtc = T0, PeerName = "PEER" };

    [Fact]
    public void 交接后对端逾期未升主_收回主角色_未逾期不收()
    {
        var wait = RolePlanner.HandoffWait(TimeSpan.FromSeconds(30), 1000);
        var overdue = Plan(new B { Handoff = HandoffAtT0, PeerRole = NodeRole.Standby, PeerAlive = false, Now = T0 + wait });
        Assert.Equal(TransitionKind.Reclaim, overdue?.Kind);
        var pending = Plan(new B { Handoff = HandoffAtT0, PeerRole = NodeRole.Standby, Now = T0 + wait - TimeSpan.FromSeconds(1) });
        Assert.Null(pending);
        // 对端在线却不在会话里（放弃 / 被守卫阻断）：自让出完成起算满 T2 同样收回
        var idlePeer = Plan(new B { Handoff = HandoffAtT0, PeerRole = NodeRole.Standby, Now = T0 + wait });
        Assert.Equal(TransitionKind.Reclaim, idlePeer?.Kind);
    }

    [Fact]
    public void 交接后对端在升主会话内_豁免至绝对上限_超限视同逾期回收()
    {
        // ENG2-02：对端追平用满预算、守卫探测无超时、升主之后才发主心跳——T2 短于这段合法耗时时本机若收回就是双主。
        // 对端心跳带着本会话的 SwitchoverIn 标识 → 不回收，哪怕已超过 T2——但豁免有绝对上限（R3E-03）：
        // 对端挂死在会话里、会话心跳一直刷新时集群也不能永远无主，超上限即视同逾期（回收仍受执行侧互锁与仲裁复核）
        var wait = RolePlanner.HandoffWait(TimeSpan.FromSeconds(30), 1000);
        var cap = RolePlanner.HandoffSessionExemptCap(TimeSpan.FromSeconds(30), 1000);
        var within = new B
        {
            Handoff = HandoffAtT0 with { SessionSeenUtc = T0 + TimeSpan.FromSeconds(60) },
            PeerRole = NodeRole.Standby, PeerTransition = "SwitchoverIn:s",
            Now = T0 + TimeSpan.FromSeconds(70),
        };
        Assert.Null(Plan(within)); // 已超过 T2 但未到豁免上限：仍在等它完成升主
        var beyond = new B
        {
            Handoff = HandoffAtT0 with { SessionSeenUtc = T0 + cap }, // 会话心跳刷新到上限时刻也无效：上限自让出时刻起算
            PeerRole = NodeRole.Standby, PeerTransition = "SwitchoverIn:s",
            Now = T0 + cap + TimeSpan.FromSeconds(1),
        };
        Assert.Equal(TransitionKind.Reclaim, Plan(beyond)?.Kind);
        // 会话 id 对不上（别的会话）→ 不算在会话内
        var otherSession = new B { Handoff = HandoffAtT0, PeerRole = NodeRole.Standby, PeerTransition = "SwitchoverIn:other", Now = T0 + wait };
        Assert.Equal(TransitionKind.Reclaim, Plan(otherSession)?.Kind);
        // 对端掉线后：自最后一包会话内心跳起算满 T2 才收回（给它的升主流程留出收尾时间）
        var goneAfterSession = new B { Handoff = HandoffAtT0 with { SessionSeenUtc = T0 + TimeSpan.FromSeconds(20) }, PeerRole = NodeRole.Standby, PeerAlive = false, Now = T0 + TimeSpan.FromSeconds(20) + wait };
        Assert.Equal(TransitionKind.Reclaim, Plan(goneAfterSession)?.Kind);
        // 不到 T2 不走「收回」这条路径（对端确已主机死亡的普通接管仲裁是另一条规则，不在此断言）
        var goneTooSoon = new B { Handoff = HandoffAtT0 with { SessionSeenUtc = T0 + TimeSpan.FromSeconds(20) }, PeerRole = NodeRole.Standby, PeerAlive = false, Now = T0 + TimeSpan.FromSeconds(20) + wait - TimeSpan.FromSeconds(1) };
        Assert.True(Plan(goneTooSoon) is null || Plan(goneTooSoon)!.Kind != TransitionKind.Reclaim);
    }

    [Fact]
    public void 交接时限_随追平预算与心跳间隔伸缩_不低于15秒()
    {
        var t2 = RolePlanner.HandoffWait(TimeSpan.FromSeconds(30), 1000);
        Assert.Equal(TimeSpan.FromSeconds(38), t2);
        Assert.Equal(TimeSpan.FromSeconds(15), RolePlanner.HandoffWait(TimeSpan.Zero, 300)); // 下限
        Assert.True(RolePlanner.HandoffWait(TimeSpan.FromSeconds(30), 10_000) > t2);           // 心跳间隔拉长 → 时限拉长
        Assert.Equal(TimeSpan.FromSeconds(215), RolePlanner.HandoffWait(TimeSpan.FromSeconds(30), 60_000)); // 翻转后首包主心跳可能晚 60s
    }

    [Fact]
    public void 会话标识判定_按种类与会话id()
    {
        Assert.True(RolePlanner.PeerInSession("SwitchoverIn:abc", TransitionKind.SwitchoverIn));
        Assert.True(RolePlanner.PeerInSession("SwitchoverIn:abc", TransitionKind.SwitchoverIn, "abc"));
        Assert.False(RolePlanner.PeerInSession("SwitchoverIn:abc", TransitionKind.SwitchoverIn, "abd"));
        Assert.False(RolePlanner.PeerInSession("SwitchoverIn:abc", TransitionKind.SwitchoverOut));
        Assert.False(RolePlanner.PeerInSession("SwitchoverInXabc", TransitionKind.SwitchoverIn));
        Assert.False(RolePlanner.PeerInSession(null, TransitionKind.SwitchoverIn));
        Assert.False(RolePlanner.PeerInSession("", TransitionKind.SwitchoverOut));
    }

    // ---------------- R1 维护模式 ----------------

    [Fact]
    public void R1_维护模式内_自动接管与双备收敛暂停()
    {
        Assert.Null(Plan(new B { PeerAlive = false, InMaintenance = true })); // 对照：非维护时接管
        Assert.Equal(TransitionKind.Promote, Plan(new B { PeerAlive = false })?.Kind);
        var both = new DateTime(2026, 11, 26, 11, 59, 30, DateTimeKind.Utc);
        Assert.Null(Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = both, InMaintenance = true }));
        Assert.Equal(TransitionKind.Promote, Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = both })?.Kind);
    }

    // ---------------- R9 网卡故障 / R10 应用故障 ----------------

    [Fact]
    public void R9_网卡故障持续超防抖_让位_未超防抖不动作_维护内不让位()
    {
        var since = new DateTime(2026, 11, 26, 11, 59, 57, DateTimeKind.Utc);
        B Nic(int delayMs, bool maintenance = false) => new()
        {
            Role = NodeRole.Primary, PeerRole = NodeRole.Standby,
            NicError = "网卡 以太网 状态 Down", NicErrorSinceUtc = since, NicErrorDelayMs = delayMs, InMaintenance = maintenance,
        };
        var d = Plan(Nic(3000)); // 已持续 3s
        Assert.Equal(TransitionKind.Relinquish, d?.Kind);
        Assert.True(d!.RelinquishForNic);
        Assert.Equal(FailoverReason.NicError, d.ReasonKind);
        Assert.Null(Plan(Nic(10_000)));   // 还在防抖窗口内
        Assert.Null(Plan(Nic(3000, maintenance: true)));
    }

    [Fact]
    public void R10_受控服务反复故障_让位_维护内只告警不让位()
    {
        var d = Plan(new B { Role = NodeRole.Primary, PeerRole = NodeRole.Standby, AppFailureRelinquishPending = true });
        Assert.Equal(TransitionKind.Relinquish, d?.Kind);
        Assert.Equal(FailoverReason.AppFailure, d?.ReasonKind);
        Assert.False(d!.RelinquishForNic);
        Assert.Null(Plan(new B { Role = NodeRole.Primary, PeerRole = NodeRole.Standby, AppFailureRelinquishPending = true, InMaintenance = true }));
    }

    // ---------------- R2 非计划接管：仲裁各分支 ----------------

    [Fact]
    public void R2_心跳超时即切换_对端Agent端口不应答_接管()
    {
        var d = Plan(new B { PeerAlive = false, FailOnHeartbeatOnly = true, WitnessConfigured = false, WitnessReachable = null, PeerAgentAlive = false });
        Assert.Equal(TransitionKind.Promote, d?.Kind);
        Assert.Equal(FailoverReason.HeartbeatTimeout, d?.ReasonKind);
        Assert.Equal(DecisionBasis.PeerDead, d?.Basis);
    }

    [Fact]
    public void R2_心跳超时即切换_对端Agent端口仍应答_不切()
    {
        // 连接被拒 = 主机活着（Agent 重启窗口或仅心跳链路故障）
        Assert.Null(Plan(new B { PeerAlive = false, FailOnHeartbeatOnly = true, WitnessConfigured = false, WitnessReachable = null, PeerAgentAlive = true }));
    }

    [Fact]
    public void R2_配了见证_见证确认满且对端连续不可达_接管()
    {
        var d = Plan(new B { PeerAlive = false, WitnessOkCount = 3, WitnessReachable = true, PeerHostReachable = false, PeerDownStreak = 3 });
        Assert.Equal(TransitionKind.Promote, d?.Kind);
        Assert.Equal(FailoverReason.WitnessArbitration, d?.ReasonKind);
        Assert.Contains("见证 10.0.0.254 可达已确认", d?.Reason);
    }

    [Fact]
    public void R2_配了见证_见证不可达_无仲裁拒绝接管()
    {
        var d = Plan(new B { PeerAlive = false, WitnessOkCount = 0, WitnessReachable = false });
        Assert.Null(d);
        var verdict = RolePlanner.EvaluateTakeoverArbitration(new B { PeerAlive = false, WitnessOkCount = 0, WitnessReachable = false }.Build());
        Assert.False(verdict.Granted);
        Assert.Contains("见证不可达", verdict.BlockedReason);
        Assert.Contains("拒绝接管", verdict.BlockedReason);
    }

    [Fact]
    public void R2_配了见证_见证确认未满_不出结论()
    {
        Assert.Null(Plan(new B { PeerAlive = false, WitnessOkCount = 2, WitnessReachable = true }));
        var verdict = RolePlanner.EvaluateTakeoverArbitration(new B { PeerAlive = false, WitnessOkCount = 1, WitnessReachable = true }.Build());
        Assert.Contains("确认中", verdict.BlockedReason);
    }

    [Fact]
    public void R2_见证确认次数为0_见证不可达也不接管_理由如实()
    {
        // ENG2-12：ConfirmCount≤0 时「可达确认计数 < 确认次数」恒假，此前会落到「对端 IP 不通 → 授予」，
        // 见证不可达也被无视，授予理由还写着「见证可达已确认」
        var b = new B { PeerAlive = false, WitnessConfirmCount = 0, WitnessOkCount = 0, WitnessReachable = false };
        Assert.Null(Plan(b));
        var verdict = RolePlanner.EvaluateTakeoverArbitration(b.Build());
        Assert.False(verdict.Granted);
        Assert.Contains("见证不可达", verdict.BlockedReason);
        // 见证可达时按缺省 3 窗确认：只确认了 1 窗不授予
        var partial = new B { PeerAlive = false, WitnessConfirmCount = 0, WitnessOkCount = 1, WitnessReachable = true };
        Assert.Null(Plan(partial));
        // 确认满缺省窗数、对端主机不可达才授予
        var full = new B { PeerAlive = false, WitnessConfirmCount = 0, WitnessOkCount = 3, WitnessReachable = true };
        Assert.Equal(TransitionKind.Promote, Plan(full)?.Kind);
    }

    [Fact]
    public void R2_配了见证_对端IP仍ping通_不接管()
    {
        Assert.Null(Plan(new B { PeerAlive = false, WitnessOkCount = 3, WitnessReachable = true, PeerHostReachable = true, PeerDownStreak = 0 }));
        var verdict = RolePlanner.EvaluateTakeoverArbitration(new B { PeerAlive = false, WitnessOkCount = 3, WitnessReachable = true, PeerHostReachable = true, PeerDownStreak = 0 }.Build());
        Assert.Contains("仍 ping 通", verdict.BlockedReason);
    }

    [Fact]
    public void R2_配了见证_对端不可达确认窗未满_不接管()
    {
        Assert.Null(Plan(new B { PeerAlive = false, WitnessOkCount = 3, WitnessReachable = true, PeerHostReachable = false, PeerDownStreak = 2 }));
    }

    [Fact]
    public void R2_未配见证_对端连续三窗不通且Agent不通_弱仲裁接管()
    {
        var d = Plan(new B { PeerAlive = false, WitnessConfigured = false, WitnessReachable = null, PeerHostReachable = false, PeerAgentAlive = false, PeerDownStreak = 3 });
        Assert.Equal(TransitionKind.Promote, d?.Kind);
        Assert.Equal(FailoverReason.WeakArbitration, d?.ReasonKind);
    }

    [Theory]
    [InlineData("前两窗不通第三窗通")]   // ENG-07：单次 ICMP 失败不再即切
    [InlineData("对端IP仍ping通")]
    [InlineData("对端Agent仍应答")]
    public void R2_未配见证_证据不足不接管(string why)
    {
        var b = new B { PeerAlive = false, WitnessConfigured = false, WitnessReachable = null, PeerHostReachable = false, PeerAgentAlive = false };
        switch (why)
        {
            case "前两窗不通第三窗通": b.PeerDownStreak = 0; b.WitnessOkCount = 0; break; // 第三窗通了 → 连续计数清零
            case "对端IP仍ping通": b.PeerHostReachable = true; b.PeerDownStreak = 0; break;
            case "对端Agent仍应答": b.PeerAgentAlive = true; b.PeerDownStreak = 0; break;
        }
        Assert.Null(Plan(b));
    }

    [Fact]
    public void R2_本轮判死尚无探测结果_不用陈旧证据()
    {
        var d = Plan(new B { PeerAlive = false, PeerProbeDone = false, WitnessOkCount = 3, PeerHostReachable = false, PeerDownStreak = 3 });
        Assert.Null(d);
    }

    [Fact]
    public void R2_守卫阻断后的30秒内不重试_让位故障未消除不自动升主()
    {
        Assert.Null(Plan(new B { PeerAlive = false, WitnessOkCount = 3, NextTakeoverAttemptUtc = new DateTime(2026, 11, 26, 12, 0, 20, DateTimeKind.Utc) }));
        var relinquish = Plan(new B { PeerAlive = false, WitnessOkCount = 3, RelinquishActive = true, RelinquishFaultPresent = true });
        Assert.Null(relinquish);
        var verdict = RolePlanner.EvaluateAutoTakeover(new B { PeerAlive = false, WitnessOkCount = 3, RelinquishActive = true, RelinquishFaultPresent = true }.Build());
        Assert.Contains("暂不自动升主", verdict?.BlockedReason);
    }

    // ---------------- R6 双备收敛 ----------------

    [Fact]
    public void R6_双备持续到期_升主()
    {
        var d = Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = new DateTime(2026, 11, 26, 11, 59, 35, DateTimeKind.Utc) });
        Assert.Equal(TransitionKind.Promote, d?.Kind);
        Assert.Equal(FailoverReason.PeerDirected, d?.ReasonKind);
        Assert.Equal(DecisionBasis.DualStandby, d?.Basis);
    }

    [Fact]
    public void R6_让位抑制期内不参与双备收敛()
    {
        Assert.Null(Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = new DateTime(2026, 11, 26, 11, 58, 0, DateTimeKind.Utc), RelinquishUntilUtc = new DateTime(2026, 11, 26, 12, 0, 30, DateTimeKind.Utc) }));
    }

    [Fact]
    public void R6_交接等待期与切换会话内不参与双备收敛()
    {
        // 交接逾期的收回（Reclaim）是指定的恢复路径：双备收敛抢先升主会与对端的升主流程撞车
        var both = new DateTime(2026, 11, 26, 11, 59, 30, DateTimeKind.Utc);
        Assert.Null(Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = both, Handoff = HandoffAtT0 }));
        Assert.Null(Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = both, InSession = true }));
        Assert.Null(Plan(new B { PeerRole = NodeRole.Standby, BothStandbySinceUtc = both, PeerTransition = "SwitchoverIn:s" }));
    }

    [Fact]
    public void 双备收敛次序_互斥配置优先方先动_异常配置按名字错开_兜底短于让位抑制窗()
    {
        // 互斥配置：PreferPrimary 一方 20s（名字小）/ 25s（名字大）；另一方兜底 30s / 35s
        Assert.Equal(TimeSpan.FromSeconds(20), RolePlanner.DualStandbyWait(true, "AAA", "BBB"));
        Assert.Equal(TimeSpan.FromSeconds(25), RolePlanner.DualStandbyWait(true, "BBB", "AAA"));
        Assert.Equal(TimeSpan.FromSeconds(30), RolePlanner.DualStandbyWait(false, "AAA", "BBB"));
        Assert.Equal(TimeSpan.FromSeconds(35), RolePlanner.DualStandbyWait(false, "BBB", "AAA"));
        // 双 true：两台都是「优先方」，名字小者先动、错开 5s；双 false 同理错开 5s——不会同时接管
        Assert.True(RolePlanner.DualStandbyWait(true, "AAA", "BBB") != RolePlanner.DualStandbyWait(true, "BBB", "AAA"));
        Assert.True(RolePlanner.DualStandbyWait(false, "AAA", "BBB") != RolePlanner.DualStandbyWait(false, "BBB", "AAA"));
        // 主发方刚让位（抑制 40s）时，兜底方在抑制期内接管，而不是让回刚让位的节点
        Assert.True(RolePlanner.DualStandbyWait(false, "BBB", "AAA") < TimeSpan.FromSeconds(RolePlanner.RelinquishSuppressSec));
        // 互斥配置下优先方总是先于兜底方，与名字无关
        Assert.True(RolePlanner.DualStandbyWait(true, "ZZZ", "AAA") < RolePlanner.DualStandbyWait(false, "AAA", "ZZZ"));
    }

    // ---------------- R7 自动回切门控 ----------------

    private static B FailbackReady() => new()
    {
        PeerRole = NodeRole.Primary,
        PeerStableSinceUtc = new DateTime(2026, 11, 26, 11, 57, 0, DateTimeKind.Utc),
        GateSinceUtc = new DateTime(2026, 11, 26, 11, 54, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void R7_门控全部满足_发起计划内切换()
    {
        var d = Plan(FailbackReady());
        Assert.Equal(TransitionKind.SwitchoverIn, d?.Kind);
        Assert.Equal(FailoverReason.AutoFailback, d?.ReasonKind);
    }

    [Theory]
    [InlineData("策略手动")] [InlineData("非优先主")] [InlineData("让位在效")] [InlineData("维护中")]
    [InlineData("对端离线")] [InlineData("对端非主")] [InlineData("对端未稳定")] [InlineData("追平保持未满")]
    public void R7_任一条件不满足不回切(string why)
    {
        var b = FailbackReady();
        switch (why)
        {
            case "策略手动": b.FailbackAuto = false; break;
            case "非优先主": b.PreferPrimary = false; break;
            case "让位在效": b.RelinquishActive = true; break;
            case "维护中": b.InMaintenance = true; break;
            case "对端离线": b.PeerAlive = false; break;
            case "对端非主": b.PeerRole = NodeRole.Standby; break;
            case "对端未稳定": b.PeerStableSinceUtc = new DateTime(2026, 11, 26, 11, 59, 30, DateTimeKind.Utc); break;
            case "追平保持未满": b.GateSinceUtc = new DateTime(2026, 11, 26, 11, 59, 30, DateTimeKind.Utc); break;
        }
        var d = Plan(b);
        Assert.True(d is null || d.Kind != TransitionKind.SwitchoverIn, $"{why} 时不得回切");
    }

    [Fact]
    public void R7_任务滞后超过5秒_即使状态为追平也不回切()
    {
        var b = FailbackReady();
        b.Jobs = new[] { new SyncJobStatus { JobId = "j", State = "CaughtUp", LagSeconds = 60 } };
        Assert.Null(Plan(b));
        b.Jobs = new[] { new SyncJobStatus { JobId = "j", State = "CaughtUp", LagSeconds = null } }; // 无时间维度滞后的任务
        Assert.Equal(TransitionKind.SwitchoverIn, Plan(b)?.Kind);
    }

    [Fact]
    public void R7_上次回切后30秒内不重复发起()
    {
        var b = FailbackReady();
        b.FailbackAuto = true;
        var view = b.Build() with { LastFailbackAttemptUtc = new DateTime(2026, 11, 26, 11, 59, 50, DateTimeKind.Utc) };
        Assert.Null(RolePlanner.Plan(view));
    }

    // ---------------- ENG-24 回切门控文案 ----------------

    [Theory]
    [InlineData("策略手动", "手动回切")]
    [InlineData("非优先主", "不是优先主")]
    [InlineData("让位在效", "让位在效")]
    [InlineData("维护中", "维护模式")]
    [InlineData("对端离线", "等待对端上线")]
    [InlineData("对端非主", "等待对端成为主节点")]
    [InlineData("对端未稳定", "等待对端稳定")]
    [InlineData("追平保持未满", "数据已追平，保持")]
    [InlineData("数据未追平", "等待数据追平")]
    public void FailbackGate_说明卡在哪个门控(string why, string expected)
    {
        var b = FailbackReady();
        switch (why)
        {
            case "策略手动": b.FailbackAuto = false; break;
            case "非优先主": b.PreferPrimary = false; break;
            case "让位在效": b.RelinquishActive = true; break;
            case "维护中": b.InMaintenance = true; break;
            case "对端离线": b.PeerAlive = false; break;
            case "对端非主": b.PeerRole = NodeRole.Standby; break;
            case "对端未稳定": b.PeerStableSinceUtc = new DateTime(2026, 11, 26, 11, 59, 45, DateTimeKind.Utc); break;
            case "追平保持未满": b.GateSinceUtc = new DateTime(2026, 11, 26, 11, 59, 45, DateTimeKind.Utc); break;
            case "数据未追平":
                b.Jobs = new[] { new SyncJobStatus { JobId = "mysql-prod", State = "Syncing", Lag = "滞后 12s" } };
                break;
        }
        var text = RolePlanner.DescribeFailbackGate(b.Build());
        Assert.Contains(expected, text);
    }

    [Fact]
    public void FailbackGate_门控满足时为空_主机不适用()
    {
        Assert.Null(RolePlanner.DescribeFailbackGate(FailbackReady().Build()));
        var primary = FailbackReady();
        primary.Role = NodeRole.Primary;
        Assert.Null(RolePlanner.DescribeFailbackGate(primary.Build()));
    }

    [Fact]
    public void 追平判定_状态与滞后都要满足()
    {
        Assert.True(RolePlanner.AllJobsCaughtUp(Array.Empty<SyncJobStatus>()));
        Assert.True(RolePlanner.AllJobsCaughtUp(new[] { new SyncJobStatus { State = "CaughtUp", LagSeconds = 5 } }));
        Assert.False(RolePlanner.AllJobsCaughtUp(new[] { new SyncJobStatus { State = "CaughtUp", LagSeconds = 6 } }));
        Assert.False(RolePlanner.AllJobsCaughtUp(new[] { new SyncJobStatus { State = "Syncing" } }));
    }

    [Fact]
    public void 未决角色或执行器忙_不做决策()
    {
        Assert.Null(Plan(new B { Role = NodeRole.Unknown }));
        Assert.Null(RolePlanner.Plan(new B { PeerAlive = false, WitnessOkCount = 3 }.Build() with { ExecutorBusy = true }));
    }
}
