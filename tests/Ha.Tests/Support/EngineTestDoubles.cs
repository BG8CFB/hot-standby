using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ha.Agent.Engine;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Net;

namespace Ha.Tests;

/// <summary>net48 的 ConcurrentQueue 没有 Clear：排空到空。</summary>
internal static class QueueCompat
{
    public static void Clear<T>(this ConcurrentQueue<T> queue)
    {
        while (queue.TryDequeue(out _)) { }
    }
}

/// <summary>两轨可用的有界等待（net48 没有 Task.WaitAsync）：超时抛 TimeoutException 并点名是哪一步等不起。</summary>
internal static class TestWait
{
    public static async Task<T> Within<T>(Task<T> task, TimeSpan budget, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(budget));
        if (done != task) throw new TimeoutException($"等待超时（{budget.TotalSeconds:0}s）：{what}");
        return await task;
    }

    public static async Task Within(Task task, TimeSpan budget, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(budget));
        if (done != task) throw new TimeoutException($"等待超时（{budget.TotalSeconds:0}s）：{what}");
        await task;
    }

    /// <summary>轮询直到条件成立或超时；返回最后是否成立。</summary>
    public static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan budget, int pollMs = 100)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(pollMs);
        }
        return condition();
    }
}

/// <summary>
/// 引擎协调器测试的替身。真实环境里 VIP 绑定与受控服务启停都要提权且慢，单测无从观测「解绑了几次、
/// 相对数据升主的先后次序」——这些替身把每一次调用记到一条共享时间线上，供断言次序与次数。
/// </summary>
internal static class EngineDoubles
{
    /// <summary>共享时间线：多个替身写同一条，断言跨组件的先后次序。</summary>
    internal sealed class Timeline
    {
        private readonly ConcurrentQueue<string> _items = new();
        private int _seq;

        public void Mark(string what)
        {
            _items.Enqueue($"{Interlocked.Increment(ref _seq):0000} {what}");
        }

        public List<string> Snapshot() => _items.ToList();

        public int Count(string what) => _items.Count(i => i.EndsWith(" " + what, StringComparison.Ordinal));

        /// <summary>第一次匹配的位置（标记以前缀匹配：「B.Vip.Bind」能命中「B.Vip.Bind(force=False)」）；-1=没有。</summary>
        public int IndexOf(string what) => _items.ToList().FindIndex(i => Matches(i, what));

        /// <summary>最后一次匹配的位置；-1=没有。</summary>
        public int LastIndexOf(string what)
        {
            var all = _items.ToList();
            return all.FindLastIndex(i => Matches(i, what));
        }

        private static bool Matches(string item, string what)
        {
            var space = item.IndexOf(' ');
            return space >= 0 && item.Substring(space + 1).StartsWith(what, StringComparison.Ordinal);
        }

        public override string ToString() => string.Join(" | ", _items);
    }

    /// <summary>虚拟 IP 操作面的替身：不碰 netsh，只记录并回报持有状态。</summary>
    internal sealed class FakeVip : IVipController
    {
        private readonly Timeline _timeline;
        private readonly string _node;

        public FakeVip(Timeline timeline, string node, string vip = "203.0.113.200")
        {
            _timeline = timeline;
            _node = node;
            Vip = vip;
        }

        public bool Held { get; set; }
        /// <summary>绑定失败的返回值；null=绑定成功。</summary>
        public string? BindError { get; set; }
        /// <summary>绑定动作的钩子（模拟「绑定之后进程崩溃」）。</summary>
        public Action? OnBound { get; set; }

        public string Vip { get; }

        public bool IsHeld() => Held;

        public Task<string?> BindAsync(bool force = false)
        {
            _timeline.Mark($"{_node}.Vip.Bind(force={force})");
            if (BindError is not null) return Task.FromResult<string?>(BindError);
            Held = true;
            OnBound?.Invoke();
            return Task.FromResult<string?>(null);
        }

        public Task<string?> UnbindAsync()
        {
            _timeline.Mark($"{_node}.Vip.Unbind(held={Held})");
            Held = false;
            return Task.FromResult<string?>(null);
        }

        public string? HoldingAdapterError() => null;

        public Task<string?> MigrateToFailoverAdapterAsync()
        {
            _timeline.Mark($"{_node}.Vip.Migrate");
            return Task.FromResult<string?>("未配置备用网卡");
        }

        public void BroadcastGratuitousArp(int count = 5) => _timeline.Mark($"{_node}.Vip.Arp");

        public void Dispose() { }
    }

    /// <summary>受控服务启停的替身：可设慢停 / 慢起，用来制造「停服务期间对端判死」这类时序。</summary>
    internal sealed class FakeServices : IGuardedServiceController
    {
        private readonly Timeline _timeline;
        private readonly string _node;
        private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

        public FakeServices(Timeline timeline, string node)
        {
            _timeline = timeline;
            _node = node;
        }

        public TimeSpan StopDelay { get; set; } = TimeSpan.Zero;
        public TimeSpan StartDelay { get; set; } = TimeSpan.Zero;
        public TaskCompletionSource<bool> StopStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>停不下来的服务与原因（CanStop=false、强杀失败……）；null=全部能停。这些服务保持在运行态。</summary>
        public IReadOnlyList<(string Service, string Error)>? StopFailures { get; set; }

        public bool IsRunning(string serviceName) => _running.Contains(serviceName);

        public async Task<IReadOnlyList<(string Service, string Error)>> EnsureAllRunningAsync(
            IReadOnlyList<string> services, TimeSpan totalBudget, CancellationToken ct)
        {
            _timeline.Mark($"{_node}.Svc.Start[{string.Join(",", services)}]");
            foreach (var s in services) _running.Add(s);
            if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, ct);
            return Array.Empty<(string, string)>();
        }

        public async Task<IReadOnlyList<(string Service, string Error)>> EnsureAllStoppedAsync(
            IReadOnlyList<string> services, TimeSpan totalBudget, CancellationToken ct)
        {
            _timeline.Mark($"{_node}.Svc.Stop[{string.Join(",", services)}]");
            StopStarted.TrySetResult(true);
            if (StopDelay > TimeSpan.Zero)
            {
                try { await Task.Delay(StopDelay, ct); }
                catch (OperationCanceledException) { return services.Select(s => (s, "已取消")).ToList(); }
            }
            var stuck = StopFailures ?? Array.Empty<(string, string)>();
            foreach (var s in services)
            {
                if (!stuck.Any(f => string.Equals(f.Service, s, StringComparison.OrdinalIgnoreCase))) _running.Remove(s);
            }
            return stuck;
        }
    }

    /// <summary>可编程的宿主替身：实现扩展能力接口，把每个钩子调用记到时间线上，并可注入各类失败 / 延迟。</summary>
    internal class HookHost : ISyncProviderHostEx
    {
        private readonly List<SyncJobDefinition> _jobs;

        public HookHost(Timeline timeline, string node, params string[] jobNames)
        {
            Timeline = timeline;
            Node = node;
            _jobs = jobNames.Select(n => new SyncJobDefinition { Id = "job-" + n, Name = n, Kind = SyncKind.Files, Enabled = true }).ToList();
        }

        /// <summary>调用时间线与节点标签（子类在钩子里记自己的标记）。</summary>
        protected Timeline Timeline { get; }
        protected string Node { get; }

        public List<(string JobName, string Reason)> Unready { get; set; } = new();
        public List<ReplicaLagState> Lags { get; set; } = new();
        public List<string> NotCaughtUp { get; set; } = new();
        public List<string> NotDrained { get; set; } = new();
        public string? JobState { get; set; }
        public string? JobLagSeconds { get; set; }
        public string? InitialSyncError { get; set; }
        public string? InitialSyncPendingNote { get; set; }
        public bool CatchUpThrows { get; set; }
        public bool ReconcileBlocks { get; set; }
        public TimeSpan CatchUpDelay { get; set; } = TimeSpan.Zero;
        /// <summary>钩子：排空时执行（用来在「本机仍是主、已冻结」的时点注入对端心跳等事件）。</summary>
        public Action? OnDrain { get; set; }
        /// <summary>钩子：数据升主时执行。</summary>
        public Action? OnPromote { get; set; }
        /// <summary>闸门：排空停在它上面直到放行（制造一个确定在途的变更）。</summary>
        public TaskCompletionSource<bool> DrainGate { get; set; } = Completed();
        public bool Built { get; set; } = true;
        public bool Frozen { get; private set; }

        public bool HookEnabled { get; set; } = true;

        private static TaskCompletionSource<bool> Completed()
        {
            var t = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            t.SetResult(true);
            return t;
        }

        public Task RebuildAsync(ClusterConfig cfg, NodeRole currentRole, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Rebuild:{currentRole}");
            return Task.CompletedTask;
        }

        /// <summary>数据升主时报错的任务（引擎须把它们进快照与健康评估）。</summary>
        public List<string> PromoteFailed { get; set; } = new();

        public virtual Task PromoteAllAsync()
        {
            Timeline.Mark($"{Node}.Host.PromoteAll");
            OnPromote?.Invoke();
            return Task.CompletedTask;
        }

        public virtual async Task<IReadOnlyList<string>> PromoteAllReportingFailuresAsync()
        {
            await PromoteAllAsync().ConfigureAwait(false);
            return PromoteFailed.ToList();
        }

        /// <summary>闸门：数据降级停在它上面直到放行（模拟让出侧收尾挂死——交接等待须在它之前记录）。</summary>
        public TaskCompletionSource<bool> DemoteGate { get; set; } = Completed();

        public async Task DemoteAllAsync(string newPrimaryAddress)
        {
            Timeline.Mark($"{Node}.Host.DemoteAll");
            await DemoteGate.Task.ConfigureAwait(false);
        }

        public Task<IReadOnlyList<string>> CatchUpAllAsync(TimeSpan budget) => CatchUpAsync(onlyFlagged: false, budget, CancellationToken.None);

        public virtual Task<IReadOnlyList<string>> CatchUpAllForSwitchoverAsync(TimeSpan budget, CancellationToken ct) => CatchUpAsync(onlyFlagged: false, budget, ct);

        private async Task<IReadOnlyList<string>> CatchUpAsync(bool onlyFlagged, TimeSpan budget, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.CatchUp");
            if (CatchUpDelay > TimeSpan.Zero) await Task.Delay(CatchUpDelay, ct);
            if (CatchUpThrows) throw new InvalidOperationException("追平探针崩溃");
            return NotCaughtUp.ToList();
        }

        /// <summary>预排空的闸门（制造一个确定在途的预排空）；缺省立即放行。</summary>
        public TaskCompletionSource<bool> PreDrainGate { get; set; } = Completed();
        /// <summary>宿主收到的预排空 / 终排空预算（断言「预算来自配置」用；并发写用并发队列）。</summary>
        public ConcurrentQueue<TimeSpan> PreDrainBudgets { get; } = new();
        public ConcurrentQueue<TimeSpan> DrainBudgets { get; } = new();
        /// <summary>预排空预算内没追平的任务（只是信息，引擎不因此回滚）。</summary>
        public List<string> PreDrainLagging { get; set; } = new();
        /// <summary>钩子：预排空时执行（应用仍在写：此刻断言本机尚未冻结、受控服务仍在运行）。</summary>
        public Action? OnPreDrain { get; set; }

        public virtual async Task<IReadOnlyList<string>> PreDrainAllAsync(TimeSpan budget, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.PreDrain");
            PreDrainBudgets.Enqueue(budget);
            OnPreDrain?.Invoke();
            if (await Task.WhenAny(PreDrainGate.Task, Task.Delay(Timeout.Infinite, ct)) != PreDrainGate.Task)
                throw new OperationCanceledException(ct);
            return PreDrainLagging.ToList();
        }

        public virtual async Task<IReadOnlyList<string>> FreezeAllAsync(CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Freeze");
            await Task.CompletedTask;
            return Array.Empty<string>();
        }

        public virtual async Task<IReadOnlyList<string>> DrainAllAsync(TimeSpan totalBudget, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Drain");
            DrainBudgets.Enqueue(totalBudget);
            Frozen = true;
            OnDrain?.Invoke();
            // 与取消赛跑：引擎停止时排空必须能被打断（Provider 的排空契约同样要求可被 ct 打断）
            if (await Task.WhenAny(DrainGate.Task, Task.Delay(Timeout.Infinite, ct)) != DrainGate.Task)
                throw new OperationCanceledException(ct);
            return NotDrained.ToList();
        }

        public virtual Task<IReadOnlyList<string>> UnfreezeAllAsync(CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Unfreeze");
            Frozen = false;
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public Task PauseAllAsync() => Task.CompletedTask;
        public Task ResumeAllAsync(NodeRole role) => Task.CompletedTask;

        public async Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline)
        {
            Timeline.Mark($"{Node}.Host.Reconcile:{role}");
            await Task.CompletedTask;
        }

        public async Task ReconcileAsync(ClusterConfig cfg, NodeRole role, bool peerOnline, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.Reconcile:{role}");
            if (ReconcileBlocks) await new TaskCompletionSource<bool>().Task; // 无视取消：模拟卡死的种子
            await Task.CompletedTask;
        }

        /// <summary>闸门：原地重载停在它上面直到放行或被取消（模拟一个在途的大库种子）。</summary>
        public TaskCompletionSource<bool> ReloadGate { get; set; } = Completed();
        /// <summary>最近一次 ReloadJobsAsync 收到的角色（协商未落定时不应以 Unknown 重载）。</summary>
        public NodeRole? ReloadRole { get; set; }

        public async Task ReloadJobsAsync(ClusterConfig cfg, NodeRole role, CancellationToken ct)
        {
            Timeline.Mark($"{Node}.Host.ReloadJobs");
            ReloadRole = role;
            // 与取消赛跑：种子可达小时级，安全动作打断、引擎停止都必须能中断它
            if (await Task.WhenAny(ReloadGate.Task, Task.Delay(Timeout.Infinite, ct)) != ReloadGate.Task)
                throw new OperationCanceledException(ct);
        }

        public IReadOnlyList<string> PausedJobIds() => Paused.ToList();
        public IReadOnlyList<string> ValidateJobSet(ClusterConfig cfg) => Array.Empty<string>();
        public List<string> Paused { get; } = new();

        public Task<(bool Handled, string? Error)> FullMirrorAsync(string jobId, CancellationToken ct) =>
            Task.FromResult<(bool, string?)>((false, null));

        /// <summary>闸门：滞后探测停在它上面直到放行（制造「探测挂死」——接管守卫必须有自己的硬超时）。</summary>
        public TaskCompletionSource<bool> LagProbeGate { get; set; } = Completed();

        public async Task<IReadOnlyList<ReplicaLagState>> GetReplicaLagsAsync(CancellationToken ct)
        {
            if (await Task.WhenAny(LagProbeGate.Task, Task.Delay(Timeout.Infinite, ct)) != LagProbeGate.Task)
                throw new OperationCanceledException(ct);
            return Lags.ToList();
        }

        public IReadOnlyList<ReplicaLagState> GetReplicaLags() => Lags.ToList();

        public bool IsBuilt => Built;
        public Task<bool> WaitBuiltAsync(TimeSpan timeout) => Task.FromResult(Built);
        public Task StopAllAsync()
        {
            Timeline.Mark($"{Node}.Host.StopAll");
            return Task.CompletedTask;
        }

        public List<SyncJobStatus> GetAllStatuses() => JobState is null
            ? new()
            : new()
            {
                new SyncJobStatus
                {
                    JobId = _jobs.FirstOrDefault()?.Id ?? "gate-job",
                    State = JobState,
                    LagSeconds = JobLagSeconds is null ? (int?)null : int.Parse(JobLagSeconds),
                },
            };

        public IReadOnlyList<(string JobName, string Reason)> ReplicaUnready() => Unready.ToList();

        public Task<IReadOnlyList<(string JobName, List<string>? DivergentFiles)>> GetSwitchDivergenceAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string, List<string>?)>>(Array.Empty<(string, List<string>?)>());

        public Task<string?> PauseJobAsync(string jobId) => Task.FromResult<string?>(null);
        public Task<string?> ResumeJobAsync(string jobId, NodeRole role) => Task.FromResult<string?>(null);
        public Task<JobVerifyResult> VerifyJobAsync(string jobId, CancellationToken ct) =>
            Task.FromResult(new JobVerifyResult { Error = "替身不实现校验" });
    }

    /// <summary>伪造对端心跳的发送器：绕过通道、直接往目标端口发带合法校验码的报文——可以指定任意代次、
    /// 节点名、协议版本与切换会话，用来构造「对端代次更高」「对端在切换会话中」「对端是别的协议版本」。</summary>
    internal sealed class HeartbeatForger : IDisposable
    {
        private readonly UdpClient _udp = new();
        private readonly byte[] _key;
        private long _seq;

        public HeartbeatForger(string token)
        {
            _key = Ha.Core.Support.HashCompat.Sha256HashData(Encoding.UTF8.GetBytes(token));
        }

        public HeartbeatMessage Build(string node, NodeRole role, long epoch, ForgedExtension? extension = null, long? seq = null)
        {
            var msg = new HeartbeatMessage
            {
                Node = node,
                Cluster = null,
                Role = (int)role,
                Health = 0,
                VipHeld = role == NodeRole.Primary,
                Epoch = epoch,
                Seq = seq ?? Interlocked.Increment(ref _seq),
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                InstanceId = "forger-" + node,
            };
            if (extension is not null)
            {
                msg = msg with
                {
                    ProtocolVersion = extension.ProtocolVersion,
                    EpochFloor = extension.EpochFloor,
                    Transition = extension.Transition,
                    InMaintenance = extension.InMaintenance,
                };
            }
            using var h = new HMACSHA256(_key);
            var mac = h.ComputeHash(HeartbeatMessage.Encode(msg with { Hmac = null }));
            var prefix = new byte[8];
            Buffer.BlockCopy(mac, 0, prefix, 0, 8);
            return msg with { Hmac = Ha.Core.Support.HexCompat.ToHexString(prefix) };
        }

        public Task SendAsync(int port, HeartbeatMessage msg)
        {
            var bytes = HeartbeatMessage.Encode(msg);
            return _udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));
        }

        public void Dispose() => _udp.Dispose();
    }

    /// <summary>伪造报文里的扩展字段；ProtocolVersion 可指定成与对端不同的值。</summary>
    internal sealed class ForgedExtension
    {
        public int? ProtocolVersion { get; init; } = Ha.Net.HeartbeatProtocol.Version;
        public long EpochFloor { get; init; }
        public string? Transition { get; init; }
        public bool InMaintenance { get; init; }
    }
}
