# Pinned linux/amd64 builder image for streq_wg (win-x64 via mingw-w64 + linux-x64 via native gcc).
# Built with `--platform linux/amd64` so Linux cgo builds also work on ARM64 hosts (via QEMU/Rosetta).
# To pin strictly by digest, pass `--build-arg GO_IMAGE=golang:1.23.6-bookworm@sha256:...`.
ARG GO_IMAGE=golang:1.23.6-bookworm
FROM --platform=linux/amd64 ${GO_IMAGE}

RUN apt-get update -qq \
    && apt-get install -y -qq --no-install-recommends gcc gcc-mingw-w64-x86-64 \
    && rm -rf /var/lib/apt/lists/*
