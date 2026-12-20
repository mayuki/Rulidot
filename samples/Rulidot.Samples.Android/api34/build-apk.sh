#!/usr/bin/env bash
# Build an Android demo with a throwaway debug key.
set -euo pipefail
case "${1:-}" in
    counter|https|webview|keyboard) app=$1 ;;
    *) echo "Usage: $0 counter|https|webview|keyboard" >&2; exit 2 ;;
esac
cd "$(dirname "$0")/$app"
: "${ANDROID_HOME:?Set ANDROID_HOME to the SDK directory}"
jar="$ANDROID_HOME/platforms/android-23/android.jar"
tools="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}"
out="$PWD/../../../../artifacts/android/demo/api34/$app.apk"
mkdir -p "$(dirname "$out")"
temp=$(mktemp -d)
trap 'rm -rf "$temp"' EXIT
mkdir -p "$temp/classes"
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$jar" -d "$temp/classes" *.java
"$tools/d8" --min-api 23 --lib "$jar" --output "$temp" "$temp"/classes/org/rulidot/"$app"/*.class
set --
if [[ -d res ]]; then
    "$tools/aapt2" compile --dir res -o "$temp/res.zip"
    set -- "$temp/res.zip"
fi
"$tools/aapt2" link --manifest AndroidManifest.xml -I "$jar" -o "$temp/app.apk" "$@"
zip -q -j "$temp/app.apk" "$temp/classes.dex"
"$tools/zipalign" 4 "$temp/app.apk" "$temp/aligned.apk"
keytool -genkeypair -keystore "$temp/debug.p12" -storetype PKCS12 -storepass android \
    -keyalg RSA -keysize 2048 -alias debug -validity 365 -dname "CN=Rulidot demo"
"$tools/apksigner" sign --ks "$temp/debug.p12" --ks-pass pass:android \
    --v4-signing-enabled false --out "$out" "$temp/aligned.apk"
"$tools/apksigner" verify --verbose "$out"
