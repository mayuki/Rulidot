"""Prepare the release sections for bundling and optionally generate guest boot comparisons."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
PATCHES = ROOT / "kernel/guest/init"
BOX = "kw/layer/usr/bin/kwbox"
RC = "kw/layer/usr/lib/kw/rc"
XORG = "kw/layer/etc/X11/xorg.conf.d/20-kw-input.conf"


def leb(data, at):
    value = shift = 0
    while True:
        byte = data[at]
        at += 1
        value |= (byte & 0x7F) << shift
        if byte < 0x80:
            return value, at
        shift += 7


def custom_sections(data):
    """(name, contents) for each custom section of a module."""
    if data[:8] != b"\0asm\1\0\0\0":
        raise ValueError("not a WebAssembly module")
    at = 8
    while at < len(data):
        kind = data[at]
        size, at = leb(data, at + 1)
        if kind == 0:
            length, name_at = leb(data, at)
            yield data[name_at:name_at + length].decode(), data[name_at + length:at + size]
        at += size


def input_labels(config):
    for device in (b"keyboard", b"mouse", b"tablet"):
        old = b'Identifier "kwinput ' + device + b'"'
        if config.count(old) != 1:
            raise ValueError(f"unexpected X.Org input configuration for {device!r}")
        config = config.replace(old, b'Identifier "Rulidot ' + device + b'"')
    return config


def camera_labels(rc):
    """The rc script's udev entry for the camera, by the names of the rulidot-cam device."""
    for old, new, count in ((b'[ "$n" = kwcam ]', b'[ "$n" = rulidot-cam ]', 1),
                            (b"platform-kwcam", b"platform-rulidot-cam", 3),
                            (b"ID_V4L_PRODUCT=unkernel host camera", b"ID_V4L_PRODUCT=Rulidot host camera", 1)):
        if rc.count(old) != count:
            raise ValueError(f"unexpected camera entry in the rc script for {old!r}")
        rc = rc.replace(old, new)
    return rc


def entries(archive):
    pos = 0
    while archive[pos:pos+6] == b"070701":
        size = int(archive[pos+54:pos+62], 16)
        length = int(archive[pos+94:pos+102], 16)
        name = archive[pos+110:pos+109+length].decode()
        if name in (BOX, RC, "init", XORG) and int(archive[pos+14:pos+22], 16) & 0o170000 != 0o100000:
            raise ValueError(f"expected a regular file for {name}")
        start = (pos + 110 + length + 3) & ~3
        yield name, pos, start, start + size
        if name == "TRAILER!!!":
            return
        pos = (start + size + 3) & ~3
    raise ValueError("invalid newc archive")


def replace(archive, changes):
    # Preserve all headers except c_filesize, along with untouched padding.
    result = bytearray()
    prev = 0
    pending = dict(changes)
    for name, pos, start, end in entries(archive):
        if name in pending:
            value = pending.pop(name)
            result.extend(archive[prev:pos+54])
            result.extend(f"{len(value):08X}".encode())
            result.extend(archive[pos+62:start])
            result.extend(value)
            result.extend(bytes(-len(value) % 4))
            prev = (end + 3) & ~3
    if pending:
        raise ValueError(f"missing files: {list(pending)}")
    result.extend(archive[prev:])
    return bytes(result)


def patch_scripts(files, patches):
    changes = {}
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp)
        scripts = {"init": "init", "rc": RC}
        for script, key in scripts.items():
            (work / script).write_bytes(files[key])
        for patch in patches:
            subprocess.run(["git", "apply", "--no-index", "--whitespace=error-all",
                            PATCHES / (patch + ".patch")], cwd=work, check=True,
                           env=dict(os.environ, GIT_CEILING_DIRECTORIES=str(work.parent)))
        for script, key in scripts.items():
            subprocess.run(["sh", "-n", script], cwd=work, check=True)
            content = (work / script).read_bytes()
            if content != files[key]:
                changes[key] = content
    expected = {"init"} if patches else set()
    if "group" in patches:
        expected.add(RC)
    if changes.keys() != expected:
        raise ValueError(f"unexpected script changes for {patches}: {list(changes)}")
    return changes


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    parser.add_argument("kwbox", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--baseline", type=Path, help="also create benchmark images using this previous kwbox")
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    release = json.loads((ROOT / "upstream/manifest.json").read_text())["release"]
    blob = args.bundle.read_bytes()
    if hashlib.sha256(blob).hexdigest() != release["bundle"]["sha256"]:
        raise ValueError("release bundle differs from upstream/manifest.json")
    sections = dict(custom_sections(blob))
    for name in ("cmdline", "datadisk"):
        (args.out / name).write_bytes(sections["unkernel." + name])
    original = sections["unkernel.initrd"]
    files = {key: original[start:end] for key, _, start, end in entries(original)}
    box = args.kwbox.read_bytes()
    variants = [("both", ["group", "fast"])]
    if args.baseline:
        variants = [("base", []), ("box", []), ("group", ["group"]), ("fast", ["fast"])] + variants
    for name, patches in variants:
        changes = {BOX: args.baseline.read_bytes() if name == "base" else box,
                   XORG: input_labels(files[XORG])}
        changes.update(patch_scripts(files, patches))
        changes[RC] = camera_labels(changes.get(RC, files[RC]))
        archive = replace(original, changes)
        if {key: archive[start:end] for key, _, start, end in entries(archive)} != {**files, **changes}:
            raise ValueError("unexpected change in initramfs")
        if name == "both":
            (args.out / "initrd").write_bytes(archive)
        if args.baseline:
            (args.out / (name + ".cpio")).write_bytes(archive)
        print(name, len(archive), hashlib.sha256(archive).hexdigest(), *changes)


if __name__ == "__main__":
    main()
