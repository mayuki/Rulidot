# Extend the offline guest using only the APKs supplied by the SDK.
prepare_apps() {
    # /data is a new tmpfs. The primary user's CE tree lives at /data/data.
    mkdir -p /data/user /data/misc/gatekeeper /data/misc/keystore /data/misc/vold/user_keys
    if [ -n "$webview" ]; then
        # Android's WebViewLoader creates the shared library RELRO as AID_SHARED_RELRO.
        mkdir -m 771 /data/misc/shared_relro
        chown 1037:1037 /data/misc/shared_relro
    fi
    # vold creates the per-user directories here during the first unlock.
    mkdir -p /data/vendor_ce /data/vendor_de
    chmod 771 /data/vendor_ce /data/vendor_de
    # Android 14 vold expects a real directory and rejects symlinks.
    mkdir /data/user/0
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
    export EXTERNAL_STORAGE=/sdcard
    # SystemUI and Launcher3 also need hwbinder for the gralloc mapper.
    # Use only the bundled APKs inside this disposable, offline guest.
    chmod 666 /dev/binder /dev/hwbinder
}

start_apps_support() {
    cp /demo/api34/bootlog /data/
    chmod 755 /data/bootlog
    # Android sends logs without blocking. A boot burst can fill Linux's
    # default queue of ten datagrams before bootlog gets another timeslice.
    # The socket takes its limit at creation in this disposable guest.
    queue=/proc/sys/net/unix/max_dgram_qlen
    previous=$(cat "$queue")
    echo 256 >"$queue"
    /data/bootlog >/data/boot-events &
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
        # SDK setup assumes a Wi-Fi service, which the offline guest lacks.
        # Exclude this one emulator package from the temporary scan so the
        # regular HOME resolution can select Launcher3 after user unlock.
        mkdir /data/no-sdksetup
        mount --bind /data/no-sdksetup /system_ext/priv-app/SdkSetup
        start /data/zygote --lmkd
        export lmkd=$!
        start /vendor/bin/hw/android.hardware.gnss-service.ranchu
        start /vendor/bin/hw/android.hardware.usb-service.example
    fi
    chown 1017:1017 /data/misc/keystore
    start /vendor/bin/hw/android.hardware.security.keymint-service
    start /system/bin/keystore2 /data/misc/keystore
    export keystore=$!
    echo "Started keystore2 PID=$keystore"
    start /vendor/bin/hw/android.hardware.authsecret-service.example
    start /vendor/bin/hw/android.hardware.gatekeeper@1.0-service.software
    start /system/bin/gatekeeperd /data/misc/gatekeeper
}
