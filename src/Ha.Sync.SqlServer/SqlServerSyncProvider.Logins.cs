using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Sync.SqlServer;

/// <summary>服务器级登录名同步（C17；规则与限制见 LoginSync 类注释）。</summary>
public sealed partial class SqlServerSyncProvider
{
    /// <summary>
    /// 把主侧登录名同步到对端 master：对端没有的 CREATE；同名同 SID 的比对密码哈希/禁用态/默认库/默认语言，不同则 ALTER；
    /// 同名异 SID 记冲突跳过并告警。sa 永不改口令；主库已删的登录名不在对端自动 DROP，只报数量。
    /// 密码哈希只进对端 SQL 连接，不落盘不进日志；事件与状态里只出现登录名与引擎错误号。
    /// 对端现状分两次查（先 SID 映射、再明细）：明细查不到时按「对端已有一致登录名」跳过，不凭空 ALTER。
    /// </summary>
    private static async Task<LoginSync.Result> ApplyLoginsToPeerAsync(
        SyncJobDefinition job, string instance, string localTarget, string localCs, string peerHost, CancellationToken ct)
    {
        var peerDs = ConnString.PeerDataSource(peerHost, instance);
        var peerTarget = "对端实例 " + peerDs;
        var peerCs = ConnString.Build(peerDs, PasswordOf(job), 5,
            user: Cfg(job, SettingsKeys.SqlUser, "sa"),
            encrypt: Cfg(job, SettingsKeys.Encrypt, "Optional"),
            trustServerCertificate: !Cfg(job, SettingsKeys.TrustServerCertificate, "true").Trim().Equals("false", StringComparison.OrdinalIgnoreCase));

        var rows = await Sql.QueryAsync(localTarget, localCs, LoginSync.SelectLoginsSql, ct).ConfigureAwait(false);
        var logins = new List<LoginSync.LoginInfo>();
        var unscriptable = 0;
        foreach (var row in rows)
        {
            var info = LoginSync.FromRow(row);
            if (info is null) unscriptable++;
            else logins.Add(info);
        }

        var names = logins.Select(l => l.Name).ToList();
        var existingSids = names.Count > 0
            ? LoginSync.ParseSidMap(await Sql.QueryAsync(peerTarget, peerCs,
                LoginSync.BuildSelectExistingSidsSql(names), ct).ConfigureAwait(false))
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var peerStates = names.Count > 0
            ? LoginSync.ParsePeerLoginStates(await Sql.QueryAsync(peerTarget, peerCs,
                LoginSync.BuildSelectPeerLoginStatesSql(names), ct).ConfigureAwait(false))
            : new Dictionary<string, LoginSync.PeerLoginState>(StringComparer.OrdinalIgnoreCase);

        var created = 0;
        var updated = 0;
        var skipped = 0;
        var conflicts = 0;
        var failed = unscriptable;
        var transient = 0;
        string? firstError = unscriptable > 0 ? "存在不可脚本化的登录名（SID/密码哈希缺失）" : null;
        foreach (var login in logins)
        {
            ct.ThrowIfCancellationRequested();
            if (!existingSids.TryGetValue(login.Name, out var peerSid))
            {
                try
                {
                    await Sql.ExecAsync(peerTarget, peerCs, LoginSync.BuildCreateLoginSql(login), ct).ConfigureAwait(false);
                    created++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    if (ex is not SqlServerError sqlError || !LoginSync.IsEnvironmentLimit(sqlError)) transient++;
                    firstError ??= $"{login.Name}: {SafeMessage(ex)}";
                }
                continue;
            }
            if (!string.Equals(peerSid, login.SidHex, StringComparison.OrdinalIgnoreCase))
            {
                conflicts++; // 同名异 SID：不自动 DROP/ALTER（破坏性操作留人工），告警披露
                continue;
            }
            if (LoginSync.IsSa(login.Name) || !peerStates.TryGetValue(login.Name, out var peer))
            {
                skipped++; // sa 永不动对端口令；对端明细查不到时不凭空 ALTER
                continue;
            }
            List<string> alters;
            try { alters = LoginSync.BuildAlterLoginSql(login, peer); }
            catch (SqlServerError ex)
            {
                failed++;
                firstError ??= $"{login.Name}: {ex.Message}";
                continue;
            }
            if (alters.Count == 0)
            {
                skipped++; // 对端已一致
                continue;
            }
            try
            {
                foreach (var sql in alters)
                    await Sql.ExecAsync(peerTarget, peerCs, sql, ct).ConfigureAwait(false);
                updated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                if (ex is not SqlServerError sqlError || !LoginSync.IsEnvironmentLimit(sqlError)) transient++;
                firstError ??= $"{login.Name}: {SafeMessage(ex)}";
            }
        }

        var peerExtra = 0;
        try
        {
            var peerNames = (await Sql.QueryAsync(peerTarget, peerCs, LoginSync.SelectPeerLoginNamesSql, ct).ConfigureAwait(false))
                .Select(r => r.TryGetValue("name", out var n) ? n ?? "" : "")
                .Where(n => n.Length > 0);
            peerExtra = peerNames.Count(n => !logins.Any(l => string.Equals(l.Name, n, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            peerExtra = 0; // 查不到对端全集：不做「对端多出」的披露
        }

        var result = new LoginSync.Result(created, skipped, conflicts, failed, firstError, updated, peerExtra, transient);
        if (result.HasProblems)
            EventSink.Warn($"任务 [{job.Name}] 登录名同步存在冲突/失败（接管后相关登录名可能与主库不一致，需人工处理）: {result.Summary}");
        return result;
    }

    /// <summary>
    /// 主循环登录名再同步（C17）：指纹（数量+最后修改时间）与上次一致则跳过（只查主库一次，开销可忽略）；
    /// 有变化才向对端重放。结果与对端一致（或只剩已披露的环境限制）才推进指纹——否则只要有一个对端建不出来的
    /// Windows 主体，就会每个周期全量重放一遍并对每个任务重复告警。失败只告警不阻断日志链。
    /// </summary>
    private async Task TrySyncLoginsIfChangedAsync(
        SyncJobDefinition job, JobRuntime rt, string target, string cs, CancellationToken ct)
    {
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var peerHost = ResolvePeerHost(job);
        lock (_gate) rt.LastLoginSyncUtc = DateTime.UtcNow; // 尝试即记时间（无论成败），防失败热重试
        if (string.IsNullOrWhiteSpace(peerHost))
        {
            EventSink.Warn($"任务 [{job.Name}] 登录名再同步跳过：无法确定对端地址（PeerHost/PeerAddress 均空）");
            return;
        }
        try
        {
            var fingerprint = await Sql.ScalarAsync(target, cs, LoginSync.SelectFingerprintSql, ct).ConfigureAwait(false);
            string last;
            lock (_gate) last = rt.LastLoginFingerprint;
            if (fingerprint.Length > 0 && fingerprint == last)
                return; // 登录名集合无变化
            var result = await ApplyLoginsToPeerAsync(job, instance, target, cs, peerHost!, ct).ConfigureAwait(false);
            if (result.Converged)
            {
                lock (_gate) rt.LastLoginFingerprint = fingerprint;
                if (result.Updated > 0)
                    EventSink.Warn($"任务 [{job.Name}] 主库登录名有变更，已同步到对端：{result.Summary}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EventSink.Warn($"任务 [{job.Name}] 登录名再同步失败（登录名可能滞后于主库，接管前请检查）: {SafeMessage(ex)}");
        }
    }
}
