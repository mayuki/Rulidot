#!/bin/sh
# Builds what x86-64 code in the guest needs and is tried with (docs/x64-native.md) into artifacts/x64native: the
# loader (arm64, clang with the AArch64 target), test programs of x86-64's (gcc, static, with glibc's libc.a), and
# BusyBox of Alpine's x86_64 (downloaded).
#
#   eng/x64native/build.sh
set -eu
here="$(cd "$(dirname "$0")" && pwd)"
out="$here/../../artifacts/x64native"
mkdir -p "$out"
clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector -fuse-ld=lld \
    -Wl,--image-base=0xa00000000000 -Wl,--build-id=none -o "$out/x64-loader" "$here/x64-loader.c"
gcc -nostdlib -static -o "$out/hello" "$here/tests/hello.S"
gcc -O2 -static -o "$out/check" "$here/tests/check.c" -lpthread
gcc -O2 -static -o "$out/bench" "$here/tests/bench.c"
if [ ! -f "$out/busybox" ]; then
    apk_dir="$(mktemp -d)"
    index="https://dl-cdn.alpinelinux.org/alpine/v3.21/main/x86_64"
    name="$(curl -fsSL "$index/APKINDEX.tar.gz" | tar -xzO APKINDEX | awk '/^P:busybox-static$/{p=1} p&&/^V:/{print "busybox-static-" substr($0,3) ".apk"; exit}')"
    curl -fsSL -o "$apk_dir/busybox.apk" "$index/$name"
    tar -xzf "$apk_dir/busybox.apk" -C "$apk_dir" bin/busybox.static 2>/dev/null
    cp "$apk_dir/bin/busybox.static" "$out/busybox"
    rm -rf "$apk_dir"
fi
ls -la "$out"
