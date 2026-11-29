using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// 备侧：种子的发现与恢复、standby 配置写入、主备两侧的复制槽整理。
/// 恢复流程可重入：拷贝阶段靠 data 目录内的标记文件识别「已拷入」，确认阶段失败时保留种子与命令文件，
/// 下次重试只重新确认（不重复停库/拷贝）。只有「进入恢复态且接收器 streaming」才算恢复完成。
/// </summary>
public sealed partial class PostgreSqlSyncProvider
{
    /// <summary>「最近观测到 streaming」的窗口：接收器瞬时不在 streaming（主库刚重启、自己刚重连）但最近确实在流复制，
    /// 说明本机是健康流备，手里的非强制种子是陈旧的；超出这个窗口还没 streaming 过的就是卡住的备库，种子要用。</summary>
    internal static TimeSpan RecentStreamingWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 备侧的种子处理（StartAsync 与监视循环共用）。命令文件在就处理：
    /// 主侧正在推送 → 不动；损坏 → 清掉整份种子、留「等待全量种子」标记等主侧重推；强制（完全镜像）→ 恢复；
    /// 本机是健康流备（正在 streaming 或最近 streaming 过）→ 陈旧种子，清理；其余 → 恢复（失败后按退避重试）。
    /// 返回是否做了一次恢复尝试（调用方据此决定本轮是否还刷状态）。
    /// </summary>
    private async Task<bool> HandleSeedOnStandbyAsync(SyncJobDefinition job, JobState st, PgJobSettings s, CancellationToken ct)
    {
        var seedDir = SeedDir(job.Id);
        var cmdPath = Path.Combine(seedDir, RestoreCmdFile);
        if (!File.Exists(cmdPath)) return false;

        RestoreCommand? cmd;
        try { cmd = RestoreCommand.Deserialize(await FileCompat.ReadAllTextAsync(cmdPath, ct)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { cmd = null; }
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.DataDir))
        {
            DiscardSeedAndAwaitReseed(job.Id);
            EventSink.Warn($"任务 {job.Id} 的恢复命令文件损坏，已清理种子目录，等待主节点重新推送");
            return false;
        }

        // 主侧正在推送：此刻清理或恢复都会与推送并发（残缺目录 + 命令文件会被当成完整种子拷入）。
        // 标记停留超过「两倍基础备份超时」视为中断的残留，按无标记处理
        if (PushInProgress(st, s))
        {
            lock (_lock) st.Status.Lag = "种子正在从主节点推送，等待推送完成";
            return false;
        }

        PgStandbyView local;
        try { local = await ReadLocalStandbyViewAsync(s, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { local = new PgStandbyView(false, "", null, null, null); }
        DateTime? lastStreaming;
        lock (_lock) lastStreaming = st.LastStreamingSeenUtc;
        var recentlyStreaming = lastStreaming is { } t && DateTime.UtcNow - t < RecentStreamingWindow;
        if (!cmd.Force && local.InRecovery && (PgReplicationLogic.IsReceiving(local.ReceiverStatus) || recentlyStreaming))
        {
            // 守护：本机是健康流备时陈旧种子必须整套清掉——只删命令文件会把几百 GB 的种子数据永久留在备盘，
            // 且下次服务重启会无条件恢复它，把正在流复制的副本推倒重灌。
            // 「健康」只认连上在收（streaming/catchup）或最近 streaming 过：卡住的备库接收器每 5s 重连，
            // 重连瞬间有一行 startup，把它当健康会把正要用来救它的种子清掉
            TryDeleteDirectoryQuiet(seedDir);
            TryDeleteFileQuiet(Path.Combine(ResolveStandbyDataDir(s, cmd) ?? cmd.DataDir, SeedAppliedMarker));
            EventSink.Info($"任务 {job.Id} 已处于流复制状态，忽略并清理过期的种子");
            return false;
        }

        // 上次恢复失败后的退避期：状态保持 Error（备机确实没有可用副本），文案给出重试倒计时
        TimeSpan wait;
        DateTime lastAttempt;
        lock (_lock) { wait = SeedBackoff(st.SeedImportFailures, SeedImportFloor, SeedBackoffCeiling); lastAttempt = st.LastSeedImportUtc; }
        if (DateTime.UtcNow - lastAttempt < wait)
        {
            var left = wait - (DateTime.UtcNow - lastAttempt);
            lock (_lock) st.Status.Lag = $"种子已到达，{DescribeWait(left)} 后重试恢复（上次失败：{Trunc(st.Status.LastError ?? "", 120)}）";
            return false;
        }

        SetStatus(st, "Syncing", lag: cmd.Force ? "完全镜像：开始恢复数据目录…" : "发现种子，开始恢复数据目录…");
        await RestoreFromSeedAsync(job, st, s, cmd, ct);
        return true;
    }

    /// <summary>主侧的推送中标记是否有效（在位且未超时）；顺带维护本机对它的连续观察起点。</summary>
    private bool PushInProgress(JobState st, PgJobSettings s)
    {
        if (!File.Exists(PushingMarkerPath(st.Status.JobId))) { lock (_lock) st.PushingSinceUtc = null; return false; }
        var maxAge = TimeSpan.FromSeconds(2L * s.BackupTimeoutSec + 600);
        lock (_lock)
        {
            st.PushingSinceUtc ??= DateTime.UtcNow;
            return DateTime.UtcNow - st.PushingSinceUtc.Value < maxAge;
        }
    }

    /// <summary>清掉本机种子目录并留「等待全量种子」标记：终止型失败的统一善后（实例可能停着，主侧探测不到，靠标记重推）。</summary>
    private static void DiscardSeedAndAwaitReseed(string jobId)
    {
        TryDeleteDirectoryQuiet(SeedDir(jobId));
        MarkAwaitingReseed(jobId);
    }

    /// <summary>备机自己的 data 目录：任务显式 dataDir → 本机按大版本匹配的服务。主侧命令文件里的 DataDir 不作兜底——
    /// 两机盘符布局不同时它是另一套目录，主库的路径在备机上恰好存在就会把种子恢复到错误的实例目录（那里的 PG_VERSION
    /// 校验照样通过）。解析不出就中止，等人工填 dataDir。</summary>
    private static string? ResolveStandbyDataDir(PgJobSettings s, RestoreCommand cmd)
    {
        if (s.DataDir.Length > 0) return s.DataDir;
        var svc = Instances.PickService(Instances.FindServiceNames(), new PgVersion(cmd.MajorVersion, 0));
        return svc is null ? null : Instances.ProbeDataDir(svc);
    }

    private async Task<PgStandbyView> ReadLocalStandbyViewAsync(PgJobSettings s, CancellationToken ct)
    {
        await using var admin = await OpenLocal(s, ct);
        return await ReadStandbyViewAsync(admin, ct);
    }

    /// <summary>备库观测快照（一次刷新 5 条轻量查询）。</summary>
    private static async Task<PgStandbyView> ReadStandbyViewAsync(PgAdminClient admin, CancellationToken ct)
    {
        var inRecovery = string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase);
        var row = await admin.GetWalReceiverRowAsync(ct);
        return new PgStandbyView(
            inRecovery,
            row is not null && row.TryGetValue("status", out var rs) ? rs : "",
            inRecovery ? await admin.GetLastWalReceiveLsnAsync(ct) : null,
            inRecovery ? await admin.GetLastWalReplayLsnAsync(ct) : null,
            inRecovery ? await admin.GetLastXactReplayTimestampAsync(ct) : null);
    }

    // ---- 种子恢复 ----

    /// <summary>
    /// 用种子重建本机 data 目录并确认流复制建立。失败分两类：
    /// 终止型（命令文件损坏、data 目录解析不出/不存在、旧目录改名失败、种子拷贝出错）→ 清掉本机种子、留「等待全量种子」
    /// 标记，让主侧重推；可重试型（停不了库、起不来库、窗口内没进入恢复态或没 streaming）→ 保留种子与命令文件，退避后重试，
    /// 且 InitialSyncDone 保持 false——备机停在基础备份时点却标成就绪，接管就是以陈旧库对外服务。
    /// 拷贝阶段可重入：data 目录内的标记记着「已拷入的是哪一份种子」（生成时刻）；标记与当前命令文件的生成时刻一致
    /// 才跳过拷贝——主侧重推的新种子必须重新拷入，否则确认一直失败的备机永远在重新确认一份旧数据。
    /// </summary>
    private async Task RestoreFromSeedAsync(SyncJobDefinition job, JobState st, PgJobSettings s, RestoreCommand cmd, CancellationToken ct)
    {
        var jobId = job.Id;
        var seedDir = SeedDir(jobId);
        var ver = new PgVersion(cmd.MajorVersion, 0);
        lock (_lock) st.LastSeedImportUtc = DateTime.UtcNow;
        // 开始用种子重建即回撤就绪：数据目录即将被替换（或上次替换后一直未确认），此前持久化的
        // InitialSyncDone=true（上次成功恢复留下的，服务重启经 NodeStateStore 恢复进内存）不再成立——
        // 停在基础备份时点、确认一直失败的备机会被误判可接管。恢复成功时在流程末尾重新置位
        MarkInitialSyncDone(st, jobId, false);

        try
        {
            // data 目录只认本机解析结果（见 ResolveStandbyDataDir）
            var dataDir = ResolveStandbyDataDir(s, cmd);
            if (dataDir is null)
            {
                DiscardSeedAndAwaitReseed(jobId);
                Fail(st, "种子恢复中止：未能解析本机 data 目录（任务未配置 dataDir，也未枚举到 PostgreSQL 服务）。"
                    + "请在任务 Settings[\"dataDir\"] 显式填写后等待主节点重新推送种子");
                return;
            }
            // 目标必须是一个已存在的目录：从服务 binpath 解析出乱码路径时目录并不存在，照着它新建目录拷入种子，
            // 实例实际使用的仍是原 data 目录——恢复「成功」而本机是仍在运行的可写旧主库
            if (!Directory.Exists(dataDir))
            {
                DiscardSeedAndAwaitReseed(jobId);
                Fail(st, $"种子恢复中止：解析到的 data 目录 {dataDir} 不存在（任务未显式配置 dataDir，从 PostgreSQL 服务 binpath "
                    + "解析出的路径可能有误）。请在任务 Settings[\"dataDir\"] 显式填写后等待主节点重新推送种子");
                return;
            }
            if (!File.Exists(Path.Combine(dataDir, "PG_VERSION")))
            {
                DiscardSeedAndAwaitReseed(jobId);
                Fail(st, $"种子恢复中止：{dataDir} 不是 PostgreSQL data 目录（缺少 PG_VERSION）。请在任务 Settings[\"dataDir\"] 显式填写正确的 data 目录");
                return;
            }

            var svc = Instances.PickService(Instances.FindServiceNames(), ver) ?? cmd.ServiceName;
            var marker = Path.Combine(dataDir, SeedAppliedMarker);
            string? backup = null;

            if (SeedAlreadyCopied(marker, cmd))
            {
                // 拷贝阶段上次已完成（同一份种子）：只补配置并重新确认（上次可能停在「起了但没连上」）
                await WriteStandbyConfigAsync(ver, dataDir, s.EffectivePeerHost, s, CancellationToken.None);
            }
            else
            {
                if (File.Exists(marker)) TryDeleteFileQuiet(marker); // 别的种子留下的标记：这份要重新拷
                // ---- 拷贝阶段 ----
                SetStatus(st, "Syncing", lag: "停止本机 PostgreSQL…");
                var stopErr = await StopInstanceAsync(s, ver, svc, dataDir);
                if (stopErr is not null) { Fail(st, $"种子恢复失败（{stopErr}），稍后重试"); return; }
                EventSink.Info($"任务 {jobId} 本机 PostgreSQL 已停止，准备替换数据目录 {dataDir}");

                // 旧 data 目录改名保留（可回退）。名字加冲突后缀：同秒内两次恢复时 Directory.Move 会抛
                // IOException 把整次恢复打断——幂等重入不允许这种假失败
                backup = dataDir + ".hotha-bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                for (var i = 0; Directory.Exists(backup); i++)
                    backup = dataDir + ".hotha-bak-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + i;
                Dictionary<string, byte[]>? localConfigs = null;
                try
                {
                    Directory.Move(dataDir, backup);
                    // 种子是主库 data 目录的整份拷贝（含主库的 postgresql.conf / pg_hba.conf / postgresql.auto.conf）：
                    // 两机内存、日志目录、放行规则不同，整套覆盖会起不来或写错目录。先从旧目录（现为备份）取出本机配置，
                    // 拷入种子后写回——与 pg_rewind 路径的 RestoreConfigs 同款
                    localConfigs = SnapshotConfigs(backup, null);
                    CopyDirectory(seedDir, dataDir, RestoreCmdFile);
                    RestoreConfigs(dataDir, localConfigs, deleteMissing: false);
                    await FileCompat.WriteAllTextAsync(marker, cmd.CreatedUtc.Ticks.ToString(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 半截拷贝：清掉残缺目录、把备份移回原位，本机回到恢复前的状态（仍可启动原实例）
                    TryDeleteDirectoryQuiet(dataDir);
                    if (backup is not null && Directory.Exists(backup))
                    {
                        try { Directory.Move(backup, dataDir); } catch { /* 移不回去时 data 在 backup 目录里，人工处置 */ }
                    }
                    DiscardSeedAndAwaitReseed(jobId);
                    Fail(st, $"种子恢复失败：拷贝种子到 {dataDir} 出错（{Describe(ex)}）。残缺目录已清理，等待主节点重新推送");
                    return;
                }
                EventSink.Info($"任务 {jobId} 种子拷贝完成（旧数据目录备份于 {backup}）");

                // standby 配置（primary_conninfo 指向对端、复制槽、本机端口）
                await WriteStandbyConfigAsync(ver, dataDir, s.EffectivePeerHost, s, ct);

                SetStatus(st, "Syncing", lag: "启动本机 PostgreSQL…");
                var startErr = await StartInstanceAsync(s, ver, svc, dataDir);
                if (startErr is not null)
                {
                    Fail(st, $"种子恢复失败（{startErr}）。data 已备份至 {backup}；修复后按退避自动重试");
                    return;
                }
            }

            // ---- 确认阶段：进入恢复态且接收器 streaming ----
            SetStatus(st, "Syncing", lag: "等待本机 PostgreSQL 进入恢复态并建立流复制…");
            var verdict = await WaitStandbyStreamingAsync(s, ct);
            if (verdict is not null)
            {
                lock (_lock) st.SeedImportFailures++;
                Fail(st, $"种子恢复未确认：{verdict}。种子与命令文件已保留，将按 1→30 分钟退避重试");
                return;
            }

            // 成功：清标记与两端种子（对端删除失败不影响——主侧以命令文件存在与否判断是否重推，幂等靠本机命令文件已删）
            TryDeleteFileQuiet(marker);
            try { File.Delete(Path.Combine(seedDir, RestoreCmdFile)); } catch { /* 下轮再清 */ }
            try { if (SyncRuntime.Transfer is { } t) await t.DeleteOnPeerAsync(Path.Combine(seedDir, RestoreCmdFile), ct); } catch { /* */ }
            TryDeleteFileQuiet(AwaitReseedMarkerPath(jobId));
            try { Directory.Delete(seedDir, true); } catch { /* */ }
            MarkInitialSyncDone(st, jobId, true);
            lock (_lock) st.SeedImportFailures = 0;
            SetStatus(st, "CaughtUp", lag: backup is null ? "流复制已建立" : $"流复制已建立（旧数据目录备份于 {backup}）");
            EventSink.Info($"任务 {jobId} 种子恢复完成，standby 流复制已建立");
            PruneDataDirBackups(dataDir, s.BackupKeep);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            lock (_lock) st.SeedImportFailures++;
            Fail(st, $"种子恢复失败: {Describe(ex)}");
        }
    }

    /// <summary>等待本机进入恢复态且接收器 streaming。返回 null=成立；否则为未成立的中文原因。</summary>
    private async Task<string?> WaitStandbyStreamingAsync(PgJobSettings s, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + RestoreHandshakeWindow;
        string last = "实例尚未接受连接";
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var view = await ReadLocalStandbyViewAsync(s, ct);
                if (!view.InRecovery)
                    return "实例以可写模式启动（pg_is_in_recovery()=false）——实例使用的可能不是恢复后的 data 目录，"
                        + "或 standby.signal/recovery.conf 未生效。请核对服务 binpath 的 -D 参数与任务 Settings[\"dataDir\"]";
                if (PgReplicationLogic.IsStreaming(view.ReceiverStatus)) return null;
                last = view.ReceiverStatus.Length > 0
                    ? $"接收器状态为 {view.ReceiverStatus}，始终未进入 streaming"
                    : "接收器进程未启动（通常是连不上主库或认证被拒：请检查主库 pg_hba.conf 的 replication 条目、口令、复制槽是否存在于主库）";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = "实例尚未接受连接";
            }
            await Task.Delay(1000, ct);
        }
        return $"{RestoreHandshakeWindow.TotalSeconds:0}s 内未建立流复制：{last}";
    }

    private static void CopyDirectory(string src, string dst, string excludeTop)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            if (Path.GetFileName(f).Equals(excludeTop, StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }
        foreach (var d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)), excludeTop);
    }

    /// <summary>data 目录内的标记与当前命令文件是否指向同一份种子（生成时刻相同）。标记读不出按「不是」处理：
    /// 多拷一次无害，少拷一次会让确认一直失败的备机永远在重新确认一份旧数据。</summary>
    private static bool SeedAlreadyCopied(string marker, RestoreCommand cmd)
    {
        try
        {
            return File.Exists(marker)
                && long.TryParse(File.ReadAllText(marker).Trim(), out var ticks)
                && ticks == cmd.CreatedUtc.Ticks;
        }
        catch { return false; }
    }

    /// <summary>
    /// 按版本写备用配置：PG12+ standby.signal + postgresql.auto.conf；PG10/11 recovery.conf。
    /// 关键点：
    ///  - primary_conninfo 指向对端（pg_basebackup -R 写的是主侧生成时的地址，备机不可达），并带复制槽名 primary_slot_name
    ///    ——备库必须消费复制槽，槽才会随回放前移；没人消费的槽其 restart_lsn 永远停在备份结束处。
    ///  - port 重写为本机配置端口：pg_basebackup/pg_rewind 会把「源库的 port」一并拷进来，沿用源 port 会与新主监听端口冲突。
    ///  - 先剔除旧行（-R/rewind 写入的 primary_conninfo、primary_slot_name、port）再写本机值，重复执行结果一致。
    /// 实测（PG16）：pg_basebackup -R --slot 自己也会在 auto.conf 写 primary_slot_name；10/11 的 recovery.conf 则被这里整份重写。</summary>
    internal static async Task WriteStandbyConfigAsync(PgVersion ver, string dataDir, string primaryHost, PgJobSettings s, CancellationToken ct)
    {
        // 连主库的地址：任务显式配置的 replicationHost/replicationPort 优先（容器 / 端口映射部署），否则用调用方给的地址
        var connInfo = PgConnString.PrimaryConnInfo(s.ReplicationTargetHost == s.EffectivePeerHost ? primaryHost : s.ReplicationTargetHost,
            s.ReplicationTargetPort, s.User, s.Password, "hotha", s.SslMode, s.SslRootCert);
        var slotLine = PgConnString.Gucline("primary_slot_name", s.Slot);
        if (ver.UsesStandbySignal)
        {
            await FileCompat.WriteAllTextAsync(Path.Combine(dataDir, "standby.signal"), "", ct);
            // PG12+ 看到 recovery.conf 会拒绝启动（PG11- 的种子可能带着它）
            TryDeleteFileQuiet(Path.Combine(dataDir, "recovery.conf"));
        }
        else
        {
            // PG10/11：recovery.conf 只接受恢复参数——别的 GUC 写进去备库启动即
            // 「FATAL: unrecognized recovery parameter "port"」（PG11 实测）。primary_conninfo / primary_slot_name / standby_mode 都在这里
            await FileCompat.WriteAllTextAsync(Path.Combine(dataDir, "recovery.conf"),
                $"{connInfo}\n{slotLine}\nstandby_mode = 'on'\n", ct);
        }

        // 监听端口两种版本都写 postgresql.auto.conf：pg_basebackup / pg_rewind 会把「源库的 port」一并拷进来，
        // 本机作为备库时若沿用源 port 会与新主的监听端口冲突（Only one usage of each socket address）。12+ 的复制项也在这里。
        var autoConf = Path.Combine(dataDir, "postgresql.auto.conf");
        var lines = File.Exists(autoConf)
            ? (await FileCompat.ReadAllLinesAsync(autoConf, ct))
                .Where(l => !IsManagedStandbyLine(l))
                .ToList()
            : new List<string>();
        if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0) lines.Add("");
        if (ver.UsesStandbySignal)
        {
            lines.Add(connInfo);
            lines.Add(slotLine);
        }
        lines.Add($"port = {s.Port}");
        await FileCompat.WriteAllLinesAsync(autoConf, lines, ct);
    }

    /// <summary>standby 配置里由本模块管理的行（重写前先剔除）。</summary>
    internal static bool IsManagedStandbyLine(string line)
    {
        var t = line.TrimStart();
        var end = 0;
        while (end < t.Length && !char.IsWhiteSpace(t[end]) && t[end] != '=') end++;
        var name = t[..end];
        return name.Equals("primary_conninfo", StringComparison.OrdinalIgnoreCase)
            || name.Equals("primary_slot_name", StringComparison.OrdinalIgnoreCase)
            || name.Equals("port", StringComparison.OrdinalIgnoreCase);
    }

    // ---- data 目录旧备份的保留策略 ----

    /// <summary>恢复成功并确认流复制后，只保留最近 keep 份旧 data 目录备份（含本次的）。keep=0 不清理。
    /// 删除在后台进行：几十 GB 的目录删除不该卡住监视循环。</summary>
    private void PruneDataDirBackups(string dataDir, int keep)
    {
        if (keep <= 0) return;
        var parent = Path.GetDirectoryName(dataDir);
        if (string.IsNullOrEmpty(parent)) return;
        var prefix = Path.GetFileName(dataDir) + ".hotha-bak-";
        List<string> old;
        try
        {
            var all = Directory.GetDirectories(parent, prefix + "*")
                .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
            old = all.Count > keep ? all.Take(all.Count - keep).ToList() : new List<string>();
        }
        catch { return; }
        if (old.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var d in old)
            {
                TryDeleteDirectoryQuiet(d);
                EventSink.Info($"已清理超出现有保留份数（{keep}）的旧 data 目录备份 {Path.GetFileName(d)}");
            }
        });
    }

    // ---- 备角色只读收敛（IStandbySafeState）----

    /// <summary>
    /// IStandbySafeState：备机角色下校验不过的任务不会被启动，其可写实例由引擎经此入口收敛。与校验期、
    /// StartAsStandbyAsync 同一口径：不是恢复态就把 default_transaction_read_only 置 on——等待种子 / 降级完成期间
    /// 落到本机的写入会在恢复或 pg_rewind 时被无声抹掉。升主时由 PromoteAsync 撤销。失败只告警（引擎不重试）。
    /// </summary>
    public async Task EnterStandbySafeStateAsync(SyncJobDefinition job, CancellationToken ct)
    {
        try
        {
            var s = Settings(job);
            await using var admin = await OpenLocal(s, ct);
            if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase)) return;
            await ConvergeToStandbyReadOnlyAsync(admin, ct);
            EventSink.Warn($"任务 {job.Id} 本机实例不是备库（pg_is_in_recovery()=false），已置为只读：任务校验通过并完成初始数据/降级之前，落到本机的写入会在恢复时丢失");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EventSink.Warn($"任务 {job.Id} 未能把本机实例收敛为只读: {Trunc(Describe(ex), 160)}");
        }
    }

    // ---- 实例启停（Windows 服务优先，未注册服务回退 pg_ctl）----

    /// <summary>停止本机 PG 实例：Windows 服务优先；未注册服务（便携版/控制台实例，无 sc 权限或未安装）
    /// 回退 pg_ctl stop -m fast。pg_ctl 对「本就未运行」返回非零（PID 文件缺失），同样视为已达成停止语义。
    /// 返回 null=成功。</summary>
    private static async Task<string?> StopInstanceAsync(PgJobSettings s, PgVersion ver, string? svc, string dataDir)
    {
        if (svc is not null)
        {
            var err = await Instances.StopAsync(svc);
            if (err is null) return null;
            if (!IsServiceMissing(err)) return err;
        }
        var ctl = PgTools.Find("pg_ctl", s.BinDir, ver.Major);
        if (ctl is null)
            return $"既无 PG Windows 服务（{svc ?? "无"}），也未找到 pg_ctl（BinDir 未配置），无法停止实例";
        var (code, errText) = await PgTools.RunAsync(ctl,
            new[] { "stop", "-D", dataDir, "-m", "fast" }, "", CancellationToken.None, 180, detachOutput: true);
        return code == -1 ? $"pg_ctl stop 失败: {errText}" : null;
    }

    /// <summary>启动本机 PG 实例：Windows 服务优先；未注册服务回退 pg_ctl start -w（就绪探测）。
    /// pg_ctl 走 detach 输出模式——postgres 继承管道写端不关闭，重定向读端会死等 EOF 直到超时
    ///（实测 10min 假超时）；错误详情看 data 目录 server.log。返回 null=成功。</summary>
    private static async Task<string?> StartInstanceAsync(PgJobSettings s, PgVersion ver, string? svc, string dataDir)
    {
        if (svc is not null)
        {
            var err = await Instances.StartAsync(svc);
            if (err is null) return null;
            if (!IsServiceMissing(err)) return err;
        }
        var ctl = PgTools.Find("pg_ctl", s.BinDir, ver.Major);
        if (ctl is null)
            return $"既无 PG Windows 服务（{svc ?? "无"}），也未找到 pg_ctl（BinDir 未配置），无法启动实例";
        var (code, errText) = await PgTools.RunAsync(ctl,
            new[] { "start", "-D", dataDir, "-l", Path.Combine(dataDir, "server.log"), "-w" },
            "", CancellationToken.None, 180, detachOutput: true);
        return code == 0 ? null : $"pg_ctl start 失败（退出码 {code}），详见 {Path.Combine(dataDir, "server.log")}";
    }

    /// <summary>服务控制报错是否属于「服务不存在」（sc 1060）——是则可转 pg_ctl 便携路径。</summary>
    internal static bool IsServiceMissing(string err) =>
        err.Contains("1060") || err.Contains("不存在", StringComparison.Ordinal)
            || err.Contains("not exist", StringComparison.OrdinalIgnoreCase);

    // ---- 复制槽整理（监视循环低频调用，两种角色都走这里，自行按恢复态分流）----

    /// <summary>
    /// 主库：保证复制槽存在、按任务设置写 max_slot_wal_keep_size（13+）、检查闲置槽保留的 WAL；
    /// 备库：本机同名槽没有任何消费者（双机拓扑没有级联备机），闲置只会无谓地保留本机 WAL——清掉。
    /// 每一步都是尽力而为：失败只记一条限频告警，下次调用再试。
    /// </summary>
    private async Task SlotHousekeepingAsync(SyncJobDefinition job, JobState st, CancellationToken ct)
    {
        var s = Settings(job);
        try
        {
            await using var admin = await OpenLocal(s, ct);
            if (string.Equals(await admin.IsInRecoveryAsync(ct), "true", StringComparison.OrdinalIgnoreCase))
            {
                var local = await admin.GetSlotAsync(s.Slot, ct);
                if (local is { Active: false })
                {
                    await admin.DropReplicationSlotAsync(s.Slot, ct);
                    EventSink.Info($"任务 {job.Id}：本机为备库，已删除不再使用的本机复制槽 {s.Slot}（释放其保留的 WAL）");
                }
                return;
            }

            if (await admin.EnsureReplicationSlotAsync(s.Slot, ct))
                EventSink.Warn($"任务 {job.Id}：复制槽 {s.Slot} 曾被服务端判为失效（备机离线期间保留的 WAL 超过 "
                    + "max_slot_wal_keep_size），已删除并重建——备机恢复后无法增量追赶，本机会自动全量重种子");
            await ApplySlotKeepLimitAsync(job, s, admin, ct);
            await CheckSlotRetentionAsync(job, st, s, admin, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_lock)
            {
                if (DateTime.UtcNow - st.LastSlotErrorUtc < EventEmitInterval) return;
                st.LastSlotErrorUtc = DateTime.UtcNow;
            }
            EventSink.Warn($"任务 {job.Id} 复制槽检查未完成：{Trunc(Describe(ex), 160)}（稍后重试）");
        }
    }

    /// <summary>本模块写入的保留上限记在标记文件里：现值等于标记值才认定「是我们写的、可以按新设置调整」，
    /// 否则视为运维自己配置的有限值，予以尊重。</summary>
    internal static string SlotKeepMarkerPath(string jobId) => Path.Combine(ConfigRoot, "pg-slotkeep-" + jobId + ".txt");

    /// <summary>13+：把复制槽保留 WAL 的上限写进服务端配置（ALTER SYSTEM → postgresql.auto.conf + reload，sighup 生效）。
    /// 只在「没人配置过（source=default）」或「现值是本模块上次写的」时才动；任务设置为 -1 时撤销本模块写过的值。</summary>
    private static async Task ApplySlotKeepLimitAsync(SyncJobDefinition job, PgJobSettings s, PgAdminClient admin, CancellationToken ct)
    {
        var ver = admin.Version;
        if (ver is null || !ver.HasMaxSlotWalKeepSize) return;
        var limit = await ResolveKeepLimitMbAsync(s, admin, ct);
        var guc = await admin.GetGucAsync("max_slot_wal_keep_size", ct);
        if (guc is null) return;
        var current = PgSize.SettingToMb(guc.Setting, guc.Unit);
        if (current is null) return;
        var marker = SlotKeepMarkerPath(job.Id);
        var ours = TryReadText(marker)?.Trim() == current.Value.ToString();

        if (limit < 0)
        {
            if (!ours) return;
            await admin.AlterSystemResetAsync("max_slot_wal_keep_size", ct);
            await admin.ReloadAsync(ct);
            TryDeleteFileQuiet(marker);
            EventSink.Warn($"任务 {job.Id}：按任务设置撤销了 max_slot_wal_keep_size（复制槽保留 WAL 不再限制，备机离线期间请关注数据盘）");
            return;
        }
        if (current == limit)
        {
            if (!ours) WriteText(marker, limit.ToString());
            return;
        }
        if (!ours && !guc.Source.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // 运维显式配了别的有限值：不改
            return;
        }
        await admin.AlterSystemSetAsync("max_slot_wal_keep_size", limit.ToString(), ct);
        await admin.ReloadAsync(ct);
        WriteText(marker, limit.ToString());
        EventSink.Info($"任务 {job.Id}：已设置 max_slot_wal_keep_size={PgSize.DescribeMb(limit)}"
            + $"（复制槽闲置时最多保留这么多 WAL，超限后复制槽失效、备机需全量重种子；任务 Settings[\"maxSlotWalKeepSize\"] 可调整）");
    }

    /// <summary>保留上限（MB）：任务设置 → 数据目录所在卷容量（自动取值用）。读不到卷容量按 10GB。</summary>
    private static async Task<long> ResolveKeepLimitMbAsync(PgJobSettings s, PgAdminClient admin, CancellationToken ct)
    {
        var setting = (s.MaxSlotWalKeepSize ?? "").Trim();
        if (setting == "-1") return -1;
        if (PgSize.ParseMb(setting) is { } fixedMb && fixedMb >= 16) return fixedMb;
        var dataDir = s.DataDir.Length > 0 ? s.DataDir : await ResolveLocalDataDirAsync(admin.Version);
        return PgReplicationLogic.ResolveSlotKeepLimitMb(s.MaxSlotWalKeepSize, dataDir is null ? null : DriveSizeBytes(dataDir));
    }

    /// <summary>
    /// 闲置复制槽保留的 WAL 是否超过上限。13+ 由服务端在检查点时使槽失效，这里只告警；
    /// 10~12 服务端没有这个机制——超过上限且槽闲置时直接删除该槽释放 WAL（等效 max_slot_wal_keep_size 的失效语义：
    /// 备机恢复后连不上槽，主侧 reconcile 发现对端未在流复制即重新种子）。</summary>
    private async Task CheckSlotRetentionAsync(SyncJobDefinition job, JobState st, PgJobSettings s, PgAdminClient admin, CancellationToken ct)
    {
        var slot = await admin.GetSlotAsync(s.Slot, ct);
        if (slot is null || slot.Active) return;
        var limit = await ResolveKeepLimitMbAsync(s, admin, ct);
        if (limit < 0) return; // 任务设置不限制：ValidateSettings 已提示风险
        var retained = PgReplicationLogic.RetainedWalMb(slot.RestartLsn, await admin.GetCurrentWalLsnAsync(ct));
        if (retained is null || retained < limit) return;

        var amount = $"复制槽 {s.Slot} 已闲置，保留的 WAL 达 {PgSize.DescribeMb(retained.Value)}（上限 {PgSize.DescribeMb(limit)}）";
        if (admin.Version is { HasMaxSlotWalKeepSize: true })
        {
            EmitWarnThrottled(st, job, amount + "——服务端会在下次检查点使该槽失效，备机恢复后需全量重种子", slotWarning: true);
            return;
        }
        await admin.DropReplicationSlotAsync(s.Slot, ct);
        var msg = amount + $"；PostgreSQL {admin.Version?.Major} 没有 max_slot_wal_keep_size，已删除该闲置复制槽释放 WAL——"
            + "备机恢复后无法增量追赶，主侧会自动全量重种子";
        EventSink.Warn(msg);
        lock (_lock) st.LastSlotWarnUtc = DateTime.UtcNow;
    }

    private static string? TryReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    private static void WriteText(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        catch { /* 标记写不进去只影响下次「是否我们写的」的判断 */ }
    }
}
