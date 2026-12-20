#!/bin/sh
# Run as root in the Debian desktop or in a dedicated base guest for Binder.
set -eu
mkdir -p /system /data
if [ "${1:-}" = --binder ]; then
    mount -t ext4 -o ro,noload /dev/wda /system
else
    mount -t ext4 -o loop,ro,noload /images/system.img /system
fi
grep -qx 'ro.build.version.sdk=23' /system/build.prop && test -x /system/bin/dalvikvm64 || {
    echo "Expected the API 23 arm64-v8a system image" >&2
    exit 1
}
mount -t tmpfs tmpfs /data
mkdir -p /data/dalvik-cache/arm64 /data/local/tmp /data/misc
cp /demo/classes.dex /demo/bridge.so /data/
export ANDROID_ROOT=/system ANDROID_DATA=/data ANDROID_ASSETS=/system/app ANDROID_STORAGE=/storage
export BOOTCLASSPATH=/system/framework/core-libart.jar:/system/framework/conscrypt.jar:/system/framework/okhttp.jar:/system/framework/core-junit.jar:/system/framework/bouncycastle.jar:/system/framework/ext.jar:/system/framework/framework.jar:/system/framework/telephony-common.jar:/system/framework/voip-common.jar:/system/framework/ims-common.jar:/system/framework/apache-xml.jar:/system/framework/org.apache.http.legacy.boot.jar

/system/bin/sh -c '/system/bin/uname -m'
test ! -e /dev/__properties__ || { echo "Android properties already in use" >&2; exit 1; }
manager=
contexts=
cleanup() {
    if [ -n "${manager:-}" ]; then
        kill "$manager" 2>/dev/null || true
        wait "$manager" 2>/dev/null || true
    fi
    if [ -n "$contexts" ]; then rm -f /service_contexts; fi
    rm -f /dev/__properties__
}
trap cleanup EXIT

if [ ! -c /dev/binder ]; then
    if [ "${1:-}" = --binder ]; then
        echo "Missing /dev/binder. Boot the Binder test kernel." >&2
        exit 1
    fi
    LD_PRELOAD=/data/bridge.so /system/bin/dalvikvm64 -Xnorelocate -cp /data/classes.dex AndroidDemo
    exit
fi

# Initialize bionic before the constructor in the standalone DSO uses getenv.
# Only this first, short-lived process creates /dev/__properties__.
RULIDOT_INIT_PROPERTIES=1 LD_PRELOAD=libc.so:/data/bridge.so /system/bin/sh -c 'exit 0'
test "$(/system/bin/getprop ro.build.version.sdk)" = 23
# Android init normally supplies this file from the ramdisk.
if [ -f /images/ramdisk.img ] && [ ! -e /service_contexts ]; then
    contexts=1
    (cd / && gzip -dc /images/ramdisk.img | /run/kw-lower/bin/busybox cpio -i service_contexts)
fi
/system/bin/servicemanager &
manager=$!
export CLASSPATH=/data/classes.dex
export manager
if [ "${1:-}" = --binder ]; then
    timeout 90 sh /demo/binder-test.sh
else
    echo "Launching AndroidDemo via app_process64"
    LD_PRELOAD=/data/bridge.so /system/bin/app_process64 -Xnorelocate /system/bin AndroidDemo --app-process
fi
