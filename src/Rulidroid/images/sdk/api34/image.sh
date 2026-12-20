# Image-specific values shared by the host (Bash) and the guest (BusyBox sh).
# The system digest pins the GPT and logical extents below.
android_build=11228894
system_archive=arm64-v8a-34_r04.zip
system_sha256=250ee9bb4e87b7beb5755a3b6984822bcf4335cd2d80701ac2e5ce9fb9da105d
policy_sha256=ff63bf66d362c15d1f3b9722e46d4d3265b544b70be065a29b6b7715bfd146ef

system_ext_offset=860880896
product_offset=1010827264
vendor_offset=1317011456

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
