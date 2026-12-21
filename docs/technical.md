# How Vibelight works

Notes for contributors and the curious. The user-facing overview is in the [README](../README.md).

## Video

- **Queue and feeder.** The engine hands over complete frames, and they wait in a short queue. A single thread makes
  every call into the player, because calling `libesplusplayer` from several threads risks native aborts.
- **Starting on an IDR.** The first frame is always an IDR, and so is the first one after any drop. While it waits for
  one, the app asks the host for an IDR, at most once every 500 ms.
- **Low-latency mode (default).** Before `prepare`, `esplusplayer_set_low_latency_mode` is called with
  Video | DisableSync | DisablePreroll (`0x310`). If "Skip picture processing" is on, DisableVideoQuality (`0x1000`)
  is added. With player game mode on, the app asks for `0x2311`: the game mode bit, `0x2000`, can't be combined with
  `0x1000`. If the TV refuses a combination, the next one is tried without DisablePreroll. The flag values come from
  the TV's own `Tizen.TV.Multimedia.ESPlayer.dll`.
  - With no sync clock, the TV shows each frame as soon as it is decoded. The PTS is the frame's arrival time.
  - With DisablePreroll, `ready_to_prepare` never arrives, so the feeder starts sending as soon as `prepare_async`
    completes.
  - The player delay is measured as the last frame's arrival time minus `esplusplayer_get_playing_time`. The player is
    read only when its queue is empty, so a read never holds a frame back.
- **Synced mode** (low latency off). Until the player starts, the PTS is the arrival time. After that it is the playing
  time plus the target lead ("Video buffer"), so the delay stays at that margin even if the stream pauses (Sunshine
  sends no frames while the picture doesn't change).
- **Decoder headroom.** The player is prepared for at least 1920×1080. If the PC sends another size than the one asked
  for, as when resuming an app started at another resolution, it still decodes. The log then says
  `player: the host sends WxH, WxH was asked`. Preparing H.264 for 3840×2160 fails on the test TV, and AV1 4K at 90 or
  120 fps is refused at `prepare` (the TV decodes a 4K frame in about 15 ms).
- **AV1.** It is asked for with `bitStreamFormat 2` when the host offers `AV1/90000` in its DESCRIBE, which Sunshine
  does only when its encoder can. AV1 has no start codes, and the decoder rejects the zero padding of the last packet,
  so that packet is cut to the `lastPayloadLen` of Sunshine's short header. Key frames are recognised from the same
  header.
- **H.264 SPS.** When the SPS has no `bitstream_restriction`, one is added with `max_num_reorder_frames = 0`, so the
  decoder never holds frames for a possible reorder. NVENC already sends it; other encoders don't always.
- **HDR.** `hdrMode` and `dynamicRangeMode=1` on launch. The SDR/HDR switch comes from the control stream.
- **Memory.** A 4K frame is about 150 KB. Allocating one per frame filled the large object heap, and the TV's
  non-concurrent GC (`Batch` latency mode) then stopped every thread for 20–75 ms every few seconds. Frames now come
  from `ArrayPool` and go back after `submit_packet`, which copies them. The sockets use `Receive` instead of
  `ReceiveFrom`, which allocated two objects per packet.
- **TV game mode.** It is asked for in two ways: with the manifest metadata
  `http://samsung.com/tv/metadata/use.game.mode`, and with `avoc_set_game_mode(1, 1)` when a stream starts.
  `(1, 0)` and then `(0, 0)` restore it when the stream ends.

## Audio

- Opus is decoded by the TV's `/usr/lib/libopus.so.0` (1.3.1): 0.16 ms per 5 ms packet, with no garbage.
  [Concentus](https://github.com/lostromb/concentus) is the fallback where there is no system library (Windows, for
  the CLI). It takes 0.46 ms per packet and up to 200 ms on the first packets, while the JIT compiles it.
- **Through the player** (default with game mode): PCM S16LE goes to the player's low-latency sink. Never call
  `esplusplayer_get_low_latency_pcm_*`: on the test TV it throws `std::bad_optional_access` inside the
  trackrenderer, and that aborts the app.
- **Through the system mixer**: `AudioQueue` lets the queue grow up to 200 ms. Every 200 ms, it drops in one go
  whatever has stayed queued for the whole window, so jitter doesn't turn into a click per packet.

## Gamepads

`gamepad-service`, the TV's gamepad service, delivers every pad twice at once:

- as a "Virtual Gamepad" evdev node (`a5a5:5a5a`), with no D-pad and digital triggers;
- as arrow keys, which come from the D-pad and also from the left stick.

`PadRouter` sorts this out:

- When a physical pad can be read through evdev (a USB pad or receiver that isn't the TV's mirror), that pad is
  used, and the virtual mirrors and the arrow keys are ignored.
- When there are only mirrors, the arrows become the D-pad of the last pad used, unless its left stick is tilted: then
  they are the stick's echo, and are ignored.
- A pad takes a slot on the PC the first time a button is pressed, not when it connects, so mirrors don't create ghost
  controllers.
- While the stream is in front, pads read directly are grabbed (`EVIOCGRAB`), so the TV doesn't act on them too
  (Guide opening the TV menu, the right stick changing the volume). They are released in menus and in the text box.
- Rumble goes out through `EV_FF` when the pad has it; the log says which pads do. Sony pads are announced to the host
  as PlayStation controllers.

## Mouse and keyboard

- **Gamepad as mouse** follows Moonlight's emulation (moonlight-qt, and the bridge in Sunshine-Web-RTC):
  - Holding Start for 750 ms and letting go switches modes. It can also be switched from the stream menu.
  - The stick pushed further moves the pointer with Moonlight's curve, `(stick × 4)³` pixels every 50 ms minus 2. Here
    it is spread over 8 ms steps and scaled by the stream height / 1080.
  - A, B and X are the left, right and middle buttons; LB and RB are back and forward. The D-pad scrolls (horizontally
    only with Sunshine-based hosts). Back is Escape and Y opens the text box.
  - "Scroll with a stick" (as in Artemis): one stick scrolls, with the same curve without the dead zone; the other one
    moves the pointer.
- **Stick dead zone**: radial and rescaled, so past the zone the stick still reaches its full range.
- **A mouse on the TV.** In "Games" mode, the pointer is held and relative, unaccelerated movement is sent. This uses
  `Window.PointerConstraintsLock`, `CursorVisibleSet` and `MouseRelativeEvent` of Tizen 9's NUI, called through
  reflection because the API 8 reference assemblies don't have them (`Input/PointerLock.cs`). In "Desktop" mode, or on
  TVs without that API, the absolute position is sent.
- **Keyboard**: keys are sent as they are. The Moonlight shortcuts with Ctrl+Alt+Shift: Q ends the stream, S steps
  the statistics (off, compact, detailed), Z lets go of the mouse or holds it again, and M switches the mouse between Games and Desktop.
- **Text**: the TV's on-screen keyboard types in a text box over the stream. Changes go to the PC as they happen: new
  characters as text, deleted ones as Backspace.

## Hosts: Sunshine, Apollo and Vibepollo

- The standard Moonlight requests go to every host: `serverinfo`, `applist`, `launch`/`resume`/`cancel`, RTSP and the
  encrypted control stream. Sunshine's extra packets (horizontal scroll, controller arrival) go to any host that
  reports a Sunshine version (`7.1.431.-1`), as Apollo and Vibepollo do.
- **Apollo and Vibepollo permissions.** They report the client's permissions in `serverinfo` (`<Permission>`, over
  HTTPS only). A newly paired client can only list and view. The app warns in the app list when it can't launch, and
  at stream start it names the inputs the PC won't take (`session: Apollo/Vibepollo permissions 0x…` in the log).
- **Apps by UUID.** Apollo and Vibepollo give each app a UUID. It is sent with `launch` (`appuuid`, as Artemis does),
  and favorites, hidden apps and box art are keyed by it. With Sunshine, the app id is used.
- **IPv6.** Hosts listen on IPv4 only by default (Sunshine: Network › Address Family › IPv4+IPv6). A link-local
  address (`fe80::`) needs the TV's interface: hosts are saved without it, and `LocalNetwork` adds the interface that
  is up with an IPv4 address too (wlan0 or eth0) when connecting. It stays out of the Host header (.NET 6 would send
  `[fe80::1%3]`) and of the RTSP texts; RTSP connects to the address the client reached the host at and takes only the
  port from the session URL, as moonlight-common-c does.
- **Titles.** With "legacy ordering", Apollo and Vibepollo put zero-width characters (U+200B/U+200C) before titles to
  make clients sort them; the app strips them.
- **Host-specific options** are off by default and labeled with the hosts that support them. Other hosts ignore them
  or say no:
  - *Live bitrate (Vibepollo)*: `/bitrate?bitrate=N` changes a running stream's bitrate, if `/api/abr/capabilities`
    reports `runtime_bitrate`.
  - *Adaptive bitrate (Vibepollo)*: evaluated every 3 s. The bitrate drops to 70 % at 15 % frames lost, or at 5 % twice
    in a row, and goes back up by 15 % (at least 2 Mbps) after 12 s at 1 % or less. It never goes above the chosen
    bitrate, nor below a quarter of it or 3 Mbps, and waits 6 s after each change.
  - *Virtual display (Apollo, Vibepollo)*: `virtualDisplay=1/0`.
  - *Render scale (Apollo, Vibepollo)*: `scaleFactor`, the virtual display's size in percent of the stream's.
  - *Continuous audio (Vibepollo, OpenStreamMS)*: `continuousAudio=1`, silence instead of gaps. Apollo doesn't have it.

## Latency, statistics and new versions

- **Latency from the PC to the screen** (`App.Latency.cs`), as the Moonlight WebRTC client shows it: the host's
  capture-to-encode time (Sunshine and its forks stamp it in each frame header, smoothed over the last few dozen frames;
  other hosts send 0 and it shows as "-"), half the control round trip, and the TV's part: with low latency mode, how
  long ago the frame on screen arrived (`PlayerDelayMs`, decode included); without it, the frame's age at submit plus the
  buffer. What the PC does between encoding and sending, and the panel, are not measured, so the real total is a little
  higher. Compact statistics show the frames received per second (over at least a second) and that total; the
  detailed ones add a line with each part, and the log line every 5 s ends with it.
- **New-version notice** (`App.Update.cs`): 10 s after the app opens, at most once a day (`data/update-check.txt`), it
  reads `api.github.com/repos/OpenstreamCo/Vibelight-for-Tizen/releases`, leaves out drafts and pre-releases, and
  compares the newest tag with this build's version. The project copies `tizen-manifest.xml`'s version into the
  assembly version (`VersionFromManifest` in `Moonlight.Tpk.csproj`), so there is a single place to change it.

## Interface language

- `I18n.cs` looks up `T("English text")` in `i18n/<language>.json`, embedded in the assembly as `i18n.<language>.json`.
- The language comes from `Tizen.System.SystemSettings.LocaleLanguage` (for example `es_ES`). `es_ES` tries `es-ES`
  and then `es`. The app follows the TV when its language changes, unless one is chosen in Settings > Interface.
- A language without a file, and a text missing from one, show in English. `pt.json` is Brazilian Portuguese and also
  serves `pt_PT`. `zh.json` is Simplified Chinese and `zh-TW.json` Traditional (the TV has the SamsungOneUISCN and
  SamsungOneUITCN fonts); `zh_HK` and `zh_MO` read `zh-TW` (aliases in `I18n.cs`).
- Tile labels too wide for their tile get smaller text, down to 20 px, instead of ending in "…" (`Kit.FitWidth`).
- Lists joined in a sentence use `T(", ")` as the separator (`、` in Chinese).
- The log, the detailed statistics overlay and the input test diagnostics stay in English. Messages that end a
  stream are logged in English and shown translated.
- `tools/i18n_check.py` checks every language against the code. `MOONLIGHT_LANG=es` forces a language when testing
  over SSH.

## Testing over SSH

The app has test modes for running it over SSH, with nobody holding the remote. They are switched on by environment
variables that the installed app never gets:

- `MOONLIGHT_AUTOTEST="address:port|app|seconds|k=v,k=v;…"`: one stream per group of settings (the keys of
  `settings.txt`). Then it disconnects, quits the app on the PC and exits.
- `MOONLIGHT_REPLAY="seconds|file,width,height,fps[,k=v…];…"`: plays a recorded file through the live player, at its
  frame rate and with real arrival times. The file can be H.264 Annex B with an AUD before each frame, HEVC (`.h265`)
  or AV1 (`.obu`, as written by `ffmpeg -f obu`). Every 5 s it logs the delay, the lead and the drops. It measures the
  player without a PC.
- `MOONLIGHT_KEYS="ms:Key;…;ms:exit"`: presses keys in the menus (`Up`, `Return`, `XF86Back`…) to walk through the
  screens, for screenshots.
- `MOONLIGHT_DATA` changes the data folder (identity, PCs, settings and log), so tests don't touch the installed app's
  data.

For diagnostics without SSH, the **Input test** screen shows which keys and pads arrive, and why an
`/dev/input/event*` can't be opened. The **Log** screen shows the last lines of the log.

## NUI compatibility

The app is compiled against the Tizen.NET API 8 reference assemblies, but runs on the TV's own Tizen.NUI. In Tizen 9,
`View.CornerRadius` is a `Vector4` and the `Shadow` constructor changed, so a direct call fails with
`MissingMethodException`. Rounded corners and shadows go through `Ui/Compat.cs`, which uses reflection. Text rule: a
single-line `TextLabel` with ellipsis needs a box at least 1.45 times its pixel size tall, or NUI draws only "…".

## Later

Seen in other clients and noted for future versions:

- Putting the PC to sleep from the TV (Vibepollo's `power-actions/v1`). With Wake-on-LAN, that would mean switching
  the PC on and off from the couch.
- Clipboard with Vibepollo/Apollo (`/actions/clipboard`), and their server commands (control packet `0x3000`).
- Custom resolution and frame rate; fit, fill or stretch for 16:10 and 21:9 PCs.
- Finding PCs by scanning the subnet over HTTP, adding them by name, full-range colour, an audio jitter
  buffer, 5.1/7.1 sound and Smart Hub Preview.
- More translations (Turkish, Dutch…; Arabic and Hebrew need the layout mirrored).
