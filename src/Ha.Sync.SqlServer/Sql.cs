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

    /// <summary>
    /// 同一次失败里引擎给出的全部错误号（一条语句常带多个，如 4305 + 3013「RESTORE LOG is terminating abnormally」）。
    /// 分类时按整个集合判定；测试注入只给一个号时就是单元素集合。
    /// </summary>
    public IReadOnlyList<int> Numbers { get; }

    public SqlServerError(string target, string message, Exception? inner = null, int? sqlErrorNumber = null,
        IReadOnlyList<int>? numbers = null)
        : base($"[{target}] {message}", inner)
    {
        // sqlErrorNumber：单测注入假 SQL 错误（4305/4326 等）时直传错误号（构造真实 SqlException 无公开途径）；
        // 生产路径不传，仍从 inner SqlException 取号
        Target = target;
        SqlErrorNumber = sqlErrorNumber ?? (inner as SqlException)?.Number;
        Numbers = numbers
                  ?? (inner is SqlException sql
                          ? (IReadOnlyList<int>)sql.Errors.Cast<SqlError>().Select(e => e.Number).Distinct().ToList()
                          : SqlErrorNumber is int n ? new List<int> { n } : new List<int>());
    }
}

/// <summary>静态执行入口。所有方法失败都抛 SqlServerError。</summary>
public static class Sql
{
    /// <summary>
    /// 单元测试注入点：非 null 时 ExecAsync 不触达真实数据库，直接委托此函数
    /// （假 SQL 错误注入/游标推进等行为测试用，不发真 SQL）。仅测试程序集
    /// （仓库级 InternalsVisibleTo Ha.Tests）会设置，生产行恒为 null。
    /// </summary>
    internal static Func<string, string, string, CancellationToken, Task<int>>? ExecOverride;

    /// <summary>QueryAsync 注入点（同 ExecOverride 模式）：C15/C17 场景测试需要
    /// 假装 FILELISTONLY/登录名目录查询的结果（这些查询没有旁路的纯函数层）。生产行恒为 null。</summary>
    internal static Func<string, string, string, CancellationToken, Task<List<Dictionary<string, string>>>>? QueryOverride;

    /// <summary>ScalarAsync 注入点（同上）：登录名指纹等标量查询。生产行恒为 null。</summary>
    internal static Func<string, string, string, CancellationToken, Task<string>>? ScalarOverride;

    /// <summary>打开连接执行一条命令，返回受影响行数。</summary>
    public static Task<int> ExecAsync(string target, string connectionString, string sql, CancellationToken ct)
    {
        var hook = ExecOverride;
        return hook is not null
            ? hook(target, connectionString, sql, ct)
            : RunAsync(target, connectionString, sql, ct, cmd => cmd.ExecuteNonQueryAsync(ct));
    }

    /// <summary>执行标量查询（SELECT @@VERSION 等）。NULL 结果返回 ""。</summary>
    public static Task<string> ScalarAsync(string target, string connectionString, string sql, CancellationToken ct)
    {
        var hook = ScalarOverride;
        return hook is not null
            ? hook(target, connectionString, sql, ct)
            : RunAsync(target, connectionString, sql, ct, async cmd =>
            {
                var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return v?.ToString() ?? "";
            });
    }

    /// <summary>执行查询，逐行收集为字典列表（列名→字符串值）。用于 FILELISTONLY / 恢复模式检查等。</summary>
    public static Task<List<Dictionary<string, string>>> QueryAsync(
        string target, string connectionString, string sql, CancellationToken ct)
    {
        var hook = QueryOverride;
        return hook is not null
            ? hook(target, connectionString, sql, ct)
            : RunAsync(target, connectionString, sql, ct, async cmd =>
            {
                var rows = new List<Dictionary<string, string>>();
                // net4x 的 SqlClient 无 IAsyncDisposable，同步 Dispose 语义等价
                using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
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
    }

    /// <summary>
    /// 语句的命令超时（秒）。BACKUP / RESTORE DATABASE 的耗时随库大小线性增长（数百 GB 的库在普通磁盘上一两个小时），
    /// 1 小时（3600）的常规超时会把大库的备份/还原拦腰打断、下一轮重试同样超时，永远种不完——这类语句放宽到
    /// 24 小时（86400）：远大于任何正常种子时长，同时仍是有限值——网络栈卡死、语句永不返回时，最终能以超时放手，
    /// 种子按失败收场、数据库操作互斥量得以释放（配合 WaitDbAbortingSeedAsync 的硬上限，切换不会永久挂起）。
    /// 其余语句（日志备份/日志重放/状态查询/ALTER）保持 3600 秒。
    /// </summary>
    internal static int CommandTimeoutOf(string sql)
    {
        var text = sql.TrimStart();
        return text.StartsWith("BACKUP DATABASE", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("RESTORE DATABASE", StringComparison.OrdinalIgnoreCase)
            ? 86400
            : 3600;
    }

    private static async Task<T> RunAsync<T>(string target, string connectionString, string sql,
        CancellationToken ct, Func<SqlCommand, Task<T>> execute)
    {
        try
        {
            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = CommandTimeoutOf(sql); // 连接超时 5s 只管握手，与命令超时无关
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
