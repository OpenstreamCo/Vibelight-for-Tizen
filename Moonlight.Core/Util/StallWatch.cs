using System.Threading;

namespace Moonlight.Core
{
    /// <summary>
    /// A thread that sleeps 2 ms at a time and notes how late it wakes. A blocking GC or a starved CPU stops it like
    /// every other thread of the app, so a long wait here, at the same time as a gap in the audio or a frame that took
    /// long to arrive, points at the TV and not at the network or the host.
    /// </summary>
    public sealed class StallWatch
    {
        public const int StallMs = 25;
        readonly Thread _thread;
        volatile bool _stop;
        int _max, _count;

        public StallWatch()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "StallWatch", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        void Run()
        {
            long prev = Clock.Microseconds;
            while (!_stop)
            {
                Thread.Sleep(2);
                long now = Clock.Microseconds;
                int late = (int)((now - prev) / 1000) - 2;
                prev = now;
                if (late > Volatile.Read(ref _max)) Volatile.Write(ref _max, late);
                if (late >= StallMs) Interlocked.Increment(ref _count);
            }
        }

        /// <summary>The longest stall and the number of stalls of StallMs or more since the previous call.</summary>
        public (int max, int count) Take() => (Interlocked.Exchange(ref _max, 0), Interlocked.Exchange(ref _count, 0));

        public void Stop() => _stop = true;
    }
}
