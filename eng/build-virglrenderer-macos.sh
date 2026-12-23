#!/usr/bin/env bash
# Build the CGL host renderer in this checkout. No Homebrew, Mesa or X11 runtime.
set -euo pipefail
if [[ $(uname -sm) != "Darwin arm64" ]]; then
    echo "Run on Apple silicon with the Xcode command line tools and Python 3." >&2
    exit 1
fi
eng=$(cd "$(dirname "$0")" && pwd)
# Rulidroid can stage the build in a private directory until it succeeds.
root="${1:-$eng/../artifacts/virglrenderer}"
out="$root/osx-arm64"
mkdir -p "$out/licenses"
work=$(mktemp -d "$root/build-cgl.XXXXXX")
trap 'rm -rf "$work"' EXIT
cd "$work"
mkdir subprojects
source_tree() {
    local name=$1 url=$2 digest=$3
    curl -fLsS --retry 3 "$url" -o "$name.tar"
    echo "$digest  $name.tar" | shasum -a 256 -c -
    mkdir "subprojects/$name"
    tar xf "$name.tar" -C "subprojects/$name" --strip-components=1
}

source_tree epoxy https://download.gnome.org/sources/libepoxy/1.5/libepoxy-1.5.10.tar.xz \
    072cda4b59dd098bba8c2363a6247299db1fa89411dc221c8b81b8ee8192e623
source_tree virglrenderer https://deb.debian.org/debian/pool/main/v/virglrenderer/virglrenderer_1.3.0.orig.tar.bz2 \
    088040d130eaa0458a978fe7867fbfb1fcf1fdff52bf3b27a00658828bc4189f

# Apple supports fragment coordinate layout in core GLSL 1.50, but rejects
# the extension directive emitted by virglrenderer 1.3.0 (e.g. in Settings).
# Also preserve integer vertex inputs in the OpenGL 4.1 path. Skia uses
# them for glyph atlas coordinates and otherwise draws no text.
# CGL supports ordinary texture storage but needs glTexImage2DMultisample
# for MSAA. Use that path for both format probing and resource allocation.
# CGL rejects mipmap parameters on multisample textures (GL_INVALID_ENUM).
patch -d subprojects/virglrenderer -p1 < "$eng/virglrenderer-cgl.patch"

python3 -m venv venv
export PATH="$work/venv/bin:$PATH"
python3 -m pip install --disable-pip-version-check meson==1.11.2 ninja==1.13.2 pyyaml==6.0.3
cat >meson.build <<'EOF'
project('rulidot-virgl', 'c', default_options: ['buildtype=release'])
epoxy = subproject('epoxy', default_options: ['x11=false', 'tests=false', 'default_library=static'])
meson.override_dependency('epoxy', epoxy.get_variable('libepoxy_dep'))
subproject('virglrenderer', default_options: ['platforms=[]'])
EOF
meson setup build --wrap-mode=nodownload
lib=libvirglrenderer.1.dylib
target="subprojects/virglrenderer/src/$lib"
ninja -C build "$target"
for name in epoxy virglrenderer; do
    cp "subprojects/$name/COPYING" "$out/licenses/$name.txt"
done
mv "build/$target" "$out/$lib"
echo "Built $out/$lib"
