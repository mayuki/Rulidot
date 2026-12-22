# The extra vendor image supplies the graphics drivers. The SDK vendor partition
# remains mounted for the other HALs. The host uses just the digest check.
vendor_description='Waydroid arm64 MAINLINE 20261022'
vendor_sha256=6dbf79ef655804c3f5d6eebbcac13108fe3bb8c2448bae4c04528a63920ff533
vndk_version=34

verify_graphics_image() {
    actual=$(sha256sum "$1")
    [ "${actual%% *}" = "$vendor_sha256" ] || {
        echo "Expected $vendor_description vendor.img" >&2
        return 1
    }
}

prepare_graphics() {
    # The emulator's GPU transport isn't available. Overlay the selected
    # drivers and gralloc declaration inside the temporary mount namespace.
    mkdir -p /software /run/android/hw
    mount -t ext4 -o ro,loop,noload /vendor-sdk/vendor.img /software
    cp /vendor/lib64/hw/* /run/android/hw/
    cp /software/lib64/hw/vulkan.pastel.so /run/android/hw/
    if [ "${gralloc:-}" = minigbm ]; then
        prepare_minigbm
    else
        for driver in gralloc.default android.hardware.graphics.allocator@2.0-impl \
                      android.hardware.graphics.mapper@2.0-impl-2.1; do
            cp "/software/lib64/hw/$driver.so" /run/android/hw/
        done
        cp /software/bin/hw/android.hardware.graphics.allocator@2.0-service /data/allocator
        chmod +x /data/allocator
        configure_gralloc_manifest
    fi
    umount /software
    mount --bind /run/android/hw /vendor/lib64/hw
}

graphics_properties() {
    if [ "${gralloc:-}" = minigbm ]; then
        sed -n '/^ro.surface_flinger[.]supports_background_blur=/d; /^ro.surface_flinger[.]/p; /^ro.hardware[.]/p' /vendor/build.prop
        echo ro.surface_flinger.supports_background_blur=0
        echo debug.sf.disable_client_composition_cache=1
    else
        sed -n '/^ro.surface_flinger[.]/p; /^ro.hardware[.]/p' /vendor/build.prop
        echo ro.vndk.version=$vndk_version
    fi
    if [ "${RULIDOT_VIRGL:-}" = 1 ]; then
        echo ro.hardware.egl=mesa
        echo debug.hwui.renderer=skiagl
        echo debug.renderengine.backend=gles
        virgl_display_properties
    else
        echo ro.hardware.egl=angle
        echo ro.vendor.hwcomposer.mode=noop
        echo ro.vendor.hwcomposer.display_finder_mode=gem5
        echo ro.boot.qemu.vsync=10
    fi
    cat <<PROPS
ro.hardware=ranchu
ro.hardware.gralloc=${gralloc:-default}
ro.hardware.vulkan=pastel
ro.sf.lcd_density=240
service.sf.prime_shader_cache=0
ro.opengles.version=196608
PROPS
    if [ "${RULIDOT_LAYERS:-}" = 1 ] && [ "${gralloc:-}" != minigbm ]; then echo debug.renderengine.backend=gles; fi
    # Stagger app and compositor callbacks so a UI update can reach
    # the current composition instead of waiting another frame.
    if [ "$trace" = --live ] && [ "${2:-}" != --stock-timing ] && [ "${3:-}" != --stock-timing ]; then
        echo ro.surface_flinger.vsync_event_phase_offset_ns=1000000
        echo ro.surface_flinger.vsync_sf_event_phase_offset_ns=9000000
    fi
}

start_graphics_hals() {
    start "${allocator:-/data/allocator}"
    start /vendor/bin/hw/android.hardware.graphics.composer3-service.ranchu
}
