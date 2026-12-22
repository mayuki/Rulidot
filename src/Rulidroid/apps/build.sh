#!/usr/bin/env bash
# Keep the debug signer stable so Android can update a saved installation.
set -euo pipefail
case "${1:-}" in
    counter|gles|https|webview|keyboard|storage|media|ipc|devnet) app=$1 ;;
    *) echo "Usage: $0 counter|gles|https|webview|keyboard|storage|media|ipc|devnet" >&2; exit 2 ;;
esac
cd "$(dirname "$0")"
. ../api34/target.properties
cd "$app"
: "${ANDROID_HOME:?Set ANDROID_HOME to the SDK directory}"
jar="$ANDROID_HOME/platforms/android-23/android.jar"
tools="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}"
base="$PWD/../../../../artifacts/android"
if [[ ${2:-} == --api37 ]]; then
    out="$base/api37/demo/api37/$app.apk"
else
    out="$base/demo/api$android_api/$app.apk"
fi
mkdir -p "$(dirname "$out")"
mkdir -p -m 700 "$base/signing"
key="$base/signing/$app.p12"
temp=$(mktemp -d "$base/signing/build.XXXXXX")
trap 'rm -rf "$temp"' EXIT
mkdir -p "$temp/classes"
sources=(*.java)
if [[ $app == counter && ${2:-} == --api37 && ${3:-} == --canvas-benchmark ]]; then
    # Keep the stress workload out of the normal APK and saved user profiles.
    demo="$base/api37/demo"
    bench="$base/api37/canvas-demo"
    mkdir -p "$bench/api37"
    cp "$demo/classes.dex" "$bench/"
    for file in "$demo/api37/"*; do
        case "$file" in */keyboard.apk) ;; *.apk) continue ;; esac
        if [[ -f $file ]]; then cp "$file" "$bench/api37/"; fi
    done
    out="$bench/api37/counter.apk"
    sed '/private int count;/a\
        private final CanvasWorkload workload = new CanvasWorkload();
    /c.drawColor(ink);/a\
            workload.draw(c);
    ' CounterActivity.java >"$temp/CounterActivity.java"
    sources=("$temp/CounterActivity.java" ../../tests/CanvasWorkload.java)
fi
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$jar" -d "$temp/classes" "${sources[@]}"
"$tools/d8" --min-api 23 --lib "$jar" --output "$temp" "$temp"/classes/org/rulidot/"$app"/*.class
set --
if [[ -d res ]]; then
    "$tools/aapt2" compile --dir res -o "$temp/res.zip"
    set -- "$temp/res.zip"
fi
"$tools/aapt2" link --manifest AndroidManifest.xml -I "$jar" -o "$temp/app.apk" "$@"
zip -q -j "$temp/app.apk" "$temp/classes.dex"
"$tools/zipalign" 4 "$temp/app.apk" "$temp/aligned.apk"
if [[ ! -f "$key" ]]; then
    keytool -genkeypair -keystore "$temp/debug.p12" -storetype PKCS12 -storepass android \
        -keyalg RSA -keysize 2048 -alias debug -validity 10000 -dname "CN=Rulidot demo"
    chmod 600 "$temp/debug.p12"
    ln "$temp/debug.p12" "$key" || [[ -f "$key" ]]
fi
"$tools/apksigner" sign --ks "$key" --ks-pass pass:android \
    --v4-signing-enabled false --out "$out" "$temp/aligned.apk"
"$tools/apksigner" verify --verbose "$out"
