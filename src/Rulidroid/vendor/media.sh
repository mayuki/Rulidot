prepare_media() {
    # Select the image's legacy audio HAL and primary driver.
    # The ranchu implementation normally expects the emulator transport.
    cp /run/android/hw/android.hardware.audio.legacy@7.1-impl.ranchu.so /run/android/hw/android.hardware.audio@7.1-impl.ranchu.so
    if [ "${audio_primary:-}" = rulidroid ]; then
        cp "$bundle/audio-primary.so" /run/android/hw/audio.primary.rulidroid.so
    fi

    if [ -n "$webview${codec_manifest:-}" ]; then configure_codec_manifests; fi
}

start_media_hals() {
    start "${thermal:-/vendor/bin/hw/android.hardware.thermal@2.0-service.mock}"
    start env LD_LIBRARY_PATH="$LD_LIBRARY_PATH:$1" /vendor/bin/hw/android.hardware.audio.service
}

start_drm_hal() {
    start /vendor/bin/hw/android.hardware.drm-service-lazy.clearkey
}
