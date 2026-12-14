#!/usr/bin/env bash
# Cross-builds streq_wg native libraries (win-x64 and/or linux-x64) inside a pinned linux/amd64
# Docker builder image without requiring Go or MinGW on the host.
# Note: on ARM64 hosts, Docker uses QEMU/Rosetta emulation for the linux/amd64 container.
#
# Usage:
#   tools/streq-wg/build-docker.sh            # builds win-x64 + linux-x64
#   tools/streq-wg/build-docker.sh win-x64    # builds win-x64 only
#   tools/streq-wg/build-docker.sh linux-x64  # builds linux-x64 only
set -euo pipefail

target="${1:-all}"
case "$target" in
    all|win-x64|linux-x64) ;;
    *)
        echo "Invalid target '$target'. Expected: all, win-x64, or linux-x64." >&2
        exit 2
        ;;
esac

script_dir="$(cd "$(dirname "$0")" && pwd)"
repo_root="$(cd "${script_dir}/../.." && pwd)"
image="${STREQ_WG_BUILDER_IMAGE:-streq-wg-builder:1.23.6}"

docker build --platform linux/amd64 -t "$image" -f "${script_dir}/Dockerfile" "$script_dir"

mkdir -p "${repo_root}/runtimes"

docker run --rm --platform linux/amd64 \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp -e GOCACHE=/tmp/go-cache -e GOPATH=/tmp/go \
    -v "${script_dir}:/src:ro" \
    -v "${repo_root}/runtimes:/out" \
    "$image" bash -s -- "$target" <<'EOF'
set -euo pipefail
target="$1"

rm -rf /tmp/work
cp -r /src /tmp/work
cd /tmp/work

go mod tidy
go test ./...

if [ "$target" = "all" ] || [ "$target" = "win-x64" ]; then
    mkdir -p /out/win-x64/native
    CGO_ENABLED=1 GOOS=windows GOARCH=amd64 CC=x86_64-w64-mingw32-gcc \
        go build -buildmode=c-shared -o /out/win-x64/native/streq_wg.dll .
    rm -f /out/win-x64/native/streq_wg.h
    echo "Built runtimes/win-x64/native/streq_wg.dll"
fi

if [ "$target" = "all" ] || [ "$target" = "linux-x64" ]; then
    mkdir -p /out/linux-x64/native
    CGO_ENABLED=1 GOOS=linux GOARCH=amd64 CGO_LDFLAGS="-Wl,-z,nodelete" \
        go build -buildmode=c-shared -o /out/linux-x64/native/libstreq_wg.so .
    rm -f /out/linux-x64/native/libstreq_wg.h
    echo "Built runtimes/linux-x64/native/libstreq_wg.so"
fi
EOF
