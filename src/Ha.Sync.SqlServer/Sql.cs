using Microsoft.Data.SqlClient;

namespace Ha.Sync.SqlServer;

/// <summary>
/// ADO.NET 执行助手：把 SqlConnection/SqlCommand 样板收敛到一处，异常包装为 SqlServerError（带连接目标描述，绝不含密码）。
/// Provider 主体只经此层触达数据库。
/// </summary>
public sealed class SqlServerError : Exception
{
    /// <summary>连接目标描述（如 "实例 .\SQLEXPRESS"），用于日志，不含凭据。</summary>
    public string Target { get; }

    /// <summary>底层 SqlException 的错误号（如 4305 乱序 / 4326 已应用 / 4214 缺日志基准）；非 SQL 错误为 null。</summary>
    public int? SqlErrorNumber { get; }

    public SqlServerError(string target, string message, Exception? inner = null)
        : base($"[{target}] {message}", inner)
    {
        Target = target;
        SqlErrorNumber = (inner as SqlException)?.Number;
    }
}

/// <summary>静态执行入口。所有方法失败都抛 SqlServerError。</summary>
public static class Sql
{
    /// <summary>打开连接执行一条命令，返回受影响行数。</summary>
    public static Task<int> ExecAsync(string target, string connectionString, string sql, CancellationToken ct)
        => RunAsync(target, connectionString, sql, ct, cmd => cmd.ExecuteNonQueryAsync(ct));

    /// <summary>执行标量查询（SELECT @@VERSION 等）。NULL 结果返回 ""。</summary>
    public static Task<string> ScalarAsync(string target, string connectionString, string sql, CancellationToken ct)
        => RunAsync(target, connectionString, sql, ct, async cmd =>
        {
            var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return v?.ToString() ?? "";
        });

    /// <summary>执行查询，逐行收集为字典列表（列名→字符串值）。用于 FILELISTONLY / 恢复模式检查等。</summary>
    public static Task<List<Dictionary<string, string>>> QueryAsync(
        string target, string connectionString, string sql, CancellationToken ct)
        => RunAsync(target, connectionString, sql, ct, async cmd =>
        {
            var rows = new List<Dictionary<string, string>>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < reader.FieldCount; i++)
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString() ?? "";
                    rows.Add(row);
                }
            } while (await reader.NextResultAsync(ct).ConfigureAwait(false));
            return rows;
        });

    private static async Task<T> RunAsync<T>(string target, string connectionString, string sql,
        CancellationToken ct, Func<SqlCommand, Task<T>> execute)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 3600; // BACKUP/RESTORE 大库耗时长；连接超时 5s 只管握手
            return await execute(cmd).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SqlServerError(target, Describe(ex), ex);
        }
    }

    /// <summary>异常描述：SqlException 带错误号与消息，其余取类型+消息；密码不会出现在其中。</summary>
    private static string Describe(Exception ex) => ex switch
    {
        SqlException sql => $"SQL 错误 {sql.Number}: {sql.Message}",
        _ => $"{ex.GetType().Name}: {ex.Message}"
    };
}
