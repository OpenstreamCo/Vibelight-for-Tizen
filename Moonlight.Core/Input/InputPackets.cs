using System;
using System.Buffers.Binary;

namespace Moonlight.Core.Input
{
    /// <summary>Gamepad button flags (Limelight.h).</summary>
    [Flags]
    public enum GamepadButtons
    {
        None = 0,
        Up = 0x0001, Down = 0x0002, Left = 0x0004, Right = 0x0008,
        Start = 0x0010, Back = 0x0020, LeftStick = 0x0040, RightStick = 0x0080,
        LeftBumper = 0x0100, RightBumper = 0x0200, Guide = 0x0400,
        A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000,
        Paddle1 = 0x010000, Paddle2 = 0x020000, Paddle3 = 0x040000, Paddle4 = 0x080000,
        Touchpad = 0x100000, Misc = 0x200000,
    }

    public struct GamepadState
    {
        public GamepadButtons Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftStickX, LeftStickY, RightStickX, RightStickY;

        public bool Equals(GamepadState o) =>
            Buttons == o.Buttons && LeftTrigger == o.LeftTrigger && RightTrigger == o.RightTrigger &&
            LeftStickX == o.LeftStickX && LeftStickY == o.LeftStickY && RightStickX == o.RightStickX && RightStickY == o.RightStickY;
    }

    public enum MouseButton : byte { Left = 1, Middle = 2, Right = 3, X1 = 4, X2 = 5 }

    [Flags]
    public enum KeyModifiers : byte { None = 0, Shift = 0x01, Ctrl = 0x02, Alt = 0x04, Meta = 0x08 }

    /// <summary>Builders for the input packets of Input.h (header: BE32 size without itself, LE32 magic).</summary>
    public static class InputPackets
    {
        static byte[] New(int totalSize, uint magic)
        {
            var p = new byte[totalSize];
            BinaryPrimitives.WriteUInt32BigEndian(p, (uint)(totalSize - 4));
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), magic);
            return p;
        }

        /// <summary>keyCode is a Windows virtual-key code.</summary>
        public static byte[] Keyboard(short virtualKey, bool down, KeyModifiers modifiers)
        {
            var p = New(14, down ? 0x03u : 0x04u);
            p[8] = 0; // flags
            BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(9), (short)(0x8000 | (virtualKey & 0xFF)));
            p[11] = (byte)modifiers;
            return p;
        }

        public static byte[] MouseMove(short dx, short dy)
        {
            var p = New(12, 0x07);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), dx);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), dy);
            return p;
        }

        public static byte[] MousePosition(short x, short y, short width, short height)
        {
            var p = New(18, 0x05);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), x);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), y);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(14), (short)(width - 1));
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(16), (short)(height - 1));
            return p;
        }

        public static byte[] MouseButtonEvent(MouseButton button, bool down)
        {
            var p = New(9, down ? 0x08u : 0x09u);
            p[8] = (byte)button;
            return p;
        }

        /// <summary>120 = one wheel notch.</summary>
        public static byte[] Scroll(short amount)
        {
            var p = New(14, 0x0A);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), amount);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), amount);
            return p;
        }

        /// <summary>Horizontal scroll, Sunshine's own packet (SS_HSCROLL_MAGIC); 120 = one notch, positive to the right.</summary>
        public static byte[] HScroll(short amount)
        {
            var p = New(10, 0x55000001);
            BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), amount);
            return p;
        }

        public static byte[] MultiController(int controllerNumber, int activeMask, GamepadState s)
        {
            var p = New(34, 0x0C);
            var b = p.AsSpan(8);
            BinaryPrimitives.WriteInt16LittleEndian(b, 0x001A);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(2), (short)controllerNumber);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(4), (short)activeMask);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(6), 0x0014);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(8), (short)((int)s.Buttons & 0xFFFF));
            b[10] = s.LeftTrigger;
            b[11] = s.RightTrigger;
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(12), s.LeftStickX);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(14), s.LeftStickY);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(16), s.RightStickX);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(18), s.RightStickY);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(20), 0x009C);
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(22), (short)(((int)s.Buttons >> 16) & 0xFFFF));
            BinaryPrimitives.WriteInt16LittleEndian(b.Slice(24), 0x0055);
            return p;
        }

        /// <summary>Sunshine extension: announces a controller (type 1 = Xbox) so the host creates the right virtual pad.</summary>
        public static byte[] ControllerArrival(int controllerNumber, byte type, ushort capabilities, GamepadButtons supported)
        {
            var p = New(16, 0x55000004);
            p[8] = (byte)controllerNumber;
            p[9] = type;
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(10), capabilities);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), (uint)supported);
            return p;
        }

        /// <summary>UTF-8 text (up to 32 bytes per packet).</summary>
        public static byte[] Utf8Text(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length > 32) throw new ArgumentException("At most 32 bytes per text packet");
            var p = New(8 + utf8.Length, 0x17);
            utf8.CopyTo(p.AsSpan(8));
            return p;
        }
    }
}
