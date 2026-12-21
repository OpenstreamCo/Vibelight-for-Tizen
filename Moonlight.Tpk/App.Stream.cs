using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using Moonlight.Core;
using Moonlight.Core.Audio;
using Moonlight.Core.Http;
using Moonlight.Core.Input;
using Moonlight.Core.Video;
using Moonlight.Tpk.Media;
using Moonlight.Tpk.Native;
using Moonlight.Tpk.Ui;
using Moonlight.Tpk.Input;
using Tizen.NUI;
using static Moonlight.Tpk.I18n;
using Tizen.NUI.BaseComponents;

namespace Moonlight.Tpk
{
    partial class App
    {
        StreamSession _session;
        NvHttp _streamHttp;
        SavedHost _streamHost;
        AppEntry _streamApp;
        CancellationTokenSource _startCts;
        volatile LivePlayer _player;
        volatile AudioOut _audio;
        volatile bool _streaming, _streamMenuOpen;
        bool _gameModeOn;
        KeyModifiers _modifiers;
        PointerLock _pointer;
        bool _pointerFreed;                  // Ctrl+Alt+Shift+Z let go of the pointer for the rest of this stream
        TextLabel _mouseBadge, _connectionWarning;
        // Moonlight's connection status (moonlight-common-c): every 3 s, poor at 30 % frames lost, or 15 % twice in a row;
        // fine again at 5 % or less. Shown as a notice, as Moonlight's clients do (brightcraft's "connection warnings").
        long _connWindowMs, _connFrames, _connLost;
        int _connLastLossPct;
        bool _connPoor;
        readonly HashSet<short> _shortcutKeys = new HashSet<short>();   // keys of a shortcut, whose release stays here too

        static string MouseHelp => T("For a mouse on the TV. Games: the pointer is held and the mouse sends its movement, as games need for the camera and aiming " +
                                     "(Ctrl+Alt+Shift+Z lets go of it). Desktop: it sends where the pointer is, and the TV shows its own pointer.");

        /// <summary>Settings that the input code keeps its own copy of.</summary>
        void ApplyInputSettings()
        {
            _router.StartTogglesMouse = _settings.PadMouseToggle;
            _router.FlipAB = _settings.FlipAB;
            _router.FlipXY = _settings.FlipXY;
            _router.DeadzonePct = _settings.StickDeadzonePct;
            _router.ScrollStick = _settings.ScrollStick;
        }

        bool _awake, _awakeUnsupported;

        /// <summary>
        /// Keeps the TV's screen on while streaming (moonlight-qt's "keep awake", moonlight-tv's wake lock): a gamepad read
        /// directly or a PC mouse are not remote keys, so the TV could take the stream for idle. Tizen's display lock
        /// (public privilege "display"); 0 = until released.
        /// </summary>
        void KeepAwake(bool on)
        {
            if (on == _awake || (on && _awakeUnsupported)) return;
            try
            {
                if (on) Tizen.System.Power.RequestLock(Tizen.System.PowerLock.DisplayNormal, 0);
                else Tizen.System.Power.ReleaseLock(Tizen.System.PowerLock.DisplayNormal);
                _awake = on;
                Log.Info(on ? "power: the screen stays on while streaming" : "power: screen lock released");
            }
            catch (Exception e)
            {
                // A Tizen 9 Samsung TV answers "Device does not support the Operation": not asked again until the app restarts.
                Log.Warn("power: display lock: " + e.Message + (on ? " (not asked again)" : ""));
                if (on) _awakeUnsupported = true; else _awake = false;
            }
        }

        /// <summary>View only switched in the stream menu: input stops, or the pads are announced again as they get used.</summary>
        void SetViewOnly(bool on)
        {
            _settings.ViewOnly = on;
            _settings.Save();
            var session = _session;
            if (session == null) return;
            session.ViewOnly = on;
            if (!on)
            {
                _router.Detach();
                _router.Attach(session);
                if (_streamMenuOpen) _router.Paused = true;
            }
        }

        /// <summary>The user ends the stream (menu, Ctrl+Alt+Shift+Q): the app on the PC is quit too if so set.</summary>
        void Disconnect() => EndStream(null, _settings.QuitAppAfter);

        void SetMouseRelative(bool on)
        {
            _settings.MouseRelative = on;
            _settings.Save();
            _pointerFreed = false;
            UpdateCapture();
            if (_streaming) _toast.Show(on ? T("Mouse for games: movement, pointer held") : T("Mouse for the desktop: pointer position"));
        }
        long _lastFrames, _lastBytes, _lastSubmitted, _lastStatsMs;
        int _rumbleLogged, _statsTicks;
        long _logFrames, _logBytes, _logSubmitted, _logMs;
        long _logAudioRx, _logAudioMissing, _logAudioWritten, _logAudioDropped, _logAudioRefused, _logAudioFailed, _logAudioIgnored;
        int _logGc0, _logGc1, _logGc2;
        StallWatch _stallWatch;
        HostFrameStats _hostStats;
        Action _afterEnd;   // what EndStream shows when the stream is over (null: the app list)
        bool _playerFallback;   // this stream already dropped game mode / sound in the player after a failed prepare

        // Reconnection: when a stream that was playing drops, it starts again by itself up to MaxReconnects times.
        const int MaxReconnects = 5;
        int _reconnectAttempt;
        long _playStartMs;
        string _reconnectReason;

        void StartStream(SavedHost host, AppEntry app, bool reconnecting = false)
        {
            if (_session != null) return;
            if (!reconnecting) _reconnectAttempt = 0;
            _screen = "starting";
            ShowLayer(grid: false);
            _hints.Set(("BACK", T("Cancel")));
            var config = _settings.ToConfig();
            _startCts = new CancellationTokenSource();
            var cts = _startCts;
            Action cancel = () => { _reconnectAttempt = 0; EndStream(null, false); };
            string summary = $"{host.Name ?? host.Address} · {config.Width}×{config.Height} · {config.Fps} fps · {config.BitrateKbps / 1000} Mbps · {config.Codec}" +
                             (_settings.LowLatency ? " · " + T("low latency") : "");
            if (_reconnectAttempt > 0)
                _menu.Show(T("Reconnecting to {0}", app.Title), T("Attempt {0} of {1} · the stream dropped: {2}", _reconnectAttempt, MaxReconnects, _reconnectReason) + "\n" + summary,
                    new List<MenuItem> { new MenuItem(T("Stop trying"), cancel) }, cancel, 0, infoLines: 3, icon: "play");
            else
                _menu.Show(T("Starting {0}", app.Title), summary,
                    new List<MenuItem> { new MenuItem(T("Cancel"), cancel) }, cancel, 0, infoLines: 2, icon: "play");

            var http = NewHttp(host);
            var session = new StreamSession(http, config) { ViewOnly = _settings.ViewOnly, DropPercent = TestDropPercent() };
            var hostStats = new HostFrameStats(config.Fps);
            _hostStats = hostStats;
            session.FrameReady += f => { hostStats.Add(f); _player?.Enqueue(f); };
            session.AudioSamples += (pcm, n) =>
            {
                var player = _player;
                if (player != null && player.AudioActive) player.PushAudio(pcm, n);
                else _audio?.Push(pcm, n);
            };
            session.HdrChanged += on => Post(() =>
            {
                if (_session == session && _streaming && session.Config.Hdr)
                    _toast.Show(on ? T("HDR on") : T("The PC's screen has HDR off: the picture comes in 10-bit SDR"));
            });
            session.Ended += reason => Post(() => { if (_session == session) SessionDropped(reason); });
            session.Rumble += (n, lo, hi) =>
            {
                // To the pad behind that host controller, if it has force feedback (the gamepads lines say which do).
                int dev = _router.DeviceOfSlot(n);
                if (Interlocked.Increment(ref _rumbleLogged) == 1) Log.Info($"rumble: controller {n + 1} {lo}/{hi} -> {(dev >= 0 ? "pad " + (dev + 1) : "no pad")}");
                if (dev >= 0 && !_streamMenuOpen && _settings.Rumble) _pads?.Rumble(dev, lo, hi);
            };
            _session = session;
            _streamHttp = http;
            _streamHost = host;
            _streamApp = app;
            _modifiers = KeyModifiers.None;
            _afterEnd = null;
            Log.Info($"stream: {app.Title} on {host.Name} at {host.Address}:{host.HttpPort}");

            Background(async () =>
            {
                try
                {
                    await session.StartAsync(app.Id, cts.Token, app.Uuid);
                    Post(() => { if (_session == session && !cts.IsCancellationRequested) BeginPlayback(config); });
                }
                catch (Exception) when (cts.IsCancellationRequested)
                {
                    Log.Info("stream start: cancelled");
                }
                catch (Exception e)
                {
                    Log.Warn("stream start: " + e);
                    Post(() =>
                    {
                        if (_session != session) return;
                        // While reconnecting the PC may still be coming back: keep trying.
                        if (_reconnectAttempt > 0 && _reconnectAttempt < MaxReconnects) Reconnect("could not start: " + e.Message);
                        else { _reconnectAttempt = 0; EndStream("could not start: " + e.Message, false, T("Could not start: {0}", e.Message)); }
                    });
                }
            });
        }

        /// <summary>
        /// The session ended by itself. A stream that was playing and lost its connection starts again (Reconnect);
        /// the host ending it normally, or the TV taking the decoder, ends it for good.
        /// </summary>
        void SessionDropped(string reason)
        {
            bool network = reason.StartsWith("control connection lost", StringComparison.Ordinal) ||
                           reason.StartsWith("video stopped", StringComparison.Ordinal) ||
                           reason.StartsWith("no video received", StringComparison.Ordinal) ||
                           (reason.StartsWith("the host ended the session (", StringComparison.Ordinal));
            if (_settings.AutoReconnect && network && _streamHost != null && _streamApp != null)
            {
                if (Clock.Milliseconds - _playStartMs > 20000) _reconnectAttempt = 0;   // it had been fine for a while
                if (_reconnectAttempt < MaxReconnects) { Reconnect(reason); return; }
            }
            _reconnectAttempt = 0;
            EndStream(reason, false);
        }

        /// <summary>Tears the stream down and starts it again after a short wait (longer with each attempt).</summary>
        void Reconnect(string reason)
        {
            var host = _streamHost;
            var app = _streamApp;
            _reconnectAttempt++;
            _reconnectReason = reason;
            int waitMs = Math.Min(1000 * _reconnectAttempt, 4000);
            Log.Info($"stream: reconnecting in {waitMs} ms (attempt {_reconnectAttempt} of {MaxReconnects}): {reason}");
            int attempt = _reconnectAttempt;
            _afterEnd = () =>
            {
                _screen = "reconnecting";
                ShowLayer(grid: false);
                Action cancel = () => { _reconnectAttempt = 0; ShowApps(host); };
                _menu.Show(T("Reconnecting to {0}", app.Title), T("The stream dropped: {0}", reason) + "\n" + T("Trying again (attempt {0} of {1})…", attempt, MaxReconnects),
                    new List<MenuItem> { new MenuItem(T("Stop trying"), cancel) }, cancel, 0, infoLines: 3, icon: "play");
                Background(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(waitMs);
                    Post(() => { if (_screen == "reconnecting" && _reconnectAttempt == attempt) StartStream(host, app, reconnecting: true); });
                });
            };
            EndStream(null, false);
        }

        void BeginPlayback(StreamConfig config)
        {
            _playerFallback = false;
            if (!StartPlayer(config, _settings.ToPlayerOptions())) return;
            if (_settings.TvGameMode)
            {
                Log.Info("game mode " + GameMode.Set(true));
                _gameModeOn = true;
            }
            _streaming = true;
            _streamMenuOpen = false;
            _screen = "stream";
            _background.Hide();
            _header.Hide();
            _grid.Root.Hide();
            _menu.Root.Hide();
            _hints.Root.Hide();
            _mouseArea.Show();
            _hudMs = 0;
            _hudFps = -1;
            ApplyStatsMode();
            _lastStatsMs = 0;
            _statsTicks = 0;
            _logMs = 0;
            _stallWatch = new StallWatch();
            _statsTimer.Start();
            _router.Attach(_session);   // pads are announced to the host as they get used
            // Artemis' "remember mouse mode": otherwise every stream starts with the pads as controllers.
            _router.MouseMode = _settings.RememberMouseMode && _settings.MouseModeOn;
            UpdateCapture();
            if (_settings.KeepAwake) KeepAwake(true);
            ProbeLiveBitrate(_session, _streamHttp);
            if (_settings.ViewOnly) _toast.Show(T("View only: nothing you press reaches the PC (stream menu to change it)"), 5000);
            // Apollo/Vibepollo take no input from a newly paired client until it is allowed in their Web UI: say so,
            // otherwise the gamepad just seems broken.
            else if (_session.HostInfo?.MissingInputs() is string missing)
                _toast.Show(T("The PC takes no {0} from this TV: allow it in its Web UI (Client Management)",
                    string.Join(T(", "), missing.Split(", ").Select(m =>   // ", " is "、" in Chinese
                        m == "gamepads" ? T("gamepads") : m == "keyboard" ? T("keyboard") : T("mouse")))), 8000);
            _session.RequestIdrFrame();   // the player starts from an IDR
            _playStartMs = Clock.Milliseconds;
            Log.Info("stream: playing" + (_reconnectAttempt > 0 ? $" (reconnected, attempt {_reconnectAttempt})" : ""));
        }

        /// <summary>
        /// Creates the player, and the AudioPlayback output when the sound does not go through it. False when the
        /// stream had to end.
        /// </summary>
        bool StartPlayer(StreamConfig config, PlayerOptions options)
        {
            LivePlayer player;
            try
            {
                player = new LivePlayer(config, options, () => _session?.RequestIdrFrame());
                player.Failed += reason => Post(() => PlayerFailed(player, config, reason));
                player.Start(Window.Instance);
                _player = player;
            }
            catch (Exception e)
            {
                Log.Error("player: " + e);
                EndStream("the TV's video player failed: " + e.Message, false, T("The TV's video player failed: {0}", e.Message));
                return false;
            }
            if (!config.PlayAudioOnHost && !player.AudioActive && _audio == null)
            {
                var audio = new AudioOut();
                audio.Start();
                _audio = audio;
            }
            Log.Info($"audio: {(config.PlayAudioOnHost ? "on the PC" : player.AudioActive ? "through the video player" : "through the system mixer")}");
            return true;
        }

        /// <summary>
        /// The player gave up. If it was set up with game mode or the sound in it, it is set up once more without them,
        /// in case this TV does not take them; otherwise the stream ends.
        /// </summary>
        void PlayerFailed(LivePlayer player, StreamConfig config, string reason)
        {
            if (_player != player) return;
            if (player.UsedExtras && !_playerFallback && _session != null && !reason.Contains("another app"))
            {
                _playerFallback = true;
                Log.Warn("player: failed with game mode or sound in the player (" + reason + "); trying again without them");
                var options = player.Options.Clone();
                options.GameMode = false;
                options.AudioInPlayer = false;
                _player = null;
                player.Dispose();
                if (StartPlayer(config, options)) _session?.RequestIdrFrame();
                return;
            }
            // Measured on a Tizen 9 TV: AV1 3840x2160 at 90 and 120 fps is refused at prepare (it decodes a 4K frame in
            // about 15 ms, so 60 fps is its limit); say what to change instead of only "could not be prepared".
            string shown = reason;
            if (reason.Contains("could not be prepared") && config.Fps > 120)
                shown = T("The TV's player does not take {0} fps. Rates above 120 are experimental: choose 120 fps or less.", config.Fps);
            else if (reason.Contains("could not be prepared") && config.Fps > 60)
                shown = T("The TV's decoder does not take {0}×{1} at {2} fps. Choose 60 fps, or a lower resolution (1440p or 1080p) for 90 or 120 fps.",
                          config.Width, config.Height, config.Fps);
            EndStream("video: " + reason, false, T("Video: {0}", shown));
        }

        /// <summary>
        /// Ends the stream (reason null: the user left) and returns to the app list, or to _afterEnd. The reason goes to
        /// the log in English; shown, when given, is what the screen says instead (translated).
        /// </summary>
        void EndStream(string reason, bool quitApp, string shown = null)
        {
            var session = _session;
            if (session == null) return;
            var http = _streamHttp;
            var host = _streamHost;
            var after = _afterEnd;
            _afterEnd = null;
            _session = null;
            _streamHttp = null;
            _startCts?.Cancel();
            CloseTextEntry();
            _streaming = false;
            _streamMenuOpen = false;
            _router.Detach();
            _pointerFreed = false;
            _connPoor = false;
            _connWindowMs = 0;
            _connLastLossPct = 0;
            _pads?.StopRumble();
            UpdateCapture();
            KeepAwake(false);
            string summary = _settings.StreamSummary && after == null ? StreamSummaryText(session, true) : null;
            if (summary != null) Log.Info("stream: summary: " + StreamSummaryText(session, false));
            _liveBitrate = false;
            _summaryStartMs = 0;
            if (_player != null) Log.Info("stats: " + StatsLine());
            _stallWatch?.Stop();
            _stallWatch = null;
            var player = _player;
            _player = null;
            player?.Dispose();
            var audio = _audio;
            _audio = null;
            audio?.Dispose();
            if (_gameModeOn)
            {
                Log.Info("game mode " + GameMode.Set(false));
                _gameModeOn = false;
            }
            _statsTimer.Stop();
            _statsBox.Hide();
            _hud.Hide();
            _mouseArea.Hide();
            Log.Info("stream: ended" + (reason != null ? ": " + reason : quitApp ? " (app quit)" : ""));
            Background(async () =>
            {
                try { await session.StopAsync(quitApp); }
                catch (Exception e) { Log.Warn("stream stop: " + e.Message); }
                finally { session.Dispose(); http?.Dispose(); }
                Post(() => { if (reason == null) (after ?? (() => ShowApps(host)))(); });
            });
            if (summary != null) _toast.Show(summary, 9000);
            if (reason != null) ShowMessage(T("Stream ended"), shown ?? reason, () => ShowApps(host), "pc");
            else
            {
                _screen = "ending";
                ShowLayer(grid: false);
                _hints.Set();
                _menu.Show(host.Name ?? host.Address, quitApp ? T("Quitting the app…") : after != null ? T("Restarting the stream…") : T("Disconnecting…"),
                    new List<MenuItem>(), null, icon: "pc");
            }
        }

        /// <summary>Stops and starts the stream again with the current settings (the stream menu's settings page).</summary>
        void RestartStream()
        {
            var host = _streamHost;
            var app = _streamApp;
            if (_session == null || host == null || app == null) return;
            _settings.Save();
            _afterEnd = () => StartStream(host, app);
            EndStream(null, false);
        }

        // ---------------------------------------------------------------- stream menu

        void ShowStreamMenu()
        {
            if (!_streaming) return;
            _streamMenuOpen = true;
            _router.Paused = true;
            _pads?.StopRumble();
            UpdateCapture();
            _screen = "streammenu";
            Action resume = CloseStreamMenu;
            var items = new List<MenuItem>
            {
                new MenuItem(T("Resume"), resume) { Icon = "play" },
                new MenuItem(T("Stream settings"), ShowStreamSettings) { Icon = "settings" },
            };
            if (_liveBitrate && _settings.LiveBitrate)
                items.Add(new MenuItem(T("Bitrate now (Vibepollo)"), () => { StepLiveBitrate(1); _menu.Redraw(); })
                {
                    Value = LiveBitrateText, Change = StepLiveBitrate,
                    Help = T("Changes this stream's bitrate on the spot, without restarting it (the PC runs Vibepollo).") + " " +
                           (_settings.AdaptiveBitrate ? T("The adaptive bitrate stays at or below it.") + " " : "") +
                           T("The Bitrate setting for the next streams stays as it was."),
                });
            items.AddRange(new[]
            {
                new MenuItem(T("Statistics"), () => { StepStatsMode(1); _menu.Redraw(); })
                    { Value = () => T(Settings.StatsModes[_settings.StatsMode]), Change = d => { StepStatsMode(d); _menu.Redraw(); },
                      Help = T("Over the video while it plays: Compact is the frame rate and the latency from the PC to the screen; Detailed adds the bitrate, lost frames and each part of the latency.") },
                new MenuItem(T("Type text"), ShowTextEntry) { Help = T("Opens the TV's keyboard; each letter goes to the PC as you type it.") },
                new MenuItem(T("Gamepad as mouse"), () => { _router.MouseMode = !_router.MouseMode; _menu.Redraw(); })
                    { Value = () => _router.MouseMode ? T("On") : T("Off"), Help = T("As in Moonlight: either stick moves the pointer, A/B/X click left/right/middle, LB/RB go back/forward and the D-pad scrolls. Back is Escape and Y opens the keyboard. Holding Start for a moment also switches it.") },
                new MenuItem(T("Mouse"), () => { SetMouseRelative(!_settings.MouseRelative); _menu.Redraw(); })
                    { Value = () => _settings.MouseRelative ? T("Games") : T("Desktop"), Help = MouseHelp },
                new MenuItem(T("View only"), () => { SetViewOnly(!_settings.ViewOnly); _menu.Redraw(); })
                    { Value = () => _settings.ViewOnly ? T("On") : T("Off"), Help = T("Nothing you press (gamepads, keyboard, mouse) reaches the PC: for watching someone play there. BACK and the menu combination still work.") },
                new MenuItem(T("Send Escape"), () => { TapKey(0x1B); CloseStreamMenu(); }),
                new MenuItem(T("Send the Windows key"), () => { TapKey(0x5B); CloseStreamMenu(); }),
                new MenuItem(T("Send Alt+Tab"), () => { _session?.SendKeyboard(0xA4, true, KeyModifiers.Alt); TapKey(0x09, KeyModifiers.Alt); _session?.SendKeyboard(0xA4, false); CloseStreamMenu(); }),
                new MenuItem(T("Controls"), () => ShowControls(ShowStreamMenu, true)) { Help = T("What each button of the remote, a gamepad, a keyboard and a mouse does.") },
                new MenuItem(T("Disconnect"), Disconnect)
                    { Icon = "power", Help = _settings.QuitAppAfter ? T("The app on the PC is quit too (Settings: Close the app on the PC).") : T("The app keeps running on the PC.") },
                new MenuItem(T("Quit the app"), () => EndStream(null, true)) { Icon = "stop" },
            });
            _menu.Show(_streamApp?.Title ?? T("Stream"), ShortStats(), items, resume, 0, infoLines: 3, side: true);
            _menu.Root.Show();
            _statsBox.Text = StatsText();
            _statsBox.Show();
            _hud.Hide();
            _mouseArea.Hide();
        }

        void ShowStreamSettings()
        {
            if (!_streaming) return;
            _screen = "streammenu";
            var all = SettingsItems(true);
            // The settings that make sense mid-stream; the rest stay in the main settings screen.
            var keep = new HashSet<string> { T("Resolution"), T("Frame rate"), T("Bitrate"), T("Video codec"), "HDR", T("Virtual display (Apollo, Vibepollo)"),
                                             T("Render scale (Apollo, Vibepollo)"), T("Low latency mode"), T("Player game mode"), T("Skip picture processing"),
                                             T("Sound"), T("Sound output") };
            var items = new List<MenuItem>();
            foreach (var item in all) if (!item.Header && keep.Contains(item.Label)) items.Add(item);
            items.Add(new MenuItem(T("Restart with these settings"), RestartStream) { Icon = "play" });
            items.Add(new MenuItem(T("Back"), ShowStreamMenu));
            _menu.Show(T("Stream settings"), T("Changes apply when the stream restarts; the app on the PC keeps running."), items,
                () => { _settings.Save(); ShowStreamMenu(); }, 0, infoLines: 3, side: true);
        }

        void CloseStreamMenu()
        {
            if (!_streaming) return;
            _streamMenuOpen = false;
            _router.Paused = false;
            _screen = "stream";
            _menu.Root.Hide();
            _mouseArea.Show();
            ApplyStatsMode();
            UpdateCapture();
        }

        /// <summary>
        /// What the stream takes while it is in front, given back to menus and the text box:
        /// <list type="bullet">
        /// <item>The pads read directly (EvdevGamepads.Grab): otherwise the TV also acts on them (Guide opens its menu,
        /// the right stick changes the volume). The TV's pad keys drive the menus.</item>
        /// <item>A mouse on the TV, held for relative movement (PointerLock), unless set to desktop mode or freed with
        /// Ctrl+Alt+Shift+Z.</item>
        /// <item>The mouse mode notice.</item>
        /// </list>
        /// </summary>
        void UpdateCapture()
        {
            bool front = _streaming && !_streamMenuOpen && _screen == "stream";
            _pads?.Grab(front);
            if (_connectionWarning != null)
            {
                if (front && _connPoor && _settings.ConnectionWarnings) _connectionWarning.Show(); else _connectionWarning.Hide();
            }
            _pointer?.Set(front && _settings.MouseRelative && !_pointerFreed);
            UpdateMouseBadge();
        }

        /// <summary>A notice in the corner while the gamepads are a mouse, as the WebRTC client shows.</summary>
        void UpdateMouseBadge()
        {
            if (_mouseBadge == null) return;
            bool show = _streaming && !_streamMenuOpen && _screen == "stream" && _router.MouseMode;
            if (show) _mouseBadge.Show(); else _mouseBadge.Hide();
        }

        void TapKey(short vk, KeyModifiers modifiers = KeyModifiers.None)
        {
            _session?.SendKeyboard(vk, true, modifiers);
            _session?.SendKeyboard(vk, false, modifiers);
        }

        // ---------------------------------------------------------------- statistics

        /// <summary>Every stats tick: Moonlight's connection status over 3 s windows of frames received and lost.</summary>
        void CheckConnection()
        {
            var vs = _session?.VideoStats;
            if (vs == null) return;
            long now = Clock.Milliseconds;
            if (_connWindowMs == 0) { _connWindowMs = now; _connFrames = vs.FramesComplete; _connLost = vs.FramesLost; return; }
            if (now - _connWindowMs < 3000) return;
            long good = vs.FramesComplete - _connFrames, lost = vs.FramesLost - _connLost;
            _connWindowMs = now; _connFrames = vs.FramesComplete; _connLost = vs.FramesLost;
            if (good + lost <= 0) return;
            int pct = (int)(lost * 100 / (good + lost));
            bool was = _connPoor;
            if (pct >= 30 || (pct >= 15 && _connLastLossPct >= 15)) _connPoor = true;
            else if (pct <= 5) _connPoor = false;
            _connLastLossPct = pct;
            AdaptBitrate(pct);
            if (_connPoor != was)
            {
                Log.Info($"stream: connection {(_connPoor ? "poor" : "fine again")} ({pct} % of frames lost in 3 s)");
                UpdateCapture();
            }
        }

        void UpdateStats()
        {
            if (!_streaming) return;
            string text = StatsText();
            if (_streamMenuOpen) { _statsBox.Text = text; if (_menu.Current?.Label == T("Resume") || _screen == "streammenu") _menu.SetInfo(ShortStats()); }
            else if (_settings.StatsMode == 2) _statsBox.Text = text;
            else if (_settings.StatsMode == 1) _hud.Text = HudText();
            if (++_statsTicks % 10 == 0) Log.Info("stats: " + StatsLine());   // every 5 s, for the log
            CheckConnection();
            SampleForSummary();
        }

        string HdrText(StreamConfig c) => !c.Hdr ? "" : _session?.HdrActive == true ? " HDR" : " 10-bit";

        string ShortStats()
        {
            var c = _session?.Config;
            var p = _player;
            if (c == null) return "";
            string delay = p == null ? "" : p.LowLatencyActive
                ? " · " + T("player delay {0} ms", p.Stats.PlayerDelayMs) + (p.Stats.DecodeMs >= 0 ? " " + T("(decode {0})", p.Stats.DecodeMs) : "")
                : " · " + T("buffer {0} ms", p.Stats.LeadMs);
            return $"{c.Width}×{c.Height} · {c.Fps} fps · {c.BitrateKbps / 1000} Mbps · {c.Codec}{HdrText(c)}{delay}\nRTT {_session?.ControlRttMs} ms · {_router.Describe(true)}";
        }

        string StatsText()
        {
            var session = _session;
            var player = _player;
            if (session == null) return "";
            var vs = session.VideoStats;
            var au = session.AudioStats;
            var c = session.Config;
            long now = Clock.Milliseconds;
            double seconds = _lastStatsMs == 0 ? 0 : (now - _lastStatsMs) / 1000.0;
            long frames = vs?.FramesComplete ?? 0, bytes = vs?.Bytes ?? 0, submitted = player?.Stats.Submitted ?? 0;
            string rate = seconds > 0
                ? $"{(frames - _lastFrames) / seconds:0} fps received, {(submitted - _lastSubmitted) / seconds:0} fps to the player, {(bytes - _lastBytes) * 8 / seconds / 1e6:0.0} Mbps"
                : "…";
            if (seconds == 0 || seconds > 0.4) { _lastFrames = frames; _lastBytes = bytes; _lastSubmitted = submitted; _lastStatsMs = now; }
            var p = player?.Stats;
            return $"{c.Width}×{c.Height} {c.Fps} fps {c.Codec}{HdrText(c)} · {rate}\n{LatencyLine()}\n" +
                   $"network: lost frames {vs?.FramesLost}, FEC recovered {vs?.PacketsRecovered} packets, IDR requests {vs?.IdrRequests}, " +
                   (session.Rtsp?.ReferenceFrameInvalidation == true ? $"recovered without IDR {vs?.Recoveries} ({vs?.Invalidations} requests), " : "") +
                   $"RTT {session.ControlRttMs} ms\n" +
                   (p == null ? "player: -\n" :
                   (player.LowLatencyActive
                       ? $"player: {p.State}, {p.Mode}, delay {p.PlayerDelayMs} ms, decode {p.DecodeMs} ms, frame age at submit {p.AgeMs} ms, latency {p.Latency}, prepared in {p.PrepareMs} ms\n"
                       : $"player: {p.State}, {p.Mode}, lead {p.LeadMs} ms (max {p.MaxLeadMs}), queued {p.DepthMs} ms, squeezed {p.Compressed}, prepared in {p.PrepareMs} ms\n") +
                   $"dropped: full {p.DroppedFull}, queue {p.DroppedQueue}, waiting for IDR {p.SkippedUntilIdr}, by the player {p.PlayerDropped}, errors {p.Errors}{(player.LastError != null ? " · " + player.LastError : "")}\n") +
                   (player != null && player.AudioActive
                       ? $"audio (player): {au?.PacketsReceived} packets, concealed {au?.PacketsConcealed}, played {p.AudioSubmitted}, " +
                         $"refused (player full) {p.AudioFull}, before start {p.AudioNotReady}{AudioErrors(au)}\n"
                       : $"audio: {au?.PacketsReceived} packets, concealed {au?.PacketsConcealed}, played {_audio?.Written}, dropped {_audio?.Dropped} ({_audio?.DropDetail}){AudioErrors(au)}{(_audio?.Error != null ? " · " + _audio.Error : "")}\n") +
                   $"gamepads: {_router.Describe()} · game mode {(_gameModeOn ? "requested" : "off")}";
        }

        /// <summary>The audio's failures for the overlay, only those that happened: nothing on a healthy stream.</summary>
        static string AudioErrors(AudioStats au)
        {
            if (au == null) return "";
            string text = (au.DecodeErrors > 0 ? $", decoder refused {au.DecodeErrors}" : "") +
                          (au.OutputErrors > 0 ? $", output failed {au.OutputErrors}" : "") +
                          (au.IgnoredPackets > 0 ? $", not audio {au.IgnoredPackets}" : "");
            return text;
        }

        /// <summary>One line for the log: rates since the previous line, and the delays seen.</summary>
        /// <summary>
        /// What happened to the audio since the previous line, and whether the app stalled: packets received, missing
        /// (lost on the way), the longest wait between two, played and dropped; then the longest stall of the whole app
        /// and the GCs. Few packets with none missing and no stall: the host sent less.
        /// </summary>
        string AudioWindow(double sec)
        {
            var au = _session?.AudioStats;
            var audio = _audio;
            var ps = _player?.AudioActive == true ? _player.Stats : null;
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            var stall = _stallWatch?.Take() ?? (0, 0);
            long rx = au?.PacketsReceived ?? 0, missing = au?.MissingPackets ?? 0;
            long written = ps != null ? ps.AudioSubmitted : audio?.Written ?? 0;
            long dropped = ps != null ? ps.AudioTrimmed + ps.AudioFull + ps.AudioNotReady : audio?.Dropped ?? 0;
            long refused = au?.DecodeErrors ?? 0, failed = au?.OutputErrors ?? 0, ignored = au?.IgnoredPackets ?? 0;
            string line = sec <= 0 ? "" :
                $" (5 s: rx {rx - _logAudioRx} missing {missing - _logAudioMissing} gap max {au?.TakeMaxGap()} ms, decode max {au?.TakeMaxDecode() / 1000.0:0.0} ms, played {written - _logAudioWritten} " +
                $"dropped {dropped - _logAudioDropped}, decoder refused {refused - _logAudioRefused} output failed {failed - _logAudioFailed} not audio {ignored - _logAudioIgnored}; " +
                $"app stall max {stall.max} ms, {stall.count} over {StallWatch.StallMs}; GC {g0 - _logGc0}/{g1 - _logGc1}/{g2 - _logGc2})";
            _logAudioRx = rx; _logAudioMissing = missing; _logAudioWritten = written; _logAudioDropped = dropped;
            _logAudioRefused = refused; _logAudioFailed = failed; _logAudioIgnored = ignored;
            _logGc0 = g0; _logGc1 = g1; _logGc2 = g2;
            return line;
        }

        string StatsLine()
        {
            var session = _session;
            var player = _player;
            if (session == null) return "-";
            var vs = session.VideoStats;
            var p = player?.Stats;
            long now = Clock.Milliseconds;
            double sec = _logMs == 0 ? 0 : (now - _logMs) / 1000.0;
            long frames = vs?.FramesComplete ?? 0, bytes = vs?.Bytes ?? 0, submitted = p?.Submitted ?? 0;
            string rates = sec > 0
                ? $"rx {(frames - _logFrames) / sec:0.0} fps {(bytes - _logBytes) * 8 / sec / 1e6:0.0} Mbps, player {(submitted - _logSubmitted) / sec:0.0} fps"
                : "rx -";
            _logFrames = frames; _logBytes = bytes; _logSubmitted = submitted; _logMs = now;
            if (p == null) return rates;
            var max = p.TakeMax();
            string sound = player.AudioActive
                ? $"audio player {p.AudioSubmitted} full {p.AudioFull} notready {p.AudioNotReady}"
                : $"audio {_audio?.Written}/{_audio?.Dropped}";
            return $"{rates}; lost {vs?.FramesLost} fec {vs?.PacketsRecovered} idr {vs?.IdrRequests} rfi {vs?.Recoveries}/{vs?.Invalidations} rtt {session.ControlRttMs} ms; " +
                   $"{p.State} {p.Mode}: delay {p.PlayerDelayMs} ms (max {max.delay}), decode {p.DecodeMs} ms (max {max.decode}), age {p.AgeMs} ms (max {max.age}), lead {p.LeadMs} (max {max.lead}), " +
                   $"queued {p.DepthMs} ms, latency {p.Latency}; {p.ClientText()}; drops full {p.DroppedFull} queue {p.DroppedQueue} idr {p.SkippedUntilIdr} player {p.PlayerDropped} errors {p.Errors}; " +
                   $"{sound}{AudioWindow(sec)}; {_hostStats?.Take()}; {LatencyLog()}; pads {_router.Describe()}";
        }
    }
}
