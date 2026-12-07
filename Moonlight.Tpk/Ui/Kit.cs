using System;
using System.Collections.Generic;
using System.IO;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Path = System.IO.Path;

namespace Moonlight.Tpk.Ui
{
    /// <summary>Colours, sizes and the resource folder of the TV interface (1920×1080 layout).</summary>
    static class Theme
    {
        public static readonly Color Text = new Color(0.95f, 0.96f, 0.98f, 1f);
        public static readonly Color Dim = new Color(0.67f, 0.72f, 0.81f, 1f);
        /// <summary>Secondary text inside cards: still readable on the blue fill of a focused card.</summary>
        public static readonly Color Subtle = new Color(0.86f, 0.90f, 0.96f, 1f);
        public static readonly Color Faint = new Color(0.46f, 0.51f, 0.61f, 1f);
        public static readonly Color Accent = new Color(0.26f, 0.58f, 1.0f, 1f);
        public static readonly Color Green = new Color(0.33f, 0.84f, 0.42f, 1f);
        public static readonly Color Amber = new Color(1.0f, 0.70f, 0.18f, 1f);
        public static readonly Color Red = new Color(1.0f, 0.40f, 0.36f, 1f);
        public static readonly Color Card = new Color(1f, 1f, 1f, 0.07f);
        public static readonly Color CardFocus = new Color(1f, 1f, 1f, 0.15f);
        public static readonly Color Panel = new Color(0.035f, 0.05f, 0.09f, 0.94f);
        public static readonly Color Scrim = new Color(0f, 0f, 0f, 0.55f);

        public const int Margin = 120, ScreenW = 1920, ScreenH = 1080;

        static readonly string ResDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "shared", "res"));
        public static string Res(string name) => Path.Combine(ResDir, name);
        public static string Icon(string name) => Path.Combine(ResDir, "ui", name + ".png");
    }

    /// <summary>Small factories for the views every screen uses.</summary>
    static class Kit
    {
        static readonly PropertyMap Bold = new PropertyMap().Add("weight", new PropertyValue("bold"));

        public static TextLabel Label(string text, float px, Color color, bool bold = false,
                                      HorizontalAlignment align = HorizontalAlignment.Begin, bool multiLine = false)
        {
            var l = new TextLabel
            {
                Text = text ?? "",
                PixelSize = px,
                TextColor = color,
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
                MultiLine = multiLine,
                Ellipsis = !multiLine,
            };
            if (bold) l.FontStyle = Bold;
            return l;
        }

        public static TextLabel Label(int x, int y, int w, int h, string text, float px, Color color, bool bold = false,
                                      HorizontalAlignment align = HorizontalAlignment.Begin, bool multiLine = false)
        {
            var l = Label(text, px, color, bold, align, multiLine);
            l.Position2D = new Position2D(x, y);
            l.Size2D = new Size2D(w, h);
            if (multiLine) l.VerticalAlignment = VerticalAlignment.Top;
            return l;
        }

        public static ImageView Image(string path, int x, int y, int w, int h)
        {
            return new ImageView
            {
                ResourceUrl = path,
                Position2D = new Position2D(x, y),
                Size2D = new Size2D(w, h),
            };
        }

        /// <summary>
        /// A one-line label that is too wide for its box gets smaller text, down to minPx, instead of ending in "…": tile
        /// labels in languages with long words ("Einstellungen", "Налаштування").
        /// </summary>
        public static void FitWidth(TextLabel label, float minPx = 20f)
        {
            try
            {
                float px = label.PixelSize;
                while (px > minPx && label.NaturalSize2D.Width > label.Size2D.Width)
                {
                    px = Math.Max(minPx, px - 2f);
                    label.PixelSize = px;
                }
            }
            catch (Exception) { }   // the size is only a nicety
        }

        /// <summary>A white icon from res/ui, tinted.</summary>
        public static ImageView Icon(string name, int x, int y, int size, Color tint = null)
        {
            var v = Image(Theme.Icon(name), x, y, size, size);
            if (tint != null) v.Color = tint;
            return v;
        }

        public static View Box(int x, int y, int w, int h, Color background, float radius = 0)
        {
            var v = new View
            {
                Position2D = new Position2D(x, y),
                Size2D = new Size2D(w, h),
                BackgroundColor = background,
            };
            if (radius > 0) Compat.SetCornerRadius(v, radius);
            return v;
        }

        /// <summary>A pill with a coloured dot and a word (host status, badges).</summary>
        public static View Pill(int x, int y, string text, Color dot, int px = 22)
        {
            int w = 34 + (int)(text.Length * px * 0.56f) + 18;
            var pill = Box(x, y, w, px + 16, new Color(0f, 0f, 0f, 0.35f), (px + 16) / 2f);
            pill.Add(Box(14, (px + 16) / 2 - 6, 12, 12, dot, 6));
            pill.Add(Label(34, 0, w - 40, px + 16, text, px, Theme.Text));
            return pill;
        }

        /// <summary>The accent ring of a focused card or row: a tight shadow grown past the edges (this API has no outline).</summary>
        public static void FocusRing(View v, bool on, float grow = 8f)
        {
            if (on) Compat.SetShadow(v, 10f, new Color(0.26f, 0.58f, 1f, 0.95f), new Vector2(0, 0), new Vector2(grow, grow));
            else Compat.ClearShadow(v);
        }

        /// <summary>Focus look shared by cards and rows: a light background, an accent ring and a small zoom.</summary>
        public static void SetFocus(View v, bool on, float zoom = 1.06f)
        {
            v.BackgroundColor = on ? Theme.CardFocus : Theme.Card;
            FocusRing(v, on);
            if (zoom != 1f)
            {
                var a = new Animation(140);
                a.AnimateTo(v, "Scale", on ? new Vector3(zoom, zoom, 1f) : new Vector3(1f, 1f, 1f));
                a.Play();
            }
        }

        public static void Card(View v, float radius = 18f)
        {
            v.BackgroundColor = Theme.Card;
            Compat.SetCornerRadius(v, radius);
            v.PivotPoint = PivotPoint.Center;
            v.PositionUsesPivotPoint = false;
        }
    }

    /// <summary>The key hints along the bottom: [OK] Open  [BACK] Back …</summary>
    sealed class HintBar
    {
        public View Root { get; } = new View { Position2D = new Position2D(Theme.Margin, 1000), Size2D = new Size2D(1680, 48) };

        public void Set(params (string key, string text)[] hints)
        {
            foreach (var child in new List<View>(Root.Children)) { Root.Remove(child); child.Dispose(); }
            int x = 0;
            foreach (var (key, text) in hints)
            {
                int kw = Math.Max(48, 24 + (int)(key.Length * 13));
                var cap = Kit.Box(x, 6, kw, 36, new Color(1f, 1f, 1f, 0.14f), 8);
                cap.Add(Kit.Label(0, 0, kw, 36, key, 20, Theme.Text, true, HorizontalAlignment.Center));
                Root.Add(cap);
                x += kw + 12;
                int tw = 20 + (int)(text.Length * 13.5f);
                Root.Add(Kit.Label(x, 0, tw, 48, text, 24, Theme.Dim));
                x += tw + 28;
            }
        }
    }

    /// <summary>A short message near the bottom of the screen that fades after a while.</summary>
    sealed class Toast
    {
        public View Root { get; }
        readonly TextLabel _text;
        Timer _timer;

        public Toast()
        {
            // 1300 px: room for about 90 characters (the stream summary, the mouse mode notice).
            Root = Kit.Box(310, 900, 1300, 64, new Color(0.08f, 0.11f, 0.18f, 0.96f), 32);
            Compat.SetShadow(Root, 24f, new Color(0f, 0f, 0f, 0.5f), new Vector2(0, 6), new Vector2(0, 0));
            _text = Kit.Label(24, 0, 1252, 64, "", 26, Theme.Text, false, HorizontalAlignment.Center);
            Root.Add(_text);
            Root.Hide();
        }

        public void Show(string text, int ms = 2800)
        {
            _text.Text = text;
            Root.Show();
            Root.RaiseToTop();
            _timer?.Stop();
            _timer = new Timer((uint)ms);
            _timer.Tick += (s, e) => { Root.Hide(); return false; };
            _timer.Start();
        }
    }
}
