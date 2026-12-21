# Guest mount namespace only. Match the pinned HIDL blocks individually.
# A different release must review the mapping before publishing either HAL.
rewrite_gralloc_manifest() {
    awk '
        /<name>android[.]hardware[.]graphics[.]allocator<\/name>/ { hal = "allocator" }
        /<name>android[.]hardware[.]graphics[.]mapper<\/name>/ { hal = "mapper" }
        /<\/hal>/ { hal = "" }
        /<version>3[.]0<\/version>/ {
            if (hal == "allocator") { sub(/3[.]0/, "2.0"); allocator++ }
            if (hal == "mapper") { sub(/3[.]0/, "2.1"); mapper++ }
        }
        { print }
        END { if (allocator != 1 || mapper != 1) exit 1 }
    ' "$1"
}

configure_gralloc_manifest() {
    manifest=/vendor/etc/vintf/manifest/android.hardware.graphics.gralloc3.ranchu.xml
    rewrite_gralloc_manifest "$manifest" >/run/android/gralloc.xml || {
        echo "Unexpected allocator or mapper version in $manifest" >&2
        return 1
    }
    mount --bind /run/android/gralloc.xml "$manifest"
}

configure_codec_manifests() {
    # MediaCodecList waits indefinitely for every declared Codec2 store.
    # There is no Goldfish transport. Keep the software store declaration
    # only for guests that mount and start the media.swcodec APEX.
    echo '<manifest version="1.0" type="device"/>' > /run/android/no-goldfish-codecs.xml
    mount --bind /run/android/no-goldfish-codecs.xml \
        "/vendor/etc/vintf/manifest/${codec_manifest:-android.hardware.media.c2@1.0-service-goldfish.xml}"
    if [ -n "${swcodec:-}" ]; then return; fi
    echo '<manifest version="1.0" type="framework"/>' > /run/android/no-software-codecs.xml
    mount --bind /run/android/no-software-codecs.xml \
        /system/etc/vintf/manifest/manifest_media_c2_software.xml
}
