using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using UnityEngine;

/// <summary>
/// 局域网直连用的地址工具。
/// 这些函数在联机菜单、连接逻辑里共用，避免各处重复实现。
/// </summary>
public static class NetworkAddressUtility
{
    public const ushort DefaultPort = 7777;

    public class LocalAddress
    {
        public string Address;
        public string InterfaceName;
        public bool IsVirtual;
        public bool IsLoopback;
    }

    /// <summary>
    /// 取本机对外推荐的 IPv4（给朋友填的那个）。
    /// 会优先排除虚拟网卡（Hyper-V / VMware / Docker 等），
    /// 因为这些地址局域网里的别人连不上。
    /// </summary>
    public static string GetPrimaryLocalIPv4()
    {
        List<LocalAddress> addresses = GetLocalAddresses();

        // 优先：真实网卡 + 私有网段
        for (int i = 0; i < addresses.Count; i++)
        {
            if (!addresses[i].IsVirtual && !addresses[i].IsLoopback && IsPrivateLanAddress(addresses[i].Address))
            {
                return addresses[i].Address;
            }
        }

        // 退一步：真实网卡
        for (int i = 0; i < addresses.Count; i++)
        {
            if (!addresses[i].IsVirtual && !addresses[i].IsLoopback)
            {
                return addresses[i].Address;
            }
        }

        // 最后才用回环地址（只适合本机双开测试）
        return "127.0.0.1";
    }

    /// <summary>
    /// 其它网卡提示。虚拟网卡会标注出来，避免玩家填错。
    /// </summary>
    public static string GetAlternativeAddressesHint()
    {
        List<LocalAddress> addresses = GetLocalAddresses();
        string primary = GetPrimaryLocalIPv4();

        List<string> others = new List<string>();
        for (int i = 0; i < addresses.Count; i++)
        {
            LocalAddress item = addresses[i];
            if (item.IsLoopback || item.Address == primary)
            {
                continue;
            }

            others.Add(item.IsVirtual ? item.Address + "(虚拟)" : item.Address);
        }

        return string.Join(", ", others.ToArray());
    }

    public static List<LocalAddress> GetLocalAddresses()
    {
        List<LocalAddress> result = new List<LocalAddress>();

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return result;
        }

        for (int i = 0; i < interfaces.Length; i++)
        {
            NetworkInterface networkInterface = interfaces[i];

            if (networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            bool isVirtual = IsVirtualAdapter(networkInterface);

            UnicastIPAddressInformationCollection addresses;
            try
            {
                addresses = networkInterface.GetIPProperties().UnicastAddresses;
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            for (int j = 0; j < addresses.Count; j++)
            {
                UnicastIPAddressInformation info = addresses[j];

                if (info.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                result.Add(new LocalAddress
                {
                    Address = info.Address.ToString(),
                    InterfaceName = networkInterface.Name,
                    IsVirtual = isVirtual,
                    IsLoopback = IPAddress.IsLoopback(info.Address),
                });
            }
        }

        // 真实网卡排前面
        result.Sort((a, b) =>
        {
            int compare = a.IsVirtual.CompareTo(b.IsVirtual);
            if (compare != 0)
            {
                return compare;
            }

            return a.IsLoopback.CompareTo(b.IsLoopback);
        });

        return result;
    }

    private static bool IsVirtualAdapter(NetworkInterface networkInterface)
    {
        if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
        {
            return true;
        }

        string name = (networkInterface.Name + " " + networkInterface.Description).ToLowerInvariant();

        string[] virtualKeywords = new string[]
        {
            "virtual", "vmware", "virtualbox", "hyper-v", "vethernet",
            "docker", "wsl", "tap", "tun", "loopback", "zerotier", "tailscale",
        };

        for (int i = 0; i < virtualKeywords.Length; i++)
        {
            if (name.Contains(virtualKeywords[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrivateLanAddress(string address)
    {
        IPAddress parsed;
        if (!IPAddress.TryParse(address, out parsed))
        {
            return false;
        }

        byte[] bytes = parsed.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        // 10.x.x.x
        if (bytes[0] == 10)
        {
            return true;
        }

        // 172.16 - 172.31
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
        {
            return true;
        }

        // 192.168.x.x
        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 清洗玩家填进来的地址。
    /// 常见问题：把【本机 IP：192.168.1.5】整句粘进来、多网卡拼成一串、
    /// 或者带了 :7777 端口后缀。这些都直接丢给 UnityTransport 会报
    /// Invalid network endpoint，所以这里统一收拾干净。
    /// </summary>
    public static bool SanitizeAddress(string raw, out string address, out string error)
    {
        address = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "地址是空的";
            return false;
        }

        string text = raw.Trim();

        // 去掉 "本机 IP" / "IP:" 这类说明文字
        int colon = text.IndexOf(':');
        if (colon >= 0 && colon < text.Length - 1 && text.IndexOf('.', colon) > colon)
        {
            string afterColon = text.Substring(colon + 1).Trim();
            IPAddress probe;
            if (IPAddress.TryParse(afterColon.Split('/', ' ', ',')[0], out probe))
            {
                text = afterColon;
            }
        }

        // 多地址拼接只取第一个
        string[] pieces = text.Split(
            new char[] { '/', ',', ';', ' ', '\t', '|', '，', '、' },
            System.StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < pieces.Length; i++)
        {
            string candidate = pieces[i].Trim();

            // 去掉端口后缀
            int portColon = candidate.IndexOf(':');
            if (portColon > 0)
            {
                candidate = candidate.Substring(0, portColon);
            }

            IPAddress parsed;
            if (IPAddress.TryParse(candidate, out parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                address = candidate;
                return true;
            }
        }

        error = "没找到合法的 IPv4 地址（形如 192.168.1.5）";
        return false;
    }

    /// <summary>
    /// 探测本机 UDP 端口是否可用。被占用时换一个，避免 Server failed to bind。
    ///
    /// 关键：listenAddress 必须和 UnityTransport 实际绑定的地址完全一致。
    /// Windows 允许 0.0.0.0:p 与 127.0.0.1:p 被不同 socket 同时占用，
    /// 所以拿 0.0.0.0 去探 127.0.0.1 会得到假阳性，
    /// 最后 UnityTransport 真正绑定时才失败，表现就是【主机启动失败】。
    /// </summary>
    public static ushort FindFreeUdpPort(ushort preferredPort)
    {
        return FindFreeUdpPort(preferredPort, IPAddress.Any);
    }

    public static ushort FindFreeUdpPort(ushort preferredPort, IPAddress listenAddress)
    {
        if (listenAddress == null)
        {
            listenAddress = IPAddress.Any;
        }

        if (IsUdpPortAvailable(preferredPort, listenAddress))
        {
            return preferredPort;
        }

        for (int offset = 1; offset <= 50; offset++)
        {
            int candidate = preferredPort + offset;
            if (candidate > 65535)
            {
                break;
            }

            if (IsUdpPortAvailable((ushort)candidate, listenAddress))
            {
                return (ushort)candidate;
            }
        }

        return 0;
    }

    public static bool IsUdpPortAvailable(ushort port)
    {
        return IsUdpPortAvailable(port, IPAddress.Any);
    }

    public static bool IsUdpPortAvailable(ushort port, IPAddress listenAddress)
    {
        if (listenAddress == null)
        {
            listenAddress = IPAddress.Any;
        }

        try
        {
            // 用 new IPEndPoint 精确绑定到【和 UnityTransport 一样的地址】，
            // 而不是笼统的 0.0.0.0。
            using (UdpClient probe = new UdpClient(new IPEndPoint(listenAddress, port)))
            {
                return true;
            }
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
