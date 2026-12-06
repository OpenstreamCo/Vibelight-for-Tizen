using System;
using Moonlight.Core;
using Moonlight.Core.Input;
using Moonlight.Tpk.Input;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using CoreMouseButton = Moonlight.Core.Input.MouseButton;
using NuiMouseButton = Tizen.NUI.MouseButton;

using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk
{
    partial class App
    {
        int _padMask;
        readonly GamepadState[] _padNav = new GamepadState[16];
        volatile bool _gamepadKeysSeen;
        readonly System.Collections.Generic.HashSet<string> _unmappedKeys = new System.Collections.Generic.HashSet<string>();

        bool GridScreen => _screen == "hosts" || _screen == "apps";

        /// <summary>A navigation key for the screen in front: the card grid or the list page.</summary>
        void NavKey(string name, string text = null)
        {
            if (GridScreen) _grid.OnKey(name);
            else _menu.OnKey(name, text);
        }

        void OnKey(object sender, Window.KeyEventArgs e)
        {
            var key = e.Key;
            bool down = key.State == Tizen.NUI.Key.StateType.Down;
            string name = key.KeyPressedName;
            if (_screen == "text")
            {
                // The text box has the keys it wants; what reaches the window closes it.
                if (down && (name == "XF86Back" || name == "Escape")) CloseTextEntry();
                return;
            }
            if (_screen == "input")
            {
                if (down || key.State == Tizen.NUI.Key.StateType.Up)
                    InputEvent($"key {(down ? "down" : "up")} \"{name}\" code {key.KeyCode} text \"{key.KeyString}\" class {key.DeviceClass}/{key.DeviceSubClass} device \"{key.DeviceName}\"");
                if (down && (name == "XF86Back" || name == "Escape")) _menu.OnKey("XF86Back", null);
                return;
            }
            if (_streaming && !_streamMenuOpen)
            {
                // The TV's gamepad-service also turns pads into key events for its own menus. Their buttons reach us
                // from evdev; PadRouter decides whether an arrow is the D-pad of a virtual pad (which has none) or comes
                // from the stick or a pad read directly. The rest is dropped (B would open the stream menu, A press Enter).
                if (FromGamepad(key))
                {
                    var dir = name == "Up" ? GamepadButtons.Up : name == "Down" ? GamepadButtons.Down :
                              name == "Left" ? GamepadButtons.Left : name == "Right" ? GamepadButtons.Right : GamepadButtons.None;
                    if (dir != GamepadButtons.None && (down || key.State == Tizen.NUI.Key.StateType.Up)) _router.Key(dir, down);
                    return;
                }
                if (name == "XF86Back")
                {
                    if (down) ShowStreamMenu();
                    return;
                }
                short vk = KeyMap.VirtualKey(name);
                if (vk == 0)
                {
                    // Volume and mute are the TV's own (it handles them before us); others are logged once.
                    if (down && !name.StartsWith("XF86Audio") && _unmappedKeys.Add(name)) Log.Info($"input: no key code for \"{name}\" ({key.KeyCode})");
                    return;
                }
                var mod = KeyMap.ModifierOf(vk);
                if (down) _modifiers |= mod; else _modifiers &= ~mod;
                if (Shortcut(vk, down)) return;
                _session?.SendKeyboard(vk, down, _modifiers);
                return;
            }
            if (down) { FromGamepad(key); NavKey(name, key.KeyString); }
        }

        /// <summary>
        /// Moonlight's keyboard shortcuts (moonlight-qt; the web clients for Tizen have the first two), with Ctrl+Alt+Shift
        /// held: Q ends the stream, S shows or hides the statistics, Z lets go of the mouse or holds it again, M switches
        /// the mouse between games and desktop. The letter does not reach the PC, its release neither.
        /// </summary>
        bool Shortcut(short vk, bool down)
        {
            if (!down) return _shortcutKeys.Remove(vk);
            const KeyModifiers all = KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Shift;
            if ((_modifiers & all) != all || (vk != 0x51 && vk != 0x53 && vk != 0x5A && vk != 0x4D)) return false;
            _shortcutKeys.Add(vk);
            Log.Info("input: shortcut Ctrl+Alt+Shift+" + (char)vk);
            switch (vk)
            {
                case 0x51:   // Q
                    Disconnect();
                    break;
                case 0x53:   // S
                    _settings.ShowStats = !_settings.ShowStats;
                    _settings.Save();
                    if (_settings.ShowStats) _statsBox.Show(); else _statsBox.Hide();
                    break;
                case 0x5A:   // Z
                    _pointerFreed = !_pointerFreed;
                    UpdateCapture();
                    if (_settings.MouseRelative) _toast.Show(_pointerFreed ? T("Mouse let go (Ctrl+Alt+Shift+Z holds it again)") : T("Mouse held"));
                    break;
                case 0x4D:   // M
                    SetMouseRelative(!_settings.MouseRelative);
                    break;
            }
            return true;
        }

        void OnWheel(object sender, Window.WheelEventArgs e)
        {
            if (!_streaming || _streamMenuOpen) return;
            // Direction 1 is a horizontal wheel (or a tilted one), which Sunshine takes as its own packet.
            // "Reverse the mouse wheel" (moonlight-qt's reverse scroll direction) turns both the other way.
            int sign = _settings.ReverseScroll ? -1 : 1;
            if (e.Wheel.Direction == 1) _session?.SendHScroll((short)(sign * e.Wheel.Z * 120));
            else _session?.SendScroll((short)(-sign * e.Wheel.Z * 120));
        }

        bool OnTouch(object sender, View.TouchEventArgs e)
        {
            var session = _session;
            if (!_streaming || session == null) return false;
            var t = e.Touch;
            // While the pointer is held its position stays put: only the buttons count, movement comes from PointerLock.
            if (!_pointer.OnPosition()) SendPointer(t.GetScreenPosition(0));
            var state = t.GetState(0);
            if (state == PointStateType.Down || state == PointStateType.Up)
            {
                var b = t.GetMouseButton(0);
                var button = b == NuiMouseButton.Secondary ? CoreMouseButton.Right : b == NuiMouseButton.Tertiary ? CoreMouseButton.Middle : CoreMouseButton.Left;
                if (_settings.SwapMouseButtons && button != CoreMouseButton.Middle)
                    button = button == CoreMouseButton.Left ? CoreMouseButton.Right : CoreMouseButton.Left;
                session.SendMouseButton(button, state == PointStateType.Down);
            }
            return true;
        }

        bool OnHover(object sender, View.HoverEventArgs e)
        {
            if (_streaming && !_pointer.OnPosition()) SendPointer(e.Hover.GetScreenPosition(0));
            return true;
        }

        void SendPointer(Vector2 p)
        {
#pragma warning disable CS0618
            var size = Window.Instance.WindowSize;
            _session?.SendMousePosition((short)p.X, (short)p.Y, (short)size.Width, (short)size.Height);
#pragma warning restore CS0618
        }

        void PadConnected(int n, string name)
        {
            _padMask |= 1 << n;
            InputEvent($"gamepad {n + 1} connected: {name}{(_pads.IsVirtual(n) ? " (TV mirror)" : "")}");
            if (!_pads.IsVirtual(n)) _toast.Show(T("Gamepad connected: {0}", name));
            UpdateHeader();
        }

        void PadDisconnected(int n)
        {
            _padMask &= ~(1 << n);
            InputEvent($"gamepad {n + 1} disconnected");
            UpdateHeader();
        }

        bool FromGamepad(Tizen.NUI.Key key)
        {
            bool pad = key.DeviceClass == DeviceClassType.Gamepad ||
                       (key.DeviceName ?? "").IndexOf("gamepad", StringComparison.OrdinalIgnoreCase) >= 0;
            if (pad && !_gamepadKeysSeen)
            {
                _gamepadKeysSeen = true;
                Log.Info($"input: the TV sends key events for gamepads (device \"{key.DeviceName}\", class {key.DeviceClass})");
            }
            return pad;
        }

        /// <summary>On the gamepad thread: to the host while streaming (PadRouter), otherwise to the menus.</summary>
        void OnPadState(int n, GamepadState s)
        {
            if (_router.State(n, s)) return;
            if (_streaming && !_streamMenuOpen) return;
            if (_router.IsUsed(n) || _screen == "input") Post(() => PadNavigate(n, s));
        }

        /// <summary>The gamepad drives the menus: D-pad or left stick, A = OK, B = BACK.</summary>
        void PadNavigate(int n, GamepadState s)
        {
            var old = _padNav[n];
            _padNav[n] = s;
            GamepadButtons Dirs(GamepadState g)
            {
                var b = g.Buttons;
                if (g.LeftStickY > 20000) b |= GamepadButtons.Up;
                if (g.LeftStickY < -20000) b |= GamepadButtons.Down;
                if (g.LeftStickX < -20000) b |= GamepadButtons.Left;
                if (g.LeftStickX > 20000) b |= GamepadButtons.Right;
                return b;
            }
            var pressed = Dirs(s) & ~Dirs(old);
            if (pressed == GamepadButtons.None) return;
            if (_screen == "input") InputEvent($"gamepad {n + 1}: {s.Buttons} LS {s.LeftStickX},{s.LeftStickY} RS {s.RightStickX},{s.RightStickY} LT {s.LeftTrigger} RT {s.RightTrigger}");
            if (_screen == "input" && (pressed & GamepadButtons.B) == 0) return;
            // When the TV already turns the pad into key events, those drive the menus; acting here too would double them.
            if (_gamepadKeysSeen) return;
            if ((pressed & GamepadButtons.Up) != 0) NavKey("Up");
            if ((pressed & GamepadButtons.Down) != 0) NavKey("Down");
            if ((pressed & GamepadButtons.Left) != 0) NavKey("Left");
            if ((pressed & GamepadButtons.Right) != 0) NavKey("Right");
            if ((pressed & GamepadButtons.A) != 0) NavKey("Return");
            if ((pressed & GamepadButtons.B) != 0) NavKey("XF86Back");
        }
    }
}
