using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核回归（PostgreSQL，第一部分）：pg_rewind 失败后的重种子不再是死路（R3P-01）、降级重指必须确认接收器
/// streaming 才置就绪（R3P-02）、降级早失败回撤就绪且备角色的可写实例必须报错（R3P-03）、主库只读监测与自愈
///（R3P-04）、确认失败后新种子要重新拷贝（R3P-05）、starting/catchup 不算流复制（R3P-06）、种子恢复保留本机配置
///（R3P-07）。离线（假世界）。
/// </summary>
[Collection("EnvSensitive")]
public class PgR3RegressTests : PgFlowBase
{
    /// <summary>A 主 B 备 → B 提升为新主；A 变成「离线翻转的旧主」。</summary>
    private async Task FailoverToB(Topo t)
    {
        await SeedAndRestore(t);
        await AsB(t, async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        World.Write(t.B.Db, 3); // 新主上有接管期间的写入
        Assert.False(t.B.Db.InRecovery);
    }

    private static string LocalRo(FakePgNode n) =>
        n.Settings.TryGetValue("default_transaction_read_only", out var v) ? v : n.Defaults["default_transaction_read_only"];

    /// <summary>模拟 ALTER SYSTEM 写进 auto.conf 并 reload 生效（RESET + reload 后回到出厂缺省）。</summary>
    private static void SetAutoConf(FakePgNode n, string name, string value)
    {
        n.AutoConf[name] = value;
        n.Settings[name] = value;
        n.AutoConfApplied.Add(name);
    }

    // ================= R3P-01（P1）：pg_rewind 失败后的回退路径必须是活路 =================

    [Fact]
    public async Task RewindFailure_StandbyMarksAwaitReseed_PrimarySeedsThoughPeerPgIsDown()
    {
        var t = NewTopo();
        await FailoverToB(t);
        World.RewindFails = true;
        await AsA(t, async () => Assert.Null(await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1")));
        Assert.False(t.A.Db.Running); // 实例保持停止
        Assert.True(File.Exists(AwaitMarker(t.A, t.Id)), "备侧要在种子目录旁留「等待全量种子」标记");

        // 新主 reconcile：对端 PG 停着连不上，但对端已明确要种子 → 必须真的 basebackup 并推送
        await AsB(t, async () => Assert.Null(await t.ProvB.InitialSyncAsync(t.JobB, NodeRole.Primary, CancellationToken.None)));
        Assert.Equal(1, ToolCallsFor("pg_basebackup") - 1); // ToolCallsFor 是世界级累计：FailoverToB 的 SeedAndRestore 已含一次，这里只数新增
        Assert.True(File.Exists(Path.Combine(t.A.ConfigDir, "pg-seed", t.Id, "hotha-restore.json")), "命令文件应推到旧主的种子目录");

        // 旧主以备角色启动：恢复 → 流复制建立 → 标记随种子目录清掉
        World.RewindFails = false;
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Standby); });
        await AsA(t, async () => await Until(() => t.ProvA.ReplicaReady(t.JobA) is null, TimeSpan.FromSeconds(15), "旧主按种子恢复"));
        Assert.True(t.A.Db.InRecovery && t.A.Db.ReceiverStatus == "streaming", t.ProvA.GetStatus(t.Id).Lag);
        Assert.False(File.Exists(AwaitMarker(t.A, t.Id)));
    }

    /// <summary>标记路径按节点自己的配置目录算（断言多在 As() 之外做，那时 HOTHA_CONFIG_DIR 已还原）。</summary>
    private static string AwaitMarker(PgTestNode n, string jobId) => Path.Combine(n.ConfigDir, "pg-seed", jobId + ".await-reseed");

    [Fact]
    public async Task StartFailureAfterRewind_StandbyMarksAwaitReseed()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.A.Db.StartFailure = "启动服务 postgresql-x64-16 超时（>60s，当前状态 STOPPED）";
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.NotNull(err);
        Assert.True(File.Exists(AwaitMarker(t.A, t.Id)), "重指后起不来：实例停着，主侧要靠标记才肯推种子");
    }

    // ================= R3P-02（P1）：恢复态 ≠ 就绪，必须 streaming =================

    [Fact]
    public async Task Demote_StartedButWalReceiverNotStreaming_ReturnsError_KeepsNotReady()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.B.Db.RejectReplication = true; // 新主 pg_hba.conf 没有 replication 条目：旧主的 WAL 接收器反复 FATAL
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.NotNull(err);
        Assert.Contains("未建立流复制", err);
        Assert.True(t.A.Db.InRecovery); // 实例确实以备库起来了
        await AsA(t, () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA)); // 连不上新主的备库不是可接管的完整副本
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            Assert.False(t.ProvA.GetStatus(t.Id).InitialSyncDone);
            return Task.CompletedTask;
        });
    }

    // ================= R3P-03（P1）：降级早失败回撤就绪；备角色的可写实例必须报错 =================

    [Fact]
    public async Task Demote_EarlyFailure_WithdrawsReadiness_StandbyMonitorReportsNotAStandby()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.JobA.Settings[PgSettingKeys.DataDir] = Path.Combine(Root, "not-a-data-dir");
        Directory.CreateDirectory(t.JobA.Settings[PgSettingKeys.DataDir]);
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Contains("不是 PostgreSQL data 目录", err);
        Assert.True(t.A.Db.Running); // 仍是可写旧主
        await AsA(t, () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA)); // 带着接管窗口写入的可写旧主不得判就绪
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });

        // 引擎随后照样以备角色启动：监视循环不得把它显示成「等待备节点连接」的主库分支
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Standby); });
        await Until(() => t.ProvA.GetStatus(t.Id).State == "Error" && (t.ProvA.GetStatus(t.Id).LastError ?? "").Contains("不是备库"),
            TimeSpan.FromSeconds(8), "备角色下的可写实例应报 Error");
        Assert.NotNull(t.ProvA.ReplicaReady(t.JobA));
        Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
        Assert.True(HasEvent("ERROR", "不是备库"));
        await Task.Delay(2300); // 越过几拍：不会被主库分支的 Syncing 冲掉
        Assert.Equal("Error", t.ProvA.GetStatus(t.Id).State);
    }

    [Fact]
    public async Task Demote_StopTimeout_NotTakeoverReady_ThenRejoinedOnStandbyStart()
    {
        var t = NewTopo();
        await FailoverToB(t);
        t.A.Db.StopFailure = "停止服务 postgresql-x64-16 超时（>30s，当前状态 RUNNING）";
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Contains("超时", err);
        await AsA(t, () =>
        {
            Assert.True(t.A.Db.Running);
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA)); // 停库没停成的旧主：窗口内不可接管
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
            return Task.CompletedTask;
        });

        t.A.Db.StopFailure = null;
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Standby); }); // 以备角色启动时重试降级（rewind 比全量重种子便宜得多）
        await AsA(t, async () => await Until(() => t.ProvA.ReplicaReady(t.JobA) is null, TimeSpan.FromSeconds(15), "停库恢复后归队重试"));
        Assert.True(t.A.Db.InRecovery && t.A.Db.ReceiverStatus == "streaming", t.ProvA.GetStatus(t.Id).Lag);
        Assert.Equal(0, ToolCallsFor("pg_basebackup") - 1); // 没有退化成全量重种子
    }

    // ================= R3P-04（P1）：主库只读监测与自愈 =================

    [Fact]
    public async Task PrimaryStart_OnReadOnlyInstance_ThawsIt()
    {
        var t = NewTopo();
        SetAutoConf(t.A.Db, "default_transaction_read_only", "on"); // 上次计划内切换的冻结残留（ALTER SYSTEM 写进了 auto.conf）
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        Assert.True(t.A.Db.HasSql("ALTER SYSTEM RESET default_transaction_read_only"), "主角色启动必须撤销只读冻结");
        await Until(() => !PostgreSqlSyncProvider.IsReadOnlyOn(LocalRo(t.A.Db)), TimeSpan.FromSeconds(8), "主库恢复可写");
    }

    [Fact]
    public async Task PrimaryTurnedReadOnlyWithoutFreeze_MonitorRestoresWritable()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(() => t.ProvA.GetStatus(t.Id).State == "CaughtUp", TimeSpan.FromSeconds(8), "备机连入");
        ClearEvents();
        SetAutoConf(t.A.Db, "default_transaction_read_only", "on"); // 解除冻结时连接瞬断遗留的只读
        await Until(() => !PostgreSqlSyncProvider.IsReadOnlyOn(LocalRo(t.A.Db)), TimeSpan.FromSeconds(10), "监视循环把主库恢复为可写");
        Assert.True(t.A.Db.HasSql("ALTER SYSTEM RESET default_transaction_read_only"));
        Assert.True(HasEvent("WARN", "只读"), string.Join("\n", Events().Select(e => e.Message)));
    }

    [Fact]
    public async Task PrimaryReadOnlyConfiguredInConfFile_CannotHeal_ReportsErrorThrottled()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(() => t.ProvA.GetStatus(t.Id).State == "CaughtUp", TimeSpan.FromSeconds(8), "备机连入");
        t.A.Db.Defaults["default_transaction_read_only"] = "on"; // postgresql.conf 里写死：RESET 后 reload 仍为 on
        SetAutoConf(t.A.Db, "default_transaction_read_only", "on");
        await Until(() => t.ProvA.GetStatus(t.Id).State == "Error", TimeSpan.FromSeconds(10), "恢复不了必须报 Error");
        Assert.Contains("只读", t.ProvA.GetStatus(t.Id).LastError);
        Assert.True(HasEvent("ERROR", "只读"));
        await Task.Delay(2300); // 越过几拍
        Assert.Equal(1, t.A.Db.Sql.Count(s => s.StartsWith("ALTER SYSTEM RESET default_transaction_read_only", StringComparison.Ordinal))); // 限频：不是每 2s 一次
        Assert.Equal("Error", t.ProvA.GetStatus(t.Id).State);
    }

    [Fact]
    public async Task PrimaryFrozenForPlannedSwitchover_StaysReadOnly_ShownAsFrozen()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(() => t.ProvA.GetStatus(t.Id).State == "CaughtUp", TimeSpan.FromSeconds(8), "备机连入");
        await AsA(t, async () => Assert.Null(await t.ProvA.FreezeWritesAsync(t.JobA, CancellationToken.None)));
        await Task.Delay(2500);
        Assert.True(PostgreSqlSyncProvider.IsReadOnlyOn(LocalRo(t.A.Db))); // 切换流程的一部分：不动它
        Assert.Contains("冻结", t.ProvA.GetStatus(t.Id).Lag);
        Assert.False(t.A.Db.HasSql("ALTER SYSTEM RESET default_transaction_read_only"));
        Assert.NotEqual("Error", t.ProvA.GetStatus(t.Id).State);
    }

    // ================= R3P-05（P2）：确认失败后主侧重推的新种子必须重新拷贝 =================

    [Fact]
    public async Task Restore_MarkerFromOldSeed_NewSeedArrives_CopyPhaseRunsAgain()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsB(t, async () => await t.ProvB.StopAsync(t.JobB));
        World.Stop(t.A.Db); // 主库不可达：恢复确认必然失败，种子与标记保留
        // 上一次恢复确认失败留下的标记 + 主侧重推的新种子（命令文件 CreatedUtc 是新的）
        File.WriteAllText(Path.Combine(t.BData, PostgreSqlSyncProvider.SeedAppliedMarker), "123456");
        Directory.CreateDirectory(t.BSeedDir);
        File.WriteAllText(Path.Combine(t.BSeedDir, "base_1"), new string('x', 64));
        File.WriteAllText(t.BCmd, new RestoreCommand { JobId = t.Id, DataDir = t.BData, MajorVersion = 16, CreatedUtc = DateTime.UtcNow.AddMinutes(30) }.Serialize());
        ClearEvents();
        var fresh = new PostgreSqlSyncProvider(); // 没有「最近 streaming」记录：这正是确认一直失败的形态
        await AsB(t, async () => { await Start(fresh, t.JobB, NodeRole.Standby); });
        Assert.True(HasEvent("INFO", "种子拷贝完成"), "新种子必须重新走拷贝阶段，不能只重新确认：" + string.Join("\n", Events().Select(e => e.Message)));
        Assert.NotEqual("123456", File.ReadAllText(Path.Combine(t.BData, PostgreSqlSyncProvider.SeedAppliedMarker)));
        Assert.True(File.Exists(t.BCmd)); // 确认仍失败：种子保留给重试
        Assert.NotNull(fresh.ReplicaReady(t.JobB)); // 未确认：不可接管（瞬时 Error 会被监视循环下一拍的刷新覆盖，不在这里断言状态）

        // 同一份种子再次确认：只重新确认，不再拷贝
        ClearEvents();
        PostgreSqlSyncProvider.SeedImportFloor = TimeSpan.Zero;
        await AsB(t, async () => { await fresh.StopAsync(t.JobB); await Start(fresh, t.JobB, NodeRole.Standby); });
        Assert.False(HasEvent("INFO", "种子拷贝完成"), "同一份种子的重试不该再拷一遍");
    }

    // ================= R3P-06（P2）：starting / catchup 不是流复制 =================

    [Fact]
    public async Task Seed_PeerReceiverStarting_IsNotStreaming_NeedsTwoRoundsThenReseeds()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        t.B.Db.ReceiverStatusOverride = "startup"; // 卡住的备库：接收器每 5s 重连，重连瞬间有一行 starting
        World.Refresh();
        Assert.Equal("startup", t.B.Db.ReceiverStatus);
        await AsA(t, async () => { Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)); });
        Assert.Equal(1, ToolCallsFor("pg_basebackup")); // 第一轮只观察
        Assert.Contains("下一轮复核", t.ProvA.GetStatus(t.Id).Lag);
        await AsA(t, async () => { await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None); });
        Assert.Equal(2, ToolCallsFor("pg_basebackup"));
    }

    [Fact]
    public async Task Standby_ReceiverStarting_KeepsSeedAndRestores_RatherThanDiscardingIt()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsB(t, async () => await t.ProvB.StopAsync(t.JobB));
        Directory.CreateDirectory(t.BSeedDir);
        File.WriteAllText(Path.Combine(t.BSeedDir, "base_1"), new string('x', 64));
        File.WriteAllText(t.BCmd, new RestoreCommand { JobId = t.Id, DataDir = t.BData, MajorVersion = 16 }.Serialize());
        t.B.Db.ReceiverStatusOverride = "startup";
        World.Refresh();
        ClearEvents();
        var recover = Task.Run(async () => { await Task.Delay(800); t.B.Db.ReceiverStatusOverride = null; World.Refresh(); });
        var fresh = new PostgreSqlSyncProvider(); // 服务重启后的实例：没有「最近 streaming」的记录
        await AsB(t, async () => { await Start(fresh, t.JobB, NodeRole.Standby); });
        await recover;
        Assert.False(HasEvent("INFO", "忽略并清理过期的种子"), "starting 的备库不是健康流备，手里的种子不能当陈旧清掉");
        await AsB(t, async () => await Until(() => fresh.ReplicaReady(t.JobB) is null, TimeSpan.FromSeconds(15), "按种子恢复并建立流复制"));
        Assert.False(Directory.Exists(t.BSeedDir));
    }

    // ================= R3P-07（P2）：种子恢复保留备机本机配置 =================

    [Fact]
    public async Task Restore_KeepsStandbyLocalConfigs_NotPrimarys()
    {
        var t = NewTopo();
        File.AppendAllText(Path.Combine(t.A.Db.DataDir, "postgresql.conf"), "# from-primary-A\n");
        File.AppendAllText(Path.Combine(t.A.Db.DataDir, "postgresql.auto.conf"), "shared_buffers = '1GB'\n");
        File.AppendAllText(Path.Combine(t.B.Db.DataDir, "postgresql.conf"), "# local-B\n");
        await SeedAndRestore(t);
        var conf = File.ReadAllText(Path.Combine(t.BData, "postgresql.conf"));
        Assert.Contains("# local-B", conf);
        Assert.DoesNotContain("# from-primary-A", conf); // 两机内存/日志目录/放行规则不同：整份覆盖会起不来或写错目录
        var auto = File.ReadAllText(Path.Combine(t.BData, "postgresql.auto.conf"));
        Assert.Contains("work_mem = '8MB'", auto);
        Assert.DoesNotContain("shared_buffers = '1GB'", auto);
        Assert.Contains("primary_conninfo", auto); // standby 配置照写
        Assert.Contains("port = 45433", auto);
    }
}
