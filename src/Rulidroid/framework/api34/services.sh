# Sourced by guest.sh for all system_server modes.
start_properties() {
    mode=--serve
    if [ -n "$framework" ]; then mode=--framework; fi
    /data/properties "$mode" </dev/null >/run/android/property.log &
    props=$!
    # bind creates the socket before listen accepts clients.
    until grep -Fxq "Property service listening" /run/android/property.log 2>/dev/null; do
        kill -0 "$props"
        sleep 0.05
    done
    # Exercise both insertion and replacement through bionic. Root may not
    # write the system UID's keys or forge the subsequent start_count test.
    for value in first updated; do
        /system/bin/setprop debug.rulidot.test "$value"
        test "$(/system/bin/getprop debug.rulidot.test)" = "$value"
    done
    if /system/bin/setprop sys.system_server.start_count 1 2>/dev/null; then
        echo "Unexpected property write by root" >&2
        exit 1
    fi
    test -z "$(/system/bin/getprop sys.system_server.start_count)"
    echo "Property service v2 OK: insert, update, denied cross-UID write"
}

start_apex_service() {
    test "$(/system/bin/getprop ro.apex.updatable)" = true
    cp "$bundle/apex.dex" /run/android/
    CLASSPATH="/run/android/apex.dex:$SYSTEMSERVERCLASSPATH" \
        /system/bin/app_process64 -Xnorelocate $art_options /system/bin \
        ReadOnlyApexService $apex_packages >/run/android/apex.log 2>&1 &
    apex_pid=$!
    services="$apex_pid $services"
    # system_server would otherwise wait indefinitely for this Binder service.
    for n in $(seq 1 300); do
        if [ -f /run/android/apex.ready ]; then
            cat /run/android/apex.log
            test "$(/system/bin/dumpsys --pid apexservice)" = "$apex_pid"
            return
        fi
        kill -0 "$apex_pid" 2>/dev/null || break
        sleep 0.05
    done
    cat /run/android/apex.log >&2
    echo "Failed to start the read-only APEX service" >&2
    exit 1
}

# No app storage for these packages. Keep installd's user.default markers
# out of /data/data, where reconciliation would delete them on every boot.
start_installd() {
    mkdir -m 700 /run/android/installd
    for name in com.android.sdksandbox $apex_names; do
        touch "/run/android/installd/$name"
    done
    cp "$bundle/installd-storage.so" /run/android/
    start env LD_PRELOAD=/run/android/installd-storage.so /system/bin/installd
}

start_services() {
    mkdir -p /mnt/user/0 /mnt/runtime/default /mnt/runtime/read /mnt/runtime/write \
        /mnt/runtime/full /mnt/pass_through/0 /mnt/installer/0 /mnt/androidwritable/0 \
        /mnt/expand /mnt/asec /data/misc/installd /data/misc/user /data/resource-cache \
        /data/misc/profiles/cur/0 /data/misc/profiles/ref /data/misc_de/0 /data/misc_ce/0 \
        /data/system_ce/0 /data/system_de/0 /data/system/users/0 /data/user /data/user_de/0 \
        /data/media/0 /data/data /data/app /data/app-private /data/app-ephemeral \
        /data/app-lib /data/app-asec /data/app-staging
    export ASEC_MOUNTPOINT=/mnt/asec
    cp /system/etc/task_profiles.json /system/etc/cgroups.json /etc/
    chgrp 1000 /dev/binder /dev/hwbinder
    chmod 660 /dev/binder /dev/hwbinder
    chown 1000:1000 /data/misc
    # Never overwrite ownership of restored app and user files.
    chown 1000:1000 /data/system /data/system_ce /data/system_de /data/user_de \
        /data/system/users /data/system/users/0 /data/system_ce/0 /data/system_de/0 /data/user_de/0 \
        /data/misc/profiles/cur /data/misc/profiles/cur/0 /data/misc/profiles/ref /data/misc_ce/0 /data/misc_de/0 \
        /data/resource-cache /data/misc_de /data/misc_ce /data/misc/profiles /data/app /data/misc/user
    if [ -n "$apps" ]; then
        prepare_apps
    else
        mkdir -p /data/user/0
    fi
    start_apex_service
    start /system/bin/hwservicemanager
    export hwmanager=$!
    start_installd
    start /system/bin/hw/android.system.suspend-service
    start_base_hals "${hal_libs:-/apex/com.android.vndk.current/lib64}"
    if [ -n "$framework" ]; then
        start_sensor_hal
        mkdir -p /data/misc/vold /data/misc/storaged /mnt/media_rw /mnt/secure /dev/block/vold
        start /system/bin/vold --blkid_context u:r:blkid:s0 --blkid_untrusted_context u:r:blkid_untrusted:s0 \
            --fsck_context u:r:fsck:s0 --fsck_untrusted_context u:r:fsck_untrusted:s0
        start /system/bin/storaged
        start_graphics_hals
        if [ "${RULIDOT_LAYERS:-}" = 1 ]; then
            cp "$bundle/layers.so" /run/android/layers.so
            chmod 755 /run/android/layers.so
            start env LD_PRELOAD=/run/android/layers.so /system/bin/surfaceflinger
        else
            start /system/bin/surfaceflinger
        fi
    fi
}
