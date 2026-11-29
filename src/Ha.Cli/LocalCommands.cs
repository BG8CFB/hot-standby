using System.Net;
using Ha.Core.Models;
using Ha.Core.Support;

namespace Ha.Cli;

/// <summary>只在本机落地的命令：purge-data / pair export|import / selftest / diag / vip add|del。</summary>
internal static class LocalCommands
{
    /// <summary>配置根目录的标记文件：只认本产品独有的名字（cluster.json / node-state.json / config.clear 的
    /// 「已清除」标记）。通名文件（token.txt）单独存在不算——HOTHA_CONFIG_DIR 指错到别的程序的数据目录
    /// 且那里恰有一个 token.txt 时，无强标记的清空会误删无关数据（R3C-14）。</summary>
    private static readonly string[] ConfigMarkers = { "cluster.json", "node-state.json", "cluster.cleared" };

    /// <summary>
    /// 清理配置根目录下的全部配置与状态（cluster.json 及备份、node-state.json、事件日志、诊断包、导出文件）。
    /// 供卸载后彻底清除残留用；--yes 供脚本/安装器无人值守调用，否则交互确认。
    /// 只动配置根目录（HOTHA_CONFIG_DIR，缺省 %ProgramData%\HotHA），绝不动安装目录程序文件。
    /// 形态校验：目录里必须存在标记文件之一才执行。HOTHA_CONFIG_DIR 配错指向共享数据目录时，
    /// 无校验的清空会删掉无关数据，这是不可恢复的破坏。
    /// 删除前总是先列出将删除的条目——无人值守时这段输出就是审计记录。
    /// </summary>
    public static int PurgeData(CliDeps deps, bool assumeYes)
    {
        var con = deps.Console;
        var dir = deps.Cluster.ConfigDir;
        if (!Directory.Exists(dir))
        {
            con.WriteLine($"无需清理：{dir} 不存在");
            return ExitCodes.Success;
        }

        // 服务运行中清除配置：Token 等凭据是按请求解析的，文件一删服务随即换用新的随机 Token，
        // 与对端的通信立刻中断且无法自愈——必须先停服务
        using (var sc = deps.Services.Open(deps.ServiceName))
        {
            var state = sc.GetState();
            if (state != SvcState.NotInstalled && state != SvcState.Stopped)
            {
                con.WriteLine($"拒绝清理：HotHA 服务当前状态为 {state}。");
                con.WriteLine("服务运行中清除配置，会让服务立即换用新的集群凭据并与另一台服务器失去联系。");
                con.WriteLine("请先执行 hotha stop（或卸载服务），再执行 purge-data。");
                return ExitCodes.Failure;
            }
        }

        // 先物化再删：边枚举边删第一层条目虽通常可行，但个别文件系统会让枚举器失效，物化一次杜绝该竞态
        var entries = Directory.EnumerateFileSystemEntries(dir).ToList();
        var isRoot = string.Equals(
            Path.GetPathRoot(dir)?.TrimEnd('\\', '/'),
            dir.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
        var markers = ConfigMarkers.Where(f => File.Exists(Path.Combine(dir, f))).ToList();
        if (isRoot || markers.Count == 0)
        {
            con.WriteLine(isRoot
                ? $"拒绝清理：{dir} 是卷的根目录。"
                : $"拒绝清理：{dir} 不是 HotHA 配置目录（未找到 {string.Join(" / ", ConfigMarkers)} 中的任何一个）。");
            con.WriteLine("HOTHA_CONFIG_DIR 指向其他数据目录时，清空它会误删无关数据，本命令不执行。");
            con.WriteLine($"目录内现有 {entries.Count} 项：");
            foreach (var entry in entries) con.WriteLine("  " + DescribeEntry(entry));
            con.WriteLine("如确需删除，请人工处理。");
            return ExitCodes.Failure;
        }

        con.WriteLine($"将删除 {dir} 下全部配置与状态（cluster.json、节点状态、事件日志、诊断包），不可恢复。共 {entries.Count} 项：");
        foreach (var entry in entries) con.WriteLine("  " + DescribeEntry(entry));

        if (!assumeYes)
        {
            con.Write("确认？(y/N) ");
            if (!string.Equals(con.ReadLine(), "y", StringComparison.OrdinalIgnoreCase))
            {
                con.WriteLine("已取消（卸载后想彻底清除可执行: hotha purge-data --yes）");
                return ExitCodes.Cancelled;
            }
        }

        var failed = 0;
        foreach (var entry in entries)
        {
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            catch (Exception ex)
            {
                failed++;
                con.WriteLine($"未能删除 {entry}: {ex.Message}");
            }
        }

        // 目录本身保留（重装即用；删根目录在权限不足时只会多报一条错）
        try { Directory.Delete(dir, recursive: false); } catch { /* 非空或被占用：保留目录壳，无碍 */ }

        if (failed > 0)
        {
            con.WriteLine($"清理完成，但 {failed} 项删除失败（多半是日志文件被运行中的服务占用——先 hotha stop 再试）");
            return ExitCodes.Failure;
        }
        con.WriteLine($"已清理 {dir}（配置与状态数据已全部删除）");
        return ExitCodes.Success;
    }

    /// <summary>条目的一行人读描述：目录给出文件数，便于在无人值守输出里留下可核对的记录。</summary>
    private static string DescribeEntry(string entry)
    {
        if (!Directory.Exists(entry)) return Path.GetFileName(entry);
        var name = Path.GetFileName(entry.TrimEnd('\\', '/'));
        try
        {
            return $"{name}\\（目录，{Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Count()} 个文件）";
        }
        catch (Exception)
        {
            return $"{name}\\（目录，文件数无法统计）";
        }
    }

    /// <summary>
    /// 导出对端配置：把本机配置镜像成对端视角（Self/Peer 互换、角色取反）并注入本机 Token。
    /// 默认落到配置根目录下的 export\——以管理员身份运行时当前目录是 System32，把含凭据的文件留在那里
    /// 会被普通用户读到并长期残留。
    /// </summary>
    public static int PairExport(CliDeps deps, string? pathArg)
    {
        var con = deps.Console;
        var cfg = deps.Cluster.LoadLocal();
        if (cfg is null)
        {
            con.WriteLine("本机尚未配置集群（cluster.json 不存在）。请先运行向导完成本机配置，再导出对端配置。");
            return ExitCodes.Failure;
        }

        var path = CommandLine.PathArg.ToFullPath(pathArg
            ?? Path.Combine(deps.Cluster.ConfigDir, "export", $"cluster-peer-{DateTime.Now:yyyyMMdd}.json"));
        var peerCfg = PeerConfigExporter.BuildPeer(cfg);
        peerCfg.PairingToken = deps.Cluster.GetOrCreateToken().Token;
        // 导出目标可能在桌面、System32 等标准用户可读的目录：文件权限无条件收紧
        deps.Cluster.SaveSecret(peerCfg, path);
        con.WriteLine($"已导出对端配置: {path}");
        con.WriteLine($"拷贝到对端机器 {deps.Cluster.ConfigDir} 目录并重命名为 cluster.json，");
        con.WriteLine("或在对端执行 hotha pair import <该文件>，即可完成双机配对。");
        con.WriteLine("文件内含集群通信 Token 与数据库密码等敏感信息，请妥善保管，勿放入共享目录，用后请删除。");
        return ExitCodes.Success;
    }

    /// <summary>导入对端导出的配置：采纳文件携带的 Token 为本机 Token（用后即清，不长期留存于配置文件），
    /// 并落为本机 cluster.json。</summary>
    public static int PairImport(CliDeps deps, string fileArg)
    {
        var con = deps.Console;
        var file = CommandLine.PathArg.ToFullPath(fileArg);
        if (!File.Exists(file))
        {
            con.WriteLine($"错误: 文件不存在: {file}");
            con.WriteLine($"用法: {Usages.PairImport}");
            return ExitCodes.Usage;
        }
        var cfg = deps.Cluster.LoadFile(file);
        if (cfg is null)
        {
            con.WriteLine("文件不是有效的集群配置（读取/解析失败）");
            return ExitCodes.Failure;
        }

        // 主节点首配会把 Self.Name 留空等对端加入（向导路径在加入时用本机机器名补上）。
        // 离线导入没有那个回填时机：导入侧在这里补齐，否则「本机节点名不能为空」校验会拒绝合法的导出文件
        if (string.IsNullOrWhiteSpace(cfg.Self.Name)) cfg.Self.Name = Environment.MachineName;

        // 落盘前先过统一校验（与服务端 config.save 同一套规则）：非法配置写进去会让服务起不来或引擎反复异常。
        // 校验放在采纳 Token 之前——配置不被接受时不该已经把本机的通信凭据换掉
        var (normalized, errors) = ConfigValidator.NormalizeAndValidate(cfg);
        if (errors.Count > 0)
        {
            con.WriteLine("文件里的配置未通过校验，未写入（本机配置与 Token 均未改变）：");
            foreach (var e in errors) con.WriteLine("  - " + e);
            return ExitCodes.Failure;
        }
        cfg = normalized;

        // 导入侧净化（SEC-02，主控裁决）：配对文件只承载身份与传输材料——事件钩子等集群级策略字段
        // 一律剥离，只能随两节点间的配置同步通道（经 Token 鉴权）到达；剥离项在此明示，不静默丢弃
        var stripped = ConfigStore.StripClusterPolicyForPairImport(cfg);
        if (stripped.Count > 0)
        {
            con.WriteLine("注意: 配对文件携带的以下集群级设置不随导入采纳（已重置为默认）：");
            con.WriteLine("  " + string.Join("、", stripped));
            con.WriteLine("这些设置只随集群配置同步通道下发；两台服务都启动后约半分钟内自动对齐，或在主节点重新保存配置。");
        }

        if (!string.IsNullOrWhiteSpace(cfg.PairingToken))
        {
            var (adopted, reason) = deps.Cluster.AdoptPairingToken(cfg.PairingToken);
            if (adopted) con.WriteLine("已采纳文件携带的配对 Token（双机通信凭据已一致）");
            else if (!string.IsNullOrEmpty(reason)) con.WriteLine($"配对 Token 未采纳: {reason}");
        }
        else
        {
            con.WriteLine("注意: 文件未携带配对 Token（应使用向导或 hotha pair export 导出的文件）。");
            con.WriteLine("双机 Token 需手工同步 token.txt，或统一设置 HOTHA_TOKEN 环境变量。");
        }
        cfg.PairingToken = null; // 与 Agent 启动侧同款「用后即清」：Token 只保留在 token.txt，不随配置文件扩散
        deps.Cluster.Save(cfg);
        con.WriteLine($"已写入本机配置: {deps.Cluster.LocalConfigPath}");
        con.WriteLine("提示: 服务正在运行时执行 hotha stop && hotha start 使新配置生效。");
        return ExitCodes.Success;
    }

    /// <summary>本机自检（不依赖服务运行）。</summary>
    public static int Selftest(CliDeps deps)
    {
        var con = deps.Console;
        con.WriteLine($"机器名: {deps.Local.MachineName}");
        con.WriteLine($"OS: {deps.Local.OsVersion}");
        con.WriteLine($"管理员: {(deps.Local.IsAdmin() ? "是" : "否（管理 VIP/服务需要）")}");
        con.WriteLine("IPv4 地址:");
        foreach (var (adapter, ip, prefix) in deps.Local.EnumerateIPv4())
            con.WriteLine($"  {adapter}: {ip}/{prefix}");
        var cfg = deps.Cluster.LoadLocal();
        con.WriteLine(cfg is null
            ? "集群配置: 未配置（%ProgramData%\\HotHA\\cluster.json 不存在）"
            : $"集群配置: {cfg.Name}（本机 {cfg.Self.Name} / 对端 {cfg.Peer.Name}，VIP {cfg.Vip.Ip}）");
        using (var sc = deps.Services.Open(deps.ServiceName))
        {
            var state = sc.GetState();
            con.WriteLine(state == SvcState.NotInstalled ? "HotHA 服务: 未安装" : $"HotHA 服务: {state}");
        }
        return ExitCodes.Success;
    }

    /// <summary>一键诊断包（M4）：收集配置、日志与系统网络状态，落到「配置根目录\diagnostics\」。</summary>
    public static int Diag(CliDeps deps)
    {
        var con = deps.Console;
        var diagDir = Path.Combine(deps.Cluster.ConfigDir, "diagnostics");
        try { Directory.CreateDirectory(diagDir); } catch { /* 无权限由下方报告 */ }
        try
        {
            var collected = deps.Local.CollectDiagnostics("hotha diag 命令行触发");
            con.WriteLine($"诊断包已生成: {collected}");
            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            con.WriteLine($"诊断包生成失败: {ex.Message}（可检查 {diagDir} 目录权限）");
            return ExitCodes.Failure;
        }
    }

    /// <summary>手工加/删虚拟 IP（测试用）。加删失败（找不到同网段网卡、非管理员、netsh 报错）返回失败。</summary>
    public static int Vip(CliDeps deps, string op, IPAddress ip, int prefix)
    {
        var con = deps.Console;
        var text = ip.ToString();
        using var vip = deps.Vip.Create(text, prefix, m => con.WriteLine(m));
        var err = (op == "add" ? vip.BindAsync() : vip.UnbindAsync()).GetAwaiter().GetResult();
        con.WriteLine(err is null
            ? $"VIP {text} {(op == "add" ? "已添加" : "已移除")}（IsHeld={vip.IsHeld()}）"
            : $"失败: {err}");
        if (op == "add" && err is null) vip.BroadcastGratuitousArp();
        return err is null ? ExitCodes.Success : ExitCodes.Failure;
    }
}
