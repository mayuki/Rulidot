#!/usr/bin/env bash
# Build the guest files only. No Android system binaries are copied.
set -euo pipefail
cd "$(dirname "$0")"
. ./target.properties
target=api$android_api
out=../../artifacts/android
bundle="$out/demo/$target"
# These DSOs resolve their imports against the image's bionic. Zig provides
# arm64 Linux headers only. The standalone helpers use static musl.
build_library() {
    local name=${1##*/}
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c "$1.c" -o "$out/$name.o"
    zig cc -target aarch64-linux-musl -nostdlib -shared -Wl,--hash-style=both \
        "$out/$name.o" -o "$out/demo/${2:-$1}.so"
}
build_helpers() {
    local name
    for name in "$@"; do
        zig cc -target aarch64-linux-musl -Os -static -s "$target/$name.c" -o "$bundle/$name"
    done
}
build_layers() {
    # Keep compiler-rt's libc shims out of SurfaceFlinger's symbol scope.
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c "$target/layers.c" -o "$out/layers.o"
    zig ld.lld -shared --hash-style=both "$out/layers.o" -o "$bundle/layers.so"
}
copy_scripts() {
    mkdir -p "$bundle"
    cp api23/guest.sh binder-test.sh "$out/demo/"
    cp target.properties live.sh "$target"/{image,guest,adb,selinux,services,check-services,offline,apps,check-apps}.sh "$bundle/"
}
case "${1:-}" in
    --scripts) copy_scripts; exit 0 ;;
    --adb)
        copy_scripts
        build_helpers adb-init properties bootlog
        exit 0 ;;
    --gpu)
        copy_scripts
        build_layers
        exec bash build.sh --dex ;;
    --counter) exec bash apps/build.sh counter ;;
    --keyboard)
        copy_scripts
        bash build.sh --dex
        exec bash apps/build.sh keyboard ;;
    --https|--webview|--chromium)
        bash build.sh --keyboard
        bash "$target/build-ethernet.sh"
        build_library "$target/ipv4"
        build_helpers bootlog dnsproxy
        if [[ $1 == --https ]]; then exec bash apps/build.sh https; fi
        build_helpers properties
        build_library "$target/chromium-memfd"
        bash "$target/chromium.sh" "$1"
        exec bash apps/build.sh webview ;;
    ""|--dex) ;;
    *) echo "Usage: $0 [--scripts|--dex|--adb|--gpu|--keyboard|--counter|--https|--webview|--chromium]" >&2; exit 2 ;;
esac

: "${ANDROID_HOME:?Set ANDROID_HOME to the Android SDK directory}"
platform="$ANDROID_HOME/platforms/android-23/android.jar"
d8="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/d8"
mkdir -p "$out/classes" "$out/demo"
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$platform" -d "$out/classes" AndroidDemo.java Wayland.java BinderDemo.java \
    LiveDisplay.java "$target"/{DisplayPlatform,SurfaceDemo,OfflineNetd}.java
"$d8" --min-api 23 --lib "$platform" --output "$out/demo" \
    "$out/classes/AndroidDemo.class" "$out/classes/Wayland.class" "$out/classes"/BinderDemo*.class \
    "$out/classes"/{DisplayPlatform,SurfaceDemo,OfflineNetd,LiveDisplay}.class

if [[ ${1:-} == --dex ]]; then exit 0; fi

mkdir -p "$bundle"
bash apps/build.sh keyboard
build_library api23/bridge bridge
build_library "$target/manager"
build_library "$target/ipv4"
build_layers
build_helpers properties zygote bootlog adb-init dnsproxy binder-context
# The JNI declarations come from the Linux JDK. Use a direct dependency on
# libc.so for the APEX linker namespace. The guest resolves it to bionic.
jdk=${JAVA_HOME:-$(dirname "$(dirname "$(readlink -f "$(command -v java)")")")}
jni=${JNI_INCLUDE_DIR:-$jdk/include}
if [[ -f "$jni/jni.h" && -f "$jni/linux/jni_md.h" ]]; then
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector \
        -fno-builtin-memcmp -fno-builtin-bcmp -I"$jni" -I"$jni/linux" \
        -c "$target/offline.c" -o "$out/offline.o"
    zig cc -target aarch64-linux-musl -shared -lc -Wl,--hash-style=both \
        "$out/offline.o" -o "$bundle/offline.so"
elif [[ -f "$bundle/offline.so" ]]; then
    echo "Cannot rebuild offline.so. Set JNI_INCLUDE_DIR to the Linux JDK include directory." >&2
    exit 1
else
    echo "Skipping offline.so. For --offline, set JNI_INCLUDE_DIR to the Linux JDK include directory." >&2
fi

copy_scripts
