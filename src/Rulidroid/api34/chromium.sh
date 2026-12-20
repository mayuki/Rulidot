#!/usr/bin/env bash
# Pin a single upstream Android ARM64 snapshot for the two live browser modes.
set -euo pipefail
cd "$(dirname "$0")"
if [[ ${1:-} == --api37 ]]; then
    shift
    . ../api37/target.properties
    dest=api37/demo/api$android_api
else
    . ../target.properties
    dest=demo/api$android_api
fi
cd ../../../artifacts/android
revision=1778589
zip_sha=47b66a41be11c6fc8d3d552fef248aeeff9fb2a0e137d61007520b69f1ec0fae
webview_sha=72344fc64de083d809a9c077cb67b4da689b684f6748a3dcdeba0ba8a45474dd
browser_sha=e012749ad64fca98eb42a325beb1d6bb5c03efe57432d19e6dcf24b6bc0dc50c
url="https://storage.googleapis.com/chromium-browser-snapshots/Android_Arm64/$revision/chrome-android.zip"
archive="chromium/$revision.zip"
case "${1:-}" in
    --webview|--chromium) ;;
    *) echo "Usage: $0 --webview|--chromium [--verify]" >&2; exit 2 ;;
esac

verify() {
    printf '%s  %s\n' "$1" "$2" | sha256sum -c -
}

if [[ ${2:-} == --verify ]]; then
    verify "$webview_sha" "$dest/SystemWebView.apk"
    if [[ $1 == --chromium ]]; then verify "$browser_sha" "$dest/ChromePublic.apk"; fi
    exit 0
fi

: "${ANDROID_HOME:?Set ANDROID_HOME to the SDK directory}"
mkdir -p chromium "$dest"
tmp=$(mktemp -d chromium/stage.XXXXXX)
trap 'rm -rf "$tmp"' EXIT
if [[ -f $archive ]]; then
    verify "$zip_sha" "$archive"
else
    echo "Downloading Chromium Android ARM64 revision $revision (450 MB)"
    curl --fail --show-error --silent --location --proto '=https' --retry 2 --output "$tmp/archive.zip" "$url"
    verify "$zip_sha" "$tmp/archive.zip"
    mv "$tmp/archive.zip" "$archive"
fi

stage() {
    unzip -p "$archive" "chrome-android/apks/$1" > "$tmp/$1"
    verify "$2" "$tmp/$1"
    "$ANDROID_HOME/build-tools/${BUILD_TOOLS:-30.0.3}/apksigner" verify --min-sdk-version "$android_api" "$tmp/$1"
    mv "$tmp/$1" "$dest/$1"
}
stage SystemWebView.apk "$webview_sha"
if [[ $1 == --chromium ]]; then stage ChromePublic.apk "$browser_sha"; fi
