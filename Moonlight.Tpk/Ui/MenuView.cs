using System;
using System.Collections.Generic;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Moonlight.Tpk.Ui
{
    sealed class MenuItem
    {
        public string Label;
        /// <summary>Shown on the right; read again on every redraw.</summary>
        public Func<string> Value;
        public Action Activate;
        /// <summary>Left (-1) and right (+1) on the item, e.g. to change a setting.</summary>
        public Action<int> Change;
        /// <summary>Explanation shown in the side panel while the item is selected.</summary>
        public string Help;
        /// <summary>A section title: drawn, never selected.</summary>
        public bool Header;
        public string Icon;
        public bool Disabled;

        public MenuItem(string label, Action activate = null) { Label = label; Activate = activate; }
        public static MenuItem Section(string title) => new MenuItem(title) { Header = true };
    }

    /// <summary>A view of its own on a list page, under the text (the address boxes of "Add a PC").</summary>
    interface IMenuContent
    {
        View Root { get; }
        int Height { get; }
        /// <summary>Gets the keys before the page; returns true when it used the key (BACK it leaves goes back).</summary>
        bool OnKey(string key, string text);
    }

    /// <summary>
    /// A list page driven by the remote: an icon and title, a block of text (or a big "hero" text such as a PIN), rows
    /// that can be opened or changed with ◀▶, section headers, and a help panel for the selected row. Side mode draws
    /// the same as a panel on the right over the video (the stream menu). One instance serves every list screen.
    /// </summary>
    sealed class MenuView
    {
        const int RowHeight = 72, RowGap = 10, HeaderHeight = 58;

        public View Root { get; }
        readonly View _panel;
        readonly ImageView _icon;
        readonly TextLabel _title, _info, _hero, _help, _helpTitle, _more;
        readonly View _helpBox;
        readonly List<Row> _rows = new List<Row>();
        List<MenuItem> _items = new List<MenuItem>();
        IMenuContent _content;
        int _selected, _first, _listTop, _listLeft, _listWidth, _listBottom;
        bool _side;
        public Action Back;
        /// <summary>Called after every redraw, e.g. to refresh hints.</summary>
        public Action Changed;

        sealed class Row
        {
            public View View;
            public TextLabel Label, Value, Arrows;
            public ImageView Icon;
        }

        public MenuView()
        {
            Root = new View { Position2D = new Position2D(0, 0), Size2D = new Size2D(Theme.ScreenW, Theme.ScreenH) };
            _panel = Kit.Box(0, 0, Theme.ScreenW, Theme.ScreenH, Color.Transparent);
            Root.Add(_panel);
            _icon = new ImageView { Size2D = new Size2D(64, 64) };
            _title = Kit.Label("", 50, Theme.Text, true);
            _info = Kit.Label("", 28, Theme.Dim, multiLine: true);
            _info.VerticalAlignment = VerticalAlignment.Top;
            // A 150 px line needs about 1.45 times its size in height: in a shorter box NUI shows only "…" (the PIN
            // came out as three dots). No ellipsis either way: a PIN cut short is worse than one that overflows.
            _hero = Kit.Label("", 150, Theme.Text, true, HorizontalAlignment.Center);
            _hero.Ellipsis = false;
            _helpBox = Kit.Box(0, 0, 10, 10, new Color(1f, 1f, 1f, 0.05f), 20);
            _helpTitle = Kit.Label("", 30, Theme.Text, true);
            _help = Kit.Label("", 26, Theme.Dim, multiLine: true);
            _help.VerticalAlignment = VerticalAlignment.Top;
            _more = Kit.Label("", 20, Theme.Faint, false, HorizontalAlignment.Center);
            _panel.Add(_icon);
            _panel.Add(_title);
            _panel.Add(_info);
            _panel.Add(_hero);
            _panel.Add(_helpBox);
            _helpBox.Add(_helpTitle);
            _helpBox.Add(_help);
            _panel.Add(_more);
        }

        public int Selected => _selected;
        public MenuItem Current => _selected >= 0 && _selected < _items.Count ? _items[_selected] : null;

        /// <summary>
        /// Replaces the page. infoLines: room for the text block above the list. side: a panel on the right. content: a
        /// view of its own under the text, which gets the keys first.
        /// </summary>
        public void Show(string title, string info, List<MenuItem> items, Action back, int selected = 0, int infoLines = 3,
                         string icon = null, string hero = null, bool side = false, IMenuContent content = null)
        {
            _side = side;
            _items = items ?? new List<MenuItem>();
            Back = back;
            bool help = !side && _items.Exists(i => i.Help != null);

            int left = side ? 1300 : Theme.Margin, width = side ? 560 : Theme.ScreenW - 2 * Theme.Margin;
            _panel.BackgroundColor = side ? Theme.Panel : Color.Transparent;
            _panel.Position2D = new Position2D(side ? 1260 : 0, 0);
            _panel.Size2D = new Size2D(side ? 660 : Theme.ScreenW, Theme.ScreenH);
            left -= side ? 1260 : 0;

            int y = side ? 60 : 64;
            if (icon != null)
            {
                _icon.ResourceUrl = Theme.Icon(icon);
                _icon.Position2D = new Position2D(left, y + 4);
                _icon.Show();
            }
            else _icon.Hide();
            int titleLeft = icon != null ? left + 88 : left;
            _title.Position2D = new Position2D(titleLeft, y);
            _title.Size2D = new Size2D(width - (titleLeft - left), 72);
            _title.PixelSize = side ? 40 : 50;
            _title.Text = title ?? "";
            y += side ? 90 : 100;

            int infoHeight = string.IsNullOrEmpty(info) ? 0 : infoLines * (side ? 34 : 38);
            _info.Position2D = new Position2D(left, y);
            _info.Size2D = new Size2D(help ? 1060 : width, Math.Max(1, infoHeight));
            _info.PixelSize = side ? 24 : 28;
            _info.Text = info ?? "";
            y += infoHeight + (infoHeight > 0 ? 20 : 0);

            if (hero != null)
            {
                _hero.Text = hero;
                _hero.Position2D = new Position2D(left, y);
                _hero.Size2D = new Size2D(help ? 1060 : width, 240);
                _hero.Show();
                y += 250;
            }
            else _hero.Hide();

            // The page only lends it a place: the same view comes back the next time its screen opens.
            if (_content != null) _panel.Remove(_content.Root);
            _content = content;
            if (content != null)
            {
                content.Root.Position2D = new Position2D(left, y);
                _panel.Add(content.Root);
                y += content.Height;
            }

            _listTop = y;
            _listLeft = left;
            _listWidth = help ? 1060 : width;
            _listBottom = side ? 1030 : 970;

            if (help)
            {
                _helpBox.Position2D = new Position2D(Theme.Margin + 1060 + 50, _listTop);
                _helpBox.Size2D = new Size2D(width - 1060 - 50, Math.Min(520, _listBottom - _listTop));
                _helpTitle.Position2D = new Position2D(32, 28);
                _helpTitle.Size2D = new Size2D(width - 1060 - 50 - 64, 44);
                _help.Position2D = new Position2D(32, 86);
                _help.Size2D = new Size2D(width - 1060 - 50 - 64, Math.Min(520, _listBottom - _listTop) - 110);
                _helpBox.Show();
            }
            else _helpBox.Hide();

            _selected = Math.Max(0, Math.Min(selected, _items.Count - 1));
            if (_items.Count > 0 && (_items[_selected].Header || _items[_selected].Disabled)) Move(1, wrap: false);
            _first = 0;
            Redraw();
        }

        public void SetInfo(string info) => _info.Text = info ?? "";
        public void SetHero(string hero) => _hero.Text = hero ?? "";

        int Height(MenuItem item) => item.Header ? HeaderHeight : RowHeight + RowGap;

        public void Redraw()
        {
            // Scroll so that the selected row is inside the list area.
            if (_selected < _first) _first = _selected;
            while (true)
            {
                int h = 0;
                for (int i = _first; i <= _selected && i < _items.Count; i++) h += Height(_items[i]);
                if (h <= _listBottom - _listTop || _first >= _selected) break;
                _first++;
            }
            if (_first > 0 && _items[_first - 1].Header && _first - 1 < _selected) _first--;   // keep a row's section title

            int y = _listTop, used = 0;
            for (int i = _first; i < _items.Count; i++)
            {
                var item = _items[i];
                if (y + Height(item) - RowGap > _listBottom) break;
                if (used >= _rows.Count) _rows.Add(NewRow());
                var row = _rows[used++];
                bool on = i == _selected;
                row.View.Position2D = new Position2D(_listLeft, y);
                if (item.Header)
                {
                    row.View.Size2D = new Size2D(_listWidth, HeaderHeight);
                    row.View.BackgroundColor = Color.Transparent;
                    Compat.ClearShadow(row.View);
                    row.Label.Position2D = new Position2D(4, 6);
                    row.Label.Size2D = new Size2D(_listWidth, HeaderHeight - 6);
                    row.Label.Text = item.Label.ToUpperInvariant();
                    row.Label.PixelSize = 22;
                    row.Label.TextColor = Theme.Accent;
                    row.Value.Text = "";
                    row.Arrows.Text = "";
                    row.Icon.Hide();
                }
                else
                {
                    row.View.Size2D = new Size2D(_listWidth, RowHeight);
                    row.View.BackgroundColor = on ? Theme.CardFocus : Theme.Card;
                    Kit.FocusRing(row.View, on, 6f);
                    int textLeft = 28;
                    if (item.Icon != null)
                    {
                        row.Icon.ResourceUrl = Theme.Icon(item.Icon);
                        row.Icon.Position2D = new Position2D(22, (RowHeight - 40) / 2);
                        row.Icon.Color = item.Disabled ? Theme.Faint : Theme.Text;
                        row.Icon.Show();
                        textLeft = 82;
                    }
                    else row.Icon.Hide();
                    string v = item.Value?.Invoke() ?? "";
                    bool arrows = item.Change != null;
                    int valueRight = arrows ? 70 : 28;
                    row.Value.Position2D = new Position2D(_listWidth * 45 / 100, 0);
                    row.Value.Size2D = new Size2D(_listWidth * 55 / 100 - valueRight, RowHeight);
                    row.Value.Text = v;
                    row.Value.PixelSize = _side ? 26 : 30;
                    row.Value.TextColor = on ? Theme.Text : Theme.Accent;
                    // The label takes the room the value leaves (a long label such as "Continuous audio (Vibepollo,
                    // OpenStreamMS)" next to a short "Off"), and never less than 40 % of the row.
                    int valueWidth = v.Length == 0 ? 0 : Math.Min(_listWidth * 55 / 100 - valueRight, (int)Math.Ceiling(row.Value.NaturalSize.Width));
                    int labelWidth = Math.Max(_listWidth * 40 / 100, _listWidth - valueRight - valueWidth - (v.Length == 0 ? 0 : 24)) - textLeft;
                    row.Label.Position2D = new Position2D(textLeft, 0);
                    row.Label.Size2D = new Size2D(labelWidth, RowHeight);
                    row.Label.Text = item.Label;
                    row.Label.PixelSize = _side ? 28 : 32;
                    row.Label.TextColor = item.Disabled ? Theme.Faint : Theme.Text;
                    row.Arrows.Position2D = new Position2D(_listWidth - 64, 0);
                    row.Arrows.Text = arrows ? (on ? "◀ ▶" : "") : "";
                }
                row.View.Show();
                y += Height(item);
            }
            for (int i = used; i < _rows.Count; i++) _rows[i].View.Hide();

            int last = _first + used;
            _more.Position2D = new Position2D(_listLeft, _listBottom);
            _more.Size2D = new Size2D(_listWidth, 40);
            _more.Text = last < _items.Count ? "▼" : _first > 0 ? "▲" : "";

            var cur = Current;
            if (_helpBox.Visibility)
            {
                _helpTitle.Text = cur != null && !cur.Header ? cur.Label : "";
                _help.Text = cur?.Help ?? "";
            }
            Changed?.Invoke();
        }

        Row NewRow()
        {
            var view = new View { Size2D = new Size2D(_listWidth, RowHeight) };
            Compat.SetCornerRadius(view, 14f);
            var icon = new ImageView { Size2D = new Size2D(40, 40) };
            var label = Kit.Label("", 32, Theme.Text);
            var value = Kit.Label("", 30, Theme.Accent, false, HorizontalAlignment.End);
            var arrows = Kit.Label(0, 0, 50, RowHeight, "", 22, Theme.Dim, false, HorizontalAlignment.Center);
            view.Add(icon);
            view.Add(label);
            view.Add(value);
            view.Add(arrows);
            _panel.Add(view);
            return new Row { View = view, Label = label, Value = value, Arrows = arrows, Icon = icon };
        }

        void Move(int step, bool wrap = true)
        {
            if (_items.Count == 0) return;
            int i = _selected;
            for (int n = 0; n < _items.Count; n++)
            {
                i += step;
                if (i < 0 || i >= _items.Count)
                {
                    if (!wrap) return;
                    i = (i + _items.Count) % _items.Count;
                }
                if (!_items[i].Header && !_items[i].Disabled) { _selected = i; return; }
            }
        }

        /// <summary>Returns true when the key was used.</summary>
        public bool OnKey(string key, string text)
        {
            if (_content != null && _content.OnKey(key, text)) return true;
            var item = Current;
            switch (key)
            {
                case "Up":
                    Move(-1); Redraw();
                    return true;
                case "Down":
                    Move(1); Redraw();
                    return true;
                case "Left":
                case "Right":
                    if (item?.Change != null) { item.Change(key == "Left" ? -1 : 1); Redraw(); }
                    return true;
                case "Return":
                case "KP_Enter":
                case "Select":
                    if (item != null && !item.Disabled) item.Activate?.Invoke();
                    return true;
                case "XF86Back":
                case "Escape":
                    Back?.Invoke();
                    return true;
            }
            return false;
        }
    }
}
