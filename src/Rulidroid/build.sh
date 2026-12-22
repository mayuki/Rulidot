#!/usr/bin/env bash
# Build the guest files only. No Android system binaries are copied.
set -euo pipefail
cd "$(dirname "$0")"
# A full build targets the desktop by default. Keep the older incremental
# builder options for the API 34 and Canvas probes.
if [[ $# == 0 || $1 == --api37 || $1 == --https || $1 == --webview || $1 == --chromium || $1 == --prebuilt ]]; then
    . ./api37/target.properties
    if [[ ${1:-} == --api37 ]]; then shift; fi
    network=
    case "${1:-}" in
        --https|--webview|--chromium|--prebuilt) network=$1; shift ;;
    esac
    if [[ $# != 0 ]]; then
        echo "Usage: build.sh --api37 [--https|--webview|--chromium|--prebuilt]" >&2
        exit 2
    fi
else
    if [[ ${1:-} == --api34 ]]; then shift; fi
    . ./api34/target.properties
fi
target=api$android_api
rulidroid=.
. ./bundle.sh
out=../../artifacts/android
if [[ $target == api37 ]]; then out="$out/api37"; fi
bundle="$out/demo/$target"
# These DSOs resolve their imports against the image's bionic. Zig provides
# arm64 Linux headers only. The standalone helpers use static musl.
build_library() {
    local name=${1##*/}
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c "$1.c" -o "$out/$name.o"
    zig cc -target aarch64-linux-musl -nostdlib -shared -s -Wl,--hash-style=both \
        "$out/$name.o" -o "$out/demo/${2:-$target/$name}.so"
}
build_helpers() {
    local name
    local flags=
    if [[ $target == api37 ]]; then flags=-DRULIDROID_API37; fi
    for name in "$@"; do
        zig cc -target aarch64-linux-musl -Os -static -s $flags "$framework_dir/$name.c" -o "$bundle/$name"
    done
}
build_layers() {
    # Keep compiler-rt's libc shims out of SurfaceFlinger's symbol scope.
    local engine=$framework_dir
    if [[ $target == api37 ]]; then engine=framework/api37; fi
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -Icommon -c "$engine/layers.c" -o "$out/layers.o"
    zig ld.lld -shared -s --hash-style=both "$out/layers.o" -o "$bundle/layers.so"
}
copy_scripts() {
    mkdir -p "$bundle"
    cp api23/guest.sh binder-test.sh "$out/demo/"
    cp "${guest_sources[@]}" "$bundle/"
}
build_apex() {
    local platform="${ANDROID_HOME:?Set ANDROID_HOME}/platforms/android-23/android.jar"
    local dir="$out/apex"
    mkdir -p "$dir" "$bundle"
    java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
        -bootclasspath "$platform" -d "$dir" "$framework_dir/ReadOnlyApexService.java"
    # The shared service uses reflection on both images. It needs only API 34 bytecode.
    "$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/d8" --min-api 34 --lib "$platform" \
        --output "$dir" "$dir/ReadOnlyApexService.class"
    cp "$dir/classes.dex" "$bundle/apex.dex"
    build_library "$framework_dir/installd-storage"
}
case "${1:-}" in
    --scripts) copy_scripts; exit 0 ;;
    --apex)
        build_apex
        build_helpers bootlog
        copy_scripts
        exit 0 ;;
    --adb)
        copy_scripts
        build_library "$framework_dir/ipv4"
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
        build_library "$framework_dir/ipv4"
        build_helpers bootlog dnsproxy
        if [[ $1 == --https ]]; then exec bash apps/build.sh https; fi
        build_helpers properties
        build_library "$framework_dir/chromium-memfd"
        bash "$target/chromium.sh" "$1"
        exec bash apps/build.sh webview ;;
    ""|--dex) ;;
    *) echo "Usage: $0 [--api37|--scripts|--dex|--apex|--adb|--gpu|--keyboard|--counter|--https|--webview|--chromium]" >&2; exit 2 ;;
esac

: "${ANDROID_HOME:?Set ANDROID_HOME to the Android SDK directory}"
platform="$ANDROID_HOME/platforms/android-23/android.jar"
d8="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/d8"
mkdir -p "$out/classes" "$out/demo"
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$platform" -d "$out/classes" AndroidDemo.java Wayland.java BinderDemo.java \
    common/LiveDisplay.java "$framework_dir"/{DisplayPlatform,SurfaceDemo,OfflineNetd}.java
"$d8" --min-api 23 --lib "$platform" --output "$out/demo" \
    "$out/classes/AndroidDemo.class" "$out/classes/Wayland.class" "$out/classes"/BinderDemo*.class \
    "$out/classes"/{DisplayPlatform,SurfaceDemo,OfflineNetd,LiveDisplay}.class

if [[ ${1:-} == --dex ]]; then exit 0; fi

mkdir -p "$bundle"
build_apex
if [[ $target == api37 ]]; then
    bash apps/build.sh keyboard --api37
    bash apps/build.sh counter --api37
    bash apps/build.sh gles --api37
    bash apps/build.sh storage --api37
    bash apps/build.sh devnet --api37
    bash apps/build.sh media --api37
    if [[ -n $network ]]; then
        bash api34/build-ethernet.sh --api37
        bash apps/build.sh https --api37
        if [[ $network != --https ]]; then
            build_library "$framework_dir/chromium-memfd"
            if [[ $network != --prebuilt ]]; then bash api34/chromium.sh --api37 "$network"; fi
            bash apps/build.sh webview --api37
        fi
    fi
    build_library framework/api37/kernel-config
    # bionic exports dlopen and dlsym from libdl. Only the SONAME is
    # needed here. The guest loader uses Android's own library.
    zig cc -target aarch64-linux-musl -nostdlib -shared -s -Wl,-soname,libdl.so \
        -x c /dev/null -o "$out/libdl.so"
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector \
        -c framework/api37/audio-primary.c -o "$out/audio-primary.o"
    zig cc -target aarch64-linux-musl -shared -s -lc -Wl,--hash-style=both,--no-as-needed \
        "$out/audio-primary.o" "$out/libdl.so" -o "$bundle/audio-primary.so"
    # Use libc++ v1 headers for the SDK's std::string ABI. Link to bionic at runtime.
    zig c++ -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -fno-exceptions -fno-rtti \
        -c framework/api37/codec-buffers.cpp -o "$out/codec-buffers.o"
    zig cc -target aarch64-linux-musl -nostdlib -shared -s -Wl,--hash-style=both \
        "$out/codec-buffers.o" -o "$bundle/codec-buffers.so"
    build_library framework/api37/browser-angle
    # The loader resolves the real stable-C mapper on the vendor partition.
    # Link against its SONAME without copying an SDK library to the host.
    zig cc -target aarch64-linux-musl -nostdlib -shared -s -Wl,-soname,mapper.minigbm.so \
        framework/api37/mapper-link.c -o "$out/mapper.minigbm.so"
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector -c framework/api37/gralloc.c -o "$out/gralloc.o"
    zig cc -target aarch64-linux-musl -shared -s -lc -Wl,--hash-style=both "$out/gralloc.o" \
        "$out/mapper.minigbm.so" -o "$bundle/gralloc.so"
    (cd ../../kernel/android && sha256sum -c SHA256SUMS)
    gzip -n -c ../../kernel/android/linux.config >"$bundle/config.gz"
else
    bash apps/build.sh keyboard
fi
build_library api23/bridge bridge
build_library "$framework_dir/manager"
build_library "$framework_dir/ipv4"
build_layers
build_helpers properties zygote bootlog adb-init dnsproxy binder-context
# Linux and macOS JDKs supply compatible LP64 JNI declarations. Zig still
# targets arm64 Linux. The guest's APEX linker resolves libc.so to bionic.
jdk=${JAVA_HOME:-$(dirname "$(dirname "$(readlink -f "$(command -v java)")")")}
jni=${JNI_INCLUDE_DIR:-$jdk/include}
if [[ -f "$jni/jni.h" && ( -f "$jni/linux/jni_md.h" || -f "$jni/darwin/jni_md.h" ) ]]; then
    zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector \
        -fno-builtin-memcmp -fno-builtin-bcmp -I"$jni" -I"$jni/linux" -I"$jni/darwin" \
        -c "framework/$target/offline.c" -o "$out/offline.o"
    zig cc -target aarch64-linux-musl -shared -s -lc -Wl,--hash-style=both \
        "$out/offline.o" -o "$bundle/offline.so"
    if [[ $target == api37 ]]; then
        zig cc -target aarch64-linux-musl -O2 -fPIC -fno-stack-protector \
            -I"$jni" -I"$jni/linux" -I"$jni/darwin" -c framework/api37/canvas.c -o "$out/canvas.o"
        zig ld.lld -shared -s --hash-style=both "$out/canvas.o" -o "$bundle/canvas.so"
    fi
elif [[ -f "$bundle/offline.so" ]]; then
    echo "Cannot rebuild offline.so. Set JNI_INCLUDE_DIR to the Linux or macOS JDK include directory." >&2
    exit 1
else
    echo "Skipping offline.so. For --offline, set JNI_INCLUDE_DIR to the Linux or macOS JDK include directory." >&2
fi

copy_scripts

# Only our guest code and the matching compressed kernel configuration.
# Never copy an entire local build directory (third-party APKs, test tools).
if [[ $target == api37 && $network == --prebuilt ]]; then
    dest=api37/prebuilt
    mkdir -p "$dest"
    files=(adb-init apex.dex audio-primary.so binder-context bootlog browser-angle.so canvas.so
           chromium-memfd.so codec-buffers.so config.gz counter.apk devnet.apk dnsproxy ethernet.dex gles.apk
           gralloc.so https.apk installd-storage.so ipv4.so kernel-config.so
           keyboard.apk layers.so media.apk offline.so properties storage.apk webview.apk zygote)
    cp "$out/demo/classes.dex" "$dest/"
    for file in "${files[@]}"; do cp "$bundle/$file" "$dest/"; done
    (cd "$dest" && sha256sum classes.dex "${files[@]}" > SHA256SUMS)
fi
