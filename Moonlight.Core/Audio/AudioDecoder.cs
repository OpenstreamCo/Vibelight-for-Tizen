using System;
using System.Runtime.InteropServices;
using Concentus;

namespace Moonlight.Core.Audio
{
    /// <summary>One Opus decoder for one stream. Used from a single thread.</summary>
    public interface IAudioDecoder : IDisposable
    {
        string Name { get; }

        /// <summary>
        /// Decodes one packet into interleaved PCM and returns the samples per channel, or a negative Opus error. An
        /// empty packet conceals a lost one with frameSize samples per channel.
        /// </summary>
        int Decode(ReadOnlySpan<byte> packet, Span<short> pcm, int frameSize);
    }

    public static class AudioDecoders
    {
        /// <summary>
        /// The system libopus when there is one, otherwise the managed Concentus. Tizen ships libopus.so.0 in /usr/lib,
        /// readable by every app. Measured on the TV on 2026-12-04 with 96 kbps stereo in 5 ms packets: libopus took
        /// 0.16 ms a packet and left no garbage. Concentus took 0.46 ms, forced a gen0 GC every 17 packets or so, and
        /// spent up to 200 ms on the first packets while the JIT compiled it, which broke the start of every stream.
        /// </summary>
        public static IAudioDecoder Create(int sampleRate, int channels)
        {
            var native = NativeOpusDecoder.TryCreate(sampleRate, channels, out string why);
            if (native != null) return native;
            Log.Info("audio: no system libopus (" + why + "), using the managed decoder");
            return new ManagedOpusDecoder(sampleRate, channels);
        }
    }

    sealed unsafe class NativeOpusDecoder : IAudioDecoder
    {
        static readonly string[] LibraryNames = { "libopus.so.0", "libopus.so", "opus" };

        readonly IntPtr _state;
        readonly int _channels;
        readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, int, short*, int, int, int> _decode;
        readonly delegate* unmanaged[Cdecl]<IntPtr, void> _destroy;
        bool _disposed;

        public string Name { get; }

        NativeOpusDecoder(string name, IntPtr state, int channels, IntPtr decode, IntPtr destroy)
        {
            Name = name;
            _state = state;
            _channels = channels;
            _decode = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, short*, int, int, int>)decode;
            _destroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)destroy;
        }

        public static NativeOpusDecoder TryCreate(int sampleRate, int channels, out string why)
        {
            IntPtr lib = IntPtr.Zero;
            string libName = null;
            foreach (var n in LibraryNames)
                if (NativeLibrary.TryLoad(n, out lib)) { libName = n; break; }
            if (lib == IntPtr.Zero) { why = "not found"; return null; }
            if (!NativeLibrary.TryGetExport(lib, "opus_decoder_create", out IntPtr create) ||
                !NativeLibrary.TryGetExport(lib, "opus_decode", out IntPtr decode) ||
                !NativeLibrary.TryGetExport(lib, "opus_decoder_destroy", out IntPtr destroy))
            {
                why = libName + " lacks the decoder functions";
                return null;
            }
            int error;
            IntPtr state = ((delegate* unmanaged[Cdecl]<int, int, int*, IntPtr>)create)(sampleRate, channels, &error);
            if (state == IntPtr.Zero || error != 0)
            {
                why = $"opus_decoder_create returned error {error}";
                return null;
            }
            string version = libName;
            if (NativeLibrary.TryGetExport(lib, "opus_get_version_string", out IntPtr getVersion))
                version = Marshal.PtrToStringAnsi(((delegate* unmanaged[Cdecl]<IntPtr>)getVersion)()) ?? libName;
            why = null;
            // The library stays loaded for the life of the process: it is shared and cheap, and unloading it could
            // pull it from under another decoder.
            return new NativeOpusDecoder(version + " (system)", state, channels, decode, destroy);
        }

        public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm, int frameSize)
        {
            if (_disposed) return -1;
            frameSize = Math.Min(frameSize, pcm.Length / _channels);   // frame_size is per channel and must fit
            fixed (byte* data = packet)
            fixed (short* output = pcm)
                return _decode(_state, packet.IsEmpty ? null : data, packet.Length, output, frameSize, 0);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _destroy(_state);
        }
    }

    sealed class ManagedOpusDecoder : IAudioDecoder
    {
        readonly IOpusDecoder _decoder;

        public string Name => "Concentus (managed)";

        public ManagedOpusDecoder(int sampleRate, int channels)
        {
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
            _decoder = OpusCodecFactory.CreateDecoder(sampleRate, channels, null);
        }

        public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm, int frameSize) => _decoder.Decode(packet, pcm, frameSize, false);

        public void Dispose() => (_decoder as IDisposable)?.Dispose();
    }
}
