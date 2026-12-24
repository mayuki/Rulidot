#!/usr/bin/env bash
# Builds tests/guest/fbmap/fbmap.c, the guest's check of a mapped /dev/fb0, into artifacts/guest/fbmap/fbmap: a static
# AArch64 program without a C library, for the tests of tests/Rulidot.Test (FramebufferTests), which skip the mapping
# without it.
#
# It needs a compiler for AArch64 and nothing else: clang with ld.lld (any clang has the target), or
# aarch64-linux-gnu-gcc. CC in the environment names another.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source="$root/tests/guest/fbmap/fbmap.c"
out="$root/artifacts/guest/fbmap"
flags=(-O2 -static -nostdlib -ffreestanding -fno-builtin -fno-stack-protector -fno-pic -mgeneral-regs-only
  -Wall -Wextra -Werror -Wl,--build-id=none)
mkdir -p "$out"
if [[ -n "${CC:-}" ]]; then
  $CC "${flags[@]}" -o "$out/fbmap" "$source"
elif command -v clang >/dev/null && command -v ld.lld >/dev/null; then
  clang --target=aarch64-linux-gnu -fuse-ld=lld "${flags[@]}" -o "$out/fbmap" "$source"
elif command -v aarch64-linux-gnu-gcc >/dev/null; then
  aarch64-linux-gnu-gcc -no-pie "${flags[@]}" -o "$out/fbmap" "$source"
else
  echo "a compiler for AArch64 is required: clang with ld.lld, or aarch64-linux-gnu-gcc" >&2
  exit 1
fi
echo "built artifacts/guest/fbmap/fbmap ($(stat -c %s "$out/fbmap") bytes)"
