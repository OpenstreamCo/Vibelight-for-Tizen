using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Moonlight.Core.Http
{
    /// <summary>
    /// IPv6 link-local addresses (fe80::…) only mean something on one network link, so connecting to one needs the
    /// device's interface as well ("fe80::1%3"). Hosts are saved without it, and it is added when connecting: the TV's
    /// interface changes when it moves from Wi-Fi (wlan0) to a cable (eth0).
    /// </summary>
    public static class LocalNetwork
    {
        /// <summary>The address with the interface added when it is an IPv6 link-local address that has none.</summary>
        public static string WithScope(string address)
        {
            if (!IsLinkLocalWithoutScope(address)) return address;
            int index = LinkLocalInterface();
            return index > 0 ? address + "%" + index : address;
        }

        /// <summary>The address without its "%interface", for URLs, Host headers and texts shown to the user.</summary>
        public static string WithoutScope(string address)
        {
            if (string.IsNullOrEmpty(address)) return address;
            int percent = address.IndexOf('%');
            return percent > 0 && address.Contains(':') ? address.Substring(0, percent) : address;
        }

        /// <summary>The address as a URL writes it: IPv6 in brackets, without the interface.</summary>
        public static string ForUrl(string address)
        {
            string plain = WithoutScope(address);
            return plain != null && plain.Contains(':') && !plain.StartsWith("[", StringComparison.Ordinal) ? "[" + plain + "]" : plain;
        }

        static bool IsLinkLocalWithoutScope(string address) =>
            !string.IsNullOrEmpty(address) && address.IndexOf('%') < 0 &&
            IPAddress.TryParse(address.Trim('[', ']'), out var ip) && ip.IsIPv6LinkLocal;

        /// <summary>
        /// The interface for link-local addresses: the first one that is up and is on the home network (it has an IPv4
        /// address too, so not a cable that is plugged in nowhere) with an IPv6 link-local address; 0 when there is none.
        /// </summary>
        public static int LinkLocalInterface()
        {
            try
            {
                int fallback = 0;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var p = nic.GetIPProperties();
                    if (!p.UnicastAddresses.Any(a => a.Address.IsIPv6LinkLocal)) continue;
                    int index = p.GetIPv6Properties().Index;
                    if (p.UnicastAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork)) return index;
                    if (fallback == 0) fallback = index;
                }
                return fallback;
            }
            catch (Exception e)
            {
                Log.Warn("network: no list of interfaces (" + e.Message + ")");
                return 0;
            }
        }

        /// <summary>
        /// The first 64 bits of this device's global or unique local IPv6 address on the home network (the network a
        /// PC next to it shares), or null when it has none.
        /// </summary>
        public static byte[] Ipv6Prefix()
        {
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    {
                        var ip = a.Address;
                        if (ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast ||
                            ip.IsIPv6SiteLocal || IPAddress.IsLoopback(ip) || ip.IsIPv4MappedToIPv6) continue;
                        var bytes = ip.GetAddressBytes();
                        if ((bytes[0] & 0xE0) != 0x20 && (bytes[0] & 0xFE) != 0xFC) continue;   // 2000::/3 global, fc00::/7 unique local
                        return bytes.Take(8).ToArray();
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("network: no list of interfaces (" + e.Message + ")");
            }
            return null;
        }
    }
}
