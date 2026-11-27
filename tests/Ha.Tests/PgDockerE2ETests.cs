using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.PostgreSql;
using Npgsql;
using Xunit;

namespace Ha.Tests;

/// <summary>opt-in 开关：HOTHA_E2E_DOCKER=1 才运行；minMajor/maxMajor 限定镜像大版本。默认全部跳过（不运行也不失败）。</summary>
public sealed class PgE2EFactAttribute : FactAttribute
{
    public PgE2EFactAttribute(int minMajor = 0, int maxMajor = 99)
    {
        if (Environment.GetEnvironmentVariable("HOTHA_E2E_DOCKER") != "1")
        {
            Skip = "opt-in 集成测试：设 HOTHA_E2E_DOCKER=1 且本机有 Docker 才运行";
            return;
        }
        var major = DockerPgPair.ImageMajor;
        if (major < minMajor || major > maxMajor)
            Skip = $"需要 PostgreSQL {minMajor}~{maxMajor} 的镜像（当前 {DockerPgPair.Image}）";
    }
}

/// <summary>
/// PostgreSQL Provider × 真实引擎（Docker 临时容器对）的 opt-in 集成测试。
/// 覆盖必须靠真实 PostgreSQL 才能确认的行为：standby 配置两层引用与复制槽消费（DBP-01 / 08）、恢复确认（DBP-12）、
/// 校验拦住 hba 缺 replication 条目（DBP-16）、接管新鲜度门控（DBP-03）、pg_rewind 后还原本机配置（DBP-13）、
/// pg_promote / pg_ctl promote（DBP-15）、持续写入下的追平（DBP-14）、完全镜像重做（DBP-06）、
/// 复制槽保留上限（DBP-01 / 17）、计划内切换钩子（冻结 / 排空）。
///
/// 环境变量：
///   HOTHA_E2E_DOCKER=1   开关（缺省跳过）
///   HOTHA_PG_IMAGE       镜像，缺省 postgres:16-alpine（每换一个大版本跑一轮）
///   HOTHA_PG_PORTS       宿主端口对，缺省 "45432,45433"（只绑 127.0.0.1）
/// 运行（经全局锁）：
///   set HOTHA_E2E_DOCKER=1 &amp; set HOTHA_PG_IMAGE=postgres:11-alpine &amp;
///   dotnet test tests/Ha.Tests -f net10.0-windows --filter "FullyQualifiedName~PgDockerE2ETests"
///
/// 容器以常驻的 sleep 为 1 号进程，PostgreSQL 由 docker exec pg_ctl 启停；data 目录在具名卷里，
/// 宿主机侧保留一份镜像目录（docker cp 双向同步）供 Provider 做真实的文件操作（改名备份、拷入种子、写 standby 配置）。
/// 数据库操作（探测、建槽、提升、状态读取）走真实 Npgsql 连接；跨节点传输用进程内文件拷贝模拟。
/// 容器只映射 127.0.0.1，测试进程退出时自动删除；上次异常退出留下的同名容器在启动前先清掉。
/// </summary>
[Collection("EnvSensitive")]
public class PgDockerE2ETests : IDisposable
{
    private readonly DockerPgPair _pair;
    private readonly string? _oldConfigDir;
    private readonly string _root;
    private readonly List<(PostgreSqlSyncProvider Provider, SyncJobDefinition Job)> _running = new();
    private readonly List<(string Level, string Message)> _events = new();

    public PgDockerE2ETests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hotha-pge2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldConfigDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        // 进程级缺省指到临时根：Provider 的后台监视循环在节点上下文（As）之外跑时，种子目录 / 状态文件也不会落到真实的 %ProgramData%
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _root);
        _pair = DockerPgPair.Ensure(_root);
        PgTools.RunOverride = RunToolAsync;
        PgTools.SkipPathLookup = true;
        PgTools.ProgramFilesRootsOverride = () => Array.Empty<string>();
        PostgreSqlSyncProvider.InstanceControlOverride = new DockerInstanceControl(_pair);
        // 只收紧复制槽整理的周期（生产 1 分钟）：其余等待窗口保持生产值，验证的就是真实时序下的行为
        PostgreSqlSyncProvider.SlotCheckInterval = TimeSpan.FromSeconds(3);
        Ha.Sync.PostgreSql.EventSink.OnEvent += Capture;
    }

    private void Capture(string level, string message) { lock (_events) _events.Add((level, message)); }

    private bool HasEvent(string level, string fragment)
    {
        lock (_events) return _events.Any(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));
    }

    public void Dispose()
    {
        Ha.Sync.PostgreSql.EventSink.OnEvent -= Capture;
        foreach (var (p, j) in _running)
        {
            try { p.StopAsync(j).GetAwaiter().GetResult(); } catch { /* 收尾 */ }
        }
        SyncRuntime.Configure(null, null, null);
        PgTools.RunOverride = null;
        PgTools.SkipPathLookup = false;
        PgTools.ProgramFilesRootsOverride = null;
        PostgreSqlSyncProvider.InstanceControlOverride = null;
        PostgreSqlSyncProvider.SlotCheckInterval = TimeSpan.FromMinutes(1);
        if (_oldConfigDir is not null) Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldConfigDir);
        else Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", null);
        try { Directory.Delete(_root, true); } catch { /* 尽力清理 */ }
    }

    // ---- 拓扑 ----

    private sealed class Topo
    {
        public DockerPgNode A = null!;
        public DockerPgNode B = null!;
        public string Id = "e2e" + Guid.NewGuid().ToString("N")[..6];
        public SyncJobDefinition JobA = null!;
        public SyncJobDefinition JobB = null!;
        public PostgreSqlSyncProvider ProvA = new();
        public PostgreSqlSyncProvider ProvB = new();
        public string BSeedDir => Path.Combine(B.ConfigDir, "pg-seed", Id);
    }

    /// <summary>两实例复位成「互不复制、可写、口令为特殊字符」的初始状态。</summary>
    private async Task<Topo> FreshAsync()
    {
        await _pair.ReinitAsync(_pair.A);
        await _pair.ReinitAsync(_pair.B);
        var t = new Topo { A = _pair.A, B = _pair.B };
        var bin = Path.Combine(_root, t.Id, "bin");
        Directory.CreateDirectory(bin);
        foreach (var tool in new[] { "pg_basebackup", "pg_rewind", "pg_ctl", "psql" })
            File.WriteAllBytes(Path.Combine(bin, tool + ".exe"), Array.Empty<byte>());
        t.JobA = JobFor(t.A, t.B, t.Id, bin);
        t.JobB = JobFor(t.B, t.A, t.Id, bin);
        return t;
    }

    private static SyncJobDefinition JobFor(DockerPgNode self, DockerPgNode peer, string id, string bin) => new()
    {
        Id = id, Kind = SyncKind.PostgreSql, Name = "pg-" + id,
        Settings = new Dictionary<string, string>
        {
            // 管理连接走宿主机映射端口；数据库之间互连走容器名与容器内端口
            [PgSettingKeys.Host] = "127.0.0.1", [PgSettingKeys.Port] = self.HostPort.ToString(),
            [PgSettingKeys.PeerHost] = "127.0.0.1", [PgSettingKeys.PeerPort] = peer.HostPort.ToString(),
            [PgSettingKeys.ReplicationHost] = peer.Name, [PgSettingKeys.ReplicationPort] = peer.HostPort.ToString(),
            [PgSettingKeys.User] = "postgres", [PgSettingKeys.Password] = DockerPgPair.Password,
            [PgSettingKeys.SlotName] = "hotha_slot", [PgSettingKeys.BinDir] = bin,
            [PgSettingKeys.DataDir] = self.MirrorDir,
        },
    };

    private async Task As(DockerPgNode node, DockerPgNode peer, Func<Task> action)
    {
        var old = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", node.ConfigDir);
        SyncRuntime.Configure(new FakePgTransfer(node.ConfigDir, peer.ConfigDir), peer.Name, node.Name);
        try { await action(); }
        finally
        {
            SyncRuntime.Configure(null, null, null);
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", old);
        }
    }

    private Task AsA(Topo t, Func<Task> action) => As(t.A, t.B, action);
    private Task AsB(Topo t, Func<Task> action) => As(t.B, t.A, action);

    private async Task<PostgreSqlSyncProvider> Start(PostgreSqlSyncProvider prov, SyncJobDefinition job, NodeRole role)
    {
        await prov.StartAsync(job, role, CancellationToken.None);
        _running.Add((prov, job));
        return prov;
    }

    private static async Task Until(Func<Task<bool>> condition, TimeSpan budget, string what)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        Assert.True(await condition(), $"{what}：{budget.TotalSeconds:0}s 内未成立");
    }

    /// <summary>A 推种子 → B 恢复并建立流复制。</summary>
    private async Task SeedAndRestoreAsync(Topo t)
    {
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        Assert.Null(err);
        // 备侧的恢复确认、失败重试与种子清理都跑在备侧 Provider 的监视循环里：整个过程都要在 B 的配置根目录下
        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        try { await AsB(t, () => Until(async () => t.ProvB.ReplicaReady(t.JobB) is null, TimeSpan.FromSeconds(90), "备侧恢复并建立流复制")); }
        catch (Exception) { throw new InvalidOperationException(await DescribeAsync(t), new Xunit.Sdk.XunitException("备侧恢复并建立流复制：90s 内未成立")); }
    }

    /// <summary>排障现场：备侧状态与事件、备库 standby 配置（口令打码）、备库 server.log 尾部。</summary>
    private async Task<string> DescribeAsync(Topo t)
    {
        var st = t.ProvB.GetStatus(t.Id);
        var auto = await t.B.RunAsync("cat", DockerPgPair.PgData + "/postgresql.auto.conf");
        var log = await t.B.RunAsync("tail", "-n", "12", DockerPgPair.PgData + "/server.log");
        var recv = t.B.Accepts() ? await t.B.ScalarAsync("select coalesce((select status from pg_stat_wal_receiver),'(无行)'), pg_is_in_recovery()::text") : "(不接受连接)";
        return $"备侧 State={st.State} Lag={st.Lag} Err={st.LastError}\n接收器={recv}\nauto.conf={auto.Out.Replace(DockerPgPair.Password, "***")}\nserver.log:\n{log.Out}";
    }

    // ---- 工具：容器内同版本客户端 ----

    private Task<(int, string)> RunToolAsync(string exe, IReadOnlyList<string> args, string password, CancellationToken ct)
        => _pair.RunToolAsync(exe, args, password, ct);

    // ================= 用例 =================

    [PgE2EFact]
    public async Task Seed_Restore_StreamsWithSlot_SpecialPassword()
    {
        var t = await FreshAsync();
        await AsA(t, async () => { await t.A.ExecAsync("create table public.t(i int); insert into public.t values (1),(2)"); });
        // 特殊字符口令下校验可过：psql 以复制协议连对端成功、大版本一致
        string? verr = null;
        await AsA(t, async () => verr = t.ProvA.ValidateSettings(t.JobA, true));
        Assert.Null(verr);

        await SeedAndRestoreAsync(t);

        Assert.Equal("True", await t.B.ScalarAsync("select pg_is_in_recovery()"));
        Assert.Equal("streaming", await t.B.ScalarAsync("select status from pg_stat_wal_receiver"));
        Assert.Equal("hotha_slot", await t.B.ScalarAsync("select slot_name from pg_stat_wal_receiver"));
        Assert.Equal("True", await t.A.ScalarAsync("select active from pg_replication_slots where slot_name='hotha_slot'"));
        // 备侧状态：追平即 CaughtUp、滞后 0（DBP-04 / 07）
        await Until(() => Task.FromResult(t.ProvB.GetStatus(t.Id).State == "CaughtUp" && t.ProvB.GetStatus(t.Id).LagSeconds == 0),
            TimeSpan.FromSeconds(10), "备侧报 CaughtUp 且滞后为 0");

        await t.A.ExecAsync("insert into public.t values (3)");
        await Until(async () => await t.B.ScalarAsync("select count(*) from public.t") == "3", TimeSpan.FromSeconds(20), "实时写入传播");
        // 槽被备库消费：restart_lsn 跟着前移，不再停在备份结束位置
        Assert.NotEqual("", await t.A.ScalarAsync("select coalesce(restart_lsn::text,'') from pg_replication_slots where slot_name='hotha_slot'"));
        if (DockerPgPair.ImageMajor >= 13) // wal_status 列 13 起才有
            Assert.Equal("reserved", await t.A.ScalarAsync("select wal_status from pg_replication_slots where slot_name='hotha_slot'"));
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        Assert.False(Directory.Exists(t.BSeedDir), "消费完的种子已清理");
    }

    [PgE2EFact]
    public async Task Restore_NotStreaming_KeepsSeedAndNotReady_ThenRecovers()
    {
        var t = await FreshAsync();
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        // 备库 standby 配置里的口令对不上主库：WAL 接收器永远连不上
        await t.A.ExecAsync("alter user postgres password 'rotated'");
        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        await AsB(t, () => Until(() => Task.FromResult(t.ProvB.GetStatus(t.Id).State == "Error"), TimeSpan.FromSeconds(60), "恢复未确认必须报错"));
        Assert.Contains("未确认", t.ProvB.GetStatus(t.Id).LastError);
        Assert.Equal("True", await t.B.ScalarAsync("select pg_is_in_recovery()")); // 以备库身份起来了
        Assert.True(Directory.Exists(t.BSeedDir), "种子保留给重试");
        await AsB(t, () =>
        {
            Assert.NotNull(t.ProvB.ReplicaReady(t.JobB));
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });

        await t.A.ExecWithPasswordAsync("rotated", $"alter user postgres password '{DockerPgPair.Password.Replace("'", "''")}'");
        await AsB(t, async () =>
        {
            await Until(() => Task.FromResult(t.ProvB.ReplicaReady(t.JobB) is null), TimeSpan.FromSeconds(90), "口令修好后恢复确认");
            await Until(() => Task.FromResult(!Directory.Exists(t.BSeedDir)), TimeSpan.FromSeconds(10), "确认成功后清种子");
        });
        Assert.Equal("streaming", await t.B.ScalarAsync("select status from pg_stat_wal_receiver"));
    }

    [PgE2EFact]
    public async Task Validate_BlocksWhenPeerLacksReplicationHbaRule()
    {
        var t = await FreshAsync();
        // EDB 安装器默认 pg_hba.conf 没有 replication 条目：普通管理连接能通，流复制永远建不起来
        await t.B.RunAsync("sh", "-c", $"sed -i '/^host replication/d' {DockerPgPair.PgData}/pg_hba.conf && psql -U postgres -p {t.B.HostPort} -d postgres -Atc \"select pg_reload_conf()\"");
        string? err = null;
        await AsA(t, async () => err = t.ProvA.ValidateSettings(t.JobA, true));
        Assert.NotNull(err);
        Assert.Contains("复制协议", err);
        Assert.Contains("pg_hba.conf", err);

        await t.B.RunAsync("sh", "-c", $"printf 'host replication all all md5\\n' >> {DockerPgPair.PgData}/pg_hba.conf && psql -U postgres -p {t.B.HostPort} -d postgres -Atc \"select pg_reload_conf()\"");
        await AsA(t, async () => Assert.Null(t.ProvA.ValidateSettings(t.JobA, true)));
    }

    [PgE2EFact]
    public async Task PlannedSwitchover_FreezeDrainPromoteDemote_RpoZero_LocalConfigsKept()
    {
        var t = await FreshAsync();
        await AsA(t, async () => { await t.A.ExecAsync("create table public.t(i int); insert into public.t values (generate_series(1,5000))"); });
        await SeedAndRestoreAsync(t);
        // 新主的配置与旧主不同（两机内存不同）：回切后旧主不能带着新主的配置运行。
        // ALTER SYSTEM 在备库上可写（进 postgresql.auto.conf），提升后生效
        await AsB(t, async () => { await t.B.ExecAsync("alter system set work_mem='16MB'"); });

        await AsA(t, async () => Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None)));
        Assert.Equal("on", await t.A.ScalarAsync("show default_transaction_read_only"));
        var readOnly = await Assert.ThrowsAsync<PostgresException>(() => t.A.ExecAsync("insert into public.t values (999999)"));
        Assert.Equal("25006", readOnly.SqlState); // read-only transaction：冻结之后业务写入被拒
        string? drain = null;
        await AsA(t, async () => drain = await t.ProvA.DrainToPeerAsync(t.JobA, TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Null(drain);

        await AsB(t, async () =>
        {
            Assert.True(await t.ProvB.CatchUpAsync(t.JobB, TimeSpan.FromSeconds(30), CancellationToken.None));
            Assert.Null(await t.ProvB.PromoteAsync(t.JobB));
        });
        Assert.Equal("False", await t.B.ScalarAsync("select pg_is_in_recovery()"));
        Assert.Equal("5000", await t.B.ScalarAsync("select count(*) from public.t"));
        await t.B.ExecAsync("insert into public.t values (5001)"); // 接管期间的写入

        string? demoteErr = null;
        await AsA(t, async () => demoteErr = await t.ProvA.DemoteAsync(t.JobA, t.B.Name));
        Assert.Null(demoteErr);
        await Until(async () => (await t.A.ScalarAsync("select coalesce((select status from pg_stat_wal_receiver),'')")) == "streaming",
            TimeSpan.FromSeconds(60), "旧主 rewind 后成为新主的流备");
        // 分叉被回退、接管期间的写入在旧主上补齐：两边行数一致
        await Until(async () => await t.A.ScalarAsync("select count(*) from public.t") == "5001", TimeSpan.FromSeconds(30), "接管期间的写入在旧主上补齐");
        Assert.Equal("5001", await t.B.ScalarAsync("select count(*) from public.t"));
        // 旧主保留自己的配置：work_mem 是本机缺省值，不是新主的 16MB。
        // （新主备库期间 ALTER SYSTEM 写进 auto.conf 的 work_mem 要 reload 才生效：提升本身不重读配置）
        await t.B.ExecAsync("select pg_reload_conf()");
        Assert.Equal("16MB", await t.B.ScalarAsync("show work_mem"));
        Assert.NotEqual("16MB", await t.A.ScalarAsync("show work_mem"));
        await AsA(t, async () => Assert.Null(await t.ProvA.UnfreezeWritesAsync(t.JobA, CancellationToken.None)));
        Assert.Equal("off", await t.A.ScalarAsync("show default_transaction_read_only"));
    }

    [PgE2EFact]
    public async Task LagGate_AllowsRightAfterPrimaryDeath_BlocksWhenWalUnreplayed()
    {
        var t = await FreshAsync();
        await SeedAndRestoreAsync(t);
        await Until(() => Task.FromResult(t.ProvB.GetStatus(t.Id).State == "CaughtUp"), TimeSpan.FromSeconds(10), "先追平");

        // 主库刚被硬杀：可能陈旧的时长很小，不阻断
        _pair.Kill(t.A);
        await Until(async () => (await t.B.ScalarAsync("select coalesce((select status from pg_stat_wal_receiver),'')")) != "streaming",
            TimeSpan.FromSeconds(90), "备库察觉主库断开");
        (TimeSpan? Lag, string? BlockReason) gate = default;
        await AsB(t, async () => gate = await t.ProvB.GetReplicaLagAsync(t.JobB, CancellationToken.None));
        Assert.Null(gate.BlockReason);
        Assert.True(gate.Lag is { } l && l < TimeSpan.FromSeconds(60), $"刚断开不应被当成陈旧：{gate.Lag}");

        // 链路断开且还有收下来没回放的 WAL：确定陈旧
        _pair.Restart(t.A);
        await Until(async () => (await t.B.ScalarAsync("select coalesce((select status from pg_stat_wal_receiver),'')")) == "streaming",
            TimeSpan.FromSeconds(120), "主库重启后备库重新 streaming");
        await t.B.ExecAsync("select pg_wal_replay_pause()");
        await t.A.ExecAsync("create table public.big as select generate_series(1,200000)");
        await Until(async () => await t.B.ScalarAsync("select (pg_last_wal_receive_lsn() <> pg_last_wal_replay_lsn())::text") == "true",
            TimeSpan.FromSeconds(30), "备库收到但未回放");
        _pair.Kill(t.A);
        await Until(async () => (await t.B.ScalarAsync("select coalesce((select status from pg_stat_wal_receiver),'')")) != "streaming",
            TimeSpan.FromSeconds(90), "备库察觉主库断开");
        (TimeSpan? Lag, string? BlockReason) behind = default;
        await AsB(t, async () => behind = await t.ProvB.GetReplicaLagAsync(t.JobB, CancellationToken.None));
        Assert.Null(behind.Lag);
        Assert.Contains("确定陈旧", behind.BlockReason);
        await t.B.ExecAsync("select pg_wal_replay_resume()");
    }

    [PgE2EFact]
    public async Task IdleSlotOverLimit_WalRetentionIsBounded()
    {
        var t = await FreshAsync();
        t.JobA.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "16"; // 上限 16MB
        await SeedAndRestoreAsync(t);
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); }); // 保留上限与闲置槽检查在主侧监视循环里
        Assert.Equal("True", await t.A.ScalarAsync("select active from pg_replication_slots where slot_name='hotha_slot'"));
        await t.B.StopAsync(); // 备机离线：槽闲置，主库继续写
        await t.A.ExecAsync("create table public.wal_hog as select generate_series(1,4000000)");
        await t.A.ExecAsync("checkpoint; checkpoint");

        if (DockerPgPair.ImageMajor >= 13)
        {
            // 13+：保留上限已写进 max_slot_wal_keep_size，WAL 超限后服务端在检查点把槽判为失效
            //（本模块的闲置槽告警只是在服务端动手之前先看见时的补充提示）
            try
            {
                await Until(async () => (await t.A.ScalarAsync("select coalesce(wal_status,'-') from pg_replication_slots where slot_name='hotha_slot'")) == "lost"
                        || HasEvent("WARN", "曾被服务端判为失效") || HasEvent("WARN", "复制槽 hotha_slot 已闲置"),
                    TimeSpan.FromSeconds(20), "槽被服务端判失效（随后被本模块重建并告警），或本模块告警");
            }
            catch (Xunit.Sdk.XunitException ex)
            {
                var pst = t.ProvA.GetStatus(t.Id);
                throw new Xunit.Sdk.XunitException(ex.Message + $"\n现场：主侧 State={pst.State} Lag={pst.Lag} Err={pst.LastError}\n"
                    + $"max_slot_wal_keep_size={await t.A.ScalarAsync("show max_slot_wal_keep_size")} source={await t.A.ScalarAsync("select source from pg_settings where name='max_slot_wal_keep_size'")}\n"
                    + $"槽={await t.A.ScalarAsync("select slot_name || ':' || active::text || ':' || coalesce(restart_lsn::text,'-') || ':' || coalesce(wal_status,'-') from pg_replication_slots")}\n"
                    + $"lsn={await t.A.ScalarAsync("select pg_current_wal_lsn()::text")}\n事件：\n{string.Join("\n", _events.Select(e => e.Level + ": " + e.Message))}");
            }
        }
        else
        {
            // 10~12：服务端没有这个机制，本模块按同一上限删除闲置槽释放 WAL
            await Until(async () => await t.A.ScalarAsync("select count(*) from pg_replication_slots where slot_name='hotha_slot'") == "0",
                TimeSpan.FromSeconds(20), "闲置槽超限被删除");
            Assert.True(HasEvent("WARN", "已删除该闲置复制槽"), string.Join(" | ", _events.Select(e => e.Message)));
        }
    }

    [PgE2EFact(13, 99)]
    public async Task SlotKeepLimit_AutoApplied_OnPrimaryStart()
    {
        var t = await FreshAsync();
        Assert.Equal("-1", await t.A.ScalarAsync("show max_slot_wal_keep_size"));
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(async () => (await t.A.ScalarAsync("show max_slot_wal_keep_size")) != "-1", TimeSpan.FromSeconds(15), "主角色启动即写入保留上限");
        var shown = await t.A.ScalarAsync("show max_slot_wal_keep_size");
        Assert.EndsWith("MB", shown);
        Assert.True(long.Parse(shown[..^2]) >= PgReplicationLogic.SlotKeepLimitMinMb);
        Assert.Equal("configuration file", await t.A.ScalarAsync("select source from pg_settings where name='max_slot_wal_keep_size'"));
    }

    [PgE2EFact]
    public async Task ForcedResync_OverwritesRunningStandby()
    {
        var t = await FreshAsync();
        await AsA(t, async () => { await t.A.ExecAsync("create table public.t(i int); insert into public.t values (1)"); });
        await SeedAndRestoreAsync(t);
        var parent = Path.GetDirectoryName(t.B.MirrorDir)!;

        await AsA(t, async () =>
        {
            NodeStateStore.SetInitialSyncDone(t.Id, false, "manual-resync"); // 引擎的「完全镜像」
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.True(RestoreCommand.Deserialize(File.ReadAllText(Path.Combine(t.BSeedDir, "hotha-restore.json")))!.Force);
        await AsB(t, async () => { await t.ProvB.StopAsync(t.JobB); await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        await AsB(t, () => Until(() => Task.FromResult(t.ProvB.ReplicaReady(t.JobB) is null), TimeSpan.FromSeconds(90), "强制重做后恢复"));
        Assert.Equal("streaming", await t.B.ScalarAsync("select status from pg_stat_wal_receiver"));
        // 旧 data 目录的清理由恢复成功后的后台任务做
        await Until(() => Task.FromResult(Directory.GetDirectories(parent, "pgdata.hotha-bak-*").Length == 1), TimeSpan.FromSeconds(10), "旧的 data 目录只留一份备份");
    }

    [PgE2EFact]
    public async Task CatchUp_SucceedsUnderContinuousWrites()
    {
        var t = await FreshAsync();
        await AsA(t, async () => { await t.A.ExecAsync("create table public.t(i int)"); });
        await SeedAndRestoreAsync(t);
        var cts = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await t.A.ExecAsync("insert into public.t values (1)"); } catch (Exception ex) when (ex is not OperationCanceledException) { }
                await Task.Delay(20);
            }
        });
        try
        {
            var ok = false;
            await AsB(t, async () => ok = await t.ProvB.CatchUpAsync(t.JobB, TimeSpan.FromSeconds(30), CancellationToken.None));
            Assert.True(ok, "持续写入下 30s 内应判追平");
        }
        finally { cts.Cancel(); await writer; }
    }

    [PgE2EFact(0, 11)]
    public async Task Promote_Pg10_11_UsesPgCtlPromote_AndStreamsViaRecoveryConf()
    {
        var t = await FreshAsync();
        await SeedAndRestoreAsync(t);
        var recovery = await t.B.RunAsync("cat", DockerPgPair.PgData + "/recovery.conf");
        Assert.Contains("standby_mode = 'on'", recovery.Out);
        Assert.Contains("primary_slot_name = 'hotha_slot'", recovery.Out);
        Assert.Contains("primary_conninfo = 'host=''" + t.A.Name + "''", recovery.Out);

        await t.A.StopAsync();
        string? err = null;
        await AsB(t, async () => err = await t.ProvB.PromoteAsync(t.JobB));
        Assert.Null(err);
        Assert.Equal("False", await t.B.ScalarAsync("select pg_is_in_recovery()"));
    }
}

/// <summary>一个容器节点：常驻 1 号进程 + 具名卷里的 data 目录 + 宿主机侧镜像目录。</summary>
public sealed class DockerPgNode
{
    public const string Psql = "psql";
    public const string LocalDb = "-h 127.0.0.1 -p 5432 -d postgres";

    public string Name { get; }
    public string Volume { get; }
    public int HostPort { get; }
    public string ConfigDir { get; }
    public string MirrorDir => Path.Combine(ConfigDir, "pgdata");

    internal DockerPgNode(string name, string volume, int hostPort, string configRoot)
    {
        Name = name;
        Volume = volume;
        HostPort = hostPort;
        ConfigDir = Path.Combine(configRoot, name);
        Directory.CreateDirectory(ConfigDir);
    }

    internal NpgsqlConnection Open(int timeout = 5) => new(PgConnString.Build("127.0.0.1", HostPort, "postgres", DockerPgPair.Password, timeout));

    public async Task ExecAsync(string sql)
    {
        await using var c = Open();
        await c.OpenAsync();
        using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>用指定口令执行（口令刚被改掉时用）。</summary>
    public async Task ExecWithPasswordAsync(string password, string sql)
    {
        await using var c = new NpgsqlConnection(PgConnString.Build("127.0.0.1", HostPort, "postgres", password, 10));
        await c.OpenAsync();
        using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string> ScalarAsync(string sql)
    {
        await using var c = Open();
        await c.OpenAsync();
        using var cmd = new NpgsqlCommand(sql, c);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }

    /// <summary>以 postgres 用户在容器里执行命令（不建管道等待：pg_ctl start 拉起的 postgres 会继承管道）。</summary>
    public Task<(int Code, string Out)> RunAsync(params string[] args) =>
        DockerProcess.Run(new[] { "exec", "-u", "postgres", Name }.Concat(args).ToArray(), timeoutSeconds: 240);

    /// <summary>是否接受连接。</summary>
    public bool Accepts()
    {
        try
        {
            using var c = Open(3);
            c.Open();
            return true;
        }
        catch (NpgsqlException) { return false; }
    }

    /// <summary>停实例（容器仍在：1 号进程是 sleep），然后把 data 目录同步到宿主机镜像目录。</summary>
    public async Task StopAsync()
    {
        await RunAsync("pg_ctl", "-D", DockerPgPair.PgData, "-m", "fast", "-w", "stop");
        await PullDataAsync();
    }

    /// <summary>把宿主机镜像目录推进容器后启动实例，等它接受连接。</summary>
    public async Task<string?> StartAsync()
    {
        var push = await PushDataAsync();
        if (push is not null) return push;
        var r = await RunAsync("pg_ctl", "-D", DockerPgPair.PgData, "-w", "-t", "120", "-l", DockerPgPair.PgData + "/server.log", "start");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (Accepts()) return null;
            await Task.Delay(500);
        }
        var log = await DockerProcess.Run(new[] { "exec", Name, "tail", "-n", "15", DockerPgPair.PgData + "/server.log" }, 30);
        return $"实例启动后不接受连接（pg_ctl 退出码 {r.Code}）: {r.Out}";
    }

    public async Task PullDataAsync()
    {
        Try.EmptyDirectory(MirrorDir);
        var r = await DockerProcess.Run(new[] { "cp", Name + ":" + DockerPgPair.PgData + "/.", MirrorDir }, 300);
        if (r.Code != 0) throw new InvalidOperationException("docker cp 拉取 data 目录失败: " + r.Out);
    }

    private async Task<string?> PushDataAsync()
    {
        if (!Directory.Exists(MirrorDir)) return "宿主机镜像目录不存在: " + MirrorDir;
        var clear = await DockerProcess.Run(new[] { "exec", "-u", "root", Name, "sh", "-c",
            $"find {DockerPgPair.PgData} -mindepth 1 -delete" }, 120);
        if (clear.Code != 0) return "清空容器 data 目录失败: " + clear.Out;
        var copy = await DockerProcess.Run(new[] { "cp", MirrorDir + "/.", Name + ":" + DockerPgPair.PgData }, 300);
        if (copy.Code != 0) return "docker cp 推送 data 目录失败: " + copy.Out;
        var own = await DockerProcess.Run(new[] { "exec", "-u", "root", Name, "sh", "-c",
            $"chown -R postgres:postgres {DockerPgPair.PgData} && chmod 700 {DockerPgPair.PgData}" }, 120);
        return own.Code != 0 ? "修正 data 目录属主失败: " + own.Out : null;
    }
}

internal static class Try
{
    public static void EmptyDirectory(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
    }
}

/// <summary>一对临时 PostgreSQL 容器（只映射 127.0.0.1），整个测试进程共用；进程退出时删除。</summary>
public sealed class DockerPgPair
{
    public const string Network = "hotha-pg-e2e";
    /// <summary>一次性测试口令：故意带空格、单引号、反斜杠（DBP-08）。</summary>
    public const string Password = "HotHA 'E2E'\\2026 pwd";
    public const string PgData = "/var/lib/postgresql/data";

    private static DockerPgPair? _current;

    public DockerPgNode A { get; }
    public DockerPgNode B { get; }

    public static string Image => Environment.GetEnvironmentVariable("HOTHA_PG_IMAGE") ?? "postgres:16-alpine";

    public static int ImageMajor => int.Parse(new string(Image.Substring(Image.IndexOf(':') + 1).TakeWhile(char.IsDigit).ToArray()));

    private DockerPgPair(string root, int portA, int portB)
    {
        A = new DockerPgNode("hotha-pg-e2e-a", "hotha-pg-e2e-vol-a", portA, root);
        B = new DockerPgNode("hotha-pg-e2e-b", "hotha-pg-e2e-vol-b", portB, root);
    }

    public static DockerPgPair Ensure(string root)
    {
        if (_current is not null) return _current;
        var ports = (Environment.GetEnvironmentVariable("HOTHA_PG_PORTS") ?? "45432,45433").Split(',');
        var pair = new DockerPgPair(root, int.Parse(ports[0]), int.Parse(ports[1]));
        pair.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove();
        return _current = pair;
    }

    private static void Remove()
    {
        DockerProcess.Run(new[] { "rm", "-f", "hotha-pg-e2e-a", "hotha-pg-e2e-b" }, 60).GetAwaiter().GetResult();
        DockerProcess.Run(new[] { "volume", "rm", "hotha-pg-e2e-vol-a", "hotha-pg-e2e-vol-b" }, 60).GetAwaiter().GetResult();
        DockerProcess.Run(new[] { "network", "rm", Network }, 60).GetAwaiter().GetResult();
    }

    private void Start()
    {
        Remove(); // 上次异常退出留下的同名容器/卷/网络
        Run(new[] { "network", "create", Network }, 60);
        foreach (var n in new[] { A, B })
        {
            // 1 号进程是 sleep：PostgreSQL 的启停一律经 docker exec pg_ctl，停库时容器不会跟着退出。
            // 容器内端口 = 宿主映射端口：Provider 会把任务里的本机端口写进 standby 配置，两者必须一致
            var r = Run(new[]
            {
                "run", "-d", "--name", n.Name, "--network", Network, "-p", $"127.0.0.1:{n.HostPort}:{n.HostPort}",
                "-v", n.Volume + ":" + PgData, Image, "sleep", "infinity",
            }, 300);
            if (r.Code != 0) throw new InvalidOperationException("docker run 失败: " + r.Out);
        }
    }

    /// <summary>复位一个实例：清空 data 目录 → initdb（口令走 pwfile，不经命令行）→ 写入前置配置 → 启动 → 拉到镜像目录。</summary>
    public async Task ReinitAsync(DockerPgNode n)
    {
        // 上一个用例可能硬杀过这个容器（1 号进程没了容器就退出）：先拉起来
        await DockerProcess.Run(new[] { "start", n.Name }, 60);
        await n.RunAsync("pg_ctl", "-D", PgData, "-m", "immediate", "-w", "stop");
        var reset = await DockerProcess.Run(new[]
        {
            "exec", "-i", "-u", "postgres", n.Name, "sh", "-c",
            "find " + PgData + " -mindepth 1 -delete && chmod 700 " + PgData
            + " && cat > /tmp/hotha-pw && initdb -D " + PgData + " -U postgres --pwfile=/tmp/hotha-pw --auth-local=trust --auth-host=md5 >/tmp/hotha-initdb.log 2>&1"
            + " && rm -f /tmp/hotha-pw"
            // \047 是 printf 的八进制单引号：避免在单引号串里再嵌单引号
            + " && printf 'listen_addresses = \\047*\\047\\nport = " + n.HostPort + "\\nwal_log_hints = on\\nmax_wal_senders = 10\\n" + (ImageMajor >= 13 ? "wal_keep_size = '512MB'" : "wal_keep_segments = 32") + "\\n' >> " + PgData + "/postgresql.auto.conf"
            + " && printf 'host all all all md5\\nhost replication all all md5\\n' >> " + PgData + "/pg_hba.conf"
            + " || { cat /tmp/hotha-initdb.log; exit 1; }",
        }, 240, stdin: Password + "\n");
        if (reset.Code != 0) throw new InvalidOperationException(n.Name + " initdb 失败: " + reset.Out);

        var start = await n.RunAsync("pg_ctl", "-D", PgData, "-w", "-t", "120", "-l", PgData + "/server.log", "start");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline && !n.Accepts()) await Task.Delay(500);
        if (!n.Accepts()) throw new InvalidOperationException(n.Name + " 启动失败: " + start.Out);
        await n.PullDataAsync();
    }

    /// <summary>硬杀主库：杀掉 1 号进程，整个 PID 命名空间随之消失（等价于断电）。</summary>
    public void Kill(DockerPgNode n) => DockerProcess.Run(new[] { "kill", n.Name }, 60).GetAwaiter().GetResult();

    /// <summary>容器重启后 1 号进程是 sleep，库不会自己起来（供「备库追不上」场景使用）。</summary>
    public void Restart(DockerPgNode n)
    {
        DockerProcess.Run(new[] { "start", n.Name }, 60).GetAwaiter().GetResult();
        n.RunAsync("pg_ctl", "-D", PgData, "-w", "-t", "120", "-l", PgData + "/server.log", "start").GetAwaiter().GetResult();
    }

    // ---- Provider 的工具调用改走容器内同版本客户端 ----

    private DockerPgNode Current()
    {
        var cfg = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        return new[] { A, B }.First(n => !string.IsNullOrEmpty(cfg) && Path.GetFileName(cfg).Equals(n.Name, StringComparison.OrdinalIgnoreCase));
    }

    private DockerPgNode PeerOf(DockerPgNode self) => self == A ? B : A;

    /// <summary>宿主机参数（地址 / 端口 / 目录）换成容器内的对应物后在容器里执行；口令经 PGPASSWORD 环境变量。</summary>
    public async Task<(int, string)> RunToolAsync(string exe, IReadOnlyList<string> args, string password, CancellationToken ct)
    {
        var tool = Path.GetFileNameWithoutExtension(exe);
        var self = Current();
        var a = args.ToList();
        switch (tool)
        {
            case "pg_basebackup":
            {
                var dest = a[a.IndexOf("-D") + 1];
                var inner = "/tmp/hotha-seed";
                a[a.IndexOf("-D") + 1] = inner;
                await DockerProcess.Run(new[] { "exec", "-u", "root", self.Name, "rm", "-rf", inner }, 60);
                var r = await DockerProcess.Run(new[] { "exec", "-u", "postgres", "-e", "PGPASSWORD=" + password, self.Name, tool }.Concat(a).ToArray(), 3600);
                if (r.Code != 0) return (r.Code, r.Out);
                Directory.CreateDirectory(dest);
                var cp = await DockerProcess.Run(new[] { "cp", self.Name + ":" + inner + "/.", dest }, 600);
                await DockerProcess.Run(new[] { "exec", "-u", "root", self.Name, "rm", "-rf", inner }, 60);
                return cp.Code != 0 ? (cp.Code, "导出基础备份失败: " + cp.Out) : (0, "");
            }
            case "pg_rewind":
            {
                var a2 = a.ToList();
                a2[a2.IndexOf("-D") + 1] = PgData;
                var r = await DockerProcess.Run(new[] { "exec", "-u", "postgres", "-e", "PGPASSWORD=" + password, self.Name, tool }.Concat(a2).ToArray(), 1800);
                await self.PullDataAsync(); // rewind 改的是容器里的 data 目录：同步回宿主机镜像，供后续的配置还原
                return (r.Code, r.Out);
            }
            case "pg_ctl":
            {
                var a3 = a.ToList();
                a3[a3.IndexOf("-D") + 1] = PgData;
                return await DockerProcess.Run(new[] { "exec", "-u", "postgres", self.Name, tool }.Concat(a3).ToArray(), 300);
            }
            case "psql":
            {
                var d = a[a.IndexOf("-d") + 1];
                // 宿主机侧的对端地址（127.0.0.1）→ 对端容器名（端口相同：容器内端口 = 宿主映射端口）
                var rebuilt = System.Text.RegularExpressions.Regex.Replace(d, @"host='[^']*'", "host='" + PeerOf(self).Name + "'");
                return await DockerProcess.Run(new[] { "exec", "-u", "postgres", "-e", "PGPASSWORD=" + password, self.Name, "psql", "-d", rebuilt, "-A", "-t", "-c", "IDENTIFY_SYSTEM" }, 60);
            }
            default:
                return (127, "E2E 工具映射不认识 " + tool);
        }
    }

    private static (int Code, string Out) Run(string[] args, int timeoutSeconds) => DockerProcess.Run(args, timeoutSeconds).GetAwaiter().GetResult();
}

internal static class DockerProcess
{
    public static async Task<(int Code, string Out)> Run(string[] args, int timeoutSeconds, string? stdin = null)
    {
        var psi = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            RedirectStandardInput = stdin is not null,
        };
        ProcessCompat.SetArguments(psi, args);
        using var p = Process.Start(psi)!;
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close(); // 关闭 stdin：容器里的 cat 才会等到 EOF
        }
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        var wait = p.WaitForExitAsync();
        if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != wait)
        {
            try { ProcessCompat.KillEntireProcessTree(p); } catch { /* 已退出 */ }
            return (-1, "docker 命令超时");
        }
        await Task.WhenAll(outTask, errTask);
        return (p.ExitCode, (outTask.Result + errTask.Result).Trim());
    }
}

/// <summary>Provider 的实例操作落在容器上：服务名 = 容器名，data 目录 = 宿主机镜像目录。</summary>
internal sealed class DockerInstanceControl : IPgInstanceControl
{
    private readonly DockerPgPair _pair;
    internal DockerInstanceControl(DockerPgPair pair) => _pair = pair;

    private DockerPgNode? Current()
    {
        var cfg = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        return new[] { _pair.A, _pair.B }.FirstOrDefault(n => !string.IsNullOrEmpty(cfg)
            && Path.GetFileName(cfg).Equals(n.Name, StringComparison.OrdinalIgnoreCase));
    }

    public List<string> FindServiceNames() => Current() is { } n ? new List<string> { n.Name } : new List<string>();
    public string? PickService(List<string> services, PgVersion? ver) => services.FirstOrDefault();
    public string? ProbeDataDir(string serviceName) => new[] { _pair.A, _pair.B }.First(n => n.Name == serviceName).MirrorDir;
    public string? QueryState(string serviceName) => new[] { _pair.A, _pair.B }.First(n => n.Name == serviceName).Accepts() ? "RUNNING" : "STOPPED";

    public async Task<string?> StopAsync(string serviceName, TimeSpan? timeout = null)
    {
        await new[] { _pair.A, _pair.B }.First(n => n.Name == serviceName).StopAsync();
        return null;
    }

    public Task<string?> StartAsync(string serviceName, TimeSpan? timeout = null) =>
        new[] { _pair.A, _pair.B }.First(n => n.Name == serviceName).StartAsync();
}
