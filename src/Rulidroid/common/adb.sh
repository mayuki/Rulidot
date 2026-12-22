adb_properties() {
    # Only the VM transport, no guest TCP or USB debugging. Keep key
    # authentication and the SDK's normal drop to the shell UID.
    echo ro.adb.secure=1
    echo service.adb.listen_addrs=vsock:5555
    echo ro.logd.kernel=false
    echo ro.logd.auditd=false
}

# Sourced by the attached display process, including after a resume.
start_adb() {
    test "$(/system/bin/getprop ro.secure)" = 1
    test "$(/system/bin/getprop ro.adb.secure)" = 1
    test "$(/system/bin/getprop service.adb.listen_addrs)" = vsock:5555
    test "$(/system/bin/getprop logd.ready)" = true
    cp /dev/shm/android.adb /adb_keys
    chmod 0444 /adb_keys
    chown 2000:2000 /data/local/tmp
    chmod 0771 /data/local/tmp
    # adbd and adb shell use the same IPv4 fallback as the apps. Keep
    # this copy readable by the shell UID and separate from /data.
    cp "$bundle/ipv4.so" /run/android/
    chmod 755 /run/android/ipv4.so
    (
        unset CLASSPATH
        export LD_PRELOAD=/run/android/ipv4.so
        export PATH=/system/bin:/system/xbin:/vendor/bin:$ANDROID_ART_ROOT/bin
        export EXTERNAL_STORAGE=/sdcard
        exec /run/android/adb/adb-init adbd
    ) </dev/null >/run/android/adb/adbd.log 2>&1 &
    adbd=$!
    for n in $(seq 1 100); do
        if grep -q 'adbd started' /run/android/adb/adbd.log; then
            grep -Eq '^Uid:[[:space:]]+2000[[:space:]]+2000[[:space:]]' "/proc/$adbd/status"
            echo "Android ADB ready"
            return
        fi
        kill -0 "$adbd" 2>/dev/null || break
        sleep 0.05
    done
    tail -10 /run/android/adb/adbd.log >&2
    return 1
}

stop_adb() {
    kill "$adbd" 2>/dev/null || true
    wait "$adbd" 2>/dev/null || true
    rm -f /dev/socket/adbd /adb_keys
}
