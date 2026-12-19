#!/usr/bin/env bash
# Prepare a read-only guest mount on the host. No packages are installed.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out="$here/../../artifacts/vp9"
tmp=$(mktemp -d /tmp/vp9.XXXXXX)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"

# Pin the arm64 encoder and its runtime, including the loader for guests without glibc.
pool=https://snapshot.debian.org/archive/debian/20261218T000000Z/pool/main
unpack() {
    local file=${1##*/}
    curl -fsSL --retry 2 "$pool/$1" -o "$file"
    echo "$2  $file" | sha256sum -c -
    dpkg-deb -x "$file" root
}
unpack g/glibc/libc6_2.41-12+deb13u6_arm64.deb \
    ebcfd639bfc151e63d4826ea573aebc2a1cda2e0558b544fe712ea0fbd58ac30
unpack g/gcc-14/libgcc-s1_14.2.0-19_arm64.deb \
    1108bc87879833d6d9a145f22a4a15cddb34e065b4b5f4b97bee586adbac2851
unpack g/gcc-14/libstdc++6_14.2.0-19_arm64.deb \
    6669b0c52a2e7c6af9adfdabce3ff6e286065cdfbc7b85280862b5f799daebee
unpack libv/libvpx/libvpx9_1.15.0-2.1+deb13u1_arm64.deb \
    96b7d384a6f090cf11f4634a9ad443a767ce7fa930b9b3136c27886a17e21d41
unpack libv/libvpx/vpx-tools_1.15.0-2.1+deb13u1_arm64.deb \
    9ec6fca9a65038d3f2b5ec415e8520e9f628b460d6dd6b47c9bfe04ca622f7d3

# Y4M header and 24 CIF frames. Some servers ignore the range request.
bytes=3649724
curl -fsSL --retry 2 --range "0-$((bytes - 1))" https://media.xiph.org/video/derf/y4m/foreman_cif.y4m -o clip
head -c "$bytes" clip > foreman.y4m
echo 'dec205f6b1eac0494bf3c3d86789c0c2558d3db932b69dad4a4dd8fc74098e5c  foreman.y4m' | sha256sum -c -

mkdir -p "$out"
cp -L root/usr/lib/aarch64-linux-gnu/{ld-linux-aarch64.so.1,libc.so.6,libm.so.6,libgcc_s.so.1,libstdc++.so.6,libvpx.so.9} \
    root/usr/bin/vpxenc foreman.y4m "$here/workloads/vp9-run.sh" "$out/"
