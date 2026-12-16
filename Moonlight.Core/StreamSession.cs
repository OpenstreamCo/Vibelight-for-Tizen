using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core.Audio;
using Moonlight.Core.Control;
using Moonlight.Core.Http;
using Moonlight.Core.Input;
using Moonlight.Core.Rtsp;
using Moonlight.Core.Video;

namespace Moonlight.Core
{
    /// <summary>
    /// One streaming session: launch or resume the app, RTSP handshake, control stream, video, audio and input.
    /// The start order follows moonlight-common-c's Connection.c (control, then video, then audio, then input).
    /// </summary>
    public sealed class StreamSession : IDisposable
    {
        readonly NvHttp _http;
        readonly StreamConfig _config;
        ControlStream _control;
        VideoStream _video;
        AudioStream _audio;
        Timer _watchdog;
        int _ended;
        readonly GamepadState[] _lastPad = new GamepadState[16];
        int _activeGamepads;

        public RtspSession Rtsp { get; private set; }
        public VideoStats VideoStats => _video?.Stats;
        public AudioStats AudioStats => _audio?.Stats;
        public int ControlRttMs => _control?.RoundTripTimeMs ?? 0;
        public StreamConfig Config => _config;
        /// <summary>Sunshine (or a fork) is on the other side: it takes its own packets, such as horizontal scroll.</summary>
        public bool HostIsSunshine { get; private set; }

        public event Action<VideoFrame> FrameReady;
        public event Action<short[], int> AudioSamples;
        public event Action<int, ushort, ushort> Rumble;
        /// <summary>The host's HDR state: true while it sends HDR10 (its display is in HDR mode).</summary>
        public event Action<bool> HdrChanged;
        public bool HdrActive { get; private set; }
        /// <summary>Raised once when the session ends for any reason other than Stop().</summary>
        public event Action<string> Ended;
        /// <summary>Lets the video player ask for an IDR (e.g. after its decoder reset).</summary>
        public void RequestIdrFrame() => _control?.RequestIdrFrame();
        public bool FecValidation { get; set; }
        public int DropPercent { get; set; }

        public StreamSession(NvHttp http, StreamConfig config)
        {
            _http = http;
            _config = config;
        }

        /// <summary>Apollo/Vibepollo: this client's permissions on the host (null on other hosts). See ServerInfo.Permission.</summary>
        public ServerInfo HostInfo { get; private set; }

        public async Task StartAsync(int appId, CancellationToken ct, string appUuid = null)
        {
            var info = await _http.GetServerInfoAsync(ct).ConfigureAwait(false);
            if (!info.Paired) throw new GameStreamException(401, "Not paired with this host");
            HostIsSunshine = info.IsSunshine;
            HostInfo = info;
            bool resume = info.CurrentGame != 0;
            if (resume && info.CurrentGame != appId)
            {
                Log.Info($"session: app {info.CurrentGame} is running; quitting it first");
                await _http.CancelAsync(ct).ConfigureAwait(false);
                resume = false;
            }
            if (_config.Hdr)
            {
                // SCM_HEVC_MAIN10 0x200, SCM_AV1_MAIN10 0x20000 (Sunshine's ServerCodecModeSupport).
                int need = _config.Codec == VideoCodec.Av1 ? 0x20000 : _config.Codec == VideoCodec.Hevc ? 0x200 : 0;
                if (need == 0 || (info.ServerCodecModeSupport & need) == 0)
                {
                    Log.Info($"session: HDR off: {(need == 0 ? "H.264 has no 10-bit mode" : $"the host has no 10-bit {_config.Codec} (codec modes 0x{info.ServerCodecModeSupport:x})")}");
                    _config.Hdr = false;
                }
            }
            Log.Info($"session: {(resume ? "resuming" : "launching")} app {appId} at {_config.Width}x{_config.Height}@{_config.Fps}, {_config.BitrateKbps} kbps, {_config.Codec}{(_config.Hdr ? " 10-bit HDR" : "")}");
            if (info.Permission.HasValue)
                Log.Info($"session: {info.HostKind} permissions 0x{info.Permission.Value:x}{(info.MissingInputs() is string m ? " (no " + m + ")" : "")}");
            string url = await _http.LaunchAsync(appId, _config, resume, ct, appUuid).ConfigureAwait(false);
            Log.Info("session: RTSP URL " + url);

            IPAddress address = await ResolveAsync(_http.Address, ct).ConfigureAwait(false);
            var rtsp = new RtspClient(url, address.ToString());
            Rtsp = await rtsp.HandshakeAsync(_config, ct).ConfigureAwait(false);
            Log.Info($"session: ports audio {Rtsp.AudioPort}, video {Rtsp.VideoPort}, control {Rtsp.ControlPort}; encryption {Rtsp.EncryptionEnabled}");
            Log.Info("session: reference frame invalidation " + (Rtsp.ReferenceFrameInvalidation ? "on" :
                !Rtsp.HostSupportsRfi ? "off (the host doesn't offer it; a lost frame waits for an IDR)" : "off (turned off in the settings)"));

            _control = new ControlStream(_config.RemoteInputAesKey, (Rtsp.EncryptionEnabled & RtspClient.SsEncControlV2) != 0);
            _control.Rumble += (n, lo, hi) => Rumble?.Invoke(n, lo, hi);
            _control.HdrChanged += on =>
            {
                if (on != HdrActive) Log.Info("session: the host's HDR is " + (on ? "on" : "off"));
                HdrActive = on;
                HdrChanged?.Invoke(on);
            };
            _control.Terminated += code => End(code == 0x80030023 ? "the host ended the session" : $"the host ended the session (0x{code:x8})");
            _control.ConnectionLost += reason => End("control connection lost: " + reason);
            await _control.StartAsync(new IPEndPoint(address, Rtsp.ControlPort), Rtsp.ControlConnectData, ct).ConfigureAwait(false);

            _video = new VideoStream(new IPEndPoint(address, Rtsp.VideoPort), Rtsp.VideoPingPayload, _config.PacketSize, _config.Codec)
            {
                FecValidation = FecValidation,
                DropPercent = DropPercent,
                ReferenceFrameInvalidation = Rtsp.ReferenceFrameInvalidation,
            };
            _video.FrameReady += f => FrameReady?.Invoke(f);
            _video.IdrNeeded += () => _control?.RequestIdrFrame();
            _video.InvalidateReferenceFrames += (first, last) => _control?.InvalidateReferenceFrames(first, last);
            _video.Start();

            _audio = new AudioStream(new IPEndPoint(address, Rtsp.AudioPort), Rtsp.AudioPingPayload);
            _audio.Samples += (pcm, n) => AudioSamples?.Invoke(pcm, n);
            _audio.Start();

            // Wiggle the mouse to wake the host's display, as Moonlight does.
            SendMouseMove(1, 1);
            SendMouseMove(-1, -1);

            long started = Clock.Milliseconds;
            _watchdog = new Timer(_ =>
            {
                long last = _video.LastPacketTimeMs;
                long now = Clock.Milliseconds;
                if (last == 0 ? now - started > 10000 : now - last > 10000)
                    End(last == 0 ? "no video received from the host" : "video stopped arriving");
            }, null, 1000, 1000);
        }

        static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
        {
            // A link-local IPv6 address gets the TV's interface (fe80::1%3): the UDP streams need it as well.
            if (IPAddress.TryParse(LocalNetwork.WithScope(host.Trim('[', ']')), out var ip)) return ip;
            var all = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all.First();
        }

        void End(string reason)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            Log.Info("session: ended: " + reason);
            Teardown();
            Ended?.Invoke(reason);
        }

        void Teardown()
        {
            _watchdog?.Dispose();
            _watchdog = null;
            try { _control?.Stop(); } catch { }
            _video?.Dispose();
            _audio?.Dispose();
            _control?.Dispose();
        }

        /// <summary>Stops streaming; with quitApp the host also closes the app (/cancel).</summary>
        public async Task StopAsync(bool quitApp)
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) Teardown();
            if (quitApp)
            {
                try { await _http.CancelAsync().ConfigureAwait(false); }
                catch (Exception e) { Log.Warn("session: cancel failed: " + e.Message); }
            }
        }

        // Input

        /// <summary>
        /// Watch only (moonlight-tv's view-only mode): no keyboard, mouse or gamepad input reaches the host, for watching
        /// someone play on the PC.
        /// </summary>
        public bool ViewOnly { get; set; }

        void Input(ReadOnlySpan<byte> packet, byte channel)
        {
            if (!ViewOnly) _control?.SendInput(packet, channel);
        }

        public void SendKeyboard(short virtualKey, bool down, KeyModifiers modifiers = KeyModifiers.None) =>
            Input(InputPackets.Keyboard(virtualKey, down, modifiers), ControlStream.ChannelKeyboard);

        public void SendMouseMove(short dx, short dy) =>
            Input(InputPackets.MouseMove(dx, dy), ControlStream.ChannelMouse);

        public void SendMousePosition(short x, short y, short width, short height) =>
            Input(InputPackets.MousePosition(x, y, width, height), ControlStream.ChannelMouse);

        public void SendMouseButton(MouseButton button, bool down) =>
            Input(InputPackets.MouseButtonEvent(button, down), ControlStream.ChannelMouse);

        public void SendScroll(short amount) =>
            Input(InputPackets.Scroll(amount), ControlStream.ChannelMouse);

        /// <summary>Horizontal scroll (120 = one notch, positive to the right). Only Sunshine knows the packet.</summary>
        public void SendHScroll(short amount)
        {
            if (HostIsSunshine) Input(InputPackets.HScroll(amount), ControlStream.ChannelMouse);
        }

        public void SendText(string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            for (int i = 0; i < bytes.Length; i += 32)
                Input(InputPackets.Utf8Text(bytes.AsSpan(i, Math.Min(32, bytes.Length - i))), ControlStream.ChannelKeyboard);
        }

        /// <summary>
        /// Announces a gamepad so the host emulates the right one: its type (Xbox or PlayStation for "auto" hosts) and
        /// what it can do (LI_CCAP_ANALOG_TRIGGERS 0x01, LI_CCAP_RUMBLE 0x02).
        /// </summary>
        public void GamepadArrived(int number, ControllerType type = ControllerType.Xbox, bool rumble = true)
        {
            _activeGamepads |= 1 << number;
            var all = GamepadButtons.A | GamepadButtons.B | GamepadButtons.X | GamepadButtons.Y | GamepadButtons.Up | GamepadButtons.Down |
                      GamepadButtons.Left | GamepadButtons.Right | GamepadButtons.LeftBumper | GamepadButtons.RightBumper |
                      GamepadButtons.Start | GamepadButtons.Back | GamepadButtons.LeftStick | GamepadButtons.RightStick | GamepadButtons.Guide;
            Input(InputPackets.ControllerArrival(number, (byte)type, (ushort)(0x01 | (rumble ? 0x02 : 0)), all), ControlStream.ChannelGeneric);
            SendGamepad(number, default, force: true);
        }

        public void GamepadRemoved(int number)
        {
            _activeGamepads &= ~(1 << number);
            SendGamepad(number, default, force: true);
        }

        public void SendGamepad(int number, GamepadState state, bool force = false)
        {
            if (number < 0 || number >= 16) return;
            if (!force && _lastPad[number].Equals(state)) return;
            _lastPad[number] = state;
            int mask = _activeGamepads == 0 ? 1 : _activeGamepads;
            Input(InputPackets.MultiController(number, mask, state), (byte)(ControlStream.ChannelGamepadBase + number));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) Teardown();
        }
    }
}
