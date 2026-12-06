using System;
using System.Globalization;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk.Ui
{
    /// <summary>
    /// The PC's IPv4 address as four boxes, the port as a fifth, and a Connect button under them. It proposes
    /// 192.168.1.0:47989 and keeps what was entered until the app closes.
    /// - ◀▶ go from box to box, ▼ goes to the button and ▲ comes back.
    /// - OK on a box lets ▲▼ change its number (+1/−1, 10 at a time once the key has been held a while) until OK or
    ///   BACK; ◀▶ then keep changing numbers in the next box.
    /// - The number keys type straight into the box, and go on to the next one when no other digit fits (a USB
    ///   keyboard's dot and colon go on too); BackSpace takes off the last digit.
    /// </summary>
    sealed class AddressPicker : IMenuContent
    {
        const int Port = 4, Button = 5;
        const int BoxW = 190, PortW = 290, BoxH = 130, Sep = 46, PortSep = 70, CaptionH = 44, ArrowH = 46;
        const int BoxTop = CaptionH + ArrowH, ButtonTop = BoxTop + BoxH + ArrowH + 40, ButtonW = 420, ButtonH = 88;
        static readonly Color EditFill = new Color(0.26f, 0.58f, 1f, 0.34f);

        public View Root { get; }
        public int Height => ButtonTop + ButtonH + 20;
        /// <summary>OK on the button, with the address and port shown.</summary>
        public Action<string, int> Connect;
        /// <summary>After every change of box or mode, to refresh the key hints.</summary>
        public Action Changed;

        public bool Editing { get; private set; }
        public bool OnButton => _focus == Button;
        public string Address => string.Join(".", _values[0], _values[1], _values[2], _values[3]);
        public int PortNumber => _values[Port];

        readonly int[] _values = { 192, 168, 1, 0, 47989 };
        readonly int[] _x = new int[5], _w = new int[5];
        readonly View[] _boxes = new View[5];
        readonly TextLabel[] _numbers = new TextLabel[5];
        readonly TextLabel _addressCaption, _portCaption, _up, _down, _buttonText;
        readonly View _button;
        int _focus, _lastBox, _digits;
        // A digit typed into a box just reached (or just changed with ▲▼) replaces its number; the next ones add to it.
        bool _fresh = true;
        int _lastDir, _streak;
        long _lastStep;

        public AddressPicker()
        {
            Root = new View { Size2D = new Size2D(Theme.ScreenW - 2 * Theme.Margin, Height) };
            int x = 0;
            for (int i = 0; i <= Port; i++)
            {
                if (i > 0)
                {
                    int sw = i == Port ? PortSep : Sep;
                    Root.Add(Kit.Label(x, BoxTop, sw, BoxH, i == Port ? ":" : ".", 76, Theme.Dim, true, HorizontalAlignment.Center));
                    x += sw;
                }
                int w = i == Port ? PortW : BoxW;
                var box = Kit.Box(x, BoxTop, w, BoxH, Theme.Card, 18);
                // 76 px digits need a box at least 1.45 times as high, or NUI draws only "…".
                var number = Kit.Label(0, 0, w, BoxH, "", 76, Theme.Text, true, HorizontalAlignment.Center);
                number.Ellipsis = false;
                box.Add(number);
                Root.Add(box);
                _boxes[i] = box;
                _numbers[i] = number;
                _x[i] = x;
                _w[i] = w;
                x += w;
            }
            _addressCaption = Kit.Label(4, 0, _x[3] + BoxW, CaptionH, "", 24, Theme.Dim);
            _portCaption = Kit.Label(_x[Port] + 4, 0, PortW, CaptionH, "", 24, Theme.Dim);
            _up = Kit.Label(0, CaptionH, BoxW, ArrowH, "▲", 28, Theme.Accent, false, HorizontalAlignment.Center);
            _down = Kit.Label(0, BoxTop + BoxH, BoxW, ArrowH, "▼", 28, Theme.Accent, false, HorizontalAlignment.Center);
            Root.Add(_addressCaption);
            Root.Add(_portCaption);
            Root.Add(_up);
            Root.Add(_down);

            _button = Kit.Box(0, ButtonTop, ButtonW, ButtonH, Theme.Card, 18);
            _button.Add(Kit.Icon("play", 30, (ButtonH - 40) / 2, 40, Theme.Text));
            _buttonText = Kit.Label(90, 0, ButtonW - 110, ButtonH, "", 32, Theme.Text, true);
            _button.Add(_buttonText);
            Root.Add(_button);
        }

        /// <summary>Called each time the screen opens: texts in the current language, the last box chosen.</summary>
        public void Start()
        {
            _addressCaption.Text = T("IP address");
            _portCaption.Text = T("Port");
            _buttonText.Text = T("Connect");
            Editing = false;
            Go(3);
            Redraw();
        }

        public bool OnKey(string key, string text)
        {
            switch (key)
            {
                case "Left":
                    if (_focus > 0 && _focus <= Port) Go(_focus - 1);
                    break;
                case "Right":
                    if (_focus < Port) Go(_focus + 1);
                    break;
                case "Up":
                    if (Editing) Step(1);
                    else if (OnButton) Go(_lastBox);
                    break;
                case "Down":
                    if (Editing) Step(-1);
                    else if (!OnButton) { _lastBox = _focus; Go(Button); }
                    break;
                case "Return":
                case "KP_Enter":
                case "Select":
                    if (OnButton) { Connect?.Invoke(Address, PortNumber); return true; }
                    Editing = !Editing;
                    _fresh = true;
                    break;
                case "XF86Back":
                case "Escape":
                    if (!Editing) return false;   // the page goes back
                    Editing = false;
                    break;
                case "BackSpace":
                case "Delete":
                    if (!OnButton)
                    {
                        _values[_focus] /= 10;
                        _digits = Math.Max(0, _digits - 1);
                        _fresh = false;
                    }
                    break;
                default:
                    if (string.IsNullOrEmpty(text) || text.Length != 1) return false;
                    char c = text[0];
                    if (c >= '0' && c <= '9') Type(c - '0');
                    else if ((c == '.' || c == ':') && !OnButton) Go(_focus + 1);
                    else return false;
                    break;
            }
            Redraw();
            return true;
        }

        static int Max(int box) => box == Port ? 65535 : 255;

        void Go(int box)
        {
            if (box >= Button)
            {
                if (_focus < Button) _lastBox = _focus;
                box = Button;
                Editing = false;
            }
            _focus = box;
            _fresh = true;
            _digits = 0;
        }

        void Type(int digit)
        {
            if (OnButton) return;
            int max = Max(_focus);
            if (!_fresh && _values[_focus] * 10 + digit > max)
            {
                // It does not fit here: it starts the next box, as typing "192168" fills two.
                if (_focus == Port) return;
                Go(_focus + 1);
            }
            _values[_focus] = _fresh ? digit : _values[_focus] * 10 + digit;
            _digits = _fresh ? 1 : _digits + 1;
            _fresh = false;
            if (_values[_focus] * 10 > max || _digits >= (_focus == Port ? 5 : 3)) Go(_focus + 1);
        }

        /// <summary>+1 or −1, wrapping round (255 + 1 = 0); a key held for a while (repeats under 250 ms apart) goes 10 at a time.</summary>
        void Step(int dir)
        {
            long now = Environment.TickCount64;
            _streak = dir == _lastDir && now - _lastStep < 250 ? _streak + 1 : 0;
            _lastDir = dir;
            _lastStep = now;
            int min = _focus == Port ? 1 : 0, max = Max(_focus);
            int v = _values[_focus] + dir * (_streak >= 10 ? 10 : 1);
            _values[_focus] = v > max ? min : v < min ? max : v;
            _fresh = true;
        }

        void Redraw()
        {
            for (int i = 0; i <= Port; i++)
            {
                bool on = i == _focus;
                _numbers[i].Text = _values[i].ToString(CultureInfo.InvariantCulture);
                _boxes[i].BackgroundColor = on && Editing ? EditFill : on ? Theme.CardFocus : Theme.Card;
                Kit.FocusRing(_boxes[i], on, 6f);
            }
            if (Editing)
            {
                _up.Position2D = new Position2D(_x[_focus], CaptionH);
                _down.Position2D = new Position2D(_x[_focus], BoxTop + BoxH);
                _up.Size2D = _down.Size2D = new Size2D(_w[_focus], ArrowH);
                _up.Show();
                _down.Show();
            }
            else { _up.Hide(); _down.Hide(); }
            _button.BackgroundColor = OnButton ? Theme.CardFocus : Theme.Card;
            Kit.FocusRing(_button, OnButton, 6f);
            Changed?.Invoke();
        }
    }
}
