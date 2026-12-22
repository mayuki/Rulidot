# Image-specific values shared by the host (Bash) and the guest (BusyBox sh).
# The system digest pins the GPT and logical extents below.
android_build=16571990
system_archive=arm64-v8a-37.0_r06.zip
system_sha256=9bcb7ed20b61777d2095aaee755e7d7b190fa906fab9835f11e2cc34ae6672f0
policy_sha256=d6d57f41ffdb780cd5b153b732801901a3f69cb8489f25408e33b21205420ed5

system_ext_offset=1161822208
product_offset=1404043264
vendor_offset=1744830464
sdk_api=37.0

image_apex_name() { echo "$1"; }

image_properties() {
    cat /system/build.prop
    # ART rejects the precompiled boot image if its read barriers differ
    # from the runtime's. Use the GC mode this product was built with.
    grep '^ro[.]dalvik[.]vm[.]enable_uffd_gc=' /product/etc/build.prop
    echo ro.cp_system_other_odex=0
    sed -n '/^ro[.]board[.]api_level=/p; /^ro[.]product[.]first_api_level=/p; s/^ro[.]board[.]api_level=/ro.vendor.api_level=/p' /vendor/build.prop
    if [ "$probe" != --system-server ]; then
        echo ro.product.model=sdk_phone64_arm64
    else
        # Zygote uses memfd. The offline guest has no BPF loader or GPU
        # preload phase. Do not wait for init jobs that cannot run.
        echo ro.zygote.disable_gl_preload=1
        echo bpf.progs_loaded=1
        if [ -z "$framework" ]; then echo sys.use_memfd=true; fi
        grep -qx 'ro.apex.updatable=true' /system/build.prop
        sed -n 's/^ro.system.build.fingerprint=/ro.build.fingerprint=/p' /system/build.prop
        sed -n 's/^ro.product.product[.]/ro.product./p' /product/etc/build.prop
    fi
    if [ "$trace" = --live ]; then
        # The SDK's ART APEX ships only dex2oat64.
        grep '^ro[.]zygote=' /vendor/build.prop
        grep '^dalvik[.]vm[.]dex2oat64[.]enabled=' /vendor/build.prop
    fi
}
