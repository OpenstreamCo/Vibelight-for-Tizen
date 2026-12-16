using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core.Http;

namespace Moonlight.Core.Rtsp
{
    /// <summary>What the RTSP handshake negotiated: ports, ping payloads, control connect data and features.</summary>
    public sealed class RtspSession
    {
        public int AudioPort = 48000;
        public int VideoPort = 47998;
        public int ControlPort = 47999;
        public byte[] AudioPingPayload;   // 16 bytes, or null for the legacy "PING"
        public byte[] VideoPingPayload;
        public uint ControlConnectData;
        public bool HostSupportsHevc;
        public bool HostSupportsAv1;
        /// <summary>The host takes reference frame invalidation requests (x-nv-video[0].refPicInvalidation in DESCRIBE).</summary>
        public bool HostSupportsRfi;
        /// <summary>Reference frame invalidation is on for this stream: the host offers it and the client asked for it.</summary>
        public bool ReferenceFrameInvalidation;
        public uint EncryptionSupported;
        public uint EncryptionRequested;
        public uint EncryptionEnabled;
        public string Describe;
    }

    /// <summary>
    /// GameStream's RTSP handshake over TCP (one connection per request), port of moonlight-common-c's
    /// RtspConnection.c for Sunshine (appversion 7.1.431+). Encrypted RTSP (rtspenc://) is not supported:
    /// /launch is called without corever so the host answers with plain rtsp://.
    /// </summary>
    public sealed class RtspClient
    {
        public const uint SsEncControlV2 = 0x01, SsEncVideo = 0x02, SsEncAudio = 0x04;

        // The host's address as its session URL says it, for the request texts; where to connect is the address the
        // client reached the host at (moonlight-common-c's RemoteAddr), which keeps the TV's interface of an IPv6
        // link-local address ("fe80::1%3") that a URL drops.
        readonly string _host;
        readonly string _connect;
        readonly int _port;
        readonly string _url;
        int _cseq = 1;
        string _sessionId;

        /// <summary>address: the host's address as the client reached it (the session URL only gives the port).</summary>
        public RtspClient(string sessionUrl, string address)
        {
            if (sessionUrl == null || sessionUrl.StartsWith("rtspenc://", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Encrypted RTSP is not supported");
            var uri = new Uri(sessionUrl.Replace("rtspru://", "rtsp://"));
            _host = string.IsNullOrEmpty(uri.Host) ? LocalNetwork.WithoutScope(address) : uri.Host.Trim('[', ']');
            _connect = string.IsNullOrEmpty(address) ? _host : address;
            _port = uri.Port > 0 ? uri.Port : 48010;
            _url = $"rtsp://{(_host.Contains(':') ? "[" + _host + "]" : _host)}:{_port}";
        }

        sealed class Response
        {
            public int Status;
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body = "";
            public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
        }

        async Task<Response> TransactAsync(string method, string target, IList<(string, string)> extra, string body, CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(target).Append(" RTSP/1.0\r\n");
            sb.Append("CSeq: ").Append(_cseq++).Append("\r\n");
            sb.Append("X-GS-ClientVersion: 14\r\n");
            sb.Append("Host: ").Append(_host).Append("\r\n");
            if (extra != null) foreach (var (k, v) in extra) sb.Append(k).Append(": ").Append(v).Append("\r\n");
            sb.Append("\r\n");
            if (body != null) sb.Append(body);
            var request = Encoding.ASCII.GetBytes(sb.ToString());

            using var tcp = new TcpClient(_connect.Contains(':') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork) { NoDelay = true };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(10000);
            await tcp.ConnectAsync(_connect, _port, cts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await stream.WriteAsync(request, cts.Token).ConfigureAwait(false);

            // Read until the host closes the connection or the advertised body is complete.
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                int n = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                buffer.Write(chunk, 0, n);
                if (IsComplete(buffer.GetBuffer(), (int)buffer.Length)) break;
            }
            var text = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var response = Parse(text);
            Log.Info($"rtsp: {method} {target} -> {response.Status}");
            if (response.Status != 200) throw new IOException($"RTSP {method} {target} failed: {response.Status}");
            return response;
        }

        static bool IsComplete(byte[] data, int length)
        {
            var text = Encoding.ASCII.GetString(data, 0, length);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) return false;
            foreach (var line in text.Substring(0, end).Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    return length - (end + 4) >= int.Parse(line.Substring(15).Trim(), CultureInfo.InvariantCulture);
            }
            return false;   // no Content-Length: the host closes the connection after the body (as moonlight-common-c expects)
        }

        static Response Parse(string text)
        {
            var response = new Response();
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            string head = end >= 0 ? text.Substring(0, end) : text;
            response.Body = end >= 0 ? text.Substring(end + 4) : "";
            var lines = head.Split("\r\n");
            var status = lines[0].Split(' ');
            if (status.Length < 2 || !int.TryParse(status[1], out response.Status)) throw new IOException("Bad RTSP response: " + lines[0]);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) response.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }
            return response;
        }

        const string IfModifiedSince = "Thu, 01 Jan 1970 00:00:00 GMT";

        public async Task<RtspSession> HandshakeAsync(StreamConfig config, CancellationToken ct)
        {
            var session = new RtspSession();
            await TransactAsync("OPTIONS", _url, null, null, ct).ConfigureAwait(false);

            var describe = await TransactAsync("DESCRIBE", _url,
                new[] { ("Accept", "application/sdp"), ("If-Modified-Since", IfModifiedSince) }, null, ct).ConfigureAwait(false);
            session.Describe = describe.Body;
            session.HostSupportsHevc = describe.Body.Contains("sprop-parameter-sets=AAAAAU");
            session.HostSupportsAv1 = describe.Body.Contains("AV1/90000");   // Sunshine offers it only when its encoder can
            session.HostSupportsRfi = describe.Body.Contains("x-nv-video[0].refPicInvalidation");   // as moonlight-common-c checks it
            session.ReferenceFrameInvalidation = session.HostSupportsRfi && config.ReferenceFrameInvalidation;
            session.EncryptionSupported = SdpUInt(describe.Body, "x-ss-general.encryptionSupported");
            session.EncryptionRequested = SdpUInt(describe.Body, "x-ss-general.encryptionRequested");
            if ((session.EncryptionRequested & (SsEncVideo | SsEncAudio)) != 0)
                throw new NotSupportedException("The host requires video/audio encryption; set it to 'never' for the LAN in Sunshine");
            session.EncryptionEnabled = session.EncryptionSupported & SsEncControlV2;
            if (session.EncryptionEnabled == 0)
                Log.Warn("rtsp: host does not offer control stream encryption V2; DESCRIBE:\n" + describe.Body);

            // SETUP audio, video, control: each answer carries the stream's port and ping payload.
            var audio = await Setup("streamid=audio/0/0", ct).ConfigureAwait(false);
            var sessionHeader = audio.Header("Session") ?? throw new IOException("RTSP SETUP audio: no Session");
            _sessionId = sessionHeader.Split(';')[0].Trim();
            session.AudioPort = ServerPort(audio, 48000);
            session.AudioPingPayload = PingPayload(audio);

            var video = await Setup("streamid=video/0/0", ct).ConfigureAwait(false);
            session.VideoPort = ServerPort(video, 47998);
            session.VideoPingPayload = PingPayload(video);

            var control = await Setup("streamid=control/13/0", ct).ConfigureAwait(false);
            session.ControlPort = ServerPort(control, 47999);
            var connectData = control.Header("X-SS-Connect-Data");
            if (connectData != null) session.ControlConnectData = ParseUInt(connectData);

            if (config.Codec == VideoCodec.Av1 && !session.HostSupportsAv1)
            {
                config.Codec = session.HostSupportsHevc ? VideoCodec.Hevc : VideoCodec.H264;
                Log.Warn("rtsp: host does not offer AV1 (its GPU or Sunshine cannot encode it); falling back to " + config.Codec);
            }
            if (config.Codec == VideoCodec.Hevc && !session.HostSupportsHevc)
            {
                Log.Warn("rtsp: host does not offer HEVC; falling back to H.264");
                config.Codec = VideoCodec.H264;
            }
            if (config.Hdr && config.Codec == VideoCodec.H264)
            {
                Log.Info("rtsp: HDR off with H.264");
                config.Hdr = false;
                config.ColorSpace = 1;
            }

            string sdp = BuildSdp(config, session);
            await TransactAsync("ANNOUNCE", "streamid=control/13/0",
                new[] { ("Session", _sessionId), ("Content-type", "application/sdp"), ("Content-length", Encoding.ASCII.GetByteCount(sdp).ToString(CultureInfo.InvariantCulture)) },
                sdp, ct).ConfigureAwait(false);

            await TransactAsync("PLAY", "/", new[] { ("Session", _sessionId) }, null, ct).ConfigureAwait(false);
            return session;
        }

        Task<Response> Setup(string target, CancellationToken ct)
        {
            var headers = new List<(string, string)>();
            if (_sessionId != null) headers.Add(("Session", _sessionId));
            headers.Add(("Transport", "unicast;X-GS-ClientPort=50000-50001"));
            headers.Add(("If-Modified-Since", IfModifiedSince));
            return TransactAsync("SETUP", target, headers, null, ct);
        }

        static int ServerPort(Response r, int fallback)
        {
            var transport = r.Header("Transport");
            if (transport == null) return fallback;
            int i = transport.IndexOf("server_port=", StringComparison.Ordinal);
            if (i < 0) return fallback;
            var digits = new StringBuilder();
            for (int j = i + 12; j < transport.Length && char.IsDigit(transport[j]); j++) digits.Append(transport[j]);
            return int.TryParse(digits.ToString(), out var p) ? p : fallback;
        }

        static byte[] PingPayload(Response r)
        {
            var p = r.Header("X-SS-Ping-Payload");
            return p != null && p.Length == 16 ? Encoding.ASCII.GetBytes(p) : null;
        }

        static uint ParseUInt(string s)
        {
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return uint.Parse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return uint.Parse(s, CultureInfo.InvariantCulture);
        }

        static uint SdpUInt(string sdp, string name)
        {
            foreach (var raw in sdp.Split('\n'))
            {
                var line = raw.Trim();
                string prefix = "a=" + name + ":";
                if (line.StartsWith(prefix, StringComparison.Ordinal) && uint.TryParse(line.Substring(prefix.Length).Trim(), out var v)) return v;
            }
            return 0;
        }

        string BuildSdp(StreamConfig c, RtspSession s)
        {
            var a = new List<(string, string)>();
            void Add(string name, object value) => a.Add((name, Convert.ToString(value, CultureInfo.InvariantCulture)));

            // Moonlight feature flags: FEC status (1) is only useful when we report it, so we only offer SESSION_ID_V1.
            Add("x-ml-general.featureFlags", 0x2);
            Add("x-ss-general.encryptionEnabled", s.EncryptionEnabled);
            Add("x-ss-video[0].chromaSamplingType", 0);
            Add("x-nv-video[0].clientViewportWd", c.Width);
            Add("x-nv-video[0].clientViewportHt", c.Height);
            Add("x-nv-video[0].maxFPS", c.Fps);
            Add("x-nv-video[0].packetSize", c.PacketSize);
            Add("x-nv-video[0].rateControlMode", 4);
            Add("x-nv-video[0].timeoutLengthMs", 7000);
            Add("x-nv-video[0].framesWithInvalidRefThreshold", 0);
            int bitrate = Math.Min(c.BitrateKbps, 100000);
            Add("x-nv-video[0].initialBitrateKbps", bitrate);
            Add("x-nv-video[0].initialPeakBitrateKbps", bitrate);
            Add("x-nv-vqos[0].bw.minimumBitrateKbps", bitrate);
            Add("x-nv-vqos[0].bw.maximumBitrateKbps", c.BitrateKbps);
            Add("x-ml-video.configuredBitrateKbps", c.BitrateKbps);
            Add("x-nv-vqos[0].fec.enable", 1);
            Add("x-nv-vqos[0].videoQualityScoreUpdateTime", 5000);
            Add("x-nv-vqos[0].qosTrafficType", 5);
            Add("x-nv-aqos.qosTrafficType", 4);
            Add("x-nv-general.featureFlags", 0x07 | 0x80);   // NVFF_BASE | NVFF_RI_ENCRYPTION
            Add("x-nv-general.useReliableUdp", 13);
            Add("x-nv-vqos[0].fec.minRequiredFecPackets", 2);
            Add("x-nv-vqos[0].bllFec.enable", 0);
            Add("x-nv-vqos[0].drc.enable", 0);
            Add("x-nv-general.enableRecoveryMode", 0);
            Add("x-nv-video[0].videoEncoderSlicesPerFrame", 1);
            Add("x-nv-clientSupportHevc", c.Codec == VideoCodec.Hevc ? 1 : 0);
            Add("x-nv-vqos[0].bitStreamFormat", c.Codec == VideoCodec.Av1 ? 2 : c.Codec == VideoCodec.Hevc ? 1 : 0);
            Add("x-nv-video[0].dynamicRangeMode", c.Hdr ? 1 : 0);
            // 0 lets the host pick (Sunshine keeps 5 for H.264 and HEVC, 8 for AV1), so a frame after a loss can refer to
            // an older one: moonlight-common-c sends it when its decoder takes invalidation. 1 keeps every other host and
            // the setting turned off as they were.
            Add("x-nv-video[0].maxNumReferenceFrames", s.ReferenceFrameInvalidation ? 0 : 1);
            Add("x-nv-video[0].clientRefreshRateX100", c.Fps * 100);
            Add("x-nv-audio.surround.numChannels", 2);
            Add("x-nv-audio.surround.channelMask", 3);
            Add("x-nv-audio.surround.enable", 0);
            Add("x-nv-audio.surround.AudioQuality", 0);
            Add("x-nv-aqos.packetDuration", 5);
            Add("x-nv-video[0].encoderCscMode", (c.ColorSpace << 1) | c.ColorRange);

            var sb = new StringBuilder();
            bool v6 = _connect.Contains(':');
            sb.Append("v=0\r\n");
            sb.Append($"o=android 0 14 IN {(v6 ? "IPv6" : "IPv4")} {LocalNetwork.WithoutScope(_connect)}\r\n");
            sb.Append("s=NVIDIA Streaming Client\r\n");
            foreach (var (name, value) in a) sb.Append("a=").Append(name).Append(':').Append(value).Append(" \r\n");
            sb.Append("t=0 0\r\n");
            sb.Append($"m=video {s.VideoPort}  \r\n");
            return sb.ToString();
        }
    }
}
