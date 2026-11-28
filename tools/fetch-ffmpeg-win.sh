#!/usr/bin/env bash
# Bash port of fetch-ffmpeg.ps1 for CI: downloads the FFmpeg shared build (LGPL)
# for Windows x64 and places its DLLs + ffmpeg.exe in runtimes/win-x64/native/.
# Lets the Windows desktop artifact be CROSS-PUBLISHED from a Linux runner without
# needing PowerShell. Same source/pin/flavor as the .ps1 (BtbN, n7.1, lgpl-shared).
set -euo pipefail

# Pinned to a dated release, not the rolling `latest` — see the long note in fetch-ffmpeg-linux.sh
# for why (`latest` dropped n7.1 and 404'd both desktop CI jobs). FFMPEG_VERSION is deliberately
# not used here: CI sets it to "n7.1" for the Android source build.
FFMPEG_RELEASE="${FFMPEG_RELEASE:-autobuild-2026-06-30-13-34}"
FFMPEG_BUILD="${FFMPEG_BUILD:-n7.1.5-1-g7d0e842004}"
ASSET_NAME="${ASSET_NAME:-ffmpeg-${FFMPEG_BUILD}-win64-lgpl-shared-7.1.zip}"
FORCE="${FORCE:-0}"

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
native_dir="$repo_root/runtimes/win-x64/native"
cache_dir="$repo_root/.cache/ffmpeg"
archive_path="$cache_dir/$ASSET_NAME"

download_url="https://github.com/BtbN/FFmpeg-Builds/releases/download/$FFMPEG_RELEASE/$ASSET_NAME"

mkdir -p "$native_dir" "$cache_dir"

if [[ -f "$archive_path" && "$FORCE" != "1" ]]; then
  echo "[fetch-ffmpeg-win] using cached $archive_path"
else
  echo "[fetch-ffmpeg-win] downloading $download_url"
  curl -fL --retry 3 -o "$archive_path" "$download_url"
fi

echo "[fetch-ffmpeg-win] extracting"
unzip -oq "$archive_path" -d "$cache_dir"

# Locate the win64 build's bin/ regardless of the exact top-folder name.
src_bin="$(find "$cache_dir" -type d -path '*win64*/bin' -print -quit)"
if [[ -z "$src_bin" ]]; then
  echo "[fetch-ffmpeg-win] could not locate win64 bin/ under $cache_dir" >&2
  exit 1
fi

echo "[fetch-ffmpeg-win] copying DLLs from $src_bin to $native_dir"
shopt -s nullglob
for pattern in avcodec avformat avutil swscale swresample avdevice avfilter; do
  for f in "$src_bin"/${pattern}-*.dll; do
    cp -f "$f" "$native_dir/"
    echo "  $(basename "$f")"
  done
done
shopt -u nullglob

if [[ -f "$src_bin/ffmpeg.exe" ]]; then
  cp -f "$src_bin/ffmpeg.exe" "$native_dir/"
  echo "  ffmpeg.exe"
else
  echo "[fetch-ffmpeg-win] ffmpeg.exe not found — recording/export will fall back to PATH" >&2
fi

# ABI guard — same reasoning as the linux script: FFmpeg.AutoGen 7.1.1 binds avcodec-61 /
# avutil-59, and anything else fails at first decode rather than here.
for dll in avcodec-61.dll avformat-61.dll avutil-59.dll; do
  if [[ ! -f "$native_dir/$dll" ]]; then
    echo "[fetch-ffmpeg-win] $dll is missing — $ASSET_NAME is not an FFmpeg 7.1 build," >&2
    echo "                   and FFmpeg.AutoGen 7.1.1 cannot load it. Check the pin." >&2
    exit 1
  fi
done

dll_count="$(find "$native_dir" -maxdepth 1 -name '*.dll' | wc -l | tr -d ' ')"
echo "[fetch-ffmpeg-win] done. $native_dir contains $dll_count DLL(s) + ffmpeg.exe."
