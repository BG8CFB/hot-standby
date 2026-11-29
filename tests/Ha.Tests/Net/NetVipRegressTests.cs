using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Ha.Core.Support;
using Ha.Net;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// VIP 管理与免费 ARP 回归（第一轮代码审查 NET-02 / NET-03 / NET-08 / NET-13 / NET-14 / NET-18 / NET-21）。
/// 全部用注入的假网卡、假 netsh、假 ARP（<see cref="VipEnvironment"/>）：不在宿主机执行 netsh、不改地址、不发真实 ARP。
///  - NET-02（P1）：SendARP 入参字节序传反（瞬间返回 1168，免费 ARP 从未发出）；返回码语义把「已发出无应答」当成健康；
///    绑定前缺「地址已被别的机器占用」的冲突探测；
///  - NET-03：VIP 等于本机网卡自有地址时解绑会把主 IP 删掉；
///  - NET-13：解绑只删第一块网卡、失败丢 netsh 输出、不保证清干净；
///  - NET-14：DHCP 网卡报「找不到网卡」、点名的网卡不做同网段校验、自动选卡会选中 0.0.0.0/0 的网卡；
///  - NET-08：禁用 DAD 是持久修改且从不还原。
/// </summary>
public class NetVipRegressTests
{
    // ========================= NET-02：IP Helper 入参与返回码 =========================

    /// <summary>IPAddr 是网络字节序的 ULONG：地址字节原样小端读出。先反转再读得到的是另一个地址，ARP 根本发不出。</summary>
    [Fact]
    public void NET02_IPAddr入参_网络字节序()
    {
        var ip = IPAddress.Parse("192.168.1.204");
        Assert.Equal(0xCC01A8C0u, IPv4Math.ToIpAddr(ip));  // C0 A8 01 CC 原样读出
        Assert.Equal(0xC0A801CCu, IPv4Math.ToUint(ip));    // 点分十进制语义（供掩码运算），两者不可混用
        Assert.Equal(0x0100007Fu, IPv4Math.ToIpAddr(IPAddress.Parse("127.0.0.1")));
        Assert.Equal(0x00000000u, IPv4Math.ToIpAddr(IPAddress.Any));
    }

    /// <summary>返回码 → 结论的判定表（ArpOutcome 为 internal，不能作公开用例的参数，故用单用例逐行断言）。</summary>
    [Fact]
    public void NET02_返回码分类()
    {
        var local = new[] { "00-11-22-33-44-01" };
        (int Rc, string? MacHex, ArpOutcome Expected)[] cases =
        {
            (0, "00-11-22-33-44-01", ArpOutcome.SelfAnswered),   // 有应答，是本机网卡：协议栈自答，正常
            (0, "AA-BB-CC-00-00-01", ArpOutcome.ForeignAnswered), // 有应答，不是本机：别的机器在用
            (67, null, ArpOutcome.NoReply),                        // ERROR_BAD_NET_NAME：已发出无应答
            (31, null, ArpOutcome.NoReply),                        // ERROR_GEN_FAILURE（2003 及更早）
            (1168, null, ArpOutcome.SourceNotLocal),               // ERROR_NOT_FOUND：源地址不是本机接口地址
            (87, null, ArpOutcome.NotSent),
            (5, null, ArpOutcome.NotSent),                         // ACCESS_DENIED
            (0, null, ArpOutcome.NotSent),                         // 成功却无 MAC：没有可用结果
            (-1, null, ArpOutcome.NotSent),
        };
        foreach (var (rc, macHex, expected) in cases)
        {
            var mac = macHex is null ? null : Mac(macHex);
            Assert.True(expected == ArpClassifier.Classify(rc, mac, local),
                $"rc={rc} mac={macHex ?? "null"} 应判为 {expected}");
        }
    }

    /// <summary>P/Invoke 结构体布局在 x64 / x86 下都必须与 SDK 定义一致（偏移错一位读到的就是垃圾 MAC）。</summary>
    [Fact]
    public void NET02_MIB_IPNET_ROW2结构体布局()
    {
        var (rowSize, sockaddrSize) = NeighborArp.StructSizes();
        Assert.Equal(88, rowSize);
        Assert.Equal(28, sockaddrSize);

        var offsets = NeighborArp.RowOffsets();
        Assert.Equal(0, offsets.Address.ToInt64());
        Assert.Equal(28, offsets.InterfaceIndex.ToInt64());
        Assert.Equal(32, offsets.InterfaceLuid.ToInt64());
        Assert.Equal(40, offsets.PhysicalAddress.ToInt64());
        Assert.Equal(72, offsets.PhysicalAddressLength.ToInt64());
        Assert.Equal(76, offsets.State.ToInt64());
        Assert.Equal(80, offsets.Flags.ToInt64());
        Assert.Equal(84, offsets.ReachabilityTime.ToInt64());
    }

    // ========================= NET-02：绑定前冲突探测 =========================

    [Fact]
    public async Task NET02_绑定前_集群外主机应答VIP_拒绝绑定()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-01"));       // 有主机在应答 VIP
        env.PeerReply = _ => new ArpReply(67, null);                           // 对端地址解析不出（不是对端）

        var err = await mgr.BindAsync();

        Assert.NotNull(err);
        Assert.Contains("已被其它主机占用", err!);
        Assert.Contains("AA-BB-CC-00-00-01", err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));    // 拒绝绑定：不下发 add
        Assert.Single(env.Probes);                                       // 探测确实做过
        Assert.Equal(IPAddress.Parse("192.168.1.250"), env.Probes[0].Target);
        Assert.Equal(4, env.Probes[0].IfIndex);
    }

    [Fact]
    public async Task NET02_绑定前_无人应答_正常绑定()
    {
        var env = new FakeNet();
        env.ProbeReply = _ => new ArpReply(67, null); // 地址空闲
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        Assert.Null(await mgr.BindAsync());
        Assert.Contains("192.168.1.250", env.Primary.Active);
    }

    /// <summary>计划内切换的时序是「旧主先解绑、新主后才绑定」：应答 VIP 的即便是对端地址解析出的 MAC，也说明对端仍在以
    /// 主节点身份运行（让出未发生或已回滚）——此刻绑定就是双 VIP，必须拒绝；对端是否应答 VIP 不再靠解析对端 MAC 来判别。</summary>
    [Fact]
    public async Task NET02_绑定前_应答方是对端_说明对端仍是主节点_拒绝绑定()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-02"));
        env.PeerReply = peer => peer.ToString() == "192.168.1.20" ? new ArpReply(0, Mac("AA-BB-CC-00-00-02")) : new ArpReply(67, null);

        var err = await mgr.BindAsync();

        Assert.NotNull(err);
        Assert.Contains("已被其它主机占用", err!);
        Assert.Contains("AA-BB-CC-00-00-02", err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));    // 拒绝绑定：不下发 add
        Assert.DoesNotContain(log, l => l.Contains("计划内交接"));               // 不再有「计划内交接放行」
        Assert.Empty(env.SendArpCalls);                                          // 不再为判别应答方去解析对端 MAC
    }

    /// <summary>未注入对端地址时同样拒绝：有没有对端地址不影响「有主机在应答 VIP」这个事实。</summary>
    [Fact]
    public async Task NET02_绑定前_未提供对端地址_有主机应答仍拒绝绑定()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-01"));

        var err = await mgr.BindAsync();

        Assert.NotNull(err);
        Assert.Contains("已被其它主机占用", err!);
        Assert.DoesNotContain("192.168.1.250", env.Primary.Active);
        Assert.DoesNotContain(log, l => l.Contains("无法判别"));
    }

    /// <summary>强制绑定（人工强制接管 / 收回主角色）越过冲突并留痕——不受对端放行删除的影响。</summary>
    [Fact]
    public async Task NET02_绑定前_应答方是对端_强制绑定越过并留痕()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-02"));
        env.PeerReply = peer => peer.ToString() == "192.168.1.20" ? new ArpReply(0, Mac("AA-BB-CC-00-00-02")) : new ArpReply(67, null);

        Assert.Null(await mgr.BindAsync(force: true));
        Assert.Contains("192.168.1.250", env.Primary.Active);
        Assert.Contains(log, l => l.Contains("强制绑定"));
    }

    [Fact]
    public async Task NET02_强制绑定_越过冲突探测并留痕()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-01"));
        env.PeerReply = _ => new ArpReply(67, null);

        Assert.Null(await mgr.BindAsync(force: true));
        Assert.Contains(log, l => l.Contains("强制绑定"));
    }

    /// <summary>无人应答时系统要 3~4 秒才报无应答：非计划倒换不能等这么久——预算内无结果即放行，迟到结果只留痕。</summary>
    [Fact]
    public async Task NET02_绑定前_探测超预算_放行不等满系统超时_迟到结果留痕()
    {
        var env = new FakeNet { ProbeBudgetOverride = null }; // 本用例测的就是产品 500ms 预算：回落默认，不放宽
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ProbeReply = _ => { Thread.Sleep(3000); return new ArpReply(0, Mac("AA-BB-CC-00-00-01")); }; // 3 秒后才返回：应答的不是本机

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var err = await mgr.BindAsync();
        sw.Stop();

        Assert.Null(err);
        Assert.True(sw.ElapsedMilliseconds < 2500, $"绑定耗时 {sw.ElapsedMilliseconds}ms：等满了系统的 ARP 超时");
        Assert.Contains("192.168.1.250", env.Primary.Active);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTime.UtcNow < deadline && !log.Any(l => l.Contains("绑定后才收到"))) await Task.Delay(50);
        Assert.Contains(log, l => l.Contains("绑定后才收到") && l.Contains("AA-BB-CC-00-00-01"));
    }

    /// <summary>探测通道抛异常（老系统没有 ResolveIpNetEntry2 等）：按无冲突继续并留痕，不影响绑定。</summary>
    [Fact]
    public async Task NET02_绑定前_探测通道异常_不影响绑定()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ProbeReply = _ => throw new EntryPointNotFoundException("ResolveIpNetEntry2");

        Assert.Null(await mgr.BindAsync());
        Assert.Contains(log, l => l.Contains("冲突探测不可用"));
    }

    /// <summary>探测返回 rc=0 却没有可用 MAC（地址长度为 0 或越界）：没有可判定的结果——按无冲突继续并留痕，
    /// 不去解析对端 MAC、更不能对空 MAC 取值（第二轮审核 CORE2-10：此处原先空引用，绑定直接抛异常）。</summary>
    [Fact]
    public async Task CORE2_10_探测成功却无MAC_按无结果留痕继续绑定_不空引用()
    {
        var env = new FakeNet();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ProbeReply = _ => new ArpReply(0, null);                 // rc=0，MAC=null
        env.PeerReply = peer => new ArpReply(0, Mac("AA-BB-CC-00-00-02"));

        var err = await mgr.BindAsync();

        Assert.Null(err);
        Assert.True(mgr.IsHeld());
        Assert.Contains(log, l => l.Contains("冲突探测返回成功却没有应答方 MAC"));
        Assert.Empty(env.SendArpCalls); // 没有可比较的 MAC：不去解析对端地址
    }

    // ========================= R3N-04：DAD 重复态的 VIP 不算持有 =========================

    /// <summary>地址挂在网卡上但被 DAD 判为重复（禁用 DAD 失败且仍有主机在应答 VIP）：内核不收不发，不算「已持有」——
    /// 否则引擎报「主节点、VIP 本机持有」而业务不通，回绑自愈也不触发。Tentative（检测进行中）、Deprecated 与未知状态仍算持有。</summary>
    [Fact]
    public void R3N04_VIP处于DAD重复或无效态_IsHeld为假_其它状态仍为真()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250");
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());
        Assert.True(mgr.IsHeld()); // 未采集到状态：按 Preferred

        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Tentative;
        Assert.True(mgr.IsHeld());
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Deprecated;
        Assert.True(mgr.IsHeld());
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Duplicate;
        Assert.False(mgr.IsHeld());
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Invalid;
        Assert.False(mgr.IsHeld());
    }

    /// <summary>重复态不会自行恢复，直接 add 只会报「对象已存在」：回绑时必须先移除再重绑。占用方已消失则恢复持有。</summary>
    [Fact]
    public async Task R3N04_重复态的VIP_回绑时先移除再重绑_占用方已消失则恢复持有()
    {
        var env = new FakeNet();
        var log = new List<string>();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Duplicate;
        env.ProbeReply = _ => new ArpReply(67, null); // 此刻没有人应答 VIP
        var mgr = env.Manager("192.168.1.250", 24, log);

        Assert.Null(await mgr.BindAsync());

        var del = env.Commands.FindIndex(c => c.Contains("delete address"));
        var add = env.Commands.FindIndex(c => c.Contains("add address"));
        Assert.True(del >= 0 && add > del, $"必须先移除重复态的地址再重新绑定（命令序列：{string.Join(" | ", env.Commands)}）");
        Assert.True(mgr.IsHeld());
        Assert.Contains(log, l => l.Contains("DAD 重复/无效态") && l.Contains("已移除"));
    }

    /// <summary>移除重复态地址后冲突探测仍看到有主机在应答：那是真占用——拒绝绑定，死地址也已从网卡上清掉。</summary>
    [Fact]
    public async Task R3N04_重复态的VIP_移除后探测到占用方仍在_拒绝绑定_死地址已清()
    {
        var env = new FakeNet();
        var log = new List<string>();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Duplicate;
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-01"));
        env.PeerReply = _ => new ArpReply(67, null); // 应答方不是对端
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });

        var err = await mgr.BindAsync();

        Assert.Contains("已被其它主机占用", err!);
        Assert.False(env.Primary.Has("192.168.1.250"), "重复态的死地址应已从网卡移除");
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
        Assert.False(mgr.IsHeld());
    }

    /// <summary>禁用 DAD 彻底失败时，刚被判重复的地址不加回去：加回去多半再判重复，引擎会每隔一两秒「移除→重绑→再重复」来回抖。
    /// 返回明确原因，引擎按既有节奏（30 秒）重试。</summary>
    [Fact]
    public async Task R3N04_重复态的VIP_禁用DAD失败_不把地址加回去_返回明确原因()
    {
        var env = new FakeNet { RejectDadDisable = true };
        var log = new List<string>();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.Dad["192.168.1.250"] = DuplicateAddressDetectionState.Duplicate;
        env.ProbeReply = _ => new ArpReply(67, null);
        var mgr = env.Manager("192.168.1.250", 24, log);

        var err = await mgr.BindAsync();

        Assert.NotNull(err);
        Assert.Contains("重复地址检测", err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
        Assert.False(env.Primary.Has("192.168.1.250"));
        Assert.Contains(log, l => l.Contains("禁用重复地址检测失败"));
    }

    /// <summary>冲突拒绝绑定时必须恢复网卡默认的重复地址检测（R3N-08）：禁用（dadtransmits=0，store=active）
    /// 与探测并行进行，探测判冲突后直接返回的话，该设置会留在协议栈上直到重启——冲突期间这张网卡上新增的
    /// 任何地址都不做重复地址检测，真正的地址冲突被静默接入。</summary>
    [Fact]
    public async Task R3N08_冲突拒绝绑定_恢复网卡默认DAD()
    {
        var env = new FakeNet();
        var log = new List<string>();
        env.ProbeReply = _ => new ArpReply(0, Mac("AA-BB-CC-00-00-01")); // 有别的主机在应答 VIP
        env.PeerReply = _ => new ArpReply(67, null);                      // 应答方不是对端
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });

        var err = await mgr.BindAsync();

        Assert.Contains("已被其它主机占用", err!);
        Assert.Equal(3, env.Primary.DadTransmits); // 禁用被撤销：网卡 DAD 回到默认值，不是留到重启
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
    }

    // ========================= NET-02：免费 ARP 的返回码语义与日志 =========================

    /// <summary>绑定之后 rc=0 + 本机 MAC 是协议栈自答：属正常，不得报成地址冲突，也不得谎报「已广播」。</summary>
    [Fact]
    public async Task NET02_免费ARP_本机自答属正常_日志如实()
    {
        var env = FakeNet.WithVipHeld();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ArpReplies = (dest, _) => new ArpReply(0, Mac(env.Primary.Mac));

        mgr.BroadcastGratuitousArp(5);
        await mgr.PendingAnnouncements;

        Assert.Contains(log, l => l.Contains("本机协议栈应答 5 次"));
        Assert.DoesNotContain(log, l => l.Contains("地址冲突"));
        Assert.DoesNotContain(log, l => l.Contains("未发出"));
    }

    /// <summary>有其它主机应答 VIP：必须报疑似地址冲突并给出 MAC（旧实现从未可能触发）。</summary>
    [Fact]
    public async Task NET02_免费ARP_他机应答_报疑似地址冲突()
    {
        var env = FakeNet.WithVipHeld();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ArpReplies = (dest, _) => new ArpReply(0, Mac("AA-BB-CC-00-00-09"));

        mgr.BroadcastGratuitousArp(3);
        await mgr.PendingAnnouncements;

        Assert.Contains(log, l => l.Contains("疑似地址冲突") && l.Contains("AA-BB-CC-00-00-09"));
    }

    /// <summary>一次都没发出（如 VIP 尚未绑定到本机，rc=1168）：不得再记「已广播 N 次免费 ARP」这种成功日志。</summary>
    [Fact]
    public async Task NET02_免费ARP_全部未发出_不记成功日志()
    {
        var env = FakeNet.WithVipHeld();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ArpReplies = (dest, _) => new ArpReply(1168, null);

        mgr.BroadcastGratuitousArp(5);
        await mgr.PendingAnnouncements;

        Assert.DoesNotContain(log, l => l.Contains("已广播") && l.Contains("免费 ARP"));
        Assert.Contains(log, l => l.Contains("未发出") && l.Contains("1168"));
    }

    /// <summary>线路级通告：以 VIP 为源向网关发正常 ARP 请求（请求帧必上线路），源地址必须是 VIP。</summary>
    [Fact]
    public async Task NET02_线路级通告_以VIP为源发往网关()
    {
        var env = FakeNet.WithVipHeld();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log);
        env.ArpReplies = (dest, src) => dest.ToString() == env.Primary.Gateways[0]
            ? new ArpReply(0, Mac("AA-BB-CC-00-00-77"))
            : new ArpReply(0, Mac(env.Primary.Mac));

        mgr.BroadcastGratuitousArp(5);
        await mgr.PendingAnnouncements;

        var toGateway = env.SendArpCalls.Where(c => c.Dest.ToString() == env.Primary.Gateways[0]).ToList();
        Assert.Equal(3, toGateway.Count); // 至多 WireAnnounceMaxCount 次
        Assert.All(toGateway, c => Assert.Equal(IPAddress.Parse("192.168.1.250"), c.Source));
        Assert.Contains(log, l => l.Contains("线路级 ARP 通告"));
    }

    [Fact]
    public async Task NET02_线路级通告_无网关则跳过()
    {
        var env = FakeNet.WithVipHeld();
        env.Primary.Gateways.Clear();
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());
        env.ArpReplies = (_, _) => new ArpReply(0, Mac(env.Primary.Mac));

        mgr.BroadcastGratuitousArp(2);
        await mgr.PendingAnnouncements;

        Assert.All(env.SendArpCalls, c => Assert.Equal(IPAddress.Parse("192.168.1.250"), c.Dest));
    }

    /// <summary>网卡没有网关（单网段直连的双机）：线路级通告改发对端节点地址——对端正是最需要刷新 VIP→MAC 缓存的邻居。
    /// 此前这种情况静默返回，一次线路级通告都没发出、日志里也没有任何痕迹。</summary>
    [Fact]
    public async Task CORE2_24_线路级通告_无网关改发对端节点地址_无对端地址则留痕()
    {
        var env = FakeNet.WithVipHeld();
        env.Primary.Gateways.Clear();
        var log = new List<string>();
        var mgr = env.Manager("192.168.1.250", 24, log, cluster: new VipClusterAddresses { Peer = new[] { "192.168.1.20" } });
        env.ArpReplies = (_, _) => new ArpReply(0, Mac(env.Primary.Mac));

        mgr.BroadcastGratuitousArp(2);
        await mgr.PendingAnnouncements;

        var toPeer = env.SendArpCalls.Where(c => c.Dest.ToString() == "192.168.1.20").ToList();
        Assert.Equal(2, toPeer.Count); // 至多 WireAnnounceMaxCount 次
        Assert.All(toPeer, c => Assert.Equal(IPAddress.Parse("192.168.1.250"), c.Source));
        Assert.Contains(log, l => l.Contains("没有配置网关") && l.Contains("对端节点"));

        // 连对端地址都没有：留痕后跳过，不静默
        var log2 = new List<string>();
        var mgr2 = env.Manager("192.168.1.250", 24, log2);
        mgr2.BroadcastGratuitousArp(1);
        await mgr2.PendingAnnouncements;
        Assert.Contains(log2, l => l.Contains("线路级 ARP 通告跳过"));
        Assert.All(env.SendArpCalls.Where(c => c.Dest.ToString() != "192.168.1.20"), c => Assert.Equal(IPAddress.Parse("192.168.1.250"), c.Dest));
    }

    // ========================= NET-03：VIP 不得是节点/网卡自有地址 =========================

    /// <summary>VIP 是网卡静态配置里的地址：拒绝绑定，解绑也不得下发 delete（否则节点自己的地址被删掉）。</summary>
    [Fact]
    public async Task NET03_VIP是网卡自有静态地址_拒绝绑定与解绑()
    {
        var env = new FakeNet();
        env.Primary.Persistent.Add("192.168.1.250"); // 管理员把 VIP 另配成了网卡的第二个静态地址
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        var bindErr = await mgr.BindAsync();
        var unbindErr = await mgr.UnbindAsync();

        Assert.NotNull(bindErr);
        Assert.Contains("自有", bindErr!);
        Assert.NotNull(unbindErr);
        Assert.Contains("自有", unbindErr!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("delete address"));
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
    }

    /// <summary>服务重启后：此前 HotHA 追加的 VIP 不在持久配置里 → 仍被识别为自己添加的，照常解绑。</summary>
    [Fact]
    public async Task NET03_服务重启后_仍能解绑此前追加的VIP()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250"); // 上一个进程以 store=active 追加的
        var restarted = env.Manager("192.168.1.250", 24, new List<string>());

        Assert.Null(await restarted.BindAsync());    // 已持有：不重复 add
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
        Assert.Null(await restarted.UnbindAsync());
        Assert.False(env.Primary.Has("192.168.1.250"));
    }

    [Theory]
    [InlineData("Self")]
    [InlineData("Peer")]
    public async Task NET03_VIP等于节点地址_拒绝(string which)
    {
        var env = new FakeNet();
        var cluster = new VipClusterAddresses
        {
            Self = which == "Self" ? new[] { "192.168.1.10" } : Array.Empty<string>(),
            Peer = which == "Peer" ? new[] { "192.168.1.10" } : Array.Empty<string>()
        };
        var mgr = env.Manager("192.168.1.10", 24, new List<string>(), cluster: cluster); // 本机主地址

        var bindErr = await mgr.BindAsync();
        var unbindErr = await mgr.UnbindAsync();

        Assert.NotNull(bindErr);
        Assert.Contains("节点自身的地址", bindErr!);
        Assert.NotNull(unbindErr);
        Assert.True(env.Primary.Has("192.168.1.10"), "节点自己的主地址不得被删除");
        Assert.DoesNotContain(env.Commands, c => c.Contains("delete address"));
    }

    [Theory]
    [InlineData("192.168.1.1", "网关")]
    [InlineData("192.168.1.0", "网络地址")]
    [InlineData("192.168.1.255", "广播地址")]
    public async Task NET03_VIP是网关或网络或广播地址_拒绝(string vip, string word)
    {
        var env = new FakeNet();
        var mgr = env.Manager(vip, 24, new List<string>());

        var err = await mgr.BindAsync();

        Assert.Contains(word, err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
    }

    [Theory]
    [InlineData("127.0.0.1")]      // 回环
    [InlineData("169.254.1.1")]    // 链路本地
    [InlineData("224.0.0.5")]      // 组播
    [InlineData("255.255.255.255")]// 广播
    [InlineData("240.0.0.1")]      // 保留
    public async Task NET03_非单播地址不能作VIP(string vip)
    {
        var env = new FakeNet();
        var mgr = env.Manager(vip, 24, new List<string>());
        Assert.Contains("不是可用的 IPv4 单播地址", (await mgr.BindAsync())!);
        Assert.False(mgr.IsHeld());
    }

    [Fact]
    public async Task NET18_IPv6地址作VIP_明确提示仅支持IPv4()
    {
        var env = new FakeNet();
        var mgr = env.Manager("fe80::1", 64, new List<string>());
        var err = await mgr.BindAsync();
        Assert.Contains("IPv6", err!);
        Assert.Contains("仅支持 IPv4", err!);
    }

    // ========================= NET-13 / NET-08：解绑 =========================

    /// <summary>两块网卡同持 VIP（迁移残留）：两处都下发 delete，结束后复核，并在释放的网卡上恢复重复地址检测。</summary>
    [Fact]
    public async Task NET13_多网卡同持_逐个删除并恢复DAD()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250");
        env.Secondary.Active.Add("192.168.1.250");
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        Assert.Null(await mgr.UnbindAsync());

        Assert.Contains(env.Commands, c => c == $"interface ipv4 delete address \"{env.Primary.Name}\" 192.168.1.250");
        Assert.Contains(env.Commands, c => c == $"interface ipv4 delete address \"{env.Secondary.Name}\" 192.168.1.250");
        Assert.False(mgr.IsHeld());
        Assert.Contains(env.Commands, c => c == $"interface ipv4 set interface \"{env.Primary.Name}\" dadtransmits=3 store=active");
        Assert.Contains(env.Commands, c => c == $"interface ipv4 set interface \"{env.Secondary.Name}\" dadtransmits=3 store=active");
    }

    /// <summary>解绑失败：错误文本带网卡名、退出码与 netsh 输出（原文案「未找到绑定网卡」丢掉了真实原因）。</summary>
    [Fact]
    public async Task NET13_解绑失败_错误含网卡名退出码与输出()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.FailDeleteOutput = "拒绝访问。";
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        var err = await mgr.UnbindAsync();

        Assert.Contains(env.Primary.Name, err!);
        Assert.Contains("exit=1", err!);
        Assert.Contains("拒绝访问", err!);
        Assert.True(mgr.IsHeld()); // 没清掉就如实报告仍持有
    }

    /// <summary>禁用重复地址检测只改运行中的协议栈（store=active），不进网卡的持久配置；解绑时恢复系统默认值 3。</summary>
    [Fact]
    public async Task NET08_禁用DAD只改运行态_解绑恢复默认值()
    {
        var env = new FakeNet();
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        await mgr.BindAsync();

        Assert.Equal($"interface ipv4 set interface \"{env.Primary.Name}\" dadtransmits=0 store=active",
            Assert.Single(env.Commands, c => c.Contains("dadtransmits=0")));
        Assert.False(env.Primary.PersistentDadChanged);

        await mgr.UnbindAsync();

        Assert.Equal(3, env.Primary.DadTransmits);
        Assert.DoesNotContain(env.Commands, c => c.Contains("dadtransmits=3") && !c.Contains("store=active"));
    }

    /// <summary>极老系统不认 store=active：回落到持久形态（否则 DAD 竞态回归），解绑时按同样的持久形态恢复。</summary>
    [Fact]
    public async Task NET08_store_active被拒_回落持久形态并同样恢复()
    {
        var env = new FakeNet { RejectActiveStore = true };
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        await mgr.BindAsync();
        await mgr.UnbindAsync();

        Assert.Contains(env.Commands, c => c == $"interface ipv4 set interface \"{env.Primary.Name}\" dadtransmits=0");
        Assert.Contains(env.Commands, c => c == $"interface ipv4 set interface \"{env.Primary.Name}\" dadtransmits=3");
        Assert.Equal(3, env.Primary.DadTransmits);
    }

    /// <summary>迁移到备用网卡：旧网卡仍在连接状态却解不掉 → 中止（不得两块在用网卡同持 VIP）；旧网卡已断开 → 继续。</summary>
    [Fact]
    public async Task NET13_迁移_旧网卡在用却解不掉_中止()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.FailDeleteOutput = "拒绝访问。";
        var mgr = env.Manager("192.168.1.250", 24, new List<string>(), failover: env.Secondary.Name);

        var err = await mgr.MigrateToFailoverAdapterAsync();

        Assert.Contains("中止迁移", err!);
        Assert.False(env.Secondary.Has("192.168.1.250"));
    }

    [Fact]
    public async Task NET13_迁移_旧网卡已断开_继续绑定备用网卡()
    {
        var env = new FakeNet();
        env.Primary.Active.Add("192.168.1.250");
        env.Primary.Up = false;
        env.Primary.FailDeleteOutput = "找不到对象。";
        env.ProbeReply = _ => new ArpReply(67, null);
        env.Secondary.Primary = ("192.168.1.20", 24); // 备用网卡与 VIP 同网段
        var mgr = env.Manager("192.168.1.250", 24, new List<string>(), failover: env.Secondary.Name);

        Assert.Null(await mgr.MigrateToFailoverAdapterAsync());
        Assert.True(env.Secondary.Has("192.168.1.250"));
    }

    // ========================= NET-14：网卡选择与报错 =========================

    /// <summary>DHCP 网卡且无备用网卡：报「必须静态 IP」，而不是误导性的「找不到同网段的可用网卡」。</summary>
    [Fact]
    public async Task NET14_DHCP网卡无备用_报DHCP原因()
    {
        var env = new FakeNet();
        env.Primary.Dhcp = true;
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        var err = await mgr.BindAsync();

        Assert.Contains("DHCP", err!);
        Assert.DoesNotContain("找不到", err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
    }

    /// <summary>点名的网卡与 VIP 不同网段：原样报错，不悄悄把 VIP 绑到别的网卡上。</summary>
    [Fact]
    public async Task NET14_点名的网卡不同网段_报不同网段()
    {
        var env = new FakeNet();
        var mgr = env.Manager("192.168.1.250", 24, new List<string>(), adapterHint: env.Secondary.Name); // 10.0.0.5/24

        var err = await mgr.BindAsync();

        Assert.Contains("不同网段", err!);
        Assert.Contains(env.Secondary.Name, err!);
        Assert.DoesNotContain(env.Commands, c => c.Contains("add address"));
    }

    [Fact]
    public async Task NET14_点名的网卡未连接_报未连接()
    {
        var env = new FakeNet();
        env.Primary.Up = false;
        var mgr = env.Manager("192.168.1.250", 24, new List<string>(), adapterHint: env.Primary.Name);

        Assert.Contains("未处于连接状态", await mgr.BindAsync()!);
    }

    /// <summary>自动选卡：跳过 0.0.0.0/0 的网卡与未连接的网卡；实体网卡排在虚拟适配器之前。</summary>
    [Fact]
    public async Task NET14_自动选卡_跳过前缀0与未连接网卡_实体网卡优先()
    {
        var env = new FakeNet();
        env.Extra.Add(new FakeNic { Name = "vEthernet", Index = 9, Mac = "00-11-22-33-44-09", Description = "Hyper-V Virtual Ethernet Adapter", Primary = ("192.168.1.50", 24) });
        env.NicListOrder = new[] { "vEthernet", env.Primary.Name, env.Secondary.Name };
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());
        Assert.Equal(env.Primary.Name, mgr.FindAdapterName());

        // 带 0.0.0.0/0 条目的网卡与任何 VIP 都「同网段」：不能因此被选中
        env.Extra.Add(new FakeNic { Name = "wide", Index = 10, Mac = "00-11-22-33-44-10", Primary = ("0.0.0.0", 0) });
        var offnet = env.Manager("10.9.9.9", 24, new List<string>());
        Assert.Null(offnet.FindAdapterName());
        Assert.Contains("找不到与 VIP 同网段的可用网卡", await offnet.BindAsync()!);
    }

    /// <summary>备用网卡同样要过校验：DHCP 的备用网卡不能挂 VIP。</summary>
    [Fact]
    public async Task NET14_备用网卡使用DHCP_拒绝()
    {
        var env = new FakeNet();
        env.Primary.Dhcp = true;
        env.Secondary = new FakeNic { Name = "NIC-B", Index = 5, Mac = "00-11-22-33-44-02", Primary = ("192.168.1.99", 24), Dhcp = true };
        var mgr = env.Manager("192.168.1.250", 24, new List<string>(), failover: env.Secondary.Name);

        var err = await mgr.BindAsync();

        Assert.Contains("备用网卡", err!);
        Assert.Contains("DHCP", err!);
    }

    // ========================= 命令行与输出解析 =========================

    [Fact]
    public void NET26_netsh命令行拼装_与实测形态一致()
    {
        Assert.Equal("interface ipv4 add address name=\"以太网\" address=192.168.1.250/24 skipassource=true store=active",
            VipNetsh.AddAddress("以太网", "192.168.1.250", 24, skipAsSource: true));
        Assert.Equal("interface ipv4 add address name=\"E\" address=192.168.1.250/24 store=active",
            VipNetsh.AddAddress("E\"", "192.168.1.250", 24, skipAsSource: false)); // 网卡名内的引号被剔除
        Assert.Equal("interface ipv4 delete address \"以太网\" 192.168.1.250", VipNetsh.DeleteAddress("以太网", "192.168.1.250"));
        Assert.Equal("interface ipv4 set interface \"以太网\" dadtransmits=0 store=active", VipNetsh.SetDadTransmits("以太网", 0, persistent: false));
        Assert.Equal("interface ipv4 set interface \"以太网\" dadtransmits=3", VipNetsh.SetDadTransmits("以太网", 3, persistent: true));
        Assert.Equal("interface ipv4 show addresses name=\"以太网\" store=persistent", VipNetsh.ShowPersistentAddresses("以太网"));
    }

    /// <summary>netsh 按系统代码页输出的简中文案可以正确解码——判断靠内容而不靠英文关键字。</summary>
    [Fact]
    public async Task NET21_netsh简中输出_可判定网卡自有地址()
    {
        var env = new FakeNet();
        env.PersistentOutputFormat = FakeNet.Zh; // 简中夹具（解码正确时才能匹配到地址）
        env.Primary.Persistent.Add("192.168.1.250");
        var mgr = env.Manager("192.168.1.250", 24, new List<string>());

        Assert.Contains("自有", await mgr.BindAsync()!);
        Assert.Contains(env.Commands, c => c == "interface ipv4 show addresses name=\"NIC-A\" store=persistent");
    }

    // ---------- 测试替身 ----------

    private static byte[] Mac(string hex) =>
        hex.Split('-').Select(p => (byte)Convert.ToByte(p, 16)).ToArray();

    private sealed class FakeNic
    {
        public string Name = "NIC-A";
        public int Index = 4;
        public string Mac = "00-11-22-33-44-01";
        public string Description = "Realtek PCIe GbE Family Controller";
        public bool Up = true;
        public bool Dhcp;
        public (string Ip, int Prefix) Primary = ("192.168.1.10", 24);
        public List<string> Gateways = new() { "192.168.1.1" };
        /// <summary>网卡自有的其它静态地址（在持久配置里）。</summary>
        public List<string> Persistent = new();
        /// <summary>HotHA 以 store=active 追加的地址。</summary>
        public List<string> Active = new();
        public string? FailDeleteOutput;
        public int DadTransmits = 3;
        public bool PersistentDadChanged;
        /// <summary>各地址的重复地址检测状态（未列出的按 Preferred）。真实系统上 DAD 判重复的地址内核不收不发。</summary>
        public Dictionary<string, DuplicateAddressDetectionState> Dad = new();

        public bool Has(string ip) => Primary.Ip == ip || Persistent.Contains(ip) || Active.Contains(ip);

        public NicSnapshot Snapshot()
        {
            var addresses = new[] { Primary }
                .Concat(Persistent.Select(ip => (Ip: ip, Prefix: Primary.Prefix)))
                .Concat(Active.Select(ip => (Ip: ip, Prefix: Primary.Prefix))).ToList();
            return new NicSnapshot
            {
                Name = Name, Id = "{" + Name + "}", Index = Index, Status = Up ? OperationalStatus.Up : OperationalStatus.Down,
                Type = NetworkInterfaceType.Ethernet, Description = Description, IsDhcp = Dhcp, Mac = Mac,
                Addresses = addresses,
                DadStates = addresses.Select(a => Dad.TryGetValue(a.Ip, out var s) ? s : DuplicateAddressDetectionState.Preferred).ToList(),
                Gateways = Gateways
            };
        }
    }

    private sealed class FakeNet
    {
        public FakeNic Primary = new();
        public FakeNic Secondary = new() { Name = "NIC-B", Index = 5, Mac = "00-11-22-33-44-02", Primary = ("10.0.0.5", 24), Gateways = new List<string> { "10.0.0.1" } };
        public List<FakeNic> Extra = new();
        public string[]? NicListOrder;
        public List<string> Commands = new();
        public List<(IPAddress Target, int IfIndex, IPAddress Source)> Probes = new();
        public List<(IPAddress Dest, IPAddress Source)> SendArpCalls = new();
        public Func<IPAddress, ArpReply>? ProbeReply = _ => new ArpReply(67, null);
        public Func<IPAddress, ArpReply>? PeerReply = _ => new ArpReply(67, null);
        public Func<IPAddress, IPAddress, ArpReply>? ArpReplies;
        public bool RejectActiveStore;
        /// <summary>netsh 拒绝一切 dadtransmits 设置：禁用重复地址检测彻底失败（两种形态都不被接受）。</summary>
        public bool RejectDadDisable;
        public Func<FakeNic, string> PersistentOutputFormat = En;
        /// <summary>
        /// 冲突探测等待预算覆写，经 <see cref="VipEnvironment.ConflictProbeBudgetMsOverride"/> 生效（仅测试钩子）。
        /// 默认放宽：满载机器上探测的 Task.Run 线程池排队可超产品 500ms 预算，「有应答→拒绝」用例会走成超时放行
        /// （err 为 null 的环境性假失败，六波全量回归实测）。替身应答本身是同步即回的，放宽后 WhenAny 必然先等到它。
        /// 唯独「探测超预算放行」用例须置 null 回落产品预算——它测的就是超时行为本身。
        /// </summary>
        public int? ProbeBudgetOverride = 60_000;

        public static FakeNet WithVipHeld()
        {
            var net = new FakeNet();
            net.Primary.Active.Add("192.168.1.250");
            return net;
        }

        public VipManager Manager(string vip, int prefix, List<string> log, string? adapterHint = null, string? failover = null,
            VipClusterAddresses? cluster = null) =>
            new(vip, prefix, adapterHint, log.Add, failover, cluster, new VipEnvironment
            {
                Capture = () => OrderNics().Select(n => n.Snapshot()).ToList(),
                Netsh = Run,
                ConflictProbeBudgetMsOverride = ProbeBudgetOverride,
                ResolveNeighbor = (target, index, source) => { Probes.Add((target, index, source)); return ProbeReply!(target); },
                // 对端地址的 MAC 解析与免费 ARP 都经同一个委托：未单独设置 ArpReplies 时按 PeerReply 应答
                SendArp = (dest, src) => { SendArpCalls.Add((dest, src)); return ArpReplies is not null ? ArpReplies(dest, src) : PeerReply!(dest); }
            });

        private IEnumerable<FakeNic> OrderNics()
        {
            var all = new List<FakeNic> { Primary, Secondary }.Concat(Extra);
            return NicListOrder is null ? all : NicListOrder.Select(name => all.First(n => n.Name == name));
        }

        internal static string En(FakeNic nic) =>
            "Configuration for interface \"" + nic.Name + "\"\r\n    DHCP enabled:  " + (nic.Dhcp ? "Yes" : "No") + "\r\n"
            + string.Concat(nic.Persistent.Select(ip => "    IP Address:  " + ip + "\r\n    Prefix:  24 (255.255.255.0)\r\n"))
            + "    Gateway:  " + nic.Gateways.FirstOrDefault() + "\r\n";

        internal static string Zh(FakeNic nic) =>
            "接口 \"" + nic.Name + "\" 的配置\r\n    DHCP 已启用:  " + (nic.Dhcp ? "是" : "否") + "\r\n"
            + string.Concat(nic.Persistent.Select(ip => "    IP 地址:  " + ip + "\r\n    前缀:  24 (255.255.255.0)\r\n"))
            + "    默认网关:  " + nic.Gateways.FirstOrDefault() + "\r\n";

        private static readonly Regex NameRx = new("name=\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex DeleteRx = new("delete address \"([^\"]+)\" (\\S+)$", RegexOptions.Compiled);
        private static readonly Regex SetIfRx = new("set interface \"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex AddRx = new("address=([0-9.]+)/", RegexOptions.Compiled);

        private FakeNic Find(string name) => new[] { Primary, Secondary }.Concat(Extra).First(n => n.Name == name);

        private Task<(int Exit, string Output)> Run(string args)
        {
            Commands.Add(args);
            if (args.Contains("show addresses"))
            {
                var nic = Find(NameRx.Match(args).Groups[1].Value);
                return Task.FromResult((0, PersistentOutputFormat(nic)));
            }
            if (args.Contains("set interface"))
            {
                if (RejectDadDisable) return Task.FromResult((1, "拒绝访问。"));
                var nic = Find(SetIfRx.Match(args).Groups[1].Value); // set interface 用裸引号名，不是 name= 形态
                var persistent = !args.Contains("store=active");
                if (!persistent && RejectActiveStore) return Task.FromResult((1, "无效参数")); // 极老系统不认 store=active
                nic.DadTransmits = int.Parse(Regex.Match(args, @"dadtransmits=(\d+)").Groups[1].Value);
                nic.PersistentDadChanged = persistent;
                return Task.FromResult((0, "确定。"));
            }
            if (args.Contains("add address"))
            {
                var nic = Find(NameRx.Match(args).Groups[1].Value);
                var ip = AddRx.Match(args).Groups[1].Value;
                if (nic.Has(ip)) return Task.FromResult((1, "对象已存在。"));
                nic.Active.Add(ip);
                nic.Dad[ip] = DuplicateAddressDetectionState.Preferred; // DAD 已禁用：地址直接可用
                return Task.FromResult((0, "确定。"));
            }
            if (args.Contains("delete address"))
            {
                var m = DeleteRx.Match(args);
                var nic = Find(m.Groups[1].Value);
                if (nic.FailDeleteOutput is not null) return Task.FromResult((1, nic.FailDeleteOutput));
                if (!nic.Active.Remove(m.Groups[2].Value) && !nic.Persistent.Remove(m.Groups[2].Value))
                    return Task.FromResult((1, "找不到对象。"));
                nic.Dad.Remove(m.Groups[2].Value);
                return Task.FromResult((0, "确定。"));
            }
            return Task.FromResult((0, ""));
        }
    }
}
