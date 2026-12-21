using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using Moonlight.Core;
using Moonlight.Core.Http;

using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk
{
    /// <summary>
    /// Vibepollo changes the bitrate of a running stream (its /bitrate request). The stream menu uses it to change the
    /// bitrate on the spot, and the adaptive bitrate to lower it while frames are lost and raise it again when they are
    /// not. Vibepollo's code says Moonlight V+ drives its own adaptive bitrate this way; the steps here are our own.
    /// Also here: the line that sums up a stream when it ends (Artemis' latency message).
    /// </summary>
    partial class App
    {
        bool _liveBitrate;          // the host of this stream changes the bitrate while it runs
        int _bitrateNow;            // what the host sends now, in kbps
        int _bitrateCeiling;        // what the user chose: the adaptive bitrate never goes above it
        int _bitrateLowest;         // the lowest the adaptive bitrate went, for the summary
        int _bitrateWanted;         // the latest request; sent when the one on its way is answered
        string _bitrateWhy;
        bool _bitrateSending;
        int _abrBadWindows, _abrGoodWindows, _abrChanges;
        long _abrLastChangeMs;
        long _sumRttMs, _sumPlayerMs, _summaryStartMs;
        int _rttSamples, _playerSamples, _latencySamples;
        double _sumLatencyMs;

        const int AbrFloorKbps = 3000;

        /// <summary>
        /// A stream started playing: the summary starts counting, and the host is asked whether it changes the bitrate on
        /// the fly (Vibepollo only).
        /// </summary>
        void ProbeLiveBitrate(StreamSession session, NvHttp http)
        {
            _liveBitrate = false;
            _bitrateSending = false;
            _bitrateNow = _bitrateCeiling = _bitrateWanted = _bitrateLowest = session.Config.BitrateKbps;
            _abrBadWindows = _abrGoodWindows = _abrChanges = 0;
            _abrLastChangeMs = 0;
            _sumRttMs = _sumPlayerMs = 0;
            _summaryStartMs = Clock.Milliseconds;
            _rttSamples = _playerSamples = _latencySamples = 0;
            _sumLatencyMs = 0;
            // Only asked when a Vibepollo setting wants it (they are all off by default).
            if (!session.HostIsSunshine || http == null || !(_settings.LiveBitrate || _settings.AdaptiveBitrate)) return;
            Background(async () =>
            {
                bool ok;
                try { ok = await http.SupportsRuntimeBitrateAsync(); }
                catch (Exception e) { Log.Info("bitrate: the host did not say whether it changes the bitrate live (" + e.GetType().Name + ")"); return; }
                Log.Info(ok ? "bitrate: the host changes it during the stream (Vibepollo)" : "bitrate: the host cannot change it during the stream");
                if (ok) Post(() => { if (_session == session) _liveBitrate = true; });
            });
        }

        /// <summary>Asks the host for a new bitrate. Requests made while one is on its way are merged into the latest.</summary>
        void RequestBitrate(int kbps, string why)
        {
            if (!_liveBitrate || _session == null || _streamHttp == null) return;
            _bitrateWanted = kbps;
            _bitrateWhy = why;
            if (!_bitrateSending) SendBitrate();
        }

        void SendBitrate()
        {
            var session = _session;
            var http = _streamHttp;
            int want = _bitrateWanted;
            string why = _bitrateWhy;
            _bitrateSending = true;
            Background(async () =>
            {
                int applied = 0, status = 0;
                string error = null;
                try { applied = await http.SetBitrateAsync(want); }
                catch (GameStreamException e) { error = e.Message; status = e.StatusCode; }
                catch (Exception e) { error = e.Message; }
                Post(() =>
                {
                    _bitrateSending = false;
                    if (_session != session) return;
                    if (error != null)
                    {
                        Log.Warn($"bitrate: {want} kbps not applied: {error}");
                        // No permission, or no such request after all: stop asking for the rest of this stream.
                        if (status == 401 || status == 403 || status == 404) _liveBitrate = false;
                        if (why == "user") _toast.Show(T("The PC did not change the bitrate: {0}", error), 5000);
                        return;
                    }
                    _bitrateNow = applied;
                    session.Config.BitrateKbps = applied;
                    if (applied < _bitrateLowest) _bitrateLowest = applied;
                    Log.Info($"bitrate: now {applied} kbps ({why}{(applied != want ? $", asked {want}" : "")})");
                    if (_streamMenuOpen) _menu.Redraw();
                    if (_bitrateWanted != want) SendBitrate();
                });
            });
        }

        /// <summary>
        /// Every 3 s window of CheckConnection, with the share of frames lost in it: down to 70 % when 15 % were lost, or
        /// 5 % in two windows in a row; back up by 15 % (at least 2 Mbps) after four windows (12 s) with at most 1 % lost,
        /// never above what the user chose and never below a quarter of it or 3 Mbps. After each change it waits 6 s for
        /// the change to show.
        /// </summary>
        void AdaptBitrate(int lossPct)
        {
            if (!_liveBitrate || !_settings.AdaptiveBitrate || _streamMenuOpen) return;
            long now = Clock.Milliseconds;
            _abrBadWindows = lossPct >= 5 ? _abrBadWindows + 1 : 0;
            _abrGoodWindows = lossPct <= 1 ? _abrGoodWindows + 1 : 0;
            if (now - _abrLastChangeMs < 6000 || _bitrateSending) return;
            int target = _bitrateNow;
            if (lossPct >= 15 || _abrBadWindows >= 2)
                target = Math.Max(Math.Max(AbrFloorKbps, _bitrateCeiling / 4), RoundKbps(_bitrateNow * 0.7));
            else if (_abrGoodWindows >= 4 && _bitrateNow < _bitrateCeiling)
                target = Math.Min(_bitrateCeiling, Math.Max(_bitrateNow + 2000, RoundKbps(_bitrateNow * 1.15)));
            if (target == _bitrateNow) return;
            bool down = target < _bitrateNow;
            _abrLastChangeMs = now;
            _abrBadWindows = _abrGoodWindows = 0;
            _abrChanges++;
            Log.Info($"bitrate: adaptive {(down ? "down" : "up")} {_bitrateNow} -> {target} kbps ({lossPct} % of frames lost in 3 s)");
            if (down) _toast.Show(T("Frames are being lost: bitrate lowered to {0:0.#} Mbps", target / 1000.0), 4000);
            RequestBitrate(target, "adaptive");
        }

        static int RoundKbps(double kbps) => (int)Math.Round(kbps / 500) * 500;

        /// <summary>The stream menu's live bitrate: the next value of the list above or below the one chosen.</summary>
        void StepLiveBitrate(int direction)
        {
            var list = Settings.Bitrates.Where(b => b > 0).ToArray();
            int next = direction > 0 ? list.FirstOrDefault(b => b > _bitrateCeiling) : list.LastOrDefault(b => b < _bitrateCeiling);
            if (next == 0) return;
            _bitrateCeiling = next;
            _abrBadWindows = _abrGoodWindows = 0;
            _abrLastChangeMs = Clock.Milliseconds;
            RequestBitrate(next, "user");
        }

        string LiveBitrateText()
        {
            int shown = _bitrateSending && _bitrateWhy == "user" ? _bitrateWanted : _bitrateNow;
            return string.Format(Culture, "{0:0.#} Mbps", shown / 1000.0) + (shown < _bitrateCeiling ? " " + T("(up to {0:0.#})", _bitrateCeiling / 1000.0) : "") + (_bitrateSending ? " …" : "");
        }

        /// <summary>Every stats tick: the round trip and the player's delay, for the summary.</summary>
        void SampleForSummary()
        {
            int rtt = _session?.ControlRttMs ?? 0;
            if (rtt > 0) { _sumRttMs += rtt; _rttSamples++; }
            var p = _player;
            if (p != null && p.LowLatencyActive && p.Stats.PlayerDelayMs > 0) { _sumPlayerMs += p.Stats.PlayerDelayMs; _playerSamples++; }
            var latency = MeasureLatency();
            if (latency.Known) { _sumLatencyMs += latency.TotalMs; _latencySamples++; }
        }

        /// <summary>One line on how the stream went, or null for one shorter than 10 s.</summary>
        /// <summary>How the stream went; ui: in the interface language, otherwise in English for the log.</summary>
        string StreamSummaryText(StreamSession session, bool ui)
        {
            string Tx(string format, params object[] args) => ui ? T(format, args) : string.Format(CultureInfo.InvariantCulture, format, args);
            var vs = session?.VideoStats;
            if (vs == null || _summaryStartMs == 0) return null;
            double seconds = (Clock.Milliseconds - _summaryStartMs) / 1000.0;
            if (seconds < 10) return null;
            long frames = vs.FramesComplete, lost = vs.FramesLost;
            var parts = new List<string>
            {
                seconds >= 3600 ? $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60):00} min" : seconds >= 60 ? $"{(int)(seconds / 60)} min" : $"{(int)seconds} s",
                string.Format(ui ? Culture : CultureInfo.InvariantCulture, "{0:0.#} fps", frames / seconds),
                frames + lost > 0 ? Tx("{0:0.##} % frames lost", lost * 100.0 / (frames + lost)) : Tx("no frames"),
            };
            if (_rttSamples > 0) parts.Add($"RTT {_sumRttMs / _rttSamples} ms");
            if (_playerSamples > 0) parts.Add(Tx("player {0} ms", _sumPlayerMs / _playerSamples));
            if (_latencySamples > 0) parts.Add(Tx("about {0} ms from the PC to the screen", (int)Math.Round(_sumLatencyMs / _latencySamples)));
            if (_abrChanges > 0) parts.Add(Tx("bitrate down to {0:0.#} Mbps at worst", _bitrateLowest / 1000.0));
            return Tx("Last stream: {0}", string.Join(" · ", parts));
        }
    }
}
