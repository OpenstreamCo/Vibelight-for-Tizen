using System;
using System.Text;
using System.Threading;
using Moonlight.Core;
using Moonlight.Core.Input;

namespace Moonlight.Tpk.Input
{
    /// <summary>
    /// Decides which pads reach the host and as which controller.
    /// <list type="bullet">
    /// <item>The TV's gamepad-service mirrors pads into "Virtual Gamepad" evdev nodes (no D-pad, digital triggers) and
    /// also turns them into key events: arrows from the D-pad and, for its own menus, from the left stick.</item>
    /// <item>A pad the app can read itself (USB or 2.4 GHz HID) is used directly. The virtual pads and the pad keys are
    /// then ignored; otherwise the same pad would reach the host twice and the stick would press the D-pad.</item>
    /// <item>With only virtual pads, arrows become the D-pad of the last active virtual pad, except while its left stick
    /// is pushed (those arrows come from the stick).</item>
    /// <item>A pad gets a host controller number the first time it is used in a stream, so idle mirrors never show up.</item>
    /// <item>Mouse mode (holding Start for 750 ms then letting go, or the stream menu): the pads drive the host's mouse
    /// instead of a controller, as in Moonlight's own mouse emulation (moonlight-qt, and Sunshine-Web-RTC for the WebRTC
    /// client): the stick pushed further moves the pointer, A/B/X click left/right/middle, LB/RB are back/forward and
    /// the D-pad scrolls (up/down, and left/right where the host is Sunshine). Added here: Back sends Escape and Y asks
    /// for the text box. Optionally one stick scrolls and the other moves the pointer (Artemis).</item>
    /// <item>A stick dead zone, radial and scaled, for sticks that drift (moonlight-tv, Artemis).</item>
    /// </list>
    /// Thread-safe: evdev states come from the gamepad thread, keys from the UI thread, mouse ticks from a timer.
    /// </summary>
    sealed class PadRouter
    {
        const int StickDeadzone = 8000, StickArrow = 12000, TriggerDeadzone = 30;
        const GamepadButtons Combo = GamepadButtons.Start | GamepadButtons.Back | GamepadButtons.LeftBumper | GamepadButtons.RightBumper;
        /// <summary>Holding Start alone this long, then letting go, switches mouse mode (Moonlight's MOUSE_EMULATION_LONG_PRESS_TIME).</summary>
        const int MouseToggleHoldMs = 750;
        const int MouseTickMs = 8;
        /// <summary>
        /// Moonlight's pointer speed: every 50 ms the pointer moves (stick / 32766 × 4)³ pixels, less a 2-pixel dead zone
        /// (MOUSE_EMULATION_POLLING_INTERVAL, _MOTION_MULTIPLIER, _DEADZONE). The same speed is spread over 8 ms ticks here
        /// (smoother than steps of 50 ms), and scaled by the stream height over 1080, so a 4K desktop is crossed in the
        /// same time as a 1080p one.
        /// </summary>
        const double EmulationPeriodS = 0.050, EmulationMultiplier = 4.0, EmulationDeadzonePx = 2.0;
        const short ScrollNotch = 120;

        sealed class Dev
        {
            public bool Connected, Virtual;
            public string Name;
            public PadInfo Info;
            public GamepadState Last;
            public int Slot = -1;
            public long ActiveMs = -1;   // never used yet
            public long StartDownMs = -1;
            public GamepadButtons MouseHeld;
        }

        readonly object _lock = new object();
        readonly Dev[] _devs = new Dev[16];
        readonly bool[] _slotUsed = new bool[16];
        StreamSession _session;
        bool _paused;
        int _keyTarget = -1;                 // the pad holding the key D-pad while any arrow is down
        GamepadButtons _keyDpad, _keyIgnored;
        bool _mouseMode;
        Timer _mouseTimer;
        double _accX, _accY, _scrollX, _scrollY;
        long _lastTickMs, _lastScrollMs;

        /// <summary>Start+Back+LB+RB on a routed pad while streaming; raised on the gamepad thread.</summary>
        public event Action MenuCombo;

        /// <summary>Mouse mode went on or off; raised on the gamepad thread or the caller's.</summary>
        public event Action<bool> MouseModeChanged;

        /// <summary>Y in mouse mode: the user wants to type text; raised on the gamepad thread.</summary>
        public event Action TextRequested;

        /// <summary>Whether holding Start switches mouse mode (a setting).</summary>
        public bool StartTogglesMouse { get; set; } = true;

        /// <summary>A and B, X and Y swapped on the way to the host (settings, for pads laid out like Nintendo's).</summary>
        public bool FlipAB { get; set; }
        public bool FlipXY { get; set; }

        /// <summary>
        /// Stick dead zone in percent (a setting, as in moonlight-tv and Artemis), for pads whose sticks drift: radial,
        /// and scaled so that past it the stick still covers the whole range.
        /// </summary>
        public int DeadzonePct { get; set; }

        /// <summary>In mouse mode, the stick that scrolls (Artemis): 0 none (the stick pushed further moves the pointer), 1 left, 2 right.</summary>
        public int ScrollStick { get; set; }

        GamepadState Out(GamepadState s)
        {
            if (FlipAB) s.Buttons = Swap(s.Buttons, GamepadButtons.A, GamepadButtons.B);
            if (FlipXY) s.Buttons = Swap(s.Buttons, GamepadButtons.X, GamepadButtons.Y);
            Deadzone(DeadzonePct, ref s.LeftStickX, ref s.LeftStickY);
            Deadzone(DeadzonePct, ref s.RightStickX, ref s.RightStickY);
            return s;
        }

        static void Deadzone(int pct, ref short x, ref short y)
        {
            if (pct <= 0 || (x == 0 && y == 0)) return;
            double magnitude = Math.Sqrt((double)x * x + (double)y * y);
            double zone = 32767.0 * pct / 100;
            if (magnitude <= zone) { x = y = 0; return; }
            double scale = (magnitude - zone) / (32767.0 - zone) * 32767.0 / magnitude;
            x = (short)Math.Clamp(Math.Round(x * scale), short.MinValue, short.MaxValue);
            y = (short)Math.Clamp(Math.Round(y * scale), short.MinValue, short.MaxValue);
        }

        static GamepadButtons Swap(GamepadButtons b, GamepadButtons p, GamepadButtons q)
        {
            bool hasP = (b & p) != 0, hasQ = (b & q) != 0;
            b &= ~(p | q);
            if (hasP) b |= q;
            if (hasQ) b |= p;
            return b;
        }

        public void Connected(int n, string name, bool isVirtual, PadInfo info)
        {
            lock (_lock)
            {
                bool hadPhysical = AnyPhysical;
                _devs[n] = new Dev { Connected = true, Virtual = isVirtual, Name = name, Info = info };
                if (!isVirtual && !hadPhysical)
                {
                    for (int i = 0; i < _devs.Length; i++)
                        if (_devs[i] != null && _devs[i].Virtual) ReleaseSlot(_devs[i]);
                    ReleaseKeys();
                    Log.Info($"gamepads: \"{name}\" is read directly; the TV's virtual pads and pad keys are ignored while it is connected");
                }
            }
        }

        public void Disconnected(int n)
        {
            lock (_lock)
            {
                var d = _devs[n];
                if (d == null) return;
                ReleaseMouse(d);
                ReleaseSlot(d);
                if (_keyTarget == n) ReleaseKeys();
                _devs[n] = null;
            }
        }

        /// <summary>Whether the pad's input counts (menus included): physical pads always, virtual ones only alone.</summary>
        public bool IsUsed(int n)
        {
            lock (_lock) return Used(_devs[n]);
        }

        public bool AnyPhysical
        {
            get
            {
                lock (_lock)
                {
                    foreach (var d in _devs) if (d != null && d.Connected && !d.Virtual) return true;
                    return false;
                }
            }
        }

        bool Used(Dev d) => d != null && d.Connected && (!d.Virtual || !AnyPhysical);

        /// <summary>The evdev pad behind a host controller number (for rumble), or -1.</summary>
        public int DeviceOfSlot(int slot)
        {
            lock (_lock)
            {
                for (int i = 0; i < _devs.Length; i++)
                    if (_devs[i] != null && _devs[i].Slot == slot) return i;
                return -1;
            }
        }

        /// <summary>A stream starts: controllers are announced to it as they get used.</summary>
        public void Attach(StreamSession session)
        {
            lock (_lock)
            {
                _session = session;
                _paused = false;
                Array.Clear(_slotUsed, 0, _slotUsed.Length);
                foreach (var d in _devs) if (d != null) { d.Slot = -1; d.MouseHeld = GamepadButtons.None; d.StartDownMs = -1; }
                ReleaseKeys();
            }
        }

        public void Detach()
        {
            lock (_lock)
            {
                foreach (var d in _devs) if (d != null) ReleaseMouse(d);
                _session = null;
                Array.Clear(_slotUsed, 0, _slotUsed.Length);
                foreach (var d in _devs) if (d != null) d.Slot = -1;
                ReleaseKeys();
            }
        }

        /// <summary>The stream menu is open: nothing goes to the host, and everything held is released.</summary>
        public bool Paused
        {
            set
            {
                lock (_lock)
                {
                    _paused = value;
                    if (!value) return;
                    ReleaseKeys();
                    foreach (var d in _devs)
                    {
                        if (d == null) continue;
                        ReleaseMouse(d);
                        d.StartDownMs = -1;
                        if (d.Slot >= 0) _session?.SendGamepad(d.Slot, default);
                    }
                }
            }
        }

        /// <summary>The pads drive the host's mouse instead of controllers. Set when a stream starts (the "remember mouse mode" setting).</summary>
        public bool MouseMode
        {
            get { lock (_lock) return _mouseMode; }
            set
            {
                lock (_lock)
                {
                    if (_mouseMode == value) return;
                    _mouseMode = value;
                    foreach (var d in _devs)
                    {
                        if (d == null) continue;
                        if (value)
                        {
                            // What the host holds for this controller is let go, and what is held now counts as already
                            // pressed (no click from the A that was down when the mode changed).
                            if (d.Slot >= 0) _session?.SendGamepad(d.Slot, default);
                            d.MouseHeld = d.Last.Buttons;
                        }
                        else ReleaseMouse(d);
                    }
                    _accX = _accY = 0;
                    _lastTickMs = Clock.Milliseconds;
                    if (value) _mouseTimer = new Timer(_ => MouseTick(), null, MouseTickMs, MouseTickMs);
                    else { _mouseTimer?.Dispose(); _mouseTimer = null; }
                }
                Log.Info("gamepads: mouse mode " + (value ? "on" : "off"));
                MouseModeChanged?.Invoke(value);
            }
        }

        /// <summary>A pad's new evdev state (gamepad thread). Returns true when it went to the host.</summary>
        public bool State(int n, GamepadState s)
        {
            bool combo = false, toggle = false, text = false;
            lock (_lock)
            {
                var d = _devs[n];
                if (d == null) return false;
                var previous = d.Last;
                d.Last = s;
                if (_session == null || _paused || !Used(d)) return false;
                if ((s.Buttons & Combo) == Combo)
                {
                    if (d.Slot >= 0) _session.SendGamepad(d.Slot, default);
                    ReleaseMouse(d);
                    ReleaseKeys();
                    d.StartDownMs = -1;
                    combo = true;
                }
                else
                {
                    toggle = StartHold(d, previous.Buttons, s.Buttons);
                    if (Active(s)) d.ActiveMs = Clock.Milliseconds;
                    if (_mouseMode) text = MouseButtons(d, s.Buttons);
                    else if (d.Slot >= 0 || (Active(s) && AssignSlot(n, d))) Send(n, d);
                    else if (!toggle) return false;
                }
            }
            if (combo) MenuCombo?.Invoke();
            if (toggle) MouseMode = !MouseMode;
            if (text) TextRequested?.Invoke();
            return !combo;
        }

        /// <summary>Start pressed alone and let go after MouseToggleHoldMs: the caller switches mouse mode.</summary>
        bool StartHold(Dev d, GamepadButtons before, GamepadButtons now)
        {
            if (!StartTogglesMouse) return false;
            bool was = (before & GamepadButtons.Start) != 0, isDown = (now & GamepadButtons.Start) != 0;
            if (isDown && !was) d.StartDownMs = (now & ~GamepadButtons.Start) == GamepadButtons.None ? Clock.Milliseconds : -1;
            else if (isDown && (now & ~GamepadButtons.Start) != GamepadButtons.None) d.StartDownMs = -1;   // a combination
            else if (!isDown && was)
            {
                bool held = d.StartDownMs >= 0 && Clock.Milliseconds - d.StartDownMs >= MouseToggleHoldMs;
                d.StartDownMs = -1;
                return held;
            }
            return false;
        }

        /// <summary>Button edges in mouse mode (under the lock). Returns true when Y asks for the text box.</summary>
        bool MouseButtons(Dev d, GamepadButtons now)
        {
            var pressed = now & ~d.MouseHeld;
            var released = d.MouseHeld & ~now;
            d.MouseHeld = now;
            var session = _session;
            void Button(GamepadButtons b, MouseButton m)
            {
                if ((pressed & b) != 0) session.SendMouseButton(m, true);
                if ((released & b) != 0) session.SendMouseButton(m, false);
            }
            void Key(GamepadButtons b, short vk)
            {
                if ((pressed & b) != 0) session.SendKeyboard(vk, true);
                if ((released & b) != 0) session.SendKeyboard(vk, false);
            }
            Button(GamepadButtons.A, MouseButton.Left);
            Button(GamepadButtons.B, MouseButton.Right);
            Button(GamepadButtons.X, MouseButton.Middle);
            Button(GamepadButtons.LeftBumper, MouseButton.X1);
            Button(GamepadButtons.RightBumper, MouseButton.X2);
            foreach (var dir in Dpad) if ((pressed & dir) != 0) ScrollFor(session, dir);
            Key(GamepadButtons.Back, 0x1B);
            return (pressed & GamepadButtons.Y) != 0;
        }

        static readonly GamepadButtons[] Dpad = { GamepadButtons.Up, GamepadButtons.Down, GamepadButtons.Left, GamepadButtons.Right };

        /// <summary>A D-pad press in mouse mode: one wheel notch, as in Moonlight (up/down, left/right).</summary>
        static void ScrollFor(StreamSession session, GamepadButtons dir)
        {
            if (dir == GamepadButtons.Up) session.SendScroll(ScrollNotch);
            else if (dir == GamepadButtons.Down) session.SendScroll(-ScrollNotch);
            else if (dir == GamepadButtons.Right) session.SendHScroll(ScrollNotch);
            else if (dir == GamepadButtons.Left) session.SendHScroll(-ScrollNotch);
        }

        /// <summary>Lets go of whatever a pad holds as mouse buttons or keys (under the lock).</summary>
        void ReleaseMouse(Dev d)
        {
            if (d.MouseHeld == GamepadButtons.None) return;
            if (_mouseMode && _session != null) MouseButtons(d, GamepadButtons.None);
            d.MouseHeld = GamepadButtons.None;
        }

        /// <summary>Every MouseTickMs in mouse mode: the stick pushed further moves the pointer, as long as it is pushed.</summary>
        void MouseTick()
        {
            try
            {
                lock (_lock)
                {
                    long now = Clock.Milliseconds;
                    double dt = Math.Min(50, now - _lastTickMs) / 1000.0;
                    _lastTickMs = now;
                    var session = _session;
                    if (!_mouseMode || session == null || _paused) return;
                    double vx = 0, vy = 0, sx = 0, sy = 0;
                    int scrollStick = ScrollStick;
                    foreach (var d in _devs)
                    {
                        if (!Used(d)) continue;
                        var st = d.Last;
                        // Either stick moves the pointer, the one pushed further, as in Moonlight; unless one of them
                        // scrolls (Artemis), and then the other one moves it.
                        bool left = scrollStick == 2 || (scrollStick == 0 &&
                                    Math.Abs((int)st.LeftStickX) + Math.Abs((int)st.LeftStickY) >=
                                    Math.Abs((int)st.RightStickX) + Math.Abs((int)st.RightStickY));
                        vx += Speed(left ? st.LeftStickX : st.RightStickX);
                        vy -= Speed(left ? st.LeftStickY : st.RightStickY);   // stick up is positive, screen y grows downwards
                        if (scrollStick != 0)
                        {
                            sx += ScrollSpeed(scrollStick == 1 ? st.LeftStickX : st.RightStickX);
                            sy += ScrollSpeed(scrollStick == 1 ? st.LeftStickY : st.RightStickY);   // up scrolls up
                        }
                    }
                    Scroll(session, sx, sy, now, dt);
                    double scale = Math.Max(1.0, session.Config.Height / 1080.0);
                    _accX += vx * scale * dt;
                    _accY += vy * scale * dt;
                    int mx = (int)_accX, my = (int)_accY;
                    if (mx != 0 || my != 0)
                    {
                        _accX -= mx; _accY -= my;
                        session.SendMouseMove((short)mx, (short)my);
                    }
                    if (vx == 0 && vy == 0) _accX = _accY = 0;
                }
            }
            catch (Exception e)
            {
                Log.Warn("gamepads: mouse: " + e.Message);
            }
        }

        /// <summary>
        /// The scrolling stick, as Artemis does it: the pointer's curve without its dead zone, in wheel units (120 a notch)
        /// per 50 ms; a full push is about 10 notches a second. Sent every 50 ms in high resolution.
        /// </summary>
        void Scroll(StreamSession session, double sx, double sy, long now, double dt)
        {
            if (sx == 0 && sy == 0) { _scrollX = _scrollY = 0; return; }
            _scrollX += sx * dt;
            _scrollY += sy * dt;
            if (now - _lastScrollMs < 50) return;
            _lastScrollMs = now;
            int x = (int)_scrollX, y = (int)_scrollY;
            _scrollX -= x;
            _scrollY -= y;
            if (y != 0) session.SendScroll((short)Math.Clamp(y, short.MinValue, short.MaxValue));
            if (x != 0) session.SendHScroll((short)Math.Clamp(x, short.MinValue, short.MaxValue));
        }

        static double ScrollSpeed(short v)
        {
            double perPeriod = Math.Pow(v / 32766.0 * EmulationMultiplier, 3);
            return Math.Abs(perPeriod) >= 1 ? perPeriod / EmulationPeriodS : 0;
        }

        /// <summary>Moonlight's emulation curve as a speed, in host pixels per second.</summary>
        static double Speed(short v)
        {
            double perPeriod = Math.Pow(v / 32766.0 * EmulationMultiplier, 3);
            double beyond = Math.Abs(perPeriod) - EmulationDeadzonePx;
            return beyond > 0 ? Math.Sign(perPeriod) * beyond / EmulationPeriodS : 0;
        }

        /// <summary>An arrow from the TV's pad keys (UI thread), while streaming.</summary>
        public void Key(GamepadButtons dir, bool down)
        {
            lock (_lock)
            {
                if (_session == null || _paused || AnyPhysical) return;
                if (_mouseMode)
                {
                    // Virtual pads have no D-pad of their own: the TV's arrows are it, and scroll in mouse mode (except
                    // those the TV makes from the stick, which is moving the pointer).
                    int n = LastActiveVirtual();
                    var s = n >= 0 ? _devs[n].Last : default;
                    if (down && (Math.Abs((int)s.LeftStickX) > StickArrow || Math.Abs((int)s.LeftStickY) > StickArrow)) { _keyIgnored |= dir; return; }
                    if (!down && (_keyIgnored & dir) != 0) { _keyIgnored &= ~dir; return; }
                    if (down) ScrollFor(_session, dir);
                    return;
                }
                if (down)
                {
                    int n = _keyTarget >= 0 ? _keyTarget : LastActiveVirtual();
                    if (n < 0) return;
                    var d = _devs[n];
                    var s = d.Last;
                    if (Math.Abs((int)s.LeftStickX) > StickArrow || Math.Abs((int)s.LeftStickY) > StickArrow)
                    {
                        _keyIgnored |= dir;   // the TV made this arrow from the stick
                        return;
                    }
                    _keyTarget = n;
                    _keyDpad |= dir;
                    if (d.Slot < 0 && !AssignSlot(n, d)) return;
                    d.ActiveMs = Clock.Milliseconds;
                    Send(n, d);
                }
                else
                {
                    if ((_keyIgnored & dir) != 0) { _keyIgnored &= ~dir; return; }
                    if ((_keyDpad & dir) == 0 || _keyTarget < 0) return;
                    _keyDpad &= ~dir;
                    int n = _keyTarget;
                    if (_keyDpad == GamepadButtons.None) _keyTarget = -1;
                    var d = _devs[n];
                    if (d != null && d.Slot >= 0) Send(n, d);
                }
            }
        }

        /// <summary>The pads and where they go; ui: in the interface language (the header, the stream menu), otherwise in English for the log.</summary>
        public string Describe(bool ui = false)
        {
            lock (_lock)
            {
                var sb = new StringBuilder();
                bool physical = AnyPhysical;
                for (int i = 0; i < _devs.Length; i++)
                {
                    var d = _devs[i];
                    if (d == null) continue;
                    if (sb.Length > 0) sb.Append(" · ");
                    sb.Append(d.Name).Append(d.Virtual ? " (" + (ui ? I18n.T("TV") : "TV") + ")" : "");
                    if (d.Virtual && physical) sb.Append(" ").Append(ui ? I18n.T("ignored") : "ignored");
                    else if (_mouseMode && _session != null) sb.Append(" → ").Append(ui ? I18n.T("mouse") : "mouse");
                    else if (d.Slot >= 0) sb.Append(" → P").Append(d.Slot + 1).Append(d.Info.Type == ControllerType.PlayStation ? " (PlayStation)" : "");
                }
                return sb.Length == 0 ? (ui ? I18n.T("no gamepads") : "no gamepads") : sb.ToString();
            }
        }

        static bool Active(GamepadState s) =>
            s.Buttons != GamepadButtons.None || s.LeftTrigger > TriggerDeadzone || s.RightTrigger > TriggerDeadzone ||
            Math.Abs((int)s.LeftStickX) > StickDeadzone || Math.Abs((int)s.LeftStickY) > StickDeadzone ||
            Math.Abs((int)s.RightStickX) > StickDeadzone || Math.Abs((int)s.RightStickY) > StickDeadzone;

        int LastActiveVirtual()
        {
            int best = -1;
            for (int i = 0; i < _devs.Length; i++)
            {
                var d = _devs[i];
                if (d == null || !d.Connected || !d.Virtual) continue;
                if (best < 0 || d.ActiveMs > _devs[best].ActiveMs) best = i;
            }
            return best;
        }

        bool AssignSlot(int n, Dev d)
        {
            int slot = Array.IndexOf(_slotUsed, false);
            if (slot < 0 || _session == null) return false;
            _slotUsed[slot] = true;
            d.Slot = slot;
            _session.GamepadArrived(slot, d.Info.Type, d.Info.Rumble);
            Log.Info($"gamepads: pad {n + 1} \"{d.Name}\" is controller {slot + 1} on the host ({d.Info.Type}{(d.Info.Rumble ? ", rumble" : "")})");
            return true;
        }

        void ReleaseSlot(Dev d)
        {
            if (d.Slot < 0) return;
            _session?.GamepadRemoved(d.Slot);
            _slotUsed[d.Slot] = false;
            d.Slot = -1;
        }

        void ReleaseKeys()
        {
            if (_keyTarget >= 0 && _keyDpad != GamepadButtons.None)
            {
                var d = _devs[_keyTarget];
                _keyDpad = GamepadButtons.None;
                if (d != null && d.Slot >= 0) _session?.SendGamepad(d.Slot, Out(d.Last));
            }
            _keyDpad = GamepadButtons.None;
            _keyIgnored = GamepadButtons.None;
            _keyTarget = -1;
        }

        void Send(int n, Dev d)
        {
            var s = d.Last;
            if (n == _keyTarget) s.Buttons |= _keyDpad;
            _session.SendGamepad(d.Slot, Out(s));
        }
    }
}
