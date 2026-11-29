using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Sync.SqlServer;

/// <summary>
/// 安装向导与引擎 reconcile 共用的设置校验：全部是只读探测（例外只有 AutoFixRecoveryModel 的恢复模式切换与
/// 目录创建）。每条失败都给出针对性中文原因与处理办法。
/// </summary>
public sealed partial class SqlServerSyncProvider
{
    /// <summary>AutoFix 切换恢复模式时落盘的原恢复模式（种子成功或首片全量备份失败时删除）。</summary>
    internal const string AutoFixMarkerFileName = "_hotha_autofix.txt";

    private static readonly Regex PortSuffixRegex = new(@",(\d{1,5})$", RegexOptions.Compiled);

    /// <summary>测试注入点：本机 IP 字面量（生产恒为 null，走网卡枚举）。</summary>
    internal static Func<IEnumerable<string>>? LocalAddressesOverride;
    /// <summary>测试注入点：向结果列表收集本机地址的过程（生产恒为 null，走真实网卡枚举）。注入方可以中途抛异常，验证降级路径。</summary>
    internal static Action<List<string>>? LocalAddressCollectOverride;

    private async Task<string?> ValidateAsync(SyncJobDefinition job, bool onPrimary)
    {
        // 1) 设置项
        var db = Cfg(job, SettingsKeys.Database);
        if (!SqlText.IsValidIdentifier(db))
            return "Settings[Database] 缺失或非法（仅允许字母/数字/下划线/中文/点）";
        if (IsSystemDatabase(db))
            return $"不能把系统数据库 {db} 作为同步对象：对端实例上同名库正在使用，种子还原要么必然失败，"
                + "要么把对端的系统库整体覆盖（作业、登录名、服务器配置随之被替换）。请改为保护业务数据库";
        var root = Cfg(job, SettingsKeys.BackupDir);
        if (!SqlText.IsAcceptablePath(root))
            return "Settings[BackupDir] 缺失或非法（需 D:\\… 或 \\\\server\\share\\… 绝对路径）";
        var windowText = Cfg(job, SettingsKeys.InitialSyncWindow);
        if (windowText.Length > 0 && !InitialSyncWindow.TryParse(windowText, out _))
            return "Settings[InitialSyncWindow] 格式非法（应为 HH:mm-HH:mm，如 22:00-06:00；留空=不限时间）";
        var peerHost = ResolvePeerHost(job);
        if (string.IsNullOrWhiteSpace(peerHost))
            return "无法确定对端地址（Settings[PeerHost] 或集群 PeerAddress 均为空）";
        if (!AllowSelfPeer && SelfReference.IsSelf(peerHost, Environment.MachineName, SyncRuntime.SelfName, LocalAddressLiterals()))
            return $"对端地址 {peerHost} 指向本机：任务 Settings 在两节点原样镜像，PeerHost 一旦等于本机地址，"
                + "本机就会把自己当对端，种子会在本机实例上对自己的生产库执行 RESTORE … WITH NORECOVERY, REPLACE。"
                + "请把 Settings[PeerHost] 留空（使用集群配置的对端地址）或改为对端主机名/IP";

        // 2) 同一数据库只能属于一个任务：两个任务交替备份同一库，各自的日志链都缺对方那一段
        var clash = FindDatabaseClash(job, db);
        if (clash is not null)
            return $"数据库 {db} 已由任务 [{clash.Name}] 同步：同一数据库配成两个任务时两条日志链互相截断，"
                + "备端会反复 4305 并不停重新种子。请删除其中一个任务";

        // 3) 本机实例
        var instance = Cfg(job, SettingsKeys.Instance, ".");
        var target = TargetOf(instance);
        string cs;
        try { cs = ConnectionStringOf(job, instance); }
        catch (ArgumentException ex) { return $"连接设置非法：{ex.Message}"; }
        string version;
        try
        {
            version = await Sql.ScalarAsync(target, cs,
                "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128))",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqlServerError err)
        {
            return $"{target} 连接失败：{err.Message}（检查实例名/服务是否启动/防火墙；默认走 Windows 集成认证，"
                + "SQL 认证请配 SaPassword；若设置了 Settings[Encrypt]/TrustServerCertificate，还需两端 TLS 与证书配置匹配）";
        }
        if (!VersionCapabilities.TryParse(version, out var localCaps) || !localCaps.IsSupported)
            return $"{target} 版本不受支持：ProductVersion=\"{version}\"，本模块支持 SQL Server 2012/2014/2016/2017/2019/2022";

        // 4) 备份目录：SQL Server 服务账户必须能写（主）或能读（备）
        var taskDir = BackupLayout.TaskDir(root, db, job.Id);
        var serviceAccount = await QueryServiceAccountAsync(target, cs).ConfigureAwait(false);
        if (serviceAccount.Length > 0) lock (_gate) GetOrCreate(job).ServiceAccount = serviceAccount;
        var dirError = await EnsureTaskDirAccessibleAsync(target, cs, serviceAccount, root, taskDir, needWrite: onPrimary).ConfigureAwait(false);
        if (dirError is not null) return dirError;

        // 5) 主侧：源库检查
        int fileStreamContainers = 0;
        var hasFileTable = false;
        if (onPrimary)
        {
            string model;
            try
            {
                model = RecoveryModelKeyword(await Sql.ScalarAsync(target, cs,
                    $"SELECT CAST(recovery_model AS int), recovery_model_desc FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(db)}",
                    CancellationToken.None).ConfigureAwait(false));
            }
            catch (SqlServerError err) { return $"{target} 查询恢复模式失败：{err.Message}"; }

            if (model.Length == 0)
                return $"数据库 {db} 在本机实例不存在（主节点必须先有源库）";
            if (!model.Equals("FULL", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTrue(job, SettingsKeys.AutoFixRecoveryModel))
                    return $"请先将数据库恢复模式改为完整：ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET RECOVERY FULL"
                         + "（或在 Settings[AutoFixRecoveryModel]=\"true\" 时由本模块自动切换）";
                try
                {
                    await Sql.ExecAsync(target, cs,
                        $"ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET RECOVERY FULL",
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (SqlServerError err) { return $"自动修复恢复模式失败：{err.Message}"; }
                TryWriteAutoFixMarker(taskDir, model);
                EventSink.Warn($"任务 [{job.Name}] 已把数据库 {db} 的恢复模式由 {model} 改为 FULL（Settings[AutoFixRecoveryModel]）。"
                    + "完整恢复模式下必须有人做日志备份，否则事务日志会持续增长：停用本任务或卸载 HotHA 后，请自行做日志备份或改回原恢复模式");
            }

            try
            {
                var tde = await Sql.ScalarAsync(target, cs,
                    $"SELECT COUNT(*) FROM sys.dm_database_encryption_keys WHERE database_id = DB_ID({SqlText.QuoteStringLiteral(db)}) AND encryption_state = 3",
                    CancellationToken.None).ConfigureAwait(false);
                if (tde.Trim() != "0" && tde.Length > 0)
                    return $"数据库 {db} 启用了透明数据加密（TDE）：备份在对端还原时需要同一个数据库加密密钥与服务器证书，"
                        + "而证书不随日志传送走，对端每次种子还原都会报 33111。请先在对端实例安装 master key 与该证书"
                        + "（BACKUP CERTIFICATE … WITH PRIVATE KEY → 对端 CREATE CERTIFICATE … FROM FILE），再启用本任务";
            }
            catch (SqlServerError) { /* 无 VIEW SERVER STATE 权限等：跳过该项检测，不阻断校验 */ }

            (fileStreamContainers, hasFileTable) = await QueryFileStreamUsageAsync(target, cs, db).ConfigureAwait(false);

            // 审计缺陷 C17 披露：未启用包含式数据库用户时，库内用户映射服务器级登录名，接管后依赖
            // 登录名同步（Settings[SyncLogins]，默认开启）或运维自备。探测失败不影响校验结论（纯披露性检查）
            try
            {
                var containment = await Sql.ScalarAsync(target, cs,
                    $"SELECT CAST(containment AS nvarchar(10)) FROM sys.databases WHERE name = {SqlText.QuoteStringLiteral(db)}",
                    CancellationToken.None).ConfigureAwait(false);
                if (containment.Trim() == "0")
                    EmitContainmentAdviceOnce(job.Id, db);
            }
            catch (SqlServerError) { /* containment 探测失败：跳过披露，不阻断校验 */ }
        }

        // 6) 对端实例：真实连接（认证 + 版本），必要时补文件流能力检查
        var peerError = await ValidatePeerAsync(job, instance, db, peerHost!, localCaps, fileStreamContainers, hasFileTable).ConfigureAwait(false);
        if (peerError is not null) return peerError;

        // 7) 主侧：本库不得同时存在其它日志备份
        if (onPrimary)
        {
            var foreign = await DescribeForeignLogBackupsAsync(target, cs, db, root, 24).ConfigureAwait(false);
            if (foreign.Length > 0)
                return "数据库 " + db + " 近期有不由本模块产生的日志备份——另一个日志备份作业（维护计划/备份软件/手工 BACKUP LOG）"
                    + "会与本模块交替截断事务日志，两条链各缺一段，备端会反复 4305 并不停重新种子："
                    + foreign
                    + "。请停用针对本库的其它日志备份；确需保留的请改用 BACKUP LOG … WITH COPY_ONLY 或全量备份（不影响日志链），处理后重新种子";
        }
        return null;
    }

    /// <summary>系统数据库不可作为同步对象。</summary>
    internal static bool IsSystemDatabase(string database) =>
        database.Trim().ToLowerInvariant() is "master" or "model" or "msdb" or "tempdb";

    /// <summary>
    /// 恢复模式查询结果 → 可写进 ALTER DATABASE … SET RECOVERY 的关键字（FULL / BULK_LOGGED / SIMPLE）；空串=没查到。
    /// 优先按数值列 recovery_model（1 / 2 / 3）判定：文本列 recovery_model_desc 是否随实例语言本地化没有官方保证，
    /// 而这里既做校验又决定 AutoFix 回切时写哪个关键字。数值列拿不到（旧测试桩只给文本）时退回按文本判定。
    /// </summary>
    internal static string RecoveryModelKeyword(string? scalar)
    {
        var text = (scalar ?? "").Trim();
        switch (text)
        {
            case "1": return "FULL";
            case "2": return "BULK_LOGGED";
            case "3": return "SIMPLE";
        }
        var upper = text.ToUpperInvariant();
        return upper is "FULL" or "BULK_LOGGED" or "SIMPLE" ? upper : "";
    }

    private static SyncJobDefinition? FindDatabaseClash(SyncJobDefinition job, string database)
    {
        IReadOnlyList<SyncJobDefinition> sqlJobs;
        var hook = SiblingTasksOverride;
        try
        {
            sqlJobs = hook is not null
                ? hook(job, "*").Where(j => j.Kind == SyncKind.SqlServer).ToList()
                : LoadSqlServerJobs();
        }
        catch { return null; }
        return sqlJobs.FirstOrDefault(j => j.Enabled && j.Id != job.Id
            && string.Equals(Cfg(j, SettingsKeys.Database), database, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>本机全部网卡地址的字面量（IPv4 + IPv6）：自引用判定用，PeerHost 写成哪种地址都得认出来。</summary>
    private static IEnumerable<string> LocalAddressLiterals()
    {
        var hook = LocalAddressesOverride;
        if (hook is not null) return hook();
        var result = new List<string>();
        try
        {
            if (LocalAddressCollectOverride is not null) LocalAddressCollectOverride(result);
            else
            {
                result.AddRange(NetHelper.EnumerateIPv4().Select(a => a.Ip));
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                        if (addr.Address.AddressFamily == AddressFamily.InterNetworkV6)
                            result.Add(addr.Address.ToString());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                                   or NetworkInformationException or SocketException)
        {
            // 网卡枚举失败（NetworkInformationException：Windows 网络服务异常时 GetAllNetworkInterfaces 抛的就是它，
            // 不继承 IOException，漏了它会沿 ValidateSettings/种子路径逃逸，把瞬时探测失败放大成校验失败/种子失败）：
            // 已收集的地址照用，自引用判定退化为按部分地址比对
        }
        return result;
    }

    /// <summary>SQL Server 服务账户（sys.dm_server_services，2008 R2 起有）；查不到返回空串。</summary>
    private static async Task<string> QueryServiceAccountAsync(string target, string cs)
    {
        try
        {
            var rows = await Sql.QueryAsync(target, cs,
                "SELECT service_account FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server (%)'",
                CancellationToken.None).ConfigureAwait(false);
            return rows.Count > 0 && rows[0].TryGetValue("service_account", out var account) ? account ?? "" : "";
        }
        catch (SqlServerError) { return ""; }
    }

    /// <summary>
    /// 保证任务目录存在且 SQL Server 服务账户能访问。目录优先交给 SQL Server 自己创建（xp_create_subdir，
    /// 维护计划创建备份目录的同款做法）：服务账户即目录属主，天然可写，不依赖父目录继承来的 ACL。
    /// 账户无权执行扩展过程时退回由本进程创建。随后做一次真实探测：
    ///  - 主侧让 SQL Server 在任务目录下建一个一次性子目录再由本进程删除（服务账户可写）；
    ///  - 备侧让 SQL Server 打开任务目录下一个不存在的文件（返回「找不到文件」=可读，「拒绝访问」=不可读）。
    /// </summary>
    private static async Task<string?> EnsureTaskDirAccessibleAsync(
        string target, string cs, string serviceAccount, string root, string taskDir, bool needWrite)
    {
        try
        {
            await Sql.ExecAsync(target, cs, $"EXEC master.dbo.xp_create_subdir N{SqlText.QuotePath(root)}", CancellationToken.None).ConfigureAwait(false);
            await Sql.ExecAsync(target, cs, $"EXEC master.dbo.xp_create_subdir N{SqlText.QuotePath(taskDir)}", CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqlServerError err)
        {
            // 229/230/297 = 没有执行扩展过程的权限；其余（路径过长、UNC 无权限等）同样退回本进程创建
            try { Directory.CreateDirectory(taskDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"备份目录创建失败：{ex.Message}（由 SQL Server 服务账户创建也失败：{SafeMessage(err)}）";
            }
        }

        if (needWrite)
        {
            var probe = Path.Combine(taskDir, "_hotha_probe_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                await Sql.ExecAsync(target, cs, $"EXEC master.dbo.xp_create_subdir N{SqlText.QuotePath(probe)}", CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlServerError err)
            {
                if (SqlFailure.OsErrorOf(err.Message) == 5)
                {
                    var who = serviceAccount.Length > 0 ? serviceAccount : "SQL Server 服务账户";
                    return $"备份目录 {taskDir} 对 SQL Server 服务账户 {who} 不可写（{SafeMessage(err)}），"
                        + $"日志备份与种子都会失败。请执行：icacls \"{taskDir}\" /grant \"{who}:(OI)(CI)M\"";
                }
                // 无权执行扩展过程等：无法探测，不据此拒绝（运行期若不可写会给出同样的提示）
            }
            finally
            {
                try { if (Directory.Exists(probe)) Directory.Delete(probe); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        else
        {
            try
            {
                await Sql.ExecAsync(target, cs,
                    $"RESTORE HEADERONLY FROM DISK = N'{taskDir.TrimEnd('\\')}\\_hotha_probe_none.bak'",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlServerError err)
            {
                var osError = SqlFailure.OsErrorOf(err.Message);
                // 5 = 拒绝访问：目录对服务账户不可读。其余（2 找不到文件=可读；无权执行 RESTORE 语句等）不下结论
                if (osError == 5)
                {
                    var who = serviceAccount.Length > 0 ? serviceAccount : "SQL Server 服务账户";
                    return $"备份目录 {taskDir} 对 SQL Server 服务账户 {who} 不可读（{SafeMessage(err)}），备端无法重放日志。"
                        + $"请执行：icacls \"{taskDir}\" /grant \"{who}:(OI)(CI)RX\"";
                }
                // 2 = 找不到文件：目录可访问，探测通过
            }
        }
        return null;
    }

    /// <summary>FILESTREAM/内存优化容器数与是否含 FileTable。</summary>
    private static async Task<(int Containers, bool FileTable)> QueryFileStreamUsageAsync(string target, string cs, string db)
    {
        var containers = 0;
        var fileTable = false;
        try
        {
            var n = await Sql.ScalarAsync(target, cs,
                $"SELECT COUNT(*) FROM sys.master_files WHERE database_id = DB_ID({SqlText.QuoteStringLiteral(db)}) AND type = 2",
                CancellationToken.None).ConfigureAwait(false);
            containers = int.TryParse(n, out var parsed) ? parsed : 0;
            if (containers > 0)
            {
                var t = await Sql.ScalarAsync(target, cs,
                    $"SELECT COUNT(*) FROM {SqlText.QuoteIdentifier(db)}.sys.tables WHERE is_filetable = 1",
                    CancellationToken.None).ConfigureAwait(false);
                fileTable = int.TryParse(t, out var tables) && tables > 0;
            }
        }
        catch (SqlServerError) { /* 权限不足等：按未使用处理 */ }
        return (containers, fileTable);
    }

    /// <summary>
    /// 对端实例探测。命名实例不带端口时不做固定端口探测（驱动会经 SQL Browser 解析），
    /// 默认实例或写了 ,端口 的先做一次快速 TCP 探测以给出准确的不通原因。真实连接同时验证对端认证与版本：
    /// 低版本不能还原高版本的备份，本机做主时无法向对端种子。
    /// </summary>
    private async Task<string?> ValidatePeerAsync(SyncJobDefinition job, string instance, string db, string peerHost,
        SqlServerCapabilities localCaps, int fileStreamContainers, bool hasFileTable)
    {
        var peerDs = ConnString.PeerDataSource(peerHost, instance);
        var peerTarget = "对端实例 " + peerDs;
        var port = PortOf(peerDs);
        var probePort = IsDefaultInstance(instance) ? port ?? 1433 : port;
        if (probePort is not null
            && !await ProbeTcpAsync(HostOf(peerDs), probePort.Value, TimeSpan.FromSeconds(3)).ConfigureAwait(false))
        {
            return $"对端 {HostOf(peerDs)}:{probePort} TCP 探测失败（SQL Server 未启动，或防火墙未放行该端口）。"
                + "命名实例请配置固定端口，并把 Instance 写成 .\\实例名,端口；防火墙需放行的是这个 TCP 端口";
        }

        string peerVersion;
        try
        {
            peerVersion = await Sql.ScalarAsync(peerTarget, ConnectionStringOf(job, peerDs),
                "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128))",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqlServerError err)
        {
            if (err.SqlErrorNumber is 18456 or 18452 or 18470 or 18471 or 4060)
            {
                return $"对端实例 {peerDs} 认证失败（{SafeMessage(err)}）：两节点必须使用同一个 SQL 登录名与同一口令"
                    + $"（Settings[SqlUser]/SaPassword 在两节点共享），且该登录名在对端具备 sysadmin 权限；"
                    + "集成认证时需在对端为运行 HotHA 服务的账户授权";
            }
            return $"对端实例 {peerDs} 连接失败：{SafeMessage(err)}"
                + "（命名实例请配置固定端口并写成 .\\实例名,端口；SQL Browser 未启动时驱动无法按实例名解析端口；"
                + "设置 Settings[Encrypt]/TrustServerCertificate 时两端 TLS 与证书配置须匹配）";
        }

        if (VersionCapabilities.TryParse(peerVersion, out var peerCaps) && peerCaps.Major < localCaps.Major)
        {
            return $"对端 SQL Server 版本（{peerCaps.Year}，{peerVersion}）低于本机（{localCaps.Year}，{localCaps.Major}）："
                + "备份不能还原到更低版本，本机做主节点时无法向对端种子。请把两端升级到同一版本，或让版本较高的一台担任备节点";
        }

        if (fileStreamContainers > 0)
        {
            var requiredLevel = hasFileTable ? 2 : 1; // 1=T-SQL 访问 FILESTREAM，2=支持 FileTable 的本地流式访问
            var levelText = "";
            try
            {
                levelText = await Sql.ScalarAsync(peerTarget, ConnectionStringOf(job, peerDs),
                    "SELECT CAST(SERVERPROPERTY('FilestreamConfiguredLevel') AS int)",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqlServerError) { /* 探测不到就不下结论 */ }
            if (int.TryParse(levelText.Trim(), out var level) && level < requiredLevel)
            {
                return $"数据库 {db} 含 FILESTREAM/内存优化容器" + (hasFileTable ? "与 FileTable" : "") + $"，而对端实例 {peerDs} 未启用相应级别的 FILESTREAM"
                    + $"（FilestreamConfiguredLevel={level}，需要 ≥{requiredLevel}），种子还原会失败。"
                    + "请在 SQL Server 配置管理器中对对端实例启用 FILESTREAM（FileTable 需勾选「允许 T-SQL 访问」与「启用文件流访问级别」），"
                    + "并执行 EXEC sp_configure 'filestream access level', " + requiredLevel + "; RECONFIGURE";
            }
        }
        return null;
    }

    private static bool IsDefaultInstance(string instance)
    {
        var inst = instance.Trim();
        return inst is "." or "(local)" or "(localhost)" or "localhost" || inst.IndexOf('\\') < 0;
    }

    /// <summary>
    /// 查询本库近 hours 小时内不由本模块产生的日志备份（msdb 备份历史；设备不在 BackupDir 下即视为外部）。
    /// 返回给用户看的摘要（空串=没有或查不到）。SQL Server 用跟踪标志 3226 关闭备份历史时查不到，此项检测即失效。
    /// </summary>
    private static async Task<string> DescribeForeignLogBackupsAsync(string target, string cs, string db, string root, int hours)
    {
        try
        {
            var rows = await Sql.QueryAsync(target, cs, BuildForeignLogBackupsSql(db, root, hours), CancellationToken.None).ConfigureAwait(false);
            if (rows.Count == 0) return "";
            var items = rows.Take(3).Select(r => r.TryGetValue("info", out var info) ? info : "").Where(s => s.Length > 0);
            var text = string.Join("；", items);
            return rows.Count > 3 ? text + $" 等 {rows.Count} 次" : text;
        }
        catch (SqlServerError) { return ""; }
    }

    /// <summary>
    /// LIKE 模式的转义符。不能取 \：它是 Windows 路径分隔符，`ESCAPE '\'` 会让前缀里每个 \ 去转义后面的字母、
    /// 末尾的 `\%` 变成字面百分号——模式于是匹配不到任何真实设备名，本模块自己的备份永远认不出来。
    /// </summary>
    internal const char LikeEscapeChar = '!';

    /// <summary>
    /// 文本进 LIKE 模式前的转义（转义符为 <see cref="LikeEscapeChar"/>）：路径白名单允许出现 ! _ % [，
    /// 它们与通配符同形，逐个转成字面量。先转义转义符自身，再转义其余三个。
    /// </summary>
    internal static string EscapeForLike(string text) =>
        text.Replace("!", "!!").Replace("[", "![").Replace("_", "!_").Replace("%", "!%");

    /// <summary>
    /// 本模块日志备份的设备名前缀（备份根目录 + 分隔符），与任务目录的拼接规则同源：
    /// BACKUP LOG 的设备名是 Path.Combine(BackupDir, 任务目录名, 文件名)，这里用同一个 API 取出「BackupDir 之后紧跟的分隔符」，
    /// 用户把 BackupDir 写成正斜杠或带尾分隔符时两者才一致。
    /// </summary>
    internal static string OwnBackupPrefix(string root)
    {
        var joined = Path.Combine(root, "x");
        return joined.Length > 0 ? joined[..^1] : root;
    }

    /// <summary>
    /// 外部日志备份查询。只统计「本模块最近一次日志备份之后」的：此前的外部备份已被之后的种子取代，不再影响当前链；
    /// 本模块还没有任何日志备份时取近 hours 小时。两处 LIKE 谓词各自带 ESCAPE（转义符按谓词生效，不跨谓词）。
    /// </summary>
    internal static string BuildForeignLogBackupsSql(string db, string root, int hours)
    {
        var pattern = SqlText.QuoteStringLiteral(EscapeForLike(OwnBackupPrefix(root)) + "%");
        var since = hours.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var own = $"LIKE {pattern} ESCAPE '{LikeEscapeChar}'";
        return "DECLARE @own datetime = (SELECT MAX(bs.backup_finish_date) FROM msdb.dbo.backupset bs "
            + "JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id "
            + $"WHERE bs.database_name = {SqlText.QuoteStringLiteral(db)} AND bs.type = 'L' AND mf.physical_device_name {own}); "
            + $"IF @own IS NULL SET @own = DATEADD(hour, -{since}, GETDATE()); "
            + "SELECT TOP (5) CONVERT(varchar(19), bs.backup_finish_date, 120) + ' 由 ' + ISNULL(bs.user_name, '?') + ' 备份到 ' "
            + " + ISNULL(mf.physical_device_name, '?') AS info "
            + "FROM msdb.dbo.backupset bs JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id "
            + $"WHERE bs.database_name = {SqlText.QuoteStringLiteral(db)} AND bs.type = 'L' AND bs.is_copy_only = 0 "
            + $"AND bs.backup_finish_date > @own AND ISNULL(mf.physical_device_name, '') NOT {own} "
            + "ORDER BY bs.backup_finish_date DESC";
    }

    private static void TryWriteAutoFixMarker(string taskDir, string originalModel)
    {
        try
        {
            Directory.CreateDirectory(taskDir);
            File.WriteAllText(Path.Combine(taskDir, AutoFixMarkerFileName), originalModel);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? ReadAutoFixMarker(string taskDir) => ReadTextSafe(Path.Combine(taskDir, AutoFixMarkerFileName));

    /// <summary>
    /// 种子的全量备份失败时，把由本模块切换过恢复模式的库改回去：留在 FULL 却没有任何备份，事务日志会一直增长。
    /// 返回是否执行了回切。
    /// </summary>
    private async Task<bool> RevertAutoFixAsync(string target, string cs, string db, string taskDir)
    {
        var original = ReadAutoFixMarker(taskDir);
        if (string.IsNullOrWhiteSpace(original)) return false;
        TryDeleteFile(Path.Combine(taskDir, AutoFixMarkerFileName));
        try
        {
            await Sql.ExecAsync(target, cs,
                $"ALTER DATABASE {SqlText.QuoteIdentifier(db)} SET RECOVERY {original!.Trim().ToUpperInvariant()}",
                CancellationToken.None).ConfigureAwait(false);
            EventSink.Warn($"数据库 {db} 的种子全量备份失败，已把恢复模式改回 {original.Trim()}（完整模式下没有备份会让事务日志持续增长）");
            return true;
        }
        catch (SqlServerError err)
        {
            EventSink.Error($"数据库 {db} 的种子全量备份失败，且回切恢复模式 {original!.Trim()} 也失败：{SafeMessage(err)}"
                + "——库仍处于完整恢复模式且没有任何备份，请手工处理：ALTER DATABASE … SET RECOVERY <原模式>，或尽快做一次全量备份");
            return false;
        }
    }

    /// <summary>
    /// 包含式数据库用户建议（C17 披露，限频 1 小时）：ValidateSettings 会被引擎每分钟重入，
    /// 无限频会在事件日志里刷屏。内容即「范围与限制」的用户可见披露。
    /// </summary>
    private static void EmitContainmentAdviceOnce(string jobId, string db)
    {
        lock (ContainmentAdviceAtUtc)
        {
            if (ContainmentAdviceAtUtc.TryGetValue(jobId, out var last)
                && DateTime.UtcNow - last < ContainmentAdviceInterval)
                return;
            ContainmentAdviceAtUtc[jobId] = DateTime.UtcNow;
        }
        EventSink.Warn(
            $"数据库 {db} 未启用包含式数据库用户（CONTAINMENT=NONE）：库内用户映射服务器级登录名，接管后依赖登录名同步。"
            + "本模块已默认开启登录名同步（Settings[SyncLogins]：SQL 认证登录名按 SID+密码哈希重建并持续同步到对端 master，Windows 登录/组按名重建），"
            + "如需彻底解耦可 ALTER DATABASE … SET CONTAINMENT = PARTIAL 并改用包含式用户。"
            + "注意：msdb 的 Agent 作业、链接服务器、服务器级配置不随同步，接管前请在对端预建或自行评估。");
    }

    private static string HostOf(string dataSource)
    {
        var host = dataSource.Split('\\', ',')[0];
        return host.Length > 0 ? host : dataSource;
    }

    private static int? PortOf(string dataSource)
    {
        var m = PortSuffixRegex.Match(dataSource);
        return m.Success && int.TryParse(m.Groups[1].Value, out var port) ? port : null;
    }

    /// <summary>测试注入点：对端 TCP 探测（生产恒为 null，走真实连接）。假环境里对端主机名不可解析，测试据此决定探测结果。</summary>
    internal static Func<string, int, bool>? TcpProbeOverride;

    private static async Task<bool> ProbeTcpAsync(string host, int port, TimeSpan timeout)
    {
        var probeHook = TcpProbeOverride;
        if (probeHook is not null) return probeHook(host, port);
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeout);
            // TcpClient 属 BCL：net10 轨 ConnectAsync(host, port, ct) 带 ct 重载，
            // net4x 轨只有无 ct 的 Task 重载，取消语义改由外层 Wait(cts.Token) 兜底
#if NET10_0_OR_GREATER
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
#else
            tcp.ConnectAsync(host, port).Wait(cts.Token);
#endif
            return true;
        }
        catch
        {
            return false;
        }
    }
}
