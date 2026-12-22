# Rulidot uses the example services on the SDK vendor partition.
# Keep the phases separate: system services run between the HAL groups.
prepare_device_features() {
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
        if [ -z "${wifi_service:-}" ]; then
            echo '<unavailable-feature name="android.hardware.wifi" />'
        fi
        for feature in wifi.direct wifi.aware wifi.rtt wifi.passpoint bluetooth bluetooth_le \
                       ${unavailable_features:-} telephony telephony.gsm telephony.cdma ethernet lowpan fingerprint biometrics.face; do
            echo "<unavailable-feature name=\"android.hardware.$feature\" />"
        done
        echo '</permissions>'
    } >/run/android/features/rulidot.xml
    mount --bind /run/android/features /vendor/etc/permissions
}

device_properties() {
    if [ -n "$offline" ]; then echo "ro.hardware.audio.primary=${audio_primary:-default}"; fi
    if [ -n "$apps" ]; then
        # The SDK KeyMint HAL waits for this property even when empty.
        grep '^ro[.]vendor[.]build[.]security_patch=' /vendor/build.prop
    fi
}

start_base_hals() {
    export LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/vendor/lib64:/vendor/lib64/hw:/vendor/lib64/egl:$1"
    if [ -n "${base_hals:-}" ]; then start_apex_hals; fi
    for name in ${base_hals:-power.stats power lights health vibrator}; do
        start "/vendor/bin/hw/android.hardware.$name-service.example"
    done
}

start_sensor_hal() {
    # The SDK sensor plugin requires an emulator pipe. Expose zero sensors.
    touch /run/android/no-sensors
    mount --bind /run/android/no-sensors /vendor/etc/sensors/hals.conf
    start /vendor/bin/hw/android.hardware.sensors-service.multihal
}

start_boot_hals() {
    start /vendor/bin/hw/android.hardware.gnss-service.ranchu
    start /vendor/bin/hw/android.hardware.usb-service.example
}

start_keymint_hal() {
    start /vendor/bin/hw/android.hardware.security.keymint-service
}

start_auth_hals() {
    start "${authsecret:-/vendor/bin/hw/android.hardware.authsecret-service.example}"
    start "${gatekeeper:-/vendor/bin/hw/android.hardware.gatekeeper@1.0-service.software}"
}
