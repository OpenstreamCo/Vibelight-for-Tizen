using System;
using System.Collections.Generic;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Moonlight.Tpk.Ui
{
    /// <summary>A focusable card in a TileGrid row. The grid places View; the tile draws itself.</summary>
    sealed class Tile
    {
        public View View;
        public Action Activate;
        /// <summary>Called when the tile gains or loses the focus; null = Kit.SetFocus.</summary>
        public Action<bool> Focus;
        public object Tag;
    }

    /// <summary>A horizontal line of equal tiles, scrolled sideways to keep the focused one visible.</summary>
    sealed class TileRow
    {
        public readonly List<Tile> Tiles = new List<Tile>();
        public int Y, TileWidth, TileHeight, Gap, Left, Width;
        public bool Fixed;        // stays put while the grid scrolls vertically (headers, action bars)
        public int First;         // the first visible tile
        public TextLabel Title;
        public int VisibleCount => Math.Max(1, (Width + Gap) / (TileWidth + Gap));
    }

    /// <summary>
    /// Rows of cards driven by the remote: Left/Right inside a row, Up/Down to the nearest card of the row above or below,
    /// OK to open. Rows that are not Fixed scroll vertically between ViewTop and ViewBottom.
    /// </summary>
    sealed class TileGrid
    {
        public View Root { get; } = new View { Position2D = new Position2D(0, 0), Size2D = new Size2D(Theme.ScreenW, Theme.ScreenH) };
        public int ViewTop = 200, ViewBottom = 980;
        public Action Back;
        /// <summary>The focus moved (row, column).</summary>
        public event Action<int, int> Moved;

        readonly List<TileRow> _rows = new List<TileRow>();
        int _row = -1, _col = -1, _scroll;

        public int Row => _row;
        public int Column => _col;
        public Tile Current => _row >= 0 && _row < _rows.Count && _col >= 0 && _col < _rows[_row].Tiles.Count ? _rows[_row].Tiles[_col] : null;

        public void Clear()
        {
            foreach (var child in new List<View>(Root.Children)) { Root.Remove(child); child.Dispose(); }
            _rows.Clear();
            _row = _col = -1;
            _scroll = 0;
        }

        /// <summary>A new row; title (optional) goes 46 px above it.</summary>
        public TileRow AddRow(string title, int y, int tileWidth, int tileHeight, int gap = 32, bool isFixed = false,
                              int left = Theme.Margin, int width = Theme.ScreenW - 2 * Theme.Margin)
        {
            var row = new TileRow { Y = y, TileWidth = tileWidth, TileHeight = tileHeight, Gap = gap, Left = left, Width = width, Fixed = isFixed };
            if (!string.IsNullOrEmpty(title))
            {
                row.Title = Kit.Label(left, y - 50, width, 40, title, 28, Theme.Dim, true);
                Root.Add(row.Title);
            }
            _rows.Add(row);
            return row;
        }

        public Tile Add(TileRow row, View view, Action activate, Action<bool> focus = null, object tag = null)
        {
            Kit.Card(view);
            view.Size2D = new Size2D(row.TileWidth, row.TileHeight);
            var tile = new Tile { View = view, Activate = activate, Focus = focus, Tag = tag };
            row.Tiles.Add(tile);
            Root.Add(view);
            return tile;
        }

        /// <summary>Places every tile; call after adding them, then FocusAt.</summary>
        public void Layout()
        {
            foreach (var row in _rows)
            {
                int dy = row.Fixed ? 0 : -_scroll;
                int y = row.Y + dy;
                bool rowVisible = row.Fixed || (y >= ViewTop - 10 && y + row.TileHeight <= ViewBottom + 10);
                if (row.Title != null)
                {
                    row.Title.Position2D = new Position2D(row.Left, y - 50);
                    if (rowVisible) row.Title.Show(); else row.Title.Hide();
                }
                for (int i = 0; i < row.Tiles.Count; i++)
                {
                    var v = row.Tiles[i].View;
                    int slot = i - row.First;
                    bool visible = rowVisible && slot >= 0 && slot < row.VisibleCount;
                    v.Position2D = new Position2D(row.Left + slot * (row.TileWidth + row.Gap), y);
                    if (visible) v.Show(); else v.Hide();
                }
            }
        }

        public void FocusAt(int row, int col)
        {
            if (_rows.Count == 0) return;
            row = Math.Max(0, Math.Min(row, _rows.Count - 1));
            // Skip empty rows, downwards first.
            int r = row;
            while (r < _rows.Count && _rows[r].Tiles.Count == 0) r++;
            if (r >= _rows.Count) { r = row; while (r >= 0 && _rows[r].Tiles.Count == 0) r--; }
            if (r < 0) return;
            SetFocus(r, Math.Max(0, Math.Min(col, _rows[r].Tiles.Count - 1)));
        }

        void SetFocus(int row, int col)
        {
            var old = Current;
            _row = row;
            _col = col;
            var cur = Current;
            var r = _rows[row];
            if (col < r.First) r.First = col;
            if (col >= r.First + r.VisibleCount) r.First = col - r.VisibleCount + 1;
            if (!r.Fixed)
            {
                if (r.Y - _scroll + r.TileHeight > ViewBottom) _scroll = r.Y + r.TileHeight - ViewBottom;
                if (r.Y - _scroll < ViewTop) _scroll = r.Y - ViewTop;
                if (_scroll < 0) _scroll = 0;
            }
            Layout();
            if (old != null && old != cur) (old.Focus ?? (on => Kit.SetFocus(old.View, on)))(false);
            if (cur != null) (cur.Focus ?? (on => Kit.SetFocus(cur.View, on)))(true);
            Moved?.Invoke(row, col);
        }

        public bool OnKey(string key)
        {
            if (_row < 0) { if (key == "XF86Back" || key == "Escape") { Back?.Invoke(); return true; } FocusAt(0, 0); return true; }
            var row = _rows[_row];
            switch (key)
            {
                case "Left":
                    if (_col > 0) SetFocus(_row, _col - 1);
                    return true;
                case "Right":
                    if (_col < row.Tiles.Count - 1) SetFocus(_row, _col + 1);
                    return true;
                case "Up":
                case "Down":
                    {
                        int step = key == "Up" ? -1 : 1;
                        int target = _row + step;
                        while (target >= 0 && target < _rows.Count && _rows[target].Tiles.Count == 0) target += step;
                        if (target < 0 || target >= _rows.Count) return true;
                        // The card of the target row nearest to the focused card's centre.
                        var t = _rows[target];
                        int cx = row.Left + (_col - row.First) * (row.TileWidth + row.Gap) + row.TileWidth / 2;
                        int best = 0, bestDist = int.MaxValue;
                        for (int i = 0; i < t.Tiles.Count; i++)
                        {
                            int x = t.Left + (i - t.First) * (t.TileWidth + t.Gap) + t.TileWidth / 2;
                            int d = Math.Abs(x - cx);
                            if (d < bestDist) { bestDist = d; best = i; }
                        }
                        SetFocus(target, best);
                        return true;
                    }
                case "Return":
                case "KP_Enter":
                case "Select":
                    Current?.Activate?.Invoke();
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
