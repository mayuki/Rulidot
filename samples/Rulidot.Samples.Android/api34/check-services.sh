#!/bin/sh
# Invoked only after the Zygote socket has returned its own PID. The caller
# bounds the whole probe with timeout, including any blocked Binder call.
set -eu
bundle=${0%/*}
. "$bundle/target.properties"
zygote=$1
getprop=/system/bin/getprop
dumpsys=/system/bin/dumpsys

wait_for_service() {
    echo "Waiting for $1"
    until /system/bin/service check "$1" | grep -q "^Service $1: found$"; do
        kill -0 "$zygote"
        if [ -n "${netd:-}" ]; then kill -0 "$netd"; fi
        if [ -n "${server:-}" ]; then kill -0 "$server"; fi
        sleep 0.5
    done
}

wait_for_service platform_compat
server=$("$dumpsys" --pid platform_compat)
test "$server" -gt 1
status=/proc/$server/status
grep -Eq '^Name:[[:space:]]+system_server$' "$status"
grep -Eq "^PPid:[[:space:]]+$zygote$" "$status"
grep -Eq '^Uid:[[:space:]]+1000[[:space:]]+1000[[:space:]]' "$status"
grep -Fxq "Property set: pid=$server uid=1000 sys.system_server.start_count=1" /run/android/property.log
test "$("$getprop" sys.system_server.start_count)" = 1
test "$("$getprop" sys.system_server.start_elapsed)" -gt 0
test "$("$getprop" sys.system_server.start_uptime)" -gt 0
test "$("$getprop" servicemanager.ready)" = true
test "$("$getprop" hwservicemanager.ready)" = true
echo "system_server PID=$server UID=1000 parent=$zygote start_count=1"

wait_for_service lights
. "$bundle/selinux.sh"
check_domain "$zygote" zygote
check_domain "$server" system_server
check_domain "$hwmanager" hwservicemanager
if [ -n "$apps" ]; then check_domain "$keystore" keystore; fi
if [ -n "$apps" ]; then
    . "$bundle/check-apps.sh"
    if [ -n "$settings" ]; then
        check_settings
        exit 0
    fi
    check_apps
    if [ -n "$trace" ]; then exit 0; fi
fi
owned="platform_compat activity_task power lights"
if [ -n "$framework" ]; then
    wait_for_service smartspace
    owned="$owned activity display package input window device_policy"
    if [ -n "$offline" ]; then
        wait_for_service clipboard
        owned="$owned network_management netstats netpolicy connectivity notification location wallpaper"
        owned="$owned audio hardware_properties launcherapps clipboard"
        test "$("$dumpsys" --pid netd)" = "$netd"
        test "$("$dumpsys" --pid dnsresolver)" = "$netd"
        cat /run/android/netd.log
        for call in registerUnsolicitedEventListener interfaceGetList; do
            grep -Fxq "Offline android.net.INetd pid=$server uid=1000 $call" /run/android/netd.log
        done
        # Verify the public result through the SDK's own Binder proxies.
        CLASSPATH="$net_classpath" /system/bin/app_process64 -Xnorelocate $art_options \
            /system/bin OfflineNetd check >/data/connectivity
        cat /data/connectivity
        grep -Fxq 'ConnectivityService OK: interfaces=0 networks=0 active=null' /data/connectivity
    fi
    "$dumpsys" SurfaceFlinger --display-id >/data/display
    cat /data/display
    grep -q 'HWC display 0' /data/display
    "$dumpsys" SurfaceFlinger >/data/compositor
    grep -E '^GLES: .*ANGLE.*SwiftShader' /data/compositor
    /system/bin/cmd package list packages >/data/packages
    grep -qx 'package:com.android.systemui' /data/packages
    grep -qx 'package:com.android.settings' /data/packages
    if [ -n "$offline" ]; then
        # Include both direct-boot-aware and unaware handlers while user 0
        # is still locked. A resolved intent does not imply a running activity.
        /system/bin/cmd package query-activities --brief --components --user 0 --query-flags 786432 \
            -a android.intent.action.MAIN -c android.intent.category.HOME >/data/home
        cat /data/home
        grep -Fq "com.android.launcher3/" /data/home
    fi
    packages=$(grep -c '^package:' /data/packages)
    echo "PackageManager reported $packages packages"
    for package in android com.android.systemui com.android.launcher3; do
        path=$(/system/bin/cmd package path "$package")
        test -f "${path#package:}"
        echo "$package $path"
    done
fi
/system/bin/service list >/data/services
cat /data/services
for name in $owned; do
    test "$("$dumpsys" --pid "$name")" = "$server" || {
        echo "Unexpected owner for $name" >&2
        exit 1
    }
done
echo "system_server Binder services OK: $owned"

if [ -n "$framework" ]; then
    grep -Fq "vold: [android.os.IVold]" /data/services
    grep -Fq "storaged: [android.os.IStoraged]" /data/services
    if [ -n "$offline" ]; then
        grep -Fq "media.audio_flinger: [android.media.IAudioFlingerService]" /data/services
        grep -Fq "media.audio_policy: [android.media.IAudioPolicyService]" /data/services
        grep -Fq "media.metrics: [android.media.IMediaMetricsService]" /data/services
    fi
    count=$(grep -c '^[0-9]' /data/services)
    /system/bin/app_process64 -Xnorelocate $art_options /system/bin SurfaceDemo "$count" "$packages" "$offline" "$apps"
    test "$("$dumpsys" --pid window)" = "$server"
    test "$("$getprop" sys.system_server.crash_java)" != 1
    if [ -n "$apps" ]; then
        test "$(/system/bin/pidof com.android.systemui)" = "$ui_pid"
        test "$(/system/bin/pidof com.android.permissioncontroller)" = "$permission_pid"
        echo "Both APK processes remained alive through capture"
    fi
    cp /data/verified.png /frames/surfaceflinger.png
fi
