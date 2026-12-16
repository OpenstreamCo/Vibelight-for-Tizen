using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Moonlight.Core.Video
{
    /// <summary>A complete access unit (Annex B), without Sunshine's 8-byte frame header.</summary>
    public sealed class VideoFrame
    {
        public byte[] Data;
        public int Length;
        public bool IsIdr;
        public uint FrameIndex;
        public uint RtpTimestamp;
        /// <summary>When the first packet of the frame arrived (Clock.Microseconds).</summary>
        public long ReceiveTimeUs;
        /// <summary>When the frame was complete (its last packet, or FEC), just before FrameReady.</summary>
        public long CompleteTimeUs;
        /// <summary>Host encode+capture latency in tenths of a millisecond, from the frame header.</summary>
        public int HostProcessingLatency;
        /// <summary>Data is rented from ArrayPool&lt;byte&gt;.Shared (and may be longer than Length).</summary>
        public bool Pooled;

        /// <summary>
        /// Hands Data back to the pool; the frame must not be read afterwards. A consumer that keeps frames simply never
        /// calls it. Why it matters: a 4K frame (150 KB and up) lands in the large object heap, and on the TV's .NET 6
        /// (non-concurrent GC) every few of them set off a blocking gen2 collection of 20-75 ms that stops the network,
        /// video and audio threads alike.
        /// </summary>
        public void Release()
        {
            var d = Data;
            if (!Pooled || d == null) return;
            Pooled = false;
            Data = null;
            ArrayPool<byte>.Shared.Return(d);
        }
    }

    public sealed class VideoStats
    {
        public long PacketsReceived, PacketsRecovered, FramesComplete, FramesLost, IdrRequests;
        /// <summary>Reference frame invalidation: requests sent, and frames that recovered the stream without an IDR.</summary>
        public long Invalidations, Recoveries;
        public long FecValidations, FecValidationFailures;
        public long Bytes;
    }

    /// <summary>
    /// Receives the video RTP stream, recovers lost packets with the FEC parity Sunshine sends (one to four FEC
    /// blocks per frame), and reassembles frames. Port of the logic in RtpVideoQueue.c and VideoDepacketizer.c.
    /// After a lost frame, the frames that follow it are dropped until the stream can be decoded again: from the host's
    /// first frame after a reference frame invalidation (frame type 5, or 4 for intra refresh) when the host takes them,
    /// otherwise from an IDR. Like moonlight-common-c, the host is asked only once a frame gets through again: while the
    /// network still loses packets, a request only brings an IDR burst that is lost too, and adds to the congestion.
    /// </summary>
    public sealed class VideoStream : IDisposable
    {
        const int MaxRtpHeader = 16;
        const int NvHeader = 16;
        const byte FlagContainsPicData = 0x1, FlagEof = 0x2, FlagSof = 0x4;

        readonly IPEndPoint _host;
        readonly VideoCodec _codec;
        readonly byte[] _pingPayload;
        readonly int _blockSize;
        readonly Socket _socket;
        Thread _receiveThread, _pingThread;
        volatile bool _stop;

        public VideoStats Stats { get; } = new VideoStats();
        /// <summary>Raised on the receive thread. The handler owns the frame's buffer.</summary>
        public event Action<VideoFrame> FrameReady;
        /// <summary>Raised when a frame was lost and an IDR frame is needed.</summary>
        public event Action IdrNeeded;
        /// <summary>
        /// Raised when frames first..last can't be decoded and the host should encode its next frame without them
        /// (reference frame invalidation). Only with <see cref="ReferenceFrameInvalidation"/>.
        /// </summary>
        public event Action<uint, uint> InvalidateReferenceFrames;
        /// <summary>
        /// The host takes reference frame invalidation requests and may keep older frames as references: recover from a
        /// lost frame with its next frame instead of a full IDR. Set before Start.
        /// </summary>
        public bool ReferenceFrameInvalidation { get; set; }
        /// <summary>Drops one data packet now and then and checks FEC recovers it (testing only).</summary>
        public bool FecValidation { get; set; }
        /// <summary>Drops this percentage of received packets on purpose (testing FEC and IDR recovery).</summary>
        public int DropPercent { get; set; }
        public long LastPacketTimeMs { get; private set; }

        // Frame assembly state
        sealed class Block
        {
            public int DataShards, ParityShards;
            public ushort LowestSeq;
            public byte[][] Shards;
            public int[] Lengths;
            public int Received, ReceivedData;
            public bool Complete;
            public byte RtpHeaderByte;
            public uint Timestamp, Ssrc;
            public int DataOffset;
        }

        bool _haveFrame;
        uint _frameIndex;
        int _lastBlock;
        readonly Block[] _blocks = new Block[4];
        long _frameFirstPacketUs;
        // Recovery state (moonlight-common-c's VideoDepacketizer.c).
        bool _waitingForIdr = true;            // only an IDR can be decoded now
        bool _waitingForRecovery;              // or, with invalidation, the host's first frame after an invalidation
        bool _waitingForNextComplete;          // a frame was lost: ask the host once a whole frame gets through again
        bool _idrDelivered;
        uint _firstUndelivered;                // the first frame the decoder hasn't got since the last one delivered
        int _consecutiveDrops;
        long _lastIdrRequestMs = -10000;
        uint _lastDeliveredFrame;
        bool _deliveredAny;
        /// <summary>Frames lost or dropped in a row before asking for an IDR whatever the mode (moonlight-common-c's limit).</summary>
        const int ConsecutiveDropLimit = 120;
        /// <summary>While waiting for an IDR, ask again after this long without a request (a lost request or IDR).</summary>
        const int IdrRetryMs = 1000;
        readonly Random _random = new Random(1);
        readonly Random _dropRandom = new Random(2);
        readonly Dictionary<(uint, int), (byte[][] data, int dataShards, int parityShards)> _validation = new Dictionary<(uint, int), (byte[][], int, int)>();

        public VideoStream(IPEndPoint host, byte[] pingPayload, int packetSize, VideoCodec codec)
        {
            _codec = codec;
            _host = host;
            _pingPayload = pingPayload;
            _blockSize = packetSize + MaxRtpHeader;
            _socket = new Socket(host.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try { _socket.ReceiveBufferSize = 8 * 1024 * 1024; } catch { }
            try { Log.Info($"video: socket receive buffer {_socket.ReceiveBufferSize} bytes"); } catch { }
            _socket.Bind(new IPEndPoint(host.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        }

        public void Start()
        {
            _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "VideoRecv", Priority = ThreadPriority.Highest };
            _pingThread = new Thread(PingLoop) { IsBackground = true, Name = "VideoPing" };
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
                    Log.Warn("video: ping failed: " + e.Message);
                }
                for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(50);
            }
        }

        void ReceiveLoop()
        {
            // Receive, not ReceiveFrom: the sender's address is not used, and ReceiveFrom makes a SocketAddress and an
            // IPEndPoint per packet (6000 a second at 70 Mbps), garbage the TV's GC then has to stop the threads for.
            byte[] buffer = ArrayPool<byte>.Shared.Rent(_blockSize + 64);
            while (!_stop)
            {
                int n;
                try
                {
                    if (!_socket.Poll(100_000, SelectMode.SelectRead)) continue;
                    n = _socket.Receive(buffer, 0, buffer.Length, SocketFlags.None);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }
                catch (Exception) when (_stop) { break; }
                catch (ObjectDisposedException) { break; }

                if (n < 12 + NvHeader) continue;
                if (DropPercent > 0 && _dropRandom.Next(100) < DropPercent) continue;
                LastPacketTimeMs = Clock.Milliseconds;
                Stats.PacketsReceived++;
                Stats.Bytes += n;
                try
                {
                    if (AddPacket(buffer, n)) buffer = ArrayPool<byte>.Shared.Rent(_blockSize + 64);
                }
                catch (Exception e)
                {
                    Log.Error("video: packet handling failed: " + e);
                }
            }
        }

        /// <summary>
        /// Returns true when the buffer was kept (stored in a block). The buffer must be at least the block size (packet
        /// size + 16) long. Internal for moonlight-cli's selftest, which feeds it packets without a network.
        /// </summary>
        internal bool AddPacket(byte[] p, int length)
        {
            byte rtpHeader = p[0];
            int dataOffset = 12 + ((rtpHeader & 0x10) != 0 ? 4 : 0);
            if (length < dataOffset + NvHeader || length > _blockSize) return false;
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2));
            uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4));
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(8));
            var nv = p.AsSpan(dataOffset);
            uint frameIndex = BinaryPrimitives.ReadUInt32LittleEndian(nv.Slice(4));
            byte multiFecBlocks = nv[11];
            uint fecInfo = BinaryPrimitives.ReadUInt32LittleEndian(nv.Slice(12));
            int fecIndex = (int)((fecInfo & 0x3FF000) >> 12);
            int dataShards = (int)((fecInfo & 0xFFC00000) >> 22);
            int fecPercent = (int)((fecInfo & 0xFF0) >> 4);
            int parityShards = (dataShards * fecPercent + 99) / 100;
            int block = (multiFecBlocks >> 4) & 3;
            int lastBlock = (multiFecBlocks >> 6) & 3;
            if (dataShards == 0 || fecIndex >= dataShards + parityShards) return false;

            if (_seenAny && (int)(frameIndex - _lastSeenFrame) < 0)
                return false;                                          // late packet of an older frame
            if (_deliveredAny && frameIndex == _lastDeliveredFrame && !(_haveFrame && _frameIndex == frameIndex))
            {
                // Parity of a frame we already delivered.
                if (FecValidation) Validate(frameIndex, block, fecIndex, p, length);
                return false;
            }
            if (_haveFrame && frameIndex != _frameIndex)
            {
                // A new frame started before the current one completed.
                FrameLost(_frameIndex, PartialFrameType() == 2);
                ResetFrame();
            }
            if (!_haveFrame)
            {
                if (_seenAny && frameIndex != _lastSeenFrame + 1)
                    FrameLost(frameIndex - 1, false);                  // whole frames vanished in between
                _haveFrame = true;
                _seenAny = true;
                _frameIndex = frameIndex;
                _lastSeenFrame = frameIndex;
                _lastBlock = lastBlock;
                _frameFirstPacketUs = Clock.Microseconds;
            }

            var b = _blocks[block];
            if (b == null)
            {
                b = _blocks[block] = new Block
                {
                    DataShards = dataShards,
                    ParityShards = parityShards,
                    LowestSeq = (ushort)(seq - fecIndex),
                    Shards = new byte[dataShards + parityShards][],
                    Lengths = new int[dataShards + parityShards],
                    RtpHeaderByte = rtpHeader,
                    Timestamp = timestamp,
                    Ssrc = ssrc,
                    DataOffset = dataOffset,
                };
            }
            if (b.Complete)
            {
                if (FecValidation && fecIndex >= b.DataShards) Validate(frameIndex, block, fecIndex, p, length);
                return false;
            }
            int index = (ushort)(seq - b.LowestSeq);
            if (index != fecIndex || index >= b.Shards.Length || b.Shards[index] != null) return false;

            if (length < _blockSize) Array.Clear(p, length, _blockSize - length);
            b.Shards[index] = p;
            b.Lengths[index] = length;
            b.Received++;
            if (index < b.DataShards) b.ReceivedData++;

            if (b.Received >= b.DataShards) CompleteBlock(b, block);
            return true;
        }

        bool _seenAny;
        uint _lastSeenFrame;

        void CompleteBlock(Block b, int blockNumber)
        {
            if (b.ReceivedData < b.DataShards)
            {
                var shards = new byte[b.Shards.Length][];
                for (int i = 0; i < shards.Length; i++) shards[i] = b.Shards[i];
                if (!ReedSolomon.Reconstruct(shards, b.DataShards, b.ParityShards, _blockSize)) return;
                for (int i = 0; i < b.DataShards; i++)
                {
                    if (b.Shards[i] != null) continue;
                    var r = shards[i];
                    // The host rewrites these header fields in parity packets, so fix them up (as moonlight-common-c does).
                    r[0] = b.RtpHeaderByte;
                    BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2), (ushort)(b.LowestSeq + i));
                    BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4), b.Timestamp);
                    BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(8), b.Ssrc);
                    BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(b.DataOffset + 4), _frameIndex);
                    r[b.DataOffset + 11] = (byte)(((_lastBlock << 2) | blockNumber) << 4);
                    b.Shards[i] = r;
                    b.Lengths[i] = _blockSize;
                    Stats.PacketsRecovered++;
                }
            }
            b.Complete = true;
            if (FecValidation && b.ParityShards > 0 && _random.Next(4) == 0)
            {
                var copy = new byte[b.DataShards][];
                for (int i = 0; i < b.DataShards; i++) copy[i] = (byte[])b.Shards[i].Clone();
                _validation[(_frameIndex, blockNumber)] = (copy, b.DataShards, b.ParityShards);
                if (_validation.Count > 32) _validation.Clear();
            }

            for (int i = 0; i <= _lastBlock; i++)
                if (_blocks[i] == null || !_blocks[i].Complete) return;
            DeliverFrame();
        }

        void Validate(uint frame, int block, int fecIndex, byte[] parityPacket, int length)
        {
            if (!_validation.TryGetValue((frame, block), out var v) || fecIndex < v.dataShards) return;
            _validation.Remove((frame, block));
            int drop = _random.Next(v.dataShards);
            var shards = new byte[v.dataShards + v.parityShards][];
            for (int i = 0; i < v.dataShards; i++) if (i != drop) shards[i] = v.data[i];
            var parity = new byte[_blockSize];
            Buffer.BlockCopy(parityPacket, 0, parity, 0, length);
            shards[fecIndex] = parity;
            Stats.FecValidations++;
            if (!ReedSolomon.Reconstruct(shards, v.dataShards, v.parityShards, _blockSize))
            {
                Stats.FecValidationFailures++;
                return;
            }
            // Compare the payload (after RTP and NV headers), which the host never rewrites.
            int offset = 12 + ((v.data[drop][0] & 0x10) != 0 ? 4 : 0) + NvHeader;
            if (!shards[drop].AsSpan(offset, _blockSize - offset).SequenceEqual(v.data[drop].AsSpan(offset, _blockSize - offset)))
            {
                Stats.FecValidationFailures++;
                Log.Warn($"video: FEC validation mismatch (frame {frame}, block {block}, shard {drop})");
            }
        }

        void DeliverFrame()
        {
            // Concatenate the payloads of the data packets, block by block.
            int total = 0;
            for (int bi = 0; bi <= _lastBlock; bi++)
            {
                var b = _blocks[bi];
                for (int i = 0; i < b.DataShards; i++) total += b.Lengths[i] - b.DataOffset - NvHeader;
            }
            var data = ArrayPool<byte>.Shared.Rent(total);   // handed back by VideoFrame.Release
            int pos = 0;
            bool first = true;
            int frameType = 0, hostLatency = 0, lastPayload = -1;
            for (int bi = 0; bi <= _lastBlock; bi++)
            {
                var b = _blocks[bi];
                for (int i = 0; i < b.DataShards; i++)
                {
                    int start = b.DataOffset + NvHeader;
                    int len = b.Lengths[i] - start;
                    var src = b.Shards[i];
                    int header = 0;
                    if (first)
                    {
                        // Sunshine's short frame header: 0x01, LE16 host latency, frame type, LE16 length of the last
                        // packet's payload (frame header included when it is also the first packet), 2 bytes.
                        if (len >= 8 && src[start] == 0x01)
                        {
                            hostLatency = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(start + 1));
                            frameType = src[start + 3];
                            lastPayload = BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(start + 4));
                            header = 8;
                            start += 8;
                            len -= 8;
                        }
                        first = false;
                    }
                    // Packets are zero-padded to the FEC block size. Annex B parsers (H.264, HEVC) skip the padding;
                    // AV1 decoders do not, so the last packet is cut to the length the header gives.
                    if (_codec == VideoCodec.Av1 && bi == _lastBlock && i == b.DataShards - 1 && lastPayload >= 0)
                    {
                        int exact = lastPayload - header;
                        if (exact >= 0 && exact <= len) len = exact;
                        else Log.Warn($"video: AV1 frame {_frameIndex}: last packet length {lastPayload} does not fit ({len + header})");
                    }
                    Buffer.BlockCopy(src, start, data, pos, len);
                    pos += len;
                }
            }
            // Sunshine's header says IDR (2); without it, look at the NAL units.
            bool isIdr = frameType != 0 ? frameType == 2 : _codec != VideoCodec.Av1 && ContainsIdrNal(data, pos, _codec);
            uint frameIndex = _frameIndex;
            uint timestamp = _blocks[0].Timestamp;
            long receiveUs = _frameFirstPacketUs;
            _lastDeliveredFrame = frameIndex;
            _deliveredAny = true;
            ResetFrame();

            if (!Decodable(frameIndex, frameType, isIdr, pos))
            {
                ArrayPool<byte>.Shared.Return(data);
                return;
            }
            Stats.FramesComplete++;
            FrameReady?.Invoke(new VideoFrame
            {
                Data = data,
                Length = pos,
                IsIdr = isIdr,
                FrameIndex = frameIndex,
                RtpTimestamp = timestamp,
                ReceiveTimeUs = receiveUs,
                CompleteTimeUs = Clock.Microseconds,
                HostProcessingLatency = hostLatency,
                Pooled = true,
            });
        }

        /// <summary>Looks for an H.264 IDR/SPS or an HEVC IRAP/VPS NAL near the start of the access unit.</summary>
        static bool ContainsIdrNal(byte[] d, int length, VideoCodec codec)
        {
            int limit = Math.Min(length - 4, 4096);
            for (int i = 0; i < limit; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
                {
                    if (codec == VideoCodec.H264)
                    {
                        int type = d[i + 3] & 0x1F;
                        if (type == 5 || type == 7) return true;
                    }
                    else
                    {
                        int type = (d[i + 3] >> 1) & 0x3F;
                        if ((type >= 16 && type <= 21) || type == 32) return true;
                    }
                    i += 2;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether a complete frame can go to the decoder. A frame that can't is dropped, and it tells us the network
        /// delivers again: that is when the host is asked for an IDR, or to invalidate the frames the decoder misses.
        /// </summary>
        bool Decodable(uint frameIndex, int frameType, bool isIdr, int length)
        {
            if (isIdr)
            {
                if (_waitingForIdr || _waitingForRecovery) Log.Info($"video: IDR frame {frameIndex} received ({length} bytes)");
                _waitingForIdr = _waitingForRecovery = false;
            }
            else if (_waitingForRecovery && !_waitingForIdr && (frameType == 5 || frameType == 4))
            {
                _waitingForRecovery = false;
                Stats.Recoveries++;
                Log.Info($"video: frame {frameIndex} recovers the stream without an IDR ({(frameType == 5 ? "P-frame after the invalidation" : "intra refresh")}, {length} bytes)");
            }

            if (_waitingForIdr || _waitingForRecovery)
            {
                Stats.FramesLost++;
                if (_waitingForIdr)
                {
                    if (_waitingForNextComplete || Clock.Milliseconds - _lastIdrRequestMs >= IdrRetryMs) RequestIdr();
                }
                else
                {
                    Stats.Invalidations++;
                    InvalidateReferenceFrames?.Invoke(_firstUndelivered, frameIndex);
                }
                _waitingForNextComplete = false;
                CountDrop();
                return false;
            }

            _waitingForNextComplete = false;
            _consecutiveDrops = 0;
            _firstUndelivered = frameIndex + 1;
            if (isIdr) _idrDelivered = true;
            return true;
        }

        void FrameLost(uint frameIndex, bool lostIdr)
        {
            Stats.FramesLost++;
            // Invalidation needs a decoded IDR to fall back on; a lost IDR is needed whole.
            if (!ReferenceFrameInvalidation || !_idrDelivered || _waitingForIdr || lostIdr)
            {
                if (!_waitingForIdr) Log.Info($"video: frame {frameIndex} lost; waiting for an IDR frame");
                _waitingForIdr = true;
                _waitingForRecovery = false;
            }
            else
            {
                if (!_waitingForRecovery) Log.Info($"video: frame {frameIndex} lost; asking the host to leave it out of its next frames");
                _waitingForRecovery = true;
            }
            _waitingForNextComplete = true;
            CountDrop();
        }

        void CountDrop()
        {
            if (++_consecutiveDrops < ConsecutiveDropLimit) return;
            _consecutiveDrops = 0;
            Log.Info($"video: {ConsecutiveDropLimit} frames in a row lost or dropped; asking for an IDR frame");
            _waitingForIdr = true;
            _waitingForRecovery = false;
            RequestIdr();
        }

        void RequestIdr()
        {
            _lastIdrRequestMs = Clock.Milliseconds;
            Stats.IdrRequests++;
            IdrNeeded?.Invoke();
        }

        /// <summary>The frame type in the header of the frame being assembled, when its first packet arrived (else 0).</summary>
        int PartialFrameType()
        {
            var b = _blocks[0];
            var first = b?.Shards[0];
            if (first == null) return 0;
            int start = b.DataOffset + NvHeader;
            return b.Lengths[0] >= start + 8 && first[start] == 0x01 ? first[start + 3] : 0;
        }

        void ResetFrame()
        {
            for (int i = 0; i < _blocks.Length; i++)
            {
                var b = _blocks[i];
                if (b == null) continue;
                foreach (var s in b.Shards)
                    if (s != null && s.Length >= _blockSize + 64) ArrayPool<byte>.Shared.Return(s);
                _blocks[i] = null;
            }
            _haveFrame = false;
        }

        /// <summary>Called when the decoder needs a fresh IDR (e.g. after it was reset).</summary>
        public void ForceWaitForIdr()
        {
            _waitingForIdr = true;
            _waitingForRecovery = false;
            RequestIdr();
        }

        public void Dispose()
        {
            _stop = true;
            try { _socket.Dispose(); } catch { }
            _receiveThread?.Join(500);
            _pingThread?.Join(500);
        }
    }
}
