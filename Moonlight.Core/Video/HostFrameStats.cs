using System.Threading;

namespace Moonlight.Core.Video
{
    /// <summary>
    /// What the host did with the frames, read from what reaches us: Sunshine stamps each frame with its capture time
    /// (RTP timestamp, 90 kHz; recent Sunshine takes it from the capture, not from the send) and its capture-to-encode time (frame header, 1/10 ms). A capture interval of twice
    /// the frame time means the host skipped a frame (the game did not present one, the capture missed it, or the
    /// encoder was late); frames the network lost do not count here, they show as lost.
    /// </summary>
    public sealed class HostFrameStats
    {
        readonly object _lock = new object();
        readonly int _fps;
        uint _lastTs;
        bool _haveTs;
        int _frames, _skipped, _maxGapMs, _maxHost;
        long _hostSum;

        public HostFrameStats(int fps) => _fps = fps <= 0 ? 60 : fps;

        public void Add(VideoFrame f)
        {
            lock (_lock)
            {
                if (_haveTs)
                {
                    long gapMs = (uint)(f.RtpTimestamp - _lastTs) / 90;
                    if (gapMs < 60_000)   // not a reset of the host's clock
                    {
                        if (gapMs > _maxGapMs) _maxGapMs = (int)gapMs;
                        if (gapMs * _fps >= 1500) _skipped++;   // 1.5 frame times or more
                    }
                }
                _lastTs = f.RtpTimestamp;
                _haveTs = true;
                _frames++;
                _hostSum += f.HostProcessingLatency;
                if (f.HostProcessingLatency > _maxHost) _maxHost = f.HostProcessingLatency;
            }
        }

        /// <summary>One line since the previous call: skipped captures, longest capture gap, capture-to-encode time.</summary>
        public string Take()
        {
            lock (_lock)
            {
                string s = _frames == 0 ? "host -" :
                    $"host: {_skipped} gaps of 1.5 frames or more (max {_maxGapMs} ms), capture to encode avg {_hostSum / (double)_frames / 10:0.0} ms max {_maxHost / 10.0:0.0} ms";
                _frames = 0; _skipped = 0; _maxGapMs = 0; _maxHost = 0; _hostSum = 0;
                return s;
            }
        }
    }
}
