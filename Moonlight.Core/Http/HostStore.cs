using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;

namespace Moonlight.Core.Http
{
    public sealed class SavedHost
    {
        public string Address;
        public int HttpPort = 47989;
        public string Name;
        public X509Certificate2 ServerCertificate;
        public string Mac;
        /// <summary>Wake it with Wake-on-LAN by itself when it is opened and does not answer.</summary>
        public bool AutoWake;
        /// <summary>
        /// Apps shown first (moonlight-tv's starred apps) and apps left out of the list, by AppEntry.Key: the UUID on
        /// Apollo/Vibepollo, the id on Sunshine.
        /// </summary>
        public HashSet<string> Favorites = new HashSet<string>(), Hidden = new HashSet<string>();
    }

    /// <summary>Paired hosts, one folder each under data/hosts: address.txt, name.txt, server.crt, and favorites.txt / hidden.txt (app keys).</summary>
    public sealed class HostStore
    {
        readonly string _root;

        public HostStore(string dataFolder)
        {
            _root = Path.Combine(dataFolder, "hosts");
            Directory.CreateDirectory(_root);
        }

        static string Key(string address, int port) => new string($"{address}_{port}".Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '-').ToArray());

        public List<SavedHost> All()
        {
            var list = new List<SavedHost>();
            foreach (var dir in Directory.GetDirectories(_root))
            {
                try
                {
                    var lines = File.ReadAllLines(Path.Combine(dir, "address.txt"));
                    var host = new SavedHost { Address = lines[0], HttpPort = lines.Length > 1 ? int.Parse(lines[1]) : 47989 };
                    var nameFile = Path.Combine(dir, "name.txt");
                    var macFile = Path.Combine(dir, "mac.txt");
                    var certFile = Path.Combine(dir, "server.crt");
                    if (File.Exists(nameFile)) host.Name = File.ReadAllText(nameFile).Trim();
                    if (File.Exists(macFile)) host.Mac = File.ReadAllText(macFile).Trim();
                    host.AutoWake = File.Exists(Path.Combine(dir, "autowake.txt"));
                    host.Favorites = ReadIds(Path.Combine(dir, "favorites.txt"));
                    host.Hidden = ReadIds(Path.Combine(dir, "hidden.txt"));
                    if (File.Exists(certFile)) host.ServerCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(certFile));
                    list.Add(host);
                }
                catch (Exception e)
                {
                    Log.Warn($"hosts: skipping {dir}: {e.Message}");
                }
            }
            return list;
        }

        public SavedHost Find(string address, int port) =>
            All().FirstOrDefault(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase) && h.HttpPort == port);

        public void Save(SavedHost host)
        {
            var dir = Path.Combine(_root, Key(host.Address, host.HttpPort));
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "address.txt"), new[] { host.Address, host.HttpPort.ToString() });
            if (host.Name != null) File.WriteAllText(Path.Combine(dir, "name.txt"), host.Name);
            if (host.Mac != null) File.WriteAllText(Path.Combine(dir, "mac.txt"), host.Mac);
            var autoWake = Path.Combine(dir, "autowake.txt");
            if (host.AutoWake) File.WriteAllText(autoWake, "1");
            else if (File.Exists(autoWake)) File.Delete(autoWake);
            WriteIds(Path.Combine(dir, "favorites.txt"), host.Favorites);
            WriteIds(Path.Combine(dir, "hidden.txt"), host.Hidden);
            if (host.ServerCertificate != null)
                File.WriteAllText(Path.Combine(dir, "server.crt"), new string(System.Security.Cryptography.PemEncoding.Write("CERTIFICATE", host.ServerCertificate.RawData)));
        }

        static HashSet<string> ReadIds(string file)
        {
            var ids = new HashSet<string>();
            if (File.Exists(file))
                foreach (var line in File.ReadAllLines(file))
                    if (line.Trim().Length > 0) ids.Add(line.Trim());
            return ids;
        }

        static void WriteIds(string file, HashSet<string> ids)
        {
            if (ids != null && ids.Count > 0) File.WriteAllLines(file, ids);
            else if (File.Exists(file)) File.Delete(file);
        }

        /// <summary>
        /// Gives a saved PC a new address or port, keeping its pairing, name, Wake-on-LAN address and apps: its folder is
        /// renamed. False when another saved PC already has that address and port.
        /// </summary>
        public bool Move(SavedHost host, string address, int port)
        {
            var from = Path.Combine(_root, Key(host.Address, host.HttpPort));
            var to = Path.Combine(_root, Key(address, port));
            if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && Directory.Exists(to)) return false;
            if (Directory.Exists(from) && !string.Equals(from, to, StringComparison.Ordinal)) Directory.Move(from, to);
            host.Address = address;
            host.HttpPort = port;
            Save(host);
            return true;
        }

        public void Remove(SavedHost host)
        {
            var dir = Path.Combine(_root, Key(host.Address, host.HttpPort));
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
