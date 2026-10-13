using System.Net.NetworkInformation;

namespace Ha.Core.Support;

/// <summary>网络工具：网卡选择、IP 探测（不依赖外部命令，便于单元测试与普通 Windows 兼容）。</summary>
public static class NetHelper
{
    /// <summary>找与 <paramref name="peerOrVip"/> 同网段的本机 IPv4 地址（物理/虚拟网卡均可）。</summary>
    public static string? FindLocalAddressInSameSubnet(string peerOrVip)
    {
        if (!System.Net.IPAddress.TryParse(peerOrVip, out var target)) return null;
        var targetBytes = target.GetAddressBytes();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            var props = nic.GetIPProperties();
            foreach (var addr in props.UnicastAddresses)
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                var b = addr.Address.GetAddressBytes();
                // 用该地址自己的掩码判断是否同网段
                int maskBits = addr.PrefixLength;
                if (maskBits is < 0 or > 32) continue;
                uint mask = maskBits == 0 ? 0 : uint.MaxValue << (32 - maskBits);
                uint a1 = BitConverter.ToUInt32(b.Reverse().ToArray(), 0);
                uint a2 = BitConverter.ToUInt32(targetBytes.Reverse().ToArray(), 0);
                if ((a1 & mask) == (a2 & mask)) return addr.Address.ToString();
            }
        }
        return null;
    }

    /// <summary>枚举本机所有 IPv4 单播地址（含网卡名），用于安装向导展示。</summary>
    public static List<(string Adapter, string Ip, int Prefix)> EnumerateIPv4()
    {
        var list = new List<(string, string, int)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                list.Add((nic.Name, addr.Address.ToString(), addr.PrefixLength));
            }
        }
        return list;
    }
}

file static class ByteExtensions
{
    public static byte[] Reverse(this byte[] input)
    {
        var copy = new byte[input.Length];
        for (int i = 0; i < input.Length; i++) copy[i] = input[input.Length - 1 - i];
        return copy;
    }
}
