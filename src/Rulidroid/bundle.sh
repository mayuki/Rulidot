# Host only. Both the builder and the launcher use this source list.
# Keep the guest ABI flat, including the supervisor's check-services.sh path.
framework_dir="$rulidroid/framework/$target"
image_dir="$rulidroid/images/sdk/$target"
guest_sources=(
    "$rulidroid/target.properties"
    "$image_dir/image.sh"
    "$rulidroid/common"/{guest,live,display,adb}.sh
    "$rulidroid/vendor"/{graphics,hardware,media,vintf}.sh
    "$framework_dir"/{runtime,zygote,selinux,services,check-services,offline,apps,check-apps}.sh
)
