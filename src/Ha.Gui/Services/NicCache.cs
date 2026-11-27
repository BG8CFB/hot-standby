using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ha.Gui.Services;

/// <summary>
/// 本机网卡清单的后台缓存。界面每轮刷新都要把心跳地址 / 虚拟 IP 网卡名对应到网卡状态，
/// 而 GetAllNetworkInterfaces + GetIPProperties 是同步系统调用，网卡多的机器上每轮要几十毫秒——
/// 采集放到线程池并缓存 30 秒，界面线程只读快照（规格 GUI-37）。
/// </summary>
public sealed class NicCache
{
    /// <summary>缓存有效期：网卡插拔后最多这么久反映到界面。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private volatile NicSnapshot _current = NicSnapshot.Empty;
    private int _refreshing;

    /// <summary>最近一次采集的清单；尚未采集时为空清单。</summary>
    public NicSnapshot Current => _current;

    /// <summary>缓存过期时在线程池上刷新一次（不阻塞调用方；已有刷新在跑则跳过）。</summary>
    public void RefreshIfNeeded()
    {
        if (DateTime.UtcNow - _current.TakenAt < MaxAge) return;
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try { _current = Capture(); }
            catch { /* 采集失败保留旧清单 */ }
            finally { Interlocked.Exchange(ref _refreshing, 0); }
        });
    }

    /// <summary>立即采集（阻塞，只在后台线程或测试里调用）。有线网卡在前、虚拟网卡在后。</summary>
    public static NicSnapshot Capture()
    {
        var facts = new List<NicFact>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            bool up;
            try { up = nic.OperationalStatus == OperationalStatus.Up; }
            catch { up = false; }
            UnicastIPAddressInformation[] addresses;
            try { addresses = nic.GetIPProperties().UnicastAddresses.ToArray(); }
            catch { continue; }
            foreach (var a in addresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = a.Address.ToString();
                if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue; // APIPA 自动私有地址不展示
                facts.Add(new NicFact(nic.Name, ip, a.PrefixLength, up, IsVirtual(nic.Name)));
            }
        }
        return new NicSnapshot(facts.OrderBy(Order).ToList(), DateTime.UtcNow);

        static int Order(NicFact f) => f.Virtual ? 2 : f.Up ? 0 : 1;
    }

    /// <summary>常见虚拟网卡的名字特征（VMware / Hyper-V / WSL / VPN 虚拟网卡等）。</summary>
    public static bool IsVirtual(string adapterName) =>
        new[] { "VMware", "vEthernet", "VirtualBox", "Hyper-V", "Loopback", "TAP-", "TUN", "WSL", "Bluetooth", "Wi-Fi Direct", "Virtual" }
            .Any(k => adapterName.Contains(k, StringComparison.OrdinalIgnoreCase));
}

/// <summary>主窗口尺寸与位置的取法（规格 1/2 §3.3）。纯函数，便于单测。</summary>
public static class WindowPlacement
{
    /// <summary>默认尺寸（1366×768 屏上留出任务栏后能完整放下）。</summary>
    public const double DefaultWidth = 1280;
    public const double DefaultHeight = 760;

    /// <summary>规格要求的最小逻辑尺寸；屏幕本身比它还小时由 RestoreStart 下调。</summary>
    public const double MinWidth = 1024;
    public const double MinHeight = 640;

    /// <summary>首次启动取工作区 75% 的上限。</summary>
    public const double CapWidth = 1600;
    public const double CapHeight = 960;

    /// <summary>记录在偏好里的窗口位置与尺寸。</summary>
    public sealed record WindowRect(double Left, double Top, double Width, double Height);

    /// <summary>
    /// 首次启动：工作区的 75%，取整到 8 的倍数，不超过 1600×960，也不小于最小尺寸（屏幕放得下的前提下）；居中。
    /// 屏幕比最小尺寸还小时，最小尺寸下调到工作区大小，保证窗口不超出屏幕。
    /// </summary>
    public static WindowRect FirstLaunch(WindowRect workArea)
    {
        var minW = Math.Min(MinWidth, workArea.Width);
        var minH = Math.Min(MinHeight, workArea.Height);
        var width = Clamp(Round8(workArea.Width * 0.75), minW, Math.Min(CapWidth, workArea.Width));
        var height = Clamp(Round8(workArea.Height * 0.75), minH, Math.Min(CapHeight, workArea.Height));
        return Center(width, height, workArea);
    }

    /// <summary>
    /// 恢复上次的尺寸与位置：尺寸不超过当前工作区、不小于最小尺寸；位置落在当前显示器范围之外
    /// （换了显示器或改了分辨率）时回到居中的首次启动尺寸。
    /// virtualScreen 是全部显示器的总范围，workArea 是主显示器扣掉任务栏的工作区。
    /// </summary>
    public static WindowRect Restore(WindowRect? saved, WindowRect workArea, WindowRect virtualScreen)
    {
        if (saved is null || saved.Width <= 0 || saved.Height <= 0) return FirstLaunch(workArea);

        // 标题栏至少要有一截在屏幕里，用户才拖得动它
        const double gripX = 120, gripY = 40;
        var reachable = saved.Left + gripX > virtualScreen.Left && saved.Left + gripX <= virtualScreen.Left + virtualScreen.Width
            && saved.Top + gripY > virtualScreen.Top && saved.Top + gripY <= virtualScreen.Top + virtualScreen.Height;
        if (!reachable || double.IsNaN(saved.Left) || double.IsNaN(saved.Top)) return FirstLaunch(workArea);

        var minW = Math.Min(MinWidth, workArea.Width);
        var minH = Math.Min(MinHeight, workArea.Height);
        var width = Clamp(saved.Width, minW, workArea.Width);
        var height = Clamp(saved.Height, minH, workArea.Height);
        // 尺寸被压缩后右 / 下沿不能出工作区
        var left = Math.Min(saved.Left, Math.Max(virtualScreen.Left, workArea.Left + workArea.Width - width));
        var top = Math.Min(saved.Top, Math.Max(virtualScreen.Top, workArea.Top + workArea.Height - height));
        return new WindowRect(Round(left), Round(top), width, height);
    }

    /// <summary>按屏幕实际大小下调窗口的最小尺寸（屏幕比 1024×640 还小时）。</summary>
    public static (double Width, double Height) EffectiveMinimum(WindowRect workArea) =>
        (Math.Min(MinWidth, workArea.Width), Math.Min(MinHeight, workArea.Height));

    private static double Round8(double v) => Math.Round(v / 8) * 8;

    private static double Round(double v) => Math.Round(v);

    private static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;

    private static WindowRect Center(double width, double height, WindowRect workArea) => new(
        Round(workArea.Left + (workArea.Width - width) / 2),
        Round(workArea.Top + (workArea.Height - height) / 2),
        width,
        height);
}
