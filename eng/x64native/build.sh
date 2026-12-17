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
clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fuse-ld=lld -o "$out/now" "$here/tests/now.c"
gcc -nostdlib -static -o "$out/hello" "$here/tests/hello.S"
gcc -O2 -static -o "$out/check" "$here/tests/check.c" -lpthread
gcc -O2 -static -o "$out/bench" "$here/tests/bench.c"
for t in fp mem str calls; do gcc -O2 -static -o "$out/$t" "$here/tests/$t.c"; done
if [ ! -f "$out/busybox" ]; then
    apk_dir="$(mktemp -d)"
    index="https://dl-cdn.alpinelinux.org/alpine/v3.21/main/x86_64"
    name="$(curl -fsSL "$index/APKINDEX.tar.gz" | tar -xzO APKINDEX | awk '/^P:busybox-static$/{p=1} p&&/^V:/{print "busybox-static-" substr($0,3) ".apk"; exit}')"
    curl -fsSL -o "$apk_dir/busybox.apk" "$index/$name"
    tar -xzf "$apk_dir/busybox.apk" -C "$apk_dir" bin/busybox.static 2>/dev/null
    cp "$apk_dir/bin/busybox.static" "$out/busybox"
    rm -rf "$apk_dir"
fi
# Alpine's x86_64 root file system (musl, dynamic: ld-musl-x86_64.so.1), for chroot in the guest: as the archive,
# which is unpacked in the guest (a mount of a host directory keeps no symbolic links)
if [ ! -f "$out/alpine.tar.gz" ]; then
    rel="https://dl-cdn.alpinelinux.org/alpine/v3.21/releases/x86_64"
    name="$(curl -fsSL "$rel/latest-releases.yaml" | awk '/file: alpine-minirootfs-.*-x86_64.tar.gz/ { print $2; exit }')"
    curl -fsSL -o "$out/alpine.tar.gz" "$rel/$name"
fi
# The scripts that the guest runs them with (/x64 is where they are mounted)
cp "$here/setup.sh" "$here/alpine-chroot.sh" "$here/tests/workloads.sh" "$out/"
ls -la "$out"
