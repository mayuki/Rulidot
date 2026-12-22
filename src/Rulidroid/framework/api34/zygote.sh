prepare_zygote() {
    cp "$bundle/zygote" /data/
    chmod +x /data/zygote
    export RULIDOT_CHECK_SERVICES="$bundle/check-services.sh"
}

run_zygote() {
    if [ -z "$apps" ]; then
        "$bb" timeout 180 /data/zygote "$probe"
    elif [ "$trace" = --live ]; then
        # As with Android init, start Zygote at /. PackageManager
        # builds install directories from relative path components.
        # The base VM shell normally starts in /root.
        cd /
        # The desktop bounds startup and owns the lifetime of the VM.
        if [ -n "$network$webview" ] || [ -f /dev/shm/android.adb ]; then prepare_network_libraries; fi
        if ! /data/zygote --apps; then
            tail -40 /run/android/boot-events >&2
            exit 1
        fi
    else
        limit=240
        if [ -n "$trace" ]; then limit=420; fi
        if ! "$bb" timeout "$limit" /data/zygote --apps; then
            cat /run/android/boot-events >&2
            dmesg | grep -E 'binder: .*failed' | tail -18 >&2
            exit 1
        fi
    fi
}

resume_lmkd() {
    printf 'u:r:init:s0' >/proc/self/attr/current
    rm -f /dev/socket/lmkd
    /data/zygote --lmkd </dev/null >>"$state/log" 2>&1 &
    lmkd=$!
    for n in $(seq 1 60); do
        if [ -S /dev/socket/lmkd ] && grep -q 'u:r:lmkd:s0' "/proc/$lmkd/attr/current"; then break; fi
        kill -0 "$lmkd"
        sleep 0.05
    done
    check_domain "$lmkd" lmkd
}
