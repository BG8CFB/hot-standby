using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// PostgreSQL Provider 的备侧恢复确认与角色迁移流程（假世界）：恢复未建立流复制不得宣告成功（DBP-12）、
/// 备侧状态与滞后读数（DBP-04 / 07）、接管新鲜度门控（DBP-03）、降级重指后启动失败不得标就绪（DBP-05）、
/// 完全镜像真的重做（DBP-06）、追平判定（DBP-14）、升主返回值核对与版本兜底（DBP-15）、rewind 后还原本机配置（DBP-13）、
/// 计划内切换钩子（冻结 / 排空 / 解除的幂等与取消）。
/// </summary>
[Collection("EnvSensitive")]
public class PgRoleFlowTests : PgFlowBase
{
    private static string ReadText(string path) => File.ReadAllText(path);

    // ================= DBP-12 恢复确认 =================

    [Fact]
    public async Task Restore_NotStreaming_KeepsSeedAndStaysNotReady_ThenRecoversWithoutRecopy()
    {
        var t = NewTopo();
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        t.A.Db.Password = "rotated"; // 备库 standby 配置里的口令对不上主库：WAL 接收器永远连不上
        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });

        await Until(() => t.ProvB.GetStatus(t.Id).State == "Error", TimeSpan.FromSeconds(10), "恢复未确认必须报错");
        var st = t.ProvB.GetStatus(t.Id);
        Assert.Contains("未确认", st.LastError);
        Assert.Contains("接收器", st.LastError);

        // 实例以备库身份起来了，但没建立流复制：不得删种子、不得标就绪
        Assert.True(t.B.Db.InRecovery);
        Assert.True(Directory.Exists(t.BSeedDir), "种子要保留给重试");
        Assert.True(File.Exists(t.BCmd), "命令文件要保留给重试");
        Assert.Single(SiblingDirs(t.BData, ".hotha-bak-")); // 旧 data 目录备份可回退
        await AsB(t, () =>
        {
            Assert.NotNull(t.ProvB.ReplicaReady(t.JobB));
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });

        // 修好口令：监视循环退避后只重新确认，不再停库/拷贝，也不需要主侧重推
        t.A.Db.Password = "pw";
        World.Refresh();
        await AsB(t, async () => // 监视循环的后续处理要在 B 的配置根目录下进行（种子路径随配置根目录）
        {
            await Until(() => t.ProvB.ReplicaReady(t.JobB) is null, TimeSpan.FromSeconds(15), "口令修好后恢复确认");
            await Until(() => !Directory.Exists(t.BSeedDir), TimeSpan.FromSeconds(5), "确认成功才清两端种子");
            Assert.True(NodeStateStore.GetInitialSyncDone(t.Id));
        });
        await Until(() => SiblingDirs(t.BData, ".hotha-bak-").Count == 1, TimeSpan.FromSeconds(5), "旧备份只保留一份");
        Assert.Equal(1, ToolCallsFor("pg_basebackup"));
    }

    // ================= DBP-04 / DBP-07 备侧状态与滞后读数 =================

    [Fact]
    public async Task Standby_IdlePrimary_ReportsCaughtUpWithZeroLag_NoFalseAlarm_SyncingWhenDisconnected()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        // 主库三天没有写入：最后一条已回放事务是三天前，但接收器 streaming 且已追平
        t.A.Db.LastWriteUtc = DateTime.UtcNow.AddDays(-3);
        World.Refresh();
        // 恢复成功那一刻状态已是 CaughtUp；滞后读数要等监视循环的下一拍刷新（每 2s）
        await Until(() => t.ProvB.GetStatus(t.Id).State == "CaughtUp" && t.ProvB.GetStatus(t.Id).LagSeconds == 0, TimeSpan.FromSeconds(8), "追平的备库应报 CaughtUp 且滞后为 0");
        var st = t.ProvB.GetStatus(t.Id);
        Assert.Equal(0, st.LagSeconds); // 不再把延迟报成 250000s
        Assert.Contains("已追平", st.Lag);
        Assert.False(HasEvent("WARN", "同步滞后"), string.Join("\n", Events().Select(e => e.Message)));

        World.Stop(t.A.Db); // 主库不可达：接收器不在 streaming → 不能满足自动回切门控
        await Until(() => t.ProvB.GetStatus(t.Id).State == "Syncing", TimeSpan.FromSeconds(8), "断开后应报 Syncing");
        st = t.ProvB.GetStatus(t.Id);
        Assert.Null(st.LagSeconds);
        Assert.Contains("未连接", st.Lag);
    }

    [Fact]
    public async Task Monitor_LocalPgUnreachable_ReportsErrorAfterThreeFailures_ThenRecovers()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        World.Stop(t.B.Db); // 本机 PG 停了
        await Until(() => t.ProvB.GetStatus(t.Id).State == "Error", TimeSpan.FromSeconds(10), "连不上本机库应置 Error");
        Assert.Contains("无法连接本机 PostgreSQL", t.ProvB.GetStatus(t.Id).LastError);
        Assert.True(HasEvent("ERROR", "无法连接本机 PostgreSQL"), string.Join("\n", Events().Select(e => e.Message)));

        Assert.Null(World.Start(t.B.Db)); // 恢复后仍是备库配置 → 重新 streaming
        await Until(() => t.ProvB.GetStatus(t.Id).State != "Error", TimeSpan.FromSeconds(10), "恢复后应脱离 Error");
        Assert.True(HasEvent("INFO", "已恢复连接"));
    }

    // ================= DBP-03 接管新鲜度门控 =================

    [Fact]
    public async Task LagGate_AllowsRightAfterPrimaryDeath_BlocksWhenWalUnreplayed()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await Until(() => t.ProvB.GetStatus(t.Id).State == "CaughtUp", TimeSpan.FromSeconds(8), "先追平");

        // 主库刚死几秒：可能陈旧的时长很小，交给引擎按 MaxReplicaLagSec 放行
        World.Stop(t.A.Db);
        await Until(() => t.ProvB.GetStatus(t.Id).State == "Syncing", TimeSpan.FromSeconds(8), "观测到断开");
        (TimeSpan? Lag, string? BlockReason) gate = default;
        await AsB(t, async () => gate = await t.ProvB.GetReplicaLagAsync(t.JobB, CancellationToken.None));
        var (lag, block) = gate;
        Assert.Null(block);
        Assert.NotNull(lag);
        Assert.True(lag!.Value < TimeSpan.FromSeconds(60), $"刚断开不应被当成陈旧：{lag}");

        // 链路断开且还有收下来没回放的 WAL：确定陈旧，阻断
        Assert.Null(World.Start(t.A.Db));
        World.LagBytes = 16384;
        World.Write(t.A.Db, 4);
        World.Stop(t.A.Db);
        (TimeSpan? Lag, string? BlockReason) behind = default;
        await AsB(t, async () => behind = await t.ProvB.GetReplicaLagAsync(t.JobB, CancellationToken.None));
        Assert.Null(behind.Lag);
        Assert.Contains("确定陈旧", behind.BlockReason);

        // 主库角色：门控无意义
        World.LagBytes = 0;
        Assert.Null(World.Start(t.A.Db));
        (TimeSpan? Lag, string? BlockReason) primary = default;
        await AsA(t, async () => primary = await t.ProvA.GetReplicaLagAsync(t.JobA, CancellationToken.None));
        Assert.Null(primary.Lag);
        Assert.Null(primary.BlockReason);
    }

    // ================= DBP-14 追平 =================

    [Fact]
    public async Task CatchUp_SucceedsUnderContinuousWrites()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        // 主库持续写入（每 30ms 一笔）：与「主库当前位点严格相等」永远碰不上
        var cts = new CancellationTokenSource();
        var writer = Task.Run(async () => { while (!cts.IsCancellationRequested) { World.Write(t.A.Db); await Task.Delay(30); } });
        try
        {
            var ok = false;
            await AsB(t, async () => ok = await t.ProvB.CatchUpAsync(t.JobB, TimeSpan.FromSeconds(3), CancellationToken.None));
            Assert.True(ok, "持续写入下 3s 内应判追平");
            Assert.Equal("CaughtUp", t.ProvB.GetStatus(t.Id).State);
        }
        finally { cts.Cancel(); await writer; }
    }

    // ================= DBP-05 / DBP-13 降级重指 =================

    /// <summary>A 主 B 备 → B 提升为新主；A 变成「离线翻转的旧主」。</summary>
    private async Task FailoverToB(Topo t)
    {
        await SeedAndRestore(t);
        await AsB(t, async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        World.Write(t.B.Db, 3); // 新主上有接管期间的写入
        Assert.False(t.B.Db.InRecovery);
    }

    [Fact]
    public async Task Demote_InstanceFailsToStartAfterRewind_ReturnsError_KeepsNotReady()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.A.Db.StartFailure = "启动服务 postgresql-x64-16 超时（>60s，当前状态 STOPPED）";
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));

        Assert.NotNull(err); // 启动失败不能悄悄算成功
        Assert.Contains("启动失败", err);
        var st = t.ProvA.GetStatus(t.Id);
        Assert.Equal("Error", st.State);
        Assert.Contains("pg_rewind 已完成", st.LastError);
        Assert.False(t.A.Db.Running);
        await AsA(t, () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA)); // PG 停着的节点不得判就绪
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            Assert.False(t.ProvA.GetStatus(t.Id).InitialSyncDone);
            return Task.CompletedTask;
        });
        // 引擎随后以备角色启动：不得凭「rewindErr is null」把它标就绪
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Standby); });
        Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
        Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
        // R3MP2-02：rewind 已完成但其后失败的降级同样置了重试标记——备角色启动即再试一次 pg_rewind
        //（幂等、代价远低于全量重种子），而不是把已 rewind 的节点晾去等种子
        Assert.True(ToolCallsFor("pg_rewind") >= 2, "备角色启动应重试降级（再次 pg_rewind）：" + string.Join("\n", World.ToolCalls));
    }

    [Fact]
    public async Task Demote_StartedButNotInRecovery_ReturnsError_KeepsNotReady()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.A.Db.IgnoreStandbyConfig = true; // 实例起来了，却以可写模式运行（不是恢复后的 data 目录 / standby 标识没生效）
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Contains("未进入恢复态", err);
        Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
        Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
    }

    [Fact]
    public async Task Demote_RewindFailure_MarksForReseed_KeepsInstanceStopped_Warns()
    {
        var t = NewTopo();
        await FailoverToB(t);
        World.RewindFails = true;
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Null(err); // 本机已是待种子的备机，不是引擎要中止的错误
        var st = t.ProvA.GetStatus(t.Id);
        Assert.Equal("Idle", st.State);
        Assert.Contains("pg_rewind 失败", st.Lag);
        Assert.Contains("待重新种子", st.Lag);
        Assert.False(t.A.Db.Running); // 不伪造 standby：保持停止，等主侧重种子
        Assert.True(HasEvent("WARN", "pg_rewind 失败"), string.Join("\n", Events().Select(e => e.Message)));
        await AsA(t, () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });
        // 新主的 reconcile 看到对端没有副本 → 需要重新种子
        await AsB(t, async () => Assert.False(await t.ProvB.PeerHasReplicaAsync(t.JobB, CancellationToken.None)));
    }

    [Fact]
    public async Task Demote_RestoresLocalConfigsAfterRewind_AndStreamsFromNewPrimary()
    {
        var t = NewTopo();
        await FailoverToB(t);
        // 新主的配置与旧主不同：两机内存/盘符/访问控制不一样
        File.AppendAllText(Path.Combine(t.BData, "pg_hba.conf"), "# new-primary-hba\n");
        File.AppendAllText(Path.Combine(t.BData, "postgresql.conf"), "# new-primary-conf\n");
        File.AppendAllText(Path.Combine(t.BData, "postgresql.auto.conf"), "shared_buffers = '1GB'\n");

        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Null(err);

        // pg_rewind 把新主的整套配置拷了过来：旧主必须换回自己的，只在 auto.conf 追加复制项
        var hba = ReadText(Path.Combine(t.A.Db.DataDir, "pg_hba.conf"));
        Assert.Contains("# local pg_hba.conf", hba);
        Assert.DoesNotContain("new-primary-hba", hba);
        Assert.DoesNotContain("new-primary-conf", ReadText(Path.Combine(t.A.Db.DataDir, "postgresql.conf")));
        var auto = ReadText(Path.Combine(t.A.Db.DataDir, "postgresql.auto.conf"));
        Assert.Contains("work_mem = '8MB'", auto);
        Assert.DoesNotContain("shared_buffers = '1GB'", auto);
        Assert.Contains("primary_conninfo = 'host=''127.0.0.1'' port=''45433''", auto);
        Assert.Contains("primary_slot_name = 'hotha_slot'", auto);
        Assert.True(File.Exists(Path.Combine(t.A.Db.DataDir, "standby.signal")));

        // 旧主确实成为新主的流备，并被标记为持有完整副本
        Assert.True(t.A.Db.InRecovery && t.A.Db.ReceiverStatus == "streaming", t.ProvA.GetStatus(t.Id).Lag);
        Assert.True(t.B.Db.Slots["hotha_slot"].Active);
        await AsA(t, () =>
        {
            Assert.Null(t.ProvA.ReplicaReady(t.JobA));
            Assert.True(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });
        // 配置快照留在 data 目录之外（pg_rewind 会删 data 目录里源库没有的文件），并只保留有限份数
        Assert.Single(SiblingDirs(t.A.Db.DataDir, ".hotha-cfgbak-"));
        Assert.Empty(Directory.GetDirectories(t.A.Db.DataDir, "hotha-*"));
    }

    [Fact]
    public async Task Demote_WrongDataDir_AbortsBeforeTouchingAnything()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.JobA.Settings[PgSettingKeys.DataDir] = Path.Combine(Root, "not-a-data-dir");
        Directory.CreateDirectory(t.JobA.Settings[PgSettingKeys.DataDir]);
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Contains("不是 PostgreSQL data 目录", err);
        Assert.True(t.A.Db.Running); // 没有被停掉
        Assert.DoesNotContain(World.ToolCalls, c => c.StartsWith("pg_rewind.exe ", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigBackups_KeepOnlyNewestTwo()
    {
        var data = Path.Combine(Root, "cfg", "pgdata");
        Directory.CreateDirectory(data);
        for (var i = 0; i < 4; i++) Directory.CreateDirectory(data + ".hotha-cfgbak-2026010" + i + "-000000");
        Directory.CreateDirectory(data + ".hotha-bak-20260101-000000"); // data 目录备份不受它影响
        PostgreSqlSyncProvider.PruneSiblingBackups(data, ".hotha-cfgbak-", 2);
        var left = SiblingDirs(data, ".hotha-cfgbak-");
        Assert.Equal(2, left.Count);
        Assert.Contains("20260102", left[0]);
        Assert.Contains("20260103", left[1]);
        Assert.Single(SiblingDirs(data, ".hotha-bak-"));
    }

    // ================= DBP-06 完全镜像 =================

    [Fact]
    public async Task ForcedResync_RepushesEvenWhenPeerIsStreaming_AndStandbyRestoresOverHealthyReplica()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(1, ToolCallsFor("pg_basebackup")); // 对端健康：普通 reconcile 跳过

            // 引擎的「完全镜像」只做一件事：把落盘的已完成标记置回 false；内存里仍是 true
            NodeStateStore.SetInitialSyncDone(t.Id, false, "manual-resync");
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(2, ToolCallsFor("pg_basebackup")); // 这次真的重做了全量
        Assert.True(RestoreCommand.Deserialize(File.ReadAllText(t.BCmd))!.Force, "命令文件要带强制标志");
        Assert.True(HasEvent("WARN", "完全镜像"), string.Join("\n", Events().Select(e => e.Message)));
        await AsA(t, () =>
        {
            Assert.True(t.ProvA.GetStatus(t.Id).InitialSyncDone); // 送达后恢复
            Assert.False(File.Exists(PostgreSqlSyncProvider.ResyncMarkerPath(t.Id)));
            return Task.CompletedTask;
        });

        // 备机此刻是健康流备：没有强制标志时它会忽略种子；有标志必须推倒重灌
        await AsB(t, async () => { await t.ProvB.StopAsync(t.JobB); await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        Assert.True(t.ProvB.ReplicaReady(t.JobB) is null, t.ProvB.GetStatus(t.Id).LastError);
        Assert.True(t.B.Db.ReceiverStatus == "streaming");
        await Until(() => SiblingDirs(t.BData, ".hotha-bak-").Count == 1, TimeSpan.FromSeconds(5), "旧备份只保留一份");
        Assert.False(Directory.Exists(t.BSeedDir));
    }

    [Fact]
    public async Task ForcedResync_RequestSurvivesProviderRestart_LostStateFileIsNotARequest()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        World.BaseBackupFails = true;
        await AsA(t, async () =>
        {
            NodeStateStore.SetInitialSyncDone(t.Id, false, "manual-resync");
            var err = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
            Assert.Contains("pg_basebackup 失败", err);
            Assert.False(t.ProvA.GetStatus(t.Id).InitialSyncDone);
            Assert.True(File.Exists(PostgreSqlSyncProvider.ResyncMarkerPath(t.Id)), "请求未完成：标记文件要留住");
        });

        // 服务重启 = 新的 Provider 实例（内存标记丢失）；内存与落盘都是 false，只靠标记文件识别
        World.BaseBackupFails = false;
        await Task.Delay(2300); // 过退避
        await AsA(t, async () =>
        {
            var fresh = new PostgreSqlSyncProvider();
            Assert.Null(await fresh.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.True(HasEvent("WARN", "进入完全镜像"));
        });
        await AsA(t, () =>
        {
            Assert.False(File.Exists(PostgreSqlSyncProvider.ResyncMarkerPath(t.Id)), "送达后标记清除");
            return Task.CompletedTask;
        });
        Assert.Equal(3, ToolCallsFor("pg_basebackup")); // 首次种子 + 两次（失败后补做 / 重启后补做）里各一次
        Assert.True(RestoreCommand.Deserialize(File.ReadAllText(t.BCmd))!.Force);

        // 落盘记录整个丢失、也没有标记：那是状态文件问题，不得触发对端全量覆盖
        await AsA(t, async () =>
        {
            File.Delete(Path.Combine(t.A.ConfigDir, "node-state.json"));
            var fresh2 = new PostgreSqlSyncProvider();
            Assert.Null(await fresh2.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(3, ToolCallsFor("pg_basebackup")); // 没有多做一次
    }

    // ================= DBP-15 升主 =================

    [Fact]
    public async Task Promote_PgPromoteReturnsFalse_IsFailure_InstanceStaysStandby()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        World.Stop(t.A.Db);
        t.B.Db.PromoteReturnsFalse = true; // 等待窗内没提升完：pg_promote 返回 false 而不抛错
        string? err = null;
        await AsB(t, async () => err = await t.ProvB.PromoteAsync(t.JobB));
        Assert.Contains("返回 false", err);
        Assert.True(t.B.Db.InRecovery); // 仍是只读备库，却被报成「已提升为主库」才是危险的
        Assert.Equal("Error", t.ProvB.GetStatus(t.Id).State);

        t.B.Db.PromoteReturnsFalse = false;
        await AsB(t, async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        Assert.False(t.B.Db.InRecovery);
        Assert.Equal("CaughtUp", t.ProvB.GetStatus(t.Id).State);
        Assert.Contains("已提升为主库", t.ProvB.GetStatus(t.Id).Lag);
        // 升主后复制槽就位：对端重指时要消费它
        Assert.True(t.B.Db.Slots.ContainsKey("hotha_slot"));
    }

    [Fact]
    public async Task Promote_UnknownVersion_IsExplicitFailure_NotAssumed1640()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        World.Stop(t.A.Db);
        t.B.Db.VersionTextOverride = "garbage";
        string? err = null;
        await AsB(t, async () => err = await t.ProvB.PromoteAsync(t.JobB));
        Assert.Contains("版本", err);
        Assert.True(t.B.Db.InRecovery);
        Assert.DoesNotContain(t.B.Db.Sql, s => s.Contains("pg_promote", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Promote_Pg11_UsesPgCtlPromote_AndConfirmsRecoveryEnded()
    {
        var t = NewTopo("11");
        await SeedAndRestore(t);
        World.Stop(t.A.Db);
        await AsB(t, async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        Assert.Contains(World.ToolCalls, c => c.StartsWith("pg_ctl.exe promote -D ", StringComparison.Ordinal));
        Assert.DoesNotContain(t.B.Db.Sql, s => s.Contains("pg_promote", StringComparison.Ordinal));
        Assert.False(t.B.Db.InRecovery);
    }

    [Fact]
    public async Task Promote_ClearsReadOnlyFreezeLeftByPlannedSwitchover()
    {
        var t = NewTopo();
        await AsA(t, async () => Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None)));
        await AsA(t, async () => Assert.Null(await t.ProvA.PromoteAsync(t.JobA))); // 已是主库：幂等路径
        Assert.Equal("off", t.A.Db.Settings["default_transaction_read_only"]);
        Assert.True(t.A.Db.HasSql("ALTER SYSTEM RESET default_transaction_read_only"));
    }

    // ================= 计划内切换钩子 =================

    [Fact]
    public async Task Freeze_IsIdempotent_NoOpOnStandby()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None));
            Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None));
        });
        Assert.Equal(1, t.A.Db.Sql.Count(s => s.StartsWith("ALTER SYSTEM SET default_transaction_read_only", StringComparison.Ordinal)));
        Assert.Equal("on", t.A.Db.Settings["default_transaction_read_only"]);
        Assert.Contains("写入已冻结", t.ProvA.GetStatus(t.Id).Lag);

        await AsB(t, async () => Assert.Null(await t.ProvB.FreezeWritesAsync(t.JobB, CancellationToken.None)));
        Assert.DoesNotContain(t.B.Db.Sql, s => s.StartsWith("ALTER SYSTEM SET", StringComparison.Ordinal)); // 备库本来就只读
    }

    [Fact]
    public async Task Unfreeze_IsIdempotent_RestoresWritable()
    {
        var t = NewTopo();
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None));
            Assert.Null(await t.ProvA.UnfreezeWritesAsync(t.JobA, CancellationToken.None));
            Assert.Null(await t.ProvA.UnfreezeWritesAsync(t.JobA, CancellationToken.None)); // 再解除一次：幂等
        });
        Assert.Equal("off", t.A.Db.Settings["default_transaction_read_only"]);
        Assert.Equal(1, t.A.Db.Sql.Count(s => s.StartsWith("ALTER SYSTEM RESET default_transaction_read_only", StringComparison.Ordinal)));
        Assert.False(t.A.Db.AutoConf.ContainsKey("default_transaction_read_only")); // 撤销的是本模块写进 auto.conf 的那一项
    }

    [Fact]
    public async Task Drain_ReportsRemaining_WhenPeerBehind_SucceedsOnceReplayed_CancelsPromptly()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        World.LagBytes = 1024 * 1024;
        World.Write(t.A.Db, 10); // 备库回放落后 1MB
        string? reason = null;
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None));
            reason = await t.ProvA.DrainToPeerAsync(t.JobA, TimeSpan.FromSeconds(1), CancellationToken.None);
        });
        Assert.Contains("未排空", reason);
        Assert.Contains("还差", reason);

        World.LagBytes = 0;
        World.Refresh();
        await AsA(t, async () => Assert.Null(await t.ProvA.DrainToPeerAsync(t.JobA, TimeSpan.FromSeconds(3), CancellationToken.None)));
        Assert.Equal("CaughtUp", t.ProvA.GetStatus(t.Id).State);

        // 排空在等待对端时被取消：及时上抛 OperationCanceledException（引擎的回滚流程据此接手）
        World.LagBytes = 1024 * 1024;
        World.Write(t.A.Db, 10);
        using var cts = new CancellationTokenSource(50);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await AsA(t, async () =>
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.ProvA.DrainToPeerAsync(t.JobA, TimeSpan.FromSeconds(10), cts.Token)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"取消后应及时返回：{sw.Elapsed}");
        World.LagBytes = 0;
        World.Refresh();
        await AsA(t, async () => Assert.Null(await t.ProvA.UnfreezeWritesAsync(t.JobA, CancellationToken.None)));
    }

    [Fact]
    public async Task Drain_PeerUnreachable_ReportsReasonInsteadOfHanging()
    {
        var t = NewTopo();
        Assert.Null(World.Start(t.A.Db));
        World.Stop(t.B.Db);
        string? reason = null;
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None));
            reason = await t.ProvA.DrainToPeerAsync(t.JobA, TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Null(await t.ProvA.UnfreezeWritesAsync(t.JobA, CancellationToken.None));
        });
        Assert.Contains("未排空", reason);
        Assert.Contains("连接对端失败", reason);
        Assert.Equal("off", t.A.Db.Settings["default_transaction_read_only"]);
    }
}
