# streq-wg (Stream D / CLOUD-27)

Userspace WireGuard (`wireguard-go`) + gVisor `netstack` packaged as a C-shared library for
`OpenIPC.Viewer.Infrastructure.Streq.NativeOverlayTunnel`. Allows the viewer to dial cameras on
`10.80.x.y` directly without root privileges or a kernel TUN interface.

## Licenses

- `golang.zx2c4.com/wireguard`: **MIT**
- `gvisor.dev/gvisor`: **Apache-2.0**

Both are permissive and compatible with OpenIPC Viewer.

## Build (requires Go 1.22+ and a C compiler)

```sh
# Fetch module sums once
go mod tidy

# Windows x64
CGO_ENABLED=1 GOOS=windows GOARCH=amd64 go build -buildmode=c-shared -o ../../runtimes/win-x64/native/streq_wg.dll .

# Linux x64 (out-of-process pure-Go helper binary; avoids Go/CoreCLR signal & TLS conflicts)
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -o ../../runtimes/linux-x64/native/streq-wg-helper .

# macOS arm64
CGO_ENABLED=1 GOOS=darwin GOARCH=arm64 go build -buildmode=c-shared -o ../../runtimes/osx-arm64/native/libstreq_wg.dylib .

# Android arm64 (with NDK clang)
CGO_ENABLED=1 GOOS=android GOARCH=arm64 CC=$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin/aarch64-linux-android24-clang \
  go build -buildmode=c-shared -o ../../runtimes/android-arm64/native/libstreq_wg.so .
```
