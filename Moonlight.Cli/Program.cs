using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core;
using Moonlight.Core.Http;
using Moonlight.Core.Video;
using Moonlight.Core.Input;
using System.Runtime.InteropServices;

namespace Moonlight.Cli
{
    static class Program
    {
        static string _data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "moonlight-tpk-cli");

        static async Task<int> Main(string[] args)
        {
            var positional = new List<string>();
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--"))
                {
                    string key = args[i].Substring(2);
                    bool flag = i + 1 >= args.Length || args[i + 1].StartsWith("--");
                    options[key] = flag ? "1" : args[++i];
                }
                else positional.Add(args[i]);
            }
            if (options.TryGetValue("data", out var data)) _data = data;
            if (positional.Count == 0)
            {
                Console.WriteLine("usage: moonlight-cli selftest | info|pair|apps|quit <host[:port]> | stream <host[:port]> --app <id|name> [--seconds 20]");
                Console.WriteLine("       [--width 1920 --height 1080 --fps 60 --bitrate 20000 --codec h264|hevc|av1] [--out v.h264|v.obu] [--wav a.wav] [--fec-validate] [--drop percent] [--no-rfi] [--quit]");
                return 2;
            }
            try
            {
                switch (positional[0])
                {
                    case "selftest": return SelfTest();
                    case "controlstress": return ControlCipher(Int(options, "seconds", 10)) ? 0 : 1;
                    case "sps": return Sps(positional[1]);
                    case "pads": return Pads(Int(options, "seconds", 5));
                    case "tvcheck": return TvCheck();
                    case "discover":
                        foreach (var h in await MdnsBrowser.BrowseAsync(3000)) Console.WriteLine(h);
                        return 0;
                    case "info": return await Info(positional[1]);
                    case "pair": return await Pair(positional[1], options);
                    case "apps": return await Apps(positional[1]);
                    case "quit": return await Quit(positional[1]);
                    case "stream": return await Stream(positional[1], options);
                    default: Console.WriteLine("unknown command"); return 2;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("ERROR: " + e.Message);
                Log.Error(e.ToString());
                return 1;
            }
        }

        static (string address, int port) ParseHost(string s)
        {
            int colon = s.LastIndexOf(':');
            if (colon > 0 && !s.EndsWith("]") && s.IndexOf(':') == colon) return (s.Substring(0, colon), int.Parse(s.Substring(colon + 1)));
            return (s, 47989);
        }

        static NvHttp Connect(string hostArg, out SavedHost saved, out HostStore store)
        {
            var (address, port) = ParseHost(hostArg);
            var identity = ClientIdentity.LoadOrCreate(Path.Combine(_data, "identity"));
            store = new HostStore(_data);
            saved = store.Find(address, port) ?? new SavedHost { Address = address, HttpPort = port };
            return new NvHttp(address, identity, port) { PinnedServerCertificate = saved.ServerCertificate };
        }

        static async Task<int> Info(string host)
        {
            using var http = Connect(host, out _, out _);
            var info = await http.GetServerInfoAsync();
            Console.WriteLine($"name {info.HostName}, appversion {info.AppVersion} (Sunshine: {info.IsSunshine}), GFE {info.GfeVersion}");
            Console.WriteLine($"paired {info.Paired}, current game {info.CurrentGame}, state {info.State}, codecs 0x{info.ServerCodecModeSupport:x}, https {info.HttpsPort}");
            if (info.Paired)
            {
                try { Console.WriteLine("live bitrate (Vibepollo /bitrate): " + (await http.SupportsRuntimeBitrateAsync() ? "yes" : "no")); }
                catch (Exception e) { Console.WriteLine("live bitrate: " + e.Message); }
            }
            return 0;
        }

        static async Task<int> Pair(string host, Dictionary<string, string> o)
        {
            using var http = Connect(host, out var saved, out var store);
            http.PinnedServerCertificate = null;
            var info = await http.GetServerInfoAsync();
            string pin = o.TryGetValue("pin", out var p) ? p : Pairing.NewPin();
            Console.WriteLine($"PIN {pin}: enter it in {info.HostName}'s web UI (PIN tab)");
            var cert = await Pairing.PairAsync(http, pin, o.TryGetValue("name", out var n) ? n : "moonlight-tpk-cli", CancellationToken.None);
            saved.ServerCertificate = cert;
            saved.Name = info.HostName;
            saved.Mac = info.Mac;
            store.Save(saved);
            http.PinnedServerCertificate = cert;
            var after = await http.GetServerInfoAsync();
            Console.WriteLine($"paired: {after.Paired}");
            return after.Paired ? 0 : 1;
        }

        static async Task<int> Apps(string host)
        {
            using var http = Connect(host, out _, out _);
            foreach (var app in await http.GetAppListAsync()) Console.WriteLine($"{app.Id}\t{app.Title}");
            return 0;
        }

        static async Task<int> Quit(string host)
        {
            using var http = Connect(host, out _, out _);
            await http.CancelAsync();
            Console.WriteLine("quit sent");
            return 0;
        }

        static async Task<int> Stream(string host, Dictionary<string, string> o)
        {
            using var http = Connect(host, out _, out _);
            var apps = await http.GetAppListAsync();
            string appArg = o.TryGetValue("app", out var a) ? a : "Desktop";
            var app = apps.FirstOrDefault(x => x.Id.ToString() == appArg) ?? apps.FirstOrDefault(x => x.Title.Equals(appArg, StringComparison.OrdinalIgnoreCase))
                      ?? throw new Exception("app not found: " + appArg);

            var config = new StreamConfig
            {
                Width = Int(o, "width", 1920),
                Height = Int(o, "height", 1080),
                Fps = Int(o, "fps", 60),
                BitrateKbps = Int(o, "bitrate", 20000),
                PacketSize = Int(o, "packet-size", 1392),
                Codec = !o.TryGetValue("codec", out var c) ? VideoCodec.H264 :
                        c.Equals("hevc", StringComparison.OrdinalIgnoreCase) ? VideoCodec.Hevc :
                        c.Equals("av1", StringComparison.OrdinalIgnoreCase) ? VideoCodec.Av1 : VideoCodec.H264,
                ReferenceFrameInvalidation = !o.ContainsKey("no-rfi"),
            };
            int seconds = Int(o, "seconds", 20);
            using var session = new StreamSession(http, config) { FecValidation = o.ContainsKey("fec-validate"), DropPercent = Int(o, "drop", 0) };

            FileStream video = o.TryGetValue("out", out var outPath) ? File.Create(outPath) : null;
            FileStream wav = o.TryGetValue("wav", out var wavPath) ? File.Create(wavPath) : null;
            if (wav != null) wav.Write(new byte[44]);
            long audioBytes = 0, frames = 0, idrFrames = 0, bytes = 0;
            long firstFrameMs = 0;
            var gaps = new List<double>();
            long lastFrameUs = 0;
            object fileLock = new object();
            var ended = new TaskCompletionSource<string>();

            session.FrameReady += f =>
            {
                lock (fileLock)
                {
                    if (frames == 0)
                    {
                        firstFrameMs = Clock.Milliseconds;
                        Console.WriteLine($"first frame {f.FrameIndex}: IDR {f.IsIdr}, {f.Length} bytes, NAL types {NalTypes(f.Data, f.Length, config.Codec)}");
                    }
                    frames++;
                    if (f.IsIdr) idrFrames++;
                    bytes += f.Length;
                    if (lastFrameUs != 0) gaps.Add((f.ReceiveTimeUs - lastFrameUs) / 1000.0);
                    lastFrameUs = f.ReceiveTimeUs;
                    video?.Write(f.Data, 0, f.Length);
                }
            };
            session.AudioSamples += (pcm, n) =>
            {
                if (wav == null) return;
                var buf = new byte[n * 2];
                Buffer.BlockCopy(pcm, 0, buf, 0, buf.Length);
                lock (fileLock) { wav.Write(buf); audioBytes += buf.Length; }
            };
            session.Ended += reason => ended.TrySetResult(reason);

            long t0 = Clock.Milliseconds;
            await session.StartAsync(app.Id, CancellationToken.None, app.Uuid);
            Console.WriteLine($"streaming started in {Clock.Milliseconds - t0} ms");

            var deadline = Clock.Milliseconds + seconds * 1000L;
            long lastFrames = 0, lastBytes = 0;
            while (Clock.Milliseconds < deadline && !ended.Task.IsCompleted)
            {
                await Task.WhenAny(Task.Delay(1000), ended.Task);
                var vs = session.VideoStats;
                var au = session.AudioStats;
                long f, b;
                lock (fileLock) { f = frames; b = bytes; }
                Console.WriteLine($"fps {f - lastFrames,3}  {(b - lastBytes) * 8 / 1e6,6:0.0} Mbps  frames {f}  lost {vs.FramesLost}  pkts {vs.PacketsReceived}  fec-recovered {vs.PacketsRecovered}  idr-req {vs.IdrRequests}  rfi {vs.Recoveries}/{vs.Invalidations}  rtt {session.ControlRttMs} ms  audio {au.PacketsReceived} (concealed {au.PacketsConcealed}, refused {au.DecodeErrors}, output failed {au.OutputErrors}, not audio {au.IgnoredPackets})" +
                                  (session.FecValidation ? $"  fec-check {vs.FecValidations}/{vs.FecValidationFailures} bad" : ""));
                lastFrames = f;
                lastBytes = b;
            }
            if (ended.Task.IsCompleted) Console.WriteLine("session ended: " + ended.Task.Result);
            await session.StopAsync(o.ContainsKey("quit"));

            lock (fileLock)
            {
                video?.Dispose();
                if (wav != null)
                {
                    WriteWavHeader(wav, audioBytes);
                    wav.Dispose();
                }
            }
            if (gaps.Count > 10)
            {
                gaps.Sort();
                Console.WriteLine($"frame interval ms: median {gaps[gaps.Count / 2]:0.00}, p99 {gaps[(int)(gaps.Count * 0.99)]:0.00}, max {gaps[^1]:0.00}");
            }
            Console.WriteLine($"total: {frames} frames ({idrFrames} IDR), {bytes / 1e6:0.0} MB video, {audioBytes / 4 / 48000.0:0.0} s audio");
            return frames > 0 ? 0 : 1;
        }

        // On the TV: the app's evdev gamepad reader, as it is, for a few seconds; prints what it found and every state.
        static int Pads(int seconds)
        {
            using var pads = new EvdevGamepads();
            pads.Connected += (n, name) => Console.WriteLine($"connected: pad {n + 1} {name}");
            pads.Disconnected += n => Console.WriteLine($"disconnected: pad {n + 1}");
            pads.StateChanged += (n, s) => Console.WriteLine($"pad {n + 1}: {s.Buttons} LS {s.LeftStickX},{s.LeftStickY} RS {s.RightStickX},{s.RightStickY} LT {s.LeftTrigger} RT {s.RightTrigger}");
            pads.Start();
            Thread.Sleep(seconds * 1000);
            Console.WriteLine(pads.Diagnostics);
            return pads.Count > 0 ? 0 : 1;
        }

        // On the TV: the native libraries the app calls, loaded and looked up, without changing anything on the set.
        // The struct sizes come from the player library's own helpers; avoc_set_game_mode is only looked up, not called.
        static int TvCheck()
        {
            bool ok = true;
            void Lib(string name, params string[] symbols)
            {
                if (!NativeLibrary.TryLoad(name, out var handle)) { Console.WriteLine($"{name}: NOT loadable"); ok = false; return; }
                foreach (var s in symbols)
                {
                    bool found = NativeLibrary.TryGetExport(handle, s, out _);
                    if (!found) ok = false;
                    Console.WriteLine($"{name}: {s} {(found ? "found" : "MISSING")}");
                }
            }
            Lib("libesplusplayer.so", "esplusplayer_create", "esplusplayer_set_ecore_display", "esplusplayer_set_video_stream_info",
                "esplusplayer_submit_packet", "esplusplayer_get_playing_time", "esplusplayer_set_ready_to_prepare_cb", "esplusplayer_set_low_latency_mode");
            Lib("libavoc.so", "avoc_set_game_mode");
            Lib("libecore_wl2.so.1", "ecore_wl2_connected_display_get", "ecore_wl2_display_window_find");
            if (NativeLibrary.TryLoad("libesplusplayer.so", out var es) &&
                NativeLibrary.TryGetExport(es, "get_size_of_esplusplayer_es_packet", out var p1) &&
                NativeLibrary.TryGetExport(es, "get_size_of_esplusplayer_video_stream_info", out var p2))
            {
                unsafe
                {
                    int packet = ((delegate* unmanaged[Cdecl]<int>)p1)(), info = ((delegate* unmanaged[Cdecl]<int>)p2)();
                    Console.WriteLine($"struct sizes from the library: es_packet {packet} (app 48 on 32-bit), video_stream_info {info} (app 36)");
                    if (IntPtr.Size == 4 && (packet != 48 || info != 36)) ok = false;
                }
            }
            Console.WriteLine($"process: {IntPtr.Size * 8}-bit, .NET {Environment.Version}");
            return ok ? 0 : 1;
        }

        // Patches the first SPS of an Annex B file and parses the result again: it must now say reorder 0.
        static int Sps(string path)
        {
            var data = File.ReadAllBytes(path);
            int length = Math.Min(data.Length, 4096);
            var head = data.AsSpan(0, length).ToArray();
            var patched = H264Sps.PatchFrame(head, ref length, out var result, out var info);
            Console.WriteLine($"original: {info}; result {result}");
            if (result == H264Sps.Result.Error) return 1;
            if (result == H264Sps.Result.Kept)
            {
                // The host already sends the restriction: test the other branch on the same SPS without it.
                int s0 = 0;
                while (!(head[s0] == 0 && head[s0 + 1] == 0 && head[s0 + 2] == 1 && (head[s0 + 3] & 0x1f) == 7)) s0++;
                int s1 = s0 + 4;
                while (!(head[s1] == 0 && head[s1 + 1] == 0 && (head[s1 + 2] == 1 || head[s1 + 2] == 0 && head[s1 + 3] == 1))) s1++;
                var stripped = H264Sps.WithoutRestriction(head.AsSpan(s0, s1 - s0), info.CutBit);
                var rebuilt = new byte[s0 + stripped.Length + (head.Length - s1)];
                Buffer.BlockCopy(head, 0, rebuilt, 0, s0);
                Buffer.BlockCopy(stripped, 0, rebuilt, s0, stripped.Length);
                Buffer.BlockCopy(head, s1, rebuilt, s0 + stripped.Length, head.Length - s1);
                head = rebuilt;
                length = head.Length;
                patched = H264Sps.PatchFrame(head, ref length, out result, out info);
                Console.WriteLine($"stripped: {info}; result {result}");
                if (result != H264Sps.Result.Added) return 1;
            }
            int again = length;
            H264Sps.PatchFrame(patched, ref again, out var result2, out var info2);
            Console.WriteLine($"patched:  {info2}; result {result2}; frame {head.Length} -> {length} bytes");
            bool ok = result2 == H264Sps.Result.Kept && info2.Restriction && info2.Reorder == 0 &&
                      info2.Profile == info.Profile && info2.Level == info.Level && info2.RefFrames == info.RefFrames;
            // Everything after the SPS must be untouched.
            ok &= patched.AsSpan(length - 1000).SequenceEqual(head.AsSpan(head.Length - 1000));
            Console.WriteLine(ok ? "OK" : "MISMATCH");
            return ok ? 0 : 1;
        }

        static string NalTypes(byte[] d, int length, VideoCodec codec)
        {
            var types = new List<int>();
            if (codec == VideoCodec.Av1)
            {
                // OBU types (2 temporal delimiter, 1 sequence header, 6 frame); AV1 has no start codes.
                for (int p = 0; p < length && types.Count < 12;)
                {
                    int h = d[p], q = p + 1 + ((h & 4) != 0 ? 1 : 0);
                    types.Add((h >> 3) & 0xF);
                    if ((h & 2) == 0) break;
                    long size = 0;
                    for (int shift = 0; q < length && shift < 56; shift += 7) { byte b = d[q++]; size |= (long)(b & 0x7F) << shift; if ((b & 0x80) == 0) break; }
                    p = (int)(q + size);
                }
                return "OBU " + string.Join(",", types);
            }
            for (int i = 0; i + 3 < length && types.Count < 12; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
                {
                    types.Add(codec == VideoCodec.Hevc ? (d[i + 3] >> 1) & 0x3F : d[i + 3] & 0x1F);
                    i += 2;
                }
            }
            return string.Join(",", types);
        }

        static void WriteWavHeader(FileStream s, long dataBytes)
        {
            s.Position = 0;
            var w = new BinaryWriter(s);
            w.Write("RIFF"u8.ToArray()); w.Write((int)(36 + dataBytes)); w.Write("WAVE"u8.ToArray());
            w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(48000); w.Write(48000 * 4); w.Write((short)4); w.Write((short)16);
            w.Write("data"u8.ToArray()); w.Write((int)dataBytes);
            w.Flush();
        }

        static int Int(Dictionary<string, string> o, string key, int fallback) => o.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;

        static int SelfTest()
        {
            int failures = 0;
            // GF(256) inverse table must match nanors' GF2_8_INV (first entries: 0 1 142 244 71 167 122 186).
            var rng = new Random(7);
            for (int round = 0; round < 200; round++)
            {
                int ds = rng.Next(1, 40), ps = rng.Next(1, Math.Max(2, ds / 2 + 1)), bs = 64;
                var shards = new byte[ds + ps][];
                for (int i = 0; i < ds; i++) { shards[i] = new byte[bs]; rng.NextBytes(shards[i]); }
                ReedSolomon.Encode(shards, ds, ps, bs);
                var original = shards.Take(ds).Select(s => (byte[])s.Clone()).ToArray();
                int lose = rng.Next(1, ps + 1);
                var lost = Enumerable.Range(0, ds + ps).OrderBy(_ => rng.Next()).Take(lose).ToList();
                foreach (var i in lost) shards[i] = null;
                if (!ReedSolomon.Reconstruct(shards, ds, ps, bs) || Enumerable.Range(0, ds).Any(i => !shards[i].SequenceEqual(original[i])))
                    failures++;
            }
            Console.WriteLine($"reed-solomon round trips: {(failures == 0 ? "ok" : failures + " failed")}");
            if (!InputPackets()) failures++;
            if (!Addresses()) failures++;
            if (!LossRecovery()) failures++;
            if (!AudioFailures()) failures++;
            if (!ControlCipher(2)) failures++;
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// The control stream against a host on loopback that sends rumble without a pause while two pads send input, as
        /// in a game with two players. Every input packet must pass the host's AES-GCM check (Sunshine ends the session
        /// on the first that fails: "Failed to verify tag"), every rumble must be read, and no send may throw. The
        /// encryption and the decryption run on different threads; on Linux (OpenSSL) one AesGcm can't do both at once.
        /// moonlight-cli controlstress [--seconds N] runs it longer, on the TV.
        /// </summary>
        static bool ControlCipher(int seconds)
        {
            const int CmdAck = 1, CmdConnect = 2, CmdDisconnect = 4, CmdPing = 5, CmdReliable = 6, CmdUnreliable = 7;
            int[] sizes = { 0, 8, 48, 44, 8, 4, 6, 8, 24, 8, 12, 16, 24 };
            var key = new byte[16];
            System.Security.Cryptography.RandomNumberGenerator.Fill(key);
            using var hostDecrypt = new System.Security.Cryptography.AesGcm(key);   // only the host's receive thread
            using var hostEncrypt = new System.Security.Cryptography.AesGcm(key);   // only the host's rumble thread
            using var host = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            host.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            host.ReceiveTimeout = 200;
            System.Net.EndPoint client = null;
            var control = new Moonlight.Core.Control.ControlStream(key, true);
            long inputVerified = 0, inputSent = 0, rejected = 0, sendThrew = 0, rumbleSent = 0, rumbleRead = 0, clientRefused = 0;
            string firstThrow = null;
            var seen = new HashSet<int>();
            bool stop = false, hostStop = false;   // the senders, and the fake host after the last packets
            var prevSink = Log.Sink;
            Log.Sink = line => { if (line.Contains("failed authentication")) Interlocked.Increment(ref clientRefused); };
            control.Rumble += (n, lo, hi) => Interlocked.Increment(ref rumbleRead);

            void Ack(int channel, int seq, int sentTime)
            {
                var a = new byte[12];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(a, 0x8000);   // peer 0, session 0, sent time follows
                a[4] = CmdAck;
                a[5] = (byte)channel;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(6), (ushort)seq);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(8), (ushort)seq);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(10), (ushort)sentTime);
                host.SendTo(a, client);
            }

            // What Sunshine does with an encrypted control message (stream.cpp, IDX_ENCRYPTED).
            void Verify(ReadOnlySpan<byte> m)
            {
                if (m.Length < 24 || System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(m) != 0x0001) { rejected++; return; }
                int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(m.Slice(2));
                uint seq = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(m.Slice(4));
                int cipherLength = length - 4 - 16;
                if (cipherLength < 4 || 24 + cipherLength > m.Length) { rejected++; return; }
                Span<byte> iv = stackalloc byte[12];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(iv, seq);
                iv[10] = (byte)'C';
                iv[11] = (byte)'C';
                var plain = new byte[cipherLength];
                try { hostDecrypt.Decrypt(iv, m.Slice(24, cipherLength), m.Slice(8, 16), plain); }
                catch (System.Security.Cryptography.CryptographicException) { rejected++; return; }
                if (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(plain) == 0x0206) inputVerified++;
            }

            var receiver = new Thread(() =>
            {
                var buf = new byte[4096];
                while (!Volatile.Read(ref hostStop))
                {
                    int n;
                    System.Net.EndPoint from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                    try { n = host.ReceiveFrom(buf, ref from); }
                    catch (System.Net.Sockets.SocketException) { continue; }
                    catch (ObjectDisposedException) { break; }
                    client ??= from;
                    int sentTime = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2));
                    for (int pos = 4; pos + 4 <= n;)
                    {
                        int cmd = buf[pos] & 0x0F;
                        if (cmd == 0 || cmd >= sizes.Length || pos + sizes[cmd] > n) break;
                        int channel = buf[pos + 1], seq = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos + 2));
                        int start = pos;
                        pos += sizes[cmd];
                        if (cmd == CmdConnect)
                        {
                            var verify = new byte[4 + 44];
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(verify, 0x8000);
                            verify[4] = 3 | 0x80;                                                                 // VERIFY_CONNECT
                            verify[5] = 0xFF;
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(verify.AsSpan(6), 1);
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(verify.AsSpan(8), 7);      // the client's outgoing peer id
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(12), 1392);  // MTU
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(16), 65536); // window
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(20), 0x30);  // channels
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(32), 5000);  // throttle interval
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(36), 2);
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(verify.AsSpan(40), 2);
                            Buffer.BlockCopy(buf, start + 40, verify, 44, 4);                                     // connect id, as sent
                            host.SendTo(verify, client);
                            continue;
                        }
                        if (cmd == CmdReliable || cmd == CmdUnreliable)
                        {
                            int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos - 2));
                            if (pos + length > n) break;
                            // A resent reliable packet is checked once, as ENet hands it to Sunshine once.
                            if (cmd == CmdUnreliable || seen.Add(channel << 16 | seq)) Verify(buf.AsSpan(pos, length));
                            pos += length;
                        }
                        if ((buf[start] & 0x80) != 0 && (cmd == CmdReliable || cmd == CmdPing || cmd == CmdDisconnect)) Ack(channel, seq, sentTime);
                    }
                }
            }) { IsBackground = true, Name = "fake host" };
            receiver.Start();

            try
            {
                if (!control.StartAsync((System.Net.IPEndPoint)host.LocalEndPoint, 0, CancellationToken.None).Wait(3000))
                {
                    Console.WriteLine("control cipher: the control stream did not connect");
                    return false;
                }

                // Rumble from the host on channel 0, as reliable ENet packets with Sunshine's encrypted header.
                var rumbler = new Thread(() =>
                {
                    ushort enetSeq = 0;
                    uint seq = 0;
                    var plain = new byte[4 + 10];
                    Span<byte> iv = stackalloc byte[12];
                    while (!Volatile.Read(ref stop))
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plain, 0x010b);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(2), 10);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(8), (ushort)(seq & 1));   // controller
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(10), (ushort)(seq * 7));  // low motor
                        var d = new byte[4 + 6 + 8 + 16 + plain.Length];
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d, 0x8000);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(2), (ushort)Clock.Milliseconds);
                        d[4] = CmdReliable | 0x80;
                        d[5] = 0;
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(6), ++enetSeq);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(8), (ushort)(8 + 16 + plain.Length));
                        var m = d.AsSpan(10);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(m, 0x0001);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(m.Slice(2), (ushort)(4 + 16 + plain.Length));
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(m.Slice(4), seq);
                        iv.Clear();
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(iv, seq);
                        iv[10] = (byte)'H';
                        iv[11] = (byte)'C';
                        hostEncrypt.Encrypt(iv, plain, m.Slice(24), m.Slice(8, 16));
                        seq++;
                        host.SendTo(d, client);
                        Interlocked.Increment(ref rumbleSent);
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true, Name = "fake host rumble" };
                rumbler.Start();

                // Two pads, each sending a new stick position about every millisecond.
                var pads = Enumerable.Range(0, 2).Select(pad => new Thread(() =>
                {
                    short x = 0;
                    while (!Volatile.Read(ref stop))
                    {
                        var packet = Moonlight.Core.Input.InputPackets.MultiController(pad, 3, new GamepadState { LeftStickX = x += 97, RightTrigger = (byte)x });
                        try
                        {
                            control.SendInput(packet, (byte)(Moonlight.Core.Control.ControlStream.ChannelGamepadBase + pad));
                            Interlocked.Increment(ref inputSent);
                        }
                        catch (Exception e)
                        {
                            if (Interlocked.Increment(ref sendThrew) == 1) firstThrow = e.GetType().Name + ": " + e.Message;
                        }
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true, Name = "pad " + pad }).ToList();
                pads.ForEach(t => t.Start());

                Thread.Sleep(seconds * 1000);
                Volatile.Write(ref stop, true);
                pads.ForEach(t => t.Join());
                rumbler.Join();
                // Whatever is still on the way: the last input and rumble packets, and the acknowledgements.
                for (int i = 0; i < 50 && Interlocked.Read(ref rumbleRead) + Interlocked.Read(ref clientRefused) < Interlocked.Read(ref rumbleSent); i++) Thread.Sleep(20);
                Thread.Sleep(100);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                control.Dispose();
                Volatile.Write(ref hostStop, true);
                receiver.Join(1000);
                Log.Sink = prevSink;
            }

            bool ok = rejected == 0 && sendThrew == 0 && clientRefused == 0 && inputSent > 0 && inputVerified >= inputSent && rumbleRead == rumbleSent;
            Console.WriteLine($"control cipher: {seconds} s, input {inputSent} sent, {inputVerified} verified by the host, {rejected} rejected " +
                              $"(Sunshine ends the session on the first), {sendThrew} sends threw{(firstThrow != null ? " (" + firstThrow + ")" : "")}; " +
                              $"rumble {rumbleSent} sent, {rumbleRead} read, {clientRefused} failed authentication: {(ok ? "ok" : "FAILED")}");
            return ok;
        }

        /// <summary>
        /// VideoStream after a lost frame, fed made-up packets: what reaches the decoder and what the host is asked for,
        /// with reference frame invalidation and without it.
        /// </summary>
        static bool LossRecovery()
        {
            var failed = new List<string>();
            void Check(string what, bool ok) { if (!ok) failed.Add(what); }

            // Invalidation: a lost frame is left out by the host's next frame (type 5); nothing asks for an IDR.
            using (var t = new FeedVideo(rfi: true))
            {
                t.Frame(1, 2, frameType: 2);
                t.Frame(2); t.Frame(3);
                t.Frame(5); t.Frame(6);                 // 4 never arrives
                t.Frame(7, frameType: 5); t.Frame(8);
                Check("invalidation: decoded frames", t.Delivered.SequenceEqual(new uint[] { 1, 2, 3, 7, 8 }));
                Check("invalidation: ranges asked", t.Invalidated.SequenceEqual(new[] { (4u, 5u), (4u, 6u) }));
                Check("invalidation: no IDR asked", t.IdrRequests == 0);
                Check("invalidation: recovery counted", t.Stream.Stats.Recoveries == 1);
            }
            // Without invalidation: one IDR request once a frame gets through again, not one per dropped frame.
            using (var t = new FeedVideo(rfi: false))
            {
                t.Frame(1, frameType: 2); t.Frame(2);
                t.Frame(4, 2, sendTo: 1);                    // 3 lost; 4 has started, it isn't complete
                Check("IDR: not asked while the network still loses", t.IdrRequests == 0);
                t.Frame(4, 2, sendFrom: 1);
                Check("IDR: asked once a frame gets through", t.IdrRequests == 1);
                for (uint f = 5; f <= 10; f++) t.Frame(f);
                Check("IDR: asked once, not per dropped frame", t.IdrRequests == 1);
                t.Frame(11, frameType: 2); t.Frame(12);
                Check("IDR: decoded frames", t.Delivered.SequenceEqual(new uint[] { 1, 2, 11, 12 }));
                t.Frame(13, 2, sendTo: 1);                // half a frame
                t.Frame(14);
                Check("IDR: half a frame is a loss", t.IdrRequests == 2 && t.Delivered.Last() == 12);
                Check("IDR: no invalidation", t.Invalidated.Count == 0);
            }
            // Invalidation on, but the lost frame was an IDR: only an IDR helps, and a type 5 frame is not taken.
            using (var t = new FeedVideo(rfi: true))
            {
                t.Frame(1, frameType: 2); t.Frame(2);
                t.Frame(3, 2, frameType: 2, sendTo: 1);
                t.Frame(4); t.Frame(5, frameType: 5);
                Check("lost IDR: waits for an IDR", t.Delivered.SequenceEqual(new uint[] { 1, 2 }) && t.IdrRequests == 1 && t.Invalidated.Count == 0);
                t.Frame(6, frameType: 2);
                Check("lost IDR: the next IDR is decoded", t.Delivered.Last() == 6);
            }
            // Invalidation on, nothing decoded yet: there is nothing to fall back on.
            using (var t = new FeedVideo(rfi: true))
            {
                t.Frame(2); t.Frame(3, frameType: 5);
                Check("before the first IDR: nothing decoded", t.Delivered.Count == 0 && t.Invalidated.Count == 0);
                t.Frame(4, frameType: 2);
                Check("before the first IDR: the IDR is decoded", t.Delivered.SequenceEqual(new uint[] { 4 }));
            }
            // 120 frames lost or dropped in a row ask for an IDR again, even with invalidation.
            using (var t = new FeedVideo(rfi: true))
            {
                t.Frame(1, frameType: 2);
                for (uint f = 3; f <= 130; f++) t.Frame(f);  // 2 lost, the host never sends a type 5
                Check("drop limit: an IDR is asked", t.IdrRequests == 1);
            }

            Console.WriteLine($"loss recovery: {(failed.Count == 0 ? "ok" : string.Join(", ", failed) + " failed")}");
            return failed.Count == 0;
        }

        /// <summary>
        /// AudioStream fed over loopback UDP: a good packet is decoded, and what goes wrong is counted where it went wrong
        /// (packets that are not audio, packets the decoder refuses, an output that throws) instead of being lost.
        /// </summary>
        static bool AudioFailures()
        {
            var failed = new List<string>();
            void Check(string what, bool ok) { if (!ok) failed.Add(what); }

            using var host = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            host.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var audio = new Moonlight.Core.Audio.AudioStream((System.Net.IPEndPoint)host.LocalEndPoint, null);
            var client = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, audio.LocalPort);
            int delivered = 0, deliveredSamples = 0;
            bool outputThrows = false;
            audio.Samples += (pcm, n) =>
            {
                if (outputThrows) throw new InvalidOperationException("output test");
                delivered++;
                deliveredSamples = n;
            };
            audio.Start();
            var stats = audio.Stats;

            // 5 ms of a 440 Hz tone, as the host sends it.
            var encoder = Concentus.OpusCodecFactory.CreateEncoder(48000, 2, Concentus.Enums.OpusApplication.OPUS_APPLICATION_AUDIO);
            var tone = new short[240 * 2];
            for (int i = 0; i < 240; i++) tone[2 * i] = tone[2 * i + 1] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 48000));
            var opus = new byte[1000];
            int opusLength = encoder.Encode(tone, 240, opus, opus.Length);

            void Send(byte type, ushort seq, ReadOnlySpan<byte> payload)
            {
                var packet = new byte[12 + payload.Length];
                packet[0] = 0x80;
                packet[1] = type;
                packet[2] = (byte)(seq >> 8);
                packet[3] = (byte)seq;
                payload.CopyTo(packet.AsSpan(12));
                host.SendTo(packet, client);
            }
            bool WaitFor(Func<bool> done)
            {
                for (int i = 0; i < 200 && !done(); i++) Thread.Sleep(10);
                return done();
            }

            Send(97, 1, opus.AsSpan(0, opusLength));
            Check("a good packet is decoded", WaitFor(() => delivered == 1) && deliveredSamples == 240 * 2 && stats.DecodeErrors == 0);
            Send(127, 2, new byte[20]);                                  // FEC: expected, not counted
            Send(96, 2, new byte[20]);
            host.SendTo(new byte[4], client);                            // too short for an RTP header
            Check("packets that are not audio are counted", WaitFor(() => stats.IgnoredPackets == 2) && stats.PacketsReceived == 1);
            Send(97, 2, new byte[] { 0x03, 0x00 });                      // code 3 with no frames: OPUS_INVALID_PACKET
            Check("a packet the decoder refuses is counted", WaitFor(() => stats.DecodeErrors == 1) && delivered == 1);
            outputThrows = true;
            Send(97, 3, opus.AsSpan(0, opusLength));
            Check("an output that throws is counted apart", WaitFor(() => stats.OutputErrors == 1) && stats.DecodeErrors == 1);
            Check("audio packets received", stats.PacketsReceived == 3 && stats.MissingPackets == 0);
            audio.Dispose();

            Console.WriteLine($"audio failures: {(failed.Count == 0 ? "ok" : string.Join(", ", failed) + " failed")}");
            return failed.Count == 0;
        }

        /// <summary>A VideoStream (never started) and the packets of made-up frames: one FEC block, no parity.</summary>
        sealed class FeedVideo : IDisposable
        {
            const int PacketSize = 1392;
            public readonly VideoStream Stream;
            public readonly List<uint> Delivered = new List<uint>();
            public readonly List<(uint, uint)> Invalidated = new List<(uint, uint)>();
            public int IdrRequests;

            public FeedVideo(bool rfi)
            {
                Stream = new VideoStream(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 9), null, PacketSize, VideoCodec.H264)
                {
                    ReferenceFrameInvalidation = rfi,
                };
                Stream.FrameReady += f => { Delivered.Add(f.FrameIndex); f.Release(); };
                Stream.IdrNeeded += () => IdrRequests++;
                Stream.InvalidateReferenceFrames += (first, last) => Invalidated.Add((first, last));
            }

            /// <summary>Sends packets sendFrom..sendTo-1 of frame <paramref name="index"/>, which has <paramref name="shards"/>.</summary>
            public void Frame(uint index, int shards = 1, int frameType = 1, int sendFrom = 0, int sendTo = -1)
            {
                if (sendTo < 0) sendTo = shards;
                for (int i = sendFrom; i < sendTo; i++)
                {
                    ushort seq = (ushort)(index * 16 + i);    // per frame, so a frame can be sent in two calls
                    uint packet = seq;
                    // Rented like the receive loop's buffers: VideoStream hands them back to the pool.
                    var p = System.Buffers.ArrayPool<byte>.Shared.Rent(PacketSize + 16 + 64);
                    Array.Clear(p, 0, p.Length);
                    int payload = 64, length = 12 + 16 + payload;
                    p[0] = 0x80;
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), seq);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), index * 1500);
                    var nv = p.AsSpan(12);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(nv, packet << 8);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(nv.Slice(4), index);
                    nv[8] = (byte)(0x1 | (i == 0 ? 0x4 : 0) | (i == shards - 1 ? 0x2 : 0));
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(nv.Slice(12), (uint)(shards << 22) | (uint)(i << 12));
                    var data = p.AsSpan(28);
                    if (i == 0)
                    {
                        // Sunshine's short frame header, then the start of an access unit.
                        data[0] = 0x01;
                        data[3] = (byte)frameType;
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.Slice(4), (ushort)payload);
                        data[8] = 0; data[9] = 0; data[10] = 0; data[11] = 1; data[12] = (byte)(frameType == 2 ? 0x65 : 0x41);
                    }
                    Stream.AddPacket(p, length);
                }
            }

            public void Dispose() => Stream.Dispose();
        }

        /// <summary>IPv6 addresses: the interface of a link-local one is added to connect and left out of URLs and texts.</summary>
        static bool Addresses()
        {
            var checks = new (string what, bool ok)[]
            {
                ("without scope", LocalNetwork.WithoutScope("fe80::1a2b%3") == "fe80::1a2b"),
                ("IPv4 untouched", LocalNetwork.WithoutScope("192.168.1.5") == "192.168.1.5" && LocalNetwork.WithScope("192.168.1.5") == "192.168.1.5"),
                ("URL of IPv6", LocalNetwork.ForUrl("fe80::1a2b%3") == "[fe80::1a2b]" && LocalNetwork.ForUrl("2001:db8::5") == "[2001:db8::5]"),
                ("URL of IPv4", LocalNetwork.ForUrl("192.168.1.5") == "192.168.1.5"),
                ("global IPv6 gets no scope", LocalNetwork.WithScope("2001:db8::5") == "2001:db8::5"),
                ("scope kept", LocalNetwork.WithScope("fe80::1%7") == "fe80::1%7"),
            };
            string scoped = LocalNetwork.WithScope("fe80::1a2b");
            bool parses = System.Net.IPAddress.TryParse(scoped, out var ip) && ip.IsIPv6LinkLocal &&
                          (scoped == "fe80::1a2b" ? LocalNetwork.LinkLocalInterface() == 0 : ip.ScopeId == (uint)LocalNetwork.LinkLocalInterface());
            bool ok = checks.All(c => c.ok) && parses;
            foreach (var c in checks.Where(c => !c.ok)) Console.WriteLine("  address check failed: " + c.what);
            Console.WriteLine($"addresses: {(ok ? "ok" : "failed")} (link-local gets {(scoped.Contains('%') ? "%" + scoped.Split('%')[1] : "no interface")})");
            return ok;
        }

        /// <summary>The sizes of the input packets the host expects; false (and a failed selftest) when one differs.</summary>
        static bool InputPackets()
        {
            var sizes = new[]
            {
                Moonlight.Core.Input.InputPackets.Keyboard(0x41, true, 0).Length,
                Moonlight.Core.Input.InputPackets.MouseMove(1, 1).Length,
                Moonlight.Core.Input.InputPackets.MultiController(0, 1, default).Length,
            };
            var expected = new[] { 14, 12, 34 };
            bool ok = sizes.SequenceEqual(expected);
            Console.WriteLine("input packet sizes (keyboard, mouse move, controller): " + string.Join(", ", sizes) +
                              (ok ? " ok" : " (expected " + string.Join(", ", expected) + ")"));
            return ok;
        }
    }
}
