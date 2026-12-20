# Host only. Both the builder and the launcher use this source list.
# Keep the guest ABI flat, including the supervisor's check-services.sh path.
framework_dir="$sample/framework/$target"
image_dir="$sample/images/sdk/$target"
guest_sources=(
    "$sample/target.properties"
    "$image_dir/image.sh"
    "$sample/common"/{guest,live,display,adb}.sh
    "$sample/vendor"/{graphics,hardware,media,vintf}.sh
    "$framework_dir"/{runtime,zygote,selinux,services,check-services,offline,apps,check-apps}.sh
)
