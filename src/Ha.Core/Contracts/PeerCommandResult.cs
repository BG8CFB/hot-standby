namespace Ha.Core.Contracts;

/// <summary>
/// 跨节点集群命令（/peer/takeover、/peer/demote、/peer/switchover、/peer/promote）应答的机器可判约定：
/// 「对端未受理指令」类应答以固定标记开头，发起侧引用同一常量识别，不靠中文文案猜测。
/// 应答走 HTTP JSON 的 error 字段，标记只能随错误文本携带。
/// </summary>
public static class PeerCommandResult
{
    /// <summary>
    /// 对端「执行器忙（或引擎停止 / 退出），指令未被受理」应答的前缀标记。忙类拒绝的含义是
    /// 「对端状态未知」而不是「对端明确拒绝」：它可能正在收尾另一个变更、甚至正在升主途中——
    /// 发起侧必须按「未得到答复」的等待语义处理（观测对端是否升主），不得据此立即收回主角色强绑 VIP。
    /// </summary>
    public const string BusySentinel = "[peer-busy] ";

    /// <summary>应答是否是忙类拒绝（未受理）。</summary>
    public static bool IsBusy(string? error) =>
        error is not null && error.StartsWith(BusySentinel, StringComparison.Ordinal);
}
