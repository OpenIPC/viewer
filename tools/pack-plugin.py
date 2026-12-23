#!/usr/bin/env python3
"""Stamp a plugin folder's plugin.json with SHA-256 hashes of its own files.

The host verifies that map before it loads anything (PluginIntegrity), so a
plugin that was truncated in transit, half-overwritten by an interrupted update,
or edited after the fact is refused with a clear message instead of failing
somewhere deep in the CLR. That check only exists if the manifest carries
hashes — this script is what puts them there, and it is meant to be the last
step of building any plugin we ship.

Usage:  tools/pack-plugin.py path/to/plugin-folder            (stamp)
        tools/pack-plugin.py path/to/plugin-folder --verify   (check only)

Exit code is non-zero when a hash is missing or wrong, so --verify works as a
CI gate on a built artifact.
"""
import hashlib
import json
import os
import sys

MANIFEST = "plugin.json"
# Build leftovers that must never end up in the shipped folder, let alone hashed.
SKIP_SUFFIXES = (".pdb", ".xml")


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def collect(folder):
    """Relative path -> sha256, for every shipped file except the manifest."""
    files = {}
    for root, _, names in os.walk(folder):
        for name in sorted(names):
            full = os.path.join(root, name)
            rel = os.path.relpath(full, folder).replace(os.sep, "/")
            if rel == MANIFEST or rel.endswith(SKIP_SUFFIXES):
                continue
            files[rel] = sha256(full)
    return files


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2

    folder = argv[1]
    verify = "--verify" in argv[2:]
    manifest_path = os.path.join(folder, MANIFEST)

    if not os.path.isfile(manifest_path):
        print(f"error: no {MANIFEST} in {folder}", file=sys.stderr)
        return 1

    with open(manifest_path, encoding="utf-8") as f:
        manifest = json.load(f)

    entry = manifest.get("entryAssembly")
    if not entry:
        print(f"error: {MANIFEST} has no entryAssembly", file=sys.stderr)
        return 1
    if not os.path.isfile(os.path.join(folder, entry)):
        print(f"error: entryAssembly '{entry}' is not in the folder", file=sys.stderr)
        return 1

    actual = collect(folder)

    if verify:
        expected = manifest.get("files") or {}
        if not expected:
            print("error: manifest carries no files map — run without --verify first", file=sys.stderr)
            return 1
        problems = []
        for rel, digest in sorted(expected.items()):
            if rel not in actual:
                problems.append(f"missing: {rel}")
            elif actual[rel] != digest:
                problems.append(f"changed: {rel}")
        for rel in sorted(set(actual) - set(expected)):
            problems.append(f"unhashed extra file: {rel}")
        for p in problems:
            print(p, file=sys.stderr)
        if problems:
            return 1
        print(f"ok: {len(expected)} files match {manifest.get('id')} {manifest.get('version')}")
        return 0

    manifest["files"] = dict(sorted(actual.items()))
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2, ensure_ascii=False)
        f.write("\n")

    print(f"stamped {len(actual)} files into {manifest_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
