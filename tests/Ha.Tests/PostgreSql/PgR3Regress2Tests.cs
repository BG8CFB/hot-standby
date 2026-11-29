using System.Diagnostics;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// R3 审核回归（PostgreSQL，第二部分）：工具定位按实例大版本优先于 PATH（R3P-08 / DBP-09）、服务状态未知不当作已停止
///（R3P-09）、备角色把可写实例收敛为只读（R3P-10）、重推前先删远端命令文件且推送中的种子不被清理（R3P-11）、
/// pg_rewind 成功要告警本地写入被丢弃（R3P-12）、对端版本查询失败的文案（R3P-14）、恢复不再拿主库 data 目录兜底
///（R3P-15）、只有 streaming 的 walsender 才算备机连入（R3P-16）。第二轮追加：rewind 成功后的异常路径回撤就绪
///（R3MP-04）、「等待全量种子」标记的主角色启动清除与 7 天孤儿清理（R3MP-05）。离线（假世界）。
/// </summary>
[Collection("EnvSensitive")]
public class PgR3Regress2Tests : PgFlowBase
{
    // ================= R3P-08（P2，DBP-09 部分修）：PATH 里更高版本的 bin 不得覆盖实例大版本 =================

    [Fact]
    public void Tools_PathHitOfOtherMajor_DoesNotOverrideInstanceMajorDir()
    {
        var pf = Path.Combine(Root, "ProgramFiles");
        foreach (var major in new[] { "16", "17" })
        {
            Directory.CreateDirectory(Path.Combine(pf, "PostgreSQL", major, "bin"));
            File.WriteAllBytes(Path.Combine(pf, "PostgreSQL", major, "bin", "pg_ctl.exe"), Array.Empty<byte>());
        }
        var pathBin = Path.Combine(Root, "pathbin");
        Directory.CreateDirectory(pathBin);
        File.WriteAllBytes(Path.Combine(pathBin, "pg_ctl.exe"), Array.Empty<byte>()); // PATH 里是别的版本的 bin
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldSkip = PgTools.SkipPathLookup;
        var oldRoots = PgTools.ProgramFilesRootsOverride;
        try
        {
            Environment.SetEnvironmentVariable("PATH", pathBin + ";" + oldPath);
            PgTools.SkipPathLookup = false;
            PgTools.ProgramFilesRootsOverride = () => new[] { pf };
            Assert.Equal(Path.Combine(pf, "PostgreSQL", "16", "bin", "pg_ctl.exe"), PgTools.Find("pg_ctl", null, 16));
            Assert.Equal(Path.Combine(pf, "PostgreSQL", "17", "bin", "pg_ctl.exe"), PgTools.Find("pg_ctl", null, 17));
            Assert.Equal(Path.Combine(pathBin, "pg_ctl.exe"), PgTools.Find("pg_ctl", null, 11)); // 没有对应版本目录：PATH 里的仍可用
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            PgTools.SkipPathLookup = oldSkip;
            PgTools.ProgramFilesRootsOverride = oldRoots;
        }
    }

    // ================= R3P-09（P2）：服务状态未知 ≠ 已停止 =================

    [Fact]
    public async Task ServiceStop_StateUnknown_DoesNotCountAsStopped()
    {
        var old = PgServiceControl.RunCaptureOverride;
        try
        {
            PgServiceControl.RunCaptureOverride = (verb, args) => (-1, ""); // sc.exe 异常：查询不出状态
            var sw = Stopwatch.StartNew();
            var err = await new PgServiceControl().StopAsync("postgresql-x64-16", TimeSpan.FromSeconds(1));
            Assert.NotNull(err);
            Assert.Contains("超时", err);
            Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(1), "状态未知时不得立即当作已停止");
        }
        finally { PgServiceControl.RunCaptureOverride = old; }
    }

    [Fact]
    public async Task ServiceStop_MissingService_ReportsMissing_ForPgCtlFallback()
    {
        var old = PgServiceControl.RunCaptureOverride;
        try
        {
            PgServiceControl.RunCaptureOverride = (verb, args) => (1060, ""); // 服务不存在（sc 1060）
            var err = await new PgServiceControl().StopAsync("postgresql-x64-16", TimeSpan.FromSeconds(1));
            Assert.NotNull(err);
            Assert.True(PostgreSqlSyncProvider.IsServiceMissing(err!), err);
        }
        finally { PgServiceControl.RunCaptureOverride = old; }
    }

    // ================= R3P-10（P2）：备角色把可写实例收敛为只读 =================

    [Fact]
    public async Task StandbyRole_ConvergesWritableInstanceToReadOnly_AndPromoteThawsIt()
    {
        var t = NewTopo(); // B 是可写实例、从未种子
        await AsB(t, async () =>
        {
            Assert.Null(t.ProvB.ValidateSettings(t.JobB, onPrimary: false));
            Assert.True(t.B.Db.HasSql("ALTER SYSTEM SET default_transaction_read_only = 'on'"), "校验期（备角色）就要收敛只读");
            Assert.True(PostgreSqlSyncProvider.IsReadOnlyOn(t.B.Db.Settings["default_transaction_read_only"]));
            t.B.Db.ClearSql();
            await Start(t.ProvB, t.JobB, NodeRole.Standby); // 等待种子期间实例只读：直连写入被拒，不会在恢复时被无声抹掉
            Assert.NotNull(t.ProvB.ReplicaReady(t.JobB));
            Assert.False(t.B.Db.HasSql("ALTER SYSTEM SET default_transaction_read_only = 'on'")); // 已只读：幂等不重写
            t.B.Db.ClearSql();
            Assert.Null(await t.ProvB.PromoteAsync(t.JobB)); // 升主必须解除
            Assert.False(PostgreSqlSyncProvider.IsReadOnlyOn(t.B.Db.Settings["default_transaction_read_only"]));
            Assert.True(t.B.Db.HasSql("ALTER SYSTEM RESET default_transaction_read_only"));
        });
    }

    [Fact]
    public async Task PrimaryRole_ValidateAndStart_NeverTouchReadOnly()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await AsA(t, () => { Assert.Null(t.ProvA.ValidateSettings(t.JobA, onPrimary: true)); return Task.CompletedTask; }); // 主角色校验不碰只读
        Assert.False(t.A.Db.HasSql("ALTER SYSTEM SET default_transaction_read_only"));
    }

    // ================= R3P-11（P2）：重推与备侧清理的互斥 =================

    [Fact]
    public async Task Seed_Repush_RemovesStaleCommandFileFirst_PushingMarkerLastsUntilCommandFileLands()
    {
        var t = NewTopo();
        var xfer = new FakePgTransfer(t.A.ConfigDir, t.B.ConfigDir);
        var oldCfg = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        var (oldXfer, oldPeer, oldSelf) = (SyncRuntime.Transfer, SyncRuntime.PeerAddress, SyncRuntime.SelfName);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", t.A.ConfigDir);
        SyncRuntime.Configure(xfer, t.B.Db.Host, "A");
        try
        {
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            await Task.Delay(4500); // 超过耐心窗（测试收紧为 4s）：备侧一直没消费，重推
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        }
        finally
        {
            SyncRuntime.Configure(oldXfer, oldPeer, oldSelf);
            Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", oldCfg);
        }
        var ops = xfer.Ops;
        var deletes = Enumerable.Range(0, ops.Count).Where(i => ops[i] == "delete hotha-restore.json").ToList();
        var pushes = Enumerable.Range(0, ops.Count).Where(i => ops[i] == "push hotha-restore.json").ToList();
        Assert.Equal(2, pushes.Count);
        Assert.Equal(2, deletes.Count); // 每次推送前都先删远端命令文件（首次为空操作）
        Assert.True(deletes[0] < pushes[0], "先删后推");
        Assert.True(deletes[1] > pushes[0] && deletes[1] < pushes[1], "重推前先删旧命令文件：半截目录不会被备侧消费");
        var pushing = Enumerable.Range(0, ops.Count).Where(i => ops[i] == "push hotha-pushing").ToList();
        var pushingGone = Enumerable.Range(0, ops.Count).Where(i => ops[i] == "delete hotha-pushing").ToList();
        Assert.Equal(2, pushing.Count);
        Assert.Equal(2, pushingGone.Count);
        Assert.True(pushing[1] < pushes[1] && pushes[1] < pushingGone[1], "推送中标记在命令文件落位之后才撤");
        Assert.False(File.Exists(Path.Combine(t.BSeedDir, "hotha-pushing")));
    }

    [Fact]
    public async Task Standby_SeedBeingPushed_IsNotCleanedUp_AsStale()
    {
        var t = NewTopo();
        await SeedAndRestore(t); // B 是健康流备
        Directory.CreateDirectory(t.BSeedDir);
        File.WriteAllText(Path.Combine(t.BSeedDir, "hotha-pushing"), "");
        File.WriteAllText(t.BCmd, new RestoreCommand { JobId = t.Id, DataDir = t.BData, MajorVersion = 16 }.Serialize());
        ClearEvents(); // 只看这一阶段的事件（事件出口是进程级静态的）
        // 整个观察窗保持在 B 的配置环境里：监视循环按 HOTHA_CONFIG_DIR 解析种子目录，环境在 await 边界
        // 被切走会让同一拍把命令文件与推送标记解析到不同根（生产进程的环境是启动时定死的，不存在此形态）
        await AsB(t, async () =>
        {
            await t.ProvB.StopAsync(t.JobB);
            await Start(t.ProvB, t.JobB, NodeRole.Standby);
            await Task.Delay(2500); // 越过监视循环的几拍：推送中的种子不能被任何一拍当陈旧清掉
        });
        Assert.True(Directory.Exists(t.BSeedDir), "主侧正在推送：此时删目录会推出一份残缺的种子");
        Assert.False(HasEvent("INFO", "忽略并清理过期的种子"));

        // 先停监视循环再撤推送中标记：标记一撤、下一拍就会清理种子，不停循环就删会跟监视循环赛跑
        await AsB(t, async () =>
        {
            await t.ProvB.StopAsync(t.JobB);
            File.Delete(Path.Combine(t.BSeedDir, "hotha-pushing")); // 推送结束
            await Start(t.ProvB, t.JobB, NodeRole.Standby);
        });
        Assert.False(Directory.Exists(t.BSeedDir)); // 陈旧种子照常整套清掉
        Assert.True(HasEvent("INFO", "忽略并清理过期的种子"));
    }

    // ================= R3P-12（P2）：pg_rewind 成功要告警本地写入被丢弃 =================

    [Fact]
    public async Task Demote_RewindSuccess_WarnsAboutDiscardedLocalWrites_WithDivergencePoint()
    {
        var t = NewTopo();
        await FailoverToB(t);
        World.Write(t.A.Db, 2); // 旧主上接管窗口内的本地写入
        var oldPrimaryEnd = FakePgWorld.LsnText(t.A.Db.CurrentLsn);
        var oldTimeline = t.A.Db.Timeline;
        ClearEvents();
        string? err = null;
        await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        Assert.Null(err);
        var warn = Events().FirstOrDefault(e => e.Level == "WARN" && e.Message.Contains("本地写入", StringComparison.Ordinal));
        Assert.True(warn != default, "pg_rewind 丢弃旧主本地写入必须有事件：" + string.Join("\n", Events().Select(e => e.Message)));
        Assert.Contains("0/3000148", warn.Message); // 分叉位点（来自 pg_rewind 输出）
        Assert.Contains(oldPrimaryEnd, warn.Message); // 旧主停库前的 WAL 末尾
        Assert.Contains("时间线 " + oldTimeline, warn.Message);
    }

    private async Task FailoverToB(Topo t)
    {
        await SeedAndRestore(t);
        await AsB(t, async () => Assert.Null(await t.ProvB.PromoteAsync(t.JobB)));
        World.Write(t.B.Db, 3);
        Assert.False(t.B.Db.InRecovery);
    }

    // ================= R3P-14（P3）：对端版本查询失败的文案 =================

    [Fact]
    public async Task Validate_PeerVersionQueryFailure_ReportsReason_NotAsVersionText()
    {
        var t = NewTopo();
        t.B.Db.VersionQueryFails = true;
        await AsA(t, async () =>
        {
            var err = t.ProvA.ValidateSettings(t.JobA, onPrimary: true);
            Assert.NotNull(err);
            Assert.Contains("读取对端", err);
            Assert.Contains("password authentication failed", err);
            Assert.DoesNotContain("无法识别对端 PostgreSQL 版本", err);
        });
    }

    // ================= R3P-15（P3）：恢复不拿主库 data 目录兜底 =================

    [Fact]
    public async Task Restore_WithoutLocalDataDir_Aborts_NeverTouchesPrimaryDataDirPath()
    {
        var t = NewTopo();
        t.B.Db.ServiceName = ""; // 备机服务枚举不到
        t.JobB.Settings.Remove(PgSettingKeys.DataDir);
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        var st = t.ProvB.GetStatus(t.Id);
        Assert.Equal("Error", st.State);
        Assert.Contains("dataDir", st.LastError);
        Assert.False(t.B.Db.InRecovery);
        Assert.True(Directory.Exists(t.A.Db.DataDir)); // 命令文件里记的主库 data 目录路径原封不动
        Assert.Empty(SiblingDirs(t.A.Db.DataDir, ".hotha-bak-"));
        Assert.False(File.Exists(t.BCmd)); // 终止型失败：清掉种子数据与命令文件
        Assert.False(File.Exists(Path.Combine(t.BSeedDir, "base_1")));
        Assert.True(File.Exists(Path.Combine(t.B.ConfigDir, "pg-seed", t.Id + ".await-reseed"))); // 并在种子目录旁留标记：主侧会重推
        Assert.NotNull(t.ProvB.ReplicaReady(t.JobB));
    }

    // ================= R3P-16（P3）：只有 streaming 的 walsender 才算备机连入 =================

    [Fact]
    public async Task Primary_OnlyBackupWalsenderConnected_IsSyncing_NotCaughtUp()
    {
        var t = NewTopo();
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(() => t.ProvA.GetStatus(t.Id).State == "Syncing", TimeSpan.FromSeconds(8), "无备机：Syncing");
        t.A.Db.Senders.Add(new FakeWalSender { Client = t.B.Db, State = "backup" }); // 本机 pg_basebackup 的 walsender
        await Task.Delay(2500);
        var st = t.ProvA.GetStatus(t.Id);
        Assert.Equal("Syncing", st.State); // 备份连接不是备机
        Assert.Contains("backup", st.Lag);
        await AsA(t, async () => Assert.False(await t.ProvA.PeerHasReplicaAsync(t.JobA, CancellationToken.None)));
        t.A.Db.Senders[0].State = "streaming";
        await Task.Delay(2500);
        Assert.Equal("CaughtUp", t.ProvA.GetStatus(t.Id).State);
    }

    // ================= 第二轮追加（R3MP-04，P3）：rewind 成功后的异常路径也要回撤就绪 =================

    [Fact]
    public async Task Demote_RewindSuccess_ExceptionWritingStandbyConfig_WithdrawsReadiness()
    {
        var t = NewTopo();
        await FailoverToB(t); // 此刻 A 侧（推送方）的持久化与内存 InitialSyncDone 均为 true
        // 让 rewind 之后写 standby 配置必失败：源库（新主 B）的 auto.conf 置只读，假 pg_rewind 按真实语义整套
        // 拷贝配置文件（只读属性随拷贝带到 A），RestoreConfigs 逐文件吞错后，WriteStandbyConfigAsync 写不进去抛异常
        var bAutoConf = Path.Combine(t.B.Db.DataDir, "postgresql.auto.conf");
        var aAutoConf = Path.Combine(t.A.Db.DataDir, "postgresql.auto.conf");
        File.SetAttributes(bAutoConf, FileAttributes.ReadOnly);
        string? err = null;
        try
        {
            await AsA(t, async () => err = await t.ProvA.DemoteAsync(t.JobA, "127.0.0.1"));
        }
        finally
        {
            // 只读属性不清掉会连测试目录清理一起卡住（Directory.Delete 对只读文件抛异常）
            foreach (var p in new[] { bAutoConf, aAutoConf })
                if (File.Exists(p)) File.SetAttributes(p, FileAttributes.Normal);
        }
        Assert.NotNull(err);
        Assert.Contains("降级失败", err);
        await AsA(t, () =>
        {
            Assert.NotNull(t.ProvA.ReplicaReady(t.JobA)); // rewind 后异常的节点没有可用备库：不得判就绪
            Assert.False(NodeStateStore.GetInitialSyncDone(t.Id)); // 持久化标记同样回撤（服务重启不得恢复成 ready）
            return Task.CompletedTask;
        });
    }

    // ================= 第二轮追加（R3MP-05，P3）：「等待全量种子」标记的善后与 MySQL 对齐 =================

    [Fact]
    public async Task PrimaryStart_ClearsLocalAwaitReseedMarker_SweepDropsOnlyStaleOnes()
    {
        var t = NewTopo();
        var seedRoot = Path.Combine(t.A.ConfigDir, "pg-seed");
        Directory.CreateDirectory(seedRoot);
        File.WriteAllText(Path.Combine(seedRoot, t.Id + ".await-reseed"), DateTime.UtcNow.ToString("o")); // rewind 失败残留，此后人工处置直接以主角色运行
        var stale = Path.Combine(seedRoot, "gone-job.await-reseed");
        File.WriteAllText(stale, "old");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(8)); // 超过 7 天的孤儿
        var fresh = Path.Combine(seedRoot, "other-job.await-reseed");
        File.WriteAllText(fresh, "new");
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow - TimeSpan.FromDays(3)); // 别的任务的标记仍在等待种子：不许清
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        Assert.False(File.Exists(Path.Combine(seedRoot, t.Id + ".await-reseed")), "以主角色启动：本机不再是种子的接收方");
        Assert.False(File.Exists(stale), "超过 7 天的等待标记按孤儿清掉");
        Assert.True(File.Exists(fresh), "未过期的其它任务标记保留");
    }
}
