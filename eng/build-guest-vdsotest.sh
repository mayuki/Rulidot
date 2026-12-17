#!/usr/bin/env bash
# Builds tests/guest/vdsotest/vdsotest.c, the guest's check of the kernel's vDSO, into artifacts/guest/vdsotest/vdsotest:
# a static AArch64 program without a C library, for the tests of tests/Rulidot.Test (VdsoTests), which are skipped
# without it, and for trying it by hand:
#   Rulidot.Cli --distro none --cpus 2 --mount artifacts/guest/vdsotest:/t:ro --exec '/t/vdsotest 1000 4'
#
# It needs a compiler for AArch64 and nothing else: clang with ld.lld (any clang has the target), or
# aarch64-linux-gnu-gcc. CC in the environment names another.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source="$root/tests/guest/vdsotest/vdsotest.c"
out="$root/artifacts/guest/vdsotest"
flags=(-O2 -static -nostdlib -ffreestanding -fno-builtin -fno-stack-protector -fno-pic -mgeneral-regs-only
  -mno-outline-atomics -Wall -Wextra -Werror -Wl,--build-id=none)
mkdir -p "$out"
if [[ -n "${CC:-}" ]]; then
  $CC "${flags[@]}" -o "$out/vdsotest" "$source"
elif command -v clang >/dev/null && command -v ld.lld >/dev/null; then
  clang --target=aarch64-linux-gnu -fuse-ld=lld "${flags[@]}" -o "$out/vdsotest" "$source"
elif command -v aarch64-linux-gnu-gcc >/dev/null; then
  aarch64-linux-gnu-gcc -no-pie "${flags[@]}" -o "$out/vdsotest" "$source"
else
  echo "a compiler for AArch64 is required: clang with ld.lld, or aarch64-linux-gnu-gcc" >&2
  exit 1
fi
echo "built artifacts/guest/vdsotest/vdsotest ($(stat -c %s "$out/vdsotest") bytes)"
