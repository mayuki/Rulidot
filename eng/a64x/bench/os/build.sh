#!/usr/bin/env bash
# Builds the programs of docs/process-start-performance.md into out/: osb and the least program for the aarch64
# guest (gcc-aarch64-linux-gnu, libc6-dev-arm64-cross) and for the x64 host, and vex-mix for the host; sysr for the
# guest (rounds of a system call beside a reference loop, which abr.py compares builds by); sharedcore for the guest
# (which rounds of a system call had the host's core to themselves); and clockbench for the
# guest (docs/guest-cpu-engine.md, The guest's clocks without a system call); and for the host hostnoise (what the host
# does to a loop with no Rulidot at all) and refault (what giving memory back and touching it again costs it).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="$here/out"
mkdir -p "$out"
aarch64-linux-gnu-gcc -O2 -static -o "$out/osb.a64" "$here/osb.c" -lpthread
aarch64-linux-gnu-gcc -O2 -static -o "$out/sysr.a64" "$here/sysr.c"
aarch64-linux-gnu-gcc -O2 -static -o "$out/sharedcore.a64" "$here/sharedcore.c"
aarch64-linux-gnu-gcc -O2 -static -o "$out/clockbench.a64" "$here/clockbench.c"
aarch64-linux-gnu-gcc -O2 -static -nostdlib -ffreestanding -o "$out/true.a64" "$here/true.c"
gcc -O2 -static -o "$out/osb.x64" "$here/osb.c" -lpthread
gcc -O2 -static -nostdlib -ffreestanding -o "$out/true.x64" "$here/true.c"
if [[ "$(uname -m)" == x86_64 ]]; then gcc -O2 -o "$out/vex-mix" "$here/vex-mix.c"; gcc -O2 -o "$out/hostnoise" "$here/hostnoise.c"; fi
if [[ "$(uname -s)" == Linux ]]; then gcc -O2 -o "$out/refault" "$here/refault.c"; fi
cp "$here/run-osb.sh" "$here/sysr.sh" "$here/shell-loops.sh" "$here/deb-loops.sh" "$here/shell-work.sh" "$here/ext4-work.sh" "$out/"
