using Ha.Agent.Composition;
using Ha.Agent.Control;
using Ha.Agent.Engine;
using Ha.Net.Transfer;
using Ha.Core.Contracts;
using Ha.Core.Support;
using Microsoft.Extensions.Hosting.WindowsServices;

// M4 调研吸收·看门狗配套：.NET 6+ 未处理异常会「干净退出」而不触发 SCM 恢复——
// 必须显式 Exit(1) 让 sc failure 拉起服务（行业标准做法）。日志先落盘再退。
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    try
    {
        var logDir = Path.Combine(ConfigStore.ConfigDirectory, "logs");
        Directory.CreateDirectory(logDir);
        File.AppendAllText(Path.Combine(logDir, $"hotha-{DateTime.Now:yyyyMMdd}.log"),
            $"{DateTime.Now:HH:mm:ss.fff} [FATAL] 未处理异常，进程将退出由服务控制器拉起: {e.ExceptionObject}\r\n");
    }
    catch { /* 落盘失败也必须退出 */ }
    Environment.Exit(1);
};
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    // 观察不到的 Task 异常默认不再崩进程（.NET 45+ 行为）。服务态没有控制台，只写 Console 等于没有留痕——
    // 落盘到服务日志（10s 内同一种异常只记一次，防终结器循环刷屏）
    try { Console.Error.WriteLine($"[HotHA] 未观察 Task 异常: {e.Exception}"); } catch { /* 输出失败忽略 */ }
    try
    {
        var lastTicks = Interlocked.Read(ref Ha.Agent.UnobservedTaskLog.LastUtcTicks);
        var nowTicks = DateTime.UtcNow.Ticks;
        if (nowTicks - lastTicks >= TimeSpan.FromSeconds(10).Ticks
            && Interlocked.CompareExchange(ref Ha.Agent.UnobservedTaskLog.LastUtcTicks, nowTicks, lastTicks) == lastTicks)
        {
            var logDir = Path.Combine(ConfigStore.ConfigDirectory, "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, $"hotha-{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss.fff} [ERROR] 未观察的 Task 异常（某段 fire-and-forget 代码抛出后无人接住，已隔离）: {e.Exception}\r\n");
        }
    }
    catch { /* 落盘失败也不能让它影响进程 */ }
    e.SetObserved();
};

var builder = Host.CreateApplicationBuilder(args);

// Windows 服务化（sc create HotHA binPath=... ；也支持控制台直接跑便于调试）
builder.Services.AddWindowsService(o => o.ServiceName = "HotHA");

// 组合根注册
var eventLog = new RingEventLog(capacity: 5000);
builder.Services.AddSingleton(eventLog);
builder.Services.AddSingleton<ResourceSampler>();
builder.Services.AddSingleton(new Ha.Core.Support.EventHookRunner(eventLog));
builder.Services.AddSingleton<ISyncProviderFactory>(new CompositeProviderFactory());
builder.Services.AddSingleton<ISyncProviderHost>(sp =>
    new SyncProviderHost(sp.GetRequiredService<ISyncProviderFactory>(),
        msg => sp.GetRequiredService<RingEventLog>().Info(msg)));
builder.Services.AddSingleton<ClusterEngineHolder>(sp =>
{
    var sampler = sp.GetRequiredService<ResourceSampler>();
    return new ClusterEngineHolder(
    sp.GetRequiredService<RingEventLog>(),
    () =>
    {
        var cfg = ConfigStore.TryLoad() ?? throw new InvalidOperationException("集群配置不存在");
        // 缺陷修复（Token 击穿）：未设置 HOTHA_TOKEN 时不再回落公开默认值——经 NodeStateStore 生成/读取
        // 持久化 Token（详见其 GetOrCreateToken 注释）
        var token = NodeStateStore.GetOrCreateToken().Token;
        var peerPort = cfg.PeerTransferPort ?? cfg.TransferPort;
        var engine = new ClusterEngine(cfg,
            sp.GetRequiredService<RingEventLog>(),
            sp.GetRequiredService<ISyncProviderHost>(),
            hooks: sp.GetRequiredService<Ha.Core.Support.EventHookRunner>(),
            peerTakeover: (peer, timeoutMs) =>
            {
                // P1 修复：协调命令此前单地址——主网卡故障时倒换/回切指令发不出去；
                // 改与数据传输同源的地址列表（主地址在前 + TransferAddresses 备选，失败自动换路）
                var client = Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, token);
                if (client is null) return Task.FromResult<string?>("对端地址未配置（待配对态无法发送协调指令）");
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerTakeoverAsync(cts.Token);
            },
            peerDemote: (peer, timeoutMs) =>
            {
                // 旧式指令通道（对端为旧版本时使用）：服务端处理=TransferServer POST /peer/demote
                var client = Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, token);
                if (client is null) return Task.FromResult<string?>("对端地址未配置（待配对态无法发送协调指令）");
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerDemoteAsync(cts.Token);
            },
            // 计划内切换的带会话通道：POST /peer/switchover、/peer/promote；对端为旧版本（404）时客户端自行回退到旧端点
            peerSwitchover: (peer, sessionId, timeoutMs) =>
            {
                var client = Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, token);
                if (client is null) return Task.FromResult<string?>("对端地址未配置（待配对态无法发送协调指令）");
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerSwitchoverAsync(sessionId, (int)ClusterEngine.SwitchoverDrainBudget.TotalMilliseconds, cts.Token);
            },
            peerPromote: (peer, sessionId, timeoutMs) =>
            {
                var client = Ha.Agent.HaAgentService.BuildTransferClientOrNull(cfg, token);
                if (client is null) return Task.FromResult<string?>("对端地址未配置（待配对态无法发送协调指令）");
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerPromoteAsync(sessionId, cts.Token);
            });
        engine.OsSample = () =>
        {
            var s = sampler.Current();
            return (s.Cpu, s.Mem, s.DiskUsed);
        };
        return engine;
    },
    onReloaded: Ha.Agent.HaAgentService.ReconfigureSyncRuntime);
});
builder.Services.AddSingleton<Ha.Core.Support.PairingService>();
builder.Services.AddSingleton(sp => new Ha.Agent.Engine.ConfigSyncService(
    sp.GetRequiredService<RingEventLog>(),
    () => sp.GetRequiredService<ClusterEngineHolder>().ReloadAsync(),
    // 采纳对端配置后按分级生效：只改了任务 / 集群级字段时由运行中的引擎原地或热应用，VIP 与心跳不受影响；
    // 需要重建引擎（地址 / VIP / 端口）或本机没有可热应用的引擎时才走整份重载
    async cfg =>
    {
        var holder = sp.GetRequiredService<ClusterEngineHolder>();
        var engine = holder.Engine;
        if (engine is null || !engine.IsRunning || engine.IsPendingPair
            || ClusterEngine.PlanConfigReload(engine.CurrentConfig, cfg).NeedsEngineRestart)
        {
            await holder.ReloadAsync();
            return null;
        }
        return await engine.ApplyConfigAsync(cfg);
    },
    // 文件任务之间的目标目录冲突等跨任务规则（单任务的 ValidateSettings 看不到）
    cfg => sp.GetRequiredService<ISyncProviderHost>() is Ha.Agent.Engine.ISyncProviderHostEx ex
        ? ex.ValidateJobSet(cfg)
        : (IReadOnlyList<string>)Array.Empty<string>()));
builder.Services.AddSingleton<ControlServer>();
builder.Services.AddHostedService<Ha.Agent.HaAgentService>();

var host = builder.Build();
host.Run();

namespace Ha.Agent
{
    /// <summary>未观察 Task 异常的落盘限频状态（10s 内至多一条）。顶级语句里不能声明字段，放在这里。</summary>
    internal static class UnobservedTaskLog
    {
        internal static long LastUtcTicks;
    }

    /// <summary>结构化事件流的单条记录（events-YYYYMMDD.jsonl 的 JSON 行形态；字段名稳定供外部工具消费）。</summary>
    internal sealed record EventRecord(string Ts, string Level, string Message);

    /// <summary>
    /// 主托管服务：启动控制管道 + 传输服务端 + 引擎；事件日志双写（内存环形 + %ProgramData%\HotHA\logs）。
    /// </summary>
    internal sealed class HaAgentService(
        RingEventLog log,
        ClusterEngineHolder holder,
        ControlServer control,
        Ha.Core.Support.PairingService pairing,
        Ha.Agent.Engine.ConfigSyncService? configSync) : IHostedService
    {
        private TransferServer? _transfer;
        private static readonly object LogLock = new();
        /// <summary>按天日志/events 的保留天数（LogJanitor 用）。常量防配置膨胀，需求出现再提升为配置项。</summary>
        private const int RetainDays = 14;

        private static readonly object StateFailureLogGate = new();
        private static readonly Dictionary<string, DateTime> _stateFailureLogUtc = new(StringComparer.Ordinal);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // 日志目录跟随配置目录（HOTHA_CONFIG_DIR 测试隔离；缺省 %ProgramData%\HotHA）
            var cfgDir = ConfigStore.ConfigDirectory;
            var logDir = Path.Combine(cfgDir, "logs");
            Directory.CreateDirectory(logDir);

            // 配置目录权限加固：升级上来的旧安装（目录对 Users 开放）在此自动收紧为仅 SYSTEM 与管理员可访问；失败只留痕，不阻断启动
            var hardened = Ha.Core.Support.SecureDirectory.Ensure(cfgDir);
            if (!hardened.IsClean) (hardened.HasWarnings ? (Action<string>)log.Warn : log.Info)($"配置目录权限加固：{hardened.Summary}");
            // 加固前所有者不受信的凭据文件，内容不能照单采纳（须在上面这次读取配置之前处置）
            foreach (var note in Ha.Core.Support.SecureDirectory.NeutralizeUntrustedContent(cfgDir, hardened.UntrustedContent, log.Error))
                log.Error("配置目录里有不受信的凭据文件：" + note);

            // 日志保留期清理：按天双写此前无上限累积，慢性磁盘泄漏
            var removed = Ha.Core.Support.LogJanitor.Cleanup(logDir, RetainDays);
            if (removed > 0) log.Info($"已清理 {removed} 个超过 {RetainDays} 天的历史日志文件");

            // 节点状态文件写入失败（磁盘满、配置目录只读、文件被占用）在运行期没有返回值——不落日志就完全不可见：
            // 人工重新种子、维护模式、角色记录都会「设了没生效」。同一操作 60 秒内只留一条（磁盘满时每次保存都失败）
            NodeStateStore.PersistenceFailure += (operation, ex) =>
            {
                try
                {
                    lock (StateFailureLogGate)
                    {
                        var now = DateTime.UtcNow;
                        if (_stateFailureLogUtc.TryGetValue(operation, out var last) && now - last < TimeSpan.FromSeconds(60)) return;
                        _stateFailureLogUtc[operation] = now;
                    }
                    log.Error($"节点状态文件写入失败（{operation}）：{ex.Message}——磁盘已满、配置目录只读或文件被占用。"
                            + "这次修改在服务重启后会丢失（例如重新种子的请求、维护模式的到期时间、最新的节点角色）。"
                            + "请检查配置目录所在磁盘的空间与权限");
                }
                catch { /* 日志失败不得反噬调用点 */ }
            };

            log.OnAppended += (time, level, message) =>
            {
                try
                {
                    lock (LogLock)
                    {
                        File.AppendAllText(Path.Combine(logDir, $"hotha-{time:yyyyMMdd}.log"),
                            $"{time:HH:mm:ss.fff} [{level}] {message}\r\n");
                        // 结构化事件流（healthchecks Flip 对标）：JSON 行机器可查（GUI 回放/审计留痕
                        // 「为什么切/为什么没切」），与人读文本日志并行双轨
                        File.AppendAllText(Path.Combine(logDir, $"events-{time:yyyyMMdd}.jsonl"),
                            System.Text.Json.JsonSerializer.Serialize(new EventRecord(
                                time.ToString("yyyy-MM-ddTHH:mm:ss.fff"), level, message)) + "\n");
                    }
                }
                catch { /* 磁盘满等场景不反噬引擎 */ }
            };

            var cfg = ConfigStore.TryLoad();
            // 向导配对（审计缺陷 C3）：导入的 cluster.json 携带 PairingToken 时先采纳为本机 Token 再统一解析
            // ——默认部署双机不再各自随机生成导致 HTTP 互 401、心跳 HMAC 互拒。用后即清并回写，防配置文件扩散
            if (!string.IsNullOrWhiteSpace(cfg?.PairingToken))
            {
                var (adopted, adoptReason) = NodeStateStore.AdoptPairingToken(cfg.PairingToken);
                if (adopted) log.Info("已按导入的配置文件采纳配对 Token（向导导出的对端配置自动携带，双机一致）");
                else if (!string.IsNullOrEmpty(adoptReason)) log.Warn($"配对 Token 未采纳：{adoptReason}");
                cfg.PairingToken = null;
                try { ConfigStore.Save(cfg); } catch { /* 回写失败不影响本次已采纳；下次启动重复采纳幂等 */ }
            }
            // 缺陷修复（Token 击穿）：与引擎侧同源解析；新生成时给出提示（不回显 Token 本体，防日志泄密）。
            // 落盘失败时只是进程内临时 Token（重启即换、双机随即失配），日志必须如实说
            var (token, tokenCreated, tokenPersisted) = NodeStateStore.ResolveToken();
            if (tokenCreated)
                log.Info(tokenPersisted
                    ? "已生成本机集群通信 Token（随机 32 字节，持久化于配置目录 token.txt，重启保持稳定）。"
                    : "已生成本机集群通信 Token，但配置目录不可写、未能落盘——本 Token 只在本次运行期间有效，"
                      + "服务重启后会换新，与另一台服务器的配对将失效；请检查配置目录的权限与磁盘空间。");
            if (tokenCreated)
                log.Info("两节点配对推荐用向导「导出对端配置」（文件自动携带 Token，对端导入即配对）；"
                    + "或复制 token.txt 到对端同路径 / 两节点设置相同的 HOTHA_TOKEN 环境变量");
            // Token 经 provider 按请求解析（Func 重载）：备节点向导在线加入（/pair）采纳主节点 Token 后，
            // config.save 热重载即令本服务端自然切换到新 Token，无需重启服务（引擎重启亦重读）
            _transfer = new TransferServer(cfg?.TransferPort ?? 5391,
                () => NodeStateStore.GetOrCreateToken().Token,
                onPeerTakeover: () => EngineCmd(holder, e => e.AcceptPeerDirectedTakeoverAsync()),
                onPeerDemote: () => EngineCmd(holder, e => e.AcceptPeerDirectedDemoteAsync()),
                onPair: (code, sourceIp) => GrantJoin(code, sourceIp),
                onConfigSync: (payload, sourceIp) => configSync!.HandleIncomingAsync(payload, sourceIp),
                // 传输服务的监听降级（强通配前缀注册失败 → 只听回环，对端将连不上本机）必须落日志，
                // 否则此后所有跨节点功能静默失效而排障无据
                log: log.Error,
                // 计划内切换（DESIGN §4.3）：对端发起的让出请求在本机到达不可逆点即应答；升主请求的结果原样回传
                onPeerSwitchover: (sessionId, budgetMs) => EngineCmd(holder, e => e.AcceptPeerSwitchoverAsync(sessionId, budgetMs)),
                onPeerPromote: sessionId => EngineCmd(holder, e => e.AcceptPeerDirectedTakeoverAsync(sessionId)));
            _transfer.Start();
            control.TransferLoopbackOnlyProbe = () => _transfer?.IsLoopbackOnly;

            // 配置同步（P1#8）：周期自愈推送（对端离线期间的保存，对端就绪后自动收敛）
            configSync?.Start();

            SyncRuntime.Configure(
                BuildTransferClientOrNull(cfg, token),
                cfg?.Peer.PeerAddress,
                cfg?.Self.Name);
            // 上面初配与热重载共用同一刷新逻辑（对端地址/Token 变更后 Provider 必须跟着走，见 ReconfigureSyncRuntime）

            // M4：防火墙规则幂等自愈（缺规则自动补，失败仅告警不阻断启动）；
            // 附加心跳链路端口一并放行（链路 Port null=同主端口，传 0 由 EnsureAll 过滤）
            var fwErrors = FirewallHelper.EnsureAll(cfg?.Heartbeat.Port ?? 5390, cfg?.TransferPort ?? 5391,
                cfg?.Heartbeat.ExtraLinks?.Select(l => l.Port ?? 0));
            foreach (var fwErr in fwErrors) log.Warn($"防火墙: {fwErr}");

            // M4：告警器（事件日志 + 可选 SMTP；NotifyConfig 未配置时仅事件日志通道）
            _alerter?.Dispose();
            _alerter = new Alerter(LoadNotifyConfig(), log);

            // 审计缺陷 C16 修复：Provider 静态事件出口（EventSink）接入服务态告警链——
            // 必须在 Alerter 创建后挂接，事件经 RingEventLog 流入 Alerter 的告警通道并随双写落盘
            ProviderEventBridge.Attach(log);
            log.Info("Provider 事件桥已接线（sqlserver/postgresql 的同步滞后超阈值、持续错误、降级尾日志失败等告警已并入事件日志与告警链）");

            control.Start();

            if (cfg is null)
            {
                log.Warn("未找到集群配置（%ProgramData%\\HotHA\\cluster.json），引擎待配置后启动。请运行 HotHA 管理控制台完成向导。");
            }
            else
            {
                _ = holder.StartEngineAsync();
            }
            log.Info($"HotHA Agent 服务已启动（心跳端口 {cfg?.Heartbeat.Port ?? 5390}/UDP，传输端口 {cfg?.TransferPort ?? 5391}/TCP，控制管道 hotha-control）");
            return Task.CompletedTask;
        }

        private Alerter? _alerter;

        /// <summary>NotifyConfig 随 cluster.json 存储（notify 节；缺省仅事件日志告警）。</summary>
        private static NotifyConfig LoadNotifyConfig()
        {
            try
            {
                var cfgDir = ConfigStore.ConfigDirectory;
                var notifyPath = Path.Combine(cfgDir, "notify.json");
                if (!File.Exists(notifyPath)) return new NotifyConfig();
                return System.Text.Json.JsonSerializer.Deserialize<NotifyConfig>(File.ReadAllText(notifyPath),
                           new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                       ?? new NotifyConfig();
            }
            catch { return new NotifyConfig(); }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            log.Info("HotHA Agent 服务停止中…");
            if (_transfer is not null) await _transfer.DisposeAsync();
            await holder.StopEngineAsync();
            await control.DisposeAsync();
            // 引擎停止后再解绑 Provider 事件桥：停机过程中的尾事件仍可进告警链，之后不再转发
            ProviderEventBridge.Detach();
        }

        /// <summary>把 HTTP 对端命令转给当前引擎实例（引擎可能未启动/热重载中）。</summary>
        private static async Task<string?> EngineCmd(ClusterEngineHolder holder,
            Func<ClusterEngine, Task<string?>> run)
        {
            var engine = holder.Engine;
            if (engine is null || !engine.IsRunning) return "引擎未运行";
            return await run(engine);
        }

        /// <summary>
        /// /hotha/pair 配对端点授权（onPair 回调）：校验一次性配对码 → 按加入来源地址自愈本机对端配置 →
        /// 返回本机配置的对端镜像 + 本机 Token（加入方采纳后双机一致——与「导出对端配置文件」同一语义，
        /// 仅运输通道从文件换成 HTTP）。null=拒绝（403）：码无效，或本机尚未完成向导（无配置无从镜像）。
        /// 对端地址为空（待配对形态）不拒绝——本端点正是它的补全途径（见 AdoptJoinSourceAddress）。
        /// </summary>
        private Ha.Core.Models.ClusterConfig? GrantJoin(string? code, string? sourceIp)
        {
            if (!pairing.TryConsume(code)) return null;
            var cfg = ConfigStore.TryLoad();
            if (cfg is null) return null;
            if (AdoptJoinSourceAddress(cfg, sourceIp))
            {
                try { ConfigStore.Save(cfg); } catch { /* 落盘失败不阻断下发：内存副本已自愈本次镜像 */ }
                log.Info($"对端 {sourceIp} 已凭配对码加入集群：对端地址已按加入来源回写，引擎热重载即建立心跳"
                    + "（心跳/VIP/任务/Token 全部对齐，无需本机再手工配置）");
                // 码单次使用天然串行化，无并发热重载；fire-and-forget 不阻塞 HTTP 响应（B 还等着拿 grant）
                _ = holder.ReloadAsync();
            }
            var grant = PeerConfigExporter.BuildPeer(cfg);
            grant.PairingToken = NodeStateStore.GetOrCreateToken().Token;
            return grant;
        }

        /// <summary>
        /// 加入来源地址采纳（行业标准语义：对端真实地址以「加入时刻的事实」为准——k8s 节点自报地址、
        /// 其他集群软件添加节点时即时连接的地址同理）：来源地址=对端到本机可达路径的对端侧地址，
        /// 即本机回连对端（心跳/传输/对端命令）的正确地址。主节点向导预填了占位 IP 或留空（待配对）时，
        /// 以此自动纠偏，消灭「占位地址无人纠正 → 心跳永远发错地方」的缝隙。
        /// 返回 true=配置已变更（调用方需落盘 + 热重载）；false=无需变更（已一致或来源非法）。
        /// </summary>
        internal static bool AdoptJoinSourceAddress(Ha.Core.Models.ClusterConfig cfg, string? sourceIp)
        {
            if (string.IsNullOrWhiteSpace(sourceIp) ||
                !System.Net.IPAddress.TryParse(sourceIp, out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                return false;
            if (cfg.Peer.PeerAddress == sourceIp) return false;
            var wasShadowName = string.IsNullOrWhiteSpace(cfg.Peer.Name) || cfg.Peer.Name == cfg.Peer.PeerAddress;
            cfg.Peer.PeerAddress = sourceIp;
            cfg.Peer.LocalAddress = sourceIp;
            // 向导把 Peer.Name 写成对端 IP（地址的影子）；A 无从知道 B 的机器名，沿用影子约定即可，
            // B 侧配置里自持真实机器名（FinishJoinAsync 覆盖为 MachineName）
            if (wasShadowName) cfg.Peer.Name = sourceIp;
            // Self.PeerAddress 是同一对端地址在 Self 视角的冗余副本（向导回填/BuildPeer 读取），同步对齐
            cfg.Self.PeerAddress = sourceIp;
            return true;
        }

        /// <summary>
        /// 引擎热重载后刷新 SyncRuntime 的 ambient 传输客户端（ClusterEngineHolder.ReloadAsync 尾部回调）：
        /// 对端地址/Token 可能已变——向导在线加入（采纳新 Token）或 config.save 改对端 IP 之后，
        /// 不刷新则各 Provider 仍打旧地址/旧 Token（旧缺陷：改配置后必须重启服务才生效，本回调一并修复）。
        /// </summary>
        internal static void ReconfigureSyncRuntime()
        {
            var cfg = ConfigStore.TryLoad();
            SyncRuntime.Configure(
                BuildTransferClientOrNull(cfg, NodeStateStore.GetOrCreateToken().Token),
                cfg?.Peer.PeerAddress,
                cfg?.Self.Name);
        }

        /// <summary>传输地址列表（主地址在前 + TransferAddresses 备选，去重）——
        /// TransferClient 多地址换路的输入。数据传输与协调命令（peerTakeover/peerDemote）共用。</summary>
        internal static IReadOnlyList<string> BuildTransferAddresses(Ha.Core.Models.ClusterConfig cfg) =>
            new[] { cfg.Peer.PeerAddress }
                .Concat(cfg.TransferAddresses)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>按配置构造传输客户端；对端地址为空（全新装机待配对态）返回 null 而非抛出——
        /// 2026-10-20 实测产品级缺陷：TransferClient 构造对空地址列表抛 ArgumentException，
        /// 未配对机器的服务陷入「启动即崩→SCM 拉起→再崩」循环（本机崩溃 805 次的根因）。
        /// 待配对态本就该以 PendingPair 模式待命（引擎已支持），传输客户端热重载配对完成后自然就位。</summary>
        internal static TransferClient? BuildTransferClientOrNull(Ha.Core.Models.ClusterConfig? cfg, string token)
        {
            if (cfg is null) return null;
            var addrs = BuildTransferAddresses(cfg);
            if (addrs.Count == 0) return null;
            return new TransferClient(addrs, cfg.PeerTransferPort ?? cfg.TransferPort, token);
        }
    }
}
