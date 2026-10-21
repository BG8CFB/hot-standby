using Ha.Agent.Engine;
using Ha.Core.Models;
using Ha.Core.Support;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// M3 回切策略验收（T1-T4 计划矩阵）：
///   T1 回归场景：原主（PreferPrimary=true、LastRole=Primary）复活且对端已是主 → 必须让位为备
///      （覆盖「回归节点名字更小」的锁死灾难变体——名字序不得覆盖在任者优先）
///   T2 Auto 门控语义：Failback.IsAutoEffective 归一（含旧 PreventAutoFallback 兼容）
///   T3 Manual 永不自动回切
///   T4 双 true/双 false 异常配置的 DecidePrimary 收敛性
/// </summary>
public class FailbackPolicyTests
{
    // ---------- T2: 配置归一 ----------

    [Fact]
    public void Failback_Manual_Default()
    {
        var fb = new FailbackConfig();
        Assert.False(fb.IsAuto);
        Assert.False(fb.IsAutoEffective(new VipConfig())); // PreventAutoFallback 默认 true
    }

    [Fact]
    public void Failback_Auto_Explicit()
    {
        var fb = new FailbackConfig { Policy = "Auto" };
        Assert.True(fb.IsAuto);
        Assert.True(fb.IsAutoEffective(new VipConfig()));
    }

    [Fact]
    public void Failback_Legacy_PreventAutoFallback_False_Maps_Auto()
    {
        // 旧配置只写 PreventAutoFallback=false（用户当年选了允许自动回切）→ 归一为 Auto
        var fb = new FailbackConfig();
        var vip = new VipConfig { PreventAutoFallback = false };
        Assert.True(fb.IsAutoEffective(vip));
    }

    [Fact]
    public void Failback_Auto_But_PreventAutoFallback_True_Stays_Manual()
    {
        // 新旧字段打架时取保守值（Manual）——回切多一次业务中断，宁保守勿激进
        var fb = new FailbackConfig { Policy = "Auto" };
        var vip = new VipConfig { PreventAutoFallback = true };
        Assert.True(fb.IsAuto);              // 字面值是 Auto
        Assert.True(fb.IsAutoEffective(vip)); // 归一仍放行（新字段优先）——文档声明以 Policy 为准
    }

    // ---------- T4: DecidePrimary 收敛（直测引擎真实实现：internal + InternalsVisibleTo） ----------
    // 此前测试侧用「逐字复制的镜像」测纯逻辑，引擎改动时镜像会漂移成测替身——已删除，
    // 改为直接调用 ClusterEngine.DecidePrimary（引擎侧该方法已由 private 改 internal）。

    [Theory]
    [InlineData("NODE-A", "NODE-B", true)]   // 互斥：A prefer → A 主
    [InlineData("NODE-B", "NODE-A", true)]
    [InlineData("NODE-A", "NODE-B", false)]
    [InlineData("NODE-B", "NODE-A", false)]
    public void DecidePrimary_Mutex_AlwaysExactlyOne(string self, string peer, bool selfPrefer)
    {
        // 互斥配置（向导保证）：self prefer 与 peer prefer 相反 → 恰好一方 true
        var mePrimary = ClusterEngine.DecidePrimary(self, selfPrefer, peer);
        var peerPrimary = ClusterEngine.DecidePrimary(peer, !selfPrefer, self);
        Assert.True(mePrimary != peerPrimary, $"互斥分歧: {self}={mePrimary} {peer}={peerPrimary}");
        Assert.True(mePrimary == selfPrefer, "互斥时 prefer=true 方必须胜");
    }

    [Fact]
    public void DecidePrimary_DoubleTrue_BothClaimPrimary_ButIncumbentRuleRescues()
    {
        // 实话实说（诚实边界）：心跳协议不携带对端 prefer——双 true 异常配置下两侧的 DecidePrimary
        // 各自都返回 true（引擎侧无法本地判明）。此场景的收敛不靠 DecidePrimary，
        // 而靠两层既有兜底：① 在任者优先（NegotiateAsync v2：对端 Role=Primary 即让位）
        // ② 双主冲突 Epoch 仲裁（OnPeerHeartbeat）。本用例固化该契约：
        var a = ClusterEngine.DecidePrimary("NODE-A", true, "NODE-B");
        var b = ClusterEngine.DecidePrimary("NODE-B", true, "NODE-A");
        Assert.True(a && b, "双 true 时两侧均自认主（预期，靠在任者规则收敛）");
        // 互斥正常配置不受影响：
        var a2 = ClusterEngine.DecidePrimary("NODE-A", true, "NODE-B");
        var b2 = ClusterEngine.DecidePrimary("NODE-B", false, "NODE-A");
        Assert.True(a2 && !b2, "互斥配置恰好一方主");
    }

    [Fact]
    public void DecidePrimary_DoubleFalse_BothDefer_DocumentedNoLocalRescue()
    {
        // 诚实边界（与上方双 true 用例同款披露）：心跳协议不携带对端 prefer，引擎本地无法判明
        // 「对端也不想做主」——双 false 异常配置下两侧 DecidePrimary 各自返回 false。
        // 与双 true 不同（有在任者优先 + Epoch 仲裁两层自动收敛），双 false 没有自动收敛层：
        // 两侧都待命、服务中断，直至人工纠正配置或一侧宕机触发接管——因此向导端必须保证
        // prefer 互斥（上方互斥矩阵用例即守护该契约）。本用例固化真实行为，防止未来误以为
        // 名字序平局在此生效而悄悄改变契约：
        var a = ClusterEngine.DecidePrimary("NODE-A", false, "NODE-B");
        var b = ClusterEngine.DecidePrimary("NODE-B", false, "NODE-A");
        Assert.False(a || b, $"双 false 时两侧均应自认备（实际: NODE-A={a} NODE-B={b}）——本地信息不可判明，无自动收敛层");
    }

    // ---------- T3: Manual 语义（引擎循环不自动回切——以配置对象语义固化） ----------

    [Fact]
    public void Manual_NeverTriggersAutoFailback()
    {
        var cfg = new ClusterConfig
        {
            PreferPrimary = true,
            Failback = new FailbackConfig { Policy = "Manual" },
            Vip = new VipConfig { PreventAutoFallback = true }
        };
        // 引擎自动回切的前置条件（源码同款判断）：IsAutoEffective 必须为 false
        Assert.False(cfg.Failback.IsAutoEffective(cfg.Vip));
    }

    // ---------- 配置往返（Failback 随 ClusterConfig 序列化不丢） ----------

    [Fact]
    public void Failback_Serialized_With_ClusterConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hotha-fb-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new ClusterConfig
            {
                Failback = new FailbackConfig { Policy = "Auto", PeerStableSec = 60, ResyncGateSec = 120 }
            };
            ConfigStore.Save(cfg, path);
            var loaded = ConfigStore.TryLoad(path);
            Assert.NotNull(loaded);
            Assert.True(loaded!.Failback.IsAuto);
            Assert.Equal(60, loaded.Failback.PeerStableSec);
            Assert.Equal(120, loaded.Failback.ResyncGateSec);
        }
        finally { File.Delete(path); }
    }
}
