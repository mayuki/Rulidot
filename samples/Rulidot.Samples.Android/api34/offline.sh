# Shared framework setup for the offline probes and live guest. In network
# mode EthernetAgent manages eth0 independently of the hardware service.
prepare_offline() {
    # Hide unavailable network and biometric hardware. PackageManager applies unavailable-feature
    # declarations after reading the complete set of permission XMLs.
    mkdir /run/android/features
    cp -r /vendor/etc/permissions/. /run/android/features/
    {
        echo '<permissions>'
        if [ -n "$trace" ]; then
            # Start the framework USB service with the SDK's example HAL.
            # The bus is empty. No host USB devices are passed through.
            mkdir -p /dev/bus/usb
            echo '<feature name="android.hardware.usb.host" />'
        fi
        for feature in wifi wifi.direct wifi.aware wifi.rtt wifi.passpoint bluetooth bluetooth_le \
                       telephony telephony.gsm telephony.cdma ethernet lowpan fingerprint biometrics.face; do
            echo "<unavailable-feature name=\"android.hardware.$feature\" />"
        done
        echo '</permissions>'
    } >/run/android/features/rulidot.xml
    mount --bind /run/android/features /vendor/etc/permissions

    # Select the image's legacy audio HAL and default primary driver.
    # The ranchu implementation normally expects the emulator transport.
    cp /run/android/hw/android.hardware.audio.legacy@7.1-impl.ranchu.so /run/android/hw/android.hardware.audio@7.1-impl.ranchu.so

    if [ -n "$webview" ]; then
        # MediaCodecList waits indefinitely for every declared Codec2 store.
        # There is no Goldfish transport, and this guest does not mount the
        # media.swcodec APEX. Leave Chromium's built-in decoders available.
        echo '<manifest version="1.0" type="device"/>' > /data/no-goldfish-codecs.xml
        mount --bind /data/no-goldfish-codecs.xml \
            /vendor/etc/vintf/manifest/android.hardware.media.c2@1.0-service-goldfish.xml
        echo '<manifest version="1.0" type="framework"/>' > /data/no-software-codecs.xml
        mount --bind /data/no-software-codecs.xml \
            /system/etc/vintf/manifest/manifest_media_c2_software.xml
    fi

    mkdir -p /data/misc/apexdata/com.android.tethering/netstats /data/misc/netstats /data/misc/net
    chown -R 1000:1000 /data/misc/apexdata/com.android.tethering /data/misc/netstats /data/misc/net
    # Android 14 loads these JNI libraries through the tethering APEX.
    # Keep the original framework Java services and all SDK files on disk.
    for lib in libservice-connectivity libandroid_net_connectivity_com_android_net_module_util_jni; do
        cp /demo/api34/offline.so "/data/$lib.so"
        chmod 755 "/data/$lib.so"
        mount --bind "/data/$lib.so" "/apex/com.android.tethering/lib64/$lib.so"
    done
}

start_offline() {
    export LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.tethering/lib64:/apex/com.android.resolv/lib64"
    start /vendor/bin/hw/android.hardware.thermal@2.0-service.mock
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.media/lib64" /vendor/bin/hw/android.hardware.audio.service
    # Audio policy opens media.metrics repeatedly during startup. With no
    # service each Binder lookup blocks for five seconds, even offline.
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.media/lib64" /system/bin/mediametrics
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.media/lib64" /system/bin/audioserver
    if [ -n "$webview" ]; then
        # Resolve media capability queries before starting the browser.
        start /vendor/bin/hw/android.hardware.drm-service-lazy.clearkey
        start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.media/lib64" /system/bin/mediaserver
        start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/apex/com.android.media/lib64" /system/bin/mediaextractor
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
