using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Moonlight.Core.Audio
{
    public sealed class AudioStats
    {
        public long PacketsReceived, PacketsConcealed, LatePackets, DecodeErrors;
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
        long _lastArrivalMs;

        public AudioStats Stats { get; } = new AudioStats();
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

                if (n < 12 || buffer[1] != 97) continue;   // FEC (127) and anything else ignored
                ushort seq = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(2));
                Stats.PacketsReceived++;
                long arrival = Clock.Milliseconds;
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
                        try
                        {
                            int concealed = _decoder.Decode(ReadOnlySpan<byte>.Empty, pcm.AsSpan(), _samplesPerPacket);
                            Stats.PacketsConcealed++;
                            if (concealed > 0) Samples?.Invoke(pcm, concealed * Channels);
                            else if (concealed < 0) Stats.DecodeErrors++;
                        }
                        catch { Stats.DecodeErrors++; }
                    }
                }
                _lastSeq = seq;
                _haveSeq = true;
                try
                {
                    long t0 = Clock.Microseconds;
                    int samples = _decoder.Decode(buffer.AsSpan(12, n - 12), pcm.AsSpan(), 5760);
                    int took = (int)(Clock.Microseconds - t0);
                    if (took > Stats.MaxDecodeUs) Stats.MaxDecodeUs = took;
                    if (samples > 0)
                    {
                        _samplesPerPacket = samples;
                        Samples?.Invoke(pcm, samples * Channels);
                    }
                    else if (samples < 0)
                    {
                        Stats.DecodeErrors++;   // libopus returns its errors, Concentus throws them
                    }
                }
                catch (Exception)
                {
                    Stats.DecodeErrors++;
                }
            }
        }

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
