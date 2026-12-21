#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
out="$PWD/artifacts/android"
rulidroid=src/Rulidroid
shared="$out"
preview=false
preview_flag=
if [[ ${1:-} == --api37 ]]; then
    preview=true
    preview_flag="--api37 "
    out="$shared/api37"
    . "$rulidroid/api37/target.properties"
    if [[ -n ${RULIDOT_KERNEL:-} && ! $RULIDOT_KERNEL -ef "$PWD/kernel/android/unkernel.wasm" ]]; then
        echo "Android 17 requires the bundled kernel and matching linux.config." >&2
        exit 2
    fi
else
    . "$rulidroid/target.properties"
fi
export RULIDOT_ANDROID_DEMO_DIR="$out/demo"
target=api$android_api
bundle="$out/demo/$target"
data_image="android$android_release.img"

# Only the old Canvas and Binder invocations default to the legacy demo.
# The explicit flag is an alias for the one live target, never a path.
legacy=
case "${1:-}" in
    "--$target") shift ;;
    ""|--binder|--test) legacy=1 ;;
    --api*) echo "Unsupported target $1. This checkout targets Android $android_release (API $android_api)." >&2; exit 2 ;;
esac

framework=
offline=
apps=
persist=
if [[ -n $legacy ]]; then
    api=23
    guest=/demo/guest.sh
    required=("$out/demo"/{bridge.so,guest.sh})
else
    if [[ ${RULIDOT_ANDROID_BENCHMARK:-} == canvas ]]; then
        if [[ $preview != true || ( $1 != --live && $1 != --live-test ) || ${2:-} != --counter ||
              $* == *--persist* || $* == *--snapshot* ]]; then
            echo "The Canvas benchmark requires --api37 --live or --live-test --counter and temporary data." >&2
            exit 2
        fi
        export RULIDOT_ANDROID_BENCHMARK=1
        export RULIDOT_ANDROID_DEMO_DIR="$out/canvas-demo"
        bundle="$RULIDOT_ANDROID_DEMO_DIR/$target"
    fi
    . "$rulidroid/bundle.sh"
    . "$rulidroid/common/sdk.sh"
    . "$image_dir/image.sh"
    if [[ $preview == true ]]; then
        case "${1:-}" in
            --binder|--zygote|--system-server|--boot|--live|--live-test) ;;
            *) echo "Android 17 preview: use --binder, --zygote, --system-server, --boot, --live or --live-test." >&2; exit 2 ;;
        esac
    fi
    . "$rulidroid/vendor/graphics.sh"
    api=$android_api
    guest=/demo/$target/guest.sh
    unset RULIDOT_ANDROID_VIRGL RULIDOT_ANDROID_GLES
    unset RULIDOT_ANDROID_COUNTER RULIDOT_ANDROID_NETWORK RULIDOT_ANDROID_HTTPS RULIDOT_ANDROID_WEBVIEW RULIDOT_ANDROID_CHROMIUM
    unset RULIDOT_ANDROID_DATA RULIDOT_ANDROID_DROP_TEST RULIDOT_ANDROID_SNAPSHOT RULIDOT_ANDROID_GPU RULIDOT_ANDROID_CANVAS
    adb_key=${RULIDOT_ANDROID_ADB_KEY:-}
    unset RULIDOT_ANDROID_ADB_KEY RULIDOT_ANDROID_ADB_TEST
    if [[ -z ${RULIDOT_ANDROID_IMAGE_DIR:-} && -f "$out/arm64-v8a/system.img" ]]; then
        export RULIDOT_ANDROID_IMAGE_DIR="$out/arm64-v8a"
    fi
    # The Android guest needs the matching saved CPU with TBI. Do not pick
    # up a stale local Binder build or change the default Debian kernel.
    if [[ $preview == true || -z ${RULIDOT_KERNEL:-} ]]; then
        (cd kernel/android && sha256sum -c SHA256SUMS)
        export RULIDOT_KERNEL="$PWD/kernel/android/unkernel.wasm"
        if [[ $(uname -s) == Darwin && $(uname -m) == arm64 ]]; then
            export RULIDOT_HYPERVISOR="${RULIDOT_HYPERVISOR:-auto}"
        fi
    fi
    refresh=--scripts
    apex_refresh=--apex
    if [[ $preview == true ]]; then refresh=--api37; apex_refresh=--api37; fi
    # The original handoff predates the split and has a self-contained guest.
    # After the first refresh keep every sourced module in sync, including
    # the ones used only on resume. Never source guest artifacts on the host.
    if [[ -f "$bundle/target.properties" || -f "$bundle/image.sh" || -f "$bundle/runtime.sh" ]]; then
        for src in "${guest_sources[@]}"; do
            if ! cmp -s "$src" "$bundle/${src##*/}"; then
                echo "Guest target changed ($src). Run $rulidroid/build.sh $refresh." >&2
                exit 1
            fi
        done
    fi
    required=("$RULIDOT_KERNEL" "${RULIDOT_KERNEL%.wasm}.cil.dll" "$bundle"/{properties,guest.sh})
    if [[ ${1:-} == --live || ${1:-} == --live-test ]]; then
        adb=
        args=()
        for arg in "$@"; do
            if [[ $arg == --adb ]]; then adb=1; else args+=("$arg"); fi
        done
        set -- "${args[@]}"
        if [[ ${!#} == --snapshot ]]; then
            export RULIDOT_ANDROID_SNAPSHOT=1
            required+=("$bundle/live.sh")
            persist=1
            set -- "${@:1:$#-1}"
        fi
        if [[ ${!#} == --persist ]]; then
            persist=1
            set -- "${@:1:$#-1}"
        fi
        if [[ ${!#} == --virgl ]]; then
            if [[ $preview != true || ${RULIDOT_ANDROID_SNAPSHOT:-} == 1 ]]; then
                echo "--virgl requires --api37 without --snapshot" >&2
                exit 2
            fi
            required+=("$bundle/browser-angle.so")
            export RULIDOT_ANDROID_VIRGL=1
            set -- "${@:1:$#-1}"
            if [[ ${!#} == --gpu || ${!#} == --gpu-canvas ]]; then
                echo "--virgl is a separate rendering mode from --gpu and --gpu-canvas" >&2
                exit 2
            fi
        fi
        if [[ ${!#} == --gpu-canvas ]]; then
            if [[ $preview != true ]]; then
                echo "--gpu-canvas requires --api37" >&2
                exit 2
            fi
            required+=("$bundle/canvas.so")
            export RULIDOT_ANDROID_CANVAS=1
        fi
        if [[ ${!#} == --gpu || ${!#} == --gpu-canvas ]]; then
            export RULIDOT_ANDROID_GPU=1
            required+=("$bundle/layers.so")
            set -- "${@:1:$#-1}"
        fi
        if [[ -n $persist && $1 == --live ]]; then
            export RULIDOT_ANDROID_DATA="$out/userdata/$data_image"
        fi
        if [[ $# == 2 && $1 == --live-test && $2 == --drop-apk && -n $persist ]]; then
            export RULIDOT_ANDROID_DROP_TEST=1
            required+=("$bundle/counter.apk")
        elif [[ $# == 2 && $2 == --gles && $preview == true ]]; then
            export RULIDOT_ANDROID_GLES=1
            required+=("$bundle/gles.apk")
        elif [[ $# == 2 && $2 == --counter ]]; then
            export RULIDOT_ANDROID_COUNTER=1
            required+=("$bundle/counter.apk")
        elif [[ $# == 2 && ( $2 == --network || $2 == --https || $2 == --webview || $2 == --chromium ) ]]; then
            export RULIDOT_ANDROID_NETWORK=1
            if [[ $preview == true && ! -f "$bundle/ethernet.dex" ]]; then
                option=$2
                if [[ $option == --network ]]; then option=--https; fi
                echo "Run $rulidroid/build.sh --api37 $option first." >&2
                exit 1
            fi
            required+=("$bundle"/{dnsproxy,ipv4.so,ethernet.dex})
            if [[ $2 == --https ]]; then
                export RULIDOT_ANDROID_HTTPS=1
                required+=("$bundle/https.apk")
            elif [[ $2 == --webview || $2 == --chromium ]]; then
                chromium_tool=("$rulidroid/$target/chromium.sh")
                if [[ $preview == true ]]; then chromium_tool=("$rulidroid/api34/chromium.sh" --api37); fi
                bash "${chromium_tool[@]}" "$2" --verify || {
                    echo "Run $rulidroid/build.sh $preview_flag$2 first." >&2
                    exit 1
                }
                required+=("$bundle/chromium-memfd.so")
                if [[ $2 == --chromium ]]; then
                    export RULIDOT_ANDROID_CHROMIUM=1
                else
                    export RULIDOT_ANDROID_WEBVIEW=1
                    required+=("$bundle/webview.apk")
                fi
            fi
        elif [[ $# != 1 ]]; then
            echo "Usage: $0 $1 [--counter|--gles|--network|--https|--webview|--chromium] [--adb] [--gpu|--gpu-canvas|--virgl] [--persist] [--snapshot]" >&2
            if [[ $1 == --live-test ]]; then echo "       $0 --live-test --drop-apk (--persist|--snapshot)" >&2; fi
            exit 2
        fi
        if [[ -n $adb ]]; then
            required+=("$bundle"/{adb.sh,adb-init})
            if [[ -z ${RULIDOT_ADB:-} ]]; then
                for tool in "${ANDROID_HOME:-$shared/sdk}/platform-tools/adb" "$shared/sdk/platform-tools/adb" adb; do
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
                    required+=("$bundle/counter.apk")
                fi
            fi
        fi
    fi
    if [[ -z ${1:-} || ${1:-} == --test ]]; then
        required+=("$bundle/manager.so")
    else
        required+=("$bundle/selinux.sh")
    fi
    case "${1:-}" in
        --binder) required+=("$bundle/binder-context") ;;
        --apps|--settings|--boot|--boot-trace|--live|--live-test) apps=1; offline=1; framework=1 ;;
        --offline) offline=1; framework=1 ;;
        --framework) framework=1 ;;
    esac
    if [[ ${1:-} == --zygote || ${1:-} == --system-server || -n $framework ]]; then
        required+=("$bundle/zygote")
    fi
    if [[ ${1:-} == --system-server || -n $framework ]]; then
        required+=("$bundle"/{services.sh,check-services.sh})
        if [[ $preview == true ]]; then
            required+=("$bundle"/{kernel-config.so,config.gz,gralloc.so})
        fi
        if [[ -f "$bundle/runtime.sh" && ( ! -s "$bundle/apex.dex" || ! -s "$bundle/installd-storage.so" ) ]]; then
            echo "Missing APEX helpers in $bundle. Run $rulidroid/build.sh $apex_refresh." >&2
            exit 1
        fi
    fi
    if [[ -n $framework ]]; then
        export RULIDOT_ANDROID_WAYDROID_DIR="${RULIDOT_ANDROID_WAYDROID_DIR:-$shared/waydroid}"
        vendor=$RULIDOT_ANDROID_WAYDROID_DIR
        required+=("$vendor/vendor.img")
    fi
    if [[ -n $offline ]]; then
        required+=("$bundle"/{offline.sh,offline.so})
    fi
    if [[ -n $apps ]]; then
        required+=("$bundle"/{apps.sh,bootlog,check-apps.sh})
    fi
fi
export RULIDOT_ANDROID_API="$api"
export RULIDOT_ANDROID_IMAGE_DIR="${RULIDOT_ANDROID_IMAGE_DIR:-${ANDROID_HOME:?Set ANDROID_HOME}/system-images/android-${sdk_api:-$api}/default/arm64-v8a}"
for file in "$RULIDOT_ANDROID_IMAGE_DIR/system.img" "$RULIDOT_ANDROID_DEMO_DIR/classes.dex" "${required[@]}"; do
    if [[ ! -f "$file" ]]; then
        echo "Missing $file. See $rulidroid/README.md." >&2
        exit 1
    fi
done

if [[ -z $legacy ]]; then
    verify_system_image "$RULIDOT_ANDROID_IMAGE_DIR/system.img"
fi

# The Android saved assembly contains the matching CPU. The normal build
# places a different CPU beside the application, so build a separate host.
launch() {
    local project=$1
    shift
    if [[ -z $legacy ]]; then
        local dir="$project/bin/$target/Release/net10.0"
        if [[ ${RULIDOT_ANDROID_NO_BUILD:-0} != 1 ]]; then
            dotnet build "$project" -c Release -m:1 -p:RulidroidPreview="$preview" -p:BaseOutputPath=bin/$target/ \
                -p:RulidotKernelCpuBeside=false -p:RulidotExternalKernel=true \
                -p:CreateHardLinksForCopyLocalIfPossible=true
        elif [[ ! -f "$dir/${project##*/}.dll" ]]; then
            echo "Missing $target host. Unset RULIDOT_ANDROID_NO_BUILD for the initial build." >&2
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
        if [[ $1 == --binder && ! -f "$out/demo/binder-test.sh" ]]; then echo "Run build.sh first" >&2; exit 1; fi
        kernel="${RULIDOT_KERNEL:-$out/kernel/unkernel.wasm}"
        [[ -f "$kernel" ]] || { echo "Build the kernel with eng/build-kernel.sh --binder first" >&2; exit 1; }
        memory=1536
        # Keep the array nonempty with nounset on macOS Bash 3.2.
        mounts=(--mount "$RULIDOT_ANDROID_IMAGE_DIR:/images:ro" --mount "$out/demo:/demo:ro")
        if [[ $1 == --system-server || $1 == --framework ]]; then memory=2048; fi
        if [[ -n $framework ]]; then
            if [[ -n $offline ]]; then memory=3072; fi
            verify_graphics_image "$vendor/vendor.img"
            if [[ $1 == --live ]]; then
                launch "$rulidroid"
            fi
            mkdir -p "$out/screenshots"
            frames=$(mktemp -d "$out/screenshots/${1#--}.XXXXXX")
            echo "SurfaceFlinger capture directory: $frames"
            if [[ $1 == --live-test ]]; then
                export RULIDOT_ANDROID_LIVE_TEST="$frames"
                # Never run automated input against the interactive profile.
                if [[ -n $persist ]]; then export RULIDOT_ANDROID_DATA="$frames/$data_image"; fi
                launch tests/Rulidot.Desktop.Avalonia.Test -class Rulidot.Desktop.Avalonia.Test.AndroidLiveTests
            fi
            mounts+=(--mount "$vendor:/vendor-sdk:ro" --mount "$frames:/frames")
            if [[ ${android_virtio_gpu:-0} == 1 ]]; then mounts+=(--gpu); fi
        fi
        # Use the bundled initramfs, with the Android disk image attached read-only.
        launch src/Rulidot.Cli \
            --kernel "$kernel" --mem "$memory" --no-net --distro "$RULIDOT_ANDROID_IMAGE_DIR/system.img" \
            --append 'console=hvc0 rdinit=/init kw.root=base' \
            "${mounts[@]}" --exec "sh $guest $1"
        ;;
    --test)
        export RULIDOT_ANDROID_SCREENSHOTS="$out/screenshots"
        if [[ -z $legacy ]]; then launch tests/Rulidot.Desktop.Avalonia.Test; fi
        exec dotnet test --project tests/Rulidot.Desktop.Avalonia.Test -c Release
        ;;
    "")
        launch src/Rulidot.Desktop.Avalonia \
            --no-gl --no-sound --no-precompile --data "$out/debian-data.img" \
            --mount-ro "$RULIDOT_ANDROID_IMAGE_DIR" /images --mount-ro "$out/demo" /demo \
            --run-root "unshare -m sh $guest"
        ;;
    *) echo "Usage: $0 [--$target] [--test|--binder|--zygote|--system-server|--framework|--offline|--apps|--settings|--boot|--boot-trace|--live [--counter|--gles|--network|--https|--webview|--chromium]|--live-test [--counter|--gles|--network|--https|--webview|--chromium]]" >&2; exit 2 ;;
esac
