# Shared framework setup for the offline probes and live guest. In network
# mode EthernetAgent manages eth0 independently of the hardware service.
prepare_offline() {
    prepare_device_features
    prepare_media

    mkdir -p /data/misc/apexdata/com.android.tethering/netstats /data/misc/netstats /data/misc/net
    chown -R 1000:1000 /data/misc/apexdata/com.android.tethering /data/misc/netstats /data/misc/net
    # Android 14 loads these JNI libraries through the tethering APEX.
    # Keep the original framework Java services and all SDK files on disk.
    for lib in libservice-connectivity libandroid_net_connectivity_com_android_net_module_util_jni; do
        cp "$bundle/offline.so" "/data/$lib.so"
        chmod 755 "/data/$lib.so"
        mount --bind "/data/$lib.so" "/apex/com.android.tethering/lib64/$lib.so"
    done
}

start_offline() {
    export LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.tethering/lib64:/apex/com.android.resolv/lib64"
    media_libs=/apex/com.android.media/lib64
    start_media_hals "$media_libs"
    # Audio policy opens media.metrics repeatedly during startup. With no
    # service each Binder lookup blocks for five seconds, even offline.
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:$media_libs" /system/bin/mediametrics
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:$media_libs" /system/bin/audioserver
    if [ -n "${swcodec:-}" ]; then start_swcodec; fi
    if [ -n "$webview${swcodec:-}" ]; then
        # Apps also use these Binder services without a WebView provider.
        start_drm_hal
        start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:$media_libs" LD_PRELOAD="${codec_buffers:-}" /system/bin/mediaserver
        start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:$media_libs" /system/bin/mediaextractor
    fi
    net_classpath="$CLASSPATH:$SYSTEMSERVERCLASSPATH:/apex/com.android.tethering/javalib/service-connectivity.jar"
    CLASSPATH="$net_classpath" /system/bin/app_process64 -Xnorelocate $art_options \
        /system/bin OfflineNetd >/run/android/netd.log 2>&1 &
    netd=$!
    services="$netd $services"
    export net_classpath netd
    for n in $(seq 1 300); do
        if [ -f /data/netd.ready ]; then return 0; fi
        kill -0 "$netd" 2>/dev/null || break
        sleep 0.1
    done
    cat /run/android/netd.log >&2
    echo "Offline Binder registration failed" >&2
    exit 1
}

start_dns_proxy() {
    /bin/busybox ip addr show dev eth0
    /bin/busybox ip route
    cat /etc/resolv.conf
    cp "$bundle/dnsproxy" /data/
    chmod 755 /data/dnsproxy
    start /data/dnsproxy
    resolver=$!
    until [ -S /dev/socket/dnsproxyd ]; do
        kill -0 "$resolver"
        sleep 0.05
    done
}

prepare_network_libraries() {
    # Apps also need IPv4 loopback for adb reverse on an offline guest.
    if [ -n "$network" ] || [ -f /dev/shm/android.adb ]; then
        cp "$bundle/ipv4.so" /data/
        chmod 755 /data/ipv4.so
        export LD_PRELOAD="/data/ipv4.so${LD_PRELOAD:+:$LD_PRELOAD}"
    fi
    if [ -n "$webview" ]; then
        cp "$bundle/chromium-memfd.so" /data/
        chmod 755 /data/chromium-memfd.so
        export LD_PRELOAD="${LD_PRELOAD:+$LD_PRELOAD:}/data/chromium-memfd.so"
    fi
}
