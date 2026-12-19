#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-2.0-only
# Compares arch/wasm's strncpy_from_user() and strnlen_user() (kernel/patches, 0013 and 0014) with Linux's generic
# ones (lib/), compiled from a kernel tree for the host with kstub.h, on a simulated user address space (difftest.c):
# the same results, the same bytes in the destination, and the same pages asked of kw_user_addr() in the same order,
# for strings at every alignment, across pages, before pages that cannot be read and at the end of the address space.
# Some 9 million cases, under a minute.
#
#   tests/kernel/uaccess/run.sh [LINUX]    LINUX: the kernel tree that eng/build-kernel.sh made
#                                          (default: artifacts/kernel-build/unkernel/vendor/src/linux-wasm-kernel)
#
# It needs a C compiler for the host (CC, default cc): GCC or clang.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
linux="$(cd "${1:-$root/artifacts/kernel-build/unkernel/vendor/src/linux-wasm-kernel}" && pwd)"
for f in lib/strncpy_from_user.c lib/strnlen_user.c arch/wasm/mm/strncpy_from_user.c arch/wasm/mm/strnlen_user.c \
  include/asm-generic/word-at-a-time.h; do
  [[ -f "$linux/$f" ]] || { echo "$linux/$f: not found (a tree with kernel/patches 0013 and 0014 applied?)" >&2; exit 1; }
done
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
# Every header the four files include is kstub.h, but the tree's asm-generic/word-at-a-time.h (little-endian: the
# host's C library may define __BIG_ENDIAN as a number whatever its byte order)
mkdir -p "$work/inc/linux" "$work/inc/asm"
for h in $(sed -n 's/^#include <\(linux\|asm\)\/\(.*\)>/\1\/\2/p' "$linux"/lib/strn*_user.c "$linux"/arch/wasm/mm/strn*_user.c \
  "$linux/include/asm-generic/word-at-a-time.h" | sort -u); do
  [[ $h == asm/word-at-a-time.h ]] || echo "#include \"$here/kstub.h\"" > "$work/inc/$h"
done
{ echo "#include \"$here/kstub.h\""; echo '#undef __BIG_ENDIAN'; cat "$linux/include/asm-generic/word-at-a-time.h"; } > "$work/inc/asm/word-at-a-time.h"
cc=(${CC:-cc} -O2 -g -Wall -fno-strict-aliasing -fwrapv -I "$work/inc" -c)
"${cc[@]}" -Dstrncpy_from_user=generic_strncpy_from_user -o "$work/g1.o" "$linux/lib/strncpy_from_user.c"
"${cc[@]}" -Dstrnlen_user=generic_strnlen_user -o "$work/g2.o" "$linux/lib/strnlen_user.c"
"${cc[@]}" -Dstrncpy_from_user=wasm_strncpy_from_user -o "$work/w1.o" "$linux/arch/wasm/mm/strncpy_from_user.c"
"${cc[@]}" -Dstrnlen_user=wasm_strnlen_user -o "$work/w2.o" "$linux/arch/wasm/mm/strnlen_user.c"
${CC:-cc} -O2 -g -Wall -o "$work/difftest" "$here/difftest.c" "$work"/*.o
"$work/difftest"
