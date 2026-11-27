using Ha.Net;

namespace Ha.Agent.Engine;

/// <summary>
/// 引擎对虚拟 IP 的操作面：绑定、解绑、持有判定、活动网卡故障探测、备用网卡迁移、免费 ARP。
/// 生产实现是 <see cref="VipManager"/> 的适配；测试注入替身以断言「VIP 解绑了几次、相对数据升主的先后次序」——
/// 非提权测试环境里真实 netsh 绑定必然失败，无法从外部观测这些时序。
/// </summary>
internal interface IVipController : IDisposable
{
    string Vip { get; }

    /// <summary>VIP 是否在本机任一网卡上。</summary>
    bool IsHeld();

    /// <summary>绑定 VIP；force=true 越过地址冲突探测（人工强制接管 / 收回主角色）。返回 null=已持有。</summary>
    Task<string?> BindAsync(bool force = false);

    /// <summary>解绑 VIP（遍历全部持有网卡）。返回 null=已释放。</summary>
    Task<string?> UnbindAsync();

    /// <summary>持有 VIP 的网卡的故障描述；null=健康或 VIP 不在本机。</summary>
    string? HoldingAdapterError();

    /// <summary>活动网卡故障期间把 VIP 迁到备用网卡。返回 null=迁移成功。</summary>
    Task<string?> MigrateToFailoverAdapterAsync();

    void BroadcastGratuitousArp(int count = 5);
}

internal sealed class VipControllerAdapter : IVipController
{
    private readonly VipManager _inner;

    internal VipControllerAdapter(VipManager inner) => _inner = inner;

    public string Vip => _inner.Vip;
    public bool IsHeld() => _inner.IsHeld();
    public Task<string?> BindAsync(bool force = false) => _inner.BindAsync(force);
    public Task<string?> UnbindAsync() => _inner.UnbindAsync();
    public string? HoldingAdapterError() => _inner.HoldingAdapterError();
    public Task<string?> MigrateToFailoverAdapterAsync() => _inner.MigrateToFailoverAdapterAsync();
    public void BroadcastGratuitousArp(int count = 5) => _inner.BroadcastGratuitousArp(count);
    public void Dispose() => _inner.Dispose();
}
