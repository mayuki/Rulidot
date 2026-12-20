# Image-specific values shared by the host (Bash) and the guest (BusyBox sh).
# The system digest pins the GPT, logical extents and APEX list below.
android_build=11228894
system_archive=arm64-v8a-34_r04.zip
system_sha256=250ee9bb4e87b7beb5755a3b6984822bcf4335cd2d80701ac2e5ce9fb9da105d
vendor_description='Waydroid arm64 MAINLINE 20261022'
vendor_sha256=6dbf79ef655804c3f5d6eebbcac13108fe3bb8c2448bae4c04528a63920ff533
policy_sha256=ff63bf66d362c15d1f3b9722e46d4d3265b544b70be065a29b6b7715bfd146ef
vndk_version=34

# Each logical partition occupies one linear extent relative to super.
partition() {
    loop=$("$bb" losetup -f)
    "$bb" losetup -r -o "$((base + $1))" "$loop" "$disk"
    "$bb" mount -t ext4 -o ro,noload "$loop" "$2" || { "$bb" losetup -d "$loop"; exit 1; }
    "$bb" losetup -d "$loop"  # autoclear on unmount
}

mount_android_image() {
    if [ "${1:-}" = --binder ] || [ -n "$probe" ]; then
        disk=/dev/wda2
        base=0
        bb=/bin/busybox
    else
        disk=/images/system.img
        base=2097152  # super partition offset in the full SDK image
        bb=/run/kw-lower/bin/busybox
    fi
    partition 1048576 /rom
    mount --bind /rom/system /system
    grep -qx "ro.build.version.sdk=$android_api" /system/build.prop && grep -qx "ro.build.version.incremental=$android_build" /system/build.prop || {
        echo "Expected Android $android_release arm64 build $android_build" >&2
        exit 1
    }
    partition 860880896 /system_ext
    partition 1010827264 /product
    partition 1317011456 /vendor
}

select_apex_modules() {
    modules="runtime art i18n tzdata sdkext os.statsd conscrypt tethering"
    if [ -n "$probe" ]; then modules="$modules adbd"; fi
    if [ "$probe" = --system-server ]; then
        modules="$modules adservices appsearch btservices configinfrastructure devicelock healthfitness"
        modules="$modules ipsec media mediaprovider ondevicepersonalization permission scheduling uwb wifi"
        modules="$modules virt rkpd extservices cellbroadcast resolv neuralnetworks vndk.current"
    fi
}
