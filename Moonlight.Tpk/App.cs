using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core;
using Moonlight.Core.Http;
using Moonlight.Core.Input;
using Moonlight.Tpk.Input;
using Moonlight.Tpk.Media;
using Moonlight.Tpk.Native;
using Moonlight.Tpk.Ui;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using static Moonlight.Tpk.I18n;
using Path = System.IO.Path;
using Timer = Tizen.NUI.Timer;

namespace Moonlight.Tpk
{
    /// <summary>
    /// Moonlight for Samsung TVs: the GameStream client in Moonlight.Core, video on the TV's video plane through
    /// libesplusplayer (LivePlayer), sound through AudioPlayback, gamepads from evdev and the TV's game mode.
    /// The NUI window is transparent; while a stream runs only the optional statistics box and the stream menu are
    /// drawn over the video. The class is split by topic: App.Screens (menus), App.Stream, App.Input, App.Test.
    /// </summary>
    partial class App : NUIApplication
    {
        const string DeviceName = "Vibelight";

        public App() : base("", WindowMode.Transparent) { }

        string _data;
        StreamWriter _log;
        readonly object _logLock = new object();
        ClientIdentity _identity;
        string _identityError;
        HostStore _store;
        Settings _settings;
        EvdevGamepads _pads;
        readonly PadRouter _router = new PadRouter();

        // Views, bottom to top: background, header, card grid, list page, key hints, stats, mouse area, toast.
        ImageView _background;
        View _header;
        TextLabel _headerTitle, _headerSub, _clock, _padsLabel;
        TileGrid _grid;
        MenuView _menu;
        HintBar _hints;
        TextLabel _statsBox;
        View _mouseArea;
        Toast _toast;
        Timer _pump, _statsTimer, _slowTimer;
        readonly ConcurrentQueue<Action> _ui = new ConcurrentQueue<Action>();
        string _screen = "";

        readonly LinkedList<string> _inputLog = new LinkedList<string>();
        readonly List<string> _recentLog = new List<string>();   // the last lines, for the log screen

        /// <summary>
        /// Tells the window manager to treat the window as opaque although it has alpha. Otherwise E keeps the app we
        /// were opened from (Apps2Samsung, for one) visible underneath. Whenever E composites with GL instead of the
        /// hardware layers (the volume popup, a notification), that app is drawn under our transparent pixels and
        /// hides the video plane: the menu and the statistics then float over the other app. A separate method, so a
        /// runtime without SetOpaqueState fails here and not in OnCreate.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void SetOpaque(Window window) => window.SetOpaqueState(true);

        static void MarkOpaque(Window window)
        {
            try
            {
                SetOpaque(window);
                Log.Info($"window: opaque state {window.IsOpaqueState()}");
            }
            catch (Exception e)
            {
                Log.Warn("window: no opaque state (" + e.GetType().Name + ": " + e.Message + ")");
            }
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            // MOONLIGHT_DATA: a data folder for runs outside the package (tests over SSH), where the app has no data path.
            string dataOverride = Environment.GetEnvironmentVariable("MOONLIGHT_DATA");
            _data = !string.IsNullOrEmpty(dataOverride) ? dataOverride : Tizen.Applications.Application.Current.DirectoryInfo.Data;
            Directory.CreateDirectory(_data);
            OpenLog();
            Log.Info($"Vibelight {AppVersion} starting: .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, GC {System.Runtime.GCSettings.LatencyMode}");

            Window window = Window.Instance;
            window.BackgroundColor = Color.Transparent;   // the video plane shows through (0, 0, 0, 0) pixels
            MarkOpaque(window);
            window.KeyEvent += OnKey;
            window.WheelEvent += OnWheel;
            _settings = Settings.Load(_data);
            I18n.Use(_settings.Language);   // before the views, which take their texts when built
            BuildViews(window);
            _pointer = new PointerLock(window);
            _pointer.Moved += (dx, dy) => { if (_streaming && !_streamMenuOpen) _session?.SendMouseMove(dx, dy); };

            _pump = new Timer(16);
            _pump.Tick += (s, e) => { while (_ui.TryDequeue(out var a)) Safe(a); return true; };
            _pump.Start();
            _statsTimer = new Timer(500);
            _statsTimer.Tick += (s, e) => { UpdateStats(); return true; };
            _slowTimer = new Timer(5000);
            _slowTimer.Tick += (s, e) => { UpdateHeader(); return true; };
            _slowTimer.Start();

            _store = new HostStore(_data);

            _pads = new EvdevGamepads();
            _pads.Connected += (n, name) => { _router.Connected(n, name, _pads.IsVirtual(n), _pads.Info(n)); Post(() => PadConnected(n, name)); };
            _pads.Disconnected += n => { _router.Disconnected(n); Post(() => PadDisconnected(n)); };
            _pads.StateChanged += OnPadState;
            _router.MenuCombo += () => Post(ShowStreamMenu);
            _router.MouseModeChanged += on => Post(() =>
            {
                if (_settings.RememberMouseMode && _settings.MouseModeOn != on) { _settings.MouseModeOn = on; _settings.Save(); }
                if (_streaming) _toast.Show(on ? T("Gamepad as mouse: a stick moves, A clicks, the D-pad scrolls, Y types text") : T("Gamepad as controller"));
                UpdateMouseBadge();
                UpdateHeader();
            });
            _router.TextRequested += () => Post(ShowTextEntry);
            ApplyInputSettings();
            _pads.Start();

            ShowHosts();
            Task.Run(() =>
            {
                try
                {
                    long t0 = Clock.Milliseconds;
                    var identity = ClientIdentity.LoadOrCreate(Path.Combine(_data, "identity"));
                    Log.Info($"identity ready in {Clock.Milliseconds - t0} ms, unique id {identity.UniqueId}");
                    Post(() =>
                    {
                        _identity = identity;
                        RefreshHosts();
                        var pending = _openWhenReady;
                        _openWhenReady = null;
                        if (pending != null && _screen == "hosts") OpenHost(pending);
                        StartAutotest(); StartReplay(); StartKeys();
                    });
                }
                catch (Exception e)
                {
                    Log.Error("identity: " + e);
                    Post(() => { _identityError = e.GetType().Name + ": " + e.Message; if (_screen == "hosts") ShowHosts(); });
                }
            });
            Discover();
            StartUpdateCheck();
        }

        void BuildViews(Window window)
        {
            _background = Kit.Image(Theme.Res("ui/bg.png"), 0, 0, Theme.ScreenW, Theme.ScreenH);
            window.Add(_background);

            _header = new View { Position2D = new Position2D(0, 0), Size2D = new Size2D(Theme.ScreenW, 170) };
            // The Moonlight logo in synthwave colours (art/vibelight-logo.svg); round, with room for its glow.
            _header.Add(Kit.Image(Theme.Icon("logo"), Theme.Margin - 6, 44, 96, 96));
            _headerTitle = Kit.Label(Theme.Margin + 108, 40, 1100, 70, "Vibelight", 44, Theme.Text, true);
            _headerSub = Kit.Label(Theme.Margin + 110, 104, 1100, 36, "", 24, Theme.Dim);
            _clock = Kit.Label(1400, 46, 400, 60, "", 44, Theme.Text, false, HorizontalAlignment.End);
            _padsLabel = Kit.Label(1100, 104, 700, 36, "", 22, Theme.Dim, false, HorizontalAlignment.End);
            _header.Add(_headerTitle);
            _header.Add(_headerSub);
            _header.Add(_clock);
            _header.Add(_padsLabel);
            window.Add(_header);

            _grid = new TileGrid();
            window.Add(_grid.Root);
            _menu = new MenuView();
            window.Add(_menu.Root);
            _hints = new HintBar();
            window.Add(_hints.Root);

            _statsBox = new TextLabel
            {
                Position2D = new Position2D(30, 30), Size2D = new Size2D(1180, 340),
                BackgroundColor = new Color(0f, 0f, 0f, 0.62f), TextColor = Color.White,
                PixelSize = 22, MultiLine = true,
                Sensitive = false,   // the mouse goes through it to _mouseArea
            };
            Compat.SetCornerRadius(_statsBox, 16f);
            _statsBox.Hide();
            window.Add(_statsBox);

            BuildHud(window);

            _mouseArea = new View { Position2D = new Position2D(0, 0), Size2D = new Size2D(Theme.ScreenW, Theme.ScreenH) };
            _mouseArea.TouchEvent += OnTouch;
            _mouseArea.HoverEvent += OnHover;
            _mouseArea.Hide();
            window.Add(_mouseArea);

            _mouseBadge = new TextLabel
            {
                Text = T("Mouse mode · hold Start to go back to the controller"),
                Position2D = new Position2D(Theme.ScreenW - 30 - 720, 30), Size2D = new Size2D(720, 52),
                BackgroundColor = new Color(0f, 0f, 0f, 0.62f), TextColor = Color.White, PixelSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Sensitive = false,
            };
            Compat.SetCornerRadius(_mouseBadge, 26f);
            _mouseBadge.Hide();
            window.Add(_mouseBadge);

            _connectionWarning = new TextLabel
            {
                Text = T("Slow connection to the PC · lower the bitrate"),
                Position2D = new Position2D((Theme.ScreenW - 760) / 2, Theme.ScreenH - 30 - 56), Size2D = new Size2D(760, 56),
                BackgroundColor = new Color(0.55f, 0.08f, 0.08f, 0.78f), TextColor = Color.White, PixelSize = 24,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Sensitive = false,
            };
            Compat.SetCornerRadius(_connectionWarning, 28f);
            _connectionWarning.Hide();
            window.Add(_connectionWarning);

            BuildTextPanel(window);

            _toast = new Toast();
            window.Add(_toast.Root);
            UpdateHeader();
        }

        /// <summary>The clock and the gamepads in the header.</summary>
        void UpdateHeader()
        {
            _clock.Text = DateTime.Now.ToString("HH:mm");
            int pads = _pads?.Count ?? 0;
            _padsLabel.Text = pads == 0 ? T("No gamepad") : _router.Describe(true);
        }

        /// <summary>
        /// Uses the language of the settings (or the TV's) and gives the views that are built once their texts again;
        /// the screens take theirs each time they are shown.
        /// </summary>
        void ApplyLanguage()
        {
            I18n.Use(_settings.Language);
            if (_mouseBadge != null) _mouseBadge.Text = T("Mouse mode · hold Start to go back to the controller");
            if (_connectionWarning != null) _connectionWarning.Text = T("Slow connection to the PC · lower the bitrate");
            TextPanelLanguage();
            UpdateHeader();
        }

        /// <summary>The TV's language changed while the app runs: followed when the Language setting is Automatic.</summary>
        protected override void OnLocaleChanged(Tizen.Applications.LocaleChangedEventArgs e)
        {
            base.OnLocaleChanged(e);
            if (_settings == null || _settings.Language.Length > 0) return;
            ApplyLanguage();
            if (_screen == "hosts") ShowHosts();
        }

        /// <summary>Which views a kind of screen shows: grid screens have the header, list screens their own title.</summary>
        void ShowLayer(bool grid, bool header = true)
        {
            _background.Show();
            if (grid) { _grid.Root.Show(); _menu.Root.Hide(); }
            else { _grid.Root.Hide(); _menu.Root.Show(); }
            if (grid && header) _header.Show(); else _header.Hide();
            _hints.Root.Show();
        }

        // ---------------------------------------------------------------- plumbing

        void Post(Action action) => _ui.Enqueue(action);

        void Safe(Action action)
        {
            try { action(); }
            catch (Exception e) { Log.Error("ui: " + e); }
        }

        void Background(Func<Task> work)
        {
            Task.Run(async () =>
            {
                try { await work(); }
                catch (Exception e) { Log.Error("background: " + e); }
            });
        }

        NvHttp NewHttp(SavedHost host) =>
            new NvHttp(host.Address, _identity, host.HttpPort) { PinnedServerCertificate = host.ServerCertificate };

        static string HostKey(string address, int port) => address + ":" + port;

        void OpenLog()
        {
            try
            {
                string path = Path.Combine(_data, "moonlight.log");
                if (File.Exists(path)) File.Copy(path, Path.Combine(_data, "moonlight.prev.log"), true);
                _log = new StreamWriter(path, false) { AutoFlush = true };
            }
            catch (Exception) { _log = null; }
            Log.Sink = line =>
            {
                Tizen.Log.Info("MOONLIGHT", line);
                lock (_logLock)
                {
                    _log?.WriteLine(line);
                    _recentLog.Add(line.Length > 150 ? line.Substring(0, 150) + "…" : line);
                    if (_recentLog.Count > 400) _recentLog.RemoveRange(0, 100);
                }
            };
        }

        // ---------------------------------------------------------------- lifecycle

        string _caller;

        /// <summary>
        /// Notes who opened the app. The TV's app list iconifies itself when it opens another app; Apps2Samsung does not.
        /// Its white window then stays on screen under ours, the TV composites it into the plane below and it hides the video
        /// plane: the stream looks frozen, with the menu and statistics over a white page. Measured on 2026-12-04 with
        /// enlightenment_info: Apps2Samsung "fully obscured" by our opaque window but still composited, and gone as soon as it was
        /// iconified. An app cannot iconify another app's window, so the list of PCs says how to avoid it.
        /// </summary>
        protected override void OnAppControlReceived(Tizen.Applications.AppControlReceivedEventArgs e)
        {
            base.OnAppControlReceived(e);
            try { _caller = e.ReceivedAppControl.CallerApplicationId; } catch { _caller = null; }
            Log.Info("launched by " + (string.IsNullOrEmpty(_caller) ? "(no caller)" : _caller));
            if (_screen == "hosts") ShowHosts();
        }

        /// <summary>Apps2Samsung's app id is A2STVStore.Store.</summary>
        bool OpenedFromApps2Samsung => _caller != null && _caller.StartsWith("A2STVStore", StringComparison.Ordinal);

        // Leaving the screen (Home, another app) gives the decoder back: the stream ends, the app on the PC keeps running.
        protected override void OnPause()
        {
            base.OnPause();
            if (_session != null) EndStream(null, false);
        }

        protected override void OnTerminate()
        {
            if (_session != null)
            {
                var session = _session;
                _session = null;
                _router.Detach();
                _player?.Dispose();
                _audio?.Dispose();
                if (_gameModeOn) GameMode.Set(false);
                try { session.StopAsync(false).Wait(2000); } catch { }
                session.Dispose();
            }
            _pads?.Dispose();
            Log.Info("Vibelight stopped");
            lock (_logLock) { _log?.Dispose(); _log = null; }
            base.OnTerminate();
        }

        static void Main(string[] args) => new App().Run(args);
    }
}
