using System;
using System.Collections.Generic;
using System.IO;
using Moonlight.Core;
using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk
{
    /// <summary>The user's stream settings, kept in data/settings.txt as key=value lines.</summary>
    sealed class Settings
    {
        public static readonly (int w, int h)[] Resolutions = { (1280, 720), (1920, 1080), (2560, 1440), (3840, 2160) };
        public static readonly int[] FrameRates = { 30, 60, 90, 120 };
        /// <summary>With <see cref="UnlockFrameRates"/>: the rates above 120 too, which a TV's player may refuse.</summary>
        public static readonly int[] UnlockedFrameRates = { 30, 60, 90, 120, 144, 165, 240 };
        /// <summary>0 is Auto: <see cref="AutoBitrateKbps"/>.</summary>
        public static readonly int[] Bitrates = { 0, 5000, 10000, 15000, 20000, 30000, 40000, 50000, 60000, 80000, 100000, 150000 };
        public static readonly string[] AppOrders = { "As on the PC", "A to Z", "Z to A" };   // i18n: translated where shown
        public static readonly int[] Leads = { 20, 30, 40, 50, 60, 80, 100, 150 };
        public static readonly int[] Deadzones = { 0, 5, 7, 10, 15, 20, 25 };
        public static readonly string[] ScrollSticks = { "Off", "Left stick", "Right stick" };   // i18n: translated where shown
        public static readonly string[] VirtualDisplays = { "Off (the PC decides)", "Always", "Never" };   // i18n: translated where shown
        public static readonly int[] ScaleFactors = { 50, 75, 100, 125, 150, 200 };
        public static readonly string[] StatsModes = { "Off", "Compact", "Detailed" };   // i18n: translated where shown

        public int Resolution = 1;      // index in Resolutions
        public int Fps = 60;
        /// <summary>Frame rate also offers 144, 165 and 240 (brightcraft/moonlight-tizen's "Unlock all frame rates").</summary>
        public bool UnlockFrameRates;
        public int BitrateKbps = 20000;
        public VideoCodec Codec = VideoCodec.H264;
        public bool PlayAudioOnHost;
        public bool TvGameMode = true;
        public int TargetLeadMs = 60;
        public bool PatchSps = true;
        /// <summary>Statistics over the video: 0 none, 1 compact (frame rate and latency in a corner), 2 detailed.</summary>
        public int StatsMode;
        public bool LowLatency = true;
        public bool SkipPictureQuality;
        public bool DecoderHeadroom = true;
        /// <summary>The TV player's own game mode (cloud-gaming path), on top of low latency.</summary>
        public bool PlayerGameMode = true;
        /// <summary>Sound through the video player (its low-latency PCM sink in game mode) instead of the system mixer.</summary>
        public bool AudioInPlayer = true;
        /// <summary>Starts the stream again by itself when the connection drops.</summary>
        public bool AutoReconnect = true;
        /// <summary>Holding Start on a gamepad for 750 ms switches it between controller and mouse.</summary>
        public bool PadMouseToggle = true;
        /// <summary>A mouse on the TV is held and sends movement (games); off, it sends the pointer's position (desktop).</summary>
        public bool MouseRelative = true;
        /// <summary>HDR10 (10-bit) with HEVC or AV1.</summary>
        public bool Hdr;
        // From brightcraft/moonlight-tizen:
        /// <summary>The host may adjust the PC's resolution and game settings (sops).</summary>
        public bool OptimizeGameSettings;
        /// <summary>Disconnecting also quits the app on the PC.</summary>
        public bool QuitAppAfter;
        /// <summary>0 as the PC lists them, 1 A to Z, 2 Z to A.</summary>
        public int AppOrder;
        public bool Rumble = true;
        public bool SwapMouseButtons;
        /// <summary>A and B (X and Y) swapped on the way to the PC, for pads laid out like Nintendo's.</summary>
        public bool FlipAB, FlipXY;
        /// <summary>A notice over the video while the connection loses frames.</summary>
        public bool ConnectionWarnings = true;
        /// <summary>After a lost frame, the host's next frame leaves the lost ones out instead of a full IDR (where the host offers it).</summary>
        public bool RecoverWithoutIdr = true;
        // From moonlight-tv, Artemis, moonlight-qt and Vibepollo:
        /// <summary>Stick dead zone in percent (0 off), scaled so the stick still reaches its full range.</summary>
        public int StickDeadzonePct;
        /// <summary>In mouse mode: 0 the stick pushed further moves the pointer (Moonlight); 1 the left stick scrolls; 2 the right one (Artemis).</summary>
        public int ScrollStick;
        /// <summary>Mouse mode is kept when the app closes (Artemis' "remember mouse mode"); off, every stream starts as a controller.</summary>
        public bool RememberMouseMode;
        /// <summary>The remembered mouse mode.</summary>
        public bool MouseModeOn;
        /// <summary>A mouse wheel on the TV scrolls the other way (moonlight-qt).</summary>
        public bool ReverseScroll;
        /// <summary>The TV's screen stays on while streaming, even with no remote key pressed (moonlight-qt, moonlight-tv).</summary>
        public bool KeepAwake = true;
        // Extras of one host or two (named in brackets in the settings): all off unless turned on, so other hosts get the
        // plain Moonlight requests.
        /// <summary>Vibepollo: the stream menu changes the bitrate of the running stream.</summary>
        public bool LiveBitrate;
        /// <summary>Vibepollo: the bitrate goes down by itself while frames are lost and back up when they are not.</summary>
        public bool AdaptiveBitrate;
        /// <summary>Vibepollo and the OpenStreamMS Sunshine (continuousAudio; Apollo has not got it): the PC sends silence instead of gaps. Sent always up to 0.7.0.</summary>
        public bool ContinuousAudio;
        /// <summary>No input reaches the PC (moonlight-tv's view-only mode).</summary>
        public bool ViewOnly;
        /// <summary>A line with how the stream went when it ends (Artemis' latency message).</summary>
        public bool StreamSummary = true;
        /// <summary>Apollo's and Vibepollo's virtual display: 0 as set on the PC, 1 always, 2 never.</summary>
        public int VirtualDisplay;
        /// <summary>Apollo's and Vibepollo's virtual display size in percent of the stream's (Artemis' resolution scale factor).</summary>
        public int ScaleFactor = 100;
        /// <summary>The interface language: empty for the TV's, or a code of I18n.Languages.</summary>
        public string Language = "";
        /// <summary>Asks GitHub once a day whether a newer Vibelight is out.</summary>
        public bool CheckUpdates = true;

        readonly string _path;

        Settings(string path) { _path = path; }

        /// <summary>The settings the app comes with (not tied to a file).</summary>
        public static Settings Defaults() => new Settings(null);

        public static Settings Load(string folder)
        {
            var s = new Settings(Path.Combine(folder, "settings.txt"));
            try
            {
                if (!File.Exists(s._path)) return s;
                var map = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(s._path))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                s.Apply(map);
                // 0.7.0 came with the adaptive bitrate on and saved the Vibepollo settings as they were: off, once.
                if (!map.ContainsKey("vibepollo_off"))
                {
                    s.LiveBitrate = s.AdaptiveBitrate = s.ContinuousAudio = false;
                    s.VirtualDisplay = 0;
                    s.ScaleFactor = 100;
                }
            }
            catch (Exception e)
            {
                Log.Warn("settings: " + e.Message);
            }
            return s;
        }

        /// <summary>Takes the values present in a key=value map (the file's keys); the others stay.</summary>
        public void Apply(IDictionary<string, string> map)
        {
            var s = this;
            int I(string k, int d) => map.TryGetValue(k, out var v) && int.TryParse(v, out var n) ? n : d;
            bool B(string k, bool d) => map.TryGetValue(k, out var v) ? v == "1" : d;
            s.Resolution = Math.Max(0, Math.Min(Resolutions.Length - 1, I("resolution", s.Resolution)));
            s.UnlockFrameRates = B("unlock_fps", s.UnlockFrameRates);
            s.Fps = I("fps", s.Fps);
            if (!s.UnlockFrameRates) s.Fps = Math.Min(s.Fps, FrameRates[FrameRates.Length - 1]);
            s.BitrateKbps = I("bitrate", s.BitrateKbps);
            if (map.ContainsKey("codec")) s.Codec = (VideoCodec)Math.Max(0, Math.Min(2, I("codec", (int)s.Codec)));
            else if (map.ContainsKey("hevc")) s.Codec = B("hevc", false) ? VideoCodec.Hevc : VideoCodec.H264;   // files from 0.1/0.2
            s.PlayAudioOnHost = B("audio_on_host", s.PlayAudioOnHost);
            s.TvGameMode = B("tv_game_mode", s.TvGameMode);
            s.TargetLeadMs = I("target_lead_ms", s.TargetLeadMs);
            s.PatchSps = B("patch_sps", s.PatchSps);
            if (map.ContainsKey("stats_mode")) s.StatsMode = Math.Max(0, Math.Min(StatsModes.Length - 1, I("stats_mode", s.StatsMode)));
            else if (map.ContainsKey("show_stats")) s.StatsMode = B("show_stats", false) ? 2 : 0;   // files up to 1.2
            s.LowLatency = B("low_latency", s.LowLatency);
            s.SkipPictureQuality = B("skip_picture_quality", s.SkipPictureQuality);
            s.DecoderHeadroom = B("decoder_headroom", s.DecoderHeadroom);
            s.PlayerGameMode = B("player_game_mode", s.PlayerGameMode);
            s.AudioInPlayer = B("audio_in_player", s.AudioInPlayer);
            s.AutoReconnect = B("auto_reconnect", s.AutoReconnect);
            s.PadMouseToggle = B("pad_mouse_toggle", s.PadMouseToggle);
            s.MouseRelative = B("mouse_relative", s.MouseRelative);
            s.Hdr = B("hdr", s.Hdr);
            s.OptimizeGameSettings = B("optimize_game_settings", s.OptimizeGameSettings);
            s.QuitAppAfter = B("quit_app_after", s.QuitAppAfter);
            s.AppOrder = Math.Max(0, Math.Min(AppOrders.Length - 1, I("app_order", s.AppOrder)));
            s.Rumble = B("rumble", s.Rumble);
            s.SwapMouseButtons = B("swap_mouse_buttons", s.SwapMouseButtons);
            s.FlipAB = B("flip_ab", s.FlipAB);
            s.FlipXY = B("flip_xy", s.FlipXY);
            s.ConnectionWarnings = B("connection_warnings", s.ConnectionWarnings);
            s.RecoverWithoutIdr = B("recover_without_idr", s.RecoverWithoutIdr);
            s.StickDeadzonePct = Math.Max(0, Math.Min(50, I("stick_deadzone", s.StickDeadzonePct)));
            s.ScrollStick = Math.Max(0, Math.Min(ScrollSticks.Length - 1, I("scroll_stick", s.ScrollStick)));
            s.RememberMouseMode = B("remember_mouse_mode", s.RememberMouseMode);
            s.MouseModeOn = B("mouse_mode_on", s.MouseModeOn);
            s.ReverseScroll = B("reverse_scroll", s.ReverseScroll);
            s.KeepAwake = B("keep_awake", s.KeepAwake);
            s.LiveBitrate = B("live_bitrate", s.LiveBitrate);
            s.AdaptiveBitrate = B("adaptive_bitrate", s.AdaptiveBitrate);
            s.ContinuousAudio = B("continuous_audio", s.ContinuousAudio);
            s.ViewOnly = B("view_only", s.ViewOnly);
            s.StreamSummary = B("stream_summary", s.StreamSummary);
            s.VirtualDisplay = Math.Max(0, Math.Min(VirtualDisplays.Length - 1, I("virtual_display", s.VirtualDisplay)));
            s.ScaleFactor = Math.Max(25, Math.Min(400, I("scale_factor", s.ScaleFactor)));
            if (map.TryGetValue("language", out var language)) s.Language = language;
            s.CheckUpdates = B("check_updates", s.CheckUpdates);
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(_path, new[]
                {
                    "resolution=" + Resolution, "fps=" + Fps, "unlock_fps=" + (UnlockFrameRates ? 1 : 0), "bitrate=" + BitrateKbps, "codec=" + (int)Codec,
                    "audio_on_host=" + (PlayAudioOnHost ? 1 : 0), "tv_game_mode=" + (TvGameMode ? 1 : 0),
                    "target_lead_ms=" + TargetLeadMs, "patch_sps=" + (PatchSps ? 1 : 0), "show_stats=" + (StatsMode == 2 ? 1 : 0), "stats_mode=" + StatsMode,
                    "low_latency=" + (LowLatency ? 1 : 0), "skip_picture_quality=" + (SkipPictureQuality ? 1 : 0), "decoder_headroom=" + (DecoderHeadroom ? 1 : 0),
                    "player_game_mode=" + (PlayerGameMode ? 1 : 0), "audio_in_player=" + (AudioInPlayer ? 1 : 0), "auto_reconnect=" + (AutoReconnect ? 1 : 0),
                    "pad_mouse_toggle=" + (PadMouseToggle ? 1 : 0), "mouse_relative=" + (MouseRelative ? 1 : 0), "hdr=" + (Hdr ? 1 : 0),
                    "optimize_game_settings=" + (OptimizeGameSettings ? 1 : 0), "quit_app_after=" + (QuitAppAfter ? 1 : 0), "app_order=" + AppOrder,
                    "rumble=" + (Rumble ? 1 : 0), "swap_mouse_buttons=" + (SwapMouseButtons ? 1 : 0), "flip_ab=" + (FlipAB ? 1 : 0),
                    "flip_xy=" + (FlipXY ? 1 : 0), "connection_warnings=" + (ConnectionWarnings ? 1 : 0),
                    "recover_without_idr=" + (RecoverWithoutIdr ? 1 : 0),
                    "stick_deadzone=" + StickDeadzonePct, "scroll_stick=" + ScrollStick, "remember_mouse_mode=" + (RememberMouseMode ? 1 : 0),
                    "mouse_mode_on=" + (MouseModeOn ? 1 : 0), "reverse_scroll=" + (ReverseScroll ? 1 : 0), "keep_awake=" + (KeepAwake ? 1 : 0),
                    "live_bitrate=" + (LiveBitrate ? 1 : 0), "continuous_audio=" + (ContinuousAudio ? 1 : 0), "vibepollo_off=1",
                    "adaptive_bitrate=" + (AdaptiveBitrate ? 1 : 0), "view_only=" + (ViewOnly ? 1 : 0), "stream_summary=" + (StreamSummary ? 1 : 0),
                    "virtual_display=" + VirtualDisplay, "scale_factor=" + ScaleFactor, "language=" + Language,
                    "check_updates=" + (CheckUpdates ? 1 : 0),
                });
            }
            catch (Exception e)
            {
                Log.Warn("settings: " + e.Message);
            }
        }

        public StreamConfig ToConfig() => new StreamConfig
        {
            Width = Resolutions[Resolution].w,
            Height = Resolutions[Resolution].h,
            Fps = Fps,
            BitrateKbps = BitrateKbps > 0 ? BitrateKbps : AutoBitrateKbps(),
            Codec = Codec,
            PlayAudioOnHost = PlayAudioOnHost,
            OptimizeGameSettings = OptimizeGameSettings,
            Hdr = Hdr && Codec != VideoCodec.H264,
            ColorSpace = Hdr && Codec != VideoCodec.H264 ? 2 : 1,   // Rec.2020 for HDR
            ContinuousAudio = ContinuousAudio,
            VirtualDisplay = VirtualDisplay == 1 ? true : VirtualDisplay == 2 ? false : (bool?)null,
            ScaleFactor = ScaleFactor,
            ReferenceFrameInvalidation = RecoverWithoutIdr,
        };

        public Media.PlayerOptions ToPlayerOptions() => new Media.PlayerOptions
        {
            TargetLeadMs = TargetLeadMs,
            PatchSps = PatchSps,
            LowLatency = LowLatency,
            SkipPictureQuality = SkipPictureQuality,
            DecoderHeadroom = DecoderHeadroom,
            GameMode = PlayerGameMode,
            AudioInPlayer = AudioInPlayer && !PlayAudioOnHost,
        };

        /// <summary>Copies every setting from another instance (restore the defaults).</summary>
        public void CopyFrom(Settings d)
        {
            Resolution = d.Resolution; Fps = d.Fps; UnlockFrameRates = d.UnlockFrameRates; BitrateKbps = d.BitrateKbps; Codec = d.Codec;
            PlayAudioOnHost = d.PlayAudioOnHost; TvGameMode = d.TvGameMode; TargetLeadMs = d.TargetLeadMs;
            PatchSps = d.PatchSps; StatsMode = d.StatsMode; LowLatency = d.LowLatency;
            SkipPictureQuality = d.SkipPictureQuality; DecoderHeadroom = d.DecoderHeadroom;
            PlayerGameMode = d.PlayerGameMode; AudioInPlayer = d.AudioInPlayer; AutoReconnect = d.AutoReconnect;
            PadMouseToggle = d.PadMouseToggle; MouseRelative = d.MouseRelative; Hdr = d.Hdr;
            OptimizeGameSettings = d.OptimizeGameSettings; QuitAppAfter = d.QuitAppAfter; AppOrder = d.AppOrder;
            Rumble = d.Rumble; SwapMouseButtons = d.SwapMouseButtons; FlipAB = d.FlipAB; FlipXY = d.FlipXY;
            ConnectionWarnings = d.ConnectionWarnings; RecoverWithoutIdr = d.RecoverWithoutIdr;
            StickDeadzonePct = d.StickDeadzonePct; ScrollStick = d.ScrollStick; RememberMouseMode = d.RememberMouseMode;
            MouseModeOn = d.MouseModeOn; ReverseScroll = d.ReverseScroll; KeepAwake = d.KeepAwake;
            AdaptiveBitrate = d.AdaptiveBitrate; LiveBitrate = d.LiveBitrate; ContinuousAudio = d.ContinuousAudio; ViewOnly = d.ViewOnly; StreamSummary = d.StreamSummary;
            VirtualDisplay = d.VirtualDisplay; ScaleFactor = d.ScaleFactor; Language = d.Language;
            CheckUpdates = d.CheckUpdates;
        }

        /// <summary>
        /// The automatic bitrate, brightcraft/moonlight-tizen's "optimize bitrate": width × height × fps / 8309
        /// (6630.5 with HDR), times 1 for H.264, 0.6 for HEVC and 0.4 for AV1. 1080p60 H.264 gives 15 Mbps, 4K60 HEVC 36.
        /// </summary>
        public int AutoBitrateKbps()
        {
            var (w, h) = Resolutions[Resolution];
            bool hdr = Hdr && Codec != VideoCodec.H264;
            double codec = Codec == VideoCodec.Av1 ? 0.4 : Codec == VideoCodec.Hevc ? 0.6 : 1.0;
            double kbps = (double)w * h * Fps / (hdr ? 6630.5 : 8309) * codec;
            return Math.Clamp((int)Math.Round(kbps / 1000) * 1000, 5000, 150000);
        }

        /// <summary>The rates the Frame rate setting steps through.</summary>
        public int[] OfferedFrameRates => UnlockFrameRates ? UnlockedFrameRates : FrameRates;

        /// <summary>Turns "Unlock all frame rates" on or off; off, a rate above 120 comes back to 120.</summary>
        public void SetUnlockFrameRates(bool on)
        {
            UnlockFrameRates = on;
            if (!on) Fps = Math.Min(Fps, FrameRates[FrameRates.Length - 1]);
        }

        public string BitrateText() => BitrateKbps > 0 ? BitrateKbps / 1000 + " Mbps" : T("Auto ({0} Mbps)", AutoBitrateKbps() / 1000);

        public static string CodecName(VideoCodec c) => c == VideoCodec.Av1 ? "AV1" : c == VideoCodec.Hevc ? "HEVC" : "H.264";

        /// <summary>The next value of a list, wrapping around; for the left and right keys in the settings screen.</summary>
        public static int Step(int[] values, int current, int direction)
        {
            int i = Array.IndexOf(values, current);
            if (i < 0) i = 0;
            return values[(i + direction + values.Length) % values.Length];
        }
    }
}
