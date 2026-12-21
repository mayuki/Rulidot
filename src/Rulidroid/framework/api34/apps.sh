# Prepare Android app storage for both offline and live guests.
prepare_apps() {
    # The primary user's CE tree lives at /data/data.
    mkdir -p /data/user /data/misc/gatekeeper /data/misc/keystore /data/misc/vold/user_keys
    if [ -n "$webview" ]; then
        # Android's WebViewLoader creates the shared library RELRO as AID_SHARED_RELRO.
        mkdir -p -m 771 /data/misc/shared_relro
        chown 1037:1037 /data/misc/shared_relro
    fi
    # vold creates the per-user directories here during the first unlock.
    mkdir -p /data/vendor_ce /data/vendor_de
    chmod 771 /data/vendor_ce /data/vendor_de
    # Android 14 vold expects a real directory and rejects symlinks.
    mkdir -p /data/user/0
    mount --bind /data/data /data/user/0
    chown 1000:1000 /data/user /data/data

    # Match the pinned image's plat_file_contexts. Zygote reads these
    # xattrs before it mounts app-private views of the user directories.
    # The test kernel stores the labels but does not enforce SELinux.
    /system/bin/chcon u:object_r:system_userdir_file:s0 /data/user /data/user_de \
        /data/misc_ce /data/misc_de /data/system_ce /data/system_de
    /system/bin/chcon u:object_r:system_data_file:s0 /data/data /data/misc \
        /data/misc_ce/0 /data/misc_de/0 /data/user_de/0
    /system/bin/chcon u:object_r:user_profile_root_file:s0 /data/misc/profiles/cur /data/misc/profiles/cur/0
    /system/bin/chcon u:object_r:user_profile_data_file:s0 /data/misc/profiles/ref
    /system/bin/ls -ldZ /data/user /data/misc

    # Preserve the sources for the per-package bind mounts after Zygote
    # covers /data/user_de and /data/data with private tmpfs mounts.
    mkdir -m 700 /data_mirror
    /system/bin/chcon u:object_r:mirror_data_file:s0 /data_mirror
    mkdir -p /data_mirror/data_ce/null/0 /data_mirror/data_de/null \
        /data_mirror/misc_ce/null /data_mirror/misc_de/null \
        /data_mirror/cur_profiles /data_mirror/ref_profiles
    mount --bind /data/data /data_mirror/data_ce/null/0
    mount --bind /data/user_de /data_mirror/data_de/null
    mount --bind /data/misc_ce /data_mirror/misc_ce/null
    mount --bind /data/misc_de /data_mirror/misc_de/null
    mount --bind /data/misc/profiles/cur /data_mirror/cur_profiles
    mount --bind /data/misc/profiles/ref /data_mirror/ref_profiles

    # Environment.getLegacyExternalStorageDirectory expects this variable.
    mkdir -p /mnt/user/0/emulated/0 /mnt/user/0/self
    ln -s /storage/emulated/0 /mnt/user/0/self/primary
    ln -s /storage/self/primary /sdcard
    if [ "$trace" = --live ] && [ "${android_emulated_storage:-}" = 1 ]; then
        # Match init's media_rw ownership and keep the raw storage paths private.
        chown 1023:1023 /data/media
        chmod 0550 /data/media
        mkdir -p /mnt/pass_through/0/self /mnt/pass_through/0/emulated/0 /mnt/appfuse
        chmod 0700 /mnt/pass_through /mnt/runtime
        chmod 0711 /mnt/appfuse
        # vold mounts FUSE after Zygote and MediaProvider have their own mount
        # namespaces. Propagate those mounts into /storage, never back out.
        mount --bind /mnt /mnt
        mount --make-shared /mnt
        mount --rbind /mnt/user/0 /storage
        mount --make-rslave /storage
    elif [ -f /dev/shm/android.adb ]; then
        # Older targets without emulated storage give the shell a
        # private transfer directory without opening up user 0's media tree.
        mkdir -p /storage/emulated /storage/self /data/local/adb-storage
        chown 2000:2000 /data/local/adb-storage
        chmod 0700 /data/local/adb-storage
        ln -s /data/local/adb-storage /storage/emulated/0
        ln -s /storage/emulated/0 /storage/self/primary
    fi
    export EXTERNAL_STORAGE=/sdcard
    # SystemUI and Launcher3 also need hwbinder for the gralloc mapper.
    # Use trusted APKs only in this test guest.
    chmod 666 /dev/binder /dev/hwbinder
}

start_apps_support() {
    cp "$bundle/bootlog" /data/
    chmod 755 /data/bootlog
    # Android sends logs without blocking. A boot burst can fill Linux's
    # default queue of ten datagrams before bootlog gets another timeslice.
    # The socket takes its limit at creation.
    queue=/proc/sys/net/unix/max_dgram_qlen
    previous=$(cat "$queue")
    echo "${log_queue:-256}" >"$queue"
    if [ "$trace" = --live ] && [ -f /dev/shm/android.adb ]; then
        mkdir -m 700 /run/android/adb
        cp "$bundle/adb-init" /run/android/adb/
        chmod 755 /run/android/adb/adb-init
        mkdir -p /data/misc/logd /data/misc/adb
        chown 1036:1036 /data/misc/logd
        # Authorize only this launch's public key, never old user-disk keys.
        mount -t tmpfs -o size=1m,mode=0755 tmpfs /data/misc/adb
        start /run/android/adb/adb-init logd
        logd=$!
        for n in $(seq 1 100); do
            [ "$(/system/bin/getprop logd.ready)" = true ] && break
            kill -0 "$logd"
            sleep 0.05
        done
        test "$(/system/bin/getprop logd.ready)" = true
        /data/bootlog --reader >/run/android/boot-events &
    else
        /data/bootlog >/run/android/boot-events &
    fi
    logger=$!
    services="$logger $services"
    while [ ! -S /dev/socket/logdw ]; do
        kill -0 "$logger"
        sleep 0.05
    done
    echo "$previous" >"$queue"
    # Let the bounded app test inspect the live APKs at phase 600.
    # Starting GNSS lets LocationManager proceed to the home intent.
    if [ -n "$trace" ]; then
        skip_image_setup
        start /data/zygote --lmkd
        export lmkd=$!
        start_boot_hals
    fi
    chown 1017:1017 /data/misc/keystore
    start_keymint_hal
    start /system/bin/keystore2 /data/misc/keystore
    export keystore=$!
    echo "Started keystore2 PID=$keystore"
    start_auth_hals
    start /system/bin/gatekeeperd /data/misc/gatekeeper
}
