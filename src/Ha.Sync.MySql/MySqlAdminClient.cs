using System.Diagnostics;
using System.Text;
using Ha.Core.Support;
using MySqlConnector;

namespace Ha.Sync.MySql;

/// <summary>
/// MySQL 管理会话封装：连接构建、版本探测、新旧语法双发执行、复制状态读取、客户端工具调用。
/// 失败条件：连不上抛 MySqlException，调用方负责转成可读中文错误。
/// 安全约束：密码只进连接串与 MYSQL_PWD 环境变量，绝不写入日志与异常消息。
/// </summary>
internal sealed class MySqlAdminClient : IAsyncDisposable
{
    private readonly string _connectionString;
    private MySqlConnection? _conn;

    public MySqlVersion Version { get; private set; }

    private MySqlAdminClient(string connectionString) => _connectionString = connectionString;

    /// <summary>缺省连接超时（秒）：运行期管理连接——实例正常时毫秒级返回，实例宕机时等满即报错。</summary>
    public const int DefaultConnectTimeoutSeconds = 10;

    /// <summary>建立管理员连接并探测版本。adminUser/adminPassword 为管理员账号（缺省 root）。
    /// connectTimeoutSeconds 供有总预算的调用方（任务设置校验）收紧；缺省 10s。
    /// 失败条件：连接/认证失败或版本号不可解析时抛 MySqlException / FormatException。</summary>
    public static async Task<MySqlAdminClient> OpenAsync(
        string host, int port, string adminUser, string adminPassword, CancellationToken ct,
        int connectTimeoutSeconds = DefaultConnectTimeoutSeconds)
    {
        var openHook = OpenOverride;
        if (openHook is not null) return await openHook(host, port, adminUser, connectTimeoutSeconds, ct);
        var csb = new MySqlConnectionStringBuilder
        {
            Server = host,
            Port = (uint)port,
            UserID = adminUser,
            Password = adminPassword,
            Database = "", // 不选库：CHANGE REPLICATION / SET GLOBAL / SHOW 均可执行
            AllowUserVariables = true,
            CharacterSet = "utf8mb4",
            ConnectionTimeout = (uint)Math.Max(1, connectTimeoutSeconds),
            DefaultCommandTimeout = 300,
            SslMode = MySqlSslMode.Preferred,
            AllowPublicKeyRetrieval = true, // caching_sha2_password 本机/内网握手取公钥
        };
        var client = new MySqlAdminClient(csb.ConnectionString);
        await client.EnsureVersionAsync(ct);
        return client;
    }

    private async Task EnsureVersionAsync(CancellationToken ct)
    {
        var ver = await ExecuteScalarAsync("SELECT VERSION()", ct) as string
            ?? throw new InvalidOperationException("SELECT VERSION() 未返回版本号");
        Version = MySqlVersion.Parse(ver);
    }

    public async Task<object?> ExecuteScalarAsync(string sql, CancellationToken ct)
    {
        var hook = InstanceExec ?? ExecOverride;
        if (hook is not null) return await hook(sql, ct);
        await using var cmd = await CreateCommandAsync(sql, ct);
        return await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<int> ExecuteAsync(string sql, CancellationToken ct)
    {
        var hook = InstanceExec ?? ExecOverride;
        if (hook is not null)
            return await hook(sql, ct) is int boxed ? boxed : 0; // 测试桩常见应答 0/版本串：非 int 视作 0 行
        await using var cmd = await CreateCommandAsync(sql, ct);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 单元测试注入点（与 Ha.Sync.SqlServer.Sql.ExecOverride 同款模式）：非 null 时
    /// Execute/ExecuteScalar 不触达真实数据库，直接委托（升主路径「确保复制账号」等行为断言用）。
    /// 仅测试程序集（仓库级 InternalsVisibleTo Ha.Tests）会设置，生产行恒为 null。
    /// 版本探测（EnsureVersionAsync）同样经此钩子——测试注入 "SELECT VERSION()" 应答即可完整驱动。
    /// </summary>
    internal static Func<string, CancellationToken, Task<object?>>? ExecOverride;

    /// <summary>同一注入点的「按连接实例」形态：OpenOverride 建出的每个客户端各带自己的钩子，测试据此把
    /// 本机与对端、多台假实例区分开。生产恒为 null。</summary>
    internal Func<string, CancellationToken, Task<object?>>? InstanceExec;
    internal Func<string, CancellationToken, Task<List<MySqlRow>>>? InstanceRows;

    /// <summary>连接建立的测试注入点（生产行恒为 null）。非 null 时不建真实连接：按 (host, port, user) 返回
    /// 经 CreateForTests 构造的客户端，或抛异常模拟实例不可达；入参带调用方给的连接超时预算。</summary>
    internal static Func<string, int, string, int, CancellationToken, Task<MySqlAdminClient>>? OpenOverride;

    /// <summary>不经网络构造客户端：版本与执行钩子由测试指定。</summary>
    internal static MySqlAdminClient CreateForTests(
        string version,
        Func<string, CancellationToken, Task<object?>>? exec,
        Func<string, CancellationToken, Task<List<MySqlRow>>>? rows)
    {
        var client = new MySqlAdminClient("") { Version = MySqlVersion.Parse(version), InstanceExec = exec, InstanceRows = rows };
        return client;
    }

    /// <summary>执行并返回首行（列名→值文本），无行返回 null。用于 SHOW VARIABLES / SHOW REPLICA STATUS。</summary>
    public async Task<MySqlRow?> QuerySingleRowAsync(string sql, CancellationToken ct)
    {
        var rows = await QueryRowsAsync(sql, ct);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>执行并返回全部行（列名→值文本）。用于 SHOW DATABASES 等多行结果。</summary>
    public async Task<List<MySqlRow>> QueryRowsAsync(string sql, CancellationToken ct)
    {
        var hook = InstanceRows ?? QueryRowsOverride;
        if (hook is not null) return await hook(sql, ct);
        var rows = new List<MySqlRow>();
        await using var cmd = await CreateCommandAsync(sql, ct);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = new MySqlRow();
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? "" : reader.GetValue(i)?.ToString() ?? "";
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>QueryRows 的测试注入点（同 ExecOverride 模式，生产行恒为 null）。</summary>
    internal static Func<string, CancellationToken, Task<List<MySqlRow>>>? QueryRowsOverride;

    private async Task<MySqlCommand> CreateCommandAsync(string sql, CancellationToken ct)
    {
        if (_conn is null)
        {
            _conn = new MySqlConnection(_connectionString);
            await _conn.OpenAsync(ct);
        }
        return new MySqlCommand(sql, _conn);
    }

    /// <summary>
    /// 双发执行：先试首选语法，报语法错（MySQL 1064）再用回退语法重试。
    /// 适用于 START/STOP/RESET REPLICA 这类 8.0.23 改名的新旧命令。
    /// </summary>
    public async Task ExecuteWithFallbackAsync(string preferred, string fallback, CancellationToken ct)
    {
        try { await ExecuteAsync(preferred, ct); }
        catch (MySqlException ex) when (ex.Number == 1064)
        {
            await ExecuteAsync(fallback, ct);
        }
    }

    /// <summary>读取从库状态（新旧拼写双发），未配置复制返回 null。</summary>
    public async Task<ReplicaStatus?> GetReplicaStatusAsync(CancellationToken ct)
    {
        var row = await QueryRowWithFallbackAsync(
            SqlText.ShowReplicaStatus(Version), SqlText.ShowReplicaStatusAlt(Version), ct);
        return SqlText.ParseReplicaStatus(row);
    }

    /// <summary>读取本机 binlog 当前写入坐标（计划内切换排空的目标位点）。未开 binlog 返回 null。
    /// 这里读的是「本机自己写到哪了」，只用来与对端的执行位点比较——绝不是拿去给副本当挂载起点
    ///（位点复制不回补起点之前的事件，那种用法会让副本永久缺失此前的事务）。</summary>
    public async Task<DumpCoordinates?> GetBinlogCoordinatesAsync(CancellationToken ct)
    {
        foreach (var sql in SqlText.MasterStatusCandidates(Version))
        {
            try
            {
                var row = await QuerySingleRowAsync(sql, ct);
                if (row is null) continue;
                var file = SqlText.Get(row, "File", "File");
                var pos = SqlText.Get(row, "Position", "Position");
                if (!string.IsNullOrEmpty(file) && long.TryParse(pos, out var p) && p > 0)
                    return new DumpCoordinates(file, p);
            }
            catch (MySqlException ex) when (ex.Number == 1064) { /* 该版本不认识此拼写，试下一个 */ }
        }
        return null;
    }

    private async Task<MySqlRow?> QueryRowWithFallbackAsync(string preferred, string fallback, CancellationToken ct)
    {
        try { return await QuerySingleRowAsync(preferred, ct); }
        catch (MySqlException ex) when (ex.Number == 1064)
        {
            return await QuerySingleRowAsync(fallback, ct);
        }
    }

    /// <summary>读单个系统变量（name 为内部常量白名单，非用户输入）。两列名拼写兼容（8.0.22+ 为 Value）。</summary>
    public async Task<string?> GetVariableAsync(string name, CancellationToken ct)
    {
        var row = await QuerySingleRowAsync($"SHOW VARIABLES LIKE '{name}'", ct);
        return row is null ? null : SqlText.Get(row, "Value", "Variable_value");
    }

    /// <summary>GTID 是否严格开启（gtid_mode=ON 才可用 AUTO_POSITION）。</summary>
    public async Task<bool> IsGtidEnabledAsync(CancellationToken ct) =>
        string.Equals(await GetVariableAsync("gtid_mode", ct), "ON", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> IsReadOnlyAsync(CancellationToken ct) =>
        string.Equals(await GetVariableAsync("super_read_only", ct), "ON", StringComparison.OrdinalIgnoreCase)
        || string.Equals(await GetVariableAsync("read_only", ct), "ON", StringComparison.OrdinalIgnoreCase);

    public async Task<uint> GetServerIdAsync(CancellationToken ct)
    {
        var v = await GetVariableAsync("server_id", ct);
        return uint.TryParse(v, out var id) ? id : 0;
    }

    /// <summary>单值查询 → 字符串（NULL/非字符串按空串）。经 ExecuteScalarAsync，测试桩可接管。</summary>
    public async Task<string> GetScalarStringAsync(string sql, CancellationToken ct) =>
        await ExecuteScalarAsync(sql, ct) as string ?? "";

    /// <summary>本机 GTID 执行全集（@@GLOBAL.gtid_executed）。分叉检测与基线快照的数据源。</summary>
    public Task<string> GetGtidExecutedAsync(CancellationToken ct) => GetScalarStringAsync("SELECT @@GLOBAL.gtid_executed", ct);

    /// <summary>实例 UUID（初始化时生成、落 auto.cnf）：副本状态里的 Source_UUID 与之比对即可判定
    /// 「对端在复制本机」；也用作自动 server_id 的稳定来源。</summary>
    public Task<string> GetServerUuidAsync(CancellationToken ct) => GetScalarStringAsync("SELECT @@server_uuid", ct);

    public Task<string> GetSessionSqlModeAsync(CancellationToken ct) => GetScalarStringAsync("SELECT @@SESSION.sql_mode", ct);

    public async ValueTask DisposeAsync()
    {
        if (_conn is not null) await _conn.DisposeAsync();
    }
}

/// <summary>mysqldump / mysql 客户端工具定位与调用（Windows 下从 BinDir 或 PATH 查找）。</summary>
internal static class MySqlTools
{
    /// <summary>按 BinDir → PATH 顺序查找工具；找不到返回 null（调用方提示把 MySQL bin 目录填进 Settings["BinDir"]）。</summary>
    public static string? Locate(string? binDir, string tool)
    {
        var exe = OsCompat.IsWindows() ? tool + ".exe" : tool;
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(binDir))
            candidates.Add(Path.Combine(binDir.Trim(), exe));
        candidates.Add(exe); // 相对名交给 PATH
        foreach (var c in candidates)
        {
            try
            {
                if (File.Exists(c)) return Path.GetFullPath(c);
                if (!c.Contains(Path.DirectorySeparatorChar) && TryFindOnPath(c, out var found)) return found;
            }
            catch { /* 路径非法时继续尝试下一个候选 */ }
        }
        return null;
    }

    private static bool TryFindOnPath(string exe, out string? found)
    {
        var pathDirs = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? Array.Empty<string>();
        foreach (var dir in pathDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var p = Path.Combine(dir.Trim(), exe);
                if (File.Exists(p)) { found = Path.GetFullPath(p); return true; }
            }
            catch { /* 非法路径段跳过 */ }
        }
        found = null;
        return false;
    }

    /// <summary>
    /// 运行 MySQL 客户端工具（mysqldump / mysql）。
    /// 密码经 MYSQL_PWD 环境变量传入（不出现在命令行与日志）。
    /// stdinFilePath 提供时把文件内容灌入进程 stdin（导入用）。
    /// 返回 (exitCode, stderr 摘要)。超时或取消时杀进程并返回 (-1, 原因)。
    /// 失败条件：进程启动失败返回 (-1, "进程启动失败")；子进程提前退出（stdin 断管）不抛异常，
    /// 仍返回它的退出码与 stderr——导入是否成功只认退出码。
    /// </summary>
    /// <summary>客户端工具调用的测试注入点（同 ExecOverride 模式，生产行恒为 null）。非 null 时 RunAsync
    /// 不启动真实进程，直接委托——种子流程（导出/导入编排）的离线测试用。</summary>
    internal static Func<string, IReadOnlyList<string>, string, string?, CancellationToken, Task<(int ExitCode, string Error)>>? RunOverride;

    public static async Task<(int ExitCode, string Error)> RunAsync(
        string exePath, IReadOnlyList<string> args, string password,
        string? stdinFilePath, CancellationToken ct, int timeoutSeconds = 7200)
    {
        var hook = RunOverride;
        if (hook is not null) return await hook(exePath, args, password, stdinFilePath, ct);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            RedirectStandardError = true,
            RedirectStandardOutput = true, // 必须吃掉 stdout，防止管道缓冲塞死子进程
            RedirectStandardInput = stdinFilePath is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        ProcessCompat.SetArguments(psi, args);
        psi.Environment["MYSQL_PWD"] = password ?? ""; // 不落在命令行/日志

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start()) return (-1, "进程启动失败");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        try
        {
            if (stdinFilePath is not null)
            {
                using var fs = File.OpenRead(stdinFilePath);
                // 子进程中途退出（导入遇到 SQL 错误、连接被拒）后 stdin 管道随之关闭，继续灌入会抛
                // IOException——那是子进程的失败而不是调用方的异常：吞掉它，走到下面取真实退出码与 stderr
                try
                {
                    await fs.CopyToAsync(proc.StandardInput.BaseStream, 81920, timeoutCts.Token); // net48 无 CopyToAsync(Stream, ct) 重载，81920=两轨缺省缓冲
                    await proc.StandardInput.FlushAsync();
                }
                catch (IOException) { /* 管道已关：由进程退出码定性 */ }
                catch (ObjectDisposedException) { /* 管道已关：由进程退出码定性 */ }
                try { proc.StandardInput.Close(); } catch (IOException) { /* 已关闭 */ } catch (ObjectDisposedException) { /* 已关闭 */ }
            }
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            return (-1, ct.IsCancellationRequested ? "操作已取消" : $"执行超时（>{timeoutSeconds}s）");
        }
        finally
        {
            TryKillIfAlive(proc);
        }

        var stderr = await SafeAwait(errTask);
        await SafeAwait(outTask);
        return (proc.ExitCode, Truncate(stderr.Trim(), 2000));
    }

    private static async Task<string> SafeAwait(Task<string> t)
    {
        try { return await t; }
        catch (OperationCanceledException) { return ""; }
    }

    private static void TryKill(Process p)
    {
        try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
    }

    private static void TryKillIfAlive(Process p)
    {
        try { if (!p.HasExited) ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}
