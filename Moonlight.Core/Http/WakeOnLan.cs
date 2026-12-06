using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Moonlight.Core.Http
{
    /// <summary>
    /// Wake-on-LAN magic packets (6 × 0xFF, then the MAC 16 times) to the broadcast address, to the broadcast address of
    /// each local IPv4 network (192.168.1.255 and the like: some routers and network cards ignore 255.255.255.255) and to
    /// the host's last address, on the ports Moonlight uses (9 and the GameStream ports some routers forward).
    /// </summary>
    public static class WakeOnLan
    {
        static readonly int[] Ports = { 9, 7, 47998, 47999, 48000, 48002, 48010 };

        /// <summary>Returns false when the MAC is missing or not valid (Sunshine reports 00:00:00:00:00:00 when it cannot tell).</summary>
        public static bool Send(string mac, string lastAddress)
        {
            var bytes = Parse(mac);
            if (bytes == null) return false;
            var packet = new byte[102];
            for (int i = 0; i < 6; i++) packet[i] = 0xFF;
            for (int i = 0; i < 16; i++) Buffer.BlockCopy(bytes, 0, packet, 6 + i * 6, 6);
            var targets = new List<IPAddress> { IPAddress.Broadcast };
            targets.AddRange(SubnetBroadcasts());
            if (IPAddress.TryParse(lastAddress, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork) targets.Add(ip);
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            foreach (var target in targets)
                foreach (int port in Ports)
                    try { udp.Send(packet, packet.Length, new IPEndPoint(target, port)); } catch (SocketException) { }
            Log.Info($"wake-on-lan: magic packet for {mac} to {string.Join(", ", targets)}");
            return true;
        }

        /// <summary>The broadcast address of every IPv4 network this device is on (loopback left out).</summary>
        static IEnumerable<IPAddress> SubnetBroadcasts()
        {
            var found = new List<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.IPv4Mask == null) continue;
                        byte[] addr = a.Address.GetAddressBytes(), mask = a.IPv4Mask.GetAddressBytes();
                        if (mask[0] == 0) continue;   // no mask reported
                        var b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(addr[i] | ~mask[i]);
                        var broadcast = new IPAddress(b);
                        if (!broadcast.Equals(IPAddress.Broadcast) && !found.Contains(broadcast)) found.Add(broadcast);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("wake-on-lan: no list of networks (" + e.Message + ")");
            }
            return found;
        }

        static byte[] Parse(string mac)
        {
            if (string.IsNullOrEmpty(mac)) return null;
            var parts = mac.Split(':', '-');
            if (parts.Length != 6) return null;
            var bytes = new byte[6];
            bool any = false;
            for (int i = 0; i < 6; i++)
            {
                if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i])) return null;
                any |= bytes[i] != 0;
            }
            return any ? bytes : null;
        }
    }
}
