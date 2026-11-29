using System.Data;
using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>一次管理连接的目标与凭据（含密码：不得写入日志/状态/异常）。</summary>
internal sealed record PgConnSettings(string Host, int Port, string User, string Password,
    string? SslMode = null, string? SslRootCert = null)
{
    /// <summary>Npgsql 管理连接串。</summary>
    public string ConnString => PgConnString.Build(Host, Port, User, Password, 5, SslMode, SslRootCert);

    /// <summary>不泄露口令的描述（日志/状态文案用）。</summary>
    public string Describe => $"{Host}:{Port}";
}

/// <summary>复制槽快照（pg_replication_slots 一行）。walStatus 仅 13+ 有（reserved/extended/unreserved/lost）。</summary>
internal sealed record PgSlotInfo(bool Active, string RestartLsn, string WalStatus);

/// <summary>pg_settings 一行：setting 按 unit 计量；source=default 表示没人配置过（取编译期缺省）。</summary>
internal sealed record PgGuc(string Setting, string Unit, string Source);

/// <summary>
/// PostgreSQL 管理会话封装（Npgsql）：连接、版本探测、复制槽、复制状态、配置、提升、LSN 查询。
/// 失败条件：连不上抛 NpgsqlException/PostgresException，调用方负责转可读中文错误。
/// 安全约束：密码只进连接串与 PGPASSWORD 环境变量，绝不写入日志与异常消息；
/// 拼入 SQL 的槽名先过 PgIdent.Validate 白名单。
/// 测试注入：OpenOverride 接管「建立连接」（离线测试用假实例解释 SQL），ScalarOverride/RowsOverride 接管执行。
/// </summary>
internal sealed class PgAdminClient : IAsyncDisposable, IDisposable
{
    private readonly string _connString;
    private NpgsqlConnection? _conn;

    public PgVersion? Version { get; internal set; }

    /// <summary>测试注入点：非 null 时所有 OpenAsync 交给它（生产恒为 null）。</summary>
    internal static Func<PgConnSettings, CancellationToken, Task<PgAdminClient>>? OpenOverride;

    internal Func<string, CancellationToken, Task<object?>>? ScalarOverride;
    internal Func<string, CancellationToken, Task<List<Dictionary<string, string>>?>>? RowsOverride;

    internal PgAdminClient(string connString, PgVersion? version = null)
    {
        _connString = connString;
        Version = version;
    }

    /// <summary>建一个只解释 SQL 的假会话（离线测试）：不建真实连接。</summary>
    internal static PgAdminClient CreateForTests(string? versionText,
        Func<string, CancellationToken, Task<object?>> scalar,
        Func<string, CancellationToken, Task<List<Dictionary<string, string>>?>> rows)
    {
        var c = new PgAdminClient("Host=fake", PgVersion.Parse(versionText))
        {
            ScalarOverride = scalar,
            RowsOverride = rows,
        };
        return c;
    }

    /// <summary>建立管理连接（Database=postgres）并探测版本；版本不可解析时 Version=null 继续工作（校验层会拦截）。</summary>
    public static async Task<PgAdminClient> OpenAsync(PgConnSettings cs, CancellationToken ct)
    {
        if (OpenOverride is not null) return await OpenOverride(cs, ct);
        var client = new PgAdminClient(cs.ConnString);
        await client.EnsureOpenAsync(ct);
        try { client.Version = PgVersion.Parse(await client.ExecuteScalarAsync("SELECT version()", ct)); }
        catch (PostgresException) { client.Version = null; /* 语句执行了但服务端报错：不阻断管理会话 */ }
        catch (NpgsqlException)
        {
            // 连接级失败：换一条新连接重试一次——吞掉它会让会话停在「已断开」状态，后续每条语句都报 Connection is not open
            await client.ReconnectAsync(ct);
            try { client.Version = PgVersion.Parse(await client.ExecuteScalarAsync("SELECT version()", ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { client.Version = null; }
        }
        return client;
    }

    /// <summary>保证连接可用：没建过或已断开（数据库重启、连接被对端关闭）就重连。</summary>
    public async Task EnsureOpenAsync(CancellationToken ct)
    {
        if (_conn is { State: ConnectionState.Open }) return;
        await ReconnectAsync(ct);
    }

    private async Task ReconnectAsync(CancellationToken ct)
    {
        if (_conn is not null)
        {
            try { await _conn.DisposeAsync(); } catch { /* 已断开 */ }
            _conn = null;
        }
        _conn = new NpgsqlConnection(_connString);
        await _conn.OpenAsync(ct);
    }

    private NpgsqlCommand Cmd(string sql, TimeSpan? commandTimeout)
    {
        // Npgsql 8（net4x 轨）的 NpgsqlCommand 未实现 IAsyncDisposable，两轨统一同步释放
        var cmd = new NpgsqlCommand(sql, _conn!);
        if (commandTimeout is { } t) cmd.CommandTimeout = (int)Math.Ceiling(t.TotalSeconds);
        return cmd;
    }

    private async Task<object?> ExecScalar(string sql, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        using var cmd = Cmd(sql, null);
        return await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<string?> ExecuteScalarAsync(string sql, CancellationToken ct)
    {
        if (ScalarOverride is not null) return (await ScalarOverride(sql, ct))?.ToString();
        return (await ExecScalar(sql, ct))?.ToString();
    }

    /// <summary>带命令级超时的标量查询：用于本身会阻塞的语句（pg_promote(wait:=true) 最长等 wait_seconds）。</summary>
    public async Task<string?> ExecuteScalarAsync(string sql, TimeSpan commandTimeout, CancellationToken ct)
    {
        if (ScalarOverride is not null) return (await ScalarOverride(sql, ct))?.ToString();
        await EnsureOpenAsync(ct);
        using var cmd = Cmd(sql, commandTimeout);
        return (await cmd.ExecuteScalarAsync(ct))?.ToString();
    }

    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        if (ScalarOverride is not null) { await ScalarOverride(sql, ct); return; }
        await EnsureOpenAsync(ct);
        using var cmd = Cmd(sql, null);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<Dictionary<string, string>>> ExecRows(string sql, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        using var cmd = Cmd(sql, null);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, string>>();
        while (await reader.ReadAsync(ct))
            rows.Add(ReadRow(reader));
        return rows;
    }

    private static Dictionary<string, string> ReadRow(NpgsqlDataReader reader)
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
            row[reader.GetName(i)] = reader.IsDBNull(i) ? "" : RenderCell(reader.GetValue(i));
        return row;
    }

    /// <summary>结果集单元格 → 文本。数组列（如 pg_hba_file_rules.database 的 text[]）Npgsql 给的是 string[]，
    /// 直接 ToString() 得到的是类型名而不是内容——按 PostgreSQL 的文本形态输出成 {a,b}。</summary>
    internal static string RenderCell(object? value) =>
        value is null ? ""
        : value is string s ? s
        : value is Array arr ? "{" + string.Join(",", arr.Cast<object?>().Select(x => x?.ToString() ?? "")) + "}"
        : value.ToString() ?? "";

    /// <summary>多行结果（列名→值文本，NULL→空串）。无行返回空列表。</summary>
    public async Task<List<Dictionary<string, string>>> QueryRowsAsync(string sql, CancellationToken ct)
    {
        if (RowsOverride is not null) return await RowsOverride(sql, ct) ?? new();
        return await ExecRows(sql, ct);
    }

    /// <summary>首行（列名→值文本）；无行返回 null。用于 SHOW / pg_stat_replication 等。</summary>
    public async Task<Dictionary<string, string>?> QuerySingleRowAsync(string sql, CancellationToken ct)
    {
        var rows = await QueryRowsAsync(sql, ct);
        return rows.Count > 0 ? rows[0] : null;
    }

    // 列缺失时给空串（net4x 轨没有 CollectionExtensions.GetValueOrDefault）
    private static string TryGet(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var v) ? v : "";

    // ---- 常用管理查询（SQL 白名单，槽名经 PgIdent 校验后拼接）----

    private static string ValidSlot(string slotName)
    {
        var slot = slotName.ToLowerInvariant();
        if (PgIdent.Validate(slot, "复制槽名称") is not null)
            throw new ArgumentException("复制槽名称非法（只允许字母数字下划线，且以字母或下划线开头）");
        return slot;
    }

    /// <summary>读复制槽（不存在返回 null）。</summary>
    public async Task<PgSlotInfo?> GetSlotAsync(string slotName, CancellationToken ct)
    {
        var slot = ValidSlot(slotName);
        // wal_status 列 13 起才有；10~12 槽一旦创建不会失效
        var walStatus = Version is { Major: >= 13 } ? "COALESCE(wal_status, '')" : "''";
        var row = await QuerySingleRowAsync(
            $"SELECT active, COALESCE(restart_lsn::text, '') AS restart_lsn, {walStatus} AS wal_status"
            + $" FROM pg_replication_slots WHERE slot_name = '{slot}'", ct);
        return row is null ? null : new PgSlotInfo(
            string.Equals(TryGet(row, "active"), "True", StringComparison.OrdinalIgnoreCase),
            TryGet(row, "restart_lsn"),
            TryGet(row, "wal_status"));
    }

    /// <summary>幂等保证物理复制槽可用：不存在则创建；13+ 已失效（wal_status=lost，保留的 WAL 超过
    /// max_slot_wal_keep_size 被回收）的槽先删再建——失效槽名还在但无法用于流复制，pg_basebackup --slot 会直接报错。
    /// 返回是否发生过「失效后重建」（调用方据此告知运维：备机恢复后只能全量重种子）。</summary>
    public async Task<bool> EnsureReplicationSlotAsync(string slotName, CancellationToken ct)
    {
        var slot = ValidSlot(slotName);
        var existing = await GetSlotAsync(slot, ct);
        if (existing is not null)
        {
            if (!existing.WalStatus.Equals("lost", StringComparison.OrdinalIgnoreCase)) return false;
            await DropReplicationSlotAsync(slot, ct);
        }
        try
        {
            await ExecuteAsync($"SELECT pg_create_physical_replication_slot('{slot}')", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "42710") // duplicate_object：并发建槽幂等通过
        {
        }
        return existing is not null;
    }

    /// <summary>删除物理复制槽（备机降级后清理本机闲置槽 / 失效槽重建前）。不存在或仍活跃时幂等跳过。</summary>
    public async Task DropReplicationSlotAsync(string slotName, CancellationToken ct)
    {
        var slot = ValidSlot(slotName);
        try { await ExecuteAsync($"SELECT pg_drop_replication_slot('{slot}')", ct); }
        catch (PostgresException ex) when (ex.SqlState == "42704" || ex.SqlState == "55006") { /* 不存在/仍活跃：幂等 */ }
    }

    /// <summary>本机是否处于恢复（备）状态：SELECT pg_is_in_recovery() → "True"/"False"。</summary>
    public Task<string?> IsInRecoveryAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_is_in_recovery()", ct);

    /// <summary>当前写位点：主侧 SELECT pg_current_wal_lsn()。</summary>
    public Task<string?> GetCurrentWalLsnAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_current_wal_lsn()", ct);

    /// <summary>当前时间线：SELECT timeline_id FROM pg_control_checkpoint()（10+）。降级前记下旧主的时间线与 WAL 末尾，
    /// pg_rewind 之后据此告知运维「旧主本地写入被回退丢弃」的范围。</summary>
    public Task<string?> GetTimelineIdAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT timeline_id FROM pg_control_checkpoint()", ct);

    /// <summary>备侧已接收位点：SELECT pg_last_wal_receive_lsn()。</summary>
    public Task<string?> GetLastWalReceiveLsnAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_last_wal_receive_lsn()", ct);

    /// <summary>备侧回放位点：SELECT pg_last_wal_replay_lsn()。</summary>
    public Task<string?> GetLastWalReplayLsnAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_last_wal_replay_lsn()", ct);

    /// <summary>备侧最后一条已回放事务的提交时间：SELECT pg_last_xact_replay_timestamp()（NULL→null）。</summary>
    public async Task<DateTime?> GetLastXactReplayTimestampAsync(CancellationToken ct)
    {
        var v = await ExecuteScalarAsync("SELECT COALESCE(EXTRACT(EPOCH FROM pg_last_xact_replay_timestamp())::bigint::text, '')", ct);
        return long.TryParse(v ?? "", out var sec) ? DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime : null;
    }

    /// <summary>pg_stat_wal_receiver 一行：接收器进程不在（重连间隔/从未连过）时为 null。</summary>
    public Task<Dictionary<string, string>?> GetWalReceiverRowAsync(CancellationToken ct) => QuerySingleRowAsync(
        "SELECT status, COALESCE(slot_name, '') AS slot_name, COALESCE(sender_host, '') AS sender_host,"
        + " sender_port, (last_msg_receipt_time IS NOT NULL) AS has_receipt_time FROM pg_stat_wal_receiver", ct);

    /// <summary>pg_settings 一行（setting/unit/source）。失败条件：参数名非法抛 ArgumentException。</summary>
    public async Task<PgGuc?> GetGucAsync(string name, CancellationToken ct)
    {
        if (PgIdent.Validate(name, "参数名") is not null)
            throw new ArgumentException($"PostgreSQL 参数名非法: {name}");
        var row = await QuerySingleRowAsync(
            $"SELECT setting, COALESCE(unit, '') AS unit, source FROM pg_settings WHERE name = '{name}'", ct);
        return row is null ? null : new PgGuc(TryGet(row, "setting"), TryGet(row, "unit"), TryGet(row, "source"));
    }

    /// <summary>读系统变量：SHOW name 的结果集列名即变量名（取首列值最稳妥）。</summary>
    public async Task<string?> ShowAsync(string name, CancellationToken ct)
    {
        if (PgIdent.Validate(name, "参数名") is not null)
            throw new ArgumentException($"PostgreSQL 参数名非法: {name}");
        if (ScalarOverride is not null) return await ExecuteScalarAsync($"SHOW {name}", ct);
        await EnsureOpenAsync(ct);
        using var cmd = Cmd($"SHOW {name}", null);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v?.ToString();
    }

    /// <summary>pg_hba.conf 解析后的规则（需超级用户；权限不足抛 PostgresException，调用方按「查不到」处理）。</summary>
    public Task<List<Dictionary<string, string>>> GetHbaRulesAsync(CancellationToken ct) => QueryRowsAsync(
        "SELECT type, database, user_name, COALESCE(address, '') AS address, COALESCE(netmask, '') AS netmask,"
        + " auth_method FROM pg_hba_file_rules", ct);

    /// <summary>ALTER SYSTEM SET（写 postgresql.auto.conf，需超级权限）。值由调用方保证已校验（数字或纯标识符）。</summary>
    public Task AlterSystemSetAsync(string name, string value, CancellationToken ct) =>
        ExecuteAsync($"ALTER SYSTEM SET {name} = '{value}'", ct);

    /// <summary>ALTER SYSTEM RESET（撤销本模块此前写入 auto.conf 的项）。</summary>
    public Task AlterSystemResetAsync(string name, CancellationToken ct) =>
        ExecuteAsync($"ALTER SYSTEM RESET {name}", ct);

    /// <summary>重载配置（sighup 参数生效）。返回服务端是否接受了重载请求。</summary>
    public async Task<bool> ReloadAsync(CancellationToken ct) =>
        string.Equals(await ExecuteScalarAsync("SELECT pg_reload_conf()", ct), "True", StringComparison.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        if (_conn is not null) await _conn.DisposeAsync();
    }

    public void Dispose()
    {
        _conn?.Dispose();
        _conn = null;
    }
}
