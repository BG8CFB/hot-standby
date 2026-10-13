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
        var logDir = Path.Combine(
            Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA"), "logs");
        Directory.CreateDirectory(logDir);
        File.AppendAllText(Path.Combine(logDir, $"hotha-{DateTime.Now:yyyyMMdd}.log"),
            $"{DateTime.Now:HH:mm:ss.fff} [FATAL] 未处理异常，进程将退出由服务控制器拉起: {e.ExceptionObject}\r\n");
    }
    catch { /* 落盘失败也必须退出 */ }
    Environment.Exit(1);
};
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    // 观察不到的 Task 异常默认不再崩进程（.NET 45+ 行为），此处仅记录防静默吞错
    try { Console.Error.WriteLine($"[HotHA] 未观察 Task 异常: {e.Exception}"); } catch { /* 输出失败忽略 */ }
    e.SetObserved();
};

var builder = Host.CreateApplicationBuilder(args);

// Windows 服务化（sc create HotHA binPath=... ；也支持控制台直接跑便于调试）
builder.Services.AddWindowsService(o => o.ServiceName = "HotHA");

// 组合根注册
var eventLog = new RingEventLog(capacity: 5000);
builder.Services.AddSingleton(eventLog);
builder.Services.AddSingleton<ISyncProviderFactory>(new CompositeProviderFactory());
builder.Services.AddSingleton<ISyncProviderHost>(sp =>
    new SyncProviderHost(sp.GetRequiredService<ISyncProviderFactory>(),
        msg => sp.GetRequiredService<RingEventLog>().Info(msg)));
builder.Services.AddSingleton<ClusterEngineHolder>(sp => new ClusterEngineHolder(
    sp.GetRequiredService<RingEventLog>(),
    () =>
    {
        var cfg = ConfigStore.TryLoad() ?? throw new InvalidOperationException("集群配置不存在");
        // 缺陷修复（Token 击穿）：未设置 HOTHA_TOKEN 时不再回落公开默认值——经 NodeStateStore 生成/读取
        // 持久化 Token（详见其 GetOrCreateToken 注释）
        var token = NodeStateStore.GetOrCreateToken().Token;
        var peerPort = cfg.PeerTransferPort ?? cfg.TransferPort;
        return new ClusterEngine(cfg,
            sp.GetRequiredService<RingEventLog>(),
            sp.GetRequiredService<ISyncProviderHost>(),
            peerTakeover: (peer, timeoutMs) =>
            {
                var client = new TransferClient(peer, peerPort, token);
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerTakeoverAsync(cts.Token);
            },
            peerDemote: (peer, timeoutMs) =>
            {
                // 自动回切的组合指令（本机升主后命令对端降级）；服务端处理=TransferServer POST /peer/demote
                var client = new TransferClient(peer, peerPort, token);
                using var cts = new CancellationTokenSource(timeoutMs);
                return client.PeerDemoteAsync(cts.Token);
            });
    }));
builder.Services.AddSingleton<ControlServer>();
builder.Services.AddHostedService<Ha.Agent.HaAgentService>();

var host = builder.Build();
host.Run();

namespace Ha.Agent
{
    /// <summary>
    /// 主托管服务：启动控制管道 + 传输服务端 + 引擎；事件日志双写（内存环形 + %ProgramData%\HotHA\logs）。
    /// </summary>
    internal sealed class HaAgentService(
        RingEventLog log,
        ClusterEngineHolder holder,
        ControlServer control) : IHostedService
    {
        private TransferServer? _transfer;
        private static readonly object LogLock = new();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // 日志目录跟随配置目录（HOTHA_CONFIG_DIR 测试隔离；缺省 %ProgramData%\HotHA）
            var cfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");
            var logDir = Path.Combine(cfgDir, "logs");
            Directory.CreateDirectory(logDir);

            log.OnAppended += (time, level, message) =>
            {
                try
                {
                    lock (LogLock)
                    {
                        File.AppendAllText(Path.Combine(logDir, $"hotha-{time:yyyyMMdd}.log"),
                            $"{time:HH:mm:ss.fff} [{level}] {message}\r\n");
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
            // 缺陷修复（Token 击穿）：与引擎侧同源解析；新生成时给出提示（不回显 Token 本体，防日志泄密）
            var (token, tokenCreated) = NodeStateStore.GetOrCreateToken();
            if (tokenCreated)
                log.Info("已生成本机集群通信 Token（随机 32 字节，持久化于配置目录 token.txt，重启保持稳定）。"
                    + "两节点配对推荐用向导「导出对端配置」（文件自动携带 Token，对端导入即配对）；"
                    + "或复制 token.txt 到对端同路径 / 两节点设置相同的 HOTHA_TOKEN 环境变量");
            _transfer = new TransferServer(cfg?.TransferPort ?? 5391, token,
                onPeerTakeover: () => EngineCmd(holder, e => e.AcceptPeerDirectedTakeoverAsync()),
                onPeerDemote: () => EngineCmd(holder, e => e.AcceptPeerDirectedDemoteAsync()));
            _transfer.Start();

            SyncRuntime.Configure(
                cfg is null ? null : new TransferClient(cfg.Peer.PeerAddress, cfg.PeerTransferPort ?? cfg.TransferPort, token),
                cfg?.Peer.PeerAddress,
                cfg?.Self.Name);

            // M4：防火墙规则幂等自愈（缺规则自动补，失败仅告警不阻断启动）
            var fwErrors = FirewallHelper.EnsureAll(cfg?.Heartbeat.Port ?? 5390, cfg?.TransferPort ?? 5391);
            foreach (var fwErr in fwErrors) log.Warn($"防火墙: {fwErr}");

            // M4：告警器（事件日志 + 可选 SMTP；NotifyConfig 未配置时仅事件日志通道）
            _alerter?.Dispose();
            _alerter = new Alerter(LoadNotifyConfig(), log);

            // 审计缺陷 C16 修复：Provider 静态事件出口（EventSink）接入服务态告警链——
            // 必须在 Alerter 创建后挂接，事件经 RingEventLog 流入 Alerter 的告警通道并随双写落盘
            ProviderEventBridge.Attach(log);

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
                var cfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HotHA");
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
    }
}
