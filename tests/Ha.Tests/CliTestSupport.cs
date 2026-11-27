using System.ComponentModel;
using System.Text;
using Ha.Cli;
using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Tests;

// CLI 测试替身：命令逻辑经 CliDeps 取外部依赖，这里逐项换成内存实现——
// 不装卸服务（FakeServiceFactory 模拟 SCM）、不连 hotha-control 管道（FakeControl）、不改注册表（FakeTlsStore）。

/// <summary>标准输出口：捕获输出；ReadLine 按预置答案出队，答完返回 null（等同无人值守的 EOF）。</summary>
internal sealed class TestConsole : IConsole
{
    private readonly StringBuilder _out = new();
    private readonly Queue<string?> _answers = new();

    /// <summary>stdin 全文（rawop 从管道读入时用）。</summary>
    public string StdinText { get; set; } = "";

    /// <summary>已输出的全部文本，行尾统一成 \n。</summary>
    public string Output => _out.ToString().Replace("\r\n", "\n");

    public void Feed(params string?[] answers)
    {
        foreach (var a in answers) _answers.Enqueue(a);
    }

    public void Write(string? text) => _out.Append(text);

    public void WriteLine(string? line)
    {
        _out.AppendLine(line);
    }

    public string? ReadLine() => _answers.Count > 0 ? _answers.Dequeue() : null;

    public string ReadToEnd() => StdinText;
}

/// <summary>控制管道替身：记录每次请求，按脚本返回应答或抛异常。</summary>
internal sealed class FakeControl : IControlChannel
{
    /// <summary>每个请求的 (op, Force, Tail, 超时毫秒)。</summary>
    public List<(string Op, bool Force, int Tail, int TimeoutMs)> Calls { get; } = new();

    public Func<ControlRequest, ControlResponse>? OnCall { get; set; }

    /// <summary>不为 null 时每次调用都抛该异常（模拟服务未运行、超时）。</summary>
    public Exception? Throw { get; set; }

    public Task<ControlResponse> CallAsync(ControlRequest req, int timeoutMs = 15000, CancellationToken ct = default)
    {
        Calls.Add((req.Op, req.Force, req.Tail, timeoutMs));
        if (Throw is not null) return Task.FromException<ControlResponse>(Throw);
        return Task.FromResult(OnCall?.Invoke(req) ?? new ControlResponse { Ok = true });
    }
}

/// <summary>
/// 按 SCM 语义建模的服务：Start/Stop 只在合法状态下被接受，下发后进入过渡态，
/// 若干次状态查询后落到目标态；WaitFor 对应 WaitForStatus。
/// </summary>
internal sealed class FakeService : IServiceController
{
    private const int DefaultPending = 2;

    public string ServiceName { get; set; } = "HotHA";

    /// <summary>当前状态；直接赋值设定初始状态。</summary>
    public SvcState State { get; set; } = SvcState.Stopped;

    /// <summary>处于过渡态时再被查询几次才落到 SettlesTo；int.MaxValue = 永不落定。</summary>
    public int PendingPolls { get; set; }

    public SvcState SettlesTo { get; set; }

    /// <summary>永远到不了的目标状态：用来单独模拟「停得下但起不来」或「停不下来」。</summary>
    public HashSet<SvcState> NeverReaches { get; } = new();

    /// <summary>为 true 时 SCM 拒绝一切启停控制（模拟权限不足）。</summary>
    public bool DenyControl { get; set; }

    /// <summary>被接受的控制，按顺序。</summary>
    public List<string> Accepted { get; } = new();

    /// <summary>被 SCM 拒绝的控制，按顺序。</summary>
    public List<string> Rejected { get; } = new();

    public List<(SvcState Target, int TimeoutSec)> Waits { get; } = new();

    public SvcState GetState()
    {
        if (State.IsPending() && PendingPolls > 0 && PendingPolls != int.MaxValue && --PendingPolls == 0)
            State = SettlesTo;
        return State;
    }

    public void Start() => Control("Start", SvcState.StartPending, SvcState.Running, SvcState.Stopped);

    public void Stop() => Control("Stop", SvcState.StopPending, SvcState.Stopped, SvcState.Running, SvcState.Paused);

    public void Continue() => Control("Continue", SvcState.ContinuePending, SvcState.Running, SvcState.Paused);

    public bool WaitFor(SvcState state, TimeSpan timeout)
    {
        Waits.Add((state, (int)timeout.TotalSeconds));
        if (State == state) return true;
        if (State.IsPending() && SettlesTo == state && !NeverReaches.Contains(state))
        {
            State = state;
            PendingPolls = 0;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
    }

    private void Control(string name, SvcState pending, SvcState next, params SvcState[] allowed)
    {
        if (DenyControl)
        {
            Rejected.Add(name);
            throw new InvalidOperationException(
                $"无法启动计算机 . 上的服务 {ServiceName}。", new Win32Exception(5, "拒绝访问。"));
        }
        if (Array.IndexOf(allowed, State) < 0)
        {
            Rejected.Add(name);
            throw new InvalidOperationException($"{ServiceName} 当前状态 {State} 不接受 {name}", new Win32Exception(1061));
        }
        Accepted.Add(name);
        State = pending;
        SettlesTo = next;
        PendingPolls = DefaultPending;
    }
}

internal sealed class FakeServiceFactory : IServiceControllerFactory
{
    public FakeService Service { get; set; } = new();

    /// <summary>每条 sc 命令的完整参数。</summary>
    public List<string> ScCalls { get; } = new();

    /// <summary>按 sc 参数给出 (退出码, 输出)；返回 null = 成功(0)。</summary>
    public Func<string, (int ExitCode, string Output)?>? OnSc { get; set; }

    public IServiceController Open(string serviceName) => Service;

    public (int ExitCode, string Output) RunSc(string arguments)
    {
        ScCalls.Add(arguments);
        var result = OnSc?.Invoke(arguments) ?? (0, "");
        // 与 SCM 一致：创建成功后服务才算已注册，删除成功后不再存在
        if (result.Item1 == 0 && arguments.StartsWith("create ", StringComparison.Ordinal))
            Service.State = SvcState.Stopped;
        if (result.Item1 == 0 && arguments.StartsWith("delete ", StringComparison.Ordinal))
            Service.State = SvcState.NotInstalled;
        return result;
    }
}

internal static class CliTest
{
    /// <summary>把理论的定长参数拼成 argv（空串位置不参与）。</summary>
    public static string[] Args(params string[] parts) => parts.Where(x => x.Length > 0).ToArray();

    /// <summary>子串出现次数（.NET Framework 没有 string.Split(string)）。</summary>
    public static int Count(string text, string needle) =>
        text.Split(new[] { needle }, StringSplitOptions.None).Length - 1;
}

/// <summary>配置与 Token 的内存替身。ConfigDir 指向调用方给的真实目录（purge-data 测试用临时目录）。</summary>
internal sealed class FakeClusterStore : IClusterStore
{
    public string ConfigDir { get; set; } = Path.Combine(Path.GetTempPath(), "hotha-cli-unused-" + Guid.NewGuid().ToString("N"));

    public string LocalConfigPath => Path.Combine(ConfigDir, "cluster.json");

    public ClusterConfig? Local { get; set; }

    public Dictionary<string, ClusterConfig> Files { get; } = new();

    public List<(ClusterConfig Cfg, string? Path)> Saved { get; } = new();

    public string Token { get; set; } = new('T', 64);

    public string? AdoptedToken { get; private set; }

    public ClusterConfig? LoadLocal() => Local;

    public ClusterConfig? LoadFile(string path) => Files.TryGetValue(Path.GetFullPath(path), out var cfg) ? cfg : null;

    public void Save(ClusterConfig cfg, string? path = null) => Saved.Add((cfg, path));

    /// <summary>经「含凭据文件」通道写出的（权限收紧的那条路径）。</summary>
    public List<(ClusterConfig Cfg, string Path)> SavedSecret { get; } = new();

    public void SaveSecret(ClusterConfig cfg, string path)
    {
        SavedSecret.Add((cfg, path));
        Saved.Add((cfg, path));
    }

    public (string Token, bool Created) GetOrCreateToken() => (Token, false);

    public (bool Adopted, string? Reason) AdoptPairingToken(string? pairingToken)
    {
        AdoptedToken = pairingToken;
        return (true, null);
    }
}

internal sealed class FakeLocalSystem : ILocalSystem
{
    public bool Admin { get; set; }

    public string MachineName => "CLI-TEST";

    public string OsVersion => "Microsoft Windows NT 10.0.99999.0";

    public List<(string Adapter, string Ip, int Prefix)> IPv4 { get; } = new() { ("以太网", "192.168.1.10", 24) };

    public bool TcpResult { get; set; } = true;

    public List<(string Host, int Port, int TimeoutMs)> TcpProbes { get; } = new();

    public Func<string, string>? OnCollect { get; set; }

    public bool IsAdmin() => Admin;

    public List<(string Adapter, string Ip, int Prefix)> EnumerateIPv4() => IPv4;

    public Task<bool> TcpProbeAsync(string host, int port, int timeoutMs)
    {
        TcpProbes.Add((host, port, timeoutMs));
        return Task.FromResult(TcpResult);
    }

    public string CollectDiagnostics(string reason) => OnCollect?.Invoke(reason) ?? throw new InvalidOperationException("收集失败");
}

internal sealed class FakeFirewall : IFirewall
{
    public bool RulesExist { get; set; } = true;

    public List<string> Removed { get; } = new();

    public List<(int Heartbeat, int Transfer)> Ensured { get; } = new();

    public List<string> Errors { get; } = new();

    public bool RuleExists(string ruleName) => RulesExist;

    public List<string> EnsureAll(int heartbeatPort, int transferPort)
    {
        Ensured.Add((heartbeatPort, transferPort));
        return Errors;
    }

    public void Remove(string ruleName) => Removed.Add(ruleName);

    /// <summary>「全部移除」被调用的次数（卸载与安装回滚都应走它，而不是逐条删固定名称）。</summary>
    public int RemoveAllCalls { get; private set; }

    public List<string> RemoveAll()
    {
        RemoveAllCalls++;
        return Errors;
    }
}

internal sealed class FakeVipFactory : IVipFactory
{
    public string? BindError { get; set; }

    public string? UnbindError { get; set; }

    public bool Held { get; set; }

    public int Broadcasts { get; private set; }

    public List<(string Ip, int Prefix)> Created { get; } = new();

    public IVipHandle Create(string ip, int prefix, Action<string> log)
    {
        Created.Add((ip, prefix));
        return new FakeVip(this);
    }

    private sealed class FakeVip : IVipHandle
    {
        private readonly FakeVipFactory _owner;

        public FakeVip(FakeVipFactory owner) => _owner = owner;

        public Task<string?> BindAsync()
        {
            if (_owner.BindError is null) _owner.Held = true;
            return Task.FromResult(_owner.BindError);
        }

        public Task<string?> UnbindAsync()
        {
            if (_owner.UnbindError is null) _owner.Held = false;
            return Task.FromResult(_owner.UnbindError);
        }

        public bool IsHeld() => _owner.Held;

        public void BroadcastGratuitousArp() => _owner.Broadcasts++;

        public void Dispose()
        {
        }
    }
}

internal sealed class FakeTlsStore : ITlsSettingsStore
{
    public Dictionary<Tls12Setting, string?> Values { get; } = new();

    public List<string> Writes { get; } = new();

    /// <summary>为 true 时 Set / Remove 抛「拒绝访问」（模拟 HKLM 无写权限）。</summary>
    public bool DenyWrite { get; set; }

    /// <summary>最多允许成功的写入次数，之后每次写入都抛「拒绝访问」（模拟写到一半被拒）。</summary>
    public int AllowWrites { get; set; } = int.MaxValue;

    public string? Get(Tls12Setting setting) => Values.TryGetValue(setting, out var v) ? v : null;

    public void Set(Tls12Setting setting, int value)
    {
        CheckWrite();
        Values[setting] = value.ToString();
    }

    public void Remove(Tls12Setting setting)
    {
        CheckWrite();
        Values.Remove(setting);
    }

    private void CheckWrite()
    {
        Writes.Add("write");
        if (DenyWrite || Writes.Count > AllowWrites) throw new UnauthorizedAccessException("不允许所请求的注册表访问权。");
    }
}

/// <summary>把全部替身装进 CliDeps，并提供与进程入口相同的调用路径（解析 → 分发 → 退出码）。</summary>
internal sealed class CliRig
{
    public TestConsole Console { get; } = new();

    public FakeControl Control { get; } = new();

    public FakeServiceFactory Services { get; } = new();

    public FakeClusterStore Cluster { get; } = new();

    public FakeLocalSystem Local { get; } = new();

    public FakeFirewall Firewall { get; } = new();

    public FakeVipFactory Vip { get; } = new();

    public FakeTlsStore Tls { get; } = new();

    /// <summary>等待预算：毫秒级即可区分「等到落定」与「超时」，不必跑满生产的 30 秒；轮询间隔为 0 让过渡态按查询次数推进。</summary>
    public TimeSpan ServiceWait { get; set; } = TimeSpan.FromMilliseconds(300);

    public CliDeps Build(IClusterStore? cluster = null) => new()
    {
        Console = Console,
        Control = Control,
        Services = Services,
        Cluster = cluster ?? Cluster,
        Local = Local,
        Firewall = Firewall,
        Vip = Vip,
        Tls = Tls,
        ServiceWait = ServiceWait,
        ServicePoll = TimeSpan.Zero,
    };

    public Task<int> RunAsync(params string[] args) => CliHost.RunAsync(args, Build());

    public Task<int> RunAsync(IClusterStore cluster, params string[] args) => CliHost.RunAsync(args, Build(cluster));
}
