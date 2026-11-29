using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.Files;

/// <summary>
/// 文件镜像 Provider 的比对与推送部分：主视角全量比对（含预删除、冲突隔离、来历不明保护、台账登记与裁剪）、
/// 备视角拉取比对、增量批处理与单个文件的推送/删除传播。入口与运行时见 FileSyncProvider.cs。
/// </summary>
public sealed partial class FileSyncProvider
{
    internal enum CompareReason { Initial, Periodic, Rescan, CatchUp, Drain, Manual }

    /// <summary>ForceRetry=无视单文件退避全部重试（初始全量/人工触发/排空中上一轮失败的条目）；FullMirror=完全镜像，来历不明的条目也清除（先隔离）。</summary>
    internal sealed class CompareOptions
    {
        public CompareReason Reason { get; }
        public bool ForceRetry { get; }
        public bool FullMirror { get; }

        public CompareOptions(CompareReason reason, bool forceRetry = false, bool fullMirror = false)
        {
            Reason = reason;
            ForceRetry = forceRetry;
            FullMirror = fullMirror;
        }
    }

    /// <summary>一轮比对的结果。Completed=false=这一轮被中止（对端不可达/本地扫描失败），没有执行完；
    /// Quiet=这一轮没有任何动作且无待处理变更（排空判定要求连续两次 Quiet）。
    /// FailedPaths=这一轮失败的条目（相对路径；无失败为空）——排空循环据此区分「第一次失败、退避后重试可能成功」
    /// 与「同一些条目重试仍失败」。</summary>
    internal sealed record CompareOutcome(bool Completed, string? Error, int Actions, int Failed, bool Quiet, bool ScanIncomplete,
        IReadOnlyList<string>? FailedPaths = null)
    {
        public static CompareOutcome Aborted(string error) => new(false, error, 0, 0, false, false);
    }

    /// <summary>一轮内的计数（并发推送线程共用）。</summary>
    private sealed class RoundCounters
    {
        public int Failures;
        public string? FirstError;
        /// <summary>本轮失败的条目（相对路径）。</summary>
        public readonly List<string> FailedRels = new();
        public int Actions;
        public int Quarantined;
        /// <summary>其中因完全镜像而被隔离的来历不明文件数（其余是分叉写入）。</summary>
        public int UnknownQuarantined;
        /// <summary>本轮被隔离的对端文件（相对路径，至多 5 个样例）：隔离事件按轮聚合，不逐文件刷事件日志。</summary>
        public readonly List<string> QuarantineSamples = new();
        private readonly HashSet<string> _unknown = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> UnknownSamples = new();
        public int Unknown { get { lock (this) return _unknown.Count; } }

        public void Fail(string relativePath, string message)
        {
            Interlocked.Increment(ref Failures);
            lock (this)
            {
                FirstError ??= message;
                FailedRels.Add(relativePath);
            }
        }

        public void Act(int n = 1) => Interlocked.Add(ref Actions, n);

        /// <summary>记一个本轮隔离的对端文件（事件在轮次结束时汇总成一条）。</summary>
        public void NoteQuarantine(QuarantineNote note)
        {
            Interlocked.Increment(ref Quarantined);
            if (note.Reason == UnknownReason) Interlocked.Increment(ref UnknownQuarantined);
            lock (this)
            {
                if (QuarantineSamples.Count < 5) QuarantineSamples.Add(note.Rel);
            }
        }

        public void NoteUnknown(string rel)
        {
            lock (this)
            {
                if (_unknown.Add(rel) && UnknownSamples.Count < 5) UnknownSamples.Add(rel);
            }
        }
    }

    /// <summary>
    /// 一轮比对的熔断器：连续 TransportFailCircuitThreshold 条传输层失败即取消本轮其余请求。
    /// 对端在比对中途掉线时不必修完每个文件的连接超时才知道——本轮立即以「对端不可达」结束。
    /// </summary>
    private sealed class RoundBreaker : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private int _consecutive;
        public Exception? Tripped;

        public RoundBreaker(CancellationToken ct) => _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        public CancellationToken Token => _cts.Token;

        public void Success() => Interlocked.Exchange(ref _consecutive, 0);

        public void Failure(Exception ex)
        {
            if (!SyncFailure.IsTransport(ex))
            {
                Success();
                return;
            }
            if (Interlocked.Increment(ref _consecutive) >= TransportFailCircuitThreshold)
            {
                Tripped ??= ex;
                _cts.Cancel();
            }
        }

        /// <summary>把熔断取消翻译成对端不可达异常（由比对入口统一处理）。</summary>
        public PeerUnreachableException ToUnreachable() =>
            new($"对端连续 {TransportFailCircuitThreshold} 条传输失败（{Tripped?.Message}）", Tripped);

        public void Dispose() => _cts.Dispose();
    }

    private enum DeleteResult { Deleted, DeletedAfterQuarantine, SkippedUnknown, SkippedNotEmpty }

    /// <summary>协议临时文件变成孤儿后至少存活这么久才清理（避开正在进行的推送/拉取）。</summary>
    private static readonly TimeSpan OrphanTempMinAge = TimeSpan.FromHours(1);

    private const string TempSuffix = ".hotha.tmp";
    private const string PullTempSuffix = ".hotha.pull.tmp";

    /// <summary>
    /// 按墙钟比新旧时的容差。「对端/本地那一版比权威版本新」才当作分叉，但两节点的墙钟有偏差、FAT 的时间戳精度是 2 秒、
    /// 用户态的高精度系统时钟还会领先内核写文件时间戳一个时钟节拍（十几毫秒）——差这么一点就隔离会在首次同步时产生成片的假冲突。
    /// </summary>
    private static readonly TimeSpan ForkTolerance = TimeSpan.FromSeconds(2);

    /// <summary>冲突隔离目录的时间戳：一轮比对内所有冲突落在同一个时间戳目录下。</summary>
    private sealed class RoundStamp
    {
        private string? _value;
        public string Get() => _value ??= DateTime.Now.ToString("yyyyMMdd_HHmmss");
    }

    // ---------- 主视角全量比对 ----------

    /// <summary>
    /// 主视角全量比对：预删除（类型互换、仅大小写不同的改名）→ 补建目录 → 补推缺失/过旧文件（含冲突隔离）→
    /// 删除对端多余项（带来历不明保护）→ 登记台账并裁剪 → 清理孤儿临时文件。
    /// 全程可取消：每个目录、每批文件检查一次。返回的 Error 非空表示本轮有个别条目失败（轮次本身已执行完）。
    /// </summary>
    private static async Task<CompareOutcome> FullComparePushAsync(JobRuntime rt, ISyncTransfer t, CompareOptions opt, CancellationToken ct)
    {
        var jobName = rt.Job.Name;
        rt.Status.SetState(StateSyncing, "全量比对中…");
        var swVerify = Stopwatch.StartNew(); // 校验日志计时（verify-*.log）

        // 磁盘提示（推送不消耗源盘空间，检查的是快照目录所在盘；每个文件落快照前另有按文件大小的余量检查）
        string? diskNote = null;
        var snapshotDir = string.IsNullOrEmpty(rt.Cfg.SnapshotDir) ? Path.GetTempPath() : rt.Cfg.SnapshotDir!;
        var snapshotFree = FileIo.TryGetFreeBytes(snapshotDir);
        if (snapshotFree is long free && free < FileSnapshot.HeadroomBytes)
        {
            diskNote = $"（警告：快照目录 {snapshotDir} 所在磁盘仅剩 {free / 1024 / 1024} MB，大文件可能无法同步；可在任务设置里把 SnapshotDir 指向有空间的磁盘）";
            FileEventSink.WarnThrottled("disk:" + rt.Job.Id, $"任务 [{jobName}]{diskNote}", AlertInterval);
        }

        List<LocalFileInfo> local;
        bool localComplete;
        var scanWarnings = new List<string>();
        var localTemps = new List<string>();
        try
        {
            (local, localComplete) = await MirrorScanner.ScanLocalAsync(rt.Cfg.SourceDir, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct,
                yield: async token => { token.ThrowIfCancellationRequested(); await Task.Yield(); },
                onWarning: w => { if (scanWarnings.Count < 20) scanWarnings.Add(w); },
                onTempFile: p => localTemps.Add(p));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var msg = $"扫描本地目录失败：{ex.Message}";
            rt.Status.SetError(msg);
            VerifyLog.Append(rt.BaseDir, rt.Job.Id, $"[Verify] 模式=主推 结果=失败 耗时={swVerify.Elapsed.TotalSeconds:0.0}s 本地扫描失败：{ex.Message}");
            return CompareOutcome.Aborted(msg);
        }
        // 对端清单：带 IsReparsePoint 的目录（对端的目录联接）不展开，与本地扫描跳过重解析点对称；
        // 扫描告警（两侧的重解析点）在对端扫描之后统一上报
        var scan = await MirrorScanner.ScanPeerDetailedAsync(t, rt.Cfg.DestDir, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive,
            onWarning: w => { if (scanWarnings.Count < 20) scanWarnings.Add(w); });
        ReportScanWarnings(jobName, scanWarnings);
        if (scan.RootError is not null)
            throw new PeerUnreachableException($"对端目录 {rt.Cfg.DestDir} 无法列举：{scan.RootError.Message}", scan.RootError);
        var remote = scan.Items;
        var remoteComplete = scan.Complete;

        // 保守铁律：任一侧扫描不完整时禁用镜像删除——「本地/对端没有」可能是枚举失败而非真删除，
        // 基于残缺清单删除会把对端整棵子树误删（审计缺陷 C12）。推送方向不受影响（缺失重推幂等无害）。
        // 告警写进最终状态文案（持久可见），不能只在比对中间态闪现一次
        var mirrorDeletes = rt.Cfg.MirrorDeletes && localComplete && remoteComplete;
        var deletePausedNote = rt.Cfg.MirrorDeletes && !mirrorDeletes
            ? $"（告警：{(localComplete ? "对端" : "本地")}扫描不完整，已暂停删除传播）"
            : null;

        using var breaker = new RoundBreaker(ct);
        ct = breaker.Token;
        var c = new RoundCounters();
        var stamp = new RoundStamp();
        // 本轮的「无基线从严」判定（R3F-04）：台账在本轮开始前已有记录（或上个会话留下过台账文件）时，
        // 无基线且版本不同的对端文件一律先隔离。必须取轮次开始的快照——推送成功会往台账里记，
        // 逐文件读「台账非空」会让同一轮里第一个文件推完后，后面文件的无基线旧副本被误判成分叉
        //（首同步 + 目标端预置旧副本是常态：全新配对、换绑目录后的重灌）。
        var strictNoBaseline = rt.Fingerprints.Count > 0 || !rt.Fingerprints.IsFresh;
        try
        {
            var remoteByRel = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in remote)
            {
                var rel = MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath);
                if (rel.Length > 0) remoteByRel[rel] = r;
            }

            // ---- 预删除：必须先于建目录/推送完成的删除 ----
            var preDelete = new List<string>();
            // 类型互换：对端同名条目是另一类型，不先删掉则建目录落在同名文件上、推送撞上同名目录，每次都失败
            var typeChanges = MirrorScanner.ComputeDiff(local, remote, rt.Cfg.DestDir, mirrorDeletes, rt.Fingerprints.View).TypeChangeRelPaths ?? new List<string>();
            foreach (var rel in typeChanges)
            {
                if (!remoteByRel.TryGetValue(rel, out var rr)) continue;
                if (rr.IsDirectory)
                    preDelete.AddRange(remoteByRel.Keys.Where(k => k.StartsWith(rel + "\\", StringComparison.OrdinalIgnoreCase)));
                preDelete.Add(rel);
            }
            // 仅大小写不同的改名：Windows 把 A.txt 与 a.txt 当同一个文件，直接推送不会改名，必须先删对端旧名再以新名落盘
            foreach (var l in local)
            {
                if (!remoteByRel.TryGetValue(l.RelativePath, out var rr)) continue;
                var remoteRel = MirrorScanner.ToRelative(rt.Cfg.DestDir, rr.FullPath);
                if (string.Equals(remoteRel, l.RelativePath, StringComparison.Ordinal)) continue;
                if (l.IsDirectory)
                    preDelete.AddRange(remoteByRel.Keys.Where(k => k.StartsWith(remoteRel + "\\", StringComparison.OrdinalIgnoreCase)));
                preDelete.Add(remoteRel);
            }

            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 隔离事件按轮聚合（见 SettlePushOutcome）：比对一轮可能隔离成百上千个文件，逐文件刷事件日志会淹没告警链
            Action<QuarantineNote>? onQuarantine = c.NoteQuarantine;
            Action<string> onUnknown = c.NoteUnknown;
            foreach (var rel in preDelete.Distinct().OrderByDescending(x => x.Length))
            {
                ct.ThrowIfCancellationRequested();
                if (!remoteByRel.TryGetValue(rel, out var rr)) continue;
                attempted.Add(rel);
                try
                {
                    var res = rr.IsDirectory
                        ? await DeleteRemoteDirProtectedAsync(rt, t, rr.FullPath, rel, stamp, onQuarantine, onUnknown, ct)
                        : await DeleteRemoteFileProtectedAsync(rt, t, rel, rr, stamp, opt.FullMirror, onQuarantine, ct);
                    if (res == DeleteResult.SkippedUnknown) c.NoteUnknown(rel);
                    if (res == DeleteResult.Deleted || res == DeleteResult.DeletedAfterQuarantine) removed.Add(rel);
                    breaker.Success();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    breaker.Failure(ex);
                    c.Fail(rel, $"预删除对端 {rel}: {ex.Message}");
                }
            }

            // ---- 差集 ----
            var remoteEffective = remote.Where(r => !removed.Contains(MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath))).ToList();
            var diff = MirrorScanner.ComputeDiff(local, remoteEffective, rt.Cfg.DestDir, mirrorDeletes, rt.Fingerprints.View);
            var effectiveByRel = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in remoteEffective)
            {
                var rel = MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath);
                if (rel.Length > 0) effectiveByRel[rel] = r;
            }

            var shaMismatched = 0; // SHA 复验不一致数（校验日志统计：位腐烂/绕通道改动检出）
            // 内容校验（VerifyChecksum=true）：Size+mtime 一致的文件再比 SHA256（防位腐烂/绕过通道的改动）。
            // 两侧都分块流式（本地 ComputeFileSha256 / 对端 /hash 端点），大文件不进内存。
            // 逐文件远端调用有代价，因此做成开关（默认关），只在追求强一致的任务上开启
            if (rt.Cfg.VerifyChecksum && t is IEnhancedSyncTransfer enhanced)
            {
                // ToHashSet 为 net472+ API（net462 轨缺失），HashSet 构造等价替换
                var pushRels = new HashSet<string>(diff.PushFiles.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
                var shaCacheHits = 0; // 校验缓存命中数（校验日志统计）
                foreach (var l in local)
                {
                    ct.ThrowIfCancellationRequested();
                    if (l.IsDirectory || pushRels.Contains(l.RelativePath)) continue; // 已判定要推的不必复核
                    if (!effectiveByRel.TryGetValue(l.RelativePath, out var rf) || rf.IsDirectory) continue; // 远端缺失 → 本来就要推
                    // 校验缓存（syncthing 扫描缓存对标）：本地 (Size,mtime) 与上轮校验通过时
                    // 一致 → 上轮双侧 SHA256 相等的结论对本版本仍有效，跳过双侧全量哈希。
                    // 语义取舍：缓存模式下「元数据不变的内容位腐烂」不可检出（需要强校验时删除
                    // 配置目录 filesync/{job}.fp.json 里的 Sha256 字段或触发完全镜像即走全量）
                    if (rt.Fingerprints.VerifiedCacheHit(l.RelativePath, l.Size, l.LastWriteTimeUtc))
                    {
                        shaCacheHits++;
                        continue;
                    }
                    try
                    {
                        var peerSha = await enhanced.GetPeerSha256Async(rf.FullPath, ct);
                        if (peerSha is null) { diff.PushFiles.Add(l); continue; } // 校验中文件消失 → 重推由推送路径处理
                        var localSha = MirrorScanner.ComputeFileSha256(Path.Combine(rt.Cfg.SourceDir, l.RelativePath));
                        if (!string.Equals(localSha, peerSha, StringComparison.OrdinalIgnoreCase))
                        {
                            diff.PushFiles.Add(l); // 元数据一致但内容不同 → 重推（推送自身还带落盘校验双保险）
                            shaMismatched++;
                        }
                        else
                        {
                            rt.Fingerprints.SetVerified(l.RelativePath, l.Size, l.LastWriteTimeUtc, localSha, rf.Size, rf.LastWriteTimeUtc); // 记入缓存
                        }
                        breaker.Success();
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { breaker.Failure(ex); c.Fail(l.RelativePath, $"校验 {l.RelativePath}: {ex.Message}"); }
                }
                VerifyLog.Append(rt.BaseDir, rt.Job.Id, $"[Verify] 校验缓存命中={shaCacheHits}（命中项跳过双侧 SHA256）");
            }

            // ---- 建目录 ----
            foreach (var relDir in diff.Mkdirs)
            {
                ct.ThrowIfCancellationRequested();
                try { await t.MkdirOnPeerAsync(rt.Cfg.ToRemotePath(relDir), ct); breaker.Success(); c.Act(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { breaker.Failure(ex); c.Fail(relDir, $"建目录 {relDir}: {ex.Message}"); }
            }

            // ---- 对端目标盘余量预检（通道支持空间查询时）----
            // 写满备机目标盘会撕裂镜像一致性（一半文件落盘、一半失败），而 PUT 落盘前只有「写不进去」这一种报错。
            // 待推总量超过对端可用空间（留出系统余量）时整轮不推，如实报出来；目录创建与删除传播照常
            var peerDiskShort = await PeerDiskShortageAsync(rt, t, diff.PushFiles, ct);
            if (peerDiskShort is not null)
            {
                foreach (var f in diff.PushFiles) c.Fail(f.RelativePath, peerDiskShort);
            }

            // ---- 推送（并发 4 路）----
            // 实现要点：发起侧不 Task.Run——直接在泵上下文逐个发起（首个 await 挂起后控制权回循环发下一个），
            // 网络等待真并行；延续经 PumpContext 回泵线程串行执行，本地读盘/哈希的最低优先级约束全程保持。
            var pushed = 0;
            using (var throttle = new SemaphoreSlim(PushConcurrency, PushConcurrency))
            {
                async Task PushTracked(LocalFileInfo f)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!opt.ForceRetry && !rt.ItemBackoff.IsDue(f.RelativePath, DateTime.UtcNow))
                        {
                            // 单文件退避中：登记到待重试表，到期后由监控循环按增量重试（不等下一个比对周期）
                            rt.Deferred.TryAdd(f.RelativePath, new DeferredItem(new PendingChange(f.RelativePath, ChangeKind.Upsert), f.Size, f.LastWriteTimeUtc));
                            return;
                        }
                        effectiveByRel.TryGetValue(f.RelativePath, out var existing);
                        await PushOneAsync(rt, t, f, existing, stamp, ct, strictNoBaseline, c.NoteQuarantine);
                        rt.ItemBackoff.Clear(f.RelativePath);
                        rt.Deferred.TryRemove(f.RelativePath, out _);
                        Interlocked.Increment(ref pushed);
                        c.Act();
                        breaker.Success();
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // 单文件失败：只让这一个路径退避重试，同批其他文件不受影响
                        breaker.Failure(ex);
                        rt.ItemBackoff.RecordFailure(f.RelativePath, DateTime.UtcNow);
                        rt.ItemBackoff.LastError = $"{f.RelativePath}: {ex.Message}";
                        rt.Deferred[f.RelativePath] = new DeferredItem(new PendingChange(f.RelativePath, ChangeKind.Upsert), f.Size, f.LastWriteTimeUtc);
                        var msg = $"推送 {f.RelativePath}: {ex.Message}";
                        c.Fail(f.RelativePath, msg);
                    }
                    finally { throttle.Release(); }
                }
                var tasks = new List<Task>(diff.PushFiles.Count);
                if (peerDiskShort is null)
                {
                    foreach (var f in diff.PushFiles)
                    {
                        await throttle.WaitAsync(ct);
                        tasks.Add(PushTracked(f));
                    }
                    await Task.WhenAll(tasks.ToArray());
                }
            }

            // ---- 删除对端多余项（镜像删除）----
            // 只删本任务同步过的路径：来历不明的条目跳过并告警。目录在子项删净后才删，且必须是本任务建出来的。
            var deleted = 0;
            foreach (var rel in diff.DeleteRelPaths.Where(x => !removed.Contains(x) && !attempted.Contains(x)).OrderByDescending(x => x.Length))
            {
                ct.ThrowIfCancellationRequested();
                if (!remoteByRel.TryGetValue(rel, out var rr)) continue;
                try
                {
                    var res = rr.IsDirectory
                        ? await DeleteRemoteDirProtectedAsync(rt, t, rr.FullPath, rel, stamp, onQuarantine, onUnknown, ct)
                        : await DeleteRemoteFileProtectedAsync(rt, t, rel, rr, stamp, opt.FullMirror, onQuarantine, ct);
                    if (res == DeleteResult.SkippedUnknown) c.NoteUnknown(rel);
                    else if (res != DeleteResult.SkippedNotEmpty) { deleted++; removed.Add(rel); c.Act(); } // 被跳过的条目不算动作，否则排空永远到不了「静止」
                    breaker.Success();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { breaker.Failure(ex); c.Fail(rel, $"删除对端 {rel}: {ex.Message}"); }
            }

            // ---- 清理对端孤儿临时文件（源文件已不存在，续传半成品永久占盘）----
            var localFileSet = new HashSet<string>(local.Where(l => !l.IsDirectory).Select(l => l.RelativePath), StringComparer.OrdinalIgnoreCase);
            var cleanedTemps = 0;
            foreach (var tmp in scan.TempEntries)
            {
                var ownerRel = TempOwnerRel(rt, tmp.FullPath);
                if (ownerRel.Length == 0 || localFileSet.Contains(ownerRel) || remoteByRel.ContainsKey(ownerRel)) continue;
                if (DateTime.UtcNow - tmp.LastWriteTimeUtc < OrphanTempMinAge) continue;
                try { await t.DeleteOnPeerAsync(tmp.FullPath, ct); cleanedTemps++; }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* 尽力清理：下轮再试 */ }
            }
            var remoteEffectiveFileSet = new HashSet<string>(remoteEffective.Where(r => !r.IsDirectory)
                .Select(r => MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath)), StringComparer.OrdinalIgnoreCase);
            cleanedTemps += CleanLocalOrphanTemps(rt, localTemps, localFileSet, remoteEffectiveFileSet);

            // ---- 台账登记与裁剪 ----
            var pendingPush = new HashSet<string>(diff.PushFiles.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;
            foreach (var l in local)
            {
                if (l.IsDirectory)
                {
                    rt.Fingerprints.MarkDir(l.RelativePath);
                    continue;
                }
                if (pendingPush.Contains(l.RelativePath)) continue; // 推送成功的那条路自己登记；失败的留在退避里
                if (!effectiveByRel.TryGetValue(l.RelativePath, out var rf) || rf.IsDirectory) continue;
                // 走到这里=两侧此刻一致：登记为已同步（对端版本基线取对端此刻的值）
                rt.Fingerprints.MarkSynced(l.RelativePath, l.Size, l.LastWriteTimeUtc, now, rf.Size, rf.LastWriteTimeUtc);
                rt.ItemBackoff.Clear(l.RelativePath);
                rt.Deferred.TryRemove(l.RelativePath, out _);
            }
            var localDirSet = new HashSet<string>(local.Where(l => l.IsDirectory).Select(l => l.RelativePath), StringComparer.OrdinalIgnoreCase);
            var remoteEffectiveDirSet = new HashSet<string>(remoteEffective.Where(r => r.IsDirectory)
                .Select(r => MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath)), StringComparer.OrdinalIgnoreCase);
            var remoteAllFileSet = new HashSet<string>(remote.Where(r => !r.IsDirectory)
                .Select(r => MirrorScanner.ToRelative(rt.Cfg.DestDir, r.FullPath)), StringComparer.OrdinalIgnoreCase);
            if (localComplete && remoteComplete)
                rt.Fingerprints.Prune(localFileSet, remoteAllFileSet, localDirSet, remoteEffectiveDirSet);

            swVerify.Stop();
            return SettlePushOutcome(rt, new PushSummary(swVerify, local, remote, diff, pushed, shaMismatched, deleted, cleanedTemps, c),
                deletePausedNote, diskNote, opt);
        }
        catch (OperationCanceledException) when (breaker.Tripped is not null)
        {
            throw breaker.ToUnreachable();
        }
    }

    private sealed class PushSummary
    {
        public PushSummary(Stopwatch sw, List<LocalFileInfo> local, List<RemoteFileInfo> remote, MirrorDiff diff,
            int pushed, int shaMismatched, int deleted, int cleanedTemps, RoundCounters c)
        { Sw = sw; Local = local; Remote = remote; Diff = diff; Pushed = pushed; ShaMismatched = shaMismatched; Deleted = deleted; CleanedTemps = cleanedTemps; C = c; }
        public Stopwatch Sw { get; }
        public List<LocalFileInfo> Local { get; }
        public List<RemoteFileInfo> Remote { get; }
        public MirrorDiff Diff { get; }
        public int Pushed { get; }
        public int ShaMismatched { get; }
        public int Deleted { get; }
        public int CleanedTemps { get; }
        public RoundCounters C { get; }
    }

    /// <summary>落校验日志并按本轮结果收敛状态：有条目失败或仍有文件在单文件退避中=Error，否则 CaughtUp。</summary>
    private static CompareOutcome SettlePushOutcome(JobRuntime rt, PushSummary s, string? deletePausedNote, string? diskNote, CompareOptions opt)
    {
        var c = s.C;
        var localFileCount = s.Local.Count(l => !l.IsDirectory);
        var localDirCount = s.Local.Count - localFileCount;
        var remoteFileCount = s.Remote.Count(r => !r.IsDirectory);
        // 校验日志：起止耗时+两侧规模+差异处置，逐轮落 verify-{job}.log
        var verifyLine = $"[Verify] 模式=主推 结果={(c.Failures > 0 ? "失败" : "成功")} 耗时={s.Sw.Elapsed.TotalSeconds:0.0}s"
            + $" 本地={localFileCount}文件/{localDirCount}目录 对端={remoteFileCount}文件"
            + $" 建目录={s.Diff.Mkdirs.Count} 推送={s.Pushed}/{s.Diff.PushFiles.Count} SHA复验不一致={s.ShaMismatched}"
            + $" 删除对端={s.Deleted} 冲突隔离={c.Quarantined} 来历不明未删={c.Unknown} 清理临时文件={s.CleanedTemps}"
            + $" 失败={c.Failures}{(deletePausedNote is null ? "" : " " + deletePausedNote.Trim())}";
        VerifyLog.Append(rt.BaseDir, rt.Job.Id, c.Failures > 0 ? $"{verifyLine} 首错={c.FirstError}" : verifyLine);

        // 删除传播被暂停只写在状态里不够：状态不是告警链的输入。经事件出口限频上报，恢复后清除限频记忆
        if (deletePausedNote is not null)
            FileEventSink.WarnThrottled("delete-paused:" + rt.Job.Id, $"任务 [{rt.Job.Name}]{deletePausedNote}", AlertInterval);
        else
            FileEventSink.Reset("delete-paused:" + rt.Job.Id);

        // 隔离事件按轮汇总成一条（带样例）：成百上千个分叉文件逐个发事件会淹没事件日志与告警链
        if (c.Quarantined > 0)
            FileEventSink.Warn($"任务 [{rt.Job.Name}] 本轮比对隔离了 {c.Quarantined} 个对端文件"
                               + $"（其中 {c.UnknownQuarantined} 个是完全镜像清除的来历不明文件，其余是在上次同步之后被改过的分叉写入；"
                               + $"已移入目标目录的 {FileSyncSettings.ConflictDirName} 下，原位置随后覆盖或删除；样例：{string.Join("、", c.QuarantineSamples)}）");
        var unknownNote = UnknownNote(rt, c);
        var quiet = c.Actions == 0 && c.Failures == 0 && rt.Accumulator.PendingCount == 0 && rt.DeferredCount == 0 && rt.ItemBackoff.Count == 0;

        if (c.Failures > 0)
        {
            var msg = $"{c.Failures} 项同步失败（{c.FirstError}）";
            rt.Status.SetError(msg);
            return new CompareOutcome(true, msg, c.Actions, c.Failures, false, false, c.FailedRels);
        }
        if (rt.ItemBackoff.Count > 0)
        {
            rt.Status.SetError(BackoffNote(rt));
            return new CompareOutcome(true, null, c.Actions, 0, false, false);
        }
        // 完全镜像把来历不明文件移进了隔离目录：结果（哪些文件、移到哪）写进状态，运维看得到、找得回
        var fullMirrorNote = opt.FullMirror && c.Quarantined > 0
            ? $"（完全镜像：{c.Quarantined} 个对端文件已移入 {FileSyncSettings.ConflictDirName}\\<时间>\\ 下再清除，样例：{string.Join("、", c.QuarantineSamples)}）"
            : null;
        var lag = $"待同步 {rt.Accumulator.PendingCount} 个文件{deletePausedNote}{fullMirrorNote}{unknownNote}{diskNote}";
        rt.Status.Set(StateCaughtUp, lag, null, initialDone: true, lastSyncUtc: DateTime.UtcNow,
            depth: rt.Accumulator.PendingCount + rt.DeferredCount);
        return new CompareOutcome(true, null, c.Actions, 0, quiet, false);
    }

    /// <summary>来历不明条目的状态提示：数量与样例，以及清除办法。数量没变化时不重复发事件。</summary>
    private static string? UnknownNote(JobRuntime rt, RoundCounters c)
    {
        if (c.Unknown == 0)
        {
            if (rt.UnknownReported != 0)
            {
                rt.UnknownReported = 0;
                FileEventSink.Reset("unknown:" + rt.Job.Id);
            }
            return null;
        }
        var samples = string.Join("、", c.UnknownSamples);
        // 不把「清除」说成推荐动作：回切场景下来历不明的文件正是原主故障前没来得及推出去的新文件，清了就是丢数据
        var text = $"（告警：对端有 {c.Unknown} 个来历不明的条目未删除——目标端有、源端没有、且不是本任务同步来的，为防误删已保留；样例：{samples}；"
                   + $"它们可能是原主故障前没来得及同步出去的新文件，请先人工核对；确认无用后再执行「完全镜像」——完全镜像会先把它们移入 {FileSyncSettings.ConflictDirName} 再清除）";
        if (rt.UnknownReported != c.Unknown)
        {
            rt.UnknownReported = c.Unknown;
            FileEventSink.WarnThrottled("unknown:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {text}", AlertInterval);
        }
        return text;
    }

    private static string BackoffNote(JobRuntime rt)
    {
        var next = rt.ItemBackoff.NextDueUtc;
        var when = next is DateTime d ? d.ToLocalTime().ToString("HH:mm:ss") : "—";
        return $"{rt.ItemBackoff.Count} 个文件同步失败，已排入单文件退避重试，其余文件照常同步（最近失败：{rt.ItemBackoff.LastError}；下次重试约 {when}）";
    }

    private static void ReportScanWarnings(string jobName, List<string> warnings)
    {
        if (warnings.Count == 0) return;
        FileEventSink.Warn($"任务 [{jobName}] 扫描跳过了 {warnings.Count} 个条目：{string.Join("；", warnings)}");
    }

    /// <summary>对端重解析点的上报（备拉比对、备侧对账——没有「扫描告警列表」可汇总的路径）：经事件出口限频。</summary>
    private static Action<string> PeerReparseWarning(JobRuntime rt) =>
        w => FileEventSink.WarnThrottled("peer-reparse:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {w}", AlertInterval);

    /// <summary>
    /// 对端目标盘余量预检（通道支持空间查询时，见 GET /disk）：待推总量超过对端可用空间（留出系统余量）即返回说明，
    /// 否则 null 并清除该项告警的限频记忆。查询失败 / 不支持 / 取不到（UNC）时返回 null：不做预检，交给 PUT 落盘报错。
    /// </summary>
    private static async Task<string?> PeerDiskShortageAsync(JobRuntime rt, ISyncTransfer t, List<LocalFileInfo> pushFiles, CancellationToken ct)
    {
        if (pushFiles.Count == 0 || t is not IPeerDiskSpaceTransfer disk) return null;
        var pending = pushFiles.Sum(f => f.Size);
        PeerDiskSpace? space;
        try { space = await disk.GetPeerDiskSpaceAsync(rt.Cfg.DestDir, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
        var needed = pending > long.MaxValue - FileSnapshot.HeadroomBytes ? long.MaxValue : pending + FileSnapshot.HeadroomBytes;
        if (space is null || space.AvailableBytes >= needed)
        {
            FileEventSink.Reset("peer-disk:" + rt.Job.Id);
            return null;
        }
        var msg = $"对端目标盘空间不足：剩余 {space.AvailableBytes / 1024 / 1024} MB，本轮待推 {pending / 1024 / 1024} MB，"
                  + "已跳过本轮推送（目录与删除传播照常；清理对端空间后下一轮自动重试）";
        FileEventSink.WarnThrottled("peer-disk:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {msg}", AlertInterval);
        return msg;
    }

    private static string TempOwnerRel(JobRuntime rt, string tempFullPath)
    {
        var owner = tempFullPath.EndsWith(PullTempSuffix, StringComparison.OrdinalIgnoreCase)
            ? tempFullPath.Substring(0, tempFullPath.Length - PullTempSuffix.Length)
            : tempFullPath.Substring(0, tempFullPath.Length - TempSuffix.Length);
        return MirrorScanner.ToRelative(rt.Cfg.DestDir, owner);
    }

    /// <summary>清理本地的孤儿协议临时文件（备拉中断的残留）：所属目标文件两侧都不存在、且已超过最小存活期。</summary>
    private static int CleanLocalOrphanTemps(JobRuntime rt, List<string> localTemps, ISet<string> localFiles, ISet<string> remoteFiles)
    {
        var cleaned = 0;
        foreach (var temp in localTemps)
        {
            try
            {
                var ownerRel = MirrorScanner.ToRelative(rt.LocalRoot, temp.EndsWith(PullTempSuffix, StringComparison.OrdinalIgnoreCase)
                    ? temp.Substring(0, temp.Length - PullTempSuffix.Length)
                    : temp.Substring(0, temp.Length - TempSuffix.Length));
                if (ownerRel.Length == 0 || localFiles.Contains(ownerRel) || remoteFiles.Contains(ownerRel)) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temp) < OrphanTempMinAge) continue;
                File.Delete(temp);
                cleaned++;
            }
            catch (Exception)
            {
                // 仍被占用/刚被删：下轮再清
            }
        }
        return cleaned;
    }

    // ---------- 删除保护与冲突隔离 ----------

    /// <summary>一次对端文件隔离的记录（事件文案的材料）：相对路径、原因、隔离副本路径、隔离后的处置。</summary>
    internal readonly record struct QuarantineNote(string Rel, string Reason, string CopyPath, string Then);

    private const string ForkReason = "在上次同步之后被修改过（原主任期内未同步出去的写入）";
    private const string UnknownReason = "来历不明（目标端有、源端没有、台账无记录——可能是原主故障前没来得及推出去的新文件）";

    private static string Describe(JobRuntime rt, QuarantineNote n) =>
        $"任务 [{rt.Job.Name}] 对端文件「{n.Rel}」{n.Reason}，已隔离到 {n.CopyPath}，{n.Then}";

    /// <summary>
    /// 删除对端文件（带保护）：台账里有它且版本没变=本任务同步来的、没被动过 → 删；
    /// 版本变了=对端这份在上次同步之后被改过（原主任期内没同步出去的写入）→ 先隔离再删；
    /// 台账里没有=来历不明 → 不删；完全镜像且父目录可信时清除，但同样先移进对端的冲突隔离目录——
    /// 回切场景下「来历不明」正是原主没来得及推出去的新文件，直接删就是丢数据。
    /// onQuarantine 非空时隔离记录交给它（比对轮次按轮汇总事件）；为 null 时逐文件发事件（增量路径，一次只隔离一两个）。
    /// </summary>
    private static async Task<DeleteResult> DeleteRemoteFileProtectedAsync(JobRuntime rt, ISyncTransfer t, string rel,
        RemoteFileInfo rf, RoundStamp stamp, bool fullMirror, Action<QuarantineNote>? onQuarantine, CancellationToken ct)
    {
        var baseline = rt.Fingerprints.GetPeerBaseline(rel);
        var quarantined = false;
        if (baseline is { } b)
        {
            if (rf.Size != b.Size || rf.LastWriteTimeUtc != b.MtimeUtc)
            {
                await QuarantinePeerFileAsync(rt, t, rel, rf, stamp, ForkReason, "随后删除", onQuarantine, ct);
                quarantined = true;
            }
        }
        else
        {
            if (!fullMirror || !ParentTrusted(rt, rel)) return DeleteResult.SkippedUnknown;
            await QuarantinePeerFileAsync(rt, t, rel, rf, stamp, UnknownReason, "随后删除", onQuarantine, ct);
            quarantined = true;
        }
        await t.DeleteOnPeerAsync(rf.FullPath, ct);
        rt.Fingerprints.Remove(rel);
        return quarantined ? DeleteResult.DeletedAfterQuarantine : DeleteResult.Deleted;
    }

    /// <summary>路径的每一级祖先目录都是本任务同步来的（或就是根）：来历不明的目录下面不动——它可能是个目录联接。</summary>
    private static bool ParentTrusted(JobRuntime rt, string rel)
    {
        var idx = rel.IndexOf('\\');
        while (idx >= 0)
        {
            if (!rt.Fingerprints.IsSyncedDir(rel.Substring(0, idx))) return false;
            idx = rel.IndexOf('\\', idx + 1);
        }
        return true;
    }

    /// <summary>
    /// 删除对端目录（带保护）：先实时列一层子项，逐个按文件保护规则删除、子目录递归；
    /// 还有删不掉的子项（来历不明/被跳过）就不动这个目录——不能用递归删除把它们一并带走，
    /// 对端的目录联接在客户端看不出区别，递归删除会顺着它删到同步根之外。目录本身是本任务建出来的才删
    /// （完全镜像时空目录也删）。
    /// </summary>
    private static Action<string> UnknownInto(JobRuntime rt) => rel => rt.UnknownPending.Add(rel);

    private static async Task<DeleteResult> DeleteRemoteDirProtectedAsync(JobRuntime rt, ISyncTransfer t, string remoteDirPath,
        string relDir, RoundStamp stamp, Action<QuarantineNote>? onQuarantine, Action<string> onUnknown, CancellationToken ct)
    {
        List<RemoteFileInfo> children;
        try { children = await t.ListOnPeerAsync(remoteDirPath, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return DeleteResult.SkippedNotEmpty; } // 列不出来就不删

        var leftover = false;
        foreach (var child in children.OrderByDescending(x => x.FullPath.Length))
        {
            ct.ThrowIfCancellationRequested();
            var childRel = MirrorScanner.ToRelative(rt.Cfg.DestDir, child.FullPath);
            if (childRel.Length == 0) { leftover = true; continue; }
            if (child.IsDirectory && child.IsReparsePoint)
            {
                // 对端的目录联接：不展开、不删（删它会顺着联接删到同步根之外），目录因此清不空
                leftover = true;
                continue;
            }
            if (child.IsDirectory)
            {
                var r = await DeleteRemoteDirProtectedAsync(rt, t, child.FullPath, childRel, stamp, onQuarantine, onUnknown, ct);
                if (r != DeleteResult.Deleted && r != DeleteResult.DeletedAfterQuarantine) leftover = true;
            }
            else
            {
                var r = await DeleteRemoteFileProtectedAsync(rt, t, childRel, child, stamp, false, onQuarantine, ct);
                if (r == DeleteResult.SkippedUnknown)
                {
                    onUnknown(childRel); // 来历不明的子项留下，目录不能整体删
                    leftover = true;
                }
            }
        }
        if (leftover) return DeleteResult.SkippedNotEmpty;
        if (!rt.Fingerprints.IsSyncedDir(relDir)) return DeleteResult.SkippedUnknown;
        if (t is IEnhancedSyncTransfer enhanced)
            await enhanced.DeleteDirOnPeerAsync(remoteDirPath, rt.Cfg.DestDir, ct); // 受管根内递归删（服务端有防误删闸门）
        else
            await t.DeleteOnPeerAsync(remoteDirPath, ct);
        return DeleteResult.Deleted;
    }

    /// <summary>
    /// 覆盖对端文件前的分叉检查：对端当前版本 ≠ 台账里上次确认的那一版 → 对端这份在上次同步之后被改过，
    /// 先把对端那一版挪进目标目录下的 _HotHA_冲突文件\<yyyyMMdd_HHmmss>\<相对路径> 再由调用方写本机版本。
    /// 台账里没有这个文件的基线时按 strictNoBaseline 分流（R3F-04，轮次开始的快照，见 FullComparePushAsync）：
    /// 从严 → 对端这一版与本机不同就隔离——无基线不等于旧副本，备侧台账只在对账时登记，备侧刚收到、还没对账的
    /// 文件就没有基线，它可能是原主没来得及同步出去的最后一版；从宽（全新配对 / 换绑源目录后的首轮）→ 看新旧：
    /// 对端那一版比本机新才隔离，比本机旧就是普通覆盖（目标端的存量副本都是「无基线且与本机不同」，
    /// 一律隔离会把整棵目标树复制进冲突目录）。
    /// 判定比的是版本而不是墙钟——两节点时钟有偏差时按「修改时间晚于上次同步时间」会把每次正常覆盖都误判成冲突。
    /// </summary>
    private static async Task ProtectOverwriteAsync(JobRuntime rt, ISyncTransfer t, string remotePath, string rel,
        RemoteFileInfo existing, LocalFileInfo local, RoundStamp stamp, bool strictNoBaseline,
        Action<QuarantineNote>? quarantineReport, CancellationToken ct)
    {
        bool forked;
        if (rt.Fingerprints.GetPeerBaseline(rel) is { } b)
            forked = existing.Size != b.Size || existing.LastWriteTimeUtc != b.MtimeUtc;
        else if (strictNoBaseline)
            forked = existing.Size != local.Size || existing.LastWriteTimeUtc != local.LastWriteTimeUtc;
        else
            forked = existing.LastWriteTimeUtc > local.LastWriteTimeUtc + ForkTolerance;
        if (forked)
            await QuarantinePeerFileAsync(rt, t, rel, existing, stamp, ForkReason, "随后以本机版本覆盖", quarantineReport, ct);
    }

    /// <summary>
    /// 把对端的某一版文件搬进对端的冲突隔离目录（分叉写入与完全镜像清除的来历不明文件共用这一条通道）。
    /// 通道支持对端改名原语（IPeerMoveTransfer，见 POST /move）时在对端同卷改名，一个字节都不经过网络；
    /// 不支持（旧版本对端、测试替身）时退回「下载到本机临时文件再传回对端的隔离路径」（经限速与内容校验）。
    /// 隔离失败即抛出：调用方不得继续覆盖或删除。
    /// quarantineReport 非空时把隔离记录交给它（比对轮次按轮汇总事件）；为 null 时逐文件发事件。
    /// </summary>
    private static async Task QuarantinePeerFileAsync(JobRuntime rt, ISyncTransfer t, string rel, RemoteFileInfo rf,
        RoundStamp stamp, string reason, string then, Action<QuarantineNote>? quarantineReport, CancellationToken ct)
    {
        var copyPath = $"{FileSyncSettings.ConflictDirName}\\{stamp.Get()}\\{rel}";
        var quarantinePath = Path.Combine(rt.Cfg.DestDir, FileSyncSettings.ConflictDirName, stamp.Get(), rel);
        var parent = Path.GetDirectoryName(quarantinePath);
        if (!string.IsNullOrEmpty(parent)) await t.MkdirOnPeerAsync(parent, ct);

        var moved = false;
        if (t is IPeerMoveTransfer mover)
        {
            try
            {
                await mover.MoveOnPeerAsync(rf.FullPath, quarantinePath, ct); // 同卷改名，保留 mtime
                moved = true;
            }
            catch (NotSupportedException)
            {
                // 底层通道不支持对端改名（测试替身，或对端为旧版本时 /move 回 404 由通道统一转成本异常）：退回下载再回传
            }
        }

        if (!moved)
        {
            var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + TempSuffix);
            try
            {
                var free = FileIo.TryGetFreeBytes(Path.GetTempPath());
                if (free is long f && f < rf.Size + FileSnapshot.HeadroomBytes)
                    throw new IOException($"本机临时目录空间不足，无法隔离对端文件 {rel}（需 {rf.Size / 1024 / 1024} MB）");
                using (var src = await t.OpenReadFromPeerAsync(rf.FullPath, ct))
                using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await CopyThrottledAsync(src, dst, rt.Limiter, ct);
                if (t is IEnhancedSyncTransfer http)
                    await http.PushStreamToPeerAsync(temp, quarantinePath, PushChunkBytes,
                        (bytes, token) => rt.Limiter.WaitAsync(bytes, token), rf.LastWriteTimeUtc, sendChecksum: true, ct);
                else
                    await t.PushToPeerAsync(temp, quarantinePath, ct);
            }
            finally
            {
                FileSnapshot.DeleteQuietly(temp);
            }
        }
        var note = new QuarantineNote(rel, reason, copyPath, then);
        if (quarantineReport is null) FileEventSink.Warn(Describe(rt, note));
        else quarantineReport(note);
    }

    /// <summary>分块过限速桶的拷贝（备拉与隔离下载共用）：net4x 无 CopyToAsync(stream, ct) 双参重载，显式分块。</summary>
    private static async Task CopyThrottledAsync(Stream src, Stream dst, RateLimiter limiter, CancellationToken ct)
    {
        var buf = new byte[PushChunkBytes];
        int n;
        while ((n = await src.ReadAsync(buf, 0, buf.Length, ct)) > 0)
        {
            await limiter.WaitAsync(n, ct);
            await dst.WriteAsync(buf, 0, n, ct);
        }
        await dst.FlushAsync(ct);
    }

    // ---------- 单个文件的推送与删除传播 ----------

    /// <summary>
    /// 推送单个文件：先取本机快照（见 FileSnapshot，活动文件也读得到确定的一份内容），哈希与发送都用这份快照；
    /// 覆盖前做分叉检查；大文件先探测对端半成品，吻合则断点续传。成功后登记台账（Size+mtime，持久化）。
    /// </summary>
    private static async Task PushOneAsync(JobRuntime rt, ISyncTransfer t, LocalFileInfo info, RemoteFileInfo? existing,
        RoundStamp? stamp, CancellationToken ct, bool strictNoBaseline = false, Action<QuarantineNote>? quarantineReport = null)
    {
        var relPath = info.RelativePath;
        var localPath = Path.Combine(rt.Cfg.SourceDir, relPath);
        var remotePath = rt.Cfg.ToRemotePath(relPath);
        if (!File.Exists(localPath))
        {
            // 快照后文件又被删：直接把删除传播过去，保持镜像一致
            await PropagateDeleteAsync(rt, t, relPath, ct);
            return;
        }
        // 读之前再查一次路径上的重解析点（扫描后、推送前被换成联接的窗口）
        if (PathSafety.EscapesManagedRoot(rt.Cfg.SourceDir, localPath))
            throw new UnauthorizedAccessException($"源路径中有重解析点（符号链接/目录联接），拒绝读取：{relPath}");
        // 不逐文件 mkdir：比对轮次已按差集把缺失的目录一次建好（见「建目录」），增量批次里目录事件排在文件之前，
        // 接收端 PUT 也会建父目录——逐文件多一次往返在百万小文件的首同步里就是百万次请求

        if (existing is not null && !existing.IsDirectory)
            await ProtectOverwriteAsync(rt, t, remotePath, relPath, existing, info, stamp ?? new RoundStamp(),
                strictNoBaseline, quarantineReport, ct);

        var snap = await FileSnapshot.TakeAsync(localPath, rt.Cfg.SnapshotDir, ct);
        try
        {
            if (t is IEnhancedSyncTransfer http)
            {
                // 断点续传决策（见 ResumePolicy）：探测失败一律整传
                var resumeFrom = 0L;
                if (snap.Length > ResumePolicy.MinBytes)
                {
                    try
                    {
                        resumeFrom = ResumePolicy.DecideResumeFrom(snap.Length, await http.GetPeerPartStatAsync(remotePath, ct), snap.HeadSha256Hex);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { /* 续传探测失败 → 整传（可用性优先，不因优化路径阻断正确性路径） */ }
                }
                // HTTP 通道：分块流式（逐块限速）+ 保留源 mtime + 内容 SHA256（服务端校验失败返 400，
                // 失败重试由单文件退避承担）
                Func<long, CancellationToken, Task> gate = (bytes, token) => rt.Limiter.WaitAsync(bytes, token);
                try
                {
                    await http.PushStreamToPeerAsync(snap.TempPath, remotePath, PushChunkBytes, gate,
                        snap.SourceMtimeUtc, sendChecksum: true, ct, resumeFrom);
                }
                catch (PeerRejectedException ex) when (ex.StatusCode == 400 && resumeFrom > 0)
                {
                    // 续传的前提「半成品是本版本的前缀」只由头 1MB 哈希证明：大文件中段被原地改写而头部不变时，
                    // 续传拼出的内容与全文件哈希必不符。半成品已不是资产而是永久失败的前提——清掉它整传一次
                    //（新版服务端对带续传的校验失败同样会删半成品，这里兜底旧版本服务端）
                    await TryDeletePeerTempAsync(t, remotePath, ct);
                    await http.PushStreamToPeerAsync(snap.TempPath, remotePath, PushChunkBytes, gate,
                        snap.SourceMtimeUtc, sendChecksum: true, ct, resumeFrom: 0);
                }
            }
            else
            {
                // 非 HTTP 通道（测试假件等）：退回整文件路径，限速只能发送前整文件等待（语义弱化但行为正确）
                await rt.Limiter.WaitAsync(snap.Length, ct);
                await t.PushToPeerAsync(snap.TempPath, remotePath, ct);
            }
            rt.Fingerprints.Set(relPath, snap.Length, snap.SourceMtimeUtc); // 推送成功 → 登记台账（限频持久化）
        }
        finally
        {
            FileSnapshot.DeleteQuietly(snap.TempPath);
        }
    }

    /// <summary>
    /// 传播删除：对端是目录则按目录保护规则处理（子项逐个、清空后才删），文件则按文件保护规则处理；本地台账同步移除。
    /// 目录删除事件意味着本地整棵子树已消失；若期间有本地重建竞态，后续全量比对会把存活项补回。
    /// </summary>
    private static async Task PropagateDeleteAsync(JobRuntime rt, ISyncTransfer t, string relPath, CancellationToken ct)
    {
        var remotePath = rt.Cfg.ToRemotePath(relPath);
        RemoteFileInfo? rf;
        try { rf = await t.StatOnPeerAsync(remotePath, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { rf = null; } // stat 失败仍尝试清理（对端可能恰好已不存在）

        var stamp = new RoundStamp();
        if (rf is null)
        {
            await TryDeletePeerTempAsync(t, remotePath, ct); // 源文件已删：它的续传半成品成了孤儿
        }
        else if (rf.IsDirectory)
        {
            // 增量路径（不在比对轮次内）：隔离记录逐文件发事件
            var r = await DeleteRemoteDirProtectedAsync(rt, t, rf.FullPath, relPath, stamp, null, UnknownInto(rt), ct);
            if (r == DeleteResult.SkippedUnknown) rt.UnknownPending.Add(relPath);
        }
        else
        {
            var r = await DeleteRemoteFileProtectedAsync(rt, t, relPath, rf, stamp, false, null, ct);
            if (r == DeleteResult.SkippedUnknown) rt.UnknownPending.Add(relPath);
        }
        rt.Fingerprints.Remove(relPath);
    }

    private static async Task TryDeletePeerTempAsync(ISyncTransfer t, string remotePath, CancellationToken ct)
    {
        try { await t.DeleteOnPeerAsync(remotePath + TempSuffix, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* 无半成品或删不掉：无害 */ }
    }

    // ---------- 增量批处理 ----------

    /// <summary>
    /// 处理防抖后的一批变更：先行删除 → Mkdir → Delete → Upsert（StatOnPeer 相等跳过，否则推送）。
    /// 失败不丢：单文件失败进单文件退避（Deferred），传输层失败熔断后整批扣住等任务退避结束再重试。
    /// </summary>
    private static async Task ProcessBatchAsync(JobRuntime rt, List<PendingChange> batch, CancellationToken ct)
    {
        var t = rt.Transfer; // 申报受管根：对端落盘前的重解析点防线
        if (t is null)
        {
            rt.Status.SetError("传输通道未就绪");
            foreach (var ch in batch) rt.Deferred[ch.RelativePath] = new DeferredItem(ch, -1, default);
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
                NoteTransportFailure(rt, DescribePeerFailure(rt, probe));
                foreach (var ch in batch) rt.Deferred[ch.RelativePath] = new DeferredItem(ch, -1, default);
                return;
            }

            rt.Status.SetState(StateSyncing, $"待同步 {rt.Accumulator.PendingCount + batch.Count} 个文件",
                depth: rt.Accumulator.PendingCount + batch.Count);
            var ordered = batch
                .OrderBy(ch => ch.Kind == ChangeKind.Mkdir ? 0 : ch.Kind == ChangeKind.Delete ? 1 : 2)
                .ThenByDescending(ch => ch.PriorDelete ? 1 : 0)
                .ThenByDescending(ch => ch.RelativePath.Length)
                .ToList();
            var now = DateTime.UtcNow;
            for (var i = 0; i < ordered.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var ch = ordered[i];
                var rel = ch.RelativePath;
                if (ch.Kind == ChangeKind.Upsert && !rt.ItemBackoff.IsDue(rel, now))
                {
                    // 单文件退避中：文件在失败之后又变了才立即重试，否则留到到期
                    var changed = rt.Deferred.TryGetValue(rel, out var d) && d.Size >= 0
                                  && TryLocalVersion(rt, rel, out var v) && (v.Size != d.Size || v.MtimeUtc != d.MtimeUtc);
                    if (!changed)
                    {
                        rt.Deferred.TryAdd(rel, d?.Change is null ? new DeferredItem(ch, -1, default) : d);
                        continue;
                    }
                    rt.ItemBackoff.Clear(rel);
                }
                try
                {
                    await ApplyChangeAsync(rt, t, ch, token);
                    rt.ItemBackoff.Clear(rel);
                    rt.Deferred.TryRemove(rel, out _);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested || ct.IsCancellationRequested)
                {
                    // 调用方取消：整批扣住，恢复后重试（事件不因停机/取消而丢失）
                    for (var k = i; k < ordered.Count; k++) rt.Deferred[ordered[k].RelativePath] = new DeferredItem(ordered[k], -1, default);
                    throw;
                }
                catch (Exception ex)
                {
                    if (SyncFailure.IsTransport(ex))
                    {
                        // 传输层失败：本条起的其余变更全部扣住，任务级退避后再试
                        for (var k = i; k < ordered.Count; k++) rt.Deferred[ordered[k].RelativePath] = new DeferredItem(ordered[k], -1, default);
                        NoteTransportFailure(rt, DescribePeerFailure(rt, ex));
                        return;
                    }
                    rt.ItemBackoff.RecordFailure(rel, now);
                    rt.ItemBackoff.LastError = $"{rel}: {ex.Message}";
                    (long Size, DateTime MtimeUtc) version = (-1, default);
                    if (ch.Kind == ChangeKind.Upsert) TryLocalVersion(rt, rel, out version); // 没取到时保持 (-1, default)=不参与「文件又变了」判定
                    rt.Deferred[rel] = new DeferredItem(ch, version.Size, version.MtimeUtc);
                }
            }

            if (rt.ItemBackoff.Count > 0)
                rt.Status.SetError(BackoffNote(rt));
            else
            {
                ClearTransportFailure(rt); // 一次成功批次 = 传输恢复
                rt.Status.Set(StateCaughtUp, $"待同步 {rt.Accumulator.PendingCount} 个文件", null,
                    lastSyncUtc: DateTime.UtcNow, depth: rt.Accumulator.PendingCount + rt.DeferredCount);
            }
            ReportUnknownPending(rt);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var msg = $"增量同步失败：{ex.Message}";
            rt.Status.SetError(msg);
        }
        finally
        {
            ReleaseGate(rt);
        }
    }

    private static bool TryLocalVersion(JobRuntime rt, string rel, out (long Size, DateTime MtimeUtc) version)
    {
        try
        {
            var fi = new FileInfo(Path.Combine(rt.Cfg.SourceDir, rel));
            if (!fi.Exists) { version = default; return false; }
            version = (fi.Length, fi.LastWriteTimeUtc);
            return true;
        }
        catch (Exception)
        {
            version = default;
            return false;
        }
    }

    private static void ReportUnknownPending(JobRuntime rt)
    {
        string[] items;
        lock (rt.UnknownPending)
        {
            if (rt.UnknownPending.Count == 0) return;
            items = rt.UnknownPending.ToArray();
            rt.UnknownPending.Clear();
        }
        FileEventSink.WarnThrottled("unknown:" + rt.Job.Id,
            $"任务 [{rt.Job.Name}] 有 {items.Length} 个删除未执行——目标端的这些文件来历不明（不是本任务同步来的），为防误删已保留：{string.Join("、", items.Take(5))}",
            AlertInterval);
    }

    private static async Task ApplyChangeAsync(JobRuntime rt, ISyncTransfer t, PendingChange ch, CancellationToken ct)
    {
        var rel = ch.RelativePath;
        var remotePath = rt.Cfg.ToRemotePath(rel);
        if (ch.PriorDelete && ch.Kind != ChangeKind.Delete)
        {
            // 同名条目先删后建：对端旧条目（可能是另一类型）必须先清掉
            await PropagateDeleteAsync(rt, t, rel, ct);
        }

        switch (ch.Kind)
        {
            case ChangeKind.Mkdir:
                await t.MkdirOnPeerAsync(remotePath, ct);
                rt.Fingerprints.MarkDir(rel);
                break;

            case ChangeKind.Delete:
                // 目录/文件统一走传播删除（对端目录形态时按子项逐个处理，见 PropagateDeleteAsync）
                await PropagateDeleteAsync(rt, t, rel, ct);
                break;

            case ChangeKind.Upsert:
            {
                var localPath = Path.Combine(rt.Cfg.SourceDir, rel);
                if (!File.Exists(localPath))
                {
                    // 事件排队期间文件又被删：按删除传播
                    await PropagateDeleteAsync(rt, t, rel, ct);
                    break;
                }
                var localFi = new FileInfo(localPath);
                var info = new LocalFileInfo(rel, false, localFi.Length, localFi.LastWriteTimeUtc);
                var remoteFi = await t.StatOnPeerAsync(remotePath, ct);
                if (remoteFi is not null && remoteFi.IsDirectory)
                {
                    // 两次比对之间发生的类型互换（删目录建同名文件）：对端目录先按保护规则清掉
                    var r = await DeleteRemoteDirProtectedAsync(rt, t, remoteFi.FullPath, rel, new RoundStamp(), null, UnknownInto(rt), ct);
                    if (r != DeleteResult.Deleted && r != DeleteResult.DeletedAfterQuarantine)
                        throw new IOException($"对端同名目录未能清除（内含来历不明的文件）：{rel}");
                    remoteFi = null;
                }
                else if (remoteFi is not null)
                {
                    // 仅大小写不同的重命名：对端保留着旧大小写的名字。Windows 把两个名字当同一个文件，
                    // 直接推送不会改名——必须先删旧名，再以新名落盘
                    var caseRename = !string.Equals(Path.GetFileName(remoteFi.FullPath), Path.GetFileName(localPath), StringComparison.Ordinal);
                    if (!caseRename && !MirrorScanner.NeedsPush(info, remoteFi, rt.Fingerprints.View))
                        break; // 增量判定：Size+mtime 一致（或台账证明此版本已推过）→ 跳过
                    if (caseRename)
                    {
                        // 删旧名同样走分叉保护：对端那份可能在上次同步之后被改过（原主任期内没同步出去的写入），
                        // 直接删就是丢数据——先隔离再删（与删除传播同一规则）。来历不明的旧名文件不推也不删：
                        // 推送会落在同一路径上把它的内容覆盖掉，留给比对按「来历不明」上报，人工定夺
                        var r = await DeleteRemoteFileProtectedAsync(rt, t, rel, remoteFi, new RoundStamp(), false, null, ct);
                        if (r == DeleteResult.SkippedUnknown)
                        {
                            rt.UnknownPending.Add(rel);
                            break;
                        }
                        remoteFi = null;
                    }
                }
                // 增量路径的无基线从严判定：台账非空或非全新会话即从严（比对轮次的口径见 FullComparePushAsync）
                await PushOneAsync(rt, t, info, remoteFi, new RoundStamp(), ct,
                    strictNoBaseline: rt.Fingerprints.Count > 0 || !rt.Fingerprints.IsFresh);
                break;
            }
        }
    }

    // ---------- 备视角全量比对（CatchUp 拉取） ----------

    /// <summary>
    /// 备视角全量比对（CatchUp 拉取）：对端 SourceDir 为准，补齐本地 DestDir。
    /// 关键点：写入本地后把 LastWriteTimeUtc 设回对端值——否则本地 mtime=写入时刻，与对端永不相等，每次比对都会重复拉取。
    /// 拉取经限速桶；写本地前查路径上的重解析点；本地这一版在上次接收之后被改过的先隔离到本地冲突目录；
    /// 本地多余项只删本任务接收过且没被动过的（来历不明不删）；中断/失败的半成品在 finally 里清理。
    /// </summary>
    private static async Task<CompareOutcome> FullComparePullAsync(JobRuntime rt, ISyncTransfer t, CompareOptions opt, CancellationToken ct)
    {
        rt.Status.SetState(StateSyncing, "全量比对中…");
        var swVerify = Stopwatch.StartNew(); // 校验日志计时（verify-*.log）
        try { Directory.CreateDirectory(rt.LocalRoot); }
        catch (Exception ex)
        {
            rt.Status.SetError($"创建本地目录失败：{ex.Message}");
            VerifyLog.Append(rt.BaseDir, rt.Job.Id, $"[Verify] 模式=备拉 结果=失败 耗时={swVerify.Elapsed.TotalSeconds:0.0}s 创建本地目录失败：{ex.Message}");
            return CompareOutcome.Aborted($"创建本地目录失败：{ex.Message}");
        }

        // 磁盘双阈值（拉取侧=本地目标盘）：断开阈值跳过本轮——目标盘写满会撕裂镜像一致性；警告写入最终状态
        string? diskNote = null;
        var diskLevel = DiskSpaceGuard.Check(rt.LocalRoot, rt.Cfg.DiskWarnPercent, rt.Cfg.DiskStopPercent, out var diskDesc);
        if (diskLevel == DiskSpaceGuard.Level.Stop)
        {
            rt.Status.SetError($"本地目标盘空间不足，跳过本轮同步（{diskDesc}）");
            VerifyLog.Append(rt.BaseDir, rt.Job.Id, $"[Verify] 模式=备拉 结果=跳过 磁盘断开阈值（{diskDesc}）");
            return CompareOutcome.Aborted($"本地目标盘空间不足（{diskDesc}）");
        }
        if (diskLevel == DiskSpaceGuard.Level.Warn)
        {
            diskNote = $"（警告：{diskDesc}）";
            FileEventSink.WarnThrottled("disk:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {diskDesc}", AlertInterval);
        }

        var scan = await MirrorScanner.ScanPeerDetailedAsync(t, rt.RemoteRoot, rt.Cfg.Exclusions, ct, rt.Cfg.Includes, rt.Cfg.Recursive,
            onWarning: PeerReparseWarning(rt));
        if (scan.RootError is not null)
            throw new PeerUnreachableException($"对端源目录 {rt.RemoteRoot} 无法列举：{scan.RootError.Message}", scan.RootError);
        var remote = scan.Items;
        var remoteComplete = scan.Complete;
        var localTemps = new List<string>();
        var (local, localComplete) = await MirrorScanner.ScanLocalAsync(rt.LocalRoot, rt.Cfg.Exclusions, rt.Cfg.Includes, rt.Cfg.Recursive, ct,
            yield: async token => { token.ThrowIfCancellationRequested(); await Task.Yield(); },
            onTempFile: path => localTemps.Add(path));
        var localFiles = local.Where(l => !l.IsDirectory)
            .ToDictionary(l => l.RelativePath, l => l, StringComparer.OrdinalIgnoreCase);
        var localDirs = new HashSet<string>(local.Where(l => l.IsDirectory)
            .Select(l => l.RelativePath), StringComparer.OrdinalIgnoreCase);
        var remoteRelFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remoteRelDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var failures = 0;
        var failedRels = new List<string>(); // 失败的条目（相对路径）：排空循环据此判断是否「重试仍失败」
        string? firstErr = null;
        var pulled = 0; // 拉取成功数（校验日志统计）
        var quarantined = 0;
        var quarantineSamples = new List<string>(); // 本轮隔离的本地文件样例（事件按轮汇总）
        var unknown = 0;
        var stamp = new RoundStamp();
        // 本轮的「无基线从严」判定（与推送向同口径，取轮次开始的快照——拉取成功会往台账里记）
        var strictNoBaseline = rt.Fingerprints.Count > 0 || !rt.Fingerprints.IsFresh;

        foreach (var r in remote)
        {
            ct.ThrowIfCancellationRequested(); // 每个条目检查一次：预算用尽/StopAsync 时及时中止
            var rel = MirrorScanner.ToRelative(rt.RemoteRoot, r.FullPath);
            if (string.IsNullOrEmpty(rel)) continue;
            if (r.IsDirectory)
            {
                remoteRelDirs.Add(rel);
                if (!localDirs.Contains(rel))
                {
                    var dirPath = Path.Combine(rt.LocalRoot, rel);
                    try
                    {
                        if (!IsSafeLocalPath(rt, dirPath)) throw new UnauthorizedAccessException($"目标路径中有重解析点（符号链接/目录联接），拒绝写入：{rel}");
                        Directory.CreateDirectory(dirPath);
                        rt.Fingerprints.MarkDir(rel);
                    }
                    catch (Exception ex) { failures++; failedRels.Add(rel); firstErr ??= $"建目录 {rel}: {ex.Message}"; }
                }
                continue;
            }
            remoteRelFiles.Add(rel);
            localFiles.TryGetValue(rel, out var lf);
            // 仅大小写不同的改名（对端是新权威）：本地的旧名先删再拉新名
            var caseRename = lf is not null && !string.Equals(lf.RelativePath, rel, StringComparison.Ordinal);
            var needPull = caseRename || lf is null || NeedsPull(lf, r, rt.Fingerprints.View);
            if (!needPull)
            {
                rt.Fingerprints.MarkSynced(rel, lf!.Size, lf.LastWriteTimeUtc, DateTime.UtcNow, r.Size, r.LastWriteTimeUtc);
                continue;
            }

            var target = Path.Combine(rt.LocalRoot, rel);
            var tmp = target + PullTempSuffix;
            try
            {
                if (!IsSafeLocalPath(rt, target))
                {
                    failures++; // 写不进去就是没同步到：不能当作「已追平」
                    failedRels.Add(rel);
                    firstErr ??= $"拉取 {rel}: 目标路径中有重解析点（符号链接/目录联接），拒绝写入";
                    continue;
                }
                if (caseRename) File.Delete(Path.Combine(rt.LocalRoot, lf!.RelativePath));
                else if (lf is not null && IsLocalFork(rt, lf, r, strictNoBaseline))
                {
                    QuarantineLocalFile(rt, lf, stamp);
                    quarantined++;
                    if (quarantineSamples.Count < 5) quarantineSamples.Add(rel);
                }
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using (var src = await t.OpenReadFromPeerAsync(r.FullPath, ct))
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    await CopyThrottledAsync(src, dst, rt.Limiter, ct);
                FileIo.ReplaceFile(tmp, target); // 原子替换（net4x 轨不走「先删后移」）
                File.SetLastWriteTimeUtc(target, r.LastWriteTimeUtc); // 保留源时间戳，保证下次比对幂等
                pulled++;
                rt.Fingerprints.Set(rel, r.Size, r.LastWriteTimeUtc);
            }
            catch (Exception ex)
            {
                FileSnapshot.DeleteQuietly(tmp); // 失败/取消的半成品不残留
                if (ex is OperationCanceledException) throw; // 取消路径同样不留半成品
                failures++;
                failedRels.Add(rel);
                firstErr ??= $"拉取 {rel}: {ex.Message}";
            }
        }
        // ---- 本地多余项（对端已删）：只删本任务接收过、且没被动过的文件 ----
        // 保守铁律（审计缺陷 C11）：对端清单不完整 → 拉取结果本身残缺，无论 MirrorDeletes 是否开启都
        // 计为失败——否则 CatchUp 会在数据不完整时误报成功、放行接管（可丢数据）；
        // 本地扫描不完整且 MirrorDeletes 开启 → 跳过删除并同样计失败（残缺清单会把本地整层数据删光）
        var deleted = 0;
        var unknownSamples = new List<string>();
        string? incompleteNote = null;
        if (!remoteComplete)
        {
            failures++;
            incompleteNote = "对端目录列举不完整，本周期拉取结果不完整（防误报追平）";
            firstErr ??= incompleteNote;
        }
        else if (rt.Cfg.MirrorDeletes && !localComplete)
        {
            failures++;
            incompleteNote = "本地目录扫描不完整，本周期跳过本地镜像删除（防误删）";
            firstErr ??= incompleteNote;
        }
        if (rt.Cfg.MirrorDeletes && remoteComplete && localComplete)
        {
            // 来历不明的本地文件（备机自己的数据、其他工具放的）只告警不删
            foreach (var lf in localFiles.Values.OrderByDescending(x => x.RelativePath.Length))
            {
                ct.ThrowIfCancellationRequested();
                if (remoteRelFiles.Contains(lf.RelativePath)) continue;
                try
                {
                    if (!IsSafeLocalPath(rt, Path.Combine(rt.LocalRoot, lf.RelativePath))) continue;
                    var baseline = rt.Fingerprints.GetPeerBaseline(lf.RelativePath);
                    if (baseline is null)
                    {
                        unknown++;
                        if (unknownSamples.Count < 5) unknownSamples.Add(lf.RelativePath);
                        continue;
                    }
                    // 接收之后又被改过（备机上产生过写入）：先隔离到本地冲突目录再删，不静默丢失
                    if (baseline.Value.Size != lf.Size || baseline.Value.MtimeUtc != lf.LastWriteTimeUtc)
                    {
                        QuarantineLocalFile(rt, lf, stamp);
                        quarantined++;
                        if (quarantineSamples.Count < 5) quarantineSamples.Add(lf.RelativePath);
                    }
                    File.Delete(Path.Combine(rt.LocalRoot, lf.RelativePath));
                    rt.Fingerprints.Remove(lf.RelativePath);
                    deleted++;
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException) throw;
                    failures++;
                    failedRels.Add(lf.RelativePath);
                    firstErr ??= $"删除本地 {lf.RelativePath}: {ex.Message}";
                }
            }
            foreach (var d in localDirs.OrderByDescending(x => x.Length)) // 深度优先：子目录先清才可能删掉父目录
            {
                ct.ThrowIfCancellationRequested();
                if (remoteRelDirs.Contains(d)) continue;
                var dirPath = Path.Combine(rt.LocalRoot, d);
                try { Directory.Delete(dirPath, false); deleted++; }
                catch (IOException) { /* 非空目录（来历不明的文件留在里面）属正常竞态：跳过 */ }
                catch (UnauthorizedAccessException) { /* 重解析点/权限：不动 */ }
            }
        }

        // ---- 台账登记、孤儿临时文件清理、裁剪 ----
        foreach (var d in localDirs)
        {
            if (remoteRelDirs.Contains(d)) rt.Fingerprints.MarkDir(d);
        }
        var localFileSet = new HashSet<string>(localFiles.Keys, StringComparer.OrdinalIgnoreCase);
        var cleanedTemps = CleanLocalOrphanTemps(rt, localTemps, localFileSet, remoteRelFiles);
        if (localComplete && remoteComplete) rt.Fingerprints.Prune(localFileSet, remoteRelFiles, localDirs, remoteRelDirs);

        swVerify.Stop();
        // 校验日志：备拉视角逐轮记录起止/两侧规模/差异处置
        var verifyLine = $"[Verify] 模式=备拉 结果={(failures > 0 ? "失败" : "成功")} 耗时={swVerify.Elapsed.TotalSeconds:0.0}s"
            + $" 对端源={remote.Count(r => !r.IsDirectory)}文件 本地={localFiles.Count}文件"
            + $" 拉取={pulled} 删除本地多余={deleted} 冲突隔离={quarantined} 来历不明未删={unknown} 清理临时文件={cleanedTemps} 失败={failures}";
        VerifyLog.Append(rt.BaseDir, rt.Job.Id, failures > 0 ? $"{verifyLine} 首错={firstErr}" : verifyLine);

        string? unknownNote = null;
        // 隔离事件按轮汇总成一条（带样例）：备拉一轮可能隔离成百上千个文件，逐文件发事件会淹没事件日志与告警链
        if (quarantined > 0)
            FileEventSink.Warn($"任务 [{rt.Job.Name}] 本轮备拉隔离了 {quarantined} 个本地文件（在上次接收之后被修改过——备机上产生过的写入；"
                               + $"已移入本地 {FileSyncSettings.ConflictDirName} 下，原位置随后以主端版本覆盖或删除；样例：{string.Join("、", quarantineSamples)}）");
        if (unknown > 0)
        {
            unknownNote = $"（告警：本地有 {unknown} 个来历不明的文件未删除——不是本任务接收来的，为防误删已保留；样例：{string.Join("、", unknownSamples)}）";
            FileEventSink.WarnThrottled("unknown:" + rt.Job.Id, $"任务 [{rt.Job.Name}] {unknownNote}", AlertInterval);
        }
        if (failures > 0)
        {
            var msg = $"{failures} 项拉取失败（{firstErr}）";
            rt.Status.SetError(msg);
            // 清单不完整是重试改变不了的状态：追平循环据此立即返回，不把预算耗在同一次失败上
            return new CompareOutcome(true, msg, pulled + deleted, failures, false, incompleteNote is not null, failedRels);
        }
        rt.Status.Set(StateCaughtUp, $"与主端一致{unknownNote}{diskNote}", null,
            initialDone: true, lastSyncUtc: DateTime.UtcNow, depth: 0);
        rt.Status.SetLagSecondsOverride(null);
        var quiet = pulled == 0 && deleted == 0 && quarantined == 0 && remoteComplete;
        return new CompareOutcome(true, null, pulled + deleted + quarantined, 0, quiet, false);
    }

    /// <summary>本机写入/删除前的重解析点检查：路径从受管根往下任何一段是联接/符号链接都拒绝。</summary>
    private static bool IsSafeLocalPath(JobRuntime rt, string fullPath)
    {
        if (!PathSafety.EscapesManagedRoot(rt.LocalRoot, fullPath)) return true;
        FileEventSink.WarnThrottled("reparse:" + rt.Job.Id,
            $"任务 [{rt.Job.Name}] 路径穿越重解析点（符号链接/目录联接），已拒绝在本机写入或删除：{fullPath}", AlertInterval);
        return false;
    }

    /// <summary>
    /// 备拉覆盖前的分叉检查：本地这一版就是上次接收/确认过的那一版 → 没被动过，直接覆盖；
    /// 否则本地这一版与上次确认的不同 → 备机上产生过写入（原主任期内、或故障窗口内）→ 先隔离。
    /// 台账里没有这个文件的基线时与推送方向同口径（strictNoBaseline，轮次开始的快照）：
    /// 从严 → 只要本地这一版与主端当前版本不同就隔离（基线缺失可能只是备侧还没对账，不能据此断定本地是旧副本）；
    /// 从宽（首轮）→ 看新旧。
    /// </summary>
    private static bool IsLocalFork(JobRuntime rt, LocalFileInfo lf, RemoteFileInfo r, bool strictNoBaseline)
    {
        if (rt.Fingerprints.View.TryGetValue(lf.RelativePath, out var known)
            && known.Size == lf.Size && known.MtimeUtc == lf.LastWriteTimeUtc)
            return false;
        if (!strictNoBaseline)
            return lf.LastWriteTimeUtc > r.LastWriteTimeUtc + ForkTolerance; // 首轮：存量副本按新旧判定
        return lf.Size != r.Size || lf.LastWriteTimeUtc != r.LastWriteTimeUtc;
    }

    /// <summary>把本地被改过的那一版挪进本机冲突目录 _HotHA_冲突文件\<yyyyMMdd_HHmmss>\<相对路径>（同卷改名，原子）。
    /// 不逐文件发事件：调用方在轮次结束时汇总成一条。</summary>
    private static void QuarantineLocalFile(JobRuntime rt, LocalFileInfo lf, RoundStamp stamp)
    {
        var source = Path.Combine(rt.LocalRoot, lf.RelativePath);
        var dest = Path.Combine(rt.LocalRoot, FileSyncSettings.ConflictDirName, stamp.Get(), lf.RelativePath);
        var dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        FileIo.ReplaceFile(source, dest);
    }
}
