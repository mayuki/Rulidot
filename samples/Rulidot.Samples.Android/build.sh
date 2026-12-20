#!/usr/bin/env bash
# Build the guest files only. No Android system binaries are copied.
set -euo pipefail
cd "$(dirname "$0")"
out=../../artifacts/android
# These DSOs resolve their imports against the image's bionic. Zig provides
# arm64 Linux headers only. The standalone helpers use static musl.
build_library() {
    local name=${1##*/}
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c "$1.c" -o "$out/$name.o"
    zig cc -target aarch64-linux-musl -nostdlib -shared -Wl,--hash-style=both \
        "$out/$name.o" -o "$out/demo/$1.so"
}
build_helpers() {
    local name
    for name in "$@"; do
        zig cc -target aarch64-linux-musl -Os -static -s "api34/$name.c" -o "$out/demo/api34/$name"
    done
}
build_layers() {
    # Keep compiler-rt's libc shims out of SurfaceFlinger's symbol scope.
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c api34/layers.c -o "$out/layers.o"
    zig ld.lld -shared --hash-style=both "$out/layers.o" -o "$out/demo/api34/layers.so"
}
copy_scripts() {
    mkdir -p "$out/demo/api34"
    cp guest.sh binder-test.sh "$out/demo/"
    cp api34/{guest,live,adb,selinux,services,check-services,offline,apps,check-apps}.sh "$out/demo/api34/"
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
    --counter) exec bash api34/build-apk.sh counter ;;
    --keyboard)
        copy_scripts
        bash build.sh --dex
        exec bash api34/build-apk.sh keyboard ;;
    --https|--webview|--chromium)
        bash build.sh --keyboard
        bash api34/build-ethernet.sh
        build_library api34/ipv4
        build_helpers bootlog dnsproxy
        if [[ $1 == --https ]]; then exec bash api34/build-apk.sh https; fi
        build_helpers properties
        build_library api34/chromium-memfd
        bash api34/chromium.sh "$1"
        exec bash api34/build-apk.sh webview ;;
    ""|--dex) ;;
    *) echo "Usage: $0 [--scripts|--dex|--adb|--gpu|--keyboard|--counter|--https|--webview|--chromium]" >&2; exit 2 ;;
esac

: "${ANDROID_HOME:?Set ANDROID_HOME to the Android SDK directory}"
platform="$ANDROID_HOME/platforms/android-23/android.jar"
d8="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/d8"
mkdir -p "$out/classes" "$out/demo"
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$platform" -d "$out/classes" AndroidDemo.java Wayland.java BinderDemo.java \
    api34/SurfaceDemo.java api34/OfflineNetd.java api34/LiveDisplay.java
"$d8" --min-api 23 --lib "$platform" --output "$out/demo" \
    "$out/classes/AndroidDemo.class" "$out/classes/Wayland.class" "$out/classes"/BinderDemo*.class \
    "$out/classes/SurfaceDemo.class" "$out/classes/OfflineNetd.class" "$out/classes/LiveDisplay.class"

if [[ ${1:-} == --dex ]]; then exit 0; fi

mkdir -p "$out/demo/api34"
bash api34/build-apk.sh keyboard
build_library bridge
build_library api34/manager
build_library api34/ipv4
build_layers
build_helpers properties zygote bootlog adb-init dnsproxy binder-context
# The JNI declarations come from the Linux JDK. Use a direct dependency on
# libc.so for the APEX linker namespace. The guest resolves it to bionic.
jdk=${JAVA_HOME:-$(dirname "$(dirname "$(readlink -f "$(command -v java)")")")}
jni=${JNI_INCLUDE_DIR:-$jdk/include}
if [[ -f "$jni/jni.h" && -f "$jni/linux/jni_md.h" ]]; then
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector \
        -fno-builtin-memcmp -fno-builtin-bcmp -I"$jni" -I"$jni/linux" \
        -c api34/offline.c -o "$out/offline.o"
    zig cc -target aarch64-linux-musl -shared -lc -Wl,--hash-style=both \
        "$out/offline.o" -o "$out/demo/api34/offline.so"
elif [[ -f "$out/demo/api34/offline.so" ]]; then
    echo "Cannot rebuild offline.so. Set JNI_INCLUDE_DIR to the Linux JDK include directory." >&2
    exit 1
else
    echo "Skipping offline.so. For --offline, set JNI_INCLUDE_DIR to the Linux JDK include directory." >&2
fi

copy_scripts
