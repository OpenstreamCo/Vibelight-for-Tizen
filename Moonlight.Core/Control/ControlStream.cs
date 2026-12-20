using System;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Moonlight.Core.Control
{
    /// <summary>
    /// The control stream (ENet on the control port), with Sunshine's AES-GCM encryption V2: IDR requests, the
    /// periodic ping, input packets, and host messages (rumble, HDR, termination). Port of ControlStream.c for
    /// appversion 7.1.431+ ("Gen7Enc").
    /// </summary>
    public sealed class ControlStream : IDisposable
    {
        public const byte ChannelGeneric = 0, ChannelUrgent = 1, ChannelKeyboard = 2, ChannelMouse = 3, ChannelGamepadBase = 0x10;
        const int ChannelCount = 0x30;

        const ushort TypeRequestIdr = 0x0302, TypeStartB = 0x0307, TypeInvalidateRefs = 0x0301, TypeInput = 0x0206,
                     TypePeriodicPing = 0x0200, TypeRumble = 0x010b, TypeTermination = 0x0109, TypeHdr = 0x010e,
                     TypeRumbleTriggers = 0x5500, TypeSetMotion = 0x5501, TypeSetLed = 0x5502, TypeAdaptiveTriggers = 0x5503;

        readonly ENetPeer _peer = new ENetPeer();
        // One cipher per direction, as moonlight-common-c keeps one context for each: sends encrypt on the caller's
        // thread (input, the ping timer, IDR requests) while host messages decrypt on the ENet thread. On Linux an
        // AesGcm is one OpenSSL context, and two threads using it at once give wrong tags (the host ends the session:
        // "Failed to verify tag") and throw (the ping timer's exception closed the app).
        readonly AesGcm _encrypt, _decrypt;
        readonly bool _encrypted;
        bool _pingFailed;
        readonly object _sendLock = new object();
        uint _seq;
        Timer _pingTimer;
        volatile bool _stopped;

        /// <summary>(controller, lowFreq, highFreq)</summary>
        public event Action<int, ushort, ushort> Rumble;
        public event Action<bool> HdrChanged;
        /// <summary>Host ended the session; the argument is the NVST error code (0x80030023 = closed normally).</summary>
        public event Action<uint> Terminated;
        public event Action<string> ConnectionLost;

        public int RoundTripTimeMs => _peer.RoundTripTimeMs;

        public ControlStream(byte[] aesKey, bool encrypted)
        {
            _encrypted = encrypted;
            if (encrypted)
            {
                _encrypt = new AesGcm(aesKey);
                _decrypt = new AesGcm(aesKey);
            }
            _peer.Received += OnReceived;
            _peer.Disconnected += reason => { if (!_stopped) ConnectionLost?.Invoke(reason); };
        }

        public async Task StartAsync(IPEndPoint control, uint connectData, CancellationToken ct)
        {
            await _peer.ConnectAsync(control, ChannelCount, connectData, 10000, ct).ConfigureAwait(false);
            _peer.SetTimeout(10000);
            // Start A (an IDR request) and Start B, as moonlight-common-c does.
            Send(TypeRequestIdr, new byte[] { 0, 0 }, ChannelUrgent, true);
            Send(TypeStartB, new byte[] { 0 }, ChannelGeneric, true);
            _pingTimer = new Timer(_ => SendPeriodicPing(), null, 100, 100);
        }

        void SendPeriodicPing()
        {
            if (_stopped) return;
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, 4);
            // On a timer thread an exception would close the app: a failed ping is only logged, once.
            try
            {
                Send(TypePeriodicPing, payload, ChannelGeneric, true);
            }
            catch (Exception e)
            {
                if (!_pingFailed) Log.Warn("control: periodic ping failed: " + e.Message);
                _pingFailed = true;
            }
        }

        public void RequestIdrFrame()
        {
            Log.Info("control: requesting an IDR frame");
            Send(TypeRequestIdr, new byte[] { 0, 0 }, ChannelUrgent, true);
        }

        /// <summary>Asks the host to stop referencing frames firstFrame..lastFrame (reference frame invalidation).</summary>
        public void InvalidateReferenceFrames(uint firstFrame, uint lastFrame)
        {
            var payload = new byte[24];
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(0), firstFrame);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), lastFrame);
            Send(TypeInvalidateRefs, payload, ChannelUrgent, true);
        }

        public void SendInput(ReadOnlySpan<byte> packet, byte channel, bool reliable = true)
        {
            Send(TypeInput, packet, channel, reliable);
        }

        void Send(ushort type, ReadOnlySpan<byte> payload, byte channel, bool reliable)
        {
            if (_stopped || !_peer.IsConnected) return;
            byte[] packet;
            lock (_sendLock)
            {
                if (!_encrypted)
                {
                    packet = new byte[4 + payload.Length];
                    BinaryPrimitives.WriteUInt16LittleEndian(packet, type);
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)payload.Length);
                    payload.CopyTo(packet.AsSpan(4));
                }
                else
                {
                    // LE16 0x0001 | LE16 length | LE32 seq | tag[16] | AES-GCM(LE16 type | LE16 paylen | payload)
                    int plainLength = 4 + payload.Length;
                    Span<byte> plain = plainLength <= 512 ? stackalloc byte[plainLength] : new byte[plainLength];
                    BinaryPrimitives.WriteUInt16LittleEndian(plain, type);
                    BinaryPrimitives.WriteUInt16LittleEndian(plain.Slice(2), (ushort)payload.Length);
                    payload.CopyTo(plain.Slice(4));
                    packet = new byte[8 + 16 + plainLength];
                    uint seq = _seq++;
                    BinaryPrimitives.WriteUInt16LittleEndian(packet, 0x0001);
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)(4 + 16 + plainLength));
                    BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), seq);
                    Span<byte> iv = stackalloc byte[12];
                    BinaryPrimitives.WriteUInt32LittleEndian(iv, seq);
                    iv[10] = (byte)'C';   // client originated
                    iv[11] = (byte)'C';   // control stream
                    _encrypt.Encrypt(iv, plain, packet.AsSpan(24), packet.AsSpan(8, 16));
                }
                _peer.Send(channel, packet, reliable);
            }
        }

        void OnReceived(byte channel, byte[] data)
        {
            ushort type;
            ReadOnlySpan<byte> payload;
            if (_encrypted)
            {
                if (data.Length < 2) return;
                ushort headerType = BinaryPrimitives.ReadUInt16LittleEndian(data);
                int headerSize, cipherLength;
                uint seq;
                if (headerType == 0x0001 && data.Length >= 24)
                {
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
                    seq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
                    headerSize = 8;
                    cipherLength = length - 4 - 16;
                }
                else if (headerType == 0x0002 && data.Length >= 26)
                {
                    int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2));
                    seq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(6));
                    headerSize = 10;
                    cipherLength = length - 4 - 16;
                }
                else
                {
                    Log.Warn($"control: unexpected header type {headerType:x4}");
                    return;
                }
                if (cipherLength < 2 || headerSize + 16 + cipherLength > data.Length) return;
                var plain = new byte[cipherLength];
                Span<byte> iv = stackalloc byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(iv, seq);
                iv[10] = (byte)'H';   // host originated
                iv[11] = (byte)'C';
                try
                {
                    _decrypt.Decrypt(iv, data.AsSpan(headerSize + 16, cipherLength), data.AsSpan(headerSize, 16), plain);
                }
                catch (CryptographicException)
                {
                    Log.Warn("control: message failed authentication");
                    return;
                }
                type = BinaryPrimitives.ReadUInt16LittleEndian(plain);
                if (headerType == 0x0001)
                {
                    int paylen = plain.Length >= 4 ? BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(2)) : 0;
                    payload = plain.AsSpan(4, Math.Min(paylen, Math.Max(0, plain.Length - 4)));
                }
                else
                {
                    payload = plain.AsSpan(2);
                }
            }
            else
            {
                if (data.Length < 2) return;
                type = BinaryPrimitives.ReadUInt16LittleEndian(data);
                payload = data.AsSpan(Math.Min(4, data.Length));
            }
            Handle(type, payload);
        }

        void Handle(ushort type, ReadOnlySpan<byte> p)
        {
            switch (type)
            {
                case TypeRumble when p.Length >= 10:
                    Rumble?.Invoke(BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(4)),
                        BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(6)), BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(8)));
                    break;
                case TypeHdr when p.Length >= 1:
                    HdrChanged?.Invoke(p[0] != 0);
                    break;
                case TypeTermination:
                {
                    uint code = p.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(p) : 0x80030023;
                    Log.Info($"control: host terminated the session (0x{code:x8})");
                    Terminated?.Invoke(code);
                    break;
                }
                case TypeRumbleTriggers:
                case TypeSetMotion:
                case TypeSetLed:
                case TypeAdaptiveTriggers:
                    break;
                default:
                    Log.Info($"control: message type {type:x4} ({p.Length} bytes)");
                    break;
            }
        }

        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            _pingTimer?.Dispose();
            _peer.Disconnect();
        }

        public void Dispose()
        {
            Stop();
            _peer.Dispose();
            _encrypt?.Dispose();
            _decrypt?.Dispose();
        }
    }
}
