#!/bin/sh
# Only in an isolated Rulidot guest. The desktop caller uses unshare -m.
set -eu
bundle=${0%/*}
. "$bundle/target.properties"
. "$bundle/sdk.sh"
. "$bundle/image.sh"
. "$bundle/runtime.sh"
if [ -n "${platform_script:-}" ]; then . "$bundle/$platform_script"; fi
for device in /dev/binder /dev/hwbinder; do
    test -c "$device" || { echo "Missing $device. Rebuild the Binder kernel." >&2; exit 1; }
done
test ! -e /dev/__properties__ && test ! -e /dev/socket/property_service &&
    test ! -e /sys/fs/selinux/enforce || {
    echo "Expected a fresh guest without Android properties or a mounted SELinux filesystem" >&2
    exit 1
}
mkdir -p /data /dev/socket
counter=
gles=
https=
webview=
chromium=
web_demo=
webview_dir=$bundle
chromium_dir=$bundle
network=
persist=
if [ "${1:-}" = --live ]; then
    case "${2:-}" in
        --counter) counter=1 ;;
        --gles) gles=1 ;;
        --https) network=1; https=1 ;;
        --webview) network=1; webview=1; web_demo=webview ;;
        --chromium) network=1; webview=1; chromium=1; web_demo=chromium ;;
        --network) network=1 ;;
    esac
    for arg in "$@"; do
        if [ "$arg" = --with-webview ]; then webview=1; webview_dir=/webview-sdk; fi
        if [ "$arg" = --with-chromium ]; then chromium=1; chromium_dir=/chromium-sdk; fi
        if [ "$arg" = --persist ]; then persist=1; fi
        if [ "$arg" = --virgl ]; then export RULIDOT_VIRGL=1; fi
        if [ "$arg" = --gpu ]; then export RULIDOT_LAYERS=1; fi
    done
fi
export counter gles https webview chromium web_demo chromium_dir network persist

if [ -n "$persist" ] || { [ "${1:-}" = --live ] && [ "${android_emulated_storage:-}" = 1 ]; }; then
    # The base init mounts kwdata. Both persistent and in-memory ext4 support
    # the project IDs vold needs when setting up app-specific media paths.
    grep -q '^/dev/wdb /data ext4 rw,' /proc/mounts || {
        echo "Android user data disk unavailable" >&2
        exit 1
    }
    # Keep the entire Android tree on one filesystem. installd renames
    # packages between /data/data and /data/user_de during migration.
    chown 1000:1000 /data
    chmod 771 /data
    rm -f /data/netd.ready /data/ethernet.ready
    echo "Android user data mounted"
elif [ -n "$chromium" ]; then
    mount -t tmpfs -o size=2g tmpfs /data
else
    mount -t tmpfs tmpfs /data
fi
# APEX payloads, vendor overlays, WebView and startup logs are per boot.
mkdir -p /run/android
mount -t tmpfs tmpfs /run/android
prepare_runtime_files

manager=
props=
services=

# Track guest daemons for cleanup.
start() {
    "$@" &
    services="$! $services"
}

cleanup() {
    for pid in $services $manager $props; do
        kill "$pid" 2>/dev/null || true
    done
    rm -f /dev/__properties__
    if [ -n "$props" ]; then rm -f /dev/socket/property_service; fi
}
trap cleanup EXIT

probe=
framework=
offline=
apps=
trace=
settings=
case "${1:-}" in
    --zygote|--system-server) probe=$1 ;;
    --framework) probe=--system-server; framework=1 ;;
    --offline|--apps|--settings|--boot|--boot-trace|--live)
        probe=--system-server
        framework=1
        offline=1
        if [ "$1" != --offline ]; then apps=1; fi
        case "$1" in --boot|--boot-trace|--live) trace=$1 ;; esac
        if [ "$1" = --settings ]; then settings=1; fi
        ;;
esac

# The Canvas guest shares Debian's kernel. Only a dedicated base guest
# may load Android's policy and use the real servicemanager labels.
base_guest=
bb=/run/kw-lower/bin/busybox
if [ "${1:-}" = --binder ] || [ -n "$probe" ]; then
    base_guest=1
    bb=/bin/busybox
fi
mount_android_image
if [ -n "$webview" ]; then mount_webview_provider; fi
if [ -n "$base_guest" ]; then
    . "$bundle/selinux.sh"
    load_android_policy
fi

mount_apex_modules
if [ "$probe" = --system-server ] && [ -n "${platform_script:-}" ]; then prepare_platform; fi
configure_linker
if [ "$probe" = --system-server ]; then
    . "$bundle/services.sh"
    . "$bundle/hardware.sh"
    if [ -n "$framework" ]; then
        . "$bundle/vintf.sh"
        . "$bundle/graphics.sh"
        prepare_graphics
    fi
fi
start_runtime "$@"

if [ "${1:-}" = --binder ]; then
    run_binder_test
elif [ -z "$probe" ]; then
    run_canvas
else
    . "$bundle/zygote.sh"
    prepare_zygote
    if [ "$probe" = --system-server ]; then
        if [ -n "$offline" ]; then
            . "$bundle/media.sh"
            . "$bundle/offline.sh"
            prepare_offline
        fi
        if [ -n "$apps" ]; then . "$bundle/apps.sh"; fi
        start_services
        if [ -n "$network" ]; then start_dns_proxy; fi
        if [ -n "$apps" ]; then start_apps_support; fi
        if [ -n "$offline" ]; then start_offline; fi
        # Start the lazy GNSS service close to LocationManager's first lookup.
        if [ -n "$trace" ]; then start_boot_hals; fi
        export framework offline apps trace settings
    fi
    if [ "$probe" = --system-server ] && [ -n "${platform_script:-}" ]; then prepare_platform_zygotes; fi
    run_zygote
fi
