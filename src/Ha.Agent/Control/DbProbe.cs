using System.Net.Sockets;
using System.ServiceProcess;

namespace Ha.Agent.Control;

/// <summary>
/// 本机数据库实例自动扫描（向导「自动扫描」用；结果驱动实例下拉与参数预填）。
/// 三通道合并（宁多勿漏，M3 计划 DbProbe 落点）：
///   1) Windows 服务名模式：MySQL*、MSSQL$*（含命名实例）、postgresql-x64-*
///   2) 注册表：PG 的 data 目录/端口/版本（EDB 安装器写 HKLM\SOFTWARE\PostgreSQL\Installations）
///   3) 端口探测：3306/5432/1433 及相邻常用口
/// 输出：{kind,name,port,version,source} 列表（source=service|registry|port）。
/// </summary>
public static class DbProbe
{
    public static List<Dictionary<string, string>> Scan(string kind)
    {
        var results = new List<Dictionary<string, string>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, int port, string version, string source)
        {
            var key = $"{name}:{port}";
            if (!seen.Add(key)) return;
            results.Add(new Dictionary<string, string>
            {
                ["kind"] = kind, ["name"] = name, ["port"] = port.ToString(),
                ["version"] = version, ["source"] = source
            });
        }

        switch (kind.ToLowerInvariant())
        {
            case "mysql":
                foreach (var sp in ScanServices("mysql", new[] { 3306, 3307, 33060 }))
                    Add(sp.Svc, sp.Port, GuessVersionFromService(sp.Svc), "service");
                ProbePort("127.0.0.1", new[] { 3306, 3307 }, "mysql-default", v => Add("localhost", v, "", "port"));
                break;

            case "postgresql":
            case "postgres":
                foreach (var sp in ScanServices("postgresql", new[] { 5432, 5433 }))
                    Add(sp.Svc, sp.Port, GuessVersionFromService(sp.Svc), "service");
                foreach (var inst in ScanPgRegistry())
                    Add(inst.Item1, inst.Item2, inst.Item3, "registry");
                ProbePort("127.0.0.1", new[] { 5432, 5433 }, "pg-default", v => Add("localhost", v, "", "port"));
                break;

            case "sqlserver":
                foreach (var sp in ScanServices("mssql$", new[] { 1433 }))
                {
                    var instance = sp.Svc.Contains('$') ? sp.Svc[(sp.Svc.IndexOf('$') + 1)..] : "MSSQLSERVER";
                    Add(instance, sp.Port, "", "service");
                }
                ProbePort("127.0.0.1", new[] { 1433 }, "sqlserver-default", v => Add("默认实例", v, "", "port"));
                break;

            default:
                // kind=all：三库全扫（向导首页一键扫描）
                foreach (var k in new[] { "mysql", "postgresql", "sqlserver" })
                    results.AddRange(Scan(k));
                break;
        }
        return results;
    }

    private static IEnumerable<(string Svc, int Port)> ScanServices(string pattern, int[] defaultPorts)
    {
        // SQL Server 命名实例服务名含 $，ServiceController 接受
        var svcs = ServiceController.GetServices();
        foreach (var s in svcs)
        {
            if (s.ServiceName.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
            {
                yield return (s.ServiceName, defaultPorts[0]);
            }
        }
    }

    /// <summary>PG 注册表（含 data 目录与版本，价值最高）。</summary>
    private static List<(string, int, string)> ScanPgRegistry()
    {
        var list = new List<(string, int, string)>();
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var k = baseKey.OpenSubKey(@"SOFTWARE\PostgreSQL\Installations");
            if (k is null) return list;
            foreach (var sub in k.GetSubKeyNames())
            {
                using var inst = k.OpenSubKey(sub);
                if (inst is null) continue;
                var ver = inst.GetValue("Version") as string ?? "";
                var port = inst.GetValue("Port") as int? ?? 5432;
                var brand = inst.GetValue("Branding") as string ?? $"PostgreSQL {sub}";
                list.Add((brand, port, ver));
            }
        }
        catch { /* 无权限或无键 */ }
        return list;
    }

    private static void ProbePort(string host, int[] ports, string name, Action<int> found)
    {
        foreach (var p in ports)
        {
            try
            {
                using var tcp = new TcpClient();
                var ok = tcp.BeginConnect(host, p, null, null);
                if (ok.AsyncWaitHandle.WaitOne(800) && tcp.Connected)
                {
                    tcp.EndConnect(ok);
                    found(p);
                }
            }
            catch { /* 端口不开 */ }
        }
    }

    /// <summary>从服务名猜大版本（postgresql-x64-16 → 16；MySQL80 → 8.0）。猜不出给空。</summary>
    private static string GuessVersionFromService(string svc)
    {
        var digits = new string(svc.Where(char.IsDigit).ToArray());
        return digits.Length >= 2 ? $"{digits[0]}.{digits[1]}" : digits.Length == 1 ? $"{digits[0]}" : "";
    }
}
