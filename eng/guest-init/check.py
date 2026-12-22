"""Check the guest state after the timed command, comparing it to the stock image."""
import argparse
import difflib
import os
from pathlib import Path
import subprocess
import tempfile

CHECK = r"""
set -e
export PATH=/run/kw-lower/bin
cat /run/kw-base
hostname
cat /proc/sys/net/ipv4/ping_group_range
for dir in /dev /proc /sys /run /dev/pts /dev/shm /sys/fs/cgroup /tmp; do
    mountpoint -q "$dir"
    awk -v dir="$dir" '$2 == dir { print $2, $3, $4 }' /proc/mounts
done
stat -c '%n %a %u %g' /run /run/lock /tmp /dev/shm /dev/pts /dev/fuse /dev/udmabuf
for file in /dev/fd /dev/stdin /dev/stdout /dev/stderr; do readlink "$file"; done
if [ -d /proc/sys/fs/binfmt_misc ]; then cat /proc/sys/fs/binfmt_misc/wasi; fi
if [ -e /sys/class/net/eth0 ]; then ip addr show eth0 | grep 'inet 10.0.2.15/'; fi
echo aslr=$(cat /proc/sys/kernel/randomize_va_space)
if mountpoint -q /data; then echo data-mounted; fi
"""

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("binary", type=Path)
parser.add_argument("images", type=Path)
parser.add_argument("--alpine")
parser.add_argument("--debian")
args = parser.parse_args()


def compare(case, cpus, *, distro=None, name="", append="", data=False, offline=False):
    reference = None
    for v in ("base", "box", "group", "fast", "both"):
        env = {k: v for k, v in os.environ.items() if not k.startswith(("INITBENCH_", "RULIDOT_CPU_"))}
        env.update(INITBENCH_CHECK=CHECK, INITBENCH_APPEND=append, RULIDOT_HYPERVISOR="off")
        if distro:
            env["INITBENCH_DISTRO"] = distro
        if offline:
            env["INITBENCH_OFFLINE"] = "1"
        with tempfile.TemporaryDirectory() as work:
            if data:
                env["INITBENCH_DATA"] = str(Path(work) / "data.img")
            p = subprocess.run([args.binary.resolve(), args.images / (v + ".cpio"), str(cpus)],
                               text=True, capture_output=True, timeout=60, env=env)
        if p.returncode:
            raise RuntimeError(f"{case} {v}\n{p.stdout}\n{p.stderr[-1800:]}")
        state = p.stdout.splitlines()[1:]
        if (f"name={name}" not in state or ("data-mounted" in state) != data or
                ("aslr=2" in state) != ("kw.aslr=1" in append) or
                any("inet 10.0.2.15/" in s for s in state) == offline):
            raise ValueError(f"{case} {v}\n{p.stdout}")
        if reference is None:
            reference = state
        elif reference != state:
            raise ValueError("\n".join(difflib.unified_diff(reference, state, "base", v, lineterm="")))
    print(case, "OK", *[x for x in reference if x.startswith(("name=", "upper=", "why=", "aslr="))], flush=True)


compare("base", 1)
compare("smp", 2)
compare("offline", 4, offline=True, append="kw.root=base kw.aslr=1")
compare("ext4", 1, data=True)
if args.alpine:
    compare("alpine", 1, distro=args.alpine, name="alpine")
    compare("base with image", 1, distro=args.alpine, append="kw.root=base")
    compare("overlay", 2, distro=args.alpine, name="alpine", data=True)
if args.debian:
    compare("debian", 1, distro=args.debian, name="debian")
