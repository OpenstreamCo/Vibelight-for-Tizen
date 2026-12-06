using System;
using System.Collections.Generic;
using System.Threading;
using Moonlight.Core;
using Moonlight.Core.Audio;
using Tizen.Multimedia;

namespace Moonlight.Tpk.Media
{
    /// <summary>
    /// Plays the decoded 48 kHz stereo PCM with AudioPlayback. A writer thread feeds it from an AudioQueue, which drops
    /// what stays queued (after a network burst or a pause) so the delay does not build up; see AudioQueue.
    /// </summary>
    sealed class AudioOut : IDisposable
    {
        readonly AudioQueue<byte[]> _queue = new AudioQueue<byte[]>();
        readonly object _lock = new object();
        AudioPlayback _playback;
        Thread _thread;
        volatile bool _stop;

        public long Written;
        public long Dropped { get { lock (_lock) return _queue.Trimmed + _queue.Overflowed; } }
        public string DropDetail { get { lock (_lock) return $"trimmed {_queue.Trimmed} in {_queue.Trims} jumps, overflow {_queue.Overflowed}"; } }
        public string Error { get; private set; }

        public void Start()
        {
            try
            {
                _playback = new AudioPlayback(48000, AudioChannel.Stereo, AudioSampleType.S16Le);
                _playback.Prepare();
                Log.Info($"audio: playback ready, device buffer {_playback.GetBufferSize()} bytes");
            }
            catch (Exception e)
            {
                Error = e.GetType().Name + ": " + e.Message;
                Log.Error("audio: " + Error);
                _playback?.Dispose();
                _playback = null;
                return;
            }
            _thread = new Thread(Run) { IsBackground = true, Name = "audio-out" };
            _thread.Start();
        }

        /// <summary>Interleaved samples (count shorts) from the decoder thread.</summary>
        public void Push(short[] pcm, int count)
        {
            if (_playback == null) return;
            var bytes = new byte[count * 2];
            Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
            lock (_lock)
            {
                _queue.Push(bytes);
                Monitor.Pulse(_lock);
            }
        }

        void Run()
        {
            while (!_stop)
            {
                byte[] next = null;
                lock (_lock)
                {
                    while (!_stop && !_queue.TryTake(Clock.Milliseconds, out next)) Monitor.Wait(_lock, 100);
                    if (_stop) break;
                }
                try
                {
                    _playback.Write(next);   // blocks while the device buffer is full
                    Written++;
                }
                catch (Exception e)
                {
                    Error = e.GetType().Name + ": " + e.Message;
                    Log.Warn("audio: write: " + Error);
                    Thread.Sleep(50);
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            lock (_lock) Monitor.PulseAll(_lock);
            _thread?.Join(500);
            try { _playback?.Unprepare(); } catch { }
            _playback?.Dispose();
            _playback = null;
        }
    }
}
