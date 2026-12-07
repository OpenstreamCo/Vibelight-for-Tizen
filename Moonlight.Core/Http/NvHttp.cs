using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Moonlight.Core.Http
{
    public sealed class ServerInfo
    {
        public string HostName;
        public string AppVersion;
        public string GfeVersion;
        public string UniqueId;
        public int HttpsPort = 47984;
        public int HttpPort = 47989;
        public bool Paired;
        public int CurrentGame;
        public string State;
        public int ServerCodecModeSupport;
        public string Mac;
        public string LocalIp;

        /// <summary>Sunshine reports a negative fourth version field ("7.1.431.-1").</summary>
        public bool IsSunshine => AppVersion != null && AppVersion.Split('.').Length >= 4 && AppVersion.Split('.')[3].StartsWith("-");
        /// <summary>
        /// Apollo and Vibepollo (Sunshine forks): this client's permissions, which they give in serverinfo over HTTPS
        /// (crypto::PERM). Null for Sunshine and GameStream, which have none. A newly paired client gets only "list" and
        /// "view": launching apps and every kind of input are granted in the host's Web UI (Client Management).
        /// </summary>
        public int? Permission;
        const int PermController = 0x100, PermMouse = 0x800, PermKeyboard = 0x1000, PermLaunch = 0x4000000;
        /// <summary>Sunshine, or Apollo/Vibepollo (they send permissions), or GameStream.</summary>
        public string HostKind => Permission.HasValue ? "Apollo/Vibepollo" : IsSunshine ? "Sunshine" : "GameStream";
        public bool MayLaunch => Permission is not int p || (p & PermLaunch) != 0;
        /// <summary>The inputs the host does not take from this client ("gamepads, keyboard"), or null.</summary>
        public string MissingInputs()
        {
            if (Permission is not int p) return null;
            var missing = new List<string>();
            if ((p & PermController) == 0) missing.Add("gamepads");
            if ((p & PermKeyboard) == 0) missing.Add("keyboard");
            if ((p & PermMouse) == 0) missing.Add("mouse");
            return missing.Count == 0 ? null : string.Join(", ", missing);
        }

        public int[] AppVersionQuad
        {
            get
            {
                var parts = (AppVersion ?? "0.0.0.0").Split('.');
                var quad = new int[4];
                for (int i = 0; i < 4 && i < parts.Length; i++) int.TryParse(parts[i], out quad[i]);
                return quad;
            }
        }
    }

    public sealed class AppEntry
    {
        public int Id;
        public string Title;
        public bool HdrSupported;
        /// <summary>Apollo/Vibepollo name apps by UUID too (empty or absent on Sunshine); sent with launch as Artemis does.</summary>
        public string Uuid;
        /// <summary>What the app is remembered by (favorites, hidden, box art): its UUID where the host has one, else its id.</summary>
        public string Key => string.IsNullOrEmpty(Uuid) ? Id.ToString() : Uuid;
        public override string ToString() => $"{Id} {Title}";
    }

    public sealed class GameStreamException : Exception
    {
        public int StatusCode { get; }
        public GameStreamException(int status, string message) : base(message) { StatusCode = status; }
    }

    /// <summary>The host's HTTP(S) API: serverinfo, pairing, app list, launch, resume and cancel.</summary>
    public sealed class NvHttp : IDisposable
    {
        public string Address { get; }
        public int HttpPort { get; }
        public int HttpsPort { get; private set; } = 47984;
        public ClientIdentity Identity { get; }
        /// <summary>The host certificate saved at pairing; HTTPS requests only trust that one.</summary>
        public X509Certificate2 PinnedServerCertificate { get; set; }

        readonly HttpClient _http;
        HttpClient _https;

        public NvHttp(string address, ClientIdentity identity, int httpPort = 47989)
        {
            Address = address;
            Identity = identity;
            HttpPort = httpPort;
            HttpsPort = httpPort - 5;
            _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        }

        HttpClient Https
        {
            get
            {
                if (_https != null) return _https;
                var ssl = new System.Net.Security.SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { Identity.Certificate },
                    LocalCertificateSelectionCallback = (sender, host, local, remote, issuers) => Identity.Certificate,
                    RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                        PinnedServerCertificate == null || (cert != null && cert.GetRawCertData().AsSpan().SequenceEqual(PinnedServerCertificate.RawData)),
                };
                // Sunshine's OpenSSL server fails resumed TLS sessions when it asks for a client certificate
                // ("internal error" on every other connection with Windows SChannel). AllowTlsResume exists from .NET 8.
                typeof(System.Net.Security.SslClientAuthenticationOptions).GetProperty("AllowTlsResume")?.SetValue(ssl, false);
                var handler = new SocketsHttpHandler { SslOptions = ssl, PooledConnectionLifetime = TimeSpan.FromMinutes(1) };
                _https = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                return _https;
            }
        }

        /// <summary>Drops the HTTPS client (and its TLS state): needed after pairing, when the host starts trusting our certificate.</summary>
        public void ResetHttps()
        {
            _https?.Dispose();
            _https = null;
        }

        /// <summary>
        /// The address for URLs: IPv6 in brackets, with the TV's interface added to a link-local one (see LocalNetwork).
        /// </summary>
        string Host
        {
            get
            {
                string a = LocalNetwork.WithScope(Address.Trim('[', ']'));
                return a.Contains(':') ? $"[{a}]" : a;
            }
        }

        /// <summary>
        /// A GET. With a link-local address the Host header leaves the interface out: .NET 6 (the TV's) would send
        /// "[fe80::1%3]:47989", which means nothing to the PC.
        /// </summary>
        Task<HttpResponseMessage> SendGet(HttpClient client, string url, CancellationToken ct)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (request.RequestUri.HostNameType == UriHostNameType.IPv6 && request.RequestUri.IdnHost.Contains('%'))
                request.Headers.Host = $"{LocalNetwork.ForUrl(Address.Trim('[', ']'))}:{request.RequestUri.Port}";
            return client.SendAsync(request, ct);
        }

        internal async Task<XElement> GetAsync(bool https, string command, string query, CancellationToken ct, int timeoutMs = 10000)
        {
            string url = https
                ? $"https://{Host}:{HttpsPort}/{command}?uniqueid={Identity.UniqueId}&uuid={Guid.NewGuid():N}"
                : $"http://{Host}:{HttpPort}/{command}?uniqueid={Identity.UniqueId}&uuid={Guid.NewGuid():N}";
            if (!string.IsNullOrEmpty(query)) url += "&" + query;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeoutMs > 0) cts.CancelAfter(timeoutMs);
            HttpResponseMessage response;
            try
            {
                response = await SendGet(https ? Https : _http, url, cts.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (https && e.InnerException is System.Security.Authentication.AuthenticationException)
            {
                // One retry on a fresh TLS handshake (see AllowTlsResume above).
                response = await SendGet(Https, url, cts.Token).ConfigureAwait(false);
            }
            using var disposeResponse = response;
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
                throw new GameStreamException((int)response.StatusCode, $"{command}: HTTP {(int)response.StatusCode}");
            var root = XDocument.Parse(body).Root;
            int status = (int?)root.Attribute("status_code") ?? 200;
            if (status != 200)
                throw new GameStreamException(status, $"{command}: {(string)root.Attribute("status_message") ?? "status " + status}");
            return root;
        }

        static string Text(XElement root, string name) => root.Element(name)?.Value;
        static int Int(XElement root, string name, int fallback = 0) => int.TryParse(Text(root, name), out var v) ? v : fallback;

        /// <summary>serverinfo over HTTPS when paired (only then is PairStatus meaningful), falling back to HTTP.</summary>
        public async Task<ServerInfo> GetServerInfoAsync(CancellationToken ct = default)
        {
            XElement root;
            bool viaHttps = false;
            try
            {
                root = await GetAsync(false, "serverinfo", null, ct).ConfigureAwait(false);
            }
            catch (GameStreamException e) when (e.StatusCode == 401)
            {
                root = null;
            }
            if (root != null)
            {
                HttpsPort = Int(root, "HttpsPort", HttpsPort);
            }
            try
            {
                var secure = await GetAsync(true, "serverinfo", null, ct).ConfigureAwait(false);
                root = secure;
                viaHttps = true;
            }
            catch (Exception e) when (root != null && !(e is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Not paired yet (the host rejects our certificate) or HTTPS unreachable: HTTP is enough.
            }
            if (root == null) throw new GameStreamException(401, "serverinfo: host rejected the request");

            var info = new ServerInfo
            {
                HostName = Text(root, "hostname"),
                AppVersion = Text(root, "appversion"),
                GfeVersion = Text(root, "GfeVersion"),
                UniqueId = Text(root, "uniqueid"),
                HttpsPort = Int(root, "HttpsPort", HttpsPort),
                HttpPort = Int(root, "ExternalPort", HttpPort),
                Paired = viaHttps && Int(root, "PairStatus") == 1,
                CurrentGame = Int(root, "currentgame"),
                State = Text(root, "state"),
                ServerCodecModeSupport = Int(root, "ServerCodecModeSupport"),
                Mac = Text(root, "mac"),
                LocalIp = Text(root, "LocalIP"),
                Permission = viaHttps && uint.TryParse(Text(root, "Permission"), out var perm) ? (int)perm : (int?)null,
            };
            HttpsPort = info.HttpsPort;
            return info;
        }

        public async Task<List<AppEntry>> GetAppListAsync(CancellationToken ct = default)
        {
            var root = await GetAsync(true, "applist", null, ct).ConfigureAwait(false);
            return root.Elements("App").Select(a => new AppEntry
            {
                Id = int.TryParse(a.Element("ID")?.Value, out var id) ? id : 0,
                Title = CleanTitle(a.Element("AppTitle")?.Value),
                HdrSupported = a.Element("IsHdrSupported")?.Value == "1",
                Uuid = a.Element("UUID")?.Value,
            }).ToList();
        }

        /// <summary>
        /// The title without the zero-width characters Apollo/Vibepollo put in front with their "legacy ordering" (an index
        /// in U+200B/U+200C, for clients that sort by name): they would be the tile's initial and spoil sorting by name.
        /// </summary>
        static string CleanTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return "?";
            var clean = new string(title.Where(c => c != '\u200B' && c != '\u200C' && c != '\u200D' && c != '\u2060' && c != '\uFEFF').ToArray()).Trim();
            return clean.Length > 0 ? clean : "?";
        }

        /// <summary>Starts (or resumes) the app; returns the RTSP session URL. appUuid: Apollo/Vibepollo's id of the app.</summary>
        public async Task<string> LaunchAsync(int appId, StreamConfig config, bool resume, CancellationToken ct = default, string appUuid = null)
        {
            string query =
                (string.IsNullOrEmpty(appUuid) ? "" : "appuuid=" + Uri.EscapeDataString(appUuid) + "&") +
                $"appid={appId}&mode={config.Width}x{config.Height}x{config.Fps}&additionalStates=1&sops={(config.OptimizeGameSettings ? 1 : 0)}" +
                $"&rikey={Hex.Encode(config.RemoteInputAesKey)}&rikeyid={config.RemoteInputKeyId}" +
                $"&localAudioPlayMode={(config.PlayAudioOnHost ? 1 : 0)}&surroundAudioInfo={(0x3 << 16) | 2}" +
                "&remoteControllersBitmap=1&gcmap=1&gcpersist=0";
            // Extras of some hosts, only when turned on in the settings: continuous audio (Vibepollo, the OpenStreamMS
            // Sunshine), and the virtual display as Artemis asks for it (Apollo, Vibepollo).
            if (config.ContinuousAudio) query += "&continuousAudio=1";
            if (config.VirtualDisplay.HasValue) query += "&virtualDisplay=" + (config.VirtualDisplay.Value ? 1 : 0);
            if (config.ScaleFactor != 100) query += "&scaleFactor=" + config.ScaleFactor;
            // As moonlight-common-c: the HDR request and an empty description of the client's display.
            if (config.Hdr)
                query += "&hdrMode=1&clientHdrCapVersion=0&clientHdrCapSupportedFlagsInUint32=0" +
                         "&clientHdrCapMetaDataId=NV_STATIC_METADATA_TYPE_1&clientHdrCapDisplayData=0x0x0x0x0x0x0x0x0x0x0";
            var root = await GetAsync(true, resume ? "resume" : "launch", query, ct, 60000).ConfigureAwait(false);
            string url = Text(root, "sessionUrl0");
            int ok = Int(root, resume ? "resume" : "gamesession");
            if (ok == 0) throw new GameStreamException(500, (resume ? "resume" : "launch") + " refused by the host");
            return url;
        }

        /// <summary>The app's box art (Sunshine's appasset, usually a PNG), or null when the host has none.</summary>
        public async Task<byte[]> GetBoxArtAsync(int appId, CancellationToken ct = default)
        {
            string url = $"https://{Host}:{HttpsPort}/appasset?uniqueid={Identity.UniqueId}&uuid={Guid.NewGuid():N}&appid={appId}&AssetType=2&AssetIdx=0";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(10000);
            using var response = await SendGet(Https, url, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            bool png = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            bool jpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;
            return png || jpeg ? bytes : null;   // an error comes back as XML
        }

        /// <summary>
        /// Vibepollo: whether the host can change the bitrate of a running stream. It says so in /api/abr/capabilities
        /// ("runtime_bitrate"); other hosts answer 404.
        /// </summary>
        public async Task<bool> SupportsRuntimeBitrateAsync(CancellationToken ct = default)
        {
            string url = $"https://{Host}:{HttpsPort}/api/abr/capabilities?uniqueid={Identity.UniqueId}&uuid={Guid.NewGuid():N}";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(5000);
            using var response = await SendGet(Https, url, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return body.Contains("\"runtime_bitrate\"");
        }

        /// <summary>
        /// Vibepollo: changes the bitrate of this client's running stream without restarting it (/bitrate). Returns the
        /// bitrate the host applied, which it clamps to its own maximum.
        /// </summary>
        public async Task<int> SetBitrateAsync(int kbps, CancellationToken ct = default)
        {
            var root = await GetAsync(true, "bitrate", "bitrate=" + kbps, ct, 5000).ConfigureAwait(false);
            return Int(root, "bitrate", kbps);
        }

        public async Task CancelAsync(CancellationToken ct = default)
        {
            await GetAsync(true, "cancel", null, ct).ConfigureAwait(false);
        }

        public async Task UnpairAsync(CancellationToken ct = default)
        {
            try { await GetAsync(false, "unpair", null, ct).ConfigureAwait(false); } catch { }
        }

        public void Dispose()
        {
            _http.Dispose();
            _https?.Dispose();
        }
    }
}
