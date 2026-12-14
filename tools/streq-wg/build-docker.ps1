# Cross-builds streq_wg native libraries (win-x64 and/or linux-x64) inside a pinned linux/amd64
# Docker builder image without requiring Go or MinGW on the host.
# Note: on ARM64 hosts, Docker uses QEMU/Rosetta emulation for the linux/amd64 container.
#
# Usage:
#   pwsh tools/streq-wg/build-docker.ps1            # builds win-x64 + linux-x64
#   pwsh tools/streq-wg/build-docker.ps1 win-x64    # builds win-x64 only
#   pwsh tools/streq-wg/build-docker.ps1 linux-x64  # builds linux-x64 only
param(
    [ValidateSet("all", "win-x64", "linux-x64")]
    [string]$Target = "all",
    [string]$BuilderImage = "streq-wg-builder:1.23.6"
)

$ErrorActionPreference = "Stop"
$ScriptDir = (Resolve-Path $PSScriptRoot).Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..\..")).Path
$OutDir = Join-Path $RepoRoot "runtimes"

if (-not (Test-Path $OutDir)) {
    New-Item -ItemType Directory -Path $OutDir | Out-Null
}

docker build --platform linux/amd64 -t $BuilderImage -f (Join-Path $ScriptDir "Dockerfile") $ScriptDir
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$script = @'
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
'@

# Normalize to LF before passing to Linux bash.
$scriptLf = $script.Replace("`r`n", "`n")

docker run --rm --platform linux/amd64 `
    -e HOME=/tmp -e GOCACHE=/tmp/go-cache -e GOPATH=/tmp/go `
    -v "${ScriptDir}:/src:ro" `
    -v "${OutDir}:/out" `
    $BuilderImage bash -c $scriptLf -- $Target
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
