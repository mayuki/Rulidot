# Host only. Both the builder and the launcher use this source list.
# Keep the guest ABI flat, including the supervisor's check-services.sh path.
framework_dir="$rulidroid/framework/$target"
image_dir="$rulidroid/images/sdk/$target"
target_file="$rulidroid/api34/target.properties"
if [[ $target == api37 ]]; then
    # Share the existing guest ABI and helpers. Android 17 adds its own
    # SDK image, vendor setup and native connectivity implementation.
    framework_dir="$rulidroid/framework/api34"
    target_file="$rulidroid/api37/target.properties"
fi
guest_sources=(
    "$target_file"
    "$image_dir/image.sh"
    "$rulidroid/common"/{guest,sdk,live,display,adb}.sh
    "$rulidroid/vendor"/{graphics,hardware,media,vintf}.sh
    "$framework_dir"/{runtime,zygote,selinux,services,check-services,offline,apps,check-apps}.sh
)
if [[ $target == api37 ]]; then
    guest_sources+=("$rulidroid/framework/api37/platform.sh")
fi
