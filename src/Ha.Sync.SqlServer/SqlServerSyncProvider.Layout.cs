using System.Globalization;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net.Transfer;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 任务目录布局：目录解析与旧版平铺文件归入、生产记录、推送水位、应用游标、对端状态文件、隔离、保留期清理、空间监视。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    /// <summary>
    /// 测试注入点：同集群内使用同一 BackupDir 的 SQL Server 任务（生产恒为 null，从集群配置文件读取）。
    /// 平铺文件没有种子清单时靠它判定「本任务是否是该目录唯一的使用者」。
    /// </summary>
    internal static Func<SyncJobDefinition, string, IReadOnlyList<SyncJobDefinition>>? SiblingTasksOverride;

    /// <summary>测试注入点：某路径所在卷的可用空间（生产恒为 null，走 DriveInfo）。</summary>
    internal static Func<string, (long AvailableBytes, long TotalBytes)?>? DriveSpaceOverride;

    /// <summary>
    /// 取任务目录，必要时把旧版平铺在 BackupDir 根下的本任务文件归入。幂等；归入未完成（文件被占用）时
    /// 每次调用重试。BackupDir 非法时原样返回（校验阶段给出明确错误）。
    /// </summary>
    private string EnsureTaskDir(SyncJobDefinition job, JobRuntime rt)
    {
        var root = BackupDirOf(job);
        if (!SqlText.IsAcceptablePath(root)) return root;
        var taskDir = BackupLayout.TaskDir(root, Cfg(job, SettingsKeys.Database), job.Id);
        if (SnapshotLayoutAdopted(rt)) return taskDir;
        AdoptLegacyFlatFiles(job, rt, root, taskDir);
        return taskDir;
    }

    private bool SnapshotLayoutAdopted(JobRuntime rt)
    {
        lock (_gate) return rt.LayoutAdopted;
    }

    private void MarkLayoutAdopted(JobRuntime rt)
    {
        lock (_gate) rt.LayoutAdopted = true;
    }

    /// <summary>
    /// 把旧版平铺在 BackupDir 根下、能确认归本任务的文件移入任务目录（同卷移动，文件名不变）。
    /// 归属判定见 BackupLayout.DecideLegacyOwnership；判不出来的一律不动。任一文件移动失败即中止，
    /// 已移入的部分是安全中间态（两端各自执行同一规则），下次调用继续。
    /// </summary>
    private void AdoptLegacyFlatFiles(SyncJobDefinition job, JobRuntime rt, string root, string taskDir)
    {
        List<string> flat;
        try
        {
            if (!Directory.Exists(root)) { MarkLayoutAdopted(rt); return; }
            flat = Directory.EnumerateFiles(root)
                .Where(p => BackupLayout.IsLegacyArtifact(Path.GetFileName(p))).ToList();
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        if (flat.Count == 0) { MarkLayoutAdopted(rt); return; }

        string? manifestText = null;
        if (flat.Any(p => string.Equals(Path.GetFileName(p), SeedBackup.ManifestFileName, StringComparison.OrdinalIgnoreCase)))
            manifestText = ReadTextSafe(Path.Combine(root, SeedBackup.ManifestFileName));

        var decision = BackupLayout.DecideLegacyOwnership(
            manifestText, Cfg(job, SettingsKeys.Database), CountSiblingTasks(job, root));
        if (decision != BackupLayout.LegacyOwnership.Claim)
        {
            MarkLayoutAdopted(rt);
            if (decision == BackupLayout.LegacyOwnership.Ambiguous)
            {
                EventSink.Warn($"任务 [{job.Name}] 的备份目录 {root} 根下有 {flat.Count} 个旧版日志/种子文件，"
                    + $"但该目录被多个 SQL Server 任务共用，无法逐个文件判定归属，未自动归入任务目录 {taskDir}。"
                    + "这种部署在升级前各任务的日志链已互相混装：请对各任务执行「完全重新同步」后手工清理根目录");
            }
            return;
        }

        try
        {
            Directory.CreateDirectory(taskDir);
            var journalPath = Path.Combine(taskDir, BackupLayout.ProducedJournalFileName);
            var bootstrapJournal = !File.Exists(journalPath);
            var moved = 0;
            foreach (var src in flat)
            {
                var name = Path.GetFileName(src);
                var dst = Path.Combine(taskDir, name);
                // 任务目录已有同名文件（滚动升级期间对端已按新布局推入）：以任务目录为准，平铺副本留给保留期清理
                if (File.Exists(dst)) continue;
                File.Move(src, dst);
                moved++;
                if (bootstrapJournal && LogBackupFile.IsLogBackup(name))
                {
                    long size = 0;
                    try { size = new FileInfo(dst).Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    if (size > 0) lock (_gate) rt.Produced[name] = size;
                }
            }
            lock (_gate) rt.JournalLoaded = false;
            EnsureJournalLoaded(rt, taskDir); // 首次运行：把归入的日志备份登记为产物，升级后才能继续推送
            MarkLayoutAdopted(rt);
            if (moved > 0)
                EventSink.Warn($"任务 [{job.Name}] 已把旧版备份目录 {root} 根下的 {moved} 个文件归入任务目录 {taskDir}，日志链沿用、无需重新种子");
        }
        catch (IOException) { /* 文件被占用等：下次调用重试 */ }
        catch (UnauthorizedAccessException) { }
    }

    private int CountSiblingTasks(SyncJobDefinition job, string root)
    {
        var hook = SiblingTasksOverride;
        var siblings = hook is not null
            ? hook(job, root)
            : LoadSqlServerJobs().Where(j => UsesBackupDir(j, root)).ToList();
        return siblings.Count(j => j.Id != job.Id && j.Enabled);
    }

    /// <summary>集群配置里全部 SQL Server 任务（配置文件与引擎加载运行时是同一来源）。读不到按空处理。</summary>
    private static IReadOnlyList<SyncJobDefinition> LoadSqlServerJobs()
    {
        try
        {
            var cfg = ConfigStore.TryLoad();
            return cfg?.SyncJobs?.Where(j => j.Kind == SyncKind.SqlServer).ToList() ?? new List<SyncJobDefinition>();
        }
        catch { return new List<SyncJobDefinition>(); }
    }

    private static bool UsesBackupDir(SyncJobDefinition job, string root) =>
        string.Equals(NormalizeDirPath(BackupDirOf(job)), NormalizeDirPath(root), StringComparison.OrdinalIgnoreCase);

    /// <summary>路径归一（去尾分隔符、统一小写），用于比较「是不是同一个目录」。</summary>
    internal static string NormalizeDirPath(string? dir)
    {
        dir = (dir ?? "").Trim();
        if (dir.Length == 0) return "";
        return (dir.EndsWith('\\') || dir.EndsWith('/') ? dir[..^1] : dir).ToLowerInvariant();
    }

    // ---------- 生产记录（主侧） ----------

    /// <summary>
    /// 把生产记录读进内存。记录文件不存在（首次运行、升级后首次、或记录丢失）时，把任务目录里现有的日志备份
    /// 登记为产物并落盘——升级归入的旧文件必须能继续推送，否则日志链会在升级处断掉。
    /// </summary>
    private void EnsureJournalLoaded(JobRuntime rt, string taskDir)
    {
        lock (_gate)
        {
            if (rt.JournalLoaded) return;
            rt.JournalLoaded = true; // 先置位：下面任何一步失败都不再反复重读
            rt.Produced.Clear();
            var path = Path.Combine(taskDir, BackupLayout.ProducedJournalFileName);
            var existed = false;
            try
            {
                if (File.Exists(path))
                {
                    existed = true;
                    foreach (var line in File.ReadAllLines(path))
                        TryAddJournalLine(rt, line);
                }
            }
            catch (IOException) { existed = false; }
            catch (UnauthorizedAccessException) { existed = false; }
            rt.JournalBootstrapped = !existed;
            if (!existed)
            {
                foreach (var file in ListLogBackups(taskDir, "", null))
                {
                    try
                    {
                        var size = new FileInfo(Path.Combine(taskDir, file)).Length;
                        if (size > 0) rt.Produced[file] = size;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        if (SnapshotJournalBootstrapped(rt)) WriteJournalFile(rt, taskDir);
    }

    private bool SnapshotJournalBootstrapped(JobRuntime rt)
    {
        lock (_gate) return rt.JournalBootstrapped;
    }

    private static void TryAddJournalLine(JobRuntime rt, string line)
    {
        var tab = line.IndexOf('\t');
        if (tab <= 0) return;
        var name = line[..tab];
        if (!LogBackupFile.IsLogBackup(name)) return;
        if (!long.TryParse(line[(tab + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0)
            return;
        rt.Produced[name] = size;
    }

    private void WriteJournalFile(JobRuntime rt, string taskDir)
    {
        string[] lines;
        lock (_gate)
        {
            lines = rt.Produced.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + "\t" + kv.Value.ToString(CultureInfo.InvariantCulture)).ToArray();
        }
        try
        {
            Directory.CreateDirectory(taskDir);
            File.WriteAllLines(Path.Combine(taskDir, BackupLayout.ProducedJournalFileName), lines);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>登记一个刚生成的日志备份（内存 + 追加一行）。追加失败不影响本轮：下次加载会按目录内容补登。</summary>
    private void RecordProduced(JobRuntime rt, string taskDir, string fileName, long size)
    {
        lock (_gate) rt.Produced[fileName] = size;
        try
        {
            File.AppendAllText(Path.Combine(taskDir, BackupLayout.ProducedJournalFileName),
                fileName + "\t" + size.ToString(CultureInfo.InvariantCulture) + "\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void RemoveProduced(JobRuntime rt, string fileName)
    {
        lock (_gate) rt.Produced.Remove(fileName);
    }

    /// <summary>生产记录过大时压缩重写：保留游标以上的全部与最近的 200 条。</summary>
    private void CompactJournalIfNeeded(JobRuntime rt, string taskDir)
    {
        string cursor;
        lock (_gate) cursor = rt.LastPushedFile;
        bool needed;
        lock (_gate) needed = rt.Produced.Count > JournalCompactionThreshold;
        if (!needed) return;
        lock (_gate)
        {
            var recent = new HashSet<string>(rt.Produced.Keys.OrderBy(k => k, StringComparer.Ordinal).Skip(Math.Max(0, rt.Produced.Count - 200)),
                StringComparer.Ordinal);
            foreach (var key in rt.Produced.Keys.ToList())
            {
                if (string.CompareOrdinal(key, cursor) <= 0 && !recent.Contains(key)) rt.Produced.Remove(key);
            }
        }
        WriteJournalFile(rt, taskDir);
    }

    /// <summary>
    /// 把「生产记录在案、游标以上」的日志备份按序推到对端。每推成一个推进一格游标，中途失败下轮从断点续推。
    /// 只推记录在案、大小与记录一致、能以独占方式打开的文件：
    ///  - 文件已不在 → 从记录里剔除；
    ///  - 大小为 0 或与记录不符、且文件已关闭 → 残缺文件（进程崩溃留下的半成品等），移入隔离目录并告警，
    ///    不进推送队列——推到对端会把备侧卡死在 RESTORE 报错上，接管时到不了 WITH RECOVERY；
    ///  - 打不开（仍在写入）→ 本轮跳过。
    /// </summary>
    private async Task PushProducedAsync(JobRuntime rt, ISyncTransfer transfer, string taskDir, CancellationToken ct)
    {
        List<KeyValuePair<string, long>> pending;
        lock (_gate)
        {
            pending = rt.Produced
                .Where(kv => string.CompareOrdinal(kv.Key, rt.LastPushedFile) > 0)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        }
        await transfer.MkdirOnPeerAsync(taskDir, ct).ConfigureAwait(false);
        var journalDirty = false;
        foreach (var kv in pending)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(taskDir, kv.Key);
            long size;
            try
            {
                if (!File.Exists(path)) { RemoveProduced(rt, kv.Key); journalDirty = true; continue; }
                size = new FileInfo(path).Length;
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            if (size <= 0 || size != kv.Value)
            {
                if (!CanOpenExclusive(path)) continue; // 仍在写入：下一轮再看
                var quarantine = MoveToQuarantine(taskDir, path);
                RemoveProduced(rt, kv.Key);
                journalDirty = true;
                EmitQuarantineWarning(rt, kv.Key,
                    quarantine is null
                        ? "已跳过、不推送（移动到隔离目录失败，文件保留原位）"
                        : $"已隔离到 {quarantine}");
                continue;
            }

            try
            {
                await PushFileThrottledAsync(rt, transfer, path, Path.Combine(taskDir, kv.Key), ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                // 源文件在本轮列队之后被清掉了（种子收尾整批清旧链）：不是推送故障，下一轮按生产记录重判
                continue;
            }
            lock (_gate) rt.LastPushedFile = kv.Key;
        }
        if (journalDirty) WriteJournalFile(rt, taskDir);
    }

    private void EmitQuarantineWarning(JobRuntime rt, string fileName, string disposition)
    {
        bool emit;
        lock (_gate)
        {
            emit = DateTime.UtcNow - rt.LastQuarantineWarnUtc >= EventEmitInterval;
            if (emit) rt.LastQuarantineWarnUtc = DateTime.UtcNow;
        }
        if (emit)
            EventSink.Warn($"日志备份 {fileName} 是残缺文件（大小为 0 或与生产记录不符），{disposition}。"
                + "它不会进入推送队列；若它是日志链上的一环，备侧后续会报 4305 并自动重新种子");
    }

    /// <summary>能否以独占方式打开（已关闭写入）。打不开返回 false。</summary>
    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 推送水位：把「已全部送达对端的最后一个文件名」写到对端任务目录。备侧只应用水位以下的文件，
    /// 目录里多出来的、主侧从未推送过的同名规则文件就不会改变对端的应用游标。内容没变时不重复推送。
    /// </summary>
    private async Task PushWatermarkAsync(ISyncTransfer transfer, string taskDir, string fileName, CancellationToken ct)
    {
        var local = Path.Combine(taskDir, BackupLayout.PushedWatermarkFileName);
        try
        {
            if ((ReadTextSafe(local) ?? "").Trim() != fileName)
            {
                Directory.CreateDirectory(taskDir);
                AtomicWriteText(local, fileName + "\n");
            }
            await transfer.MkdirOnPeerAsync(taskDir, ct).ConfigureAwait(false);
            await transfer.PushToPeerAsync(local, Path.Combine(taskDir, BackupLayout.PushedWatermarkFileName), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 水位推送失败不影响本轮已送达的文件：备侧按旧水位继续应用，下一轮补推
        }
    }

    private static string ReadWatermark(string taskDir)
    {
        var v = (ReadTextSafe(Path.Combine(taskDir, BackupLayout.PushedWatermarkFileName)) ?? "").Trim();
        return LogBackupFile.IsLogBackup(v) ? v : "";
    }

    /// <summary>读对端应用游标标记文件（不存在/对端未就绪/通道异常一律返回空串）。</summary>
    private static async Task<string> ReadPeerAppliedMarkerAsync(ISyncTransfer transfer, string taskDir, CancellationToken ct)
    {
        var v = FirstLine(await ReadPeerTextAsync(transfer, Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName), ct).ConfigureAwait(false));
        return LogBackupFile.IsLogBackup(v) ? v : "";
    }

    /// <summary>经传输通道读对端一个小文本文件；不存在/通道异常返回空串，取消原样抛出。</summary>
    private static async Task<string> ReadPeerTextAsync(ISyncTransfer transfer, string remotePath, CancellationToken ct)
    {
        try
        {
            // net4x 的 Stream 无 IAsyncDisposable，同步 Dispose 语义等价
            using var stream = await transfer.OpenReadFromPeerAsync(remotePath, ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            return (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 用对端应用游标初始化主侧推送游标：只认到「主侧生产记录里不大于它的最大文件名」为止。
    /// 对端游标可能被目录里的伪造文件推到未来（或主侧本地文件已清理），直接采信会让主侧停止推送。
    /// </summary>
    private string ClampCursorToProduced(JobRuntime rt, string peerCursor)
    {
        if (peerCursor.Length == 0) return "";
        string? best = null;
        lock (_gate)
        {
            foreach (var key in rt.Produced.Keys)
            {
                if (string.CompareOrdinal(key, peerCursor) <= 0
                    && (best is null || string.CompareOrdinal(key, best) > 0))
                    best = key;
            }
        }
        return best ?? "";
    }

    // ---------- 应用游标（备侧） ----------

    /// <summary>
    /// 应用游标标记的第二行来源标记：这个游标是本机自己声明的（降级时把游标推到本机旧链末尾——本机库本就包含这些内容），
    /// 不是逐个应用日志备份得出的。只有这种游标允许超过主侧声明的推送水位。
    /// </summary>
    private const string AppliedMarkerLocalSource = "source=local";

    /// <summary>标记文件的第一行（应用游标文件名）；第二行若有是来源标记。</summary>
    private static string FirstLine(string text)
    {
        var i = text.IndexOf('\n');
        return (i < 0 ? text : text[..i]).Trim();
    }

    private static string ReadAppliedMarker(string dir)
    {
        try
        {
            var path = Path.Combine(dir, BackupLayout.AppliedMarkerFileName);
            return File.Exists(path) ? FirstLine(File.ReadAllText(path)) : "";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    /// <summary>落盘的应用游标是否为本机自己声明的旧链末尾（见 AppliedMarkerLocalSource）。</summary>
    private static bool AppliedMarkerIsLocal(string dir)
    {
        try
        {
            var path = Path.Combine(dir, BackupLayout.AppliedMarkerFileName);
            return File.Exists(path)
                   && File.ReadAllLines(path).Skip(1).Any(line => line.Trim() == AppliedMarkerLocalSource);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void WriteAppliedMarker(string taskDir, string fileName, bool local = false)
    {
        try
        {
            Directory.CreateDirectory(taskDir);
            AtomicWriteText(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName),
                fileName + "\n" + (local ? AppliedMarkerLocalSource + "\n" : ""));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 应用游标单调前进并落盘。备侧还顺带发现「自己的游标标记被主侧清掉」（重新种子先清旧链）：
    /// 内存游标回到空、断链标志复位，新链从零开始应用。
    /// </summary>
    private void AdvanceAppliedCursor(JobRuntime rt, string taskDir, string fileName)
    {
        lock (_gate)
        {
            if (string.CompareOrdinal(fileName, rt.LastAppliedFile) <= 0) return;
            rt.LastAppliedFile = fileName;
            rt.ChainBroken = false;
            rt.ChainBrokenReason = "";
        }
        WriteAppliedMarker(taskDir, fileName); // 游标落盘：服务重启也不回放已应用的文件
    }

    private void ResetAppliedCursor(JobRuntime rt, string taskDir)
    {
        lock (_gate)
        {
            rt.LastAppliedFile = "";
            rt.ChainBroken = false;
            rt.ChainBrokenReason = "";
        }
        TryDeleteFile(Path.Combine(taskDir, BackupLayout.AppliedMarkerFileName));
    }

    /// <summary>确认日志链断裂（4305/4214）：降本地标记并持久化，备侧状态文件随之报告 broken，主侧据此重新种子。</summary>
    private void MarkChainBroken(SyncJobDefinition job, JobRuntime rt, SqlServerError error)
    {
        lock (_gate)
        {
            rt.ChainBroken = true;
            rt.ChainBrokenReason = SafeMessage(error);
            rt.Status.InitialSyncDone = false;
        }
        NodeStateStore.SetInitialSyncDone(job.Id, false);
    }

    /// <summary>游标标记被主侧清掉（或落后于内存游标）即视为旧链已清：内存游标回到空，健康状况回到未知（新链还没有结论）。</summary>
    private void SyncCursorWithMarker(JobRuntime rt, string taskDir)
    {
        var marker = ReadAppliedMarker(taskDir);
        bool reseeded = false;
        lock (_gate)
        {
            if (marker.Length == 0 && rt.LastAppliedFile.Length > 0)
            {
                rt.LastAppliedFile = "";
                rt.ChainBroken = false;
                rt.ChainBrokenReason = "";
                rt.LastHealth = PeerState.Health.Unknown;
                reseeded = true;
            }
            else if (marker.Length > 0 && rt.LastAppliedFile.Length == 0)
            {
                // 进程重启后的首轮：以落盘游标为准
                rt.LastAppliedFile = marker;
            }
        }
        if (reseeded)
            EventSink.Warn($"任务 [{rt.Def.Name}] 的应用游标标记已被主侧清除（重新种子），本机从新链起点开始应用");
    }

    // ---------- 通用文件助手 ----------

    private static string? ReadTextSafe(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static long SizeOfFile(string path) => new FileInfo(path).Length;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>小文本原子落盘：写临时文件再替换（不走配置目录的全局写锁——这些文件写得很频繁）。</summary>
    private static void AtomicWriteText(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            FileCompat.MoveWithOverwrite(tmp, path);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    /// <summary>把文件移入任务目录下的 quarantine 子目录；返回目标路径，移动失败返回 null（文件保留原位）。</summary>
    private static string? MoveToQuarantine(string taskDir, string path)
    {
        try
        {
            var dir = Path.Combine(taskDir, BackupLayout.QuarantineDirName);
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(path));
            if (File.Exists(dest))
                dest = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + Path.GetExtension(path));
            File.Move(path, dest);
            return dest;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>任务目录里的合法日志备份文件名（不含 quarantine / local-tail 子目录），按应用顺序。</summary>
    internal static List<string> ListLogBackups(string dir, string after, string? upperBound)
    {
        try
        {
            return Directory.Exists(dir)
                ? LogBackupFile.OrderPending(Directory.EnumerateFiles(dir), after, upperBound)
                : new List<string>();
        }
        catch (IOException) { return new List<string>(); }
        catch (UnauthorizedAccessException) { return new List<string>(); }
    }

    // ---------- 对端状态文件（备侧写、主侧读） ----------

    /// <summary>
    /// 备侧把自己的健康状态写成文件供主侧探测：内容变化立即写，否则最多每 10 秒刷新一次时间戳。
    /// 游标为空而盘上的状态是主侧写的 seeded（种子刚还原、首个日志未到）时沿用 seeded。
    /// </summary>
    private void WritePeerState(JobRuntime rt, string taskDir, PeerState.Health health, string reason)
    {
        try
        {
            var applied = SnapshotLastApplied(rt);
            if (applied.Length == 0 && health == PeerState.Health.Seeded)
            {
                var onDisk = PeerState.Parse(ReadTextSafe(Path.Combine(taskDir, BackupLayout.PeerStateFileName)));
                health = onDisk.Health == PeerState.Health.Seeded ? PeerState.Health.Seeded : PeerState.Health.Absent;
            }
            var pending = ListLogBackups(taskDir, applied, null).Count;
            var key = PeerState.Format(health, applied, pending, reason, new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            bool write;
            lock (_gate)
            {
                write = key != rt.LastPeerStateKey || DateTime.UtcNow - rt.PeerStateWrittenUtc >= PeerStateRewriteInterval;
                rt.LastHealth = health;
                if (write)
                {
                    rt.LastPeerStateKey = key;
                    rt.PeerStateWrittenUtc = DateTime.UtcNow;
                }
            }
            if (!write) return;
            Directory.CreateDirectory(taskDir);
            AtomicWriteText(Path.Combine(taskDir, BackupLayout.PeerStateFileName),
                PeerState.Format(health, applied, pending, reason, DateTime.UtcNow));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---------- 保留期清理 ----------

    /// <summary>
    /// 按保留期清理任务目录里的本模块文件。include(name) 为 false 的日志文件不动。
    /// 种子类文件（基准备份、分片、清单）没有种子在途时按修改时间回收——此前它们因字典序恒大于 log_… 永不入选。
    /// 原子写的临时文件（*.tmp，进程崩溃留下的半成品）超保留期回收；其余文件（各种标记、隔离目录、本地尾日志）不动。
    /// </summary>
    private static void CleanupTaskDir(string taskDir, TimeSpan retention, Func<string, bool> include, bool seedInFlight)
    {
        try
        {
            if (!Directory.Exists(taskDir)) return;
            var cutoff = DateTime.UtcNow - retention;
            foreach (var path in Directory.EnumerateFiles(taskDir))
            {
                var name = Path.GetFileName(path);
                var isLog = LogBackupFile.IsLogBackup(name);
                if (isLog && !include(name)) continue;
                if (!isLog)
                {
                    if (BackupLayout.IsSeedArtifact(name))
                    {
                        if (seedInFlight) continue;
                    }
                    else if (!name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                TryDeleteFile(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 清理 BackupDir 根下与任务目录同名的旧版平铺副本（滚动升级期间旧版本继续推送留下的）：
    /// 超过保留期才删；任务目录里没有同名文件的一概不动（可能是别的任务的）。
    /// </summary>
    private static void CleanupLegacyDuplicates(string root, string taskDir, TimeSpan retention)
    {
        try
        {
            if (!Directory.Exists(root) || !Directory.Exists(taskDir)) return;
            var cutoff = DateTime.UtcNow - retention;
            foreach (var path in Directory.EnumerateFiles(root))
            {
                var name = Path.GetFileName(path);
                if (!LogBackupFile.IsLogBackup(name)) continue;
                if (!File.Exists(Path.Combine(taskDir, name))) continue;
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                TryDeleteFile(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---------- 备份盘空间监视 ----------

    /// <summary>某路径所在卷的可用/总容量；网络路径或查询失败返回 null。</summary>
    internal static (long AvailableBytes, long TotalBytes)? DriveSpaceOf(string path)
    {
        var hook = DriveSpaceOverride;
        if (hook is not null) return hook(path);
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 空间告警级别：""=正常，"warn"=低于告警阈值，"critical"=低于严重阈值。阈值同时看百分比与绝对余量。
    /// </summary>
    internal static string SpaceAlertLevelOf(long availableBytes, long totalBytes, int warnPercent, int criticalPercent)
    {
        if (totalBytes <= 0) return "";
        var percent = availableBytes * 100.0 / totalBytes;
        if (percent <= criticalPercent || availableBytes <= SpaceCriticalFloorBytes) return "critical";
        if (percent <= warnPercent || availableBytes <= SpaceWarnFloorBytes) return "warn";
        return "";
    }

    /// <summary>
    /// 监视任务目录所在卷的可用空间，分级告警（主侧循环每轮调用；同级别 5 分钟限频，升级别立即报）。
    /// 对端离线期间积压的未送达日志不会被自动删除——清掉它们等于亲手制造下一个断洞；这里给的是明确的人工处理指引。
    /// </summary>
    private void MonitorBackupSpace(SyncJobDefinition job, JobRuntime rt, string taskDir)
    {
        var space = DriveSpaceOf(taskDir);
        if (space is null) return;
        var (available, total) = space.Value;
        var level = SpaceAlertLevelOf(available, total,
            CfgInt(job, SettingsKeys.SpaceWarnPercent, DefaultSpaceWarnPercent, 1, 99),
            CfgInt(job, SettingsKeys.SpaceCriticalPercent, DefaultSpaceCriticalPercent, 1, 99));
        if (level.Length == 0)
        {
            lock (_gate) rt.SpaceAlertLevel = "";
            return;
        }
        bool emit;
        lock (_gate)
        {
            emit = level != rt.SpaceAlertLevel || DateTime.UtcNow - rt.LastSpaceAlertUtc >= EventEmitInterval;
            if (emit)
            {
                rt.SpaceAlertLevel = level;
                rt.LastSpaceAlertUtc = DateTime.UtcNow;
            }
        }
        if (!emit) return;

        long backlogBytes = 0;
        var backlogFiles = 0;
        lock (_gate)
        {
            foreach (var kv in rt.Produced)
            {
                if (string.CompareOrdinal(kv.Key, rt.LastPushedFile) <= 0) continue;
                backlogFiles++;
                backlogBytes += kv.Value;
            }
        }
        var freeGb = available / 1024.0 / 1024 / 1024;
        var text = $"备份目录 {taskDir} 所在卷剩余 {freeGb:0.0} GB（{(available * 100.0 / total):0}%），未送达对端的日志 {backlogFiles} 个、{backlogBytes / 1024.0 / 1024 / 1024:0.0} GB。"
            + "空间耗尽后 BACKUP LOG 会失败，主库事务日志将无法截断、持续增长直至数据库拒绝写入。"
            + "处理办法：① 恢复对端或网络，积压会自动送达并按保留期清理；② 把 BackupDir 迁到更大的卷；"
            + "③ 确认对端不再需要续链后，执行「完全重新同步」（会全量重推并清理积压）；"
            + ManualCleanupHint(taskDir)
            + "未送达的日志不会被自动删除——删除会造成日志链断裂。";
        if (level == "critical") EventSink.Error($"任务 [{job.Name}] 备份盘空间严重不足：{text}");
        else EventSink.Warn($"任务 [{job.Name}] 备份盘空间偏低：{text}");
    }

    /// <summary>
    /// 空间告警里对「不自动清理、需人工确认后删除」的目录点名：隔离目录（无法应用的备份文件）与本地尾日志目录
    /// （本机进入备角色时封存的未同步写入，供人工抢救）。它们可能是 GB 级，不点名就没人知道空间被谁占了。
    /// 没有占用的目录不提，返回空串。
    /// </summary>
    internal static string ManualCleanupHint(string taskDir)
    {
        var parts = new List<string>();
        Add(BackupLayout.QuarantineDirName, "无法应用的备份文件");
        Add(BackupLayout.LocalTailDirName, "本机未同步写入的封存，人工核对抢救后可删");
        return parts.Count == 0 ? "" : "④ 人工核对后可删除：" + string.Join("；", parts) + "。";

        void Add(string dirName, string what)
        {
            var dir = Path.Combine(taskDir, dirName);
            try
            {
                if (!Directory.Exists(dir)) return;
                var files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
                if (files.Count == 0) return;
                parts.Add($"{dir}（{what}；{files.Count} 个文件、{files.Sum(f => f.Length) / 1024.0 / 1024 / 1024:0.0} GB）");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
