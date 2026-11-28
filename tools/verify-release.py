#!/usr/bin/env python3
"""Validate a packaged desktop release before it reaches users.

Exists because a past linux-x64 release archive shipped byte-corrupt: from 43%
into the apphost every remaining byte was the filler 0x7155D4, so the bundle
header read back as major=num_files=0x7155D400 and the app died on launch with

    Failure processing application bundle; possible file corruption.
    Arithmetic overflow while reading bundle.

Nothing in either pipeline noticed. This script is that missing check — it
reproduces what the .NET apphost's own bundle reader does, one layer at a time:

  1. archive integrity  — gzip trailer / zip CRCs (catches truncation)
  2. member walk        — catches junk appended after the last entry
  3. bundle manifest    — marker, header sanity, and every entry's offset+size
                          against the real file size

Exit code is non-zero on any failure, so it works as a CI gate as-is.

Usage:  tools/verify-release.py openipc-viewer-linux-x64.tar.gz
        tools/verify-release.py openipc-viewer-win-x64.zip
        tools/verify-release.py path/to/OpenIPC.Viewer.Desktop     (bare apphost)
"""
import os
import shutil
import struct
import sys
import tempfile
import zipfile
import zlib

# bundle_marker_t::placeholder from runtime/src/native/corehost/bundle. The
# 8 bytes right before it hold the int64 offset of the bundle header.
SIG = bytes([0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
             0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
             0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
             0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae])
TYPES = {0: "unknown", 1: "assembly", 2: "native", 3: "deps.json",
         4: "runtimeconfig", 5: "symbols"}
APPHOST = "OpenIPC.Viewer.Desktop"

failures = []


def fail(msg):
    failures.append(msg)
    print("  FAIL  " + msg)


def ok(msg):
    print("  ok    " + msg)


# --------------------------------------------------------------------------- #
# layer 1+2: archive                                                           #
# --------------------------------------------------------------------------- #

def gunzip(src, dst):
    """Decompress and report whether the gzip stream actually terminated."""
    d = zlib.decompressobj(31)
    n = 0
    with open(src, "rb") as f, open(dst, "wb") as o:
        while chunk := f.read(1 << 20):
            b = d.decompress(chunk)
            o.write(b)
            n += len(b)
    if d.eof:
        ok("gzip stream complete, {:,} bytes".format(n))
    else:
        fail("gzip stream has no trailer after {:,} bytes — archive truncated "
             "or corrupt".format(n))
    return n


def walk_tar(path, size):
    """Return [(data_offset, name, size)]; flag junk after the last member."""
    def octal(b):
        s = b.split(b"\0")[0].strip()
        return int(s, 8) if s else 0

    members, off, zeros = [], 0, 0
    with open(path, "rb") as f:
        while off + 512 <= size:
            f.seek(off)
            h = f.read(512)
            if h == b"\0" * 512:
                zeros += 1
                off += 512
                if zeros >= 2:
                    break
                continue
            if h[257:262] != b"ustar":
                fail("non-tar data at offset {:,} (magic {!r}) — {:,} bytes of "
                     "junk follow the last member"
                     .format(off, h[257:263], size - off))
                break
            name = h[:100].split(b"\0")[0].decode("utf8", "replace")
            sz = octal(h[124:136])
            members.append((off + 512, name, sz))
            off += 512 + (sz + 511) // 512 * 512
    ok("{} tar members".format(len(members)))
    return members


def carve(tar, off, size, dst):
    with open(tar, "rb") as f, open(dst, "wb") as o:
        f.seek(off)
        left = size
        while left:
            b = f.read(min(1 << 20, left))
            if not b:
                break
            o.write(b)
            left -= len(b)
    return os.path.getsize(dst)


# --------------------------------------------------------------------------- #
# layer 3: the single-file bundle                                              #
# --------------------------------------------------------------------------- #

def check_bundle(path, label):
    size = os.path.getsize(path)
    print("\n[bundle] {} ({:,} bytes)".format(label, size))
    with open(path, "rb") as f:
        magic = f.read(4)
        if magic[:4] == b"\x7fELF":
            ok("ELF executable")
        elif magic[:2] == b"MZ":
            ok("PE executable")
        else:
            fail("not an ELF/PE executable (magic {})".format(magic.hex(" ")))
            return

        # locate the bundle marker
        f.seek(0)
        found, prev, pos = [], b"", 0
        while chunk := f.read(1 << 20):
            buf = prev + chunk
            i = buf.find(SIG)
            while i != -1:
                found.append(pos - len(prev) + i)
                i = buf.find(SIG, i + 1)
            prev = buf[-len(SIG):]
            pos += len(chunk)
        if not found:
            fail("no single-file bundle marker — not a bundled apphost")
            return

        f.seek(found[0] - 8)
        hoff = int.from_bytes(f.read(8), "little")
        if not 0 < hoff < size:
            fail("bundle header offset {:,} lies outside the file ({:,}) — "
                 "the binary is truncated".format(hoff, size))
            return
        ok("bundle marker @ {:,}, header offset {:,}".format(found[0], hoff))

        f.seek(hoff)
        rd = lambda fmt, n: struct.unpack(fmt, f.read(n))[0]

        def s7():
            n = sh = 0
            while True:
                b = f.read(1)[0]
                n |= (b & 0x7f) << sh
                if not b & 0x80:
                    break
                sh += 7
            return f.read(n).decode("utf8", "replace")

        try:
            major, minor, num = rd("<I", 4), rd("<I", 4), rd("<i", 4)
            if not 1 <= major <= 16 or not 0 <= num <= 100_000:
                fail("bundle header is garbage: major={} minor={} files={} "
                     "(0x{:08x}) — the bundle region is overwritten"
                     .format(major, minor, num, major))
                return
            bundle_id = s7()
            ok("header v{}.{}, {} files, id {}".format(major, minor, num, bundle_id))
            if major >= 2:
                for _ in range(4):        # deps.json + runtimeconfig offsets
                    rd("<q", 8)
                rd("<Q", 8)               # flags

            over, extent = 0, 0
            for _ in range(num):
                off, sz = rd("<q", 8), rd("<q", 8)
                csz = rd("<q", 8) if major >= 6 else 0
                typ = f.read(1)[0]
                rel = s7()
                end = off + (csz or sz)
                extent = max(extent, end)
                if off < 0 or sz < 0 or end > size:
                    over += 1
                    if over <= 5:
                        fail("entry {} [{}] off={:,} size={:,} ends at {:,}, "
                             "past EOF".format(rel, TYPES.get(typ, typ), off,
                                               csz or sz, end))
            if over:
                fail("{} manifest entries point past the end of the file"
                     .format(over))
            else:
                ok("manifest walks clean, data extends to {:,} of {:,}"
                   .format(extent, size))
        except (struct.error, IndexError, UnicodeDecodeError) as e:
            fail("manifest unreadable ({}) — the bundle region is corrupt"
                 .format(type(e).__name__))


# --------------------------------------------------------------------------- #

def main(argv):
    if len(argv) != 2:
        print(__doc__)
        return 2
    src = argv[1]
    if not os.path.isfile(src):
        print("no such file: " + src)
        return 2

    print("[input] {} ({:,} bytes)".format(src, os.path.getsize(src)))
    work = tempfile.mkdtemp(prefix="verify-release-")
    try:
        if src.endswith((".tar.gz", ".tgz")):
            print("\n[archive]")
            tar = os.path.join(work, "release.tar")
            n = gunzip(src, tar)
            members = walk_tar(tar, n)
            hit = [m for m in members if os.path.basename(m[1]) == APPHOST]
            if not hit:
                fail("no {} member in the archive".format(APPHOST))
            else:
                off, name, size = hit[0]
                got = carve(tar, off, size, os.path.join(work, "apphost"))
                if got < size:
                    fail("{} is cut short: {:,} of {:,} bytes present"
                         .format(name, got, size))
                else:
                    check_bundle(os.path.join(work, "apphost"), name)

        elif src.endswith(".zip"):
            print("\n[archive]")
            with zipfile.ZipFile(src) as z:
                broken = z.testzip()
                if broken:
                    fail("CRC mismatch on zip entry " + broken)
                else:
                    ok("{} zip entries, all CRCs match".format(len(z.namelist())))
                hit = [n for n in z.namelist()
                       if os.path.basename(n) in (APPHOST + ".exe", APPHOST)]
                if not hit:
                    fail("no {}.exe entry in the archive".format(APPHOST))
                else:
                    out = os.path.join(work, "apphost.exe")
                    with z.open(hit[0]) as s, open(out, "wb") as o:
                        shutil.copyfileobj(s, o)
                    check_bundle(out, hit[0])
        else:
            check_bundle(src, os.path.basename(src))
    finally:
        shutil.rmtree(work, ignore_errors=True)

    print("\nVERDICT: " + ("clean" if not failures
                           else "{} problem(s) — do not ship".format(len(failures))))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
