using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Moonlight.Core.Audio
{
    public sealed class AudioStats
    {
        public long PacketsReceived, PacketsConcealed, LatePackets;
        /// <summary>Packets (and concealments) the Opus decoder refused. A decoder that refuses them all plays nothing.</summary>
        public long DecodeErrors;
        /// <summary>
        /// Packets on the audio port that are neither audio (payload type 97) nor its FEC (127), which is expected and
        /// not used. A host sending something this client does not read shows up here, with nothing received.
        /// </summary>
        public long IgnoredPackets;
        /// <summary>Decoded packets the sound output (the Samples handler) failed on, by throwing.</summary>
        public long OutputErrors;
        /// <summary>Sequence numbers never seen (lost on the way); a host that stops sending leaves no gap here.</summary>
        public long MissingPackets;
        /// <summary>Longest wait between two packets since the last TakeMaxGap (the host sends one every 5 ms).</summary>
        public int MaxGapMs;
        /// <summary>Longest Opus decode since the last TakeMaxDecode, in microseconds.</summary>
        public int MaxDecodeUs;

        public int TakeMaxGap()
        {
            int g = MaxGapMs;
            MaxGapMs = 0;
            return g;
        }

        public int TakeMaxDecode()
        {
            int d = MaxDecodeUs;
            MaxDecodeUs = 0;
            return d;
        }
    }

    /// <summary>
    /// Receives the audio RTP stream (Opus, 48 kHz stereo, 5 ms packets, payload type 97) and decodes it with the
    /// system libopus (the managed Concentus where there is none, see AudioDecoders). Lost packets are concealed by Opus
    /// PLC; the host's audio FEC (type 127) is not used.
    /// </summary>
    public sealed class AudioStream : IDisposable
    {
        public const int SampleRate = 48000, Channels = 2;

        readonly IPEndPoint _host;
        readonly byte[] _pingPayload;
        readonly Socket _socket;
        readonly IAudioDecoder _decoder;
        Thread _receiveThread, _pingThread;
        volatile bool _stop;
        ushort _lastSeq;
        bool _haveSeq;
        int _samplesPerPacket = 240;
        long _lastArrivalMs, _startMs;

        public AudioStats Stats { get; } = new AudioStats();
        /// <summary>The local UDP port the host sends to (the one the pings go out from).</summary>
        public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint).Port;
        /// <summary>Interleaved 16-bit PCM (buffer, sample count including both channels). Raised on the receive thread.</summary>
        public event Action<short[], int> Samples;

        public AudioStream(IPEndPoint host, byte[] pingPayload)
        {
            _host = host;
            _pingPayload = pingPayload;
            _socket = new Socket(host.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try { _socket.ReceiveBufferSize = 512 * 1024; } catch { }
            try { Log.Info($"audio: socket receive buffer {_socket.ReceiveBufferSize} bytes"); } catch { }
            _socket.Bind(new IPEndPoint(host.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            _decoder = AudioDecoders.Create(SampleRate, Channels);
            Log.Info("audio: decoder " + _decoder.Name);
        }

        public void Start()
        {
            _startMs = Clock.Milliseconds;
            _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "AudioRecv", Priority = ThreadPriority.AboveNormal };
            _pingThread = new Thread(PingLoop) { IsBackground = true, Name = "AudioPing" };
            _receiveThread.Start();
            _pingThread.Start();
        }

        void PingLoop()
        {
            uint count = 0;
            var legacy = System.Text.Encoding.ASCII.GetBytes("PING");
            var ping = new byte[20];
            while (!_stop)
            {
                try
                {
                    if (_pingPayload != null)
                    {
                        Buffer.BlockCopy(_pingPayload, 0, ping, 0, 16);
                        BinaryPrimitives.WriteUInt32BigEndian(ping.AsSpan(16), ++count);
                        _socket.SendTo(ping, _host);
                    }
                    else
                    {
                        _socket.SendTo(legacy, _host);
                    }
                }
                catch (Exception e) when (!_stop)
                {
                    Log.Warn("audio: ping failed: " + e.Message);
                }
                for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(50);
            }
        }

        void ReceiveLoop()
        {
            var buffer = new byte[2048];
            var pcm = new short[5760 * Channels];
            while (!_stop)
            {
                int n;
                try
                {
                    if (!_socket.Poll(100_000, SelectMode.SelectRead)) continue;
                    n = _socket.Receive(buffer, 0, buffer.Length, SocketFlags.None);   // no per-packet IPEndPoint, as in VideoStream
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }
                catch (Exception) when (_stop) { break; }
                catch (ObjectDisposedException) { break; }

                if (n < 12 || buffer[1] != 97)
                {
                    if (n >= 12 && buffer[1] == 127) continue;   // FEC, not used
                    if (Stats.IgnoredPackets++ == 0)
                        Log.Warn($"audio: ignoring a packet that is not audio ({n} bytes, payload type {(n > 1 ? buffer[1] : -1)}); " +
                                 "the stats lines count them");
                    continue;
                }
                ushort seq = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
                long arrival = Clock.Milliseconds;
                if (Stats.PacketsReceived++ == 0)
                    Log.Info($"audio: first packet {arrival - _startMs} ms after the start (sequence {seq}, {n - 12} bytes of Opus)");
                if (_lastArrivalMs > 0 && arrival - _lastArrivalMs > Stats.MaxGapMs) Stats.MaxGapMs = (int)(arrival - _lastArrivalMs);
                _lastArrivalMs = arrival;
                if (_haveSeq)
                {
                    int ahead = (ushort)(seq - _lastSeq);
                    if (ahead == 0 || ahead >= 0x8000) { Stats.LatePackets++; continue; }
                    Stats.MissingPackets += ahead - 1;
                    // Conceal up to 10 lost packets (50 ms); a longer gap just restarts.
                    for (int lost = 1; lost < ahead && lost <= 10; lost++)
                    {
                        int concealed = Decode(ReadOnlySpan<byte>.Empty, pcm, _samplesPerPacket);
                        if (concealed < 0) continue;
                        Stats.PacketsConcealed++;
                        if (concealed > 0) Deliver(pcm, concealed * Channels);
                    }
                }
                _lastSeq = seq;
                _haveSeq = true;
                long t0 = Clock.Microseconds;
                int samples = Decode(buffer.AsSpan(12, n - 12), pcm, 5760);
                int took = (int)(Clock.Microseconds - t0);
                if (took > Stats.MaxDecodeUs) Stats.MaxDecodeUs = took;
                if (samples > 0)
                {
                    _samplesPerPacket = samples;
                    Deliver(pcm, samples * Channels);
                }
            }
        }

        /// <summary>
        /// Decodes one packet (an empty one conceals a lost packet) and returns the samples per channel, or -1 when the
        /// decoder refused it. libopus returns its errors and Concentus throws them; the first one goes to the log.
        /// </summary>
        int Decode(ReadOnlySpan<byte> packet, short[] pcm, int frameSize)
        {
            string why;
            try
            {
                int samples = _decoder.Decode(packet, pcm.AsSpan(), frameSize);
                if (samples >= 0) return samples;
                why = OpusError(samples);
            }
            catch (Exception e)
            {
                why = e.GetType().Name + ": " + e.Message;
            }
            if (Stats.DecodeErrors++ == 0)
            {
                string what = packet.IsEmpty
                    ? "to conceal a lost packet"
                    : $"a packet of {packet.Length} bytes starting {Hex.Encode(packet.Slice(0, Math.Min(8, packet.Length)))}";
                Log.Warn($"audio: {_decoder.Name} refused {what}: {why}; the stats lines count them");
            }
            return -1;
        }

        /// <summary>Hands decoded samples to the sound output; its failures are counted apart from the decoder's.</summary>
        void Deliver(short[] pcm, int count)
        {
            try
            {
                Samples?.Invoke(pcm, count);
            }
            catch (Exception e)
            {
                if (Stats.OutputErrors++ == 0) Log.Warn("audio: the sound output failed: " + e);
            }
        }

        static string OpusError(int code) => code switch
        {
            -1 => "OPUS_BAD_ARG",
            -2 => "OPUS_BUFFER_TOO_SMALL",
            -3 => "OPUS_INTERNAL_ERROR",
            -4 => "OPUS_INVALID_PACKET",
            -5 => "OPUS_UNIMPLEMENTED",
            -6 => "OPUS_INVALID_STATE",
            -7 => "OPUS_ALLOC_FAIL",
            _ => "error " + code,
        };

        public void Dispose()
        {
            _stop = true;
            try { _socket.Dispose(); } catch { }
            bool receiving = _receiveThread != null && !_receiveThread.Join(500);
            _pingThread?.Join(500);
            if (!receiving) _decoder.Dispose();   // a receive thread still inside Decode keeps its decoder
        }
    }
}
