# OpenIPC Viewer

Cross-platform desktop and mobile viewer for OpenIPC IP cameras.
Built with .NET 9 / 10 and Avalonia 12.

[![build](https://github.com/OpenIPC/viewer/actions/workflows/build.yml/badge.svg)](https://github.com/OpenIPC/viewer/actions/workflows/build.yml)
[![latest release](https://img.shields.io/github/v/release/OpenIPC/viewer?sort=semver&label=release)](https://github.com/OpenIPC/viewer/releases/latest)
[![downloads](https://img.shields.io/github/downloads/OpenIPC/viewer/total?label=downloads)](https://github.com/OpenIPC/viewer/releases)
[![Open Collective](https://img.shields.io/badge/Open%20Collective-support-7FADF2?logo=opencollective&logoColor=white)](https://opencollective.com/openipc/projects/openipc-viewer)

> Status: **beta** — releases ship as standalone builds for Windows / Linux /
> macOS / Android from the [releases page](https://github.com/OpenIPC/viewer/releases).
> The app tells you when a new release is out and can download it for you;
> native installers and code signing come later.
>
> See the [Roadmap](docs/ROADMAP.md) for phase status.

[![OpenIPC Viewer at a glance: what ships today and what is coming next](docs/screenshots/openipc-viewer-poster.png)](docs/screenshots/openipc-viewer-poster.png)

## Features

- **Live RTSP** — h264 / h265, software + hardware decode (D3D11VA / VAAPI /
  VideoToolbox / Android MediaCodec), auto-reconnect, auto SD/HD switching.
- **Multi-camera grid** — up to 25 streams, tabbed layouts with their own
  grid size, drag-reorder that sticks per layout, fullscreen kiosk mode, custom
  per-camera SSH quick-action buttons, and a *Live | Stills* switch for a
  low-bandwidth snapshot mode (with private stills archiving and one-click MP4
  **timelapse** generation).
- **Single-camera view** — PTZ joystick for sweeping plus a step keypad for
  framing (one nudge per press, home position, move speed), presets,
  telemetry overlay, snapshot to disk + share. Which PTZ controls appear is
  read from the camera, so a device that cannot step or go home is not
  offered buttons that would fail.
- **Digital zoom** — up to 8× in live view and in the recording player:
  wheel or pinch zooms at the cursor, drag pans, Shift+drag (or the
  zoom-to-area button) draws a box to zoom into, with a minimap while zoomed.
  Detection boxes follow the zoom.
- **Adding cameras** — type an address and login, press *Connect*: the editor
  detects OpenIPC / ONVIF, fills in streams, ports and name and shows a live
  frame — or says plainly what failed (unreachable, wrong login, no video). A
  pasted `rtsp://` link is split into fields; everything else sits under
  collapsible *Advanced* rows. QR-code add from an image.
- **Camera discovery** — *Find on network* starts a quick ONVIF + mDNS scan
  as soon as it opens, recognises OpenIPC by its web fingerprint, and adds
  each result with one click; an opt-in deep scan sweeps subnets and IP
  ranges for cameras that announce nothing.
- **Camera library** — dense list with live camera thumbnails, search by name /
  IP / group, status filters with live counts, a pager, and a per-row menu
  (edit, device tools, files, timelapse, which layouts the camera is in).
- **Recording & archive** — segmented MP4 (video copied without re-encoding;
  desktop transcodes audio to AAC so G.711 cameras record cleanly). Recordings
  are grouped by day with camera / period / motion-only filters and an activity
  calendar. The player has 0.5×–8× speed, frame stepping, sound, fullscreen,
  clip export, save-frame-to-snapshots and auto-continue into the next
  recording, all with keyboard shortcuts.
- **Events** — motion and AI detections filtered by camera / type / period,
  bursts folded into one episode, what was detected shown as class icons, and
  a jump straight to the recording at the moment of the event.
- **AI detection (local)** — ONNX object detection on-device (person / car /
  bike / animal…), boxes in the grid and single view, auto-record on
  detection. The AI page shows engine status, per-camera switches and a 24-hour
  summary. No cloud: the model runs in-process.
- **Audio** — one-tap listen (AAC/PCM) and push-to-talk to cameras with an
  RTSP backchannel.
- **Majestic integration** — read / apply config with diff preview, raw JSON
  editor, RTMP push, day / night / auto mode.
- **Device tools** — SSH terminal (with multi-line safe paste, selection handles,
  color themes and scrollback), remote SCP file manager, reboot / clock / log
  snapshots over SSH, and user-defined SSH **camera actions** runnable from the
  live grid.
- **OpenIPC Cloud remote access** — pair with a one-time code or `streq://pair`
  QR link (*Settings → Cloud*) to reach cameras outside the LAN: live video,
  ONVIF/PTZ, Majestic config and SSH automatically route over LAN → cloud
  relay/tunnel, with TOFU node-key pinning, opt-in account camera sync, and
  background detection alerts on Android via **UnifiedPush** (e.g. `ntfy`).
  Works with both the hosted coordinator and self-hosted instances.
- **Access control (`access.ovac`)** — optional encrypted multi-user roster
  (*Settings → Advanced → Access control*) for shared operator or guard PCs:
  startup sign-in gate, per-user camera subsets, granular action permissions,
  optional pinned Simple mode, and quick user switching.
- **Health & status** — unified per-camera verdict (online / attention /
  offline) across grid, library and a Health Center overview.
- **Notifications** — alerts for motion and detections with thresholds (AI
  confidence, event duration, objects in frame), cooldown and quiet hours.
  Desktop: the app's own toast with a built-in or custom sound and volume, or
  native Windows notifications managed in Windows Settings.
- **External actions** — react to an event outside the app: a TCP/UDP signal
  (text or raw hex) to an alarm panel or relay, an HTTP webhook, an e-mail or
  a local program/script. E-mail goes over SMTP everywhere — the login is kept
  in Windows Credential Manager on Windows and in the app's encrypted secrets
  store elsewhere — and on Windows also via the default mail client (MAPI) or
  classic Outlook.
- **Appearance & Simple / Advanced mode** — System / Light / Dark theme
  selector, custom accent colors, dark native Windows title bars, and a
  **Simple / Advanced** interface switch (*Settings → Appearance*) that hides
  SSH, ISP tuning and low-level stream fields for everyday viewing.
- **Desktop niceties** — tray icon with quick actions, optional close-to-tray,
  optional single-instance mode, choice of start page (Library or Live) and
  startup layout.
- **Camera groups**, English / Russian UI (runtime switch), responsive layout
  (sidebar on desktop, 4-tab bottom bar + *More* screen and sheets on phones).
- **Android & Android TV** — runs down to **Android 7.0 (`API 24`)** with v1+v2
  APK signing for older tablets, TV boxes and car head units. Full D-pad
  navigation with a built-in on-screen keyboard for TV remotes, plus encrypted
  LAN camera transfer from a PC (*Settings → Cameras*) so you don't have to
  retype credentials on the TV. Ships as separate `arm64`, 32-bit
  `armeabi-v7a`, and `x86_64` APKs.
- **Web console (self-host)** — run the same binary with `--server-only` for a
  browser UI to your cameras over the LAN: live grid with saved layouts, PTZ,
  network discovery, camera management, config backup, and accounts with
  per-user permissions and camera subsets. No cloud. See the
  [self-hosting guide](docs/web-server.md).

## Screenshots

### Desktop (Windows / Linux / macOS)

[![Live multi-camera grid](docs/screenshots/desktop-live-grid.jpg)](docs/screenshots/desktop-live-grid.jpg)

| Library + ONVIF discovery | Add camera |
|---|---|
| [![Library and ONVIF discovery](docs/screenshots/desktop-library-discover.png)](docs/screenshots/desktop-library-discover.png) | [![Add camera dialog](docs/screenshots/desktop-add-camera.png)](docs/screenshots/desktop-add-camera.png) |

| Events | Settings |
|---|---|
| [![Events log](docs/screenshots/desktop-events.png)](docs/screenshots/desktop-events.png) | [![Settings](docs/screenshots/desktop-settings.png)](docs/screenshots/desktop-settings.png) |

### Mobile (Android)

| Live grid 2×2 | Live grid 3×3 |
|---|---|
| <img src="docs/screenshots/mobile-live-2x2.png" width="280" alt="Live grid 2x2"> | <img src="docs/screenshots/mobile-live-3x3.png" width="280" alt="Live grid 3x3"> |

## Download

Pre-built **standalone** binaries are attached to each
[GitHub release](https://github.com/OpenIPC/viewer/releases). No
installer is required for the beta — download, extract, run (Windows also has
an optional setup `.exe`):

| OS | Asset | Run |
|---|---|---|
| Windows x64 | `openipc-viewer-win-x64.zip` | extract, run `OpenIPC.Viewer.Desktop.exe` (accept the SmartScreen prompt — builds are unsigned for now) |
| Windows x64 (installer) | `openipc-viewer-setup-x64.exe` | run it: installs for your Windows account (no admin prompt), adds Start menu / Add-Remove Programs entries. To upgrade, download and run the newer setup `.exe` |
| Linux x64 | `openipc-viewer-linux-x64.tar.gz` | extract, `chmod +x`, run `./OpenIPC.Viewer.Desktop` |
| macOS arm64 | `openipc-viewer-osx-arm64.tar.gz` | extract, right-click the app → *Open* (Gatekeeper blocks unsigned builds on first launch) |
| Android arm64 | `org.openipc.viewer-Signed.apk` | sideload on Android 7.0+ phones & 64-bit tablets/TVs (not on Google Play yet) |
| Android armeabi-v7a | `org.openipc.viewer-arm-Signed.apk` | 32-bit Android 7.0+ TVs, boxes and head units (many TCL Google TVs). Phones want the arm64 one |
| Android x64 | `org.openipc.viewer-x64-Signed.apk` | the same for emulators and x86-64 Android devices — phones want the arm64 one |

Each build is self-contained (bundles the .NET runtime), so there's nothing
to install alongside it. When a newer release is published, a strip at the top
of the window offers it: *Download* saves the archive for your platform into
Downloads (hash-checked), and you unpack it in place of the old folder — your
cameras and settings live in the user data folder, not next to the app. On
Windows the strip always offers the zip: if you installed with the setup `.exe`,
ignore the zip and upgrade by running the newer `openipc-viewer-setup-x64.exe`
from the release page instead (it replaces the installed copy in place). On
Android the APK opens in the browser. Turn the check off in *Settings → About*.
Installers for the other desktop platforms and a self-replacing update may come in a later release.

### Runtime requirements

- **Windows** — none. FFmpeg DLLs ship inside the archive.
- **Linux** — just libsecret for the keyring:
  ```
  sudo apt install libsecret-1-0 libsecret-tools
  ```
  FFmpeg ships **inside the archive** (matching `n7.1` `.so`) — do *not* rely on
  `apt install ffmpeg`. The app binds the FFmpeg 7.x ABI (`libavcodec.so.61`),
  but no current Ubuntu LTS packages FFmpeg 7 (24.04 has 6.1 → `libavcodec.so.60`,
  22.04 has 4.4), so a system FFmpeg would fail to load with *"FFmpeg native
  libraries failed to load for runtime linux-x64"*. The bundled libs sidestep
  the distro version entirely. VAAPI hardware decode still needs
  `/dev/dri/renderD128` and your user in the `render` (or `video`) group.
  Credentials use `secret-tool` against the GNOME/KDE keyring, with an AES-GCM
  file fallback if D-Bus is unavailable.
- **macOS** — Homebrew FFmpeg 7 (`brew install ffmpeg@7`). The app binds the
  FFmpeg 7.x ABI (`libavcodec.61`), and Homebrew's plain `ffmpeg` formula is
  newer than that, so it won't load. `ffmpeg@7` is keg-only; the app finds it
  under the Homebrew prefix by itself, no `DYLD_LIBRARY_PATH` needed.
  VideoToolbox HW decode works on any Mac 12+; a stream it can't decode falls
  back to software. Credentials live in the Keychain via `security`.

> **Validation caveat.** Linux / macOS / Android / iOS code paths build + link
> in CI but aren't yet end-to-end tested on real devices for every commit.
> Feedback is welcome — open an issue with OS version, what you did, and what
> happened.

## Web console (self-host)

The same binary can run headless as a small web server, serving a React
single-page UI for your cameras to any browser on your network — live grid with
saved layouts, PTZ, network discovery, and accounts with per-user permissions and
camera subsets. No cloud, no extra services:

```bash
export OPENIPC_WEB_ADMIN_PASSWORD='choose-a-strong-one'
./OpenIPC.Viewer.Desktop --server-only --lan --port 8787
# then open http://<this-machine-ip>:8787 and log in as admin
```

Localhost-only by default; `--lan` opts into network exposure. For an HTTPS
domain put it behind a reverse proxy. Full instructions — flags, adding and
finding cameras, users and permissions, ffmpeg, Caddy/nginx + systemd examples —
are in the self-hosting guide ([English](docs/web-server.md) ·
[Русский](docs/web-server.ru.md)).

## Building from source

```bash
dotnet restore OpenIPC.Viewer.slnx
dotnet build   OpenIPC.Viewer.slnx
dotnet test    OpenIPC.Viewer.slnx --no-build
dotnet run --project src/OpenIPC.Viewer.Desktop
```

Build runs with `TreatWarningsAsErrors=true`; any warning fails the build.
The web console's React SPA is built by the same `dotnet build` (`npm ci` +
`npm run build`, then embedded into `OpenIPC.Viewer.Web.dll`), so Node is a
prerequisite if you want the browser UI (CI builds it with Node 22). Without
Node the build still succeeds and the server runs API-only; pass
`-p:BuildWebClient=false` to skip it deliberately.

Run the FFmpeg fetch script for your OS once — it downloads the bundled
shared-build (`n7.1` ABI) from `BtbN/FFmpeg-Builds` into `runtimes/<rid>/native/`:
`tools/fetch-ffmpeg.ps1` (Windows → `win-x64`) or `tools/fetch-ffmpeg-linux.sh`
(Linux → `linux-x64`). macOS uses Homebrew's `ffmpeg@7` (see
[Runtime requirements](#runtime-requirements)).

### Android

```bash
dotnet workload install android
dotnet build src/OpenIPC.Viewer.Android/OpenIPC.Viewer.Android.csproj -c Release
```

CI cross-compiles FFmpeg `n7.1` for `android-arm`, `android-arm64` and `android-x64` via NDK r27c on every
build (cached when version/script unchanged). Recording uses in-process
libavformat + a foreground service (`foregroundServiceType=dataSync`) and
needs `POST_NOTIFICATIONS` on Android 13+, prompted on first record.
Credentials use an AES-GCM file keyed off `Settings.Secure.AndroidId`.

### iOS

```bash
dotnet workload install ios
dotnet build src/OpenIPC.Viewer.iOS/OpenIPC.Viewer.iOS.csproj -c Release    # Mac-only for the link step
```

iOS recording is **foreground-only** — Apple doesn't grant 24/7 background
captures to surveillance apps. Credentials use an AES-GCM file keyed off
`UIDevice.identifierForVendor`. CI builds an unsigned `.app`/`.ipa`;
TestFlight signing arrives in the release-polish phase.

## Project layout

```
src/
  OpenIPC.Viewer.Core/            netstandard2.1 — domain, access, cloud contracts (no IO, no UI, no package deps)
  OpenIPC.Viewer.Infrastructure/  net9.0         — SQLite, secrets, .ovac access, cloud client, update feeds
  OpenIPC.Viewer.Video/           net9.0         — FFmpeg pipeline, recording, clip export, timelapse
  OpenIPC.Viewer.Analytics/       net9.0         — ONNX object detection (Microsoft.ML.OnnxRuntime)
  OpenIPC.Viewer.Devices/         net9.0         — ONVIF, Majestic HTTP, SSH, discovery sources
  OpenIPC.Viewer.App/             net9.0         — Avalonia views and viewmodels (cross-platform)
  OpenIPC.Viewer.Composition/     net9.0         — shared DI registrations (used by every head)
  OpenIPC.Viewer.Web/             net9.0         — Kestrel host + REST API for the self-hosted console
  OpenIPC.Viewer.Web.Client/      —              — React + Vite SPA, built and embedded into the Web dll
  OpenIPC.Viewer.Desktop/         net9.0         — Win/Lin/Mac host, tray, URL scheme, server-only mode
  OpenIPC.Viewer.Android/         net10.0-android — Android host (min API 24), UnifiedPush, foreground recording
  OpenIPC.Viewer.iOS/             net10.0-ios     — iOS host (min 16), foreground-only recording
tests/
  OpenIPC.Viewer.Core.Tests/           xUnit
  OpenIPC.Viewer.Devices.Tests/        xUnit — ONVIF, Majestic, discovery
  OpenIPC.Viewer.Infrastructure.Tests/ xUnit — SQLite, migrations, secrets
  OpenIPC.Viewer.Analytics.Tests/      xUnit — detection pre/post-processing
  OpenIPC.Viewer.Web.Tests/            xUnit — API, auth, permissions
  OpenIPC.Viewer.Video.Tests/          xUnit + MediaMTX integration
```

`App` references `Core` only. Infrastructure, Video, Devices and the platform
trio (`IFileSystem` / `ISecretsStore` / `IHwDecoderFactory`) are wired into
each head via `OpenIPC.Viewer.Composition.SharedComposition.AddSharedServices()`.

## Test fixture: MediaMTX

The video integration test and manual smoke depend on a local RTSP source.
A MediaMTX container synthesises a 1280×720@25 h264 test pattern on demand at
`rtsp://localhost:8554/test`.

```bash
docker compose -f tools/mediamtx/docker-compose.yml up -d
# ... do your testing ...
docker compose -f tools/mediamtx/docker-compose.yml down
```

The integration test auto-skips itself if the container isn't reachable.

## User data

Per-platform AppData root:

| OS | Path |
|---|---|
| Windows | `%LOCALAPPDATA%\OpenIPC.Viewer\` |
| Linux | `$XDG_DATA_HOME/openipc-viewer/` (default `~/.local/share/openipc-viewer/`) |
| macOS | `~/Library/Application Support/OpenIPC.Viewer/` |
| Android | `/data/data/org.openipc.viewer/files/` (app-private; uninstall wipes) |
| iOS | `~/Library/Application Support/OpenIPC.Viewer/` (sandbox; Files-app visible via UIFileSharingEnabled) |

Inside the root:

```
logs/openipc-viewer-{date}.log    rolling daily, 7-day retention
appsettings.json                  optional override over the one shipped with the app
usersettings.json                 settings written by the in-app Settings page
openipc-viewer.db                 SQLite (cameras, layouts, actions, recordings metadata, events)
access.ovac                       optional encrypted multi-user access control roster
secrets.bin / secrets.salt        encrypted credential fallback (used when no native keystore)
snapshots/{camera}/*.jpg          manual snapshots
recordings/                       MP4 segments (Linux/macOS may override via XDG_VIDEOS_DIR / ~/Movies)
```

Credentials live in the native keystore when available (Windows DPAPI /
macOS Keychain / Linux libsecret); the encrypted-file fallback is used
otherwise.

## Support the project

OpenIPC Viewer is free and open source. If it is useful to you, you can
support its development on
[Open Collective](https://opencollective.com/openipc/projects/openipc-viewer).

## License

MIT. Bundled FFmpeg DLLs and self-built FFmpeg `.so` are LGPL — shipped as
side-by-side shared libs, replaceable by the user.
