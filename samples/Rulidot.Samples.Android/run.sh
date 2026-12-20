#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
out="$PWD/artifacts/android"
export RULIDOT_ANDROID_DEMO_DIR="$out/demo"
api=23
framework=
offline=
apps=
guest=/demo/guest.sh
if [[ ${1:-} == --api34 ]]; then
    shift
    api=34
    unset RULIDOT_ANDROID_COUNTER RULIDOT_ANDROID_NETWORK RULIDOT_ANDROID_HTTPS RULIDOT_ANDROID_WEBVIEW RULIDOT_ANDROID_CHROMIUM
    unset RULIDOT_ANDROID_DATA RULIDOT_ANDROID_DROP_TEST RULIDOT_ANDROID_SNAPSHOT RULIDOT_ANDROID_GPU
    adb_key=${RULIDOT_ANDROID_ADB_KEY:-}
    unset RULIDOT_ANDROID_ADB_KEY RULIDOT_ANDROID_ADB_TEST
    persist=
    guest=/demo/api34/guest.sh
    if [[ -z ${RULIDOT_ANDROID_IMAGE_DIR:-} && -f "$out/arm64-v8a/system.img" ]]; then
        export RULIDOT_ANDROID_IMAGE_DIR="$out/arm64-v8a"
    fi
    # The Android guest needs the matching saved CPU with TBI. Do not pick
    # up a stale local Binder build or change the default Debian kernel.
    if [[ -z ${RULIDOT_KERNEL:-} ]]; then
        (cd kernel/android && sha256sum -c SHA256SUMS)
        export RULIDOT_KERNEL="$PWD/kernel/android/unkernel.wasm"
        if [[ $(uname -s) == Darwin && $(uname -m) == arm64 ]]; then
            export RULIDOT_HYPERVISOR="${RULIDOT_HYPERVISOR:-auto}"
        fi
    fi
    required=("$RULIDOT_KERNEL" "${RULIDOT_KERNEL%.wasm}.cil.dll" "$out/demo/api34"/{properties,guest.sh})
    if [[ ${1:-} == --live || ${1:-} == --live-test ]]; then
        adb=
        args=()
        for arg in "$@"; do
            if [[ $arg == --adb ]]; then adb=1; else args+=("$arg"); fi
        done
        set -- "${args[@]}"
        if [[ ${!#} == --snapshot ]]; then
            export RULIDOT_ANDROID_SNAPSHOT=1
            required+=("$out/demo/api34/live.sh")
            persist=1
            set -- "${@:1:$#-1}"
        fi
        if [[ ${!#} == --persist ]]; then
            persist=1
            set -- "${@:1:$#-1}"
        fi
        if [[ ${!#} == --gpu ]]; then
            export RULIDOT_ANDROID_GPU=1
            required+=("$out/demo/api34/layers.so")
            set -- "${@:1:$#-1}"
        fi
        if [[ -n $persist && $1 == --live ]]; then
            export RULIDOT_ANDROID_DATA="$out/userdata/android14.img"
        fi
        if [[ $# == 2 && $1 == --live-test && $2 == --drop-apk && -n $persist ]]; then
            export RULIDOT_ANDROID_DROP_TEST=1
            required+=("$out/demo/api34/counter.apk")
        elif [[ $# == 2 && $2 == --counter ]]; then
            export RULIDOT_ANDROID_COUNTER=1
            required+=("$out/demo/api34/counter.apk")
        elif [[ $# == 2 && ( $2 == --network || $2 == --https || $2 == --webview || $2 == --chromium ) ]]; then
            export RULIDOT_ANDROID_NETWORK=1
            required+=("$out/demo/api34"/{dnsproxy,ipv4.so,ethernet.dex})
            if [[ $2 == --https ]]; then
                export RULIDOT_ANDROID_HTTPS=1
                required+=("$out/demo/api34/https.apk")
            elif [[ $2 == --webview || $2 == --chromium ]]; then
                bash samples/Rulidot.Samples.Android/api34/chromium.sh "$2" --verify || {
                    echo "Run samples/Rulidot.Samples.Android/build.sh $2 first." >&2
                    exit 1
                }
                required+=("$out/demo/api34/chromium-memfd.so")
                if [[ $2 == --chromium ]]; then
                    export RULIDOT_ANDROID_CHROMIUM=1
                else
                    export RULIDOT_ANDROID_WEBVIEW=1
                    required+=("$out/demo/api34/webview.apk")
                fi
            fi
        elif [[ $# != 1 ]]; then
            echo "Usage: $0 --api34 $1 [--counter|--network|--https|--webview|--chromium] [--adb] [--gpu] [--persist] [--snapshot]" >&2
            if [[ $1 == --live-test ]]; then echo "       $0 --api34 --live-test --drop-apk (--persist|--snapshot)" >&2; fi
            exit 2
        fi
        if [[ -n $adb ]]; then
            required+=("$out/demo/api34"/{adb.sh,adb-init})
            if [[ -z ${RULIDOT_ADB:-} ]]; then
                for tool in "${ANDROID_HOME:-$out/sdk}/platform-tools/adb" "$out/sdk/platform-tools/adb" adb; do
                    if command -v "$tool" >/dev/null 2>&1; then export RULIDOT_ADB="$tool"; break; fi
                done
            fi
            if [[ -z $adb_key ]]; then
                adb_key="${ANDROID_USER_HOME:-$HOME/.android}/adbkey.pub"
                # Let the SDK provision its normal host key on first use.
                if [[ ! -f $adb_key && -n ${RULIDOT_ADB:-} ]]; then "$RULIDOT_ADB" start-server; fi
            fi
            if [[ ! -r $adb_key ]]; then
                echo "Missing $adb_key. Install SDK Platform-Tools and start adb, or set RULIDOT_ANDROID_ADB_KEY to adbkey.pub." >&2
                exit 1
            fi
            export RULIDOT_ANDROID_ADB_KEY="$adb_key"
            if [[ $1 == --live-test ]]; then
                export RULIDOT_ANDROID_ADB_PORT="${RULIDOT_ANDROID_ADB_PORT:-0}"
                if [[ $# == 1 ]]; then
                    : "${RULIDOT_ADB:?Install SDK Platform-Tools to run the ADB test}"
                    export RULIDOT_ANDROID_ADB_TEST=1
                    required+=("$out/demo/api34/counter.apk")
                fi
            fi
        fi
    fi
    if [[ -z ${1:-} || ${1:-} == --test ]]; then
        required+=("$out/demo/api34/manager.so")
    else
        required+=("$out/demo/api34/selinux.sh")
    fi
    case "${1:-}" in
        --binder) required+=("$out/demo/api34/binder-context") ;;
        --apps|--settings|--boot|--boot-trace|--live|--live-test) apps=1; offline=1; framework=1 ;;
        --offline) offline=1; framework=1 ;;
        --framework) framework=1 ;;
    esac
    if [[ ${1:-} == --zygote || ${1:-} == --system-server || -n $framework ]]; then
        required+=("$out/demo/api34/zygote")
    fi
    if [[ ${1:-} == --system-server || -n $framework ]]; then
        required+=("$out/demo/api34"/{services.sh,check-services.sh})
    fi
    if [[ -n $framework ]]; then
        export RULIDOT_ANDROID_WAYDROID_DIR="${RULIDOT_ANDROID_WAYDROID_DIR:-$out/waydroid}"
        vendor=$RULIDOT_ANDROID_WAYDROID_DIR
        required+=("$vendor/vendor.img")
    fi
    if [[ -n $offline ]]; then
        required+=("$out/demo/api34"/{offline.sh,offline.so})
    fi
    if [[ -n $apps ]]; then
        required+=("$out/demo/api34"/{apps.sh,bootlog,check-apps.sh})
    fi
else
    required=("$out/demo"/{bridge.so,guest.sh})
fi
export RULIDOT_ANDROID_API="$api"
export RULIDOT_ANDROID_IMAGE_DIR="${RULIDOT_ANDROID_IMAGE_DIR:-${ANDROID_HOME:?Set ANDROID_HOME}/system-images/android-$api/default/arm64-v8a}"
for file in "$RULIDOT_ANDROID_IMAGE_DIR/system.img" "$out/demo/classes.dex" "${required[@]}"; do
    if [[ ! -f "$file" ]]; then
        echo "Missing $file. See samples/Rulidot.Samples.Android/README.md." >&2
        exit 1
    fi
done

if (( api == 34 )); then
    # This revision has known linear logical partition extents in super.
    expected=250ee9bb4e87b7beb5755a3b6984822bcf4335cd2d80701ac2e5ce9fb9da105d
    actual=$(sha256sum "$RULIDOT_ANDROID_IMAGE_DIR/system.img")
    [[ ${actual%% *} == "$expected" ]] || { echo "Expected the arm64-v8a-34_r04.zip system image" >&2; exit 1; }
fi

# The API 34 saved assembly contains the matching CPU. The normal build
# places a different CPU beside the application, so build a separate host.
launch() {
    local project=$1
    shift
    if (( api == 34 )); then
        local dir="$project/bin/api34/Release/net10.0"
        if [[ ${RULIDOT_ANDROID_NO_BUILD:-0} != 1 ]]; then
            dotnet build "$project" -c Release -m:1 -p:BaseOutputPath=bin/api34/ \
                -p:RulidotKernelCpuBeside=false -p:RulidotExternalKernel=true \
                -p:CreateHardLinksForCopyLocalIfPossible=true
        elif [[ ! -f "$dir/${project##*/}.dll" ]]; then
            echo "Missing API 34 host. Unset RULIDOT_ANDROID_NO_BUILD for the initial build." >&2
            exit 1
        fi
        # On macOS the hypervisor entitlement belongs to the signed apphost.
        # Running its DLL through dotnet also prevents the native JIT fallback.
        if [[ $(uname -s) == Darwin ]]; then
            exec "$dir/${project##*/}" "$@"
        fi
        exec dotnet "$dir/${project##*/}.dll" "$@"
    fi
    exec dotnet run --project "$project" -c Release -- "$@"
}

case "${1:-}" in
    --binder|--zygote|--system-server|--framework|--offline|--apps|--settings|--boot|--boot-trace|--live|--live-test)
        if [[ $1 != --binder && $api != 34 ]]; then echo "Use --api34 $1" >&2; exit 2; fi
        if [[ $1 == --binder && ! -f "$out/demo/binder-test.sh" ]]; then echo "Run build.sh first" >&2; exit 1; fi
        kernel="${RULIDOT_KERNEL:-$out/kernel/unkernel.wasm}"
        [[ -f "$kernel" ]] || { echo "Build the kernel with eng/build-kernel.sh --binder first" >&2; exit 1; }
        memory=1536
        # Keep the array nonempty with nounset on macOS Bash 3.2.
        mounts=(--mount "$RULIDOT_ANDROID_IMAGE_DIR:/images:ro" --mount "$out/demo:/demo:ro")
        if [[ $1 == --system-server || $1 == --framework ]]; then memory=2048; fi
        if [[ -n $framework ]]; then
            if [[ -n $offline ]]; then memory=3072; fi
            expected=6dbf79ef655804c3f5d6eebbcac13108fe3bb8c2448bae4c04528a63920ff533
            actual=$(sha256sum "$vendor/vendor.img")
            [[ ${actual%% *} == "$expected" ]] || { echo "Expected Waydroid arm64 MAINLINE 20261022 vendor.img" >&2; exit 1; }
            if [[ $1 == --live ]]; then
                launch samples/Rulidot.Samples.Android
            fi
            mkdir -p "$out/screenshots"
            frames=$(mktemp -d "$out/screenshots/${1#--}.XXXXXX")
            echo "SurfaceFlinger capture directory: $frames"
            if [[ $1 == --live-test ]]; then
                export RULIDOT_ANDROID_LIVE_TEST="$frames"
                # Never run automated input against the interactive profile.
                if [[ -n $persist ]]; then export RULIDOT_ANDROID_DATA="$frames/android14.img"; fi
                launch tests/Rulidot.Desktop.Avalonia.Test -class Rulidot.Desktop.Avalonia.Test.AndroidLiveTests
            fi
            mounts+=(--mount "$vendor:/vendor-sdk:ro" --mount "$frames:/frames")
        fi
        # Use the bundled initramfs, with the Android disk image attached read-only.
        launch src/Rulidot.Cli \
            --kernel "$kernel" --mem "$memory" --no-net --distro "$RULIDOT_ANDROID_IMAGE_DIR/system.img" \
            --append 'console=hvc0 rdinit=/init kw.root=base' \
            "${mounts[@]}" --exec "sh $guest $1"
        ;;
    --test)
        export RULIDOT_ANDROID_SCREENSHOTS="$out/screenshots"
        if (( api == 34 )); then launch tests/Rulidot.Desktop.Avalonia.Test; fi
        exec dotnet test --project tests/Rulidot.Desktop.Avalonia.Test -c Release
        ;;
    "")
        launch src/Rulidot.Desktop.Avalonia \
            --no-gl --no-sound --no-precompile --data "$out/debian-data.img" \
            --mount-ro "$RULIDOT_ANDROID_IMAGE_DIR" /images --mount-ro "$out/demo" /demo \
            --run-root "unshare -m sh $guest"
        ;;
    *) echo "Usage: $0 [--api34] [--test|--binder|--zygote|--system-server|--framework|--offline|--apps|--settings|--boot|--boot-trace|--live [--counter|--network|--https|--webview|--chromium]|--live-test [--counter|--network|--https|--webview|--chromium]]" >&2; exit 2 ;;
esac
