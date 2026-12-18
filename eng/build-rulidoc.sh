#!/usr/bin/env bash
# Builds rulidoc, the container agent in the guest (src/Rulidot.Containers/Sandboxes/Agent/rulidoc.c), into
# src/Rulidot.Containers/Sandboxes/Agent/rulidoc, which the repository carries and Rulidot.Containers embeds: a static
# AArch64 program without a C library (the guest's processor, whatever the host's). Run it after changing the source
# and commit the two together: the binary holds the hash of the source it was built from (rulidoc version), and
# the test TheRepositorysRulidocIsBuiltFromItsSource says when it is stale.
#
# It needs a compiler for AArch64 and nothing else: clang with ld.lld (any clang has the target), or
# aarch64-linux-gnu-gcc. CC in the environment names another.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dir="$root/src/Rulidot.Containers/Sandboxes/Agent"
source="$dir/rulidoc.c"
# (the hash of the source with its line endings as git keeps them)
hash=$(tr -d '\r' < "$source" | sha256sum | cut -d' ' -f1)
flags=(-Os -static -nostdlib -ffreestanding -fno-builtin -fno-stack-protector -fno-pic -mgeneral-regs-only
  -mno-outline-atomics -fno-asynchronous-unwind-tables -fno-unwind-tables -Wall -Wextra -Werror
  -Wl,--build-id=none -Wl,-s -DRULIDOC_SOURCE="\"$hash\"")
if [[ -n "${CC:-}" ]]; then
  $CC "${flags[@]}" -o "$dir/rulidoc" "$source"
elif command -v clang >/dev/null && command -v ld.lld >/dev/null; then
  clang --target=aarch64-linux-gnu -fuse-ld=lld "${flags[@]}" -o "$dir/rulidoc" "$source"
elif command -v aarch64-linux-gnu-gcc >/dev/null; then
  aarch64-linux-gnu-gcc -no-pie "${flags[@]}" -o "$dir/rulidoc" "$source"
else
  echo "a compiler for AArch64 is required: clang with ld.lld, or aarch64-linux-gnu-gcc" >&2
  exit 1
fi
echo "built src/Rulidot.Containers/Sandboxes/Agent/rulidoc ($(stat -c %s "$dir/rulidoc") bytes, source $hash)"
