using System;
using System.Globalization;
using Moonlight.Core;
using Moonlight.Tpk.Ui;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Moonlight.Tpk
{
    /// <summary>
    /// The latency from the PC to the screen, as far as the TV can tell (the Moonlight WebRTC client shows it the same
    /// way), and the compact statistics: the frame rate and that latency in a corner.
    /// </summary>
    partial class App
    {
        /// <summary>
        /// The parts that can be measured: the host's capture-to-encode time (Sunshine stamps it on each frame), half the
        /// control round trip for the way here, and the TV's part, from the frame's first packet to the screen
        /// (reassembly, decode and display; with low latency mode off, the buffer too). What the PC does between encoding
        /// and sending, and the panel itself, are not measured: the real total is a little higher. -1: not known.
        /// </summary>
        readonly struct LatencyParts
        {
            public readonly double HostMs, NetworkMs;
            public readonly int TvMs, DecodeMs;

            public LatencyParts(double host, double network, int tv, int decode)
            {
                HostMs = host; NetworkMs = network; TvMs = tv; DecodeMs = decode;
            }

            /// <summary>Known once the player says how long ago the frame on screen arrived.</summary>
            public bool Known => TvMs >= 0;

            public double TotalMs => Math.Max(0, HostMs) + Math.Max(0, NetworkMs) + Math.Max(0, TvMs);
        }

        TextLabel _hud;
        long _hudFrames, _hudMs;
        int _hudFps = -1;

        void BuildHud(Window window)
        {
            _hud = new TextLabel
            {
                Position2D = new Position2D(30, 30), Size2D = new Size2D(330, 52),
                BackgroundColor = new Color(0f, 0f, 0f, 0.62f), TextColor = Color.White, PixelSize = 26,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Sensitive = false,   // the mouse goes through it to _mouseArea
            };
            Compat.SetCornerRadius(_hud, 26f);
            _hud.Hide();
            window.Add(_hud);
        }

        LatencyParts MeasureLatency()
        {
            var player = _player;
            int rtt = _session?.ControlRttMs ?? 0;
            int tv = -1, decode = -1;
            if (player != null)
            {
                var p = player.Stats;
                if (player.LowLatencyActive) tv = p.PlayerDelayMs;   // -1 until the player has a clock
                else if (p.Submitted > 0) tv = p.AgeMs + Math.Max(0, p.LeadMs);
                decode = p.DecodeMs;
            }
            return new LatencyParts(_hostStats?.HostMs ?? -1, rtt > 0 ? rtt / 2.0 : -1, tv, decode);
        }

        static string Ms(double ms) => ms < 0 ? "-" : ms.ToString(ms < 10 ? "0.0" : "0", CultureInfo.InvariantCulture);

        /// <summary>The detailed statistics' latency line (in English, as the rest of them).</summary>
        string LatencyLine()
        {
            var l = MeasureLatency();
            if (!l.Known) return "latency: -";
            return $"latency ≈ {Ms(l.TotalMs)} ms PC to screen: PC {Ms(l.HostMs)} (capture to encode) + network {Ms(l.NetworkMs)} (half the RTT) + " +
                   $"TV {l.TvMs}" + (l.DecodeMs >= 0 ? $" (decode {l.DecodeMs})" : "");
        }

        /// <summary>The latency for the log line every 5 s.</summary>
        string LatencyLog()
        {
            var l = MeasureLatency();
            return !l.Known ? "latency -" : $"latency {Ms(l.TotalMs)} ms (pc {Ms(l.HostMs)} net {Ms(l.NetworkMs)} tv {l.TvMs})";
        }

        /// <summary>The compact statistics: frames received per second (over a second at least) and the latency.</summary>
        string HudText()
        {
            long now = Clock.Milliseconds;
            long frames = _session?.VideoStats?.FramesComplete ?? 0;
            if (_hudMs == 0 || frames < _hudFrames) { _hudMs = now; _hudFrames = frames; }
            else if (now - _hudMs >= 1000)
            {
                _hudFps = (int)Math.Round((frames - _hudFrames) * 1000.0 / (now - _hudMs));
                _hudMs = now;
                _hudFrames = frames;
            }
            var l = MeasureLatency();
            string fps = _hudFps < 0 ? "- fps" : _hudFps + " fps";
            return l.Known ? $"{fps} · {Ms(l.TotalMs)} ms" : fps;
        }

        /// <summary>
        /// Shows the statistics the setting asks for while the stream plays: none, the compact line or the detailed box.
        /// The stream menu shows the detailed box by itself.
        /// </summary>
        void ApplyStatsMode()
        {
            if (!_streaming) { _statsBox.Hide(); _hud.Hide(); return; }
            if (_streamMenuOpen) { _hud.Hide(); return; }
            if (_settings.StatsMode == 2) { _statsBox.Text = StatsText(); _statsBox.Show(); }
            else _statsBox.Hide();
            if (_settings.StatsMode == 1) { _hud.Text = HudText(); _hud.Show(); }
            else _hud.Hide();
        }

        /// <summary>The next statistics mode (Off, Compact, Detailed), from the stream menu or Ctrl+Alt+Shift+S.</summary>
        void StepStatsMode(int direction)
        {
            int n = Settings.StatsModes.Length;
            _settings.StatsMode = (_settings.StatsMode + direction + n) % n;
            _settings.Save();
            ApplyStatsMode();
        }
    }
}
