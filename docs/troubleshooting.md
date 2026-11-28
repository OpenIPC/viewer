# Troubleshooting

Honest list of things that bite first-run users.

## Windows

**SmartScreen warning on the .exe.** Unsigned builds trigger
*"Windows protected your PC"*. Click *More info → Run anyway*. Signed
installers arrive in a later release-polish phase.

**Bundled FFmpeg DLLs missing.** First-build run-time error usually
means `tools/fetch-ffmpeg.ps1` didn't run. Re-run from PowerShell:
```
powershell -ExecutionPolicy Bypass -File tools/fetch-ffmpeg.ps1
```

## Linux

**`FFmpeg native libraries failed to load for runtime linux-x64`.** The app
needs the FFmpeg **7.x** ABI (`libavcodec.so.61`), but no current Ubuntu LTS
ships FFmpeg 7 — 24.04 has 6.1 (`libavcodec.so.60`), 22.04 has 4.4 — so
`apt install ffmpeg` cannot satisfy it no matter how many `libav*` packages are
installed. The release archive **bundles** matching `n7.1` `.so`, so the fix is
to run the *extracted* `./OpenIPC.Viewer.Desktop` with its `runtimes/` folder
intact next to it (don't move the binary out on its own). Building from source?
Run `tools/fetch-ffmpeg-linux.sh` once to populate `runtimes/linux-x64/native/`.
To confirm what your system has: `ffmpeg -version | head -1` — anything below 7
is the wrong ABI and is ignored in favour of the bundled libs.

**VAAPI: `/dev/dri/renderD128` not found.** No GPU exposed to the user
session, or no DRI driver loaded. The app falls back to software decode;
that works but uses much more CPU. To enable VAAPI:
```
sudo apt install intel-media-va-driver   # Intel; or mesa-va-drivers for AMD
sudo usermod -aG render $USER            # then re-login
```

**libsecret missing.** Headless servers don't have D-Bus. The app falls
back to an AES-GCM file keyed off `/etc/machine-id` — works, just
strictly weaker than a real keyring.

## macOS

**Gatekeeper: *"OpenIPC.Viewer cannot be opened"*.** Right-click the
.app → *Open*. macOS remembers the choice after one confirm. Signing +
notarization land in a later release-polish phase.

**`FFmpeg native libraries failed to load for runtime osx-…`.** The app
needs the FFmpeg **7.x** ABI (`libavcodec.61`). Homebrew's plain `ffmpeg`
formula is newer (8.x+) and won't load — install `brew install ffmpeg@7`.
It's keg-only, but the app looks under `/opt/homebrew/opt/ffmpeg@7/lib`
(Apple Silicon) and `/usr/local/opt/ffmpeg@7/lib` (Intel) on its own, so
no `DYLD_LIBRARY_PATH` is needed.

**Camera connects but the tile stays black, log full of `vt decoder cb`
/ `hardware accelerator failed to decode picture`.** VideoToolbox rejects
HEVC frames whose reference picture is missing. After ~2.5s of such errors
with no frame the app reconnects that camera with software decode and keeps
it there until restart; if it still stays black or grey, attach the log to
an issue.

**Keychain prompt on every credential read.** Means the app's
codesign identity changed between builds. Trust the keychain access
permanently once and it goes away (or re-add the camera).

## Android

**"App not installed" / "There was a problem parsing the package".** Pick the
APK matching your device's CPU:
- `org.openipc.viewer-Signed.apk` (`arm64-v8a`) — modern phones and 64-bit tablets/TVs.
- `org.openipc.viewer-arm-Signed.apk` (`armeabi-v7a`) — 32-bit Android TV boxes (many TCL Google TVs) and Android 7–8.1 head units.
- `org.openipc.viewer-x64-Signed.apk` (`x86_64`) — emulators and x86 tablets.

Requires **Android 7.0 (API 24)** or newer. If Android reports a signature
conflict with an already-installed build, uninstall the old one first (export
your config from *Settings → Cameras* beforehand).

**Cloud push alerts don't arrive in the background.** Android alerts use
**UnifiedPush** rather than Google Play Services. Install and configure a
UnifiedPush distributor app (such as `ntfy`) on the phone before enabling alerts
in *Settings → Cloud*.

**Recording stops when app goes to background.** Foreground service
notification was dismissed by the user. Android kills services whose
notification is swiped away. Don't dismiss it.

**Doze mode kills recordings.** On Android 12+ Doze respects foreground
services, but only if the user hasn't manually battery-optimised the
app. *Settings → Battery → Unrestricted*.

**App crashes on first recording.** Almost always the
`POST_NOTIFICATIONS` runtime permission was denied. Re-grant it via
*Settings → Apps → OpenIPC Viewer → Notifications*.

## iOS

**Recording stops when you leave the app.** Working as intended — Apple
doesn't grant 24/7 background recording to surveillance apps. For
always-on, run a relay (MediaMTX / Frigate) on a server.

**Files app doesn't show recordings.** `Info.plist` ships
`UIFileSharingEnabled = YES`; if files still don't appear, force-quit
and reopen the app once to nudge `LSSupportsOpeningDocumentsInPlace`.

## Web console (`--server-only`)

**Page loads but says the UI isn't there / only the API answers.** The React SPA
is compiled into the binary at build time by an `npm` step. A build made on a
machine without Node (or with `-p:BuildWebClient=false`) ships API-only. Install
Node and rebuild, or use a release archive.

**Can't reach it from another device.** Without `--lan` the server binds to
`127.0.0.1` on purpose. Add `--lan` (and mind that there is no TLS at this
layer — put it behind a reverse proxy for anything wider than a trusted LAN).

**Don't know the admin password.** If `OPENIPC_WEB_ADMIN_PASSWORD` isn't set, a
random one is generated and printed to the log on every start — grab it from
`logs/`, or set the variable and restart.

**Deep scan finds nothing from the server.** A server-side sweep is restricted
to private ranges (`10/8`, `172.16/12`, `192.168/16`) and refuses its own
loopback. Anything else has to be reached from the desktop app instead.

## Cross-platform

**Every camera shows offline, but the video plays.** Fixed in `v0.3.10`: the
status probe used an IPv6 socket that failed on IPv4 cameras when IPv6 was
disabled or dropped by a VPN. Update.

**App opens with no cameras after upgrade.** Database lives in the
AppData root and survives upgrades. If you see empty: check whether
the `AppDataDir` path itself moved (e.g. Linux: did you set
`XDG_DATA_HOME` between launches?). The README has the path per OS.

**`'table X already exists'` migration error.** Old install with
mismatched schema. Wipe `openipc-viewer.db` from the AppData root and
restart — schemas are recreated.
