using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using Moonlight.Core.Http;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk.Ui
{
    /// <summary>
    /// The PC's address as boxes, the port as one more, and a Connect button under them. Above, IPv4 / IPv6:
    /// - IPv4: four boxes, proposed 192.168.1.0. IPv6: eight groups of four hex digits, proposed with this TV's network
    ///   (its first four groups) or fe80:: when it has only link-local addresses. Both keep what was entered until the
    ///   app closes; the port (47989) is shared.
    /// - ◀▶ go from box to box, ▲ goes up to IPv4 / IPv6 (◀▶ or OK there change it), ▼ goes to the button.
    /// - OK on a box lets ▲▼ change it until OK or BACK: IPv4 boxes and the port +1/−1 (10 at a time once the key has
    ///   been held a while); an IPv6 group one digit at a time (0-f), ◀▶ moving from digit to digit.
    /// - The number keys type straight into the box (a USB keyboard's a-f too, in IPv6), and go on to the next box when
    ///   no other digit fits (the dot and the colon go on too); BackSpace takes off the last digit.
    /// </summary>
    sealed class AddressPicker : IMenuContent
    {
        const int Button = 100, ModeRow = 101;
        const int TopH = 56, ArrowH = 46, BoxTop = TopH + ArrowH, BoxH = 130;
        const int ButtonTop = BoxTop + BoxH + ArrowH + 40, ButtonW = 420, ButtonH = 88, ChipW = 150;
        static readonly Color EditFill = new Color(0.26f, 0.58f, 1f, 0.34f);
        static readonly Color Cursor = new Color(1f, 0.84f, 0.3f, 1f);
        static readonly Color LeadingZero = new Color(0.67f, 0.72f, 0.81f, 0.4f);

        /// <summary>Box sizes of each mode: width, gap with its separator, port gap and width, digit size.</summary>
        sealed class Shape
        {
            public int Boxes, BoxW, Sep, PortSep, PortW, Px, PortPx, Radix, Digits;
            public string SepText, PortSepText;
        }

        static readonly Shape V4 = new Shape
        {
            Boxes = 4, BoxW = 190, Sep = 46, PortSep = 70, PortW = 290, Px = 76, PortPx = 76, Radix = 10, Digits = 3,
            SepText = ".", PortSepText = ":",
        };

        // 8 × 150 + 7 × 26 + 56 + 230 = 1668 of the page's 1680.
        static readonly Shape V6 = new Shape
        {
            Boxes = 8, BoxW = 150, Sep = 26, PortSep = 56, PortW = 230, Px = 54, PortPx = 60, Radix = 16, Digits = 4,
            SepText = ":", PortSepText = "",
        };

        public View Root { get; }
        public int Height => ButtonTop + ButtonH + 20;
        /// <summary>OK on the button, with the address (without brackets) and port shown.</summary>
        public Action<string, int> Connect;
        /// <summary>After every change of box, mode or IPv4/IPv6, to refresh the key hints and the text.</summary>
        public Action Changed;

        public bool IPv6 { get; private set; }
        public bool Editing { get; private set; }
        public bool OnButton => _focus == Button;
        public bool OnMode => _focus == ModeRow;
        public bool OnPort => _focus == PortBox;
        public int PortNumber => _port;

        public string Address
        {
            get
            {
                if (!IPv6) return string.Join(".", _v4[0], _v4[1], _v4[2], _v4[3]);
                var bytes = new byte[16];
                for (int i = 0; i < 8; i++) { bytes[2 * i] = (byte)(_v6[i] >> 8); bytes[2 * i + 1] = (byte)_v6[i]; }
                return new IPAddress(bytes).ToString();   // compressed: fe80::1a2b
            }
        }

        readonly int[] _v4 = { 192, 168, 1, 0 };
        int[] _v6;
        int _port = 47989;

        Shape S => IPv6 ? V6 : V4;
        int PortBox => S.Boxes;

        readonly View _boxLayer;
        readonly List<View> _boxes = new List<View>();
        readonly List<TextLabel> _numbers = new List<TextLabel>();          // IPv4 boxes and the port
        readonly List<TextLabel[]> _digitLabels = new List<TextLabel[]>();  // IPv6 groups: four digits each
        readonly List<int> _x = new List<int>(), _w = new List<int>();
        readonly View _v4Chip, _v6Chip, _underline;
        readonly TextLabel _v4Text, _v6Text, _addressCaption, _portCaption, _up, _down, _buttonText;
        readonly View _button;
        int _focus, _lastBox = -1, _digits, _cursor;
        // A digit typed into a box just reached (or just changed with ▲▼) replaces its number; the next ones add to it.
        bool _fresh = true;
        int _lastDir, _streak;
        long _lastStep;

        public AddressPicker()
        {
            Root = new View { Size2D = new Size2D(Theme.ScreenW - 2 * Theme.Margin, Height) };

            _v4Chip = Kit.Box(0, 0, ChipW, TopH - 6, Theme.Card, (TopH - 6) / 2f);
            _v4Text = Kit.Label(0, 0, ChipW, TopH - 6, "IPv4", 28, Theme.Text, true, HorizontalAlignment.Center);
            _v4Chip.Add(_v4Text);
            _v6Chip = Kit.Box(ChipW + 16, 0, ChipW, TopH - 6, Theme.Card, (TopH - 6) / 2f);
            _v6Text = Kit.Label(0, 0, ChipW, TopH - 6, "IPv6", 28, Theme.Text, true, HorizontalAlignment.Center);
            _v6Chip.Add(_v6Text);
            Root.Add(_v4Chip);
            Root.Add(_v6Chip);
            _addressCaption = Kit.Label(2 * ChipW + 44, 0, 700, TopH - 6, "", 24, Theme.Dim);
            Root.Add(_addressCaption);
            _portCaption = Kit.Label(0, 0, 300, TopH - 6, "", 24, Theme.Dim);
            Root.Add(_portCaption);

            _boxLayer = new View { Size2D = new Size2D(Theme.ScreenW - 2 * Theme.Margin, BoxTop + BoxH + ArrowH) };
            Root.Add(_boxLayer);
            _up = Kit.Label(0, TopH, 100, ArrowH, "▲", 28, Theme.Accent, false, HorizontalAlignment.Center);
            _down = Kit.Label(0, BoxTop + BoxH, 100, ArrowH, "▼", 28, Theme.Accent, false, HorizontalAlignment.Center);
            _underline = Kit.Box(0, 0, 10, 5, Cursor, 2);
            Root.Add(_up);
            Root.Add(_down);

            _button = Kit.Box(0, ButtonTop, ButtonW, ButtonH, Theme.Card, 18);
            _button.Add(Kit.Icon("play", 30, (ButtonH - 40) / 2, 40, Theme.Text));
            _buttonText = Kit.Label(90, 0, ButtonW - 110, ButtonH, "", 32, Theme.Text, true);
            _button.Add(_buttonText);
            Root.Add(_button);

            BuildBoxes();
        }

        /// <summary>
        /// Called each time the screen opens: texts in the current language, the last box chosen. button: the button's
        /// text, Connect when not given.
        /// </summary>
        public void Start(string button = null)
        {
            _addressCaption.Text = T("IP address");
            _portCaption.Text = T("Port");
            _buttonText.Text = button ?? T("Connect");
            Editing = false;
            Go(_lastBox >= 0 && _lastBox <= PortBox ? _lastBox : DefaultBox);
            Redraw();
        }

        int DefaultBox => IPv6 ? 4 : 3;

        /// <summary>
        /// Puts a saved PC's address and port in the boxes, in its family (IPv4 or IPv6), to change them. An address that is
        /// not an IP address (a name) leaves the boxes as they were; the port is taken either way.
        /// </summary>
        public void Preset(string address, int port)
        {
            if (port > 0 && port <= 65535) _port = port;
            if (!IPAddress.TryParse(address, out var ip)) return;
            var bytes = ip.GetAddressBytes();
            bool v6 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            if (v6)
            {
                _v6 = new int[8];
                for (int i = 0; i < 8; i++) _v6[i] = bytes[2 * i] << 8 | bytes[2 * i + 1];
            }
            else for (int i = 0; i < 4; i++) _v4[i] = bytes[i];
            Editing = false;
            if (IPv6 != v6) { IPv6 = v6; BuildBoxes(); }
            _lastBox = DefaultBox;
        }

        public bool OnKey(string key, string text)
        {
            switch (key)
            {
                case "Left":
                    if (OnMode) SetMode(false);
                    else if (OnButton) { }
                    else if (Editing && IsGroup6(_focus) && _cursor > 0) _cursor--;
                    else if (_focus > 0) { bool keep = Editing; Go(_focus - 1); Editing = keep; _cursor = 3; }
                    break;
                case "Right":
                    if (OnMode) SetMode(true);
                    else if (OnButton) { }
                    else if (Editing && IsGroup6(_focus) && _cursor < 3) _cursor++;
                    else if (_focus < PortBox) { bool keep = Editing; Go(_focus + 1); Editing = keep; _cursor = 0; }
                    break;
                case "Up":
                    if (Editing) Step(1);
                    else if (OnButton) Go(_lastBox);
                    else if (!OnMode) { _lastBox = _focus; _focus = ModeRow; }
                    break;
                case "Down":
                    if (Editing) Step(-1);
                    else if (OnMode) Go(_lastBox);
                    else if (!OnButton) Go(Button);
                    break;
                case "Return":
                case "KP_Enter":
                case "Select":
                    if (OnButton) { Connect?.Invoke(Address, _port); return true; }
                    if (OnMode) { SetMode(!IPv6); break; }
                    Editing = !Editing;
                    _fresh = true;
                    _cursor = 0;
                    break;
                case "XF86Back":
                case "Escape":
                    if (!Editing) return false;   // the page goes back
                    Editing = false;
                    break;
                case "BackSpace":
                case "Delete":
                    if (_focus <= PortBox)
                    {
                        Set(_focus, Get(_focus) / Radix(_focus));
                        _digits = Math.Max(0, _digits - 1);
                        _fresh = false;
                    }
                    break;
                default:
                    if (string.IsNullOrEmpty(text) || text.Length != 1) return false;
                    char c = text[0];
                    int digit = HexValue(c);
                    if (digit >= 0 && digit < Radix(_focus)) Type(digit);
                    else if ((c == '.' || c == ':') && _focus < PortBox) { bool keep = Editing; Go(_focus + 1); Editing = keep; }
                    else return false;
                    break;
            }
            Redraw();
            return true;
        }

        static int HexValue(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

        bool IsGroup6(int box) => IPv6 && box >= 0 && box < 8;
        int Radix(int box) => box == PortBox ? 10 : S.Radix;
        int Max(int box) => box == PortBox ? 65535 : IPv6 ? 0xFFFF : 255;
        int MaxDigits(int box) => box == PortBox ? 5 : S.Digits;
        int Get(int box) => box == PortBox ? _port : IPv6 ? _v6[box] : _v4[box];

        void Set(int box, int value)
        {
            if (box == PortBox) _port = value;
            else if (IPv6) _v6[box] = value;
            else _v4[box] = value;
        }

        void SetMode(bool v6)
        {
            if (IPv6 == v6) return;
            IPv6 = v6;
            if (v6 && _v6 == null) _v6 = ProposeV6();
            Editing = false;
            _lastBox = DefaultBox;
            BuildBoxes();
        }

        /// <summary>This TV's IPv6 network with the PC's part (the last four groups) at zero, or fe80:: (link-local).</summary>
        static int[] ProposeV6()
        {
            var groups = new int[8];
            var prefix = LocalNetwork.Ipv6Prefix();
            if (prefix == null) groups[0] = 0xFE80;
            else for (int i = 0; i < 4; i++) groups[i] = prefix[2 * i] << 8 | prefix[2 * i + 1];
            return groups;
        }

        void Go(int box)
        {
            if (box >= Button)
            {
                if (_focus <= PortBox) _lastBox = _focus;
                box = Button;
            }
            Editing = false;
            _focus = box;
            _fresh = true;
            _digits = 0;
        }

        void Type(int digit)
        {
            if (_focus > PortBox) return;
            if (Editing && IsGroup6(_focus))
            {
                // Digit by digit: the digit under the cursor, then the next one (and the next group after the fourth).
                int shift = (3 - _cursor) * 4;
                _v6[_focus] = (_v6[_focus] & ~(0xF << shift)) | digit << shift;
                if (++_cursor > 3) { Go(_focus + 1); Editing = true; _cursor = 0; }
                return;
            }
            int radix = Radix(_focus), max = Max(_focus);
            if (!_fresh && Get(_focus) * radix + digit > max)
            {
                // It does not fit here: it starts the next box, as typing "192168" fills two.
                if (_focus == PortBox) return;
                bool keep = Editing;
                Go(_focus + 1);
                Editing = keep;
            }
            Set(_focus, _fresh ? digit : Get(_focus) * radix + digit);
            _digits = _fresh ? 1 : _digits + 1;
            _fresh = false;
            if (Get(_focus) * radix > max || _digits >= MaxDigits(_focus))
            {
                bool keep = Editing;
                Go(_focus + 1);
                Editing = keep && _focus <= PortBox;
            }
        }

        /// <summary>
        /// +1 or −1, wrapping round (255 + 1 = 0); a key held for a while (repeats under 250 ms apart) goes 10 at a time.
        /// An IPv6 group changes the digit under the cursor (f + 1 = 0).
        /// </summary>
        void Step(int dir)
        {
            if (IsGroup6(_focus))
            {
                int shift = (3 - _cursor) * 4;
                int d = ((_v6[_focus] >> shift) + dir) & 0xF;
                _v6[_focus] = (_v6[_focus] & ~(0xF << shift)) | d << shift;
                _fresh = true;
                return;
            }
            long now = Environment.TickCount64;
            _streak = dir == _lastDir && now - _lastStep < 250 ? _streak + 1 : 0;
            _lastDir = dir;
            _lastStep = now;
            int min = _focus == PortBox ? 1 : 0, max = Max(_focus);
            int v = Get(_focus) + dir * (_streak >= 10 ? 10 : 1);
            Set(_focus, v > max ? min : v < min ? max : v);
            _fresh = true;
        }

        /// <summary>The boxes of the current mode (IPv4 or IPv6), with their separators.</summary>
        void BuildBoxes()
        {
            if (_underline.GetParent() != null) _underline.Unparent();   // kept: only the boxes go
            foreach (var child in new List<View>(Children(_boxLayer))) { _boxLayer.Remove(child); child.Dispose(); }
            _boxes.Clear();
            _numbers.Clear();
            _digitLabels.Clear();
            _x.Clear();
            _w.Clear();
            var s = S;
            int x = 0;
            for (int i = 0; i <= s.Boxes; i++)
            {
                bool port = i == s.Boxes;
                if (i > 0)
                {
                    int sw = port ? s.PortSep : s.Sep;
                    string sep = port ? s.PortSepText : s.SepText;
                    if (sep.Length > 0) _boxLayer.Add(Kit.Label(x, BoxTop, sw, BoxH, sep, port ? s.PortPx : s.Px, Theme.Dim, true, HorizontalAlignment.Center));
                    x += sw;
                }
                int w = port ? s.PortW : s.BoxW;
                var box = Kit.Box(x, BoxTop, w, BoxH, Theme.Card, 18);
                if (IPv6 && !port)
                {
                    // Four labels, one per digit, so that the cursor can sit under one of them.
                    var digits = new TextLabel[4];
                    int dw = w / 4, left = (w - 4 * dw) / 2;
                    for (int d = 0; d < 4; d++)
                    {
                        digits[d] = Kit.Label(left + d * dw, 0, dw, BoxH, "0", s.Px, Theme.Text, true, HorizontalAlignment.Center);
                        digits[d].Ellipsis = false;
                        box.Add(digits[d]);
                    }
                    _digitLabels.Add(digits);
                    _numbers.Add(null);
                }
                else
                {
                    // Digits need a box at least 1.45 times as high as their size, or NUI draws only "…".
                    var number = Kit.Label(0, 0, w, BoxH, "", port ? s.PortPx : s.Px, Theme.Text, true, HorizontalAlignment.Center);
                    number.Ellipsis = false;
                    box.Add(number);
                    _numbers.Add(number);
                    _digitLabels.Add(null);
                }
                _boxLayer.Add(box);
                _boxes.Add(box);
                _x.Add(x);
                _w.Add(w);
                x += w;
            }
            _portCaption.Position2D = new Position2D(_x[s.Boxes] + 4, 0);
            _portCaption.Size2D = new Size2D(s.PortW, TopH - 6);
            _addressCaption.Size2D = new Size2D(_x[s.Boxes] - (2 * ChipW + 44) - 20, TopH - 6);
        }

        static IEnumerable<View> Children(View v)
        {
            for (uint i = 0; i < v.ChildCount; i++) yield return v.GetChildAt(i);
        }

        void Redraw()
        {
            var s = S;
            for (int i = 0; i <= s.Boxes; i++)
            {
                bool on = i == _focus;
                if (_numbers[i] != null) _numbers[i].Text = Get(i).ToString(CultureInfo.InvariantCulture);
                else
                {
                    // Leading zeros dimmed (fe80 : 0000 reads as fe80 : 0); the digit being changed in yellow.
                    int v = _v6[i];
                    bool significant = false;
                    for (int d = 0; d < 4; d++)
                    {
                        int nibble = (v >> ((3 - d) * 4)) & 0xF;
                        significant |= nibble != 0 || d == 3;
                        var label = _digitLabels[i][d];
                        label.Text = nibble.ToString("x", CultureInfo.InvariantCulture);
                        label.TextColor = on && Editing && d == _cursor ? Cursor : significant ? Theme.Text : LeadingZero;
                    }
                }
                _boxes[i].BackgroundColor = on && Editing ? EditFill : on ? Theme.CardFocus : Theme.Card;
                Kit.FocusRing(_boxes[i], on, 6f);
            }

            if (_underline.GetParent() != null) _underline.Unparent();
            if (Editing && _focus <= s.Boxes)
            {
                int x = _x[_focus], w = _w[_focus];
                if (IsGroup6(_focus))
                {
                    // Arrows and an underline on the digit being changed.
                    int dw = w / 4;
                    x += (w - 4 * dw) / 2 + _cursor * dw;
                    w = dw;
                    _underline.Position2D = new Position2D(_x[_focus] + (_w[_focus] - 4 * dw) / 2 + _cursor * dw + 6, BoxTop + BoxH - 22);
                    _underline.Size2D = new Size2D(dw - 12, 5);
                    _boxLayer.Add(_underline);
                }
                _up.Position2D = new Position2D(x, TopH);
                _down.Position2D = new Position2D(x, BoxTop + BoxH);
                _up.Size2D = _down.Size2D = new Size2D(w, ArrowH);
                _up.Show();
                _down.Show();
            }
            else { _up.Hide(); _down.Hide(); }

            _v4Chip.BackgroundColor = !IPv6 ? EditFill : Theme.Card;
            _v6Chip.BackgroundColor = IPv6 ? EditFill : Theme.Card;
            _v4Text.TextColor = !IPv6 ? Theme.Text : Theme.Dim;
            _v6Text.TextColor = IPv6 ? Theme.Text : Theme.Dim;
            Kit.FocusRing(_v4Chip, OnMode && !IPv6, 6f);
            Kit.FocusRing(_v6Chip, OnMode && IPv6, 6f);
            _button.BackgroundColor = OnButton ? Theme.CardFocus : Theme.Card;
            Kit.FocusRing(_button, OnButton, 6f);
            Changed?.Invoke();
        }
    }
}
