using System.Globalization;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 角色迁移：追平、接管新鲜度门控、升主（Promote）、降级重指（Demote，pg_rewind）。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    /// <summary>pg_promote 的服务端等待窗（wait_seconds 缺省 60）；命令超时取「等待窗 + 30s」。</summary>
    internal static int PromoteWaitSeconds = 60;

    /// <summary>升主/降级后等待恢复态翻转的确认窗。</summary>
    internal static TimeSpan RoleConfirmWindow = TimeSpan.FromSeconds(15);

    public Task StopAsync(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        lock (_lock)
        {
            st.MonitorCts?.Cancel(); // 不 Dispose：监视循环可能仍持有 token
            st.MonitorCts = null;
            if (st.Status.State != "Error") st.Status.State = "Paused";
        }
        return Task.CompletedTask; // 不停实例：流复制续追日志，下次启动无缝衔接
    }

    // ---- 追平 ----

    /// <summary>
    /// 接管前追平：备库回放位点到达本轮开始时的主库写位点，且已回放全部已接收 WAL。
    /// 不与「主库当前位点」比严格相等——持续有写入的库两次查询之间总有新提交，30s 预算内几乎碰不到相等，
    /// 手动倒换/自动回切会一律「未追平」取消。主库不可达（故障接管）时只看本机 received vs replay。
    /// </summary>
    public async Task<bool> CatchUpAsync(SyncJobDefinition job, TimeSpan budget, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return true; // 主库自身即数据源
        var s = Settings(job);
        var deadline = DateTime.UtcNow + budget;

        string? target = null;
        try
        {
            await using var peer = await OpenPeer(s, ct);
            target = await peer.GetCurrentWalLsnAsync(ct); // 固定目标：本轮开始时主库写到哪
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            target = null; // 对端（旧主）不可达——故障接管场景
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var view = await ReadLocalStandbyViewAsync(s, ct);
                if (!view.InRecovery) return false; // 不是备库却未追平：交给升主流程处理
                if (PgReplicationLogic.IsCaughtUp(view.ReceiveLsn, view.ReplayLsn, target))
                {
                    SetStatus(st, "CaughtUp", lag: target is null ? "已回放全部本地接收的 WAL" : "已追平");
                    return true;
                }
                SetStatus(st, "Syncing", lag: DescribeRemaining(view, target));
                if (DateTime.UtcNow >= deadline) return false;
                await Task.Delay(500, ct);
            }
        }
        catch
        {
            return false; // 追平判定异常按未追平处理，交引擎走可用性优先
        }
    }

    private static string DescribeRemaining(PgStandbyView view, string? target)
    {
        var goalDiff = Lsn.Diff(target, view.ReplayLsn);
        if (goalDiff is { } g) return g == 0 ? "已回放至目标位点，等待在途 WAL" : $"追赶中：距切换目标还差 {Lsn.Describe(g)}";
        var pending = Lsn.Diff(view.ReceiveLsn, view.ReplayLsn);
        return pending is { } p && p > 0 ? $"回放中：未回放 {Lsn.Describe(p)}" : "等待接收器接收 WAL";
    }

    // ---- 接管数据新鲜度门控 ----

    /// <summary>
    /// IReplicaLagProbe：判定规则见 PgReplicationLogic.EvaluateLagGate（备侧视角，全部本机可算）。
    /// 本方法只读；「最近一次观测到 streaming 的时刻」由监视循环维护，这里只读并在 streaming 时刷新。
    /// </summary>
    public async Task<(TimeSpan? Lag, string? BlockReason)> GetReplicaLagAsync(SyncJobDefinition job, CancellationToken ct)
    {
        var st = StateFor(job.Id);
        if (st.Role == NodeRole.Primary) return (null, null); // 主侧自身即数据源
        try
        {
            var view = await ReadLocalStandbyViewAsync(Settings(job), ct);
            return RecordStreamingObservation(st, view, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"滞后检测异常: {Trunc(Describe(ex), 160)}");
        }
    }

    /// <summary>记下「最近一次 streaming」并给出滞后门控结论（监视循环与门控共用，口径一致）。</summary>
    private (TimeSpan? Lag, string? BlockReason) RecordStreamingObservation(JobState st, PgStandbyView view, DateTime now)
    {
        DateTime? last;
        lock (_lock)
        {
            if (PgReplicationLogic.IsStreaming(view.ReceiverStatus)) st.LastStreamingSeenUtc = now;
            last = st.LastStreamingSeenUtc;
        }
        return PgReplicationLogic.EvaluateLagGate(view, last, now);
    }

    // ---- 升主 ----

    /// <summary>
    /// 备升主：pg_is_in_recovery()=false 直接成功（幂等）；PG12+ SELECT pg_promote(wait := true) 并核对返回值，
    /// 10/11 pg_ctl promote。提升之后以「恢复态已翻转」为准才算成功——pg_promote 等待超时返回 false 而不抛错，
    /// 此时库仍是只读备机。成功后撤销计划内切换可能留下的只读冻结，并保证复制槽存在（对端重指时要消费它）。
    /// </summary>
    public async Task<string?> PromoteAsync(SyncJobDefinition job)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, CancellationToken.None);
            var wasInRecovery = string.Equals(await admin.IsInRecoveryAsync(CancellationToken.None), "true", StringComparison.OrdinalIgnoreCase);
            if (wasInRecovery)
            {
                var ver = admin.Version ?? throw new InvalidOperationException(
                    "无法探测本机 PostgreSQL 版本（SELECT version()），不能确定提升方式（12+ 用 pg_promote，10/11 用 pg_ctl promote）");
                if (ver.HasSqlPromote) await PromoteViaSqlAsync(admin);
                else await PromoteViaCtlAsync(s, ver);
                if (!await WaitRoleAsync(s, expectInRecovery: false, RoleConfirmWindow, CancellationToken.None))
                    return Fail(st, "升主未确认：提升命令之后实例仍处于恢复态（pg_is_in_recovery()=true），不能以只读备库对外服务");
            }

            // 先切角色再解冻：监视循环按 st.Role 决定是否收敛只读（Standby+非恢复态就 SET on）。若解冻在前，
            // 解冻完成到角色生效之间的窗口里，备侧等待种子的收敛路径会把刚撤销的只读原样写回——升主「成功」
            // 但实例仍只读，业务写入全被拒（25006）。角色先行后，一切按角色收敛的路径都看到主，不再下写。
            lock (_lock) { st.Role = NodeRole.Primary; st.Frozen = false; }
            var thawErr = await ClearFreezeAsync(admin);
            if (thawErr is not null) EventSink.Warn($"任务 {job.Id}：{thawErr}");
            try { await admin.EnsureReplicationSlotAsync(s.Slot, CancellationToken.None); }
            catch (Exception ex) { EventSink.Warn($"任务 {job.Id}：升主后创建复制槽 {s.Slot} 失败：{Trunc(Describe(ex), 160)}（对端重指前会重试）"); }

            SetStatus(st, "CaughtUp", lag: wasInRecovery ? "已提升为主库" : "已是主库（幂等）");
            return null;
        }
        catch (Exception ex)
        {
            return Fail(st, $"升主失败: {Describe(ex)}");
        }
    }

    /// <summary>SELECT pg_promote(wait := true)：命令超时必须长于服务端等待窗；返回 false 按失败处理。</summary>
    private async Task PromoteViaSqlAsync(PgAdminClient admin)
    {
        string? result;
        try
        {
            result = await admin.ExecuteScalarAsync("SELECT pg_promote(wait := true)",
                TimeSpan.FromSeconds(PromoteWaitSeconds + 30), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 客户端先超时不等于提升失败：以恢复态为准
            if (!string.Equals(await admin.IsInRecoveryAsync(CancellationToken.None), "true", StringComparison.OrdinalIgnoreCase))
                return;
            throw;
        }
        if (!bool.TryParse(result, out var ok) || !ok)
            throw new InvalidOperationException(
                $"pg_promote(wait := true) 返回 false：{PromoteWaitSeconds}s 内未完成提升（备库仍在追赶），实例仍是只读备库");
    }

    /// <summary>PG10/11 回退 pg_ctl promote（需要 data 目录与同版本 pg_ctl）。</summary>
    private async Task PromoteViaCtlAsync(PgJobSettings s, PgVersion ver)
    {
        var ctl = FindTool("pg_ctl", s, ver) ?? throw new InvalidOperationException(MissingTool("pg_ctl", s, ver));
        var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
        if (dataDir is null)
            throw new InvalidOperationException("PG10/11 需用 pg_ctl promote 提升但未解析到 data 目录。"
                + "请运行 sc qc postgresql-x64-<版本> 查看 BINARY_PATH_NAME 中 -D 参数，或直接在任务 Settings[\"dataDir\"] 填写");
        var (code, err) = await PgTools.RunAsync(ctl, PgTools.CtlArgs("promote", dataDir), s.Password, CancellationToken.None);
        if (code != 0)
            throw new InvalidOperationException($"pg_ctl promote 失败（退出码 {code}）: {Trunc(err, 300)}");
    }

    /// <summary>等到本机恢复态变成期望值（true=备库，false=主库）。</summary>
    private async Task<bool> WaitRoleAsync(PgJobSettings s, bool expectInRecovery, TimeSpan window, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var inRecovery = await ReadLocalStandbyViewAsync(s, ct);
                if (inRecovery.InRecovery == expectInRecovery) return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 实例重启中，继续等 */ }
            await Task.Delay(1000, ct);
        }
        return false;
    }

    // ---- 降级（pg_rewind 重指新主）----

    private static readonly string[] ConfigFiles = { "postgresql.conf", "pg_hba.conf", "pg_ident.conf", "postgresql.auto.conf" };
    private const int ConfigBackupKeep = 2;

    /// <summary>降级结果：Error 非 null=给人看的原因；Rewound=true 表示 pg_rewind 已成功（其后的失败各自回撤就绪标记）。</summary>
    private readonly record struct DemoteOutcome(string? Error, bool Rewound);

    /// <summary>pg_rewind 输出里的分叉位点（12+ 走 stdout 的进度信息，10/11 在 stderr）。</summary>
    private static readonly System.Text.RegularExpressions.Regex DivergedAt = new(
        @"servers diverged at WAL location (?<lsn>[0-9A-Fa-f]+/[0-9A-Fa-f]+)(?:\s+on timeline (?<tl>\d+))?",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 原主降级：只读 → pg_rewind 回退时间线到新主 → 还原本机配置文件 → 重建 standby 配置（primary_conninfo +
    /// primary_slot_name）→ 启动 → 确认「恢复态 ∧ 接收器 streaming」。
    /// pg_rewind 前提：wal_log_hints=on 或 data checksums，且分叉点之前的 WAL 仍在本机——不满足时 rewind 失败，
    /// 回退策略=标记 InitialSyncDone=false、实例保持停止、在种子目录留「等待全量种子」标记（返回 null：本机已是待种子
    /// 的备机，不是错误）；主侧见到标记即推送种子，不再因「对端 PG 连不上」按未知一轮轮等下去。
    /// rewind 成功之前就失败（data 目录解析不出、停库超时…）：本机仍是带着接管窗口写入的旧主，一律回撤就绪标记——
    /// 引擎随后照样 StartAsync(Standby)，标记若留着这个节点会被判成可接管。以备角色启动时会重试降级（RejoinPending）。
    /// rewind 成功但之后任一步失败（配置写不进、实例起不来、没进入恢复态、没建立流复制）同样返回错误并保持
    /// InitialSyncDone=false：此时本机没有可接管的完整副本。
    /// </summary>
    public async Task<string?> DemoteAsync(SyncJobDefinition job, string newPrimaryAddress)
    {
        var st = StateFor(job.Id);
        var s = Settings(job);
        if (string.IsNullOrWhiteSpace(newPrimaryAddress))
            return Fail(st, "降级失败：未提供新主地址");
        var outcome = await DemoteCoreAsync(job, s, st, newPrimaryAddress.Trim());
        // 只要降级带着错误结束就置重试标记——含 rewind 已成功但其后步骤失败的情形：那种节点再跑一次
        // pg_rewind 即可回加入（幂等、分叉点已回退），不置标记的话只能走全量重种子（安全但代价高一个量级）
        lock (_lock) st.RejoinPending = outcome.Error is not null;
        if (outcome.Error is not null && !outcome.Rewound)
        {
            MarkInitialSyncDone(st, job.Id, false);
            st.Role = NodeRole.Standby;
        }
        return outcome.Error;
    }

    private async Task<DemoteOutcome> DemoteCoreAsync(SyncJobDefinition job, PgJobSettings s, JobState st, string newPrimary)
    {
        var rewound = false;
        try
        {
            // 版本：先问运行中的实例；实例已停（崩溃/被停）则从 data 目录的 PG_VERSION 读。
            // 顺手记下旧主的 WAL 末尾与时间线（告知运维本地写入被回退的范围），并先把实例置只读：
            // 停库超时等失败发生时，窗口内的写入不能再继续扩大分叉
            PgVersion? ver = null;
            string? oldEndLsn = null, oldTimeline = null;
            try
            {
                await using var probe = await OpenLocal(s, CancellationToken.None);
                ver = probe.Version;
                if (!string.Equals(await probe.IsInRecoveryAsync(CancellationToken.None), "true", StringComparison.OrdinalIgnoreCase))
                {
                    oldEndLsn = await probe.GetCurrentWalLsnAsync(CancellationToken.None);
                    oldTimeline = await probe.GetTimelineIdAsync(CancellationToken.None);
                    await ConvergeToStandbyReadOnlyAsync(probe, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 实例可能已停：旧主末尾位点无从得知 */ }

            var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(ver);
            if (dataDir is null)
                return new DemoteOutcome(Fail(st, "降级需要 data 目录（pg_rewind -D 目标），未能解析。请运行 sc qc postgresql-* 查看服务 binpath 的 -D 参数，或在任务 Settings[\"dataDir\"] 填写"), false);
            // 目标必须是真实 data 目录：从服务 binpath 解析出乱码路径时，对错误目录跑 pg_rewind 的后果不可控
            if (!File.Exists(Path.Combine(dataDir, "PG_VERSION")))
                return new DemoteOutcome(Fail(st, $"降级中止：{dataDir} 不是 PostgreSQL data 目录（不存在或缺少 PG_VERSION）。请在任务 Settings[\"dataDir\"] 显式填写正确的 data 目录"), false);
            ver ??= VersionFromDataDir(dataDir);
            if (ver is null)
                return new DemoteOutcome(Fail(st, "无法探测本机 PostgreSQL 版本（实例未运行且 data 目录的 PG_VERSION 不可读），无法确定 standby 配置格式"), false);
            var finalVer = ver;

            var rewind = FindTool("pg_rewind", s, ver);
            if (rewind is null) return new DemoteOutcome(Fail(st, MissingTool("pg_rewind", s, ver)), false);
            var svc = PickLocalService(ver);

            SetStatus(st, "Syncing", lag: "停止本机 PostgreSQL，准备 pg_rewind…");
            var stopErr = await StopInstanceAsync(s, finalVer, svc, dataDir);
            if (stopErr is not null) return new DemoteOutcome(Fail(st, $"降级失败（{stopErr}）"), false);

            // 配置快照必须放在 data 目录之外并留内存副本：pg_rewind 会用源库的整套配置覆盖本地，
            // 且会删除 data 目录里源库没有的文件/目录（PG16 实测）——放在 data 目录里的备份自己也会被删掉
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var safetyDir = dataDir + ".hotha-cfgbak-" + stamp;
            for (var i = 0; Directory.Exists(safetyDir); i++)
                safetyDir = dataDir + ".hotha-cfgbak-" + stamp + "-" + i;
            var snapshot = SnapshotConfigs(dataDir, safetyDir);

            var rewindSource = string.IsNullOrWhiteSpace(s.ReplicationHost) ? newPrimary : s.ReplicationTargetHost;
            var args = PgTools.RewindArgs(dataDir, rewindSource, s.ReplicationTargetPort, s.User, s.SslMode, s.SslRootCert);
            var (code, err, output) = await PgTools.RunAsyncCapture(rewind, args, s.Password, CancellationToken.None, 1800);
            PruneSiblingBackups(dataDir, ".hotha-cfgbak-", ConfigBackupKeep);
            if (code != 0)
            {
                // rewind 失败不伪造 standby：失败的数据目录没有有效基线，写 standby.signal 强行拉起只会得到
                // in_recovery=t 但 wal_receiver 空/带错的伪备库——它会骗过主侧幂等跳过，种子永不推送、守卫永久阻断。
                // 正确路径：保持实例停止 + 标记待种子 + 在种子目录留「等待全量种子」标记，主侧见到标记即推送，
                // 备侧恢复后自然起备。
                MarkInitialSyncDone(st, job.Id, false);
                st.Role = NodeRole.Standby;
                MarkAwaitingReseed(job.Id);
                var note = $"pg_rewind 失败（{Trunc(err, 200)}），本机已标记待重新种子（实例保持停止）。"
                    + "常见原因：未开启 wal_log_hints=on 或 data checksums——pg_rewind 至少需要其一；"
                    + "或分叉点之前的 WAL 已被回收（需在主库配置 wal_keep_size / wal_keep_segments 并留足余量）";
                lock (_lock) { st.Status.State = "Idle"; st.Status.Lag = note; }
                EventSink.Warn($"任务 {job.Id} {note}");
                return new DemoteOutcome(null, false);
            }
            rewound = true;
            WarnDiscardedLocalWrites(job.Id, err, output, oldEndLsn, oldTimeline);

            // rewind 把新主的 postgresql.conf/pg_hba.conf/pg_ident.conf/postgresql.auto.conf 整套拷了过来：
            // 两机内存/盘符/访问控制规则不同即起不来或写错目录——还原本机自己的，再写 standby 配置
            RestoreConfigs(dataDir, snapshot);
            await WriteStandbyConfigAsync(finalVer, dataDir, newPrimary, s, CancellationToken.None);

            var startErr = await StartInstanceAsync(s, finalVer, svc, dataDir);
            if (startErr is not null)
            {
                MarkInitialSyncDone(st, job.Id, false);
                st.Role = NodeRole.Standby;
                MarkAwaitingReseed(job.Id); // 实例停着、主侧探测不到：靠标记要种子
                return new DemoteOutcome(Fail(st, $"降级失败：pg_rewind 已完成但实例启动失败（{startErr}）。本机当前没有可用备库，修复后重新进入备角色或等待重新种子"), true);
            }

            if (!await WaitRoleAsync(s, expectInRecovery: true, RejoinHandshakeWindow, CancellationToken.None))
            {
                MarkInitialSyncDone(st, job.Id, false);
                st.Role = NodeRole.Standby;
                return new DemoteOutcome(Fail(st, $"降级失败：实例启动后 {RejoinHandshakeWindow.TotalSeconds:0}s 内未进入恢复态（pg_is_in_recovery() 不为 true），"
                    + $"请检查 {Path.Combine(dataDir, "server.log")}"), true);
            }

            // 恢复态 ≠ 就绪：接收器连不上新主（pg_hba、口令、槽被回收）时实例同样是恢复态，但缺失的 WAL 没有进来——
            // 与种子恢复路径同一口径，streaming 起来才算持有完整副本
            var streamingErr = await WaitStandbyStreamingAsync(s, CancellationToken.None);
            if (streamingErr is not null)
            {
                MarkInitialSyncDone(st, job.Id, false);
                st.Role = NodeRole.Standby;
                return new DemoteOutcome(Fail(st, $"降级失败：pg_rewind 后实例已进入恢复态但未建立流复制（{streamingErr}）。本机尚未持有可接管的完整副本，流复制建立后自动重新确认"), true);
            }

            st.Role = NodeRole.Standby;
            MarkInitialSyncDone(st, job.Id, true);
            TryDeleteFileQuiet(AwaitReseedMarkerPath(job.Id));
            SetStatus(st, "Syncing", lag: $"已指向新主 {newPrimary}，追赶中");
            return new DemoteOutcome(null, true);
        }
        catch (Exception ex)
        {
            if (rewound)
            {
                // rewind 之后的异常（standby 配置写不进等）绕过了下面各自回撤的三个失败分支：本机同样
                // 没有可用备库，就绪标记必须压回 false——否则标记残留 true 的窗口内（监视循环 2s 一拍）
                // 节点可被误判可接管，而实例可能停着或 standby 配置残缺
                MarkInitialSyncDone(st, job.Id, false);
                st.Role = NodeRole.Standby;
            }
            return new DemoteOutcome(Fail(st, $"降级失败: {Describe(ex)}"), rewound);
        }
    }

    /// <summary>pg_rewind 成功：接管窗口内落到旧主的本地写入被回退丢弃，没有任何其它地方会报出来。把分叉位点
    ///（pg_rewind 输出）与旧主停库前的 WAL 末尾一起告警，运维才知道丢了多少、从哪丢的。</summary>
    private static void WarnDiscardedLocalWrites(string jobId, string stderr, string stdout, string? oldEndLsn, string? oldTimeline)
    {
        var m = DivergedAt.Match((stderr ?? "") + "\n" + (stdout ?? ""));
        var where = m.Success
            ? $"旧主与新主在 WAL 位置 {m.Groups["lsn"].Value}（时间线 {(m.Groups["tl"].Success ? m.Groups["tl"].Value : "?")}）分叉"
            : "旧主与新主的 WAL 历史已分叉";
        var tail = oldEndLsn is null ? "" : $"；旧主停库前的 WAL 末尾 {oldEndLsn}（时间线 {oldTimeline}）";
        EventSink.Warn($"任务 {jobId} pg_rewind 已完成：{where}，其后旧主上的本地写入（接管窗口内落到本机的提交）已被回退丢弃{tail}。"
            + "如这部分数据必须保留，请在接管窗口内避免向旧主写入（计划内切换会先冻结排空）");
    }

    /// <summary>备角色不变量：实例只读。本机不是恢复态时把 default_transaction_read_only 置 on（ALTER SYSTEM + reload）：
    /// 等待种子期间实例可写，直连写入会在恢复时被无声抹掉；降级中途失败的旧主继续可写则分叉继续扩大。
    /// 升主（PromoteAsync → ClearFreezeAsync）与主角色启动撤销。恢复态的实例本就只读、已是 on 的不重写。</summary>
    private static async Task ConvergeToStandbyReadOnlyAsync(PgAdminClient admin, CancellationToken ct)
    {
        if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase)) return;
        if (IsReadOnlyOn(await admin.ShowAsync(FreezeGuc, ct))) return;
        await admin.AlterSystemSetAsync(FreezeGuc, "on", ct);
        await admin.ReloadAsync(ct);
    }

    /// <summary>读 data 目录里四份配置文件到内存，并在 safetyDir 留一份（进程在 rewind 后崩溃时可人工恢复）。读不到的文件跳过。</summary>
    private static Dictionary<string, byte[]> SnapshotConfigs(string dataDir, string? safetyDir)
    {
        var snap = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in ConfigFiles)
        {
            var p = Path.Combine(dataDir, f);
            try
            {
                if (!File.Exists(p)) continue;
                var bytes = File.ReadAllBytes(p);
                snap[f] = bytes;
                if (safetyDir is not null)
                {
                    Directory.CreateDirectory(safetyDir);
                    File.WriteAllBytes(Path.Combine(safetyDir, f), bytes);
                }
            }
            catch { /* 单个文件读不了：该文件保持 rewind 带来的版本 */ }
        }
        return snap;
    }

    /// <summary>把快照写回 data 目录。deleteMissing=true（pg_rewind 路径）时本机原本没有的配置文件（rewind 从源库
    /// 带来的）删掉；false（种子恢复路径）时保留——本机旧目录没有的文件（如全新实例缺 pg_ident.conf）仍用种子里的，
    /// postgresql.conf 一类缺失实例起不来。</summary>
    private static void RestoreConfigs(string dataDir, Dictionary<string, byte[]> snapshot, bool deleteMissing = true)
    {
        foreach (var f in ConfigFiles)
        {
            var p = Path.Combine(dataDir, f);
            try
            {
                if (snapshot.TryGetValue(f, out var bytes)) File.WriteAllBytes(p, bytes);
                else if (deleteMissing && File.Exists(p)) File.Delete(p);
            }
            catch { /* 写不回：该文件保持 rewind 带来的版本，启动失败会报出来 */ }
        }
    }

    /// <summary>只保留最近 keep 份与 data 目录同级的备份目录（名字含时间戳，字典序即时间序）。</summary>
    internal static void PruneSiblingBackups(string dataDir, string infix, int keep)
    {
        try
        {
            var parent = Path.GetDirectoryName(dataDir);
            if (string.IsNullOrEmpty(parent)) return;
            var all = Directory.GetDirectories(parent, Path.GetFileName(dataDir) + infix + "*")
                .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
            foreach (var d in all.Take(Math.Max(0, all.Count - keep)))
            {
                try { Directory.Delete(d, true); } catch { /* 删不掉的下次再清 */ }
            }
        }
        catch { /* 清理尽力而为 */ }
    }
}
