using System;
using Moonlight.Core;
using Moonlight.Tpk.Ui;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk
{
    /// <summary>
    /// Typing on the PC with the TV's on-screen keyboard: a text box over the stream. What changes in it goes to the
    /// host as it happens (new characters as text, deleted ones as Backspace), so the PC sees every letter and the
    /// keyboard's corrections; Enter on the keyboard presses Enter on the PC. The box closes with the keyboard or BACK.
    /// </summary>
    partial class App
    {
        View _textPanel;
        TextField _textField;
        TextLabel _textHint, _textTitle;
        InputMethodContext _ime;
        string _textSent = "", _textPrevScreen = "";
        bool _textOpen, _textImeShown, _textTest;

        void BuildTextPanel(Window window)
        {
            _textPanel = Kit.Box(360, 50, 1200, 190, Theme.Panel, 22f);
            _textTitle = Kit.Label(40, 22, 1120, 40, T("Type on the PC"), 30, Theme.Text, true);
            _textPanel.Add(_textTitle);
            var box = Kit.Box(40, 72, 1120, 64, Theme.CardFocus, 14f);
            _textField = new TextField
            {
                Position2D = new Position2D(20, 6), Size2D = new Size2D(1080, 52),
                PixelSize = 30, TextColor = Theme.Text, PlaceholderText = T("What you type goes to the PC as you type it"),
                PlaceholderTextColor = new Vector4(0.67f, 0.72f, 0.81f, 1f),
                Focusable = true,
            };
            _textField.TextChanged += (s, e) => TextFieldChanged();
            _textField.KeyEvent += TextFieldKey;
            box.Add(_textField);
            _textPanel.Add(box);
            _textHint = Kit.Label(40, 144, 1120, 34, "", 22, Theme.Dim);
            _textPanel.Add(_textHint);
            _textPanel.Hide();
            window.Add(_textPanel);
        }

        /// <summary>The text box's fixed texts again, after the language changed.</summary>
        void TextPanelLanguage()
        {
            if (_textTitle == null) return;
            _textTitle.Text = T("Type on the PC");
            _textField.PlaceholderText = T("What you type goes to the PC as you type it");
        }

        /// <summary>Opens the text box over the stream and asks for the TV's keyboard. test: without a stream (MOONLIGHT_KEYS).</summary>
        void ShowTextEntry() => ShowTextEntry(false);

        void ShowTextEntry(bool test)
        {
            _textTest = test;
            if (!test && (!_streaming || _session == null)) return;
            if (_streamMenuOpen) CloseStreamMenu();
            _textOpen = false;
            _textField.Text = "";
            _textSent = "";
            _textImeShown = false;
            _textHint.Text = T("Enter on the keyboard presses Enter on the PC · BACK closes");
            _router.Paused = true;
            _textPrevScreen = _screen;
            _screen = "text";
            UpdateCapture();
            _mouseArea.Hide();
            _textPanel.Show();
            _textPanel.RaiseToTop();
            _textOpen = true;
            FocusManager.Instance.SetCurrentFocusView(_textField);
            try
            {
                if (_ime == null)
                {
                    _ime = _textField.GetInputMethodContext();
                    _ime.StatusChanged += (s, e) => Post(() => ImeStatus(e.StatusChanged));
                }
                _ime.Activate();
                _ime.ShowInputPanel();
            }
            catch (Exception e)
            {
                Log.Warn("text: keyboard: " + e.Message);
            }
            Log.Info("text: box open");
        }

        void ImeStatus(bool shown)
        {
            if (!_textOpen) return;
            Log.Info("text: keyboard " + (shown ? "shown" : "hidden"));
            if (shown) { _textImeShown = true; return; }
            // The keyboard went away (its Done key or BACK): so does the box.
            if (_textImeShown) CloseTextEntry();
        }

        void CloseTextEntry()
        {
            if (!_textOpen) return;
            _textOpen = false;
            try { _ime?.HideInputPanel(); _ime?.Deactivate(); } catch { }
            FocusManager.Instance.ClearFocus();
            _textPanel.Hide();
            Log.Info($"text: box closed ({_textSent.Length} characters left in it)");
            if (!_streaming) { _screen = _textPrevScreen; return; }
            _screen = "stream";
            _router.Paused = false;
            _mouseArea.Show();
            UpdateCapture();
        }

        /// <summary>Sends the difference between what the PC has and what the box holds now.</summary>
        void TextFieldChanged()
        {
            if (!_textOpen) return;
            string now = _textField.Text ?? "";
            string before = _textSent;
            int same = 0, max = Math.Min(now.Length, before.Length);
            while (same < max && now[same] == before[same]) same++;
            if (same > 0 && char.IsHighSurrogate(now[same - 1]) && same < now.Length) same--;   // never split a pair
            int erase = 0;
            for (int i = same; i < before.Length; i++) if (!char.IsLowSurrogate(before[i])) erase++;
            var session = _session;
            if (_textTest) Log.Info($"text: \"{now}\": {erase} Backspace, then \"{now.Substring(same)}\"");
            if (session == null) { _textSent = now; return; }
            for (int i = 0; i < erase; i++) { session.SendKeyboard(0x08, true); session.SendKeyboard(0x08, false); }
            if (now.Length > same) session.SendText(now.Substring(same));
            _textSent = now;
        }

        bool TextFieldKey(object sender, View.KeyEventArgs e)
        {
            if (!_textOpen) return false;
            var key = e.Key;
            if (key.State != Key.StateType.Down) return false;
            string name = key.KeyPressedName;
            if (name == "XF86Back" || name == "Escape")
            {
                CloseTextEntry();
                return true;
            }
            if (name == "Return" || name == "KP_Enter" || name == "Select")
            {
                if (!_textImeShown && name != "KP_Enter")
                {
                    // OK on the remote while the keyboard is away brings it back.
                    try { _ime?.ShowInputPanel(); } catch { }
                    return true;
                }
                TapKey(0x0D);
                // The PC has the line; the box starts empty again.
                _textOpen = false;
                _textField.Text = "";
                _textSent = "";
                _textOpen = true;
                return true;
            }
            return false;
        }
    }
}
