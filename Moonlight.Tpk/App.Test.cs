using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core;
using Moonlight.Core.Http;
using Moonlight.Core.Video;
using Moonlight.Tpk.Media;
using Tizen.NUI;
using Path = System.IO.Path;

namespace Moonlight.Tpk
{
    /// <summary>
    /// Test drivers for runs over SSH, where nobody holds the remote. Each is switched on by an environment variable that
    /// the installed app never gets: MOONLIGHT_AUTOTEST (streams from a host), MOONLIGHT_REPLAY (plays a file through the
    /// player), MOONLIGHT_KEYS (presses keys in the menus, for screenshots) and MOONLIGHT_DROP (drops video packets).
    /// </summary>
    partial class App
    {
        bool _autotest;

        /// <summary>
        /// MOONLIGHT_DROP=percent: the video stream drops that share of its packets on purpose, to see the stream recover
        /// from lost frames on the TV (moonlight-cli's --drop). 0 without it, as in the installed app.
        /// </summary>
        static int TestDropPercent()
        {
            int.TryParse(Environment.GetEnvironmentVariable("MOONLIGHT_DROP"), out int percent);
            percent = Math.Clamp(percent, 0, 90);
            if (percent > 0) Log.Info($"test: dropping {percent} % of the video packets on purpose (MOONLIGHT_DROP)");
            return percent;
        }

        /// <summary>
        /// MOONLIGHT_AUTOTEST="address:port|app|seconds|step;step…", each step a comma list of settings (key=value, the
        /// settings.txt keys) for one stream: the app streams each in turn for the given time, disconnects, quits the app
        /// on the host and exits.
        /// </summary>
        void StartAutotest()
        {
            string spec = Environment.GetEnvironmentVariable("MOONLIGHT_AUTOTEST");
            if (string.IsNullOrEmpty(spec) || _autotest) return;
            _autotest = true;
            Background(async () =>
            {
                try { await Autotest(spec); }
                catch (Exception e) { Log.Error("autotest: " + e); }
                Post(Exit);
            });
        }

        async Task Autotest(string spec)
        {
            var parts = spec.Split('|');
            int colon = parts[0].LastIndexOf(':');
            string address = parts[0].Substring(0, colon);
            int port = int.Parse(parts[0].Substring(colon + 1));
            int seconds = int.Parse(parts[2]);
            var steps = parts.Length > 3 ? parts[3].Split(';') : new[] { "" };
            var host = _store.Find(address, port) ?? throw new InvalidOperationException("not paired with " + parts[0]);
            AppEntry app;
            using (var http = NewHttp(host)) app = (await http.GetAppListAsync()).First(a => a.Title == parts[1]);
            Log.Info($"autotest: {steps.Length} streams of {seconds} s with {app.Title} on {host.Address}:{host.HttpPort}");
            foreach (var step in steps)
            {
                var map = ParseSettings(step.Split(','));
                Post(() =>
                {
                    _settings.Apply(map);
                    Log.Info("autotest: stream with " + (step.Length > 0 ? step : "the saved settings"));
                    StartStream(host, app);
                });
                if (!await WaitFor(() => _streaming, 30000)) Log.Warn("autotest: the stream did not start");
                else await Task.Delay(seconds * 1000);
                Post(() => EndStream(null, false));
                await WaitFor(() => _session == null, 20000);
                await Task.Delay(2000);
            }
            using (var http = NewHttp(host)) await http.CancelAsync();
            Log.Info("autotest: done");
        }

        static Dictionary<string, string> ParseSettings(IEnumerable<string> pairs) =>
            pairs.Select(kv => kv.Split('=')).Where(kv => kv.Length == 2).ToDictionary(kv => kv[0].Trim(), kv => kv[1].Trim());

        /// <summary>
        /// MOONLIGHT_REPLAY="seconds|step;step…", step = file,width,height,fps[,key=value…]: plays an H.264 Annex B file
        /// with an AUD before each frame (looped) through LivePlayer, one player per step, frames handed over at the frame
        /// rate with the real arrival time, as the network would. Tests the player without a host; then the app exits.
        /// </summary>
        void StartReplay()
        {
            string spec = Environment.GetEnvironmentVariable("MOONLIGHT_REPLAY");
            if (string.IsNullOrEmpty(spec) || _autotest) return;
            _autotest = true;
            var thread = new Thread(() =>
            {
                try { Replay(spec); }
                catch (Exception e) { Log.Error("replay: " + e); }
                Post(Exit);
            }) { IsBackground = true, Name = "replay" };
            thread.Start();
        }

        void Replay(string spec)
        {
            var parts = spec.Split('|');
            int seconds = int.Parse(parts[0]);
            foreach (var step in parts[1].Split(';'))
            {
                var f = step.Split(',');
                string file = f[0];
                int w = int.Parse(f[1]), h = int.Parse(f[2]), fps = int.Parse(f[3]);
                var map = ParseSettings(f.Skip(4));
                byte[] clip = File.ReadAllBytes(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();
                var codec = ext == ".obu" ? VideoCodec.Av1 : ext == ".h265" || ext == ".hevc" ? VideoCodec.Hevc : VideoCodec.H264;
                var frames = codec == VideoCodec.Av1 ? SplitAtTemporalDelimiter(clip) : SplitAtAud(clip, codec == VideoCodec.Hevc);
                var config = new StreamConfig { Width = w, Height = h, Fps = fps, Codec = codec };
                LivePlayer player = null;
                var ready = new ManualResetEventSlim();
                Post(() =>
                {
                    try
                    {
                        _settings.Apply(map);
                        player = new LivePlayer(config, _settings.ToPlayerOptions(), () => { });
                        player.Start(Window.Instance);
                        _background.Hide(); _header.Hide(); _grid.Root.Hide(); _menu.Root.Hide(); _hints.Root.Hide();
                    }
                    catch (Exception e) { Log.Error("replay player: " + e); player = null; }
                    ready.Set();
                });
                ready.Wait();
                if (player == null) continue;
                Log.Info($"replay: {Path.GetFileName(file)} as {w}x{h}@{fps}, {frames.Count} frames, {step}, sound {(player.AudioActive ? "through the player" : "none")}");
                // pcm=1: silence in 5 ms packets through PushAudio, as the audio thread would hand it over (nothing audible).
                bool pcm = map.TryGetValue("pcm", out var pcmValue) && pcmValue == "1" && player.AudioActive;
                var stopPcm = new ManualResetEventSlim();
                Thread pcmThread = null;
                if (pcm)
                {
                    pcmThread = new Thread(() =>
                    {
                        var silence = new short[480];
                        long t = Clock.Microseconds;
                        while (!stopPcm.IsSet)
                        {
                            player.PushAudio(silence, silence.Length);
                            t += 5000;
                            long wait = t - Clock.Microseconds;
                            if (wait > 1000) Thread.Sleep((int)(wait / 1000));
                        }
                    }) { IsBackground = true, Name = "replay-pcm" };
                    pcmThread.Start();
                }
                long start = Clock.Microseconds, next = start, lastLog = Clock.Milliseconds, logSubmitted = 0;
                int i = 0;
                while (Clock.Microseconds - start < seconds * 1_000_000L)
                {
                    var (offset, length) = frames[i % frames.Count];
                    var data = new byte[length];
                    Buffer.BlockCopy(clip, offset, data, 0, length);
                    bool idr = codec == VideoCodec.Av1 ? HasObu(data, 1) : codec == VideoCodec.Hevc ? HasHevcIrap(data) : HasNal(data, 5);
                    player.Enqueue(new VideoFrame { Data = data, Length = length, IsIdr = idr, FrameIndex = (uint)i, ReceiveTimeUs = Clock.Microseconds });
                    i++;
                    next += 1_000_000L / fps;
                    long wait = next - Clock.Microseconds;
                    if (wait > 1000) Thread.Sleep((int)(wait / 1000));
                    if (Clock.Milliseconds - lastLog >= 5000)
                    {
                        var p = player.Stats;
                        var max = p.TakeMax();
                        double sec = (Clock.Milliseconds - lastLog) / 1000.0;
                        Log.Info($"replay stats: player {(p.Submitted - logSubmitted) / sec:0.0} fps, {p.State} {p.Mode}: delay {p.PlayerDelayMs} ms (max {max.delay}), " +
                                 $"decode {p.DecodeMs} ms (max {max.decode}), latency {p.Latency}, " +
                                 $"age {p.AgeMs} (max {max.age}), lead {p.LeadMs} (max {max.lead}), queued {p.DepthMs} ms, prepared {p.PrepareMs} ms, started {p.StartMs} ms; {p.ClientText()}; " +
                                 $"drops full {p.DroppedFull} queue {p.DroppedQueue} idr {p.SkippedUntilIdr} player {p.PlayerDropped} errors {p.Errors} {player.LastError}" +
                                 (pcm ? $"; pcm submitted {p.AudioSubmitted} full {p.AudioFull} notready {p.AudioNotReady}" : ""));
                        lastLog = Clock.Milliseconds;
                        logSubmitted = p.Submitted;
                    }
                }
                stopPcm.Set();
                pcmThread?.Join(500);
                var done = new ManualResetEventSlim();
                Post(() => { player.Dispose(); ShowHosts(); done.Set(); });
                done.Wait();
                Thread.Sleep(1000);
            }
            Log.Info("replay: done");
        }

        /// <summary>Access units of an Annex B stream: from each AUD (H.264 NAL 9, HEVC NAL 35) to the next.</summary>
        static List<(int offset, int length)> SplitAtAud(byte[] d, bool hevc)
        {
            var starts = new List<int>();
            for (int i = 0; i + 4 < d.Length; i++)
            {
                if (d[i] != 0 || d[i + 1] != 0) continue;
                int sc = d[i + 2] == 1 ? 3 : d[i + 2] == 0 && d[i + 3] == 1 ? 4 : 0;
                if (sc == 0) continue;
                if (hevc ? ((d[i + sc] >> 1) & 0x3f) == 35 : (d[i + sc] & 0x1f) == 9) starts.Add(i);
                i += sc - 1;
            }
            var list = new List<(int, int)>();
            for (int k = 0; k < starts.Count; k++) list.Add((starts[k], (k + 1 < starts.Count ? starts[k + 1] : d.Length) - starts[k]));
            return list;
        }

        /// <summary>
        /// Temporal units of an AV1 low-overhead OBU stream (ffmpeg -f obu, which inserts a temporal delimiter before
        /// each one): from each temporal delimiter OBU (type 2) to the next. OBUs must carry their size.
        /// </summary>
        static List<(int offset, int length)> SplitAtTemporalDelimiter(byte[] d)
        {
            var starts = new List<int>();
            foreach (var (pos, type, _) in Obus(d, 0, d.Length))
                if (type == 2) starts.Add(pos);
            var list = new List<(int, int)>();
            for (int k = 0; k < starts.Count; k++) list.Add((starts[k], (k + 1 < starts.Count ? starts[k + 1] : d.Length) - starts[k]));
            return list;
        }

        /// <summary>Whether a temporal unit holds an OBU of the type (1 = sequence header, sent with key frames).</summary>
        static bool HasObu(byte[] d, int type)
        {
            foreach (var (_, t, _) in Obus(d, 0, d.Length)) if (t == type) return true;
            return false;
        }

        /// <summary>The OBUs in d[start..end): position, type and total size (header included).</summary>
        static IEnumerable<(int pos, int type, int size)> Obus(byte[] d, int start, int end)
        {
            int p = start;
            while (p < end)
            {
                int header = d[p];
                int type = (header >> 3) & 0xF;
                bool extension = (header & 4) != 0, hasSize = (header & 2) != 0;
                int q = p + 1 + (extension ? 1 : 0);
                if (!hasSize) { yield return (p, type, end - p); yield break; }
                long size = 0;
                for (int shift = 0; q < end && shift < 56; shift += 7)
                {
                    byte b = d[q++];
                    size |= (long)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                }
                int total = (int)(q + size - p);
                if (total <= 0 || p + total > end) yield break;
                yield return (p, type, total);
                p += total;
            }
        }

        static bool HasHevcIrap(byte[] d)
        {
            for (int i = 0; i + 3 < d.Length; i++)
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
                {
                    int t = (d[i + 3] >> 1) & 0x3F;
                    if ((t >= 16 && t <= 21) || t == 32) return true;
                }
            return false;
        }

        static bool HasNal(byte[] d, int type)
        {
            for (int i = 0; i + 3 < d.Length; i++)
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1 && (d[i + 3] & 0x1f) == type) return true;
            return false;
        }

        /// <summary>
        /// MOONLIGHT_KEYS="ms:Key;ms:Key…": after the identity is ready, waits ms and presses Key in the menus, in order
        /// ("Up", "Return", "XF86Back"…). "ms:exit" ends the app. For screenshots of the screens over SSH.
        /// </summary>
        void StartKeys()
        {
            string spec = Environment.GetEnvironmentVariable("MOONLIGHT_KEYS");
            if (string.IsNullOrEmpty(spec)) return;
            Background(async () =>
            {
                foreach (var step in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = step.Split(':');
                    await Task.Delay(int.Parse(kv[0]));
                    string key = kv[1];
                    Log.Info("keys: " + key + " on " + _screen);
                    if (key == "exit") { Post(Exit); return; }
                    if (key == "text") { Post(() => ShowTextEntry(true)); continue; }
                    Post(() => NavKey(key));
                }
            });
        }

        static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs)
        {
            long end = Clock.Milliseconds + timeoutMs;
            while (Clock.Milliseconds < end)
            {
                if (condition()) return true;
                await Task.Delay(100);
            }
            return condition();
        }
    }
}
