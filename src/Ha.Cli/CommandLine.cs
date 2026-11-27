using System.Net;
using System.Net.Sockets;

namespace Ha.Cli;

/// <summary>解析结果：合法命令，或用法错误（含中文说明与该命令的用法行）。</summary>
internal abstract record ParseResult;

internal sealed record ParsedCommand(CliCommand Command) : ParseResult;

/// <param name="Detail">错误说明（含出错的实际参数）。</param>
/// <param name="Usage">该命令的用法行；null=顶层未知命令，随后打印完整帮助。</param>
/// <param name="ShowHelp">是否在用法行之后打印完整帮助。</param>
internal sealed record UsageError(string Detail, string? Usage, bool ShowHelp = false) : ParseResult;

internal abstract record CliCommand;
internal sealed record HelpCommand : CliCommand;
internal sealed record StatusCommand : CliCommand;
internal sealed record LogsCommand(int Count) : CliCommand;
internal sealed record InstallCommand(string? BinPath) : CliCommand;
internal sealed record UninstallCommand : CliCommand;
internal sealed record PurgeDataCommand(bool AssumeYes) : CliCommand;
internal sealed record StartCommand : CliCommand;
internal sealed record StopCommand : CliCommand;
internal sealed record EngineCommand(string Op) : CliCommand;
internal sealed record FailoverCommand(bool AssumeYes, bool Force) : CliCommand;
internal sealed record TakeoverCommand(bool AssumeYes) : CliCommand;
internal sealed record ElectSourceCommand(bool AssumeYes) : CliCommand;
internal sealed record PauseCommand : CliCommand;
internal sealed record ResumeCommand : CliCommand;
internal sealed record PairExportCommand(string? Path) : CliCommand;
internal sealed record PairImportCommand(string File) : CliCommand;
internal sealed record ProbeCommand(string Target) : CliCommand;
internal sealed record DoctorCommand : CliCommand;

internal enum Tls12Mode { Status, Enable, Disable }

internal sealed record Tls12Command(Tls12Mode Mode) : CliCommand;
internal sealed record SelftestCommand : CliCommand;
internal sealed record DiagCommand : CliCommand;
internal sealed record RawOpCommand(string[] Rest) : CliCommand;
internal sealed record VipCommand(string Op, IPAddress Ip, int Prefix) : CliCommand;

/// <summary>各命令的用法行（用法错误与帮助共用同一份文字）。</summary>
internal static class Usages
{
    public const string Help = "hotha help";
    public const string Status = "hotha status";
    public const string Logs = "hotha logs [条数]";
    public const string Install = "hotha install [Ha.Agent.exe 路径]";
    public const string Uninstall = "hotha uninstall";
    public const string PurgeData = "hotha purge-data [--yes]";
    public const string ServiceAction = "hotha start | stop";
    public const string Engine = "hotha engine start|stop";
    public const string Failover = "hotha failover [--yes] [--force]";
    public const string Takeover = "hotha takeover [--yes]";
    public const string ElectSource = "hotha elect-source [--yes]";
    public const string Pause = "hotha pause";
    public const string Resume = "hotha resume";
    public const string Pair = "hotha pair export [输出路径] | hotha pair import <文件>";
    public const string PairImport = "hotha pair import <对端导出的配置文件>";
    public const string Probe = "hotha probe net";
    public const string Doctor = "hotha doctor";
    public const string Selftest = "hotha selftest";
    public const string Diag = "hotha diag";
    public const string Tls12 = "hotha tls12 [status | enable | disable]  — 查看/开启/撤销 TLS 1.2（SChannel + .NET 强加密；enable 改全机注册表）";
    public const string RawOp = "hotha rawop <json> / rawop @file / stdin 传入";
    public const string Vip = "hotha vip add|del 192.168.1.3/24";
}

/// <summary>
/// 命令行解析：把 argv 变成带类型的命令，或用法错误。只做语法与取值校验，不碰任何外部资源。
/// 语法约定：`--长选项`、`--长选项=值`、`-x` 是选项，其余是位置参数；命令与子命令不分大小写。
/// 布尔开关可写成 `--yes` 或 `--yes=true/false`（1/0 同义）；`--yes true` 里的 `true` 是多余的位置参数，
/// 按用法错误处理，不会被当成取值或别的子命令。
/// 失败条件：任何未知选项、非法取值、多余/缺失的位置参数都返回 UsageError，不抛异常。
/// </summary>
internal static class CommandLine
{
    /// <summary>布尔开关声明：长名必填，单字符短名可缺（'\0'）。</summary>
    private sealed class SwitchSpec
    {
        public SwitchSpec(string name, char shortName) { Name = name; ShortName = shortName; }
        public string Name { get; }
        public char ShortName { get; }
    }

    private static readonly SwitchSpec Yes = new("yes", 'y');
    private static readonly SwitchSpec Force = new("force", '\0');

    /// <summary>一次扫描的结果：位置参数与布尔开关取值。</summary>
    internal sealed class Scan
    {
        private readonly Dictionary<string, bool> _flags = new(StringComparer.Ordinal);

        public List<string> Positionals { get; } = new();

        public void SetFlag(string name, bool value) => _flags[name] = value;

        public bool Flag(string name) => _flags.TryGetValue(name, out var v) && v;
    }

    /// <summary>路径参数的统一整理（install / pair / rawop @file 共用）。</summary>
    internal static class PathArg
    {
        /// <summary>去掉拖放或重复引用留下的成对外层双引号。Windows 文件名不能含双引号，剥离不会改变合法路径。</summary>
        public static string TrimQuotes(string raw)
        {
            while (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
                raw = raw.Substring(1, raw.Length - 2);
            return raw;
        }

        /// <summary>相对路径按调用者的当前目录展开成绝对路径（服务进程的当前目录是 System32，注册服务时不能存相对路径）。</summary>
        public static string ToFullPath(string raw) => Path.GetFullPath(TrimQuotes(raw));
    }

    public static ParseResult Parse(string[] args)
    {
        var cmd = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
        var rest = args.Skip(1).ToArray();
        switch (cmd)
        {
            case "help" or "--help" or "-h" or "-?" or "/?":
                return NoArgs(rest, new HelpCommand(), Usages.Help);
            case "status":
                return NoArgs(rest, new StatusCommand(), Usages.Status);
            case "logs":
            {
                if (Take(rest, Usages.Logs, min: 0, max: 1, out var scan) is { } err1) return err1;
                if (scan.Positionals.Count == 0) return new ParsedCommand(new LogsCommand(50));
                var raw = scan.Positionals[0];
                return int.TryParse(raw, out var n) && n >= 1
                    ? new ParsedCommand(new LogsCommand(n))
                    : new UsageError($"条数非法: {raw}（须为 ≥1 的整数）", Usages.Logs);
            }
            case "install":
            {
                if (Take(rest, Usages.Install, min: 0, max: 1, out var scan) is { } err2) return err2;
                return new ParsedCommand(new InstallCommand(scan.Positionals.FirstOrDefault()));
            }
            case "uninstall":
                return NoArgs(rest, new UninstallCommand(), Usages.Uninstall);
            case "purge-data":
            {
                if (Take(rest, Usages.PurgeData, min: 0, max: 0, out var scan, Yes) is { } err3) return err3;
                return new ParsedCommand(new PurgeDataCommand(scan.Flag(Yes.Name)));
            }
            case "start":
                return NoArgs(rest, new StartCommand(), Usages.ServiceAction);
            case "stop":
                return NoArgs(rest, new StopCommand(), Usages.ServiceAction);
            case "engine":
            {
                if (Take(rest, Usages.Engine, min: 1, max: 1, out var scan) is { } err4) return err4;
                var op = scan.Positionals[0].ToLowerInvariant();
                return op is "start" or "stop"
                    ? new ParsedCommand(new EngineCommand(op))
                    : new UsageError($"engine 只接受 start / stop（收到: {scan.Positionals[0]}）", Usages.Engine);
            }
            case "failover":
            {
                if (Take(rest, Usages.Failover, min: 0, max: 0, out var scan, Yes, Force) is { } err5) return err5;
                return new ParsedCommand(new FailoverCommand(scan.Flag(Yes.Name), scan.Flag(Force.Name)));
            }
            case "takeover":
            {
                if (Take(rest, Usages.Takeover, min: 0, max: 0, out var scan, Yes) is { } err6) return err6;
                return new ParsedCommand(new TakeoverCommand(scan.Flag(Yes.Name)));
            }
            case "elect-source":
            {
                if (Take(rest, Usages.ElectSource, min: 0, max: 0, out var scan, Yes) is { } err7) return err7;
                return new ParsedCommand(new ElectSourceCommand(scan.Flag(Yes.Name)));
            }
            case "pause":
                return NoArgs(rest, new PauseCommand(), Usages.Pause);
            case "resume":
                return NoArgs(rest, new ResumeCommand(), Usages.Resume);
            case "pair":
                return ParsePair(rest);
            case "probe":
            {
                if (Take(rest, Usages.Probe, min: 1, max: 1, out var scan) is { } err8) return err8;
                var target = scan.Positionals[0].ToLowerInvariant();
                return target == "net"
                    ? new ParsedCommand(new ProbeCommand(target))
                    : new UsageError($"probe 只接受 net（收到: {scan.Positionals[0]}）", Usages.Probe);
            }
            case "doctor":
                return NoArgs(rest, new DoctorCommand(), Usages.Doctor);
            case "tls12":
                return ParseTls12(rest);
            case "selftest":
                return NoArgs(rest, new SelftestCommand(), Usages.Selftest);
            case "diag":
                return NoArgs(rest, new DiagCommand(), Usages.Diag);
            case "rawop":
                // rawop 之后的全部参数都是 JSON 正文（或 @文件），不做选项解析
                return new ParsedCommand(new RawOpCommand(rest));
            case "vip":
                return ParseVip(rest);
            default:
                return new UsageError($"未知命令: {args[0]}（{Usages.Help} 查看全部命令）", Usage: null, ShowHelp: true);
        }
    }

    private static ParseResult NoArgs(string[] rest, CliCommand command, string usage)
    {
        if (Take(rest, usage, min: 0, max: 0, out _) is { } err) return err;
        return new ParsedCommand(command);
    }

    private static ParseResult ParsePair(string[] rest)
    {
        var sub = rest.FirstOrDefault()?.ToLowerInvariant();
        switch (sub)
        {
            case null:
                return new UsageError("缺少子命令（export 或 import）", Usages.Pair);
            case "export":
            {
                if (Take(rest.Skip(1).ToArray(), Usages.Pair, min: 0, max: 1, out var scan) is { } err) return err;
                return new ParsedCommand(new PairExportCommand(scan.Positionals.FirstOrDefault()));
            }
            case "import":
            {
                if (Take(rest.Skip(1).ToArray(), Usages.PairImport, min: 1, max: 1, out var scan) is { } err) return err;
                return new ParsedCommand(new PairImportCommand(scan.Positionals[0]));
            }
            default:
                return new UsageError($"未知 pair 子命令: {rest[0]}（只接受 export / import）", Usages.Pair);
        }
    }

    private static ParseResult ParseTls12(string[] rest)
    {
        if (Take(rest, Usages.Tls12, min: 0, max: 1, out var scan) is { } err) return err;
        var sub = scan.Positionals.FirstOrDefault()?.ToLowerInvariant();
        switch (sub)
        {
            // report 是随包快速指南里写的查看子命令，与 status 同义
            case null:
            case "status":
            case "report":
                return new ParsedCommand(new Tls12Command(Tls12Mode.Status));
            case "enable":
                return new ParsedCommand(new Tls12Command(Tls12Mode.Enable));
            case "disable":
                return new ParsedCommand(new Tls12Command(Tls12Mode.Disable));
            default:
                return new UsageError($"tls12 只接受 status / enable / disable（收到: {scan.Positionals[0]}）", Usages.Tls12);
        }
    }

    private static ParseResult ParseVip(string[] rest)
    {
        if (Take(rest, Usages.Vip, min: 2, max: 2, out var scan) is { } err) return err;
        var op = scan.Positionals[0].ToLowerInvariant();
        if (op != "add" && op != "del")
            return new UsageError($"vip 只接受 add / del（收到: {scan.Positionals[0]}）", Usages.Vip);
        return TryParseVip(scan.Positionals[1], out var ip, out var prefix, out var why)
            ? new ParsedCommand(new VipCommand(op, ip, prefix))
            : new UsageError(why, Usages.Vip);
    }

    /// <summary>VIP 只做 IPv4 点分四段：IPAddress.TryParse 把 1~3 段的简写也解析成合法地址（`192.168.1` → 192.168.0.1），
    /// 手工输错地址会被静默绑到另一个 IP 上，这里按四段逐段校验。省略前缀长度时沿用 24。</summary>
    private static bool TryParseVip(string text, out IPAddress ip, out int prefix, out string error)
    {
        ip = IPAddress.Any;
        prefix = 24;
        error = "";
        var parts = text.Split('/');
        if (parts.Length > 2 || !TryParseDottedQuad(parts[0], out var bytes))
        {
            error = $"IP 格式错误: {text}（只支持 IPv4 点分十进制，如 192.168.1.3/24）";
            return false;
        }
        ip = new IPAddress(bytes);
        if (parts.Length == 1) return true;
        if (!int.TryParse(parts[1], out prefix) || prefix < 1 || prefix > 32)
        {
            error = $"前缀长度非法: {parts[1]}（须为 1~32）";
            return false;
        }
        return true;
    }

    private static bool TryParseDottedQuad(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        var parts = text.Split('.');
        if (parts.Length != 4) return false;
        bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length < 1 || p.Length > 3 || p.Any(c => c < '0' || c > '9')) return false;
            if (!int.TryParse(p, out var v) || v > 255) return false;
            bytes[i] = (byte)v;
        }
        return true;
    }

    /// <summary>扫描一条命令的余下参数：校验选项都在允许清单内、位置参数个数在 [min, max] 内。</summary>
    private static UsageError? Take(string[] rest, string usage, int min, int max, out Scan scan, params SwitchSpec[] allowed)
    {
        scan = new Scan();
        var positionals = new List<string>();
        foreach (var a in rest)
        {
            var isLong = a.StartsWith("--", StringComparison.Ordinal);
            var isShort = !isLong && a.Length >= 2 && a[0] == '-';
            if (!isLong && !isShort)
            {
                positionals.Add(a);
                continue;
            }

            var body = isLong ? a.Substring(2) : a.Substring(1);
            var eq = body.IndexOf('=');
            var name = (eq < 0 ? body : body.Substring(0, eq)).ToLowerInvariant();
            var spec = allowed.FirstOrDefault(s =>
                string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
                || (s.ShortName != '\0' && s.ShortName.ToString() == name));
            if (spec is null) return new UsageError($"未知选项: {a}", usage);
            if (eq < 0)
            {
                scan.SetFlag(spec.Name, true);
                continue;
            }
            var value = body.Substring(eq + 1);
            if (value == "true" || value == "1") scan.SetFlag(spec.Name, true);
            else if (value == "false" || value == "0") scan.SetFlag(spec.Name, false);
            else return new UsageError($"选项 {a} 取值非法（只接受 true/false 或 1/0）", usage);
        }
        if (positionals.Count < min) return new UsageError($"缺少参数（{usage}）", usage);
        if (positionals.Count > max) return new UsageError($"多余参数: {positionals[max]}", usage);
        scan.Positionals.AddRange(positionals);
        return null;
    }
}
