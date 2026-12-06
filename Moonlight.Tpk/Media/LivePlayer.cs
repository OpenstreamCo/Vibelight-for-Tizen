using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Moonlight.Core;
using Moonlight.Core.Video;
using Tizen.NUI;
using static Moonlight.Tpk.Native.EsPlusPlayer;

namespace Moonlight.Tpk.Media
{
    public sealed class PlayerStats
    {
        public long Submitted, SkippedUntilIdr, DroppedFull, DroppedQueue, Errors;
        public int DepthMs, LeadMs, MaxLeadMs;
        public long Compressed;   // frames whose PTS had to be squeezed behind the start-up backlog
        public long PrepareMs = -1, StartMs = -1;
        /// <summary>Low-latency mode: now minus the player's playing time, i.e. how long ago the frame on screen arrived.</summary>
        public int PlayerDelayMs = -1, MaxPlayerDelayMs;
        /// <summary>From the frame's first packet to its submit (reassembly, FEC, our queue).</summary>
        public int AgeMs, MaxAgeMs;
        /// <summary>
        /// The parts of the age, in microseconds: the frame on the network (first to last packet), the handoff from the
        /// network thread to the feeder (queue and wake-up), the submit call itself, and the player reads between frames.
        /// </summary>
        public int NetUs, MaxNetUs, HandoffUs, MaxHandoffUs, SubmitUs, MaxSubmitUs, TickUs, MaxTickUs;
        /// <summary>The decoder's time per frame (esplusplayer_get_decoding_time), -1 when the TV does not say.</summary>
        public int DecodeMs = -1, MaxDecodeMs;
        /// <summary>Frames the player itself dropped (video_frame_dropped callback).</summary>
        public long PlayerDropped;
        public string State = "-", Sps = "-", Layout = "-", Mode = "-", Latency = "-";

        // Sound through the player (game mode's low-latency PCM sink).
        public long AudioSubmitted, AudioFull, AudioNotReady, AudioTrimmed, AudioTrims;
        /// <summary>The PCM sink's fill level and size in ms (-1: unknown), and its underruns.</summary>
        public int PcmLevelMs = -1, MaxPcmLevelMs, PcmBufferMs = -1;
        public long PcmUnderruns;

        /// <summary>The age's parts for the log: "net/handoff/submit, reads" now and their maxima, in ms.</summary>
        public string ClientText()
        {
            var m = TakeClientMax();
            static string Ms(int us) => (us / 1000.0).ToString("0.0");
            return $"client net {Ms(NetUs)} (max {Ms(m.net)}) handoff {Ms(HandoffUs)} (max {Ms(m.handoff)}) " +
                   $"submit {Ms(SubmitUs)} (max {Ms(m.submit)}) reads {Ms(TickUs)} (max {Ms(m.tick)}) ms";
        }

        /// <summary>The maxima of the age's parts since the last call (microseconds).</summary>
        public (int net, int handoff, int submit, int tick) TakeClientMax()
        {
            var r = (MaxNetUs, MaxHandoffUs, MaxSubmitUs, MaxTickUs);
            MaxNetUs = 0; MaxHandoffUs = 0; MaxSubmitUs = 0; MaxTickUs = 0;
            return r;
        }

        /// <summary>The maxima since the last call, for periodic logging.</summary>
        public (int age, int delay, int lead, int decode, int pcm) TakeMax()
        {
            var r = (MaxAgeMs, MaxPlayerDelayMs, MaxLeadMs, MaxDecodeMs, MaxPcmLevelMs);
            MaxAgeMs = 0; MaxPlayerDelayMs = 0; MaxLeadMs = 0; MaxDecodeMs = 0; MaxPcmLevelMs = 0;
            return r;
        }
    }

    public sealed class PlayerOptions
    {
        /// <summary>Synced mode only: how far ahead of the player's clock each frame is handed over.</summary>
        public int TargetLeadMs = 60;
        public bool PatchSps = true;
        /// <summary>The player's low-latency mode: no decoder buffering, no pre-roll, frames shown as soon as decoded.</summary>
        public bool LowLatency = true;
        /// <summary>Adds the flag that skips the TV's picture-quality processing (less delay, plainer picture). The player
        /// refuses it together with GameMode, which wins.</summary>
        public bool SkipPictureQuality;
        /// <summary>The player's game mode (EsPlusPlayer.LowLatencyGameMode), with low latency only.</summary>
        public bool GameMode = true;
        /// <summary>Sound goes through the player (PushAudio) instead of AudioPlayback; with game mode it uses the
        /// low-latency PCM sink.</summary>
        public bool AudioInPlayer = true;
        /// <summary>What the PCM sink may hold before the excess is dropped, in ms (game mode).</summary>
        public int AudioTargetMs = 15;
        /// <summary>Set the decoder up for at least 1080p, so a bigger picture from the host still decodes.</summary>
        public bool DecoderHeadroom = true;

        public PlayerOptions Clone() => (PlayerOptions)MemberwiseClone();
    }

    /// <summary>
    /// Live video on the TV's video plane through libesplusplayer. Frames from the network thread go through a short
    /// queue to a feeder thread, which makes every player call after the setup (submit, start, playing time).
    ///
    /// Low-latency mode (the default): the player is told to skip its decoder buffering and pre-roll and to show each
    /// frame as soon as it is decoded (LowLatencyDisableSync), so the PTS only has to grow: it is the frame's arrival
    /// time. The playing time then follows the frames on screen, and now minus it is the delay the player adds.
    ///
    /// Synced mode (the fallback, or when the setting is off): the player renders a frame when its clock reaches the
    /// frame's PTS. Until it starts, PTS are the arrival times; from then on each frame gets PTS = the playing time now
    /// (sampled every few frames and extrapolated while the clock runs) + the target lead, never below the previous
    /// PTS + 1, so the delay stays at the target even after a pause in the stream.
    /// </summary>
    sealed class LivePlayer : IDisposable
    {
        const int QueueLimit = 30;
        const int TickMs = 250;
        const int ClockSampleMs = 40;
        // With DecoderHeadroom the decoder is set up for at least 1080p, so a host that sends a bigger picture than asked
        // (a resumed app, a display that kept its mode) still decodes. A 4K maximum makes prepare fail on a Tizen 9 set.
        const int MaxWidth = 1920, MaxHeight = 1080;

        readonly PlayerOptions _options;
        readonly Action _requestIdr;
        readonly StreamConfig _config;
        readonly object _lock = new object();
        readonly Queue<VideoFrame> _queue = new Queue<VideoFrame>();

        IntPtr _player;
        Thread _feeder;
        volatile bool _stop, _ready;
        volatile int _prepareResult;   // 0 waiting, 1 ok, -1 failed
        volatile bool _conflicted;
        bool _started, _needIdr = true, _syncOff, _sizeWarned;
        long _lastIdrRequest;
        long _createdMs;

        long _baseUs = -1, _prevPts = -1, _lastSubmitMs;
        // The player's clock: the last playing time read, when it was read, and whether it moved since the read before.
        long _clockPlay = -1, _clockReadMs;
        bool _clockRunning;
        long _lastTickMs;
        long _stallPlay = -1, _stallSince; bool _stallLogged;

        // Kept in fields: the library holds these pointers for the player's lifetime.
        ErrorCb _onError;
        StreamCb _onReadyToPrepare;
        BoolCb _onPrepared;
        VoidCb _onEos, _onConflict;
        CountCb _onDropped;

        // Sound (PushAudio, on the audio thread). _audioLock keeps Dispose from destroying the player under a submit.
        readonly object _audioLock = new object();
        volatile bool _audioActive;
        long _audioPrevPts = -1, _pcmCheckMs, _pcmWindowEnd = -1;
        int _pcmMinFrames = int.MaxValue, _audioSkip;
        byte[] _pcmBytes = new byte[4096];
        // The low-latency PCM getters are never called: on this TV their sink does not answer the trackrenderer's
        // "support-low-latency-feature" query, and the trackrenderer then throws std::bad_optional_access, which aborts
        // the process (SupportAudioBufferMonitoringFeature_, seen on 2026-12-04). So no level, no trimming.
        bool _pcmLevelKnown = false, _prerollOff;
        int _gameMode;

        public PlayerStats Stats { get; } = new PlayerStats();
        public string LastError { get; private set; }
        public bool LowLatencyActive => _syncOff;
        /// <summary>The sound goes through this player: hand it PushAudio, not AudioPlayback.</summary>
        public bool AudioActive => _audioActive;
        /// <summary>Whether the player was set up with game mode (or AudioInPlayer): a failed prepare may be its fault.</summary>
        public bool UsedExtras => _gameMode != 0 || _audioActive;
        public PlayerOptions Options => _options;
        /// <summary>The player cannot go on (prepare failed, another app took the decoder). Raised once, on the feeder thread.</summary>
        public event Action<string> Failed;
        int _failed;

        public LivePlayer(StreamConfig config, PlayerOptions options, Action requestIdr)
        {
            _config = config;
            _options = options;
            _requestIdr = requestIdr;
        }

        /// <summary>Creates and prepares the player on the window's video plane. Main thread.</summary>
        public void Start(Window window)
        {
            _createdMs = Clock.Milliseconds;
            int nativePacket = NativeSize(get_size_of_esplusplayer_es_packet);
            int nativeInfo = NativeSize(get_size_of_esplusplayer_video_stream_info);
            int ourPacket = Marshal.SizeOf<EsPacket>(), ourInfo = Marshal.SizeOf<VideoStreamInfo>();
            Stats.Layout = $"packet {nativePacket}/{ourPacket}, info {nativeInfo}/{ourInfo}";
            Log.Info("player: layout " + Stats.Layout);
            if ((nativePacket >= 0 && nativePacket != ourPacket) || (nativeInfo >= 0 && nativeInfo != ourInfo))
                throw new InvalidOperationException("esplusplayer struct layout differs: " + Stats.Layout);

            _player = esplusplayer_create();
            if (_player == IntPtr.Zero) throw new InvalidOperationException("esplusplayer_create returned null");

            _onError = (error, user) =>
            {
                Interlocked.Increment(ref Stats.Errors);
                LastError = "player error " + ErrorName(error);
                Log.Warn("player: " + LastError);
            };
            _onReadyToPrepare = (type, user) =>
            {
                Log.Info("player: ready to prepare, stream " + type);
                if (type == StreamVideo) { _ready = true; lock (_lock) Monitor.Pulse(_lock); }
            };
            _onPrepared = (ok, user) =>
            {
                Stats.PrepareMs = Clock.Milliseconds - _createdMs;
                _prepareResult = ok ? 1 : -1;
                Log.Info($"player: prepare done {ok} after {Stats.PrepareMs} ms");
                // Without pre-roll the player prepares with no data and never asks for it (no ready-to-prepare call).
                if (ok) { _ready = true; lock (_lock) Monitor.Pulse(_lock); }
            };
            _onEos = user => Log.Info("player: end of stream");
            _onConflict = user =>
            {
                _conflicted = true;
                LastError = "another app took the video decoder";
                Log.Warn("player: resource conflicted");
            };

            Check("set_error_cb", esplusplayer_set_error_cb(_player, _onError, IntPtr.Zero));
            Check("set_ready_to_prepare_cb", esplusplayer_set_ready_to_prepare_cb(_player, _onReadyToPrepare, IntPtr.Zero));
            Check("set_prepare_async_done_cb", esplusplayer_set_prepare_async_done_cb(_player, _onPrepared, IntPtr.Zero));
            Check("set_eos_cb", esplusplayer_set_eos_cb(_player, _onEos, IntPtr.Zero));
            Check("set_resource_conflicted_cb", esplusplayer_set_resource_conflicted_cb(_player, _onConflict, IntPtr.Zero));
            _onDropped = (count, user) => Interlocked.Add(ref Stats.PlayerDropped, (long)Math.Min(count, 1000));
            try
            {
                int r = esplusplayer_set_video_frame_dropped_cb(_player, _onDropped, IntPtr.Zero);
                if (r != 0) Log.Info("player: no frame dropped callback (" + ErrorName(r) + ")");
            }
            catch (EntryPointNotFoundException) { }
            Check("open", esplusplayer_open(_player));

            if (_options.LowLatency) SetLowLatency();
            else Stats.Mode = $"synced, lead {_options.TargetLeadMs} ms";
            // Only without pre-roll: a pre-rolling player would wait for sound before it prepares, and PushAudio waits
            // for the prepare.
            if (_options.AudioInPlayer && _syncOff && _prerollOff) SetAudio();
            else if (_options.AudioInPlayer) Log.Info("player: sound stays with AudioPlayback (the player pre-rolls)");

#pragma warning disable CS0618 // only the setters are deprecated; the getters are still in API 12
            int w = window.WindowSize.Width, h = window.WindowSize.Height;
#pragma warning restore CS0618
            Check("set_ecore_display", esplusplayer_set_ecore_display(_player, DisplayOverlay, EcoreWindow(window), 0, 0, w, h));
            Check("set_display_mode", esplusplayer_set_display_mode(_player, DisplayModeLetterBox));

            var info = new VideoStreamInfo
            {
                mimeType = _config.Codec == VideoCodec.Av1 ? VideoMimeAv1 : _config.Codec == VideoCodec.Hevc ? VideoMimeHevc : VideoMimeH264,
                width = (uint)_config.Width, height = (uint)_config.Height,
                maxWidth = (uint)(_options.DecoderHeadroom ? Math.Max(_config.Width, MaxWidth) : _config.Width),
                maxHeight = (uint)(_options.DecoderHeadroom ? Math.Max(_config.Height, MaxHeight) : _config.Height),
                framerateNum = (uint)_config.Fps, framerateDen = 1,
            };
            Check("set_video_stream_info", esplusplayer_set_video_stream_info(_player, ref info));
            Check("prepare_async", esplusplayer_prepare_async(_player));
            Log.Info($"player: preparing {_config.Codec} {_config.Width}x{_config.Height}@{_config.Fps} (decoder up to {info.maxWidth}x{info.maxHeight}), display {w}x{h}, {Stats.Mode}");

            _feeder = new Thread(Feed) { IsBackground = true, Name = "es-feed" };
            _feeder.Start();
        }

        /// <summary>
        /// Asks for the low-latency mode, with the player's game mode when wanted (it rules out DisableVideoQuality);
        /// a set that refuses the full set of flags gets a smaller one. The modes add up in the player, so each try
        /// that failed left nothing behind (a refused mode is not stored).
        /// </summary>
        void SetLowLatency()
        {
            const int Basic = LowLatencyVideo | LowLatencyDisableSync | LowLatencyDisablePreroll;
            bool game = _options.GameMode;
            if (game && _options.SkipPictureQuality) Log.Info("player: game mode on, so 'skip picture processing' is left out (the player refuses both)");
            var tries = new System.Collections.Generic.List<int>();
            if (game) tries.Add(Basic | LowLatencyGameMode | LowLatencyAudio);
            tries.Add(Basic | (_options.SkipPictureQuality ? LowLatencyDisableVideoQuality : 0) | (_options.AudioInPlayer ? LowLatencyAudio : 0));
            tries.Add(LowLatencyVideo | LowLatencyDisableSync);
            int r = -1, mode = 0;
            foreach (int m in tries)
            {
                mode = m;
                r = esplusplayer_set_low_latency_mode(_player, m);
                Log.Info($"player: low latency 0x{m:x} -> {ErrorName(r)}");
                if (r == 0) break;
            }
            _syncOff = r == 0 && (mode & LowLatencyDisableSync) != 0;
            _prerollOff = r == 0 && (mode & LowLatencyDisablePreroll) != 0;
            _gameMode = r == 0 ? mode & LowLatencyGameMode : 0;
            Stats.Mode = _syncOff ? $"{(_gameMode != 0 ? "game mode" : "low latency")} 0x{mode:x}" : $"synced (low latency refused: {ErrorName(r)}), lead {_options.TargetLeadMs} ms";
        }

        /// <summary>
        /// Adds a 48 kHz stereo S16LE PCM stream to the player, so PushAudio can feed it. In game mode the TV plays it
        /// through its low-latency PCM sink. On any refusal the sound stays with AudioPlayback (AudioActive false).
        /// </summary>
        void SetAudio()
        {
            int native = NativeSize(get_size_of_esplusplayer_audio_stream_info);
            int ours = Marshal.SizeOf<AudioStreamInfo>();
            if (native >= 0 && native != ours)
            {
                Log.Warn($"player: audio stream info is {native} bytes here, {ours} in the app; sound stays with AudioPlayback");
                return;
            }
            var info = new AudioStreamInfo { mimeType = AudioMimePcmS16le, bitrate = 48000 * 2 * 16, channels = 2, sampleRate = 48000 };
            int r = esplusplayer_set_audio_stream_info(_player, ref info);
            Log.Info($"player: audio stream PCM S16LE 48 kHz stereo -> {ErrorName(r)}");
            _audioActive = r == 0;
        }

        static IntPtr EcoreWindow(Window window)
        {
            int id = window.GetNativeId();
            IntPtr display = ecore_wl2_connected_display_get(null);
            IntPtr ecore = display == IntPtr.Zero ? IntPtr.Zero : ecore_wl2_display_window_find(display, (uint)id);
            Log.Info($"player: window id {id}, display 0x{display.ToInt64():x}, ecore window 0x{ecore.ToInt64():x}");
            if (ecore == IntPtr.Zero) throw new InvalidOperationException("no Ecore_Wl2_Window for window id " + id);
            return ecore;
        }

        /// <summary>A complete frame from the network thread.</summary>
        public void Enqueue(VideoFrame frame)
        {
            bool askIdr = false;
            lock (_lock)
            {
                _queue.Enqueue(frame);
                if (_queue.Count > QueueLimit)
                {
                    // Keep the newest IDR and what follows it; without one, start over from the next IDR.
                    var all = _queue.ToArray();
                    int lastIdr = Array.FindLastIndex(all, f => f.IsIdr);
                    int drop = lastIdr > 0 ? lastIdr : all.Length;
                    for (int i = 0; i < drop; i++) _queue.Dequeue().Release();
                    Stats.DroppedQueue += drop;
                    if (lastIdr < 0) { _needIdr = true; askIdr = true; }
                }
                Monitor.Pulse(_lock);
            }
            if (askIdr) RequestIdr();
        }

        void RequestIdr()
        {
            long now = Clock.Milliseconds;
            if (now - Interlocked.Read(ref _lastIdrRequest) < 500) return;
            Interlocked.Exchange(ref _lastIdrRequest, now);
            _requestIdr?.Invoke();
        }

        /// <summary>The time base of both streams' PTS: the arrival of the first frame or sound packet.</summary>
        long BaseUs(long candidateUs)
        {
            long b = Interlocked.Read(ref _baseUs);
            if (b >= 0) return b;
            long old = Interlocked.CompareExchange(ref _baseUs, candidateUs, -1);
            return old >= 0 ? old : candidateUs;
        }

        const int PcmCheckMs = 20, PcmWindowMs = 200, SampleRate = 48000, FramesPer5Ms = 240;

        /// <summary>
        /// Interleaved 48 kHz stereo samples (count shorts) from the audio thread, while AudioActive. The PTS is the
        /// arrival time, as for video. In game mode the PCM sink's fill level is read every PcmCheckMs: what stayed above
        /// the target for a whole PcmWindowMs is delay nobody needs, and that many packets are skipped (one jump, as in
        /// AudioQueue, instead of a click per packet).
        /// </summary>
        public unsafe void PushAudio(short[] pcm, int count)
        {
            if (!_audioActive) return;
            if (_prepareResult != 1 || !_started) { Stats.AudioNotReady++; return; }
            long nowUs = Clock.Microseconds;
            long now = nowUs / 1000;
            lock (_audioLock)
            {
                if (!_audioActive || _player == IntPtr.Zero) return;
                if (_gameMode != 0 && _pcmLevelKnown) TrackPcmLevel(now);
                if (_audioSkip > 0)
                {
                    _audioSkip--;
                    Stats.AudioTrimmed++;
                    return;
                }
                int bytes = count * 2;
                if (_pcmBytes.Length < bytes) _pcmBytes = new byte[bytes];
                Buffer.BlockCopy(pcm, 0, _pcmBytes, 0, bytes);
                long pts = (nowUs - BaseUs(nowUs)) / 1000;
                if (pts <= _audioPrevPts) pts = _audioPrevPts + 1;
                var packet = new EsPacket
                {
                    type = StreamAudio,
                    bufferSize = (uint)bytes,
                    pts = (ulong)pts,
                    duration = (ulong)Math.Max(1, count / 2 * 1000 / SampleRate),
                };
                int status;
                fixed (byte* p = _pcmBytes)
                {
                    packet.buffer = (IntPtr)p;
                    status = esplusplayer_submit_packet(_player, ref packet);
                }
                if (status == SubmitSuccess) { _audioPrevPts = pts; Stats.AudioSubmitted++; }
                else if (status == SubmitFull) Stats.AudioFull++;
                else if (status == SubmitNotPrepared) Stats.AudioNotReady++;
                else if (Stats.AudioSubmitted % 1000 == 0) Log.Warn("player: audio submit " + SubmitName(status));
            }
        }

        void TrackPcmLevel(long now)
        {
            if (now - _pcmCheckMs < PcmCheckMs) return;
            _pcmCheckMs = now;
            if (esplusplayer_get_low_latency_pcm_current_buffer_level(_player, out ulong level) != 0)
            {
                _pcmLevelKnown = false;
                Log.Info("player: the PCM sink does not report its level; no audio trimming");
                return;
            }
            int frames = (int)Math.Min(level, int.MaxValue);
            int ms = frames * 1000 / SampleRate;
            Stats.PcmLevelMs = ms;
            if (ms > Stats.MaxPcmLevelMs) Stats.MaxPcmLevelMs = ms;
            if (frames < _pcmMinFrames) _pcmMinFrames = frames;
            if (_pcmWindowEnd < 0) _pcmWindowEnd = now + PcmWindowMs;
            if (now < _pcmWindowEnd) return;
            int target = _options.AudioTargetMs * SampleRate / 1000;
            int excess = _pcmMinFrames - target;
            if (excess >= FramesPer5Ms)
            {
                _audioSkip = excess / FramesPer5Ms;
                Stats.AudioTrims++;
            }
            _pcmMinFrames = int.MaxValue;
            _pcmWindowEnd = now + PcmWindowMs;
        }

        unsafe void Feed()
        {
            try
            {
                while (!_stop)
                {
                    VideoFrame frame = null;
                    lock (_lock)
                    {
                        if (!_ready || _queue.Count == 0) Monitor.Wait(_lock, 10);
                        if (_ready && _queue.Count > 0) frame = _queue.Dequeue();
                    }
                    if (_stop) break;
                    if (_conflicted) { Fail(LastError); return; }
                    if (_prepareResult == -1) { Fail("the video decoder could not be prepared (" + (LastError ?? "no detail") + ")"); return; }
                    if (!_started && _prepareResult == 1) StartPlayback();
                    if (frame != null)
                    {
                        long nowUs = Clock.Microseconds;
                        Note(ref Stats.NetUs, ref Stats.MaxNetUs, frame.CompleteTimeUs - frame.ReceiveTimeUs);
                        Note(ref Stats.HandoffUs, ref Stats.MaxHandoffUs, nowUs - frame.CompleteTimeUs);
                        try { Submit(frame); }
                        finally { frame.Release(); }   // the player copied it (or it was dropped)
                    }
                    // The player reads (state, clock, stats) come after the frame, and only while no other frame waits:
                    // before, a frame already in hand waited behind them every ClockSampleMs.
                    bool idle;
                    lock (_lock) idle = _queue.Count == 0;
                    if (idle)
                    {
                        long t0 = Clock.Microseconds;
                        if (Tick()) Note(ref Stats.TickUs, ref Stats.MaxTickUs, Clock.Microseconds - t0);
                    }
                }
            }
            catch (Exception e)
            {
                Fail("video feeder: " + e.GetType().Name + ": " + e.Message);
            }
        }

        void StartPlayback()
        {
            _started = true;
            int r = esplusplayer_start(_player);
            Stats.StartMs = Clock.Milliseconds - _createdMs;
            Log.Info($"player: start -> {ErrorName(r)} after {Stats.StartMs} ms, {Stats.Submitted} frames submitted");
            if (r != 0) Fail("the player did not start (" + ErrorName(r) + ")");
        }

        unsafe void Submit(VideoFrame frame)
        {
            bool needIdr;
            lock (_lock) needIdr = _needIdr;
            if (needIdr)
            {
                if (!frame.IsIdr) { Stats.SkippedUntilIdr++; RequestIdr(); return; }
                lock (_lock) _needIdr = false;
            }

            byte[] data = frame.Data;
            int length = frame.Length;
            if (_options.PatchSps && frame.IsIdr && _config.Codec == VideoCodec.H264)
            {
                data = H264Sps.PatchFrame(data, ref length, out var result, out var info);
                string sps = result + ": " + info;
                if (sps != Stats.Sps) Log.Info("player: SPS " + sps);
                Stats.Sps = sps;
                if (!_sizeWarned && info.Width > 0 && (info.Width != _config.Width || info.Height != _config.Height))
                {
                    _sizeWarned = true;
                    Log.Warn($"player: the host sends {info.Width}x{info.Height}, {_config.Width}x{_config.Height} was asked");
                }
            }

            long now = Clock.Milliseconds;
            long baseUs = BaseUs(frame.ReceiveTimeUs);
            long pts, play = -1;
            if (!_syncOff && _started && now - _clockReadMs >= ClockSampleMs) ReadClock(now);
            if (!_syncOff && _clockPlay >= 0)
            {
                play = _clockPlay + (_clockRunning ? now - _clockReadMs : 0);
                pts = play + _options.TargetLeadMs;
            }
            else
            {
                pts = Math.Max(0, (frame.ReceiveTimeUs - baseUs) / 1000);
            }
            if (pts <= _prevPts)
            {
                pts = _prevPts + 1;   // the player's PTS resolution is 1 ms
                if (play >= 0) Stats.Compressed++;
            }

            var packet = new EsPacket
            {
                type = StreamVideo,
                bufferSize = (uint)length,
                pts = (ulong)pts,
                duration = (ulong)(1000 / Math.Max(1, _config.Fps)),
            };
            int status;
            long t0 = Clock.Milliseconds, t0Us = Clock.Microseconds;
            fixed (byte* p = data)
            {
                packet.buffer = (IntPtr)p;
                while (true)
                {
                    lock (_audioLock) status = esplusplayer_submit_packet(_player, ref packet);   // one submit at a time
                    if (status != SubmitFull && status != SubmitNotPrepared) break;
                    if (_stop || Clock.Milliseconds - t0 > 40) break;
                    Thread.Sleep(2);
                }
            }
            Note(ref Stats.SubmitUs, ref Stats.MaxSubmitUs, Clock.Microseconds - t0Us);
            if (status == SubmitSuccess)
            {
                _prevPts = pts;
                _lastSubmitMs = Clock.Milliseconds;
                Stats.Submitted++;
                int age = (int)((Clock.Microseconds - frame.ReceiveTimeUs) / 1000);
                Stats.AgeMs = age;
                if (age > Stats.MaxAgeMs) Stats.MaxAgeMs = age;
                if (play >= 0)
                {
                    int lead = (int)(pts - play);
                    Stats.LeadMs = lead;
                    if (lead > Stats.MaxLeadMs) Stats.MaxLeadMs = lead;
                }
                return;
            }
            // Dropped: the frames after it reference it, so wait for an IDR.
            if (status == SubmitFull || status == SubmitNotPrepared) Stats.DroppedFull++;
            else if (LastError == null || Stats.Submitted % 300 == 0) { LastError = "submit " + SubmitName(status); Log.Warn("player: " + LastError); }
            lock (_lock) _needIdr = true;
            RequestIdr();
        }

        /// <summary>Reads the playing time; the clock runs when it moved since the previous read.</summary>
        void ReadClock(long now)
        {
            if (esplusplayer_get_playing_time(_player, out ulong value) != 0) return;
            long play = (long)value;
            _clockRunning = _clockPlay >= 0 && play != _clockPlay;
            _clockPlay = play;
            _clockReadMs = now;
        }

        static void Note(ref int last, ref int max, long us)
        {
            int v = (int)Math.Min(int.MaxValue, Math.Max(0, us));
            last = v;
            if (v > max) max = v;
        }

        /// <summary>
        /// Every TickMs on the feeder thread, between frames: state, the clock, the backlog or the player's delay, a
        /// stall. Returns whether it read the player this time.
        /// </summary>
        bool Tick()
        {
            long now = Clock.Milliseconds;
            if (now - _lastTickMs < (_syncOff ? ClockSampleMs : TickMs)) return false;
            _lastTickMs = now;
            Stats.State = StateName(esplusplayer_get_state(_player));
            if (!_started || Stats.Submitted == 0) return true;
            if (now - _clockReadMs >= ClockSampleMs) ReadClock(now);
            if (_clockPlay < 0) return true;

            if (now - _lastSlowTickMs >= TickMs) { _lastSlowTickMs = now; SlowTick(); }
            if (_syncOff)
            {
                // PTS are arrival times, so the playing time is the arrival time of the frame being shown.
                int delay = (int)((Clock.Microseconds - Interlocked.Read(ref _baseUs)) / 1000 - _clockPlay);
                Stats.PlayerDelayMs = delay;
                if (delay > Stats.MaxPlayerDelayMs) Stats.MaxPlayerDelayMs = delay;
                Stats.DepthMs = (int)(_prevPts - _clockPlay);
                return true;
            }

            Stats.DepthMs = (int)(_prevPts - _clockPlay);   // what is queued ahead of the clock now
            // A player whose clock stops while frames keep going in has frozen.
            if (_clockPlay != _stallPlay) { _stallPlay = _clockPlay; _stallSince = now; _stallLogged = false; }
            else if (!_stallLogged && now - _stallSince > 2000 && now - _lastSubmitMs < 500)
            {
                _stallLogged = true;
                LastError = $"player clock stuck at {_clockPlay} ms";
                Log.Warn("player: " + LastError + $" (state {Stats.State}, submitted {Stats.Submitted})");
                RequestIdr();
            }
            return true;
        }

        long _lastSlowTickMs;
        bool _decodeTimeKnown = true, _latencyKnown = true;

        /// <summary>Every TickMs: the decoder's time per frame, the player's latency status and the PCM sink.</summary>
        void SlowTick()
        {
            if (_decodeTimeKnown)
            {
                try
                {
                    if (esplusplayer_get_decoding_time(_player, StreamVideo, out int ms) == 0)
                    {
                        Stats.DecodeMs = ms;
                        if (ms > Stats.MaxDecodeMs) Stats.MaxDecodeMs = ms;
                    }
                    else _decodeTimeKnown = false;
                }
                catch (EntryPointNotFoundException) { _decodeTimeKnown = false; }
            }
            if (_latencyKnown && _gameMode != 0)
            {
                if (esplusplayer_get_video_latency_status(_player, out int status) == 0)
                    Stats.Latency = status == LatencyLow ? "low" : status == LatencyMid ? "mid" : status == LatencyHigh ? "high" : status.ToString();
                else _latencyKnown = false;
            }
        }

        void Fail(string reason)
        {
            LastError = reason;
            Log.Error("player: " + reason);
            if (Interlocked.Exchange(ref _failed, 1) == 0) Failed?.Invoke(reason);
        }

        static void Check(string call, int result)
        {
            if (result != 0) throw new InvalidOperationException(call + " -> " + ErrorName(result));
        }

        /// <summary>Stops the feeder and releases the decoder. Main thread.</summary>
        public void Dispose()
        {
            _stop = true;
            lock (_lock) Monitor.PulseAll(_lock);
            if (_feeder != null && Thread.CurrentThread != _feeder) _feeder.Join(1000);
            lock (_lock) while (_queue.Count > 0) _queue.Dequeue().Release();
            _audioActive = false;
            if (_player != IntPtr.Zero)
            {
                long t0 = Clock.Milliseconds;
                IntPtr player;
                lock (_audioLock) { player = _player; _player = IntPtr.Zero; }   // no PushAudio after this
                int a = esplusplayer_stop(player), b = esplusplayer_close(player), c = esplusplayer_destroy(player);
                Log.Info($"player: destroyed after {Stats.Submitted} frames (stop {ErrorName(a)}, close {ErrorName(b)}, destroy {ErrorName(c)}, {Clock.Milliseconds - t0} ms)");
            }
        }
    }
}
