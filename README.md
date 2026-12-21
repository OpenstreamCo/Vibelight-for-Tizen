<p align="center">
  <img src="art/vibelight-icon.svg" width="160" alt="Vibelight">
</p>

<h1 align="center">Vibelight for Tizen</h1>

<p align="center">
  <b>A native Moonlight client for Samsung TVs, written from scratch for low latency.</b><br>
  Stream games and your desktop from Sunshine, Apollo or Vibepollo to a Samsung TV, with the video going straight
  into the TV's own hardware player.
</p>

<p align="center">
  <a href="https://github.com/OpenstreamCo/Vibelight-for-Tizen/actions/workflows/vibelight-build.yml"><img alt="Build and release" src="https://github.com/OpenstreamCo/Vibelight-for-Tizen/actions/workflows/vibelight-build.yml/badge.svg"></a>
  <a href="https://github.com/OpenstreamCo/Vibelight-for-Tizen/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/OpenstreamCo/Vibelight-for-Tizen?include_prereleases"></a>
  <a href="LICENSE"><img alt="License: GPLv3" src="https://img.shields.io/badge/license-GPLv3-blue"></a>
  <img alt="Samsung Tizen 7+" src="https://img.shields.io/badge/Samsung%20Tizen-7%2B-1428a0">
  <img alt=".NET 6" src="https://img.shields.io/badge/.NET-6-512bd4">
  <img alt="H.264 · HEVC · AV1 · HDR10" src="https://img.shields.io/badge/H.264%20·%20HEVC%20·%20AV1-HDR10-ff2f86">
</p>

![Vibelight's home screen on a Samsung TV: a PC found on the network, adding one by its address, and the main actions](docs/images/home.png)

---

## Why Vibelight

The other Moonlight clients for Samsung TVs are web apps, at least in part: their interface, or their whole engine in
WebAssembly. Vibelight is native from top to bottom, with nothing in the way between the network and the screen:

- **No browser and no WebAssembly.** The GameStream engine and the interface are C# running on the TV's own .NET
  runtime. It installs as a regular `.tpk` app.
- **Video goes straight to Samsung's hardware player.** Frames are handed to `libesplusplayer`, the TV's
  elementary-stream player, in its low-latency mode: no A/V sync clock and no preroll, so each frame is shown as soon as
  it is decoded. On top of that, the player's own **game mode** (its cloud-gaming path) and the TV's **game picture
  mode** are switched on.
- **Built for a TV's small CPU.** Frame buffers are pooled, so the garbage collector doesn't stall a 4K stream (1 full
  collection in 30 s at 70 Mbps, down from 63). Opus audio goes through the TV's system `libopus`, and the sound can go through the video player's
  low-latency output.
- **Measured on a real TV, not guessed.** Every number below comes from the app's own logs on a Samsung TV.

## Performance

Measured on a Samsung TV with Tizen 9 (armv7l), with the TV's player in low-latency mode.

| What | Result |
|---|---|
| **Player delay**, 1080p60 H.264 | **10–18 ms** |
| **Player delay**, 1080p60 AV1 | **11–17 ms** |
| **Player delay**, 4K60 HEVC and AV1 (SDR and 10-bit HDR), player game mode | **28–30 ms**, decoding in 11–15 ms |
| Real stream, AV1 4K60 at 60 Mbps, TV on Wi-Fi | 20–40 ms player delay, **0 frames lost**, no audio gaps |
| Real stream, AV1 4K60 at 80 Mbps, 16 minutes | 59.8 fps median, **0 frames lost** |
| Stream start (player ready) | 50–110 ms (the first stream after opening the app: 0.4–0.9 s) |
| HEVC stream with 5 % packet loss simulated | 0 frames lost (error correction recovered them all, no IDR asked), engine under half a CPU core |
| Opus decoding | 0.16 ms per packet (TV's system `libopus`) |
| Full garbage collections at 70 Mbps | 1 in 30 s (63 before frame pooling) |

**Player delay** is the time from a frame fully arriving at the TV to the TV's player showing it (the frame's arrival
time minus the player's playing time). It leaves out the PC (capture and encoding: 4–10 ms on the test PC) and the
network. Before the low-latency mode, the same player kept a 60 ms buffer and took 575 ms to start. Glass-to-glass
latency has not been measured yet.

## How it compares

Taken from each project's README and wiki on 2026-12-06. Anything they don't state is marked as not stated.

| | **Vibelight** | [moonlight-tizen](https://github.com/brightcraft/moonlight-tizen) (brightcraft) | [moonlight-tizen50](https://github.com/WMP/moonlight-tizen50) (WMP) |
|---|---|---|---|
| App | Native: engine and interface in .NET (`.tpk`) | Web app; engine in WebAssembly | Native engine (`.tpk`) with a web interface (`.wgt`) |
| Video path | `libesplusplayer`, low-latency mode (no sync, no preroll) + player game mode | Tizen WASM player | `libesplusplayer` |
| Codecs | H.264, HEVC, AV1 | H.264, HEVC, AV1 | H.264, HEVC (no AV1) |
| HDR | HDR10 (HEVC, AV1) | HDR10 | untested |
| Resolution and fps | 4K60 (tested with AV1 at up to 80 Mbps); 90/120 fps at 1440p and 1080p (untested) | up to 4K60; above 60 fps experimental | 1080p60 verified, 4K works; up to 60 fps |
| Published latency figures | yes (above) | not stated | not stated |
| TVs | Tizen 7 and newer | Tizen 5.5 and newer | Tizen 4.0–5.5 |

On an older TV (Tizen 4 to 6.5), use one of the others. They are good projects, and several ideas in
Vibelight come from them (see [Credits](#credits)).

## Features

![Vibelight's settings on a Samsung TV, with the help for each option on the right](docs/images/settings.png)

**Streaming**
- H.264, HEVC and AV1, HDR10 (10-bit, with HEVC or AV1), 720p to 4K, 30 to 120 fps (144, 165 and 240 with
  **Unlock all frame rates**, experimental and untested), bitrate up to 150 Mbps, or Auto.
- Reed-Solomon forward error correction, plus an IDR request when a frame can't be recovered.
- Resolution, frame rate, bitrate, codec and HDR can be changed from the stream menu: the stream restarts in place,
  without leaving the app.
- Reconnects by itself when the connection drops.
- Statistics over the video, compact (the frame rate and the latency from the PC to the screen) or detailed (also each
  part of that latency: the PC, the network, the TV), a warning when the connection loses frames, and a summary when
  the stream ends.

**Latency**
- The player's low-latency mode, the player's game mode and the TV's game picture mode, each with its own setting.
- Option to skip the TV's picture processing.
- Sound through the video player's low-latency output, or through the system mixer.
- H.264 decoding without reordering (the SPS fix), so the decoder never holds frames back.

**Gamepads, keyboard and mouse**
- Gamepads are read directly from evdev, USB and 2.4 GHz receivers included. The TV's mirrored copies are ignored, so
  the D-pad and the sticks never get mixed up. The TV doesn't act on the pads while you play (no volume changes and no
  TV menu).
- Rumble, swapping A/B and X/Y (Nintendo layout), and a radial stick dead zone.
- Gamepad as mouse: hold Start, using Moonlight's pointer curve. A stick can be set to scroll, as in Artemis.
- USB keyboard and mouse. The mouse sends relative movement for games (pointer lock), or the pointer's position for
  the desktop.
- Typing with the TV's on-screen keyboard, the Moonlight keyboard shortcuts (Ctrl+Alt+Shift+Q/S/Z/M) and a view-only
  mode.

**PCs and apps**
- Finds PCs on the network (mDNS), adds them by IP address (IPv4 or IPv6, in boxes made for the remote), and pairs
  them with a PIN. A saved PC's address and port can be changed when it moves, without pairing it again.
- Wake-on-LAN: it keeps sending the packet and waits up to 2 minutes, and a PC can be woken automatically when opened.
- Box art, favorite and hidden apps, app order, and resuming or quitting the running app.
- Says when a new version is out (Settings: Check for new versions; it reads GitHub's release list once a day).
- Works with **Sunshine, Apollo and Vibepollo**. It reads Apollo and Vibepollo's per-client permissions and says what
  to allow, instead of failing silently.
- Optional features that only some hosts have are off by default and labeled in the settings: live and adaptive
  bitrate (Vibepollo), virtual display and render scale (Apollo, Vibepollo), and continuous audio (Vibepollo,
  OpenStreamMS).

**Interface**
- Made for the remote. Every setting has a help panel.
- **In the TV's language**: the language is picked up automatically from the TV, and can also be chosen in the
  settings. Available in English, Spanish, French, German, Italian, Portuguese (Brazilian), Polish, Russian, Ukrainian,
  Korean and Chinese (Simplified and Traditional); any other language shows in English.
- Input test and log screens for troubleshooting without a PC.

## Requirements

- A Samsung TV with **Tizen 7 or newer**. The app runs on the TV's .NET 6+ runtime and uses the current
  `libesplusplayer` API. It compares its structures with the TV's library at start, and refuses to play rather than
  crash if they differ.
- A PC running [Sunshine](https://github.com/LizardByte/Sunshine), [Apollo](https://github.com/ClassicOldSong/Apollo)
  or [Vibepollo](https://github.com/Nonary/Vibepollo).
- For 4K, a wired network on the PC side. AV1 needs a GPU that can encode it (NVIDIA RTX 40, AMD RX 7000, Intel Arc or
  newer).

## Install

Vibelight is installed with [Apps2Samsung](https://github.com/Apps2Samsung/Apps2Samsung). It finds the TV, creates
and reuses the Samsung signing certificate, and installs the package, so **Tizen Studio is not required**. Because the
package is signed again for each TV, the app only asks for public privileges.

1. **Put the TV in Developer Mode**, as Apps2Samsung's
   [FAQ](https://github.com/Apps2Samsung/Apps2Samsung/wiki/FAQ#-how-to-enable-developer-mode-on-your-tv)
   explains, using the IP address of the computer or phone that will run Apps2Samsung.
2. **Install Apps2Samsung** from its [releases](https://github.com/Apps2Samsung/Apps2Samsung/releases), on a
   computer or Android phone on the same network as the TV.
3. **Download `Vibelight.tpk`** from the latest release on this repository's
   [Releases page](https://github.com/OpenstreamCo/Vibelight-for-Tizen/releases), or build it yourself (see
   [Build](#build)).
4. **Open Apps2Samsung** and select your TV. It can find the TV on the network, or you can enter its IP address.
   The first time, sign in to your Samsung account when asked, so that Apps2Samsung can create the certificate.
5. **Choose a custom package**, select the downloaded `Vibelight.tpk`, and install it.
6. Open **Vibelight from the TV's app list**, not with Apps2Samsung's *Open* button: Apps2Samsung's window stays
   behind the app and covers the video.
7. Pick your PC, enter the PIN shown on the TV in the host's Web UI (the PIN tab), and play.

To update, download the newer `Vibelight.tpk` from Releases and install it the same way. Your PCs and settings are
kept.

## Build

```sh
dotnet build -c Release Moonlight.Tpk
```

The package is written to `Moonlight.Tpk/bin/Release/net6.0/`. The Tizen.NET SDK comes from NuGet: you don't need
Tizen Studio. `packaging/tizen/build-package.ps1` builds it and copies it to `dist/tizen/Vibelight.tpk`, as the
release does.

GitHub Actions (`.github/workflows/vibelight-build.yml`) checks the translations, runs the engine's self-test on
.NET 10 and on .NET 6 (the TVs' runtime), and builds `Vibelight.tpk` on every push and pull request. To publish a
release, set the version in `Moonlight.Tpk/tizen-manifest.xml`, then push a matching tag, such as `v1.0.0` or
`v1.1.0-beta.1` (published as a pre-release). The workflow attaches `Vibelight.tpk` and `SHA256SUMS.txt` to the
release, and the release notes come from the titles of the merged pull requests.

`Moonlight.Cli` is a test client for the engine. It runs on a PC, and also on the TV with the TV's own `dotnet`:

```sh
dotnet build -c Release Moonlight.Cli
moonlight-cli discover
moonlight-cli pair 192.168.1.10
moonlight-cli stream 192.168.1.10 --app Desktop --seconds 20 --codec av1 --out v.obu --wav a.wav --quit
moonlight-cli selftest         # Reed-Solomon round trips and input packet sizes
moonlight-cli tvcheck          # on the TV: player library, symbols and structure sizes
moonlight-cli pads             # on Linux or the TV: evdev gamepads and their state
```

| Project | What it is |
|---|---|
| `Moonlight.Core` | The GameStream engine in C# (net6.0): pairing, the host's HTTP(S) API, mDNS, RTSP, an encrypted ENet control channel, video with FEC, Opus audio, and input. It follows [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c). |
| `Moonlight.Tpk` | The TV app: the NUI interface, the live player on `libesplusplayer`, audio, gamepads, mouse, keyboard and game mode. |
| `Moonlight.Cli` | A command-line client to test the engine against a real host, without a TV. |

How the video, the gamepads and the mouse work, and the test modes over SSH: [docs/technical.md](docs/technical.md).

## Translations

Every text in the interface is written in English in the code (`T("...")`), and each language is a JSON file in
[`Moonlight.Tpk/i18n/`](Moonlight.Tpk/i18n). To add one:

```sh
python tools/i18n_check.py --new fr     # creates Moonlight.Tpk/i18n/fr.json with every text to translate
python tools/i18n_check.py              # missing, unused and broken texts of every language
```

Keep the `{0}`, `{1}`… placeholders, and set `_language` to the language's own name. An empty text shows in English.
The check (also run by GitHub Actions) fails only on a broken placeholder; a missing text is a warning, so a new
feature does not wait for every language (`--strict` makes it fail too).
The log stays in English on purpose, so that a log reads the same on any TV.

## Status

Vibelight is young, and has been tested on a single TV: a Samsung with Tizen 9. What is known so far:

- 4K above 60 fps is refused by that TV's decoder. For 90 and 120 fps, use 1440p or 1080p (not tested yet).
- **Unlock all frame rates** (off by default) adds 144, 165 and 240 fps. They are untested: the TV's player may refuse
  them, and the PC only sends that many frames with a screen (or a virtual display) that fast.
- The newest input features (relative mouse, on-screen keyboard, gamepad as mouse, keeping the pads away from the TV
  while playing) have had less testing than the streaming path.
- "Keep the TV on" isn't supported by the test TV, which answers that the operation isn't supported.

Bug reports with the log are welcome. The log is in the **Log** screen, and in
`apps_rw/org.openstreamco.moonlighttpk/data/moonlight.log` on the TV.

## Credits

Vibelight is written in C# from scratch, with ideas from these projects (GPLv3 unless noted). Where code was ported,
it says so:

- [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c): the protocol. `Moonlight.Core` ports the
  parts of it that the TV needs.
  [moonlight-qt](https://github.com/moonlight-stream/moonlight-qt): the logo's shape, the gamepad-mouse emulation, the
  keyboard shortcuts, reverse scrolling and keep-awake.
- [WMP/moonlight-tizen50-core](https://github.com/WMP/moonlight-tizen50-core): the H.264 SPS fix (`H264Sps.cs` is a
  port of `h264_sps.c`), the player lead measurement and the game mode call.
- [brightcraft/moonlight-tizen](https://github.com/brightcraft/moonlight-tizen): swapping A/B and X/Y, quitting the app
  on disconnect, optimizing game settings, automatic Wake-on-LAN, the auto bitrate formula, app order, the rumble and
  mouse button options, forgetting all PCs, connection warnings, the controls screen, the keyboard shortcuts and the
  Unlock all frame rates option.
- [mariotaku/moonlight-tv](https://github.com/mariotaku/moonlight-tv): favorite and hidden apps, the stick dead zone,
  view-only mode and keep-awake.
- [ClassicOldSong/moonlight-android (Artemis)](https://github.com/ClassicOldSong/moonlight-android): scrolling with a
  stick (with the same curve), remembering mouse mode, the stream summary, and `virtualDisplay` / `scaleFactor`.
- [Nonary/Vibepollo](https://github.com/Nonary/Vibepollo): `/bitrate`, `/api/abr/capabilities`, `virtualDisplay`,
  `scaleFactor` and `continuousAudio`, read from its source.
- [Concentus](https://github.com/lostromb/concentus) (BSD): the fallback Opus decoder, used where there is no system
  `libopus`.

## License

[GPLv3](LICENSE).

Vibelight isn't affiliated with or endorsed by Samsung, the Moonlight project, NVIDIA, LizardByte or the authors of
the hosts it works with. Samsung and Tizen are trademarks of Samsung Electronics; Moonlight is the name of the
moonlight-stream project, whose logo Vibelight's builds on.
