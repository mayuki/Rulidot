verify_system_image() {
    actual=$(sha256sum "$1")
    [ "${actual%% *}" = "$system_sha256" ] || {
        echo "Expected the $system_archive system image" >&2
        return 1
    }
}

# Each logical partition occupies one linear extent relative to super.
partition() {
    loop=$("$bb" losetup -f)
    "$bb" losetup -r -o "$((base + $1))" "$loop" "$disk"
    "$bb" mount -t ext4 -o ro,noload "$loop" "$2" || { "$bb" losetup -d "$loop"; exit 1; }
    "$bb" losetup -d "$loop"  # autoclear on unmount
}

mount_android_image() {
    mkdir -p /rom /system /system_ext /product /vendor
    if [ -n "$base_guest" ]; then
        disk=/dev/wda2
        base=0
    else
        disk=/images/system.img
        base=2097152  # super partition offset in the full SDK image
    fi
    partition 1048576 /rom
    mount --bind /rom/system /system
    grep -qx "ro.build.version.sdk=$android_api" /system/build.prop && grep -qx "ro.build.version.incremental=$android_build" /system/build.prop || {
        echo "Expected Android $android_release arm64 build $android_build" >&2
        exit 1
    }
    partition "$system_ext_offset" /system_ext
    partition "$product_offset" /product
    partition "$vendor_offset" /vendor
}

mount_webview_provider() {
    test -f /product/app/webview/webview.apk
    mkdir -m 755 /run/android/provider
    cp "$webview_dir/SystemWebView.apk" /run/android/provider/webview.apk
    chmod 644 /run/android/provider/webview.apk
    mount --bind /run/android/provider /product/app/webview
    echo "Mounted Chromium SystemWebView in guest tmpfs"
}

skip_image_setup() {
    # SDK setup assumes a Wi-Fi service, which the offline guest lacks.
    # Exclude this one emulator package from the temporary scan so the
    # regular HOME resolution can select Launcher3 after user unlock.
    mkdir /run/android/no-sdksetup
    mount --bind /run/android/no-sdksetup /system_ext/priv-app/SdkSetup
}
