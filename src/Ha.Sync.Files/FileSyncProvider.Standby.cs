using Ha.Core.Contracts;

namespace Ha.Sync.Files;

/// <summary>
/// 文件镜像 Provider 的备节点（被动接收）部分：目标目录上的接收 Watcher + 周期轻量对账，给出真实状态。
/// 此前备节点启动时写一次「已追平」就再无更新：属性面板的「延迟」5 分钟后恒显示「超过告警阈值」的假告警，
/// 对端停止推送数小时也显示已追平，自动回切的「全部追平」门控形同虚设（违反任务书第八章「状态必须来自真实运行数据」）。
/// 状态规则：「已追平」只在最近一次对账无差异且对端可达时成立；对账发现落后=「接收中：落后 N 项」；
/// 对端不可达或清单不完整=「同步中断」（Error）。被动方的延迟不按启动时间累加：一致时为 0，落后/中断时为距上次一致对账的秒数。
/// </summary>
public sealed partial class FileSyncProvider
{
    /// <summary>接收高峰停歇这么久后做一次对账，确认「与主端一致」。</summary>
    private static readonly TimeSpan ReceiveQuietDelay = TimeSpan.FromSeconds(10);

    /// <summary>两次对账的最小间隔：接收事件密集时合并，不对主端逐文件发请求。</summary>
    private static readonly TimeSpan StandbyReconcileMinGap = TimeSpan.FromSeconds(30);

    private static void StartStandbyLoops(JobRuntime rt)
    {
        if (rt.Monitor is not null) return;
        rt.Cts = new CancellationTokenSource();
        InstallReceiveWatcher(rt);
        WarnSuspiciousRules(rt);
        rt.Status.Set(StateSyncing, "接收中：等待首次对账（对端为权威端）", null, initialDone: false);
        rt.Status.SetLagSecondsOverride(null);
        rt.ReconcileRequested = true; // 启动后尽快做首次对账
        var pump = StartPump(rt);
        rt.Monitor = pump.Completion;
    }

    /// <summary>
    /// 目标目录上的接收 Watcher：主节点的 PUT 由引擎的 TransferServer 直接落盘，Provider 运行时不经手，
    /// 这里只从文件系统侧记录「最近接收时刻/本次运行接收计数」，并在接收停歇后触发一次对账。
    /// 目录里若有人本地写入，文件系统事件分不出它与主端下发——是否真的来自主端，以对账结果（与主端源目录逐项一致）为准。
    /// </summary>
    private static void InstallReceiveWatcher(JobRuntime rt)
    {
        if (!rt.Cfg.UseWatcher) return;
        if (!Directory.Exists(rt.LocalRoot))
        {
            try { Directory.CreateDirectory(rt.LocalRoot); } catch { /* 拉取时会再报错 */ }
        }
        StopWatcher(rt);
        var w = new FileSystemWatcher(rt.LocalRoot)
        {
            IncludeSubdirectories = rt.Cfg.Recursive,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };
        w.Created += (_, e) => NoteLocalChange(rt, e.FullPath, deleted: false);
        w.Changed += (_, e) => { if (File.Exists(e.FullPath)) NoteLocalChange(rt, e.FullPath, deleted: false); };
        w.Deleted += (_, e) => NoteLocalChange(rt, e.FullPath, deleted: true);
        w.Renamed += (_, e) => { NoteLocalChange(rt, e.OldFullPath, deleted: true); NoteLocalChange(rt, e.FullPath, deleted: false); };
        w.Error += (_, e) => RebuildWatcherLater(rt);
        w.EnableRaisingEvents = true;
        rt.Watcher = w;
    }

    private static void NoteLocalChange(JobRuntime rt, string fullPath, bool deleted)
    {
        try
        {
            if (PathSafety.EscapesManagedRootCached(rt.LocalRoot, fullPath, rt.PathCheckCache)) return;
            var rel = Relativize(rt.LocalRoot, fullPath);
            if (string.IsNullOrEmpty(rel) || MirrorScanner.IsProtocolTempFile(rel)) return;
            if (rel.IndexOf('\\') < 0 && FileSyncSettings.IsReservedEntry(rel)) return; // 本机冲突隔离目录不是接收内容
            if (deleted && !Directory.Exists(fullPath)) rt.Fingerprints.Remove(rel); // 主端删了源文件并已传播过来：台账同步移除
            Interlocked.Increment(ref rt.ReceivedCount);
            rt.LastReceiveUtc = DateTime.UtcNow;
            rt.ReconcileRequested = true;
            var st = rt.Status.Snapshot();
            if (st.State != StateError) // 同步中断（对端不可达）的提示不被「接收中」盖掉
                rt.Status.SetState(StateSyncing, $"接收中：最近接收 {rt.LastReceiveUtc.ToLocalTime():HH:mm:ss}，本次运行已接收 {Volatile.Read(ref rt.ReceivedCount)} 个文件");
        }
        catch
        {
            // Watcher 回调绝不能抛
        }
    }

    private static async Task StandbyLoopAsync(JobRuntime rt)
    {
        var ct = rt.Cts.Token;
        var lastAttemptUtc = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                var now = DateTime.UtcNow;
                if (now < rt.NextRetryAfterUtc) continue; // 对端不可达退避中
                var due = now - lastAttemptUtc >= TimeSpan.FromSeconds(rt.Cfg.ScanIntervalSec);
                var burstSettled = rt.ReconcileRequested && now - rt.LastReceiveUtc >= ReceiveQuietDelay;
                if (!due && !(burstSettled && now - lastAttemptUtc >= StandbyReconcileMinGap)) continue;
                lastAttemptUtc = now;
                rt.ReconcileRequested = false;
                await ReconcileWithPeerAsync(rt, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                rt.Status.SetError($"对账循环异常：{ex.Message}");
                try { await Task.Delay(2000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// 距上一次「与主端一致」对账的秒数；从未一致过则从运行时启动时刻起算。不返回 null：
    /// 置 null 会让快照按「无待处理变更」算出 0——从未一致过的备机恰恰是一直落后/一直中断，
    /// 延迟显示 0 会让回切门控与延迟告警双双失真。
    /// </summary>
    private static int? SinceLastGood(JobRuntime rt) =>
        (int)(DateTime.UtcNow - (rt.LastGoodReconcileUtc == DateTime.MinValue ? rt.StartedUtc : rt.LastGoodReconcileUtc)).TotalSeconds;

    /// <summary>
    /// 轻量对账：只比对两侧清单的元数据，不拉取不删除（拉取由 CatchUp 负责、删除由主端负责）。
    /// 一致的文件登记进台账（它们必然来自主端下发）；落后项数与多余项数写进状态。
    /// </summary>
    private static async Task ReconcileWithPeerAsync(JobRuntime rt, CancellationToken ct)
    {
        var t = rt.Transfer; // 申报受管根：对端读取前的重解析点防线
        if (t is null)
        {
            rt.Status.SetError("传输通道未就绪");
            rt.Status.SetLagSecondsOverride(SinceLastGood(rt));
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, rt.Cts.Token);
        var token = linked.Token;
        await rt.Gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var probe = await ProbePeerAsync(t, rt, token);
            if (probe is not null)
            {
                StandbyBroken(rt, DescribePeerFailure(rt, probe));
                return;
            }
            // 已追平的任务做周期对账时不再把状态翻成「对账中…」：大树对账要数十秒，每 300 秒来一段 Syncing，
            // 引擎「全部追平」的门控若恰好抽样到这一段就会误判未追平。落后 / 中断时状态在对账结果出来后照常改写
            if (rt.Status.Snapshot().State != StateCaughtUp)
                rt.Status.SetState(StateSyncing, "对账中…");
            // 主端源目录里的目录联接不展开（清单条目带 IsReparsePoint）：否则对它的列举被对端的重解析点防线拒绝，
            // 对账恒「不完整」，备侧文件任务永久 Error
            var scan = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, token, rt.Cfg.Includes, rt.Cfg.Recursive,
                onWarning: w => FileEventSink.WarnThrottled("peer-reparse:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {w}", AlertInterval));
            if (scan.RootError is not null)
            {
                StandbyBroken(rt, $"同步中断：主端源目录 {rt.RemoteRoot} 无法列举（{scan.RootError.Message}）");
                return;
            }
            var (local, localComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, token,
                yield: async tk => { tk.ThrowIfCancellationRequested(); await Task.Yield(); });
            if (!localComplete || !scan.Complete)
            {
                StandbyBroken(rt, $"对账不完整（{(scan.Complete ? "本地" : "主端")}目录有未能列举的子目录），无法确认是否一致");
                return;
            }

            var localByRel = local.ToDictionary(l => l.RelativePath, StringComparer.OrdinalIgnoreCase);
            var remoteRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var behind = 0;
            var now = DateTime.UtcNow;
            foreach (var r in scan.Items)
            {
                var rel = MirrorScanner.ToRelative(rt.RemoteRoot, r.FullPath);
                if (rel.Length == 0) continue;
                remoteRels.Add(rel);
                if (r.IsDirectory)
                {
                    if (localByRel.ContainsKey(rel)) rt.Fingerprints.MarkDir(rel);
                    continue;
                }
                if (!localByRel.TryGetValue(rel, out var entry) || entry.IsDirectory || NeedsPull(entry, r, rt.Fingerprints.View))
                {
                    behind++;
                    continue;
                }
                rt.Fingerprints.MarkSynced(rel, entry.Size, entry.LastWriteTimeUtc, now, r.Size, r.LastWriteTimeUtc);
            }
            var extra = local.Count(l => !l.IsDirectory && !remoteRels.Contains(l.RelativePath));
            ClearTransportFailure(rt);
            FileEventSink.Reset("err:" + rt.Job.Id);
            var receiveNote = rt.LastReceiveUtc == DateTime.MinValue
                ? "本次运行尚未收到文件"
                : $"最近接收 {rt.LastReceiveUtc.ToLocalTime():HH:mm:ss}，本次运行已接收 {Volatile.Read(ref rt.ReceivedCount)} 个文件";
            if (behind > 0)
            {
                rt.Status.Set(StateSyncing, $"落后 {behind} 项（主端已有、本机尚未收到；{receiveNote}）", null,
                    initialDone: false, lastSyncUtc: now, depth: behind);
                // 落后时的延迟=距上一次「与主端一致」对账的秒数（与类注释口径一致）。覆盖值置 null 会让快照按
                // 「无待处理变更」算出 0——落后着的任务显示延迟 0，回切门控据此误放行
                rt.Status.SetLagSecondsOverride(SinceLastGood(rt));
            }
            else
            {
                rt.LastGoodReconcileUtc = now; // 只有「与主端一致」的对账才是 last good：落后着的对账不能把延迟归零
                var extraNote = extra > 0 ? $"；本地另有 {extra} 个文件不在主端（非本任务接收，已保留）" : "";
                rt.Status.Set(StateCaughtUp, $"与主端一致（{receiveNote}{extraNote}）", null, initialDone: true, lastSyncUtc: now, depth: 0);
                rt.Status.SetLagSecondsOverride(0);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            StandbyBroken(rt, $"对账异常：{ex.Message}");
        }
        finally
        {
            ReleaseGate(rt);
        }
    }

    /// <summary>同步中断：对端不可达/清单不完整——状态置 Error、任务级退避后自动重试，延迟=距上次一致对账的秒数。</summary>
    private static void StandbyBroken(JobRuntime rt, string reason)
    {
        NoteTransportFailure(rt, reason);
        rt.Status.SetLagSecondsOverride(SinceLastGood(rt));
    }

    /// <summary>
    /// 备拉方向的一致性判定：本地这一版是上次确认/接收过的，且对端没有明显更新 → 一致；
    /// 对端 mtime 的细微差别来自文件系统精度，不当作落后。镜像台账在这里兜住的是「对端文件系统时间戳更粗」
    /// 这一种情况，与推送方向的 NeedsPush 同源。
    /// </summary>
    private static bool NeedsPull(LocalFileInfo local, RemoteFileInfo remote,
        IReadOnlyDictionary<string, (long Size, DateTime MtimeUtc)>? ledger)
    {
        if (local.Size != remote.Size) return true;
        if (local.LastWriteTimeUtc == remote.LastWriteTimeUtc) return false;
        if (!(ledger is not null && ledger.TryGetValue(local.RelativePath, out var fp) && fp.Size == local.Size
              && fp.MtimeUtc == local.LastWriteTimeUtc))
            return true;
        return MirrorScanner.TruncateToSecond(remote.LastWriteTimeUtc) > MirrorScanner.TruncateToSecond(local.LastWriteTimeUtc);
    }
}
