#!/usr/bin/env bash
# Build an ordinary, permission-free Android app with a throwaway debug key.
set -euo pipefail
cd "$(dirname "$0")"
: "${ANDROID_HOME:?Set ANDROID_HOME to the SDK directory}"
jar="$ANDROID_HOME/platforms/android-23/android.jar"
tools="$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}"
out="$PWD/../../../../artifacts/android/demo/api34/counter.apk"
mkdir -p "$(dirname "$out")"
temp=$(mktemp -d)
trap 'rm -rf "$temp"' EXIT
mkdir -p "$temp/classes"
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$jar" -d "$temp/classes" CounterActivity.java
"$tools/d8" --min-api 23 --lib "$jar" --output "$temp" "$temp"/classes/org/rulidot/counter/*.class
"$tools/aapt2" link --manifest AndroidManifest.xml -I "$jar" -o "$temp/app.apk"
zip -q -j "$temp/app.apk" "$temp/classes.dex"
"$tools/zipalign" 4 "$temp/app.apk" "$temp/aligned.apk"
keytool -genkeypair -keystore "$temp/debug.p12" -storetype PKCS12 -storepass android \
    -keyalg RSA -keysize 2048 -alias debug -validity 365 -dname "CN=Rulidot demo"
"$tools/apksigner" sign --ks "$temp/debug.p12" --ks-pass pass:android \
    --v4-signing-enabled false --out "$out" "$temp/aligned.apk"
"$tools/apksigner" verify --verbose "$out"
