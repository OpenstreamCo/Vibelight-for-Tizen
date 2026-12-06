using System.Collections.Generic;

namespace Moonlight.Core.Audio
{
    /// <summary>
    /// The queue between the Opus decoder and the audio device; not thread-safe (the caller locks). The device buffer
    /// already absorbs network jitter, so what waits here is delay. 0.2.0 dropped a packet whenever more than 6 were
    /// queued: after the first burst the queue stayed at 6 and every small wobble cost a packet, a click each time
    /// (324 of 35 000 packets in a real 4K session). Here a burst may queue up to HardLimit; what stayed queued for a
    /// whole window (the lowest level seen when the device took a packet) is delay nobody needs, and it is dropped in
    /// one go, oldest first, at the end of the window: one jump instead of a trickle of clicks.
    /// </summary>
    public sealed class AudioQueue<T>
    {
        /// <summary>200 ms of 5 ms packets; past it the oldest go at once.</summary>
        public const int HardLimit = 40;
        /// <summary>Packets allowed to stay queued.</summary>
        public const int Target = 1;
        public const int WindowMs = 200;

        readonly Queue<T> _queue = new Queue<T>();
        int _min = int.MaxValue;
        long _windowEnd = -1;

        /// <summary>Dropped because the queue passed HardLimit.</summary>
        public long Overflowed;
        /// <summary>Dropped because they had stayed queued for a whole window.</summary>
        public long Trimmed;
        /// <summary>Times Trimmed grew (each one a jump in the audio).</summary>
        public long Trims;

        public int Count => _queue.Count;

        public void Push(T item)
        {
            _queue.Enqueue(item);
            while (_queue.Count > HardLimit) { _queue.Dequeue(); Overflowed++; }
        }

        /// <summary>The next packet for the device, or false when there is none. nowMs: a monotonic clock.</summary>
        public bool TryTake(long nowMs, out T item)
        {
            if (_windowEnd < 0) _windowEnd = nowMs + WindowMs;
            if (_queue.Count < _min) _min = _queue.Count;
            if (nowMs >= _windowEnd)
            {
                int excess = _min - Target;
                if (excess > 0)
                {
                    for (int i = 0; i < excess && _queue.Count > 1; i++) { _queue.Dequeue(); Trimmed++; }
                    Trims++;
                }
                _min = int.MaxValue;
                _windowEnd = nowMs + WindowMs;
            }
            if (_queue.Count == 0) { item = default; return false; }
            item = _queue.Dequeue();
            return true;
        }

        public void Clear() => _queue.Clear();
    }
}
