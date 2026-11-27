using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 计划内切换钩子（IPlannedSwitchoverHook，引擎在「静默 → 排空」阶段于当前主机调用）。
/// 冻结 = ALTER SYSTEM SET default_transaction_read_only=on + pg_reload_conf()（sighup 生效，不重启、不断连接；
/// 事务级缺省值，已开启的事务不受影响，所以排空要等到对端回放到冻结时刻之后本机的 WAL 位置）。
/// 排空 = 轮询对端 pg_last_wal_replay_lsn() 直到 ≥ 本机冻结时刻的 pg_current_wal_lsn()。
/// 解除 = ALTER SYSTEM RESET + reload（RESET 而不是 SET off：撤销的是本模块写进 auto.conf 的那一项）。
/// 三个方法都幂等、可被取消打断（取消以 OperationCanceledException 上抛，由引擎的回滚流程接手解除冻结）。
/// 边界：default_transaction_read_only 只是缺省值，超级用户或显式 SET transaction_read_only=off 的会话仍可写——
/// 引擎随后会停受控服务，界面事件里另有「切换期间请暂停业务写入」的提示。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    internal const string FreezeGuc = "default_transaction_read_only";

    /// <summary>排空轮询间隔。</summary>
    internal static TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(250);

    public async Task<string?> FreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, ct);
            if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase))
                return null; // 备库本就只读，没有可冻结的写入

            var current = await admin.ShowAsync(FreezeGuc, ct);
            if (IsReadOnlyOn(current))
            {
                lock (_lock) st.Frozen = true;
                return null; // 幂等：已冻结
            }
            await admin.AlterSystemSetAsync(FreezeGuc, "on", ct);
            if (!await admin.ReloadAsync(ct))
                return "冻结写入失败：pg_reload_conf() 返回 false，配置未重载";
            var after = await WaitGucAsync(admin, IsReadOnlyOn, ct);
            if (!IsReadOnlyOn(after))
                return $"冻结写入失败：重载后 default_transaction_read_only 仍为 {after ?? "(空)"}（postgresql.conf 里可能有不一致的设置）";
            lock (_lock) st.Frozen = true;
            SetStatus(st, "Syncing", lag: "计划内切换：本机写入已冻结");
            EventSink.Info($"任务 [{job.Name}] 已冻结写入（default_transaction_read_only=on），等待排空到对端");
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"冻结写入失败: {Describe(ex)}";
        }
    }

    public async Task<string?> DrainToPeerAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        try
        {
            string? target;
            await using (var admin = await OpenLocal(s, ct))
            {
                if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase))
                    return null; // 备库没有本机写入需要排空
                target = await admin.GetCurrentWalLsnAsync(ct);
            }
            if (string.IsNullOrWhiteSpace(target))
                return $"任务 [{job.Name}] 未排空：读不到本机 WAL 位置";

            var deadline = DateTime.UtcNow + budget;
            string? replay = null;
            string? peerError = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var peer = await OpenPeer(s, ct);
                    replay = await peer.GetLastWalReplayLsnAsync(ct);
                    peerError = null;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { peerError = Describe(ex); }

                var diff = Lsn.Diff(target, replay);
                if (diff == 0)
                {
                    SetStatus(st, "CaughtUp", lag: $"计划内切换：对端已回放到本机冻结位点 {target}");
                    return null;
                }
                var remaining = diff is { } d ? Lsn.Describe(d) : "未知（位点无法比较）";
                if (DateTime.UtcNow >= deadline)
                {
                    var replayText = replay ?? "读不到";
                    var peerNote = peerError is null ? "" : $"；连接对端失败：{Trunc(peerError, 120)}";
                    return $"任务 [{job.Name}] 未排空：对端回放位点 {replayText}，距本机冻结位点 {target} 还差 {remaining}{peerNote}";
                }
                SetStatus(st, "Syncing", lag: $"计划内切换：排空中，对端还差 {remaining}");
                await Task.Delay(DrainPollInterval, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"任务 [{job.Name}] 排空失败: {Describe(ex)}";
        }
    }

    public async Task<string?> UnfreezeWritesAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, ct);
            var err = await ClearFreezeAsync(admin, ct);
            lock (_lock) st.Frozen = false;
            if (err is not null) return $"任务 [{job.Name}] 解除冻结未生效：{err}";
            SetStatus(st, "Syncing", lag: "写入已恢复");
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return $"任务 [{job.Name}] 解除冻结失败: {Describe(ex)}";
        }
    }

    /// <summary>撤销本模块写入的只读冻结：当前值不是 on 则不动（幂等）；RESET + reload 后仍为 on 说明配置文件里
    /// 另有设置，如实返回（由调用方决定告警还是失败）。</summary>
    private static async Task<string?> ClearFreezeAsync(PgAdminClient admin, CancellationToken ct = default)
    {
        var current = await admin.ShowAsync(FreezeGuc, ct);
        if (!IsReadOnlyOn(current)) return null;
        await admin.AlterSystemResetAsync(FreezeGuc, ct);
        await admin.ReloadAsync(ct);
        var after = await WaitGucAsync(admin, v => !IsReadOnlyOn(v), ct);
        return IsReadOnlyOn(after)
            ? $"default_transaction_read_only 仍为 {after ?? "(空)"}——postgresql.conf 里配置了该项，请手工改为 off"
            : null;
    }

    /// <summary>重载后的读回：pg_reload_conf() 只是给 postmaster 发信号，新值要等它处理完才对会话可见
    /// （真实 PG16 实测：紧接着的 SHOW 仍可能读到旧值）。等到期望值或超时，返回最后一次读到的值。</summary>
    private static async Task<string?> WaitGucAsync(PgAdminClient admin, Func<string?, bool> settled, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        string? value;
        while (true)
        {
            value = await admin.ShowAsync(FreezeGuc, ct);
            if (settled(value) || DateTime.UtcNow >= deadline) return value;
            await Task.Delay(200, ct);
        }
    }

    /// <summary>GUC 布尔取值：on/true/yes/1（大小写不敏感）为真。</summary>
    internal static bool IsReadOnlyOn(string? value) =>
        value is not null && value.Trim().ToLowerInvariant() is "on" or "true" or "yes" or "1";
}
