using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Moonlight.Core.Control
{
    /// <summary>
    /// A minimal ENet 1.3 client peer, wire compatible with the ENet that Sunshine and moonlight-common-c use
    /// (no checksum, no compression). One peer, reliable and unreliable sends, ordered reliable delivery per
    /// channel, incoming fragments, acknowledgements, retransmission, pings and timeouts.
    /// </summary>
    public sealed class ENetPeer : IDisposable
    {
        // Commands and flags (enet/protocol.h)
        const byte CmdAck = 1, CmdConnect = 2, CmdVerifyConnect = 3, CmdDisconnect = 4, CmdPing = 5,
                   CmdSendReliable = 6, CmdSendUnreliable = 7, CmdSendFragment = 8, CmdSendUnsequenced = 9,
                   CmdBandwidthLimit = 10, CmdThrottleConfigure = 11, CmdSendUnreliableFragment = 12;
        const byte FlagAck = 0x80, FlagUnsequenced = 0x40;
        const ushort HeaderFlagSentTime = 0x8000, HeaderFlagCompressed = 0x4000, HeaderSessionMask = 0x3000;
        const int HeaderSessionShift = 12;
        const ushort MaxPeerId = 0xFFF;
        static readonly int[] CommandSizes = { 0, 8, 48, 44, 8, 4, 6, 8, 24, 8, 12, 16, 24 };

        const uint ThrottleInterval = 5000, ThrottleAcceleration = 2, ThrottleDeceleration = 2;
        const int PingIntervalMs = 500;

        public int Mtu { get; private set; } = 1392;
        public int RoundTripTimeMs => _rtt;
        public bool IsConnected => _state == State.Connected;

        /// <summary>Raised on the service thread for every packet delivered in order (channel, data).</summary>
        public event Action<byte, byte[]> Received;
        /// <summary>Raised once when the host disconnects or stops answering.</summary>
        public event Action<string> Disconnected;

        enum State { Idle, Connecting, Connected, Disconnecting, Closed }

        sealed class Outgoing
        {
            public byte Channel;
            public ushort Sequence;
            public byte[] Command;   // full command bytes (header + payload)
            public long FirstSent;
            public long LastSent;
            public int Attempts;
            public int Timeout;
        }

        sealed class Incoming
        {
            public byte Command;
            public byte[] Data;
            public ushort StartSequence;
            public uint FragmentCount, FragmentNumber, TotalLength, FragmentOffset;
        }

        sealed class Channel
        {
            public ushort OutgoingReliable;
            public ushort OutgoingUnreliable;
            public ushort IncomingReliable;
            public readonly Dictionary<ushort, Incoming> Pending = new Dictionary<ushort, Incoming>();
            public byte[] FragmentBuffer;
            public uint FragmentsLeft;
            public ushort FragmentStart;
        }

        readonly object _lock = new object();
        readonly List<Outgoing> _sent = new List<Outgoing>();
        readonly List<(byte channel, ushort seq, ushort sentTime)> _acks = new List<(byte, ushort, ushort)>();
        readonly List<byte[]> _outQueue = new List<byte[]>();
        Socket _socket;
        IPEndPoint _remote;
        Channel[] _channels;
        State _state;
        ushort _outgoingPeerId = MaxPeerId;
        byte _incomingSessionId = 0xFF, _outgoingSessionId = 0xFF;
        ushort _peerReliable;       // channel 0xFF sequence numbers (connect, ping, disconnect)
        uint _connectId;
        int _rtt = 100, _rttVariance = 50;
        long _lastReceive, _lastSend;
        int _timeoutMs = 10000;
        Thread _thread;
        volatile bool _stop;
        TaskCompletionSource<bool> _connected;
        string _disconnectReason;

        long Now => Clock.Milliseconds;

        public Task ConnectAsync(IPEndPoint remote, int channelCount, uint data, int timeoutMs, CancellationToken ct)
        {
            _remote = remote;
            _socket = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            _socket.ReceiveBufferSize = 256 * 1024;
            _channels = new Channel[channelCount];
            for (int i = 0; i < channelCount; i++) _channels[i] = new Channel();
            var id = new byte[4];
            RandomNumberGenerator.Fill(id);
            _connectId = BitConverter.ToUInt32(id, 0);
            _connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _lastReceive = Now;

            var cmd = new byte[48];
            cmd[0] = CmdConnect | FlagAck;
            cmd[1] = 0xFF;
            lock (_lock)
            {
                _state = State.Connecting;
                BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(2), ++_peerReliable);
                BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(4), 0);        // our incoming peer id
                cmd[6] = _incomingSessionId;
                cmd[7] = _outgoingSessionId;
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(8), (uint)Mtu);
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(12), 65536);   // window size
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(16), (uint)channelCount);
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(20), 0);       // incoming bandwidth: unlimited
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(24), 0);       // outgoing bandwidth: unlimited
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(28), ThrottleInterval);
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(32), ThrottleAcceleration);
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(36), ThrottleDeceleration);
                BitConverter.TryWriteBytes(cmd.AsSpan(40), _connectId);         // opaque, not byte swapped
                BinaryPrimitives.WriteUInt32BigEndian(cmd.AsSpan(44), data);
                QueueReliable(0xFF, _peerReliable, cmd);
                Flush();
            }

            _thread = new Thread(ServiceLoop) { IsBackground = true, Name = "ENet", Priority = ThreadPriority.AboveNormal };
            _thread.Start();

            var timeout = Task.Delay(timeoutMs, ct);
            return Task.WhenAny(_connected.Task, timeout).ContinueWith(t =>
            {
                if (t.Result != _connected.Task)
                {
                    Close("connect timeout");
                    throw new TimeoutException("ENet connection to the control port timed out");
                }
                if (!_connected.Task.Result) throw new System.IO.IOException("ENet connection refused: " + _disconnectReason);
            }, TaskScheduler.Default);
        }

        /// <summary>Sets how long the peer may stay silent before we give up.</summary>
        public void SetTimeout(int milliseconds) => _timeoutMs = milliseconds;

        public void Send(byte channel, ReadOnlySpan<byte> data, bool reliable)
        {
            if (channel >= _channels.Length) channel = 0;
            lock (_lock)
            {
                if (_state != State.Connected) return;
                if (data.Length > Mtu - 32) throw new ArgumentException("Control message larger than the MTU");
                var ch = _channels[channel];
                if (reliable)
                {
                    var cmd = new byte[6 + data.Length];
                    cmd[0] = CmdSendReliable | FlagAck;
                    cmd[1] = channel;
                    ushort seq = ++ch.OutgoingReliable;
                    ch.OutgoingUnreliable = 0;
                    BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(2), seq);
                    BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(4), (ushort)data.Length);
                    data.CopyTo(cmd.AsSpan(6));
                    QueueReliable(channel, seq, cmd);
                }
                else
                {
                    var cmd = new byte[8 + data.Length];
                    cmd[0] = CmdSendUnreliable;
                    cmd[1] = channel;
                    BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(2), ch.OutgoingReliable);
                    BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(4), ++ch.OutgoingUnreliable);
                    BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(6), (ushort)data.Length);
                    data.CopyTo(cmd.AsSpan(8));
                    _outQueue.Add(cmd);
                }
                Flush();
            }
        }

        /// <summary>Sends DISCONNECT and closes after a short wait for its acknowledgement.</summary>
        public void Disconnect()
        {
            lock (_lock)
            {
                if (_state != State.Connected) { Close("local close"); return; }
                var cmd = new byte[8];
                cmd[0] = CmdDisconnect | FlagAck;
                cmd[1] = 0xFF;
                BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(2), ++_peerReliable);
                QueueReliable(0xFF, _peerReliable, cmd);
                _state = State.Disconnecting;
                Flush();
            }
            for (int i = 0; i < 20 && _state == State.Disconnecting; i++) Thread.Sleep(10);
            Close("local disconnect");
        }

        void QueueReliable(byte channel, ushort seq, byte[] cmd)
        {
            _outQueue.Add(cmd);
            _sent.Add(new Outgoing { Channel = channel, Sequence = seq, Command = cmd, FirstSent = Now, LastSent = Now, Attempts = 1, Timeout = Math.Max(_rtt + 4 * _rttVariance, 30) });
        }

        /// <summary>Packs queued acknowledgements and commands into datagrams. Caller holds the lock.</summary>
        void Flush()
        {
            if (_socket == null || (_acks.Count == 0 && _outQueue.Count == 0)) return;
            var packet = new byte[Mtu];
            int len = 4;
            var commands = new List<byte[]>();
            foreach (var (channel, seq, sentTime) in _acks)
            {
                var ack = new byte[8];
                ack[0] = CmdAck;
                ack[1] = channel;
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(2), seq);
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(4), seq);
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(6), sentTime);
                commands.Add(ack);
            }
            _acks.Clear();
            commands.AddRange(_outQueue);
            _outQueue.Clear();

            foreach (var cmd in commands)
            {
                if (len + cmd.Length > packet.Length && len > 4)
                {
                    SendDatagram(packet, len);
                    len = 4;
                }
                Buffer.BlockCopy(cmd, 0, packet, len, cmd.Length);
                len += cmd.Length;
            }
            if (len > 4) SendDatagram(packet, len);
        }

        void SendDatagram(byte[] packet, int len)
        {
            ushort peerId = (ushort)(_outgoingPeerId | HeaderFlagSentTime);
            if (_outgoingPeerId < MaxPeerId) peerId |= (ushort)(_outgoingSessionId << HeaderSessionShift);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0), peerId);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)(Now & 0xFFFF));
            try
            {
                _socket.SendTo(packet, 0, len, SocketFlags.None, _remote);
                _lastSend = Now;
            }
            catch (Exception e)
            {
                Log.Warn("enet: send failed: " + e.Message);
            }
        }

        void ServiceLoop()
        {
            var buffer = new byte[4096];
            EndPoint from = new IPEndPoint(_remote.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            while (!_stop)
            {
                try
                {
                    if (_socket.Poll(5000, SelectMode.SelectRead))
                    {
                        int n = _socket.ReceiveFrom(buffer, ref from);
                        if (n > 0) HandleDatagram(buffer, n);
                    }
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.TimedOut)
                {
                    // ICMP port unreachable on Windows: keep going, the timeout logic decides.
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception e)
                {
                    Log.Warn("enet: receive: " + e.Message);
                }
                Service();
            }
        }

        void Service()
        {
            lock (_lock)
            {
                if (_state == State.Closed || _state == State.Idle) return;
                long now = Now;
                foreach (var o in _sent)
                {
                    if (now - o.LastSent < o.Timeout) continue;
                    if (now - o.FirstSent > _timeoutMs || (o.Attempts > 32 && now - o.FirstSent > 5000))
                    {
                        CloseLocked("timeout");
                        return;
                    }
                    o.Attempts++;
                    o.LastSent = now;
                    o.Timeout = Math.Min(o.Timeout * 2, 2000);
                    _outQueue.Add(o.Command);
                }
                if (_state == State.Connected && _sent.Count == 0 && now - _lastReceive >= PingIntervalMs && now - _lastSend >= PingIntervalMs / 2)
                {
                    var ping = new byte[4];
                    ping[0] = CmdPing | FlagAck;
                    ping[1] = 0xFF;
                    BinaryPrimitives.WriteUInt16BigEndian(ping.AsSpan(2), ++_peerReliable);
                    QueueReliable(0xFF, _peerReliable, ping);
                }
                if (_state == State.Connected && now - _lastReceive > _timeoutMs)
                {
                    CloseLocked("no data from host");
                    return;
                }
                Flush();
            }
        }

        void HandleDatagram(byte[] d, int length)
        {
            var delivered = new List<(byte, byte[])>();
            lock (_lock)
            {
                if (length < 2) return;
                ushort peerId = BinaryPrimitives.ReadUInt16BigEndian(d);
                bool hasSentTime = (peerId & HeaderFlagSentTime) != 0;
                if ((peerId & HeaderFlagCompressed) != 0) return;
                int sessionId = (peerId & HeaderSessionMask) >> HeaderSessionShift;
                peerId &= unchecked((ushort)~(HeaderFlagSentTime | HeaderFlagCompressed | HeaderSessionMask));
                if (peerId != 0 && peerId != MaxPeerId) return;
                if (_outgoingPeerId < MaxPeerId && sessionId != _incomingSessionId) return;
                int pos = hasSentTime ? 4 : 2;
                ushort sentTime = hasSentTime && length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(2)) : (ushort)0;
                _lastReceive = Now;

                while (pos + 4 <= length)
                {
                    byte command = d[pos];
                    int number = command & 0x0F;
                    if (number == 0 || number >= CommandSizes.Length) break;
                    int size = CommandSizes[number];
                    if (pos + size > length) break;
                    byte channel = d[pos + 1];
                    ushort seq = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(pos + 2));
                    int start = pos;
                    pos += size;
                    byte[] payload = null;
                    switch (number)
                    {
                        case CmdSendReliable:
                        {
                            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 4));
                            if (pos + dataLength > length) { pos = length; break; }
                            payload = d.AsSpan(pos, dataLength).ToArray();
                            pos += dataLength;
                            ReceiveReliable(channel, seq, new Incoming { Command = CmdSendReliable, Data = payload }, delivered);
                            break;
                        }
                        case CmdSendFragment:
                        {
                            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 6));
                            if (pos + dataLength > length) { pos = length; break; }
                            var inc = new Incoming
                            {
                                Command = CmdSendFragment,
                                StartSequence = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 4)),
                                FragmentCount = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(start + 8)),
                                FragmentNumber = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(start + 12)),
                                TotalLength = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(start + 16)),
                                FragmentOffset = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(start + 20)),
                                Data = d.AsSpan(pos, dataLength).ToArray(),
                            };
                            pos += dataLength;
                            ReceiveReliable(channel, seq, inc, delivered);
                            break;
                        }
                        case CmdSendUnreliable:
                        case CmdSendUnsequenced:
                        {
                            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 6));
                            if (pos + dataLength > length) { pos = length; break; }
                            delivered.Add((channel, d.AsSpan(pos, dataLength).ToArray()));
                            pos += dataLength;
                            break;
                        }
                        case CmdSendUnreliableFragment:
                        {
                            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 6));
                            pos += dataLength;  // not used by Sunshine; dropped
                            break;
                        }
                        case CmdAck:
                        {
                            ushort ackedSeq = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 4));
                            ushort ackedTime = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(start + 6));
                            HandleAck(channel, ackedSeq, ackedTime);
                            break;
                        }
                        case CmdVerifyConnect:
                            HandleVerifyConnect(d, start);
                            break;
                        case CmdDisconnect:
                            _disconnectReason = "host disconnected (data " + BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(start + 4)) + ")";
                            break;
                        case CmdPing:
                        case CmdBandwidthLimit:
                        case CmdThrottleConfigure:
                            break;
                    }
                    if ((command & FlagAck) != 0 && hasSentTime && _state != State.Closed)
                        _acks.Add((channel, seq, sentTime));
                    if (number == CmdDisconnect) break;
                }

                bool hostClosed = _disconnectReason != null && _state != State.Closed && _state != State.Connecting;
                Flush();
                if (hostClosed) CloseLocked(_disconnectReason);
                else if (_disconnectReason != null && _state == State.Connecting) CloseLocked(_disconnectReason);
            }
            foreach (var (channel, data) in delivered)
            {
                try { Received?.Invoke(channel, data); }
                catch (Exception e) { Log.Error("enet: handler failed: " + e); }
            }
        }

        void ReceiveReliable(byte channelId, ushort seq, Incoming inc, List<(byte, byte[])> delivered)
        {
            if (channelId >= _channels.Length || _state != State.Connected) return;
            var ch = _channels[channelId];
            int ahead = (ushort)(seq - ch.IncomingReliable);
            if (ahead == 0 || ahead >= 0x8000) return;          // duplicate or old: only acknowledged
            if (!ch.Pending.ContainsKey(seq)) ch.Pending[seq] = inc;
            // Deliver in order.
            while (ch.Pending.TryGetValue((ushort)(ch.IncomingReliable + 1), out var next))
            {
                ch.IncomingReliable++;
                ch.Pending.Remove(ch.IncomingReliable);
                if (next.Command == CmdSendReliable)
                {
                    delivered.Add((channelId, next.Data));
                }
                else
                {
                    if (next.FragmentNumber == 0 || ch.FragmentBuffer == null || ch.FragmentStart != next.StartSequence)
                    {
                        ch.FragmentBuffer = new byte[next.TotalLength];
                        ch.FragmentsLeft = next.FragmentCount;
                        ch.FragmentStart = next.StartSequence;
                    }
                    if (next.FragmentOffset + next.Data.Length <= ch.FragmentBuffer.Length)
                        Buffer.BlockCopy(next.Data, 0, ch.FragmentBuffer, (int)next.FragmentOffset, next.Data.Length);
                    if (--ch.FragmentsLeft == 0)
                    {
                        delivered.Add((channelId, ch.FragmentBuffer));
                        ch.FragmentBuffer = null;
                    }
                }
            }
        }

        void HandleAck(byte channel, ushort seq, ushort sentTime)
        {
            int sample = (ushort)((Now & 0xFFFF) - sentTime);
            if (sample < 10000)
            {
                _rttVariance = (_rttVariance * 3 + Math.Abs(sample - _rtt)) / 4;
                _rtt = (_rtt * 7 + sample) / 8;
            }
            for (int i = 0; i < _sent.Count; i++)
            {
                var o = _sent[i];
                if (o.Channel == channel && o.Sequence == seq)
                {
                    _sent.RemoveAt(i);
                    if ((o.Command[0] & 0x0F) == CmdDisconnect && _state == State.Disconnecting) _state = State.Closed;
                    break;
                }
            }
        }

        void HandleVerifyConnect(byte[] d, int p)
        {
            if (_state != State.Connecting) return;
            uint channelCount = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 16));
            uint interval = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 28));
            uint accel = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 32));
            uint decel = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 36));
            uint connectId = BitConverter.ToUInt32(d, p + 40);
            if (channelCount < 1 || channelCount > 255 || interval != ThrottleInterval || accel != ThrottleAcceleration ||
                decel != ThrottleDeceleration || connectId != _connectId)
            {
                _disconnectReason = $"bad VERIFY_CONNECT (channels {channelCount}, throttle {interval}/{accel}/{decel}, connectID {connectId:x8} vs {_connectId:x8}): {Convert.ToHexString(d, p, 44)}";
                return;
            }
            _sent.RemoveAll(o => o.Channel == 0xFF && (o.Command[0] & 0x0F) == CmdConnect);
            if (channelCount < _channels.Length) Array.Resize(ref _channels, (int)channelCount);
            _outgoingPeerId = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p + 4));
            _incomingSessionId = d[p + 6];
            _outgoingSessionId = d[p + 7];
            uint mtu = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p + 8));
            if (mtu >= 576 && mtu < Mtu) Mtu = (int)mtu;
            _state = State.Connected;
            Log.Info($"enet: connected (peer {_outgoingPeerId}, mtu {Mtu}, {_channels.Length} channels)");
            _connected.TrySetResult(true);
        }

        void Close(string reason)
        {
            lock (_lock) CloseLocked(reason);
        }

        void CloseLocked(string reason)
        {
            if (_state == State.Closed && _stop) return;
            bool wasConnected = _state == State.Connected || _state == State.Disconnecting;
            _state = State.Closed;
            _stop = true;
            _disconnectReason ??= reason;
            _connected?.TrySetResult(false);
            if (wasConnected)
            {
                Log.Info("enet: closed: " + reason);
                ThreadPool.QueueUserWorkItem(_ => Disconnected?.Invoke(reason));
            }
        }

        public void Dispose()
        {
            Close("disposed");
            try { _socket?.Dispose(); } catch { }
            if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(500);
        }
    }
}
