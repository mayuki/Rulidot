#!/usr/bin/env bash
# A synthetic target catches accidental dependencies on the current image.
# No VMs, user disks or Android SDK are used.
set -euo pipefail
cd "$(dirname "$0")/../../.."
sample=samples/Rulidot.Samples.Android
root=$(mktemp -d)
root=$(cd "$root" && pwd)
trap 'rm -rf "$root"' EXIT
# Use the real script packager and image verifiers with fixture digests.
. "$sample/target.properties"
mkdir -p "$root/bin" "$root/$sample"/{api23,common,vendor,images/sdk/api99,framework/api99}
cp "$sample"/{run,build,bundle,binder-test}.sh "$root/$sample/"
cp "$sample/api23/guest.sh" "$root/$sample/api23/"
cp "$sample/common/"*.sh "$root/$sample/common/"
cp "$sample/vendor/"*.sh "$root/$sample/vendor/"
cp "$sample/framework/api$android_api/"*.sh "$root/$sample/framework/api99/"
cp "$sample/images/sdk/api$android_api/image.sh" "$root/$sample/images/sdk/api99/"
cd "$root"
export PATH="$root/bin:$PATH"
unset RULIDOT_ANDROID_IMAGE_DIR RULIDOT_ANDROID_WAYDROID_DIR RULIDOT_ANDROID_NO_BUILD
export ANDROID_HOME="$root/sdk" RULIDOT_KERNEL="$root/unkernel.wasm"
out=artifacts/android
bundle=$out/demo/api99
mkdir -p "$bundle" "$out/arm64-v8a" "$out/waydroid" "$ANDROID_HOME/system-images/android-23/default/arm64-v8a"
touch unkernel.wasm unkernel.cil.dll "$out/demo"/{bridge.so,guest.sh,classes.dex,binder-test.sh}
touch "$bundle"/{properties,zygote,offline.so,bootlog,layers.so,binder-context}
touch "$ANDROID_HOME/system-images/android-23/default/arm64-v8a/system.img"
printf 'android_api=99\nandroid_release=70\n' > "$sample/target.properties"
printf system > "$out/arm64-v8a/system.img"
printf vendor > "$out/waydroid/vendor.img"
image="$sample/images/sdk/api99/image.sh"
graphics="$sample/vendor/graphics.sh"
echo "system_sha256=$(sha256sum "$out/arm64-v8a/system.img"|cut -d' ' -f1)
system_archive=fixture" >>"$image"
echo "vendor_sha256=$(sha256sum "$out/waydroid/vendor.img"|cut -d' ' -f1)
vendor_description=fixture" >>"$graphics"

# Exercise the portable launch path and report the selected host and disk.
cat >bin/dotnet <<'STUB'
#!/usr/bin/env bash
echo "$RULIDOT_ANDROID_API $RULIDOT_ANDROID_IMAGE_DIR ${RULIDOT_ANDROID_DATA:-none} $*"
STUB
printf '#!/bin/sh\necho Linux\n' >bin/uname
chmod +x bin/*

check() {
    local pattern=$1
    shift
    "$sample/run.sh" "$@" >launch.log
    grep -F -- "$pattern" launch.log || { cat launch.log; exit 1; }
}
reject() {
    local pattern=$1
    shift
    if "$sample/run.sh" "$@" >launch.log 2>&1; then exit 1; fi
    grep -F -- "$pattern" launch.log
}

check 'sh /demo/guest.sh --binder' --binder
check 'unshare -m sh /demo/guest.sh'
check 'test --project' --test
# The original handoff contains a standalone entry point and no modules.
touch "$bundle/guest.sh" "$bundle/selinux.sh"
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
"$sample/build.sh" --scripts
check 'sh /demo/api99/guest.sh --binder' --api99 --binder
check 'bin/api99/Release/' --live
check 'userdata/android70.img' --live --gpu --snapshot
check 'userdata/android70.img' --api99 --live --persist
check '/android70.img ' --live-test --persist
if grep -q 'userdata/' launch.log; then exit 1; fi
reject 'Unsupported target' --api98 --live
reject 'Unsupported target' --api../ --live

printf bad >"$bundle/image.sh"
reject 'Guest target changed' --live
cp "$image" "$bundle/"
printf bad >"$bundle/target.properties"
reject 'Guest target changed' --live
cp "$sample/target.properties" "$bundle/"
printf stale >"$bundle/vintf.sh"
reject 'vendor/vintf.sh' --live
"$sample/build.sh" --scripts
mv "$bundle/runtime.sh" "$bundle/runtime.old"
reject 'framework/api99/runtime.sh' --api99 --binder
"$sample/build.sh" --scripts
check 'bin/api99/Release/' --live
printf bad >"$out/waydroid/vendor.img"
reject 'Expected fixture vendor.img' --live
printf bad >"$out/arm64-v8a/system.img"
reject 'Expected the fixture system image' --live
