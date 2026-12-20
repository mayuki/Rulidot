# Sourced by guest.sh only for the offline system_server probes.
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

prepare_graphics() {
    # The emulator's GPU transport isn't available. Overlay only the software
    # drivers and gralloc declaration inside the temporary mount namespace.
    mkdir -p /software /run/android/hw
    mount -t ext4 -o ro,loop,noload /vendor-sdk/vendor.img /software
    cp /vendor/lib64/hw/* /run/android/hw/
    for driver in vulkan.pastel gralloc.default android.hardware.graphics.allocator@2.0-impl \
                  android.hardware.graphics.mapper@2.0-impl-2.1; do
        cp "/software/lib64/hw/$driver.so" /run/android/hw/
    done
    cp /software/bin/hw/android.hardware.graphics.allocator@2.0-service /data/allocator
    chmod +x /data/allocator
    umount /software
    manifest=/vendor/etc/vintf/manifest/android.hardware.graphics.gralloc3.ranchu.xml
    sed -e 's/>3\.0</>2.0</g' -e '/graphics.mapper/,/IMapper/s/>2\.0</>2.1</' \
        "$manifest" >/data/gralloc.xml
    mount --bind /data/gralloc.xml "$manifest"
    mount --bind /run/android/hw /vendor/lib64/hw
}

graphics_properties() {
    sed -n '/^ro.surface_flinger[.]/p; /^ro.hardware[.]/p' /vendor/build.prop
    cat <<PROPS
pm.dexopt.first-boot=skip
ro.hardware=ranchu
ro.hardware.egl=angle
ro.hardware.gralloc=default
ro.hardware.vulkan=pastel
ro.vndk.version=$vndk_version
sys.use_memfd=true
ro.vendor.hwcomposer.mode=noop
ro.vendor.hwcomposer.display_finder_mode=gem5
ro.sf.lcd_density=240
service.sf.prime_shader_cache=0
ro.boot.qemu.vsync=10
ro.opengles.version=196608
PROPS
    if [ "${RULIDOT_LAYERS:-}" = 1 ]; then echo debug.renderengine.backend=gles; fi
    # On the 30 Hz placeholder display the default app and compositor
    # callbacks nearly coincide. Give a UI update a chance to reach the
    # current composition instead of waiting another 33 ms.
    if [ "$trace" = --live ] && [ "${2:-}" != --stock-timing ] && [ "${3:-}" != --stock-timing ]; then
        echo ro.surface_flinger.vsync_event_phase_offset_ns=1000000
        echo ro.surface_flinger.vsync_sf_event_phase_offset_ns=9000000
    fi
}

# Track guest daemons for cleanup.
start() {
    "$@" &
    services="$! $services"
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
    start /system/bin/hwservicemanager
    export hwmanager=$!
    start /system/bin/installd
    start /system/bin/hw/android.system.suspend-service
    export LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/vendor/lib64:/vendor/lib64/hw:/vendor/lib64/egl:/apex/com.android.vndk.current/lib64"
    for name in power.stats power lights health vibrator; do
        start "/vendor/bin/hw/android.hardware.$name-service.example"
    done
    if [ -n "$framework" ]; then
        # The SDK sensor plugin requires an emulator pipe. Expose zero sensors.
        touch /data/no-sensors
        mount --bind /data/no-sensors /vendor/etc/sensors/hals.conf
        start /vendor/bin/hw/android.hardware.sensors-service.multihal
        mkdir -p /data/misc/vold /data/misc/storaged /mnt/media_rw /mnt/secure /dev/block/vold
        start /system/bin/vold --blkid_context u:r:blkid:s0 --blkid_untrusted_context u:r:blkid_untrusted:s0 \
            --fsck_context u:r:fsck:s0 --fsck_untrusted_context u:r:fsck_untrusted:s0
        start /system/bin/storaged
        start /data/allocator
        start /vendor/bin/hw/android.hardware.graphics.composer3-service.ranchu
        if [ "${RULIDOT_LAYERS:-}" = 1 ]; then
            cp "$bundle/layers.so" /run/android/layers.so
            chmod 755 /run/android/layers.so
            start env LD_PRELOAD=/run/android/layers.so /system/bin/surfaceflinger
        else
            start /system/bin/surfaceflinger
        fi
    fi
}
