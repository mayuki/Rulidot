select_apex_modules() {
    modules="runtime art i18n tzdata sdkext os.statsd conscrypt tethering"
    if [ -n "$probe" ]; then modules="$modules adbd"; fi
    if [ "$probe" = --system-server ]; then
        if [ "$trace" = --live ] && [ "${android_software_codecs:-}" = 1 ]; then
            modules="$modules media.swcodec"
            swcodec=/apex/com.android.media.swcodec
            codec_buffers=/run/android/codec/codec-buffers.so
        fi
        modules="$modules adservices appsearch bt configinfrastructure devicelock healthfitness"
        modules="$modules ipsec media mediaprovider ondevicepersonalization permission scheduling uwb wifi"
        modules="$modules virt rkpd extservices cellbroadcast resolv neuralnetworks crashrecovery nfcservices npumanager profiling telephonycore uprobestats webapp"
    fi
}

# Use the APEX's own isolated namespaces. In particular its libstagefright
# and the platform copy must not resolve one another's private dependencies.
configure_swcodec_linker() {
    sed -n '/^\[swcodec\]/,$p' "$swcodec/etc/ld.config.txt"
    echo "namespace.default.permitted.paths += /run/android/codec"
    echo "namespace.platform.search.paths += $LD_LIBRARY_PATH:/apex/com.android.media/lib64"
    echo "namespace.sphal.search.paths += /vendor/lib64/hw"
}

start_swcodec() {
    mkdir /run/android/codec
    cp "$bundle/codec-buffers.so" "$codec_buffers"
    # The guest's Codec2 clients and service both export shared buffers.
    chmod 444 /dev/udmabuf
    # Match the image's media service identity and keep its seccomp policy.
    start /system/xbin/su mediacodec,camera,drmrpc,mediadrm /system/bin/env \
        -u LD_LIBRARY_PATH LD_PRELOAD="$codec_buffers" "$swcodec/bin/mediaswcodec"
}

# The SDK ships these HALs as vendor APEX packages. They must be visible
# to servicemanager before the first lookup of the vendor manifest.
log_queue=1024
extra_libs=:/apex/com.android.tethering/lib64
hal_libs=/apex/com.android.hardware.power/lib64:/apex/com.android.hardware.vibrator/lib64
base_hals="lights health"
unavailable_features=uwb
authsecret=/apex/com.android.hardware.authsecret/bin/hw/android.hardware.authsecret-service.example
gatekeeper=/apex/com.android.hardware.gatekeeper.nonsecure/bin/hw/android.hardware.gatekeeper-service.nonsecure
thermal=/apex/com.android.hardware.thermal/bin/hw/android.hardware.thermal-service.example
codec_manifest=android.hardware.media.c2-service-goldfish.xml
allocator=/vendor/bin/hw/android.hardware.graphics.allocator-service.minigbm
gralloc=minigbm

virgl_display_properties() {
    # Obtain the 60 Hz mode from virtio-gpu. Ranchu's guest composer
    # allocates a separate BGRA scanout compatible with the DRM plane.
    # The virtual display used by LiveDisplay stays RGBA.
    echo ro.vendor.hwcomposer.mode=guest
    echo ro.vendor.hwcomposer.display_finder_mode=drm
    echo ro.vendor.hwcomposer.display_framebuffer_format=bgra
}

start_apex_hals() {
    start /apex/com.android.hardware.power/bin/hw/android.hardware.power-service.example
    start /apex/com.android.hardware.power/bin/hw/android.hardware.power.stats-service.example
    start /apex/com.android.hardware.vibrator/bin/hw/android.hardware.vibrator-service.example
}

prepare_platform() {
    if [ "$trace" = --live ]; then
        # Developer options queries WifiManager even on devices without a
        # radio. Both SystemServer and WifiFrameworkInitializer require the
        # base Wi-Fi feature. Give the SDK service its private config store.
        wifi_service=1
        mkdir -p /data/misc/apexdata/com.android.wifi
        chown 1000:1000 /data/misc/apexdata/com.android.wifi
        chmod 700 /data/misc/apexdata/com.android.wifi
        if [ "${android_audio_output:-}" = 1 ] && [ -c /dev/dsp ]; then
            audio_primary=rulidroid
        fi
        # The SDK's secondary display provider spins on an absent emulator
        # pipe and floods logcat. Rulidroid uses Android's primary display.
        mkdir /run/android/no-multidisplay
        mount --bind /run/android/no-multidisplay /system_ext/priv-app/MultiDisplayProvider
    fi
    if [ ! -f /sys/fs/cgroup/cgroup.controllers ]; then mount -t cgroup2 none /sys/fs/cgroup; fi
    # system_server places isolated WebView children into process groups.
    # Match the image's cgroups.json, including migration via the common
    # ancestor. This hierarchy exists only inside the guest VM.
    mkdir -p /sys/fs/cgroup/system /sys/fs/cgroup/apps
    for group in /sys/fs/cgroup /sys/fs/cgroup/system /sys/fs/cgroup/apps; do
        chown 1000:1000 "$group" "$group/cgroup.procs"
        chmod 775 "$group"
    done
    mkdir -p /data/misc/adb /data/misc/apexdata/com.android.permission
    chown 1000:1000 /data/misc/apexdata/com.android.permission
    chown 1000:2000 /data/misc/adb
    chmod 2750 /data/misc/adb

    mkdir /run/android/vintf
    cp /vendor/etc/vintf/manifest/*.xml /run/android/vintf/
    if [ -n "${wifi_service:-}" ]; then
        # No radio HAL. Do not block WifiHandlerThread waiting for IWifi.
        rm -f /run/android/vintf/android.hardware.wifi-service.xml
    fi
    for hal in power vibrator authsecret gatekeeper.nonsecure thermal; do
        name=com.android.hardware.$hal
        "$bb" unzip -p "/vendor/apex/$name.apex" apex_payload.img >/run/android/payload
        mkdir "/apex/$name"
        "$bb" mount -t ext4 -o loop,ro,noload /run/android/payload "/apex/$name"
        rm -f /run/android/payload
        for xml in "/apex/$name"/etc/vintf/*.xml; do
            if [ -f "$xml" ]; then cp "$xml" /run/android/vintf/; fi
        done
    done
    mount --bind /run/android/vintf /vendor/etc/vintf/manifest

    # Use the SDK's own flag defaults on each boot. No aconfigd in this guest.
    mkdir -p /metadata/aconfig/maps /metadata/aconfig/boot
    for dir in /system /system_ext /product /vendor /apex/*; do
        if [ -f "$dir/etc/aconfig/package.map" ]; then
            name=${dir##*/}
            cp "$dir/etc/aconfig/package.map" "/metadata/aconfig/maps/$name.package.map"
            cp "$dir/etc/aconfig/flag.map" "/metadata/aconfig/maps/$name.flag.map"
            cp "$dir/etc/aconfig/flag.val" "/metadata/aconfig/boot/$name.val"
            cp "$dir/etc/aconfig/flag.info" "/metadata/aconfig/boot/$name.info"
        fi
    done
}

start_native_zygote() {
    # The base VM has a real /etc where Android normally aliases /system/etc.
    ln -s /system/etc/public.libraries.txt /etc/public.libraries.txt
    # Keep the console pipes and the Java Zygote's preloads out of the
    # native FD registry. The SDK publishes readiness after listen().
    start /data/zygote --native </dev/null >/dev/null 2>&1
    native_zygote=$!
    for n in $(seq 1 100); do
        kill -0 "$native_zygote" 2>/dev/null || break
        if [ "$(/system/bin/getprop zygote.zygote_next.server_ready)" = true ]; then
            check_domain "$native_zygote" zygote_next
            echo "Native Zygote ready"
            return
        fi
        sleep 0.05
    done
    echo "Native Zygote failed to start" >&2
    return 1
}

prepare_platform_zygotes() {
    if [ "$trace" = --live ]; then
        start /data/zygote --traced </dev/null
        start_native_zygote
    fi
    cp "$bundle/kernel-config.so" "$bundle/config.gz" /run/android/
    chmod 444 /run/android/config.gz
    export LD_PRELOAD="/run/android/kernel-config.so${codec_buffers:+:$codec_buffers}"
    # The browser may also be launched from a persistent home screen.
    if [ "${RULIDOT_VIRGL:-}" = 1 ]; then
        cp "$bundle/browser-angle.so" /run/android/
        if LD_PRELOAD=/run/android/browser-angle.so /system/bin/true --rulidroid-chromium-probe |
                grep -qx virgl; then
            export RULIDOT_CHROMIUM_VIRGL=1
            echo "Chromium graphics: VirGL (GLES 3, MSAA 4x)"
        else
            export LD_PRELOAD="$LD_PRELOAD:/run/android/browser-angle.so"
            echo "Chromium graphics: SwiftShader fallback (VirGL GLES 3 / MSAA probe failed)"
        fi
    fi
    if [ -f /dev/shm/android.canvas ] && [ "$(cat /dev/shm/android.canvas)" = RCA1 ]; then
        cp "$bundle/canvas.so" /run/android/
        export LD_PRELOAD="$LD_PRELOAD:/run/android/canvas.so"
    fi
}

prepare_minigbm() {
    # Pair ANGLE with its SwiftShader build. The API 37 system ANGLE
    # corrupts rounded rectangles in Launcher3 and Settings with this ICD.
    for lib in libEGL_angle libGLESv1_CM_angle libGLESv2_angle; do
        cp "/software/lib64/egl/$lib.so" "/run/android/$lib.so"
        mount --bind "/run/android/$lib.so" "/system/lib64/$lib.so"
    done
    cp "$bundle/gralloc.so" /run/android/hw/gralloc.default.so
    if [ "${RULIDOT_VIRGL:-}" = 1 ]; then
        # Mesa imports minigbm buffers on the real virtio-gpu render node.
        # Only stage the EGL stack and dependencies missing from the SDK.
        mkdir /run/android/egl
        for lib in egl/libEGL_mesa egl/libGLESv1_CM_mesa egl/libGLESv2_mesa \
                   libgallium_dri libLLVM22 libdrm_amdgpu libdrm_radeon; do
            cp "/software/lib64/$lib.so" /run/android/egl/
        done
        mount --bind /run/android/egl /vendor/lib64/egl
        return
    fi
    # The virtual DRM driver implements dumb buffers on the primary node.
    # Both nodes are guest-only and backed by Rulidot, with no host GPU access.
    chmod 666 /dev/dri/card0
    mount --bind /dev/dri/card0 /dev/dri/renderD128
}
