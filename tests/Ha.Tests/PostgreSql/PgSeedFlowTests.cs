using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Sync.PostgreSql;
using Xunit;

namespace Ha.Tests;

/// <summary>
/// PostgreSQL Provider 的主侧流程（假世界）：种子判定三态与退避（DBP-02）、复制槽的建立/消费/保留上限/清理（DBP-01）、
/// 备侧种子恢复的数据目录校验与备份保留（DBP-10 / 11）、工具按实例大版本解析（DBP-09）、校验提示（DBP-16 / 17）、
/// 种子限速/暂存目录/空间预检（DBP-18）、特殊字符口令贯穿种子与流复制（DBP-08）。
/// 进程级环境（HOTHA_CONFIG_DIR、SyncRuntime）由基类隔离，统一进 EnvSensitive 串行。
/// </summary>
[Collection("EnvSensitive")]
public class PgSeedFlowTests : PgFlowBase
{
    // ================= DBP-01 复制槽 =================

    [Fact]
    public async Task Standby_ConsumesSlot_ViaPrimarySlotName_InAutoConf()
    {
        var t = NewTopo("16");
        await SeedAndRestore(t);

        // 主侧建了槽，备库的 standby 配置显式指向它（不是靠 pg_basebackup -R 的副作用）
        var autoConf = File.ReadAllText(Path.Combine(t.BData, "postgresql.auto.conf"));
        Assert.Contains("primary_slot_name = 'hotha_slot'", autoConf);
        Assert.Contains("primary_conninfo = 'host=''127.0.0.1'' port=''45432''", autoConf);
        // 备库确实在消费：槽在主库上是活跃的
        var slot = Assert.Single(t.A.Db.Slots);
        Assert.Equal("hotha_slot", slot.Key);
        Assert.True(slot.Value.Active);
        Assert.False(File.Exists(Path.Combine(t.BData, "recovery.conf")));
    }

    [Fact]
    public async Task Standby_Pg11_WritesRecoveryConfWithSlotName()
    {
        var t = NewTopo("11");
        await SeedAndRestore(t);
        var recovery = File.ReadAllText(Path.Combine(t.BData, "recovery.conf"));
        Assert.Contains("standby_mode = 'on'", recovery);
        Assert.Contains("primary_slot_name = 'hotha_slot'", recovery);
        // recovery.conf 只接受恢复参数：监听端口写 postgresql.auto.conf（PG11 实测：port 写进 recovery.conf 启动即 FATAL）
        Assert.DoesNotContain("\nport =", "\n" + recovery); // 连接串里的 port= 不算；不能有独立的 port 参数行
        var auto = File.ReadAllText(Path.Combine(t.BData, "postgresql.auto.conf"));
        Assert.Contains("port = 45433", auto); // 本机监听端口（主库是 45432）
        Assert.DoesNotContain("port = 45432", auto); // 源库的端口残留被剔掉
        Assert.False(File.Exists(Path.Combine(t.BData, "standby.signal")));
        Assert.True(t.A.Db.Slots["hotha_slot"].Active);
    }

    [Fact]
    public async Task PasswordWithSpacesQuotesBackslashes_FlowsThroughSeedIntoStreaming()
    {
        // DBP-08：管理连接（Npgsql 转义）一路通过不代表流复制能连上——standby 配置里的连接串必须按 libpq 规则引用
        const string password = "p@ss 'w\\d\"e=f";
        var t = NewTopo("16", password);
        await SeedAndRestore(t);
        Assert.Equal(password, t.B.Db.StreamPassword); // 假实例按 libpq 规则解析出的口令 = 原文
        var autoConf = File.ReadAllText(Path.Combine(t.BData, "postgresql.auto.conf"));
        Assert.DoesNotContain(password, autoConf); // 配置文件里是转义后的形态
        // GUC 层把反斜杠与单引号都双写（PG 读 GUC 字符串：'' → '，\x → x）
        Assert.Contains("password=''p@ss \\\\''w\\\\\\\\d\"e=f''", autoConf);
        // 口令绝不进事件与状态
        Assert.DoesNotContain(Events(), e => e.Message.Contains(password, StringComparison.Ordinal));
        Assert.DoesNotContain(password, t.ProvB.GetStatus(t.Id).Lag ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("16", "INFO", "本机 max_slot_wal_keep_size 未配置")]
    [InlineData("11", "WARN", "没有 max_slot_wal_keep_size")]
    public async Task Validate_AdvisesOnSlotWalKeep(string major, string level, string expected)
    {
        // DBP-17：提示经告警链，按「未配置 / 显式 -1 / 有限值」分别给文案，不再把 -1 说成「偏小」
        var a = Node("A", 45432, major);
        World.Start(a.Db);
        if (major == "16")
        {
            a.Db.Settings["max_slot_wal_keep_size"] = "-1";
            a.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "default");
        }
        await As(a, async () =>
        {
            var prov = new PostgreSqlSyncProvider();
            Assert.Null(prov.ValidateSettings(Job(a, a, "v1"), onPrimary: true));
            Assert.True(HasEvent(level, expected), string.Join("\n", Events().Select(e => e.Message)));
            Assert.False(HasEvent("WARN", "偏小"));
            ClearEvents();

            if (major == "16")
            {
                a.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "file"); // 运维显式写 -1
                Assert.Null(prov.ValidateSettings(Job(a, a, "v1"), true));
                Assert.True(HasEvent("WARN", "显式设为 -1"));
                ClearEvents();

                a.Db.Settings["max_slot_wal_keep_size"] = "10GB"; // SHOW/pg_settings 带单位也读得出来
                a.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "file");
                Assert.Null(prov.ValidateSettings(Job(a, a, "v1"), true));
                Assert.False(HasEvent("WARN", "max_slot_wal_keep_size"));
                a.Db.Settings["max_slot_wal_keep_size"] = "512";
                Assert.Null(prov.ValidateSettings(Job(a, a, "v1"), true));
                Assert.True(HasEvent("WARN", "偏小"));
            }
        });
    }

    [Theory]
    [InlineData("12", true)]   // 没有 max_slot_wal_keep_size：超限由本模块删闲置槽
    [InlineData("16", false)]  // 服务端自己会在检查点使槽失效：只告警
    public async Task IdleSlotOverLimit_IsDroppedOn12_WarnedOn13(string major, bool dropped)
    {
        var t = NewTopo(major);
        var job = t.JobA;
        job.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "16"; // 上限 16MB
        // 备机从未连入：槽闲置；主库写入了远超上限的 WAL
        await AsA(t, async () => { await Start(t.ProvA, job, NodeRole.Primary); });
        await Until(() => t.A.Db.Slots.ContainsKey("hotha_slot"), TimeSpan.FromSeconds(5), "主侧建槽");
        t.B.Db.Running = false;
        t.A.Db.Slots["hotha_slot"].RestartLsn = FakePgWorld.LsnText(t.A.Db.CurrentLsn); // 槽最后被消费到的位置
        World.Write(t.A.Db, 6000); // 6000 × 8KB ≈ 47MB，远超 16MB 上限

        if (dropped)
        {
            await Until(() => !t.A.Db.Slots.ContainsKey("hotha_slot"), TimeSpan.FromSeconds(5), "闲置槽超限被删除");
            Assert.True(HasEvent("WARN", "已删除该闲置复制槽"), string.Join("\n", Events().Select(e => e.Message)));
        }
        else
        {
            await Until(() => HasEvent("WARN", "复制槽 hotha_slot 已闲置"), TimeSpan.FromSeconds(5), "保留 WAL 超限告警");
            Assert.True(t.A.Db.Slots.ContainsKey("hotha_slot"));
            Assert.Contains("失效", Events().First(e => e.Message.Contains("已闲置")).Message);
        }
    }

    [Fact]
    public async Task Standby_DropsItsOwnUnusedSlot()
    {
        var t = NewTopo("16");
        await SeedAndRestore(t);
        // B 曾是主库时留下的同名槽：B 现在是备库，没有任何消费者
        t.B.Db.Slots["hotha_slot"] = new FakeSlot();
        await Until(() => t.B.Db.Slots.Count == 0, TimeSpan.FromSeconds(5), "备库清理闲置槽");
        Assert.True(HasEvent("INFO", "已删除不再使用的本机复制槽"));
    }

    [Fact]
    public async Task Primary_AppliesSlotKeepLimit_OnlyWhenNobodyConfiguredIt()
    {
        var t = NewTopo("16");
        t.JobA.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "10GB";
        t.A.Db.Settings["max_slot_wal_keep_size"] = "-1";
        t.A.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "default");
        await AsA(t, async () => { await Start(t.ProvA, t.JobA, NodeRole.Primary); });
        await Until(() => t.A.Db.HasSql("ALTER SYSTEM SET max_slot_wal_keep_size = '10240'"), TimeSpan.FromSeconds(5), "写入保留上限");
        Assert.Equal("10240", t.A.Db.Settings["max_slot_wal_keep_size"]); // reload 后生效
        Assert.True(HasEvent("INFO", "已设置 max_slot_wal_keep_size=10GB"));
        Assert.False(HasEvent("WARN", "复制槽检查未完成"), string.Join("\n", Events().Select(e => e.Message)));
        Assert.Equal("10240", File.ReadAllText(Path.Combine(Root, "pg-slotkeep-" + t.Id + ".txt"))); // 记下这是本模块写的值
    }

    [Fact]
    public async Task Primary_RespectsAdminConfiguredLimit_AndUpdatesItsOwn()
    {
        var t = NewTopo("16");
        // 运维在 postgresql.conf 里配了 5GB（HotHA 启动前就在）：不动。必须在启动前配好——监视循环首拍就整理复制槽，
        // 启动之后再改是在和首拍赛跑（线程池调度不保证先后）
        t.A.Db.Settings["max_slot_wal_keep_size"] = "5120";
        t.A.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "file");
        await AsA(t, async () => await Start(t.ProvA, t.JobA, NodeRole.Primary));
        await Until(() => t.A.Db.HasSql("FROM pg_replication_slots"), TimeSpan.FromSeconds(5), "做过一轮复制槽检查");
        Assert.False(t.A.Db.HasSql("ALTER SYSTEM SET max_slot_wal_keep_size"));

        // 本模块自己写的值（标记文件记着）随任务设置调整
        t.A.Db.GucMeta["max_slot_wal_keep_size"] = ("MB", "database");
        t.A.Db.Settings["max_slot_wal_keep_size"] = "20480";
        File.WriteAllText(Path.Combine(Root, "pg-slotkeep-" + t.Id + ".txt"), "20480");
        t.JobA.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "3GB"; // 3072MB
        await Until(() => t.A.Db.HasSql("ALTER SYSTEM SET max_slot_wal_keep_size = '3072'"), TimeSpan.FromSeconds(5), "按新设置更新");
        Assert.Equal("3072", t.A.Db.Settings["max_slot_wal_keep_size"]);

        // 任务改成不限制：撤销本模块写过的值
        t.JobA.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "-1";
        await Until(() => t.A.Db.HasSql("ALTER SYSTEM RESET max_slot_wal_keep_size"), TimeSpan.FromSeconds(5), "撤销保留上限");
        Assert.False(File.Exists(Path.Combine(Root, "pg-slotkeep-" + t.Id + ".txt")));
    }

    [Fact]
    public async Task Seed_BaseBackupOmitsSlot_WhileStandbyHoldsIt()
    {
        // 真实引擎教训（PG16）：备库消费复制槽之后，它被占用时 pg_basebackup --slot 直接报
        // 「replication slot "hotha_slot" is active for PID」——完全镜像对健康流备重做时必中
        var t = NewTopo();
        await SeedAndRestore(t);
        Assert.Contains("--slot=hotha_slot", World.ToolCalls.Single(c => c.StartsWith("pg_basebackup.exe ")));

        await AsA(t, async () =>
        {
            Assert.Equal(1, ToolCallsFor("pg_basebackup")); // 对端健康：普通 reconcile 不重做
            NodeStateStore.SetInitialSyncDone(t.Id, false, "manual-resync"); // 完全镜像
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        var forced = World.ToolCalls.Last(c => c.StartsWith("pg_basebackup.exe "));
        Assert.DoesNotContain("--slot", forced); // 槽被备库占用：交给 pg_basebackup 的临时复制槽
        Assert.Contains("-R", forced);
    }

    // ================= DBP-02 种子判定三态与退避 =================

    [Fact]
    public async Task Seed_PeerPgDown_IsUnknown_NoBaseBackup_NoErrorState()
    {
        var t = NewTopo();
        t.B.Db.Running = false; // 备机 PG 停了（打补丁/崩溃），备机 Agent 仍在线
        await AsA(t, async () =>
        {
            for (var round = 0; round < 3; round++)
            {
                // 每个 reconcile 节拍都来问一次：不得触发全量 pg_basebackup
                var reason = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
                Assert.Contains("探测失败", reason);
                Assert.Contains("本轮不做种子", reason);
            }
            var st = t.ProvA.GetStatus(t.Id);
            Assert.NotEqual("Error", st.State); // 本机主库是健康的，这不是同步故障
            Assert.Contains("等待对端数据库上线", st.Lag);
        });
        Assert.Equal(0, ToolCallsFor("pg_basebackup"));
        Assert.True(HasEvent("WARN", "探测失败"));
        // 对端确实没有副本挂载（本机 pg_stat_replication 为空）→ 引擎会进入 InitialSyncAsync，而它按未知跳过
        await AsA(t, async () => Assert.False(await t.ProvA.PeerHasReplicaAsync(t.JobA, CancellationToken.None)));
        Assert.Equal(0, ToolCallsFor("pg_basebackup"));
    }

    [Fact]
    public async Task Seed_FailureBacksOff_Exponentially_ResetsOnSuccess()
    {
        var t = NewTopo();
        World.BaseBackupFails = true;
        await AsA(t, async () =>
        {
            var first = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
            Assert.Contains("pg_basebackup 失败", first);
            Assert.Equal("Error", t.ProvA.GetStatus(t.Id).State);
            Assert.Equal(1, ToolCallsFor("pg_basebackup"));

            // 退避期内再来：不再备份，说明原因
            var second = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
            Assert.Null(second);
            Assert.Contains("退避间隔", t.ProvA.GetStatus(t.Id).Lag);
            Assert.Equal(1, ToolCallsFor("pg_basebackup"));

            // 过了退避间隔：重试
            await Task.Delay(2300);
            await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
            Assert.Equal(2, ToolCallsFor("pg_basebackup"));

            // 成功后复位：下一次需要种子时不再等待
            World.BaseBackupFails = false;
            await Task.Delay(2300);
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(3, ToolCallsFor("pg_basebackup"));
            Assert.Equal("CaughtUp", t.ProvA.GetStatus(t.Id).State);
            Assert.True(NodeStateStore.GetInitialSyncDone(t.Id));
        });
    }

    [Fact]
    public async Task Seed_SkipsWhilePeerIsHealthyStreamingStandby()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(1, ToolCallsFor("pg_basebackup"));
            Assert.True(t.ProvA.GetStatus(t.Id).InitialSyncDone);
            Assert.Contains("无需全量种子", t.ProvA.GetStatus(t.Id).Lag);
        });
    }

    [Fact]
    public async Task Seed_NotRepushedWhilePeerHasNotConsumed_UntilPatienceRunsOut()
    {
        var t = NewTopo();
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)); // 备侧没消费：等
            Assert.Equal(1, ToolCallsFor("pg_basebackup"));
            Assert.Contains("种子已推送，等待备节点恢复", t.ProvA.GetStatus(t.Id).Lag);

            await Task.Delay(TimeSpan.FromSeconds(4.5)); // 超过耐心窗（测试收紧为 4s）
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(2, ToolCallsFor("pg_basebackup"));
    }

    [Fact]
    public async Task Seed_StuckStandby_NeedsTwoObservations_BeforeReseed()
    {
        var t = NewTopo();
        World.Stop(t.B.Db);
        t.B.Db.ForceInRecovery = true;
        Assert.Null(World.Start(t.B.Db)); // B 成了「恢复态但连不上」的伪备库（没有 standby 配置指向 A）
        Assert.True(t.B.Db.InRecovery);
        Assert.NotEqual("streaming", t.B.Db.ReceiverStatus);
        await AsA(t, async () =>
        {
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
            Assert.Equal(0, ToolCallsFor("pg_basebackup")); // 第一轮只观察：主库刚重启、备库接收器重连都有几秒的瞬态窗口
            Assert.Contains("下一轮复核", t.ProvA.GetStatus(t.Id).Lag);
            Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None));
        });
        Assert.Equal(1, ToolCallsFor("pg_basebackup"));
    }

    [Fact]
    public async Task StaleSeedOnHealthyStandby_IsRemovedEntirely()
    {
        var t = NewTopo();
        await SeedAndRestore(t);
        Directory.CreateDirectory(t.BSeedDir);
        File.WriteAllText(Path.Combine(t.BSeedDir, "base_1"), new string('x', 100)); // 上次没清掉的数据文件
        File.WriteAllText(t.BCmd,
            new RestoreCommand { JobId = t.Id, DataDir = t.BData, MajorVersion = 16 }.Serialize());
        await AsB(t, async () =>
        {
            await t.ProvB.StopAsync(t.JobB);
            await Start(t.ProvB, t.JobB, NodeRole.Standby);
        });
        Assert.False(Directory.Exists(t.BSeedDir)); // 整套清掉，不是只删命令文件
        Assert.True(HasEvent("INFO", "忽略并清理过期的种子"));
    }

    [Fact]
    public async Task SeedDirs_LiveUnderConfigRoot_AndStagingFollowsSetting()
    {
        var t = NewTopo();
        var staging = Path.Combine(Root, "big-disk-staging");
        t.JobA.Settings[PgSettingKeys.SeedTempDir] = staging;
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        // 推送目标 = 对端配置根目录下的 pg-seed（缺省部署即 %ProgramData%\HotHA\pg-seed）
        Assert.Equal(Path.Combine(t.B.ConfigDir, "pg-seed", t.Id, "hotha-restore.json"), t.BCmd);
        Assert.Equal(Path.Combine(t.B.ConfigDir, "pg-seed", t.Id), Path.GetDirectoryName(t.BCmd));
        // 主侧暂存目录可配置，推完即清
        Assert.False(Directory.Exists(Path.Combine(staging, t.Id)));
        // 测试没有写到宿主机真实的 ProgramData
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA", "pg-seed", t.Id);
        Assert.False(Directory.Exists(real));
    }

    // ================= DBP-18 限速 / 超时 / 暂存 / 空间预检 =================

    [Fact]
    public async Task Seed_PassesConfiguredMaxRate_AndChecksFreeSpace()
    {
        var t = NewTopo();
        t.JobA.Settings[PgSettingKeys.BaseBackupMaxRate] = "100 m";
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
        var call = World.ToolCalls.Single(c => c.StartsWith("pg_basebackup.exe ", StringComparison.Ordinal));
        Assert.Contains("--max-rate=100M", call);
        // 口令只走 PGPASSWORD 环境变量：任何工具的命令行里都没有它
        Assert.DoesNotContain(World.ToolCalls, c => c.Contains("password=") || c.Split(' ').Any(a => a == "pw"));
    }

    [Fact]
    public async Task Seed_InsufficientDiskSpace_FailsBeforeRunningBaseBackup()
    {
        var t = NewTopo();
        t.A.Db.DatabaseBytes = 100L * 1024 * 1024;
        PostgreSqlSyncProvider.DiskSpaceOverride = _ => (10L * 1024 * 1024, 20L * 1024 * 1024);
        await AsA(t, async () =>
        {
            var err = await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None);
            Assert.Contains("磁盘空间不足", err);
            Assert.Contains("seedTempDir", err);
        });
        Assert.Equal(0, ToolCallsFor("pg_basebackup"));
    }

    // ================= DBP-10 / DBP-11 备侧恢复的数据目录校验与备份保留 =================

    [Fact]
    public async Task Restore_AbortsWhenResolvedDataDirDoesNotExist_NothingCopiedToGarbledPath()
    {
        var t = NewTopo();
        // 任务未显式填 dataDir，服务 binpath 解析出一个不存在的（乱码）路径
        t.B.Db.DataDirProbeGarbled = true;
        t.JobB.Settings.Remove(PgSettingKeys.DataDir);
        await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));

        await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
        var st = t.ProvB.GetStatus(t.Id);
        Assert.Equal("Error", st.State);
        Assert.Contains("不存在", st.LastError);
        Assert.Contains("dataDir", st.LastError);
        // 不得在乱码路径下新建目录拷入种子；原 data 目录原封不动；本机仍不是备库
        Assert.False(Directory.Exists(t.B.Db.DataDir + "优选"));
        Assert.False(t.B.Db.InRecovery);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(t.BData)!, "*.hotha-bak-*")); // 原 data 目录没被改名
        // 种子被清掉，让主侧重推；本机不就绪
        Assert.False(Directory.Exists(t.BSeedDir));
        Assert.NotNull(t.ProvB.ReplicaReady(t.JobB));
        Assert.False(NodeStateStore.GetInitialSyncDone(t.Id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Restore_KeepsOnlyConfiguredNumberOfOldDataDirBackups(int keep)
    {
        var t = NewTopo();
        t.JobB.Settings[PgSettingKeys.DataDirBackupKeep] = keep.ToString();
        var parent = Path.GetDirectoryName(t.BData)!;
        var pattern = Path.GetFileName(t.BData) + ".hotha-bak-*";
        for (var round = 0; round < keep + 2; round++)
        {
            // 每轮：B 退回「可写实例」并等一份新种子
            await AsB(t, async () => { await t.ProvB.StopAsync(t.JobB); });
            World.Promote(t.B.Db);
            await AsA(t, async () => Assert.Null(await t.ProvA.InitialSyncAsync(t.JobA, NodeRole.Primary, CancellationToken.None)));
            await AsB(t, async () => { await Start(t.ProvB, t.JobB, NodeRole.Standby); });
            Assert.True(t.ProvB.ReplicaReady(t.JobB) is null, t.ProvB.GetStatus(t.Id).LastError);
            await Until(() => Directory.GetDirectories(parent, pattern).Length <= keep, TimeSpan.FromSeconds(8),
                $"第 {round + 1} 轮后旧 data 目录备份数 ≤ {keep}");
        }
        Assert.InRange(Directory.GetDirectories(parent, pattern).Length, 1, keep);
    }

    // ================= DBP-09 / DBP-16 校验 =================

    [Fact]
    public async Task Tools_ResolveByInstanceMajor_NotHighestInstalled()
    {
        var pf = Path.Combine(Root, "ProgramFiles");
        foreach (var major in new[] { "10", "17" })
            foreach (var tool in new[] { "pg_basebackup", "pg_rewind", "pg_ctl" })
            {
                Directory.CreateDirectory(Path.Combine(pf, "PostgreSQL", major, "bin"));
                File.WriteAllBytes(Path.Combine(pf, "PostgreSQL", major, "bin", tool + ".exe"), Array.Empty<byte>());
            }
        PgTools.ProgramFilesRootsOverride = () => new[] { pf };

        Assert.Equal(Path.Combine(pf, "PostgreSQL", "10", "bin", "pg_ctl.exe"), PgTools.Find("pg_ctl", null, 10));
        Assert.Equal(Path.Combine(pf, "PostgreSQL", "17", "bin", "pg_ctl.exe"), PgTools.Find("pg_ctl", null, 17));
        // 实例大版本没有对应目录：宁可找不到（校验会拦），不拿别的版本凑数
        Assert.Null(PgTools.Find("pg_ctl", null, 11));
        // 探测不到版本时才退回最高版本
        Assert.Contains(@"PostgreSQL\17\bin", PgTools.Find("pg_ctl", null, null));

        // PG10 的实例、任务未填 binDir、同机还装了 v17：校验必须按 10 找工具
        var a10 = Node("A10", 45432, "10");
        World.Start(a10.Db);
        var job = Job(a10, a10, "v10");
        job.Settings.Remove(PgSettingKeys.BinDir);
        await As(a10, async () => Assert.Null(new PostgreSqlSyncProvider().ValidateSettings(job, true)));

        var a11 = Node("A11", 45434, "11");
        World.Start(a11.Db);
        var job11 = Job(a11, a11, "v11");
        job11.Settings.Remove(PgSettingKeys.BinDir);
        await As(a11, async () =>
        {
            var err = new PostgreSqlSyncProvider().ValidateSettings(job11, true);
            Assert.NotNull(err);
            Assert.Contains("pg_basebackup.exe", err);
            Assert.Contains("实例大版本 11", err);
        });
    }

    [Fact]
    public async Task Validate_ReplicationConnectionToPeer_RejectedByHba_IsBlockingWithServerText()
    {
        var t = NewTopo();
        t.B.Db.RejectReplication = true; // EDB 安装器默认 pg_hba.conf 没有 replication 条目
        await AsA(t, async () =>
        {
            var err = t.ProvA.ValidateSettings(t.JobA, onPrimary: true);
            Assert.NotNull(err);
            Assert.Contains("复制协议", err);
            Assert.Contains("no pg_hba.conf entry", err);
            Assert.Contains("pg_hba.conf", err);
        });
    }

    [Fact]
    public async Task Validate_PeerWithoutReplicationPrivilege_OrWrongPassword_IsBlocking()
    {
        var t = NewTopo();
        t.B.Db.NoReplicationPrivilege = true;
        await AsA(t, async () =>
        {
            var err = t.ProvA.ValidateSettings(t.JobA, true);
            Assert.Contains("REPLICATION", err);
        });
        t.B.Db.NoReplicationPrivilege = false;
        t.B.Db.Password = "other";
        await AsA(t, async () => Assert.Contains("password authentication failed", t.ProvA.ValidateSettings(t.JobA, true)));
    }

    [Fact]
    public async Task Validate_PeerMajorVersionMismatch_IsBlocking()
    {
        var t = NewTopo();
        t.B.Db.Major = "17";
        await AsA(t, async () =>
        {
            var err = t.ProvA.ValidateSettings(t.JobA, true);
            Assert.Contains("大版本不一致", err);
            Assert.Contains("本机 16", err);
            Assert.Contains("对端 17", err);
        });
    }

    [Fact]
    public async Task Validate_PeerUnreachable_IsNonBlocking_LocalHbaMissingWarns()
    {
        var t = NewTopo();
        t.B.Db.Unreachable = true; // 对端尚未就绪：不阻断
        await AsA(t, async () =>
        {
            Assert.Null(t.ProvA.ValidateSettings(t.JobA, true));
            Assert.True(HasEvent("INFO", "暂不可达"));
            Assert.True(HasEvent("WARN", "没有任何 replication 连接规则"), string.Join("\n", Events().Select(e => e.Message)));
            ClearEvents();
            t.A.Db.AddHbaRule("host", "{replication}", "{all}", "0.0.0.0/0", "scram-sha-256");
            Assert.Null(t.ProvA.ValidateSettings(t.JobA, true));
            Assert.False(HasEvent("WARN", "没有任何 replication 连接规则"));
        });
    }

    [Fact]
    public async Task Validate_MissingPsql_IsNonBlockingWarning()
    {
        var t = NewTopo();
        File.Delete(Path.Combine(t.A.BinDir, "psql.exe"));
        await AsA(t, async () =>
        {
            Assert.Null(t.ProvA.ValidateSettings(t.JobA, true));
            Assert.True(HasEvent("WARN", "未找到与实例同版本的 psql.exe"));
        });
    }

    [Fact]
    public async Task Validate_RejectsBadOptionalSettings()
    {
        var t = NewTopo();
        await AsA(t, async () =>
        {
            var prov = new PostgreSqlSyncProvider();
            var job = t.JobA;
            job.Settings[PgSettingKeys.SslMode] = "bogus";
            Assert.Contains("sslMode", prov.ValidateSettings(job, true));
            job.Settings[PgSettingKeys.SslMode] = "VerifyFull";
            job.Settings[PgSettingKeys.SslRootCert] = Path.Combine(Root, "missing-ca.pem");
            Assert.Contains("sslRootCert", prov.ValidateSettings(job, true));
            job.Settings.Remove(PgSettingKeys.SslRootCert);
            job.Settings[PgSettingKeys.MaxSlotWalKeepSize] = "4MB";
            Assert.Contains("maxSlotWalKeepSize", prov.ValidateSettings(job, true));
            job.Settings.Remove(PgSettingKeys.MaxSlotWalKeepSize);
            job.Settings[PgSettingKeys.BaseBackupMaxRate] = "10MB";
            Assert.Contains("baseBackupMaxRate", prov.ValidateSettings(job, true));
            job.Settings.Remove(PgSettingKeys.BaseBackupMaxRate);
            job.Settings[PgSettingKeys.DataDir] = Path.Combine(Root, "no-such-data-dir");
            Assert.Contains("dataDir", prov.ValidateSettings(job, true));
        });
    }
}
