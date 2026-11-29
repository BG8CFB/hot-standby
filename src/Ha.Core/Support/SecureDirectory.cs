using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Ha.Core.Support;

/// <summary>一次目录加固的结果（供服务日志留痕与测试断言）。</summary>
public sealed class HardeningResult
{
    public bool Applied { get; internal set; } = true;
    /// <summary>未执行加固的原因（非特权交互进程调用 Ensure 时跳过，避免把正在使用该目录的进程自己锁在门外）。</summary>
    public string? SkipReason { get; internal set; }
    public bool DirectoryChanged { get; internal set; }
    public int EntriesChanged { get; internal set; }
    public List<string> Warnings { get; } = new();

    /// <summary>加固前「所有者不在受信范围」的文件（完整路径）。在所有者转移之前，这些文件的内容可被该所有者随意改写，
    /// 因此内容本身不能当作可信——尤其是凭据类文件（token.txt、cluster.json）。</summary>
    public List<string> UntrustedContent { get; } = new();

    public bool Changed => DirectoryChanged || EntriesChanged > 0;
    public bool HasWarnings => Warnings.Count > 0;
    /// <summary>已执行且无需任何改动、无告警：目录本就合规。</summary>
    public bool IsClean => Applied && !Changed && !HasWarnings;

    public string Summary
    {
        get
        {
            if (!Applied) return $"已跳过（{SkipReason}）";
            var what = DirectoryChanged && EntriesChanged > 0 ? $"目录与 {EntriesChanged} 个子项"
                      : DirectoryChanged ? "目录"
                      : EntriesChanged > 0 ? $"{EntriesChanged} 个子项"
                      : "目录";
            var tail = Changed ? "已收紧为仅 SYSTEM 与管理员可访问" : "已合规";
            return HasWarnings ? $"{what}{tail}；{string.Join("；", Warnings)}" : $"{what}{tail}";
        }
    }
}

/// <summary>
/// 配置目录与凭据文件的权限加固（AGT-01 / SEC-01）。目标形态：目录及其中的 cluster.json（含数据库密码）、
/// token.txt（集群 Token）、notify.json（SMTP 密码）只有 SYSTEM 与 Administrators 完全控制——
/// 持有 Token 即可令主节点降级、推送配置；可写 cluster.json 即可借事件钩子以 SYSTEM 执行命令。
///
/// 做法：目录关闭上级继承并按「只保留 SYSTEM 与 Administrators」重建 DACL；子项收敛继承并剔除
/// 非受信主体的显式授权；所有者不在受信范围时转移给 Administrators（所有者对对象恒有 WRITE_DAC，
/// 留在普通用户手里等于留了一条重新放开权限的后门）。账户一律用 WellKnownSidType / 安全标识符表示，
/// 不依赖本地化账户名（产品运行在中文及非中文系统上）。
///
/// 调用方自身的例外：调用方既不是 SYSTEM、也不在（已启用的）Administrators 里时（自定义服务账户、
/// 非提权进程），它自己必须保留完全控制，否则加固会把正在使用该目录的进程锁在门外。SYSTEM 服务
/// 与提权管理员进程不受此例影响，产物严格为 SYSTEM + Administrators。
///
/// 失败条件：对目标无 WRITE_DAC（非所有者且未被授权）时抛 UnauthorizedAccessException——Ensure 逐项兜住
/// 并记入 Warnings，不中断服务启动；所有者转移需要相应权限，失败同样只告警。
/// </summary>
public static class SecureDirectory
{
    internal static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    internal static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private const InheritanceFlags InheritBoth = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
    private const AccessControlSections ReadSections = AccessControlSections.Access | AccessControlSections.Owner;

    /// <summary>当前进程是否特权身份：LocalSystem，或 Administrators 组处于启用状态的进程（提权管理员）。
    /// 非提权的交互进程即使属于管理员用户，其令牌里 Administrators 也是 deny-only，不算特权。</summary>
    public static bool IsPrivilegedProcess { get; } = ComputeIsPrivileged();

    /// <summary>是否应执行目录加固：特权进程，或非交互会话（服务态，不论服务跑在哪个账户下）。
    /// 交互式的非提权进程（开发/测试直跑 Agent）跳过——加固只会把它自己挡在自己的配置目录外。</summary>
    public static bool ShouldHarden { get; } = IsPrivilegedProcess || !Environment.UserInteractive;

    private static SecurityIdentifier? CurrentUserSid { get; } = ComputeCurrentUserSid();

    private static bool ComputeIsPrivileged()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not null && identity.User.Equals(SystemSid)) return true;
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false; // 取不到令牌按最不特权处理：不改任何 ACL
        }
    }

    private static SecurityIdentifier? ComputeCurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>除 SYSTEM 与 Administrators 之外还须保留/授予完全控制的主体：仅「调用方自身且调用方非特权」时存在。</summary>
    private static IReadOnlyList<SecurityIdentifier> AllowedPrincipals()
    {
        var self = CurrentUserSid;
        return !IsPrivilegedProcess && self is not null
            ? new[] { SystemSid, AdministratorsSid, self }
            : new[] { SystemSid, AdministratorsSid };
    }

    /// <summary>服务启动入口：按进程形态决定是否加固（见 ShouldHarden）。任何失败只体现在结果的 Warnings 里。</summary>
    public static HardeningResult Ensure(string directory)
    {
        if (ShouldHarden) return Harden(directory);
        return new HardeningResult { Applied = false, SkipReason = "非特权的交互式进程，加固会锁住自己" };
    }

    /// <summary>无条件加固目录及其全部子项（递归；目录联接与符号链接不跟进）。不抛（异常记入 Warnings）。</summary>
    public static HardeningResult Harden(string directory)
    {
        var result = new HardeningResult();
        try
        {
            Directory.CreateDirectory(directory);
            if (Apply(directory, isDirectory: true, protectFromInheritance: true, result))
                result.DirectoryChanged = true;
        }
        catch (Exception ex)
        {
            // 根目录动不了（非所有者且无 WRITE_DAC）：子项仍可能各自可收紧，不就此收手
            result.Warnings.Add($"{directory}：{ex.Message}");
        }
        HardenChildren(directory, result);
        return result;
    }

    private static void HardenChildren(string root, HardeningResult result)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch (Exception ex)
            {
                result.Warnings.Add($"{dir}：{ex.Message}");
                continue;
            }
            foreach (var entry in entries)
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        continue; // 目录联接/符号链接指向别处，跟进去等于加固目标路径（可能是整个系统盘）
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;
                    if (Apply(entry, isDirectory, protectFromInheritance: false, result))
                        result.EntriesChanged++;
                    if (isDirectory) pending.Push(entry);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"{entry}：{ex.Message}");
                }
            }
        }
    }

    /// <summary>只读自检：列出目录与加固目标的差距（不含递归子项），供调用方决定是否拒绝加载钩子等敏感配置。空=合规。</summary>
    public static IReadOnlyList<string> Inspect(string directory)
    {
        if (!Directory.Exists(directory)) return new[] { $"目录不存在：{directory}" };
        try
        {
            var current = new DirectoryInfo(directory).GetAccessControl(ReadSections);
            return Violations(current, isDirectory: true, protectFromInheritance: true);
        }
        catch (Exception ex)
        {
            return new[] { $"{directory}：{ex.Message}" };
        }
    }

    /// <summary>收紧单个文件：受保护 DACL（不继承上级目录），SYSTEM 与 Administrators 完全控制（非特权调用方另含自身）。
    /// 文件须已存在；调用方是文件所有者即可成功，不需要管理员。失败抛出（创建路径见 AtomicFile）。</summary>
    public static void ProtectFile(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in AllowedPrincipals())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        if (IsPrivilegedProcess) security.SetOwner(AdministratorsSid);
        try
        {
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception ex) when (IsPrivilegedProcess && (ex is UnauthorizedAccessException or PrivilegeNotHeldException))
        {
            // 所有者不可指定（极少见）：退化为只收紧 DACL
            var daclOnly = new FileSecurity();
            daclOnly.SetAccessRuleProtection(true, false);
            foreach (var sid in AllowedPrincipals())
                daclOnly.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(daclOnly);
        }
    }

    /// <summary>读取文件当前 DACL，列出非受信主体的授权（空=干净）。读取失败按「不干净」处理并返回原因。</summary>
    public static IReadOnlyList<string> InspectFile(string path)
    {
        try
        {
            var current = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            return Violations(current, isDirectory: false, protectFromInheritance: false);
        }
        catch (Exception ex)
        {
            return new[] { $"{path}：{ex.Message}" };
        }
    }

    /// <summary>加固一个目录/文件项；有差距才写回。返回是否改动。</summary>
    private static bool Apply(string path, bool isDirectory, bool protectFromInheritance, HardeningResult result)
    {
        FileSystemSecurity current = isDirectory
            ? new DirectoryInfo(path).GetAccessControl(ReadSections)
            : new FileInfo(path).GetAccessControl(ReadSections);
        var allowed = AllowedPrincipals();
        var originalOwner = current.GetOwner(typeof(SecurityIdentifier));
        // 先于「无需改动即返回」判定记录：所有者不受信的文件，内容在其所有者被转移之前都可能已被改写
        if (!isDirectory && originalOwner is not null && !allowed.Contains(originalOwner))
            result.UntrustedContent.Add(path);
        var violations = Violations(current, isDirectory, protectFromInheritance);
        if (violations.Count == 0) return false;

        var rules = current.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        FileSystemSecurity replacement = isDirectory ? new DirectorySecurity() : new FileSecurity();
        // 子项保持原有的继承状态；根目录必须断继承（上级目录可能带 Users 可写授权）
        replacement.SetAccessRuleProtection(protectFromInheritance || current.AreAccessRulesProtected, false);
        foreach (var sid in allowed)
        {
            replacement.AddAccessRule(isDirectory
                ? new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritBoth, PropagationFlags.None, AccessControlType.Allow)
                : new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        // 拒绝类 ACE 只会收紧权限，保留管理员的显式设置
        foreach (var deny in rules.Where(r => r.AccessControlType == AccessControlType.Deny && !r.IsInherited))
            replacement.AddAccessRule(deny);

        var ownerUntrusted = originalOwner is not null && !allowed.Contains(originalOwner);
        try
        {
            if (ownerUntrusted) replacement.SetOwner(AdministratorsSid);
            Write(path, isDirectory, replacement);
        }
        catch (Exception ex) when (ownerUntrusted && (ex is UnauthorizedAccessException or PrivilegeNotHeldException))
        {
            // 无权转移所有者：DACL 已可收紧（调用方有 WRITE_DAC），所有者问题留给日志
            replacement.SetOwner(originalOwner!);
            Write(path, isDirectory, replacement);
            result.Warnings.Add($"{path} 的所有者 {Describe(originalOwner!)} 不在受信范围且无权转移，请管理员手工执行 icacls /setowner");
        }
        return true;
    }

    /// <summary>
    /// 处置加固前所有者不受信的凭据类文件（须在读取它们之前调用）。
    /// 背景：ProgramData 默认允许普通用户创建子目录，低权账户可以在安装或首次启动之前预先放好这些文件；
    /// 只收紧权限而不看内容，等于把攻击者准备好的凭据照单采纳。
    ///   token.txt（主文件形态）—— 作废（连同写入中断的临时文件）：持有该 Token 的人可以对本机下发配置与切换指令。下次解析时自动生成新的；
    ///   cluster.json（主文件形态）—— 剥掉能以 SYSTEM 身份执行命令的事件钩子与文件里残留的配对 Token，其余配置保留
    ///                 （不整份隔离：管理员从备份恢复的配置所有者可能不是受信主体，整份隔离会让节点无故变成未配置）。
    ///   两个主文件的「写入中断临时文件」形态（&lt;主文件&gt;.&lt;pid&gt;.&lt;随机&gt;.tmp 与早期 &lt;主文件&gt;.tmp）—— 一律删除：
    ///   主文件缺失时它们会被回退读取当成「最后一次保存」复活（NodeStateStore.ResolveToken / ConfigStore.ReadUnderLock），
    ///   只认主文件名的处置拦不住预置的临时文件。自家 Save 的 tmp-then-move 不受影响：加固后目录仅受信主体可写，
    ///   新建的临时文件所有者必在受信范围（不进 untrustedFiles 清单）；且 Save 的临时文件生命周期在跨进程写锁窗口内，
    ///   写入方要么完成替换要么异常自清，不会以「所有者不受信的遗留临时文件」形态出现在下一次启动里。
    /// 其它文件不动。返回给人看的处置说明（空=没有需要处置的文件）；处置失败时经 error 回调上报，不抛。
    /// </summary>
    public static IReadOnlyList<string> NeutralizeUntrustedContent(string directory, IReadOnlyCollection<string> untrustedFiles, Action<string>? error)
    {
        var done = new List<string>();
        foreach (var path in untrustedFiles)
        {
            var name = Path.GetFileName(path);
            try
            {
                if (string.Equals(name, "token.txt", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var leftover in Directory.GetFiles(directory, "token.txt*"))
                    {
                        if (Path.GetFileName(leftover).Equals("token.txt", StringComparison.OrdinalIgnoreCase)
                            || Path.GetFileName(leftover).EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            File.Delete(leftover);
                    }
                    done.Add("token.txt 由不受信的账户创建，已作废并重新生成集群通信 Token"
                        + "（若两台服务器此前已用该 Token 配对，需重新配对）");
                }
                else if (IsTempFormOf(name, "token.txt"))
                {
                    // 只删临时形态，不动主文件：主文件可能是受信所有者的有效 Token（只有临时文件被预置时，
                    // 作废主文件会让已配对的双机无谓失联）
                    foreach (var leftover in Directory.GetFiles(directory, "token.txt*"))
                        if (Path.GetFileName(leftover).EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            File.Delete(leftover);
                    done.Add($"{name} 是所有者不受信的临时形态凭据文件，已删除（不作为 Token 的回退来源）");
                }
                else if (IsTempFormOf(name, "cluster.json"))
                {
                    // 临时文件只可能是写入中断的遗留：删除的代价至多是「重做一次保存 / 换一次 Token」，
                    // 远小于把所有者不受信的内容当最后一次保存复活
                    File.Delete(path);
                    done.Add($"{name} 是所有者不受信的临时形态配置文件，已删除（不作为配置回退来源）");
                }
                else if (string.Equals(name, "cluster.json", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                {
                    var text = File.ReadAllText(path);
                    var stripped = ConfigStore.StripDangerousSections(text);
                    if (!ReferenceEquals(stripped, null) && !string.Equals(stripped, text, StringComparison.Ordinal))
                    {
                        AtomicFile.Write(path, Encoding.UTF8.GetBytes(stripped), protect: true);
                        done.Add("cluster.json 由不受信的账户创建，已移除其中的事件钩子命令与配对 Token（其余配置保留，请管理员核对内容）");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                error?.Invoke($"处置不受信的凭据文件失败：{path}：{ex.Message}——请管理员检查该文件的内容与所有者");
            }
        }
        return done;
    }

    /// <summary>是否为某主文件的「写入中断临时文件」形态：&lt;主文件&gt;.&lt;pid&gt;.&lt;随机&gt;.tmp（AtomicFile.NewTempPath）
    /// 或早期的 &lt;主文件&gt;.tmp。精确等于主文件名不算（那是主文件形态，处置方式不同）。</summary>
    private static bool IsTempFormOf(string fileName, string stem)
    {
        if (!fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.Equals(stem + ".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        return fileName.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static void Write(string path, bool isDirectory, FileSystemSecurity security)
    {
        if (isDirectory) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);
    }

    /// <summary>与加固目标的差距：未按要求断继承、含非受信主体的允许授权、SYSTEM/Administrators 未获（目录项须可继承的）完全控制。</summary>
    private static List<string> Violations(FileSystemSecurity current, bool isDirectory, bool protectFromInheritance)
    {
        var violations = new List<string>();
        var allowed = AllowedPrincipals();
        var rules = current.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        bool IsAllowed(IdentityReference identity) => allowed.Any(sid => sid.Equals(identity));

        if (protectFromInheritance && !current.AreAccessRulesProtected)
            violations.Add("目录仍在继承上级目录的权限");
        if (protectFromInheritance && rules.Any(r => r.IsInherited))
            violations.Add("目录带有继承来的授权");

        foreach (var rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow || IsAllowed(rule.IdentityReference)) continue;
            violations.Add($"{(rule.IsInherited ? "继承的" : "显式的")}授权授予了 {Describe(rule.IdentityReference)}：{rule.FileSystemRights}");
        }

        foreach (var sid in allowed)
        {
            var hasFullControl = rules.Any(r => r.AccessControlType == AccessControlType.Allow
                                                && sid.Equals(r.IdentityReference)
                                                && (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
            var inheritable = !isDirectory || !protectFromInheritance
                              || rules.Any(r => r.AccessControlType == AccessControlType.Allow && sid.Equals(r.IdentityReference)
                                                && (r.InheritanceFlags & InheritBoth) == InheritBoth);
            if (!hasFullControl || !inheritable)
                violations.Add($"{Describe(sid)} 未获得{(isDirectory && protectFromInheritance ? "可继承的" : "")}完全控制");
        }
        return violations;
    }

    /// <summary>主体的可读名称 + SID：名称随系统语言本地化，SID 恒定，日志里两者都给。</summary>
    internal static string Describe(IdentityReference identity)
    {
        SecurityIdentifier sid;
        try { sid = (SecurityIdentifier)identity.Translate(typeof(SecurityIdentifier)); }
        catch { return identity.Value; }
        string name;
        try { name = sid.Translate(typeof(NTAccount)).Value; }
        catch { name = "?"; }
        return $"{name} ({sid.Value})";
    }
}
