# Image-specific values shared by the host (Bash) and the guest (BusyBox sh).
# The system digest pins the GPT and logical extents below.
android_build=11228894
system_archive=arm64-v8a-34_r04.zip
system_sha256=250ee9bb4e87b7beb5755a3b6984822bcf4335cd2d80701ac2e5ce9fb9da105d
policy_sha256=ff63bf66d362c15d1f3b9722e46d4d3265b544b70be065a29b6b7715bfd146ef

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
    partition 860880896 /system_ext
    partition 1010827264 /product
    partition 1317011456 /vendor
}

mount_webview_provider() {
    test -f /product/app/webview/webview.apk
    mkdir -m 755 /run/android/provider
    cp "$bundle/SystemWebView.apk" /run/android/provider/webview.apk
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

# The SDK uses a build-time alias for the versioned VNDK module.
image_apex_name() {
    case "$1" in
        com.android.vndk.current) echo com.android.vndk.v34 ;;
        *) echo "$1" ;;
    esac
}

image_properties() {
    cat /system/build.prop
    if [ "$probe" != --system-server ]; then
        echo ro.product.model=sdk_phone64_arm64
    else
        # Use PackageManager's APEX scan only when we supply apexservice.
        grep '^ro[.]apex[.]updatable=true$' /vendor/build.prop
        sed -n 's/^ro.system.build.fingerprint=/ro.build.fingerprint=/p' /system/build.prop
        sed -n 's/^ro.product.product[.]/ro.product./p' /product/etc/build.prop
    fi
    if [ "$trace" = --live ]; then
        # The SDK's ART APEX ships only dex2oat64.
        grep '^ro[.]zygote=' /vendor/build.prop
        grep '^dalvik[.]vm[.]dex2oat64[.]enabled=' /vendor/build.prop
    fi
}
