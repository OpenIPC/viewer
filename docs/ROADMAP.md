# Roadmap

High-level status of OpenIPC Viewer. The project is built in phases — each
phase ends with a demonstrable, releasable increment. This page tracks where
things stand; it is a summary, not a commitment to dates.

> **Current status:** public beta, shipping regularly — latest release
> **`v0.4.0`** (November 2026) for Windows / Linux / macOS / Android. Every
> feature phase through 21 is done (including OpenIPC Cloud remote access and
> `.ovac` multi-user access control); what remains from the plan is
> **distribution** (native installers, in-app self-replacing update, code
> signing, F-Droid) plus on-device validation across the non-Windows heads.

## Phases

| # | Phase | Scope | Status |
|---|---|---|:---:|
| 0 | Foundation | Avalonia shell, DI, navigation, logging, CI | ✅ Done |
| 1 | Persistence | Camera CRUD, SQLite, encrypted credentials | ✅ Done |
| 2 | Video pipeline | FFmpeg decode, RTSP, HW accel, auto-reconnect | ✅ Done |
| 3 | Multi-camera grid | Up to 25 streams, custom layouts, drag-reorder | ✅ Done |
| 4 | ONVIF + PTZ | WS-Discovery probe, PTZ joystick + presets | ✅ Done |
| 5 | Majestic config | Read/apply config, diff preview, JSON editor, RTMP | ✅ Done |
| 6 | Recording | Segmented MP4 (`-c copy`), foreground service | ✅ Done |
| 7 | Events + Timeline | Motion ingestion, persisted event log | ✅ Done |
| 8 | Linux + macOS heads | VAAPI / VideoToolbox, keyring credentials | ✅ Done |
| 9 | Android head | MediaCodec decode, in-process recording | ✅ Done |
| 10 | iOS head | VideoToolbox, foreground-only recording | ✅ Done |
| 11 | Onboarding + polish + release | Packaging, auto-update, signing, store delivery | 🚧 Distribution only |

## Milestones

- **`v0.1.x-beta` (desktop)** — Phases 0–8 plus release polish.
  Windows / Linux / macOS standalone builds.
- **`v0.2.x-beta` (mobile)** — Phases 9–10. Android + iOS heads.
- **`v0.3.x`** — post-MVP phases 12–17 and 19–21: AI detection, two-way audio,
  archive pro, tabbed layouts, the self-hosted web console, aggregated
  discovery, PTZ stepping, digital zoom, UI redesign, Android TV D-pad +
  on-screen keyboard, and LAN camera transfer (`v0.3.9`–`v0.3.23`).
- **`v0.4.x` (current)** — unified public release bringing Phase 18 OpenIPC Cloud
  remote access (`streq://pair` pairing, LAN/relay/tunnel routing, TOFU node-key
  pinning, Android UnifiedPush alerts), Light/Dark/System themes + accent
  colors, Simple/Advanced UI mode, encrypted `.ovac` multi-user access control,
  stills timelapse assembly, custom SSH camera actions, and Android 7.0+
  (`minSdk 24`) support.

## Phase 11 — remaining

Everything left before the betas stop being betas is packaging and signing:

- [x] Update notifications — the app checks GitHub Releases on launch and once
      a day, offers the new version in a banner and downloads the archive for
      the platform (APK link on Android); *Settings → About* has the toggle and
      a manual check
- [x] Native installers + self-replacing update (Velopack) — Windows Setup,
      Linux AppImage, macOS pkg/zip, delta packages, and in-app "Restart & update"
      on installed desktop builds (portable archives keep the notify + download flow)
- [ ] Code signing (Windows / macOS) and Play / TestFlight signing
- [ ] F-Droid packaging
- [x] QR-code camera add (decode a saved QR image → pre-filled editor;
      in-camera scanning on mobile is still open)
- [x] Snapshot share sheet
- [x] Localization (English / Russian, switched at runtime)

> **Validation caveat.** Linux / macOS / Android / iOS code paths build and
> link in CI but are not yet end-to-end tested on real devices for every
> commit. Feedback is welcome — open an issue with OS version and steps.

## Post-MVP — enhancement phases (12+)

Enhancement phases distilled from a full review of competing-client release
notes, all designed cross-platform (Win / Lin / Mac / Android / iOS), plus a
server track that grew out of them.

| # | Phase | Scope | Status |
|---|---|---|:---:|
| 12 | Streaming hardening | Smart-pause hidden tiles, auto SD/HD, watchdog + backoff, last-frame hold, error tile | ✅ Done |
| 13 | SSH device suite | SSH terminal, SCP file manager, open-in-browser, config push | ✅ Done |
| 14 | Snapshots & viewer | Always-HD snapshot, snapshot browser, built-in viewer + basic editor | ✅ Done |
| 15 | Local AI analytics | ONNX object detection per camera, auto-record, control center, CPU fallback | ✅ Done |
| 16 | Archive pro | Fragmented MP4, activity calendar, timeline zoom, clip export | ✅ Done |
| 17 | Two-way audio | Listen (AAC / G.711) in grid + single view, push-to-talk over the ONVIF backchannel | ✅ Done |
| 18 | Cloud remote access | OpenIPC Cloud remote access: `streq://pair` pairing, LAN/relay/tunnel routing, TOFU node-key guard, camera sync, Android UnifiedPush alerts | ✅ Done |
| 19 | Community & app-level | Tabbed layouts, config export/import, notifications, themes, Simple/Advanced mode, `.ovac` access control, issue reporter | ✅ Done |
| 20 | Web server (LAN self-host) | Kestrel host behind `--server-only`, accounts + permissions, camera subsets | ✅ Done |
| 21 | Web UI as a React SPA | Live grid, PTZ, discovery, archive, snapshots, audio, Majestic panel in the browser | ✅ Done |

### Shipped alongside the phases

Work that came from real-camera use rather than the phase plan, all released
in the 0.3.x line:

- **Discovery v2** — ONVIF WS-Discovery + mDNS + opt-in subnet sweep merged
  into one result list, with OpenIPC web fingerprinting, multi-add from a
  single scan, and manual IP ranges.
- **Health & status** — one status verdict per camera (online / attention /
  offline) shared by grid, library and a Health Center overview.
- **Majestic Control Center** — schema-driven `config.json` editor with live
  ISP tuning and read-only metrics, on top of the curated panel.
- **Device tools** — reboot / clock / log snapshots over SSH, plus
  user-defined SSH camera actions surfaced as grid buttons.
- **Desktop niceties** — tray icon with quick actions, close-to-tray,
  fullscreen kiosk mode, grid pagination, low-cost "stills" mode, optional
  single-instance mode.
- **Mobile UX** — safe-area insets, soft-keyboard handling for the SSH
  terminal, mobile splash, and a gate on risky device tools.
- **PTZ stepping** (`v0.3.9`) — a step keypad, home and move speed next to
  the joystick, offered only where the camera reports it can do them; ONVIF
  client hardened against firmwares that advertise wrong service addresses,
  answer only SOAP 1.1 or use digest auth.
- **Digital zoom** (`v0.3.10`) — up to 8× in live view and the recording
  player: zoom at the cursor, pan, zoom into a drawn box, minimap.
- **UI redesign** (`v0.3.10`) — add-camera dialog that connects and
  auto-detects first; find-cameras dialog with an instant quick scan; dense
  library list with search and status filters; recordings grouped by day with
  a clearer calendar; events with filters, episodes and jump-to-recording; a
  rebuilt recording player (speed, frame step, sound, fullscreen, clip mode);
  a new AI page; a regrouped live toolbar; phone-width polish throughout.
- **Start page** (`v0.3.9`) — open in Library or Live, on a chosen layout.
- **Android TV & LAN camera copy** (`v0.3.23`) — full remote D-pad support,
  built-in TV on-screen keyboard, 32-bit `armeabi-v7a` APK, and one-time code
  LAN transfer of cameras + credentials between devices.
- **Unified `v0.4.0` additions** — Light/Dark/System themes with custom accent
  colors, Simple/Advanced UI mode, encrypted `access.ovac` desktop access
  control, timelapse video export from archived stills, and Android 7.0+
  (`API 24`) support with v1+v2 APK signing.

> **Phase 18 (Cloud remote access)** connects the viewer to the **OpenIPC Cloud**
> coordinator (hosted or self-hosted) for seamless LAN ↔ relay/tunnel access across live
> streams, ONVIF/PTZ, Majestic HTTP and SSH, plus background UnifiedPush
> detection alerts on Android.
