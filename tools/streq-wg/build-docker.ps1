# Cross-builds streq_wg native libraries (win-x64 and/or linux-x64) inside Docker
# without requiring Go or MinGW on the host.
#
# Usage:
#   pwsh tools/streq-wg/build-docker.ps1            # builds win-x64 + linux-x64
#   pwsh tools/streq-wg/build-docker.ps1 win-x64    # builds win-x64 only
param(
    [ValidateSet("all", "win-x64", "linux-x64")]
    [string]$Target = "all"
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path

$cmd = @"
set -euo pipefail
apt-get update -qq && apt-get install -y -qq --no-install-recommends gcc gcc-mingw-w64-x86-64 >/dev/null
cd /src/tools/streq-wg
go mod tidy
go test ./...
if [ "$Target" = "all" ] || [ "$Target" = "win-x64" ]; then
    mkdir -p /src/runtimes/win-x64/native
    CGO_ENABLED=1 GOOS=windows GOARCH=amd64 CC=x86_64-w64-mingw32-gcc \
        go build -buildmode=c-shared -o /src/runtimes/win-x64/native/streq_wg.dll .
    rm -f /src/runtimes/win-x64/native/streq_wg.h
    echo "Built runtimes/win-x64/native/streq_wg.dll"
fi
if [ "$Target" = "all" ] || [ "$Target" = "linux-x64" ]; then
    mkdir -p /src/runtimes/linux-x64/native
    CGO_ENABLED=1 GOOS=linux GOARCH=amd64 \
        go build -buildmode=c-shared -o /src/runtimes/linux-x64/native/libstreq_wg.so .
    rm -f /src/runtimes/linux-x64/native/libstreq_wg.h
    echo "Built runtimes/linux-x64/native/libstreq_wg.so"
fi
"@

docker run --rm -v "${RepoRoot}:/src" golang:1.23-bookworm bash -c $cmd
