using System.Net.Sockets;
using System.Security.Principal;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Net;
using Microsoft.Win32;

namespace Ha.Cli;

/// <summary>进程的标准输入输出。</summary>
internal sealed class RealConsole : IConsole
{
    public void Write(string? text) => Console.Write(text);

    public void WriteLine(string? line) => Console.WriteLine(line);

    public string? ReadLine() => Console.ReadLine();

    public string ReadToEnd() => Console.In.ReadToEnd();
}

/// <summary>控制管道客户端（命名管道 hotha-control，自动携带本机 Token）。</summary>
internal sealed class PipeControlChannel : IControlChannel
{
    public Task<ControlResponse> CallAsync(ControlRequest req, int timeoutMs = 15000, CancellationToken ct = default) =>
        ControlClient.CallAsync(req, timeoutMs, ct);
}

/// <summary>本机配置文件与 Token 文件（cluster.json / token.txt）。</summary>
internal sealed class FileClusterStore : IClusterStore
{
    public string LocalConfigPath => ConfigStore.DefaultPath;

    public string ConfigDir => Path.GetDirectoryName(ConfigStore.DefaultPath)!;

    public ClusterConfig? LoadLocal() => ConfigStore.TryLoad();

    public ClusterConfig? LoadFile(string path) => ConfigStore.TryLoad(path);

    public void Save(ClusterConfig cfg, string? path = null) => ConfigStore.Save(cfg, path);

    public void SaveSecret(ClusterConfig cfg, string path) => ConfigStore.SaveSecretFile(cfg, path);

    public (string Token, bool Created) GetOrCreateToken() => NodeStateStore.GetOrCreateToken();

    public (bool Adopted, string? Reason) AdoptPairingToken(string? pairingToken) =>
        NodeStateStore.AdoptPairingToken(pairingToken);
}

internal sealed class WindowsLocalSystem : ILocalSystem
{
    public bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public string MachineName => Environment.MachineName;

    public string OsVersion => Environment.OSVersion.ToString();

    public List<(string Adapter, string Ip, int Prefix)> EnumerateIPv4() => NetHelper.EnumerateIPv4();

    public Task<bool> TcpProbeAsync(string host, int port, int timeoutMs) => TcpProbe.Quick(host, port, timeoutMs);

    public string CollectDiagnostics(string reason) => DiagCollector.Collect(reason, null);
}

/// <summary>TCP 连通探测（doctor 用）：连接建立即通；超时或被拒均不通。net4x 无 ConnectAsync(ct)，WhenAny 兜底。</summary>
internal static class TcpProbe
{
    public static async Task<bool> Quick(string host, int port, int timeoutMs)
    {
        try
        {
            using var c = new TcpClient();
            var connect = c.ConnectAsync(host, port);
            var done = await Task.WhenAny(connect, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != connect) return false;
            await connect.ConfigureAwait(false);
            return c.Connected;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class NetshFirewall : IFirewall
{
    public bool RuleExists(string ruleName) => FirewallHelper.RuleExists(ruleName);

    public List<string> EnsureAll(int heartbeatPort, int transferPort) =>
        FirewallHelper.EnsureAll(heartbeatPort, transferPort);

    public void Remove(string ruleName) => FirewallHelper.Remove(ruleName);

    public List<string> RemoveAll() => FirewallHelper.RemoveAll();
}

internal sealed class VipManagerFactory : IVipFactory
{
    public IVipHandle Create(string ip, int prefix, Action<string> log) => new VipManagerHandle(ip, prefix, log);
}

internal sealed class VipManagerHandle : IVipHandle
{
    private readonly VipManager _vip;

    public VipManagerHandle(string ip, int prefix, Action<string> log) =>
        _vip = new VipManager(ip, prefix, null, log);

    public Task<string?> BindAsync() => _vip.BindAsync();

    public Task<string?> UnbindAsync() => _vip.UnbindAsync();

    public bool IsHeld() => _vip.IsHeld();

    public void BroadcastGratuitousArp() => _vip.BroadcastGratuitousArp();

    public void Dispose() => _vip.Dispose();
}

/// <summary>
/// TLS 1.2 开关的注册表存取（HKLM）。SChannel 协议键不随进程位数重定向，用默认视图；
/// .NET 强加密键在 64 位系统上分 32/64 位两个视图（32 位进程读 Wow6432Node），分别读写，
/// 进程位数才不影响取值。写入需管理员权限。
/// </summary>
internal sealed class RegistryTlsSettingsStore : ITlsSettingsStore
{
    private const string SchannelRoot = @"SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\";
    private const string NetFxPath = @"SOFTWARE\Microsoft\.NETFramework\v4.0.30319";

    public string? Get(Tls12Setting setting)
    {
        var (view, path, name) = Locate(setting);
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var key = baseKey.OpenSubKey(path);
        return key?.GetValue(name)?.ToString();
    }

    public void Set(Tls12Setting setting, int value)
    {
        var (view, path, name) = Locate(setting);
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var key = baseKey.CreateSubKey(path);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    public void Remove(Tls12Setting setting)
    {
        var (view, path, name) = Locate(setting);
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var key = baseKey.OpenSubKey(path, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static (RegistryView View, string Path, string Name) Locate(Tls12Setting setting) => setting switch
    {
        Tls12Setting.SchannelClientEnabled => (RegistryView.Default, SchannelRoot + "Client", "Enabled"),
        Tls12Setting.SchannelClientDisabledByDefault => (RegistryView.Default, SchannelRoot + "Client", "DisabledByDefault"),
        Tls12Setting.SchannelServerEnabled => (RegistryView.Default, SchannelRoot + "Server", "Enabled"),
        Tls12Setting.SchannelServerDisabledByDefault => (RegistryView.Default, SchannelRoot + "Server", "DisabledByDefault"),
        Tls12Setting.NetFx64StrongCrypto => (RegistryView.Registry64, NetFxPath, "SchUseStrongCrypto"),
        Tls12Setting.NetFx64SystemDefault => (RegistryView.Registry64, NetFxPath, "SystemDefaultTlsVersions"),
        Tls12Setting.NetFx32StrongCrypto => (RegistryView.Registry32, NetFxPath, "SchUseStrongCrypto"),
        Tls12Setting.NetFx32SystemDefault => (RegistryView.Registry32, NetFxPath, "SystemDefaultTlsVersions"),
        _ => throw new ArgumentOutOfRangeException(nameof(setting)),
    };
}
