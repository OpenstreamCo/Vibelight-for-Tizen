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
        double _hostSmooth = -1;   // tenths of a ms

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
                if (f.HostProcessingLatency > 0)
                    _hostSmooth = _hostSmooth < 0 ? f.HostProcessingLatency : _hostSmooth + (f.HostProcessingLatency - _hostSmooth) * 0.05;
            }
        }

        /// <summary>
        /// The capture-to-encode time smoothed over the last few dozen frames, in ms, for the overlay; -1 while no frame
        /// carried one (hosts other than Sunshine and its forks leave it at 0).
        /// </summary>
        public double HostMs { get { lock (_lock) return _hostSmooth < 0 ? -1 : _hostSmooth / 10; } }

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
