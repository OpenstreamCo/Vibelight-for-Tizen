using System.Collections.Generic;
using Moonlight.Core.Input;

namespace Moonlight.Tpk.Input
{
    /// <summary>
    /// NUI key names (EFL/X keysym names, as a USB keyboard on the TV reports them) to the Windows virtual-key codes
    /// the host expects. The remote's arrows, OK and digits arrive with the same names.
    /// </summary>
    static class KeyMap
    {
        static readonly Dictionary<string, short> Map = Build();

        static Dictionary<string, short> Build()
        {
            var m = new Dictionary<string, short>(System.StringComparer.OrdinalIgnoreCase);
            for (char c = 'a'; c <= 'z'; c++) m[c.ToString()] = (short)char.ToUpperInvariant(c);
            for (char c = '0'; c <= '9'; c++) m[c.ToString()] = (short)c;
            for (int i = 1; i <= 12; i++) m["F" + i] = (short)(0x6F + i);
            for (int i = 0; i <= 9; i++) m["KP_" + i] = (short)(0x60 + i);
            void Add(short vk, params string[] names) { foreach (var n in names) m[n] = vk; }
            Add(0x0D, "Return", "KP_Enter", "Select");
            Add(0x1B, "Escape");
            Add(0x08, "BackSpace");
            Add(0x09, "Tab", "ISO_Left_Tab");
            Add(0x20, "space");
            Add(0x25, "Left", "KP_Left");
            Add(0x26, "Up", "KP_Up");
            Add(0x27, "Right", "KP_Right");
            Add(0x28, "Down", "KP_Down");
            Add(0xA0, "Shift_L");
            Add(0xA1, "Shift_R");
            Add(0xA2, "Control_L");
            Add(0xA3, "Control_R");
            Add(0xA4, "Alt_L");
            Add(0xA5, "Alt_R", "ISO_Level3_Shift");
            Add(0x5B, "Super_L", "Meta_L");
            Add(0x5C, "Super_R", "Meta_R");
            Add(0x5D, "Menu");
            Add(0x2E, "Delete", "KP_Delete");
            Add(0x2D, "Insert", "KP_Insert");
            Add(0x24, "Home", "KP_Home");
            Add(0x23, "End", "KP_End");
            Add(0x21, "Prior", "KP_Prior", "Page_Up");
            Add(0x22, "Next", "KP_Next", "Page_Down");
            Add(0x14, "Caps_Lock");
            Add(0x90, "Num_Lock");
            Add(0x91, "Scroll_Lock");
            Add(0x2C, "Print");
            Add(0x13, "Pause");
            Add(0xBD, "minus");
            Add(0xBB, "equal", "plus");
            Add(0xDB, "bracketleft");
            Add(0xDD, "bracketright");
            Add(0xDC, "backslash");
            Add(0xBA, "semicolon");
            Add(0xDE, "apostrophe");
            Add(0xC0, "grave");
            Add(0xBC, "comma");
            Add(0xBE, "period");
            Add(0xBF, "slash");
            Add(0xE2, "less");   // the extra key of ISO keyboards
            Add(0x6A, "KP_Multiply");
            Add(0x6B, "KP_Add");
            Add(0x6D, "KP_Subtract");
            Add(0x6E, "KP_Decimal");
            Add(0x6F, "KP_Divide");
            return m;
        }

        public static short VirtualKey(string name) => name != null && Map.TryGetValue(name, out var vk) ? vk : (short)0;

        public static KeyModifiers ModifierOf(short vk)
        {
            switch (vk)
            {
                case 0xA0: case 0xA1: return KeyModifiers.Shift;
                case 0xA2: case 0xA3: return KeyModifiers.Ctrl;
                case 0xA4: case 0xA5: return KeyModifiers.Alt;
                case 0x5B: case 0x5C: return KeyModifiers.Meta;
                default: return KeyModifiers.None;
            }
        }
    }
}
