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

    /// <summary>确保入站放行规则存在（幂等；失败返回中文错误）。</summary>
    public static string? EnsureInbound(string ruleName, string protocol, int port)
    {
        if (RuleExists(ruleName)) return null;
        var (exit, output) = RunNetsh(
            $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol={protocol} localport={port}");
        return exit == 0 ? null : $"添加防火墙规则失败（需管理员）: {output}";
    }

    /// <summary>删除规则（幂等）。</summary>
    public static void Remove(string ruleName)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
    }

    /// <summary>一键放行 HotHA 全部端口（引擎启动自愈 + 安装期共用）。</summary>
    public static List<string> EnsureAll(int heartbeatPort, int transferPort)
    {
        var errs = new List<string>();
        var e1 = EnsureInbound(RuleHeartbeat, "UDP", heartbeatPort);
        if (e1 is not null) errs.Add(e1);
        var e2 = EnsureInbound(RuleTransfer, "TCP", transferPort);
        if (e2 is not null) errs.Add(e2);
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
