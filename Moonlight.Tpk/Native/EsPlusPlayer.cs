using System;
using System.Runtime.InteropServices;

namespace Moonlight.Tpk.Native
{
    /// <summary>
    /// Samsung's elementary-stream player (libesplusplayer.so, the library under Tizen.TV.Multimedia.ESPlayer), called
    /// directly. Values and layouts follow the current esplusplayer_capi.h ABI (Tizen 6.5 and later): functions return
    /// a Tizen error code (0 = ok), callbacks take user data and PTS are milliseconds. The app compares the struct
    /// sizes with the library's own before it submits anything.
    /// </summary>
    static class EsPlusPlayer
    {
        const string Lib = "libesplusplayer.so";
        const string Wl2 = "libecore_wl2.so.1";

        public const int StreamAudio = 0;
        public const int StreamVideo = 1;
        public const int DisplayOverlay = 1;
        public const int DisplayModeLetterBox = 0;
        public const int DisplayModeFullScreen = 2;
        public const int VideoMimeH264 = 2;
        public const int VideoMimeHevc = 3;
        public const int VideoMimeAv1 = 10;   // Tizen.TV.Multimedia.VideoMimeType.Av1 on the TV

        public const int SubmitNotPrepared = 0;
        public const int SubmitInvalidPacket = 1;
        public const int SubmitOutOfMemory = 2;
        public const int SubmitFull = 3;
        public const int SubmitSuccess = 4;

        public const int StateNone = 0, StateIdle = 1, StateReady = 2, StatePlaying = 3, StatePaused = 4;

        // esplusplayer_low_latency_mode flags, as the TV's own binding defines them (enum Tizen.TV.Multimedia.LowLatencyMode
        // in /usr/share/dotnet.tizen/framework/Tizen.TV.Multimedia.ESPlayer.dll). Set in the idle state, before prepare.
        public const int LowLatencyAudio = 0x1;
        public const int LowLatencyVideo = 0x10;                // the decoder hands frames out without its usual buffering
        public const int LowLatencyDisableSync = 0x100;         // render each frame when decoded, not when the clock reaches its PTS
        public const int LowLatencyDisablePreroll = 0x200;      // start without filling a pre-roll buffer first
        public const int LowLatencyDisableVideoQuality = 0x1000; // skip the picture-quality processing
        // Not in the TV's C# binding; read from the TV's libesplusplayer.so and libtrackrenderer.so (2026-12-04).
        // EsPlayer::SetLowLatencyMode refuses a mode holding all of 0x3011, and libtrackrenderer logs "GameMode and
        // DisableVideoQuality can't be set together": 0x2000 is the game mode, which wants Audio | Video with it. The
        // latency thresholds, catch-up and the low-latency PCM getters only work with it set (they test bit 13).
        // libtrackrenderer ties it to the TV's cloud-game picture mode (avoc_get_cloud_game_mode, "input lag mode"),
        // a high-performance decoder ("Low latency gamemode need to get high performance decoder") and, for PCM
        // audio, its mmpcmsink.
        public const int LowLatencyGameMode = 0x2000;

        public const int AudioMimePcmS16le = 8;   // Tizen.TV.Multimedia.AudioMimeType.PcmS16le

        public const int LatencyLow = 0, LatencyMid = 1, LatencyHigh = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct EsPacket
        {
            public int type;
            public IntPtr buffer;
            public uint bufferSize;
            public ulong pts;       // milliseconds
            public ulong duration;  // milliseconds
            public IntPtr matroskaColorInfo;
            public uint hdr10pMetadataSize;
            public IntPtr hdr10pMetadata;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct VideoStreamInfo
        {
            public IntPtr codecData;
            public uint codecDataLength;
            public int mimeType;
            public uint width;
            public uint height;
            public uint maxWidth;
            public uint maxHeight;
            public uint framerateNum;
            public uint framerateDen;
        }

        /// <summary>esplusplayer_audio_stream_info: 24 bytes on the TV (get_size_of_esplusplayer_audio_stream_info).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct AudioStreamInfo
        {
            public IntPtr codecData;
            public uint codecDataLength;
            public int mimeType;
            public uint bitrate;
            public uint channels;
            public uint sampleRate;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ErrorCb(int error, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void CountCb(ulong count, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void StreamCb(int streamType, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void BoolCb([MarshalAs(UnmanagedType.I1)] bool ok, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void VoidCb(IntPtr user);

        [DllImport(Lib)] public static extern IntPtr esplusplayer_create();
        [DllImport(Lib)] public static extern int esplusplayer_destroy(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_open(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_close(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_prepare_async(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_start(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_stop(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_get_state(IntPtr h);
        [DllImport(Lib)] public static extern int esplusplayer_get_playing_time(IntPtr h, out ulong ms);
        [DllImport(Lib)] public static extern int esplusplayer_set_ecore_display(IntPtr h, int type, IntPtr window, int x, int y, int width, int height);
        [DllImport(Lib)] public static extern int esplusplayer_set_display_mode(IntPtr h, int mode);
        [DllImport(Lib)] public static extern int esplusplayer_set_video_stream_info(IntPtr h, ref VideoStreamInfo info);
        [DllImport(Lib)] public static extern int esplusplayer_submit_packet(IntPtr h, ref EsPacket packet);
        [DllImport(Lib)] public static extern int esplusplayer_set_low_latency_mode(IntPtr h, int mode);
        [DllImport(Lib)] public static extern int esplusplayer_set_audio_stream_info(IntPtr h, ref AudioStreamInfo info);
        // Game mode only (see LowLatencyGameMode): the low-latency PCM sink's size, fill level (sample frames) and underruns.
        // Do not call these three: on the Tizen 9 TV the trackrenderer aborts the process (std::bad_optional_access) when
        // its audio sink does not answer the "support-low-latency-feature" query, instead of returning an error.
        [DllImport(Lib)] public static extern int esplusplayer_get_low_latency_pcm_buffer_size(IntPtr h, out ulong frames);
        [DllImport(Lib)] public static extern int esplusplayer_get_low_latency_pcm_current_buffer_level(IntPtr h, out ulong frames);
        [DllImport(Lib)] public static extern int esplusplayer_get_low_latency_pcm_underrun_count(IntPtr h, out ulong count);
        /// <summary>The decoder's time for one frame of the stream, in milliseconds (EsPlayer::GetDecodingTime(StreamType, int*)).</summary>
        [DllImport(Lib)] public static extern int esplusplayer_get_decoding_time(IntPtr h, int streamType, out int ms);
        [DllImport(Lib)] public static extern int esplusplayer_get_video_latency_status(IntPtr h, out int status);
        [DllImport(Lib)] public static extern int esplusplayer_set_video_frame_dropped_cb(IntPtr h, CountCb cb, IntPtr user);

        [DllImport(Lib)] public static extern int esplusplayer_set_error_cb(IntPtr h, ErrorCb cb, IntPtr user);
        [DllImport(Lib)] public static extern int esplusplayer_set_ready_to_prepare_cb(IntPtr h, StreamCb cb, IntPtr user);
        [DllImport(Lib)] public static extern int esplusplayer_set_prepare_async_done_cb(IntPtr h, BoolCb cb, IntPtr user);
        [DllImport(Lib)] public static extern int esplusplayer_set_eos_cb(IntPtr h, VoidCb cb, IntPtr user);
        [DllImport(Lib)] public static extern int esplusplayer_set_resource_conflicted_cb(IntPtr h, VoidCb cb, IntPtr user);

        [DllImport(Lib)] public static extern int get_size_of_esplusplayer_es_packet();
        [DllImport(Lib)] public static extern int get_size_of_esplusplayer_video_stream_info();
        [DllImport(Lib)] public static extern int get_size_of_esplusplayer_audio_stream_info();

        [DllImport(Wl2)] public static extern IntPtr ecore_wl2_connected_display_get(string name);
        [DllImport(Wl2)] public static extern IntPtr ecore_wl2_display_window_find(IntPtr display, uint id);

        public static string StateName(int s) =>
            s == 0 ? "None" : s == 1 ? "Idle" : s == 2 ? "Ready" : s == 3 ? "Playing" : s == 4 ? "Paused" : s.ToString();

        public static string SubmitName(int s) =>
            s == 0 ? "NotPrepared" : s == 1 ? "InvalidPacket" : s == 2 ? "OutOfMemory" : s == 3 ? "Full" : s == 4 ? "Success" : s.ToString();

        public static string ErrorName(int e)
        {
            switch (e)
            {
                case 0: return "None";
                case -12: return "OutOfMemory";
                case -13: return "PermissionDenied";
                case -22: return "InvalidParameter";
                case -38: return "InvalidOperation";
                case -26476510: return "InvalidState";
                case -26476501: return "NotPermitted";
                case -26476500: return "ResourceLimit";
                case -26476497: return "NotSupportedVideoCodec";
                case -26472440: return "NotSupportedFormat";
                case -26472439: return "Unknown";
                default: return e.ToString();
            }
        }

        /// <summary>The library's own struct size, or -1 when it does not export the helper.</summary>
        public static int NativeSize(Func<int> get)
        {
            try { return get(); }
            catch (EntryPointNotFoundException) { return -1; }
        }
    }

    /// <summary>
    /// The TV's game picture mode through the avoc client library: avoc_set_game_mode(save_type, mode).
    /// Observed on a TV (WMP/moonlight-tizen50-core, engine_avoc.c): (1, 1) turns it on as a temporary override;
    /// a full off needs (1, 0) and then (0, 0). A missing library or symbol is logged and ignored.
    /// </summary>
    static class GameMode
    {
        [DllImport("libavoc.so")] static extern int avoc_set_game_mode(int saveType, int mode);

        static bool _missing;

        public static string Set(bool on)
        {
            if (_missing) return "unavailable";
            try
            {
                if (on) return "on -> " + avoc_set_game_mode(1, 1);
                int a = avoc_set_game_mode(1, 0), b = avoc_set_game_mode(0, 0);
                return $"off -> {a}, {b}";
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                _missing = true;
                return "unavailable (" + e.GetType().Name + ")";
            }
        }
    }
}
