using System.Diagnostics;

namespace Ha.Core.Support;

/// <summary>
/// 防火墙规则管理（netsh advfirewall，行业通用做法——无需 FireWall COM 组件）。
/// 规则名约定：HotHA-Heartbeat(UDP 5390)、HotHA-Transfer(TCP 5391)。
/// 幂等：show 存在才 add；删除容错（不存在视为成功）。
/// 权限：add/delete 需管理员；show 任何权限可用（预检场景）。
/// </summary>
public static class FirewallHelper
{
    public const string RuleHeartbeat = "HotHA-Heartbeat";
    public const string RuleTransfer = "HotHA-Transfer";

    /// <summary>规则是否存在（任何权限可查）。</summary>
    public static bool RuleExists(string ruleName)
    {
        var (exit, output) = RunNetsh($"advfirewall firewall show rule name=all | findstr /C:\"{ruleName}\"");
        return exit == 0 && output.Contains(ruleName);
    }

    /// <summary>确保入站放行规则存在且端口一致（幂等；失败返回中文错误）。
    /// P1 修复：此前只按规则名判存在——端口改配后旧规则被放行（假放行），新端口实际未开。
    /// 现校验 show 输出含当前端口号，不符则删除重建（show name=X 的输出中唯一数字源即端口号）。</summary>
    public static string? EnsureInbound(string ruleName, string protocol, int port)
    {
        var (showExit, showOut) = RunNetsh($"advfirewall firewall show rule name=\"{ruleName}\"");
        if (showExit == 0 && showOut.Contains(ruleName) && showOut.Contains(port.ToString()))
            return null;
        RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\""); // 幂等清旧（不存在时也容忍）
        var (exit, output) = RunNetsh(
            $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol={protocol} localport={port}");
        return exit == 0 ? null : $"添加防火墙规则失败（需管理员）: {output}";
    }

    /// <summary>删除规则（幂等）。</summary>
    public static void Remove(string ruleName)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
    }

    /// <summary>一键放行 HotHA 全部端口（引擎启动自愈 + 安装期共用）。
    /// P1 修复：附加心跳链路（ExtraLinks）端口此前未放行——多链路冗余部署下备用链路
    /// 被防火墙吞掉，主链路一断冗余形同虚设。附加端口各建独立规则（HotHA-Heartbeat-Extra-&lt;port&gt;）。</summary>
    public static List<string> EnsureAll(int heartbeatPort, int transferPort, IEnumerable<int>? extraHeartbeatPorts = null)
    {
        var errs = new List<string>();
        var e1 = EnsureInbound(RuleHeartbeat, "UDP", heartbeatPort);
        if (e1 is not null) errs.Add(e1);
        var e2 = EnsureInbound(RuleTransfer, "TCP", transferPort);
        if (e2 is not null) errs.Add(e2);
        foreach (var p in (extraHeartbeatPorts ?? Enumerable.Empty<int>())
                     .Where(p => p is >= 1 and <= 65535 && p != heartbeatPort).Distinct())
        {
            var e = EnsureInbound($"{RuleHeartbeat}-Extra-{p}", "UDP", p);
            if (e is not null) errs.Add(e);
        }
        return errs;
    }

    private static (int exit, string output) RunNetsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (1, ex.Message);
        }
    }
}
