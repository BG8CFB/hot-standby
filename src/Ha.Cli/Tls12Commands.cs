using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ha.Cli;

/// <summary>
/// TLS 1.2 开关的查看 / 开启 / 撤销（老系统轨专用；Win8 / Server 2012 起 SChannel 默认启用 TLS 1.2，无需本命令）。
/// 为什么需要：Server 2008 R2 SP1 / Win7（产品支持地板）的 SChannel 装了 TLS 1.2 但默认不启用。本产品（目标 .NET
/// Framework 4.8）把协议选择交给系统，系统不开 TLS 1.2，数据库加密连接与启用 SSL 的 SMTP 告警邮件的握手
/// 就停在 TLS 1.0，连现代端点直接失败；节点间通道是明文 HTTP，不受影响。
/// 改动范围是全机注册表，不限于 HotHA：SChannel 协议键影响本机所有程序；.NET 强加密键影响本机所有
/// .NET Framework 程序。因此命令先说明影响范围再动手，写入前把原值记入配置根目录的撤销记录，
/// disable 据此恢复；重复 enable 幂等（已是目标值的开关不再写、撤销记录不被覆盖）；非管理员不写任何值。
/// 失败条件：写入无权限或中途出错时返回失败，并说明已写入几项。
/// </summary>
internal static class Tls12Commands
{
    private sealed record Item(Tls12Setting Setting, int Target);

    /// <summary>开启状态的目标值。SCHANNEL：Enabled=1 且 DisabledByDefault=0；.NET：两个开关都为 1。</summary>
    private static readonly Item[] Plan =
    {
        new(Tls12Setting.SchannelClientEnabled, 1),
        new(Tls12Setting.SchannelClientDisabledByDefault, 0),
        new(Tls12Setting.SchannelServerEnabled, 1),
        new(Tls12Setting.SchannelServerDisabledByDefault, 0),
        new(Tls12Setting.NetFx64StrongCrypto, 1),
        new(Tls12Setting.NetFx64SystemDefault, 1),
        new(Tls12Setting.NetFx32StrongCrypto, 1),
        new(Tls12Setting.NetFx32SystemDefault, 1),
    };

    private const string BackupFileName = "tls12-backup.json";

    private static readonly JsonSerializerOptions BackupOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>enable 改动某个开关之前它的原值；Existed=false 表示原本未配置（disable 时删除该值）。</summary>
    private sealed record BackupEntry(Tls12Setting Setting, bool Existed, string? Value);

    public static int Run(CliDeps deps, Tls12Mode mode)
    {
        var con = deps.Console;
        if (mode != Tls12Mode.Status && !deps.Local.IsAdmin())
        {
            // 非管理员写 HKLM 必然被拒；先于任何写入返回，不给假成功，也不留改了一半的注册表
            con.WriteLine("[失败] 修改注册表需要管理员权限：未做任何修改（请以管理员身份重新执行）");
            return ExitCodes.Failure;
        }
        return mode switch
        {
            Tls12Mode.Status => Report(deps),
            Tls12Mode.Enable => Enable(deps),
            _ => Disable(deps),
        };
    }

    private static int Report(CliDeps deps)
    {
        var con = deps.Console;
        var store = deps.Tls;
        string Show(int index) => store.Get(Plan[index].Setting) ?? "未配置";

        con.WriteLine("TLS 1.2 现状（SChannel，未配置 = 按 OS 默认：Win7/Server 2008 R2 及更早默认关闭，Win8/Server 2012 起默认开启）：");
        con.WriteLine($"  Client Enabled={Show(0)}  DisabledByDefault={Show(1)}");
        con.WriteLine($"  Server Enabled={Show(2)}  DisabledByDefault={Show(3)}");
        con.WriteLine($"  .NET4x(64位) SchUseStrongCrypto={Show(4)}  SystemDefaultTlsVersions={Show(5)}");
        con.WriteLine($"  .NET4x(32位) SchUseStrongCrypto={Show(6)}  SystemDefaultTlsVersions={Show(7)}");
        var on = Plan.Count(item => IsAtTarget(store, item));
        con.WriteLine(on == Plan.Length
            ? "结论: TLS 1.2 的全部开关已处于开启状态"
            : $"结论: {Plan.Length - on} 项开关尚未开启（{on}/{Plan.Length} 已开启）");
        if (File.Exists(BackupPath(deps)))
            con.WriteLine("（本机执行过 hotha tls12 enable 并留有改动前记录，hotha tls12 disable 可恢复）");
        con.WriteLine("（只读查看；hotha tls12 enable 执行开启，hotha tls12 disable 撤销）");
        return ExitCodes.Success;
    }

    private static int Enable(CliDeps deps)
    {
        var con = deps.Console;
        var store = deps.Tls;
        var pending = Plan.Where(item => !IsAtTarget(store, item)).ToList();
        con.WriteLine("即将修改本机注册表（HKLM）。影响范围是整台机器，不限于 HotHA：");
        con.WriteLine("  · SChannel：开启 TLS 1.2 客户端与服务端协议 —— 本机所有程序的 TLS 连接");
        con.WriteLine("  · .NET Framework 4.x：开启强加密与系统默认 TLS 版本（32/64 位） —— 本机所有 .NET Framework 程序");
        if (pending.Count == 0)
        {
            con.WriteLine("[OK] 全部开关已处于开启状态，无需修改");
            return ExitCodes.Success;
        }
        con.WriteLine($"需修改 {pending.Count} 项；可用 hotha tls12 disable 撤销。");

        var applied = 0;
        try
        {
            SaveBackup(deps, pending);
            foreach (var item in pending)
            {
                store.Set(item.Setting, item.Target);
                applied++;
            }
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            con.WriteLine($"[失败] 写入注册表失败（已完成 {applied}/{pending.Count} 项）: {ex.Message}");
            con.WriteLine(applied > 0 ? "  已写入的部分可用 hotha tls12 disable 撤销" : "  未做任何修改");
            return ExitCodes.Failure;
        }
        con.WriteLine($"[OK] 已开启 TLS 1.2（修改 {applied} 项注册表值）：对新连接立即生效；长期驻留进程（数据库/服务）建议重启后生效");
        return ExitCodes.Success;
    }

    private static int Disable(CliDeps deps)
    {
        var con = deps.Console;
        var store = deps.Tls;
        var backupPath = BackupPath(deps);
        var hadBackup = File.Exists(backupPath);
        var backup = hadBackup ? LoadBackup(backupPath, con) : null;

        var restored = 0;
        var kept = 0;
        try
        {
            foreach (var item in Plan)
            {
                var recorded = backup?.FirstOrDefault(e => e.Setting == item.Setting);
                var current = store.Get(item.Setting);
                if (current != TargetText(item))
                {
                    // 当前值不是本命令写入的开启值：从未开启，或事后被别的程序、人工改过——保持不动
                    //（已手工恢复成原值的也不必再提）
                    var alreadyOriginal = recorded is not null
                        && (recorded.Existed ? recorded.Value == current : current is null);
                    if (recorded is not null && !alreadyOriginal) kept++;
                    continue;
                }
                if (recorded is { Existed: true } && int.TryParse(recorded.Value, out var original))
                    store.Set(item.Setting, original);
                else
                    store.Remove(item.Setting);
                restored++;
            }
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            con.WriteLine($"[失败] 写入注册表失败（已恢复 {restored} 项）: {ex.Message}");
            return ExitCodes.Failure;
        }

        if (hadBackup)
        {
            try { File.Delete(backupPath); } catch { /* 记录删不掉只影响下次 disable 的提示，注册表已恢复 */ }
        }
        if (restored == 0 && kept == 0)
        {
            con.WriteLine("[OK] 无需撤销：注册表中没有 hotha tls12 enable 写入且仍生效的开关");
            return ExitCodes.Success;
        }
        var scope = backup is not null ? "为 enable 前的原值" : "为系统默认（未找到改动前记录）";
        var keptNote = kept > 0 ? $"；{kept} 项因已被其他程序或人工改动而保持不动" : "";
        con.WriteLine($"[OK] 已撤销 TLS 1.2 开启（恢复 {restored} 项{scope}{keptNote}）");
        return ExitCodes.Success;
    }

    /// <summary>把待改动开关的原值记入撤销记录。已有记录时不覆盖：重复 enable 只保留最早、也就是真正改动前的状态。
    /// 记录写不下去不阻断开启——disable 对找不到记录的开关按「删除仍处于开启值的项」回退。</summary>
    private static void SaveBackup(CliDeps deps, List<Item> pending)
    {
        var path = BackupPath(deps);
        if (File.Exists(path)) return;
        var entries = pending.Select(item =>
        {
            var current = deps.Tls.Get(item.Setting);
            return new BackupEntry(item.Setting, current is not null, current);
        }).ToList();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(entries, BackupOpts));
        }
        catch (Exception ex)
        {
            deps.Console.WriteLine($"（无法写入撤销记录 {path}: {ex.Message}；disable 时将按删除本命令写入的值回退）");
        }
    }

    private static List<BackupEntry>? LoadBackup(string path, IConsole con)
    {
        try
        {
            return JsonSerializer.Deserialize<List<BackupEntry>>(File.ReadAllText(path), BackupOpts);
        }
        catch (Exception ex)
        {
            con.WriteLine($"（撤销记录 {path} 无法读取（{ex.Message}），按删除本命令写入的值回退）");
            return null;
        }
    }

    private static string TargetText(Item item) => item.Target.ToString();

    private static bool IsAtTarget(ITlsSettingsStore store, Item item) => store.Get(item.Setting) == TargetText(item);

    private static bool IsAccessFailure(Exception ex) =>
        ex is UnauthorizedAccessException or System.Security.SecurityException or IOException;

    private static string BackupPath(CliDeps deps) => Path.Combine(deps.Cluster.ConfigDir, BackupFileName);
}
