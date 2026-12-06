using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Moonlight.Core.Http
{
    public sealed class DiscoveredHost
    {
        public string Name;
        public string Address;
        public int Port;
        public override string ToString() => $"{Name} {Address}:{Port}";
    }

    /// <summary>
    /// Finds GameStream hosts on the LAN with an mDNS query for _nvstream._tcp.local (what Sunshine registers).
    /// Uses legacy unicast (query from an ephemeral port), so it does not need port 5353.
    /// A PC can run several hosts (Sunshine, a fork, one per seat), each its own instance with its own port. The port is
    /// in the instance's SRV record, which a responder may leave out of its answer to the PTR query: those instances
    /// are asked for it by name.
    /// </summary>
    public static class MdnsBrowser
    {
        const string Service = "_nvstream._tcp.local";
        const int DefaultPort = 47989;

        sealed class Records
        {
            // Instance (full name) → address of the first responder that named it.
            public readonly Dictionary<string, IPAddress> Instances = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, (string target, int port)> Srv = new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<IPAddress>> A = new Dictionary<string, List<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        }

        public static async Task<List<DiscoveredHost>> BrowseAsync(int timeoutMs, CancellationToken ct = default)
        {
            var records = new Records();
            var asked = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var locals = LocalAddresses();
            var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);

            // Two sockets: an ephemeral one (responders answer it by unicast, RFC 6762 6.7) and, when the port can be
            // shared, one on 5353 in the group (responders that answer by multicast).
            using var unicast = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            unicast.Bind(new IPEndPoint(IPAddress.Any, 0));
            unicast.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            Socket multicast = null;
            try
            {
                multicast = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                multicast.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                multicast.Bind(new IPEndPoint(IPAddress.Any, 5353));
                foreach (var local in locals)
                {
                    try { multicast.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group.Address, local)); }
                    catch (SocketException) { }
                }
            }
            catch (SocketException e)
            {
                Log.Info("mdns: port 5353 not available (" + e.SocketErrorCode + "); unicast answers only");
                multicast?.Dispose();
                multicast = null;
            }

            var query = BuildQuery(new[] { Service }, 12);
            var buffer = new byte[9000];
            long start = Clock.Milliseconds, deadline = start + timeoutMs, lastAsk = 0;
            long[] sendAt = { 0, 300, 1000 };
            int sent = 0, received = 0;
            void SendAll(byte[] packet)
            {
                // Out of every IPv4 interface: on a PC the default multicast route may be a VPN or virtual adapter.
                foreach (var local in locals)
                {
                    try
                    {
                        unicast.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                        unicast.SendTo(packet, group);
                    }
                    catch (SocketException) { }
                }
            }
            try
            {
                while (Clock.Milliseconds < deadline && !ct.IsCancellationRequested)
                {
                    long now = Clock.Milliseconds;
                    if (sent < sendAt.Length && now - start >= sendAt[sent])
                    {
                        SendAll(query);
                        sent++;
                    }
                    // Instances named without their SRV record: ask for it (three tries, 400 ms apart), and wait for the
                    // answer a little past the timeout if one was named late.
                    if (now - lastAsk >= 400)
                    {
                        var missing = records.Instances.Keys.Where(i => !records.Srv.ContainsKey(i) && asked.GetValueOrDefault(i) < 3).ToList();
                        if (missing.Count > 0)
                        {
                            foreach (var i in missing) asked[i] = asked.GetValueOrDefault(i) + 1;
                            SendAll(BuildQuery(missing, 33));
                            lastAsk = now;
                            deadline = Math.Max(deadline, Math.Min(now + 600, start + timeoutMs + 1500));
                        }
                    }
                    var ready = new List<Socket> { unicast };
                    if (multicast != null) ready.Add(multicast);
                    Socket.Select(ready, null, null, 50_000);
                    if (ready.Count == 0) { await Task.Yield(); continue; }
                    foreach (var s in ready)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int n;
                        try { n = s.ReceiveFrom(buffer, ref from); }
                        catch (SocketException) { continue; }
                        received++;
                        try
                        {
                            Parse(buffer, n, ((IPEndPoint)from).Address, records);
                        }
                        catch (Exception e)
                        {
                            Log.Warn("mdns: bad response: " + e.Message);
                        }
                    }
                }
            }
            finally
            {
                multicast?.Dispose();
            }

            var hosts = Hosts(records, locals);
            Log.Info($"mdns: {received} packets, {hosts.Count} hosts");
            return hosts;
        }

        static List<DiscoveredHost> Hosts(Records records, List<IPAddress> locals)
        {
            var resolved = new List<DiscoveredHost>();
            var guessed = new List<DiscoveredHost>();
            foreach (var (instance, source) in records.Instances)
            {
                var host = new DiscoveredHost { Name = InstanceLabel(instance), Address = source.ToString(), Port = DefaultPort };
                if (records.Srv.TryGetValue(instance, out var s))
                {
                    host.Port = s.port;
                    host.Address = PickAddress(source, records.A.GetValueOrDefault(s.target), locals).ToString();
                    // One host can be registered under two names: when its name clashes (with itself, after a restart
                    // whose old registration is still alive) the system adds "(1)". The shorter name is the original.
                    var same = resolved.FindIndex(r => r.Address == host.Address && r.Port == host.Port);
                    if (same >= 0)
                    {
                        var keep = host.Name.Length < resolved[same].Name.Length ? host : resolved[same];
                        var drop = keep == host ? resolved[same] : host;
                        Log.Info($"mdns: {drop.Name} at {host.Address}:{host.Port} is {keep.Name} again");
                        resolved[same] = keep;
                        continue;
                    }
                    resolved.Add(host);
                    Log.Info($"mdns: {host.Name} at {host.Address}:{host.Port}");
                }
                else guessed.Add(host);
            }
            foreach (var host in guessed)
            {
                // Without its SRV record the port is a guess. A host that did announce that address and port is the one
                // listening there: the guess would only show it twice, under the wrong name.
                if (resolved.Any(r => r.Address == host.Address && r.Port == host.Port))
                {
                    Log.Info($"mdns: {host.Name} at {host.Address} gave no port; left out ({host.Port} belongs to another host)");
                    continue;
                }
                Log.Info($"mdns: {host.Name} at {host.Address} gave no port; trying {host.Port}");
                resolved.Add(host);
            }
            return resolved;
        }

        static string InstanceLabel(string instance)
        {
            // The instance label may itself hold dots, so cut the service off instead of splitting.
            string suffix = "." + Service;
            return instance.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? instance.Substring(0, instance.Length - suffix.Length)
                                                                                 : instance.Split('.')[0];
        }

        /// <summary>
        /// The responder's own address is reachable (it just answered from it); an A record on another interface (a VPN,
        /// a virtual adapter) may not be. Another address is used only when it is on one of this device's networks.
        /// </summary>
        static IPAddress PickAddress(IPAddress source, List<IPAddress> a, List<IPAddress> locals)
        {
            if (a == null || a.Count == 0 || a.Contains(source)) return source;
            return a.FirstOrDefault(ip => locals.Any(l => SameSubnet24(ip, l))) ?? source;
        }

        static bool SameSubnet24(IPAddress x, IPAddress y)
        {
            var a = x.GetAddressBytes();
            var b = y.GetAddressBytes();
            return a.Length == 4 && b.Length == 4 && a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
        }

        static List<IPAddress> LocalAddresses()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || !nic.SupportsMulticast ||
                        nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) list.Add(ua.Address);
                }
            }
            catch (Exception e)
            {
                Log.Warn("mdns: cannot list interfaces: " + e.Message);
            }
            if (list.Count == 0) list.Add(IPAddress.Any);
            return list;
        }

        /// <summary>A query (id 0, no flags) with one question per name, all of one type, class IN.</summary>
        static byte[] BuildQuery(IReadOnlyCollection<string> names, int type)
        {
            var q = new List<byte> { 0, 0, 0, 0, (byte)(names.Count >> 8), (byte)names.Count, 0, 0, 0, 0, 0, 0 };
            foreach (var name in names)
            {
                AddName(q, name);
                q.AddRange(new byte[] { 0, (byte)type, 0, 1 });
            }
            return q.ToArray();
        }

        static void AddName(List<byte> q, string name)
        {
            // An instance label may hold dots of its own: the service part is split into labels, the rest is one label.
            string suffix = "." + Service;
            var labels = new List<string>();
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.Length > suffix.Length)
            {
                labels.Add(name.Substring(0, name.Length - suffix.Length));
                labels.AddRange(Service.Split('.'));
            }
            else labels.AddRange(name.Split('.'));
            foreach (var label in labels)
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                int n = Math.Min(bytes.Length, 63);
                q.Add((byte)n);
                q.AddRange(bytes.Take(n));
            }
            q.Add(0);
        }

        /// <summary>Adds the PTR, SRV and A records of one packet, whatever its section, to what was gathered so far.</summary>
        static void Parse(byte[] d, int length, IPAddress source, Records records)
        {
            if (length < 12) return;
            int qd = (d[4] << 8) | d[5];
            int count = ((d[6] << 8) | d[7]) + ((d[8] << 8) | d[9]) + ((d[10] << 8) | d[11]);
            int pos = 12;
            for (int i = 0; i < qd && pos < length; i++) { ReadName(d, length, ref pos); pos += 4; }

            for (int i = 0; i < count && pos + 10 <= length; i++)
            {
                string name = ReadName(d, length, ref pos);
                if (pos + 10 > length) break;
                int type = (d[pos] << 8) | d[pos + 1];
                int rdlength = (d[pos + 8] << 8) | d[pos + 9];
                pos += 10;
                int rdata = pos;
                if (rdata + rdlength > length) break;
                if (type == 12 && name.Equals(Service, StringComparison.OrdinalIgnoreCase))
                {
                    int p = rdata;
                    string instance = ReadName(d, length, ref p);
                    if (!records.Instances.ContainsKey(instance)) records.Instances[instance] = source;
                }
                else if (type == 33 && rdlength >= 7)
                {
                    int port = (d[rdata + 4] << 8) | d[rdata + 5];
                    int p = rdata + 6;
                    records.Srv[name] = (ReadName(d, length, ref p), port);
                }
                else if (type == 1 && rdlength == 4)
                {
                    var ip = new IPAddress(new[] { d[rdata], d[rdata + 1], d[rdata + 2], d[rdata + 3] });
                    if (!records.A.TryGetValue(name, out var list)) records.A[name] = list = new List<IPAddress>();
                    if (!list.Contains(ip)) list.Add(ip);
                }
                pos = rdata + rdlength;
            }
        }

        static string ReadName(byte[] d, int length, ref int pos)
        {
            var labels = new List<string>();
            int p = pos;
            bool jumped = false;
            for (int guard = 0; guard < 64 && p < length; guard++)
            {
                int len = d[p];
                if (len == 0) { p++; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    int target = ((len & 0x3F) << 8) | d[p + 1];
                    if (!jumped) pos = p + 2;
                    jumped = true;
                    p = target;
                    continue;
                }
                labels.Add(Encoding.UTF8.GetString(d, p + 1, len));
                p += 1 + len;
            }
            if (!jumped) pos = p;
            return string.Join(".", labels);
        }
    }
}
