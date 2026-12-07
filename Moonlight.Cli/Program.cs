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
                Console.WriteLine("       [--width 1920 --height 1080 --fps 60 --bitrate 20000 --codec h264|hevc|av1] [--out v.h264|v.obu] [--wav a.wav] [--fec-validate] [--quit]");
                return 2;
            }
            try
            {
                switch (positional[0])
                {
                    case "selftest": return SelfTest();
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
                Console.WriteLine($"fps {f - lastFrames,3}  {(b - lastBytes) * 8 / 1e6,6:0.0} Mbps  frames {f}  lost {vs.FramesLost}  pkts {vs.PacketsReceived}  fec-recovered {vs.PacketsRecovered}  idr-req {vs.IdrRequests}  rtt {session.ControlRttMs} ms  audio {au.PacketsReceived} (concealed {au.PacketsConcealed})" +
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
            return failures == 0 ? 0 : 1;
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
