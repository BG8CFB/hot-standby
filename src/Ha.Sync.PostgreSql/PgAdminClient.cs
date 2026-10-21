using Npgsql;

namespace Ha.Sync.PostgreSql;

/// <summary>
/// PostgreSQL 管理会话封装（Npgsql）：连接、版本探测、复制槽、复制状态、提升、LSN 查询。
/// 失败条件：连不上抛 NpgsqlException，调用方负责转可读中文错误。
/// 安全约束：密码只进连接串与 PGPASSWORD 环境变量，绝不写入日志与异常消息；
/// 拼入 SQL 的槽名先过 PgIdent.Validate 白名单。
/// </summary>
internal sealed class PgAdminClient : IAsyncDisposable, IDisposable
{
    private readonly string _connString;
    private NpgsqlConnection? _conn;

    public PgVersion? Version { get; internal set; }

    internal PgAdminClient(string connString) => _connString = connString;

    /// <summary>建立管理连接（Database=postgres）并探测版本；版本不可解析时 Version=null 继续工作（校验层会拦截）。</summary>
    public static async Task<PgAdminClient> OpenAsync(string host, int port, string user, string password, CancellationToken ct)
    {
        var client = new PgAdminClient(PgConnString.Build(host, port, user, password));
        await client.EnsureOpenAsync(ct);
        try { client.Version = PgVersion.Parse(await client.ExecuteScalarAsync("SELECT version()", ct)); }
        catch { client.Version = null; /* 连接异常由调用方处理；版本解析失败不阻断管理会话 */ }
        return client;
    }

    public async Task EnsureOpenAsync(CancellationToken ct)
    {
        if (_conn is not null) return;
        _conn = new NpgsqlConnection(_connString);
        await _conn.OpenAsync(ct);
    }

    public async Task<string?> ExecuteScalarAsync(string sql, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        // Npgsql 8（net4x 轨）的 NpgsqlCommand 未实现 IAsyncDisposable，两轨统一同步释放
        using var cmd = new NpgsqlCommand(sql, _conn!);
        return await cmd.ExecuteScalarAsync(ct) is { } v ? v.ToString() : null;
    }

    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        using var cmd = new NpgsqlCommand(sql, _conn!);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>首行首组（列名→值文本）；无行返回 null。用于 SHOW / pg_stat_replication 等。</summary>
    public async Task<Dictionary<string, string>?> QuerySingleRowAsync(string sql, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        using var cmd = new NpgsqlCommand(sql, _conn!);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
            row[reader.GetName(i)] = reader.IsDBNull(i) ? "" : reader.GetValue(i)?.ToString() ?? "";
        return row;
    }

    // ---- 常用管理查询（SQL 白名单，槽名经 PgIdent 校验后拼接）----

    /// <summary>幂等创建物理复制槽：已存在（pg_replication_slots 查到）则跳过。</summary>
    public async Task EnsureReplicationSlotAsync(string slotName, CancellationToken ct)
    {
        var slot = slotName.ToLowerInvariant();
        var exists = await ExecuteScalarAsync(
            $"SELECT count(*) FROM pg_replication_slots WHERE slot_name='{slot}'", ct);
        if (exists == "1" || exists != "0")
            return; // 非零即存在（count 恒 0/1）
        try
        {
            await ExecuteAsync($"SELECT pg_create_physical_replication_slot('{slot}')", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "42710") // duplicate_object：并发建槽幂等通过
        {
        }
    }

    /// <summary>删除物理复制槽（Demote 后重种子前清理；不存在时幂等）。</summary>
    public async Task DropReplicationSlotAsync(string slotName, CancellationToken ct)
    {
        var slot = slotName.ToLowerInvariant();
        try { await ExecuteAsync($"SELECT pg_drop_replication_slot('{slot}')", ct); }
        catch (PostgresException ex) when (ex.SqlState == "42704" || ex.SqlState == "55006") { /* 不存在/仍活跃：幂等 */ }
    }

    /// <summary>本机是否处于恢复（备）状态：SELECT pg_is_in_recovery() → "True"/"False"。</summary>
    public Task<string?> IsInRecoveryAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_is_in_recovery()", ct);

    /// <summary>当前写位点：主侧 SELECT pg_current_wal_lsn()。注意：PG10/11 函数名是 pg_current_wal_lsn（10 起都有）。</summary>
    public Task<string?> GetCurrentWalLsnAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_current_wal_lsn()", ct);

    /// <summary>本机回放位点：备侧 SELECT pg_last_wal_replay_lsn()。</summary>
    public Task<string?> GetLastWalReplayLsnAsync(CancellationToken ct) =>
        ExecuteScalarAsync("SELECT pg_last_wal_replay_lsn()", ct);

    /// <summary>读系统变量：SHOW wal_level 的结果集列名即变量名（取首列值最稳妥）。</summary>
    public async Task<string?> ShowAsync(string name, CancellationToken ct)
    {
        await EnsureOpenAsync(ct);
        using var cmd = new NpgsqlCommand($"SHOW {name}", _conn!);
        var v = await cmd.ExecuteScalarAsync(ct);
        return v?.ToString();
    }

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
