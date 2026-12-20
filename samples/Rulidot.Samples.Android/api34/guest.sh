#!/bin/sh
# Only in an isolated Rulidot guest. The desktop caller uses unshare -m.
set -eu
for device in /dev/binder /dev/hwbinder; do
    test -c "$device" || { echo "Missing $device. Rebuild the Binder kernel." >&2; exit 1; }
done
test ! -e /dev/__properties__ && test ! -e /dev/socket/property_service &&
    test ! -e /sys/fs/selinux/enforce || {
    echo "Expected a fresh guest without Android properties or a mounted SELinux filesystem" >&2
    exit 1
}
mkdir -p /rom /system /system_ext /product /vendor /apex /linkerconfig /data /dev/socket
manager=
counter=
https=
webview=
chromium=
network=
if [ "${1:-}" = --live ]; then
    case "${2:-}" in
        --counter) counter=1 ;;
        --https) network=1; https=1 ;;
        --webview) network=1; webview=1 ;;
        --chromium) network=1; webview=1; chromium=1 ;;
        --network) network=1 ;;
    esac
fi
export counter https webview chromium network
persist=
if [ "${1:-}" = --live ]; then
    for arg in "$@"; do
        if [ "$arg" = --persist ]; then persist=1; fi
        if [ "$arg" = --gpu ]; then export RULIDOT_LAYERS=1; fi
    done
fi
export persist
if [ -n "$persist" ]; then
    # The base init mounts the kwdata disk. Never silently substitute tmpfs.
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
mkdir -p /data/dalvik-cache/arm64 /data/local/tmp /data/misc/zoneinfo /data/system \
    /data/misc/apexdata/com.android.art /storage
cp /demo/classes.dex /demo/api34/properties /data/
chmod +x /data/properties
props=
services=
cleanup() {
    for pid in $services $manager $props; do
        kill "$pid" 2>/dev/null || true
    done
    rm -f /dev/__properties__
    if [ -n "$props" ]; then rm -f /dev/socket/property_service; fi
}
trap cleanup EXIT

# The default API 34 arm64-v8a r04 SDK image has a GPT and a super partition.
# All four logical partitions have one linear extent. run.sh checks the exact
# image hash before using these offsets (relative to the start of super).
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
if [ "${1:-}" = --binder ] || [ -n "$probe" ]; then
    disk=/dev/wda2
    base=0
    bb=/bin/busybox
else
    disk=/images/system.img
    base=2097152
    bb=/run/kw-lower/bin/busybox
fi
partition() {
    loop=$("$bb" losetup -f)
    "$bb" losetup -r -o "$((base + $1))" "$loop" "$disk"
    "$bb" mount -t ext4 -o ro,noload "$loop" "$2" || { "$bb" losetup -d "$loop"; exit 1; }
    "$bb" losetup -d "$loop"  # autoclear on unmount
}
partition 1048576 /rom
mount --bind /rom/system /system
grep -qx 'ro.build.version.sdk=34' /system/build.prop && grep -qx 'ro.build.version.incremental=11228894' /system/build.prop || {
    echo "Expected Android 14 arm64 build 11228894" >&2
    exit 1
}
partition 860880896 /system_ext
partition 1010827264 /product
partition 1317011456 /vendor

# Keep the provider in memory for this boot.
if [ -n "$webview" ]; then
    test -f /product/app/webview/webview.apk
    mkdir -m 755 /run/android/provider
    cp /demo/api34/SystemWebView.apk /run/android/provider/webview.apk
    chmod 644 /run/android/provider/webview.apk
    mount --bind /run/android/provider /product/app/webview
    echo "Mounted Chromium SystemWebView in guest tmpfs"
fi

if [ "$disk" = /dev/wda2 ]; then
    . /demo/api34/selinux.sh
    load_android_policy
fi

# The CAPEX files contain a second ZIP. Keep the mounted ext4 payloads
# in guest tmpfs, never modifying or unpacking anything into the host SDK.
modules="runtime art i18n tzdata sdkext os.statsd conscrypt tethering"
if [ -n "$probe" ]; then modules="$modules adbd"; fi
if [ "$probe" = --system-server ]; then
    modules="$modules adservices appsearch btservices configinfrastructure devicelock healthfitness"
    modules="$modules ipsec media mediaprovider ondevicepersonalization permission scheduling uwb wifi"
    modules="$modules virt rkpd extservices cellbroadcast resolv neuralnetworks vndk.current"
fi
for module in $modules; do
    name=com.android.$module
    file=/system/apex/$name.apex
    if [ ! -f "$file" ]; then
        "$bb" unzip -p "/system/apex/$name.capex" original_apex >/run/android/inner.apex
        file=/run/android/inner.apex
    fi
    "$bb" unzip -p "$file" apex_payload.img >/run/android/payload
    mkdir -p "/apex/$name"
    "$bb" mount -t ext4 -o loop,ro,noload /run/android/payload "/apex/$name"
    rm -f /run/android/inner.apex /run/android/payload
done

export ANDROID_ROOT=/system ANDROID_DATA=/data ANDROID_ASSETS=/system/app ANDROID_STORAGE=/storage
export ANDROID_RUNTIME_ROOT=/apex/com.android.runtime ANDROID_ART_ROOT=/apex/com.android.art
export ANDROID_I18N_ROOT=/apex/com.android.i18n ANDROID_TZDATA_ROOT=/apex/com.android.tzdata
libs=/system/lib64:$ANDROID_RUNTIME_ROOT/lib64/bionic:$ANDROID_ART_ROOT/lib64:$ANDROID_I18N_ROOT/lib64
libs=$libs:/system_ext/lib64:/apex/com.android.os.statsd/lib64:$ANDROID_RUNTIME_ROOT/lib64
if [ -n "$probe" ]; then libs=$libs:/apex/com.android.adbd/lib64; fi
export LD_LIBRARY_PATH=$libs:/apex/com.android.conscrypt/lib64
namespaces=
for module in $modules; do
    ns=com_android_$(echo "$module" | tr . _)
    namespaces="${namespaces:+$namespaces,}$ns"
done
cat >/linkerconfig/ld.config.txt <<CONF
dir.sample = /system/bin
dir.sample = /apex
dir.sample = /vendor/bin
[sample]
namespace.default.isolated = false
namespace.default.visible = true
namespace.default.search.paths = $LD_LIBRARY_PATH
additional.namespaces = $namespaces
CONF
for module in $modules; do
    ns=com_android_$(echo "$module" | tr . _)
    cat >>/linkerconfig/ld.config.txt <<CONF
namespace.$ns.isolated = false
namespace.$ns.search.paths = /apex/com.android.$module/lib64
namespace.$ns.visible = true
namespace.$ns.links = default
namespace.$ns.link.default.allow_all_shared_libs = true
CONF
done

if [ "$probe" = --system-server ]; then
    . /demo/api34/services.sh
    if [ -n "$framework" ]; then prepare_graphics; fi
fi

# Only the system server tests run a property service. Desktop and standalone
# tests use a static area and still check the manager via an actual RPC.
{
    cat /system/build.prop
    if [ "$trace" = --live ] && [ -f /dev/shm/android.adb ]; then
        # Only the VM transport, no guest TCP or USB debugging. Keep key
        # authentication and the SDK's normal drop to the shell UID.
        echo ro.adb.secure=1
        echo service.adb.listen_addrs=vsock:5555
        echo ro.logd.kernel=false
        echo ro.logd.auditd=false
    fi
    echo ro.product.cpu.abilist=arm64-v8a
    echo ro.product.cpu.abilist64=arm64-v8a
    if [ "$probe" = --system-server ]; then
        sed -n 's/^ro.system.build.fingerprint=/ro.build.fingerprint=/p' /system/build.prop
        sed -n 's/^ro.product.product[.]/ro.product./p' /product/etc/build.prop
        echo dalvik.vm.heapsize=256m
        echo ro.property_service.version=2
        if [ -n "$framework" ]; then graphics_properties "$@"; fi
        if [ -n "$offline" ]; then echo ro.hardware.audio.primary=default; fi
        if [ -n "$apps" ]; then
            # The SDK KeyMint HAL waits for this property even when empty.
            grep '^ro[.]vendor[.]build[.]security_patch=' /vendor/build.prop
            if [ -n "${settings}${trace}" ]; then
                # Give software rendering and APK startup time on one
                # emulated CPU. Use the framework's legacy transitions.
                if [ "$trace" = --boot-trace ] || [ "$trace" = --live ]; then
                    # Allow the launcher to finish loading on the software CPU.
                    echo ro.hw_timeout_multiplier=10
                else
                    echo ro.hw_timeout_multiplier=4
                fi
                # Use the emulator lock screen default on the fresh tmpfs
                # user. There is no physical power button or saved credential.
                if [ "$trace" = --live ]; then
                    echo ro.lockscreen.disable.default=true
                    # Use the SDK's ABI settings. Its ART APEX ships only
                    # dex2oat64 and artd defaults to the 32-bit executable.
                    grep '^ro[.]zygote=' /vendor/build.prop
                    grep '^dalvik[.]vm[.]dex2oat64[.]enabled=' /vendor/build.prop
                fi
                echo persist.wm.debug.shell_transit=false
            fi
        fi
    else
        echo ro.product.model=sdk_phone64_arm64
        echo servicemanager.ready=true
    fi
} >/data/boot.props
/data/properties </data/boot.props
if [ "$disk" = /dev/wda2 ]; then
    /system/bin/restorecon /dev/binder /dev/hwbinder
    /system/bin/ls -lZ /dev/binder /dev/hwbinder
fi
test "$(/system/bin/getprop ro.build.version.sdk)" = 34
/apex/com.android.sdkext/bin/derive_classpath /data/classpath
while read -r op key value; do
    case "$key" in
        BOOTCLASSPATH|DEX2OATBOOTCLASSPATH|SYSTEMSERVERCLASSPATH|STANDALONE_SYSTEMSERVER_JARS)
            export "$key=$value" ;;
    esac
done </data/classpath
test -n "$BOOTCLASSPATH"
# artd inherits both classpaths from the property service when it starts.
if [ "$probe" = --system-server ]; then start_properties; fi
export CLASSPATH=/data/classes.dex
if [ "$disk" = /dev/wda2 ]; then
    /system/bin/servicemanager &
else
    # The Wayland Canvas sample shares a Debian VM. Never replace its policy.
    cp /demo/api34/manager.so /data/
    LD_PRELOAD=/data/manager.so /system/bin/servicemanager &
fi
manager=$!
"$bb" timeout 15 /system/bin/service list >/data/services
grep -Fq 'manager: [android.os.IServiceManager]' /data/services || { cat /data/services; exit 1; }
if [ "$disk" = /dev/wda2 ]; then check_domain "$manager" servicemanager; fi
echo "Android 14 (API 34) servicemanager ready"
export manager preload="" art_options="-Ximage:/system/framework/boot.art -Xnoimage-dex2oat"
if [ "${1:-}" = --binder ]; then
    cp /demo/api34/binder-context /data/
    chmod +x /data/binder-context
    "$bb" timeout 15 /data/binder-context
    "$bb" timeout 120 sh /demo/binder-test.sh
elif [ -n "$probe" ]; then
    cp /demo/api34/zygote /data/
    chmod +x /data/zygote
    if [ "$probe" = --system-server ]; then
        if [ -n "$offline" ]; then
            . /demo/api34/offline.sh
            prepare_offline
        fi
        if [ -n "$apps" ]; then . /demo/api34/apps.sh; fi
        start_services
        if [ -n "$network" ]; then
            /bin/busybox ip addr show dev eth0
            /bin/busybox ip route
            cat /etc/resolv.conf
            cp /demo/api34/dnsproxy /data/
            chmod 755 /data/dnsproxy
            start /data/dnsproxy
            resolver=$!
            until [ -S /dev/socket/dnsproxyd ]; do
                kill -0 "$resolver"
                sleep 0.05
            done
        fi
        if [ -n "$apps" ]; then start_apps_support; fi
        if [ -n "$offline" ]; then start_offline; fi
        export framework offline apps trace settings
    fi
    if [ -n "$apps" ]; then
        if [ "$trace" = --live ]; then
            # As with Android init, start Zygote at /. PackageManager
            # builds install directories from relative path components.
            # The base VM shell normally starts in /root.
            cd /
            # The desktop bounds startup and owns the lifetime of the VM.
            if [ -n "$network" ]; then
                cp /demo/api34/ipv4.so /data/
                chmod 755 /data/ipv4.so
                export LD_PRELOAD=/data/ipv4.so
                if [ -n "$webview" ]; then
                    cp /demo/api34/chromium-memfd.so /data/
                    chmod 755 /data/chromium-memfd.so
                    export LD_PRELOAD="$LD_PRELOAD:/data/chromium-memfd.so"
                fi
            fi
            if ! /data/zygote --apps; then
                tail -40 /run/android/boot-events >&2
                exit 1
            fi
            exit 0
        fi
        limit=240
        if [ -n "$trace" ]; then limit=420; fi
        if ! "$bb" timeout "$limit" /data/zygote --apps; then
            cat /run/android/boot-events >&2
            dmesg | grep -E 'binder: .*failed' | tail -18 >&2
            exit 1
        fi
    else
        "$bb" timeout 180 /data/zygote "$probe"
    fi
else
    /system/bin/app_process64 -Xnorelocate $art_options /system/bin AndroidDemo --app-process
fi
