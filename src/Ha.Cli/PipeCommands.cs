using System.Text.Json;
using Ha.Core.Contracts;
using Ha.Core.Models;

namespace Ha.Cli;

/// <summary>
/// 经控制管道下发的命令与只读自检：status / logs / engine / failover / takeover / elect-source /
/// pause / resume / probe / rawop / doctor。
/// 退出码口径：服务返回 Ok=false、连不上服务、应答缺字段都算失败（没有完成用户意图就返回非 0）；
/// 交互确认未通过返回 Cancelled，且不向服务发出任何请求。
/// </summary>
internal static class PipeCommands
{
    private const int StatusTimeoutMs = 5000;

    private const int EngineTimeoutMs = 30000;

    private const int ProbeTimeoutMs = 5000;

    private static readonly JsonSerializerOptions RawReadOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonSerializerOptions RawWriteOpts = new() { WriteIndented = false };

    private const string RawOpHint =
        "提示: 多键 JSON、或引号被 shell 剥离的 JSON 无法可靠还原，请把完整 JSON 存入文件后执行 hotha rawop @文件，或经管道从 stdin 传入。";

    public static async Task<int> Status(CliDeps deps)
    {
        var con = deps.Console;
        ControlResponse resp;
        try
        {
            resp = await deps.Control.CallAsync(new ControlRequest { Op = "status" }, StatusTimeoutMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            con.WriteLine($"无法连接 HotHA 服务: {ex.Message}");
            con.WriteLine("（服务未安装或未运行时执行 hotha install && hotha start）");
            return ExitCodes.Failure;
        }
        if (!resp.Ok)
        {
            // Token 不一致等情况下服务在 Error 里给出了真实原因，原样带出，不拿「未返回状态」盖住它
            con.WriteLine($"服务返回失败: {TextOr(resp.Error, "服务未说明原因")}");
            return ExitCodes.Failure;
        }
        if (resp.Status is null)
        {
            con.WriteLine($"服务未返回状态{Suffix(TextOr(resp.Error, ""))}");
            return ExitCodes.Failure;
        }

        var s = resp.Status;
        con.WriteLine($"引擎: {(s.EngineRunning ? $"运行中（{s.EngineState}）" : "已停止")}");
        con.WriteLine($"本机角色: {RoleName(s.MyRole)}");
        con.WriteLine($"虚拟 IP: {s.Vip} → {(s.VipHeld ? "★ 本机持有" : "不在本机")}");
        con.WriteLine($"对端: {(s.PeerAlive ? $"在线（最后心跳 {s.PeerLastSeenLocal:HH:mm:ss}）" : "离线")}");
        if (s.WitnessReachable is bool w) con.WriteLine($"见证: {(w ? "可达" : "不可达")}");
        if (s.LastFailoverInfo is not null) con.WriteLine($"最近切换: {s.LastFailoverInfo}");
        foreach (var j in s.Jobs)
            con.WriteLine($"  任务[{j.JobId}] {j.State} {j.Lag} {(string.IsNullOrEmpty(j.LastError) ? "" : "错误:" + j.LastError)}");
        return ExitCodes.Success;
    }

    public static async Task<int> Logs(CliDeps deps, int count)
    {
        var con = deps.Console;
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = "logs", Tail = count }).ConfigureAwait(false);
        if (!resp.Ok)
        {
            con.WriteLine($"失败: {TextOr(resp.Error, "服务未说明原因")}");
            return ExitCodes.Failure;
        }
        if (resp.Events is null)
        {
            con.WriteLine("无日志");
            return ExitCodes.Success;
        }
        foreach (var e in resp.Events)
            con.WriteLine($"{e.Time:HH:mm:ss} [{e.Level,-5}] {e.Message}");
        return ExitCodes.Success;
    }

    public static async Task<int> Engine(CliDeps deps, string op)
    {
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = $"engine.{op}" }, EngineTimeoutMs).ConfigureAwait(false);
        return ReportResult(deps, resp, "操作成功");
    }

    /// <summary>手动倒换。交互确认（y）；--yes/-y 供脚本/无人值守跳过（e2e 矩阵实测教训：
    /// 非交互管道下 ReadLine 立即 EOF，倒换从未发出且无报错，外部只看到超时——所以未确认必须返回非 0）。
    /// --force：跳过回切偏差校验（被动侧存在多余/更新文件时仍强切，操作者自担数据面风险）。</summary>
    public static async Task<int> Failover(CliDeps deps, bool assumeYes, bool force)
    {
        if (!assumeYes && !Confirm(deps, force ? "确认强制倒换（跳过偏差校验）？(y/N) " : "确认手动倒换？(y/N) "))
            return Cancelled(deps);
        // 预算 150s，与 GUI 的 OpBudget.Failover（Ha.Gui/Services/ControlService.cs）保持一致：覆盖对端升主命令 60s + epoch 观测 + 本机降级最坏和
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = "failover", Force = force }, 150000).ConfigureAwait(false);
        return ReportResult(deps, resp, "倒换指令已执行");
    }

    /// <summary>强制本机升主。两段确认（后果分级）；
    /// 引擎侧仍会拒绝对端心跳在线的请求（双重防护）。服务端预算 60s（对端存活检查+升主）。</summary>
    public static async Task<int> Takeover(CliDeps deps, bool assumeYes)
    {
        if (!assumeYes)
        {
            if (!Confirm(deps, "确认强制接管？（跳过仲裁与副本校验；对端若实际在线会双主）(y/N) ")) return Cancelled(deps);
            if (!Confirm(deps, "最后确认：对端已确认停机、接受数据面风险？(y/N) ")) return Cancelled(deps);
        }
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = "takeover" }, 60000).ConfigureAwait(false);
        return ReportResult(deps, resp, "强制接管已执行（VIP 与服务切到本机，观察 hotha status）");
    }

    /// <summary>人工选择数据源：
    /// 裁决本机数据为权威端——本机升主 + 全部任务全量重推覆盖对端。对端须离线（防双主竞写）。
    /// 最危险操作：对端独有/更新的数据将被覆盖丢失，两段确认。</summary>
    public static async Task<int> ElectSource(CliDeps deps, bool assumeYes)
    {
        if (!assumeYes)
        {
            var con = deps.Console;
            con.WriteLine("即将选择【本机】为数据权威端：");
            con.WriteLine("  · 本机成为主节点，全部同步任务全量重推");
            con.WriteLine("  · 对端（备机）数据将被本机数据【覆盖】，对端独有/更新的写入将丢失");
            con.WriteLine("  · 前提：对端已停机/离线（在线时本命令会被拒绝）");
            if (!Confirm(deps, "确认继续？(y/N) ")) return Cancelled(deps);
            if (!Confirm(deps, "最后确认：已核对过分叉现场、以本机为准？此操作不可撤销。(y/N) ")) return Cancelled(deps);
        }
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = "elect.source" }, 60000).ConfigureAwait(false);
        return ReportResult(deps, resp, "已选择本机为权威端：全量覆盖在后台进行（hotha status / hotha logs 观察进度）");
    }

    /// <summary>暂停/恢复同步任务（审计缺陷 C19/C22 的 CLI 入口）。全局粒度——服务端 pause/resume
    /// 不按任务区分：文件任务停消费不停监视（变更仍在记录），DB 任务置 Paused 不动原生复制通道。
    /// 可逆操作，无需像 failover 那样交互确认。</summary>
    public static async Task<int> PauseResume(CliDeps deps, bool pause)
    {
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = pause ? "pause" : "resume" }, EngineTimeoutMs).ConfigureAwait(false);
        return ReportResult(deps, resp,
            pause ? "同步任务已暂停（文件变更仍在记录，恢复后统一补同步）" : "同步任务已恢复");
    }

    public static async Task<int> Probe(CliDeps deps, string target)
    {
        var con = deps.Console;
        var resp = await deps.Control.CallAsync(new ControlRequest { Op = $"probe.{target}" }, ProbeTimeoutMs).ConfigureAwait(false);
        if (!resp.Ok || resp.ProbeResult is null)
        {
            con.WriteLine(TextOr(resp.Error, "探测失败"));
            return ExitCodes.Failure;
        }
        foreach (var row in resp.ProbeResult)
            con.WriteLine($"{RowVal(row, "adapter")}: {RowVal(row, "ip")}/{RowVal(row, "prefix")}");
        return ExitCodes.Success;
    }

    /// <summary>rawop：把 JSON 直传控制管道并回显应答（联调/脚本通道，等价 GUI 的任意 Op 调用）。
    /// JSON 来源优先级：@文件 &gt; argv 拼接 &gt; stdin（PS 引号/BOM 地狱的三重出路）。
    /// argv 里未加引号的 JSON 只在单键时做粗修复；多键无法可靠还原，直接提示改用文件。</summary>
    public static async Task<int> RawOp(CliDeps deps, string[] rest)
    {
        var con = deps.Console;
        string json;
        var single = rest.Length == 1 ? CommandLine.PathArg.TrimQuotes(rest[0]) : null;
        if (single is not null && single.StartsWith("@", StringComparison.Ordinal))
        {
            // cmd 里手打的 `@"路径"` 引号在 @ 之后，也要剥
            var file = CommandLine.PathArg.TrimQuotes(single.Substring(1));
            if (!File.Exists(file))
            {
                con.WriteLine($"错误: rawop 的输入文件不存在: {file}");
                con.WriteLine($"用法: {Usages.RawOp}");
                return ExitCodes.Usage;
            }
            json = File.ReadAllText(file).Trim();
        }
        else if (rest.Length > 0)
        {
            json = string.Join(" ", rest).Trim();
        }
        else
        {
            // PS 5.1 管道 stdin 可能带 UTF-8 BOM（0xEF 0xBB 0xBF），STJ 不认——剥掉
            var stdin = con.ReadToEnd().Trim('\r', '\n', ' ', '\0');
            if (!string.IsNullOrEmpty(stdin) && stdin[0] == '\uFEFF') stdin = stdin.Substring(1).TrimStart();
            json = stdin;
        }
        if (json.Length == 0)
        {
            con.WriteLine($"用法: {Usages.RawOp}");
            return ExitCodes.Usage;
        }

        if (json.IndexOf('"') < 0)
        {
            if (TopLevelColons(json) > 1)
            {
                con.WriteLine($"错误: 未加引号的 JSON 含多个键，无法可靠还原: {json}");
                con.WriteLine(RawOpHint);
                return ExitCodes.Usage;
            }
            json = RepairSingleKey(json);
        }

        ControlRequest req;
        try
        {
            req = JsonSerializer.Deserialize<ControlRequest>(json, RawReadOpts) ?? new ControlRequest { Op = "status" };
        }
        catch (JsonException ex)
        {
            con.WriteLine($"错误: JSON 无法解析: {ex.Message}");
            con.WriteLine(RawOpHint);
            return ExitCodes.Usage;
        }

        ControlResponse resp;
        try
        {
            resp = await deps.Control.CallAsync(req).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            con.WriteLine($"调用失败: {ex.Message}");
            return ExitCodes.Failure;
        }
        con.WriteLine(JsonSerializer.Serialize(resp, RawWriteOpts));
        return resp.Ok ? ExitCodes.Success : ExitCodes.Failure;
    }

    /// <summary>集群健康一键自检：本机环境（权限/服务/配置/防火墙）→ 引擎实时状态（角色/VIP/对端/见证/
    /// 任务错误）→ 端口占用（probe.ports，HotHA 自身占用不算冲突）→ 对端传输口 TCP 连通。
    /// FAIL 退出码=1（脚本可判定），WARN 不影响退出码（提示性事项）。</summary>
    public static async Task<int> Doctor(CliDeps deps)
    {
        var con = deps.Console;
        var fails = 0;
        var warns = 0;
        void Mark(bool ok, string name, string detail, bool warnOnly = false)
        {
            if (ok) con.WriteLine($"  [OK]   {name}: {detail}");
            else if (warnOnly) { warns++; con.WriteLine($"  [WARN] {name}: {detail}"); }
            else { fails++; con.WriteLine($"  [FAIL] {name}: {detail}"); }
        }

        con.WriteLine("== 本机环境 ==");
        var admin = deps.Local.IsAdmin();
        Mark(admin, "管理员权限", admin ? "已提权" : "非提权（VIP/服务/防火墙操作需提权）", warnOnly: true);
        using (var sc = deps.Services.Open(deps.ServiceName))
        {
            var state = sc.GetState();
            if (state == SvcState.NotInstalled) Mark(false, "HotHA 服务", "未安装（hotha install）");
            else Mark(state == SvcState.Running, "HotHA 服务", $"{state}");
        }

        var cfg = deps.Cluster.LoadLocal();
        Mark(cfg is not null, "集群配置",
            cfg is null ? "未配置（%ProgramData%\\HotHA\\cluster.json）"
                        : $"{cfg.Name}（本机 {cfg.Self.Name}，{(string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress) ? "对端待配对" : $"对端 {cfg.Peer.PeerAddress}")}）");
        if (cfg is not null)
        {
            Mark(System.Net.IPAddress.TryParse(cfg.Vip.Ip, out _), "VIP 格式", cfg.Vip.Ip);
            Mark(cfg.Heartbeat.Port is >= 1024 and <= 65535 && cfg.TransferPort is >= 1024 and <= 65535,
                "端口范围", $"心跳 {cfg.Heartbeat.Port} / 传输 {cfg.TransferPort}");
            Mark(deps.Firewall.RuleExists(Ha.Core.Support.FirewallHelper.RuleHeartbeat)
                 && deps.Firewall.RuleExists(Ha.Core.Support.FirewallHelper.RuleTransfer)
                 && deps.Firewall.RuleExists(Ha.Core.Support.FirewallHelper.RuleProbeIcmp4),
                "防火墙规则", "HotHA-Heartbeat / HotHA-Transfer / HotHA-Probe-ICMPv4（缺失时服务启动会自愈补建）", warnOnly: true);
        }

        // 引擎/端口两段都走控制管道。不用服务状态做闸门：控制台形态 Agent（调试/单机双进程 e2e）
        // 服务列表显示 Stopped 但管道在听——以管道连通事实为准；短超时让服务真停的场景 2s 内出结果
        con.WriteLine("== 引擎状态 ==");
        try
        {
            var resp = await deps.Control.CallAsync(new ControlRequest { Op = "status" }, 2000).ConfigureAwait(false);
            if (resp.Status is null)
            {
                Mark(false, "控制管道", TextOr(resp.Error, "服务响应异常（引擎未启动？hotha engine start）"));
            }
            else
            {
                var s = resp.Status;
                Mark(s.EngineRunning, "引擎", s.EngineRunning ? $"运行中（{s.EngineState}）" : "已停止");
                Mark(true, "本机角色", RoleName(s.MyRole));
                if (s.MyRole == NodeRole.Primary)
                    Mark(s.VipHeld, "VIP 持有", s.VipHeld ? $"{s.Vip} ★ 本机持有" : "主节点未持有 VIP（丢失自愈应已介入，请复查网卡）");
                Mark(s.PeerAlive, "对端心跳", s.PeerAlive ? "在线" : "离线（判死窗口内或链路故障）", warnOnly: true);
                if (s.WitnessReachable is bool w)
                    Mark(w, "见证可达", w ? "有仲裁" : "不可达（无仲裁时拒绝接管，防脑裂）", warnOnly: true);
                var errJobs = s.Jobs.Where(j => j.State == "Error").ToList();
                Mark(errJobs.Count == 0, "同步任务",
                    errJobs.Count == 0 ? $"{s.Jobs.Count} 个任务无错误"
                                       : $"{errJobs.Count} 个错误: {string.Join(", ", errJobs.Select(j => j.JobId))}", warnOnly: true);
            }

            con.WriteLine("== 端口占用 ==");
            var probe = await deps.Control.CallAsync(new ControlRequest { Op = "probe.ports" }, ProbeTimeoutMs).ConfigureAwait(false);
            if (probe.ProbeResult is null)
                Mark(false, "端口探测", TextOr(probe.Error, "探测失败"), warnOnly: true);
            else
                foreach (var row in probe.ProbeResult)
                {
                    var desc = $"{RowVal(row, "proto")} {RowVal(row, "port")}";
                    if (RowVal(row, "status") == "free") Mark(true, "端口", $"{desc} 空闲（本机服务未监听时正常）");
                    else
                    {
                        var owner = RowVal(row, "owner");
                        // HotHA 自身占用=正常监听；http.sys（PID 4）多半是本服务 HttpListener 的内核代理
                        // （归属不可见，WARN 提示确认）；其余进程占用=冲突（换端口或停占用人）
                        if (owner.IndexOf("HotHA", StringComparison.OrdinalIgnoreCase) >= 0
                            || owner.IndexOf("Ha.Agent", StringComparison.OrdinalIgnoreCase) >= 0)
                            Mark(true, "端口", $"{desc} 本服务监听中");
                        else if (owner.IndexOf("http.sys", StringComparison.OrdinalIgnoreCase) >= 0)
                            Mark(false, "端口", $"{desc} 由 {owner}", warnOnly: true);
                        else
                            Mark(false, "端口冲突", $"{desc} 被 {owner} 占用");
                    }
                }
        }
        catch (Exception ex)
        {
            Mark(false, "控制管道", $"无法连接服务: {ex.Message}（服务未运行时 hotha start）");
        }

        if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Peer.PeerAddress))
        {
            con.WriteLine("== 对端连通 ==");
            var peerPort = cfg.PeerTransferPort ?? cfg.TransferPort;
            Mark(await deps.Local.TcpProbeAsync(cfg.Peer.PeerAddress, peerPort, 2000).ConfigureAwait(false), "对端传输口",
                $"TCP {cfg.Peer.PeerAddress}:{peerPort}（不通=对端 Agent 未运行或链路故障）", warnOnly: true);
        }

        con.WriteLine(fails == 0 && warns == 0 ? "结论: 全部通过"
            : $"结论: {(fails == 0 ? "无阻断项" : $"{fails} 项 FAIL（需处理）")}{(warns > 0 ? $"，{warns} 项 WARN（提示）" : "")}");
        return fails == 0 ? ExitCodes.Success : ExitCodes.Failure;
    }

    private static bool Confirm(CliDeps deps, string prompt)
    {
        deps.Console.Write(prompt);
        return string.Equals(deps.Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase);
    }

    private static int Cancelled(CliDeps deps)
    {
        deps.Console.WriteLine("已取消（未执行；无人值守请加 --yes）");
        return ExitCodes.Cancelled;
    }

    /// <summary>打印结果：成功输出 okLine；服务返回 Ok=false 时输出真实原因并返回失败。</summary>
    private static int ReportResult(CliDeps deps, ControlResponse resp, string okLine)
    {
        var con = deps.Console;
        if (resp.Ok)
        {
            con.WriteLine(okLine);
            return ExitCodes.Success;
        }
        con.WriteLine($"失败: {TextOr(resp.Error, "服务未说明原因")}");
        return ExitCodes.Failure;
    }

    private static string RoleName(NodeRole r) => r switch
    {
        NodeRole.Primary => "主节点",
        NodeRole.Standby => "备节点",
        _ => "未决"
    };

    /// <summary>应答里的说明文本；服务没给时用兜底文案。</summary>
    private static string TextOr(string? text, string fallback) => text is { Length: > 0 } ? text : fallback;

    private static string Suffix(string text) => text.Length == 0 ? "" : $": {text}";

    /// <summary>字典行取值（net4x 无 GetValueOrDefault，缺键视同空串）。</summary>
    private static string RowVal(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var v) && v is not null ? v : "";

    /// <summary>顶层键值分隔符的个数：未加引号的 `{op: status, tail: 5}` 里两个冒号都在第一层大括号内。</summary>
    private static int TopLevelColons(string text)
    {
        var depth = 0;
        var count = 0;
        foreach (var c in text)
        {
            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') depth--;
            else if (c == ':' && depth == 1) count++;
        }
        return count;
    }

    /// <summary>还原被 shell 剥掉的键引号：单键 `{op: status}` → `{"op":"status"}`。只对没有双引号的文本使用，
    /// 调用方已保证只有一个顶层冒号。</summary>
    private static string RepairSingleKey(string joined)
    {
        var fixed1 = new System.Text.StringBuilder(joined);
        fixed1.Replace("{ ", "{").Replace("{", "{\"").Replace(" :", "\":\"").Replace(": ", "\":\"")
            .Replace(" }", "\"}").Replace("}", "\"}");
        return fixed1.ToString().Replace("\"\"}", "\"}");
    }
}
