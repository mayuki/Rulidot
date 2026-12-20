#!/usr/bin/env bash
# Only the privileged guest helper uses the API 34 System API stubs.
set -euo pipefail
cd "$(dirname "$0")"
. ../target.properties
out=../../../artifacts/android
stubs="$out/framework-connectivity.jar"
sha256=96253a10982a7d4c388fc92f88b5803c39c289d5ec0e2a234f9f6244b69add27
platform="${ANDROID_HOME:?Set ANDROID_HOME}/platforms/android-23/android.jar"
temp=$(mktemp -d)
trap 'rm -rf "$temp"' EXIT
if [[ ! -f $stubs ]]; then
    url=https://android.googlesource.com/platform/prebuilts/sdk/+/refs/heads/android$android_release-release/$android_api/system/framework-connectivity.jar
    curl -fsSL --retry 2 --max-time 60 "$url?format=TEXT" | base64 --decode >"$temp/framework-connectivity.jar"
    echo "$sha256  $temp/framework-connectivity.jar" | sha256sum -c -
    cp "$temp/framework-connectivity.jar" "$stubs"
fi
echo "$sha256  $stubs" | sha256sum -c -
java -m jdk.compiler/com.sun.tools.javac.Main -encoding UTF-8 -source 8 -target 8 -Xlint:-options \
    -bootclasspath "$stubs:$platform" -d "$temp" "../framework/api$android_api/EthernetAgent.java"
"$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/d8" --min-api "$android_api" --lib "$platform" \
    --output "$temp" "$temp/EthernetAgent.class"
# Compile against the same System API surface for both runtime versions.
dest="$out/demo/api$android_api"
if [[ ${1:-} == --api37 ]]; then dest="$out/api37/demo/api37"; fi
cp "$temp/classes.dex" "$dest/ethernet.dex"
