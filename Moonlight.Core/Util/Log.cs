using System;
using System.Diagnostics;

namespace Moonlight.Core
{
    /// <summary>Process-wide log sink. The app or the CLI sets <see cref="Sink"/>; lines carry milliseconds since start.</summary>
    public static class Log
    {
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        static readonly object Gate = new object();

        public static Action<string> Sink { get; set; } = Console.WriteLine;

        public static void Info(string message) => Write("I", message);
        public static void Warn(string message) => Write("W", message);
        public static void Error(string message) => Write("E", message);

        static void Write(string level, string message)
        {
            var line = $"{Clock.ElapsedMilliseconds,8} {level} {message}";
            lock (Gate)
            {
                try { Sink?.Invoke(line); } catch { }
            }
        }
    }

    /// <summary>Monotonic clock in microseconds and milliseconds.</summary>
    public static class Clock
    {
        static readonly Stopwatch Watch = Stopwatch.StartNew();
        public static long Microseconds => (long)(Watch.ElapsedTicks * (1_000_000.0 / Stopwatch.Frequency));
        public static long Milliseconds => Watch.ElapsedMilliseconds;
    }
}
