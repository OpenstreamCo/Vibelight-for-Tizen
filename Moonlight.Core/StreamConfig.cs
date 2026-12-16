using System.Security.Cryptography;

namespace Moonlight.Core
{
    public enum VideoCodec { H264, Hevc, Av1 }

    /// <summary>What we ask the host for. Mirrors the fields of moonlight-common-c's STREAM_CONFIGURATION we use.</summary>
    public sealed class StreamConfig
    {
        public int Width = 1920;
        public int Height = 1080;
        public int Fps = 60;
        public int BitrateKbps = 20000;
        /// <summary>Video payload per packet; a multiple of 16. 1392 keeps packets under a 1500 MTU.</summary>
        public int PacketSize = 1392;
        public VideoCodec Codec = VideoCodec.H264;
        public bool PlayAudioOnHost;
        /// <summary>sops=1: the host may change the PC's resolution (Sunshine's display device settings) and game settings.</summary>
        public bool OptimizeGameSettings;
        /// <summary>
        /// Vibepollo and the OpenStreamMS Sunshine (continuousAudio; not Apollo): ask the host to send silence when nothing
        /// plays, so the audio path never stops and restarts. Only sent when on.
        /// </summary>
        public bool ContinuousAudio;
        /// <summary>
        /// Vibepollo/Apollo (virtualDisplay): null leaves it to the host's own setting; true asks for a virtual display made
        /// for this stream (its size and refresh rate), false for none.
        /// </summary>
        public bool? VirtualDisplay;
        /// <summary>
        /// Vibepollo/Apollo (scaleFactor): the virtual display's size in percent of the stream's. 150 renders at 1.5× and
        /// scales down to the stream (sharper, heavier); 50 renders at half (lighter). Only with a virtual display.
        /// </summary>
        public int ScaleFactor = 100;
        /// <summary>Colour space for encoderCscMode: 0 Rec.601, 1 Rec.709, 2 Rec.2020.</summary>
        public int ColorSpace = 1;
        /// <summary>0 limited, 1 full range.</summary>
        public int ColorRange = 0;
        /// <summary>
        /// HDR10: 10-bit HEVC (Main10) or AV1 with PQ. The host only sends HDR while its display is in HDR mode; otherwise
        /// it is 10-bit SDR. Turned off at start when the host's encoder has no 10-bit mode for the codec.
        /// </summary>
        public bool Hdr;
        /// <summary>
        /// Recover from a lost frame with the host's next frame instead of a full IDR (reference frame invalidation), as
        /// Moonlight does. Only used when the host offers it (Sunshine with NVENC): the RTSP setup then lets the encoder
        /// keep older frames as references, and the client asks it to stop using the frames it lost.
        /// </summary>
        public bool ReferenceFrameInvalidation = true;

        /// <summary>AES key for the control stream (rikey); also given to /launch.</summary>
        public byte[] RemoteInputAesKey = RandomBytes(16);
        public int RemoteInputKeyId = RandomNumberGenerator.GetInt32(int.MaxValue);

        static byte[] RandomBytes(int n)
        {
            var b = new byte[n];
            RandomNumberGenerator.Fill(b);
            return b;
        }
    }
}
