using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Moonlight.Core;

namespace Moonlight.Core.Input
{
    /// <summary>
    /// Gamepads read straight from /dev/input/event* (the kernel's evdev ABI), mapped to an Xbox layout.
    /// Whether an app may open those nodes depends on the TV; every attempt is logged and shown in the input test
    /// screen. Rescans every two seconds for pads plugged in or paired later.
    /// </summary>
    public sealed class EvdevGamepads : IDisposable
    {
        public event Action<int, GamepadState> StateChanged;
        public event Action<int, string> Connected;
        public event Action<int> Disconnected;

        readonly object _lock = new object();
        readonly Dictionary<string, Pad> _pads = new Dictionary<string, Pad>();
        readonly Dictionary<string, string> _refused = new Dictionary<string, string>();
        Thread _thread;
        volatile bool _stop;
        long _lastScan;

        public string Diagnostics
        {
            get
            {
                lock (_lock)
                {
                    var sb = new StringBuilder();
                    foreach (var p in _pads.Values) sb.Append($"{Path.GetFileName(p.Path)}: pad {p.Number + 1} \"{p.Name}\" {p.Vendor:x4}:{p.Product:x4}{(p.Virtual ? " (TV mirror)" : "")}\n");
                    foreach (var r in _refused) sb.Append($"{Path.GetFileName(r.Key)}: {r.Value}\n");
                    return sb.Length == 0 ? "no /dev/input/event* nodes found" : sb.ToString().TrimEnd();
                }
            }
        }

        public int Count { get { lock (_lock) return _pads.Count; } }

        /// <summary>A pad that the TV's gamepad-service made ("Virtual Gamepad", a5a5:5a5a): a mirror of a real pad.</summary>
        public bool IsVirtual(int number)
        {
            lock (_lock)
            {
                foreach (var p in _pads.Values) if (p.Number == number) return p.Virtual;
                return false;
            }
        }

        /// <summary>What the host should emulate for a pad: its type and what it can do.</summary>
        public PadInfo Info(int number)
        {
            lock (_lock)
            {
                foreach (var p in _pads.Values)
                    if (p.Number == number)
                        return new PadInfo
                        {
                            // Sony pads as PlayStation (the host can emulate a DualShock 4); the rest as Xbox, as before:
                            // Nintendo's face buttons would need the host to swap them, and the TV's mirrors hide the real pad.
                            Type = p.Vendor == 0x054c && !p.Virtual ? ControllerType.PlayStation : ControllerType.Xbox,
                            AnalogTriggers = p.AnalogTriggers,
                            Rumble = p.ForceFeedback && p.Writable,
                        };
                return new PadInfo { Type = ControllerType.Xbox };
            }
        }

        /// <summary>Stops every pad's rumble (the stream ended or paused).</summary>
        public void StopRumble()
        {
            int[] numbers;
            lock (_lock)
            {
                var list = new List<int>();
                foreach (var p in _pads.Values) if (p.EffectId >= 0) list.Add(p.Number);
                numbers = list.ToArray();
            }
            foreach (int n in numbers) Rumble(n, 0, 0);
        }

        /// <summary>
        /// Rumble from the host (0-65535 per motor, 0/0 stops it) on a pad with force feedback that the app could open
        /// for writing: one FF_RUMBLE effect per pad, uploaded again with each change and played until the next.
        /// </summary>
        public unsafe void Rumble(int number, ushort lowFrequency, ushort highFrequency)
        {
            Pad pad = null;
            lock (_lock)
            {
                foreach (var p in _pads.Values) if (p.Number == number) { pad = p; break; }
            }
            if (pad == null || !pad.ForceFeedback || !pad.Writable || pad.RumbleFailed) return;
            lock (pad)
            {
                try
                {
                    if (lowFrequency == 0 && highFrequency == 0)
                    {
                        if (pad.EffectId >= 0) Libc.WriteEvent(pad.Fd, 0x15, (ushort)pad.EffectId, 0);
                        return;
                    }
                    // struct ff_effect: type, id, direction, trigger (2×u16), replay (length, delay), then the union at 16.
                    var effect = stackalloc byte[Libc.FfEffectSize];
                    for (int i = 0; i < Libc.FfEffectSize; i++) effect[i] = 0;
                    *(ushort*)effect = 0x50;                       // FF_RUMBLE
                    *(short*)(effect + 2) = (short)pad.EffectId;   // -1: a new effect
                    *(ushort*)(effect + 10) = 0xFFFF;              // replay.length in ms (as SDL); the host sends 0/0 to stop
                    *(ushort*)(effect + 16) = lowFrequency;        // strong_magnitude (the big, low-frequency motor)
                    *(ushort*)(effect + 18) = highFrequency;       // weak_magnitude
                    if (Libc.ioctl(pad.Fd, Libc.EVIOCSFF, effect) < 0)
                    {
                        int err = Marshal.GetLastWin32Error();
                        pad.RumbleFailed = true;
                        Log.Info($"gamepads: {pad.Path}: rumble upload failed (errno {err}); no rumble for this pad");
                        return;
                    }
                    pad.EffectId = *(short*)(effect + 2);
                    if (Libc.WriteEvent(pad.Fd, 0x15, (ushort)pad.EffectId, 1) < 0 && !pad.RumbleFailed)
                    {
                        pad.RumbleFailed = true;
                        Log.Info($"gamepads: {pad.Path}: rumble play failed (errno {Marshal.GetLastWin32Error()})");
                    }
                }
                catch (Exception e)
                {
                    pad.RumbleFailed = true;
                    Log.Warn("gamepads: rumble: " + e.Message);
                }
            }
        }

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "gamepads" };
            _thread.Start();
        }

        void Run()
        {
            var events = new byte[EventSize * 64];
            while (!_stop)
            {
                try
                {
                    if (Clock.Milliseconds - _lastScan > 2000)
                    {
                        _lastScan = Clock.Milliseconds;
                        Scan();
                    }
                    Pad[] pads;
                    lock (_lock) { pads = new Pad[_pads.Count]; _pads.Values.CopyTo(pads, 0); }
                    if (pads.Length == 0) { Thread.Sleep(200); continue; }
                    var fds = new Libc.PollFd[pads.Length];
                    for (int i = 0; i < pads.Length; i++) fds[i] = new Libc.PollFd { fd = pads[i].Fd, events = Libc.POLLIN };
                    int n = Libc.poll(fds, (uint)fds.Length, 100);
                    if (n <= 0) continue;
                    for (int i = 0; i < pads.Length; i++)
                    {
                        if ((fds[i].revents & (Libc.POLLERR | Libc.POLLHUP | Libc.POLLNVAL)) != 0) { Remove(pads[i], "gone"); continue; }
                        if ((fds[i].revents & Libc.POLLIN) == 0) continue;
                        long got = Libc.Read(pads[i].Fd, events);
                        if (got < 0) { if (Marshal.GetLastWin32Error() != Libc.EAGAIN) Remove(pads[i], "read error"); continue; }
                        for (int off = 0; off + EventSize <= got; off += EventSize) Handle(pads[i], events, off);
                    }
                }
                catch (Exception e)
                {
                    Log.Warn("gamepads: " + e.Message);
                    Thread.Sleep(500);
                }
            }
            lock (_lock)
            {
                foreach (var p in _pads.Values) Libc.close(p.Fd);
                _pads.Clear();
            }
        }

        static int EventSize => IntPtr.Size == 8 ? 24 : 16;   // struct input_event: timeval, u16 type, u16 code, s32 value

        void Scan()
        {
            string[] nodes;
            try { nodes = Directory.GetFiles("/dev/input", "event*"); }
            catch (Exception e)
            {
                lock (_lock) _refused["/dev/input"] = "cannot list: " + e.GetType().Name;
                return;
            }
            foreach (var path in nodes)
            {
                lock (_lock) { if (_pads.ContainsKey(path)) continue; }
                // Read-write for rumble (EV_FF effects are written to the node); read-only when writing is not allowed.
                bool writable = true;
                int fd = Libc.open(path, Libc.O_RDWR | Libc.O_NONBLOCK | Libc.O_CLOEXEC);
                if (fd < 0) { writable = false; fd = Libc.open(path, Libc.O_RDONLY | Libc.O_NONBLOCK | Libc.O_CLOEXEC); }
                if (fd < 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    lock (_lock)
                    {
                        string reason = "open failed (errno " + err + (err == 13 ? ", permission denied" : "") + ")";
                        if (!_refused.TryGetValue(path, out var old) || old != reason) Log.Info($"gamepads: {path}: {reason}");
                        _refused[path] = reason;
                    }
                    continue;
                }
                var pad = Probe(fd, path);
                if (pad == null)
                {
                    Libc.close(fd);
                    continue;
                }
                pad.Writable = writable;
                lock (_lock)
                {
                    _refused.Remove(path);
                    var used = new bool[16];
                    foreach (var p in _pads.Values) used[p.Number] = true;
                    int number = 0;
                    while (number < 15 && used[number]) number++;
                    pad.Number = number;
                    _pads[path] = pad;
                }
                Log.Info($"gamepads: {path}: pad {pad.Number + 1} \"{pad.Name}\" {pad.Vendor:x4}:{pad.Product:x4} right stick {(pad.RightStickOnZ ? "Z/RZ" : "RX/RY")}, triggers {(!pad.AnalogTriggers ? "digital (TL2/TR2)" : pad.RightStickOnZ ? "brake/gas" : "Z/RZ")}, force feedback {(pad.ForceFeedback ? (pad.Writable ? "yes" : "yes, but the node is read-only") : "no")}");
                Connected?.Invoke(pad.Number, pad.Name);
                if (_grab && !pad.Virtual) SetGrab(pad, true);
            }
        }

        bool _grab;

        /// <summary>
        /// Exclusive use of the pads the app reads directly (EVIOCGRAB), while streaming: the TV's gamepad-service reads
        /// the same nodes and turns some controls into system keys (Guide opens the TV's menu, the right stick held up
        /// or down changes the volume). Grabbed, the pad's events reach only the app; its "Virtual Gamepad" mirror and
        /// pad keys go quiet. Released for the menus, which the TV's pad keys drive.
        /// </summary>
        public void Grab(bool on)
        {
            Pad[] pads;
            lock (_lock)
            {
                if (_grab == on) return;
                _grab = on;
                pads = new List<Pad>(_pads.Values).ToArray();
            }
            foreach (var p in pads) if (!p.Virtual) SetGrab(p, on);
        }

        unsafe void SetGrab(Pad pad, bool on)
        {
            lock (pad)
            {
                if (pad.Grabbed == on || pad.GrabFailed) return;
                // EVIOCGRAB = _IOW('E', 0x90, int); the argument is the value itself, not a pointer.
                if (Libc.ioctl(pad.Fd, Libc.EVIOCGRAB, (void*)(on ? 1 : 0)) < 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (on)
                    {
                        pad.GrabFailed = true;
                        Log.Info($"gamepads: {pad.Path}: exclusive use refused (errno {err}); the TV keeps reading it");
                    }
                    return;
                }
                pad.Grabbed = on;
                if (!pad.GrabLogged) { pad.GrabLogged = true; Log.Info($"gamepads: {pad.Path}: \"{pad.Name}\" in exclusive use while streaming"); }
            }
        }

        /// <summary>A gamepad (has BTN_GAMEPAD/BTN_SOUTH and an X axis), or null for keyboards, mice, remotes.</summary>
        unsafe Pad Probe(int fd, string path)
        {
            var keyBits = new byte[96];
            var absBits = new byte[8];
            var evBits = new byte[4];
            fixed (byte* e = evBits) Libc.ioctl(fd, Libc.EVIOCGBIT(0, evBits.Length), e);
            fixed (byte* k = keyBits) if (Libc.ioctl(fd, Libc.EVIOCGBIT(1, keyBits.Length), k) < 0) { Refuse(path, "no key bits"); return null; }
            fixed (byte* a = absBits) Libc.ioctl(fd, Libc.EVIOCGBIT(3, absBits.Length), a);
            bool Has(byte[] bits, int code) => (bits[code >> 3] & (1 << (code & 7))) != 0;
            var name = new byte[128];
            fixed (byte* p = name) Libc.ioctl(fd, Libc.EVIOCGNAME(name.Length), p);
            string devName = Encoding.UTF8.GetString(name).TrimEnd('\0');
            if (!Has(keyBits, 0x130) || !Has(absBits, 0))
            {
                Refuse(path, $"\"{devName}\" is not a gamepad");
                return null;
            }
            var id = new ushort[4];
            fixed (ushort* p = id) Libc.ioctl(fd, Libc.EVIOCGID, p);
            var pad = new Pad { Fd = fd, Path = path, Name = devName, Vendor = id[1], Product = id[2] };
            for (int code = 0; code < 0x40; code++)
            {
                if (!Has(absBits, code)) continue;
                var info = new int[6];
                fixed (int* p = info)
                {
                    if (Libc.ioctl(fd, Libc.EVIOCGABS(code), p) >= 0) pad.Abs[code] = new AbsRange { Min = info[1], Max = info[2], Valid = info[2] > info[1] };
                }
            }
            // Generic HID mapping of Xbox pads over Bluetooth: right stick on Z/RZ, triggers on brake/gas.
            pad.RightStickOnZ = !Has(absBits, 3) && (Has(absBits, 9) || Has(absBits, 10));
            pad.AnalogTriggers = pad.RightStickOnZ ? Has(absBits, 9) || Has(absBits, 10) : Has(absBits, 2) || Has(absBits, 5);
            // Sony drivers name buttons by position (BTN_NORTH = triangle); xpad and HID Xbox pads by label (BTN_X = X).
            pad.Positional = pad.Vendor == 0x054c;
            pad.Virtual = (pad.Vendor == 0xa5a5 && pad.Product == 0x5a5a) || devName == "Virtual Gamepad";
            pad.ForceFeedback = Has(evBits, 0x15);   // EV_FF (the Zikway receiver has none)
            return pad;
        }

        void Refuse(string path, string reason)
        {
            lock (_lock) _refused[path] = reason;
        }

        void Remove(Pad pad, string why)
        {
            lock (_lock) _pads.Remove(pad.Path);
            Libc.close(pad.Fd);
            Log.Info($"gamepads: {pad.Path}: pad {pad.Number + 1} {why}");
            Disconnected?.Invoke(pad.Number);
        }

        void Handle(Pad pad, byte[] e, int off)
        {
            int baseOff = off + EventSize - 8;
            ushort type = BitConverter.ToUInt16(e, baseOff);
            ushort code = BitConverter.ToUInt16(e, baseOff + 2);
            int value = BitConverter.ToInt32(e, baseOff + 4);
            ref var s = ref pad.State;
            switch (type)
            {
                case 0:   // EV_SYN: one report done
                    if (code == 0 && !s.Equals(pad.Sent))
                    {
                        pad.Sent = s;
                        StateChanged?.Invoke(pad.Number, s);
                    }
                    break;
                case 1:   // EV_KEY
                    {
                        var flag = ButtonFor(pad, code);
                        if (flag != GamepadButtons.None)
                        {
                            if (value != 0) s.Buttons |= flag; else s.Buttons &= ~flag;
                        }
                        else if (!pad.AnalogTriggers && code == 0x138) s.LeftTrigger = (byte)(value != 0 ? 255 : 0);
                        else if (!pad.AnalogTriggers && code == 0x139) s.RightTrigger = (byte)(value != 0 ? 255 : 0);
                        break;
                    }
                case 3:   // EV_ABS
                    Axis(pad, code, value);
                    break;
            }
        }

        static GamepadButtons ButtonFor(Pad pad, int code)
        {
            switch (code)
            {
                case 0x130: return GamepadButtons.A;
                case 0x131: return GamepadButtons.B;
                case 0x133: return pad.Positional ? GamepadButtons.Y : GamepadButtons.X;
                case 0x134: return pad.Positional ? GamepadButtons.X : GamepadButtons.Y;
                case 0x136: return GamepadButtons.LeftBumper;
                case 0x137: return GamepadButtons.RightBumper;
                case 0x13a: return GamepadButtons.Back;
                case 0x13b: return GamepadButtons.Start;
                case 0x13c: return GamepadButtons.Guide;
                case 0x13d: return GamepadButtons.LeftStick;
                case 0x13e: return GamepadButtons.RightStick;
                case 0x220: return GamepadButtons.Up;
                case 0x221: return GamepadButtons.Down;
                case 0x222: return GamepadButtons.Left;
                case 0x223: return GamepadButtons.Right;
                default: return GamepadButtons.None;
            }
        }

        static void Axis(Pad pad, int code, int value)
        {
            ref var s = ref pad.State;
            var r = code < pad.Abs.Length ? pad.Abs[code] : default;
            short Stick(bool invert)
            {
                if (!r.Valid) return 0;
                double c = (r.Min + r.Max) / 2.0, half = (r.Max - r.Min) / 2.0;
                double v = (value - c) / half;
                if (invert) v = -v;
                return (short)Math.Max(-32768, Math.Min(32767, Math.Round(v * 32767)));
            }
            byte Trigger() => r.Valid ? (byte)Math.Max(0, Math.Min(255, (value - r.Min) * 255L / (r.Max - r.Min))) : (byte)0;

            switch (code)
            {
                case 0: s.LeftStickX = Stick(false); break;
                case 1: s.LeftStickY = Stick(true); break;
                case 2: if (pad.RightStickOnZ) s.RightStickX = Stick(false); else s.LeftTrigger = Trigger(); break;
                case 5: if (pad.RightStickOnZ) s.RightStickY = Stick(true); else s.RightTrigger = Trigger(); break;
                case 3: s.RightStickX = Stick(false); break;
                case 4: s.RightStickY = Stick(true); break;
                case 10: s.LeftTrigger = Trigger(); break;    // ABS_BRAKE
                case 9: s.RightTrigger = Trigger(); break;    // ABS_GAS
                case 0x10:
                    s.Buttons &= ~(GamepadButtons.Left | GamepadButtons.Right);
                    if (value < 0) s.Buttons |= GamepadButtons.Left; else if (value > 0) s.Buttons |= GamepadButtons.Right;
                    break;
                case 0x11:
                    s.Buttons &= ~(GamepadButtons.Up | GamepadButtons.Down);
                    if (value < 0) s.Buttons |= GamepadButtons.Up; else if (value > 0) s.Buttons |= GamepadButtons.Down;
                    break;
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread?.Join(1000);
        }

        struct AbsRange { public int Min, Max; public bool Valid; }

        sealed class Pad
        {
            public int Fd, Number;
            public string Path, Name;
            public ushort Vendor, Product;
            public bool RightStickOnZ, AnalogTriggers, Positional, Virtual, ForceFeedback, Writable, RumbleFailed;
            public bool Grabbed, GrabFailed, GrabLogged;
            public int EffectId = -1;
            public readonly AbsRange[] Abs = new AbsRange[0x40];
            public GamepadState State, Sent;
        }
    }

    /// <summary>Sunshine's controller types (LI_CTYPE_*).</summary>
    public enum ControllerType : byte { Unknown = 0, Xbox = 1, PlayStation = 2, Nintendo = 3 }

    public struct PadInfo
    {
        public ControllerType Type;
        public bool AnalogTriggers, Rumble;
    }

    static unsafe class Libc
    {
        const string LibcName = "libc.so.6";   // glibc; a bare "libc" may resolve to the linker script libc.so
        public const int O_RDONLY = 0, O_RDWR = 2, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;
        public const short POLLIN = 1, POLLERR = 8, POLLHUP = 0x10, POLLNVAL = 0x20;
        public const int EAGAIN = 11;

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd { public int fd; public short events; public short revents; }

        [DllImport(LibcName, SetLastError = true)] public static extern int open(string path, int flags);
        [DllImport(LibcName, SetLastError = true)] public static extern int close(int fd);
        [DllImport(LibcName, SetLastError = true)] static extern nint read(int fd, byte* buffer, nint count);
        [DllImport(LibcName, SetLastError = true)] static extern nint write(int fd, byte* buffer, nint count);

        /// <summary>sizeof(struct ff_effect): its union holds a pointer, so 44 bytes on 32-bit ARM and 48 on 64-bit.</summary>
        public static int FfEffectSize => IntPtr.Size == 8 ? 48 : 44;
        public static nuint EVIOCSFF => Ioc(1, 0x80, (uint)FfEffectSize);
        public static nuint EVIOCGRAB => Ioc(1, 0x90, 4);

        /// <summary>Writes one struct input_event (time left zero) to an evdev node.</summary>
        public static long WriteEvent(int fd, ushort type, ushort code, int value)
        {
            int size = IntPtr.Size == 8 ? 24 : 16;
            byte* e = stackalloc byte[24];
            for (int i = 0; i < 24; i++) e[i] = 0;
            *(ushort*)(e + size - 8) = type;
            *(ushort*)(e + size - 6) = code;
            *(int*)(e + size - 4) = value;
            return write(fd, e, size);
        }
        [DllImport(LibcName, SetLastError = true)] public static extern int ioctl(int fd, nuint request, void* arg);
        [DllImport(LibcName, SetLastError = true)] public static extern int poll([In, Out] PollFd[] fds, uint count, int timeoutMs);

        public static long Read(int fd, byte[] buffer)
        {
            fixed (byte* p = buffer) return read(fd, p, buffer.Length);
        }

        // _IOC(dir, type, nr, size) of the generic layout: dir << 30 | size << 16 | type << 8 | nr; 'E' is evdev.
        static nuint Ioc(uint dir, uint nr, uint size) => (nuint)((dir << 30) | (size << 16) | (0x45u << 8) | nr);
        public static nuint EVIOCGNAME(int length) => Ioc(2, 0x06, (uint)length);
        public static nuint EVIOCGID => Ioc(2, 0x02, 8);
        public static nuint EVIOCGBIT(int type, int length) => Ioc(2, (uint)(0x20 + type), (uint)length);
        public static nuint EVIOCGABS(int axis) => Ioc(2, (uint)(0x40 + axis), 24);
    }
}
