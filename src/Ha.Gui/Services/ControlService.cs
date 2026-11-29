using System.IO;
using System.Runtime.CompilerServices;
using System.ServiceProcess;
using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Net;

// 测试经 internal 成员注入假的管道通道、读取消息框窗口状态（tests/Ha.Gui.Tests）
[assembly: InternalsVisibleTo("Ha.Gui.Tests")]
[assembly: InternalsVisibleTo("UxShots")]   // tools/UxShots 离屏截图工具（开发用，不进安装包）

namespace Ha.Gui.Services;

/// <summary>控制管道 op 名。只在服务层内部使用，不出界面（规格 2/2 §1 原则 3：界面不说 op 名）。</summary>
public static class Ops
{
    public const string Status = "status";
    public const string Logs = "logs";
    public const string Stats = "stats";
    public const string ConfigGet = "config.get";
    public const string ConfigSave = "config.save";
    public const string EngineStart = "engine.start";
    public const string EngineStop = "engine.stop";
    public const string Failover = "failover";
    public const string Takeover = "takeover";
    public const string TakeoverGuarded = "takeover.guarded";
    public const string ElectSource = "elect.source";
    public const string MaintenanceOn = "maintenance.on";
    public const string MaintenanceOff = "maintenance.off";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string JobResync = "job.resync";
    public const string JobVerify = "job.verify";
    public const string JobVerifyStop = "job.verify.stop";
    public const string ConfigClear = "config.clear";
    public const string ProbeDb = "probe.db";
    public const string ProbePorts = "probe.ports";
    public const string DiagCollect = "diag.collect";
    public const string PairCode = "pair.code";
}

/// <summary>
/// 各操作的等待预算（毫秒）。界面文案里的秒数一律由这里换算，不单独写数字。
/// 切换类预算要覆盖服务端链路的最坏和（对端升主 60s + 观测窗 + 本机降级逐个停服务），
/// 超时文案统一带「可能仍在后台进行，请稍后查看状态，不要重复操作」（规格 2/2 §7.4）。
/// </summary>
public static class OpBudget
{
    public const int Status = 2000;
    public const int Logs = 2000;
    public const int Stats = 2000;
    public const int ConfigGet = 3000;
    /// <summary>保存配置：服务端校验 + 落盘 + 按分级重载；预算留足，超时另走「回读核对」。</summary>
    public const int ConfigSave = 15000;
    public const int Engine = 10000;
    public const int Sync = 10000;
    public const int Resync = 15000;
    public const int Verify = 6000;
    public const int Takeover = 60_000;
    public const int ElectSource = 60_000;
    public const int Failover = 150_000;
    public const int ClearConfig = 15000;
    public const int PairCode = 6000;
    public const int Diag = 30_000;
    public const int ProbeDb = 10_000;
    public const int ProbePorts = 6000;

    public static string Seconds(int ms) => Math.Max(1, (int)Math.Round(ms / 1000.0)).ToString();
}

/// <summary>管道调用的失败种类。界面据它决定文案，不再把超时说成「服务拒绝了」（GUI-18）。</summary>
public enum PipeFailureKind
{
    /// <summary>服务应答 Ok=false：请求被拒绝或操作没有完成，Error 是服务端给的原因。</summary>
    Rejected,
    /// <summary>等待服务应答超时：操作可能仍在后台进行。</summary>
    Timeout,
    /// <summary>连不上本机 HotHA 服务（未安装 / 已停止 / 正在启动 / 其它）。</summary>
    Unreachable,
    /// <summary>没有权限连接（控制台未以管理员身份运行）。</summary>
    AccessDenied,
    /// <summary>应答无法解析：服务与控制台版本不匹配。</summary>
    Protocol,
    /// <summary>窗口关闭等自身原因取消了等待；服务端可能仍在执行。</summary>
    Canceled,
    /// <summary>管道被服务端中途断开（服务刚重启，或请求被判为畸形后静默关闭）：预算还没用完就断了，这次操作的结果未知。</summary>
    ConnectionLost,
}

/// <summary>一次失败的管道调用。Error 是给人看的一句话（服务端原因或异常原文），Detail 只进「详细信息」折叠区。</summary>
public sealed record PipeFailure(PipeFailureKind Kind, string Error, string? Detail, ServiceFailure? Service = null);

/// <summary>一次管道调用的结果：Ok 时带应答体，否则带失败种类。不抛异常。</summary>
public sealed class PipeResult<T>
{
    private PipeResult(bool ok, T? value, ControlResponse? response, PipeFailure? failure)
    {
        Ok = ok;
        Value = value;
        Response = response;
        Failure = failure;
    }

    public bool Ok { get; }
    public T? Value { get; }
    /// <summary>原始应答（被拒绝时从这里取字段级错误等结构化信息）。</summary>
    public ControlResponse? Response { get; }
    public PipeFailure? Failure { get; }

    public static PipeResult<T> Success(T value, ControlResponse? response = null) => new(true, value, response, null);

    public static PipeResult<T> Fail(PipeFailure failure, ControlResponse? response = null) => new(false, default, response, failure);

    /// <summary>服务应答 Ok=false：带上原始应答，界面从这里取字段级错误等结构化信息。</summary>
    public static PipeResult<T> Rejected(ControlResponse resp) =>
        Fail(new PipeFailure(PipeFailureKind.Rejected, resp.Error ?? "服务没有接受这次请求", null), resp);

    /// <summary>把另一种结果类型的失败原样转过来。</summary>
    public static PipeResult<T> From<U>(PipeResult<U> other)
    {
        System.Diagnostics.Debug.Assert(!other.Ok);
        return Fail(other.Failure!);
    }
}

/// <summary>
/// 失败文案的三段式（规格 2/2 §7.5）：「{发生了什么}：{原因}。{怎么办}。」
/// whatHappens 是主指令（如「无法暂停同步」），后两段写原因与办法；异常原文不在这里出现。
/// </summary>
public static class PipeMessage
{
    public static string Describe(PipeFailure failure, string whatHappens, string? howTo = null)
    {
        switch (failure.Kind)
        {
            case PipeFailureKind.Rejected:
                return $"{whatHappens}：服务没有接受这次请求（{failure.Error}）。{howTo ?? "请按提示处理后重试"}。";
            case PipeFailureKind.Timeout:
                return $"{whatHappens}：等待回应超时，操作可能仍在后台进行。请稍后查看状态，不要重复操作。";
            case PipeFailureKind.Unreachable:
            case PipeFailureKind.AccessDenied:
                return $"{whatHappens}：{failure.Service?.ReasonText ?? "无法连接本机 HotHA 服务"}。{failure.Service?.HowTo ?? "请确认 HotHA 服务正在运行"}。";
            case PipeFailureKind.Protocol:
                return $"{whatHappens}：HotHA 服务返回了无法识别的数据，可能与管理控制台版本不一致。请确认两者是同一版本。";
            case PipeFailureKind.ConnectionLost:
                return $"{whatHappens}：HotHA 服务中断了连接（服务可能刚重启或没有接受这次请求）。请到事件页确认这次操作的结果，再决定是否重试，不要立即重复操作。";
            default:
                return $"{whatHappens}：控制台已停止等待，操作可能仍在后台进行。请稍后查看状态。";
        }
    }

    /// <summary>补充说明（进消息框第二段）；没有原文时返回空串。</summary>
    public static string Detail(PipeFailure failure) => failure.Detail ?? failure.Error ?? "";
}

/// <summary>数据库「测试连接」的结果。Supported=false 表示当前版本的服务不提供连接测试（不假成功）。</summary>
public sealed record DbTestResult(bool Supported, bool Ok, string Message, string? Version);

/// <summary>端口占用探测的一行。</summary>
public sealed record PortProbeRow(string Proto, int Port, bool Free, string Owner, bool Self);

/// <summary>数据库实例扫描的一行。</summary>
public sealed record DbInstanceRow(string Kind, string Name, int? Port, string Version, string Source)
{
    public string KindText => Kind.ToLowerInvariant() switch
    {
        "mysql" => "MySQL",
        "postgresql" or "postgres" => "PostgreSQL",
        "sqlserver" => "SQL Server",
        _ => Kind,
    };
}

/// <summary>
/// 界面对控制管道的全部访问口。实现保证：异步、每次调用带超时、不抛异常（失败统一成 PipeResult）、
/// 可被替换（测试注入假通道，不碰真实管道）。UI 线程绝不同步等待任何成员。
/// </summary>
public interface IControlService
{
    Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default);
    Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default);
    Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default);
    Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default);

    /// <summary>保存配置。baseRevision 是编辑所基于的修订号（防旧副本覆盖别处刚做的修改）；服务端拒绝时 Value 带字段级错误。</summary>
    Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default);

    /// <summary>执行一个写操作（op 名见 Ops），预算按 op 取。</summary>
    Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default);
    Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default);

    /// <summary>用给定的连接信息实际连一次数据库。settings 是任务的连接参数（键同任务定义）。</summary>
    Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default);
    Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default);

    /// <summary>签发一次性配对码（30 分钟内有效，一次性使用）。</summary>
    Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default);

    /// <summary>生成诊断包，返回文件路径。</summary>
    Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default);

    /// <summary>到指定地址的端口做一次 TCP 连通探测（对端节点「测试连接」、加入集群前自检）。</summary>
    Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default);
}

/// <summary>
/// 默认实现：经 Ha.Net.ControlClient 访问本机命名管道。全部成员先在调用线程建好请求，
/// 真正的 IO 经 ConfigureAwait(false) 不回 UI 线程；任何异常在这里就地归类，不出本类型。
/// </summary>
public sealed class ControlService : IControlService
{
    /// <summary>HotHA 服务的服务名（Ha.Agent 的 ServiceName）。</summary>
    public const string ServiceName = "HotHA";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<PipeResult<ClusterStatusSnapshot>> GetStatusAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.Status }, OpBudget.Status, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<ClusterStatusSnapshot>.From(r);
        var resp = r.Value!;
        if (resp.Ok && resp.Status is { } snap) return PipeResult<ClusterStatusSnapshot>.Success(snap, resp);
        return PipeResult<ClusterStatusSnapshot>.Fail(new PipeFailure(PipeFailureKind.Rejected,
            resp.Error ?? "服务没有返回集群状态", null));
    }

    public async Task<PipeResult<IReadOnlyList<EventLineDto>>> GetEventsAsync(int tail, CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.Logs, Tail = tail }, OpBudget.Logs, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<IReadOnlyList<EventLineDto>>.From(r);
        var resp = r.Value!;
        if (resp.Ok) return PipeResult<IReadOnlyList<EventLineDto>>.Success(resp.Events ?? new List<EventLineDto>(), resp);
        return PipeResult<IReadOnlyList<EventLineDto>>.Rejected(resp);
    }

    public async Task<PipeResult<ResourceStatsDto>> GetStatsAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.Stats }, OpBudget.Stats, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<ResourceStatsDto>.From(r);
        var resp = r.Value!;
        if (resp.Ok && resp.Stats is { } stats) return PipeResult<ResourceStatsDto>.Success(stats, resp);
        return PipeResult<ResourceStatsDto>.Rejected(resp);
    }

    public async Task<PipeResult<ClusterConfig?>> GetConfigAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.ConfigGet }, OpBudget.ConfigGet, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<ClusterConfig?>.From(r);
        return ConfigResultOf(r.Value!);
    }

    /// <summary>
    /// config.get 的应答 → 结果。服务在线但应答 Ok=false（配置文件损坏、读取被拒绝）不是「没有配置」：
    /// 一律按失败交给调用方（GUIS-01）——当成成功 + null 会让界面显示「未配置」，用户照提示重跑配置向导，
    /// 第一次保存就覆盖了原配置。只有服务在线且确实没有配置文件时才是成功 + null。
    /// </summary>
    internal static PipeResult<ClusterConfig?> ConfigResultOf(ControlResponse resp) =>
        resp.Ok ? PipeResult<ClusterConfig?>.Success(resp.Config, resp) : PipeResult<ClusterConfig?>.Rejected(resp);

    public async Task<PipeResult<ConfigSaveResultDto?>> SaveConfigAsync(ClusterConfig cfg, long? baseRevision, CancellationToken ct = default)
    {
        var req = new ControlRequest { Op = Ops.ConfigSave, Config = cfg, BaseRevision = baseRevision };
        var r = await CallAsync(req, OpBudget.ConfigSave, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<ConfigSaveResultDto?>.From(r);
        var resp = r.Value!;
        if (!resp.Ok)
        {
            var errors = resp.ConfigSave?.Errors ?? new List<FieldErrorDto>();
            var error = resp.Error ?? (errors.Count > 0
                ? string.Join("；", errors.Select(e => e.Message)) : "服务没有接受这份配置");
            var detail = errors.Count > 0 ? string.Join("\n", errors.Select(e => $"{e.Field}：{e.Message}")) : null;
            return PipeResult<ConfigSaveResultDto?>.Fail(new PipeFailure(PipeFailureKind.Rejected, error, detail), resp);
        }
        return PipeResult<ConfigSaveResultDto?>.Success(resp.ConfigSave, resp);
    }

    public async Task<PipeResult<bool>> RunAsync(string op, Action<ControlRequest>? fill = null, CancellationToken ct = default)
    {
        var req = new ControlRequest { Op = op };
        fill?.Invoke(req);
        var r = await CallAsync(req, BudgetOf(op), ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<bool>.From(r);
        return r.Value!.Ok ? PipeResult<bool>.Success(true, r.Value) : PipeResult<bool>.Rejected(r.Value);
    }

    /// <summary>op 的等待预算；未知 op 用 15 秒。</summary>
    public static int BudgetOf(string op) => op switch
    {
        Ops.EngineStart or Ops.EngineStop => OpBudget.Engine,
        Ops.Failover => OpBudget.Failover,
        Ops.Takeover => OpBudget.Takeover,
        Ops.TakeoverGuarded => OpBudget.Failover,
        Ops.ElectSource => OpBudget.ElectSource,
        Ops.MaintenanceOn or Ops.MaintenanceOff => OpBudget.Engine,
        Ops.Pause or Ops.Resume => OpBudget.Sync,
        Ops.JobResync => OpBudget.Resync,
        Ops.JobVerify or Ops.JobVerifyStop => OpBudget.Verify,
        Ops.ConfigClear => OpBudget.ClearConfig,
        Ops.ProbeDb => OpBudget.ProbeDb,
        Ops.ProbePorts => OpBudget.ProbePorts,
        Ops.DiagCollect => OpBudget.Diag,
        Ops.PairCode => OpBudget.PairCode,
        Ops.ConfigSave => OpBudget.ConfigSave,
        _ => 15000,
    };

    public async Task<PipeResult<IReadOnlyList<PortProbeRow>>> ProbePortsAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.ProbePorts }, OpBudget.ProbePorts, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<IReadOnlyList<PortProbeRow>>.From(r);
        var resp = r.Value!;
        if (!resp.Ok) return PipeResult<IReadOnlyList<PortProbeRow>>.Rejected(resp);
        var rows = (resp.ProbeResult ?? new List<Dictionary<string, string>>()).Select(d =>
        {
            int.TryParse(DictVal.Get(d, "port"), out var port);
            // 新版服务给 self=true（被 HotHA 自己占用）；旧版没有该标记时按属主是本服务判为自身占用。
            // 自身占用不算冲突：对调用方而言这个端口是可用的。
            var owner = DictVal.Get(d, "owner");
            var self = IsTrue(DictVal.Get(d, "self"))
                || owner.Contains("Ha.Agent", StringComparison.OrdinalIgnoreCase);
            var free = string.Equals(DictVal.Get(d, "status"), "free", StringComparison.OrdinalIgnoreCase) || self;
            return new PortProbeRow(DictVal.Get(d, "proto").ToUpperInvariant(), port, free, owner, self);
        }).ToList();
        return PipeResult<IReadOnlyList<PortProbeRow>>.Success(rows, resp);
    }

    public async Task<PipeResult<DbTestResult>> TestDbConnectionAsync(SyncKind kind, IReadOnlyDictionary<string, string> settings, CancellationToken ct = default)
    {
        var probe = new Dictionary<string, string>
        {
            ["kind"] = kind switch
            {
                SyncKind.MySql => "mysql",
                SyncKind.PostgreSql => "postgresql",
                SyncKind.SqlServer => "sqlserver",
                _ => "files",
            },
        };
        // 只带连接相关的键，不带限速 / 目录扫描等无关参数；密码不落日志
        foreach (var key in new[] { "Host", "Port", "User", "Password", "RootPassword", "BinDir", "Instance", "Database", "SaPassword", "IntegratedSecurity", "slotName" })
        {
            var hit = settings.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(hit.Value)) probe[hit.Key] = hit.Value;
        }
        var r = await CallAsync(new ControlRequest { Op = Ops.ProbeDb, Probe = probe }, OpBudget.ProbeDb, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<DbTestResult>.From(r);
        var resp = r.Value!;
        if (!resp.Ok) return PipeResult<DbTestResult>.Fail(new PipeFailure(PipeFailureKind.Rejected,
            resp.Error ?? "连接测试没有完成", resp.DbTest?.Message));
        if (resp.DbTest is { } test)
            return PipeResult<DbTestResult>.Success(new DbTestResult(true, test.Ok, test.Message ?? (test.Ok ? "连接成功" : "连接失败"), test.Version), resp);
        // 旧版服务只做实例扫描、不会实际连接：如实报告不支持，不假成功
        return PipeResult<DbTestResult>.Success(new DbTestResult(false, false, "当前版本的 HotHA 服务不支持连接测试", null), resp);
    }

    public async Task<PipeResult<IReadOnlyList<DbInstanceRow>>> ScanDbInstancesAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.ProbeDb, Probe = new Dictionary<string, string> { ["kind"] = "all" } },
            OpBudget.ProbeDb, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<IReadOnlyList<DbInstanceRow>>.From(r);
        var resp = r.Value!;
        if (!resp.Ok) return PipeResult<IReadOnlyList<DbInstanceRow>>.Rejected(resp);
        var rows = (resp.ProbeResult ?? new List<Dictionary<string, string>>()).Select(d =>
        {
            int.TryParse(DictVal.Get(d, "port"), out var port);
            return new DbInstanceRow(DictVal.Get(d, "kind"), DictVal.Get(d, "name"), port == 0 ? null : port,
                DictVal.Get(d, "version"), DictVal.Get(d, "source"));
        }).ToList();
        return PipeResult<IReadOnlyList<DbInstanceRow>>.Success(rows, resp);
    }

    public async Task<PipeResult<string>> IssuePairCodeAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.PairCode }, OpBudget.PairCode, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<string>.From(r);
        var resp = r.Value!;
        // 协议约定：pair.code 成功时 Error 字段承载码原文
        if (resp.Ok && !string.IsNullOrEmpty(resp.Error)) return PipeResult<string>.Success(resp.Error!, resp);
        return PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Rejected,
            resp.Ok ? "服务没有返回配对码" : resp.Error ?? "配对码没有签发", null));
    }

    public async Task<PipeResult<string>> CollectDiagnosticsAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(new ControlRequest { Op = Ops.DiagCollect }, OpBudget.Diag, ct).ConfigureAwait(false);
        if (!r.Ok) return PipeResult<string>.From(r);
        var resp = r.Value!;
        if (resp.Ok && !string.IsNullOrEmpty(resp.Error)) return PipeResult<string>.Success(resp.Error!, resp);
        return PipeResult<string>.Rejected(resp);
    }

    public async Task<PipeResult<int>> ProbeTcpAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default)
    {
        // 本类的约定是不抛异常：没有可探测的目标直接回「被拒绝」，构造与发起连接都在 try 之内（GUIS-05）
        var target = (host ?? "").Trim();
        if (target.Length == 0 || port < 1 || port > 65535)
            return PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Rejected, "没有填写要探测的地址或端口", null));
        var client = new System.Net.Sockets.TcpClient();
        try
        {
            // net48 没有 ConnectAsync(host, port, ct) 重载：三轨统一用 WhenAny 硬超时，到点丢弃客户端
            var connecting = client.ConnectAsync(target, port);
            var done = await Task.WhenAny(connecting, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
            if (done != connecting)
            {
                ct.ThrowIfCancellationRequested();
                return PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Timeout,
                    $"等待 {Math.Max(1, (int)Math.Round(timeoutMs / 1000.0))} 秒没有连上", null));
            }
            await connecting.ConfigureAwait(false);
            return PipeResult<int>.Success(0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Canceled, "已取消", null));
        }
        catch (Exception ex)
        {
            // 连接被拒、主机解析不了、网络不可达：都是「连不上」，原文只进 Detail
            return PipeResult<int>.Fail(new PipeFailure(PipeFailureKind.Unreachable, ex.Message, ex.Message));
        }
        finally
        {
            client.Dispose();   // 到点丢弃的那个客户端也在这里释放
        }
    }

    // ============ 统一入口 ============

    private static async Task<PipeResult<ControlResponse>> CallAsync(ControlRequest req, int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return PipeResult<ControlResponse>.Fail(new PipeFailure(PipeFailureKind.Canceled, "已取消", null));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var resp = await ControlClient.CallAsync(req, timeoutMs, ct).ConfigureAwait(false);
            return PipeResult<ControlResponse>.Success(resp, resp);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return PipeResult<ControlResponse>.Fail(new PipeFailure(PipeFailureKind.Canceled, "已取消", null));
        }
        catch (JsonException ex)
        {
            return PipeResult<ControlResponse>.Fail(new PipeFailure(PipeFailureKind.Protocol, ex.Message, ex.Message));
        }
        catch (Exception ex)
        {
            // 超时与连不上都先过 ServiceStateProbe：管道不存在时「等待超时」的真实原因是服务未安装 / 已停止（UX-04）
            var failure = ServiceStateProbe.Classify(ex, timeoutMs);
            // 管道被服务端中途断开（服务刚重启、请求被判为畸形后静默关闭）：预算还没用完就断了，不是「等待超时」，
            // 这次操作的结果未知（GUIS-06）。客户端自己的硬超时抛的是 TimeoutException，不会走到这里
            var brokenPipe = ex is IOException && watch.ElapsedMilliseconds < timeoutMs;
            var kind = failure.Reason switch
            {
                ServiceDownReason.AccessDenied => PipeFailureKind.AccessDenied,
                ServiceDownReason.Timeout => brokenPipe ? PipeFailureKind.ConnectionLost : PipeFailureKind.Timeout,
                _ => PipeFailureKind.Unreachable,
            };
            if (kind == PipeFailureKind.ConnectionLost)
                failure = new ServiceFailure(ServiceDownReason.Unknown, "HotHA 服务中断了连接",
                    "服务可能刚重启或没有接受这次请求，稍后会自动重新连接", ex.Message);
            return PipeResult<ControlResponse>.Fail(new PipeFailure(kind, ex.Message, ex.Message, failure));
        }
    }

    private static bool IsTrue(string? v) =>
        string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1";
}

/// <summary>
/// 服务连通性诊断（只读）：把一次管道异常归类成「未安装 / 已停止 / 正在启动 / 无权限 / 超时」。
/// 判据先看异常种类与 Win32 错误码，再看控制管道是否存在（\\.\pipe\ 可以当目录列出），
/// 最后查服务控制管理器里 HotHA 服务的状态——不再把「服务没装」说成「连接超时」。
/// 内部调用会阻塞几十到几百毫秒，只在后台线程调用。
/// </summary>
public static class ServiceStateProbe
{
    private static string PipeListPath => @"\\.\pipe\";

    public static bool PipeExists()
    {
        try
        {
            return Directory.EnumerateFiles(PipeListPath).Any(p => string.Equals(Path.GetFileName(p), ControlClient.PipeName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 列不出管道目录：按「存在」处理，交给后面的超时 / 未知分支
            return true;
        }
    }

    /// <summary>HotHA 服务在服务控制管理器里的状态；未安装返回 null。</summary>
    public static ServiceControllerStatus? QueryServiceStatus()
    {
        try
        {
            using var sc = new ServiceController(ControlService.ServiceName);
            return sc.Status;
        }
        catch (InvalidOperationException)
        {
            // 1060 = 指定的服务未安装
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static ServiceFailure Classify(Exception ex, int timeoutMs)
    {
        var hr = ex.HResult & 0xFFFF;
        if (ex is UnauthorizedAccessException || hr == 5)
            return ServiceFailure.Denied(ex.Message);
        if (hr == 2 && !PipeExists())
            return FromServiceState(ex.Message);

        var pipeExists = PipeExists();
        if (!pipeExists)
            return FromServiceState(ex.Message);
        if (ex is System.TimeoutException)
            return ServiceFailure.TimedOut(timeoutMs, ex.Message);
        if (ex is IOException || ex is EndOfStreamException)
            return ServiceFailure.TimedOut(timeoutMs, ex.Message);
        return ServiceFailure.Unknown(ex.Message);
    }

    private static ServiceFailure FromServiceState(string detail)
    {
        switch (QueryServiceStatus())
        {
            case null:
                return ServiceFailure.NotInstalled(detail);
            case ServiceControllerStatus.StartPending:
            case ServiceControllerStatus.ContinuePending:
                return ServiceFailure.Starting(detail);
            case ServiceControllerStatus.PausePending:
            case ServiceControllerStatus.Paused:
            case ServiceControllerStatus.StopPending:
            case ServiceControllerStatus.Stopped:
                return ServiceFailure.Stopped(detail);
            default:
                // 服务在运行但控制通道没有就绪：多发生在刚启动的一两秒内
                return ServiceFailure.Starting(detail);
        }
    }
}
