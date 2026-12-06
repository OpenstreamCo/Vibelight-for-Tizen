using System;
using System.Reflection;
using Moonlight.Core;
using Tizen.NUI;

namespace Moonlight.Tpk.Input
{
    /// <summary>
    /// Relative mouse for games, the native counterpart of a browser's Pointer Lock (what the web Moonlight clients for
    /// Tizen use): the pointer is held where it is and hidden, and the TV reports how far the mouse moved. The TV's
    /// compositor has the Wayland protocols for it (pointer constraints, relative pointer), and the NUI of Tizen 9 sets
    /// has it on Window: PointerConstraintsLock/Unlock, CursorVisibleSet and the MouseRelativeEvent. The API 8 reference
    /// this app builds against lacks them, so they are found by reflection; on a TV without them the mouse keeps
    /// sending absolute positions.
    /// </summary>
    sealed class PointerLock
    {
        readonly Window _window;
        readonly MethodInfo _lock, _unlock, _cursorVisible;
        readonly EventInfo _relative, _constraints;
        PropertyInfo _argsRelative, _unaccelerated, _diff, _argsConstraints, _locked;
        bool _subscribed;
        double _remX, _remY;
        long _lastTryMs;
        int _relativeEvents, _ignoredPositions;

        /// <summary>The TV's NUI has pointer lock and relative motion.</summary>
        public bool Supported { get; }

        /// <summary>Asked for: the pointer is to be held (the compositor may only lock once the pointer is on the window).</summary>
        public bool Wanted { get; private set; }

        /// <summary>The compositor holds the pointer: positions mean nothing, movement comes from <see cref="Moved"/>.</summary>
        public bool Held { get; private set; }

        /// <summary>Mouse movement in pixels while held (UI thread), unaccelerated where the TV says it.</summary>
        public event Action<short, short> Moved;

        public PointerLock(Window window)
        {
            _window = window;
            var t = typeof(Window);
            _lock = t.GetMethod("PointerConstraintsLock", Type.EmptyTypes);
            _unlock = t.GetMethod("PointerConstraintsUnlock", Type.EmptyTypes);
            _cursorVisible = t.GetMethod("CursorVisibleSet", new[] { typeof(bool) });
            _relative = t.GetEvent("MouseRelativeEvent");
            _constraints = t.GetEvent("PointerConstraintsEvent");
            Supported = _lock != null && _unlock != null && _relative != null;
            Log.Info(Supported ? "mouse: the TV can hold the pointer (relative movement for games)"
                               : "mouse: the TV cannot hold the pointer; the mouse sends absolute positions");
        }

        /// <summary>Holds or frees the pointer.</summary>
        public void Set(bool on)
        {
            if (!Supported || on == Wanted) return;
            Wanted = on;
            try
            {
                if (on)
                {
                    Subscribe();
                    _remX = _remY = 0;
                    _relativeEvents = _ignoredPositions = 0;
                    TryLock("held");
                }
                else
                {
                    if (Held || _lastTryMs != 0) _unlock.Invoke(_window, null);
                    _cursorVisible?.Invoke(_window, new object[] { true });
                    Log.Info($"mouse: pointer free ({_relativeEvents} movements, {_ignoredPositions} positions ignored while held)");
                    Held = false;
                    _lastTryMs = 0;
                }
            }
            catch (Exception e)
            {
                Log.Warn("mouse: pointer lock: " + (e.InnerException ?? e).Message);
                Held = false;
            }
        }

        /// <summary>
        /// An absolute pointer event arrived (UI thread). Returns true when it is to be ignored because the pointer is
        /// held. When the lock was asked for but not granted (no mouse yet, or the pointer was elsewhere), it is asked
        /// for again, at most twice a second.
        /// </summary>
        public bool OnPosition()
        {
            if (!Wanted) return false;
            if (Held) { _ignoredPositions++; return true; }
            if (Clock.Milliseconds - _lastTryMs >= 500) TryLock("held after the mouse arrived");
            return Held;
        }

        void TryLock(string what)
        {
            _lastTryMs = Clock.Milliseconds;
            bool ok = (bool)_lock.Invoke(_window, null);
            if (ok)
            {
                _cursorVisible?.Invoke(_window, new object[] { false });
                if (!Held) Log.Info("mouse: pointer " + what);
                Held = true;
            }
            else if (what == "held") Log.Info("mouse: the TV did not hold the pointer yet (no mouse on the window); asking again when it moves");
        }

        void Subscribe()
        {
            if (_subscribed) return;
            _subscribed = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            // A handler taking (object, EventArgs) binds to EventHandler<MouseRelativeEventArgs> (contravariance).
            var onRelative = typeof(PointerLock).GetMethod(nameof(OnRelative), flags);
            _relative.AddEventHandler(_window, Delegate.CreateDelegate(_relative.EventHandlerType, this, onRelative));
            if (_constraints != null)
            {
                var onConstraints = typeof(PointerLock).GetMethod(nameof(OnConstraints), flags);
                _constraints.AddEventHandler(_window, Delegate.CreateDelegate(_constraints.EventHandlerType, this, onConstraints));
            }
        }

        void OnRelative(object sender, EventArgs e)
        {
            try
            {
                if (!Wanted) return;
                _argsRelative ??= e.GetType().GetProperty("MouseRelative");
                object relative = _argsRelative?.GetValue(e);
                if (relative == null) return;
                if (_diff == null)
                {
                    var t = relative.GetType();
                    _unaccelerated = t.GetProperty("UnaccelatedPosition");   // sic, NUI's spelling
                    _diff = t.GetProperty("DiffPosition");
                }
                float dx = 0, dy = 0;
                // Unaccelerated, as Moonlight's relative mode sends: the PC applies its own pointer speed.
#pragma warning disable CS0618   // the API 8 reference marks X/Y obsolete for their setters; the getters stay
                using (var raw = _unaccelerated?.GetValue(relative) as Vector2)
                    if (raw != null) { dx = raw.X; dy = raw.Y; }
                if (dx == 0 && dy == 0)
                    using (var diff = _diff?.GetValue(relative) as Vector2)
                        if (diff != null) { dx = diff.X; dy = diff.Y; }
#pragma warning restore CS0618
                if (dx == 0 && dy == 0) return;
                if (!Held)
                {
                    Held = true;   // movement only comes while the compositor holds the pointer
                    Log.Info("mouse: pointer held (relative movement arriving)");
                }
                _relativeEvents++;
                _remX += dx;
                _remY += dy;
                int x = (int)Math.Truncate(_remX), y = (int)Math.Truncate(_remY);
                if (x == 0 && y == 0) return;
                _remX -= x;
                _remY -= y;
                Moved?.Invoke((short)Math.Clamp(x, short.MinValue, short.MaxValue), (short)Math.Clamp(y, short.MinValue, short.MaxValue));
            }
            catch (Exception ex)
            {
                Log.Warn("mouse: relative movement: " + ex.Message);
            }
        }

        void OnConstraints(object sender, EventArgs e)
        {
            try
            {
                _argsConstraints ??= e.GetType().GetProperty("PointerConstraints");
                object c = _argsConstraints?.GetValue(e);
                if (c == null) return;
                _locked ??= c.GetType().GetProperty("Locked");
                bool locked = _locked != null && (bool)_locked.GetValue(c);
                Log.Info("mouse: the TV says the pointer is " + (locked ? "held" : "free"));
                if (Wanted) Held = locked;
            }
            catch (Exception ex)
            {
                Log.Warn("mouse: pointer constraints: " + ex.Message);
            }
        }
    }
}
