using System.Text;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// 备侧种子消费与账号同步：发现种子文件 → 两道防线（待裁决期间不导入；当过主的节点先做 GTID 分叉预检）→
/// 清理冗余种子 → 停清本机复制线程 → 回放应用账号 → 导入业务库 → 按种子坐标/GTID 挂载 → 清理。
/// 应用账号随种子同步的原因：各实例的 mysql 系统库独立初始化，业务库种子只导业务库——主库上先于种子
/// 存在的应用账号在备机不存在，接管后应用经 VIP 登录得到 1045；带 DEFINER 的视图/触发器/存储过程/事件
/// 在备机使用时报 1449（两个版本实机验证：导入本身不报错，错误出现在使用时）。
/// </summary>
public sealed partial class MySqlSyncProvider
{
    /// <summary>备侧见到种子文件后的处理。null=已处理（导入挂载成功，或副本正常只需清理冗余种子，或处于
    /// 退避期不动作）；非 null=本次导入失败的原因（状态已置 Error、事件已发，监视循环按退避重试）。</summary>
    private async Task<string?> HandleSeedFileAsync(JobState st, MySqlAdminClient admin, MySqlJobSettings s, string jobId, CancellationToken ct)
    {
        var seedPath = Path.Combine(SeedDir(), SeedFileName(jobId));
        var usersPath = Path.Combine(SeedDir(), UsersFileName(jobId));
        // 强制标记与种子同在：这份种子是人工裁决（新主完全镜像 = 放弃本机数据）的执行，下面两道防线都不适用
        var forced = File.Exists(ForceMarkerPath(jobId));

        ReplicaStatus? rs = null;
        try { rs = await admin.GetReplicaStatusAsync(ct); }
        catch (MySqlException) { /* 读不到副本状态：按未就绪处理，走导入 */ }

        // 标记已被人工裁决（新主完全镜像）清除：先转成等待重种子，再判断手里的种子能不能用
        ReconcileHoldMarker(st, jobId);

        bool held, clear;
        lock (_lock)
        {
            held = st.HoldReason is not null;
            clear = !held && st.AwaitingReseedReason is null;
        }
        if (held && !forced)
        {
            // 待裁决 / 待比对期间到达的种子一律不导入：分叉前就开始的导出可以在裁决之后才送到，按到达时刻区分不了
            // 「裁决前的陈旧快照」与「裁决后的新快照」；按 mtime 判陈旧又会被两机时钟差误导（本机时钟快 5 分钟
            // 就会把合法种子全删光，永远等不到重种子）。它也解除不了裁决——删除、保持待裁决，等人工裁决后新主重推
            DiscardSeed(seedPath, usersPath);
            EventSink.Warn($"任务 {jobId} 处于待裁决状态，期间到达的种子不导入并已删除（裁决前的数据不能顶掉人工裁决），等待人工裁决后新主重新推送");
            ApplyReplicaObservation(st, rs);
            return null;
        }
        var sourceHost = s.ReplicationSourceHost ?? EffectivePeerHost(s);
        if (clear && rs is { IsHealthy: true } current && PointsTo(current, sourceHost, s.ReplicationSourcePort ?? s.PeerPort))
        {
            // 冗余种子：副本已经正常复制当前对端（主侧判定后状态已恢复）。重灌只会平添一次全量导入。
            // 不看已完成标记：await-check 自动重挂过的节点标记已清、副本却健康，按标记会把好副本整库重灌
            DeleteQuietly(seedPath);
            DeleteQuietly(usersPath);
            DeleteQuietly(ForceMarkerPath(jobId));
            EventSink.Info($"任务 {jobId} 副本复制正常，清理冗余种子文件（不重灌）");
            ApplyReplicaObservation(st, rs);
            return null;
        }

        // 导入是销毁性操作（RESET MASTER + 整库覆盖）：当过主的节点先做分叉预检，证据必须在销毁之前采集
        if (!forced && await RefuseSeedOnDivergenceAsync(st, admin, s, jobId, seedPath, usersPath, ct) is not null)
            return null; // 已进入待裁决、种子已删、状态与事件已落

        TimeSpan wait;
        int attempt;
        lock (_lock)
        {
            if (DateTime.UtcNow - st.LastSeedImportUtc < SeedBackoff(st.SeedImportFailures)) return "退避期内不重试";
            st.LastSeedImportUtc = DateTime.UtcNow;
            attempt = st.SeedImportFailures + 1;
            st.ImportClientStarted = false;
        }
        var stamp = SeedStampOf(seedPath);
        SetStatus(st, "Syncing", lag: $"发现种子文件，开始导入（第 {attempt} 次尝试）…");
        var err = await ImportSeedAndAttachAsync(admin, SyncRuntime.Transfer, s, jobId, seedPath, usersPath, st, ct);
        if (err is null)
        {
            lock (_lock)
            {
                st.SeedImportFailures = 0;
                st.LoadedSeed = null;
                st.SameSeedFailures = 0;
                st.FailingSeed = null;
            }
            // 先解除「待裁决 / 等待重种子」，再落观测：就绪信号来自「两个线程都在跑且无错误」的健康观测，
            // 顺序反了观测会被仍然在位的待裁决标记改写成 Error 并清掉就绪，导入成功却停在「未就绪」
            //（真实引擎 e2e：GTID 分叉 → 新主完全镜像 → 旧主重灌挂载成功，状态却仍是待裁决）。
            // 对人工裁决而言这也是语义上的一次性解除：裁决后的种子到达并导入成功，才重新就绪
            bool wasHeld;
            lock (_lock) wasHeld = st.HoldReason is not null || st.AwaitingReseedReason is not null;
            ClearAwaitingReseed(st);
            ClearHold(st, jobId);
            DeleteQuietly(ForceMarkerPath(jobId)); // 强制种子已消费；留着会让下一份自动种子也被当成人工裁决
            MarkInitialSyncDone(st, jobId);
            await RefreshReplicaStatus(st, admin, ct); // 这一拍不等监视循环：挂载成功即刻就绪
            if (wasHeld)
                EventSink.Info($"任务 {jobId} 待裁决/等待重种子已由到达的种子解除，副本重新就绪");
            return null;
        }

        int failures;
        bool giveUp;
        lock (_lock)
        {
            failures = ++st.SeedImportFailures;
            // 只累计「这份种子灌进去过却没成功」的失败：数据已灌进去、只差挂载的，重试只重挂载，不值得放弃。
            // 工具缺失、导入前的实例准备（停复制线程 / RESET MASTER）失败都是环境问题不是种子的问题，也不累计
            // ——否则每轮都逼主侧重做一次全量导出
            var sameSeed = st.ImportClientStarted && st.LoadedSeed != stamp;
            st.SameSeedFailures = sameSeed && st.FailingSeed == stamp ? st.SameSeedFailures + 1 : (sameSeed ? 1 : 0);
            st.FailingSeed = sameSeed ? stamp : null;
            giveUp = sameSeed && st.SameSeedFailures >= SeedGiveUpFailures;
            if (giveUp) { st.SameSeedFailures = 0; st.FailingSeed = null; }
        }
        wait = SeedBackoff(failures);
        if (giveUp)
        {
            // 主侧见「对端种子未消费」就不重推：这份种子一直导入不了又一直留着，两边会永远僵持。
            // 删除它，主侧下一次 reconcile 见对端无种子就重新导出推送（强制标记保留：主侧重推的仍是那次人工裁决）
            DeleteQuietly(seedPath);
            DeleteQuietly(usersPath);
            SetStatus(st, "Error", err, lag: $"同一份种子连续 {SeedGiveUpFailures} 次导入失败，已删除，等待主侧重新推送");
            EventSink.Error($"任务 {jobId} 同一份种子连续 {SeedGiveUpFailures} 次导入失败，已删除本地种子，等待主侧重新推送: {err}");
            return err;
        }
        SetStatus(st, "Error", err, lag: $"种子导入失败（第 {failures} 次），{DescribeBackoff(wait)}后重试");
        EventSink.Error($"任务 {jobId} 种子导入失败（第 {failures} 次，{DescribeBackoff(wait)}后重试）: {err}");
        return err;
    }

    private static void DiscardSeed(string seedPath, string usersPath)
    {
        DeleteQuietly(seedPath);
        DeleteQuietly(usersPath);
    }

    /// <summary>
    /// 导入前的 GTID 分叉预检。null=可以导入；非 null=已拒绝：进入待裁决、删除种子、状态与事件已落（返回值是原因）。
    /// 只对「当过主」的节点做——基线文件是升主时写的，全新备机没有：它实例里自带的零散事务不是接管窗口的
    /// 本地写入，全量种子照常导入（种子本就是完全镜像）。位点模式没有 GTID 全集可比，由种子坐标的语义负责（已另行告警）。
    /// 判据与 ResolveDemotionAsync 一致：本机有「基线之后新增、新主没有」的事务即分叉；新主连不上则先挂起等它可达
    ///（挂起后由监视循环重试裁决，届时无分叉会直接挂载、不再需要这份种子）。
    /// </summary>
    private async Task<string?> RefuseSeedOnDivergenceAsync(
        JobState st, MySqlAdminClient admin, MySqlJobSettings s, string jobId, string seedPath, string usersPath, CancellationToken ct)
    {
        string? baseline = null;
        var baselinePath = GtidBaselinePath(jobId);
        if (!File.Exists(baselinePath) || !await admin.IsGtidEnabledAsync(ct)) return null;
        try { baseline = (await FileCompat.ReadAllTextAsync(baselinePath, ct)).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 基线读不出来就不做豁免：宁可多报一次分叉，不可漏报
        }

        string newPrimarySet;
        var localSet = "";
        var newPrimary = EffectivePeerHost(s);
        try
        {
            await using var peer = await MySqlAdminClient.OpenAsync(newPrimary, s.PeerPort, s.AdminUser, s.RootPassword, ct);
            newPrimarySet = await peer.GetGtidExecutedAsync(ct);
            localSet = await admin.GetGtidExecutedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reason = $"新主 {newPrimary}:{s.PeerPort} 的 MySQL 暂不可达（{DescribeException(ex)}），导入种子前无法比对本机数据，"
                + "暂不导入；本机已保持只读，新主可达后自动继续";
            EnterHold(st, jobId, reason, HoldKindAwaitCheck, newPrimary);
            lock (_lock) st.Role = NodeRole.Standby;
            DiscardSeed(seedPath, usersPath);
            SetStatus(st, "Idle", lag: reason);
            EventSink.Warn($"任务 {jobId} {reason}");
            return reason;
        }

        var localOnly = LocalOnlySinceBaseline(localSet, newPrimarySet, baseline);
        if (localOnly.Count == 0) return null;

        var divergence = "导入种子前检测到数据分叉：本机存在新主没有的事务（GTID " + SqlText.DescribeGtidDifference(localOnly) + "），"
            + "多为「本机宕机前已提交、尚未送达对端」或「对端接管后仍有写入落到本机」。导入种子会 RESET MASTER 并整库覆盖，"
            + "这部分写入将无法找回，已拒绝导入；本机保持只读且未挂载复制，等待人工裁决："
            + "① 保留本机数据——停掉对端后在本机执行「选择数据源」（对端数据将被本机覆盖）；"
            + "② 放弃本机这部分写入——在新主对该任务执行「完全镜像」（本机数据将被新主全量覆盖）。裁决前新主不会自动重种子。";
        EnterHold(st, jobId, divergence, HoldKindDiverged, newPrimary);
        lock (_lock) st.Role = NodeRole.Standby;
        DiscardSeed(seedPath, usersPath);
        return Fail(st, divergence); // ERROR 事件 + 状态 Error
    }

    private static SeedStamp SeedStampOf(string path)
    {
        var fi = new FileInfo(path);
        return new SeedStamp(fi.Length, fi.LastWriteTimeUtc);
    }

    /// <summary>导入种子并挂载复制（备侧）。seedPath 是主侧推送落地的双端约定路径：本地存在直接消费；
    /// 缺失且传输通道可用时从对端拉取兜底。账号文件在业务库之前回放。挂载失败后的重试对同一份种子
    /// 只重挂载、不再清库重灌（LoadedSeed 记着已导入的文件身份）。完成后清理两端种子。</summary>
    private async Task<string?> ImportSeedAndAttachAsync(
        MySqlAdminClient admin, ISyncTransfer? transfer, MySqlJobSettings s, string jobId, string seedPath, string usersPath,
        JobState st, CancellationToken ct)
    {
        var client = MySqlTools.Locate(s.BinDir, "mysql");
        if (client is null) return MissingTool("mysql", s.BinDir);

        // 1) 种子就位：主节点推送直写本机约定路径，直接消费；仅本地缺失时从对端拉取兜底
        var localDump = Path.Combine(SeedDir(), SeedFileName(jobId));
        if (!File.Exists(localDump))
        {
            if (transfer is null)
                return "本地无种子文件，且跨节点传输通道未就绪，无法从主节点拉取";
            EventSink.Info($"任务 {jobId} 从主节点拉取种子文件…");
            Directory.CreateDirectory(SeedDir());
            using (var src = await transfer.OpenReadFromPeerAsync(seedPath, ct))
            using (var dst = File.Create(localDump))
                await src.CopyToAsync(dst, 81920, ct); // net48 无 CopyToAsync(Stream, ct) 重载，81920=两轨缺省缓冲
            // 账号文件要和这份种子一起回放：本地也没有就一并拉取（主侧已清理则拉不到，按无账号文件处理）
            if (!File.Exists(usersPath))
            {
                try
                {
                    using var userSrc = await transfer.OpenReadFromPeerAsync(usersPath, ct);
                    using var userDst = File.Create(usersPath);
                    await userSrc.CopyToAsync(userDst, 81920, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* 对端已无账号文件 */ }
            }
        }

        // 2) 解析 dump 头：坐标
        string head;
        using (var fs = File.OpenRead(localDump))
        using (var sr = new StreamReader(fs))
        {
            var buf = new char[64 * 1024];
            var n = await sr.ReadAsync(buf, ct);
            head = new string(buf, 0, n); // net48 无 RuntimeHelpers.GetSubArray，char[] 不能用 [..n] 切片
        }
        var coords = SqlText.ParseDumpCoordinates(head);
        var gtidOn = await admin.IsGtidEnabledAsync(ct);
        if (!gtidOn && coords is null)
            return "种子文件缺少复制坐标且本机未开启 GTID，无法挂载复制";

        var stamp = SeedStampOf(localDump);
        bool needImport;
        lock (_lock) needImport = st.LoadedSeed != stamp;

        // 3) 导入（临时开写）。先停清本机复制线程：自动重种子最常见的触发形态是「SQL 线程带错停止、IO 线程
        //    还在跑」，线程没停时 RESET MASTER 会被服务端拒绝、dump 内的 SET gtid_purged 也会因 gtid_executed
        //    非空报错；更不能让复制线程在导入期间继续往本机灌数据。GTID 模式再清空本机 gtid_executed，容许
        //    dump 内 SET gtid_purged 执行
        await admin.ExecuteAsync(SqlText.SetReadOnly(false), ct);
        try
        {
            if (needImport)
            {
                await StopAndResetReplicaAsync(admin, ct);
                if (gtidOn)
                {
                    var resetErr = await ClearGtidHistoryAsync(admin, jobId, ct);
                    if (resetErr is not null) return resetErr;
                }
                await ReplayUserAccountsAsync(admin, usersPath, transfer, s, jobId, ct);
                var args = SqlText.BuildImportArgs(s.Host, s.Port, s.AdminUser);
                lock (_lock) st.ImportClientStarted = true;
                var (code, err) = await MySqlTools.RunAsync(client, args, s.RootPassword, localDump, ct, s.SeedTimeoutSec);
                if (code != 0)
                    return $"种子导入失败（退出码 {code}）: {SqlText.DescribeClientError(err)}"; // stderr 带出错语句片段，可能含数据：只报错误号与行号
                lock (_lock) st.LoadedSeed = stamp;
            }
        }
        finally
        {
            try { await admin.ExecuteAsync(SqlText.SetReadOnly(true), ct); }
            catch (MySqlException) { /* 恢复只读失败会在监视循环暴露 */ }
        }

        // 4) 挂载复制并确认两个线程都起来
        var attachErr = await AttachReplicationAsync(admin, s, EffectivePeerHost(s), ct, coords);
        if (attachErr is not null) return attachErr;
        var waitErr = await WaitReplicaHealthyAsync(admin, ReplicaHandshakeWindow, ct);
        if (waitErr is not null) return waitErr;

        // 5) 消费完毕：清两端种子（失败不阻断，下次幂等重导）
        if (transfer is not null) { try { await transfer.DeleteOnPeerAsync(seedPath, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { /* 对端清理尽力而为 */ } }
        DeleteQuietly(localDump);
        EventSink.Info($"任务 {jobId} 种子导入完成，复制已挂载");
        var note = PersistStandbyReadOnlyAsync(admin, s, ct);
        if (!string.IsNullOrEmpty(note)) AppendNotes(st, new List<string> { note! });
        return null;
    }

    /// <summary>清空本机 binlog 与 GTID 执行历史（备机重灌前的状态归零；8.4+ 用 RESET BINARY LOGS AND GTIDS，
    /// 8.0/5.7 用 RESET MASTER）。本机 UUID 的事务序号随之从 1 重排，分叉检测的基线快照必须一并作废，
    /// 否则旧的「本机 1-5」会把重灌后新写的 1-5 当成历史事务放过。
    /// 返回 null=成功；非 null=失败原因（带错误号）。失败不吞：清不掉 gtid_executed，dump 里的
    /// SET @@GLOBAL.gtid_purged 必然报错，客户端的退出码只会掩盖真正的原因。</summary>
    private async Task<string?> ClearGtidHistoryAsync(MySqlAdminClient admin, string jobId, CancellationToken ct)
    {
        var preferred = admin.Version.PrefersBinaryLogStatus ? "RESET BINARY LOGS AND GTIDS" : "RESET MASTER";
        var fallback = admin.Version.PrefersBinaryLogStatus ? "RESET MASTER" : "RESET BINARY LOGS AND GTIDS";
        try { await admin.ExecuteWithFallbackAsync(preferred, fallback, ct); }
        catch (MySqlException ex)
        {
            return $"重置本机 GTID 历史失败（{preferred}，错误号 {ex.Number}）: {DescribeMySqlError(ex)}。"
                + "复制线程未完全停止时服务端会拒绝该操作，将按退避重试";
        }
        DeleteQuietly(GtidBaselinePath(jobId));
        return null;
    }

    private static async Task<List<string>> ListUserDatabasesAsync(MySqlAdminClient admin, CancellationToken ct)
    {
        var rows = await admin.QueryRowsAsync("SHOW DATABASES", ct);
        var names = rows.Select(r => SqlText.Get(r, "Database", "Database") ?? "").Where(x => x.Length > 0);
        return SqlText.FilterUserDatabases(names).ToList();
    }

    // ---- 应用账号导出 / 回放 ----

    /// <summary>
    /// 导出主库的业务账号（SHOW CREATE USER + SHOW GRANTS）成一行一条语句的文件。
    /// 排除内置系统账号与 HotHA 自管账号（复制账号、管理员账号——两端由任务配置各自保证一致，覆盖管理员
    /// 账号会让备机失去自己的管理入口）。文件含口令哈希：只落本机临时目录，推送后即删，内容绝不进日志/事件。
    /// 语法差异（实机验证 5.7.44 / 8.0.46）：5.7 的 SHOW CREATE USER 用单引号账号、无口令管理子句，
    /// 8.0 用反引号、带 PASSWORD HISTORY 等子句。两种输出都以 CREATE USER 开头且单行，拆出账号字面量后
    /// 分别改写成 CREATE USER IF NOT EXISTS 与 ALTER USER（5.7 起都支持）。顺序：先全部建号、后全部授权
    /// ——8.0 的角色授权 GRANT `role`@`%` TO … 要求角色已存在。导出时的会话 sql_mode 写进文件头，
    /// 回放端照设：口令哈希字面量的转义形态取决于 NO_BACKSLASH_ESCAPES，两端模式必须一致才能原样执行。
    /// 空口令的普通账号补一条空口令设置：5.7 实测只按 SHOW CREATE USER 的形态回放会把它标成
    /// password_expired=Y（登录被拒）；角色/已锁定/已过期的账号不补（补了会把角色解锁，8.0 实测）。
    /// 返回 (导出账号数, 给用户的告警文案或 null)。
    /// </summary>
    private static async Task<(int Count, string? Warn)> ExportUserAccountsAsync(
        MySqlAdminClient admin, MySqlJobSettings s, string path, CancellationToken ct)
    {
        List<MySqlRow> rows;
        try
        {
            rows = await admin.QueryRowsAsync(
                "SELECT user, host, plugin, authentication_string, account_locked, password_expired FROM mysql.user ORDER BY user, host", ct);
        }
        catch (MySqlException ex)
        {
            return (0, $"应用账号导出失败（读取 mysql.user 被拒，错误号 {ex.Number}）——接管后应用账号需手工在备库同步");
        }

        var sqlMode = "";
        try { sqlMode = await admin.GetSessionSqlModeAsync(ct); }
        catch (MySqlException) { /* 读不到就按回放端默认模式 */ }

        var creates = new List<string>();
        var grants = new List<string>();
        var skipped = new List<string>();
        var count = 0;
        foreach (var row in rows)
        {
            var user = SqlText.Get(row, "user", "User") ?? "";
            var host = SqlText.Get(row, "host", "Host") ?? "";
            if (user.Length == 0 || SqlText.IsExcludedAccount(user, s.User) || SqlText.IsExcludedAccount(user, s.AdminUser)) continue;
            var account = SqlText.QuoteAccount(user, host);
            try
            {
                var createRow = await admin.QuerySingleRowAsync($"SHOW CREATE USER {account}", ct);
                var createText = createRow?.Values.FirstOrDefault();
                if (createText is null || createText.Contains('\n')
                    || !SqlText.TrySplitCreateUserText(createText, out var accountLiteral, out var rest))
                {
                    skipped.Add($"{user}@{host}");
                    continue;
                }
                creates.Add($"CREATE USER IF NOT EXISTS {accountLiteral}");
                if (rest.Length > 0) creates.Add($"ALTER USER {accountLiteral} {rest}");
                var plugin = SqlText.Get(row, "plugin", "Plugin") ?? "";
                var emptyPassword = SqlText.Get(row, "authentication_string", "Authentication_string") is null;
                var lockedOrExpired = IsYes(row, "account_locked") || IsYes(row, "password_expired");
                if (emptyPassword && !lockedOrExpired && plugin.Length > 0)
                    creates.Add($"ALTER USER {accountLiteral} IDENTIFIED WITH {SqlText.EscapeLiteral(plugin)} BY ''");
                foreach (var g in await admin.QueryRowsAsync($"SHOW GRANTS FOR {account}", ct))
                {
                    var grant = g.Values.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(grant)) grants.Add(grant.Trim().TrimEnd(';'));
                }
                count++;
            }
            catch (MySqlException ex)
            {
                skipped.Add($"{user}@{host}（错误号 {ex.Number}）");
            }
        }

        var lines = new List<string>
        {
            "-- HotHA MySQL 业务账号快照：主库导出，备库在导入业务库之前回放",
            "SET SESSION sql_mode=" + SqlText.EscapeLiteral(sqlMode),
        };
        lines.AddRange(creates);
        lines.AddRange(grants);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));

        return (count, skipped.Count == 0 ? null
            : $"应用账号导出时有 {skipped.Count} 个账号被跳过（{string.Join("、", skipped.Take(5))}），如业务使用这些账号需手工在备库创建");
    }

    private static bool IsYes(MySqlRow row, string column) =>
        string.Equals(SqlText.Get(row, column, column)?.Trim(), "Y", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex AccountInStatement = new("[`']([^`']+)[`']@[`']([^`']+)[`']", RegexOptions.Compiled);

    /// <summary>日志里标识账号用 user@host——只含账号名，不含语句里的口令哈希。</summary>
    private static string DescribeAccountOf(string statement)
    {
        var m = AccountInStatement.Match(statement);
        return m.Success ? $"{m.Groups[1].Value}@{m.Groups[2].Value}" : "某账号";
    }

    /// <summary>备库回放账号文件（逐条执行、单条失败不阻断其余账号，错误只报账号名与错误号——MySQL 的语法错
    /// 误消息会回显出错点附近的语句原文，可能带出口令哈希）。在 sql_log_bin=0 下执行：账号是本机状态，
    /// 不进 binlog。回放后删除两端账号文件（含口令哈希，不留在磁盘上）。</summary>
    private async Task ReplayUserAccountsAsync(
        MySqlAdminClient admin, string usersPath, ISyncTransfer? transfer, MySqlJobSettings s, string jobId, CancellationToken ct)
    {
        if (!File.Exists(usersPath)) return;
        try
        {
            string[] lines;
            try { lines = File.ReadAllLines(usersPath, Encoding.UTF8); }
            catch (IOException) { return; }

            await SuppressBinlogAsync(admin, ct);
            var ok = 0;
            var failures = new List<string>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)) continue;
                try { await admin.ExecuteAsync(line, ct); ok++; }
                catch (MySqlException ex) { failures.Add($"{DescribeAccountOf(line)}（错误号 {ex.Number}）"); }
            }
            try { await admin.ExecuteAsync("FLUSH PRIVILEGES", ct); }
            catch (MySqlException) { /* 授权表重载失败：下一条账号语句会自动重载 */ }

            EventSink.Info($"任务 {jobId} 应用账号回放完成：{ok} 条语句成功，{failures.Count} 条失败");
            if (failures.Count > 0)
                EventSink.Warn($"任务 {jobId} 以下账号的语句未能在备库执行，如业务使用需手工处理: {string.Join("、", failures.Take(10))}");
        }
        finally
        {
            DeleteQuietly(usersPath);
            if (transfer is not null)
            {
                try { await transfer.DeleteOnPeerAsync(Path.Combine(SeedDir(), UsersFileName(jobId)), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* 对端清理尽力而为 */ }
            }
        }
    }
}
